using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhotoScan;

internal sealed class ExifService(string scratch)
{
    private readonly Lazy<string> _executable = new(() => PrepareExecutable(scratch));

    private static string PrepareExecutable(string scratch)
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "Tools", "ExifTool");
        if (!File.Exists(Path.Combine(bundled, "exiftool.exe")))
            throw new FileNotFoundException("ExifTool fehlt im Programmordner.");

        // The Perl launcher can run into the Win32 path limit in deeply nested folders.
        if (bundled.Length <= 165) return Path.Combine(bundled, "exiftool.exe");
        string runtime = Path.Combine(scratch, "ExifTool");
        foreach (string source in Directory.EnumerateFiles(bundled, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(runtime, Path.GetRelativePath(bundled, source));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
        }
        return Path.Combine(runtime, "exiftool.exe");
    }

    public async Task<ExistingMetadata> ReadAsync(string path, CancellationToken cancellation)
    {
        var json = await RunAsync([
            "-j", "-EXIF:DateTimeOriginal", "-XMP:DateCreated", "-XMP:Title", "-XMP:Description",
            "-EXIF:ImageDescription", "-EXIF:XPTitle", "-XMP:Subject", "-EXIF:XPKeywords", path
        ], cancellation);
        using var document = JsonDocument.Parse(json);
        var item = document.RootElement[0];
        string Get(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
        string First(params string[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
        string printedDate = Get("DateCreated");
        string exifTime = Get("DateTimeOriginal");
        var date = PhotoDate.FromMetadata(printedDate) ?? PhotoDate.FromMetadata(exifTime);
        string keywords = item.TryGetProperty("Subject", out var subject) && subject.ValueKind == JsonValueKind.Array
            ? string.Join(", ", subject.EnumerateArray().Select(x => x.ToString())) : First(Get("Subject"), Get("XPKeywords"));
        return new ExistingMetadata(date, exifTime, First(Get("Title"), Get("XPTitle")),
            First(Get("Description"), Get("ImageDescription")), keywords.Replace(';', ','));
    }

    public async Task WriteAsync(ExportPhoto photo, string target, bool reencoded, int width, int height,
        CancellationToken cancellation)
    {
        var temporary = new List<string>();
        var arguments = new List<string> { "-overwrite_original" };
        if (reencoded)
        {
            arguments.AddRange(["-tagsFromFile", photo.Front, "-all:all", "-ICC_Profile",
                "-ThumbnailImage=", "-PreviewImage=", "-EXIF:ExifImageWidth=" + width, "-EXIF:ExifImageHeight=" + height]);
        }
        arguments.AddRange(["-EXIF:Orientation#=1", "-XMP-tiff:Orientation#=1"]);

        if (photo.Date is PhotoDate date)
        {
            string iso = date.ToString();
            string exifDate = "";
            if (date.Day is int)
                exifDate = date == photo.OriginalDate && !string.IsNullOrWhiteSpace(photo.OriginalExifTime)
                    ? photo.OriginalExifTime : iso.Replace('-', ':') + " 00:00:00";
            arguments.AddRange(["-EXIF:DateTimeOriginal=" + exifDate, "-XMP:DateCreated=" + iso]);
            if (date != photo.OriginalDate || string.IsNullOrWhiteSpace(photo.OriginalExifTime))
                arguments.AddRange(["-EXIF:OffsetTimeOriginal=", "-EXIF:SubSecTimeOriginal="]);
        }
        else arguments.AddRange(["-EXIF:DateTimeOriginal=", "-EXIF:OffsetTimeOriginal=", "-EXIF:SubSecTimeOriginal=", "-XMP:DateCreated="]);

        void Text(string tag, string value)
        {
            if (value.Length == 0) { arguments.Add("-" + tag + "="); return; }
            string file = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(file, value, new UTF8Encoding(false));
            temporary.Add(file);
            arguments.Add("-" + tag + "<=" + file);
        }

        try
        {
            Text("XMP:Title", photo.Title);
            Text("EXIF:XPTitle", photo.Title);
            Text("XMP:Description", photo.Description);
            Text("EXIF:ImageDescription", photo.Description);
            string[] keys = photo.Keywords.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (keys.Length == 0) arguments.Add("-XMP:Subject=");
            foreach (var key in keys) arguments.Add("-XMP:Subject=" + SingleLine(key));
            arguments.Add("-EXIF:XPKeywords=" + SingleLine(string.Join("; ", keys)));
            if (photo.Date is { Day: null } || !string.IsNullOrWhiteSpace(photo.Backprint))
            {
                var comment = new List<string>();
                if (photo.Date is PhotoDate partial) comment.Add(L.Format("Datumsangabe: {0}", partial));
                if (!string.IsNullOrWhiteSpace(photo.Backprint)) comment.Add(L.Format("Rückseitenaufdruck: {0}", photo.Backprint));
                Text("EXIF:UserComment", string.Join(Environment.NewLine, comment));
            }
            arguments.Add(target);
            await RunAsync(arguments, cancellation);
        }
        finally
        {
            foreach (var file in temporary) File.Delete(file);
        }
    }

    private static string SingleLine(string value) => value.Replace("\r", " ").Replace("\n", " ");

    private async Task<string> RunAsync(IEnumerable<string> arguments, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var utf8 = new UTF8Encoding(false);
        var start = new ProcessStartInfo(_executable.Value)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        };
        start.Environment.Remove("LC_ALL");
        start.Environment.Remove("LC_CTYPE");
        start.Environment.Remove("LANG");
        foreach (var arg in new[] { "-charset", "filename=UTF8", "-charset", "EXIF=UTF8", "-@", "-" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("ExifTool konnte nicht gestartet werden.");
        using var stop = cancellation.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(string.Join("\n", arguments) + "\n");
        process.StandardInput.Close();
        await process.WaitForExitAsync(cancellation);
        string standard = await output;
        string diagnostics = await errors;
        if (process.ExitCode != 0)
            throw new IOException(string.IsNullOrWhiteSpace(diagnostics) ? standard.Trim() : diagnostics.Trim());
        return standard;
    }
}

internal sealed record ExportPhoto(string Front, int Turn, PhotoDate? Date, PhotoDate? OriginalDate,
    string? OriginalExifTime, string Title, string Description, string Keywords, string Backprint, PhotoExportState State,
    string OriginalFileName, string BatchName)
{
    public static ExportPhoto From(Photo photo, string batchName = "")
    {
        if (!PhotoDate.TryParse(photo.Date, out var date))
            throw new FormatException($"Ungültiges Datum bei {photo.Name}. Verwende JJJJ, JJJJ-MM oder JJJJ-MM-TT.");
        return new ExportPhoto(photo.Front, photo.Turn, date, photo.OriginalDate, photo.OriginalExifTime,
            photo.Title, photo.Description, photo.Keywords, photo.Backprint, photo.ExportState(),
            SessionStore.IsCapturedPhoto(photo.Front) ? "" : Path.GetFileNameWithoutExtension(photo.Front), batchName);
    }
}

internal sealed class Exporter(ExifService exif)
{
    public static HashSet<string> ExistingNames(string directory) =>
        Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static long NextNumber(IEnumerable<string> names)
    {
        var matches = names.Where(name => name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFileNameWithoutExtension)
            .Select(name => Regex.Match(name ?? "", @"_(\d+)$"))
            .Where(match => match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(match => long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
        return checked(matches.DefaultIfEmpty().Max() + 1);
    }

    public Task<string> SaveAsync(ExportPhoto photo, string directory, long number, CancellationToken cancellation) =>
        SaveAsync(photo, directory, ExportFileNameTemplate.Default.Reserve(photo, ExistingNames(directory), ref number), cancellation);

    public async Task<string> SaveAsync(ExportPhoto photo, string directory, string fileName, CancellationToken cancellation,
        IReadOnlySet<string>? plannedNames = null)
    {
        string staging = Path.Combine(directory, $".photoscan-{Guid.NewGuid():N}.jpg");
        try
        {
            using var bitmap = BitmapTools.Load(photo.Front, out ushort orientation);
            bool reencode = photo.Turn != 0 || orientation != 1 || !photo.State.Corrections.IsEmpty ||
                Path.GetExtension(photo.Front).ToLowerInvariant() is not (".jpg" or ".jpeg");
            BitmapTools.Rotate(bitmap, photo.Turn);
            using var corrected = photo.State.Corrections.IsEmpty ? null : BitmapTools.Correct(bitmap, photo.State.Corrections);
            var image = corrected ?? bitmap;
            if (reencode) BitmapTools.SaveJpeg(image, staging);
            else File.Copy(photo.Front, staging);
            await exif.WriteAsync(photo, staging, reencode, image.Width, image.Height, cancellation);
            string candidate = fileName;
            long suffix = 1;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                string target = Path.Combine(directory, candidate);
                try
                {
                    File.Move(staging, target, overwrite: false);
                    return target;
                }
                catch (IOException) when (File.Exists(target) || Directory.Exists(target))
                {
                    do { candidate = ExportFileNameTemplate.WithSuffix(fileName, suffix++); }
                    while (plannedNames?.Contains(candidate) == true);
                }
            }
        }
        finally { File.Delete(staging); }
    }
}
