using System.Numerics;
using GestureSpire.Vision;

namespace GestureSpire.Gesture;

public enum ControlState
{
    Disarmed,
    Armed,
}

/// <summary>Discrete actions produced by the gesture state machine. Directions move the game's focus selection.</summary>
public enum GestureAction
{
    None = 0,
    Left,
    Right,
    Up,
    Down,
    Select,
    Cancel,
    PalmAction,
    Armed,
    Disarmed,
}

public readonly record struct ControlEvent(GestureAction Action, string Detail = "");

/// <summary>
/// Hand-gesture state machine (platform independent so it can be replayed offline in HandLab).
/// Entering / leaving gesture control is done with the on-screen switch (or F8 / F9, or by using the physical mouse),
/// not with a hand pose.
///
///   Armed:
///     Point index finger left/right/up/down  walk the selection one object at a time (first delay, then repeat)
///     Scissors (V sign)                      Select (confirm / activate the focused object)
///     Crossed / overlapped index + middle    Cancel (back / abort targeting)
///     Fist or Pinch                          "thinking": pause, the selection stays where it is
///     OpenPalm (held HoldMs, context action) context action: end turn in combat, skip card reward / rewards
///     Unknown                                nothing
///     hand lost                              disarm after DisarmOnLoss
/// </summary>
public sealed class GestureController
{
    private readonly PoseStabilizer _stabilizer = new();
    private readonly PoseClassifier _classifier = new();
    private readonly DirectionStepper _stepper = new();
    private readonly List<ControlEvent> _events = new(8);

    private GestureSettings _settings = new();

    private GesturePose _stable = GesturePose.None;
    private GesturePose _previousStable = GesturePose.None;
    private double _stableSince;
    private double _lastFoundTime = double.NegativeInfinity;
    private double _lastSampleTime = double.NegativeInfinity;
    private double _lastSelectTime = double.NegativeInfinity;
    private double _lastCancelTime = double.NegativeInfinity;
    private double _palmReadySince = double.NegativeInfinity;
    private bool _prevPalmReady;
    private double _palmHoldSince = -1;
    private bool _palmLatched;
    private double _repeatReadySince = double.NegativeInfinity;
    private bool _prevRepeatReady;
    private bool _holdConfirmDone;
    private bool _armed;
    private bool _pointHeld;

    public ControlState State => _armed ? ControlState.Armed : ControlState.Disarmed;
    public GesturePose StablePose => _stable;
    public GesturePose RawPose { get; private set; } = GesturePose.None;

    /// <summary>Why the raw pose was accepted or rejected on the last frame (shown on the HUD).</summary>
    public string RawReason { get; private set; } = "启动中";

    public HandFeatures LastFeatures { get; private set; }
    public float LastConfidence { get; private set; }
    public string StatusMessage { get; private set; } = "启动中";
    public PoseClassifier Classifier => _classifier;
    public PoseStabilizer Stabilizer => _stabilizer;
    public DirectionStepper Stepper => _stepper;
    public IReadOnlyList<ControlEvent> Events => _events;
    public double StableSince => _stableSince;

    /// <summary>Set by the runtime every frame: true while the open palm has an action in the current context
    /// (combat: end turn; rewards: skip card reward / skip remaining rewards).</summary>
    public bool OpenPalmReady { get; set; }

    /// <summary>Set by the runtime every frame: true while a confirmed card or potion is waiting for its target
    /// (the game's targeting / selection state). Keeping the scissors pose then confirms the target after a
    /// short continued hold.</summary>
    public bool RepeatSelectReady { get; set; }

    /// <summary>0..1 progress of the open-palm hold; 0 when not applicable.</summary>
    public float OpenPalmProgress { get; private set; }

    /// <summary>True once the open-palm hold completed; cleared when the palm is lowered.</summary>
    public bool OpenPalmLatched => _palmLatched;

    /// <summary>True while the stabilizer holds the pointing pose (including brief unreadable frames).</summary>
    public bool IsPointing => _pointHeld;

    /// <summary>True while a "thinking" pose (fist or pinch) is held; nothing moves or triggers.</summary>
    public bool IsThinking => _stable is GesturePose.Fist or GesturePose.Pinch;

    /// <summary>Seconds since the last sample in which a hand was detected.</summary>
    public double LostFor(double now) => now - _lastFoundTime;

    /// <summary>Keeps the controller alive without camera samples (used only by the scripted smoke test).</summary>
    public void TouchHand(double now) => _lastFoundTime = now;

