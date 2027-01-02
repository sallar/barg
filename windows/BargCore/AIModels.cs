using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BargCore;

/// The AI services and models "Fix with AI" offers, with the prompt they were tested with, their
/// prices and the measured results. All of it is in the Mac app's `ai-models.json`, which both apps read.
/// Where the figures come from is in docs/DEVELOPMENT.md.
public sealed class AIModels
{
    public sealed record Book(int Pages, int CharactersPerPage);

    public required List<AIProvider> Providers { get; init; }
    /// The day the prices were last compared with the providers' own pages.
    public required DateOnly PricesChecked { get; init; }
    public required double ImageMargin { get; init; }
    public required int RequestsAtOnce { get; init; }
    public required int MaximumOutputTokens { get; init; }
    public required Book TypicalBook { get; init; }
    public required string Instructions { get; init; }
    /// Added for services that may not support answers in a set format.
    public required string JsonInstructions { get; init; }
    /// The answer's JSON schema, kept as JSON because it's only ever passed on.
    public required JsonElement Schema { get; init; }

    public static AIModels Shared { get; } = Load();

    static AIModels Load()
    {
        using var stream = typeof(AIModels).Assembly.GetManifestResourceStream("ai-models.json")!;
        return JsonSerializer.Deserialize<AIModels>(stream, BargJson.Options)!;
    }

    [JsonIgnore] public AIModel Suggested => Providers.SelectMany(p => p.Models).First(m => m.Suggested);

    public AIProvider ProviderOf(AIModel model) => Providers.FirstOrDefault(p => p.Models.Contains(model)) ?? AIProvider.Custom;

    // MARK: Estimates

    /// For a typical 300-page book, whichever model reads it.
    public AIEstimate? TypicalEstimate(AIModel model) =>
        Estimate(model, Enumerable.Repeat(TypicalBook.CharactersPerPage, TypicalBook.Pages).ToList(), Enum.GetValues<ReadingModel>());

    /// For this book's own pages, as `reader` read them.
    public AIEstimate? Estimate(AIModel model, IReadOnlyList<OcrPage> pages, ReadingModel reader) =>
        Estimate(model, pages.Select(p => Scalars.Of(AIText.Prompt(p)).Length).Where(n => n > 0).ToList(), [reader]);

    /// The pages with text: the others aren't sent.
    public static int PagesToSend(IReadOnlyList<OcrPage> pages) => pages.Count(p => AIText.Prompt(p).Length > 0);

    AIEstimate? Estimate(AIModel model, List<int> characters, ReadingModel[] readers)
    {
        if (model.Tokens is not { } tokens || characters.Count == 0) return null;
        double pages = characters.Count, total = characters.Sum(c => (long)c);
        var perReader = new List<(double Cost, double Seconds, AIModel.Measurement Measured)>();
        foreach (var reader in readers)
        {
            string name = BargJson.ReaderName(reader);
            if (model.Measured?.GetValueOrDefault(name) is not { } measured || !tokens.OutputPerCharacter.TryGetValue(name, out double output)) continue;
            var usage = new AIUsage((long)(pages * tokens.InputPerPage + total * tokens.InputPerCharacter), (long)(total * output));
            if (model.Cost(usage) is not { } cost) continue;
            perReader.Add((cost, Math.Max(1, pages / RequestsAtOnce) * measured.SecondsPerPage, measured));
        }
        if (perReader.Count == 0) return null;
        return new AIEstimate((perReader.Min(r => r.Cost), perReader.Max(r => r.Cost)),
                              (perReader.Min(r => r.Seconds), perReader.Max(r => r.Seconds)),
                              (perReader.Min(r => r.Measured.MisreadWordsFixed), perReader.Max(r => r.Measured.MisreadWordsFixed)),
                              (perReader.Min(r => r.Measured.ChangesRight), perReader.Max(r => r.Measured.ChangesRight)));
    }
}

