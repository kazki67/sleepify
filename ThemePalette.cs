using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SleepTimer;

internal static class ThemePalette
{
    public const string Classic = "Classic Black";
    public const string GlassWhite = "Liquid Glass White";
    public const string GlassBlack = "Liquid Glass Black";

    private static readonly Dictionary<string, Palette> Palettes = new()
    {
        [Classic] = new("#121212", "#171717", "#242424", "#353535", "#5B5B60", "#34343A"),
        ["Midnight"] = new("#091517", "#102226", "#183136", "#30545B", "#406D79", "#532638"),
        ["Ember"] = new("#1A1010", "#251818", "#422424", "#593835", "#905451", "#63343A"),
        ["Amethyst"] = new("#171020", "#22192B", "#332343", "#534365", "#775892", "#4E315F"),
        ["Frost"] = new("#101822", "#172430", "#263D50", "#476373", "#5A809B", "#32556B"),
        [GlassWhite] = new("#E3EAF5", "#E0FFFFFF", "#F4F7FF", "#A4B5CC", "#FFFFFF", "#BBD3F0"),
        [GlassBlack] = new("#10121A", "#CA171A25", "#292F41", "#4B5470", "#8897C1", "#394762")
    };

    public static string Apply(ResourceDictionary resources, string? name)
    {
        if (name is null || !Palettes.TryGetValue(name, out var palette))
        {
            name = Classic;
            palette = Palettes[Classic];
        }

        var glass = name is GlassWhite or GlassBlack;
        var light = name == GlassWhite;
        if (resources["CanvasBrush"] is LinearGradientBrush previous && !previous.IsFrozen)
            previous.GradientStops[1].BeginAnimation(GradientStop.OffsetProperty, null);

        resources["ThemeTextBrush"] = Solid(light ? "#172235" : "#FFFFFF");
        resources["Muted"] = Solid(light ? "#46546A" : "#B3B3B3");
        resources["ThemeErrorBrush"] = Solid(light ? "#952C28" : "#FFA59B");
        resources["CanvasBrush"] = glass ? GlassCanvas(palette) : Solid(palette.Canvas);
        resources["CardBrush"] = Solid(palette.Surface);
        resources["ThemeButtonBrush"] = Solid(palette.Surface);
        resources["ThemeHoverBrush"] = Solid(palette.Hover);
        resources["ThemeEdgeBrush"] = Solid(palette.Edge);
        resources["GlassEdgeBrush"] = Linear(palette.Glint, palette.Edge, palette.Glint);
        resources["GlassBrush"] = glass
            ? Linear(light ? "#EFFFFFFF" : "#D4262C3D", palette.Surface, light ? "#99D5E4FA" : "#9A1D263C")
            : Linear(palette.Hover, palette.Surface, palette.Glass);
        return name;
    }

    public static Brush Swatch(string name)
    {
        var palette = Palettes[name];
        return Linear(palette.Hover, palette.Edge, palette.Glass);
    }

    private static Brush GlassCanvas(Palette palette)
    {
        var brush = Linear(palette.Canvas, palette.Glass, palette.Canvas, freeze: false);
        if (SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
        {
            brush.GradientStops[1].BeginAnimation(GradientStop.OffsetProperty,
                new DoubleAnimation(0.12, 0.54, new Duration(TimeSpan.FromSeconds(1.4)))
                {
                    FillBehavior = FillBehavior.Stop,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                });
        }
        return brush;
    }

    private static Color ColorFrom(string value) => (Color)ColorConverter.ConvertFromString(value);

    private static SolidColorBrush Solid(string value)
    {
        var brush = new SolidColorBrush(ColorFrom(value));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush Linear(string start, string middle, string end, bool freeze = true)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops =
            [
                new GradientStop(ColorFrom(start), 0),
                new GradientStop(ColorFrom(middle), 0.54),
                new GradientStop(ColorFrom(end), 1)
            ]
        };
        if (freeze)
            brush.Freeze();
        return brush;
    }

    private sealed record Palette(string Canvas, string Surface, string Hover, string Edge, string Glint, string Glass);
}
