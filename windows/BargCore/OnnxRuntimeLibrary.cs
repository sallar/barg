using System.Runtime.InteropServices;

namespace BargCore;

/// Loads Barg's own onnxruntime.dll by full path before ONNX Runtime's first call.
///
/// Windows 11 ships an older onnxruntime.dll in System32 (1.17 on build 26300). When Barg's copy
/// can't load, because the Microsoft Visual C++ runtime it links against isn't installed, Windows
/// quietly loads that one instead and ONNX Runtime 1.32 fails with "API version 31 is not
/// available". Loading ours first makes every later load by name return it, and a missing runtime
/// is reported as what it is.
static class OnnxRuntimeLibrary
{
    static readonly Lazy<Exception?> failure = new(Load);

    public static void EnsureLoaded()
    {
        if (failure.Value is { } error) throw error;
    }

    static Exception? Load()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string? path = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll"),  // a RID-specific build or the published app
            Path.Combine(AppContext.BaseDirectory, "runtimes", $"win-{architecture}", "native", "onnxruntime.dll"),
        }.FirstOrDefault(File.Exists);
        if (path is null || NativeLibrary.TryLoad(path, out _)) return null;
        return new DllNotFoundException(
            "Barg needs the Microsoft Visual C++ Redistributable, which isn’t installed on this PC. " +
            $"Install the {architecture.ToUpperInvariant()} version from https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist and try again.");
    }
}
