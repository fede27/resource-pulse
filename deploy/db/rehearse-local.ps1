<#
.SYNOPSIS
    Rehearses first-deploy.ps1 against a throwaway local PostgreSQL that is shaped
    like a managed instance.

.DESCRIPTION
    The dev stack always migrates as the 'postgres' SUPERUSER, which bypasses
    row-level security and every privilege check. A managed instance has no
    superuser, so the path the deploy takes there - a non-superuser owner, a
    platform-owned database, a separately created application role - is never
    exercised in dev. This script builds exactly that shape in a container and runs
    the real deploy script against it, end to end.

    Shape, approximating Scaleway's console permissions:
      - database 'timesloth' owned by the platform superuser, not by our owner
      - timesloth_owner: NOSUPERUSER, ALL on the database, CREATE on schema public
        ("All")
      - timesloth_app:   NOSUPERUSER NOBYPASSRLS, CONNECT only ("Read/Write" before
        any table exists)

    The container is removed at the end unless -Keep is given.

.PARAMETER PostgresImage
    The server image. Match the version chosen on the instance.

.PARAMETER HostPort
    The local port the container listens on.

.PARAMETER SkipDemoData
    Passed through to first-deploy.ps1.

.PARAMETER Keep
    Leaves the container running for inspection.
#>
[CmdletBinding()]
param(
    [string] $PostgresImage = 'postgres:17',
    [int] $HostPort = 55432,
    [switch] $SkipDemoData,
    [switch] $Keep
)

$ErrorActionPreference = 'Stop'

$container = 'timesloth-deploy-rehearsal'
$superPassword = [guid]::NewGuid().ToString('N')
$ownerPassword = [guid]::NewGuid().ToString('N')
$appPassword = [guid]::NewGuid().ToString('N')

# Windows PowerShell 5.1 turns any stderr line of a native command into a
# terminating error under 'Stop' - and docker reports progress on stderr. Native
# calls therefore run under 'Continue' and are judged by their exit code alone.
function Invoke-Native([scriptblock] $Block) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Block 2>&1 | ForEach-Object { "$_" } }
    finally { $ErrorActionPreference = $previous }
}

function Invoke-Psql([string] $Db, [string] $Sql) {
    Invoke-Native { $Sql | & docker exec -i -e PGPASSWORD=$superPassword $container psql -v ON_ERROR_STOP=1 -q -U postgres -d $Db } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "psql failed on $Db (exit $LASTEXITCODE)." }
}

Invoke-Native { & docker info } | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Docker is not running.' }

Invoke-Native { & docker rm -f $container } | Out-Null

Write-Host "Starting $PostgresImage as $container on port $HostPort ..." -ForegroundColor Cyan
Invoke-Native { & docker run -d --name $container -e POSTGRES_PASSWORD=$superPassword -p "${HostPort}:5432" $PostgresImage } | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'docker run failed.' }

try {
    $ready = $false
    for ($i = 0; $i -lt 60 -and -not $ready; $i++) {
        Start-Sleep -Seconds 1
        Invoke-Native { & docker exec $container pg_isready -U postgres -h 127.0.0.1 } | Out-Null
        $ready = ($LASTEXITCODE -eq 0)
    }
    if (-not $ready) { throw 'PostgreSQL did not become ready.' }
    # The entrypoint restarts the server once after init; wait for the final one.
    Start-Sleep -Seconds 3

    Write-Host 'Provisioning roles and database like the managed console does ...' -ForegroundColor Cyan
    Invoke-Psql 'postgres' @"
CREATE ROLE timesloth_owner LOGIN PASSWORD '$ownerPassword' NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB;
CREATE ROLE timesloth_app LOGIN PASSWORD '$appPassword' NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOINHERIT;
CREATE DATABASE timesloth;
GRANT ALL ON DATABASE timesloth TO timesloth_owner;
GRANT CONNECT ON DATABASE timesloth TO timesloth_app;
"@
    Invoke-Psql 'timesloth' 'GRANT ALL ON SCHEMA public TO timesloth_owner;'

    $env:TIMESLOTH_OWNER_PASSWORD = $ownerPassword
    $env:TIMESLOTH_APP_PASSWORD = $appPassword

    & (Join-Path $PSScriptRoot 'first-deploy.ps1') `
        -DbHost 'localhost' -Port $HostPort `
        -SslMode Disable -AllowPlaintext -Force `
        -OwnerEmail 'owner@rehearsal.local' `
        -SkipDemoData:$SkipDemoData

    Write-Host ''
    Write-Host 'Rehearsal passed.' -ForegroundColor Green

    # Idempotence is part of the contract: a second run must change nothing and pass.
    Write-Host ''
    Write-Host 'Running the deploy a second time (must be a no-op) ...' -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot 'first-deploy.ps1') `
        -DbHost 'localhost' -Port $HostPort `
        -SslMode Disable -AllowPlaintext -Force `
        -OwnerEmail 'owner@rehearsal.local' `
        -SkipDemoData:$SkipDemoData

    Write-Host ''
    Write-Host 'Second run passed.' -ForegroundColor Green

    # Zitadel arrives after the database: the placeholder organization is re-pointed
    # by running the same script with -RelinkFrom, twice (the second must be a no-op),
    # and the tenant must be the SAME row afterwards - only its lookup key moves.
    $tenantBefore = (Invoke-Native { & docker exec -e PGPASSWORD=$superPassword $container psql -tA -U postgres -d timesloth -c 'SELECT id FROM control_plane.tenants' }) -join ''
    foreach ($round in 'first', 'second') {
        Write-Host ''
        Write-Host "Relinking the tenant to the identity organization ($round run) ..." -ForegroundColor Cyan
        & (Join-Path $PSScriptRoot 'first-deploy.ps1') `
            -DbHost 'localhost' -Port $HostPort `
            -SslMode Disable -AllowPlaintext -Force `
            -OwnerEmail 'owner@rehearsal.local' `
            -OrganizationId 'rehearsal-zitadel-org' -RelinkFrom 'pending-zitadel-org' `
            -SkipDemoData:$SkipDemoData
    }
    $tenants = (Invoke-Native { & docker exec -e PGPASSWORD=$superPassword $container psql -tA -U postgres -d timesloth -c 'SELECT id || ''|'' || identity_organization_id FROM control_plane.tenants' }) -join ''
    if ($tenants -ne "$tenantBefore|rehearsal-zitadel-org") {
        throw "Relink rehearsal FAILED: expected the one tenant $tenantBefore mapped to rehearsal-zitadel-org, found '$tenants'."
    }

    Write-Host ''
    Write-Host "Relink passed: tenant $tenantBefore now maps to rehearsal-zitadel-org." -ForegroundColor Green
}
finally {
    $env:TIMESLOTH_OWNER_PASSWORD = $null
    $env:TIMESLOTH_APP_PASSWORD = $null
    if ($Keep) {
        Write-Host "Container $container kept on port $HostPort (superuser password: $superPassword)."
    }
    else {
        Invoke-Native { & docker rm -f $container } | Out-Null
    }
}
