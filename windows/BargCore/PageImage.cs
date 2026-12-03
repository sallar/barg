namespace BargCore;

/// A rendered PDF page: interleaved 8-bit RGB plus its luma, the two views the OCR needs.
public sealed class PageImage
{
    public int Width { get; }
    public int Height { get; }
    internal byte[] Rgb { get; }
    /// ITU-R 601 luma, rounded as Pillow's "L" conversion does.
    internal byte[] Gray { get; }

    internal PageImage(int width, int height, byte[] rgb, byte[] gray)
    {
        (Width, Height, Rgb, Gray) = (width, height, rgb, gray);
    }

    internal PageImage(int width, int height, byte[] rgb)
    {
        (Width, Height, Rgb) = (width, height, rgb);
        Gray = new byte[width * height];
        for (int i = 0; i < width * height; i++)
        {
            uint r = rgb[3 * i], g = rgb[3 * i + 1], b = rgb[3 * i + 2];
            Gray[i] = (byte)((r * 19595 + g * 38470 + b * 7471 + 0x8000) >> 16);
        }
    }

    /// An image file as a page (the CLI uses this to compare with the Python pipeline on identical pixels).
    public static PageImage Load(string path)
    {
        var (width, height, rgb) = Png.Decode(File.ReadAllBytes(path));
        return new PageImage(width, height, rgb);
    }

    public byte[] EncodePng() => Png.Encode(Width, Height, Rgb);
}
