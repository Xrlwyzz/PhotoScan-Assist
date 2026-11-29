using System.Text.Json;
using System.Windows;

namespace PhotoScan;

public partial class App : Application
{
    internal const string DisplayName = "PhotoScan Assist";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--prueflauf", var input, var result])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = await VerifyAsync(input, result);
            Shutdown(code);
            return;
        }

        var options = AppOptions.Load();
        L.Select(options.Language);
        if (e.Args is ["--check-ollama"] or ["--prepare-ocr"] or ["--prepare-ocr-quiet"])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await OcrSetup.RunAsync(e.Args[0]));
            return;
        }

        SessionStore? session = null;
        try
        {
            session = new SessionStore();
            var previous = session.Read();
            var window = new MainWindow(new AppServices(), options, e.Args, session, previous);
            MainWindow = window;
            window.Show();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            session?.Dispose();
            MessageBox.Show(L.Format("Der Arbeitsstand konnte nicht geöffnet werden.{0}{1}", Environment.NewLine + Environment.NewLine, error.Message),
                DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
        }
    }

    private static async Task<int> VerifyAsync(string input, string result)
    {
        Directory.CreateDirectory(result);
        string log = Path.Combine(result, "prueflauf.jsonl");
        await using var services = new AppServices();
        void Record(object record) => File.AppendAllText(log, JsonSerializer.Serialize(record) + Environment.NewLine);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        try
        {
            try
            {
                var devices = await services.Scanner.DevicesAsync(stop.Token);
                Record(new { scanners = devices.Select(choice => choice.Label) });
            }
            catch (Exception exception) { Record(new { scannerError = exception.ToString() }); }
            var batches = await Task.Run(() => Imports.Read(input, false, ImportMode.Auto, stop.Token), stop.Token);
            var photos = batches.SelectMany(batch => batch.Photos).ToArray();
            Record(new { count = photos.Length, pairs = photos.Count(photo => photo.HasBack) });
            foreach (Photo photo in photos)
            {
                var rotation = await Task.Run(() => services.Orientation.Read(photo.Front), stop.Token);
                StampResult? stamp = photo.Back is not null
                    ? await Task.Run(() => services.Stamps.ReadAsync(photo.Back, DateTime.Today.Year % 100, null, stop.Token), stop.Token) : null;
                var metadata = await services.Exif.ReadAsync(photo.Front, stop.Token);
                photo.PopulateMetadata(metadata);
                photo.SetRotation(rotation.Angle, false);
                if (stamp is not null) photo.SetStamp(stamp, true);
                Record(new { file = photo.Name, angle = rotation.Angle, date = photo.Date, print = photo.Backprint, crop = photo.HasStamp });
            }
            if (photos.Length > 0)
            {
                Photo sample = photos[0];
                sample.Date = "1999-06";
                sample.Title = "EXIF-Prüfung";
                sample.Description = "Zeile 1\nZeile 2 mit Umlaut ö";
                sample.Keywords = "Test, PhotoScan";
                string exported = await services.Exporter.SaveAsync(ExportPhoto.From(sample), result, Exporter.NextNumber(Exporter.ExistingNames(result)), stop.Token);
                string exportedAgain = await services.Exporter.SaveAsync(ExportPhoto.From(sample), result, 1, stop.Token);
                var readback = await services.Exif.ReadAsync(exported, stop.Token);
                using var output = BitmapTools.Load(exported, out ushort orientation);
                Record(new { export = Path.GetFileName(exported), collision = Path.GetFileName(exportedAgain),
                    date = readback.Date?.ToString(), readback.Title, readback.Description, readback.Keywords,
                    orientation, output.Width, output.Height });
                if (readback.Date?.ToString() != "1999-06" || readback.Title != sample.Title ||
                    readback.Description.ReplaceLineEndings("\n") != sample.Description || readback.Keywords != sample.Keywords ||
                    exported == exportedAgain || orientation != 1)
                    throw new InvalidDataException("Exportprüfung lieferte unerwartete Metadaten.");
                sample.Date = "2000-09-01";
                string complete = await services.Exporter.SaveAsync(ExportPhoto.From(sample), result, Exporter.NextNumber(Exporter.ExistingNames(result)), stop.Token);
                var completeReadback = await services.Exif.ReadAsync(complete, stop.Token);
                Record(new { fullDateExport = Path.GetFileName(complete), completeReadback.ExifTime });
                if (completeReadback.ExifTime is null || !completeReadback.ExifTime.StartsWith("2000:09:01", StringComparison.Ordinal))
                    throw new InvalidDataException("Das vollständige EXIF-Aufnahmedatum wurde nicht zurückgelesen.");
            }
            Record(new { complete = true });
            return 0;
        }
        catch (Exception error)
        {
            Record(new { error = error.ToString() });
            return 1;
        }
    }
}

internal sealed class AppServices : IAsyncDisposable
{
    private readonly Lazy<Scanning> _scanner;
    public string Scratch { get; }
    public Scanning Scanner => _scanner.Value;
    public OrientationService Orientation { get; } = new();
    public OllamaService Ollama { get; } = new();
    public StampReader Stamps { get; }
    public ExifService Exif { get; }
    public Exporter Exporter { get; }

    public AppServices()
    {
        Scratch = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"PhotoScan-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(Scratch);
        _scanner = new Lazy<Scanning>(() => new Scanning(Scratch));
        Stamps = new StampReader(Ollama);
        Exif = new ExifService(Scratch);
        Exporter = new Exporter(Exif);
    }

    public async ValueTask DisposeAsync()
    {
        try { await Ollama.DisposeAsync(); }
        finally
        {
            Orientation.Dispose();
            if (_scanner.IsValueCreated) Scanner.Dispose();
            try
            {
                if (Path.GetDirectoryName(Scratch) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
                    Directory.Exists(Scratch) && !File.GetAttributes(Scratch).HasFlag(FileAttributes.ReparsePoint))
                    Directory.Delete(Scratch, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
