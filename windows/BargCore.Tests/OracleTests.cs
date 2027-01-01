using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BargCore;

namespace BargCore.Tests;

/// Expected values come from the Python prototype (`mac/Scripts/make-test-vectors.py`), the same
/// fixtures the Mac app's tests use.
[TestClass]
public sealed class OracleTests
{
    static readonly JsonElement Vectors = JsonDocument.Parse(File.ReadAllBytes(Fixture("vectors.json"))).RootElement;

    static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    static IEnumerable<JsonElement> Cases(string name) => Vectors.GetProperty(name).EnumerateArray();

    [TestMethod(DisplayName = "Reader output is put in logical order exactly as the model's helper does")]
    public void VisualOrderMatches()
    {
        foreach (var c in Cases("visualOrder"))
        {
            string text = c.GetProperty("text").GetString()!, flipped = c.GetProperty("flipped").GetString()!;
            Assert.AreEqual(flipped, VisualOrder.Flip(text), text);
            Assert.AreEqual(text, VisualOrder.Flip(flipped), "flip is its own inverse");
        }
    }

    [TestMethod(DisplayName = "A left-to-right reading becomes text that displays exactly as printed")]
    public void PrintedOrderMatches()
    {
        foreach (var c in Cases("visualOrder"))
        {
            string flipped = c.GetProperty("flipped").GetString()!;
            Assert.AreEqual(c.GetProperty("printed").GetString(), Bidi.AsPrinted(flipped), flipped);
        }
    }

    static readonly JsonElement Ketab = JsonDocument.Parse(File.ReadAllBytes(Fixture("ketab.json"))).RootElement;

    static IEnumerable<JsonElement> KetabCases(string name) => Ketab.GetProperty(name).EnumerateArray();

    [TestMethod(DisplayName = "Ketab's bidi step turns visual order into logical order as bidi.py does")]
    public void KetabBidiMatches()
    {
        foreach (var c in KetabCases("bidi"))
        {
            string visual = c.GetProperty("visual").GetString()!, logical = c.GetProperty("logical").GetString()!;
            Assert.AreEqual(logical, Bidi.LogicalFromVisual(visual), visual);
        }
    }

    [TestMethod(DisplayName = "Ketab's reading is tidied as the prototype tidies it")]
    public void KetabTidyMatches()
    {
        foreach (var c in KetabCases("tidy"))
            Assert.AreEqual(c.GetProperty("tidy").GetString(), KetabReader.Tidy(c.GetProperty("text").GetString()!), c.GetProperty("text").GetString());
    }

    [TestMethod(DisplayName = "A symbol that isn't text gives its probability to the class it counts as")]
    public void FoldsSymbols()
    {
        // Two frames of three classes; the second has neither class 2 nor the blank.
        float[] values = [MathF.Log(0.3f), MathF.Log(0.2f), MathF.Log(0.5f), float.NegativeInfinity, 0, float.NegativeInfinity];
        KetabReader.Fold(values, classes: 3, from: 2, to: 0);
        Assert.AreEqual(0.8, Math.Exp(values[0]), 1e-6);
        Assert.AreEqual(0.2, Math.Exp(values[1]), 1e-6);
        CollectionAssert.AreEqual(new[] { float.NegativeInfinity, float.NegativeInfinity, 0, float.NegativeInfinity }, values[2..]);
    }

    [TestMethod(DisplayName = "Line boxes are put in reading order as the prototype orders Ketab's boxes")]
    public void KetabReadingOrderMatches()
    {
        static List<Box> Boxes(JsonElement e) =>
            e.EnumerateArray().Select(b => b.EnumerateArray().Select(v => v.GetDouble()).ToArray()).Select(v => new Box(v[0], v[1], v[2], v[3])).ToList();
        foreach (var c in KetabCases("readingOrder"))
            CollectionAssert.AreEqual(Boxes(c.GetProperty("ordered")), ReadingOrder.Order(Boxes(c.GetProperty("boxes"))));
    }

    [TestMethod(DisplayName = "Note numbers read at Ketab's marks are placed as the prototype places them")]
    public void KetabPlaceNumbersMatches()
    {
        Assert.AreEqual(NoteMarkers.Holders, Ketab.GetProperty("holders").GetString());
        foreach (var c in KetabCases("placeNumbers"))
        {
            var expected = c.GetProperty("expected");
            string text = c.GetProperty("text").GetString()!;
            Assert.AreEqual(expected.ValueKind == JsonValueKind.Null ? null : expected.GetString(),
                            NoteMarkers.PlaceNumbers(text, c.GetProperty("line").GetString()!,
                                                     c.GetProperty("numbers").EnumerateArray().Select(n => n.GetString()!).ToList()), text);
        }
    }

