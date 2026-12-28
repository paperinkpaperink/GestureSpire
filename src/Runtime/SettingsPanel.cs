using System.Globalization;
using Godot;
using GestureSpire.Gesture;

namespace GestureSpire.Runtime;

/// <summary>
/// Settings panel drawn by <see cref="HudOverlay"/>. It uses no Godot Controls: rows are navigated with the
/// same discrete gestures as the rest of the mod (point up/down to choose a row, left/right to change, pinch to
/// confirm, scissors to save and close) and also with the physical arrow keys / Enter / Esc while open.
/// </summary>
internal sealed class SettingsPanel
{
    public const int ResultNone = 0;
    public const int ResultChanged = 1;
    public const int ResultClose = 2;

    private enum RowKind
    {
        Toggle,
        Slider,
        Button,
    }

    private sealed class Row
    {
        public string Label = "";
        public RowKind Kind;
        public Func<GestureSettings, bool>? GetBool;
        public Action<GestureSettings, bool>? SetBool;
        public Func<GestureSettings, float>? GetFloat;
        public Action<GestureSettings, float>? SetFloat;
        public float Min;
        public float Max;
        public float Step;
        public string Format = "0";
        public Action? Activate;
    }

    private readonly GestureRuntimeNode _runtime;
    private readonly List<Row> _rows = new();
    private int _selected;

    public bool Visible { get; private set; }
    public int Selected => _selected;
    public int RowCount => _rows.Count;

    public SettingsPanel(GestureRuntimeNode runtime)
    {
        _runtime = runtime;
        BuildRows();
    }

    private void BuildRows()
    {
        AddToggle("启用手势控制（开启摄像头）",
            s => s.Enabled, (s, v) => s.Enabled = v);
        AddToggle("使用实体鼠标或键盘时临时让出鼠标",
            s => s.DisarmOnExternalInput, (s, v) => s.DisarmOnExternalInput = v);
        AddToggle("鼠标停用后自动恢复手势模式",
            s => s.AutoRearmAfterMouse, (s, v) => s.AutoRearmAfterMouse = v);
        AddToggle("显示焦点框（选中目标高亮框）",
            s => s.ShowHud, (s, v) => s.ShowHud = v);
        AddToggle("镜像摄像头画面",
            s => s.Mirror, (s, v) => s.Mirror = v);
        AddToggle("录制调试数据（用于调参，保存在 mod 数据目录）",
            s => s.DebugLog, (s, v) => s.DebugLog = v);
        AddToggle("无需选目标 / 唯一目标时自动确定（如防御自动打出）",
            s => s.AutoConfirmSingleTarget, (s, v) => s.AutoConfirmSingleTarget = v);

        AddSlider("首次移动延迟（ms，指住方向后走第一步）", 150f, 1500f, 25f, "0",
            s => s.DirectionFirstDelayMs, (s, v) => s.DirectionFirstDelayMs = v);
        AddSlider("连续移动间隔（ms，同一方向连续走步）", 250f, 2000f, 25f, "0",
            s => s.DirectionRepeatMs, (s, v) => s.DirectionRepeatMs = v);
        AddSlider("张开手掌动作：按住时间（ms，结束回合/跳过奖励）", 200f, 1500f, 25f, "0",
            s => s.EndTurnHoldMs, (s, v) => s.EndTurnHoldMs = v);
        AddSlider("鼠标停用后自动恢复等待（ms）", 500f, 5000f, 100f, "0",
            s => s.AutoRearmDelayMs, (s, v) => s.AutoRearmDelayMs = v);
        AddSlider("食指指向确认（ms）", 20f, 300f, 10f, "0",
            s => s.PointConfirmMs, (s, v) => s.PointConfirmMs = v);
        AddSlider("剪刀（确定）确认（ms，按清晰度自动缩短）", 100f, 800f, 10f, "0",
            s => s.ScissorsConfirmMs, (s, v) => s.ScissorsConfirmMs = v);
        AddSlider("剪刀保持自动确定（ms，瞄准目标时）", 150f, 1000f, 10f, "0",
            s => s.ScissorsHoldConfirmMs, (s, v) => s.ScissorsHoldConfirmMs = v);
        AddSlider("交叉（取消）确认（ms）", 60f, 800f, 10f, "0",
            s => s.CrossedConfirmMs, (s, v) => s.CrossedConfirmMs = v);
        AddSlider("确定 / 取消触发冷却（ms）", 100f, 800f, 10f, "0",
            s => s.SelectCooldownMs, (s, v) => { s.SelectCooldownMs = v; s.CancelCooldownMs = MathF.Max(v, 350f); s.CrossedConfirmMs = MathF.Min(s.CrossedConfirmMs, 800f); });
        AddSlider("唯一目标自动确定延迟（ms）", 50f, 1000f, 50f, "0",
            s => s.AutoConfirmDelayMs, (s, v) => s.AutoConfirmDelayMs = v);
        AddSlider("看不到手后自动解除（ms）", 1000f, 10000f, 250f, "0",
            s => s.DisarmOnLossMs, (s, v) => s.DisarmOnLossMs = v);

        AddButton("保存并关闭", () => _runtime.SaveAndClosePanel());
        AddButton("恢复默认", () => _runtime.ResetSettingsToDefaults());
    }

