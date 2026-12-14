[CmdletBinding()]
param(
    [string]$NextMusicProfile = (Join-Path $env:APPDATA 'next-music'),
    [switch]$Verify,
    [ValidateRange(2, 300)][int]$TimeoutSeconds = 120
)

$ErrorActionPreference = 'Stop'
$addon = Join-Path $NextMusicProfile 'Addons/SideWidget/sidewidget.js'
$keyPath = Join-Path $env:LOCALAPPDATA 'SideWidget/NextMusic/bridge.key'
if (!(Test-Path -LiteralPath $addon -PathType Leaf)) { throw 'NO_FILE — Подключите Next Music в SideWidget.' }
if (!(Test-Path -LiteralPath $keyPath -PathType Leaf)) { throw 'NO_KEY — Обновите дополнение Next Music в SideWidget.' }
$key = [IO.File]::ReadAllText($keyPath).Trim()
$scriptText = [IO.File]::ReadAllText($addon)
if ($key -cnotmatch '^[a-fA-F0-9]{64}$' -or !$scriptText.Contains($key)) { throw 'KEY_MISMATCH — Обновите дополнение Next Music в SideWidget.' }
'Файл дополнения и ключ на диске совпадают.'
$template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'sidewidget.js'))
if ($template.Replace('__SIDEWIDGET_KEY__', $key) -cne $scriptText) {
    Write-Warning 'Установленная версия дополнения отличается от версии в архиве.'
}
$config = Join-Path $NextMusicProfile 'Config.lua'
if ((Test-Path -LiteralPath $config) -and [IO.File]::ReadAllText($config) -match 'addons\s*=\s*\{\s*enable\s*=\s*false') {
    throw 'ADDONS_DISABLED — Включите дополнения в настройках Next Music и полностью выйдите через трей.'
}

if ($Verify) {
    # 0.4.24 has no /status. Read the actual add-on's response in the player
    # during one restart. The callback carries only a one-time ID and state.
    $nonce = [guid]::NewGuid().ToString('N')
    $probe = Join-Path (Split-Path -Parent $addon) "check-$nonce.early.js"
    $server = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $state = 'not-loaded'
    try {
        $server.Start(4)
        $port = $server.LocalEndpoint.Port
        $end = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
        $helper = @'
(() => {
    if (location.origin !== "https://music.yandex.ru") return;
    const marker = Symbol.for("sidewidget.nextmusic.v1");
    const states = ["starting","connected","rejected","unreachable","http-error","api-unavailable"];
    let sent;
    async function check() {
        if (Date.now() >= __EXPIRES__) return;
        const addon = window[marker];
        const state = states.includes(addon?.state) ? addon.state :
            addon ? "old" : window.nextmusicApi ? "missing" : "loading";
        if (state !== sent) {
            try {
                await fetch("http://127.0.0.1:__PORT__/__ID__/" + state, {
                    mode:"no-cors", credentials:"omit", cache:"no-store",
                    redirect:"error", referrerPolicy:"no-referrer", signal:AbortSignal.timeout(1500)
                });
                if (state === "connected" || state === "rejected") return;
                sent = state;
            } catch {}
        }
        setTimeout(check, 500);
    }
    void check();
})();
'@
        $helper = $helper.Replace('__EXPIRES__', [string]$end.ToUnixTimeMilliseconds()).Replace('__ID__', $nonce).Replace('__PORT__', [string]$port)
        [IO.File]::WriteAllText($probe, $helper)
        "Откройте Next Music сейчас. Если он уже открыт, выйдите через трей и запустите снова. Жду до $TimeoutSeconds с."
        while ([DateTimeOffset]::UtcNow -lt $end) {
            if (!$server.Pending()) { Start-Sleep -Milliseconds 100; continue }
            $client = $server.AcceptTcpClient()
            try {
                $client.ReceiveTimeout = 800
                $client.SendTimeout = 800
                $stream = $client.GetStream()
                $bytes = [byte[]]::new(1024)
                $count = $stream.Read($bytes, 0, $bytes.Length)
                $request = [Text.Encoding]::ASCII.GetString($bytes, 0, $count)
                if ($request -cnotmatch "^GET /$nonce/(loading|missing|old|starting|api-unavailable|rejected|unreachable|http-error|connected) HTTP/1\.[01]\r\n") { continue }
                $state = $Matches[1]
                $reply = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 204 No Content`r`nConnection: close`r`n`r`n")
                $stream.Write($reply, 0, $reply.Length)
                if ($state -eq 'connected') {
                    'POLL_OK — Дополнение загрузилось и получило ответ SideWidget на запрос очереди.'
                    return
                }
                if ($state -eq 'rejected') { throw 'KEY_REJECTED — SideWidget отклонил запрос. Перезапустите SideWidget и обновите дополнение.' }
                if ($state -eq 'unreachable') { 'Нет ответа от SideWidget. Перезапустите виджет, проверка продолжится.' }
            } catch [IO.IOException] { continue }
            finally { $client.Dispose() }
        }
        switch ($state) {
            'unreachable' { throw 'NO_BRIDGE — Нет ответа от 127.0.0.1:47832. Запустите SideWidget и проверьте порт.' }
            'http-error' { throw 'HTTP_ERROR — Сервис на порту 47832 вернул неожиданный ответ.' }
            'old' { throw 'OLD_ADDON — Загружена другая версия. Проверьте копии SideWidget в дополнениях Next Music.' }
            { $_ -in 'api-unavailable','loading','starting' } { throw 'NO_API — Проверьте версию Next Music, вход в Яндекс Музыку и загрузку плеера.' }
            default { throw 'NO_ADDON — Нет ответа дополнения. Проверьте профиль Next Music, включите дополнения и выйдите из плеера через трей.' }
        }
    } finally {
        $server.Stop()
        if (Test-Path -LiteralPath $probe) { Remove-Item -LiteralPath $probe -Force }
    }
}

