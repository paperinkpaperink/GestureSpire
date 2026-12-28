using Godot;
using GestureSpire.Gesture;

namespace GestureSpire.Runtime;

/// <summary>
/// Minimal draw-only overlay (never takes input): only the focus ring around the focused game control.
/// The ring colour encodes the gesture state; while the open palm is held for its context action
/// (end turn / proceed / skip) a thin circular progress arc is drawn around the ring. No text is drawn here;
/// the clickable "手势识别" / "设置" buttons are separate <see cref="HudPillButton"/> controls on a higher layer.
/// </summary>
internal sealed partial class HudOverlay : Control
{
    private static readonly Color ConfirmGold = new(1f, 0.76f, 0.28f, 1f);
    private static readonly Color EndTurnOrange = new(1f, 0.62f, 0.25f, 1f);
    private static readonly Color CancelBlue = new(0.45f, 0.72f, 1f, 1f);
    private static readonly Color ThinkPurple = new(0.74f, 0.58f, 1f, 1f);
    private static readonly Color FocusGreen = new(0.40f, 0.95f, 0.55f, 1f);
    private static readonly Color DimWhite = new(0.78f, 0.80f, 0.84f, 0.90f);
    private static readonly Color UnknownRed = new(0.95f, 0.55f, 0.40f, 0.85f);

    internal GestureRuntimeNode? Runtime;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetAnchorsPreset(LayoutPreset.FullRect);
        ProcessMode = ProcessModeEnum.Always;
    }

    public override void _Draw()
    {
        var runtime = Runtime;
        if (runtime == null || !runtime.Settings.ShowHud || runtime.PanelOpen)
        {
            return;
        }
        var controller = runtime.Controller;
        if (controller.State != ControlState.Armed || !runtime.HasFocusRect)
        {
            return;
        }
        Rect2 r = runtime.FocusRect;
        if (r.Size.X < 2f || r.Size.Y < 2f)
        {
            return;
        }

        Color ring;
        if (controller.IsThinking)
        {
            ring = ThinkPurple;
        }
        else if (controller.StablePose == GesturePose.Scissors)
        {
            ring = ConfirmGold;
        }
        else if (controller.StablePose == GesturePose.Crossed)
        {
            ring = CancelBlue;
        }
        else if (controller.IsPointing)
        {
            ring = controller.RawPose == GesturePose.Unknown ? new Color(0.40f, 0.95f, 0.55f, 0.55f) : FocusGreen;
        }
        else if (controller.StablePose == GesturePose.OpenPalm && controller.OpenPalmReady)
        {
            ring = EndTurnOrange;
        }
        else if (controller.StablePose == GesturePose.Unknown)
        {
            ring = UnknownRed;
        }
        else
        {
            ring = DimWhite;
        }

        const float pad = 9f;
        Rect2 outer = new(r.Position.X - pad, r.Position.Y - pad, r.Size.X + pad * 2f, r.Size.Y + pad * 2f);
        DrawRect(outer, new Color(ring.R, ring.G, ring.B, 0.14f));
        DrawRect(outer, ring, filled: false, width: 3f, antialiased: true);
        const float cr = 6f;
        DrawCircle(new Vector2(outer.Position.X, outer.Position.Y), cr, ring);
        DrawCircle(new Vector2(outer.End.X, outer.Position.Y), cr, ring);
        DrawCircle(new Vector2(outer.Position.X, outer.End.Y), cr, ring);
        DrawCircle(new Vector2(outer.End.X, outer.End.Y), cr, ring);

        // Thin circular progress arc while holding the open palm for its context action (no text).
        if (controller.StablePose == GesturePose.OpenPalm && controller.OpenPalmReady &&
            !controller.OpenPalmLatched && controller.OpenPalmProgress > 0f)
        {
            float p = Mathf.Clamp(controller.OpenPalmProgress, 0f, 1f);
            float radius = Mathf.Max(outer.Size.X, outer.Size.Y) * 0.5f + 12f;
            Vector2 center = outer.Position + outer.Size * 0.5f;
            DrawArc(center, radius, -Mathf.Pi / 2f, -Mathf.Pi / 2f + Mathf.Tau * p, 48, EndTurnOrange, 4f, true);
        }
    }
}
