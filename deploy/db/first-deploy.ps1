<#
.SYNOPSIS
    First deploy of the TimeSloth application database on a managed PostgreSQL
    (Scaleway): grants, migrations, verification, tenant, first owner, demo data.

.DESCRIPTION
    Drives TimeSloth.Ops one command at a time and stops at the first failure.
    Every step is idempotent, so after fixing a failure the script is simply run
    again from the top.

      1. preflight        read-only checks; nothing is written before they pass
      2. grant            DML privileges of the application role (before migrating)
      3. migrate          control plane + domain, as the owner
      4. verify           RLS on every tenant table, the application role's privileges
      5. register-tenant  the tenant row, mapped to -OrganizationId
      6. invite-owner     a pending Owner invite for -OwnerEmail
      7. seed-demo        demo dataset, written as the application role under RLS
      8. smoke            the isolation as the application role sees it

    Prerequisites, done once on the Scaleway console:
      - PostgreSQL 15 or later (17 recommended)
      - logical database 'timesloth'
      - user 'timesloth_owner', permission All on 'timesloth' (not admin)
      - user 'timesloth_app', permission Read/Write on 'timesloth' (not admin)
      - the instance ACL allows this machine's public IP
      - the instance TLS certificate downloaded (-CaCertPath)

    Passwords are read from TIMESLOTH_OWNER_PASSWORD and TIMESLOTH_APP_PASSWORD, or
    prompted for when absent. They are handed to TimeSloth.Ops through environment
    variables of this process only, never on a command line.

.PARAMETER DbHost
    Host or IP of the instance endpoint.

.PARAMETER Port
    Port of the instance endpoint (Scaleway public endpoints are not on 5432).

.PARAMETER CaCertPath
    The instance certificate (PEM). Required for VerifyFull and VerifyCA.

.PARAMETER SslMode
    VerifyFull (default) checks the certificate and the host name. If the
    certificate does not name the endpoint you connect to, VerifyCA still checks it
    was issued for the instance.

.PARAMETER OrganizationId
    The identity organization the tenant is mapped to. Before Zitadel exists this
    is a placeholder (the default); once it does, run the script again with the
    real organization id and -RelinkFrom set to the placeholder (ADR-0029: the
    organization id is a lookup key, never the tenant id, and no tenant data
    changes when it moves).

.PARAMETER RelinkFrom
    Re-points the tenant currently mapped to this organization id at
    -OrganizationId, before step 5. Idempotent: once -OrganizationId is mapped it
    writes nothing. provision-identity.ps1 prints the command line to use.

.PARAMETER SkipDemoData
    Skips the demo dataset. The Owner invite is written regardless: without it the
    tenant is fail-close for everybody.

.PARAMETER PreflightOnly
    Runs only the read-only checks.

.PARAMETER Force
    Does not ask for confirmation before writing.

.PARAMETER AllowPlaintext
    Accepts an unencrypted connection. For the local rehearsal only.

