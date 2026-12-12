using SideWidget.Core;
using SideWidget.Remote;

namespace SideWidget.App;

sealed partial class Controller
{
    // These commands are only exposed to the trusted desktop WebView.
    async Task<object> MusicQueueCommand(Command c)
    {
        var music = phoneRemote ?? throw new CommandFault("media", phoneRemoteError ?? "Плеер ещё загружается.");
        var p = c.Params;
        string Id() => Protocol.Text(p, "id", 32);
        var withHistory = c.ActionId == "music.queue.get" && p.TryGetProperty("history", out var flag) && flag.GetBoolean();
        try
        {
            switch (c.ActionId)
            {
                case "music.queue.add":
                case "music.queue.now":
                    var url = YandexTrack.NormalizeLink(Protocol.Text(p, "trackUrl", 1024));
                    await music.LocalTrack(new(c.RequestId, c.ActionId == "music.queue.add" ? "queue.add" : "track", TrackUrl: url));
                    break;
                case "music.queue.play":
                    await music.LocalTrack(new(c.RequestId, "queue.play") { QueueId = Id() });
                    break;
                case "music.queue.move":
                    music.MoveTrack(Id(), p.TryGetProperty("beforeId", out _) ? Protocol.Text(p, "beforeId", 32) : null);
                    break;
                case "music.queue.remove":
                    music.RemoveTrack(Id());
                    break;
                case "music.history.clear":
                    if (await Confirm("Очистить историю музыки?", "Сохранённые треки будут удалены из истории на этом ПК. Очередь останется."))
                        desktopState.MusicHistory.Clear();
                    withHistory = true;
                    break;
            }
            return new
            {
                queue = music.QueueState(),
                history = withHistory ? desktopState.MusicHistory.Entries() : null,
                historySaveFailed = desktopState.MusicHistory.SaveFailed
            };
        }
        catch (RemoteFault fault) { throw new CommandFault("media", fault.Message); }
    }
}
