<#
.SYNOPSIS
    Rehearses first-setup.ps1 against a throwaway PostgreSQL shaped like the
    managed instance, then serves Zitadel the way the Serverless Container will.

.DESCRIPTION
    The dev stack runs Zitadel with the 'postgres' SUPERUSER as both its user and
    its admin, so it proves nothing about a managed database. Here:

      - database 'zitadel' owned by the platform superuser, user 'zitadel'
        NOSUPERUSER with ALL on the database and on schema public ("All");
      - first-setup.ps1 runs init + setup exactly as it will against Scaleway;
      - a container serves with 'start-from-setup', as the Serverless Container
        will, and is checked: ready, no token in its logs, the provisioning token
        works and belongs to org 'timesloth', the issuer is the external domain,
        Login V2 is not required (the Console keeps a working login);
      - first-setup.ps1 runs a second time and must write no new token.

    Everything is removed at the end unless -Keep is given.
#>
[CmdletBinding()]
param(
    [string] $PostgresImage = 'postgres:17',
    [string] $ZitadelImage = 'ghcr.io/zitadel/zitadel:v4.15.0',
    [int] $HostPort = 58080,
    [switch] $Keep
)

$ErrorActionPreference = 'Stop'

$network = 'timesloth-zitadel-rehearsal'
$pg = 'timesloth-zitadel-rehearsal-pg'
$zitadel = 'timesloth-zitadel-rehearsal'
$superPassword = [guid]::NewGuid().ToString('N')
$dbPassword = [guid]::NewGuid().ToString('N')
$masterKey = [guid]::NewGuid().ToString('N')   # 32 hex characters
$patDir = Join-Path ([IO.Path]::GetTempPath()) ('timesloth-zitadel-rehearsal-' + [guid]::NewGuid().ToString('N').Substring(0, 8))

function Invoke-Native([scriptblock] $Block) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Block 2>&1 | ForEach-Object { "$_" } }
    finally { $ErrorActionPreference = $previous }
}

function Invoke-Psql([string] $Db, [string] $Sql) {
    Invoke-Native { $Sql | & docker exec -i -e PGPASSWORD=$superPassword $pg psql -v ON_ERROR_STOP=1 -q -U postgres -d $Db } | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "psql failed on $Db (exit $LASTEXITCODE)." }
}

$failures = New-Object System.Collections.Generic.List[string]
function Check([bool] $Condition, [string] $Ok, [string] $Fail) {
    if ($Condition) { Write-Host "  OK   $Ok" -ForegroundColor Green }
    else { Write-Host "  FAIL $Fail" -ForegroundColor Red; $failures.Add($Fail) }
}

Invoke-Native { & docker info } | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Docker is not running.' }

Invoke-Native { & docker rm -f $zitadel $pg } | Out-Null
Invoke-Native { & docker network rm $network } | Out-Null

try {
    Write-Host "Starting $PostgresImage ..." -ForegroundColor Cyan
    Invoke-Native { & docker network create $network } | Out-Null
    Invoke-Native { & docker run -d --name $pg --network $network -e POSTGRES_PASSWORD=$superPassword $PostgresImage } | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'docker run (postgres) failed.' }

    $ready = $false
    for ($i = 0; $i -lt 60 -and -not $ready; $i++) {
        Start-Sleep -Seconds 1
        Invoke-Native { & docker exec $pg pg_isready -U postgres -h 127.0.0.1 } | Out-Null
        $ready = ($LASTEXITCODE -eq 0)
    }
    if (-not $ready) { throw 'PostgreSQL did not become ready.' }
    Start-Sleep -Seconds 3   # the entrypoint restarts the server once after init

    Write-Host 'Provisioning database and user like the managed console does ...' -ForegroundColor Cyan
    Invoke-Psql 'postgres' @"
