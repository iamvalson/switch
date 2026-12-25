# Third-party notices

Switch is built with these libraries.

| Library | License | Used for |
| --- | --- | --- |
| [Magick.NET](https://github.com/dlemstra/Magick.NET) | Apache 2.0 | Using ImageMagick from C# |
| [ImageMagick](https://imagemagick.org) | [ImageMagick License](https://imagemagick.org/license/) | Reading and writing images |
| [PDFium](https://pdfium.googlesource.com/pdfium/) | Apache 2.0 and BSD 3-Clause | Reading PDF files |
| [pdfium-binaries](https://github.com/bblanchon/pdfium-binaries) | MIT | The ready-made copy of PDFium |
| [Mammoth](https://github.com/mwilliamson/dotnet-mammoth) | BSD 2-Clause | Reading Word documents |
| [Markdig](https://github.com/xoofx/markdig) | BSD 2-Clause | Reading Markdown |
| [.NET and WPF](https://github.com/dotnet/wpf) | MIT | Runtime and user interface |

ImageMagick includes further libraries, such as libjpeg-turbo, libpng, libwebp, libheif and libtiff. Their full
license texts are in `Magick.NET-Notice.txt`, which is installed next to `Switch.exe`.

The licenses of PDFium, Mammoth and Markdig are in the `licenses` folder, which is installed there too. PDFium
includes further libraries, such as FreeType, libjpeg-turbo and OpenJPEG.

Switch can also use Microsoft Office and Microsoft Edge if they are on the PC. They aren't part of Switch.
