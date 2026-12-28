using Godot;
using GestureSpire.Gesture;
using GestureSpire.Vision;
using HarmonyLib;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Rewards;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;

namespace GestureSpire.Runtime;

/// <summary>
/// Main-thread runtime attached to the game's root node.
///
/// Armed: the game is switched into its own controller focus-navigation mode and the gesture state machine's
/// discrete actions (direction steps, select, cancel) are injected as the game's own input actions
/// (ui_left / ui_right / ui_up / ui_down / ui_select / ui_cancel). The selection therefore always stays on an
/// interactive object and moves to the nearest object in the pushed direction.
/// Disarmed: the game is back in normal mouse &amp; keyboard mode.
/// </summary>
internal sealed partial class GestureRuntimeNode : Node
{
    private const string PalmModelFile = "models/palm_detection.onnx";
    private const string HandModelFile = "models/hand_landmark.onnx";
    private const string DebugCaptureFile = "debug/dump.bin";

    private static GestureRuntimeNode? _current;

    private readonly ModStorage _storage = ModStorage.For(ModEntry.ModId);
    private readonly GestureController _controller = new();
    private readonly ActionInjector _injector = new();
    private readonly HandPrediction _prediction = new();

    private GestureSettings _settings = new();
    private GestureService? _service;
    private CanvasLayer? _hudLayer;
    private HudOverlay? _hud;
    private CanvasLayer? _buttonLayer;
    private HudPillButton? _toggleButton;
    private HudPillButton? _settingsButton;
    private SettingsPanel? _panel;

    // Gesture-mode arming: automatic on start-up, re-armed automatically after the physical mouse has been idle,
    // or toggled explicitly with the on-screen switch / F8 / F9.
    private bool _armRequested;
    private bool _mouseOverride;
    private double _lastMouseActivityAt = double.NegativeInfinity;
    private bool _enabledApplied;

    private bool _starting;
    private bool _shuttingDown;
    private string? _startupError;
    private double _now;
    private bool _inControllerMode;
    private double _noFocusSince = -1;
    private double _focusRetryAt;
    private int _focusStage;
    private readonly MemoryStream _debugBuffer = new(64 * 1024);
    private BinaryWriter? _debugWriter;
    private int _debugFrame;
    private double _debugFlushAt;
    private bool _debugWasEnabled;
    private double _autoConfirmAt = -1;
    private AutoConfirmKind _autoConfirmKind = AutoConfirmKind.None;
    private PalmContext _palmContext = PalmContext.None;
    private bool _palmProceedSkipLabel;
    private string _noticeText = "";
    private double _noticeUntil;
    private Control? _focusControl;
    private Rect2 _focusRect;
    private string _focusClass = "";
    private string _focusName = "";
    private string _lastFocusSignature = "";
    private Control? _focusBeforePanel;
    private bool _pausedByPanel;
    private int _shotIndex;
    private double _lastLogAt = double.NegativeInfinity;
    private string _lastLogSignature = "";
    private ControlState _loggedState = ControlState.Disarmed;

    // Optional scripted smoke test (user args --gs-selftest [--gs-selftest-wait=26]): verifies controller focus
    // navigation without the camera by injecting the same actions the gestures produce and saving screenshots.
    private bool _selfTest;
    private double _selfTestWait = 26.0;
    private double _selfTestStart = -1;
    private int _selfTestStep;
    private double _selfTestAt;

    internal GestureSettings Settings => _settings;
    internal GestureController Controller => _controller;
    internal GestureService? Service => _service;
    internal string? StartupError => _startupError;
    internal bool PanelOpen => _panel != null && _panel.Visible;
    internal SettingsPanel? SettingsPanel => _panel;
    internal double CurrentTime => _now;
    internal bool HasFocusRect => _focusControl != null;
    internal Rect2 FocusRect => _focusRect;
    internal string FocusClass => _focusClass;
    internal string FocusName => _focusName;

    /// <summary>Short transient notice shown on the HUD (e.g. "唯一目标 · 自动确定"), or null.</summary>
    internal string? Notice => _now < _noticeUntil && _noticeText.Length > 0 ? _noticeText : null;

    /// <summary>True while gesture mode was temporarily yielded to the physical mouse and will resume automatically.</summary>
    internal bool MouseOverrideActive => _mouseOverride && _controller.State == ControlState.Disarmed;

    /// <summary>Seconds until gesture mode resumes automatically after the mouse went idle (0 when not pending).</summary>
    internal double AutoRearmRemaining
    {
        get
        {
            if (!_mouseOverride || !_settings.AutoRearmAfterMouse)
            {
                return 0.0;
            }
            double wait = _settings.AutoRearmDelayMs / 1000.0;
            return Math.Max(0.0, wait - (GestureService.Now() - _lastMouseActivityAt));
        }
    }

    /// <summary>True while entering gesture mode has been requested and the camera is still getting ready.</summary>
    internal bool ArmPending => _armRequested && _controller.State == ControlState.Disarmed && _settings.Enabled;

    private void ShowNotice(string text, double seconds = 1.2)
    {
        _noticeText = text;
        double now = GestureService.Now();
        _noticeUntil = now + seconds;
    }

    // ---------------------------------------------------------------- auto confirm / auto play

    private enum AutoConfirmKind
    {
        None = 0,
        SingleTarget,
        NoTargetCard,
    }

    private enum PalmContext
    {
        None = 0,
        EndTurn,
        Proceed,
        SkipCardReward,
    }

    /// <summary>Called from the combat focus scope when the game restricts controller navigation to the valid
    /// targets of a confirmed card or potion (0 = not targeting / no whitelist).</summary>
    public static void NotifyValidTargets(int count)
    {
        var cur = _current;
        if (cur == null || !IsInstanceValid(cur))
        {
            return;
        }
        cur.OnValidTargets(count);
    }

    private void OnValidTargets(int count)
    {
        if (count == 1 && _settings.AutoConfirmSingleTarget && _controller.State == ControlState.Armed && _inControllerMode)
        {
            ScheduleAutoConfirm(AutoConfirmKind.SingleTarget);
            Log.Info($"[GestureSpire] single valid target -> auto confirm in {_settings.AutoConfirmDelayMs:F0} ms");
        }
        else if (_autoConfirmKind == AutoConfirmKind.SingleTarget)
        {
            ClearAutoConfirm();
        }
    }

    /// <summary>Called when a selected card needs no target choice at all (Self / None / AllEnemies / ...):
    /// it is confirmed (played) automatically after a short delay.</summary>
    public static void NotifyNoTargetCard()
    {
        var cur = _current;
        if (cur == null || !IsInstanceValid(cur))
        {
            return;
        }
        cur.OnNoTargetCard();
    }

    private void OnNoTargetCard()
    {
        if (_settings.AutoConfirmSingleTarget && _controller.State == ControlState.Armed && _inControllerMode)
        {
            ScheduleAutoConfirm(AutoConfirmKind.NoTargetCard);
            Log.Info($"[GestureSpire] card needs no target -> auto play in {_settings.AutoConfirmDelayMs:F0} ms");
        }
    }

