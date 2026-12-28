using System.Numerics;

namespace GestureSpire.Vision;

public sealed class HandPrediction
{
    public bool Valid;
    public float Confidence;
    public float Handedness;
    public readonly Vector3[] Image = new Vector3[21]; // landmarks in full mirrored camera frame (pixels, z relative scaled)
    public readonly Vector3[] World = new Vector3[21]; // hand-centred metric-ish landmarks, upright orientation
    public float NextX1, NextY1, NextX2, NextY2;
    public float BoxX1, BoxY1, BoxX2, BoxY2;
}

/// <summary>
/// Pre/post-processing for the MediaPipe hand landmark model (OpenCV Zoo mp_handpose, Apache-2.0).
/// Input 224x224 RGB float in [0,1]; outputs 21 image landmarks, presence, handedness and 21 world landmarks.
/// </summary>
public static class HandLandmarkEstimator
{
    public const int InputSize = 224;

    public struct CropContext
    {
        public float AngleDeg;
        public float Alpha, Beta;
        public float PadBiasX, PadBiasY;
        public float OrigCenterX, OrigCenterY;
        public float ScaleMax;
        public float RotBoxX1, RotBoxY1, RotBoxX2, RotBoxY2;
    }

    /// <summary>Builds the upright, tightly cropped 224x224 RGB input for the hand landmark model from a palm detection.</summary>
    public static bool PrepareInput(byte[] frame, int width, int height, PalmDetection palm, float[] dst, out CropContext ctx)
    {
        ctx = default;

        // ---- First crop: enlarge the palm box 4x, pad to a square (diagonal length) ----
        float pw = palm.X2 - palm.X1;
        float ph = palm.Y2 - palm.Y1;
        if (pw <= 2 || ph <= 2)
        {
            return false;
        }
        float cx = (palm.X1 + palm.X2) * 0.5f;
        float cy = (palm.Y1 + palm.Y2) * 0.5f;
        float halfW = pw * 2f; // 4x enlarge => half size = wh * 4 / 2
        float halfH = ph * 2f;
        int ix1 = Math.Clamp((int)(cx - halfW), 0, width);
        int iy1 = Math.Clamp((int)(cy - halfH), 0, height);
        int ix2 = Math.Clamp((int)(cx + halfW), 0, width);
        int iy2 = Math.Clamp((int)(cy + halfH), 0, height);
        if (ix2 - ix1 < 2 || iy2 - iy1 < 2)
        {
            return false;
        }

        byte[] crop = ImageOps.CropBgra(frame, width, ix1, iy1, ix2, iy2, out int cw, out int ch);
        int side = (int)MathF.Sqrt(cw * cw + ch * ch);
        if (side < 4)
        {
            return false;
        }
        int left = (side - cw) / 2;
        int top = (side - ch) / 2;
        byte[] padded = ImageOps.PadToSquareBgra(crop, cw, ch, side, left, top);
        float biasX = ix1 - left;
        float biasY = iy1 - top;

        float[] lx = new float[7];
        float[] ly = new float[7];
        for (int k = 0; k < 7; k++)
        {
            lx[k] = palm.Landmarks[k].X - biasX;
            ly[k] = palm.Landmarks[k].Y - biasY;
        }

        // Orientation from palm base (landmark 0) to middle finger base (landmark 9).
        float p1x = lx[0], p1y = ly[0], p2x = lx[2], p2y = ly[2];
        float radians = MathF.PI / 2f - MathF.Atan2(-(p2y - p1y), p2x - p1x);
        radians -= 2f * MathF.PI * MathF.Floor((radians + MathF.PI) / (2f * MathF.PI));
        float angleDeg = radians * (180f / MathF.PI);

        float centerX = side * 0.5f;
        float centerY = side * 0.5f;
        var m = ImageOps.GetRotationMatrix2D(centerX, centerY, angleDeg);
        byte[] rotated = ImageOps.WarpAffineBgra(padded, side, side, m);

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (int k = 0; k < 7; k++)
        {
            float rx = m.M00 * lx[k] + m.M01 * ly[k] + m.M02;
            float ry = m.M10 * lx[k] + m.M11 * ly[k] + m.M12;
            if (rx < minX) minX = rx;
            if (rx > maxX) maxX = rx;
            if (ry < minY) minY = ry;
            if (ry > maxY) maxY = ry;
        }

        // ---- Second crop: shift up 0.4*h, enlarge 3x, clip, pad to square ----
        float bw = maxX - minX;
        float bh = maxY - minY;
        float y1 = minY - 0.4f * bh;
        float y2 = maxY - 0.4f * bh;
        float bcx = (minX + maxX) * 0.5f;
        float bcy = (y1 + y2) * 0.5f;
        float hw = bw * 1.5f; // 3x enlarge => half size = wh * 3 / 2
        float hh = bh * 1.5f;
        int rx1 = Math.Clamp((int)(bcx - hw), 0, side);
        int ry1 = Math.Clamp((int)(bcy - hh), 0, side);
        int rx2 = Math.Clamp((int)(bcx + hw), 0, side);
        int ry2 = Math.Clamp((int)(bcy + hh), 0, side);
        int rw = rx2 - rx1;
        int rh = ry2 - ry1;
        if (rw < 2 || rh < 2)
        {
            return false;
        }

        byte[] crop2 = ImageOps.CropBgra(rotated, side, rx1, ry1, rx2, ry2, out int cw2, out int ch2);
        int side2 = Math.Max(cw2, ch2);
        int left2 = (side2 - cw2) / 2;
        int top2 = (side2 - ch2) / 2;
        byte[] padded2 = ImageOps.PadToSquareBgra(crop2, cw2, ch2, side2, left2, top2);
        ImageOps.ResizeToRgbFloat(padded2, side2, side2, InputSize, InputSize, dst);

        float sw = rx2 - rx1;
        float sh = ry2 - ry1;
        float scale = MathF.Max(sw / InputSize, sh / InputSize);

        float alpha = MathF.Cos(radians);
        float beta = MathF.Sin(radians);
        // Inverse of the first rotation around its center, evaluated for the rotated crop center.
        float invTx = -(alpha * m.M02 - beta * m.M12);
        float invTy = -(beta * m.M02 + alpha * m.M12);
        float origCx = alpha * bcx - beta * bcy + invTx;
        float origCy = beta * bcx + alpha * bcy + invTy;

        ctx = new CropContext
        {
            AngleDeg = angleDeg,
            Alpha = alpha,
            Beta = beta,
            PadBiasX = biasX,
            PadBiasY = biasY,
            OrigCenterX = origCx,
            OrigCenterY = origCy,
            ScaleMax = scale,
            RotBoxX1 = rx1,
            RotBoxY1 = ry1,
            RotBoxX2 = rx2,
            RotBoxY2 = ry2,
        };
        return true;
    }

