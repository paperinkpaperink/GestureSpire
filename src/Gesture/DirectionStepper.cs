using System.Numerics;

namespace GestureSpire.Gesture;

public enum NudgeDirection
{
    None = 0,
    Left = 1,
    Right = 2,
    Up = 3,
    Down = 4,
}

/// <summary>
/// Static pointing navigation: while the index finger is pointing, its direction (knuckle -> tip in the mirrored
/// camera frame) selects one of four directions. After the finger has pointed in a direction for FirstDelayMs the
/// first step is emitted; if it keeps pointing in the same sector, another step follows every RepeatMs, so the
/// selection walks from one object to the next slowly without moving the hand. The direction vector is smoothed
/// and sector changes must pass a hysteresis band, so a finger resting near a diagonal does not flicker.
/// </summary>
public sealed class DirectionStepper
{
    public float SmoothAlpha { get; set; } = 0.45f;
    public float HysteresisDeg { get; set; } = 10f;
    public float FirstDelayMs { get; set; } = 450f;
    public float RepeatMs { get; set; } = 800f;
    public float FastTurnDeg { get; set; } = 40f;
    public float LostResetSec { get; set; } = 0.30f;

    private Vector2 _smooth;
    private bool _hasDir;
    private double _lastSampleTime = double.NegativeInfinity;
    private NudgeDirection _sector = NudgeDirection.None;
    private double _sectorSince;
    private double _stepStartAt;
    private double _nextStepAt;

    /// <summary>Direction the finger currently points at (after smoothing and hysteresis).</summary>
    public NudgeDirection Direction => _sector;

    /// <summary>Smoothed pointing direction (unit vector, image coordinates: +x right, +y down).</summary>
    public Vector2 SmoothedDir => _smooth;

    /// <summary>0..1 progress until the next step fires in the current direction.</summary>
    public float StepProgress { get; private set; }

    public double SectorSince => _sectorSince;
    public double NextStepAt => _nextStepAt;

    public void Reset()
    {
        _hasDir = false;
        _smooth = Vector2.Zero;
        _lastSampleTime = double.NegativeInfinity;
        _sector = NudgeDirection.None;
        _sectorSince = 0;
        _stepStartAt = 0;
        _nextStepAt = 0;
        StepProgress = 0f;
    }

    public NudgeDirection Update(double now, bool pointing, Vector2 fingerVec)
    {
        if (!pointing || fingerVec.LengthSquared() < 1e-4f)
        {
            Reset();
            return NudgeDirection.None;
        }

        Vector2 v = Vector2.Normalize(fingerVec);
        if (!_hasDir || now - _lastSampleTime > LostResetSec)
        {
            _smooth = v;
            _hasDir = true;
            StartSector(now, ResolveSector(AngleDeg(v), NudgeDirection.None, HysteresisDeg));
            _lastSampleTime = now;
            return NudgeDirection.None;
        }

        // A quick change of the pointing direction resets the smoothing so the new direction is picked up at once.
        float dot = Math.Clamp(Vector2.Dot(_smooth, v), -1f, 1f);
        float turnDeg = MathF.Acos(dot) * (180f / MathF.PI);
        if (turnDeg >= FastTurnDeg)
        {
            _smooth = v;
        }
        else
        {
            Vector2 s = _smooth * (1f - SmoothAlpha) + v * SmoothAlpha;
            _smooth = s.LengthSquared() > 1e-6f ? Vector2.Normalize(s) : v;
        }
        _lastSampleTime = now;

        NudgeDirection sector = ResolveSector(AngleDeg(_smooth), _sector, HysteresisDeg);
        if (sector != _sector)
        {
            StartSector(now, sector);
            return NudgeDirection.None;
        }

        if (now >= _nextStepAt)
        {
            double repeat = Math.Max(0.08, RepeatMs / 1000.0);
            _stepStartAt = now;
            _nextStepAt = now + repeat;
            StepProgress = 0f;
            return _sector;
        }

        double span = Math.Max(0.03, _nextStepAt - _stepStartAt);
        StepProgress = Math.Clamp((float)((now - _stepStartAt) / span), 0f, 1f);
        return NudgeDirection.None;
    }

    private void StartSector(double now, NudgeDirection sector)
    {
        _sector = sector;
        _sectorSince = now;
        _stepStartAt = now;
        _nextStepAt = now + Math.Max(0.05, FirstDelayMs / 1000.0);
        StepProgress = 0f;
    }

    private static float AngleDeg(Vector2 v)
    {
        return MathF.Atan2(v.Y, v.X) * (180f / MathF.PI);
    }

    /// <summary>Four sectors of 90 degrees around the axes (image coordinates: right = 0, down = 90, left = 180, up = -90).
    /// The current sector is kept while the angle stays within its half width plus the hysteresis margin.</summary>
    private static NudgeDirection ResolveSector(float deg, NudgeDirection current, float hysteresisDeg)
    {
        if (current != NudgeDirection.None)
        {
            float center = CenterDeg(current);
            float diff = MathF.Abs(NormalizeDeg(deg - center));
            if (diff <= 45f + hysteresisDeg)
            {
                return current;
            }
        }
        if (deg >= -45f && deg < 45f)
        {
            return NudgeDirection.Right;
        }
        if (deg >= 45f && deg < 135f)
        {
            return NudgeDirection.Down;
        }
        if (deg >= 135f || deg < -135f)
        {
            return NudgeDirection.Left;
        }
        return NudgeDirection.Up;
    }

    private static float CenterDeg(NudgeDirection d) => d switch
    {
        NudgeDirection.Right => 0f,
        NudgeDirection.Down => 90f,
        NudgeDirection.Left => 180f,
        NudgeDirection.Up => -90f,
        _ => 0f,
    };

    private static float NormalizeDeg(float a)
    {
        while (a > 180f)
        {
            a -= 360f;
        }
        while (a < -180f)
        {
            a += 360f;
        }
        return a;
    }
}
