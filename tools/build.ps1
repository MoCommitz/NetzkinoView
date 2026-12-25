[CmdletBinding()]
param([switch]$WithLocalSnapshot)

$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $dotnet = 'dotnet'
    if (Test-Path .sdk/dotnet.exe) {
        $env:DOTNET_ROOT = (Resolve-Path .sdk).Path
        $env:DOTNET_CLI_HOME = Join-Path $PWD '.cli'
        $dotnet = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
    }
    & $dotnet build NetzkinoView.slnx -c Release -m:1 --no-restore -p:UseSharedCompilation=false
    if ($LASTEXITCODE) { throw 'Build fehlgeschlagen' }
    $filter = 'Category!=Live'
    if (!$WithLocalSnapshot) { $filter += '&Category!=LocalSnapshot' }
    $options = @('--filter', $filter)
    & $dotnet test tests/Tests.csproj -c Release --no-build --no-restore @options
    if ($LASTEXITCODE) { throw 'Tests fehlgeschlagen' }
    $dll = Get-Item src/bin/Release/net10.0/Jellyfin.Plugin.NetzkinoView.dll
    $version = [System.Reflection.AssemblyName]::GetAssemblyName($dll.FullName).Version.ToString(3)
    New-Item -ItemType Directory artifacts -Force | Out-Null
    $zip = "artifacts/NetzkinoView-$version.zip"
    Compress-Archive -LiteralPath $dll.FullName -DestinationPath $zip -Force
    Get-FileHash $zip -Algorithm SHA256
} finally {
    Pop-Location
}
