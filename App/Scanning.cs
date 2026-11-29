using NAPS2.Images;
using NAPS2.Images.Wpf;
using NAPS2.Scan;

namespace FotoStapel;

internal sealed record ScannerChoice(ScanDevice Device, TwainDsm Manager)
{
    public string Label => Device.Name;
}

internal sealed record SavedScanner(string Id, string Name, TwainDsm Manager)
{
    public ScannerChoice ToChoice() => new(new ScanDevice(Driver.Twain, Id, Name), Manager);

    public static SavedScanner From(ScannerChoice choice) => new(choice.Device.ID, choice.Label, choice.Manager);
}

internal enum ScanMode { Simplex, Duplex }

internal sealed record ScanOutcome(IReadOnlyList<string> Pages, ScanMode? Mode, Exception? Error, bool Cancelled);

internal sealed class Scanning : IDisposable
{
    private readonly ScanningContext _context = new(new WpfImageContext());
    private readonly ScanController _controller;
    private int _pageNumber;

    public Scanning(string scratch)
    {
        _context.TempFolderPath = scratch;
        _context.SetUpWin32Worker();
        _controller = new ScanController(_context);
    }

    public async Task<IReadOnlyList<ScannerChoice>> DevicesAsync(CancellationToken cancellation)
    {
        var found = new List<ScannerChoice>();
        Exception? error = null;
        foreach (var manager in new[] { TwainDsm.New, TwainDsm.Old, TwainDsm.NewX64 })
        {
            if (manager == TwainDsm.Old && found.Count > 0) continue;
            try
            {
                var options = new ScanOptions { Driver = Driver.Twain, TwainOptions = new TwainOptions { Dsm = manager } };
                await foreach (var device in _controller.GetDevices(options, cancellation))
                {
                    if (!found.Any(item => item.Device.Name.Equals(device.Name, StringComparison.OrdinalIgnoreCase)))
                        found.Add(new ScannerChoice(device, manager));
                }
            }
            catch (Exception failure) when (failure is not OperationCanceledException) { error ??= failure; }
        }
        if (found.Count == 0 && error is not null) throw new InvalidOperationException("Kein TWAIN-Gerät erreichbar.", error);
        return found;
    }

    public async Task<ScanOutcome> CaptureAsync(ScannerChoice device, nint parent, bool native, int dpi, ScanMode directMode, string captureDirectory,
        Action<int> progress, CancellationToken cancellation)
    {
        var options = new ScanOptions
        {
            Device = device.Device, DialogParent = parent, UseNativeUI = native,
            PaperSource = directMode == ScanMode.Duplex ? PaperSource.Duplex : PaperSource.Feeder, Dpi = dpi, BitDepth = BitDepth.Color,
            ExcludeBlankPages = false, MaxQuality = true,
            TwainOptions = new TwainOptions { Dsm = device.Manager, ShowProgress = true }
        };
        var pages = new List<string>();
        DateTime started = DateTime.UtcNow;
        ScanOutcome Complete(Exception? error = null, bool cancelled = false) => new(pages,
            !native ? directMode : pages.Count > 0 ? PanasonicScanMode.Read(device, started) : null, error, cancelled);
        try
        {
            await foreach (var image in _controller.Scan(options, cancellation))
            {
                using (image)
                {
                    string path = Path.Combine(captureDirectory, $"Scan-{++_pageNumber:000000}.png");
                    string draft = Path.Combine(captureDirectory, ".eingang.tmp.png");
                    image.Save(draft);
                    File.Move(draft, path);
                    pages.Add(path);
                    progress(pages.Count);
                }
            }
        }
        catch (OperationCanceledException) { return Complete(cancelled: true); }
        catch (Exception error)
        {
            if (error.GetType().Name is "NoPagesException" or "FeederEmptyException")
                return Complete();
            return Complete(error);
        }
        return Complete(cancelled: cancellation.IsCancellationRequested);
    }

    public static IReadOnlyList<Photo> Pairs(IReadOnlyList<string> pages, bool backFirst = false)
    {
        var photos = new List<Photo>();
        for (int index = 0; index < pages.Count; index += 2)
        {
            if (index + 1 >= pages.Count) photos.Add(new Photo(pages[index], missingBack: true));
            else photos.Add(backFirst ? new Photo(pages[index + 1], pages[index]) : new Photo(pages[index], pages[index + 1]));
        }
        return photos;
    }

    public void Dispose() => _context.Dispose();
}
