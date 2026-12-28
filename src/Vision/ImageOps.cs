using System.Numerics;

namespace GestureSpire.Vision;

/// <summary>Small, allocation-light image operations used by the hand tracking pipeline (BGRA8888, tightly packed).</summary>
public static class ImageOps
{
    /// <summary>Copies a BGRA frame horizontally mirrored into a tightly packed buffer.</summary>
    public static void MirrorBgra(byte[] src, int width, int height, int srcStride, byte[] dst)
    {
        for (int y = 0; y < height; y++)
        {
            int srow = y * srcStride;
            int drow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int s = srow + x * 4;
                int d = drow + (width - 1 - x) * 4;
                dst[d] = src[s];
                dst[d + 1] = src[s + 1];
                dst[d + 2] = src[s + 2];
                dst[d + 3] = 255;
            }
        }
    }

    /// <summary>Letterboxes a mirrored BGRA frame into a size x size RGB float tensor in [0,1] (NHWC, batch 1).</summary>
    public static void LetterboxToRgbFloat(byte[] bgra, int width, int height, int size, float[] dst, out float ratio, out int padLeft, out int padTop)
    {
        Array.Clear(dst, 0, size * size * 3);
        ratio = MathF.Min(size / (float)width, size / (float)height);
        int rw = (int)(width * ratio);
        int rh = (int)(height * ratio);
        padLeft = (size - rw) / 2;
        padTop = (size - rh) / 2;

        for (int y = 0; y < rh; y++)
        {
            float sy = (y + 0.5f) / ratio - 0.5f;
            for (int x = 0; x < rw; x++)
            {
                float sx = (x + 0.5f) / ratio - 0.5f;
                SampleBilinear(bgra, width, height, sx, sy, out float b, out float g, out float r);
                int d = ((y + padTop) * size + (x + padLeft)) * 3;
                dst[d] = r * (1f / 255f);
                dst[d + 1] = g * (1f / 255f);
                dst[d + 2] = b * (1f / 255f);
            }
        }
    }

    /// <summary>Resamples an RGB/BGRA crop into an RGB float tensor. Uses area averaging when shrinking, bilinear when growing.</summary>
    public static void ResizeToRgbFloat(byte[] bgra, int width, int height, int dstW, int dstH, float[] dst)
    {
        bool downscale = width >= dstW && height >= dstH;
        for (int dy = 0; dy < dstH; dy++)
        {
            for (int dx = 0; dx < dstW; dx++)
            {
                float r, g, b;
                if (downscale)
                {
                    AreaSample(bgra, width, height, dx * width / (float)dstW, dy * height / (float)dstH,
                        (dx + 1) * width / (float)dstW, (dy + 1) * height / (float)dstH, out r, out g, out b);
                }
                else
                {
                    float sx = (dx + 0.5f) * width / dstW - 0.5f;
                    float sy = (dy + 0.5f) * height / dstH - 0.5f;
                    SampleBilinear(bgra, width, height, sx, sy, out b, out g, out r);
                }
                int o = (dy * dstW + dx) * 3;
                dst[o] = r * (1f / 255f);
                dst[o + 1] = g * (1f / 255f);
                dst[o + 2] = b * (1f / 255f);
            }
        }
    }

    /// <summary>Crops [x1,x2) x [y1,y2) out of a BGRA image into a new tightly packed buffer.</summary>
    public static byte[] CropBgra(byte[] src, int srcWidth, int x1, int y1, int x2, int y2, out int outW, out int outH)
    {
        outW = Math.Max(0, x2 - x1);
        outH = Math.Max(0, y2 - y1);
        var result = new byte[outW * outH * 4];
        for (int y = 0; y < outH; y++)
        {
            Buffer.BlockCopy(src, ((y + y1) * srcWidth + x1) * 4, result, y * outW * 4, outW * 4);
        }
        return result;
    }

    /// <summary>Draws a black-bordered, zero-padded copy of BGRA data into a square buffer of side x side.</summary>
    public static byte[] PadToSquareBgra(byte[] src, int srcW, int srcH, int side, int left, int top)
    {
        var result = new byte[side * side * 4];
        int copyW = Math.Min(srcW, side - left);
        int copyH = Math.Min(srcH, side - top);
        for (int y = 0; y < copyH; y++)
        {
            Buffer.BlockCopy(src, y * srcW * 4, result, ((y + top) * side + left) * 4, copyW * 4);
        }
        return result;
    }

    /// <summary>Port of OpenCV getRotationMatrix2D: returns a 2x3 affine that rotates around center by angleDeg (CCW in math coordinates).</summary>
    public static (float M00, float M01, float M02, float M10, float M11, float M12) GetRotationMatrix2D(float cx, float cy, float angleDeg)
    {
        double rad = angleDeg * Math.PI / 180.0;
        float alpha = (float)Math.Cos(rad);
        float beta = (float)Math.Sin(rad);
        return (
            alpha, beta, (1 - alpha) * cx - beta * cy,
            -beta, alpha, beta * cx + (1 - alpha) * cy);
    }

    /// <summary>Port of cv2.warpAffine with bilinear interpolation and zero border (forward affine M, same size output).</summary>
    public static byte[] WarpAffineBgra(byte[] src, int width, int height, (float M00, float M01, float M02, float M10, float M11, float M12) m)
    {
        var dst = new byte[width * height * 4];
        // Invert affine.
        float det = m.M00 * m.M11 - m.M01 * m.M10;
        if (MathF.Abs(det) < 1e-9f)
        {
            return dst;
        }
        float inv = 1f / det;
        float i00 = m.M11 * inv;
        float i01 = -m.M01 * inv;
        float i02 = (m.M01 * m.M12 - m.M02 * m.M11) * inv;
        float i10 = -m.M10 * inv;
        float i11 = m.M00 * inv;
        float i12 = (m.M02 * m.M10 - m.M00 * m.M12) * inv;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float sx = i00 * x + i01 * y + i02;
                float sy = i10 * x + i11 * y + i12;
                int d = (y * width + x) * 4;
                if (sx < -0.5f || sy < -0.5f || sx > width - 0.5f || sy > height - 0.5f)
                {
                    continue; // zero border outside (with half-pixel tolerance)
                }
                int x0 = (int)MathF.Floor(sx);
                int y0 = (int)MathF.Floor(sy);
                float fx = sx - x0;
                float fy = sy - y0;
                float b = 0, g = 0, r = 0;
                Accumulate(src, width, height, x0, y0, (1 - fx) * (1 - fy), ref b, ref g, ref r);
                Accumulate(src, width, height, x0 + 1, y0, fx * (1 - fy), ref b, ref g, ref r);
                Accumulate(src, width, height, x0, y0 + 1, (1 - fx) * fy, ref b, ref g, ref r);
                Accumulate(src, width, height, x0 + 1, y0 + 1, fx * fy, ref b, ref g, ref r);
                dst[d] = ClampByte(b);
                dst[d + 1] = ClampByte(g);
                dst[d + 2] = ClampByte(r);
                dst[d + 3] = 255;
            }
        }
        return dst;
    }

    private static void Accumulate(byte[] src, int w, int h, int x, int y, float weight, ref float b, ref float g, ref float r)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h || weight == 0)
        {
            return;
        }
        int i = (y * w + x) * 4;
        b += src[i] * weight;
        g += src[i + 1] * weight;
        r += src[i + 2] * weight;
    }

    private static byte ClampByte(float v) => v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + 0.5f);

    private static void SampleBilinear(byte[] bgra, int w, int h, float sx, float sy, out float b, out float g, out float r)
    {
        if (sx < 0) sx = 0;
        if (sy < 0) sy = 0;
        if (sx > w - 1) sx = w - 1;
        if (sy > h - 1) sy = h - 1;
        int x0 = (int)sx;
        int y0 = (int)sy;
        int x1 = Math.Min(x0 + 1, w - 1);
        int y1 = Math.Min(y0 + 1, h - 1);
        float fx = sx - x0;
        float fy = sy - y0;
        int i00 = (y0 * w + x0) * 4;
        int i10 = (y0 * w + x1) * 4;
        int i01 = (y1 * w + x0) * 4;
        int i11 = (y1 * w + x1) * 4;
        float w00 = (1 - fx) * (1 - fy);
        float w10 = fx * (1 - fy);
        float w01 = (1 - fx) * fy;
        float w11 = fx * fy;
        b = bgra[i00] * w00 + bgra[i10] * w10 + bgra[i01] * w01 + bgra[i11] * w11;
        g = bgra[i00 + 1] * w00 + bgra[i10 + 1] * w10 + bgra[i01 + 1] * w01 + bgra[i11 + 1] * w11;
        r = bgra[i00 + 2] * w00 + bgra[i10 + 2] * w10 + bgra[i01 + 2] * w01 + bgra[i11 + 2] * w11;
    }

    private static void AreaSample(byte[] bgra, int w, int h, float fx0, float fy0, float fx1, float fy1, out float r, out float g, out float b)
    {
        // Integrate pixel coverage over the source rectangle [fx0,fx1) x [fy0,fy1).
        int x0 = Math.Max(0, (int)MathF.Floor(fx0));
        int y0 = Math.Max(0, (int)MathF.Floor(fy0));
        int x1 = Math.Min(w, (int)MathF.Ceiling(fx1));
        int y1 = Math.Min(h, (int)MathF.Ceiling(fy1));
        float sb = 0, sg = 0, sr = 0, sw = 0;
        for (int y = y0; y < y1; y++)
        {
            float wy = MathF.Min(fy1, y + 1) - MathF.Max(fy0, y);
            if (wy <= 0) continue;
            for (int x = x0; x < x1; x++)
            {
                float wx = MathF.Min(fx1, x + 1) - MathF.Max(fx0, x);
                if (wx <= 0) continue;
                float weight = wx * wy;
                int i = (y * w + x) * 4;
                sb += bgra[i] * weight;
                sg += bgra[i + 1] * weight;
                sr += bgra[i + 2] * weight;
                sw += weight;
            }
        }
        if (sw <= 0)
        {
            b = g = r = 0;
            return;
        }
        b = sb / sw;
        g = sg / sw;
        r = sr / sw;
    }
}
