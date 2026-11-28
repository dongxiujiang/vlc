param([switch]$Online, [switch]$JitTestPackage, [string]$AndroidSdkDirectory, [string]$JavaSdkDirectory)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\environment.ps1"
Push-Location $script:ProjectRoot
$previousBuildRoot = $env:VAULT_BUILD_ROOT
$previousZigCache = $env:ZIG_GLOBAL_CACHE_DIR
try {
    $androidSdk = Join-Path $script:ProjectRoot '.tools\android-sdk'
    if ($AndroidSdkDirectory) { $androidSdk = (Resolve-Path $AndroidSdkDirectory).Path }
    if ($JavaSdkDirectory) { $jdk = Get-Item -LiteralPath $JavaSdkDirectory }
    else {
        $jdk = Get-ChildItem (Join-Path $script:ProjectRoot '.tools\java') -Directory -ErrorAction SilentlyContinue |
            Where-Object { Test-Path (Join-Path $_.FullName 'bin\javac.exe') } |
            Sort-Object Name -Descending | Select-Object -First 1
    }
    if (-not $jdk) { throw 'Project-local JDK 21 was not found.' }
    if (-not (Test-Path (Join-Path $androidSdk 'platforms\android-36\android.jar'))) { throw 'Project-local Android SDK 36 was not found.' }
    $restore = @('restore', 'src/VaultMedia.Android', '--configfile', (Join-Path $script:ProjectRoot 'NuGet.Config'))
    if (-not $Online) { $restore += @('--source', (Join-Path $script:ProjectRoot '.tools\nuget')) }
    # The Android RID belongs to the Android project; do not force it on net10.0 libraries.
    Invoke-Dotnet @restore
    $publish = @('publish', 'src/VaultMedia.Android', '-c', 'Release', '--no-restore',
        "-p:AndroidSdkDirectory=$androidSdk", "-p:JavaSdkDirectory=$($jdk.FullName)",
        '-p:UseSharedCompilation=false', '-p:AndroidPackageFormats=apk')
    if ($JitTestPackage) { $publish += @('-p:RunAOTCompilation=false','-p:PublishTrimmed=false') }
    $localBinutils = Join-Path $script:ProjectRoot '.tools\android-bin'
    if (-not $env:AndroidBinUtilsDirectory -and (Test-Path (Join-Path $localBinutils 'gnu-as.exe'))) {
        $env:VAULT_BUILD_ROOT = $script:ProjectRoot
        $env:ZIG_GLOBAL_CACHE_DIR = Join-Path $script:ProjectRoot '.tools\zig-cache'
        $publish += "-p:AndroidBinUtilsDirectory=$localBinutils"
    }
    $verification = New-Item -ItemType Directory -Force (Join-Path $script:ProjectRoot 'verification')
    Invoke-Dotnet @publish 2>&1 | Tee-Object (Join-Path $verification.FullName 'android-build.log')
    $signed = Get-Item (Join-Path $script:ProjectRoot 'src\VaultMedia.Android\bin\Release\net10.0-android36.0\android-arm64\publish\com.vaultmedia.player-Signed.apk')
    if (-not $signed) { throw 'No signed APK was produced.' }
    $java = Join-Path $jdk.FullName 'bin\java.exe'
    & $java -jar (Join-Path $androidSdk 'build-tools\36.0.0\lib\apksigner.jar') verify --verbose $signed.FullName
    if ($LASTEXITCODE -ne 0) { throw 'APK signature verification failed.' }
    & (Join-Path $androidSdk 'build-tools\36.0.0\zipalign.exe') -c -P 16 4 $signed.FullName
    if ($LASTEXITCODE -ne 0) { throw 'APK 16 KiB alignment verification failed.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($signed.FullName)
    try {
        foreach ($name in 'libvlc.so','libc++_shared.so','libxamarin-app.so') {
            if (-not $archive.GetEntry("lib/arm64-v8a/$name")) { throw "APK is missing $name" }
        }
    } finally { $archive.Dispose() }
    $output = Join-Path $script:ProjectRoot 'artifacts\android\VaultMedia.apk'
    New-Item -ItemType Directory -Force (Split-Path -Parent $output) | Out-Null
    Copy-Item -LiteralPath $signed.FullName -Destination $output
    Write-Host "APK ready: $output"
} finally {
    $env:VAULT_BUILD_ROOT = $previousBuildRoot
    $env:ZIG_GLOBAL_CACHE_DIR = $previousZigCache
    Pop-Location
}
