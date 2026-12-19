param(
    [string]$Dotnet = 'dotnet',
    [string]$IdentityFile,
    [string]$PackageName,
    [string]$Publisher,
    [string]$PublisherDisplayName,
    [string]$VersionOverride,
    [switch]$SelfSign,
    [switch]$SkipRestore
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (!$IdentityFile) { $IdentityFile = Join-Path $PSScriptRoot 'StoreIdentity.json' }
$identity = Get-Content -LiteralPath $IdentityFile -Raw -Encoding UTF8 | ConvertFrom-Json

if ($PackageName) { $identity.PackageName = $PackageName }
if ($Publisher) { $identity.Publisher = $Publisher }
if ($PublisherDisplayName) { $identity.PublisherDisplayName = $PublisherDisplayName }

# Locate Windows 10/11 SDK tools (makeappx.exe, makepri.exe, signtool.exe)
$kitRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$sdkDir = Get-ChildItem -LiteralPath $kitRoot -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^10\.' } |
    Sort-Object { [Version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName 'x64' } |
    Where-Object { (Test-Path (Join-Path $_ 'makeappx.exe')) -and (Test-Path (Join-Path $_ 'makepri.exe')) } |
    Select-Object -First 1

if (!$sdkDir) {
    throw "Windows 10/11 SDK (makeappx.exe & makepri.exe) not found under $kitRoot. Install Windows 11 SDK first."
}
$makeAppx = Join-Path $sdkDir 'makeappx.exe'
$makePri  = Join-Path $sdkDir 'makepri.exe'
$signTool = Join-Path $sdkDir 'signtool.exe'
Write-Host "Using Windows SDK tools: $sdkDir"

$project = Join-Path $root 'winui\DualFusion.csproj'
$projectXml = [xml](Get-Content -LiteralPath $project -Raw)
$rawVersion = if ($VersionOverride) { $VersionOverride } else { $projectXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1 }
if ($rawVersion -notmatch '^(\d+\.\d+\.\d+)(?:\.(\d+))?(?:-.*)?$') {
    throw "Unsupported version format: $rawVersion"
}
$coreVersion = $Matches[1]
$rev = if ($Matches[2]) { [int]$Matches[2] } else { 0 }
# Microsoft Store requires 4-part MSIX version (Major.Minor.Build.0 for Store upload)
$msixVersion = "$coreVersion.$rev"
Write-Host "Building DualFusion Store MSIX version $msixVersion ($($identity.PackageName))"

$workDir = Join-Path $root ('work\msix-' + [Guid]::NewGuid().ToString('N'))
$stageDir = Join-Path $workDir 'stage'
$outDir = Join-Path $root 'dist\store'
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

Push-Location $root
try {
    $pubArgs = @('publish', $project, '-c', 'Release', '-p:StorePackage=true', '-o', $stageDir)
    if ($SkipRestore) { $pubArgs += '--no-restore' }
    & $Dotnet @pubArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    # Verify required WinUI & native files exist
    foreach ($req in 'DualFusion.exe','HIDMaestro.Core.dll','opus.dll','DualFusion.pri','App.xbf','Dashboard.xbf','InputPreview.xbf','OperationLog.xbf','controller.png','controller.ico','Microsoft.WinUI.dll','coreclr.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $stageDir $req))) {
            throw "Missing required Store payload file: $req"
        }
    }

    # Policy 10.2.4 hard guard: Store MSIX must never bundle kernel .sys drivers
    $sysFiles = Get-ChildItem -LiteralPath $stageDir -Recurse -Filter '*.sys'
    if ($sysFiles) {
        throw ("Store Policy 10.2.4 violation: found bundled .sys driver(s) in MSIX staging: " + (($sysFiles | ForEach-Object Name) -join ', '))
    }

    # Include notices and privacy policy inside the package
    foreach ($doc in @(
        @{ Src = 'THIRD-PARTY.txt'; Dst = 'THIRD-PARTY.txt' },
        @{ Src = 'PRIVACY.md'; Dst = 'PRIVACY.md' },
        @{ Src = 'vendor\HIDMaestro\LICENSE'; Dst = 'HIDMaestro-LICENSE.txt' },
        @{ Src = 'vendor\HIDMaestro\THIRD-PARTY-NOTICES.txt'; Dst = 'HIDMaestro-NOTICES.txt' }
    )) {
        $srcPath = Join-Path $root $doc.Src
        if (Test-Path -LiteralPath $srcPath) {
            Copy-Item -LiteralPath $srcPath -Destination (Join-Path $stageDir $doc.Dst) -Force
        }
    }

    # Copy MSIX visual assets
    $assetsSrc = Join-Path $PSScriptRoot 'Assets'
    if (!(Test-Path -LiteralPath $assetsSrc)) { throw "Missing $assetsSrc — run store/generate_assets.py first." }
    $assetsDst = Join-Path $stageDir 'Assets'
    Copy-Item -LiteralPath $assetsSrc -Destination $assetsDst -Recurse -Force

    # Render AppxManifest.xml
    $xmlEscape = { param([string]$s) [System.Security.SecurityElement]::Escape($s) }
    $manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'AppxManifest.template.xml') -Raw -Encoding UTF8
    $manifest = $manifest.
        Replace('__PACKAGE_NAME__', (& $xmlEscape $identity.PackageName)).
        Replace('__PUBLISHER__', (& $xmlEscape $identity.Publisher)).
        Replace('__MSIX_VERSION__', $msixVersion).
        Replace('__DISPLAY_NAME__', (& $xmlEscape $identity.DisplayName)).
        Replace('__PUBLISHER_DISPLAY_NAME__', (& $xmlEscape $identity.PublisherDisplayName)).
        Replace('__DESCRIPTION__', (& $xmlEscape $identity.Description)).
        Replace('__MIN_VERSION__', $identity.MinVersion).
        Replace('__MAX_VERSION_TESTED__', $identity.MaxVersionTested)
    $manifestPath = Join-Path $stageDir 'AppxManifest.xml'
    [System.IO.File]::WriteAllText($manifestPath, $manifest, [System.Text.UTF8Encoding]::new($false))

    # Generate resources.pri by indexing ONLY Assets/ + merging WinUI's DualFusion.pri
    # (prevents PRI277 conflicts with .xbf files on disk and PRI249 warnings on .NET runtime files).
    $priInput = Join-Path $workDir 'pri-input'
    New-Item -ItemType Directory -Path $priInput -Force | Out-Null
    Copy-Item -LiteralPath $assetsDst -Destination (Join-Path $priInput 'Assets') -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $stageDir 'DualFusion.pri') -Destination (Join-Path $priInput 'DualFusion.pri') -Force

    $priConfig = Join-Path $workDir 'priconfig.xml'
    $priConfigXml = @'
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<resources targetOsVersion="10.0.0" majorVersion="1">
  <index root="\" startIndexAt="\">
    <default>
      <qualifier name="Language" value="zh-CN;en-US" />
      <qualifier name="Contrast" value="standard" />
      <qualifier name="Scale" value="200" />
      <qualifier name="HomeRegion" value="001" />
      <qualifier name="TargetSize" value="256" />
      <qualifier name="LayoutDirection" value="LTR" />
      <qualifier name="DXFeatureLevel" value="DX9" />
      <qualifier name="Configuration" value="" />
      <qualifier name="AlternateForm" value="" />
      <qualifier name="Platform" value="UAP" />
    </default>
    <indexer-config type="folder" foldernameAsQualifier="true" filenameAsQualifier="true" qualifierDelimiter="." />
    <indexer-config type="PRI" />
  </index>
