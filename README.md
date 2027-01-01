# PhotoScan Assist

PhotoScan Assist is a Windows desktop app for digitizing printed photos. It scans through TWAIN, pairs the front and back of each print, suggests a date from the back, and suggests the orientation of the front using locally installed AI models. You can review the results, correct pairings and image geometry, edit metadata across a selection, and export JPEGs with date-based filenames.

## Install on Windows

Download [PhotoScan-Setup.exe](https://github.com/Xrlwyzz/PhotoScan-Assist/releases/latest/download/PhotoScan-Setup.exe) for Windows 10 22H2 or Windows 11 (x64). The installer includes the .NET 10 Desktop Runtime, the Visual C++ runtime files, ExifTool, and the orientation model. Select local text recognition during setup to install Ollama and download GLM-OCR if either is missing.

The installer requests administrator approval and installs PhotoScan Assist for all users. The default location is `C:\Program Files\PhotoScan`. If you have an older installation under `%LOCALAPPDATA%\Programs\PhotoScan`, uninstall it from Windows Settings before running the new installer to avoid two installations. Uninstalling the old version preserves your workspace and settings.

For a manual installation or to build from source, follow the dependency steps below.

## Use

Install the Windows TWAIN driver supplied by your scanner manufacturer. Choose simplex or duplex in its scan dialog. When scanning duplex, turn off blank-page removal so blank backs preserve the pairing. You can also import an existing image folder and choose its pairing mode.

Drop folders onto the window to create batches, or drop image files to add them to the selected batch. When no batch is selected, PhotoScan Assist asks for a name for the new batch. Use the up and down arrow keys to browse photos and the right and left arrow keys to rotate clockwise or counterclockwise.

Select **Review** to find photos that need attention. Select **Save batch** or press **Ctrl+S** to see the export preview. Your workspace is saved locally. An exported copy is written only when you confirm the JPEG export.

Choose **Settings → File names…** to set the default file name template. The export dialog lets you change it for the current export and previews the resulting names. The default is `{DATE}_{N}`, for example `1999-06_0001.jpg`. When the date is missing, `{DATE}` uses the label for the selected app language. Use **Template help…** to copy variables for date parts, the original file name, the batch, metadata, and sequence numbers. Custom templates with an explicit sequence start at 1 for each export and skip names in use. The default continues its sequence in the destination folder. Name collisions never overwrite existing files.

The **Language** dropdown in **Settings** switches between German, English, French, Spanish, and Russian. By default the app follows the Windows display language, with English as a fallback.

## Manual setup and build on Windows

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
2. To enable automatic orientation, download `orientation_model_v2_0.9882.onnx` from the [upstream model release](https://github.com/duartebarbosadev/deep-image-orientation-detection/releases/tag/v2) and save it as `vendor/orientation-v2.onnx`.
3. To read and write image metadata, unpack the [ExifTool Windows 64-bit distribution](https://exiftool.org/) into `vendor/exiftool/`. Rename `exiftool(-k).exe` to `exiftool.exe` and keep the adjacent `exiftool_files` folder.
4. For automatic orientation, install the [Microsoft Visual C++ Redistributable for x64](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist) if it is absent.
5. For date recognition, install [Ollama for Windows](https://ollama.com/download/windows). The app uses the local [GLM-OCR model](https://ollama.com/library/glm-ocr:q8_0) and downloads it on first use if needed.
6. Run the following from the repository root.

```powershell
dotnet publish App/PhotoScan.csproj -c Release -r win-x64 --self-contained true -o Testversion
.\Testversion\PhotoScan.exe
```

The app uses NuGet for its .NET dependencies. Personal scans, workspaces, test exports, model weights, and third-party binaries are kept outside the repository.

## Build the Windows installer

Install [Inno Setup 7](https://jrsoftware.org/inno-setup/downloads) and complete the build prerequisites above, including the orientation model and ExifTool. The build also uses the [Visual C++ x64 redistributable files](https://learn.microsoft.com/cpp/windows/redistributing-visual-cpp-files) from Visual Studio. Pass their `Microsoft.VC*.CRT` directory with `-VcRuntimeDirectory` if the script cannot locate it. From the repository root, run:

~~~powershell
.\Installer\Build-Installer.ps1
~~~

The setup executable is written to `Installer/out/PhotoScan-Setup.exe`. The app, .NET 10 Desktop Runtime, Visual C++ runtime files, ExifTool, and the orientation model are included. Select local text recognition to let setup check for Ollama, install it if needed, and download GLM-OCR if it is missing. This option requires internet access for missing components.

Windows lists PhotoScan Assist under Installed apps for uninstallation. The workspace, photos, settings, and the separate Ollama installation live outside the program directory.
