[CmdletBinding()]
param(
    [string]$NextMusicProfile = (Join-Path $env:APPDATA 'next-music'),
    [switch]$Verify,
    [ValidateRange(2, 300)][int]$TimeoutSeconds = 120
)

$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath (Join-Path $NextMusicProfile 'Addons') -PathType Container)) {
    throw 'Откройте Next Music один раз, затем повторите установку. Для переносной версии укажите -NextMusicProfile.'
}

$template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sidewidget.js'))
if (!$template.Contains('__SIDEWIDGET_KEY__')) { throw 'Повреждён шаблон дополнения. Распакуйте архив заново.' }
$directory = Join-Path $env:LOCALAPPDATA 'SideWidget/NextMusic'
[IO.Directory]::CreateDirectory($directory) | Out-Null
$keyPath = Join-Path $directory 'bridge.key'
if (!(Test-Path -LiteralPath $keyPath)) {
    $random = [byte[]]::new(32)
    $generator = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $generator.GetBytes($random) } finally { $generator.Dispose() }
    $key = ($random | ForEach-Object { $_.ToString('x2') }) -join ''
    try {
        $stream = [IO.File]::Open($keyPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        try {
            $bytes = [Text.Encoding]::ASCII.GetBytes($key)
            $stream.Write($bytes, 0, $bytes.Length)
        } finally { $stream.Dispose() }
    } catch [IO.IOException] {
        if (!(Test-Path -LiteralPath $keyPath)) { throw }
    }
}
$key = [IO.File]::ReadAllText($keyPath).Trim()
if ($key -cnotmatch '^[a-fA-F0-9]{64}$') { throw 'Повреждён ключ. Нажмите «Подключить Next Music» в SideWidget и повторите установку.' }

$addon = Join-Path $NextMusicProfile 'Addons/SideWidget'
[IO.Directory]::CreateDirectory($addon) | Out-Null
$path = Join-Path $addon 'sidewidget.js'
$content = $template.Replace('__SIDEWIDGET_KEY__', $key)
if (![IO.File]::Exists($path) -or [IO.File]::ReadAllText($path) -cne $content) {
    $temp = Join-Path $addon ([guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::WriteAllText($temp, $content)
        if ([IO.File]::Exists($path)) {
            [IO.File]::Replace($temp, $path, (Join-Path $directory 'sidewidget.js.bak'))
        } else {
            [IO.File]::Move($temp, $path)
        }
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
    }
}
'Дополнение SideWidget установлено. Для загрузки обновления полностью выйдите из Next Music через трей.'
if ($Verify) {
    & (Join-Path $PSScriptRoot 'Check-NextMusic.ps1') -NextMusicProfile $NextMusicProfile -Verify -TimeoutSeconds $TimeoutSeconds
}