    private void ScheduleAutoConfirm(AutoConfirmKind kind)
    {
        _autoConfirmKind = kind;
        _autoConfirmAt = GestureService.Now() + Math.Clamp(_settings.AutoConfirmDelayMs, 50f, 2000f) / 1000.0;
    }

    private void ClearAutoConfirm()
    {
        _autoConfirmAt = -1;
        _autoConfirmKind = AutoConfirmKind.None;
    }

    private void ProcessAutoConfirm(double now)
    {
        if (_autoConfirmAt < 0 || _autoConfirmKind == AutoConfirmKind.None)
        {
            return;
        }
        if (_controller.State != ControlState.Armed || !_inControllerMode)
        {
            ClearAutoConfirm();
            return;
        }
        bool singleTarget = _autoConfirmKind == AutoConfirmKind.SingleTarget;
        bool stillValid = singleTarget
            ? CombatFocusScope.IsInSelectionNow()
            : CombatFocusScope.IsCardInPlayNow() && !CombatFocusScope.IsInSelectionNow();
        if (!stillValid)
        {
            ClearAutoConfirm();
            return;
        }
        if (now < _autoConfirmAt || PanelOpen)
        {
            return;
        }
        var kind = _autoConfirmKind;
        ClearAutoConfirm();
        if (kind == AutoConfirmKind.SingleTarget)
        {
            if (CombatFocusScope.WhitelistCount != 1)
            {
                return;
            }
            _injector.Enqueue(MegaInput.select);
            ShowNotice("唯一目标 · 自动确定", 1.4);
            Log.Info("[GestureSpire] auto-confirm: only one valid target");
        }
        else
        {
            _injector.Enqueue(MegaInput.select);
            ShowNotice("自动打出", 1.2);
            Log.Info("[GestureSpire] auto-play: card needs no target");
        }
    }

    // ---------------------------------------------------------------- open palm context (end turn / skip rewards)

    internal string OpenPalmLabel => _palmContext switch
    {
        PalmContext.EndTurn => "结束回合",
        PalmContext.Proceed => _palmProceedSkipLabel ? "跳过奖励" : "前进",
        PalmContext.SkipCardReward => "跳过选牌",
        _ => "",
    };

    private static readonly System.Reflection.FieldInfo? CardRewardExtraOptionsField =
        AccessTools.Field(typeof(NCardRewardSelectionScreen), "_extraOptions");
    private static readonly System.Reflection.MethodInfo? CardRewardAlternateSelectedMethod =
        AccessTools.Method(typeof(NCardRewardSelectionScreen), "OnAlternateRewardSelected");

    /// <summary>What holding an open palm does right now: end the turn in combat, press the screen's proceed
    /// ("前进/继续/离开/跳过剩余奖励") button, or skip the card reward selection; None when there is no such action.</summary>
    private void UpdatePalmContext()
    {
        _palmContext = PalmContext.None;
        _palmProceedSkipLabel = false;
        if (_controller.State != ControlState.Armed || PanelOpen)
        {
            return;
        }
        if (CanEndTurnNow())
        {
            _palmContext = PalmContext.EndTurn;
            return;
        }
        try
        {
            var screen = ActiveScreenContext.Instance.GetCurrentScreen();
            if (screen is Node screenNode && FindVisibleProceedButton(screenNode, 0, ref _proceedVisited, out bool isSkip))
            {
                _palmContext = PalmContext.Proceed;
                // On the rewards screen the proceed button doubles as "skip remaining rewards".
                _palmProceedSkipLabel = screen is NRewardsScreen rewards && isSkip && IsProceedOnRewardsScreen(rewards);
                return;
            }
            if (screen is NCardRewardSelectionScreen cardReward && FindCardRewardSkipIndex(cardReward) >= 0)
            {
                _palmContext = PalmContext.SkipCardReward;
            }
        }
        catch
        {
            _palmContext = PalmContext.None;
        }
    }

    private static bool IsProceedOnRewardsScreen(NRewardsScreen rewards)
    {
        var proceed = rewards.GetNodeOrNull<NProceedButton>("ProceedButton");
        return proceed != null && IsInstanceValid(proceed) && proceed.IsSkip;
    }

    private int _proceedVisited;

