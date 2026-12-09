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

    /// `Reader` is "bina" or "ketab": the model that read the pages (the spelling check and the note
    /// markers use the same one).
    public sealed record OcrFile(string? Reader, double? Dpi, List<OcrPage> Pages)
    {
        [System.Text.Json.Serialization.JsonIgnore] public ReadingModel Model => Reader == "ketab" ? ReadingModel.Ketab : ReadingModel.Bina;
    }

    public static string ReaderName(ReadingModel model) => model == ReadingModel.Ketab ? "ketab" : "bina";

    public static OcrFile ReadOcr(string path) => JsonSerializer.Deserialize<OcrFile>(File.ReadAllBytes(path), Options)!;

    /// One entry per block, as the prototype's `--dump-layout` writes it: 1-based pages.
    public sealed record LayoutEntry(string Kind, int Level, int Page, string Text);

    public static List<LayoutEntry> Layout(IEnumerable<Block> blocks) =>
        blocks.Select(b => new LayoutEntry(b.KindName, b.Level, b.Page + 1, b.Text)).ToList();

    public static void Write<T>(T value, string path) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, Options));
}
