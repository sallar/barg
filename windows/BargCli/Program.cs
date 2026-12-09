using System.Diagnostics;
using System.Globalization;
using BargCore;

// Command-line front end for checking the .NET pipeline against the Python prototype.
const string Usage = """
    usage: barg-cli install-model [--reader ketab] [--accept-license]   download a reading model (Bina: CC BY-NC 4.0, accept it; Ketab: Apache 2.0)
           barg-cli convert book.pdf [-o out.epub] [--reader bina|ketab] [--no-correct] [--fast] [--dump]
           barg-cli ocr page.png [...] [--reader bina|ketab]   OCR JSON per image, as the prototype writes it
           barg-cli layout book.ocr.json -o out.epub   layout and EPUB from the prototype's OCR JSON
           barg-cli clean book.ocr.json book.pdf -o out.json   junk, markers, Latin, spelling on the prototype's OCR JSON (with its reader)
           barg-cli render book.pdf page out.png [dpi] one page as the pipeline renders it (1-based page)
    --fast is for Bina only. Bina is the default reader.
    """;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

static async Task<InstalledModels?> InstalledModels(ReadingModel model)
{
    var (status, models) = await new ModelStore(model).Status();
    if (status != ModelStatus.Ready)
        Console.Error.WriteLine(model == ReadingModel.Ketab ? "Ketab OCR isn’t installed. Run: barg-cli install-model --reader ketab"
                                                            : "The model isn’t installed. Run: barg-cli install-model --accept-license");
    return models;
}