    /// <summary>Finds a visible and enabled NProceedButton (the game's shared "前进 / 继续 / 离开" button) inside the
    /// current screen's subtree.</summary>
    private static bool FindVisibleProceedButton(Node? root, int depth, ref int visited, out bool isSkip)
    {
        isSkip = false;
        if (root == null || depth > 24 || visited > 4000)
        {
            return false;
        }
        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            visited++;
            var child = root.GetChild(i);
            if (child is NProceedButton proceed)
            {
                if (IsInstanceValid(proceed) && proceed.IsVisibleInTree() && proceed.IsEnabled)
                {
                    isSkip = proceed.IsSkip;
                    return true;
                }
                continue;
            }
            if (child is HudOverlay || child is HudPillButton)
            {
                continue;
            }
            if (FindVisibleProceedButton(child, depth + 1, ref visited, out isSkip))
            {
                return true;
            }
            if (visited > 4000)
            {
                return false;
            }
        }
        return false;
    }

    private static int FindCardRewardSkipIndex(NCardRewardSelectionScreen screen)
    {
        try
        {
            if (CardRewardExtraOptionsField?.GetValue(screen) is System.Collections.IEnumerable options)
            {
                int i = 0;
                foreach (var opt in options)
                {
                    if (opt is CardRewardAlternative alt &&
                        (string.Equals(alt.OptionId, "Skip", StringComparison.OrdinalIgnoreCase) ||
                         alt.AfterSelected == PostAlternateCardRewardAction.EndSelectionAndDoNotCompleteReward))
                    {
                        return i;
                    }
                    i++;
                }
            }
        }
        catch
        {
            // Reflection layout changed.
        }
        return -1;
    }

    private void ExecutePalmAction()
    {
        UpdatePalmContext();
        string label = OpenPalmLabel;
        switch (_palmContext)
        {
            case PalmContext.EndTurn:
                _injector.Enqueue(MegaInput.endTurn);
                ShowNotice("结束回合", 1.3);
                Log.Info("[GestureSpire] open palm -> end turn");
                break;
            case PalmContext.Proceed:
                // NProceedButton (前进 / 继续 / 离开 / 跳过) registers the ui_confirm hotkey while it is enabled.
                _injector.Enqueue(MegaInput.confirm);
                ShowNotice(label, 1.3);
                Log.Info($"[GestureSpire] open palm -> proceed ({label})");
                break;
            case PalmContext.SkipCardReward:
                if (TriggerCardRewardSkip(out string how))
                {
                    ShowNotice("跳过选牌", 1.3);
                    Log.Info($"[GestureSpire] open palm -> skip card reward ({how})");
                }
                break;
            default:
                Log.Info("[GestureSpire] open palm ignored (no action in this context)");
                break;
        }
    }

    private bool TriggerCardRewardSkip(out string how)
    {
        how = "";
        try
        {
            if (ActiveScreenContext.Instance.GetCurrentScreen() is not NCardRewardSelectionScreen screen)
            {
                return false;
            }
            int index = FindCardRewardSkipIndex(screen);
            if (index < 0)
            {
                return false;
            }
            if (CardRewardAlternateSelectedMethod != null)
            {
                CardRewardAlternateSelectedMethod.Invoke(screen, new object[] { index });
                how = "skip alternative";
                return true;
            }
            _injector.Enqueue(MegaInput.cancel);
            how = "cancel hotkey";
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] skip card reward failed: {ex.Message}");
            return false;
        }
    }

    public override void _EnterTree()
    {
        if (_current != null && _current != this && IsInstanceValid(_current))
        {
            // A previous runtime is still around (the game rebuilt its root): shut it down cleanly first.
            _current.Shutdown();
        }
        _current = this;
    }

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        _settings = SettingsStore.Load(_storage);
        _controller.Configure(_settings);
        _panel = new SettingsPanel(this);
        _hudLayer = new CanvasLayer { Name = "GestureHudLayer", Layer = 120 };
        AddChild(_hudLayer);
        _hud = new HudOverlay { Name = "GestureHud", Runtime = this };
        _hudLayer.AddChild(_hud);

        // On-screen switch buttons (mouse-clickable in mouse mode, focusable with the scissors gesture otherwise).
        _buttonLayer = new CanvasLayer { Name = "GestureButtonsLayer", Layer = 122 };
        AddChild(_buttonLayer);
        _toggleButton = new HudPillButton
        {
            Name = "GestureToggleButton",
            Position = new Vector2(22f, 166f),
            Size = new Vector2(236f, 36f),
            Label = "手势识别：关 · 点此开启",
            PressedAction = OnToggleButtonPressed,
        };
        _buttonLayer.AddChild(_toggleButton);
        _settingsButton = new HudPillButton
        {
            Name = "GestureSettingsButton",
            Position = new Vector2(22f, 208f),
            Size = new Vector2(150f, 36f),
            Label = "设置 (F7)",
            Accent = new Color(0.96f, 0.80f, 0.42f, 1f),
            PressedAction = TogglePanel,
        };
        _buttonLayer.AddChild(_settingsButton);

        ParseSelfTestArgs();
        _debugWasEnabled = _settings.DebugLog;
        if (_settings.DebugLog)
        {
            ResetDebugCapture();
        }
        _enabledApplied = _settings.Enabled;
        // Enter gesture mode automatically once the camera and models are ready (unless disabled in settings).
        _armRequested = _settings.Enabled && !_selfTest;
        Log.Info($"[GestureSpire] runtime ready: enabled={_settings.Enabled} endTurnHold={_settings.EndTurnHoldMs:F0}ms first={_settings.DirectionFirstDelayMs:F0}ms repeat={_settings.DirectionRepeatMs:F0}ms point={_settings.PointConfirmMs:F0} pinch={_settings.PinchConfirmMs:F0} scissors={_settings.ScissorsConfirmMs:F0}ms crossed={_settings.CrossedConfirmMs:F0}ms autoRearm={_settings.AutoRearmAfterMouse}/{_settings.AutoRearmDelayMs:F0}ms mirror={_settings.Mirror} showHud={_settings.ShowHud} selftest={_selfTest} debugLog={_settings.DebugLog}");
        if (_settings.Enabled)
        {
            StartService();
        }
    }

    private void ParseSelfTestArgs()
    {
        try
        {
            foreach (var arg in OS.GetCmdlineUserArgs())
            {
                if (arg == "--gs-selftest")
                {
                    _selfTest = true;
                }
                else if (arg.StartsWith("--gs-selftest-wait=", StringComparison.Ordinal) &&
                         double.TryParse(arg["--gs-selftest-wait=".Length..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var wait))
                {
                    _selfTestWait = Math.Clamp(wait, 5.0, 300.0);
                }
            }
        }
        catch
        {
            // No user args available.
        }
    }

    private async void StartService()
    {
        if (_starting || _shuttingDown || !_settings.Enabled)
        {
            return;
        }
        _starting = true;
        _startupError = null;
        try
        {
            byte[]? palm = _storage.ReadModFolderBytes(PalmModelFile);
            byte[]? hand = _storage.ReadModFolderBytes(HandModelFile);
            if (palm == null || hand == null)
            {
                _startupError = $"model files missing in the mod folder ({PalmModelFile}, {HandModelFile})";
                Log.Error($"[GestureSpire] {_startupError}");
                return;
            }
            var service = new GestureService { Mirror = _settings.Mirror };
            _service = service;
            Log.Info($"[GestureSpire] starting camera and models (palm {palm.Length} bytes, hand {hand.Length} bytes)");
            await service.StartAsync(palm, hand);
            if (_service != service || _shuttingDown || !_settings.Enabled)
            {
                service.Dispose();
                if (_service == service)
                {
                    _service = null;
                }
                return;
            }
            if (service.Error != null)
            {
                Log.Error($"[GestureSpire] service error: {service.Error}");
            }
            else
            {
                Log.Info($"[GestureSpire] service ready: camera {service.FrameWidth}x{service.FrameHeight}");
            }
        }
        catch (Exception ex)
        {
            _startupError = "failed to start: " + ex.Message;
            Log.Error($"[GestureSpire] failed to start service: {ex}");
        }
        finally
        {
            _starting = false;
        }
    }

    private void StopService()
    {
        var service = _service;
        _service = null;
        if (service != null)
        {
            try
            {
                service.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error($"[GestureSpire] service dispose failed: {ex.Message}");
            }
        }
    }

    public override void _Process(double delta)
    {
        double now = GestureService.Now();
        _now = now;
        var vp = GetViewport();
        if (vp == null)
        {
            return;
        }

        if (!_settings.Enabled)
        {
            if (_controller.State == ControlState.Armed)
            {
                _mouseOverride = false;
                _armRequested = false;
                ApplyEvents(_controller.DisarmManually(now, "已退出（手势控制已关闭）"), now);
            }
        }
        else if (_selfTest)
        {
            // Scripted smoke test: camera runs, but gestures are ignored so only the test drives the game.
            _service?.DrainLatest();
            _controller.TouchHand(now);
            ApplyEvents(_controller.Tick(now), now);
            RunSelfTest(now);
        }
        else
        {
            // Enter gesture mode as soon as the camera / models are ready after start-up or the on-screen switch.
            if (_armRequested && _controller.State == ControlState.Disarmed && !PanelOpen && _service != null &&
                _service.Ready && _service.Error == null)
            {
                _armRequested = false;
                ArmNowIfPossible("自动进入");
            }

            // The open palm has a context action only while it is actually available: end turn in combat,
            // proceed (前进 / 继续 / 离开 / 跳过剩余奖励) on screens with a proceed button, or skip a card reward.
            _proceedVisited = 0;
            UpdatePalmContext();
            _controller.OpenPalmReady = _palmContext != PalmContext.None;
            // While a card / potion is waiting for its target, keeping the scissors pose confirms after a short hold.
            _controller.RepeatSelectReady = _controller.State == ControlState.Armed && !PanelOpen && CombatFocusScope.IsInSelectionNow();

            var service = _service;
            bool consumed = false;
            if (service != null && service.TryTakeLatest(out var sample))
            {
                consumed = true;
                PopulatePrediction(sample);
                var events = _controller.Update(sample.Time, sample.Found, sample.Found ? _prediction : null, sample.FrameWidth, sample.FrameHeight);
                ApplyEvents(events, now);
                RecordDebugSample(sample);
            }
            if (!consumed)
            {
                ApplyEvents(_controller.Tick(now), now);
            }

            if (_controller.State == ControlState.Armed)
            {
                if (_inControllerMode && !ControllerMode.IsActive)
                {
                    // The game itself returned to mouse mode (physical mouse click / move, directional keys).
                    if (_settings.DisarmOnExternalInput)
                    {
                        bool willRearm = _settings.AutoRearmAfterMouse;
                        ApplyEvents(_controller.DisarmManually(now, "已临时让出鼠标（使用了实体鼠标/键盘）"), now);
                        _mouseOverride = willRearm;
                        _lastMouseActivityAt = Math.Max(_lastMouseActivityAt, now);
                        if (willRearm)
                        {
                            ShowNotice($"已临时让出鼠标 · 停用约 {_settings.AutoRearmDelayMs / 1000f:F1} 秒后自动恢复手势", 2.2);
                        }
                    }
                    else if (!PanelOpen)
                    {
                        ControllerMode.Enter(out _);
                    }
                }
                else if (_inControllerMode && !PanelOpen)
                {
                    CombatFocusScope.Enforce(now, vp);
                    RecoverFocus(now, vp);
                }
            }
            else if (_mouseOverride && _settings.AutoRearmAfterMouse && !PanelOpen)
            {
                // Resume gesture mode automatically once the physical mouse has been idle for a moment.
                bool mouseHeld = Input.IsMouseButtonPressed(MouseButton.Left) || Input.IsMouseButtonPressed(MouseButton.Right);
                if (!mouseHeld && now - _lastMouseActivityAt >= _settings.AutoRearmDelayMs / 1000.0)
                {
                    if (ArmNowIfPossible("鼠标停用自动恢复"))
                    {
                        ShowNotice("已自动恢复手势模式", 1.6);
                    }
                }
            }
        }

        UpdateButtons();
        ProcessAutoConfirm(now);
        _injector.Process(now, _settings.TapHoldMs);
        FlushDebugBuffer(now, force: false);
        UpdateFocusInfo(vp);
        LogTransitions(now);
        _hud?.QueueRedraw();
    }

    // ---------------------------------------------------------------- arming helpers

    /// <summary>Ends the turn with the open palm only while combat is actually waiting for the player's input:
    /// in the combat room, no card in play / being selected, and no card or potion waiting for a target.</summary>
    private static bool CanEndTurnNow()
    {
        try
        {
            var room = NCombatRoom.Instance;
            if (room == null || !IsInstanceValid(room) || !room.IsInsideTree())
            {
                return false;
            }
            var current = ActiveScreenContext.Instance.GetCurrentScreen();
            if (!(current is Node node && (node == room || room.IsAncestorOf(node))))
            {
                return false;
            }
            var ui = room.Ui;
            if (ui == null || !IsInstanceValid(ui))
            {
                return false;
            }
            var hand = ui.Hand;
            if (hand != null && IsInstanceValid(hand) && (hand.InCardPlay || hand.IsInCardSelection))
            {
                return false;
            }
            if (CombatFocusScope.IsInSelectionNow())
            {
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool ArmNowIfPossible(string source)
    {
        if (_controller.State == ControlState.Armed)
        {
            return true;
        }
        if (!_settings.Enabled || _shuttingDown)
        {
            return false;
        }
        var service = _service;
        if (service == null)
        {
            if (!_starting)
            {
                StartService();
            }
            _armRequested = true;
            return false;
        }
        if (!service.Ready || service.Error != null)
        {
            _armRequested = true;
            return false;
        }
        double now = GestureService.Now();
        _mouseOverride = false;
        _armRequested = false;
        ApplyEvents(_controller.ArmManually(now), now);
        Log.Info($"[GestureSpire] enter gesture mode requested by {source}");
        return true;
    }

    private void OnToggleButtonPressed()
    {
        if (_controller.State == ControlState.Armed)
        {
            // Explicitly switched off: stays off until the switch / F8 is used again.
            _mouseOverride = false;
            _armRequested = false;
            double now = GestureService.Now();
            ApplyEvents(_controller.DisarmManually(now, "已关闭（界面开关）"), now);
            ShowNotice("已退出手势模式（实体鼠标可用）", 1.8);
        }
        else if (!_settings.Enabled)
        {
            ShowNotice("手势控制已在设置中关闭（按 F7 重新开启）", 1.8);
        }
        else
        {
            _mouseOverride = false;
            _armRequested = true;
            if (ArmNowIfPossible("界面开关"))
            {
                ShowNotice("已进入手势模式", 1.5);
            }
            else
            {
                ShowNotice("摄像头还在准备，稍后自动进入手势模式…", 1.6);
            }
        }
    }

    private void UpdateButtons()
    {
        if (_toggleButton == null)
        {
            return;
        }
        Color green = new(0.36f, 0.92f, 0.48f, 1f);
        Color gray = new(0.62f, 0.64f, 0.68f, 1f);
        Color orange = new(1f, 0.72f, 0.30f, 1f);
        if (!_settings.Enabled)
        {
            _toggleButton.SetLabel("手势识别：已关闭 (F7)", gray);
        }
        else if (_controller.State == ControlState.Armed)
        {
            _toggleButton.SetLabel("手势识别：开 · 点此退出", green);
        }
        else if (_armRequested)
        {
            _toggleButton.SetLabel("手势识别：进入中…", orange);
        }
        else if (_mouseOverride && _settings.AutoRearmAfterMouse)
        {
            _toggleButton.SetLabel($"手势识别：{AutoRearmRemaining:F1}s 后自动恢复", orange);
        }
        else
        {
            _toggleButton.SetLabel("手势识别：关 · 点此进入", gray);
        }
    }

    // ---------------------------------------------------------------- debug capture

    /// <summary>When enabled, every processed camera sample is written as a binary record identical to the
    /// HandLab --dump-bin format, so a real play session can be replayed offline with HandLab --replay-dump.</summary>
    private void RecordDebugSample(HandSample s)
    {
        if (!_settings.DebugLog)
        {
            return;
        }
        try
        {
            _debugWriter ??= new BinaryWriter(_debugBuffer, System.Text.Encoding.UTF8, leaveOpen: true);
            _debugFrame++;
            _debugWriter.Write(_debugFrame);
            _debugWriter.Write(s.Time);
            _debugWriter.Write(s.Found);
            _debugWriter.Write(s.Found ? s.Confidence : 0f);
            _debugWriter.Write(s.Found ? s.Handedness : 0f);
            for (int i = 0; i < 21; i++)
            {
                var p = s.Found ? s.Image[i] : System.Numerics.Vector3.Zero;
                _debugWriter.Write(p.X);
                _debugWriter.Write(p.Y);
                _debugWriter.Write(p.Z);
            }
            for (int i = 0; i < 21; i++)
            {
                var p = s.Found ? s.World[i] : System.Numerics.Vector3.Zero;
                _debugWriter.Write(p.X);
                _debugWriter.Write(p.Y);
                _debugWriter.Write(p.Z);
            }
            _debugWriter.Write(s.FrameWidth);
            _debugWriter.Write(s.FrameHeight);
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] debug capture encode failed: {ex.Message}");
            _settings.DebugLog = false;
        }
    }

    private void FlushDebugBuffer(double now, bool force)
    {
        if (_debugBuffer.Length == 0)
        {
            return;
        }
        if (!force && _debugBuffer.Length < 48 * 1024 && now < _debugFlushAt)
        {
            return;
        }
        try
        {
            _debugWriter?.Flush();
            byte[] data = _debugBuffer.ToArray();
            _storage.AppendBytes(DebugCaptureFile, data);
            _debugBuffer.SetLength(0);
            _debugBuffer.Position = 0;
            _debugFlushAt = now + 2.0;
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] debug capture write failed: {ex.Message}");
        }
    }

    private void ResetDebugCapture()
    {
        try
        {
            _debugWriter?.Flush();
            _debugBuffer.SetLength(0);
            _debugBuffer.Position = 0;
            _debugFrame = 0;
            _debugFlushAt = 0;
            _storage.Delete(DebugCaptureFile);
            Log.Info($"[GestureSpire] debug capture started -> '{DebugCaptureFile}'");
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] debug capture reset failed: {ex.Message}");
        }
    }

    private void PopulatePrediction(HandSample s)
    {
        _prediction.Valid = s.Found;
        _prediction.Confidence = s.Confidence;
        _prediction.Handedness = s.Handedness;
        if (s.Found)
        {
            Array.Copy(s.Image, _prediction.Image, 21);
            Array.Copy(s.World, _prediction.World, 21);
        }
    }

    private void ApplyEvents(IReadOnlyList<ControlEvent> events, double now)
    {
        if (events.Count == 0)
        {
            return;
        }
        // Copy first: handling an event may call back into the controller (which reuses its event list).
        var copy = new ControlEvent[events.Count];
        for (int i = 0; i < events.Count; i++)
        {
            copy[i] = events[i];
        }
        foreach (var e in copy)
        {
            if (PanelOpen && e.Action is GestureAction.Up or GestureAction.Down or GestureAction.Left or GestureAction.Right
                    or GestureAction.Select or GestureAction.Cancel)
            {
                HandlePanelAction(e.Action);
                continue;
            }
            switch (e.Action)
            {
                case GestureAction.Armed:
                    HandleArmed(now);
                    break;
                case GestureAction.Disarmed:
                    HandleDisarmed(e.Detail, now);
                    break;
                case GestureAction.Left:
                    _injector.Enqueue(MegaInput.left);
                    break;
                case GestureAction.Right:
                    _injector.Enqueue(MegaInput.right);
                    break;
                case GestureAction.Up:
                    _injector.Enqueue(MegaInput.up);
                    break;
                case GestureAction.Down:
                    _injector.Enqueue(MegaInput.down);
                    break;
                case GestureAction.Select:
                    EnqueueSelectAction();
                    break;
                case GestureAction.Cancel:
                    _injector.Enqueue(MegaInput.cancel);
                    break;
                case GestureAction.PalmAction:
                    ExecutePalmAction();
                    break;
            }
        }
    }

    private static readonly System.Reflection.FieldInfo? ConfirmButtonHotkeysField =
        AccessTools.Field(typeof(NConfirmButton), "_hotkeys");

    /// <summary>
    /// Scissors = the game's "confirm" gesture. On screens that show an enabled confirm button (NConfirmButton:
    /// character select embark, deck upgrade / card removal / transform / enchant / card select previews, hand
    /// select-mode confirm, ...) while the focus is elsewhere (e.g. on a card or character in the grid), pressing
    /// scissors activates that confirm button: the focus is moved onto it and the normal select tap presses it.
    /// This works regardless of which hotkey the screen assigned to the button (most use ui_confirm, the character
    /// select embark button uses ui_select). If the focus cannot be moved, the button's own hotkey is fired instead.
    /// When the confirm button already holds the focus, the action is the plain ui_select. Everywhere else the
    /// action is the plain ui_select too.
    /// </summary>
    private void EnqueueSelectAction()
    {
        var confirm = FindEnabledConfirmButtonOutsideFocus();
        if (confirm != null)
        {
            if (confirm.IsVisibleInTree() && confirm.FocusMode != Control.FocusModeEnum.None)
            {
                confirm.GrabFocus();
                if (confirm.HasFocus())
                {
                    _injector.Enqueue(MegaInput.select);
                    Log.Info("[GestureSpire] select -> press enabled confirm button (focus moved onto it)");
                    return;
                }
            }
            string hotkey = GetConfirmButtonHotkey(confirm);
            _injector.Enqueue(hotkey == "ui_select" ? MegaInput.select : MegaInput.confirm);
            Log.Info($"[GestureSpire] select -> confirm hotkey ({hotkey})");
            return;
        }
        _injector.Enqueue(MegaInput.select);
    }

    private static string GetConfirmButtonHotkey(NConfirmButton confirm)
    {
        try
        {
            if (ConfirmButtonHotkeysField?.GetValue(confirm) is string[] hotkeys && hotkeys.Length > 0 && !string.IsNullOrEmpty(hotkeys[0]))
            {
                return hotkeys[0];
            }
        }
        catch
        {
            // Fall through to the default NConfirmButton hotkey.
        }
        return "ui_confirm";
    }

    private NConfirmButton? FindEnabledConfirmButtonOutsideFocus()
    {
        try
        {
            var screen = ActiveScreenContext.Instance.GetCurrentScreen();
            if (screen is not Node node)
            {
                return null;
            }
            int visited = 0;
            var confirm = FindEnabledConfirmButton(node, 0, ref visited);
            if (confirm == null)
            {
                return null;
            }
            var vp = GetViewport();
            var focus = vp?.GuiGetFocusOwner();
            if (focus != null && IsInstanceValid(focus) && (focus == confirm || confirm.IsAncestorOf(focus)))
            {
                return null;
            }
            return confirm;
        }
        catch
        {
            return null;
        }
    }

    private static NConfirmButton? FindEnabledConfirmButton(Node? root, int depth, ref int visited)
    {
        if (root == null || depth > 24 || visited > 4000)
        {
            return null;
        }
        if (root is NConfirmButton self && IsInstanceValid(self) && self.IsVisibleInTree() && self.IsEnabled)
        {
            return self;
        }
        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            visited++;
            var child = root.GetChild(i);
            if (child is HudOverlay || child is HudPillButton)
            {
                continue;
            }
            var found = FindEnabledConfirmButton(child, depth + 1, ref visited);
            if (found != null)
            {
                return found;
            }
            if (visited > 4000)
            {
                return null;
            }
        }
        return null;
    }

    private void HandleArmed(double now)
    {
        var manager = ControllerMode.Manager;
        bool ok = ControllerMode.Enter(out string error);
        _inControllerMode = ok;
        if (!ok)
        {
            Log.Error($"[GestureSpire] cannot enter controller focus mode: {error}");
            ApplyEvents(_controller.DisarmManually(now, "无法进入对象选择模式：" + error), now);
            return;
        }
        _noFocusSince = now;
        _focusStage = 0;
        _focusRetryAt = 0;
        _lastFocusSignature = "";
        CombatFocusScope.Active = true;
        _autoConfirmAt = -1;
        Log.Info($"[GestureSpire] ARMED - game controller focus navigation active (inputType={ControllerMode.CurrentType}); combat focus scope on");
    }

    private void HandleDisarmed(string detail, double now)
    {
        _injector.ReleaseAll();
        ClearAutoConfirm();
        _palmContext = PalmContext.None;
        _controller.OpenPalmReady = false;
        _controller.RepeatSelectReady = false;
        _armRequested = false;
        if (detail.Contains("看不到手", StringComparison.Ordinal))
        {
            _mouseOverride = false;
            ShowNotice("看不到手：已退出手势模式；把手放回后点开关或按 F8", 2.6);
        }
        if (CombatFocusScope.Active)
        {
            // Hand combat navigation back to the game defaults before leaving controller mode.
            CombatFocusScope.Active = false;
            CombatFocusScope.Restore();
            Log.Info("[GestureSpire] combat focus scope off");
        }
        if (PanelOpen)
        {
            ClosePanelInternal(save: true);
        }
        if (_inControllerMode)
        {
            ControllerMode.Leave();
            _inControllerMode = false;
        }
        _noFocusSince = -1;
        _focusStage = 0;
        Log.Info($"[GestureSpire] DISARMED ({detail})");
    }

    // ---------------------------------------------------------------- focus

    private static bool IsUsableFocus(Control? c)
    {
        return c != null && IsInstanceValid(c) && c.IsInsideTree() && c.IsVisibleInTree() && !c.IsQueuedForDeletion();
    }

    /// <summary>Keeps the selection on an object: if the game lost its focus (screen changed, card played, popup
    /// closed), first ask the game for the active screen's default control; only if a screen has no default control
    /// (some popups), grab the first usable focusable control inside that screen's own subtree. Never searches
    /// global HUD parts such as the relic bar or potion tray.</summary>
    private void RecoverFocus(double now, Viewport vp)
    {
        // While a card / potion is being played, waiting for a target or being confirmed, a missing focus is
        // legitimate (the game focuses the valid targets itself, or a no-target card needs no focus at all):
        // never grab a random control.
        if (CombatFocusScope.IsTargeting || CombatFocusScope.IsInSelectionNow() || CombatFocusScope.IsCardInPlayNow())
        {
            return;
        }
        var focus = vp.GuiGetFocusOwner();
        if (IsUsableFocus(focus))
        {
            _noFocusSince = -1;
            _focusStage = 0;
            return;
        }
        if (_noFocusSince < 0)
        {
            _noFocusSince = now;
            _focusStage = 0;
            return;
        }
        if (now < _focusRetryAt)
        {
            return;
        }
        double lost = now - _noFocusSince;

        // Stage 1: ask the game for the current screen's default control (screens may still be switching).
        if (_focusStage == 0)
        {
            if (lost < 0.30)
            {
                return;
            }
            _focusStage = 1;
            _focusRetryAt = now + 0.45;
            try
            {
                ActiveScreenContext.Instance.FocusOnDefaultControl();
            }
            catch (Exception ex)
            {
                Log.Error($"[GestureSpire] default focus request failed: {ex.Message}");
            }
            return;
        }

        // Stage 2: no default control (or it is not focusable right now): search only the current screen subtree.
        if (lost < 0.55)
        {
            return;
        }
        _focusRetryAt = now + 0.8;
        try
        {
            var screen = ActiveScreenContext.Instance.GetCurrentScreen();
            if (screen is Node screenNode)
            {
                int visited = 0;
                Control? candidate = FindFocusable(screenNode, 0, ref visited);
                if (candidate != null)
                {
                    candidate.GrabFocus();
                    Log.Info($"[GestureSpire] focus fallback -> {candidate.GetType().Name} '{candidate.Name}' in {screenNode.GetType().Name}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] focus fallback failed: {ex.Message}");
        }
    }

    private static bool IsHudType(Type t)
    {
        string n = t.Name;
        return n.StartsWith("NRelic", StringComparison.Ordinal) ||
               n.StartsWith("NPotion", StringComparison.Ordinal) ||
               n.StartsWith("NTopPanel", StringComparison.Ordinal) ||
               n.StartsWith("NInspect", StringComparison.Ordinal) ||
               n.StartsWith("NDrawPile", StringComparison.Ordinal) ||
               n.StartsWith("NDiscardPile", StringComparison.Ordinal) ||
               n.StartsWith("NExhaustPile", StringComparison.Ordinal) ||
               n.Contains("RelicContainer", StringComparison.Ordinal);
    }

    private static Control? FindFocusable(Node? root, int depth, ref int visited)
    {
        if (root == null || depth > 26 || visited > 6000)
        {
            return null;
        }
        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            visited++;
            var child = root.GetChild(i);
            if (child is HudOverlay)
            {
                continue;
            }
            if (child is Control c)
            {
                if (!c.IsVisibleInTree() || IsHudType(c.GetType()))
                {
                    continue;
                }
                if (c.FocusMode == Control.FocusModeEnum.All)
                {
                    var size = c.Size;
                    if (size.X >= 4f && size.Y >= 4f)
                    {
                        return c;
                    }
                }
            }
            var found = FindFocusable(child, depth + 1, ref visited);
            if (found != null)
            {
                return found;
            }
            if (visited > 6000)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>Axis-aligned viewport rectangle of the focused control, including all ancestor transforms and
    /// its own scale / pivot (e.g. shop slots tween their scale from 0.65 to 0.8 on focus). Plain GetGlobalRect()
    /// ignores scaling, which made the focus ring too large and offset on such controls.
    ///
    /// Shop slots (NMerchantSlot and its subclasses: cards, relics, potions, card removal, fake merchant) keep
    /// their node origin at the centre of the item; the real item / hit area is their "%Hitbox" child. For those
    /// the ring is computed from the hitbox child instead of the slot rectangle.</summary>
    private static Rect2 ComputeViewportRect(Control control)
    {
        if (control is NMerchantSlot slot)
        {
            var hitbox = slot.Hitbox;
            if (hitbox != null && IsInstanceValid(hitbox) && hitbox.IsInsideTree())
            {
                return TransformRectToViewport(hitbox);
            }
        }
        return TransformRectToViewport(control);
    }

    private static Rect2 TransformRectToViewport(Control control)
    {
        Vector2 size = control.Size;
        if (size.X < 0f || size.Y < 0f)
        {
            return new Rect2(control.GlobalPosition, Vector2.Zero);
        }
        Transform2D t = control.GetGlobalTransformWithCanvas();
        Vector2 a = t * Vector2.Zero;
        Vector2 b = t * new Vector2(size.X, 0f);
        Vector2 c = t * new Vector2(size.X, size.Y);
        Vector2 d = t * new Vector2(0f, size.Y);
        float minX = MathF.Min(MathF.Min(a.X, b.X), MathF.Min(c.X, d.X));
        float maxX = MathF.Max(MathF.Max(a.X, b.X), MathF.Max(c.X, d.X));
        float minY = MathF.Min(MathF.Min(a.Y, b.Y), MathF.Min(c.Y, d.Y));
        float maxY = MathF.Max(MathF.Max(a.Y, b.Y), MathF.Max(c.Y, d.Y));
        return new Rect2(minX, minY, maxX - minX, maxY - minY);
    }

    private void UpdateFocusInfo(Viewport vp)
    {
        var focus = vp.GuiGetFocusOwner();
        if (IsUsableFocus(focus))
        {
            _focusControl = focus;
            _focusRect = ComputeViewportRect(focus!);
            _focusClass = focus.GetType().Name;
            _focusName = focus.Name.ToString();
            string sig = focus.GetPath().ToString();
            if (sig != _lastFocusSignature)
            {
                _lastFocusSignature = sig;
                Log.Info($"[GestureSpire] focus -> {_focusClass} '{_focusName}' rect=({_focusRect.Position.X:F0},{_focusRect.Position.Y:F0},{_focusRect.Size.X:F0}x{_focusRect.Size.Y:F0})");
            }
        }
        else
        {
            _focusControl = null;
            _lastFocusSignature = "";
        }
    }

    // ---------------------------------------------------------------- scripted smoke test

    private void RunSelfTest(double now)
    {
        if (_selfTestStart < 0)
        {
            _selfTestStart = now + _selfTestWait;
        }
        if (now < _selfTestStart || now < _selfTestAt)
        {
            return;
        }
        var vp = GetViewport();
        switch (_selfTestStep)
        {
            case 0:
                Log.Info($"[GestureSpire] SELFTEST start; focus={(vp != null && vp.GuiGetFocusOwner() != null ? vp.GuiGetFocusOwner()!.GetType().Name + ":" + vp.GuiGetFocusOwner()!.Name : "none")} paused={GetTree().Paused}");
                SaveScreenshot();
                ArmByHotkey();
                _selfTestAt = now + 1.2;
                break;
            case 1:
                SaveScreenshot();
                _injector.Enqueue(MegaInput.down);
                _selfTestAt = now + 0.7;
                break;
            case 2:
                SaveScreenshot();
                _injector.Enqueue(MegaInput.down);
                _selfTestAt = now + 0.7;
                break;
            case 3:
                SaveScreenshot();
                _injector.Enqueue(MegaInput.up);
                _selfTestAt = now + 0.7;
                break;
            case 4:
                SaveScreenshot();
                _injector.Enqueue(MegaInput.up);
                _selfTestAt = now + 0.7;
                break;
            case 5:
                SaveScreenshot();
                // Open the settings panel, move down twice, close it again.
                OpenPanelInternal();
                HandlePanelAction(GestureAction.Down);
                HandlePanelAction(GestureAction.Down);
                _selfTestAt = now + 0.7;
                break;
            case 6:
                SaveScreenshot();
                HandlePanelAction(GestureAction.Cancel);
                _selfTestAt = now + 0.7;
                break;
            case 7:
                SaveScreenshot();
                DisarmByHotkey();
                _selfTestAt = now + 0.8;
                break;
            case 8:
                SaveScreenshot();
                Log.Info($"[GestureSpire] SELFTEST done; focus={(vp != null && vp.GuiGetFocusOwner() != null ? vp.GuiGetFocusOwner()!.GetType().Name + ":" + vp.GuiGetFocusOwner()!.Name : "none")}");
                _selfTestStep = 999;
                break;
        }
        if (_selfTestStep < 999)
        {
            _selfTestStep++;
        }
    }

    // ---------------------------------------------------------------- logging

    private void LogTransitions(double now)
    {
        string signature = $"{_controller.State}|{_controller.StablePose}|{_controller.StatusMessage}|{(_inControllerMode ? "ctrl" : "mouse")}";
        if (signature == _lastLogSignature)
        {
            return;
        }
        bool stateChanged = _controller.State != _loggedState;
        if (!stateChanged && now - _lastLogAt < 0.35)
        {
            return;
        }
        _lastLogSignature = signature;
        _lastLogAt = now;
        _loggedState = _controller.State;
        var stp = _controller.Stepper;
        Log.Info($"[GestureSpire] state={_controller.State} pose={_controller.StablePose} pointHeld={_controller.IsPointing} raw={_controller.RawPose} conf={_controller.LastConfidence:F2} note='{_controller.StatusMessage}' reason='{_controller.RawReason}' dir={stp.Direction} step={stp.StepProgress:F2} pending={_injector.PendingCount}");
    }

    // ---------------------------------------------------------------- input / hotkeys

    public override void _Input(InputEvent @event)
    {
        // Track physical mouse activity: it drives the temporary "mouse override" and the automatic resume.
        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            _lastMouseActivityAt = GestureService.Now();
        }
        else if (@event is InputEventMouseMotion mm && mm.Relative.LengthSquared() > 2f)
        {
            _lastMouseActivityAt = GestureService.Now();
        }

        if (@event is InputEventKey key && key.Pressed && !key.Echo)
        {
            switch (key.Keycode)
            {
                case Key.F7:
                    TogglePanel();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Escape when PanelOpen:
                    HandlePanelAction(GestureAction.Cancel);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.F8 when !PanelOpen:
                    ArmByHotkey();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.F9 when !PanelOpen:
                    DisarmByHotkey();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.F11:
                    SaveScreenshot();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Up when PanelOpen:
                    HandlePanelAction(GestureAction.Up);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Down when PanelOpen:
                    HandlePanelAction(GestureAction.Down);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Left when PanelOpen:
                    HandlePanelAction(GestureAction.Left);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Right when PanelOpen:
                    HandlePanelAction(GestureAction.Right);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Enter or Key.KpEnter or Key.Space when PanelOpen:
                    HandlePanelAction(GestureAction.Select);
                    GetViewport().SetInputAsHandled();
                    return;
            }
        }
    }

    public override void _Notification(int what)
    {
        if (what == NotificationWMWindowFocusOut || what == NotificationApplicationFocusOut)
        {
            HandleFocusLost();
        }
    }

    private void HandleFocusLost()
    {
        if (_selfTest || !_settings.Enabled || _controller.State != ControlState.Armed)
        {
            return;
        }
        double now = GestureService.Now();
        _mouseOverride = false;
        _armRequested = false;
        ApplyEvents(_controller.DisarmManually(now, "已退出（窗口失去焦点）"), now);
        Log.Info("[GestureSpire] window lost focus: gesture control disarmed");
    }

    private void ArmByHotkey()
    {
        if (!_settings.Enabled || _controller.State == ControlState.Armed)
        {
            return;
        }
        _mouseOverride = false;
        _armRequested = true;
        if (ArmNowIfPossible("热键 F8"))
        {
            Log.Info("[GestureSpire] enter gesture mode (F8)");
        }
        else
        {
            ShowNotice("摄像头还在准备，稍后自动进入手势模式…", 1.6);
        }
    }

    private void DisarmByHotkey()
    {
        if (_controller.State != ControlState.Armed)
        {
            return;
        }
        _mouseOverride = false;
        _armRequested = false;
        double now = GestureService.Now();
        ApplyEvents(_controller.DisarmManually(now, "已退出（热键 F9）"), now);
    }

    private void SaveScreenshot()
    {
        try
        {
            var vp = GetViewport();
            if (vp == null)
            {
                return;
            }
            var img = vp.GetTexture()?.GetImage();
            if (img == null)
            {
                Log.Error("[GestureSpire] screenshot: null image");
                return;
            }
            var bytes = img.SavePngToBuffer();
            _shotIndex++;
            string name = $"shots/shot_{_shotIndex:000}.png";
            bool ok = _storage.WriteBytes(name, bytes);
            Log.Info($"[GestureSpire] screenshot {name} {img.GetWidth()}x{img.GetHeight()} bytes={bytes.Length} ok={ok} state={_controller.State} pose={_controller.StablePose} focus={_focusClass} '{_focusName}' rect=({_focusRect.Position.X:F0},{_focusRect.Position.Y:F0},{_focusRect.Size.X:F0}x{_focusRect.Size.Y:F0}) paused={GetTree().Paused}");
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] screenshot failed: {ex}");
        }
    }

    // ---------------------------------------------------------------- settings panel

    internal void TogglePanel()
    {
        if (_panel == null)
        {
            return;
        }
        if (_panel.Visible)
        {
            ClosePanelInternal(save: true);
        }
        else
        {
            OpenPanelInternal();
        }
    }

    private void OpenPanelInternal()
    {
        if (_panel == null || _panel.Visible)
        {
            return;
        }
        _injector.ReleaseAll();
        _focusBeforePanel = GetViewport()?.GuiGetFocusOwner();
        _panel.Open();
        var tree = GetTree();
        if (tree != null && !tree.Paused)
        {
            tree.Paused = true;
            _pausedByPanel = true;
        }
        Log.Info("[GestureSpire] settings panel opened (game paused)");
    }

    internal void ClosePanel()
    {
        ClosePanelInternal(save: true);
    }

    internal void SaveAndClosePanel()
    {
        SaveSettings();
        ClosePanelInternal(save: false);
    }

    private void ClosePanelInternal(bool save)
    {
        if (_panel == null || !_panel.Visible)
        {
            return;
        }
        _panel.Close();
        if (save)
        {
            SaveSettings();
        }
        var tree = GetTree();
        if (tree != null && _pausedByPanel)
        {
            tree.Paused = false;
            _pausedByPanel = false;
        }
        if (_controller.State == ControlState.Armed && !_shuttingDown)
        {
            var prev = _focusBeforePanel;
            if (prev != null && IsInstanceValid(prev) && prev.IsInsideTree() && prev.IsVisibleInTree())
            {
                prev.GrabFocus();
            }
            else
            {
                try
                {
                    ActiveScreenContext.Instance.FocusOnDefaultControl();
                }
                catch
                {
                    // Focus recovery will pick a control on the next frames.
                }
            }
            _noFocusSince = -1;
        }
        _focusBeforePanel = null;
        Log.Info("[GestureSpire] settings panel closed");
    }

    private void HandlePanelAction(GestureAction action)
    {
        if (_panel == null || !_panel.Visible)
        {
            return;
        }
        if (_controller.State == ControlState.Armed)
        {
            _injector.ReleaseAll();
        }
        int result = _panel.Handle(action);
        if (result == SettingsPanel.ResultChanged)
        {
            ApplySettings();
        }
        else if (result == SettingsPanel.ResultClose)
        {
            ClosePanelInternal(save: true);
        }
    }

    internal void SaveSettings()
    {
        SettingsStore.Sanitize(_settings);
        bool ok = SettingsStore.Save(_storage, _settings);
        Log.Info($"[GestureSpire] settings saved ok={ok}");
    }

    internal void ApplySettings()
    {
        SettingsStore.Sanitize(_settings);
        _controller.Configure(_settings);
        var service = _service;
        if (service != null)
        {
            service.Mirror = _settings.Mirror;
        }
        if (_settings.DebugLog != _debugWasEnabled)
        {
            _debugWasEnabled = _settings.DebugLog;
            if (_settings.DebugLog)
            {
                ResetDebugCapture();
            }
            else
            {
                FlushDebugBuffer(GestureService.Now(), force: true);
            }
        }
        bool wasEnabled = _enabledApplied;
        _enabledApplied = _settings.Enabled;
        if (!wasEnabled && _settings.Enabled)
        {
            // Re-enabled in the settings panel: enter gesture mode as soon as the camera is ready.
            _mouseOverride = false;
            _armRequested = true;
        }
        else if (wasEnabled && !_settings.Enabled)
        {
            _armRequested = false;
            _mouseOverride = false;
        }
        if (_settings.Enabled)
        {
            if (_service == null && !_starting)
            {
                StartService();
            }
        }
        else
        {
            StopService();
            double now = GestureService.Now();
            if (_controller.State == ControlState.Armed)
            {
                ApplyEvents(_controller.DisarmManually(now, "已退出（手势控制已关闭）"), now);
            }
        }
    }

    internal void ResetSettingsToDefaults()
    {
        bool wasEnabled = _settings.Enabled;
        _settings = new GestureSettings { Enabled = wasEnabled };
        ApplySettings();
        Log.Info("[GestureSpire] settings reset to defaults");
    }

    // ---------------------------------------------------------------- shutdown

    private void Shutdown()
    {
        _shuttingDown = true;
        try
        {
            double now = GestureService.Now();
            ApplyEvents(_controller.DisarmManually(now, "已退出（运行时关闭）"), now);
        }
        catch
        {
            // Best effort.
        }
        Cleanup();
        if (IsInsideTree())
        {
            QueueFree();
        }
    }

    public override void _ExitTree()
    {
        _shuttingDown = true;
        try
        {
            double now = GestureService.Now();
            ApplyEvents(_controller.DisarmManually(now, "已退出（运行时关闭）"), now);
        }
        catch
        {
            // Best effort.
        }
        Cleanup();
        if (_current == this)
        {
            _current = null;
        }
        Log.Info("[GestureSpire] runtime node exited");
    }

    private void Cleanup()
    {
        ClearAutoConfirm();
        _palmContext = PalmContext.None;
        _armRequested = false;
        _mouseOverride = false;
        if (CombatFocusScope.Active)
        {
            CombatFocusScope.Active = false;
            CombatFocusScope.ResetTargeting();
        }
        FlushDebugBuffer(GestureService.Now(), force: true);
        _injector.ReleaseAll();
        if (_inControllerMode)
        {
            ControllerMode.Leave();
            _inControllerMode = false;
        }
        if (_pausedByPanel && IsInsideTree())
        {
            var tree = GetTree();
            if (tree != null)
            {
                tree.Paused = false;
            }
            _pausedByPanel = false;
        }
        StopService();
    }
}
