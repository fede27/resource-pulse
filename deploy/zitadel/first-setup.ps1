<#
.SYNOPSIS
    One-time initialisation of a production Zitadel on a managed PostgreSQL:
    schema (init) and first instance (setup), run from this machine in Docker.

.DESCRIPTION
    Why from here and not from the container that will serve Zitadel:

      - 'zitadel start-from-init' tries to CREATE DATABASE even when the database
        exists, and a managed Postgres refuses it (permission denied, 42501). The
        'init zitadel' sub-command assumes database and user exist, which is the
        managed case exactly.
      - Without a file to write to, the first-instance setup PRINTS the
        provisioning machine user's token to stdout. In a Serverless Container
        that is the platform's log store, and the token is an instance
        administrator. Run here, it lands in a local file you then move to a
        secret store.

    After this, the container runs 'start-from-setup' (which applies later
    migrations on upgrades, and never re-creates the first instance) with the
    same database settings, the same masterkey and the same external domain.

    Both steps are idempotent: 'init zitadel' verifies what exists, and 'setup'
    creates the first instance only if there is none - so a second run writes no
    new token, and the script says so.

    Secrets come from environment variables of this process and reach Docker as
    '-e NAME' without a value, so they never appear on a command line:
      TIMESLOTH_ZITADEL_DB_PASSWORD   password of the 'zitadel' database user
      TIMESLOTH_ZITADEL_MASTERKEY     exactly 32 characters; see -NewMasterKey
      TIMESLOTH_ZITADEL_ADMIN_PASSWORD optional; generated and printed once when absent

.PARAMETER NewMasterKey
    Prints a new random 32-character masterkey and exits. Store it in Secret
    Manager BEFORE running the setup: the container needs the same value, and a
    lost masterkey makes every encrypted secret in Zitadel unreadable.

.PARAMETER DbHost
    Host or IP of the instance endpoint.

.PARAMETER DbSslMode
    disable | require | verify-ca | verify-full. verify-* needs -CaCertPath.

.PARAMETER ExternalDomain
    The public host name of Zitadel. It becomes the ISSUER of every token:
    changing it later invalidates all of them. It must equal the container's.

.PARAMETER PatOutDir
    Where the provisioning token is written (pat.txt). Must be outside the
    repository. Move the token to a secret store and delete the file.

.PARAMETER PatValidDays
    Lifetime of the provisioning token. It is needed only for provisioning.

.PARAMETER DockerNetwork
    For the local rehearsal: the Docker network the database container is on.

.PARAMETER Insecure
    External scheme http instead of https. For the local rehearsal only.

.EXAMPLE
    .\deploy\zitadel\first-setup.ps1 -NewMasterKey

