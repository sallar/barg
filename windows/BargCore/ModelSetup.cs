namespace BargCore;

/// The OCR model on this PC: checked at launch, downloaded only after the user accepts its licence.
/// Port of the Mac app's `ModelSetup`. `Changed` is raised on the thread that made this object
/// (the window's UI thread in the app).
public sealed class ModelSetup(ModelStore store)
{
    public abstract record Phase
    {
        public sealed record Checking : Phase;
        public sealed record NeedsDownload(bool Damaged) : Phase;
        public sealed record Downloading(double Fraction) : Phase;
        public sealed record Failed(string Message) : Phase;
        public sealed record Ready : Phase;
    }

    readonly SynchronizationContext? context = SynchronizationContext.Current;

    public Phase Current { get; private set; } = new Phase.Checking();
    public InstalledModels? Models { get; private set; }
    public string Folder => store.Root;
    public ModelCard Card => store.Card;
    public event Action? Changed;

    public Task ChangeFolder(string root)
    {
        store = new ModelStore(root, Card.Model, ModelFolder.Current);
        return Check();
    }

    public bool CanConvert()
    {
        if (Models is null) return false;
        try { store.CheckAccess(); return true; }
        catch (IOException error)
        {
            Models = null;
            Set(new Phase.Failed(error.Message));
            return false;
        }
    }

    public async Task Check()
    {
        Models = null;
        Set(new Phase.Checking());
        try
        {
            var (status, models) = await store.Status();
            switch (status)
            {
                case ModelStatus.Missing: Set(new Phase.NeedsDownload(Damaged: false)); break;
                case ModelStatus.Damaged: Set(new Phase.NeedsDownload(Damaged: true)); break;
                default: Ready(models!); break;
            }
        }
        catch (Exception e) { Set(new Phase.Failed(e.Message)); }
    }

    /// Call only after the user has accepted the model's licence.
    public async Task Download()
    {
        Set(new Phase.Downloading(0));
        try
        {
            var models = await store.Install(fraction => Post(() =>
            {
                // Progress hops may arrive out of order; never move backwards.
                if (Current is Phase.Downloading current && fraction > current.Fraction) Set(new Phase.Downloading(fraction));
            }));
            Ready(models);
        }
        catch (Exception e) { Set(new Phase.Failed(e.Message)); }
    }

    /// Deletes the downloaded files; the setup screen then asks again before downloading.
    public void Remove()
    {
        try
        {
            store.Remove();
            Models = null;
            Set(new Phase.NeedsDownload(Damaged: false));
        }
        catch (Exception e) { Set(new Phase.Failed(e.Message)); }
    }

    void Ready(InstalledModels models)
    {
        Models = models;
        Set(new Phase.Ready());
    }

    void Set(Phase phase)
    {
        Current = phase;
        Changed?.Invoke();
    }

    void Post(Action action)
    {
        if (context is null) action();
        else context.Post(_ => action(), null);
    }
}
