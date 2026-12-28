namespace GestureSpire.Gesture;

public enum GesturePose
{
    None = 0,
    Unknown = 1,
    OpenPalm = 2,
    Point = 3,
    Pinch = 4,
    Scissors = 5,
    Fist = 6,
    Crossed = 7,
}

public enum PoseQuality
{
    Borderline = 0,
    Normal = 1,
    Clear = 2,
}

/// <summary>Result of one-frame pose classification, including a short human readable reason for the HUD.</summary>
public readonly record struct PoseResult(GesturePose Pose, PoseQuality Quality, string Reason);

/// <summary>
/// Single-frame pose classification from hand features.
///
/// Finger "reach" (tip-to-knuckle straight distance / summed bone lengths) and joint angles are local to each
/// finger, so they do not depend on wrist pose, hand rotation or camera distance. The index finger is also
/// checked against its landmark depth so a finger folded into the palm is not read as pointing when it projects
/// as a straight line. Thresholds follow the geometric conventions of the Isaac Gesture reference project
/// (finger reach, PIP + DIP joint angles, scissors spread/gap with a quality grade) and were re-validated on
/// live webcam captures of this mod.
/// </summary>
public sealed class PoseClassifier
{
    // Validation: frames below these are treated as Unknown (landmarks unreliable).
    public float MinConfidence { get; set; } = 0.55f;
    public float MinPalmPx { get; set; } = 22f;

    // Pinch: thumb tip to index tip distance relative to palm size (2D image + 3D world landmarks).
    public float Pinch2DMax { get; set; } = 0.30f;
    public float Pinch3DMax { get; set; } = 0.65f;

    // "Away from the pinch": used to reject a tuck-thumb open palm as a pinch.
    public float PinchRelease2D { get; set; } = 0.40f;

    // Point: index clearly extended; the other fingers may be naturally curled (not tightly tucked).
    public float PointMinReach { get; set; } = 0.68f;
    public float PointMinPipDeg { get; set; } = 125f;
    public float PointOtherMaxReach { get; set; } = 0.85f;
    public float StraightJointDeg { get; set; } = 150f;

    // While already pointing, thresholds relax a little so pushing the hand does not break the pose.
    public float PriorReachRelax { get; set; } = 0.05f;
    public float PriorPipRelaxDeg { get; set; } = 10f;
    public float PriorOtherReachRelax { get; set; } = 0.035f;
    public float PriorMinReach { get; set; } = 0.51f;
    public float PriorMinPipDeg { get; set; } = 95f;
    // ... but a clearly straight middle finger still ends pointing (blocks accidental direction steps).
    public float PriorMiddleMaxReach { get; set; } = 0.80f;

    // Scissors (V sign): index + middle straight and spread, ring (+ pinky) folded, thumb not extended.
    public float ScissorsMinReach { get; set; } = 0.90f;
    public float ScissorsMinJointDeg { get; set; } = 155f;
    // Ring and pinky only need to be bent, not tightly tucked: a natural V sign often leaves them half curled
    // (reach ~0.8-0.95 with a bent PIP joint), and open palm was already rejected by the joint-angle limits.
    public float ScissorsFoldedMaxReach { get; set; } = 0.82f;
    public float ScissorsFoldedJointDeg { get; set; } = 138f;
    public float ScissorsMinSpreadDeg { get; set; } = 15f;
    public float ScissorsMaxSpreadDeg { get; set; } = 80f;
    public float ScissorsMinTipGap { get; set; } = 0.40f;

    // Crossed / overlapped index + middle fingers (cancel gesture): both fingers extended and the fingertips
    // aligned or in swapped lateral order relative to the knuckles (TipLateralRatio <= threshold).
    public float CrossedMinReach { get; set; } = 0.86f;
    public float CrossedMinJointDeg { get; set; } = 140f;
    public float CrossedMaxLateralRatio { get; set; } = 0.28f;
    public float CrossedMaxTipGap { get; set; } = 0.45f;

    // Open palm: all four fingers straight.
    public float OpenMinReach { get; set; } = 0.88f;
    public float OpenMinJointDeg { get; set; } = 150f;

    // Fist: every finger bent at the PIP joint.
    public float FistMaxPipDeg { get; set; } = 95f;

