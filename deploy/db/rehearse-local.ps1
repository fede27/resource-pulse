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

    Afterwards it exercises every command of deploy/tenants/tenant.ps1 on the same
    database, the refusals included.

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
$settingsFile = Join-Path ([IO.Path]::GetTempPath()) "$container.json"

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

    # A second tenant beside the first. The smoke test of each run proves that every
    # person is led to their own tenant and that neither shows the other's rows.
    Write-Host ''
    Write-Host 'Adding a second tenant ...' -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot 'first-deploy.ps1') `
        -DbHost 'localhost' -Port $HostPort `
        -SslMode Disable -AllowPlaintext -Force `
        -TenantCode 'second' -TenantName 'Second customer' `
        -OwnerEmail 'owner@second.local' -SkipDemoData

    # One person, one tenant (ADR-0040): the first tenant's owner must be refused.
    Write-Host ''
    Write-Host 'Inviting the first owner to the second tenant (must be REFUSED) ...' -ForegroundColor Cyan
    $refused = $false
    try {
        & (Join-Path $PSScriptRoot 'first-deploy.ps1') `
            -DbHost 'localhost' -Port $HostPort `
            -SslMode Disable -AllowPlaintext -Force `
            -TenantCode 'second' -OwnerEmail 'OWNER@rehearsal.local' -SkipDemoData
    }
    catch {
        if ("$_" -notlike '*Owner invite*') { throw }
        $refused = $true
    }
    if (-not $refused) { throw 'Rehearsal FAILED: one address was invited to two tenants.' }

    Write-Host ''
    Write-Host 'Two tenants, one person each: passed.' -ForegroundColor Green

    # -- The tenant commands, on the same database ---------------------------------
    Write-Host ''
    Write-Host 'Rehearsing deploy/tenants/tenant.ps1 ...' -ForegroundColor Cyan
    $tenantScript = Join-Path $PSScriptRoot '..\tenants\tenant.ps1'
    $common = @{ SettingsFile = $settingsFile }

    function Assert-Sql([string] $What, [string] $Sql, [string] $Expected) {
        $actual = (Invoke-Native { $Sql | & docker exec -i -e PGPASSWORD=$superPassword $container psql -v ON_ERROR_STOP=1 -qtA -U postgres -d timesloth }) -join '|'
        if ($actual -ne $Expected) { throw "Rehearsal FAILED: $What. Expected '$Expected', found '$actual'." }
        Write-Host "  as expected: $What" -ForegroundColor Green
    }
    function Assert-Refused([string] $What, [scriptblock] $Block) {
        try { & $Block }
        catch {
            # Exit 1 is a refusal; anything else is a broken call.
            if ("$_" -notlike '*was not carried out (exit 1)*') { throw }
            Write-Host "  refused, as expected: $What" -ForegroundColor Green
            return
        }
        throw "Rehearsal FAILED: not refused: $What."
    }
    $where = @'
SELECT t.code || ' ' || m.role || ' ' || coalesce(m.user_sub, 'invited')
  FROM memberships m JOIN control_plane.tenants t ON t.id = m.tenant_id
 WHERE m.email = 
'@

    & $tenantScript configure @common -DbHost 'localhost' -Port $HostPort -SslMode Disable -AllowPlaintext

    & $tenantScript create third @common -Name 'Third customer' -OwnerEmail 'owner@third.local' -Yes
    & $tenantScript invite third @common -Email 'luca@third.local' -Role Planner -Yes
    Assert-Refused 'a code that is taken' { & $tenantScript create third @common -Name 'Again' -Yes }
    Assert-Refused 'creating a tenant for an owner of another' { & $tenantScript create fourth @common -Name 'Fourth' -OwnerEmail 'OWNER@third.local' -Yes }
    Assert-Sql 'the refused tenant does not exist' "SELECT count(*) FROM control_plane.tenants WHERE code = 'fourth'" '0'
    Assert-Refused 'inviting a person of another tenant' { & $tenantScript invite second @common -Email 'luca@third.local' -Role Viewer -Yes }

    # Seats (ADR-0042): members and invites count alike, and every way in checks them.
    & $tenantScript set-limit third @common -MaxMembers 2 -Yes
    Assert-Sql 'the limit changed' "SELECT max_members FROM control_plane.tenants WHERE code = 'third'" '2'
    Assert-Refused 'inviting into a full tenant' { & $tenantScript invite third @common -Email 'extra@third.local' -Role Viewer -Yes }
    & $tenantScript set-limit second @common -MaxMembers 1 -Yes
    Assert-Refused 'moving into a full tenant' { & $tenantScript move-member @common -Email 'luca@third.local' -To second -Role Viewer -Yes }
    Assert-Sql 'nobody moved' "$where 'luca@third.local'" 'third Planner invited'
    & $tenantScript set-limit second @common -MaxMembers 5 -Yes

    # The invite and its event are saved together; the worker, not started here, would
    # mail it. The address stays out of the event.
    Assert-Sql 'the invitation waits in the outbox' "SELECT o.status || ' ' || o.type || ' ' || (o.payload ? 'email') FROM outbox_messages o JOIN memberships m ON o.payload ->> 'membershipId' = m.id::text AND o.tenant_id = m.tenant_id WHERE m.email = 'luca@third.local'" 'Pending membership-invited false'
    Assert-Sql 'a refused invite leaves no event' "SELECT count(*) FROM outbox_messages o WHERE NOT EXISTS (SELECT 1 FROM memberships m WHERE o.payload ->> 'membershipId' = m.id::text)" '0'
    & $tenantScript resend-invite @common -Email 'luca@third.local' -Yes
    Assert-Sql 'asking again adds an event' "SELECT count(*) FROM outbox_messages o JOIN memberships m ON o.payload ->> 'membershipId' = m.id::text WHERE m.email = 'luca@third.local'" '2'

    # Luca signs in: from here on the row carries a subject, and the move must keep it.
    Invoke-Psql 'timesloth' "UPDATE memberships SET user_sub = 'sub-luca', display_name = 'Luca' WHERE email = 'luca@third.local';"
    Assert-Refused 'inviting again somebody who is in' { & $tenantScript resend-invite @common -Email 'luca@third.local' -Yes }
    & $tenantScript set-role @common -Email 'LUCA@third.local' -Role Viewer -Yes
    Assert-Sql 'the role changed' "$where 'luca@third.local'" 'third Viewer sub-luca'
    & $tenantScript move-member @common -Email 'luca@third.local' -To second -Role Planner -Yes
    Assert-Sql 'the person moved, with their identity' "$where 'luca@third.local'" 'second Planner sub-luca'

    Assert-Refused 'demoting the last owner' { & $tenantScript set-role @common -Email 'owner@third.local' -Role Planner -Yes }
    Assert-Refused 'revoking the last owner' { & $tenantScript revoke @common -Email 'owner@third.local' -Yes }
    Assert-Refused 'moving the last owner away' { & $tenantScript move-member @common -Email 'owner@third.local' -To second -Role Viewer -Yes }

    & $tenantScript suspend third @common -Yes
    Assert-Sql 'the tenant is suspended' "SELECT status FROM control_plane.tenants WHERE code = 'third'" 'Suspended'
    & $tenantScript reactivate third @common -Yes
    Assert-Sql 'the tenant is active again' "SELECT status FROM control_plane.tenants WHERE code = 'third'" 'Active'

    & $tenantScript revoke @common -Email 'luca@third.local' -Yes
    Assert-Sql 'the person is in no tenant' "SELECT count(*) FROM memberships WHERE email = 'luca@third.local'" '0'
    Assert-Refused 'a person who is nowhere' { & $tenantScript revoke @common -Email 'luca@third.local' -Yes }

    & $tenantScript members @common
    & $tenantScript members third @common

    # The everyday commands run without the owner's password.
    $env:TIMESLOTH_OWNER_PASSWORD = $null
    & $tenantScript list @common

    Write-Host ''
    Write-Host 'Tenant commands: passed.' -ForegroundColor Green
}
finally {
    Remove-Item -LiteralPath $settingsFile -ErrorAction SilentlyContinue
    $env:TIMESLOTH_OWNER_PASSWORD = $null
    $env:TIMESLOTH_APP_PASSWORD = $null
    if ($Keep) {
        Write-Host "Container $container kept on port $HostPort (superuser password: $superPassword)."
    }
    else {
        Invoke-Native { & docker rm -f $container } | Out-Null
    }
}
