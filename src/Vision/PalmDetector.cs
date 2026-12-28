using System.Numerics;

namespace GestureSpire.Vision;

public sealed class PalmDetection
{
    public float Score;
    public float X1, Y1, X2, Y2;
    public Vector2[] Landmarks = new Vector2[7];
}

/// <summary>
/// Pre/post-processing for the MediaPipe palm detector (OpenCV Zoo, Apache-2.0).
/// Input 192x192 RGB float in [0,1]; outputs 2016 anchors x 18 regression values and 2016 score logits.
/// </summary>
public static class PalmDetector
{
    public const int InputSize = 192;
    public const int AnchorCount = 2016;
    public const int RegressorSize = 18;

    public static void PrepareInput(byte[] mirroredBgra, int width, int height, float[] dst, out float padX, out float padY)
    {
        ImageOps.LetterboxToRgbFloat(mirroredBgra, width, height, InputSize, dst, out float ratio, out int padLeft, out int padTop);
        padX = padLeft / ratio;
        padY = padTop / ratio;
    }

    public static int Decode(ReadOnlySpan<float> regressors, ReadOnlySpan<float> scores, float padX, float padY, int width, int height,
        List<PalmDetection> results, float scoreThreshold = 0.55f, float nmsThreshold = 0.3f, int maxHands = 2)
    {
        results.Clear();
        float scale = Math.Max(width, height);
        const float inv = 1f / InputSize;

        // Collect candidates above threshold. At most a handful per frame.
        var candidates = new List<PalmDetection>(8);
        for (int a = 0; a < AnchorCount; a++)
        {
            float logit = scores[a];
            float score = 1f / (1f + MathF.Exp(-logit));
            if (score < scoreThreshold)
            {
                continue;
            }
            int cell = a >> 1;
            float anchorX = ((cell % 24) + 0.5f) / 24f;
            float anchorY = ((cell / 24) + 0.5f) / 24f;
            int o = a * RegressorSize;
            float cx = regressors[o] * inv;
            float cy = regressors[o + 1] * inv;
            float bw = regressors[o + 2] * inv;
            float bh = regressors[o + 3] * inv;

            var d = new PalmDetection
            {
                Score = score,
                X1 = (cx - bw * 0.5f + anchorX) * scale - padX,
                Y1 = (cy - bh * 0.5f + anchorY) * scale - padY,
                X2 = (cx + bw * 0.5f + anchorX) * scale - padX,
                Y2 = (cy + bh * 0.5f + anchorY) * scale - padY,
            };
            for (int k = 0; k < 7; k++)
            {
                float lx = (regressors[o + 4 + k * 2] * inv + anchorX) * scale - padX;
                float ly = (regressors[o + 5 + k * 2] * inv + anchorY) * scale - padY;
                d.Landmarks[k] = new Vector2(lx, ly);
            }
            candidates.Add(d);
        }

        if (candidates.Count == 0)
        {
            return 0;
        }
        candidates.Sort(static (x, y) => y.Score.CompareTo(x.Score));

        int kept = 0;
        foreach (var cand in candidates)
        {
            bool overlaps = false;
            for (int i = 0; i < results.Count; i++)
            {
                if (IoU(cand, results[i]) > nmsThreshold)
                {
                    overlaps = true;
                    break;
                }
            }
            if (overlaps) continue;
            results.Add(cand);
            kept++;
            if (kept >= maxHands) break;
        }
        return kept;
    }

    private static float IoU(PalmDetection a, PalmDetection b)
    {
        float ix1 = MathF.Max(a.X1, b.X1);
        float iy1 = MathF.Max(a.Y1, b.Y1);
        float ix2 = MathF.Min(a.X2, b.X2);
        float iy2 = MathF.Min(a.Y2, b.Y2);
        float iw = MathF.Max(0, ix2 - ix1);
        float ih = MathF.Max(0, iy2 - iy1);
        float inter = iw * ih;
        float areaA = MathF.Max(0, a.X2 - a.X1) * MathF.Max(0, a.Y2 - a.Y1);
        float areaB = MathF.Max(0, b.X2 - b.X1) * MathF.Max(0, b.Y2 - b.Y1);
        float union = areaA + areaB - inter;
        return union <= 1e-6f ? 0 : inter / union;
    }
}