var arguments = args.ToList();
// `--reader bina|ketab`, removed from the arguments.
ReadingModel reader = ReadingModel.Bina;
int readerAt = arguments.IndexOf("--reader");
if (readerAt >= 0)
{
    string? name = arguments.ElementAtOrDefault(readerAt + 1);
    if (name is not ("bina" or "ketab")) return Fail(Usage);
    reader = name == "ketab" ? ReadingModel.Ketab : ReadingModel.Bina;
    arguments.RemoveRange(readerAt, 2);
}
switch (arguments.FirstOrDefault())
{
    case "install-model":
    {
        var card = ModelStore.CardFor(reader);
        string terms = $"{card.Name} by {card.Author} is licensed {card.LicenseName} ({card.LicenseUrl}).";
        if (card.NeedsAcceptance && !arguments.Contains("--accept-license"))
            return Fail($"{terms}\nPass --accept-license to accept it and download {card.DownloadSize / 1_000_000} MB from {card.ModelUrl}.");
        if (!card.NeedsAcceptance) Console.Error.WriteLine($"{terms}\nDownloading {card.DownloadSize / 1_000_000} MB from {card.ModelUrl}.");
        var store = new ModelStore(reader);
        await store.Install(fraction => Console.Error.Write($"\r  downloading {Math.Floor(fraction * 100),3:0}%"));
        Console.WriteLine($"\ninstalled in {store.Root}");
        return 0;
    }

    case "convert":
    {
        string? input = arguments.Skip(1).FirstOrDefault(a => a.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        if (input is null) return Fail(Usage);
        int o = arguments.IndexOf("-o");
        string output = o >= 0 ? arguments[o + 1] : Path.ChangeExtension(input, ".epub");
        var options = new ConversionOptions { CheckSpelling = !arguments.Contains("--no-correct") };
        if (await InstalledModels(reader) is not { } models) return 1;
        using var converter = new Converter(models, fastReader: arguments.Contains("--fast"));
        var clock = Stopwatch.StartNew();
        var result = await converter.Convert(input, output, options, stage =>
        {
            string line = stage switch
            {
                ConversionStage.Recognizing r => $"OCR page {r.Page}/{r.Of}",
                ConversionStage.ReadingLatin l => $"Latin line {l.Line}/{l.Of}",
                ConversionStage.CheckingSpelling s => $"checking spelling, page {s.Page}/{s.Of}",
                _ => "layout and EPUB",
            };
            Console.Error.Write($"\r  {line}\u001B[K");
        });
        double total = clock.Elapsed.TotalSeconds;
        if (arguments.Contains("--dump"))
        {
            string stem = Path.ChangeExtension(output, null);
            BargJson.Write(new BargJson.OcrFile(BargJson.ReaderName(converter.Model), options.Dpi, result.Pages), stem + ".ocr.json");
            BargJson.Write(BargJson.Layout(result.Blocks), stem + ".layout.json");
            BargJson.Write(result.Corrections, stem + ".corrections.json");
        }
        int n = result.Pages.Count;
        var c = result.Cleanup;
        Console.WriteLine($"\n{n} pages -> {output}  ({result.HeadingCount} headings, {result.ParagraphCount} paragraphs, {result.NoteCount} notes, {result.LinkedNoteCount} linked)\n"
                          + $"  cleanup: {c.JunkLines} junk lines, {c.NoteMarkers} note markers, {c.LatinLines} Latin lines, {c.Corrections.Count} words corrected\n"
                          + $"  OCR {result.RecognitionSeconds:0.0} s ({result.RecognitionSeconds / n:0.000} s/page), cleanup {result.CleanupSeconds:0.0} s, total {total:0.0} s");
        return 0;
    }

    case "ocr":
    {
        if (await InstalledModels(reader) is not { } models) return 1;
        using var converter = new Converter(models, fastReader: arguments.Remove("--fast"));
        foreach (var path in arguments.Skip(1))
        {
            var clock = Stopwatch.StartNew();
            var page = converter.Recognize(PageImage.Load(path));
            string json = Path.ChangeExtension(path, ".dotnet.json");
            BargJson.Write(page, json);
            Console.WriteLine($"{path}: {page.Lines.Count} lines, {clock.Elapsed.TotalSeconds:0.00} s -> {json}");
        }
        return 0;
    }

    case "clean":
    {
        if (arguments.Count != 5 || arguments[3] != "-o") return Fail(Usage);
        var file = BargJson.ReadOcr(arguments[1]);
        if (await InstalledModels(file.Model) is not { } models) return 1;
        using var converter = new Converter(models);
        using var pdf = new PdfSource(arguments[2]);
        var clock = Stopwatch.StartNew();
        converter.ReadMarkers(file.Pages, pdf, 200);
        var cleanup = await converter.Clean(file.Pages, pdf, 200, checkSpelling: true);
        BargJson.Write(file, arguments[4]);
        Console.WriteLine($"{cleanup.JunkLines} junk lines, {cleanup.NoteMarkers} note markers, {cleanup.LatinLines} Latin lines, "
                          + $"{cleanup.Corrections.Count} corrections, {clock.Elapsed.TotalSeconds:0.0} s");
        return 0;
    }

    case "layout":
    {
        if (arguments.Count != 4 || arguments[2] != "-o") return Fail(Usage);
        var pages = BargJson.ReadOcr(arguments[1]).Pages;
        string output = arguments[3];
        var (blocks, _) = Converter.WriteBook(pages, output, Path.GetFileNameWithoutExtension(output));
        BargJson.Write(BargJson.Layout(blocks), Path.ChangeExtension(output, ".layout.json"));
        Console.WriteLine($"{blocks.Count} blocks -> {output}");
        return 0;
    }

    case "render":
    {
        if (arguments.Count is < 4 or > 5) return Fail(Usage);
        using var pdf = new PdfSource(arguments[1]);
        double dpi = arguments.Count == 5 ? double.Parse(arguments[4], CultureInfo.InvariantCulture) : 200;
        var image = pdf.Render(int.Parse(arguments[2], CultureInfo.InvariantCulture) - 1, dpi);
        File.WriteAllBytes(arguments[3], image.EncodePng());
        Console.WriteLine($"{image.Width}×{image.Height} -> {arguments[3]}");
        return 0;
    }

    default:
        return Fail(Usage);
}
