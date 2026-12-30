<#
.SYNOPSIS
    Manages the TimeSloth tenants and who may enter them, from a workstation.

.DESCRIPTION
    Runs TimeSloth.Ops against the deployed database. Zitadel is not involved: it
    only says who a person is, and the tenant comes from their membership (ADR-0040).

    Every change first says what it is about to do and asks for confirmation. Nothing
    is written before that.

      configure                             where the database is (once)
      list                                  every tenant with its statistics
      members      [<code>]                 who is in a tenant, or in all of them
      create       <code> -Name <name> [-OwnerEmail <email>] [-MaxMembers <n>]
      set-limit    <code> -MaxMembers <n>   how many people it may hold (5 by default)
      suspend      <code>                   members are refused, data stays
      reactivate   <code>
      invite       <code> -Email <email> -Role <role>
      resend-invite -Email <email>          mails the invitation again
      set-role     -Email <email> -Role <role>
      revoke       -Email <email>
      move-member  -Email <email> -To <code> -Role <role>

    A person is in one tenant only, so the commands about a person take the address
    and find the tenant themselves. Roles: Viewer, Planner, Owner.

    A seat is a member or a pending invite, whatever the role. Lowering the limit removes
    nobody: it only stops new invites.

    Invitations are mailed by the worker (ADR-0041), usually within a minute: 'members'
    says whether the mail has left. No mail setting is needed here.

    Passwords are prompted for, or read from TIMESLOTH_APP_PASSWORD and
    TIMESLOTH_OWNER_PASSWORD when set. Only create, set-limit, suspend and reactivate need the
    owner's. They reach TimeSloth.Ops through environment variables of this process,
    never on a command line, and 'configure' does not save them.

.PARAMETER SettingsFile
    Where 'configure' keeps the connection settings (no password in it).

.PARAMETER Yes
    Skips the confirmation, for scripts.

.EXAMPLE
    .\deploy\tenants\tenant.ps1 configure -DbHost 51.159.0.1 -Port 12345 -CaCertPath C:\secrets\timesloth-db.pem

.EXAMPLE
    .\deploy\tenants\tenant.ps1 create acme -Name 'Acme S.p.A.' -OwnerEmail anna@acme.it

.EXAMPLE
    .\deploy\tenants\tenant.ps1 move-member -Email luca@acme.it -To beta -Role Planner
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('configure', 'list', 'members', 'create', 'set-limit', 'suspend', 'reactivate', 'invite', 'resend-invite', 'set-role', 'revoke', 'move-member')]
    [string] $Command,
    [Parameter(Position = 1)] [string] $Tenant,
    [string] $Name,
    [string] $OwnerEmail,
    [string] $Email,
    [ValidateSet('Viewer', 'Planner', 'Owner')] [string] $Role,
    [string] $To,
    [ValidateRange(1, 10000)] [int] $MaxMembers,
    [switch] $Yes,

    # configure
    [string] $DbHost,
    [int] $Port = 5432,
    [string] $Database = 'timesloth',
    [string] $OwnerUser = 'timesloth_owner',
    [string] $AppUser = 'timesloth_app',
    [string] $CaCertPath,
    [ValidateSet('VerifyFull', 'VerifyCA', 'Require', 'Disable')] [string] $SslMode = 'VerifyFull',
    [switch] $AllowPlaintext,

    [string] $SettingsFile = (Join-Path $env:LOCALAPPDATA 'TimeSloth\database.json')
)

$ErrorActionPreference = 'Stop'

# -- configure ----------------------------------------------------------------

if ($Command -eq 'configure') {
    if (-not $DbHost) { throw 'configure needs -DbHost (and usually -Port and -CaCertPath).' }
    if ($SslMode -in 'VerifyFull', 'VerifyCA') {
        if (-not $CaCertPath) { throw "-CaCertPath is required with -SslMode $SslMode." }
        if (-not (Test-Path -LiteralPath $CaCertPath)) { throw "Certificate not found: $CaCertPath" }
        $CaCertPath = (Resolve-Path -LiteralPath $CaCertPath).Path
    }
    if ($SslMode -eq 'Disable' -and -not $AllowPlaintext) {
        throw '-SslMode Disable sends credentials in clear text; it needs -AllowPlaintext (local rehearsal only).'
    }

    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $SettingsFile) | Out-Null
    [ordered]@{
        DbHost = $DbHost; Port = $Port; Database = $Database; SslMode = $SslMode
        CaCertPath = $CaCertPath; OwnerUser = $OwnerUser; AppUser = $AppUser
    } | ConvertTo-Json | Out-File -LiteralPath $SettingsFile -Encoding utf8
    Write-Host "Saved to $SettingsFile (no password in it). Try: tenant.ps1 list" -ForegroundColor Green
    return
}

# -- Arguments ----------------------------------------------------------------

