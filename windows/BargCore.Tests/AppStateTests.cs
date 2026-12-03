using BargCore;

namespace BargCore.Tests;

/// The window's state, which the WinUI views only display.
[TestClass]
public sealed class AppStateTests
{
    [TestMethod(DisplayName = "The EPUB goes next to the PDF, numbered when the name is taken")]
    public void OutputNextToPdf()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string pdf = Path.Combine(folder, "کتاب.pdf");
            Assert.AreEqual(Path.Combine(folder, "کتاب.epub"), Conversion.AvailableOutput(pdf));
            File.WriteAllText(Path.Combine(folder, "کتاب.epub"), "");
            Assert.AreEqual(Path.Combine(folder, "کتاب 2.epub"), Conversion.AvailableOutput(pdf));
            File.WriteAllText(Path.Combine(folder, "کتاب 2.epub"), "");
            Assert.AreEqual(Path.Combine(folder, "کتاب 3.epub"), Conversion.AvailableOutput(pdf));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [TestMethod(DisplayName = "Time left appears after a few pages, in steps of five seconds, then whole minutes")]
    public void TimeLeft()
    {
        Assert.IsNull(Run.Remaining(2, 10, TimeSpan.FromSeconds(10)), "too few pages");
        Assert.IsNull(Run.Remaining(3, 10, TimeSpan.FromSeconds(1)), "too soon");
        Assert.IsNull(Run.Remaining(10, 10, TimeSpan.FromSeconds(10)), "done");
        Assert.AreEqual("Almost done", Run.Remaining(5, 10, TimeSpan.FromSeconds(3)));
        Assert.AreEqual("About 15 seconds left", Run.Remaining(3, 10, TimeSpan.FromSeconds(6)));
        Assert.AreEqual("About 1 minute left", Run.Remaining(3, 10, TimeSpan.FromSeconds(30)));
        Assert.AreEqual("About 3 minutes left", Run.Remaining(10, 100, TimeSpan.FromSeconds(20)));
        Assert.AreEqual("About 2 hours left", Run.Remaining(10, 1000, TimeSpan.FromSeconds(70)));
    }

    [TestMethod(DisplayName = "Stages map to the window's steps; spelling is shown only when it's checked")]
    public void Steps()
    {
        var run = new Run("book.pdf", ChecksSpelling: false);
        CollectionAssert.AreEqual(new[] { RunStep.Reading, RunStep.Writing }, run.Steps.ToArray());
        Assert.AreEqual(RunStep.Reading, run.Step);
        Assert.AreEqual("Loading the reading model…", run.Detail(DateTime.UtcNow).Text);

        run = new Run("book.pdf", ChecksSpelling: true) { Stage = new ConversionStage.Recognizing(2, 8) };
        Assert.AreEqual(3, run.Steps.Count);
        var detail = run.Detail(run.StageStarted);
        Assert.AreEqual(("Page 2 of 8", 0.25), (detail.Text, detail.Fraction));
        Assert.IsNull((run with { Stage = new ConversionStage.Recognizing(8, 8) }).Detail(DateTime.UtcNow).Fraction, "markers and Latin lines have no count");
        Assert.AreEqual(RunStep.Reading, (run with { Stage = new ConversionStage.ReadingLatin(1, 4) }).Step);
        Assert.AreEqual(RunStep.Spelling, (run with { Stage = new ConversionStage.CheckingSpelling(0, 8) }).Step);
        Assert.AreEqual(RunStep.Writing, (run with { Stage = new ConversionStage.WritingBook() }).Step);
    }

    [TestMethod(DisplayName = "A PC without the model is asked to download it, and nothing is downloaded before that")]
    public async Task MissingModel()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var setup = new ModelSetup(new ModelStore(folder));
            int changes = 0;
            setup.Changed += () => changes++;
            await setup.Check();
            Assert.AreEqual(new ModelSetup.Phase.NeedsDownload(Damaged: false), setup.Current);
            Assert.IsNull(setup.Models);
            Assert.AreEqual(2, changes, "checking, then needs download");
            Assert.AreEqual(0, Directory.EnumerateFileSystemEntries(folder).Count());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
