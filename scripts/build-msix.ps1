# =============================================================================
#  AirMirror - builds the MSIX package
# =============================================================================
#  Stages the published application (dist\) and the bundled AirPlay engine
#  (engine\), generates the tile assets, writes AppxManifest.xml from
#  installer\msix\AppxManifest.xml and packs a .msix with MakeAppx.
#
#  Prerequisites:
#    * dotnet publish ... -o dist            (see README section 3 c)
#    * scripts\build-engine.sh + bundle-engine.sh   => engine\uxplay.exe
#    * Windows SDK (makeappx.exe): winget install Microsoft.WindowsSDK.10.0.26100
#
#  Store submission: the package does NOT have to be signed, the Store re-signs it.
#  Local test install: -DevCertificate creates a self-signed certificate whose
#  subject matches -Publisher, then signs the package with it.
#
#  Examples:
#    pwsh -File scripts/build-msix.ps1 -Publisher 'CN=00000000-0000-0000-0000-000000000000' `
#         -PublisherDisplayName 'Your Name'
#    pwsh -File scripts/build-msix.ps1 -DevCertificate -Publisher 'CN=AirMirror'
# =============================================================================
[CmdletBinding()]
param(
    # Four-part version: 1.1.0 is completed to 1.1.0.0.
    [string]$Version = '1.1.0',

    # Package identity: must match Partner Center -> Product identity exactly.
    [string]$IdentityName = 'AirMirror.AirPlay',
    [string]$Publisher = 'CN=AirMirror',
    [string]$PublisherDisplayName = 'AirMirror',

    # Output .msix (relative to the repository root).
    [string]$Output = 'dist-AirMirror.msix',

    # Sign with an existing certificate (thumbprint in CurrentUser\My).
    [string]$Thumbprint,

    # Create a self-signed certificate for a local test install and sign with it.
    [switch]$DevCertificate,

    # Keep the staging folder after the build.
    [switch]$KeepLayout
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$engine = Join-Path $root 'engine'
$template = Join-Path $root 'installer\msix\AppxManifest.xml'
$work = Join-Path $root 'build\msix'
$layout = Join-Path $work 'layout'
$output = Join-Path $root $Output

function Step([string]$text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Fail([string]$text) { Write-Host $text -ForegroundColor Red; exit 1 }

# ---------------------------------------------------------------- checks -----

Step '[1/6] Checking the inputs'

if (-not (Test-Path (Join-Path $dist 'AirMirror.exe'))) {
    Fail "dist\AirMirror.exe is missing: publish the app first (README section 3 c)."
}

if (-not (Test-Path (Join-Path $engine 'uxplay.exe'))) {
    Fail "engine\uxplay.exe is missing: run scripts/build-engine.sh then scripts/bundle-engine.sh."
}

if (-not (Test-Path $template)) {
    Fail "Manifest template not found: $template"
}

# MSIX versions have exactly four parts.
$parts = @($Version.Split('.') | Where-Object { $_ -ne '' })
if ($parts.Count -gt 4) { Fail "Version '$Version' must have at most four parts." }
while ($parts.Count -lt 4) { $parts += '0' }
$version4 = $parts -join '.'

# ----------------------------------------------------------------- assets ----

function New-TileAsset {
    param([string]$Path, [int]$Width, [int]$Height)

    $bitmap = New-Object -TypeName System.Drawing.Bitmap -ArgumentList $Width, $Height
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.Clear([System.Drawing.Color]::Transparent)

        # Rounded square, sized on the smallest dimension so the wide tile keeps it centered.
        $pad = [Math]::Max(2, [int]([Math]::Min($Width, $Height) * 0.08))
        $side = [Math]::Min($Width, $Height) - 2 * $pad
        $left = [int](($Width - $side) / 2)
        $top = [int](($Height - $side) / 2)
        $rect = New-Object -TypeName System.Drawing.Rectangle -ArgumentList $left, $top, $side, $side
        $radius = [int]($side * 0.24)
        $arc = $radius * 2

        # Not "$path": PowerShell is case-insensitive and that would overwrite the
        # -Path parameter (which holds a string) inside this function.
        $shape = New-Object System.Drawing.Drawing2D.GraphicsPath
        $shape.AddArc($rect.X, $rect.Y, $arc, $arc, 180, 90)
        $shape.AddArc($rect.Right - $arc, $rect.Y, $arc, $arc, 270, 90)
        $shape.AddArc($rect.Right - $arc, $rect.Bottom - $arc, $arc, $arc, 0, 90)
        $shape.AddArc($rect.X, $rect.Bottom - $arc, $arc, $arc, 90, 90)
        $shape.CloseFigure()

        $from = [System.Drawing.Color]::FromArgb(255, 10, 132, 255)
        $to = [System.Drawing.Color]::FromArgb(255, 0, 105, 217)
        $brush = New-Object -TypeName System.Drawing.Drawing2D.LinearGradientBrush `
            -ArgumentList $rect, $from, $to, ([single]45.0)
        $graphics.FillPath($brush, $shape)

        # Play triangle, same glyph proportion as the title bar icon.
        $triangle = [System.Drawing.PointF[]]@(
            (New-Object -TypeName System.Drawing.PointF -ArgumentList ([single]($rect.X + $side * 0.36)), ([single]($rect.Y + $side * 0.27))),
            (New-Object -TypeName System.Drawing.PointF -ArgumentList ([single]($rect.X + $side * 0.76)), ([single]($rect.Y + $side * 0.50))),
            (New-Object -TypeName System.Drawing.PointF -ArgumentList ([single]($rect.X + $side * 0.36)), ([single]($rect.Y + $side * 0.73)))
        )
        $graphics.FillPolygon([System.Drawing.Brushes]::White, $triangle)

        $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

# ---------------------------------------------------------------- staging ----

Step '[2/6] Staging the package layout'

if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Path $layout -Force | Out-Null

Copy-Item (Join-Path $dist '*') $layout -Recurse -Force
Write-Host "    app: $(Get-ChildItem $dist -Recurse -File | Measure-Object | Select-Object -ExpandProperty Count) files"

# The engine is shipped at engine\ next to AirMirror.exe, which is where
# EngineLocator looks first. A dist\engine folder (already copied by hand) is reused.
$layoutEngine = Join-Path $layout 'engine'
if (-not (Test-Path (Join-Path $layoutEngine 'uxplay.exe'))) {
    New-Item -ItemType Directory -Path $layoutEngine -Force | Out-Null
    Copy-Item (Join-Path $engine '*') $layoutEngine -Recurse -Force
}
$engineFiles = Get-ChildItem $layoutEngine -Recurse -File
Write-Host "    engine: $($engineFiles.Count) files, $([Math]::Round((($engineFiles | Measure-Object Length -Sum).Sum / 1MB), 0)) MB"

Step '[3/6] Generating the tile assets'
$assets = Join-Path $layout 'Assets'
New-Item -ItemType Directory -Path $assets -Force | Out-Null
New-TileAsset -Path (Join-Path $assets 'StoreLogo.png') -Width 50 -Height 50
New-TileAsset -Path (Join-Path $assets 'Square44x44Logo.png') -Width 44 -Height 44
New-TileAsset -Path (Join-Path $assets 'Square150x150Logo.png') -Width 150 -Height 150
New-TileAsset -Path (Join-Path $assets 'Wide310x150Logo.png') -Width 310 -Height 150

# --------------------------------------------------------------- manifest ----

Step "[4/6] Writing AppxManifest.xml (version $version4)"

$manifest = Get-Content $template -Raw
$manifest = $manifest.Replace('@IDENTITY_NAME@', [System.Security.SecurityElement]::Escape($IdentityName))
$manifest = $manifest.Replace('@PUBLISHER@', [System.Security.SecurityElement]::Escape($Publisher))
$manifest = $manifest.Replace('@PUBLISHER_DISPLAY_NAME@', [System.Security.SecurityElement]::Escape($PublisherDisplayName))
$manifest = $manifest.Replace('@VERSION@', $version4)
Set-Content (Join-Path $layout 'AppxManifest.xml') $manifest -Encoding UTF8
Write-Host "    identity: $IdentityName  publisher: $Publisher  version: $version4"

# --------------------------------------------------------------- packing -----

function Find-SdkTool([string]$name) {
    $command = Get-Command $name -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }

    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path $kits) {
        $found = Get-ChildItem $kits -Directory |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName "x64\$name" } |
            Where-Object { Test-Path $_ } |
            Select-Object -First 1
        if ($found) { return $found }
    }

    # Microsoft.Windows.SDK.BuildTools (a NuGet package, no admin needed): the same
    # makeappx/signtool without a full Windows SDK installation. Drop the extracted
    # package in build\sdk\tools, or restore it into the user NuGet cache.
    $bases = @(
        (Join-Path $root 'build\sdk\tools\bin'),
        (Join-Path $env:USERPROFILE '.nuget\packages\microsoft.windows.sdk.buildtools')
    )
    foreach ($base in $bases) {
        if (-not (Test-Path $base)) { continue }
        # The two layouts differ (bin\<sdk version>\x64 and <package version>\bin\<sdk
        # version>\x64), so the tool is simply searched recursively on the x64 branch.
        $found = Get-ChildItem $base -Recurse -Filter $name -File -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($found) { return $found.FullName }
    }

    return $null
}

Step '[5/6] Packing'

$makeappx = Find-SdkTool 'makeappx.exe'
if (-not $makeappx) {
    Write-Host ''
    Write-Host "makeappx.exe was not found. The layout is ready in:" -ForegroundColor Yellow
    Write-Host "    $layout"
    Write-Host "Install the Windows SDK (winget install Microsoft.WindowsSDK.10.0.26100) and run again." -ForegroundColor Yellow
    exit 2
}

& $makeappx pack /d $layout /p $output /o
if ($LASTEXITCODE -ne 0) { Fail "MakeAppx failed with exit code $LASTEXITCODE." }
$size = [Math]::Round((Get-Item $output).Length / 1MB, 0)
Write-Host "    $output ($size MB)"

# -------------------------------------------------------------- signing ------

Step '[6/6] Signing'

$certificate = $null
if ($DevCertificate) {
    Write-Host '    creating a self-signed certificate for a local test install'
    $certificate = New-SelfSignedCertificate -Type Custom `
        -KeyUsage DigitalSignature `
        -Subject $Publisher `
        -CertStoreLocation 'Cert:\CurrentUser\My' `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}') `
        -FriendlyName 'AirMirror MSIX (dev)'
    $Thumbprint = $certificate.Thumbprint
}

if ($Thumbprint) {
    $signtool = Find-SdkTool 'signtool.exe'
    if (-not $signtool) { Fail 'signtool.exe was not found (Windows SDK).' }

    & $signtool sign /fd SHA256 /sha1 $Thumbprint /tr http://timestamp.digicert.com /td SHA256 $output
    if ($LASTEXITCODE -ne 0) { Fail "SignTool failed with exit code $LASTEXITCODE." }

    if ($certificate) {
        Write-Host ''
        Write-Host 'Trust the dev certificate once, so the package can be installed:' -ForegroundColor Yellow
        Write-Host "    Import-Certificate -FilePath <exported .cer> -CertStoreLocation Cert:\CurrentUser\TrustedPeople"
        Write-Host "    Add-AppxPackage -Path `"$output`""
    }
}
else {
    Write-Host '    not signed: this is what Microsoft Store submissions expect (the Store re-signs).'
}

if (-not $KeepLayout) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host ''
Write-Host "Done: $output" -ForegroundColor Green
