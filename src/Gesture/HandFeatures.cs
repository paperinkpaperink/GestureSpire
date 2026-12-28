using System.Numerics;
using GestureSpire.Vision;

namespace GestureSpire.Gesture;

/// <summary>Finger straightness and joint angles, measured on the image landmarks (with relative depth).</summary>
public readonly record struct FingerShape(float Reach, float PipDeg, float DipDeg)
{
    public float MinJoint => MathF.Min(PipDeg, DipDeg);
}

/// <summary>
/// Per-frame geometric features derived from the 21 hand landmarks.
///
/// "Reach" is the endpoint / path-length ratio of a finger (tip-to-knuckle straight distance divided by the
/// summed bone lengths): 1 = fully straight, ~0.3 = curled into a fist; it is independent of wrist pose, hand
/// rotation and camera distance. Joint angles are interior angles at the PIP and DIP joints. The curl checks
/// use the landmark depth (z) so a finger folded toward the camera is not mistaken for a straight one.
/// </summary>
public struct HandFeatures
{
    public bool Valid;
    public float Confidence;
    public float Handedness;
    public float FrameWidth;
    public float FrameHeight;

    // Hand scales in pixels.
    public float PalmPx;        // wrist (0) -> middle knuckle (9)
    public float PalmWidthPx;   // index knuckle (5) -> pinky knuckle (17)
    public float ScalePx;       // max(PalmPx, PalmWidthPx), used for distance thresholds

    // Pinch (thumb tip 4 <-> index tip 8).
    public float Pinch2D;       // 2D distance / PalmPx
    public float Pinch3D;       // world landmark distance / world palm size

    // Fingers: index (5-6-7-8), middle (9-10-11-12), ring (13-14-15-16), pinky (17-18-19-20).
    public FingerShape Index;
    public FingerShape Middle;
    public FingerShape Ring;
    public FingerShape Pinky;

    // Extra 3D cues for the index finger (landmarks carry relative depth z).
    public float IndexExtension3D;  // 3D |5-8| / 3D path 5-6-7-8
    public float IndexTipWrist3D;   // 3D |8-0|
    public float IndexKnuckleWrist3D; // 3D |6-0|
    public float IndexTipKnuckle2D; // 2D |5-8|
    public bool IndexCurled;        // folded toward the palm even if it projects straight onto the image

    // Thumb extended sideways.
    public float ThumbPipDeg;       // angle 1-2-4
    public bool ThumbExtended;

    // Scissors spread cues.
    public float SpreadDeg;         // angle between index (5->8) and middle (9->12) directions
    public float TipGapRatio;       // 2D |8-12| / PalmWidthPx

    // Lateral order of the two fingertips relative to the two knuckles (crossed / overlapped fingers).
    // Normal V: the middle tip stays on the same side of the index tip as the middle knuckle -> ratio around +1.
    // Overlapped fingers: tips nearly aligned -> ratio near 0. Crossed fingers: tip order swapped -> ratio negative.
    public float TipLateralRatio;

    // Positions (mirrored camera frame, pixels).
    public Vector2 PointerPx;       // index tip (8)
    public Vector2 IndexDirPx;      // index finger pointing direction: tip (8) - knuckle (5), image pixels
    public Vector2 HandCenterPx;    // centroid of wrist + the four knuckles

