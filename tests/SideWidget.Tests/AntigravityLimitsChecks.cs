using SideWidget.Core;
using SideWidget.Infrastructure;
using System.Text.Json;

static class AntigravityLimitsChecks
{
    public static int Run()
    {
        var count = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("Antigravity: " + name);
            count++;
        }

        string Envelope(string action, object? args = null) =>
            JsonSerializer.Serialize(new { protocolVersion = 1, requestId = Guid.NewGuid().ToString(), actionId = action, @params = args ?? new { } }, Protocol.Json);

        Check(Protocol.Parse(Protocol.Origin, Envelope("antigravity.get")).ActionId == "antigravity.get", "get command");
        Check(Protocol.Parse(Protocol.Origin, Envelope("antigravity.file", new { path = "C:\\ag.json" })).ActionId == "antigravity.file", "file command");
        Check(Protocol.Parse(Protocol.Origin, Envelope("antigravity.save", new
        {
            weeklyPercent = 64,
            weeklyResetsAt = "2026-12-28T00:00:00Z",
            fiveHourPercent = 82,
            fiveHourResetsAt = "2026-12-22T05:00:00Z"
        })).ActionId == "antigravity.save", "save command");
        Check(Protocol.Parse(Protocol.Origin, Envelope("antigravity.clear")).ActionId == "antigravity.clear", "clear command");
        Check(Protocol.Parse(Protocol.Origin, Envelope("antigravity.refresh")).ActionId == "antigravity.refresh", "refresh command");

        var parsed = AntigravityLimitsParser.ParseStatusJson("""
        { "antigravity": { "weekly": { "usedPercent": 36 }, "fiveHour": { "remainingPercent": 82 } } }
        """);
        Check(parsed?.Weekly?.RemainingPercent == 64, "weekly from usedPercent");
        Check(parsed?.FiveHour?.RemainingPercent == 82, "fiveHour remaining");

        var now = new DateTimeOffset(2026, 12, 22, 2, 0, 0, TimeSpan.Zero);
        var agyParsed = AntigravityLimitsParser.ParseAgyUsageJson("""
        {
          "command": {
            "data": {
              "groups": [
                {
                  "name": "Gemini Models",
                  "buckets": [
                    { "id": "gemini-5h", "remaining_fraction": 0.70, "reset_time": "2026-12-22T05:00:00Z" },
                    { "id": "gemini-weekly", "remaining_fraction": 0.55, "reset_time": "2026-12-28T00:00:00Z" }
                  ]
                },
                {
                  "name": "Claude and GPT models",
                  "buckets": [
                    { "id": "3p-weekly", "remaining_fraction": 0.50, "reset_time": "2026-12-28T00:00:00Z" },
                    { "id": "3p-5h", "remaining_fraction": 1.0, "reset_time": "2026-12-22T05:00:00Z" }
                  ]
                }
              ]
            }
          }
        }
        """, now);
        Check(agyParsed?.FiveHour?.RemainingPercent == 70, "agy gemini 5h fraction");
        Check(agyParsed?.Weekly?.RemainingPercent == 55, "agy gemini weekly not shadowed by 3p");
        Check(agyParsed?.Groups?.Count == 2, "agy preserves both groups");

        var dir = Path.Combine(Path.GetTempPath(), "SideWidget-ag-limits-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new Store(dir);
            var service = new AntigravityLimitsService(store);
            var empty = service.Get();
            Check(!empty.Available && empty.Source == "none", "initial empty");
            Check(AntigravityQuotaIndicator.Create(true, false, empty) is null, "hidden when empty and not running");
            Check(AntigravityQuotaIndicator.Create(true, true, empty)?.WeeklyText == "—", "unknown ring when running");

            var manual = service.SaveManual(55, null, 75, null);
            Check(manual.Available && manual.Source == "manual", "manual saved");
            Check(AntigravityQuotaIndicator.Create(true, false, manual)?.WeeklyText == "55", "indicator weekly text");

            var file = Path.Combine(dir, "ag.json");
            File.WriteAllText(file, """{ "weekly": { "remainingPercent": 90 }, "5h": 40 }""");
            var fromFile = service.SetStatusFilePath(file);
            Check(fromFile.Source == "file" && fromFile.Weekly?.RemainingPercent == 90 && fromFile.FiveHour?.RemainingPercent == 40, "file overrides manual");

            var cleared = service.SetStatusFilePath(null);
            Check(cleared.Source == "manual", "disconnecting file falls back to manual");
            Check(service.ClearManual().Source == "none", "clear manual");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        return count;
    }
}
