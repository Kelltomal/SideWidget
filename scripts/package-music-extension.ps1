[CmdletBinding()]
param(
    [string]$Tag,
    [string]$OutputDirectory = 'artifacts/music-extension'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = Join-Path $root 'tools/sidewidget-music-extension'
$manifest = Get-Content -LiteralPath (Join-Path $source 'manifest.json') -Raw | ConvertFrom-Json
$version = $manifest.version
if ($version -notmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z' -or
    $version -eq '0.0.0' -or ($version.Split('.') | Where-Object { [long]$_ -gt 65535 })) {
    throw 'The extension manifest needs a valid three-part Chromium version.'
}
if ($Tag -and $Tag -cne "music-extension-v$version") {
    throw "Expected music-extension-v$version, got $Tag."
}

$files = @('manifest.json', 'worker.mjs', 'playback.mjs', 'context-menu.mjs', 'Register-NativeHost.ps1',
    'browser-player.mjs', 'lan-player.mjs', 'player-page.js', 'popup.html', 'popup.css', 'popup.mjs', 'popup-library.mjs')
$files = @($files | ForEach-Object { (Get-Item -LiteralPath (Join-Path $source $_)).FullName })
$files += (Get-Item -LiteralPath (Join-Path $root 'src/SideWidget.Web/src/optical-buttons.mjs')).FullName
$files += (Get-Item -LiteralPath (Join-Path $root 'src/SideWidget.Web/src/button-geometry.css')).FullName
$files += (Get-Item -LiteralPath (Join-Path $root 'src/SideWidget.Web/public/fonts/MedeoSansVariable.woff2')).FullName
$files += (Get-Item -LiteralPath (Join-Path $root 'licenses/Medeo-OFL.txt')).FullName
[IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)) | Out-Null
$archive = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) "SideWidget-Music-Extension-$version.zip"
Compress-Archive -LiteralPath $files -DestinationPath $archive -Force
$archive