/// A company, or the user's own choice of server, that can correct a book's text.
/// `DataPolicy` is what the provider's own documents say it does with the text, `PolicyPages` where they say it.
public sealed record AIProvider(string Id, string Name, Uri? KeyPage, Uri? BillingPage, string? KeyNote, string DataPolicy,
                                List<Uri> PolicyPages, List<AIModel> Models)
{
    /// A server that understands OpenAI's chat completions: an aggregator, a company's own or a local one.
    public static AIProvider Custom { get; } = new("custom", "Other Service", null, null, null,
        "What happens to your text depends on the service you enter. Check its privacy policy.", [], []);
}

/// Prices are US dollars per million tokens, null when Barg doesn't know.
public sealed record AIModel(string Id, string Name, string? Effort = null, bool Suggested = false, double? InputPrice = null, double? OutputPrice = null,
                             AIModel.TokenCounts? Tokens = null, Dictionary<string, AIModel.Measurement>? Measured = null)
{
    /// How many tokens a page takes. Measured, so only tested models have it. Output is by reading
    /// model: a text with more mistakes takes more thinking.
    public sealed record TokenCounts(double InputPerPage, double InputPerCharacter, Dictionary<string, double> OutputPerCharacter);

    public sealed record Measurement(double SecondsPerPage, double MisreadWordsFixed, double ChangesRight);

    /// What's known without a test: the provider's own prices.
    public string? PriceText => InputPrice is { } input && OutputPrice is { } output
        ? string.Create(CultureInfo.InvariantCulture, $"${input:0.00} in, ${output:0.00} out per million tokens") : null;

    public double? Cost(AIUsage usage) => (usage.InputTokens * InputPrice + usage.OutputTokens * OutputPrice) / 1_000_000;
}

/// The tokens a provider says it counted. Thinking counts as output, as it's billed.
public readonly record struct AIUsage(long InputTokens, long OutputTokens)
{
    public static AIUsage operator +(AIUsage a, AIUsage b) => new(a.InputTokens + b.InputTokens, a.OutputTokens + b.OutputTokens);
}

/// What a tested model probably costs (US dollars) and does for a book. Ranges cover the reading models
/// asked about. The time is with pages sent side by side, which wasn't timed.
public sealed record AIEstimate((double Low, double High) Cost, (double Low, double High) Seconds,
                                (double Low, double High) MisreadWordsFixed, (double Low, double High) ChangesRight)
{
    /// "$0.35–0.55", in steps that don't promise more than an estimate can.
    public string CostText
    {
        get
        {
            double low = Rounded(Cost.Low), high = Rounded(Cost.High);
            if (high < 0.01) return "Under $0.01";
            return low == high || low < 0.01 ? $"${Dollars(high)}" : $"${Dollars(low)}–{Dollars(high)}";
        }
    }

    public string TimeText
    {
        get
        {
            int low = Round(Seconds.Low / 60), high = Round(Seconds.High / 60);
            if (high < 1) return "Under 1 min";
            return low == high || low < 1 ? $"{high} min" : $"{low}–{high} min";
        }
    }

    public string MisreadWordsFixedText => Percent(MisreadWordsFixed, 5);
    public string ChangesRightText => Percent(ChangesRight, 1);

    static double Rounded(double dollars)
    {
        double step = dollars < 0.1 ? 0.01 : dollars < 1 ? 0.05 : dollars < 10 ? 0.5 : 1;
        return Math.Round(dollars / step, MidpointRounding.AwayFromZero) * step;
    }

    static int Round(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);

    static string Dollars(double value) => value.ToString(value < 9.99 ? "0.00" : "0", CultureInfo.InvariantCulture);

    static string Percent((double Low, double High) range, int step)
    {
        int low = Round(range.Low * 100 / step) * step, high = Round(range.High * 100 / step) * step;
        return low == high ? $"{high}%" : $"{low}–{high}%";
    }

    /// What a run cost, from the tokens the provider counted.
    public static string ActualCostText(double dollars) =>
        dollars < 0.01 ? "under $0.01" : "$" + dollars.ToString("0.00", CultureInfo.InvariantCulture);
}
