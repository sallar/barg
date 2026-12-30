using BargCore;

namespace BargCore.Tests;

/// How many pages a conversion reads at once, by processors and free memory.
[TestClass]
public sealed class PageConcurrencyTests
{
    const long GB = 1L << 30;

    static int Bina(int processors, double physical, double commit) =>
        PageConcurrency.Pages(ReadingModel.Bina, processors, ((long)(physical * GB), (long)(commit * GB)));

    [TestMethod(DisplayName = "With plenty of memory, half the processors, between two and eight")]
    public void Processors()
    {
        Assert.AreEqual(2, Bina(2, 32, 48));
        Assert.AreEqual(4, Bina(8, 32, 48));
        Assert.AreEqual(8, Bina(16, 32, 48));
        Assert.AreEqual(8, Bina(64, 32, 48));
    }

    [TestMethod(DisplayName = "A PC with many processors and little free memory reads fewer pages at once")]
    public void LittleMemory()
    {
        int four = Bina(16, 4, 8), two = Bina(16, 2, 8);
        Assert.IsTrue(four is > 1 and < 8, $"{four}");
        Assert.IsTrue(two is >= 1 && two < four, $"{two}");
        Assert.AreEqual(four, Bina(16, 8, 4), "the scarcer of memory and commit counts");
        Assert.IsTrue(PageConcurrency.Pages(ReadingModel.Ketab, 16, (3 * GB, 3 * GB)) > Bina(16, 3, 3), "Ketab uses less memory");
    }

    [TestMethod(DisplayName = "Short of physical memory one page still runs; with none left to commit, the reader is told")]
    public void NoMemory()
    {
        Assert.AreEqual(1, Bina(16, 0.2, 8));
        Assert.Throws<InsufficientMemoryException>(() => Bina(16, 0.2, 0.5));
    }
}
