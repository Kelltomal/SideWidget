using System.Text.Json;

namespace SideWidget.Core;

public sealed record GlassAppearance(int Transparency=87, int Blur=17, int Refraction=0, int Dispersion=0, int Gloss=0, bool DistortImage=true, int FishEye=14, bool TextOutline=true)
{
    public static GlassAppearance Default { get; } = new();

    public void Validate()
    {
        if (Transparency is <0 or >100 || Blur is <0 or >100 || Refraction is <0 or >100 ||
            Dispersion is <0 or >100 || Gloss is <0 or >100 || FishEye is <0 or >100)
            throw new CommandFault("settings", "Значения оформления должны быть от 0 до 100.");
    }

    public GlassAppearance Apply(JsonElement properties) => new(
        ReadPercent(properties, "transparency", Transparency),
        ReadPercent(properties, "blur", Blur),
        ReadPercent(properties, "refraction", Refraction),
        ReadPercent(properties, "dispersion", Dispersion),
        ReadPercent(properties, "gloss", Gloss),
        ReadDistortImage(properties),
        ReadPercent(properties, "fishEye", FishEye),
        properties.TryGetProperty("textOutline", out var outline) ? outline.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new CommandFault("settings", "Обводка текста должна быть включена или выключена.")
        } : TextOutline);

    bool ReadDistortImage(JsonElement properties)
    {
        if (!properties.TryGetProperty("distortImage", out var value)) return DistortImage;
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
        throw new CommandFault("settings", "Искажение изображения должно быть включено или выключено.");
    }

    static int ReadPercent(JsonElement properties, string name, int current)
    {
        if (!properties.TryGetProperty(name, out var value)) return current;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        throw new CommandFault("settings", "Значения оформления должны быть от 0 до 100.");
    }
}
