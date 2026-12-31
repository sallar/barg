using System.Security.Cryptography;

namespace BargCore;

/// The two reading models Barg can use. Bina is the default; Ketab is optional.
public enum ReadingModel { Bina, Ketab }

/// One downloadable file of a model: its path in the repository (and on disk), size and SHA-256.
public sealed record ModelFile(string Path, long Size, string Sha256);

/// What the app tells the user about a model before downloading it, and the files it fetches.
public sealed record ModelCard(ReadingModel Model, string Name, string Author, string Repository, string Revision,
                               string LicenseName, Uri LicenseUrl, string Folder, IReadOnlyList<ModelFile> Files)
{
    public long DownloadSize => Files.Sum(f => f.Size);
    public Uri ModelUrl => new($"https://huggingface.co/{Repository}/tree/{Revision}");
    public Uri AuthorUrl => new($"https://huggingface.co/{Repository}");
    /// The user must accept the licence before downloading (Bina's CC BY-NC 4.0); Ketab's
    /// Apache-2.0 has no acceptance step, but the app shows it.
    public bool NeedsAcceptance => Model == ReadingModel.Bina;
}

/// A model's files on disk, verified.
public sealed class InstalledModels(ReadingModel model, string directory)
{
    public ReadingModel Model { get; } = model;
    public string Directory { get; } = directory;
    internal string Vocabulary => Path.Combine(Directory, "vocab.json");
    internal string Reader => Path.Combine(Directory, "reader.onnx");
    internal string FastReader => Path.Combine(Directory, "reader.int8.onnx");
    internal string Detector(Detector detector) => Path.Combine(Directory, detector == BargCore.Detector.Main ? "det_main.onnx" : "det_print.onnx");
    internal string KetabReader => Path.Combine(Directory, "models", "v9.onnx");
    internal string KetabLines => Path.Combine(Directory, "book", "lines.onnx");
}

public enum ModelStatus { Missing, Damaged, Ready }

/// Downloads a reading model from its author's Hugging Face repository, pinned to one commit, and
/// checks every file against its SHA-256. Weights are never bundled with the app. Only ONNX models
/// and Bina's vocabulary are fetched: no Python code, no pickles.
///
/// - Bina 0.4 Microscopy (ONNX) is CC BY-NC 4.0; the user accepts that licence before `Install`.
/// - Ketab OCR is Apache-2.0: its line reader and its line detector (PaddleOCR PP-OCRv5 mobile,
///   exported to ONNX by the author). No Bina files are needed for it.
public sealed class ModelStore(string root, ReadingModel model)
{
    public static readonly ModelCard Bina = new(
        ReadingModel.Bina, "Bina 0.4 Microscopy (ONNX)", "Reza2kn", "Reza2kn/Bina-0.4-Microscopy",
        // The commit the prototype was built and tested with (its ONNX files are unchanged at the newer head).
        "af1c77607bf5fc779628e66cb7ace4dc3889fdd1",
        "CC BY-NC 4.0", new Uri("https://creativecommons.org/licenses/by-nc/4.0/"), "Bina-0.4-Microscopy",
        [
            new("vocab.json", 20007, "d4330d46b65dca6f328fa6191bf02240c819ad83d9216bd9c78c13de895048dc"),
            new("det_main.onnx", 2858861, "19834986995b2445d4242b4ddf691568fd9c62f23ad639310f460f8f839122b4"),
            new("det_print.onnx", 2858861, "fe5aa44fa6092c79ee165a1f3fc741bb27e2c5f2d935cf099f0591a86a5b7ee8"),
            new("reader.onnx", 32591463, "59033bc388a3b02387dc23593b62bc8af0eef0e5076d309ae2ffb53381e3a512"),
            new("reader.int8.onnx", 8912732, "6f63a4f371541961c46afe32a7887ff73d173458187eca2971bfd80a06c308e2"),
        ]);

    public static readonly ModelCard Ketab = new(
        ReadingModel.Ketab, "Ketab OCR", "iw4p", "iw4p/ketab-ocr",
        // The commit the prototype was built and tested with: reader v9, the author's default.
        "c57c0b1cb1638d8e19448095d53aa41e377da4e8",
        "Apache 2.0", new Uri("https://www.apache.org/licenses/LICENSE-2.0"), "ketab-ocr",
        [
            new("models/v9.onnx", 23339549, "7c40152be091cc055e9c01dbf24eefb0fc5444da3c31b6778a3c23bb91c6539c"),
            new("book/lines.onnx", 4826590, "6e58ad7b36ebe196f8dfabc26bb5a47e2dde247d8aba0c084149a00ef67af85e"),
        ]);

    public static ModelCard CardFor(ReadingModel model) => model == ReadingModel.Ketab ? Ketab : Bina;

    /// The current model folder, shared by the app and the command-line tool.
    public static string DefaultRoot => ModelFolder.Current.Load();

