param([switch]$Android, [switch]$Offline, [switch]$Test, [switch]$JitTestPackage, [string]$AndroidSdkDirectory, [string]$JavaSdkDirectory)
. "$PSScriptRoot\environment.ps1"
Push-Location $script:ProjectRoot
try {
    $restore = @('--configfile', (Join-Path $script:ProjectRoot 'NuGet.Config'))
    if ($Offline) { $restore += @('--source', (Join-Path $script:ProjectRoot '.tools\nuget')) }
    if ($Test) {
        foreach ($testProject in @('tests/VaultMedia.Specs', 'tests/VaultMedia.PlaybackSpecs')) {
            Invoke-Dotnet restore $testProject @restore
            Invoke-Dotnet run --project $testProject -c Release --no-restore '-p:UseSharedCompilation=false'
        }
    }
    Invoke-Dotnet restore src/VaultMedia.Cli @restore
    Invoke-Dotnet build src/VaultMedia.Cli -c Release --no-restore '-p:UseSharedCompilation=false'
    Invoke-Dotnet restore src/VaultMedia.Windows @restore
    Invoke-Dotnet publish src/VaultMedia.Windows -c Release --no-restore --self-contained false '-p:UseSharedCompilation=false' -o artifacts/windows
    if ($Android) {
        & "$PSScriptRoot\build-android.ps1" -Online:(!$Offline) -JitTestPackage:$JitTestPackage -AndroidSdkDirectory $AndroidSdkDirectory -JavaSdkDirectory $JavaSdkDirectory
    }
} finally { Pop-Location }
