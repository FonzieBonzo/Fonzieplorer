using System.Windows;
using System.Windows.Media;

namespace Fonzieplorer;

public static class ThemeManager
{
    // key -> (dark, light)
    private static readonly (string Key, string Dark, string Light)[] Palette =
    {
        ("BgBrush",          "#191919", "#FFFFFF"),
        ("StripBrush",       "#141414", "#E9E9E9"),
        ("ChromeBrush",      "#202020", "#F3F3F3"),
        ("SurfaceBrush",     "#2B2B2B", "#FFFFFF"),
        ("HoverBrush",       "#2D2D2D", "#E9E9E9"),
        ("PressedBrush",     "#383838", "#DCDCDC"),
        ("SelectedBrush",    "#3A3F47", "#CCE4F7"),
        ("LineBrush",        "#3C3C3C", "#D0D0D0"),
        ("TextBrush",        "#FFFFFF", "#1A1A1A"),
        ("SubTextBrush",     "#C8C8C8", "#5E5E5E"),
        ("AccentBrush",      "#60CDFF", "#0067C0"),
        ("PopupBorderBrush", "#454545", "#CFCFCF"),
        ("ThumbBrush",       "#6E6E6E", "#9E9E9E"),
        ("ThumbHoverBrush",  "#9A9A9A", "#7A7A7A"),
        ("ThumbDragBrush",   "#B5B5B5", "#5A5A5A"),
        ("TabHoverBrush",    "#222222", "#DADADA"),
        ("SelectionHiBrush", "#3A7CA8", "#99C9EF"),
    };

    public static event Action? Changed;

    public static void Apply(bool dark)
    {
        var res = Application.Current.Resources;
        foreach (var (key, d, l) in Palette)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? d : l));
            b.Freeze();
            res[key] = b;
        }
        Native.SetMenuDarkMode(dark);
        Changed?.Invoke();
    }
}