$needs = @{
    'create'      = 'Tenant', 'Name'
    'set-limit'   = 'Tenant', 'MaxMembers'
    'suspend'     = @('Tenant')
    'reactivate'  = @('Tenant')
    'invite'      = 'Tenant', 'Email', 'Role'
    'resend-invite' = @('Email')
    'set-role'    = 'Email', 'Role'
    'revoke'      = @('Email')
    'move-member' = 'Email', 'To', 'Role'
}
$missing = @($needs[$Command] | Where-Object { $_ -and -not (Get-Variable -Name $_ -ValueOnly) })
if ($missing) {
    throw "'$Command' needs $(($missing | ForEach-Object { if ($_ -eq 'Tenant') { 'the tenant code' } else { "-$_" } }) -join ', '). See: Get-Help $PSCommandPath"
}
# The person's tenant is found from the address: a code here would be ignored, and
# ignoring what somebody typed is how the wrong person gets changed.
if ($Tenant -and $Command -in 'list', 'resend-invite', 'set-role', 'revoke', 'move-member') {
    throw "'$Command' takes no tenant code ('$Tenant'). See: Get-Help $PSCommandPath"
}

if (-not (Test-Path -LiteralPath $SettingsFile)) {
    throw "No connection settings in $SettingsFile. Run first: tenant.ps1 configure -DbHost <host> -Port <port> -CaCertPath <pem>"
}
$connection = Get-Content -LiteralPath $SettingsFile -Raw | ConvertFrom-Json

$opsCommand = switch ($Command) {
    'list' { 'list-tenants' }
    'create' { 'create-tenant' }
    'suspend' { 'suspend-tenant' }
    'reactivate' { 'reactivate-tenant' }
    default { $Command }
}
$arguments = @($opsCommand)
foreach ($pair in @(@('--tenant', $Tenant), @('--name', $Name), @('--owner-email', $OwnerEmail),
        @('--email', $Email), @('--to', $To), @('--role', $Role),
        @('--max-members', $(if ($MaxMembers) { "$MaxMembers" })))) {
    if ($pair[1]) { $arguments += $pair }
}
$needsOwner = $Command -in 'create', 'set-limit', 'suspend', 'reactivate'

# Same helpers as deploy/db/first-deploy.ps1, for the same reasons.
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

# -- Build TimeSloth.Ops, only when its sources changed -------------------------

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$opsOut = Join-Path ([IO.Path]::GetTempPath()) 'timesloth-ops-tenants'
$opsDll = Join-Path $opsOut 'TimeSloth.Ops.dll'
$stamp = Join-Path $opsOut 'published.txt'

$newest = Get-ChildItem -Path (Join-Path $repoRoot 'src') -Directory -Filter 'TimeSloth.*' |
    Get-ChildItem -Recurse -File -Include '*.cs', '*.csproj' |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    Measure-Object -Property LastWriteTimeUtc -Maximum
if (-not (Test-Path -LiteralPath $stamp) -or (Get-Item -LiteralPath $stamp).LastWriteTimeUtc -lt $newest.Maximum) {
    Write-Host 'Building TimeSloth.Ops ...' -ForegroundColor Cyan
    $started = Get-Date
    Invoke-Native { & dotnet publish (Join-Path $repoRoot 'src\TimeSloth.Ops\TimeSloth.Ops.csproj') -c Release -o $opsOut --nologo -v quiet }
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }
    # Dated at the start: a source saved while it was building is newer than this.
    Set-Content -LiteralPath $stamp -Value $repoRoot
    (Get-Item -LiteralPath $stamp).LastWriteTime = $started
}

# -- Run ------------------------------------------------------------------------

$settings = [ordered]@{
    'Db__Host'               = $connection.DbHost
    'Db__Port'               = "$($connection.Port)"
    'Db__Database'           = $connection.Database
    'Db__SslMode'            = $connection.SslMode
    'Db__RootCertificate'    = $connection.CaCertPath
    'Tenancy__AppDbRole'     = $connection.AppUser
    'Tenancy__AppDbPassword' = Get-Secret 'TIMESLOTH_APP_PASSWORD' "Password of $($connection.AppUser)"
    'DOTNET_ENVIRONMENT'     = 'Production'
}
if ($needsOwner) {
    $settings['Db__OwnerUser'] = $connection.OwnerUser
    $settings['Db__OwnerPassword'] = Get-Secret 'TIMESLOTH_OWNER_PASSWORD' "Password of $($connection.OwnerUser)"
}

try {
    foreach ($key in $settings.Keys) { [Environment]::SetEnvironmentVariable($key, $settings[$key], 'Process') }

    Write-Host "$($connection.DbHost):$($connection.Port)/$($connection.Database)" -ForegroundColor DarkGray
    if ($Yes) { $arguments += '--yes', 'true' }
    Invoke-Native { & dotnet $opsDll @arguments }

    # 3: every check passed, and the change waits for a yes.
    if ($LASTEXITCODE -eq 3) {
        # Locking a whole customer out takes its code, not a reflex.
        $expected = if ($Command -eq 'suspend') { $Tenant } else { 'yes' }
        $answer = Read-Host "Type $expected to continue"
        if ($answer -ne $expected) { Write-Host 'Stopped. Nothing was written.'; return }
        $arguments += '--yes', 'true'
        Invoke-Native { & dotnet $opsDll @arguments }
    }
    if ($LASTEXITCODE -ne 0) { throw "'$Command' was not carried out (exit $LASTEXITCODE)." }
}
finally {
    foreach ($key in $settings.Keys) { [Environment]::SetEnvironmentVariable($key, $null, 'Process') }
}
