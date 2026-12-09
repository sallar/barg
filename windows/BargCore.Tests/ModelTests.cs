using System.Diagnostics;
using System.Text.Json;
using BargCore;

namespace BargCore.Tests;

/// End to end with a real reading model: opt-in, because it needs the model downloaded and the
/// synthetic book rendered (`fixtures/make_fixture.py`), and it uses a few hundred MB of memory.
///
///     $env:BARG_TEST_PDF = "...\fixtures\out\scanned-hard.pdf"   # Windows: PDFium renders the pages
///     dotnet test BargCore.Tests --filter TestCategory=Model
///
/// Each conversion runs under a memory guard: it is cancelled, and the test fails, if the test
/// process's working set passes `MemoryLimit`.
[TestClass]
public sealed class ModelTests
{
    const long MemoryLimit = 3L << 30;  // 3 GB

    static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [TestMethod(DisplayName = "The synthetic book read with each model gives the prototype's layout")]
    [TestCategory("Model")]
    [DataRow(ReadingModel.Ketab, "scanned-hard.ketab")]
    [DataRow(ReadingModel.Bina, "scanned-hard")]
    public async Task ConvertsLikeThePrototype(ReadingModel model, string fixture)
    {
        if (Environment.GetEnvironmentVariable("BARG_TEST_PDF") is not { Length: > 0 } pdf || !File.Exists(pdf))
        {
            Assert.Inconclusive("Set BARG_TEST_PDF to the synthetic book (fixtures/out/scanned-hard.pdf).");
            return;
        }
        var (status, models) = await new ModelStore(model).Status();
        if (status != ModelStatus.Ready)
        {
            Assert.Inconclusive($"{ModelStore.CardFor(model).Name} isn’t installed (barg-cli install-model).");
            return;
        }

        string folder = Directory.CreateTempSubdirectory().FullName;
        using var cancellation = new CancellationTokenSource();
        long peak = 0;
        using var guard = new Timer(_ =>
        {
            using var process = Process.GetCurrentProcess();
            peak = Math.Max(peak, process.WorkingSet64);
            if (peak > MemoryLimit) cancellation.Cancel();
        }, null, 0, 200);
        try
        {
            using var converter = new Converter(models!);
            var result = await converter.Convert(pdf, Path.Combine(folder, "book.epub"), new ConversionOptions(), _ => { }, cancellation.Token);
            var expected = JsonSerializer.Deserialize<List<BargJson.LayoutEntry>>(File.ReadAllBytes(Fixture($"{fixture}.layout.json")), BargJson.Options)!;
            CollectionAssert.AreEqual(expected, BargJson.Layout(result.Blocks));
        }
        catch (DllNotFoundException)
        {
            Assert.Inconclusive("PDFium isn’t available for this target (it ships with the Windows build).");
        }
        catch (OperationCanceledException) when (peak > MemoryLimit)
        {
            Assert.Fail($"Stopped: the working set passed {MemoryLimit >> 20} MB.");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
