using System.Security.Cryptography;

namespace BargCore;

/// The OCR model's files on disk, verified.
public sealed class InstalledModels(string directory)
{
    public string Directory { get; } = directory;
    internal string Vocabulary => Path.Combine(Directory, "vocab.json");
    internal string Reader => Path.Combine(Directory, "reader.onnx");
    internal string FastReader => Path.Combine(Directory, "reader.int8.onnx");
    internal string Detector(Detector detector) => Path.Combine(Directory, detector == BargCore.Detector.Main ? "det_main.onnx" : "det_print.onnx");
}

public enum ModelStatus { Missing, Damaged, Ready }

/// Downloads Bina 0.4 Microscopy (ONNX) from its author's Hugging Face repository, pinned to one
/// commit, and checks every file against its SHA-256. Weights are never bundled with the app: the
/// model is CC BY-NC 4.0, and the user accepts that licence before calling `Install`.
/// Only the ONNX models and the vocabulary are fetched: no Python code, no pickles.
public sealed class ModelStore(string root)
{
    public const string Name = "Bina 0.4 Microscopy (ONNX)";
    public const string Author = "Reza2kn";
    public const string Repository = "Reza2kn/Bina-0.4-Microscopy";
    /// The commit the prototype was built and tested with (its ONNX files are unchanged at the newer head).
    public const string Revision = "af1c77607bf5fc779628e66cb7ace4dc3889fdd1";
    public const string LicenseName = "CC BY-NC 4.0";
    public static readonly Uri LicenseUrl = new("https://creativecommons.org/licenses/by-nc/4.0/");
    public static readonly Uri ModelUrl = new($"https://huggingface.co/{Repository}/tree/{Revision}");

    sealed record ModelFile(string Path, long Size, string Sha256);

    static readonly ModelFile[] Files =
    [
        new("vocab.json", 20007, "d4330d46b65dca6f328fa6191bf02240c819ad83d9216bd9c78c13de895048dc"),
        new("det_main.onnx", 2858861, "19834986995b2445d4242b4ddf691568fd9c62f23ad639310f460f8f839122b4"),
        new("det_print.onnx", 2858861, "fe5aa44fa6092c79ee165a1f3fc741bb27e2c5f2d935cf099f0591a86a5b7ee8"),
        new("reader.onnx", 32591463, "59033bc388a3b02387dc23593b62bc8af0eef0e5076d309ae2ffb53381e3a512"),
        new("reader.int8.onnx", 8912732, "6f63a4f371541961c46afe32a7887ff73d173458187eca2971bfd80a06c308e2"),
    ];

    public static long DownloadSize => Files.Sum(f => f.Size);

    /// `%LOCALAPPDATA%\Barg\Models`, shared by the app and the command-line tool.
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Barg", "Models");

    public ModelStore() : this(DefaultRoot) { }

    public string Root { get; } = root;
    string ModelsDirectory => Path.Combine(Root, "Bina-0.4-Microscopy");
    string Directory => Path.Combine(ModelsDirectory, Revision[..7]);

    /// Checks every file against its checksum.
    public async Task<(ModelStatus Status, InstalledModels? Models)> Status(CancellationToken cancellation = default)
    {
        if (!Files.All(f => File.Exists(Path.Combine(Directory, f.Path)))) return (ModelStatus.Missing, null);
        foreach (var file in Files)
        {
            await using var stream = File.OpenRead(Path.Combine(Directory, file.Path));
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellation)) != file.Sha256) return (ModelStatus.Damaged, null);
        }
        return (ModelStatus.Ready, new InstalledModels(Directory));
    }

    /// Downloads every file into a staging folder, checks it, then moves the result into place.
    /// `progress` gets the fraction of bytes downloaded.
    public async Task<InstalledModels> Install(Action<double> progress, CancellationToken cancellation = default)
    {
        string staging = Path.Combine(Root, $".download-{Guid.NewGuid()}");
        System.IO.Directory.CreateDirectory(staging);
        try
        {
            using var client = new HttpClient();
            long done = 0;
            var buffer = new byte[1 << 16];
            foreach (var file in Files)
            {
                var url = $"https://huggingface.co/{Repository}/resolve/{Revision}/{file.Path}";
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation);
                if (!response.IsSuccessStatusCode) throw new ModelDownloadException($"Downloading {file.Path} failed (HTTP {(int)response.StatusCode}).");
                await using var source = await response.Content.ReadAsStreamAsync(cancellation);
                string destination = Path.Combine(staging, file.Path);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var output = File.Create(destination))
                {
                    long received = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancellation)) > 0)
                    {
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellation);
                        received += read;
                        progress((double)(done + received) / DownloadSize);
                    }
                }
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Sha256)
                    throw new ModelDownloadException($"{file.Path} didn’t match its published checksum.");
                done += file.Size;
                progress((double)done / DownloadSize);
            }
            if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true);
            System.IO.Directory.CreateDirectory(ModelsDirectory);
            System.IO.Directory.Move(staging, Directory);
            return new InstalledModels(Directory);
        }
        finally
        {
            if (System.IO.Directory.Exists(staging)) System.IO.Directory.Delete(staging, recursive: true);
        }
    }

    /// Deletes every downloaded model file.
    public void Remove()
    {
        if (System.IO.Directory.Exists(ModelsDirectory)) System.IO.Directory.Delete(ModelsDirectory, recursive: true);
    }
}

public sealed class ModelDownloadException(string message) : Exception(message);
