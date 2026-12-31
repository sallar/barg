using BargCore;

namespace BargCore.Tests;

[TestClass]
public sealed class ModelFolderTests
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    string App => Path.Combine(root, "Barg");
    string Data => Path.Combine(root, "Profile");
    string Custom => Path.Combine(root, "مدل های من", "Models");
    ModelFolder Folders => new(App, Data);

    [TestMethod]
    public void UnselectedPortableFolderDoesNotShadowExistingModels()
    {
        Directory.CreateDirectory(Path.Combine(App, "Models"));
        Directory.CreateDirectory(Path.Combine(Data, "Models"));
        Assert.AreEqual(Path.Combine(Data, "Models"), Folders.Load());
    }

    [TestMethod]
    public async Task DisconnectedDriveKeepsPreferenceAndBlocksDownload()
    {
        await Folders.Select(Custom, []);
        Directory.Move(Custom, Custom + "-offline");
        var setup = new ModelSetup(new ModelStore(Folders.Load(), ReadingModel.Ketab, Folders));
        await setup.Check();
        Assert.IsTrue(setup.Current is ModelSetup.Phase.Failed failure &&
            failure.Message.Contains(Custom) && failure.Message.Contains("Settings"));
        await setup.Download();
        Assert.IsInstanceOfType<ModelSetup.Phase.Failed>(setup.Current);
        Assert.AreEqual(Custom, Folders.Load());
        Assert.IsFalse(Directory.Exists(Custom));
        Directory.Move(Custom + "-offline", Custom);
        await setup.Check();
        Assert.AreEqual(new ModelSetup.Phase.NeedsDownload(false), setup.Current);
    }

    [TestInitialize]
    public void Start() => Directory.CreateDirectory(App);

    [TestCleanup]
    public void Clean() => Directory.Delete(root, recursive: true);

    [TestMethod]
    public async Task ChoiceSurvivesRestartAndResetsToTheOriginalFolder()
    {
        string original = Path.Combine(Data, "Models");
        Assert.AreEqual(original, Folders.Load());
        Assert.IsFalse(Directory.Exists(Data));
        await Folders.Select(Custom, []);
        Assert.AreEqual(Custom, Folders.Load());
        await Folders.Select(null, []);
        Assert.AreEqual(original, Folders.Load());
        Assert.IsTrue(Directory.Exists(Custom));
    }

    [TestMethod]
    public async Task PortableFolderFollowsTheExecutable()
    {
        string models = Path.Combine(App, "Models");
        await Folders.Select(models, []);
        string moved = Path.Combine(root, "Moved");
        Directory.Move(App, moved);
        Assert.AreEqual(Path.Combine(moved, "Models"), new ModelFolder(moved, Data).Load());
    }

    [TestMethod]
    public async Task SetupManagedFolderCannotBeSelectedOrPickedUpAutomatically()
    {
        File.WriteAllText(Path.Combine(App, "unins000.exe"), "");
        string models = Path.Combine(App, "Models");
        Directory.CreateDirectory(models);
        Assert.AreEqual(Path.Combine(Data, "Models"), Folders.Load());
        await Folders.Select(Custom, []);
        await Assert.ThrowsAsync<IOException>(() => Folders.Select(models, []));
        Assert.AreEqual(Custom, Folders.Load());
    }

    [TestMethod]
    [DataRow(ReadingModel.Bina)]
    [DataRow(ReadingModel.Ketab)]
    public async Task CopiesOnlyModelFilesAndRechecksThemInTheNewLocation(ReadingModel model)
    {
        var card = ModelStore.CardFor(model);
        string source = Path.Combine(root, "Source");
        foreach (var file in card.Files)
        {
            string name = Path.Combine(source, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(name)!);
            File.WriteAllText(name, "test data");
        }
        File.WriteAllText(Path.Combine(source, "other.txt"), "private");
        await Folders.Select(Custom, [new InstalledModels(model, source)]);
        string copy = Path.Combine(Custom, card.Folder, card.Revision[..7]);
        foreach (var file in card.Files)
        {
            Assert.AreEqual("test data", File.ReadAllText(Path.Combine(copy, file.Path)));
            Assert.IsTrue(File.Exists(Path.Combine(source, file.Path)));
        }
        Assert.IsFalse(File.Exists(Path.Combine(copy, "other.txt")));
        var setup = new ModelSetup(new ModelStore(source, model));
        await setup.ChangeFolder(Custom);
        Assert.AreEqual(Custom, setup.Folder);
        Assert.AreEqual(new ModelSetup.Phase.NeedsDownload(Damaged: true), setup.Current);
        Assert.IsNull(setup.Models, "The copied test files must not bypass verification.");
    }

    [TestMethod]
    public async Task ExistingRevisionIsNotOverwritten()
    {
        var card = ModelStore.Ketab;
        string existing = Path.Combine(Custom, card.Folder, card.Revision[..7]);
        Directory.CreateDirectory(existing);
        string local = Path.Combine(existing, "keep.txt");
        File.WriteAllText(local, "keep");
        await Folders.Select(Custom, [new InstalledModels(card.Model, "unused")]);
        Assert.AreEqual("keep", File.ReadAllText(local));
    }

    [TestMethod]
    public async Task InvalidPathsDoNotReplaceTheLastChoice()
    {
        await Folders.Select(Custom, []);
        await Assert.ThrowsAsync<ArgumentException>(() => Folders.Select("relative", []));
        string occupied = Path.Combine(root, "occupied");
        File.WriteAllText(occupied, "keep");
        await Assert.ThrowsAsync<IOException>(() => Folders.Select(occupied, []));
        Assert.AreEqual(Custom, Folders.Load());
        Assert.AreEqual("keep", File.ReadAllText(occupied));
    }

    [TestMethod]
    public void RepairReplacesModelFilesAndPreservesUnrelatedFiles()
    {
        var store = new ModelStore(Custom, ReadingModel.Ketab);
        string revision = Path.Combine(Custom, store.Card.Folder, store.Card.Revision[..7]);
        Directory.CreateDirectory(Path.Combine(revision, "models"));
        File.WriteAllText(Path.Combine(revision, "models", "v9.onnx"), "old");
        string notes = Path.Combine(revision, "notes.txt");
        File.WriteAllText(notes, "keep");
        string staging = Path.Combine(Custom, ".download");
        foreach (var file in store.Card.Files)
        {
            string path = Path.Combine(staging, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "new");
        }
        store.InstallVerifiedFiles(staging);
        foreach (var file in store.Card.Files)
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(revision, file.Path)));
        Assert.AreEqual("keep", File.ReadAllText(notes));
    }

    [TestMethod]
    public void RemoveLeavesUnrelatedFilesInTheSelectedFolder()
    {
        var store = new ModelStore(Custom, ReadingModel.Ketab);
        string revision = Path.Combine(Custom, store.Card.Folder, store.Card.Revision[..7]);
        Directory.CreateDirectory(Path.Combine(revision, "models"));
        string reader = Path.Combine(revision, "models", "v9.onnx");
        string notes = Path.Combine(revision, "notes.txt");
        File.WriteAllText(reader, "model");
        File.WriteAllText(notes, "keep");
        store.Remove();
        Assert.IsFalse(File.Exists(reader));
        Assert.AreEqual("keep", File.ReadAllText(notes));
    }

    [TestMethod]
    public async Task IncompleteSourceLeavesNoPartialRevisionAndKeepsPreviousChoice()
    {
        await Folders.Select(Custom, []);
        string other = Path.Combine(root, "Other");
        Directory.CreateDirectory(Path.Combine(root, "models"));
        File.WriteAllText(Path.Combine(root, "models", "v9.onnx"), "first file only");
        await Assert.ThrowsAsync<IOException>(() =>
            Folders.Select(other, [new InstalledModels(ReadingModel.Ketab, root)]));
        Assert.AreEqual(Custom, Folders.Load());
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(other).ToArray());
    }
}
