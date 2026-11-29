# PhotoScan Assist

PhotoScan Assist is a Windows desktop app for digitizing printed photos. It scans through TWAIN, pairs the front and back of each print, suggests a date from the back, and suggests the orientation of the front. You can review the results, correct pairings and image geometry, edit metadata across a selection, and export JPEGs with date-based filenames.

## Use

Install the Windows TWAIN driver supplied by your scanner manufacturer. Choose simplex or duplex in its scan dialog. When scanning duplex, turn off blank-page removal so blank backs preserve the pairing. You can also import an existing image folder and choose its pairing mode.

Select **Review** to find photos that need attention. Select **Save batch** or press **Ctrl+S** to see the export preview. Your workspace is saved locally. An exported copy is written only when you confirm the JPEG export.

The **Language** dropdown in **Settings** switches between German, English, French, Spanish, and Russian. By default the app follows the Windows display language, with English as a fallback.

## Build on Windows

1. Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).
2. To enable automatic orientation, download `orientation_model_v2_0.9882.onnx` from the [upstream model release](https://github.com/duartebarbosadev/deep-image-orientation-detection/releases/tag/v2) and save it as `vendor/orientation-v2.onnx`.
3. To read and write image metadata, unpack the [ExifTool Windows 64-bit distribution](https://exiftool.org/) into `vendor/exiftool/`. Rename `exiftool(-k).exe` to `exiftool.exe` and keep the adjacent `exiftool_files` folder.
4. For date recognition, install [Ollama for Windows](https://ollama.com/download/windows). The app uses the local [GLM-OCR model](https://ollama.com/library/glm-ocr:q8_0) and downloads it on first use if needed.
5. Run the following from the repository root.

```powershell
dotnet publish App/FotoStapel.csproj -c Release -r win-x64 --self-contained true -o Testversion
.TestversionFotoStapel.exe
```

The app uses NuGet for its .NET dependencies. Personal scans, workspaces, test exports, model weights, and third-party binaries are kept outside the repository.