</resources>
'@
    [System.IO.File]::WriteAllText($priConfig, $priConfigXml, [System.Text.UTF8Encoding]::new($false))

    $resourcesPri = Join-Path $stageDir 'resources.pri'
    & $makePri new /pr $priInput /cf $priConfig /mn $manifestPath /of $resourcesPri /o
    if ($LASTEXITCODE -ne 0) { throw "makepri new failed ($LASTEXITCODE)" }

    # Pack .msix
    $msixName = "DualFusion-$msixVersion-x64.msix"
    $msixPath = Join-Path $outDir $msixName
    & $makeAppx pack /o /d $stageDir /p $msixPath
    if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed ($LASTEXITCODE)" }

    if ($SelfSign) {
        if (!(Test-Path -LiteralPath $signTool)) { throw "signtool.exe not found in $sdkDir" }
        $cert = Get-ChildItem Cert:\CurrentUser\My |
            Where-Object { $_.Subject -eq $identity.Publisher -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(1) } |
            Sort-Object NotAfter -Descending | Select-Object -First 1
        if (!$cert) {
            Write-Host "Creating self-signed dev certificate for $($identity.Publisher)..."
            $cert = New-SelfSignedCertificate -Type Custom -Subject $identity.Publisher `
                -KeyUsage DigitalSignature -FriendlyName 'DualFusion Local MSIX Dev' `
                -CertStoreLocation 'Cert:\CurrentUser\My' `
                -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
        }
        & $signTool sign /fd SHA256 /sha1 $cert.Thumbprint $msixPath
        if ($LASTEXITCODE -ne 0) { throw "signtool failed ($LASTEXITCODE)" }
        $cerPath = Join-Path $outDir 'DualFusion-Dev.cer'
        Export-Certificate -Cert $cert -FilePath $cerPath -Force | Out-Null
        Write-Host "Self-signed with thumbprint $($cert.Thumbprint) (exported $cerPath)"
    }

    # Build .msixupload container (ZIP containing .msix for Partner Center upload)
    $uploadPath = Join-Path $outDir "DualFusion-$msixVersion-x64.msixupload"
    if (Test-Path -LiteralPath $uploadPath) { Remove-Item -LiteralPath $uploadPath -Force }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::Open($uploadPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $msixPath, $msixName, [System.IO.Compression.CompressionLevel]::NoCompression) | Out-Null
    } finally {
        $zip.Dispose()
    }

    Write-Host ""
    Write-Host "MSIX ready:       $msixPath"
    Write-Host "Store upload:     $uploadPath"
    Get-FileHash -LiteralPath $msixPath | ForEach-Object { Write-Host "MSIX SHA-256:     $($_.Hash)" }
} finally {
    Pop-Location
    if (Test-Path -LiteralPath $workDir) { Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue }
}
