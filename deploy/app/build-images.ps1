<#
.SYNOPSIS
    Builds the two TimeSloth container images (app = API + SPA, worker = signal
    sweep) and optionally pushes them to a registry.

.DESCRIPTION
    The SPA's OIDC settings are compiled into the bundle, so they are read here
    from the spa.env that deploy/zitadel/provision-identity.ps1 wrote, and passed
    as build arguments. None of them is a secret (a SPA is a public client).

    Nothing else goes into the images: the database, Zitadel and forwarded-header
    settings are environment variables of the containers. deploy/app/README.txt
    lists them.

    Pushing assumes 'docker login' to the registry has already been done (for
    Scaleway: docker login rg.nl-ams.scw.cloud -u nologin --password-stdin, with
    an API secret key on stdin).

.PARAMETER SpaEnvFile
    The spa.env written by provision-identity.ps1.

.PARAMETER Registry
    Registry and namespace, e.g. rg.nl-ams.scw.cloud/timesloth. Without it the
    images are only tagged locally.

.PARAMETER Tag
    Image tag. Defaults to the short commit id, with '-dirty' when the working
    tree has uncommitted changes (so an image can always be traced to a commit,
    or is visibly not traceable).

.PARAMETER Push
    Pushes both images to -Registry.

.EXAMPLE
    .\deploy\app\build-images.ps1 -SpaEnvFile C:\secrets\timesloth-identity\spa.env `
        -Registry rg.nl-ams.scw.cloud/timesloth -Push
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $SpaEnvFile,
    [string] $Registry,
    [string] $Tag,
    [switch] $Push
)

$ErrorActionPreference = 'Stop'

# Windows PowerShell 5.1 turns any stderr line of a native command into a
# terminating error under 'Stop' once output is redirected - and docker reports
# progress on stderr. Native calls run under 'Continue', judged by exit code.
function Invoke-Native([scriptblock] $Block) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Block 2>&1 | ForEach-Object { "$_" } | Out-Host }
    finally { $ErrorActionPreference = $previous }
}

if ($Push -and -not $Registry) { throw '-Push needs -Registry.' }
if (-not (Test-Path -LiteralPath $SpaEnvFile)) { throw "spa.env not found: $SpaEnvFile" }

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

# -- SPA settings ---------------------------------------------------------------

$allowed = 'VITE_OIDC_AUTHORITY', 'VITE_OIDC_CLIENT_ID', 'VITE_OIDC_REDIRECT_URI',
           'VITE_OIDC_SILENT_REDIRECT_URI', 'VITE_OIDC_POST_LOGOUT_REDIRECT_URI', 'VITE_OIDC_PROJECT_SCOPE'
$spa = [ordered]@{}
foreach ($line in Get-Content -LiteralPath $SpaEnvFile) {
    $trimmed = $line.Trim()
    if (-not $trimmed -or $trimmed.StartsWith('#')) { continue }
    $eq = $trimmed.IndexOf('=')
    if ($eq -lt 1) { throw "Unreadable line in ${SpaEnvFile}: $trimmed" }
    $key = $trimmed.Substring(0, $eq)
    if ($allowed -notcontains $key) { throw "Unexpected key $key in $SpaEnvFile (only VITE_OIDC_* belongs there)." }
    $spa[$key] = $trimmed.Substring($eq + 1)
}
foreach ($required in $allowed) {
    if (-not $spa[$required]) { throw "$required is missing from $SpaEnvFile." }
}
if (-not $spa['VITE_OIDC_REDIRECT_URI'].StartsWith('https://')) {
    throw "VITE_OIDC_REDIRECT_URI is not HTTPS ($($spa['VITE_OIDC_REDIRECT_URI'])): this is not a production spa.env."
}

# -- Tag ------------------------------------------------------------------------

if (-not $Tag) {
    $commit = (& git -C $repoRoot rev-parse --short HEAD).Trim()
    $dirty = (& git -C $repoRoot status --porcelain --untracked-files=no)
    $Tag = if ($dirty) { "$commit-dirty" } else { $commit }
}
if ($Push -and $Tag.EndsWith('-dirty')) {
    Write-Warning "Pushing an image built from uncommitted changes ($Tag): it cannot be traced to a commit."
}

# -- Build ----------------------------------------------------------------------

$buildArgs = @()
foreach ($key in $spa.Keys) { $buildArgs += @('--build-arg', "$key=$($spa[$key])") }

$images = @{}
foreach ($target in 'app', 'worker') {
    $name = "timesloth-$target"
    $image = if ($Registry) { "$($Registry.TrimEnd('/'))/${name}:$Tag" } else { "${name}:$Tag" }
    Write-Host ''
    Write-Host "### Building $image" -ForegroundColor Cyan
    # --pull: the base images carry the .NET runtime, so a stale cached copy would
    # ship an unpatched runtime (CVE-2026-128145 was fixed in 10.0.16).
    # --provenance=false: with the attestation Docker pushes an OCI index, and the
    # Scaleway console reads the index instead of the image - 5 KB and an empty
    # ENTRYPOINT on screen. Without it the push is a single plain manifest.
    Invoke-Native { & docker build --pull --provenance=false -f (Join-Path $repoRoot 'deploy\app\Dockerfile') --target $target -t $image @buildArgs $repoRoot }
    if ($LASTEXITCODE -ne 0) { throw "docker build of $target failed (exit $LASTEXITCODE)." }
    $images[$target] = $image
}

if ($Push) {
    foreach ($image in $images.Values) {
        Write-Host ''
        Write-Host "### Pushing $image" -ForegroundColor Cyan
        Invoke-Native { & docker push $image }
        if ($LASTEXITCODE -ne 0) { throw "docker push of $image failed (exit $LASTEXITCODE). Logged in to the registry?" }
    }
}

Write-Host ''
Write-Host 'Done.' -ForegroundColor Green
Write-Host "  app:    $($images['app'])"
Write-Host "  worker: $($images['worker'])"
