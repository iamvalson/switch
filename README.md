# Switch

Convert images and documents by dragging them onto a floating orb. No editor, no uploads.

<img src="docs/orb.png" width="280" alt="A small glass orb with coral liquid inside, floating on a desktop"> <img src="docs/ring.png" width="280" alt="The orb opened into a glass ring of formats, with WEBP highlighted">

1. Drag one or more files onto the orb. A ring of formats opens around it.
2. Drop them on the format you want.
3. The converted copy appears next to the original, which is never changed.

## Install

Download the latest `Switch-…-setup.exe` from [Releases](https://github.com/iamvalson/switch/releases).
It installs for your account only and doesn't need an administrator. There is also a portable zip.

Switch needs 64-bit Windows 11, or Windows 10 version 2004 or later. It isn't code-signed yet, so Windows may
show a warning the first time: choose **More info**, then **Run anyway**.

## Formats

| Reads | Saves |
| --- | --- |
| PNG, JPG, WEBP, GIF, BMP, ICO, TIFF, HEIC, AVIF | JPG, PNG, WEBP, ICO, BMP, PDF |
| PDF, also scanned | DOCX, JPG, PNG, TXT |
| Word (DOCX) | PDF, JPG, PNG, TXT |
| Text (TXT) and Markdown (MD) | PDF, JPG, PNG, and DOCX with Word |
| DOC, RTF, ODT | PDF, DOCX, JPG, PNG, TXT, with Word |
| PowerPoint (PPTX, PPT) | PDF, JPG, PNG, with PowerPoint |
| Excel (XLSX, XLS) | PDF, JPG, PNG, with Excel |

- Transparent areas turn white in formats without transparency (JPG, BMP and PDF).
- Animated GIFs stay animated as WEBP. Other formats get the first frame.
- Every page of a TIFF is kept: one PDF, or one image per page.
- If the name is taken, Switch saves `photo (2).jpg`. It never replaces a file.

"With Word" means Microsoft Word has to be installed on the PC. The ring only shows what your PC can do.

- DOCX files are converted by Word if you have it, which keeps the layout exact. Without Word, Switch lays them
  out itself: text, headings, lists, tables and pictures are kept, but fonts, headers and exact positions aren't.
- Pages become `report - page 1.jpg` and so on. More than 10 pages go in a folder of their own.
- PDF to Word doesn't need Word. Text, headings, lists, tables, columns, pictures, headers and footers can be edited
  afterwards. Simple layouts come out nearly the same; complicated ones, such as magazines, less exactly.
- Text on scanned pages is recognised on your PC by Windows, in the languages Windows has text recognition for. Check
  the result: a letter can be misread, and handwriting usually isn't recognised.
- Files with a password can't be converted.

## Using the orb

| To | Do this |
| --- | --- |
| Move it | Drag it |
| Find it | Click **Find orb** in the menu, or open Switch again |
| Show or hide it | Press Win+Shift+O, or click the icon next to the clock |
| Change the shortcut | Right-click the orb and choose **Shortcut** |
| Open the menu | Right-click the orb |

## Privacy

Everything happens on your PC. Switch has no network code, accounts or analytics.

For documents, Switch may start Microsoft Office or Microsoft Edge out of sight. Office opens a temporary copy
with macros turned off. Edge uses an empty temporary profile, never your own, and the page it prints can't load
anything from the internet. The temporary files are deleted afterwards.

To bend what's behind the glass, Switch copies the small patch of screen around the orb. Those pixels stay in
memory and are overwritten by the next copy. Windows needs the orb left out of screenshots and screen sharing
for this to work. If you want it to show up there, turn on **Show in screenshots** in the menu, which also
stops the copying.

## Build it yourself

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet run --project src/Switch.App   # run the app
dotnet test --solution Switch.slnx    # run the tests
./scripts/package.ps1                 # build the installer (needs Inno Setup)
```

| Folder | What's in it |
| --- | --- |
| `src/Switch.Core` | Conversion, ring logic, animation and the glass renderer |
| `src/Switch.App` | The orb window, tray icon, shortcut and screen capture |
| `tests` | Tests for both, including real drag and drop onto the orb |
| `tools/AssetGen` | Draws the icon and the pictures above with the app's own renderer |

## License

[MIT](LICENSE). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for the libraries Switch uses.