$hosts = @(Get-Process -Name SideWidget.App -ErrorAction SilentlyContinue)
$players = @(Get-Process -Name 'Next Music' -ErrorAction SilentlyContinue)
if (!$hosts.Count) { throw 'Запустите SideWidget.' }
if (!$players.Count) { throw 'Запустите Next Music.' }
$listener = Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort 47832 -State Listen -ErrorAction SilentlyContinue
if (!$listener) { throw 'NO_BRIDGE — Перезапустите SideWidget после установки дополнения.' }
if ($listener.OwningProcess -notin $hosts.Id) { throw 'PORT_BUSY — Порт 47832 занимает другая программа.' }
# Never query /next from a check. It can take work away from the player.
Add-Type -AssemblyName System.Net.Http
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$http = [Net.Http.HttpClient]::new($handler)
try {
    $http.Timeout = [TimeSpan]::FromSeconds(3)
    $http.DefaultRequestHeaders.Add('X-SideWidget-Next-Music', $key)
    $response = $http.GetAsync('http://127.0.0.1:47832/status').GetAwaiter().GetResult()
    if ([int]$response.StatusCode -eq 404) { throw 'LEGACY — У этой версии SideWidget нет проверки связи. Запустите проверку с параметром -Verify.' }
    if ([int]$response.StatusCode -eq 403) { throw 'KEY_REJECTED — Перезапустите SideWidget и проверьте ключ дополнения.' }
    $null = $response.EnsureSuccessStatusCode()
    $state = ($response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json).state
    if ($state -eq 'connected') { 'POLL_OK — SideWidget получил запрос очереди от дополнения.'; return }
    if ($state -eq 'key-rejected') { throw 'KEY_REJECTED — Плеер отправляет неверный ключ. Обновите дополнение и выйдите из Next Music через трей.' }
    throw "NO_POLL — Нет свежих запросов очереди ($state). Полностью перезапустите Next Music."
} finally {
    $http.Dispose()
}
