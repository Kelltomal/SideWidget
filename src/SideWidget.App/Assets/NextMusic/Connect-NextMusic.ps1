[CmdletBinding()]
param(
    [string]$NextMusicProfile = (Join-Path $env:APPDATA 'next-music')
)

$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath (Join-Path $NextMusicProfile 'Addons') -PathType Container)) {
    throw 'Open Next Music once, then rerun the script. Use -NextMusicProfile for a portable profile.'
}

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
if ($key -cnotmatch '^[a-f0-9]{64}$') { throw 'Invalid SideWidget bridge key.' }

$addon = Join-Path $NextMusicProfile 'Addons/SideWidget'
[IO.Directory]::CreateDirectory($addon) | Out-Null
$template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sidewidget.js'))
[IO.File]::WriteAllText((Join-Path $addon 'sidewidget.js'), $template.Replace('__SIDEWIDGET_KEY__', $key))
'SideWidget add-on is installed. Restart Next Music to load it.'
