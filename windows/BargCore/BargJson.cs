using System.Text.Encodings.Web;
using System.Text.Json;

namespace BargCore;

/// The prototype's JSON shapes: OCR (`{"dpi", "pages": [...]}`), layout and corrections.
public static class BargJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,  // Persian text stays readable
    };

    public sealed record OcrFile(double? Dpi, List<OcrPage> Pages);

    public static OcrFile ReadOcr(string path) => JsonSerializer.Deserialize<OcrFile>(File.ReadAllBytes(path), Options)!;

    /// One entry per block, as the prototype's `--dump-layout` writes it: 1-based pages.
    public sealed record LayoutEntry(string Kind, int Level, int Page, string Text);

    public static List<LayoutEntry> Layout(IEnumerable<Block> blocks) =>
        blocks.Select(b => new LayoutEntry(b.KindName, b.Level, b.Page + 1, b.Text)).ToList();

    public static void Write<T>(T value, string path) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, Options));
}