.EXAMPLE
    $env:TIMESLOTH_ZITADEL_DB_PASSWORD = '...'
    $env:TIMESLOTH_ZITADEL_MASTERKEY   = '...'
    .\deploy\zitadel\first-setup.ps1 -DbHost 51.159.0.1 -Port 12345 `
        -AdminEmail you@example.com -PatOutDir C:\secrets\timesloth
#>
[CmdletBinding(DefaultParameterSetName = 'Setup')]
param(
    [Parameter(ParameterSetName = 'Key', Mandatory = $true)] [switch] $NewMasterKey,

    [Parameter(ParameterSetName = 'Setup', Mandatory = $true)] [string] $DbHost,
    [Parameter(ParameterSetName = 'Setup')] [int] $Port = 5432,
    [Parameter(ParameterSetName = 'Setup')] [string] $Database = 'zitadel',
    [Parameter(ParameterSetName = 'Setup')] [string] $DbUser = 'zitadel',
    [Parameter(ParameterSetName = 'Setup')] [ValidateSet('disable', 'require', 'verify-ca', 'verify-full')] [string] $DbSslMode = 'require',
    [Parameter(ParameterSetName = 'Setup')] [string] $CaCertPath,
    [Parameter(ParameterSetName = 'Setup')] [string] $ExternalDomain = 'auth.timesloth.it',
    [Parameter(ParameterSetName = 'Setup')] [int] $ExternalPort = 443,
    [Parameter(ParameterSetName = 'Setup')] [string] $OrgName = 'timesloth',
    [Parameter(ParameterSetName = 'Setup', Mandatory = $true)] [string] $AdminEmail,
    [Parameter(ParameterSetName = 'Setup')] [string] $AdminUsername = 'admin',
    [Parameter(ParameterSetName = 'Setup', Mandatory = $true)] [string] $PatOutDir,
    [Parameter(ParameterSetName = 'Setup')] [int] $PatValidDays = 30,
    [Parameter(ParameterSetName = 'Setup')] [string] $ZitadelImage = 'ghcr.io/zitadel/zitadel:v4.15.0',
    [Parameter(ParameterSetName = 'Setup')] [string] $DockerNetwork,
    [Parameter(ParameterSetName = 'Setup')] [switch] $Insecure,
    [Parameter(ParameterSetName = 'Setup')] [switch] $Force
)

$ErrorActionPreference = 'Stop'

function New-RandomString([int] $Length, [string] $Alphabet) {
    $bytes = New-Object byte[] $Length
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    -join ($bytes | ForEach-Object { $Alphabet[$_ % $Alphabet.Length] })
}

$alnum = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'

if ($NewMasterKey) {
    Write-Host (New-RandomString 32 $alnum)
    return
}

# -- Arguments ------------------------------------------------------------------

$masterKey = [Environment]::GetEnvironmentVariable('TIMESLOTH_ZITADEL_MASTERKEY', 'Process')
if (-not $masterKey -or $masterKey.Length -ne 32) {
    throw 'TIMESLOTH_ZITADEL_MASTERKEY must be set to exactly 32 characters (see -NewMasterKey).'
}
if (-not [Environment]::GetEnvironmentVariable('TIMESLOTH_ZITADEL_DB_PASSWORD', 'Process')) {
    throw 'TIMESLOTH_ZITADEL_DB_PASSWORD must be set.'
}
if ($DbSslMode -like 'verify-*') {
    if (-not $CaCertPath -or -not (Test-Path -LiteralPath $CaCertPath)) { throw "-CaCertPath is required with -DbSslMode $DbSslMode." }
    $CaCertPath = (Resolve-Path -LiteralPath $CaCertPath).Path
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
New-Item -ItemType Directory -Force -Path $PatOutDir | Out-Null
$PatOutDir = (Resolve-Path -LiteralPath $PatOutDir).Path
if ($PatOutDir.StartsWith($repoRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "-PatOutDir is inside the repository ($PatOutDir): the token is an instance administrator and must never be one 'git add' away."
}
$patFile = Join-Path $PatOutDir 'pat.txt'
if (Test-Path -LiteralPath $patFile) {
    throw "$patFile already exists. Move it to a secret store and delete it first."
}

$adminPassword = [Environment]::GetEnvironmentVariable('TIMESLOTH_ZITADEL_ADMIN_PASSWORD', 'Process')
$adminPasswordGenerated = $false
if (-not $adminPassword) {
    # Satisfies Zitadel's default policy: upper, lower, digit, symbol, length.
    $adminPassword = (New-RandomString 20 $alnum) + 'Aa1!'
    $adminPasswordGenerated = $true
}

# Windows PowerShell 5.1 turns any stderr line of a native command into a
# terminating error under 'Stop' once output is redirected. Native calls run
# under 'Continue' and are judged by exit code alone.
function Invoke-Native([scriptblock] $Block) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Block 2>&1 | ForEach-Object { "$_" } }
    finally { $ErrorActionPreference = $previous }
}

Invoke-Native { & docker info } | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Docker is not running.' }

# -- Settings --------------------------------------------------------------------

$secure = if ($Insecure) { 'false' } else { 'true' }

# Shared by init, setup AND the serving container: the database, the pool, the
# external identity. Pool sizes are explicit because the instance's connection
# budget is shared with the API and the worker.
$settings = [ordered]@{
    'ZITADEL_DATABASE_POSTGRES_HOST'                    = $DbHost
    'ZITADEL_DATABASE_POSTGRES_PORT'                    = "$Port"
    'ZITADEL_DATABASE_POSTGRES_DATABASE'                = $Database
    'ZITADEL_DATABASE_POSTGRES_USER_USERNAME'           = $DbUser
    'ZITADEL_DATABASE_POSTGRES_USER_SSL_MODE'           = $DbSslMode
    'ZITADEL_DATABASE_POSTGRES_MAXOPENCONNS'            = '15'
    'ZITADEL_DATABASE_POSTGRES_MAXIDLECONNS'            = '5'
    'ZITADEL_EXTERNALDOMAIN'                            = $ExternalDomain
    'ZITADEL_EXTERNALPORT'                              = "$ExternalPort"
    'ZITADEL_EXTERNALSECURE'                            = $secure
    'ZITADEL_TLS_ENABLED'                               = 'false'
    # Keep the hosted v1 login for the Console. Our own page is opted into per
    # APPLICATION (ADR-0031); a v2-required instance would send the Console to a
    # Login V2 app that is not deployed - a locked-out administrator.
    'ZITADEL_DEFAULTINSTANCE_FEATURES_LOGINV2_REQUIRED' = 'false'
}
if ($CaCertPath) { $settings['ZITADEL_DATABASE_POSTGRES_USER_SSL_ROOTCERT'] = '/certs/ca.pem' }

# Only for the runs from THIS machine, never for the serving container. Creating
# the first instance pushes hundreds of events in one transaction, and from a
# workstation every statement crosses the internet: the default 15s push timeout
# expired on the real instance (2026-11-16, '03_default_instance ... context
# deadline exceeded'), leaving a half-created instance behind.
$workstation = [ordered]@{
    'ZITADEL_EVENTSTORE_PUSHTIMEOUT' = '10m'
}

# Only the setup's first instance reads these.
$firstInstance = [ordered]@{
    'ZITADEL_FIRSTINSTANCE_ORG_NAME'                         = $OrgName
    'ZITADEL_FIRSTINSTANCE_ORG_HUMAN_USERNAME'               = $AdminUsername
    'ZITADEL_FIRSTINSTANCE_ORG_HUMAN_FIRSTNAME'              = 'TimeSloth'
    'ZITADEL_FIRSTINSTANCE_ORG_HUMAN_LASTNAME'               = 'Admin'
    'ZITADEL_FIRSTINSTANCE_ORG_HUMAN_EMAIL_ADDRESS'          = $AdminEmail
    'ZITADEL_FIRSTINSTANCE_ORG_HUMAN_EMAIL_VERIFIED'         = 'true'
    'ZITADEL_FIRSTINSTANCE_ORG_HUMAN_PASSWORDCHANGEREQUIRED' = 'true'
    'ZITADEL_FIRSTINSTANCE_ORG_MACHINE_MACHINE_USERNAME'     = 'provisioner'
    'ZITADEL_FIRSTINSTANCE_ORG_MACHINE_MACHINE_NAME'         = 'TimeSloth provisioner'
    'ZITADEL_FIRSTINSTANCE_ORG_MACHINE_PAT_EXPIRATIONDATE'   = (Get-Date).ToUniversalTime().AddDays($PatValidDays).ToString('yyyy-MM-ddTHH:mm:ssZ')
    'ZITADEL_FIRSTINSTANCE_PATPATH'                          = '/machinekey/pat.txt'
}

$secrets = [ordered]@{
    'ZITADEL_MASTERKEY'                              = $masterKey
    'ZITADEL_DATABASE_POSTGRES_USER_PASSWORD'        = [Environment]::GetEnvironmentVariable('TIMESLOTH_ZITADEL_DB_PASSWORD', 'Process')
    'ZITADEL_FIRSTINSTANCE_ORG_HUMAN_PASSWORD'       = $adminPassword
}

function DockerEnvArgs([System.Collections.IDictionary] $Map) {
    foreach ($key in $Map.Keys) { '-e'; $key }   # value taken from this process's environment
}

if (-not $Force) {
    $answer = Read-Host "Initialise Zitadel for https://$ExternalDomain on $DbHost`:$Port/$Database? Type yes to continue"
    if ($answer -ne 'yes') { Write-Host 'Stopped. Nothing was written.'; return }
}

