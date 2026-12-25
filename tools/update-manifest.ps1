[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$Changes,
    [version]$TargetAbi = '12.4.0.0'
)
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $manifest = Get-Content manifest.json -Raw | ConvertFrom-Json -NoEnumerate
    $plugin = $manifest[0]
    $tag = "v$Version"
    $name = "NetzkinoView-$Version.zip"
    $path = "artifacts/$name"
    $url = "https://github.com/MoCommitz/NetzkinoView/releases/download/$tag/$name"
    $release = Invoke-RestMethod "https://api.github.com/repos/MoCommitz/NetzkinoView/releases/tags/$tag"
    if ($release.draft -or $release.prerelease -or $url -notin $release.assets.browser_download_url) {
        throw 'Stabiles Release mit ZIP fehlt.'
    }
    $remote = Invoke-WebRequest $url -TimeoutSec 60
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$remote.Content))
    if ($hash -ne (Get-FileHash $path).Hash) { throw 'Release und lokales ZIP unterscheiden sich.' }
    $entry = [ordered]@{
        version = "$Version.0"
        changelog = $Changes
        timestamp = ([datetimeoffset]$release.published_at).UtcDateTime.ToString('yyyy-MM-ddTHH:mm:ssZ')
        sourceUrl = $url
        checksum = (Get-FileHash $path -Algorithm MD5).Hash.ToLowerInvariant()
        targetAbi = $TargetAbi.ToString()
    }
    if ($plugin.versions.Count -and [version]$entry.version -le [version]$plugin.versions[0].version) {
        throw 'Neue Version muss höher sein als die zuletzt veröffentlichte.'
    }
    $plugin.versions = @($entry) + @($plugin.versions)
    ConvertTo-Json -InputObject $manifest -Depth 8 | Set-Content manifest.json -Encoding utf8NoBOM
} finally {
    Pop-Location
}
