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

Download `Barg-<version>-windows-setup.exe` and open it. The same installer
works on Intel, AMD and ARM PCs, and installs Barg just for you, without an
administrator password. Barg is then in the Start menu, and you can remove it
from **Settings → Apps** like any other app. Barg is made for Windows 11;
Windows 10 (version 1809 or later) should work too.

The installer isn't signed yet, so Windows says **"Windows protected your
PC"** when you open it. Click **More info**, then **Run anyway**. If your PC
doesn't have the Microsoft Visual C++ Runtime that Barg needs, the installer
offers to get it from Microsoft, and Windows asks for your permission.

![Barg for Windows reading a Persian book, in dark and light mode](docs/images/barg-windows.png)

### Updates

Barg can tell you when there's a new version and install it for you. It asks
first if it may check automatically, and you can change that in Settings. To
check yourself, choose **Barg → Check for Updates…** on a Mac, or **Settings →
Check for Updates…** on Windows. Barg 0.3 and earlier can't do this, so
download the next version here once.

## How to use it

1. **Open Barg and choose a reading model.** The first time, Barg offers two,
   Bina and Ketab OCR, and downloads the one you choose (20 to 47 MB). This
   happens only once. Each can work better on different books, and you can
   download the other one later in Settings.
2. **Drop a PDF** onto the window, or click **Choose PDF…**
3. **Wait a moment** while Barg reads each page. On a recent Mac, a 120-page
   book takes about 20 seconds. On Windows it depends more on the PC.
4. **Open the book.** The EPUB is saved next to your PDF. On a Mac, click
   **Open in Books**. On Windows, click **Open EPUB** to open it in your e-book
   app.
5. **Save it as text too**, if you like. **Save As…** saves the same book as
   plain text (`.txt`) or Markdown (`.md`), with its headings and footnotes.

On a Mac you can also drop a PDF on Barg's icon in the Dock, or open a PDF
with Barg from Finder.

![Barg checking spelling, in dark and light mode](docs/images/barg-light-dark.png)

## What Barg does

- Reads Persian text with a recognition model made for Persian: Bina or
  Ketab OCR, whichever you choose.
- Fixes common misreadings with a spelling check that works offline.
- Rebuilds paragraphs, chapters and headings, with a table of contents.
- Removes page numbers and running headers.
- Turns footnotes into notes you can tap.
- Saves the book as plain text or Markdown too, when you want to quote, edit or
  search it in other apps.
- Reads Latin-script names and titles with the text recognition built into
  macOS or Windows.
- Fixes more misread words with an online AI service, only if you ask it to
  (see below).

## Your books stay on your computer

Converting a book happens entirely on your computer, and Barg doesn't upload
your books. It only downloads the reading models you choose, once each and
after you agree, and new versions of itself from GitHub. It checks for those by
itself only if you allow it.

There is one exception, and it's off unless you choose it. **Fix with AI…**, on
a finished book, sends that book's text to an AI service you pick, and never
the page images.

## Fix with AI

Every converted book has some misread words. An AI service can find many of
them by reading the sentences. You can use OpenAI, Anthropic, Google Gemini (not
tested yet) or another compatible service.

- **You need your own API key**, and you pay the service directly. Before
  anything is sent, Barg shows the service and, for the models it has tested,
  the estimated cost for that book.
- **Barg checks each change against the page image.** The ones the image
  supports go into your book. The others are only listed as suggestions, for
  you to accept or ignore.
- **You can undo any change**, or all of them. The EPUB and the text you save
  always match what you chose.
- **You can stop and continue later.** Barg saves each page as it's checked and
  each choice you make, so closing the app or a crash doesn't mean paying
  again. At most the few pages being checked at that moment are lost. The
  review, with the book's text, is saved only on your computer until you
  remove it.
- **Your key stays on your computer**, in the macOS Keychain or Windows
  Credential Manager.

What the service does with the text is up to its own policy, which Barg links
to.

## What to expect

Barg works best with printed, single-column books. Every book will have a few
mistakes, like a misread word here and there, so keep the original PDF.
Tables, poetry laid out in two columns, handwriting and old manuscripts aren't
supported yet.

## Licence

Barg is free and open source under the [MIT licence](LICENSE).

Barg can read with either of two models, downloaded from their authors when
you accept the model's licence:

- [Bina 0.4 Microscopy](https://huggingface.co/Reza2kn/Bina-0.4-Microscopy) by
  Reza2kn, free for non-commercial use ([CC BY-NC 4.0](https://creativecommons.org/licenses/by-nc/4.0/)).
- [Ketab OCR](https://github.com/iw4p/ketab-ocr) by iw4p, free for any use
  ([Apache 2.0](https://www.apache.org/licenses/LICENSE-2.0)).

Credits for everything Barg uses are in [NOTICE.md](NOTICE.md).

## For developers

Barg is a SwiftUI app with its whole pipeline in a Swift package, a WinUI 3
app for Windows with the same pipeline in C#, and a Python prototype that
serves as their reference. Building, releasing, the architecture
and accuracy measurements are in **[docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)**.