$all = @($settings, $workstation, $firstInstance, $secrets)
try {
    foreach ($map in $all) { foreach ($key in $map.Keys) { [Environment]::SetEnvironmentVariable($key, $map[$key], 'Process') } }

    $common = @('run', '--rm')
    if ($DockerNetwork) { $common += @('--network', $DockerNetwork) }
    if ($CaCertPath) { $common += @('-v', "${CaCertPath}:/certs/ca.pem:ro") }

    Write-Host ''
    Write-Host '### 1/2 init zitadel (schema, against the existing database and user)' -ForegroundColor Cyan
    $initArgs = $common + (DockerEnvArgs $settings) + (DockerEnvArgs $workstation) + (DockerEnvArgs $secrets) + @($ZitadelImage, 'init', 'zitadel')
    Invoke-Native { & docker @initArgs } | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "init zitadel failed (exit $LASTEXITCODE)." }

    Write-Host ''
    Write-Host '### 2/2 setup (first instance, token written to a local file)' -ForegroundColor Cyan
    $setupArgs = $common + @('-v', "${PatOutDir}:/machinekey") +
        (DockerEnvArgs $settings) + (DockerEnvArgs $workstation) + (DockerEnvArgs $firstInstance) + (DockerEnvArgs $secrets) +
        # Projections are NOT prefilled from here: over the internet that is the
        # slowest part, and the serving container fills them next to the database.
        @($ZitadelImage, 'setup', '--masterkeyFromEnv', '--init-projections=false')
    $output = Invoke-Native { & docker @setupArgs }
    $exit = $LASTEXITCODE
    # Belt and braces: never echo a token, even if a future version prints one.
    $output | Where-Object { $_ -notmatch '^eyJ' } | Out-Host
    if ($exit -ne 0) { throw "setup failed (exit $exit)." }
}
finally {
    foreach ($map in $all) { foreach ($key in $map.Keys) { [Environment]::SetEnvironmentVariable($key, $null, 'Process') } }
}

