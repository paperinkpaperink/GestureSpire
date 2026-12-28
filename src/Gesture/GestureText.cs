namespace GestureSpire.Gesture;

/// <summary>Chinese display names for poses and directions (used by the HUD, preview and logs).</summary>
public static class GestureText
{
    public static string PoseName(GesturePose p) => p switch
    {
        GesturePose.None => "无手",
        GesturePose.Unknown => "未识别",
        GesturePose.OpenPalm => "张开手掌",
        GesturePose.Point => "食指指向",
        GesturePose.Pinch => "捏合",
        GesturePose.Scissors => "剪刀",
        GesturePose.Fist => "握拳",
        GesturePose.Crossed => "交叉手指",
        _ => p.ToString(),
    };

    public static string DirectionName(NudgeDirection d) => d switch
    {
        NudgeDirection.Left => "向左",
        NudgeDirection.Right => "向右",
        NudgeDirection.Up => "向上",
        NudgeDirection.Down => "向下",
        _ => "",
    };

    public static string Arrow(NudgeDirection d) => d switch
    {
        NudgeDirection.Left => "←",
        NudgeDirection.Right => "→",
        NudgeDirection.Up => "↑",
        NudgeDirection.Down => "↓",
        _ => "",
    };
}
