using System.Text;
using System.Text.Json;
using BargCore;

namespace BargCore.Tests;

/// The Mac app's tests read the same files, so both apps write the same text.
[TestClass]
public sealed class TextExportTests
{
    static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    /// `export` is made-up blocks with every kind, repeated note numbers, a note without a marker, and text
    /// that looks like Markdown; the others are the prototype's OCR.
    static List<Block> Blocks(string name) => name != "export"
        ? Layout.Analyze(BargJson.ReadOcr(Fixture($"{name}.ocr.json")).Pages)
        : JsonSerializer.Deserialize<List<BargJson.LayoutEntry>>(File.ReadAllBytes(Fixture("export.layout.json")), BargJson.Options)!
            .Select(e => new Block
            {
                Kind = Enum.Parse<BlockKind>(e.Kind, ignoreCase: true),
                Level = e.Level,
                Page = e.Page - 1,
                Text = e.Text,
                Note = e.Kind == "note" ? $"n{e.Page}-{e.Level}" : "",
            }).ToList();

    [TestMethod(DisplayName = "A book is written as expected, and the same as on the Mac")]
    [DataRow(TextFormat.PlainText, "export.txt")]
    [DataRow(TextFormat.Markdown, "export.md")]
    [DataRow(TextFormat.PlainText, "notes.txt")]
    [DataRow(TextFormat.Markdown, "notes.md")]
    [DataRow(TextFormat.PlainText, "scanned-hard.txt")]
    [DataRow(TextFormat.Markdown, "scanned-hard.md")]
    public void Expected(TextFormat format, string file)
    {
        string text = TextExport.Text(Blocks(Path.GetFileNameWithoutExtension(file)), format);
        Assert.AreEqual(File.ReadAllText(Fixture(file), Encoding.UTF8), text);
    }

    [TestMethod(DisplayName = "Every note is kept, and no private marker is")]
    [DataRow("export")]
    [DataRow("notes")]
    [DataRow("notes2")]
    [DataRow("scanned-hard")]
    [DataRow("scanned-hard.ketab")]
    public void NotesAndMarkers(string name)
    {
        var blocks = Blocks(name);
        var notes = blocks.Where(b => b.Kind == BlockKind.Note).ToList();
        Assert.AreEqual(notes.Count, notes.Select(n => n.Note).Distinct().Count());
        foreach (var format in Enum.GetValues<TextFormat>())
        {
            string text = TextExport.Text(blocks, format);
            Assert.IsFalse(text.Any(c => c is >= '\uE000' and <= '\uF8FF'));
            var lines = text.Split('\n');
            foreach (var note in notes)
            {
                string number = Layout.NoteNumber(note.Note);
                string[] starts = format == TextFormat.PlainText ? [$"[{number}] "] : [$"[^{note.Note}]: ", $"{number}. "];
                Assert.IsTrue(lines.Any(line => starts.Any(s => line.StartsWith(s, StringComparison.Ordinal))), note.Note);
            }
        }
    }

    [TestMethod(DisplayName = "A saved file is UTF-8 without a byte order mark, replaces an older one, and a failed save leaves nothing behind")]
    public void Saves()
    {
        var blocks = Blocks("notes");
        var result = new ConversionResult("book.epub", "", [], blocks, new Cleanup(), 0, 0);
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(folder, "کتاب.md");
            File.WriteAllText(path, "old");
            TextExport.Write(result, TextFormat.Markdown, path);
            CollectionAssert.AreEqual(File.ReadAllBytes(Fixture("notes.md")), File.ReadAllBytes(path));

            // A file of the user's that looks like a temporary one is left alone.
            string mine = path + ".partial";
            File.WriteAllText(mine, "mine");
            TextExport.Write(result, TextFormat.Markdown, path);
            Assert.AreEqual("mine", File.ReadAllText(mine));

            string taken = Directory.CreateDirectory(Path.Combine(folder, "taken.txt")).FullName;
            Assert.Throws<Exception>(() => TextExport.Write(result, TextFormat.PlainText, taken));
            CollectionAssert.AreEquivalent(new[] { path, mine, taken }, Directory.GetFileSystemEntries(folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [TestMethod(DisplayName = "Notes on a title page, which layout makes centred, are still notes")]
    public void TitlePageNotes()
    {
        List<Block> blocks =
        [
            new() { Kind = BlockKind.Title, Level = 1, Text = "کتاب" },
            new() { Kind = BlockKind.Center, Text = "نویسنده\uE001n1-1\uE002" },
            new() { Kind = BlockKind.Center, Text = "یادداشت.", Note = "n1-1" },
            new() { Kind = BlockKind.Center, Text = "بی‌نشان.", Note = "n1-2" },
        ];
        Assert.AreEqual("# کتاب\n\nنویسنده[^n1-1]\n\n[^n1-1]: یادداشت.\n\n۲. بی‌نشان.\n", TextExport.Text(blocks, TextFormat.Markdown));
        Assert.AreEqual("کتاب\n\nنویسنده[۱]\n\n[۱] یادداشت.\n\n[۲] بی‌نشان.\n", TextExport.Text(blocks, TextFormat.PlainText));
    }

    [TestMethod(DisplayName = "The file's extension chooses the format")]
    [DataRow("کتاب.md", TextFormat.Markdown)]
    [DataRow("a.MD", TextFormat.Markdown)]
    [DataRow("a.markdown", TextFormat.Markdown)]
    [DataRow("a.md.txt", TextFormat.PlainText)]
    [DataRow("a.txt", TextFormat.PlainText)]
    [DataRow("a", TextFormat.PlainText)]
    public void Format(string name, TextFormat expected) => Assert.AreEqual(expected, TextExport.FormatFor(name));

    [TestMethod(DisplayName = "A book without text is an empty file")]
    public void Empty()
    {
        foreach (var format in Enum.GetValues<TextFormat>())
        {
            Assert.AreEqual("", TextExport.Text([], format));
            Assert.AreEqual("", TextExport.Text([new Block { Kind = BlockKind.P, Text = "\uE000" }], format));
        }
    }
}
