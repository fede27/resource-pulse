<#
.SYNOPSIS
    Provisions TimeSloth inside a running Zitadel instance: the project, the SPA
    and API applications, and the login client with its token.

.DESCRIPTION
    Runs TimeSloth.Ops provision-identity against the instance created by
    first-setup.ps1, authenticated with the provisioning token that script wrote.
    Idempotent: every object is searched before it is created, and the SPA
    application's configuration is re-applied on every run, so changing
    -AppOrigin and running again converges.

    What it does NOT touch, because it is configured by hand on the console: the
    SMTP provider, the Google identity provider, the login policy. The Google
    provider is looked up by its exact name, 'Google': its options are printed and
    its id goes to api.env (Zitadel__GoogleIdpId).

    Writes to -OutDir (outside the repository, which the script enforces):
      login-client-token.txt  SECRET. Only when a new token was minted: the API's
                              Zitadel__LoginClientToken. Move it to Secret Manager
                              and delete the file.
      identity.json           the ids (organization, project, applications)
      api.env                 the API's non-secret Zitadel settings
      spa.env                 the SPA's build-time VITE_OIDC_* settings

    A token already on file is reused while it still authenticates; a new one is
    minted only when it does not, because every mint leaves another credential
    alive until it expires.

    The database is not touched. The tenant is re-pointed from the placeholder
    organization to the real one by deploy/db/first-deploy.ps1 -RelinkFrom; the
    exact command line is printed at the end.

.PARAMETER PatFile
    The provisioning token written by first-setup.ps1 (pat.txt).

.PARAMETER Issuer
    The instance's external origin. Every token's issuer.

.PARAMETER AppOrigin
    The single origin of the SPA, its login page and the API (under /api).

.PARAMETER OutDir
    Where the outputs go. Defaults to the folder holding -PatFile.

.PARAMETER AllowHttp
    Accepts http:// origins and relaxes Zitadel's redirect checks. Local rehearsal
    only.

.EXAMPLE
    .\deploy\zitadel\provision-identity.ps1 -PatFile C:\secrets\zitadel\pat.txt
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $PatFile,
    [string] $Issuer = 'https://auth.timesloth.it',
    [string] $AppOrigin = 'https://app.timesloth.it',
    [string] $OutDir,
    [switch] $AllowHttp
)

$ErrorActionPreference = 'Stop'

function Invoke-Native([scriptblock] $Block) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Block 2>&1 | ForEach-Object { "$_" } | Out-Host }
    finally { $ErrorActionPreference = $previous }
}

if (-not (Test-Path -LiteralPath $PatFile)) { throw "Provisioning token not found: $PatFile" }
$PatFile = (Resolve-Path -LiteralPath $PatFile).Path
if (-not $OutDir) { $OutDir = Split-Path -Parent $PatFile }
$OutDir = [IO.Path]::GetFullPath($OutDir)

# The login client's token lands here: never inside the repository, where one
# careless `git add` would publish a credential that can sign anyone in.
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$repoPrefix = $repoRoot.TrimEnd('\') + '\'
if ($OutDir.TrimEnd('\') -eq $repoRoot.TrimEnd('\') -or $OutDir.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "-OutDir '$OutDir' is inside the repository. Choose a folder outside it."
}

$opsOut = Join-Path ([IO.Path]::GetTempPath()) 'timesloth-ops'
Write-Host "Publishing TimeSloth.Ops to $opsOut ..." -ForegroundColor Cyan
Invoke-Native { & dotnet publish (Join-Path $repoRoot 'src\TimeSloth.Ops\TimeSloth.Ops.csproj') -c Release -o $opsOut --nologo -v quiet }
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }
$opsDll = Join-Path $opsOut 'TimeSloth.Ops.dll'

$settings = [ordered]@{
    'Zitadel__ProvisionerToken' = (Get-Content -LiteralPath $PatFile -Raw).Trim()
    'DOTNET_ENVIRONMENT'        = 'Production'
}

try {
    foreach ($key in $settings.Keys) { [Environment]::SetEnvironmentVariable($key, $settings[$key], 'Process') }

    $allow = if ($AllowHttp) { 'true' } else { 'false' }
    Invoke-Native {
        & dotnet $opsDll provision-identity --issuer $Issuer --app-origin $AppOrigin --out-dir $OutDir --allow-http $allow
    }
    if ($LASTEXITCODE -ne 0) { throw "provision-identity failed (exit $LASTEXITCODE)." }
}
finally {
    foreach ($key in $settings.Keys) { [Environment]::SetEnvironmentVariable($key, $null, 'Process') }
}

$identity = Get-Content -LiteralPath (Join-Path $OutDir 'identity.json') -Raw | ConvertFrom-Json

Write-Host ''
Write-Host 'Identity provisioned.' -ForegroundColor Green
Write-Host "Organization '$($identity.OrganizationName)': $($identity.OrganizationId)"
Write-Host ''
Write-Host 'Re-point the tenant at it (owner connection, no tenant data moves):'
Write-Host "  .\deploy\db\first-deploy.ps1 <same -DbHost/-Port/-SslMode/-OwnerEmail as the first run> ``"
Write-Host "      -OrganizationId $($identity.OrganizationId) -RelinkFrom pending-zitadel-org"
