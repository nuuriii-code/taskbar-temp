using System.Windows.Media;

namespace TaskbarTemp;

/// <summary>Цвета и форматирование температур — общие для плашки и карточки.</summary>
internal static class TempPalette
{
    public static readonly Color Cool = Color.FromRgb(0x6E, 0xE7, 0xB7);
    public static readonly Color Warm = Color.FromRgb(0xFC, 0xD3, 0x4D);
    public static readonly Color Hot = Color.FromRgb(0xFB, 0x92, 0x3C);
    public static readonly Color Critical = Color.FromRgb(0xF8, 0x71, 0x71);
    public static readonly Color Muted = Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF);

    public static Color For(double? value, double warn, double hot, double critical)
    {
        if (value is not double t)
            return Muted;
        if (t >= critical) return Critical;
        if (t >= hot) return Hot;
        if (t >= warn) return Warm;
        return Cool;
    }

    public static string FormatTemp(double? value) =>
        value is double t ? $"{Math.Round(t)}°" : "—°";

    public static string FormatPercent(double? value) =>
        value is double v ? $"{Math.Round(v)}%" : "—";

    public static string FormatClock(double? mhz)
    {
        if (mhz is not double v)
            return "—";
        return v >= 1000 ? $"{v / 1000.0:0.0} ГГц" : $"{v:0} МГц";
    }

    public static string FormatGb(double? bytes, string format = "0.0")
    {
        if (bytes is not double b || b < 0)
            return "—";
        return (b / 1073741824.0).ToString(format);
    }

    public static string FormatWatts(double? watts) =>
        watts is double w ? $"{Math.Round(w)} Вт" : "—";

    public static string FormatFan(double? value)
    {
        if (value is not double v)
            return "—";
        return v <= 100 ? $"{Math.Round(v)} %" : $"{Math.Round(v)} об/мин";
    }

    public static SolidColorBrush Brush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
