$ErrorActionPreference = 'Stop'
$script:ProjectRoot = Split-Path -Parent $PSScriptRoot
$script:Dotnet = Join-Path $script:ProjectRoot '.tools\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $script:Dotnet)) {
    $script:Dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
}
$env:DOTNET_ROOT = Split-Path -Parent $script:Dotnet
$env:DOTNET_CLI_HOME = Join-Path $script:ProjectRoot '.tools\cli-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:APPDATA = Join-Path $script:ProjectRoot '.tools\appdata'
$env:LOCALAPPDATA = Join-Path $script:ProjectRoot '.tools\localappdata'
$env:NUGET_PACKAGES = Join-Path $script:ProjectRoot '.tools\packages'
New-Item -ItemType Directory -Force $env:APPDATA,$env:LOCALAPPDATA,(Join-Path $script:ProjectRoot '.tools\nuget') | Out-Null

function Invoke-Dotnet {
    & $script:Dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed with exit code $LASTEXITCODE" }
}