    [TestMethod(DisplayName = "CTC line scores match the prototype's forward algorithm")]
    public void CtcScores()
    {
        foreach (var c in Cases("ctc"))
        {
            var rows = c.GetProperty("frames").EnumerateArray().Select(r => r.EnumerateArray().Select(v => (float)v.GetDouble()).ToArray()).ToArray();
            var frames = new LineReader.Frames(rows.Length, rows[0].Length, rows.SelectMany(r => r).ToArray());
            var labels = c.GetProperty("labels").EnumerateArray().Select(l => l.GetInt32()).ToList();
            double score = Ctc.LogProbability(frames, labels);
            var expected = c.GetProperty("expected");
            if (expected.ValueKind == JsonValueKind.Null) Assert.AreEqual(double.NegativeInfinity, score);
            else Assert.AreEqual(expected.GetDouble(), score, 1e-4, string.Join(",", labels));
        }
    }

    [TestMethod(DisplayName = "Fuzzy ratios match RapidFuzz")]
    public void FuzzyRatios()
    {
        foreach (var c in Cases("fuzzy"))
        {
            var a = Scalars.Of(c.GetProperty("a").GetString()!);
            var b = Scalars.Of(c.GetProperty("b").GetString()!);
            Assert.AreEqual(c.GetProperty("ratio").GetDouble(), Fuzzy.Ratio(a, b), 1e-9);
            Assert.AreEqual(c.GetProperty("partial").GetDouble(), Fuzzy.PartialRatio(a, b), 1e-9);
        }
    }

    [TestMethod(DisplayName = "The word list knows and proposes the same words as wordfreq does in the prototype")]
    public void LexiconMatches()
    {
        var lexicon = new Lexicon([]);
        foreach (var c in Cases("lexicon"))
        {
            string word = c.GetProperty("word").GetString()!;
            var w = Scalars.Of(word);
            Assert.AreEqual(c.GetProperty("zipf").GetDouble(), lexicon.Zipf(w), word);
            Assert.AreEqual(c.GetProperty("known").GetBoolean(), lexicon.IsKnown(w), word);
            if (c.TryGetProperty("candidates", out var expected) && expected.ValueKind == JsonValueKind.Array)
            {
                CollectionAssert.AreEqual(expected.EnumerateArray().Select(e => e.GetString()).ToList(),
                                          SpellingCheck.Candidates(w, lexicon).Select(Scalars.String).ToList(), word);
            }
        }
    }

    [TestMethod(DisplayName = "Edit opcodes match difflib's SequenceMatcher")]
    public void SequenceMatcherOpcodes()
    {
        foreach (var c in Cases("opcodes"))
        {
            var ops = new SequenceMatcher(Scalars.Of(c.GetProperty("a").GetString()!), Scalars.Of(c.GetProperty("b").GetString()!)).Opcodes()
                .Select(op => $"{op.Tag.ToString().ToLowerInvariant()} {op.I1} {op.I2} {op.J1} {op.J2}").ToList();
            var expected = c.GetProperty("opcodes").EnumerateArray()
                .Select(op => string.Join(" ", op.EnumerateArray().Select(f => f.ValueKind == JsonValueKind.String ? f.GetString() : f.GetInt32().ToString(CultureInfo.InvariantCulture))))
                .ToList();
            CollectionAssert.AreEqual(expected, ops);
        }
    }

    [TestMethod(DisplayName = "Note markers from a re-read are merged into the first reading as the prototype merges them")]
    public void MarkerMerge()
    {
        var lexicon = new Lexicon([]);
        foreach (var c in Cases("merges"))
        {
            var expected = c.GetProperty("expected");
            Assert.AreEqual(expected.ValueKind == JsonValueKind.Null ? null : expected.GetString(),
                            NoteMarkers.Merge(c.GetProperty("old").GetString()!, c.GetProperty("new").GetString()!, w => lexicon.Zipf(w) > 0));
        }
    }

    [TestMethod(DisplayName = "Otsu thresholds match OpenCV")]
    public void OtsuThreshold()
    {
        foreach (var c in Cases("otsu"))
        {
            var pixels = c.GetProperty("pixels").EnumerateArray().Select(p => (byte)p.GetInt32()).ToArray();
            Assert.AreEqual(c.GetProperty("threshold").GetInt32(), (int)NoteMarkers.Otsu(pixels));
        }
    }

    [TestMethod(DisplayName = "Layout of the prototype's OCR gives the prototype's blocks")]
    [DataRow("scanned-hard")]
    [DataRow("scanned-hard.ketab")]
    [DataRow("notes")]
    [DataRow("notes2")]
    public void LayoutMatches(string name)
    {
        var pages = BargJson.ReadOcr(Fixture($"{name}.ocr.json")).Pages;
        var expected = JsonSerializer.Deserialize<List<BargJson.LayoutEntry>>(File.ReadAllBytes(Fixture($"{name}.layout.json")), BargJson.Options)!;
        CollectionAssert.AreEqual(expected, BargJson.Layout(Layout.Analyze(pages)));
    }

