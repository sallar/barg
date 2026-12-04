# Barg · برگ

**Turn Persian PDF books into e-books you can actually read.**

![Barg reading a Persian book](docs/images/barg.png)

Barg is a free app for Mac and Windows that converts Persian PDF books,
scanned or digital, into right-to-left EPUB e-books. The text reflows to fit your screen, so you
can read comfortably in Apple Books on a Mac, iPhone or iPad, or on any
e-reader: change the font size, search, highlight and take notes.

## Download

Get the latest version from **[Releases](https://github.com/sallar/barg/releases/latest)**.

### Mac

Download `Barg-<version>-mac.zip`, open it and drag **Barg** to your Applications
folder. You need a Mac with Apple Silicon (M1 or later) and macOS 15 or later.

### Windows

Download the zip for your PC:

- `Barg-<version>-win-x64.zip` for most PCs (Intel or AMD).
- `Barg-<version>-win-arm64.zip` for PCs with an ARM processor, such as
  Snapdragon. Not sure? Open **Settings → System → About** and look at
  *System type*.

Right-click the zip, choose **Extract All…**, and put the folder anywhere you
like, for example in Documents. Then open **Barg.exe** in that folder. Nothing
gets installed. Barg is made for Windows 11; Windows 10 (version 1809 or
later) should work too.

Barg isn't signed yet, so the first time you open it Windows says **"Windows
protected your PC"**. Click **More info**, then **Run anyway**. If Barg says it
needs the Microsoft Visual C++ Redistributable, install it from
[Microsoft](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist)
and open Barg again.

![Barg for Windows reading a Persian book, in dark and light mode](docs/images/barg-windows.png)

## How to use it

1. **Open Barg.** The first time, it asks to download its reading model
   (about 20 MB on a Mac, 47 MB on Windows). This happens only once.
2. **Drop a PDF** onto the window, or click **Choose PDF…**
3. **Wait a moment** while Barg reads each page. On a recent Mac, a 120-page
   book takes about 20 seconds. On Windows it depends more on the PC.
4. **Open the book.** The EPUB is saved next to your PDF. On a Mac, click
   **Open in Books**. On Windows, click **Open EPUB** to open it in your e-book
   app.

On a Mac you can also drop a PDF on Barg's icon in the Dock, or open a PDF
with Barg from Finder.

![Barg checking spelling, in dark and light mode](docs/images/barg-light-dark.png)

## What Barg does

- Reads Persian text with a recognition model made for Persian.
- Fixes common misreadings with a spelling check that works offline.
- Rebuilds paragraphs, chapters and headings, with a table of contents.
- Removes page numbers and running headers.
- Turns footnotes into notes you can tap.
- Reads Latin-script names and titles with the text recognition built into
  macOS or Windows.

## Your books stay on your computer

Everything happens on your computer. Barg never uploads your books. The only
thing it downloads is its reading model, once, and only after you agree.

## What to expect

Barg works best with printed, single-column books. Every book will have a few
mistakes, like a misread word here and there, so keep the original PDF.
Tables, poetry laid out in two columns, handwriting and old manuscripts aren't
supported yet.

## Licence

Barg is free and open source under the [MIT licence](LICENSE).

The reading model, [Bina 0.4 Microscopy](https://huggingface.co/Reza2kn/Bina-0.4-Microscopy)
by Reza2kn, is free for non-commercial use ([CC BY-NC 4.0](https://creativecommons.org/licenses/by-nc/4.0/)).
Barg downloads it from its author when you accept its licence. Credits for
everything Barg uses are in [NOTICE.md](NOTICE.md).

## For developers

Barg is a SwiftUI app with its whole pipeline in a Swift package, a WinUI 3
app for Windows with the same pipeline in C#, and a Python prototype that
serves as their reference. Building, releasing, the architecture
and accuracy measurements are in **[docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)**.
