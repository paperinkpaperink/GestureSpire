namespace GestureSpire.Gesture;

/// <summary>Stabilizer output. <see cref="PointHeld"/> is true while the controller should treat the hand as
/// pointing, including brief unreadable frames right after a pointing frame ("point hold").</summary>
public readonly record struct StabilizedPose(GesturePose Pose, bool PointHeld, bool Changed);

/// <summary>
/// Time-based pose confirmation with hysteresis (inspired by the Isaac Gesture reference project):
///
/// * Every raw pose has its own confirmation time before it becomes the stable pose (Point is quick, Scissors
///   is slow and additionally scaled by the pose quality, Unknown is slow so a single unreadable frame never
///   breaks a held pose).
/// * The current stable pose is kept while another pose is still being confirmed, so flicker between two poses
///   resolves to nothing instead of double-firing.
/// * Scissors survives one ambiguous frame right after a scissors frame (bridge), because a V sign commonly
///   glitches for a single frame during hand motion.
/// * Brief tracking gaps (hand not found) keep the current pose for a short grace period.
/// </summary>
public sealed class PoseStabilizer
{
    public float ConfirmPointMs { get; set; } = 60f;
    public float ConfirmPinchMs { get; set; } = 70f;
    public float ConfirmScissorsMs { get; set; } = 320f;
    public float ConfirmCrossedMs { get; set; } = 200f;
    public float ConfirmOpenPalmMs { get; set; } = 160f;
    public float ConfirmFistMs { get; set; } = 110f;
    public float ConfirmUnknownMs { get; set; } = 140f;
    public float ScissorsBridgeMs { get; set; } = 65f;
    public float LostGraceMs { get; set; } = 0.15f;

    private GesturePose _stable = GesturePose.None;
    private double _stableSince;
    private GesturePose _candidate = GesturePose.None;
    private double _candidateSince;
    private float _candidateDelayMs;
    private double _scissorsRawLastTime = double.NegativeInfinity;
    private double _crossedRawLastTime = double.NegativeInfinity;
    private double _lastFoundTime = double.NegativeInfinity;
    private bool _hadFound;

    public GesturePose Stable => _stable;
    public GesturePose Candidate => _candidate;
    public double StableSince => _stableSince;
    public double ScissorsRawLastTime => _scissorsRawLastTime;

    public void Reset(GesturePose initial = GesturePose.None)
    {
        _stable = initial;
        _stableSince = 0;
        _candidate = GesturePose.None;
        _candidateSince = 0;
        _candidateDelayMs = 0f;
        _scissorsRawLastTime = double.NegativeInfinity;
        _crossedRawLastTime = double.NegativeInfinity;
        _lastFoundTime = double.NegativeInfinity;
        _hadFound = false;
    }

    public StabilizedPose Update(double now, bool handFound, in PoseResult raw)
    {
        GesturePose before = _stable;

        if (!handFound)
        {
            // Brief tracking gaps keep the current pose (the nudge detector handles the gap itself).
            if (_stable != GesturePose.None && (!_hadFound || now - _lastFoundTime > LostGraceMs))
            {
                _stable = GesturePose.None;
                _stableSince = now;
                _candidate = GesturePose.None;
            }
            bool heldGap = _stable == GesturePose.Point && _hadFound && now - _lastFoundTime <= LostGraceMs;
            return new StabilizedPose(_stable, heldGap, _stable != before);
        }

        _hadFound = true;
        _lastFoundTime = now;

        GesturePose rp = raw.Pose;
        if (rp == GesturePose.Scissors)
        {
            _scissorsRawLastTime = now;
        }
        if (rp == GesturePose.Crossed)
        {
            _crossedRawLastTime = now;
        }

        // Bridge: one unreadable frame right after a scissors or crossed frame does not break it.
        if (rp == GesturePose.Unknown && now - _scissorsRawLastTime <= ScissorsBridgeMs / 1000.0 &&
            _stable == GesturePose.Scissors)
        {
            return new StabilizedPose(_stable, false, false);
        }
        if (rp == GesturePose.Unknown && now - _crossedRawLastTime <= ScissorsBridgeMs / 1000.0 &&
            _stable == GesturePose.Crossed)
        {
            return new StabilizedPose(_stable, false, false);
        }

        if (rp == _stable)
        {
            _candidate = GesturePose.None;
        }
        else
        {
            if (_candidate != rp)
            {
                _candidate = rp;
                _candidateSince = now;
                _candidateDelayMs = DelayFor(rp, raw.Quality);
            }
            if ((now - _candidateSince) * 1000.0 >= _candidateDelayMs)
            {
                _stable = rp;
                _stableSince = now;
                _candidate = GesturePose.None;
            }
        }

        // Point hold: while the hand was just pointing, a few unreadable frames still count as pointing
        // (the stable pose itself only changes after ConfirmUnknownMs).
        bool pointHeld = _stable == GesturePose.Point && (rp == GesturePose.Point || rp == GesturePose.Unknown);
        return new StabilizedPose(_stable, pointHeld, _stable != before);
    }

    private float DelayFor(GesturePose pose, PoseQuality quality)
    {
        return pose switch
        {
            GesturePose.Point => ConfirmPointMs,
            GesturePose.Pinch => ConfirmPinchMs,
            GesturePose.OpenPalm => ConfirmOpenPalmMs,
            GesturePose.Fist => ConfirmFistMs,
            GesturePose.Crossed => ConfirmCrossedMs,
            GesturePose.Scissors => ConfirmScissorsMs * (quality switch
            {
                PoseQuality.Clear => 0.34f,
                PoseQuality.Normal => 0.51f,
                _ => 0.76f,
            }),
            GesturePose.Unknown => ConfirmUnknownMs,
            _ => 0f,
        };
    }
}
