namespace BargCore;

/// Separable image resizing with the two filters the OCR model was trained with:
/// pixel-area averaging when shrinking an axis, bilinear (pixel centres at +0.5) when growing it.
static class Resample
{
    readonly record struct Tap(int Index, float Weight);

    static Tap[][] Taps(int source, int target)
    {
        double scale = (double)source / target;
        var all = new Tap[target][];
        for (int d = 0; d < target; d++)
        {
            if (scale >= 1)
            {
                // Area: every source pixel weighted by how much of it the target pixel covers.
                double lo = d * scale, hi = lo + scale;
                var taps = new List<Tap>();
                for (int s = (int)Math.Floor(lo); s < hi - 1e-9 && s < source; s++)
                {
                    double overlap = Math.Min(hi, s + 1) - Math.Max(lo, s);
                    if (overlap > 1e-9) taps.Add(new Tap(s, (float)(overlap / scale)));
                }
                all[d] = [.. taps];
                continue;
            }
            double x = (d + 0.5) * scale - 0.5;
            int i = (int)Math.Floor(x);
            float f = (float)(x - i);
            int a = Math.Clamp(i, 0, source - 1), b = Math.Clamp(i + 1, 0, source - 1);
            all[d] = a == b ? [new Tap(a, 1)] : [new Tap(a, 1 - f), new Tap(b, f)];
        }
        return all;
    }

    /// Resizes an interleaved `channels`-channel 8-bit image, rounding back to 8 bits as OpenCV does.
    public static byte[] Resize(byte[] pixels, int width, int height, int channels, int toWidth, int toHeight)
    {
        var xs = Taps(width, toWidth);
        var ys = Taps(height, toHeight);
        // Horizontal pass into floats, then vertical pass.
        var rows = new float[toWidth * height * channels];
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * width * channels, dstRow = y * toWidth * channels;
            for (int x = 0; x < toWidth; x++)
            {
                for (int c = 0; c < channels; c++)
                {
                    float sum = 0;
                    foreach (var t in xs[x]) sum += pixels[srcRow + t.Index * channels + c] * t.Weight;
                    rows[dstRow + x * channels + c] = sum;
                }
            }
        }
        var output = new byte[toWidth * toHeight * channels];
        int rowLength = toWidth * channels;
        for (int y = 0; y < toHeight; y++)
        {
            for (int i = 0; i < rowLength; i++)
            {
                float sum = 0;
                foreach (var t in ys[y]) sum += rows[t.Index * rowLength + i] * t.Weight;
                output[y * rowLength + i] = (byte)Math.Clamp(MathF.Round(sum, MidpointRounding.ToEven), 0, 255);
            }
        }
        return output;
    }
}
