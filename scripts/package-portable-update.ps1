param(
    [Parameter(Mandatory)][string]$PortableArchive,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '\A\d+\.\d+\.\d+\z') { throw 'Invalid release version.' }

$repository = 'Kelltomal/SideWidget'
$archive = (Get-Item -LiteralPath $PortableArchive).FullName
$output = Split-Path $archive
$inventory = Join-Path $output "SideWidget-$Version-portable-files.json"
$update = Join-Path $output "SideWidget-$Version-portable-update-win-x64.zip"
$root = Split-Path $PSScriptRoot -Parent
$dotnet = Join-Path $root '.tools/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }
$project = Join-Path $root 'tools/SideWidget.Distribution'

& $dotnet run --project $project -c Release -- inventory $archive $inventory
if ($LASTEXITCODE) { throw 'Portable inventory export failed.' }
$releases = Invoke-RestMethod -Uri "https://api.github.com/repos/$repository/releases?per_page=30" -TimeoutSec 20
$prior = $releases | Where-Object {
    !$_.draft -and !$_.prerelease -and $_.tag_name -match '\Av\d+\.\d+\.\d+\z' -and
        [version]$_.tag_name.Substring(1) -lt [version]$Version
} | Sort-Object { [version]$_.tag_name.Substring(1) } -Descending | Select-Object -First 1
if (!$prior) { return }
$old = $prior.tag_name.Substring(1)
$asset = $prior.assets | Where-Object {
    $_.name -eq "SideWidget-$old-portable-files.json" -and $_.digest -match '\Asha256:[0-9a-f]{64}\z'
} | Select-Object -First 1
$extension = '.json'
if (!$asset) {
    $asset = $prior.assets | Where-Object {
        $_.name -eq "SideWidget-$old-portable-win-x64.zip" -and $_.digest -match '\Asha256:[0-9a-f]{64}\z'
    } | Select-Object -First 1
    $extension = '.zip'
}
if (!$asset) { return }

$previous = Join-Path $output ('.baseline-' + [Guid]::NewGuid().ToString('N') + $extension)
try {
    $url = "https://github.com/$repository/releases/download/$($prior.tag_name)/$($asset.name)"
    Invoke-WebRequest -Uri $url -OutFile $previous -TimeoutSec 180
    $digest = (Get-FileHash -LiteralPath $previous -Algorithm SHA256).Hash.ToLowerInvariant()
    if (('sha256:' + $digest) -cne $asset.digest -or (Get-Item -LiteralPath $previous).Length -ne $asset.size) {
        throw 'Prior Portable release failed verification.'
    }
    & $dotnet run --project $project -c Release -- delta $archive $previous $update
    if ($LASTEXITCODE) { throw 'Portable update packaging failed.' }
    if ((Get-Item -LiteralPath $update).Length -ge (Get-Item -LiteralPath $archive).Length) {
        Remove-Item -LiteralPath $update
        return
    }
    $hash = (Get-FileHash -LiteralPath $update -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetFileName($update))" | Set-Content -LiteralPath "$update.sha256" -Encoding ascii
} finally {
    if (Test-Path -LiteralPath $previous) { Remove-Item -LiteralPath $previous }
}