    readonly ModelFolder? preference;
    public ModelStore(ReadingModel model = ReadingModel.Bina) : this(DefaultRoot, model, ModelFolder.Current) { }
    internal ModelStore(string root, ReadingModel model, ModelFolder preference) : this(root, model) => this.preference = preference;
    internal void CheckAccess() => preference?.CheckAccess(Root);

    public ModelStore(string root) : this(root, ReadingModel.Bina) { }

    public string Root { get; } = root;
    public ModelCard Card { get; } = CardFor(model);
    string ModelsDirectory => Path.Combine(Root, Card.Folder);
    string Directory => Path.Combine(ModelsDirectory, Card.Revision[..7]);

    /// Checks every file against its checksum.
    public async Task<(ModelStatus Status, InstalledModels? Models)> Status(CancellationToken cancellation = default)
    {
        CheckAccess();
        if (!Card.Files.All(f => File.Exists(Path.Combine(Directory, f.Path)))) return (ModelStatus.Missing, null);
        foreach (var file in Card.Files)
        {
            await using var stream = File.OpenRead(Path.Combine(Directory, file.Path));
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellation)) != file.Sha256) return (ModelStatus.Damaged, null);
        }
        return (ModelStatus.Ready, new InstalledModels(Card.Model, Directory));
    }

    /// Only copy a verified installation's published files. Never replace an existing revision.
    internal async Task CopyIfMissing(InstalledModels source)
    {
        if (System.IO.Directory.Exists(Directory)) return;
        string staging = Path.Combine(Root, $".copy-{Guid.NewGuid()}");
        try
        {
            foreach (var file in Card.Files)
            {
                string destination = Path.Combine(staging, file.Path);
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await using var input = File.OpenRead(Path.Combine(source.Directory, file.Path));
                await using var output = File.Create(destination);
                await input.CopyToAsync(output);
            }
            System.IO.Directory.CreateDirectory(ModelsDirectory);
            System.IO.Directory.Move(staging, Directory);
        }
        finally
        {
            if (System.IO.Directory.Exists(staging)) System.IO.Directory.Delete(staging, recursive: true);
        }
    }

    /// Downloads every file into a staging folder, checks it, then moves the result into place.
    /// `progress` gets the fraction of bytes downloaded.
    public async Task<InstalledModels> Install(Action<double> progress, CancellationToken cancellation = default)
    {
        CheckAccess();
        string staging = Path.Combine(Root, $".download-{Guid.NewGuid()}");
        System.IO.Directory.CreateDirectory(staging);
        try
        {
            using var client = new HttpClient();
            long done = 0, total = Card.DownloadSize;
            var buffer = new byte[1 << 16];
            foreach (var file in Card.Files)
            {
                var url = $"https://huggingface.co/{Card.Repository}/resolve/{Card.Revision}/{file.Path}";
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation);
                if (!response.IsSuccessStatusCode) throw new ModelDownloadException($"Downloading {file.Path} failed (HTTP {(int)response.StatusCode}).");
                await using var source = await response.Content.ReadAsStreamAsync(cancellation);
                string destination = Path.Combine(staging, file.Path);
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);  // Ketab's files are in folders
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
                        progress((double)(done + received) / total);
                    }
                }
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Sha256)
                    throw new ModelDownloadException($"{file.Path} didn’t match its published checksum.");
                done += file.Size;
                progress((double)done / total);
            }
            InstallVerifiedFiles(staging);
            return new InstalledModels(Card.Model, Directory);
        }
        finally
        {
            if (System.IO.Directory.Exists(staging)) System.IO.Directory.Delete(staging, recursive: true);
        }
    }

    /// The download has been verified. Repair an existing revision without touching unrelated files.
    internal void InstallVerifiedFiles(string staging)
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            System.IO.Directory.CreateDirectory(ModelsDirectory);
            System.IO.Directory.Move(staging, Directory);
            return;
        }
        foreach (var file in Card.Files)
        {
            string target = Path.Combine(Directory, file.Path);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(Path.Combine(staging, file.Path), target, overwrite: true);
        }
    }

    /// A user-selected folder may contain unrelated files. Remove only this revision's files.
    public void Remove()
    {
        foreach (var file in Card.Files)
        {
            string path = Path.Combine(Directory, file.Path);
            if (File.Exists(path)) File.Delete(path);
            DeleteIfEmpty(Path.GetDirectoryName(path)!);
        }
        DeleteIfEmpty(Directory);
        DeleteIfEmpty(ModelsDirectory);

        static void DeleteIfEmpty(string path)
        {
            if (System.IO.Directory.Exists(path) && !System.IO.Directory.EnumerateFileSystemEntries(path).Any())
                System.IO.Directory.Delete(path);
        }
    }
}

public sealed class ModelDownloadException(string message) : Exception(message);