    private void AddToggle(string label, Func<GestureSettings, bool> get, Action<GestureSettings, bool> set)
    {
        _rows.Add(new Row { Label = label, Kind = RowKind.Toggle, GetBool = get, SetBool = set });
    }

    private void AddSlider(string label, float min, float max, float step, string format,
        Func<GestureSettings, float> get, Action<GestureSettings, float> set)
    {
        _rows.Add(new Row
        {
            Label = label, Kind = RowKind.Slider, Min = min, Max = max, Step = step, Format = format,
            GetFloat = get, SetFloat = set,
        });
    }

    private void AddButton(string label, Action activate)
    {
        _rows.Add(new Row { Label = label, Kind = RowKind.Button, Activate = activate });
    }

    public void Open()
    {
        Visible = true;
        if (_rows.Count > 0)
        {
            _selected = Math.Clamp(_selected, 0, _rows.Count - 1);
        }
    }

    public void Close()
    {
        Visible = false;
    }

    /// <summary>Applies one gesture action to the panel. Returns one of the Result* constants.</summary>
    public int Handle(GestureAction action)
    {
        if (!Visible || _rows.Count == 0)
        {
            return ResultNone;
        }
        var s = _runtime.Settings;
        var row = _rows[_selected];
        switch (action)
        {
            case GestureAction.Up:
                _selected = (_selected - 1 + _rows.Count) % _rows.Count;
                return ResultNone;
            case GestureAction.Down:
                _selected = (_selected + 1) % _rows.Count;
                return ResultNone;
            case GestureAction.Left:
                if (row.Kind == RowKind.Toggle)
                {
                    row.SetBool!(s, !row.GetBool!(s));
                    return ResultChanged;
                }
                if (row.Kind == RowKind.Slider)
                {
                    Adjust(row, s, -1);
                    return ResultChanged;
                }
                return ResultNone;
            case GestureAction.Right:
                if (row.Kind == RowKind.Toggle)
                {
                    row.SetBool!(s, !row.GetBool!(s));
                    return ResultChanged;
                }
                if (row.Kind == RowKind.Slider)
                {
                    Adjust(row, s, 1);
                    return ResultChanged;
                }
                return ResultNone;
            case GestureAction.Select:
                switch (row.Kind)
                {
                    case RowKind.Toggle:
                        row.SetBool!(s, !row.GetBool!(s));
                        return ResultChanged;
                    case RowKind.Slider:
                        Adjust(row, s, 1);
                        return ResultChanged;
                    case RowKind.Button:
                        row.Activate?.Invoke();
                        return ResultNone;
                }
                return ResultNone;
            case GestureAction.Cancel:
                return ResultClose;
        }
        return ResultNone;
    }

    private static void Adjust(Row row, GestureSettings s, int dir)
    {
        float value = row.GetFloat!(s);
        float steps = MathF.Round((value - row.Min) / row.Step) + dir;
        value = row.Min + steps * row.Step;
        value = Math.Clamp(value, row.Min, row.Max);
        row.SetFloat!(s, value);
    }

