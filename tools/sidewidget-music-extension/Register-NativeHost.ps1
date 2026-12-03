[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SideWidgetExecutable,
    [ValidatePattern('^[a-p]{32}$')][string]$ExtensionId,
    [ValidateSet('Chrome', 'Edge', 'Vivaldi')][string]$Browser = 'Chrome'
)

$ErrorActionPreference = 'Stop'
if (-not $ExtensionId) {
    $manifestKey = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'manifest.json') -Raw | ConvertFrom-Json).key
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try { $digest = $sha256.ComputeHash([Convert]::FromBase64String($manifestKey)) }
    finally { $sha256.Dispose() }
    $letters = 'abcdefghijklmnop'
    $extensionHex = [BitConverter]::ToString($digest, 0, 16).Replace('-', '')
    $ExtensionId = -join ($extensionHex.ToCharArray() | ForEach-Object { $letters[[Convert]::ToInt32([string]$_, 16)] })
}
$executable = (Get-Item -LiteralPath $SideWidgetExecutable).FullName
if ([IO.Path]::GetFileName($executable) -ine 'SideWidget.App.exe') {
    throw 'Укажите SideWidget.App.exe из текущей сборки.'
}

$directory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'SideWidget\native-messaging'
[IO.Directory]::CreateDirectory($directory) | Out-Null
$manifest = Join-Path $directory "com.sidewidget.music.$($Browser.ToLowerInvariant()).json"
$definition = @{
    name = 'com.sidewidget.music'
    description = 'SideWidget Yandex Music bridge'
    path = $executable
    type = 'stdio'
    allowed_origins = @("chrome-extension://$ExtensionId/")
}
[IO.File]::WriteAllText($manifest, ($definition | ConvertTo-Json -Compress))
$vendor = switch ($Browser) {
    'Edge' { 'Microsoft\Edge' }
    'Vivaldi' { 'Vivaldi' }
    default { 'Google\Chrome' }
}
$key = "HKCU:\Software\$vendor\NativeMessagingHosts\com.sidewidget.music"
New-Item -Path $key -Force | Out-Null
Set-Item -LiteralPath $key -Value $manifest
if ($Browser -eq 'Vivaldi') {
    $chromiumKey = 'HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.sidewidget.music'
    if (-not (Test-Path -LiteralPath $chromiumKey)) {
        New-Item -Path $chromiumKey -Force | Out-Null
        Set-Item -LiteralPath $chromiumKey -Value $manifest
    }
}
Write-Output "Расширение зарегистрировано для $Browser. Откройте SideWidget и нажмите на значок расширения."
