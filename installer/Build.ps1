param(
    [string]$Dotnet = 'dotnet',
    [string]$MakeNsis
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$work = Join-Path $root 'work'
if (!$MakeNsis) { $MakeNsis = Join-Path $work 'nsis-3.13\tools\makensis.exe' }
if (!(Test-Path -LiteralPath $MakeNsis)) {
    throw 'Pass -MakeNsis with the path to NSIS 3.13 makensis.exe (NuGet NSIS-Tool 3.13.0).'
}
$buildDir = Join-Path $work ('setup-' + [Guid]::NewGuid().ToString('N'))
$payload = Join-Path $buildDir 'payload'
$project = Join-Path $root 'winui\DualFusion.csproj'
$projectXml = [xml](Get-Content -LiteralPath $project -Raw)
$version = ([string]($projectXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)).Trim()
if ($version -notmatch '^(\d+\.\d+\.\d+)(?:-preview\.([1-9]\d{0,4}))?$' -or [int]$Matches[2] -gt 65534) {
    throw 'Use X.Y.Z or X.Y.Z-preview.N'
}
$coreVersion = $Matches[1]
$revision = if ($Matches[2]) { [int]$Matches[2] } else { 65535 }
$package = $projectXml.Project.ItemGroup.PackageReference | Where-Object { $_ -and $_.Include -eq 'Microsoft.WindowsAppSDK' } | Select-Object -First 1
$packages = $env:NUGET_PACKAGES
if (!$packages) { $packages = Join-Path $env:USERPROFILE '.nuget\packages' }
$appSdk = Join-Path $packages ('microsoft.windowsappsdk\' + $package.Version)
Push-Location $root
try {
    $sdkVersion = & $Dotnet --version
    if ($LASTEXITCODE -ne 0) { throw 'SDK unavailable' }
    $sdk = & $Dotnet --list-sdks | Where-Object { $_.StartsWith("$sdkVersion [") } | Select-Object -First 1
    $sdkHome = Split-Path ($sdk.Split('[')[1].TrimEnd(']')) -Parent
    & $Dotnet publish $project -c Release -o $payload --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
    foreach ($name in 'DualFusion.exe','HIDMaestro.Core.dll','opus.dll','DualFusion.pri','Dashboard.xbf','InputPreview.xbf','OperationLog.xbf','controller.png','controller.ico','App.xbf','Microsoft.WinUI.dll','coreclr.dll') {
        if (!(Test-Path (Join-Path $payload $name))) { throw "Missing $name" }
    }
    Copy-Item 'docs\GUIDE.zh-CN.md' -Destination "$payload\README.md"
    Copy-Item THIRD-PARTY.txt -Destination $payload
    Copy-Item 'vendor\HIDMaestro\LICENSE' "$payload\HIDMaestro-LICENSE.txt"
    Copy-Item 'vendor\HIDMaestro\THIRD-PARTY-NOTICES.txt' "$payload\HIDMaestro-NOTICES.txt"
    Copy-Item "$sdkHome\LICENSE.txt" "$payload\DOTNET-LICENSE.txt"
    Copy-Item "$sdkHome\ThirdPartyNotices.txt" "$payload\DOTNET-NOTICES.txt"
    Copy-Item "$appSdk\license.txt" "$payload\WindowsAppSDK-LICENSE.txt"
    Copy-Item "$appSdk\NOTICE.txt" "$payload\WindowsAppSDK-NOTICE.txt"
    Copy-Item (Join-Path (Split-Path $MakeNsis -Parent) 'COPYING') "$payload\NSIS-COPYING.txt"

    # Restrict removal to the files shipped by this build. Leave unknown files untouched,
    # and skip nested paths beneath any directory reparse point (junction/symlink).
    $files = Get-ChildItem $payload -Recurse -File
    $folders = Get-ChildItem $payload -Recurse -Directory | Sort-Object { $_.FullName.Length } -Descending
    $manifest = Join-Path $buildDir 'remove.nsh'
    $lines = @('!macro RemovePayload un')
    foreach ($item in @($files) + @($folders)) {
        $relative = $item.FullName.Substring($payload.Length + 1)
        if ($relative -match '\$') { throw "Unexpected character in $relative" }
        if ($item.PSIsContainer) {
            $lines += '!insertmacro SafeRMDirNested "${un}" "' + $relative + '"'
        } elseif ($relative.Contains('\')) {
            $lines += '!insertmacro SafeDeleteNested "${un}" "' + $relative + '"'
        } else {
            $lines += 'Delete "$RemoveRoot\' + $relative + '"'
        }
    }
    $lines += '!macroend'
    Set-Content -LiteralPath $manifest -Value $lines -Encoding UTF8
    $size = [int][Math]::Ceiling(($files | Measure-Object Length -Sum).Sum / 1KB)
    $hostDir = Join-Path $buildDir 'host'
    New-Item -ItemType Directory -Path $hostDir | Out-Null
    $drivers = @{ViGEmBus='ViGEmBus_1.22.0_x64_x86_arm64.exe'; HidHide='HidHide_1.5.230_x64.exe'}
    foreach ($driver in $drivers.Keys) {
        $source = Join-Path $work $drivers[$driver]
        if ((Get-AuthenticodeSignature -LiteralPath $source).Status -ne 'Valid') { throw "Invalid signature: $source" }
        Copy-Item -LiteralPath $source -Destination "$hostDir\$driver.exe"
    }
    $wpf = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF"
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo "/reference:System.Xml.dll" "/reference:$wpf\UIAutomationClient.dll" "/reference:$wpf\UIAutomationTypes.dll" "/reference:$wpf\WindowsBase.dll" /target:winexe /platform:x64 /codepage:65001 /optimize+ "/out:$hostDir\SetupHost.exe" "$PSScriptRoot\SetupHost.cs"
    if ($LASTEXITCODE -ne 0) { throw 'SetupHost compilation failed' }
    $validation = Start-Process "$hostDir\SetupHost.exe" -ArgumentList verify -Wait -PassThru
    if ($validation.ExitCode -notin 0,1,2,3) { throw 'Driver verification failed' }
    $selfTest = Start-Process "$hostDir\SetupHost.exe" -ArgumentList self-test -Wait -PassThru
    if ($selfTest.ExitCode -ne 0) { throw "SetupHost self-test failed with exit $($selfTest.ExitCode)" }
    $out = Join-Path $root "DualFusion-$version-Setup.exe"
    & $MakeNsis /V2 /WX /INPUTCHARSET UTF8 "/DVERSION=$version" "/DNUMERIC=$coreVersion.$revision" "/DHOSTDIR=$hostDir" "/DPAYLOAD=$payload" "/DMANIFEST=$manifest" "/DSIZEKB=$size" "/DOUTPUT=$out" "$PSScriptRoot\DualFusion.nsi"
    if ($LASTEXITCODE -ne 0) { throw 'NSIS build failed' }
    $portableOut = Join-Path $root "DualFusion-$version-Portable.zip"
    if (Test-Path -LiteralPath $portableOut) { Remove-Item -LiteralPath $portableOut -Force }
    Set-Content -LiteralPath (Join-Path $payload 'portable.flag') -Value 'portable' -NoNewline -Encoding ASCII
    Compress-Archive -Path "$payload\*" -DestinationPath $portableOut -CompressionLevel Optimal -Force
    Remove-Item -LiteralPath (Join-Path $payload 'portable.flag') -Force
    Write-Output "Payload $payload"
    Write-Output "Setup $out"
    Get-FileHash -LiteralPath $out | ForEach-Object Hash
    Write-Output "Portable $portableOut"
    Get-FileHash -LiteralPath $portableOut | ForEach-Object Hash
} finally {
    Pop-Location
}
