namespace BargCore;

/// Which AI service the user chose, as it's saved. The keys are never here.
public sealed class AISettings
{
    /// A model's id, or "custom"; null until the user chooses.
    public string? Model { get; set; }
    public string CustomAddress { get; set; } = "";
    public string CustomModel { get; set; } = "";
}

/// Where the user's keys are kept, one per provider. Windows' credential storage in the app.
public interface IKeyStore
{
    bool HasKey(string provider);
    string? Key(string provider);
    void Save(string key, string provider);  // throws when it can't
    void Remove(string provider);
}

/// What the provider screen edits. `Model` is null for the user's own server; an empty key means the saved one.
public sealed record AIDraft(AIModel? Model, string Key = "", string CustomAddress = "", string CustomModel = "")
{
    public bool IsCustom => Model is null;
}

/// The AI service "Fix with AI" uses: which one, and the user's keys. Nothing is set up, or sent
/// anywhere, until the user does it. Port of the Mac app's `AISetup`.
public sealed class AISetup(AISettings settings, Action saveSettings, IKeyStore keys, HttpMessageInvoker http, AIModels? models = null)
{
    public AIModels Models { get; } = models ?? AIModels.Shared;

    AIModel? SavedModel => Models.Providers.SelectMany(p => p.Models).FirstOrDefault(m => m.Id == settings.Model);
    bool IsChosen => settings.Model == AIProvider.Custom.Id || SavedModel is not null;

    public AIDraft Draft => new(settings.Model == AIProvider.Custom.Id ? null : SavedModel ?? Models.Suggested,
                                CustomAddress: settings.CustomAddress, CustomModel: settings.CustomModel);

    public AIProvider ProviderOf(AIDraft draft) => draft.Model is { } model ? Models.ProviderOf(model) : AIProvider.Custom;

    /// A key for another server isn't this one's.
    public bool HasKey(AIDraft draft) =>
        (!draft.IsCustom || Origin(draft.CustomAddress) is { } origin && origin == Origin(settings.CustomAddress)) && keys.HasKey(ProviderOf(draft).Id);

    /// Whether there's enough to try: the user's own server may not need a key.
    public bool IsComplete(AIDraft draft) => draft.IsCustom
        ? AIService.CustomAddress(draft.CustomAddress) is not null && draft.CustomModel.Trim().Length > 0
        : draft.Key.Trim().Length > 0 || HasKey(draft);

    /// The chosen service, when it's ready to use.
    public AIService? Service => IsChosen ? ServiceFor(Draft) : null;

    AIService? ServiceFor(AIDraft draft)
    {
        if (!IsComplete(draft)) return null;
        string key = draft.Key.Trim();
        if (key.Length == 0 && HasKey(draft)) key = keys.Key(ProviderOf(draft).Id) ?? "";
        if (draft.Model is { } model) return key.Length == 0 ? null : new AIService(model, key, http, Models);
        return new AIService(draft.CustomModel.Trim(), AIService.CustomAddress(draft.CustomAddress)!, key, http, Models);
    }

    /// Asks the service about one made-up sentence, and keeps the key if it's a real one.
    /// Returns what's wrong, or null. Throws when a working key can't be saved.
    public async Task<AIError?> Test(AIDraft draft, CancellationToken cancellation = default)
    {
        if (ServiceFor(draft) is not { } service) return new AIError(AIProblem.WrongKey);
        var error = await service.Test(cancellation);
        if (error is null or { KeyWorks: true }) SaveKey(draft);
        return error;
    }

    void SaveKey(AIDraft draft)
    {
        if (draft.IsCustom)
        {
            if (!HasKey(draft)) keys.Remove(AIProvider.Custom.Id);
            settings.CustomAddress = draft.CustomAddress.Trim();
            settings.CustomModel = draft.CustomModel.Trim();
            saveSettings();
        }
        if (draft.Key.Trim() is { Length: > 0 } key) keys.Save(key, ProviderOf(draft).Id);
    }

    public void Choose(AIDraft draft)
    {
        settings.Model = draft.Model?.Id ?? AIProvider.Custom.Id;
        saveSettings();
    }

    public void RemoveKey(AIProvider provider) => keys.Remove(provider.Id);

    static string? Origin(string address) => AIService.CustomAddress(address)?.GetLeftPart(UriPartial.Authority);
}
