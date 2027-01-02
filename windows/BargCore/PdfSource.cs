using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BargCore;

public sealed class PdfException(string message) : Exception(message)
{
    internal static PdfException Changed(string pdf) => new($"“{Path.GetFileName(pdf)}” has changed since it was converted. Convert it again first.");
}

/// A PDF opened with PDFium, the renderer the prototype uses (pypdfium2), so pages come out with the
/// same pixels. PDFium is not thread-safe: every call goes through one process-wide lock.
public sealed unsafe partial class PdfSource : IDisposable
{
    static readonly Lock Pdfium = new();
    static bool initialized;

    readonly IntPtr document;
    readonly FileStream file;
    readonly GCHandle fileHandle;
    readonly FileAccess* access;
    public int PageCount { get; }

    public PdfSource(string path)
    {
        string name = Path.GetFileName(path);
        try { file = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new PdfException($"“{name}” couldn’t be opened."); }
        fileHandle = GCHandle.Alloc(file);
        // PDFium keeps the pointer for the document's lifetime, so it lives outside the managed heap.
        access = (FileAccess*)NativeMemory.Alloc((nuint)sizeof(FileAccess));
        *access = new FileAccess { Length = new CULong((nuint)file.Length), GetBlock = &GetBlock, Parameter = GCHandle.ToIntPtr(fileHandle) };
        lock (Pdfium)
        {
            if (!initialized) { Native.FPDF_InitLibrary(); initialized = true; }
            document = Native.FPDF_LoadCustomDocument(access, null);
            if (document == IntPtr.Zero)
            {
                ulong error = Native.FPDF_GetLastError().Value;
                Release();
                throw new PdfException(error == 4 ? $"“{name}” is password-protected." : $"“{name}” isn’t a PDF that can be opened.");
            }
            PageCount = Native.FPDF_GetPageCount(document);
        }
        if (PageCount == 0)
        {
            Dispose();
            throw new PdfException($"“{name}” has no pages.");
        }
    }

    /// Renders page `index` (0-based) on white at `dpi`, as pypdfium2's `render(scale=dpi / 72)` does:
    /// whole pixels rounded up, the page's own rotation, annotations drawn, no forms.
    public PageImage Render(int index, double dpi)
    {
        lock (Pdfium)
        {
            var page = Native.FPDF_LoadPage(document, index);
            if (page == IntPtr.Zero) throw new PdfException($"Page {index + 1} couldn’t be read.");
            try
            {
                double scale = dpi / 72;
                int width = Math.Max(1, (int)Math.Ceiling(Native.FPDF_GetPageWidthF(page) * scale));
                int height = Math.Max(1, (int)Math.Ceiling(Native.FPDF_GetPageHeightF(page) * scale));
                var bitmap = Native.FPDFBitmap_CreateEx(width, height, 2 /* BGR */, IntPtr.Zero, 0);
                if (bitmap == IntPtr.Zero) throw new OutOfMemoryException($"Page {index + 1} is too large to render.");
                try
                {
                    Native.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFF_FFFF);
                    Native.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, 0x01 /* FPDF_ANNOT */);
                    byte* pixels = (byte*)Native.FPDFBitmap_GetBuffer(bitmap);
                    int stride = Native.FPDFBitmap_GetStride(bitmap);
                    var rgb = new byte[width * height * 3];
                    for (int y = 0; y < height; y++)
                    {
                        byte* row = pixels + (long)y * stride;
                        for (int x = 0, d = 3 * y * width; x < width; x++, d += 3)
                        {
                            rgb[d] = row[3 * x + 2]; rgb[d + 1] = row[3 * x + 1]; rgb[d + 2] = row[3 * x];
                        }
                    }
                    return new PageImage(width, height, rgb);
                }
                finally { Native.FPDFBitmap_Destroy(bitmap); }
            }
            finally { Native.FPDF_ClosePage(page); }
        }
    }

    /// Page `index` as PNG data, for the book cover.
    public byte[] Png(int index, double dpi) => Render(index, dpi).EncodePng();

    public void Dispose()
    {
        lock (Pdfium) Native.FPDF_CloseDocument(document);
        Release();
    }

    void Release()
    {
        NativeMemory.Free(access);
        fileHandle.Free();
        file.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int GetBlock(IntPtr parameter, CULong position, byte* buffer, CULong size)
    {
        try
        {
            var stream = (FileStream)GCHandle.FromIntPtr(parameter).Target!;
            stream.Position = (long)position.Value;
            stream.ReadExactly(new Span<byte>(buffer, checked((int)size.Value)));
            return 1;
        }
        catch { return 0; }  // PDFium reports the read as failed
    }

    /// FPDF_FILEACCESS. `unsigned long` is 32 bits on Windows and 64 on macOS: CULong follows the platform.
    [StructLayout(LayoutKind.Sequential)]
    struct FileAccess
    {
        public CULong Length;
        public delegate* unmanaged[Cdecl]<IntPtr, CULong, byte*, CULong, int> GetBlock;
        public IntPtr Parameter;
    }

    static partial class Native
    {
        const string Library = "pdfium";

        [LibraryImport(Library)] public static partial void FPDF_InitLibrary();
        [LibraryImport(Library)] public static partial IntPtr FPDF_LoadCustomDocument(FileAccess* access, byte* password);
        [LibraryImport(Library)] public static partial CULong FPDF_GetLastError();
        [LibraryImport(Library)] public static partial int FPDF_GetPageCount(IntPtr document);
        [LibraryImport(Library)] public static partial void FPDF_CloseDocument(IntPtr document);
        [LibraryImport(Library)] public static partial IntPtr FPDF_LoadPage(IntPtr document, int index);
        [LibraryImport(Library)] public static partial void FPDF_ClosePage(IntPtr page);
        [LibraryImport(Library)] public static partial float FPDF_GetPageWidthF(IntPtr page);
        [LibraryImport(Library)] public static partial float FPDF_GetPageHeightF(IntPtr page);
        [LibraryImport(Library)] public static partial IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr buffer, int stride);
        [LibraryImport(Library)] public static partial int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
        [LibraryImport(Library)] public static partial void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int x, int y, int width, int height, int rotate, int flags);
        [LibraryImport(Library)] public static partial IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);
        [LibraryImport(Library)] public static partial int FPDFBitmap_GetStride(IntPtr bitmap);
        [LibraryImport(Library)] public static partial void FPDFBitmap_Destroy(IntPtr bitmap);
    }
}
