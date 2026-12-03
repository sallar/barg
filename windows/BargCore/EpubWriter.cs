using System.Globalization;
using System.Text;

namespace BargCore;

/// Writes a right-to-left Persian EPUB 3 from layout blocks (port of `pdf2epub/epub.py`):
/// one file per chapter, a nested table of contents, and optionally the first page as the cover.
static class EpubWriter
{
    const string Css = """
        @namespace epub "http://www.idpf.org/2007/ops";
        html { direction: rtl; }
        body { font-family: "Vazirmatn", "Noto Naskh Arabic", "Geeza Pro", "Tahoma", serif;
               line-height: 1.9; margin: 0 4%; text-align: justify; }
        p { margin: 0; text-indent: 1.5em; }
        h1, h2, h3 { text-align: center; line-height: 1.5; margin: 2em 0 1.2em; }
        h3 { font-size: 1.1em; text-align: start; margin: 1.6em 0 0.6em; }
        h1 { font-size: 1.6em; }
        h2 { font-size: 1.3em; }
        h1 + p, h2 + p, h3 + p, p.center + p { text-indent: 0; }
        p.center { text-align: center; text-indent: 0; margin: 0.6em 0; }
        p.ref { text-align: start; text-indent: 0; font-size: 0.9em; line-height: 1.6; }
        a.noteref { text-decoration: none; font-size: 0.75em; vertical-align: super; line-height: 0; }
        aside.note, p.note { font-size: 0.85em; line-height: 1.6; text-indent: 0; margin: 0.3em 0; }
        aside.note p { text-indent: 0; margin: 0; }
        .title-page { text-align: center; margin-top: 30%; }
        .title-page h1 { font-size: 2em; }
        img.cover { display: block; max-width: 100%; max-height: 100%; margin: 0 auto; }

        """;