.EXAMPLE
    $env:TIMESLOTH_OWNER_PASSWORD = '...'
    $env:TIMESLOTH_APP_PASSWORD   = '...'
    .\deploy\db\first-deploy.ps1 -DbHost 51.159.0.1 -Port 12345 `
        -CaCertPath C:\secrets\timesloth-db.pem -OwnerEmail owner@example.com -PreflightOnly
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $DbHost,
    [int] $Port = 5432,
    [string] $Database = 'timesloth',
    [string] $OwnerUser = 'timesloth_owner',
    [string] $AppUser = 'timesloth_app',
    [string] $CaCertPath,
    [ValidateSet('VerifyFull', 'VerifyCA', 'Require', 'Disable')] [string] $SslMode = 'VerifyFull',
    [Parameter(Mandatory = $true)] [string] $OwnerEmail,
    [string] $TenantName = 'TimeSloth',
    [string] $OrganizationId = 'pending-zitadel-org',
    [string] $RelinkFrom,
    [switch] $SkipDemoData,
    [switch] $PreflightOnly,
    [switch] $Force,
    [switch] $AllowPlaintext
)

$ErrorActionPreference = 'Stop'

# -- Arguments ----------------------------------------------------------------

if ($SslMode -in 'VerifyFull', 'VerifyCA') {
    if (-not $CaCertPath) { throw "-CaCertPath is required with -SslMode $SslMode." }
    if (-not (Test-Path -LiteralPath $CaCertPath)) { throw "Certificate not found: $CaCertPath" }
    $CaCertPath = (Resolve-Path -LiteralPath $CaCertPath).Path
}
if ($SslMode -eq 'Disable' -and -not $AllowPlaintext) {
    throw "-SslMode Disable sends credentials in clear text; it needs -AllowPlaintext (local rehearsal only)."
}

# Windows PowerShell 5.1 turns any stderr line of a native command into a
# terminating error under 'Stop' once output is redirected. Native calls therefore
# run under 'Continue', stream their output, and are judged by exit code alone.
function Invoke-Native([scriptblock] $Block) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Block 2>&1 | ForEach-Object { "$_" } | Out-Host }
    finally { $ErrorActionPreference = $previous }
}

function Get-Secret([string] $EnvName, [string] $Prompt) {
    $value = [Environment]::GetEnvironmentVariable($EnvName, 'Process')
    if ($value) { return $value }
    $secure = Read-Host -Prompt $Prompt -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

$ownerPassword = Get-Secret 'TIMESLOTH_OWNER_PASSWORD' "Password of $OwnerUser"
$appPassword = Get-Secret 'TIMESLOTH_APP_PASSWORD' "Password of $AppUser"

# -- Build TimeSloth.Ops once -------------------------------------------------

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$opsOut = Join-Path ([IO.Path]::GetTempPath()) 'timesloth-ops'

Write-Host "Publishing TimeSloth.Ops to $opsOut ..." -ForegroundColor Cyan
Invoke-Native { & dotnet publish (Join-Path $repoRoot 'src\TimeSloth.Ops\TimeSloth.Ops.csproj') -c Release -o $opsOut --nologo -v quiet }
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }
$opsDll = Join-Path $opsOut 'TimeSloth.Ops.dll'

# -- Settings for TimeSloth.Ops, scoped to this process -----------------------

$settings = [ordered]@{
    'Db__Host'               = $DbHost
    'Db__Port'               = "$Port"
    'Db__Database'           = $Database
    'Db__OwnerUser'          = $OwnerUser
    'Db__OwnerPassword'      = $ownerPassword
    'Db__SslMode'            = $SslMode
    'Db__RootCertificate'    = $CaCertPath
    'Tenancy__AppDbRole'     = $AppUser
    'Tenancy__AppDbPassword' = $appPassword
    'DOTNET_ENVIRONMENT'     = 'Production'
}

function Invoke-Ops([string] $Title, [string[]] $Arguments) {
    Write-Host ''
    Write-Host "### $Title" -ForegroundColor Cyan
    Invoke-Native { & dotnet $opsDll @Arguments }
    if ($LASTEXITCODE -ne 0) {
        throw "Step '$Title' failed (exit $LASTEXITCODE). Nothing after it was run; fix it and run the script again."
    }
}

try {
    foreach ($key in $settings.Keys) { [Environment]::SetEnvironmentVariable($key, $settings[$key], 'Process') }

    $plaintext = if ($AllowPlaintext) { 'true' } else { 'false' }
    Invoke-Ops '1/8 Preflight' @('preflight', '--allow-plaintext', $plaintext)

    if ($PreflightOnly) {
        Write-Host ''
        Write-Host 'Preflight passed. Nothing was written.' -ForegroundColor Green
        return
    }

    if (-not $Force) {
        Write-Host ''
        $answer = Read-Host "Write grants, schema, tenant '$TenantName' and $(if ($SkipDemoData) { 'NO demo data' } else { 'demo data' }) to $($DbHost):$($Port)/$($Database)? Type yes to continue"
        if ($answer -ne 'yes') { Write-Host 'Stopped. Nothing was written.'; return }
    }

    Invoke-Ops '2/8 Grants' @('grant')
    Invoke-Ops '3/8 Migrations' @('migrate')
    Invoke-Ops '4/8 Verification' @('verify')
    if ($RelinkFrom) {
        Invoke-Ops '5/8 Tenant relink' @('relink-tenant', '--from-org', $RelinkFrom, '--to-org', $OrganizationId)
    }
    Invoke-Ops '5/8 Tenant' @('register-tenant', '--org-id', $OrganizationId, '--name', $TenantName)
    Invoke-Ops '6/8 Owner invite' @('invite-owner', '--org-id', $OrganizationId, '--email', $OwnerEmail)

    if ($SkipDemoData) { Write-Host ''; Write-Host '### 7/8 Demo data: skipped' -ForegroundColor Cyan }
    else { Invoke-Ops '7/8 Demo data' @('seed-demo', '--org-id', $OrganizationId) }

    $expectDemo = if ($SkipDemoData) { 'false' } else { 'true' }
    Invoke-Ops '8/8 Smoke test' @('smoke', '--org-id', $OrganizationId, '--expect-demo-data', $expectDemo)

    Write-Host ''
    Write-Host "Done. Tenant '$TenantName' is mapped to organization '$OrganizationId'." -ForegroundColor Green
    Write-Host "$OwnerEmail holds a pending Owner invite, claimed at their first sign-in."
    if ($OrganizationId -eq 'pending-zitadel-org') {
        Write-Host 'Once the Zitadel organization exists, run this script again with'
        Write-Host "  -OrganizationId <zitadel org id> -RelinkFrom $OrganizationId"
    }
}
finally {
    foreach ($key in $settings.Keys) { [Environment]::SetEnvironmentVariable($key, $null, 'Process') }
}
