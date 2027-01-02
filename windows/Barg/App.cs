using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using BargCore;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.XamlTypeInfo;

namespace Barg;

static class Program
{
    [STAThread]
    static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(callback =>
        {
            // What a XAML app's generated Main does: async continuations come back to the UI thread.
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
    }
}

/// The composition root: every long-lived object is made here and passed down.
/// With no XAML pages there is no generated type information, so the app hands XAML the
/// controls' own metadata provider (what the XAML compiler generates in a XAML app).
sealed partial class App : Application, IXamlMetadataProvider
{
    readonly XamlControlsXamlMetaDataProvider controls = new();
    MainWindow? window;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        Resources.MergedDictionaries.Add(Styles.Load());

        // A PDF dropped on Barg.exe or opened with it arrives as the first argument.
        string? pdf = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(a => a.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        var setups = Enum.GetValues<ReadingModel>().ToDictionary(model => model, model => new ModelSetup(new ModelStore(model)));
        var settings = AppSettings.Load();
        var conversion = new Conversion(new ReviewStore(ReviewStore.DefaultFolder),
                                        model => setups[model].Models is { } models ? (models, settings.FastReader && model == ReadingModel.Bina) : null);
        var ai = new AISetup(settings.AI, settings.Save, new CredentialStore(), AIService.WebClient());
        var updates = new Updates(canQuit: () => !conversion.IsRunning,
                                  quit: () => window?.DispatcherQueue.TryEnqueue(window.Close));
        window = new MainWindow(setups, conversion, settings, ai, updates, pdf);
        window.Closed += (_, _) => updates.Stop();
        window.Activate();
        updates.Start();
    }

    public IXamlType GetXamlType(Type type) => controls.GetXamlType(type);
    public IXamlType GetXamlType(string fullName) => controls.GetXamlType(fullName);
    public XmlnsDefinition[] GetXmlnsDefinitions() => controls.GetXmlnsDefinitions();
}

/// The theme-aware styles in Styles.xaml, by key.
static class Styles
{
    public static ResourceDictionary Load()
    {
        using var stream = typeof(Styles).Assembly.GetManifestResourceStream("Styles.xaml")!;
        using var reader = new StreamReader(stream);
        return (ResourceDictionary)XamlReader.Load(reader.ReadToEnd());
    }

    public static Style Get(string key) => (Style)Application.Current.Resources[key];
}

/// The choices in Settings, kept in %LOCALAPPDATA%\Barg (an unpackaged app has no ApplicationData).
sealed class AppSettings
{
    public bool CheckSpelling { get; set; } = true;
    public bool FastReader { get; set; }  // Bina only
    [JsonConverter(typeof(JsonStringEnumConverter<ReadingModel>))]
    public ReadingModel Reader { get; set; } = ReadingModel.Bina;
    public AISettings AI { get; set; } = new();

    static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Barg", "settings.json");

    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(this));
    }
}

static partial class Native
{
    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint window);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)]
    public struct FlashInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    public const uint FlashTray = 0x2, FlashUntilForeground = 0xC;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FlashWindowEx(ref FlashInfo info);

    public const uint KeepRunning = 0x80000000, KeepSystemAwake = 0x1;  // ES_CONTINUOUS, ES_SYSTEM_REQUIRED

    [LibraryImport("kernel32.dll")]
    public static partial uint SetThreadExecutionState(uint flags);
}
