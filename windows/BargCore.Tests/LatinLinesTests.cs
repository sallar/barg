using System.Text;
using BargCore;

namespace BargCore.Tests;

/// Latin-script lines read again with Windows' own OCR: only on Windows, with an OCR language installed.
[TestClass]
public sealed class LatinLinesTests
{
    const double Dpi = 200, PageHeight = 595;
    static readonly string[] Names = ["Friedrich Nietzsche", "Immanuel Kant", "Arthur Schopenhauer", "Baruch Spinoza", "Gottfried Leibniz"];

    [TestMethod(DisplayName = "Latin lines on many pages are read at once, though Windows' engine reads one line at a time")]
    public async Task ManyPages()
    {
        if (LatinLines.RecognizerLanguage is null)
        {
            Assert.Inconclusive("Needs Windows with a Latin-script OCR language.");
            return;
        }
        const int count = 24;
        string path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "names.pdf");
        File.WriteAllBytes(path, NamesPdf(count));
        try
        {
            using var pdf = new PdfSource(path);
            var pages = Enumerable.Range(0, count).Select(_ => new OcrPage { Lines = [.. Names.Select((_, i) => new OcrLine { Box = LineBox(i), Text = "misread" })] }).ToList();
            int last = 0;
            int changed = await LatinLines.Reread(pages, pdf, Dpi, 8, (_, of) => last = of, CancellationToken.None);
            Assert.AreEqual(count * Names.Length, last);
            Assert.AreEqual(count * Names.Length, changed);
            foreach (var page in pages) CollectionAssert.AreEqual(Names, page.Lines.Select(l => l.Text).ToArray());
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }

    static double Baseline(int line) => 500 - 80 * line;

    static Box LineBox(int line)
    {
        double scale = Dpi / 72, top = PageHeight - Baseline(line) - 18, bottom = PageHeight - Baseline(line) + 6;
        return new Box(38 * scale, top * scale, 300 * scale, bottom * scale);
    }

    /// `count` pages with the names in Helvetica, one per line.
    static byte[] NamesPdf(int count)
    {
        string text = string.Concat(Names.Select((name, i) => $"BT /F 24 Tf 40 {Baseline(i)} Td ({name}) Tj ET\n"));
        List<string> objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Count {count} /Kids [{string.Join(' ', Enumerable.Range(0, count).Select(i => $"{5 + i} 0 R"))}] >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {text.Length} >>\nstream\n{text}endstream",
            .. Enumerable.Repeat($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 420 {PageHeight}] /Resources << /Font << /F 3 0 R >> >> /Contents 4 0 R >>", count),
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        int xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer << /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