    public void Configure(GestureSettings settings)
    {
        _settings = settings;
        _stabilizer.ConfirmPointMs = settings.PointConfirmMs;
        _stabilizer.ConfirmPinchMs = settings.PinchConfirmMs;
        _stabilizer.ConfirmScissorsMs = settings.ScissorsConfirmMs;
        _stabilizer.ConfirmCrossedMs = settings.CrossedConfirmMs;
        _stabilizer.ConfirmOpenPalmMs = settings.OpenPalmConfirmMs;
        _stabilizer.ConfirmUnknownMs = settings.UnknownConfirmMs;
        _stepper.SmoothAlpha = settings.DirectionSmoothAlpha;
        _stepper.HysteresisDeg = settings.DirectionHysteresisDeg;
        _stepper.FirstDelayMs = settings.DirectionFirstDelayMs;
        _stepper.RepeatMs = settings.DirectionRepeatMs;
    }

    /// <summary>Arms immediately (on-screen switch / hotkey).</summary>
    public IReadOnlyList<ControlEvent> ArmManually(double now)
    {
        _events.Clear();
        if (!_armed)
        {
            Arm(now);
            StatusMessage = "已进入手势模式";
        }
        return _events;
    }

    /// <summary>Disarms immediately (switch, hotkey, physical mouse, focus loss, hand lost).</summary>
    public IReadOnlyList<ControlEvent> DisarmManually(double now, string reason)
    {
        _events.Clear();
        Disarm(now, reason);
        return _events;
    }

    public IReadOnlyList<ControlEvent> Update(double now, bool handFound, HandPrediction? hand, float frameW, float frameH)
    {
        _events.Clear();
        _lastSampleTime = now;

        if (OpenPalmReady && !_prevPalmReady)
        {
            _palmReadySince = now;
        }
        _prevPalmReady = OpenPalmReady;
        if (RepeatSelectReady && !_prevRepeatReady)
        {
            _repeatReadySince = now;
        }
        _prevRepeatReady = RepeatSelectReady;

        bool found = handFound && hand != null && hand.Valid;
        HandFeatures f = default;
        PoseResult result;
        if (found)
        {
            f = HandFeatures.From(hand, frameW, frameH);
            // While pointing (or about to confirm pointing) the thresholds relax a little so a hand moving
            // around does not drop out of the pointing pose.
            bool prior = _stabilizer.Stable == GesturePose.Point || _stabilizer.Candidate == GesturePose.Point;
            result = _classifier.Classify(in f, prior);
            _lastFoundTime = now;
            LastFeatures = f;
            LastConfidence = f.Confidence;
        }
        else
        {
            result = new PoseResult(GesturePose.None, PoseQuality.Borderline, "无手");
            LastConfidence = 0f;
        }
        RawPose = result.Pose;
        RawReason = result.Reason;

        var st = _stabilizer.Update(now, found, in result);
        _stable = st.Pose;
        _pointHeld = st.PointHeld;
        _stableSince = _stabilizer.StableSince;
        if (st.Changed)
        {
            var old = _previousStable;
            _previousStable = _stable;
            OnStableChanged(now, old, _stable);
        }

        // ---- open palm: hold for the context action (end turn in combat, skip rewards) ----
        bool palmEligible = _armed && _stable == GesturePose.OpenPalm && OpenPalmReady;
        if (palmEligible)
        {
            if (_palmHoldSince < 0)
            {
                _palmHoldSince = Math.Max(_stableSince, double.IsNegativeInfinity(_palmReadySince) ? now : _palmReadySince);
            }
            if (!_palmLatched)
            {
                float holdSec = _settings.EndTurnHoldMs / 1000f;
                OpenPalmProgress = holdSec <= 0f ? 1f : (float)Math.Clamp((now - _palmHoldSince) / holdSec, 0.0, 1.0);
                if (OpenPalmProgress >= 1f)
                {
                    _palmLatched = true;
                    Emit(GestureAction.PalmAction, "张开手掌");
                }
            }
            else
            {
                OpenPalmProgress = 1f;
            }
        }
        else
        {
            OpenPalmProgress = 0f;
            _palmHoldSince = -1;
            if (_stable != GesturePose.OpenPalm || !_armed)
            {
                _palmLatched = false;
            }
        }

        // ---- held scissors while a target is being chosen: confirm after a short continued hold ----
        if (!_armed || _stable != GesturePose.Scissors || !RepeatSelectReady)
        {
            _holdConfirmDone = false;
        }
        else if (!_holdConfirmDone)
        {
            double from = Math.Max(_repeatReadySince, _lastSelectTime);
            if (now - from >= _settings.ScissorsHoldConfirmMs / 1000.0)
            {
                _holdConfirmDone = true;
                _lastSelectTime = now;
                Emit(GestureAction.Select, "确定（剪刀保持）");
            }
        }

        // ---- static pointing direction (paused by fist / pinch / any other pose) ----
        Vector2 fingerVec = found ? f.IndexDirPx : Vector2.Zero;
        NudgeDirection dir = _stepper.Update(now, _armed && _pointHeld, fingerVec);
        if (_armed)
        {
            switch (dir)
            {
                case NudgeDirection.Left:
                    Emit(GestureAction.Left, "向左");
                    break;
                case NudgeDirection.Right:
                    Emit(GestureAction.Right, "向右");
                    break;
                case NudgeDirection.Up:
                    Emit(GestureAction.Up, "向上");
                    break;
                case NudgeDirection.Down:
                    Emit(GestureAction.Down, "向下");
                    break;
            }
            CheckLoss(now);
        }

        return _events;
    }

