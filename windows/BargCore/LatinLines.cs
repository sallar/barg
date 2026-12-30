namespace BargCore;

/// Latin-script lines (footnotes with German or English names, a title page's original title)
/// read again with the system's OCR (port of `pdf2epub/latin.py`). The Bina reader is trained
/// for Persian and reads Latin text letter by letter with many slips («Friedrieh zāllnor»).
/// On Windows that is Windows.Media.Ocr, with the first Latin-script recognizer installed; with
/// none installed (or off Windows), the lines keep Bina's reading.
static partial class LatinLines
{
    const double MinimumShare = 0.6;  // share of letters that must be Latin
    const double Dpi = 300;           // system OCR does best with a sharper crop than the Persian reader needs

    public static bool IsLatin(string text)
    {
        int latin = 0, persian = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int s = rune.Value;
            if (s is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= 0xC0 and <= 0x24F) latin++;
            if (s is >= 0x600 and <= 0x6FF) persian++;
        }
        return latin >= 3 && latin >= MinimumShare * (latin + persian);
    }

    /// Replaces mostly-Latin lines with the system OCR's reading, a few pages at once. Returns how many changed.
    public static async Task<int> Reread(List<OcrPage> pages, PdfSource pdf, double ocrDpi, int pagesInFlight,
                                         Action<int, int> progress, CancellationToken cancellation)
    {
        var todo = pages.Select((page, p) => (p, Lines: page.Lines.Select((l, i) => (l, i)).Where(x => IsLatin(x.l.Text)).Select(x => x.i).ToList()))
            .Where(t => t.Lines.Count > 0).ToList();
        int total = todo.Sum(t => t.Lines.Count);
        if (total == 0 || CreateRecognizer() is not { } recognizer) return 0;
        double scale = Dpi / ocrDpi;
        int changed = 0, done = 0;
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = pagesInFlight, CancellationToken = cancellation },
            async (item, token) =>
            {
                var image = pdf.Render(item.p, Dpi);
                foreach (var li in item.Lines)
                {
                    token.ThrowIfCancellationRequested();
                    var line = pages[item.p].Lines[li];
                    string text = await recognizer(Crop(image, line.Box, scale));
                    if (text.Length > 0 && IsLatin(text) && text != line.Text)
                    {
                        line.Text = text;
                        Interlocked.Increment(ref changed);
                    }
                    progress(Interlocked.Increment(ref done), total);
                }
            });
        return changed;
    }

    /// The line at `scale` with a quarter line height of margin; outside the page is black, as
    /// Pillow's crop leaves it.
    static PageImage Crop(PageImage image, Box box, double scale)
    {
        double x0 = box.X0 * scale, y0 = box.Y0 * scale, x1 = box.X1 * scale, y1 = box.Y1 * scale;
        double pad = 0.25 * (y1 - y0);
        int left = (int)(x0 - pad), top = (int)(y0 - pad), width = (int)(x1 + pad) - left, height = (int)(y1 + pad) - top;
        var rgb = new byte[Math.Max(1, width * height * 3)];
        for (int y = Math.Max(0, top); y < Math.Min(image.Height, top + height); y++)
        {
            int from = Math.Max(0, left), to = Math.Min(image.Width, left + width);
            if (to > from) Array.Copy(image.Rgb, 3 * (y * image.Width + from), rgb, 3 * ((y - top) * width + from - left), 3 * (to - from));
        }
        return new PageImage(Math.Max(1, width), Math.Max(1, height), rgb);
    }

#if WINDOWS
    /// The Latin-script languages tried, in order; Windows has OCR for those whose language pack is installed.
    static readonly string[] Languages = ["en", "de", "fr", "it", "es"];

    /// Which recognizer is used, for the app to show: null when none is installed.
    public static string? RecognizerLanguage => FindLanguage()?.DisplayName;

    static Windows.Globalization.Language? FindLanguage() =>
        Languages.Select(tag => Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages
                .FirstOrDefault(l => l.LanguageTag.Equals(tag, StringComparison.OrdinalIgnoreCase)
                                     || l.LanguageTag.StartsWith(tag + "-", StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(l => l is not null);

    static Func<PageImage, Task<string>>? CreateRecognizer()
    {
        if (FindLanguage() is not { } language || Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(language) is not { } engine) return null;
        // The engine fails with "Another RecognizeAsync operation is already running!" if asked for a second line
        // meanwhile, so the pages take turns; each still renders and crops on its own thread.
        var turn = new SemaphoreSlim(1);
        return async image =>
        {
            using var bitmap = ToSoftwareBitmap(Fit(WithBorder(image), (int)Windows.Media.Ocr.OcrEngine.MaxImageDimension));
            await turn.WaitAsync();
            Windows.Media.Ocr.OcrResult result;
            try { result = await engine.RecognizeAsync(bitmap); }
            finally { turn.Release(); }
            // The pieces it finds, left to right.
            return string.Join(" ", result.Lines.OrderBy(l => l.Words.Count > 0 ? l.Words[0].BoundingRect.X : 0).Select(l => l.Text));
        };
    }

    /// Windows OCR drops letters at the edge of a tight crop («prose.» read as «rose.»): white paper
    /// around the line, as wide as the line is tall, gives it room.
    static PageImage WithBorder(PageImage image)
    {
        int border = image.Height;
        int width = image.Width + 2 * border, height = image.Height + 2 * border;
        var rgb = new byte[width * height * 3];
        Array.Fill(rgb, (byte)255);
        for (int y = 0; y < image.Height; y++)
            Array.Copy(image.Rgb, 3 * y * image.Width, rgb, 3 * ((y + border) * width + border), 3 * image.Width);
        return new PageImage(width, height, rgb);
    }

    /// Windows OCR refuses images larger than `MaxImageDimension` on either side: scale such a line down.
    static PageImage Fit(PageImage image, int maximum)
    {
        if (image.Width <= maximum && image.Height <= maximum) return image;
        double scale = (double)maximum / Math.Max(image.Width, image.Height);
        int width = Math.Max(1, (int)(image.Width * scale)), height = Math.Max(1, (int)(image.Height * scale));
        return new PageImage(width, height, Resample.Resize(image.Rgb, image.Width, image.Height, 3, width, height));
    }

    static Windows.Graphics.Imaging.SoftwareBitmap ToSoftwareBitmap(PageImage image)
    {
        var bgra = new byte[image.Width * image.Height * 4];
        for (int i = 0; i < image.Width * image.Height; i++)
        {
            bgra[4 * i] = image.Rgb[3 * i + 2]; bgra[4 * i + 1] = image.Rgb[3 * i + 1]; bgra[4 * i + 2] = image.Rgb[3 * i]; bgra[4 * i + 3] = 255;
        }
        var bitmap = new Windows.Graphics.Imaging.SoftwareBitmap(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, image.Width, image.Height,
                                                                 Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
        bitmap.CopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bgra));
        return bitmap;
    }
#else
    public static string? RecognizerLanguage => null;

    static Func<PageImage, Task<string>>? CreateRecognizer() => null;
#endif
}