    public static HandFeatures From(HandPrediction? hand, float frameWidth, float frameHeight)
    {
        if (hand == null || !hand.Valid)
        {
            return default;
        }

        Vector3 P3(int i) => hand.Image[i];
        Vector2 P(int i) => new(hand.Image[i].X, hand.Image[i].Y);
        float D(int a, int b) => Vector2.Distance(P(a), P(b));
        float D3(int a, int b) => Vector3.Distance(P3(a), P3(b));

        float palm = MathF.Max(1f, D(0, 9));
        float palmWidth = MathF.Max(1f, D(5, 17));
        float pinch2d = D(4, 8) / palm;

        float wd = Vector3.Distance(hand.World[4], hand.World[8]);
        float wp = MathF.Max(1e-4f, Vector3.Distance(hand.World[0], hand.World[9]));
        float pinch3d = wd / wp;

        float indexTipKnuckle2D = D(5, 8);
        float indexPath3D = MathF.Max(1e-5f, D3(5, 6) + D3(6, 7) + D3(7, 8));
        float indexExt3D = D3(5, 8) / indexPath3D;
        float indexTipWrist3D = D3(8, 0);
        float indexKnuckleWrist3D = D3(6, 0);

        FingerShape Shape(int m)
        {
            float path = MathF.Max(1e-5f, D(m, m + 1) + D(m + 1, m + 2) + D(m + 2, m + 3));
            float reach = D(m, m + 3) / path;
            float pip = Angle3(P3(m), P3(m + 1), P3(m + 2));
            float dip = Angle3(P3(m + 1), P3(m + 2), P3(m + 3));
            return new FingerShape(reach, pip, dip);
        }

        FingerShape index = Shape(5);
        FingerShape middle = Shape(9);
        FingerShape ring = Shape(13);
        FingerShape pinky = Shape(17);

        // Index folded into the palm: it can project as a straight line in the image plane, so also require the
        // 3D bone path to be straight-ish and the fingertip not to sit below the knuckle relative to the wrist.
        bool indexCurled =
            indexExt3D < 0.72f ||
            (indexTipWrist3D <= indexKnuckleWrist3D && index.PipDeg < 135f) ||
            (indexTipKnuckle2D < 0.48f * palmWidth && index.PipDeg < 145f);

        // Thumb extended: thumb IP joint open and tip clearly further from the index knuckle than the thumb joint.
        float thumbPip = Angle3(P3(1), P3(2), P3(4));
        bool thumbExtended = thumbPip > 150f && D(4, 9) > D(3, 9) * 1.15f;

        // Angle between index and middle finger directions (image plane).
        Vector2 vi = P(8) - P(5);
        Vector2 vm = P(12) - P(9);
        float spread = 0f;
        float li = vi.Length();
        float lm = vm.Length();
        if (li > 1e-4f && lm > 1e-4f)
        {
            spread = MathF.Acos(Math.Clamp(Vector2.Dot(vi, vm) / (li * lm), -1f, 1f)) * (180f / MathF.PI);
        }

        // Fingertip lateral order relative to the knuckles (see TipLateralRatio).
        Vector2 dirI = vi.LengthSquared() > 1e-6f ? Vector2.Normalize(vi) : Vector2.Zero;
        Vector2 dirM = vm.LengthSquared() > 1e-6f ? Vector2.Normalize(vm) : Vector2.Zero;
        Vector2 fingerAxis = dirI + dirM;
        if (fingerAxis.LengthSquared() < 1e-6f)
        {
            fingerAxis = vm;
        }
        fingerAxis = fingerAxis.LengthSquared() > 1e-6f ? Vector2.Normalize(fingerAxis) : new Vector2(0f, -1f);
        Vector2 perpAxis = new(-fingerAxis.Y, fingerAxis.X);
        float baseLat = Vector2.Dot(P(9) - P(5), perpAxis) / palmWidth;
        float tipLat = Vector2.Dot(P(12) - P(8), perpAxis) / palmWidth;
        float tipLateralRatio = MathF.Abs(baseLat) > 0.08f ? tipLat / baseLat : (tipLat >= 0f ? 9f : -9f);

        Vector2 handCenter = (P(0) + P(5) + P(9) + P(13) + P(17)) * 0.2f;

        return new HandFeatures
        {
            Valid = true,
            Confidence = hand.Confidence,
            Handedness = hand.Handedness,
            FrameWidth = frameWidth,
            FrameHeight = frameHeight,
            PalmPx = palm,
            PalmWidthPx = palmWidth,
            ScalePx = MathF.Max(palm, palmWidth),
            Pinch2D = pinch2d,
            Pinch3D = pinch3d,
            Index = index,
            Middle = middle,
            Ring = ring,
            Pinky = pinky,
            IndexExtension3D = indexExt3D,
            IndexTipWrist3D = indexTipWrist3D,
            IndexKnuckleWrist3D = indexKnuckleWrist3D,
            IndexTipKnuckle2D = indexTipKnuckle2D,
            IndexCurled = indexCurled,
            ThumbPipDeg = thumbPip,
            ThumbExtended = thumbExtended,
            SpreadDeg = spread,
            TipGapRatio = D(8, 12) / palmWidth,
            TipLateralRatio = tipLateralRatio,
            PointerPx = P(8),
            IndexDirPx = P(8) - P(5),
            HandCenterPx = handCenter,
        };

        // Interior angle at joint b in degrees, measured in 3D on the image landmarks (x, y pixels; z relative).
        static float Angle3(Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 u = a - b;
            Vector3 v = c - b;
            float lu = u.Length();
            float lv = v.Length();
            if (lu < 1e-6f || lv < 1e-6f)
            {
                return 0f;
            }
            float cos = Math.Clamp(Vector3.Dot(u, v) / (lu * lv), -1f, 1f);
            return MathF.Acos(cos) * (180f / MathF.PI);
        }
    }
}
