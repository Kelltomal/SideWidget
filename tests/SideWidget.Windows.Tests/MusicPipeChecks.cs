using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using SideWidget.App;

static class MusicPipeChecks
{
    // Use two private pipes. Only the fake browser below ever receives a player command.
    public static async Task Run()
    {
        var directory = Directory.CreateTempSubdirectory("SideWidget.pipe.");
        try
        {
            await Exercise(directory.FullName, true);
            await Exercise(directory.FullName, false);
            Console.WriteLine("PASS isolated native relay, large history, interleaved player confirmation and limited extension");
        }
        finally { directory.Delete(recursive: true); }
    }

    static async Task Exercise(string directory, bool trusted)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = limit.Token;
        var name = "SideWidget.test." + Guid.NewGuid().ToString("N");
        using var desktop = new YandexMusicBridge(directory, pipeName: name);
        const string url = "https://music.yandex.ru/track/712";
        var requests = 0;
        var completed = false;
        desktop.Library = async message =>
        {
            Interlocked.Increment(ref requests);
            if (message.TryGetProperty("body", out _))
            {
                await desktop.Play(url, () => true, "browser:Chrome", false);
                completed = true;
                return new { accepted = true };
            }
            return new { history = new { version = "one", entries = Enumerable.Range(0, 200).Select(i =>
                new { title = new string('Я',240), artist = new string('я',240), id = i, url }) } };
        };
        desktop.Listen();
        using var pipe = new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous);
        await pipe.ConnectAsync(token);
        using var relay = new NamedPipeServerStream(name+".test",PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        using var browser = new NamedPipeClientStream(".",name+".test",PipeDirection.InOut,PipeOptions.Asynchronous);
        var wait = relay.WaitForConnectionAsync(token);
        await browser.ConnectAsync(token);
        await wait;
        var connection = YandexMusicBridge.Relay(pipe,relay,relay,trusted);
        var greeting = await Read();
        Assert(greeting.GetProperty("ready").GetBoolean() && greeting.GetProperty("library").GetBoolean() == trusted);
        var requestId = Guid.NewGuid();
        if (!trusted)
        {
            await Write(new { type = "library-request", requestId });
            await Handshake();
            Assert(requests == 0);
        }
        else
        {
            await Handshake();
            await Write(new { type = "library-request", requestId, body = new { command = "queue.play" } });
            var player = await Read();
            Assert(player.GetProperty("trackUrl").GetString() == url);
            var snapshot = Guid.NewGuid();
            await Write(new { type = "library-request", requestId = snapshot, historyVersion = "*" });
            var history = await Read();
            Assert(history.GetProperty("requestId").GetGuid() == snapshot);
            Assert(history.GetProperty("state").GetProperty("history").GetProperty("entries").GetArrayLength() == 200);
            Assert(!completed && requests == 2);
            await Write(new { ok = true });
            var result = await Read();
            Assert(completed && result.GetProperty("ok").GetBoolean() && result.GetProperty("requestId").GetGuid() == requestId);
        }
        browser.Dispose();
        await connection.WaitAsync(token);

        static void Assert(bool value)
        {
            if (!value) throw new InvalidOperationException("Unexpected native library frame.");
        }
        async Task Handshake()
        {
            await Write(new { supportsPlayingTab = true, backgroundPlayback = true });
            while (!desktop.ConnectedBrowsers().Contains("Chrome")) await Task.Delay(10,token);
        }
        async Task Write(object value)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            await browser.WriteAsync(BitConverter.GetBytes(bytes.Length),token);
            await browser.WriteAsync(bytes,token);
        }
        async Task<JsonElement> Read()
        {
            var header = new byte[4];
            await browser.ReadExactlyAsync(header,token);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            Assert(length is > 0 and < 1048576);
            var buffer = new byte[length];
            await browser.ReadExactlyAsync(buffer,token);
            return JsonSerializer.Deserialize<JsonElement>(buffer);
        }
    }
}
