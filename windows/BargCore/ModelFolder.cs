namespace BargCore;

/// The app and CLI share a per-user choice. A portable copy can also carry its own Models folder.
public sealed class ModelFolder(string app, string data)
{
    public static ModelFolder Current { get; } = new(AppContext.BaseDirectory,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Barg"));

    string Preference => Path.Combine(data, "model-folder.txt");
    string Portable => Path.Combine(app, "Models");
    // Setup clears the whole installation folder, including subfolders, on upgrades.
    bool Installed => Directory.EnumerateFiles(app, "unins*.exe").Any();

    public string Default => Path.Combine(data, "Models");

    public string Load()
    {
        try
        {
            string path = File.ReadAllText(Preference).Trim();
            if (path == "@portable" && !Installed) return Portable;
            if (Path.IsPathFullyQualified(path) && Allowed(path)) return Path.GetFullPath(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return Default;
    }

    internal void CheckAccess(string root)
    {
        if (Path.GetRelativePath(Default, root) == ".") return;
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
            entries.MoveNext();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Model folder unavailable: {root}. Reconnect the drive or choose another folder in Settings.", error);
        }
    }

    bool Allowed(string path)
    {
        string relative = Path.GetRelativePath(app, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            return true;
        return relative.Equals("Models", StringComparison.OrdinalIgnoreCase) && !Installed;
    }

    /// Select a folder for both models. Save only after any copies have succeeded.
    public async Task<string> Select(string? path, IEnumerable<InstalledModels> installed)
    {
        if (path is not null && !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Choose a folder with an absolute path.");
        string root = path is null ? Default : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Allowed(root))
            throw new IOException("Choose a folder outside the installation. Updates replace the program files.");

        Directory.CreateDirectory(root);
        foreach (var source in installed)
            await new ModelStore(root, source.Model).CopyIfMissing(source);

        if (path is null || Path.GetRelativePath(Default, root) == ".")
        {
            if (File.Exists(Preference)) File.Delete(Preference);
        }
        else
        {
            Directory.CreateDirectory(data);
            string temporary = $"{Preference}.{Guid.NewGuid()}.tmp";
            try
            {
                File.WriteAllText(temporary, Path.GetRelativePath(Portable, root) == "." ? "@portable" : root);
                File.Move(temporary, Preference, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        return root;
    }
}
