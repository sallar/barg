using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BargCore;

/// How many pages a conversion works on at once: half the processors, but no more than there is
/// free memory for. Running out of memory doesn't always raise an error that can be shown: when an
/// allocation fails inside .NET or a native library, Windows can end the whole process.
static partial class PageConcurrency
{
    const long MB = 1 << 20;
    const long Reserve = 512 * MB;  // left for Windows and other apps

    /// Memory a conversion uses, rounded up from peaks measured on Windows with 200 dpi book pages
    /// (docs/DEVELOPMENT.md): what it takes whatever the number of pages, and what each page adds.
    static (long Fixed, long PerPage) Cost(ReadingModel model) =>
        model == ReadingModel.Ketab ? (500 * MB, 300 * MB) : (800 * MB, 700 * MB);

    /// `memory` is what this process could use in all, including what it already holds.
    internal static int Pages(ReadingModel model, int processors, (long Physical, long Commit) memory)
    {
        var (fixedCost, perPage) = Cost(model);
        // Past the commit limit allocations fail; past physical memory Windows only gets slow, so one page still runs.
        if (memory.Commit < fixedCost + perPage)
            throw new InsufficientMemoryException("There isn’t enough free memory to read this book. Close some other apps and try again.");
        long free = Math.Min(memory.Physical, memory.Commit) - Reserve;
        return (int)Math.Clamp((free - fixedCost) / perPage, 1, Math.Clamp(processors / 2, 2, 8));
    }

    public static int Pages(ReadingModel model) => Pages(model, Environment.ProcessorCount, Memory());

    static (long Physical, long Commit) Memory()
    {
        // Barg runs on Windows; elsewhere (the tests and barg-cli on a Mac) only the processors count.
        if (!OperatingSystem.IsWindows()) return (long.MaxValue, long.MaxValue);
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) return (long.MaxValue, long.MaxValue);
        // A second book reuses what the models kept from the first.
        using var process = Process.GetCurrentProcess();
        return ((long)status.AvailablePhysical + process.WorkingSet64, (long)status.AvailableCommit + process.PrivateMemorySize64);
    }

    /// MEMORYSTATUSEX. The "page file" fields are the commit limit and what is left of it (not counting a job object’s own limit).
    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
