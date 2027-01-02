using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using BargCore;

namespace BargCore.Tests;

/// Answers from the services are recorded or made up; nothing here uses a network or a key.
/// The Mac app's tests read the same `ai.json`, so both apps treat an answer alike.
[TestClass]
public sealed class AIFixTests
{
    static JsonElement Fixture() => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ai.json")));

    sealed record Canned(int Status, string Body, string? RetryAfter = null);

    sealed class Transport(Func<HttpRequestMessage, string, CancellationToken, Task<Canned>> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            var (status, body, retryAfter) = await answer(request, await request.Content!.ReadAsStringAsync(cancellation), cancellation);
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
            if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            return response;
        }
    }

    static HttpMessageInvoker Http(Func<string, Canned> answer) => new(new Transport((_, body, _) => Task.FromResult(answer(body))));
    static readonly HttpMessageInvoker NotSent = Http(_ => throw new AssertFailedException("sent"));

    static AIService Service(string provider, HttpMessageInvoker http) => provider == "custom"
        ? new AIService("my-model", new Uri("http://localhost:1/v1"), "made-up-key", http)
        : new AIService(AIModels.Shared.Providers.First(p => p.Id == provider).Models[0], "made-up-key", http);

    // MARK: Reading answers

    static string Describe(AIError error)
    {
        string name = error.Problem.ToString();
        name = char.ToLowerInvariant(name[0]) + name[1..];
        return error.Problem == AIProblem.Rejected ? $"{name} {error.Detail}" : name;
    }

    [TestMethod(DisplayName = "Each service's answers and errors are understood, and the same as on the Mac")]
    public async Task Answers()
    {
        var cases = Fixture().GetProperty("answers").EnumerateArray().ToList();
        Assert.IsGreaterThan(40, cases.Count);
        foreach (var entry in cases)
        {
            string provider = entry.GetProperty("provider").GetString()!, name = $"{provider}: {entry.GetProperty("name")}";
            string expected = entry.GetProperty("outcome").GetString()!;
            var body = entry.GetProperty("body");
            string? retryAfter = entry.TryGetProperty("retryAfter", out var after) ? after.GetString() : null;
            var canned = new Canned(entry.GetProperty("status").GetInt32(), body.ValueKind == JsonValueKind.String ? body.GetString()! : body.GetRawText(), retryAfter);
            switch (await Service(provider, Http(_ => canned)).Ask("1: x"))
            {
                case AIService.Outcome.Answered answered:
                    Assert.IsTrue(expected == "answered", name);
                    CollectionAssert.AreEqual(Enumerable.Repeat(new AIProposal(2, "کناب", "کتاب"), entry.GetProperty("changes").GetInt32()).ToList(), answered.Proposals, name);
                    Assert.AreEqual(new AIUsage(700, 1200), answered.Usage, name);
                    break;
                case AIService.Outcome.Failed failed:
                    Assert.AreEqual(expected, Describe(failed.Error), name);
                    // A page that was cut off is paid for too.
                    if (failed.Error.Problem == AIProblem.AnswerTooLong) Assert.AreEqual(new AIUsage(700, 1200), failed.Usage, name);
                    break;
                case AIService.Outcome.Busy busy:
                    Assert.AreEqual(expected, $"busy {Describe(busy.Error)}", name);
                    Assert.AreEqual(retryAfter is null ? null : double.Parse(retryAfter), busy.After, name);
                    break;
            }
        }
    }

    [TestMethod(DisplayName = "Only the text and the tested settings are sent, to the provider's own address")]
    public async Task Requests()
    {
        var hosts = new Dictionary<string, string> { ["openai"] = "api.openai.com", ["anthropic"] = "api.anthropic.com", ["gemini"] = "generativelanguage.googleapis.com" };
        foreach (var provider in AIModels.Shared.Providers)
        {
            using var request = Service(provider.Id, NotSent).Request("1: سلام");
            Assert.AreEqual("https", request.RequestUri!.Scheme);
            Assert.AreEqual(hosts[provider.Id], request.RequestUri.Host);
            string text = await request.Content!.ReadAsStringAsync();
            var body = JsonSerializer.Deserialize<JsonElement>(text);
            Assert.AreEqual(provider.Models[0].Id, body.GetProperty("model").GetString());
            Assert.Contains("1: سلام", text);
            Assert.Contains("\"additionalProperties\":false", text);
            Assert.DoesNotContain("made-up-key", text);
            Assert.DoesNotContain("made-up-key", request.RequestUri.AbsoluteUri);
            Assert.IsTrue(request.Headers.Any(h => h.Value.Any(v => v.Contains("made-up-key"))));
            if (provider.Id != "anthropic") Assert.IsFalse(body.GetProperty("store").GetBoolean());
        }
    }

    [TestMethod(DisplayName = "A server that doesn't know answers in a set format is asked again without one")]
    public async Task FormatFallback()
    {
        int asked = 0;
        var service = Service("custom", Http(body =>
        {
            asked++;
            return body.Contains("response_format") ? new(400, "{}") : new(200, """{"choices":[{"message":{"content":"{\"changes\":[]}"},"finish_reason":"stop"}]}""");
        }));
        Assert.IsInstanceOfType<AIService.Outcome.Answered>(await service.Ask("1: x"));
        Assert.AreEqual(2, asked);
    }

    [TestMethod(DisplayName = "Addresses are tidied, and only a nearby server can do without https")]
    public async Task Addresses()
    {
        foreach (var pair in Fixture().GetProperty("addresses").EnumerateArray())
            Assert.AreEqual(pair[1].GetString()?.TrimEnd('/'), AIService.CustomAddress(pair[0].GetString()!)?.AbsoluteUri.TrimEnd('/'), pair.ToString());
        foreach (var host in Fixture().GetProperty("nearby").EnumerateObject())
            Assert.AreEqual(host.Value.GetBoolean(), AIService.IsNearby(host.Name), host.Name);
        Assert.AreEqual(AIProblem.InsecureAddress, (await new AIService("m", new Uri("http://example.com/v1"), "k", NotSent).Test())?.Problem);
    }

    [TestMethod(DisplayName = "A dropped connection and a slow answer are told apart, and stopping is neither")]
    public async Task Connection()
    {
        AIService Failing(Exception e) => Service("openai", new(new Transport((_, _, _) => throw e)));
        Assert.Contains((await Failing(new HttpRequestException("no such host")).Test())!.Problem, new[] { AIProblem.Unreachable, AIProblem.Offline });
        Assert.AreEqual(AIProblem.TimedOut, (await Failing(new TaskCanceledException()).Test())?.Problem);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Failing(new OperationCanceledException()).Test(new CancellationToken(true)));
    }

    // MARK: Changes

    [TestMethod(DisplayName = "A change is placed only where its words are, once and whole")]
    public void Places()
    {
        foreach (var entry in Fixture().GetProperty("places").EnumerateArray())
        {
            string line = entry.GetProperty("line").GetString()!;
            var place = AIText.Place(new AIProposal(1, entry.GetProperty("old").GetString()!, entry.GetProperty("new").GetString()!), line);
            string? result = place is var (start, end, replacement) ? Scalars.String(AIText.Replacing(start, end, Scalars.Of(line), replacement)) : null;
            Assert.AreEqual(entry.GetProperty("result").GetString(), result, entry.GetProperty("name").GetString());
        }
    }

    /// Scores a line by what the test says about it; everything else is equally likely.
    sealed class Reader(Dictionary<string, double>? scores = null, int delay = 0) : ISpellingReader
    {
        public LineReader.Frames Read(PageImage page, Box box) { Thread.Sleep(delay); return new(0, 0, []); }
        public double Score(LineReader.Frames frames, int[] text) => scores?.GetValueOrDefault(Scalars.String(text)) ?? 0;
    }

    static readonly PageImage Blank = new(1, 1, [255, 255, 255]);

    static OcrPage Page(params string[] lines) => new()
    {
        Width = 1000,
        Height = 1400,
        Lines = lines.Select((text, i) => new OcrLine { Box = new Box(100, i * 50, 900, i * 50 + 40), Text = text, Confidence = 1 }).ToList(),
    };

    static List<AIChange> Check(List<AIProposal> proposals, OcrPage page, Dictionary<string, double>? scores = null) =>
        AIChange.Checked(proposals, page, 0, () => Blank, new Reader(scores), AIModels.Shared.ImageMargin);

    static void Same<T>(IEnumerable<T> expected, IEnumerable<T> actual) => CollectionAssert.AreEqual(expected.ToList(), actual.ToList());

    [TestMethod(DisplayName = "The page image decides what goes into the book and what is only suggested")]
    public void Gate()
    {
        var proposals = new[] { 1, 2, 3, 4, 9, 0 }.Select(line => new AIProposal(line, "کناب", "کتاب")).ToList();
        var changes = Check(proposals, Page("یک کناب", "دو کناب", "سه کناب", "چهار کناب"),
                            new() { ["یک کتاب"] = 5, ["دو کتاب"] = -8, ["سه کتاب"] = -8.1, ["چهار کتاب"] = double.NegativeInfinity });
        Same([true, true, false, false], changes.Select(c => c.IsSupported));
        Same([5, -8, -8.1, null], changes.Select(c => c.ImageDelta));
    }

    [TestMethod(DisplayName = "A line the reader can't score is never changed on its own")]
    public void UnscorableLine() =>
        Same([false], Check([new(1, "کناب", "کتاب")], Page("یک کناب"), new() { ["یک کناب"] = double.NegativeInfinity }).Select(c => c.IsSupported));

    [TestMethod(DisplayName = "Note marks aren't sent or scored, and stay in the text")]
    public void NoteMarks()
    {
        var page = Page("یک کناب\uE000 خوب");
        Assert.AreEqual("1: یک کناب خوب", AIText.Prompt(page));
        var review = new AIReview([page]).Adding(Check([new(1, "کناب", "کتاب")], page, new() { ["یک کناب\uE000 خوب"] = double.NegativeInfinity, ["یک کتاب خوب"] = 1 }));
        Assert.AreEqual("یک کتاب\uE000 خوب", review.Pages[0].Lines[0].Text);
    }

    [TestMethod(DisplayName = "Changes are undone and accepted one by one, and the text follows")]
    public void Review()
    {
        var page = Page("یک کناب و دو مرذ");
        var review = new AIReview([page]).Adding(Check([new(1, "مرذ", "مرد"), new(1, "کناب", "کتاب خوب"), new(1, "دو مرذ", "دو مردم")], page, new() { ["یک کناب و دو مردم"] = -20 }));
        string Text() => review.Pages[0].Lines[0].Text;
        Assert.AreEqual(("یک کتاب خوب و دو مرد", 2), (Text(), review.Applied));
        review = review.SetApplied(false, 1);
        Assert.AreEqual("یک کناب و دو مرد", Text());
        review = review.SetApplied(true, 2);  // takes the place of the other answer for the same word
        Assert.AreEqual("یک کناب و دو مردم", Text());
        Same([false, false, true], review.Changes.Select(c => c.IsApplied));
        review = review.UndoAll();
        Assert.AreEqual((page.Lines[0].Text, 0), (Text(), review.Applied));
        review = review.ApplySupported();
        Same([true, true, false], review.Changes.Select(c => c.IsApplied));
        Assert.AreEqual(("یک ", " و دو مرد"), review.Context(review.Changes[1]));
    }

    // MARK: Runs

    const string Fix = """{"line":1,"old":"کناب","new":"کتاب"}""";

    static Canned Answer(string changes = "") => new(200, JsonSerializer.Serialize(new
    {
        status = "completed",
        output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = $$"""{"changes":[{{changes}}]}""" } } } },
        usage = new { input_tokens = 100, output_tokens = 10 },
    }));

    /// The number a test page starts with, from a request.
    static int PageNumber(string body) => int.Parse(JsonSerializer.Deserialize<JsonElement>(body).GetProperty("input").GetString()!.Split(' ')[1]);

    static AIReview Book(int count) => new(Enumerable.Range(0, count).Select(i => Page($"{i} کناب")).ToList());

    static Task<AIRun> Run(AIReview review, Func<string, CancellationToken, Task<Canned>> answer, IReadOnlyList<int>? only = null,
                           Action<AIProgress>? progress = null, ReviewFile? file = null, Reader? reader = null, CancellationToken cancellation = default) =>
        new AIFixer(Service("openai", new(new Transport((_, body, token) => answer(body, token)))), pause: (_, _) => Task.CompletedTask)
            .Run(review, only, 2, _ => Blank, reader ?? new Reader(), file, progress ?? (_ => { }), cancellation);

    static Task<AIRun> Run(AIReview review, Func<string, Canned> answer, IReadOnlyList<int>? only = null, ReviewFile? file = null) =>
        Run(review, (body, _) => Task.FromResult(answer(body)), only, file: file);

    [TestMethod(DisplayName = "Every page is asked about, in any order, and the changes end up in page order")]
    public async Task WholeBook()
    {
        var review = new AIReview([.. Book(30).Original, Page(), Page(" ")]);  // nothing to read on the last two
        AIProgress? last = null;
        var run = await Run(review, async (_, token) => { await Task.Delay(Random.Shared.Next(6), token); return Answer(Fix); }, progress: p => last = p);
        Same(Enumerable.Range(0, 30), run.Review.Changes.Select(c => c.Page));
        Same(Enumerable.Range(0, 30), run.Review.Changes.Select(c => c.Id));
        Assert.AreEqual(30, run.Review.Applied);
        Assert.IsTrue(run.Unchecked.Count == 0 && run.Problem is null && !run.WasCancelled);
        Assert.AreEqual(new AIUsage(3000, 300), run.Usage);
        Assert.AreEqual(new AIProgress(30, 30, 30, 0, run.Usage), last);
    }

    [TestMethod(DisplayName = "A page that fails leaves the others fixed, and can be tried again alone")]
    public async Task FailedPage()
    {
        var run = await Run(Book(6), body => PageNumber(body) == 3 ? new(200, "{}") : Answer(Fix));
        Same([3], run.Unchecked);
        Assert.AreEqual((AIProblem.UnreadableAnswer, 5), (run.Problem!.Problem, run.Review.Applied));
        var asked = new ConcurrentBag<int>();
        var again = await Run(run.Review, body => { asked.Add(PageNumber(body)); return Answer(Fix); }, run.Unchecked);
        Same([3], asked);
        Assert.IsTrue(again.Unchecked.Count == 0 && again.Problem is null && again.Review.Applied == 6);
    }

    [TestMethod(DisplayName = "However slow the image check is, no more pages are unfinished than are asked about at once")]
    public async Task SlowCheck()
    {
        int asked = 0, done = 0, unfinished = 0;  // all on the run's own task: this service answers at once
        var run = await Run(Book(40), (_, _) =>
        {
            unfinished = Math.Max(unfinished, ++asked - done);
            return Task.FromResult(Answer(Fix));
        }, progress: p => done = p.PagesDone, reader: new Reader(delay: 5));
        Assert.AreEqual(40, run.Review.Applied);
        Assert.IsLessThanOrEqualTo(AIModels.Shared.RequestsAtOnce, unfinished);
    }

    [TestMethod(DisplayName = "A wrong key stops the run at once")]
    public async Task WrongKey()
    {
        int asked = 0;
        var run = await Run(Book(50), _ => { Interlocked.Increment(ref asked); return new(401, "{}"); });
        Assert.AreEqual((AIProblem.WrongKey, 50), (run.Problem!.Problem, run.Unchecked.Count));
        Assert.IsLessThanOrEqualTo(AIModels.Shared.RequestsAtOnce, asked);
    }

    [TestMethod(DisplayName = "Credit that runs out halfway keeps the pages that were paid for")]
    public async Task CreditRunsOut()
    {
        var run = await Run(Book(40), body => PageNumber(body) < 20 ? Answer(Fix) : new(402, "{}"));
        Assert.AreEqual(AIProblem.NoCredit, run.Problem?.Problem);
        Assert.IsGreaterThan(0, run.Review.Applied);
        Assert.AreEqual(40, run.Review.Applied + run.Unchecked.Count);
    }

    [TestMethod(DisplayName = "A rate limit slows the run down and loses nothing")]
    public async Task RateLimit()
    {
        var refused = new ConcurrentDictionary<int, bool>();
        var run = await Run(Book(30), body => refused.TryAdd(PageNumber(body), true) ? new(429, "{}", "1") : Answer(Fix));
        Assert.IsNull(run.Problem);
        Assert.AreEqual(30, run.Review.Applied);
    }

    [TestMethod(DisplayName = "A service that stays down stops the run instead of trying every page")]
    public async Task ServiceDown()
    {
        var asked = new ConcurrentDictionary<int, bool>();
        var run = await Run(Book(100), body => { asked[PageNumber(body)] = true; return new(500, "{}"); });
        Assert.AreEqual((AIProblem.ServerProblem, 100), (run.Problem!.Problem, run.Unchecked.Count));
        Assert.IsLessThan(20, asked.Count);
    }

    [TestMethod(DisplayName = "Stopping keeps the finished pages")]
    public async Task Cancelling()
    {
        using var stop = new CancellationTokenSource();
        var run = await Run(Book(40), async (_, token) => { await Task.Delay(5, token); return Answer(Fix); },
                            progress: p => { if (p.PagesDone == 5) stop.Cancel(); }, cancellation: stop.Token);
        Assert.IsTrue(run.WasCancelled && run.Problem is null);
        Assert.IsGreaterThanOrEqualTo(5, run.Review.Applied);
        Assert.IsGreaterThan(0, run.Unchecked.Count);
        Assert.AreEqual(40, run.Review.Applied + run.Unchecked.Count);
    }

    // MARK: Saved reviews

    static string SavedFixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "review.jsonl");

    /// Runs a test in a folder of its own, with a PDF in it.
    static async Task InFolder(Func<string, string, Task> test)
    {
        string folder = Directory.CreateTempSubdirectory().FullName, pdf = Path.Combine(folder, "کتاب.pdf");
        try
        {
            File.WriteAllBytes(pdf, EmptyPdf());
            await test(folder, pdf);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    static ReviewFile Start(ReviewStore store, AIReview book, string folder, string pdf) =>
        store.Start(new ConversionResult(Path.Combine(folder, "book.epub"), "کتاب", book.Original, [], new Cleanup(), 1, 2), pdf, ReadingModel.Bina, TimeSpan.FromSeconds(3));

    [TestMethod(DisplayName = "A saved review is read the same as on the Mac, without the line a crash cut off")]
    public void SavedReviewFixture()
    {
        var saved = SavedReview.Read(SavedFixture)!;
        Same([0, 1, 1, 2], saved.Review.Changes.Select(c => c.Page));
        Same(["کتاب", "مرد", "کتاب", "کتاب"], saved.Review.Changes.Select(c => c.New));
        Same([true, false, true, true], saved.Review.Changes.Select(c => c.IsSupported));
        Same([-8, null, 2, 0.5], saved.Review.Changes.Select(c => c.ImageDelta));
        Same([false, true, false, true], saved.Review.Changes.Select(c => c.IsApplied));
        Same(["یک کناب خوب", "دو کناب و یک مرد", "سه کتاب", "چهار کناب", null, "شش کناب"], saved.Review.Pages.Select(p => p.Lines.FirstOrDefault()?.Text));
        Same([5], saved.Unchecked);
        Assert.AreEqual(("Second Model", false, ReadingModel.Ketab), (saved.Model, saved.IsInBook, saved.Reader));
        Assert.AreEqual(0.04, saved.Cost!.Value, 1e-9);
        Assert.AreEqual(("/books/b.pdf", "/books/b.epub"), (saved.Pdf, saved.Epub));
        Assert.AreEqual(("کتاب آزمایشی", 61.5, 1), (saved.Book.Title, saved.Book.Seconds, saved.Corrections.Count));
        var summary = saved.Summarized();
        Assert.AreEqual((3, 1, 1, 5), (summary.Fixes, summary.Suggestions, summary.Unchecked, summary.PageCount));
    }

    [TestMethod(DisplayName = "A review that was closed goes on with the same changes, decisions and cost, and no page is paid for twice")]
    public Task Continuing() => InFolder(async (folder, pdf) =>
    {
        var store = new ReviewStore(Path.Combine(folder, "Reviews"));
        var file = Start(store, Book(20), folder, pdf);
        Assert.IsEmpty(store.List());  // nothing is kept before a page is checked

        var first = await Run(Book(20), async (body, token) =>
        {
            await Task.Delay(Random.Shared.Next(6), token);
            return PageNumber(body) % 5 == 4 ? new(200, "{}") : Answer(Fix);
        }, file: file);
        Same([4, 9, 14, 19], first.Unchecked);
        var review = first.Review.SetApplied(false, 3);
        file.Decide(review);

        var summary = store.List().Single();
        Assert.AreEqual((4, 16), (summary.Unchecked, summary.Fixes));
        var open = ReviewStore.Open(summary.Path);
        double? Cost(AIRun run) => Service("openai", NotSent).Model.Cost(run.Usage);
        Same(review.Changes, open.Saved.Review.Changes);
        Same(first.Unchecked, open.Saved.Unchecked);
        Assert.IsFalse(open.IsInBook);
        Assert.IsNotNull(open.Saved.Cost);
        Assert.AreEqual(Cost(first), open.Saved.Cost);
        Same(review.Pages.Select(p => p.Lines[0].Text), open.Result.Pages.Select(p => p.Lines[0].Text));
        Assert.AreEqual("کتاب", open.Result.Title);

        var asked = new ConcurrentBag<int>();
        var second = await Run(open.Saved.Review, body => { asked.Add(PageNumber(body)); return Answer(Fix); }, open.Saved.Unchecked, open.File);
        Same([4, 9, 14, 19], asked.Order());
        File.WriteAllText(open.Result.Output, "");
        open.File.SavedBook();
        open = ReviewStore.Open(summary.Path);
        Same(second.Review.Changes, open.Saved.Review.Changes);
        Assert.IsTrue(open.Saved.Unchecked.Count == 0 && open.IsInBook && !open.Saved.Review.Changes[3].IsApplied);
        Assert.AreEqual(19, open.Saved.Review.Applied);
        Assert.AreEqual((Cost(first) + Cost(second))!.Value, open.Saved.Cost!.Value, 1e-12);
        Assert.DoesNotContain("made-up-key", File.ReadAllText(summary.Path));
        ReviewStore.Remove(summary.Path);
        Assert.IsEmpty(store.List());
    });

    [TestMethod(DisplayName = "A new run replaces the saved one only once it has checked a page")]
    public Task RunAgainSaved() => InFolder(async (folder, pdf) =>
    {
        var book = Book(3);
        var file = Start(new ReviewStore(folder), book, folder, pdf);
        var review = (await Run(book, _ => Answer(Fix), file: file)).Review;
        await Run(book, _ => new(401, "{}"), file: file);
        review = review.UndoAll();
        file.Decide(review);
        Same(review.Changes, SavedReview.Read(file.Path)!.Review.Changes);
        await Run(book, _ => Answer(), file: file);
        Assert.IsEmpty(SavedReview.Read(file.Path)!.Review.Changes);
    });

    [TestMethod(DisplayName = "A review is found by its PDF's content, and says so when the PDF is gone or another")]
    public Task FindingReviews() => InFolder(async (folder, pdf) =>
    {
        var store = new ReviewStore(Path.Combine(folder, "Reviews"));
        await Run(Book(1), _ => Answer(), file: Start(store, Book(1), folder, pdf));
        var list = store.List();
        string moved = Path.Combine(folder, "moved.pdf"), other = Path.Combine(folder, "other.pdf");
        File.Move(pdf, moved);
        File.WriteAllText(other, "another");
        Assert.AreEqual(list[0], ReviewStore.Find(moved, list));
        Assert.IsNull(ReviewStore.Find(other, list));
        Assert.ThrowsExactly<ReviewException>(() => ReviewStore.Open(list[0].Path));
        Assert.ThrowsExactly<PdfException>(() => ReviewStore.Open(list[0].Path, other));
        var open = ReviewStore.Open(list[0].Path, moved);
        Assert.AreEqual((moved, "moved.epub", false), (open.Pdf, Path.GetFileName(open.Result.Output), open.IsInBook));
        Assert.AreEqual(moved, SavedReview.Read(list[0].Path)?.Pdf);
    });

    [TestMethod(DisplayName = "Files that aren't a whole review are left alone")]
    public Task UnreadableReviews() => InFolder((folder, _) =>
    {
        string good = File.ReadAllText(SavedFixture), reviews = Directory.CreateDirectory(Path.Combine(folder, "Reviews")).FullName;
        string[] files = ["", good.Replace("\"version\":1", "\"version\":2"), string.Join('\n', good.Split('\n').Take(3)), good[..400], good.Replace("\"reader\":\"ketab\"", "\"reader\":\"x\"")];
        for (int i = 0; i < files.Length; i++) File.WriteAllText(Path.Combine(reviews, $"{i}.jsonl"), files[i]);
        Assert.IsEmpty(new ReviewStore(reviews).List());
        Assert.HasCount(files.Length, Directory.GetFiles(reviews));
        return Task.CompletedTask;
    });

    [TestMethod(DisplayName = "What can't be saved is told once and saved later")]
    public Task FailedSaving() => InFolder(async (folder, pdf) =>
    {
        string blocked = Path.Combine(folder, "Reviews");
        File.WriteAllText(blocked, "");  // a file where the folder should be
        var file = Start(new ReviewStore(blocked), Book(2), folder, pdf);
        var review = (await Run(Book(2), _ => Answer(Fix), file: file)).Review;
        Assert.IsNotNull(file.TakeFailure());
        Assert.IsNull(file.TakeFailure());
        File.Delete(blocked);
        file.Decide(review);
        Same(review.Changes, SavedReview.Read(file.Path)!.Review.Changes);
        Assert.IsNull(file.TakeFailure());
    });

    [TestMethod(DisplayName = "The window's conversion goes on with a saved review, brings the EPUB up to date and keeps decisions")]
    public Task ResumingConversion() => InFolder(async (folder, pdf) =>
    {
        var store = new ReviewStore(Path.Combine(folder, "Reviews"));
        await Run(Book(1), _ => Answer(Fix), file: Start(store, Book(1), folder, pdf));
        using (var conversion = new Conversion(store, _ => null))
        {
            var review = await conversion.FindReview(pdf);
            await conversion.Resume(review!, pdf);
            Assert.IsNotNull(await conversion.SavedResult());
            Assert.IsTrue(conversion.IsReviewingFixes && conversion.Fixes is { Service: null, Review.Applied: 1 } && conversion.FixFailure is null);
            Assert.IsTrue(File.Exists(Path.Combine(folder, "کتاب.epub")) && ReviewStore.Open(review!.Path).IsInBook);
            Assert.IsNull(conversion.FixableBook(onlyUnchecked: false), "the reading model isn't on this PC");
            conversion.SetApplied(false, 0);
            await conversion.SavedResult();
        }
        using var later = new Conversion(store, _ => null);
        await later.Resume((await later.FindReview(pdf))!);
        Assert.AreEqual(0, later.Fixes?.Review.Applied);
        later.Remove(later.Reviews[0]);
        Assert.IsTrue(later.Reviews.Count == 0 && Directory.GetFiles(Path.Combine(folder, "Reviews")).Length == 0);
    });

    // MARK: Setup

    sealed class Keys : IKeyStore
    {
        public readonly Dictionary<string, string> Saved = [];
        public bool HasKey(string provider) => Saved.ContainsKey(provider);
        public string? Key(string provider) => Saved.GetValueOrDefault(provider);
        public void Save(string key, string provider) => Saved[provider] = key;
        public void Remove(string provider) => Saved.Remove(provider);
    }

    [TestMethod(DisplayName = "A key is kept once the service accepts it, apart from the settings")]
    public async Task SavingKeys()
    {
        var (settings, keys, status) = (new AISettings(), new Keys(), 401);
        var setup = new AISetup(settings, () => { }, keys, Http(_ => status == 200 ? Answer() : new(status, "{}")));
        Assert.IsNull(setup.Service, "nothing is set up at first");
        var draft = setup.Draft with { Key = " made-up-key " };
        Assert.AreEqual(AIModels.Shared.Suggested, draft.Model);
        Assert.AreEqual(AIProblem.WrongKey, (await setup.Test(draft))?.Problem);
        Assert.IsEmpty(keys.Saved);
        status = 402;  // a real key without credit
        Assert.AreEqual(AIProblem.NoCredit, (await setup.Test(draft))?.Problem);
        Assert.AreEqual("made-up-key", keys.Saved["openai"]);
        status = 200;
        Assert.IsNull(await setup.Test(setup.Draft), "the saved key is used when none is typed");
        setup.Choose(draft);
        Assert.AreEqual("gpt-6-luna", setup.Service?.Model.Id);
        Assert.DoesNotContain("made-up-key", JsonSerializer.Serialize(settings));
        setup.RemoveKey(AIModels.Shared.Providers[0]);
        Assert.IsNull(setup.Service);
    }

    [TestMethod(DisplayName = "A key for one server of your own is never sent to another")]
    public async Task CustomServers()
    {
        var keys = new Keys();
        string? sent = null;
        var http = new HttpMessageInvoker(new Transport((request, _, _) =>
        {
            sent = request.Headers.Authorization?.ToString();
            return Task.FromResult(new Canned(200, """{"choices":[{"message":{"content":"{\"changes\":[]}"},"finish_reason":"stop"}]}"""));
        }));
        var setup = new AISetup(new AISettings(), () => { }, keys, http);
        var draft = new AIDraft(null, "first-key", "https://one.example/v1", "m");
        Assert.IsNull(await setup.Test(draft));
        Assert.AreEqual("Bearer first-key", sent);
        Assert.IsTrue(setup.HasKey(draft with { Key = "", CustomAddress = "https://one.example/other" }));
        var other = draft with { Key = "", CustomAddress = "https://two.example/v1" };
        Assert.IsFalse(setup.HasKey(other));
        Assert.IsNull(await setup.Test(other));
        Assert.IsNull(sent);
        Assert.IsEmpty(keys.Saved);
    }

    // MARK: The book

    /// The smallest PDF with one empty page.
    static byte[] EmptyPdf()
    {
        string[] objects = ["<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[3 0 R]/Count 1>>", "<</Type/Page/Parent 2 0 R/MediaBox[0 0 400 600]>>"];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Length; i++) { offsets.Add(pdf.Length); pdf.Append($"{i + 1} 0 obj{objects[i]}endobj\n"); }
        int table = pdf.Length;
        pdf.Append("xref\n0 4\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        return Encoding.ASCII.GetBytes(pdf.Append($"trailer<</Size 4/Root 1 0 R>>\nstartxref\n{table}\n%%EOF").ToString());
    }

    [TestMethod(DisplayName = "The saved book, text and Markdown have the reviewed text")]
    public void SavedBook()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string pdf = Path.Combine(folder, "کتاب.pdf"), output = Path.Combine(folder, "book.epub");
            File.WriteAllBytes(pdf, EmptyPdf());
            var pages = BargJson.ReadOcr(Path.Combine(AppContext.BaseDirectory, "Fixtures", "notes.ocr.json")).Pages;
            int line = pages[0].Lines.FindIndex(l => l.Text.Split(' ').Length > 5);
            string word = pages[0].Lines[line].Text.Split(' ')[2];
            var change = new AIChange(0, line, 0, 0, "", "", 1, true);
            var place = AIText.Place(new AIProposal(line + 1, word, "شگفتانه"), pages[0].Lines[line].Text)!.Value;
            var review = new AIReview(pages).Adding([change with { Start = place.Start, End = place.End, Old = word, New = place.New }]);

            var original = new ConversionResult(output, "", pages, [], new Cleanup(), 1, 2);
            foreach (bool isApplied in new[] { true, false })
            {
                var saved = original.ReplacingText(review.SetApplied(isApplied, 0).Pages, pdf);
                foreach (var (format, name) in new[] { (TextFormat.PlainText, "book.txt"), (TextFormat.Markdown, "book.md") })
                {
                    TextExport.Write(saved, format, Path.Combine(folder, name));
                    Assert.AreEqual(isApplied, File.ReadAllText(Path.Combine(folder, name)).Contains("شگفتانه"), name);
                }
                using var epub = ZipFile.OpenRead(output);
                bool found = epub.Entries.Where(e => e.Name.EndsWith(".xhtml")).Any(e => { using var r = new StreamReader(e.Open()); return r.ReadToEnd().Contains("شگفتانه"); });
                Assert.AreEqual(isApplied, found, "EPUB");
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // MARK: Estimates

    [TestMethod(DisplayName = "Estimates for a typical book are ranges over both reading models, and the same as on the Mac")]
    public void TypicalEstimates()
    {
        var models = AIModels.Shared;
        var rows = models.Providers.SelectMany(p => p.Models).Select(m => models.TypicalEstimate(m) is { } e
            ? $"{m.Id} {e.CostText} {e.TimeText} {e.MisreadWordsFixedText} {e.ChangesRightText}" : m.Id);
        Same(["gpt-6-luna $0.35–0.55 4–6 min 50–55% 96–98%",
              "claude-sonnet-5-6 $3.50–5.50 3–4 min 60–65% 98–99%",
              "claude-haiku-5-5 $0.55–0.95 6–11 min 40–45% 96–98%",
              "gemini-3.5-flash-lite"], rows);
        Assert.AreEqual("gpt-6-luna", models.Suggested.Id);
    }

    [TestMethod(DisplayName = "A book's estimate comes from its own text and the model that read it")]
    public void BookEstimates()
    {
        var models = AIModels.Shared;
        string line = string.Concat(Enumerable.Repeat("کتاب ", 340));
        var one = models.Estimate(models.Suggested, [Page(line)], ReadingModel.Ketab)!;
        var many = models.Estimate(models.Suggested, [.. Enumerable.Repeat(Page(line), 100), Page()], ReadingModel.Ketab)!;
        Assert.AreEqual(("Under $0.01", "Under 1 min"), (one.CostText, one.TimeText));
        Assert.AreEqual(100 * one.Cost.High, many.Cost.High, 1e-4);
        Assert.AreEqual(("50%", "96%"), (many.MisreadWordsFixedText, many.ChangesRightText));
        Assert.IsNull(models.Estimate(models.Suggested, [Page()], ReadingModel.Bina));
        Assert.AreEqual(("under $0.01", "$1.23"), (AIEstimate.ActualCostText(0.004), AIEstimate.ActualCostText(1.234)));
    }
}