Write-Host ''
if (Test-Path -LiteralPath $patFile) {
    Write-Host "First instance created. Provisioning token: $patFile" -ForegroundColor Green
    Write-Host "  It expires in $PatValidDays days. Move it to Secret Manager and delete the file."
    # The login name carries the organization's generated domain ({org}.{external
    # domain}): the bare username is refused at the login page as an unknown user.
    $orgDomain = ($OrgName.ToLowerInvariant() -replace '\s+', '-') + ".$ExternalDomain"
    Write-Host "Console administrator: $AdminUsername@$orgDomain ($AdminEmail)"
    if ($adminPasswordGenerated) {
        Write-Host "  Initial password (must be changed at first login): $adminPassword" -ForegroundColor Yellow
    }
}
else {
    Write-Host 'Setup passed, but no token was written: an instance already existed, so the first instance was not created again.' -ForegroundColor Yellow
}

Write-Host ''
Write-Host 'Serving container: command  start-from-setup --masterkeyFromEnv --tlsMode external'
Write-Host 'Environment (plain values):'
foreach ($key in $settings.Keys) {
    $value = $settings[$key]
    if ($key -eq 'ZITADEL_DATABASE_POSTGRES_USER_SSL_ROOTCERT') { $value = '<path of the CA inside the image, or drop this and use require>' }
    Write-Host "  $key=$value"
}
Write-Host 'Secrets (from Secret Manager):'
Write-Host '  ZITADEL_MASTERKEY'
Write-Host '  ZITADEL_DATABASE_POSTGRES_USER_PASSWORD'