CREATE ROLE zitadel LOGIN PASSWORD '$dbPassword' NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB;
CREATE DATABASE zitadel;
GRANT ALL ON DATABASE zitadel TO zitadel;
"@
    Invoke-Psql 'zitadel' 'GRANT ALL ON SCHEMA public TO zitadel;'

    $env:TIMESLOTH_ZITADEL_DB_PASSWORD = $dbPassword
    $env:TIMESLOTH_ZITADEL_MASTERKEY = $masterKey
    $env:TIMESLOTH_ZITADEL_ADMIN_PASSWORD = 'Rehearsal-' + [guid]::NewGuid().ToString('N').Substring(0, 10) + 'Aa1!'

    $setupArgs = @{
        DbHost = $pg; Port = 5432; DbSslMode = 'disable'; DockerNetwork = $network
        ExternalDomain = 'localhost'; ExternalPort = $HostPort; Insecure = $true
        AdminEmail = 'admin@rehearsal.local'; PatOutDir = $patDir; ZitadelImage = $ZitadelImage; Force = $true
    }
    & (Join-Path $PSScriptRoot 'first-setup.ps1') @setupArgs

    Write-Host ''
    Write-Host 'Serving with start-from-setup, as the Serverless Container will ...' -ForegroundColor Cyan
    $env:ZITADEL_MASTERKEY = $masterKey
    $env:ZITADEL_DATABASE_POSTGRES_USER_PASSWORD = $dbPassword
    Invoke-Native {
        & docker run -d --name $zitadel --network $network -p "${HostPort}:8080" `
            -e ZITADEL_MASTERKEY -e ZITADEL_DATABASE_POSTGRES_USER_PASSWORD `
            -e "ZITADEL_DATABASE_POSTGRES_HOST=$pg" -e ZITADEL_DATABASE_POSTGRES_PORT=5432 `
            -e ZITADEL_DATABASE_POSTGRES_DATABASE=zitadel -e ZITADEL_DATABASE_POSTGRES_USER_USERNAME=zitadel `
            -e ZITADEL_DATABASE_POSTGRES_USER_SSL_MODE=disable `
            -e ZITADEL_DATABASE_POSTGRES_MAXOPENCONNS=15 -e ZITADEL_DATABASE_POSTGRES_MAXIDLECONNS=5 `
            -e ZITADEL_EXTERNALDOMAIN=localhost -e "ZITADEL_EXTERNALPORT=$HostPort" -e ZITADEL_EXTERNALSECURE=false `
            -e ZITADEL_TLS_ENABLED=false -e ZITADEL_DEFAULTINSTANCE_FEATURES_LOGINV2_REQUIRED=false `
            $ZitadelImage start-from-setup --masterkeyFromEnv --tlsMode disabled
    } | Out-Null
    $env:ZITADEL_MASTERKEY = $null
    $env:ZITADEL_DATABASE_POSTGRES_USER_PASSWORD = $null

    $base = "http://localhost:$HostPort"
    $ready = $false
    for ($i = 0; $i -lt 90 -and -not $ready; $i++) {
        Start-Sleep -Seconds 2
        try { $ready = ((Invoke-WebRequest -UseBasicParsing "$base/debug/ready" -TimeoutSec 3).StatusCode -eq 200) } catch { }
    }

    Write-Host ''
    Write-Host '== Checks'
    Check $ready 'Serving container is ready' 'Serving container never became ready.'

    $logs = Invoke-Native { & docker logs $zitadel }
    Check (@($logs | Where-Object { $_ -match '^eyJ' }).Count -eq 0) 'No token in the serving container''s logs' 'A token appears in the serving container''s logs.'

    $patFile = Join-Path $patDir 'pat.txt'
    Check (Test-Path -LiteralPath $patFile) 'Provisioning token written to a local file' 'No provisioning token file.'
    if (Test-Path -LiteralPath $patFile) {
        $headers = @{ Authorization = 'Bearer ' + (Get-Content -LiteralPath $patFile -Raw).Trim() }
        # /debug/ready answers before the APIs do: setup ran with
        # --init-projections=false, so the first minutes answer 503 while the
        # serving container fills the projections. Wait that out, briefly.
        for ($i = 0; $i -lt 30; $i++) {
            try { Invoke-RestMethod -Uri "$base/auth/v1/users/me" -Headers $headers | Out-Null; break }
            catch { Start-Sleep -Seconds 2 }
        }
        try {
            $me = Invoke-RestMethod -Uri "$base/auth/v1/users/me" -Headers $headers
            Check ($me.user.userName -eq 'provisioner') "Token authenticates as $($me.user.userName)" "Token authenticates as $($me.user.userName)."
            $org = Invoke-RestMethod -Uri "$base/management/v1/orgs/me" -Headers $headers
            Check ($org.org.name -eq 'timesloth') "Organization $($org.org.name)" "Organization is $($org.org.name)."
            $features = Invoke-RestMethod -Uri "$base/v2/features/instance" -Headers $headers
            Check ($features.loginV2.required -ne $true) 'Login V2 not required (the Console keeps a working login)' 'Login V2 is required: the Console would redirect to a login app that is not deployed.'
        }
        catch { Check $false '' "Calling Zitadel with the token failed: $($_.Exception.Message)" }
    }

    try {
        $discovery = Invoke-RestMethod -Uri "$base/.well-known/openid-configuration"
        Check ($discovery.issuer -eq $base) "Issuer $($discovery.issuer)" "Issuer is $($discovery.issuer), expected $base."
    }
    catch { Check $false '' "OIDC discovery failed: $($_.Exception.Message)" }

    if (Test-Path -LiteralPath $patFile) {
        Write-Host ''
        Write-Host 'Provisioning TimeSloth inside it (provision-identity, twice) ...' -ForegroundColor Cyan
        $identityDir = Join-Path $patDir 'identity'
        $provisionArgs = @{ PatFile = $patFile; Issuer = $base; AppOrigin = 'http://localhost:5173'; OutDir = $identityDir; AllowHttp = $true }
        & (Join-Path $PSScriptRoot 'provision-identity.ps1') @provisionArgs

        $tokenFile = Join-Path $identityDir 'login-client-token.txt'
        Check (Test-Path -LiteralPath $tokenFile) 'Login client token written' 'No login client token file.'
        $firstToken = if (Test-Path -LiteralPath $tokenFile) { (Get-Content -LiteralPath $tokenFile -Raw).Trim() } else { '' }
        try {
            $login = Invoke-RestMethod -Uri "$base/auth/v1/users/me" -Headers @{ Authorization = "Bearer $firstToken" }
            Check ($login.user.userName -eq 'login-client') 'Login client token authenticates as login-client' "Login client token authenticates as $($login.user.userName)."
        }
        catch { Check $false '' "Login client token does not authenticate: $($_.Exception.Message)" }

        $identity = Get-Content -LiteralPath (Join-Path $identityDir 'identity.json') -Raw | ConvertFrom-Json
        Check ($identity.OrganizationId -eq $org.org.id) "identity.json names organization $($identity.OrganizationId)" 'identity.json names the wrong organization.'
        Check ((Get-Content -LiteralPath (Join-Path $identityDir 'spa.env') -Raw) -match "VITE_OIDC_CLIENT_ID=$($identity.SpaClientId)") 'spa.env carries the SPA client id' 'spa.env does not carry the SPA client id.'

        & (Join-Path $PSScriptRoot 'provision-identity.ps1') @provisionArgs
        $secondToken = (Get-Content -LiteralPath $tokenFile -Raw).Trim()
        Check ($secondToken -eq $firstToken) 'Second provision-identity reused the token on file' 'Second provision-identity minted a new token.'
        $again = Get-Content -LiteralPath (Join-Path $identityDir 'identity.json') -Raw | ConvertFrom-Json
        Check ($again.ProjectId -eq $identity.ProjectId -and $again.SpaClientId -eq $identity.SpaClientId) 'Second run converged on the same project and applications' 'Second run created a different project or application.'
    }

    Write-Host ''
    Write-Host 'Running first-setup a second time (must write no new token) ...' -ForegroundColor Cyan
    Remove-Item -LiteralPath $patFile -Force -ErrorAction SilentlyContinue
    & (Join-Path $PSScriptRoot 'first-setup.ps1') @setupArgs
    Check (-not (Test-Path -LiteralPath $patFile)) 'Second run wrote no new token' 'Second run wrote a new token: the first instance was created twice.'

    Write-Host ''
    if ($failures.Count -gt 0) { throw "Rehearsal FAILED: $($failures.Count) check(s)." }
    Write-Host 'Rehearsal passed.' -ForegroundColor Green
}
finally {
    foreach ($name in 'TIMESLOTH_ZITADEL_DB_PASSWORD', 'TIMESLOTH_ZITADEL_MASTERKEY', 'TIMESLOTH_ZITADEL_ADMIN_PASSWORD') {
        [Environment]::SetEnvironmentVariable($name, $null, 'Process')
    }
    if (Test-Path -LiteralPath $patDir) { Remove-Item -LiteralPath $patDir -Recurse -Force -ErrorAction SilentlyContinue }
    if ($Keep) {
        Write-Host "Kept: $zitadel on http://localhost:$HostPort, $pg on network $network."
    }
    else {
        Invoke-Native { & docker rm -f $zitadel $pg } | Out-Null
        Invoke-Native { & docker network rm $network } | Out-Null
    }
}
