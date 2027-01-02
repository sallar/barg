namespace BargCore;

/// How far a run is.
public sealed record AIProgress(int PageCount, int PagesDone = 0, int Fixes = 0, int Suggestions = 0, AIUsage Usage = default);

/// What came out of a run. `Unchecked` pages have no answer: they can be tried again alone.
/// `Problem` is why pages are unchecked; null when none are, or when the user stopped the run.
public sealed record AIRun(AIReview Review, List<int> Unchecked, AIUsage Usage, AIError? Problem, bool WasCancelled);

/// Asks an AI service about a book's pages, a few at once, and checks every change it proposes
/// against the page image. Pages that are done stay done, whatever happens to the rest.
/// `pause` waits before the next attempt; tests don't wait.
public sealed class AIFixer(AIService service, AIModels? models = null, Func<TimeSpan, CancellationToken, Task>? pause = null)
{
    readonly AIModels models = models ?? AIModels.Shared;
    readonly Func<TimeSpan, CancellationToken, Task> pause = pause ?? Task.Delay;

    /// For one page. Limits are often per minute, so waiting for those takes more tries.
    static int Attempts(AIError error) => error.Problem == AIProblem.TooManyRequests ? 8 : 4;
    const int FailuresInARow = 5;  // then it isn't the pages

    abstract record Event
    {
        public sealed record Answer(int Page, AIService.Outcome? Outcome) : Event;  // null when the request was cancelled
        public sealed record Checked(int Page, List<AIChange> Changes) : Event;
        public sealed record Waited : Event;
    }

    /// `checksAtOnce` limits the image checks, which use the processor; the requests mostly wait.
    /// Each page goes into `file` as soon as it's checked. `cancellation` stops the run and returns what was finished.
    internal async Task<AIRun> Run(AIReview review, IReadOnlyList<int>? only, int checksAtOnce, Func<int, PageImage> image, ISpellingReader reader,
                                   ReviewFile? file, Action<AIProgress> progress, CancellationToken cancellation)
    {
        var pages = review.Original;
        var prompts = pages.Select(AIText.Prompt).ToList();
        var wanted = (only ?? Enumerable.Range(0, pages.Count)).Where(p => prompts[p].Length > 0).ToList();
        var waiting = new LinkedList<int>(wanted);
        var state = new AIProgress(wanted.Count);
        var found = new SortedDictionary<int, List<AIChange>>();
        var failed = new SortedDictionary<int, AIError>();
        var attempts = new Dictionary<int, int>();
        var toCheck = new Queue<(int Page, List<AIProposal> Proposals)>();
        var tasks = new List<Task<Event>>();
        int asking = 0, checking = 0, failures = 0;
        // Halved each time the service says it's too fast, and raised again by one with every answer.
        int limit = models.RequestsAtOnce;
        bool isPaused = false;
        AIError? problem = null;
        using var requests = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        file?.Begin(service.Model.Name, startsOver: only is null);
        progress(state);

        void Fail(int page, AIError error)
        {
            failed[page] = error;
            failures++;
            if (error.StopsRun || failures >= FailuresInARow) problem ??= error;
        }
        async Task<Event> Ask(int page)
        {
            try { return new Event.Answer(page, await service.Ask(prompts[page], requests.Token)); }
            catch (OperationCanceledException) { return new Event.Answer(page, null); }
        }
        async Task<Event> Wait(double seconds)
        {
            try { await pause(TimeSpan.FromSeconds(seconds), requests.Token); }
            catch (OperationCanceledException) { }
            return new Event.Waited();
        }

        try
        {
            while (true)
            {
                bool stopping = cancellation.IsCancellationRequested || problem is not null;
                if (stopping) requests.Cancel();
                // Pages are saved once checked, so those waiting for it count too: a crash can't lose more than `limit`.
                while (!stopping && !isPaused && asking + toCheck.Count + checking < limit && waiting.First is { } next)
                {
                    waiting.RemoveFirst();
                    asking++;
                    tasks.Add(Ask(next.Value));
                }
                // Answers already paid for are still checked when a run stops.
                while (checking < checksAtOnce && toCheck.TryDequeue(out var answer))
                {
                    checking++;
                    tasks.Add(Task.Run<Event>(() => new Event.Checked(answer.Page,
                        AIChange.Checked(answer.Proposals, pages[answer.Page], answer.Page, () => image(answer.Page), reader, models.ImageMargin))));
                }
                if (tasks.Count == 0) break;
                var finished = await Task.WhenAny(tasks);
                tasks.Remove(finished);
                switch (await finished)
                {
                    case Event.Waited:
                        isPaused = false;
                        break;
                    case Event.Checked { Page: var page, Changes: var changes }:
                        checking--;
                        found[page] = changes;
                        file?.Add(changes, page, service.Model.Cost(state.Usage));
                        int fixes = changes.Count(c => c.IsSupported);
                        state = state with { PagesDone = state.PagesDone + 1, Fixes = state.Fixes + fixes, Suggestions = state.Suggestions + changes.Count - fixes };
                        progress(state);
                        break;
                    case Event.Answer { Page: var page, Outcome: var outcome }:
                        asking--;
                        switch (outcome)
                        {
                            case AIService.Outcome.Answered answered:
                                failures = 0;
                                limit = Math.Min(models.RequestsAtOnce, limit + 1);
                                state = state with { Usage = state.Usage + answered.Usage };
                                toCheck.Enqueue((page, answered.Proposals));
                                break;
                            case AIService.Outcome.Failed failure:
                                state = state with { Usage = state.Usage + failure.Usage };
                                if (!stopping) Fail(page, failure.Error);
                                break;
                            case AIService.Outcome.Busy busy when !stopping:
                                int attempt = attempts[page] = attempts.GetValueOrDefault(page) + 1;
                                if (attempt >= Attempts(busy.Error)) { Fail(page, busy.Error); break; }
                                waiting.AddFirst(page);
                                if (busy.Error.Problem == AIProblem.TooManyRequests) limit = Math.Max(1, limit / 2);
                                if (isPaused) break;
                                isPaused = true;
                                tasks.Add(Wait(Math.Min(60, Math.Max(busy.After ?? 0, Math.Pow(2, attempt) * (0.75 + Random.Shared.NextDouble() / 2)))));
                                break;
                        }
                        break;
                }
            }
        }
        catch
        {
            // The caller closes the PDF and the models next, so nothing may still be using them.
            requests.Cancel();
            await Task.WhenAll(tasks).ContinueWith(_ => { }, TaskScheduler.Default);
            throw;
        }

        file?.End(service.Model.Cost(state.Usage));
        var missed = wanted.Where(p => !found.ContainsKey(p)).ToList();
        bool wasCancelled = cancellation.IsCancellationRequested && missed.Count > 0;
        if (!wasCancelled) problem ??= failed.Values.FirstOrDefault();
        return new AIRun(review.Adding(found.Values.SelectMany(c => c)), missed, state.Usage, problem, wasCancelled);
    }
}
