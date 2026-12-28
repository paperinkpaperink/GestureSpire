using Godot;

namespace GestureSpire.Runtime;

/// <summary>Shared font resolution for the overlay: the game's own font when it can render Chinese, otherwise a
/// Windows Chinese system font.</summary>
internal static class HudFonts
{
    private static Font? _cached;

    public static Font Get(Control control)
    {
        if (_cached != null)
        {
            return _cached;
        }
        var themeFont = control.GetThemeDefaultFont();
        if (themeFont != null && themeFont.HasChar('手'))
        {
            _cached = themeFont;
        }
        else
        {
            _cached = new SystemFont
            {
                FontNames = new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Noto Sans CJK SC", "sans-serif" },
            };
        }
        return _cached;
    }
}
