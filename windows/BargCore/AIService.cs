using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BargCore;

public enum AIProblem
{
    // These would fail every page, so they stop the run.
    WrongKey, NoCredit, LimitReached, TooManyRequests, AccessRefused, UnknownModel,
    Offline, Unreachable, InsecureAddress, Rejected,
    // These are about one page.
    ServerProblem, TimedOut, AnswerTooLong, AnswerRefused, UnreadableAnswer,
}

/// Why an AI service didn't correct a page, in words for the person whose key it is.
/// `Detail` is the service's own message, for `Rejected`.
public sealed record AIError(AIProblem Problem, string Detail = "")
{
    public bool StopsRun => Problem <= AIProblem.Rejected;

    /// The key itself was accepted, whatever else went wrong.
    public bool KeyWorks => Problem is AIProblem.NoCredit or AIProblem.LimitReached or AIProblem.TooManyRequests;

    public string Message => Problem switch
    {
        AIProblem.WrongKey => "The service didn’t accept this key. Check that you copied all of it and that it hasn’t been deleted.",
        AIProblem.NoCredit => "This key works, but its account has no credit. Add some on the provider’s billing page, then try again.",
        AIProblem.LimitReached => "This key has reached its spending or daily limit. Raise the limit on the provider’s page, or try again later.",
        AIProblem.TooManyRequests => "The service is limiting how fast this account can send pages. Wait a few minutes, then try again.",
        AIProblem.AccessRefused => "The service refused the connection. It may not be available in your country, or this key may not be allowed to use this model.",
        AIProblem.UnknownModel => "The service doesn’t have this model at this address. Check the model’s name and the address.",
        AIProblem.Offline => "There’s no internet connection.",
        AIProblem.Unreachable => "The service couldn’t be reached. Check your connection and the address, then try again.",
        AIProblem.InsecureAddress => "Use an address that starts with https://. Only a server on your own computer or network can use http://.",
        AIProblem.Rejected => Detail.Length == 0 ? "The service didn’t accept the request." : $"The service didn’t accept the request: “{Detail}”",
        AIProblem.ServerProblem => "The service had a problem.",
        AIProblem.TimedOut => "The service took too long to answer.",
        AIProblem.AnswerTooLong => "The answer was cut off.",
        AIProblem.AnswerRefused => "The model declined to answer.",
        _ => "The answer wasn’t a list of corrections.",
    };
}

/// A model at a provider, with the user's key: everything needed to ask about a page.
public sealed class AIService
{
    readonly string key;
    readonly HttpMessageInvoker http;
    readonly AIModels models;

    public AIProvider Provider { get; }
    public AIModel Model { get; }
    public Uri? Address { get; }  // only for the user's own choice of server

    public AIService(AIModel model, string key, HttpMessageInvoker http, AIModels? models = null)
    {
        this.models = models ?? AIModels.Shared;
        (Provider, Model, this.key, this.http) = (this.models.ProviderOf(model), model, key, http);
    }

    /// A server with OpenAI's chat completions, at `address` (which ends before `/chat/completions`).
    public AIService(string customModel, Uri address, string key, HttpMessageInvoker http, AIModels? models = null)
    {
        this.models = models ?? AIModels.Shared;
        (Provider, Model, this.key, Address, this.http) = (AIProvider.Custom, new AIModel(customModel, customModel), key, address, http);
    }