    static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    public static void Write(List<Block> blocks, string path, string title, string author = "", byte[]? coverPng = null, string language = "fa")
    {
        var chapters = SplitChapters(blocks);
        var headings = Enumerable.Range(0, blocks.Count).Where(i => blocks[i].Kind == BlockKind.Heading).ToList();
        var anchors = headings.Select((block, n) => (block, n)).ToDictionary(x => x.block, x => $"h{x.n}");
        int top = headings.Count == 0 ? 1 : headings.Min(i => blocks[i].Level);  // the title sits beside chapters, not above

        var files = new List<(string Name, byte[] Data)> { ("style.css", Utf8(Css)) };
        var manifest = new List<string>
        {
            """<item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>""",
            """<item id="css" href="style.css" media-type="text/css"/>""",
        };
        var spine = new List<string>();
        var toc = new List<(int Level, string Href, string Label)>();
        if (coverPng is not null)
        {
            files.Add(("cover.png", coverPng));
            files.Add(("cover.xhtml", Utf8(Xhtml(title, $"""<img class="cover" src="cover.png" alt="{Escape(title)}"/>""", language))));
            manifest.Add("""<item id="cover-image" href="cover.png" media-type="image/png" properties="cover-image"/>""");
            manifest.Add("""<item id="cover" href="cover.xhtml" media-type="application/xhtml+xml"/>""");
            spine.Add("""<itemref idref="cover"/>""");
        }
        var names = chapters.Select((_, n) => string.Create(CultureInfo.InvariantCulture, $"chapter{n + 1:000}.xhtml")).ToList();
        var noteFiles = new Dictionary<string, string>();
        for (int n = 0; n < chapters.Count; n++)
            foreach (var i in chapters[n].Blocks.Where(i => blocks[i].Kind == BlockKind.Note)) noteFiles[blocks[i].Note] = names[n];
        var referenced = blocks.Where(b => b.Kind != BlockKind.Note).SelectMany(b => NoteIds(b.Text)).ToHashSet();
        for (int n = 0; n < chapters.Count; n++)
        {
            int i = n + 1;
            string name = names[n];
            var chapter = chapters[n];
            bool isTitlePage = chapter.Blocks.Count > 0 && blocks[chapter.Blocks[0]].Kind == BlockKind.Title;
            string body = Render(chapter.Blocks.Select(k => blocks[k]).ToList(), chapter.Blocks.Select(k => anchors.GetValueOrDefault(k)).ToList(),
                                 noteFiles, referenced, name);
            if (isTitlePage) body = $"<section class=\"title-page\" epub:type=\"titlepage\">\n{body}\n</section>";
            files.Add((name, Utf8(Xhtml(chapter.Label.Length == 0 ? title : chapter.Label, body, language))));
            manifest.Add($"""<item id="c{i}" href="{name}" media-type="application/xhtml+xml"/>""");
            spine.Add($"""<itemref idref="c{i}"/>""");
            if (isTitlePage) toc.Add((top, name, chapter.Label));
            toc.AddRange(chapter.Blocks.Where(k => blocks[k].Kind == BlockKind.Heading)
                .Select(k => (blocks[k].Level, $"{name}#{anchors[k]}", blocks[k].PlainText)));
        }
        files.Add(("nav.xhtml", Utf8(Xhtml(title, $"<nav epub:type=\"toc\" id=\"toc\"><h1>فهرست</h1>\n{Nav(toc)}\n</nav>", language))));

        string modified = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        string creator = author.Length == 0 ? "" : $"<dc:creator>{Escape(author)}</dc:creator>";
        string opf = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="bookid" xml:lang="{language}" dir="rtl">
            <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
            <dc:identifier id="bookid">urn:uuid:{Guid.NewGuid()}</dc:identifier>
            <dc:title>{Escape(title)}</dc:title>{creator}
            <dc:language>{language}</dc:language>
            <meta property="dcterms:modified">{modified}</meta>
            <meta name="primary-writing-mode" content="horizontal-rl"/>
            </metadata>
            <manifest>
            {string.Join("\n", manifest)}
            </manifest>
            <spine page-progression-direction="rtl">
            {string.Join("\n", spine)}
            </spine>
            </package>

            """;
        const string container = """
            <?xml version="1.0" encoding="utf-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
            <rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
            </container>

            """;
        var zip = new ZipWriter();
        zip.Add("mimetype", Utf8("application/epub+zip"), compress: false);  // first and stored, as EPUB requires
        zip.Add("META-INF/container.xml", Utf8(container));
        zip.Add("OEBPS/content.opf", Utf8(opf));
        foreach (var (name, data) in files) zip.Add($"OEBPS/{name}", data);
        // Written beside the target, then moved over it, so a failed write never leaves half a book.
        string temporary = path + ".partial";
        File.WriteAllBytes(temporary, zip.Finished());
        File.Move(temporary, path, overwrite: true);
    }

    /// (table-of-contents label, block indices): a title page, then one file per top-level heading.
    internal static List<(string Label, List<int> Blocks)> SplitChapters(List<Block> blocks)
    {
        var chapters = new List<(string Label, List<int> Blocks)>();
        var rest = Enumerable.Range(0, blocks.Count).Where(i => blocks[i].Kind != BlockKind.Title).ToList();
        int title = blocks.FindIndex(b => b.Kind == BlockKind.Title);
        if (title >= 0)
        {
            int page = blocks[title].Page;
            chapters.Add((blocks[title].PlainText, rest.Where(i => blocks[i].Page == page).Prepend(title).ToList()));
            rest = rest.Where(i => blocks[i].Page != page).ToList();
        }
        var levels = rest.Where(i => blocks[i].Kind == BlockKind.Heading).Select(i => blocks[i].Level).ToHashSet();
        // One file per chapter; with parts above chapters, parts and chapters both start a file.
        int split = levels.Contains(1) && levels.Contains(2) ? 2 : levels.Count == 0 ? 0 : levels.Min();
        Block? previous = null;
        foreach (var i in rest)
        {
            var b = blocks[i];
            bool startsIndex = b.Kind == BlockKind.Ref && previous?.Kind != BlockKind.Ref;
            if ((b.Kind == BlockKind.Heading && b.Level <= split) || startsIndex || previous is null)
                chapters.Add((b.Kind == BlockKind.Heading ? b.PlainText : "", []));
            chapters[^1].Blocks.Add(i);
            previous = b;
        }
        return chapters;
    }

    static string Render(List<Block> blocks, List<string?> anchors, Dictionary<string, string> noteFiles, HashSet<string> referenced, string file)
    {
        // Note references in the text become links to the note, in this file or another.
        string Text(Block b) => Layout.NoteRef.Replace(Escape(b.Text), m =>
        {
            string id = m.Groups[1].Value;
            string href = noteFiles.GetValueOrDefault(id) == file ? $"#{id}" : $"{noteFiles.GetValueOrDefault(id) ?? ""}#{id}";
            return $"""<a class="noteref" epub:type="noteref" href="{href}" id="ref-{id}">{Layout.NoteNumber(id)}</a>""";
        });
        return string.Join("\n", blocks.Zip(anchors, (b, anchor) =>
        {
            string t = Text(b);
            return b.Kind switch
            {
                BlockKind.Title => $"<h1>{t}</h1>",
                BlockKind.Heading => $"<h{b.Level} id=\"{anchor}\">{t}</h{b.Level}>",
                BlockKind.Center or BlockKind.Ref => $"<p class=\"{b.KindName}\">{t}</p>",
                BlockKind.P => $"<p>{t}</p>",
                _ => referenced.Contains(b.Note)
                    // Shown as a pop-up by readers that support EPUB footnotes.
                    ? $"""<aside class="note" epub:type="footnote" id="{b.Note}"><p dir="auto">{Layout.NoteNumber(b.Note)}. {t}</p></aside>"""
                    // No marker was found in the text: keep the note visible where it was.
                    : $"""<p class="note" dir="auto" id="{b.Note}">{Layout.NoteNumber(b.Note)}. {t}</p>""",
            };
        }));
    }

    internal static IEnumerable<string> NoteIds(string text) => Layout.NoteRef.Matches(text).Select(m => m.Groups[1].Value);

    /// Nested `<ol>` from (level, href, label), levels normalized to start at 1.
    static string Nav(List<(int Level, string Href, string Label)> entries)
    {
        if (entries.Count == 0) return "<ol></ol>";
        int baseLevel = entries.Min(e => e.Level);
        var output = new StringBuilder();
        int depth = 0;
        foreach (var entry in entries)
        {
            int level = Math.Min(entry.Level - baseLevel + 1, depth + 1);  // never skip a level: every <li> needs a link
            if (level > depth) output.Append("<ol><li>");
            else output.Append("</li>").Append(string.Concat(Enumerable.Repeat("</ol></li>", depth - level))).Append("<li>");
            depth = level;
            output.Append($"<a href=\"{entry.Href}\">{Escape(entry.Label)}</a>");
        }
        return output.Append(string.Concat(Enumerable.Repeat("</li></ol>", depth))).ToString();
    }

    static string Xhtml(string title, string body, string language) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <!DOCTYPE html>
        <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" lang="{language}" xml:lang="{language}" dir="rtl">
        <head><meta charset="utf-8"/><title>{Escape(title)}</title><link rel="stylesheet" type="text/css" href="style.css"/></head>
        <body dir="rtl">
        {body}
        </body>
        </html>

        """;

    /// Python's `html.escape`.
    internal static string Escape(string text)
    {
        var output = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            output.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#x27;",
                _ => c.ToString(),
            });
        }
        return output.ToString();
    }
}
