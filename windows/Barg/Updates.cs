using System.Reflection;
using System.Runtime.InteropServices;

namespace Barg;

/// Software updates with WinSparkle, the Windows counterpart of the Mac app's Sparkle. It reads the
/// feed attached to the latest GitHub release, shows its own windows, checks the installer's
/// signature and runs it. Its settings are in the registry, under HKCU\Software\Barg.
sealed partial class Updates
{
    const string Feed = "https://github.com/sallar/barg/releases/latest/download/appcast-windows.xml";
    // The same key as SUPublicEDKey in mac/Barg/Info.plist. Installed copies trust only updates signed with it.
    const string PublicKey = "a///ry8KjuxdUzwnU/b7y6bjinFdSp9gSZY74BP079I=";

    /// Barg's version, as the feed writes it.
    public static string Version { get; } =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    // WinSparkle keeps only the function pointers, so the delegates are held here.
    readonly CanShutDown canShutDown;
    readonly ShutDown shutDown;

    /// WinSparkle calls both on its own thread: canQuit before it runs the installer, quit just after.
    public Updates(Func<bool> canQuit, Action quit)
    {
        canShutDown = () => canQuit() ? 1 : 0;
        shutDown = () => quit();
        SetAppDetails("Sallar Kaboli", "Barg", Version);
        SetRegistryPath(@"Software\Barg\WinSparkle");
        SetFeed(Feed);
        SetPublicKey(PublicKey);
        SetCanShutDown(canShutDown);
        SetShutDown(shutDown);
    }

    /// Checks once a day if the user agreed to it; WinSparkle asks the second time Barg is opened.
    public void Start() => Init();

    public void Stop() => CleanUp();

    public void Check() => CheckWithUI();

    public bool Automatic
    {
        get => GetAutomatic() == 1;
        set => SetAutomatic(value ? 1 : 0);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int CanShutDown();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void ShutDown();

    const string Library = "WinSparkle";

    [LibraryImport(Library, EntryPoint = "win_sparkle_set_app_details", StringMarshalling = StringMarshalling.Utf16)]
    private static partial void SetAppDetails(string company, string app, string version);

    [LibraryImport(Library, EntryPoint = "win_sparkle_set_registry_path", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void SetRegistryPath(string path);

    [LibraryImport(Library, EntryPoint = "win_sparkle_set_appcast_url", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void SetFeed(string url);

    [LibraryImport(Library, EntryPoint = "win_sparkle_set_eddsa_public_key", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetPublicKey(string key);

    [LibraryImport(Library, EntryPoint = "win_sparkle_set_can_shutdown_callback")]
    private static partial void SetCanShutDown(CanShutDown callback);

    [LibraryImport(Library, EntryPoint = "win_sparkle_set_shutdown_request_callback")]
    private static partial void SetShutDown(ShutDown callback);

    [LibraryImport(Library, EntryPoint = "win_sparkle_init")]
    private static partial void Init();

    [LibraryImport(Library, EntryPoint = "win_sparkle_cleanup")]
    private static partial void CleanUp();

    [LibraryImport(Library, EntryPoint = "win_sparkle_check_update_with_ui")]
    private static partial void CheckWithUI();

    [LibraryImport(Library, EntryPoint = "win_sparkle_get_automatic_check_for_updates")]
    private static partial int GetAutomatic();

    [LibraryImport(Library, EntryPoint = "win_sparkle_set_automatic_check_for_updates")]
    private static partial void SetAutomatic(int state);
}