    [TestMethod(DisplayName = "Layout doesn't depend on the user's culture (Persian calendar and digits)")]
    public void LayoutUnderPersianCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("fa-IR");
        try
        {
            LayoutMatches("notes");
            EpubMatches("notes");
        }
        finally { CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod(DisplayName = "The EPUB has the prototype's files and contents, apart from its id and date")]
    [DataRow("scanned-hard")]
    [DataRow("scanned-hard.ketab")]
    [DataRow("notes")]
    public void EpubMatches(string name)
    {
        var pages = BargJson.ReadOcr(Fixture($"{name}.ocr.json")).Pages;
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string ours = Path.Combine(folder, "ours.epub");
            Converter.WriteBook(pages, ours, "unused");
            var (ourFiles, ourNames) = Unzip(ours);
            var (theirFiles, theirNames) = Unzip(Fixture($"{name}.epub"));
            CollectionAssert.AreEqual(theirNames, ourNames);
            var volatileParts = new Regex("urn:uuid:[0-9a-f-]+|<meta property=\"dcterms:modified\">[^<]+|<title>[^<]*</title>|<dc:title>[^<]*</dc:title>");
            foreach (var entry in theirNames)
                Assert.AreEqual(volatileParts.Replace(theirFiles[entry], ""), volatileParts.Replace(ourFiles[entry], ""), entry);

            // EPUB readers need `mimetype` first, stored, with no extra field (OCF 3.0 §4.3).
            var raw = File.ReadAllBytes(ours);
            Assert.AreEqual(0x04034B50u, BitConverter.ToUInt32(raw, 0));
            Assert.AreEqual(0, BitConverter.ToUInt16(raw, 8), "stored");
            Assert.AreEqual(0, BitConverter.ToUInt16(raw, 28), "no extra field");
            Assert.AreEqual("mimetypeapplication/epub+zip", Encoding.ASCII.GetString(raw, 30, 28));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// Entry names in archive order and their text.
    static (Dictionary<string, string> Files, List<string> Names) Unzip(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var names = archive.Entries.Select(e => e.FullName).ToList();
        var files = archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        });
        return (files, names);
    }
}

[TestClass]
public sealed class GeometryTests
{
    [TestMethod(DisplayName = "A line cut at a long kashida is joined back into one box")]
    public void MergeCutLine()
    {
        Box right = new(500, 100, 900, 130), left = new(100, 102, 420, 131);
        CollectionAssert.AreEqual(new[] { new Box(100, 100, 900, 131) }, ReadingOrder.MergeRows([right, left]));
    }

    [TestMethod(DisplayName = "Boxes on different rows stay apart")]
    public void KeepRows()
    {
        List<Box> boxes = [new(100, 100, 900, 130), new(100, 150, 900, 180)];
        CollectionAssert.AreEqual(boxes, ReadingOrder.MergeRows(boxes));
    }

    [TestMethod(DisplayName = "Two columns are read right column first, rows top to bottom")]
    public void ColumnsRightToLeft()
    {
        Box leftTop = new(100, 100, 400, 130), leftBottom = new(100, 150, 400, 180);
        Box rightTop = new(500, 100, 800, 130), rightBottom = new(500, 150, 800, 180);
        CollectionAssert.AreEqual(new[] { rightTop, rightBottom, leftTop, leftBottom },
                                  ReadingOrder.Order([leftTop, rightBottom, leftBottom, rightTop]));
    }

    [TestMethod(DisplayName = "A minimum-area rectangle around a tilted bar reports its length and thickness")]
    public void TiltedBar()
    {
        var points = new List<(int X, int Y)>();
        for (int x = 0; x < 100; x++) for (int t = 0; t < 5; t++) points.Add((x, x / 10 + t));
        var rect = new MinimumAreaRectangle(points);
        Assert.IsTrue(rect.Length > 95 && rect.Length < 102, $"{rect.Length}");
        Assert.IsTrue(rect.Thickness > 3 && rect.Thickness < 6, $"{rect.Thickness}");
    }

    [TestMethod(DisplayName = "Detector input keeps the page's shape at a 1024-pixel long side, in multiples of 32")]
    public void DetectorSize()
    {
        Assert.AreEqual((800, 1024), LineDetection.InputSize(1700, 2200));
    }

    [TestMethod(DisplayName = "PNG pages survive an encode and decode unchanged")]
    public void PngRoundTrip()
    {
        var rgb = Enumerable.Range(0, 7 * 5 * 3).Select(i => (byte)(i * 37)).ToArray();
        var (width, height, decoded) = Png.Decode(Png.Encode(7, 5, rgb));
        Assert.AreEqual((7, 5), (width, height));
        CollectionAssert.AreEqual(rgb, decoded);
    }
}