    public void Draw(CanvasItem canvas, Font font, Vector2 view)
    {
        if (!Visible)
        {
            return;
        }
        var s = _runtime.Settings;

        canvas.DrawRect(new Rect2(Vector2.Zero, view), new Color(0f, 0f, 0f, 0.55f));

        const float padX = 30f;
        const float padTop = 18f;
        const float padBottom = 16f;
        const float rowH = 40f;
        const float headerH = 100f;
        const float footerH = 30f;
        float w = Mathf.Clamp(view.X * 0.66f, 960f, 1260f);
        float h = padTop + headerH + _rows.Count * rowH + footerH + padBottom;
        float x = Mathf.Round((view.X - w) * 0.5f);
        float y = Mathf.Round(Mathf.Max(10f, (view.Y - h) * 0.5f));

        Color cardBg = new(0.07f, 0.08f, 0.11f, 0.98f);
        Color border = new(0.72f, 0.60f, 0.36f, 0.95f);
        Color accent = new(0.96f, 0.80f, 0.42f, 1f);
        Color textMain = new(0.96f, 0.96f, 0.94f, 1f);
        Color textDim = new(0.72f, 0.75f, 0.80f, 1f);
        Color onColor = new(0.40f, 0.93f, 0.52f, 1f);
        Color offColor = new(0.85f, 0.52f, 0.46f, 1f);

        canvas.DrawRect(new Rect2(x - 3f, y - 3f, w + 6f, h + 6f), border);
        canvas.DrawRect(new Rect2(x, y, w, h), cardBg);

        canvas.DrawString(font, new Vector2(x + padX, y + padTop + 26f), "GestureSpire 设置",
            HorizontalAlignment.Left, -1, 26, accent);
        canvas.DrawString(font,
            new Vector2(x + padX, y + padTop + 54f),
            "手势：食指指向上/下 = 选择设置项，指向左/右 = 调节，剪刀 = 确认，食指中指交叉 = 保存并关闭（左上角有手势开关）",
            HorizontalAlignment.Left, -1, 14, textDim);
        canvas.DrawString(font,
            new Vector2(x + padX, y + padTop + 78f),
            "键盘（随时可用）：方向键选择/调节，回车或空格确认，Esc 关闭",
            HorizontalAlignment.Left, -1, 14, textDim);

        float ry = y + padTop + headerH;
        for (int i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            bool sel = i == _selected;
            if (sel)
            {
                canvas.DrawRect(new Rect2(x + 12f, ry, w - 24f, rowH - 4f), new Color(0.95f, 0.78f, 0.38f, 0.16f));
                canvas.DrawRect(new Rect2(x + 12f, ry, 4f, rowH - 4f), accent);
            }
            float cy = ry + rowH * 0.5f + 6f;
            if (row.Kind == RowKind.Button)
            {
                string text = (sel ? ">   " : "    ") + row.Label + (sel ? "   <" : "");
                Vector2 ts = font.GetStringSize(text, HorizontalAlignment.Left, -1, 19);
                canvas.DrawString(font, new Vector2(x + (w - ts.X) * 0.5f, cy), text, HorizontalAlignment.Left, -1, 19, sel ? accent : textMain);
            }
            else
            {
                Color labelColor = sel ? textMain : new Color(0.86f, 0.88f, 0.90f, 1f);
                canvas.DrawString(font, new Vector2(x + 28f, cy), row.Label, HorizontalAlignment.Left, -1, 17, labelColor);
                float ctrlRight = x + w - 28f;
                if (row.Kind == RowKind.Toggle)
                {
                    bool on = row.GetBool!(s);
                    string t = on ? "开" : "关";
                    Vector2 ts = font.GetStringSize(t, HorizontalAlignment.Left, -1, 17);
                    float tx = ctrlRight - Mathf.Max(ts.X, 24f);
                    canvas.DrawString(font, new Vector2(tx, cy), t, HorizontalAlignment.Left, -1, 17, on ? onColor : offColor);
                }
                else
                {
                    float val = row.GetFloat!(s);
                    string vt = val.ToString(row.Format, CultureInfo.InvariantCulture);
                    Vector2 vs = font.GetStringSize(vt, HorizontalAlignment.Left, -1, 17);
                    float vx = ctrlRight - vs.X;
                    canvas.DrawString(font, new Vector2(vx, cy), vt, HorizontalAlignment.Left, -1, 17, sel ? accent : textMain);
                    const float barW = 200f;
                    float barX = vx - 22f - barW;
                    float barY = ry + rowH * 0.5f - 4f;
                    canvas.DrawRect(new Rect2(barX, barY, barW, 8f), new Color(0.25f, 0.27f, 0.32f, 1f));
                    float frac = Mathf.Clamp((val - row.Min) / Mathf.Max(1e-6f, row.Max - row.Min), 0f, 1f);
                    canvas.DrawRect(new Rect2(barX, barY, barW * frac, 8f), accent);
                    canvas.DrawCircle(new Vector2(barX + barW * frac, barY + 4f), 7f, accent);
                }
            }
            ry += rowH;
        }

        canvas.DrawString(font, new Vector2(x + padX, y + h - padBottom - 8f),
            "关闭面板时会保存设置。按 F7 或 Esc 也可以关闭。",
            HorizontalAlignment.Left, -1, 13, textDim);
    }
}
