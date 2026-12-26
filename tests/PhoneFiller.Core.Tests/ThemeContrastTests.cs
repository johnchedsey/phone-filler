using System.Globalization;
using System.Text.RegularExpressions;

namespace PhoneFiller.Core.Tests;

/// <summary>
/// WCAG 2.2 AA contrast of the App's colours (Themes/Light.xaml and Dark.xaml): 4.5:1 for text (1.4.3), 3:1 for control
/// borders, icons and the focus ring (1.4.11). Greyed-out controls are exempt. Add a pair when a colour is used in a new place.
/// </summary>
public class ThemeContrastTests
{
    // Text colour: the backgrounds it appears on.
    private static readonly (string Text, string[] On)[] TextPairs =
    [
        ("Text", ["Surface", "Panel", "InputBg", "ControlBg", "PopupBg", "HeaderBg", "RowHover", "RowSelected", "RowInactive", "BannerBg", "AttentionBg", "InfoStrip", "IncludeBg", "ExcludeBg", "NavHover"]),
        ("Muted", ["Surface", "Panel", "InputBg", "AttentionBg", "InfoStrip", "RowSelected", "RowInactive", "RowHover", "PopupBg"]),
        ("Accent", ["Surface", "AccentSoft", "NavHover"]),
        ("Good", ["Surface", "Panel"]),
        ("Bad", ["Surface", "Panel", "ControlBg"]),
        ("Warn", ["Surface", "Panel", "InputBg", "AttentionBg", "RowSelected", "RowInactive", "RowHover"]),
        ("WarnStrong", ["InputBg", "RowSelected", "RowInactive", "RowHover"]),
        ("StepTitleText", ["Surface"]),
        ("NoteText", ["NoteBg"]),
        ("White", ["AccentFill", "TargetBadge", "ProtectedBadge", "UnlockedBadge", "GridSelection", "GridSelectionInactive"]),
    ];

    private static readonly (string Part, string[] On)[] GraphicPairs =
    [
        ("ControlBorder", ["Surface", "Panel", "InputBg"]),
        ("InputBorder", ["Surface", "Panel", "InputBg"]),
        ("Focus", ["Surface", "Panel", "InputBg", "ControlBg", "AccentSoft", "RowSelected", "RowHover", "PopupBg", "ScrollTrack", "AttentionBg"]),
        ("RowSelectedBorder", ["InputBg"]), ("RowInactiveBorder", ["InputBg"]),
        ("GridSelection", ["Surface"]), ("GridSelectionInactive", ["Surface"]),
        ("ScrollThumb", ["ScrollTrack"]), ("ScrollThumbHover", ["ScrollTrack"]),
        ("SliderTrack", ["Surface"]), ("ProgressFill", ["ProgressTrack"]),
        ("AccentFill", ["Surface", "Panel"]), ("Idle", ["Surface"]), ("Good", ["Surface"]), ("Muted", ["HeaderBg", "ScrollTrack"]),
    ];

    // Button text while hovered or pressed: a see-through layer lies over the button's colour.
    private static readonly (string Text, string Under)[] OverlayPairs = [("Text", "ControlBg"), ("Text", "HeaderBg"), ("Bad", "ControlBg"), ("White", "AccentFill")];

    private static Dictionary<string, string> Load(string theme)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "PhoneFiller.App", "Themes"))) dir = dir.Parent;
        var xaml = File.ReadAllText(Path.Combine(dir!.FullName, "src", "PhoneFiller.App", "Themes", theme + ".xaml"));
        var colours = Regex.Matches(xaml, "x:Key=\"(\\w+)\" Color=\"#([0-9A-Fa-f]{6,8})\"").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        colours["White"] = "FFFFFF";
        return colours;
    }

    private static double[] Rgb(string hex) =>
        Enumerable.Range(0, 3).Select(i => (double)int.Parse(hex[^6..].Substring(i * 2, 2), NumberStyles.HexNumber)).ToArray();

    private static double Luminance(double[] rgb)
    {
        var c = rgb.Select(v => v / 255).Select(v => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4)).ToArray();
        return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2];
    }

    private static double Contrast(double[] a, double[] b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double[] Over(string overlay, string under)
    {
        var alpha = int.Parse(overlay[..2], NumberStyles.HexNumber) / 255.0;
        return Rgb(overlay).Zip(Rgb(under), (o, u) => o * alpha + u * (1 - alpha)).ToArray();
    }

    [Fact]
    public void Contrast_formula_matches_the_standard()
    {
        Assert.Equal(21, Contrast(Rgb("000000"), Rgb("FFFFFF")), 3);
        Assert.Equal(4.54, Contrast(Rgb("767676"), Rgb("FFFFFF")), 2);
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void Every_colour_pair_meets_AA(string theme)
    {
        var c = Load(theme);
        var pairs = TextPairs.SelectMany(p => p.On.Select(b => (Name: $"{p.Text} on {b}", Ratio: Contrast(Rgb(c[p.Text]), Rgb(c[b])), Min: 4.5)))
            .Concat(GraphicPairs.SelectMany(p => p.On.Select(b => (Name: $"{p.Part} on {b}", Ratio: Contrast(Rgb(c[p.Part]), Rgb(c[b])), Min: 3.0))))
            .Concat(new[] { "HoverOverlay", "PressedOverlay" }.SelectMany(o =>
                OverlayPairs.Select(p => (Name: $"{p.Text} on {p.Under} + {o}", Ratio: Contrast(Rgb(c[p.Text]), Over(c[o], c[p.Under])), Min: 4.5))));
        Assert.Empty(pairs.Where(p => p.Ratio < p.Min).Select(p => $"{p.Name}: {p.Ratio:0.00}, needs {p.Min}"));
    }

    [Fact]
    public void Both_themes_define_the_same_colours() => Assert.Equal(Load("Light").Keys.Order(), Load("Dark").Keys.Order());
}