    public PoseResult Classify(in HandFeatures f, bool priorPoint = false)
    {
        if (!f.Valid)
        {
            return new PoseResult(GesturePose.Unknown, PoseQuality.Borderline, "无手部特征");
        }
        if (f.Confidence < MinConfidence)
        {
            return new PoseResult(GesturePose.Unknown, PoseQuality.Borderline, $"置信度过低 {f.Confidence:F2} < {MinConfidence:F2}");
        }
        if (f.PalmPx < MinPalmPx)
        {
            return new PoseResult(GesturePose.Unknown, PoseQuality.Borderline, $"手太小/太远（{f.PalmPx:F0}px）");
        }

        // 1. Pinch: thumb and index tips touching (2D image + 3D world landmarks).
        if (f.Pinch2D < Pinch2DMax && f.Pinch3D < Pinch3DMax)
        {
            return new PoseResult(GesturePose.Pinch, PoseQuality.Normal, "捏合");
        }

        // 1b. Crossed / overlapped index + middle fingers: cancel / back.
        // Ring and pinky must not both be straight, otherwise an open palm seen edge-on (index and middle tips
        // overlapping in projection) would be mistaken for the cancel gesture.
        bool ringPinkyBothStraight = IsStraight(f.Ring, OpenMinReach, OpenMinJointDeg) && IsStraight(f.Pinky, OpenMinReach, OpenMinJointDeg);
        if (!ringPinkyBothStraight &&
            IsStraight(f.Index, CrossedMinReach, CrossedMinJointDeg) &&
            IsStraight(f.Middle, CrossedMinReach, CrossedMinJointDeg) &&
            f.TipLateralRatio <= CrossedMaxLateralRatio &&
            f.TipGapRatio <= CrossedMaxTipGap &&
            !f.IndexCurled)
        {
            return new PoseResult(GesturePose.Crossed, PoseQuality.Normal, "食指中指交叉/重叠");
        }

        // 2. Open palm: all four fingers straight.
        if (IsStraight(f.Index, OpenMinReach, OpenMinJointDeg) &&
            IsStraight(f.Middle, OpenMinReach, OpenMinJointDeg) &&
            IsStraight(f.Ring, OpenMinReach, OpenMinJointDeg) &&
            IsStraight(f.Pinky, OpenMinReach, OpenMinJointDeg))
        {
            return new PoseResult(GesturePose.OpenPalm, f.ThumbExtended ? PoseQuality.Clear : PoseQuality.Normal, "张开手掌");
        }

        // 3. Scissors: index + middle straight and spread, ring and pinky folded.
        {
            bool pairStraight = IsStraight(f.Index, ScissorsMinReach, ScissorsMinJointDeg) &&
                                IsStraight(f.Middle, ScissorsMinReach, ScissorsMinJointDeg);
            bool ringFolded = f.Ring.Reach <= ScissorsFoldedMaxReach || f.Ring.MinJoint < ScissorsFoldedJointDeg;
            bool pinkyFolded = f.Pinky.Reach <= ScissorsFoldedMaxReach || f.Pinky.MinJoint < ScissorsFoldedJointDeg;
            bool spreadOk = f.SpreadDeg >= ScissorsMinSpreadDeg && f.SpreadDeg <= ScissorsMaxSpreadDeg;
            bool gapOk = f.TipGapRatio >= ScissorsMinTipGap;
            if (pairStraight && ringFolded && pinkyFolded && spreadOk && gapOk && !f.IndexCurled)
            {
                float margin = MathF.Min(
                    MathF.Min((MathF.Min(f.Index.Reach, f.Middle.Reach) - ScissorsMinReach) / 0.05f,
                              (MathF.Min(f.Index.MinJoint, f.Middle.MinJoint) - ScissorsMinJointDeg) / 8f),
                    MathF.Min((f.SpreadDeg - ScissorsMinSpreadDeg) / 9f, (f.TipGapRatio - ScissorsMinTipGap) / 0.25f));
                PoseQuality quality = margin >= 1f ? PoseQuality.Clear : margin >= 0.35f ? PoseQuality.Normal : PoseQuality.Borderline;
                return new PoseResult(GesturePose.Scissors, quality, "剪刀");
            }
        }

        // 4. Fist: every finger bent at the PIP joint (freeze pose, no action).
        if (FistCheck(f))
        {
            return new PoseResult(GesturePose.Fist, PoseQuality.Normal, "握拳");
        }

        // 5. Point: index clearly extended (also in 3D), other fingers not straight. Thumb is free.
        {
            float minReach = priorPoint ? MathF.Max(PriorMinReach, PointMinReach - PriorReachRelax) : PointMinReach;
            float minPip = priorPoint ? MathF.Max(PriorMinPipDeg, PointMinPipDeg - PriorPipRelaxDeg) : PointMinPipDeg;
            float otherStraightReach = priorPoint
                ? MathF.Min(0.98f, PointOtherMaxReach + PriorOtherReachRelax)
                : PointOtherMaxReach;
            float middleStraightReach = priorPoint ? MathF.Min(otherStraightReach, PriorMiddleMaxReach) : PointOtherMaxReach;

            if (f.IndexCurled)
            {
                return new PoseResult(GesturePose.Unknown, PoseQuality.Borderline, "食指内扣进掌心");
            }
            if (f.Index.Reach < minReach)
            {
                return new PoseResult(GesturePose.Unknown, PoseQuality.Borderline, $"食指伸展不足 {f.Index.Reach:F2} < {minReach:F2}");
            }
            if (f.Index.PipDeg < minPip)
            {
                return new PoseResult(GesturePose.Unknown, PoseQuality.Borderline, $"食指 PIP 关节过弯 {f.Index.PipDeg:F0}° < {minPip:F0}°");
            }
            bool middleStraight = f.Middle.Reach >= middleStraightReach && f.Middle.MinJoint >= StraightJointDeg;
            bool ringStraight = f.Ring.Reach >= otherStraightReach && f.Ring.MinJoint >= StraightJointDeg;
            bool pinkyStraight = f.Pinky.Reach >= otherStraightReach && f.Pinky.MinJoint >= StraightJointDeg;
            if (middleStraight)
            {
                return new PoseResult(GesturePose.Unknown, PoseQuality.Borderline, "中指太直（不是指向）");
            }
            if (ringStraight && pinkyStraight)
            {
                return new PoseResult(GesturePose.Unknown, PoseQuality.Borderline, "无名指和小指太直（不是指向）");
            }
            return new PoseResult(GesturePose.Point, PoseQuality.Normal, "食指指向");
        }
    }

    private bool FistCheck(in HandFeatures f)
    {
        return f.Index.PipDeg < FistMaxPipDeg && f.Middle.PipDeg < FistMaxPipDeg &&
               f.Ring.PipDeg < FistMaxPipDeg && f.Pinky.PipDeg < FistMaxPipDeg;
    }

    private static bool IsStraight(in FingerShape s, float minReach, float minJointDeg)
    {
        return s.Reach >= minReach && s.MinJoint >= minJointDeg;
    }
}
