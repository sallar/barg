# Barg · برگ

**Turn Persian PDF books into e-books you can actually read.**

![Barg reading a Persian book](docs/images/barg.png)

Barg is a free Mac app that converts Persian PDF books, scanned or digital,
into right-to-left EPUB e-books. The text reflows to fit your screen, so you
can read comfortably in Apple Books on a Mac, iPhone or iPad, or on any
e-reader: change the font size, search, highlight and take notes.

## Download

Get the latest version from **[Releases](https://github.com/sallar/barg/releases/latest)**.
Open the zip and drag **Barg** to your Applications folder.

You need a Mac with Apple Silicon (M1 or later) and macOS 15 or later.

A Windows version is being tested. It isn't on the Releases page yet; developers
can build it from `windows/` (see [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)).

## How to use it

1. **Open Barg.** The first time, it asks to download its reading model
   (about 20 MB). This happens only once.
2. **Drop a PDF** onto the window, or click **Choose PDF…**
3. **Wait a moment** while Barg reads each page. A 120-page book takes about
   20 seconds.
4. **Click Open in Books.** The EPUB is saved next to your PDF.

You can also drop a PDF on Barg's icon in the Dock, or open a PDF with Barg
from Finder.

![Barg checking spelling, in dark and light mode](docs/images/barg-light-dark.png)

## What Barg does

- Reads Persian text with a recognition model made for Persian.
- Fixes common misreadings with a spelling check that works offline.
- Rebuilds paragraphs, chapters and headings, with a table of contents.
- Removes page numbers and running headers.
- Turns footnotes into notes you can tap.
- Reads Latin-script names and titles with macOS's own text recognition.

## Your books stay on your Mac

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
