using System.Globalization;
using System.Text.Json;

namespace SideWidget.Core;

public static class AppearanceColor
{
    public static bool IsValid(string? color) => color is null ||
        color.Length == 7 && color[0] == '#' && color.AsSpan(1).ToString().All(char.IsAsciiHexDigit);

    public static string? Read(JsonElement parameters, string key, string? current)
    {
        if (!parameters.TryGetProperty(key, out var value)) return current;
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } color && IsValid(color))
            return color.ToUpperInvariant();
        throw new CommandFault("settings", "Выберите цвет в формате #RRGGBB.");
    }

    public static string Mix(string basis, string tint, int percent)
    {
        int MixChannel(int index)
        {
            var a = byte.Parse(basis.AsSpan(index, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var b = byte.Parse(tint.AsSpan(index + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return (a * (100 - percent) + b * percent + 50) / 100;
        }
        return $"{MixChannel(0):X2}{MixChannel(2):X2}{MixChannel(4):X2}";
    }
}