    public static bool Postprocess(ReadOnlySpan<float> landmarks, ReadOnlySpan<float> world, float confidence, float handedness, in CropContext ctx, HandPrediction result)
    {
        result.Valid = false;
        result.Confidence = confidence;
        result.Handedness = handedness;
        if (landmarks.Length < 63 || world.Length < 63)
        {
            return false;
        }
        float alpha = ctx.Alpha;
        float beta = ctx.Beta;
        float scale = ctx.ScaleMax;
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;

        for (int i = 0; i < 21; i++)
        {
            float lx = (landmarks[i * 3] - InputSize * 0.5f) * scale;
            float ly = (landmarks[i * 3 + 1] - InputSize * 0.5f) * scale;
            float lz = landmarks[i * 3 + 2] * scale;
            float rx = lx * alpha - ly * beta;
            float ry = lx * beta + ly * alpha;
            float fx = rx + ctx.OrigCenterX + ctx.PadBiasX;
            float fy = ry + ctx.OrigCenterY + ctx.PadBiasY;
            result.Image[i] = new Vector3(fx, fy, lz);
            if (fx < minX) minX = fx;
            if (fx > maxX) maxX = fx;
            if (fy < minY) minY = fy;
            if (fy > maxY) maxY = fy;

            float wx = world[i * 3];
            float wy = world[i * 3 + 1];
            float wz = world[i * 3 + 2];
            result.World[i] = new Vector3(wx * alpha - wy * beta, wx * beta + wy * alpha, wz);
        }

        float bw = maxX - minX;
        float bh = maxY - minY;
        result.BoxX1 = minX;
        result.BoxY1 = minY;
        result.BoxX2 = maxX;
        result.BoxY2 = maxY;
        result.NextX1 = minX - bw * 0.325f; // enlarge 1.65 around center after shifting up 0.1*h
        result.NextX2 = maxX + bw * 0.325f;
        result.NextY1 = minY - bh * 0.1f - bh * 0.325f;
        result.NextY2 = maxY - bh * 0.1f + bh * 0.325f;
        result.Valid = true;
        return true;
    }
}
