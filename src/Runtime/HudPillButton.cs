using Godot;

namespace GestureSpire.Runtime;

/// <summary>
/// Small on-screen pill button drawn above the HUD. It works with both input styles:
///   * mouse (normal mouse mode): a left click reaches <see cref="_GuiInput"/>;
///   * game focus navigation (gesture mode): FocusMode is All, so the selection can move onto it and the
///     ui_select / ui_accept action (scissors gesture) activates it while it holds the focus.
/// </summary>
internal sealed partial class HudPillButton : Control
{
    internal string Label = "";
    internal Color Accent = new(0.40f, 0.95f, 0.55f, 1f);
    internal Action? PressedAction;

    private bool _hover;
    private bool _focused;
    private string _lastDrawnLabel = "";
    private Color _lastDrawnAccent = Colors.Transparent;
    private bool _lastDrawnFocus;

    public override void _Ready()
    {
        FocusMode = FocusModeEnum.All;
        MouseFilter = MouseFilterEnum.Stop;
        ProcessMode = ProcessModeEnum.Always;
        MouseEntered += () => { _hover = true; QueueRedraw(); };
        MouseExited += () => { _hover = false; QueueRedraw(); };
        FocusEntered += () => { _focused = true; QueueRedraw(); };
        FocusExited += () => { _focused = false; QueueRedraw(); };
    }

    internal void SetLabel(string text, Color accent)
    {
        Label = text;
        Accent = accent;
        if (text != _lastDrawnLabel || accent != _lastDrawnAccent || _focused != _lastDrawnFocus)
        {
            QueueRedraw();
        }
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed)
        {
            PressedAction?.Invoke();
            AcceptEvent();
        }
        else if (@event is InputEventAction a && a.Pressed && (a.Action == "ui_select" || a.Action == "ui_accept"))
        {
            PressedAction?.Invoke();
            AcceptEvent();
        }
    }

    public override void _Draw()
    {
        var font = HudFonts.Get(this);
        Vector2 size = Size;
        _lastDrawnLabel = Label;
        _lastDrawnAccent = Accent;
        _lastDrawnFocus = _focused;

        Color bg = _focused
            ? new Color(0.16f, 0.18f, 0.22f, 0.96f)
            : _hover ? new Color(0.12f, 0.14f, 0.18f, 0.92f) : new Color(0.05f, 0.06f, 0.09f, 0.80f);
        Color border = _focused ? Accent : new Color(Accent.R, Accent.G, Accent.B, 0.60f);
        DrawRect(new Rect2(0f, 0f, size.X, size.Y), bg);
        DrawRect(new Rect2(0f, 0f, size.X, size.Y), border, filled: false, width: _focused ? 2.5f : 1.5f, antialiased: true);
        DrawCircle(new Vector2(15f, size.Y * 0.5f), 4.5f, Accent);
        DrawString(font, new Vector2(27f, size.Y * 0.5f + 6f), Label, HorizontalAlignment.Left, -1, 16, new Color(0.96f, 0.96f, 0.94f, 1f));
    }
}