    /// <summary>
    /// Advances time-based controller behaviour between camera samples (tracking-loss decay and deadman disarm).
    /// Safe to call every frame.
    /// </summary>
    public IReadOnlyList<ControlEvent> Tick(double now)
    {
        _events.Clear();
        if (_armed)
        {
            // No camera samples at all for a while: treat the hand as gone.
            if (now - _lastSampleTime > 0.5 && (_stable != GesturePose.None || _pointHeld))
            {
                var old = _previousStable;
                _stabilizer.Reset(GesturePose.None);
                _stable = GesturePose.None;
                _previousStable = GesturePose.None;
                _pointHeld = false;
                _stableSince = now;
                RawPose = GesturePose.None;
                RawReason = "无摄像头画面";
                LastConfidence = 0f;
                _stepper.Reset();
                OpenPalmProgress = 0f;
                _palmHoldSince = -1;
                _palmLatched = false;
                OnStableChanged(now, old, GesturePose.None);
            }
            CheckLoss(now);
        }
        return _events;
    }

    private void CheckLoss(double now)
    {
        if (!_armed)
        {
            return;
        }
        if (_stable is GesturePose.None or GesturePose.Unknown &&
            !double.IsNegativeInfinity(_lastFoundTime) &&
            now - _lastFoundTime >= _settings.DisarmOnLossMs / 1000.0)
        {
            Disarm(now, "已退出（看不到手）");
        }
    }

    private void Emit(GestureAction action, string detail)
    {
        _events.Add(new ControlEvent(action, detail));
        StatusMessage = detail;
    }

    private void OnStableChanged(double now, GesturePose old, GesturePose next)
    {
        if (next is GesturePose.Fist or GesturePose.Pinch)
        {
            // Fist and pinch both mean "thinking": pause everything, the selection stays where it is.
            StatusMessage = next == GesturePose.Pinch ? "思考中…（捏合）" : "思考中…（握拳）";
            _stepper.Reset();
        }
        if (next != GesturePose.OpenPalm)
        {
            _palmLatched = false;
            _palmHoldSince = -1;
            OpenPalmProgress = 0f;
        }
        if (!_armed)
        {
            return;
        }

        if (next == GesturePose.Scissors)
        {
            if (now - _lastSelectTime >= _settings.SelectCooldownMs / 1000.0)
            {
                _lastSelectTime = now;
                // If targets are already being chosen, this press itself confirms; do not confirm again by holding.
                _holdConfirmDone = RepeatSelectReady;
                Emit(GestureAction.Select, "确定（剪刀）");
            }
        }
        else if (next == GesturePose.Crossed)
        {
            if (now - _lastCancelTime >= _settings.CancelCooldownMs / 1000.0)
            {
                _lastCancelTime = now;
                Emit(GestureAction.Cancel, "取消（食指中指交叉）");
            }
        }
    }

    private void Arm(double now)
    {
        _armed = true;
        _lastFoundTime = now;
        _palmReadySince = now;
        _palmHoldSince = -1;
        _palmLatched = false;
        OpenPalmProgress = 0f;
        _holdConfirmDone = false;
        _repeatReadySince = now;
        _stepper.Reset();
        StatusMessage = "已进入手势模式";
        _events.Add(new ControlEvent(GestureAction.Armed, "已进入手势模式"));
    }

    private void Disarm(double now, string reason)
    {
        bool wasArmed = _armed;
        _armed = false;
        _stepper.Reset();
        OpenPalmProgress = 0f;
        _palmHoldSince = -1;
        _palmLatched = false;
        _holdConfirmDone = false;
        StatusMessage = reason;
        if (wasArmed)
        {
            _events.Add(new ControlEvent(GestureAction.Disarmed, reason));
        }
    }
}