    /// Never follows a redirect and keeps no cookies: the key is for one server only.
    public static HttpClient WebClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 16 })
    {
        Timeout = TimeSpan.FromSeconds(300),  // the slowest tested page took 54 s
    };

    /// An address someone typed, as the start of every request's address. null when it isn't one.
    public static Uri? CustomAddress(string typed)
    {
        string text = typed.Trim();
        if (!text.Contains("://")) text = "https://" + text;
        foreach (string ending in new[] { "/", "/chat/completions", "/" })
            if (text.EndsWith(ending, StringComparison.Ordinal)) text = text[..^ending.Length];
        return Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.Host.Length > 0
               && url.UserInfo.Length == 0 && url.Query.Length == 0 ? url : null;
    }

    /// Plain http would show the key and the book to anyone on the way, so only a nearby server can use it.
    internal static bool IsNearby(string host)
    {
        string[] parts = host.Split('.');
        if (parts.Length == 4 && parts.All(p => byte.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            int a = byte.Parse(parts[0], CultureInfo.InvariantCulture), b = byte.Parse(parts[1], CultureInfo.InvariantCulture);
            return a is 127 or 10 || a == 192 && b == 168 || a == 172 && b is >= 16 and <= 31;
        }
        return host is "localhost" or "::1" or "[::1]" || host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".localhost", StringComparison.Ordinal);
    }

    internal abstract record Outcome
    {
        public sealed record Answered(List<AIProposal> Proposals, AIUsage Usage) : Outcome;
        /// `Usage` is what the page cost anyway.
        public sealed record Failed(AIError Error, AIUsage Usage = default) : Outcome;
        /// Worth trying again, after `After` seconds if the service said how long.
        public sealed record Busy(AIError Error, double? After = null) : Outcome;
    }

    /// One made-up sentence, to check the key, the account's credit and the model in one go. null when it worked.
    public async Task<AIError?> Test(CancellationToken cancellation = default) => await Ask("1: این یک کتاب است.", cancellation) switch
    {
        Outcome.Failed failed => failed.Error,
        Outcome.Busy busy => busy.Error,
        _ => null,
    };

    /// Asks for the changes to one page of numbered lines. Tries once; the caller decides about trying again.
    internal async Task<Outcome> Ask(string prompt, CancellationToken cancellation = default)
    {
        if (Address is { Scheme: "http" } && !IsNearby(Address.Host)) return new Outcome.Failed(new(AIProblem.InsecureAddress));
        try
        {
            var (status, body, retryAfter) = await Send(Request(prompt), cancellation);
            // Some servers don't know answers in a set format; the instructions ask for the same one.
            if (Address is not null && (int)status is 400 or 422)
                (status, body, retryAfter) = await Send(Request(prompt, setsFormat: false), cancellation);
            return status == HttpStatusCode.OK ? Read(body) : Refused((int)status, body, retryAfter);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new Outcome.Busy(new(AIProblem.TimedOut)); }  // HttpClient's own timeout
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            return NetworkInterface.GetIsNetworkAvailable() || Address is not null
                ? new Outcome.Busy(new(AIProblem.Unreachable))  // a dropped connection, usually
                : new Outcome.Failed(new(AIProblem.Offline));
        }
    }

    async Task<(HttpStatusCode Status, string Body, double? RetryAfter)> Send(HttpRequestMessage request, CancellationToken cancellation)
    {
        using (request)
        {
            using var response = await http.SendAsync(request, cancellation);
            string body = await response.Content.ReadAsStringAsync(cancellation);
            return (response.StatusCode, body, response.Headers.RetryAfter?.Delta?.TotalSeconds);
        }
    }

    // MARK: Requests

    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal HttpRequestMessage Request(string prompt, bool setsFormat = true)
    {
        JsonNode Schema() => JsonSerializer.SerializeToNode(models.Schema)!;
        int maximum = models.MaximumOutputTokens;
        string url;
        JsonObject body;
        var headers = new List<(string Name, string Value)>();
        switch (Provider.Id)
        {
            case "openai":
                url = "https://api.openai.com/v1/responses";
                headers.Add(("Authorization", $"Bearer {key}"));
                body = new()
                {
                    ["model"] = Model.Id, ["instructions"] = models.Instructions, ["input"] = prompt, ["max_output_tokens"] = maximum, ["store"] = false,
                    ["reasoning"] = new JsonObject { ["effort"] = Model.Effort },
                    ["text"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["name"] = "changes", ["schema"] = Schema(), ["strict"] = true } },
                };
                break;
            case "anthropic":
                url = "https://api.anthropic.com/v1/messages";
                headers.Add(("x-api-key", key));
                headers.Add(("anthropic-version", "2023-06-01"));
                body = new()
                {
                    ["model"] = Model.Id, ["max_tokens"] = maximum, ["system"] = models.Instructions, ["messages"] = new JsonArray(Message("user", prompt)),
                    ["output_config"] = new JsonObject { ["effort"] = Model.Effort, ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = Schema() } },
                };
                break;
            case "gemini":
                url = "https://generativelanguage.googleapis.com/v1beta/interactions";
                headers.Add(("x-goog-api-key", key));
                headers.Add(("Api-Revision", "2026-05-20"));
                body = new()
                {
                    ["model"] = Model.Id, ["system_instruction"] = models.Instructions, ["input"] = prompt, ["store"] = false,
                    ["generation_config"] = new JsonObject { ["thinking_level"] = Model.Effort, ["max_output_tokens"] = maximum },
                    ["response_format"] = new JsonObject { ["type"] = "text", ["mime_type"] = "application/json", ["schema"] = Schema() },
                };
                break;
            default:
                url = Address!.AbsoluteUri.TrimEnd('/') + "/chat/completions";
                if (key.Length > 0) headers.Add(("Authorization", $"Bearer {key}"));
                body = new()
                {
                    ["model"] = Model.Id,
                    ["messages"] = new JsonArray(Message("system", models.Instructions + models.JsonInstructions), Message("user", prompt)),
                };
                if (setsFormat)
                    body["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = "changes", ["schema"] = Schema(), ["strict"] = true } };
                break;
        }
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(Json), new MediaTypeHeaderValue("application/json")) };
        // A key with characters a header can't hold is left for the service to refuse, not thrown about here.
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return request;

        static JsonNode Message(string role, string content) => new JsonObject { ["role"] = role, ["content"] = content };
    }

    // MARK: Answers

    static readonly Regex ChangesObject = new("""\{\s*"changes".*\}""", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    static JsonElement? Parsed(string body)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(body); }
        catch (JsonException) { return null; }
    }

    Outcome Read(string body)
    {
        if (Parsed(body) is not { ValueKind: JsonValueKind.Object } answer) return new Outcome.Failed(new(AIProblem.UnreadableAnswer));
        JsonElement? json = answer;
        var usage = json.Get("usage");
        long Count(params string[] names) => names.Sum(name => usage.Count(name));
        static string Texts(IEnumerable<JsonElement> items, string type) => string.Concat(items.Where(i => i.Text("type") == type).Select(i => i.Text("text")));
        AIUsage used;
        string text;
        string? stop;
        switch (Provider.Id)
        {
            case "openai":
                used = new(Count("input_tokens"), Count("output_tokens"));
                var content = json.Items("output").Where(o => o.Text("type") == "message").SelectMany(o => ((JsonElement?)o).Items("content")).ToList();
                text = Texts(content, "output_text");
                string? status = answer.Text("status");
                stop = content.Any(c => c.Text("type") == "refusal") ? "refusal"
                    : status == "completed" ? null : answer.Get("incomplete_details")?.Text("reason") ?? status;
                break;
            case "anthropic":
                used = new(Count("input_tokens", "cache_read_input_tokens", "cache_creation_input_tokens"), Count("output_tokens"));
                text = Texts(json.Items("content"), "text");
                stop = answer.Text("stop_reason") is var reason && reason == "end_turn" ? null : reason;
                break;
            case "gemini":
                used = new(Count("total_input_tokens"), Count("total_output_tokens", "total_thought_tokens"));
                text = string.Concat(json.Items("steps").Where(s => s.Text("type") == "model_output").Select(s => Texts(((JsonElement?)s).Items("content"), "text")));
                stop = answer.Text("status") is var state && state == "completed" ? null : state;
                break;
            default:
                used = new(Count("prompt_tokens"), Count("completion_tokens"));
                JsonElement? choice = json.Items("choices").Select(c => (JsonElement?)c).FirstOrDefault();
                text = choice.Get("message")?.Text("content") ?? "";
                stop = choice?.Text("finish_reason") is var finish && finish == "stop" ? null : finish;
                // Without a set format, models wrap the answer in their thoughts or a code block.
                if (ChangesObject.Match(text) is { Success: true } match) text = match.Value;
                break;
        }
        return stop switch
        {
            null => AIProposal.List(text) is { } proposals ? new Outcome.Answered(proposals, used) : new Outcome.Failed(new(AIProblem.UnreadableAnswer), used),
            "max_output_tokens" or "max_tokens" or "length" or "incomplete" or "model_context_window_exceeded" => new Outcome.Failed(new(AIProblem.AnswerTooLong), used),
            "refusal" or "content_filter" => new Outcome.Failed(new(AIProblem.AnswerRefused), used),
            _ => new Outcome.Failed(new(AIProblem.UnreadableAnswer), used),
        };
    }

    Outcome Refused(int status, string body, double? retryAfter)
    {
        var error = Parsed(body).Get("error");
        string?[] found = [error?.Text("code"), error?.Text("type"), error?.Text("status"), error.Get("details")?.Text("error_code")];
        var codes = found.OfType<string>().ToHashSet();
        // Some services repeat the key they were sent.
        string message = error?.Text("message") ?? (error is { ValueKind: JsonValueKind.String } text ? text.GetString()! : "");
        if (key.Length > 0) message = message.Replace(key, "…");
        if (message.Length > 200) message = message[..200];

        if (status == 402 || codes.Overlaps(["credit_balance_exhausted", "insufficient_quota", "billing_error"])
            || message.Contains("credit balance", StringComparison.OrdinalIgnoreCase)) return new Outcome.Failed(new(AIProblem.NoCredit));
        if (codes.Contains("quota_exceeded") || codes.Any(c => c.Contains("spend_limit"))) return new Outcome.Failed(new(AIProblem.LimitReached));
        return status switch
        {
            401 => new Outcome.Failed(new(AIProblem.WrongKey)),
            403 => new Outcome.Failed(new(AIProblem.AccessRefused)),
            404 => new Outcome.Failed(new(AIProblem.UnknownModel)),
            429 => new Outcome.Busy(new(AIProblem.TooManyRequests), retryAfter),
            408 or 409 or >= 500 => new Outcome.Busy(new(AIProblem.ServerProblem), retryAfter),
            _ => new Outcome.Failed(new(AIProblem.Rejected, message)),
        };
    }
}
