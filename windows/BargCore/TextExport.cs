using System.Text;
using System.Text.RegularExpressions;

namespace BargCore;

/// The formats a converted book can be saved in besides EPUB.
public enum TextFormat { PlainText, Markdown }

/// Writes layout blocks as plain text or Markdown, in the EPUB's order. The prototype has no such
/// writer: the Mac and Windows apps are checked against the same expected files (`export.md`, `export.txt`).
public static class TextExport
{
    /// The format a file's name asks for: plain text, unless it ends in .md or .markdown.
    public static TextFormat FormatFor(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" ? TextFormat.Markdown : TextFormat.PlainText;

    /// Saves the book as text, from the blocks it already has: nothing is read again. UTF-8.
    public static void Write(ConversionResult result, TextFormat format, string path)
    {
        // Written beside the target, then moved over it, so a failed write never leaves half a book.
        // The user chooses the folder, so the name is one that no file there has.
        string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temporary, Encoding.UTF8.GetBytes(Text(result.Blocks, format)));
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }  // the first error says more
            throw;
        }
    }

    internal static string Text(List<Block> blocks, TextFormat format)
    {
        var ordered = EpubWriter.SplitChapters(blocks).SelectMany(c => c.Blocks).Select(i => blocks[i]).ToList();
        var referenced = ordered.Where(b => !IsNote(b)).SelectMany(b => EpubWriter.NoteIds(b.Text)).ToHashSet();
        var output = new StringBuilder();
        Block? previous = null;
        foreach (var b in ordered)
        {
            if (previous is not null) output.Append(Separator(previous, b, format));
            output.Append(format == TextFormat.Markdown ? Markdown(b, referenced.Contains(b.Note)) : Plain(b));
            previous = b;
        }
        return output.Length == 0 ? "" : output.Append('\n').ToString();
    }

    /// Told by its id, not its kind: layout makes every block of a title page centred, its notes too.
    static bool IsNote(Block b) => b.Note.Length > 0;

    /// A blank line between blocks. Plain text has no other way to set things apart, so headings there
    /// get one more, and the lines of an index or table of contents stay together.
    static string Separator(Block previous, Block next, TextFormat format)
    {
        if (format != TextFormat.PlainText) return "\n\n";
        if (previous.Kind == BlockKind.Ref && next.Kind == BlockKind.Ref) return "\n";
        return next.Kind == BlockKind.Heading ? "\n\n\n" : "\n\n";
    }

    // MARK: Plain text

    /// «متن[۱]» in the text, and «[۱] …» for the note, after the last block of its page.
    static string Plain(Block b)
    {
        string text = Layout.NoteRef.Replace(Clean(b.Text), m => $"[{Layout.NoteNumber(m.Groups[1].Value)}]");
        return IsNote(b) ? $"[{Layout.NoteNumber(b.Note)}] {text}" : text;
    }

    // MARK: Markdown

    /// CommonMark with footnotes, as GitHub reads them. Headings have the EPUB's levels.
    static string Markdown(Block b, bool isReferenced)
    {
        string text = MarkdownText(Clean(b.Text));
        // The id has the page («n12-3»), because printed numbers start again on every page. Readers leave
        // out a footnote that nothing links to, so that one is a visible paragraph.
        if (IsNote(b)) return isReferenced ? $"[^{b.Note}]: {text}" : $"{Layout.NoteNumber(b.Note)}. {text}";
        return b.Kind switch
        {
            BlockKind.Title => $"# {text}",
            BlockKind.Heading => $"{new string('#', b.Level)} {text}",
            _ => text,
        };
    }

    static string MarkdownText(string text)
    {
        var output = new StringBuilder();
        int rest = 0;
        foreach (Match m in Layout.NoteRef.Matches(text))
        {
            string before = Piece(rest, m.Index);
            // «![^n1-1]» would be an image.
            output.Append(before.EndsWith('!') ? before[..^1] + @"\!" : before).Append($"[^{m.Groups[1].Value}]");
            rest = m.Index + m.Length;
        }
        return output.Append(Piece(rest, text.Length)).ToString();

        string Piece(int start, int end)
        {
            string escaped = Escape(text[start..end]);
            if (start == 0) return EscapeLineStart(escaped);
            // «[^n1-1](…)» would be a link, and «[^n1-1]:» at the start a footnote.
            return escaped.StartsWith('(') || escaped.StartsWith(':') ? @"\" + escaped : escaped;
        }
    }

    static readonly Regex Special = new(@"[\\`*_\[\]<>&#~$^|]", RegexOptions.CultureInvariant);

    /// Where GitHub's Markdown would start a link by itself, and show the address with our backslashes in it.
    static readonly Regex WebAddress = new(@":(?=//)|(?<=[Ww]{3})\.", RegexOptions.CultureInvariant);

    /// Characters that can be formatting anywhere in a line, and web addresses.
    static string Escape(string text) => WebAddress.Replace(Special.Replace(text, @"\$0"), @"\$0");

    static readonly Regex Bullet = new("^[-+](?=[- ]|$)", RegexOptions.CultureInvariant);
    static readonly Regex Ordered = new("^([0-9]{1,9})([.)])(?= |$)", RegexOptions.CultureInvariant);

    /// Lists and rules, which only start a line. Persian digits don't start a list.
    static string EscapeLineStart(string text) => Ordered.Replace(Bullet.Replace(text, @"\$0"), @"$1\$2");

    /// Without stray markers, which layout removes only from the blocks it looks for note references in.
    static string Clean(string text) => Layout.CollapseWhitespace(text.Replace(Layout.Superscript.ToString(), ""));
}
