using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NAPS2.Scan;

namespace PhotoScan;

public partial class MainWindow : Window
{
    private const uint KeepWindowSize = 0x0001, KeepWindowPosition = 0x0002, KeepKeyboardFocus = 0x0010;

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint window);

    private sealed record AnalysisJob(Photo Photo, AppOptions Options, bool Imported, bool RestoreImages, TaskCompletionSource Completion);
    private readonly AppServices _services;
    private readonly string[] _arguments;
    private readonly ObservableCollection<Batch> _batches = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<AnalysisJob> _queue = Channel.CreateUnbounded<AnalysisJob>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<Photo, Task> _analysis = new();
    private AppOptions _options;
    private string _statusSource = "Bereit";
    private Progress<string>? _modelProgress;
    private Task _analysisWorker = Task.CompletedTask;
    private Task _scannerSearch = Task.CompletedTask;
    private CancellationTokenSource? _operation;
    private Photo? _shown;
    private bool _backShown, _started, _closing, _closeReady, _listing, _updatingScanners;
    private bool _ribbonMeasurePending;
    private bool _skipPhotoDeletePrompt;
    private int _previewVersion, _scanBatches;
    private Point _dragPoint;
    private Photo[]? _dragPhotos;

    internal MainWindow(AppServices services, AppOptions options, string[] arguments, SessionStore session, SessionState? previousSession)
    {
        _services = services;
        _options = options;
        _arguments = arguments;
        _session = session;
        _previousSession = previousSession;
        InitializeComponent();
        LanguageList.SelectedValue = L.Languages.Contains(_options.Language) ? _options.Language : "system";
        BatchList.ItemsSource = _batches;
        InitializeSession();
        ShowBatchesToggle.IsChecked = _options.ShowBatches;
        ShowPhotosToggle.IsChecked = _options.ShowPhotos;
        ShowMetadataToggle.IsChecked = _options.ShowMetadata;
        ShowDateToggle.IsChecked = _options.VisibleMetadata.HasFlag(MetadataFields.Date);
        ShowTitleToggle.IsChecked = _options.VisibleMetadata.HasFlag(MetadataFields.Title);
        ShowDescriptionToggle.IsChecked = _options.VisibleMetadata.HasFlag(MetadataFields.Description);
        ShowKeywordsToggle.IsChecked = _options.VisibleMetadata.HasFlag(MetadataFields.Keywords);
        InitializeWorkspace();
        ApplyViewOptions();
        RestoreScanners();
    }

    private Batch? ActiveBatch => BatchList?.SelectedItem as Batch;
    private Photo? ActivePhoto => PhotoList?.SelectedItem as Photo;
    private ScannerChoice? ActiveScanner => ScannerList?.SelectedItem as ScannerChoice;
    private bool CanUseScanner => !_listing && _options.CachedScanners is not null && ActiveScanner is not null;
    private Photo[] SelectedPhotos => PhotoList.SelectedItems.Cast<Photo>().ToArray();

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_started) return;
        _started = true;
        _modelProgress = new Progress<string>(SetStatus);
        _analysisWorker = Task.Run(() => AnalyzeQueueAsync(_lifetime.Token));
        StartScannerSearch();
        RestoreWorkingSession();
        if (_arguments.Length is 2 or 3 && _arguments[0] == "--import")
            await ImportAsync(_arguments[1], false, _arguments.Length == 3 && _arguments[2] == "--duplex"
                ? ImportMode.Alternating : ImportMode.Auto);
    }

    private void FindScannersClick(object sender, RoutedEventArgs e) => StartScannerSearch();

    private void StartScannerSearch()
    {
        if (_listing || _operation is not null || _closing) return;
        _scannerSearch = FindScannersAsync(_lifetime.Token);
    }

    private void RestoreScanners()
    {
        var cached = _options.CachedScanners;
        // Older settings only contain the TWAIN name. Show it while the first search validates the device.
        if (cached is null && !string.IsNullOrWhiteSpace(_options.ScannerId))
            cached = [new SavedScanner(_options.ScannerId, _options.ScannerId, TwainDsm.New)];
        DisplayScanners((cached ?? []).Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Id) &&
            !string.IsNullOrWhiteSpace(item.Name) && Enum.IsDefined(item.Manager)).Select(item => item.ToChoice()).ToArray());
        RefreshControls();
    }

    private ScannerChoice? DisplayScanners(IReadOnlyList<ScannerChoice> devices)
    {
        string? preferred = ActiveScanner?.Device.ID ?? _options.ScannerId;
        var selected = devices.FirstOrDefault(item => string.Equals(item.Device.ID, preferred, StringComparison.OrdinalIgnoreCase)) ??
            devices.FirstOrDefault(item => item.Label.Contains("Panasonic", StringComparison.OrdinalIgnoreCase)) ??
            devices.FirstOrDefault();
        _updatingScanners = true;
        try
        {
            ScannerList.ItemsSource = devices;
            ScannerList.SelectedItem = selected;
        }
        finally { _updatingScanners = false; }
        return selected;
    }

    private async Task FindScannersAsync(CancellationToken cancellation)
    {
        _listing = true;
        RefreshControls();
        SetStatus("TWAIN-Geräte werden im Hintergrund gesucht …");
        try
        {
            var scanner = _services.Scanner;
            var devices = await Task.Run(() => scanner.DevicesAsync(cancellation), cancellation);
            if (_closing || cancellation.IsCancellationRequested) return;
            var selected = DisplayScanners(devices);
            _options = _options with
            {
                CachedScanners = devices.Select(SavedScanner.From).ToArray(),
                ScannerId = selected?.Device.ID ?? _options.ScannerId
            };
            if (_operation is null) SetStatus(devices.Count > 0 ? $"{devices.Count} TWAIN-Gerät(e) verfügbar." :
                "Kein TWAIN-Gerät gefunden. Der Ordnerimport ist verfügbar.");
            SaveScannerOptions();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_operation is null && !_closing)
                SetStatus("TWAIN-Gerätesuche fehlgeschlagen · " + error.GetBaseException().Message);
        }
        finally { _listing = false; RefreshControls(); }
    }

    private void ScannerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingScanners) return;
        if (ActiveScanner is ScannerChoice scanner && _options.ScannerId != scanner.Device.ID)
        {
            _options = _options with { ScannerId = scanner.Device.ID };
            SaveScannerOptions();
        }
        RefreshControls();
    }

    private void SaveScannerOptions()
    {
        try { _options.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_operation is null) SetStatus("Scanner-Einstellungen konnten nicht gespeichert werden · " + error.Message);
        }
    }

    private async void ScanClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || !CanUseScanner || ActiveScanner is not ScannerChoice scanner) return;
        Batch? destination = ActiveBatch;
        if (destination is not null)
        {
            var choice = Dialogs.PickScanDestination(this, destination.Name);
            if (choice is null) return;
            if (choice == ScanDestination.NewBatch) destination = null;
        }
        bool backFirst = _options.BackFirst;
        await RunOperationAsync("Scan läuft …", async token =>
        {
            var result = await CaptureAsync(scanner, ScanMode.Duplex, token);
            string status = "Der Scanner hat keine Seiten geliefert.";
            if (result.Pages.Count > 0)
            {
                var photos = await GroupScanPagesAsync(result, backFirst);
                if (result.Error is not null && (result.Mode != ScanMode.Simplex || photos.Any(photo => photo.HasBack)))
                    foreach (var photo in photos) photo.UpdateIssue(ReviewIssue.Pairing, true);
                destination ??= AddBatch(L.Format("Scan-Stapel {0}", ++_scanBatches));
                BatchList.SelectedItem = destination;
                AddPhotos(destination, photos, imported: false);
                CommitCapture(result.Pages);
                status = $"{(photos.Count == 1 ? "1 Foto" : $"{photos.Count} Fotos")} zu „{destination.Name}“ hinzugefügt.";
                if (photos.Any(photo => photo.MissingBack)) status = L.Combine(status, "Eine Seite hat kein Gegenstück.");
                if (photos.Any(photo => photo.ScanModeUnclear)) status = L.Combine(status, "Scanart unklar. Seiten einzeln übernommen.");
            }
            if (result.Error is not null)
            {
                Warn(L.Text("Der Scan wurde unterbrochen.") + "\n\n" + L.Display(result.Error.GetBaseException().Message), "TWAIN");
                status = L.Combine("Scan unterbrochen.", status);
            }
            else if (result.Cancelled) status = L.Combine("Scan gestoppt.", status);
            SetStatus(status);
        });
    }

    private async Task<ScanOutcome> CaptureAsync(ScannerChoice scanner, ScanMode directMode, CancellationToken token)
    {
        nint window = new WindowInteropHelper(this).Handle;
        try
        {
            return await _services.Scanner.CaptureAsync(scanner, window, _options.NativeTwain,
                _options.Dpi, directMode, _session.CreateCapture(), count => SetStatus($"{count} Seiten empfangen …"), token);
        }
        finally
        {
            // Let Windows finish processing the TWAIN dialog closing before restoring its owner.
            await Dispatcher.InvokeAsync(() => RestoreAfterScan(window), DispatcherPriority.Background);
        }
    }

    private void RestoreAfterScan(nint window)
    {
        if (_closing || !IsVisible || WindowState == WindowState.Minimized || window == 0 || !IsWindowEnabled(window)) return;
        if (Activate()) return;
        // Bring the window forward without taking keyboard focus if Windows declines activation.
        SetWindowPos(window, 0, 0, 0, 0, 0, KeepWindowSize | KeepWindowPosition | KeepKeyboardFocus);
    }

    private static async Task<IReadOnlyList<Photo>> GroupScanPagesAsync(ScanOutcome result, bool backFirst)
    {
        var mode = result.Mode;
        if (mode is null && result.Pages.Count >= 4 && await Task.Run(() => Imports.LooksAlternating(result.Pages, backFirst)))
            mode = ScanMode.Duplex;
        if (mode == ScanMode.Duplex) return Scanning.Pairs(result.Pages, backFirst);
        bool unclear = mode is null && result.Pages.Count > 1;
        return result.Pages.Select(page => new Photo(page, scanModeUnclear: unclear)).ToArray();
    }

    private void NewBatchClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _closing) return;
        var batch = AddBatch(L.Format("Stapel {0}", ++_scanBatches));
        SetStatus($"„{batch.Name}“ angelegt.");
    }

    private async void ReplaceClick(object sender, RoutedEventArgs e)
    {
        if (!CanUseScanner || ActivePhoto is not Photo previous || ActiveBatch is not Batch batch ||
            ActiveScanner is not ScannerChoice scanner || SelectedPhotos.Length != 1) return;
        bool needsBack = previous.HasBack || previous.MissingBack;
        bool backFirst = _options.BackFirst;
        string mode = L.Text(needsBack ? "Duplex" : "Simplex");
        string driverHint = _options.NativeTwain ? " " + L.Format("Wähle im TWAIN-Dialog {0}.", mode) : "";
        if (!Ask(L.Text("Lege das einzelne Original in den Einzug.") + driverHint + " " + L.Text("Soll das ausgewählte Foto neu gescannt werden?"),
            "Foto neu scannen")) return;
        await RunOperationAsync("Foto wird neu gescannt …", async token =>
        {
            var outcome = await CaptureAsync(scanner, needsBack ? ScanMode.Duplex : ScanMode.Simplex, token);
            if (needsBack && outcome.Mode is null && outcome.Pages.Count == 2 && outcome.Error is null && !outcome.Cancelled)
                outcome = outcome with { Mode = ScanMode.Duplex };
            var received = await GroupScanPagesAsync(outcome, backFirst);
            if (received.Count == 1 && !received[0].MissingBack && (!needsBack || received[0].HasBack) &&
                outcome.Error is null && !outcome.Cancelled)
            {
                var before = batch.Photos.ToArray();
                Photo replacement = received[0];
                replacement.Title = previous.Title;
                replacement.Description = previous.Description;
                replacement.Keywords = previous.Keywords;
                if (previous.DateEdited) replacement.Date = previous.Date;
                int index = batch.Photos.IndexOf(previous);
                batch.Photos[index] = replacement;
                QueuePhoto(replacement, imported: false);
                PhotoList.SelectedItem = replacement;
                RecordPhotoOrder("Foto neu gescannt", batch, before, [previous]);
                CommitCapture(outcome.Pages);
                SetStatus("Foto ersetzt.");
            }
            else
            {
                if (received.Count > 0)
                    AddPhotos(AddBatch(L.Format("Nachscan {0}", ++_scanBatches)), received, imported: false);
                CommitCapture(outcome.Pages);
                string detail = outcome.Error is null ? "" : "\n\n" + L.Display(outcome.Error.GetBaseException().Message);
                string found = received.Count > 0 ? " " + L.Text("Empfangene Seiten liegen in einem eigenen Nachscan-Stapel.") : "";
                Warn(L.Text("Für den Austausch wird ein vollständiger Scan des einzelnen Fotos benötigt.") + found + detail, "Foto neu scannen");
            }
        });
    }

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        var chooser = new OpenFolderDialog { Title = L.Text("Ordner mit Fotos wählen") };
        if (chooser.ShowDialog(this) != true) return;
        if (Dialogs.Import(this, chooser.FolderName) is { } job)
            await ImportAsync(chooser.FolderName, job.Recursive, job.Mode);
    }

    private Batch AddBatch(string name)
    {
        var batch = new Batch(name);
        TrackBatch(batch);
        _batches.Add(batch);
        BatchList.SelectedItem = batch;
        return batch;
    }

    private void AddPhotos(Batch batch, IEnumerable<Photo> photos, bool imported)
    {
        foreach (var photo in photos)
        {
            batch.Photos.Add(photo);
            QueuePhoto(photo, imported);
        }
        if (ActiveBatch == batch && ActivePhoto is null && batch.Photos.Count > 0) PhotoList.SelectedIndex = 0;
        RefreshControls();
    }

    private void QueuePhoto(Photo photo, bool imported, bool restoreImages = false)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _analysis[photo] = source.Task;
        _queue.Writer.TryWrite(new AnalysisJob(photo, _options, imported, restoreImages, source));
    }

    private async Task AnalyzeQueueAsync(CancellationToken cancellation)
    {
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(cancellation))
            {
                try
                {
                    if (job.RestoreImages) await RestorePhotoImagesAsync(job.Photo);
                    else await AnalyzeAsync(job, cancellation);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (Exception error)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        job.Photo.UpdateIssue(ReviewIssue.Source, !File.Exists(job.Photo.Front) || job.Photo.Back is { } back && !File.Exists(back));
                        job.Photo.UpdateIssue(ReviewIssue.ReadError, true);
                        job.Photo.Analysis = "Prüfen · " + error.GetBaseException().Message;
                    });
                }
                finally
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!cancellation.IsCancellationRequested) job.Photo.AnalysisFinished = true;
                        _analysis.Remove(job.Photo);
                    });
                    job.Completion.TrySetResult();
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private async Task AnalyzeAsync(AnalysisJob job, CancellationToken cancellation)
    {
        Photo photo = job.Photo;
        await Dispatcher.InvokeAsync(() => photo.SetProcessingStage(job.Options.AutoOrientation
            ? PhotoProcessingStage.Rotating : PhotoProcessingStage.Preparing));
        var thumbnail = BitmapTools.Preview(photo.Front, 200);
        (int Angle, double Score)? rotation = job.Options.AutoOrientation ? _services.Orientation.Read(photo.Front) : null;
        ExistingMetadata? metadata = null;
        string? metadataWarning = null;
        if (job.Imported)
        {
            await Dispatcher.InvokeAsync(() => photo.SetProcessingStage(PhotoProcessingStage.ReadingMetadata));
            try { metadata = await _services.Exif.ReadAsync(photo.Front, cancellation); }
            catch (Exception error) when (error is not OperationCanceledException) { metadataWarning = "Metadaten konnten nicht eingelesen werden."; }
        }
        await Dispatcher.InvokeAsync(() =>
        {
            photo.SetThumbnail(thumbnail);
            if (metadata is not null) photo.PopulateMetadata(metadata);
            if (rotation is { } orientation)
            {
                if (orientation.Score >= MinimumOrientationConfidence) photo.SetRotation(orientation.Angle, false);
                photo.UpdateIssue(ReviewIssue.Orientation, orientation.Score < MinimumOrientationConfidence);
            }
            photo.UpdateIssue(ReviewIssue.Source, false);
            if (photo.HasBack && job.Options.AutoDate) photo.SetProcessingStage(PhotoProcessingStage.ReadingDate);
            photo.Analysis = photo.HasBack && job.Options.AutoDate ? "Rückseite wird gelesen …" :
                photo.MissingBack ? "Gegenstück fehlt · Zuordnung prüfen" :
                photo.ScanModeUnclear ? "Scanart unklar · Seite einzeln übernommen" : "Bereit zur Kontrolle";
        });
        if (photo.Back is not null && job.Options.AutoDate)
        {
            var stamp = await _services.Stamps.ReadAsync(photo.Back, job.Options.YearPivot, _modelProgress, cancellation);
            await Dispatcher.InvokeAsync(() => ApplyStamp(photo, stamp, replaceDate: !photo.DateEdited && photo.OriginalDate is null));
        }
        await Dispatcher.InvokeAsync(() =>
        {
            if (metadataWarning is not null)
            {
                photo.UpdateIssue(ReviewIssue.ReadError, true);
                photo.Analysis = L.Combine(photo.Analysis, metadataWarning);
            }
            if (string.IsNullOrWhiteSpace(photo.Date)) photo.UpdateIssue(ReviewIssue.Date, true);
            if (rotation is { Score: < MinimumOrientationConfidence })
                photo.Analysis = L.Combine(photo.Analysis, "Ausrichtung bitte prüfen");
        });
    }

    private static void ApplyStamp(Photo photo, StampResult stamp, bool replaceDate)
    {
        photo.SetStamp(stamp, replaceDate);
        bool conflict = stamp.Date is PhotoDate proposed && photo.OriginalDate is PhotoDate existing && proposed != existing;
        photo.UpdateIssue(ReviewIssue.Date, conflict || stamp.Conflicting || stamp.Date is null && photo.OriginalDate is null);
        photo.Analysis = conflict ? "EXIF und Rückseitenaufdruck weichen ab" : stamp.Conflicting ? "Mehrere Datumsangaben"
            : stamp.Date is not null ? "Aufdruck erkannt" : "Kein eindeutiges Datum erkannt";
    }

    private async void CropClick(object sender, RoutedEventArgs e)
    {
        if (ActivePhoto is not Photo photo || photo.Back is not string path) return;
        try
        {
            if (Dialogs.Crop(this, path) is not { } selection) return;
            await ReadStampManuallyAsync(photo, (progress, token) =>
                _services.Stamps.ReadSelectionAsync(path, selection.Angle, selection.Region, _options.YearPivot, progress, token));
        }
        catch (Exception error) { Warn(error.GetBaseException().Message, "Rückseite"); }
    }

    private async void RetryClick(object sender, RoutedEventArgs e)
    {
        if (ActivePhoto is Photo photo) await RecognizeDatesAsync([photo]);
    }

    private async Task ReadStampManuallyAsync(Photo photo, Func<IProgress<string>?, CancellationToken, Task<StampResult>> read)
    {
        await RunOperationAsync("Datumsaufdruck wird lokal gelesen …", async token =>
        {
            var result = await AnalyzePhotoManuallyAsync(photo, PhotoProcessingStage.ReadingDate,
                () => read(_modelProgress, token), token);
            ApplyStamp(photo, result, replaceDate: false);
            if (result.Date is PhotoDate value && value.ToString() != photo.Date &&
                (string.IsNullOrWhiteSpace(photo.Date) || Ask($"Das erkannte Datum ist {value}. Soll es den bisherigen Wert ersetzen?", "Datumsaufdruck")))
                EditPhotos("Datum vom Aufdruck übernommen", [photo], () => photo.Date = value.ToString());
            SetStatus(photo.Analysis);
        });
    }

    private void BatchDateClick(object sender, RoutedEventArgs e)
    {
        if (ActiveBatch is not Batch batch) return;
        string? text = Dialogs.Text(this, "Stapeldatum", "Datum für Fotos ohne Datum (JJJJ, JJJJ-MM oder JJJJ-MM-TT)",
            ActivePhoto?.Date ?? "", value => PhotoDate.TryParse(value, out var date) && date is not null);
        if (text is null || !PhotoDate.TryParse(text, out var date) || date is null) return;
        var blank = batch.Photos.Where(photo => string.IsNullOrWhiteSpace(photo.Date)).ToArray();
        string value = date.Value.ToString();
        EditPhotos("Stapeldatum übernommen", blank, () => { foreach (var photo in blank) photo.Date = value; });
        SetStatus($"Datum für {blank.Length} Foto(s) eingetragen.");
    }

    private void BulkMetadataClick(object sender, RoutedEventArgs e)
    {
        var selection = SelectedPhotos;
        if (_operation is not null || selection.Length == 0 || _options.VisibleMetadata == MetadataFields.None) return;
        if (Dialogs.EditMetadata(this, selection, _options.VisibleMetadata) is not { } edit) return;
        EditPhotos("Metadaten übernommen", selection, () => { foreach (var photo in selection) photo.ApplyMetadata(edit); });
        SetStatus(selection.Length == 1 ? "Metadaten für ein Foto übernommen." :
            $"Metadaten für {selection.Length} Fotos übernommen.");
    }

    private void RenameBatchClick(object sender, RoutedEventArgs e)
    {
        if (ActiveBatch is not Batch batch) return;
        string? name = Dialogs.Text(this, "Stapel umbenennen", "Name", batch.Name, value => value.Length > 0);
        if (name is null || batch.Name == name) return;
        string oldName = batch.Name;
        batch.Name = name;
        RecordHistory("Stapel umbenannt", () => batch.Name = oldName, () => batch.Name = name);
    }

    private void DeleteBatchClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || ActiveBatch is not Batch batch) return;
        int unsaved = batch.Photos.Count(photo => photo.Dirty);
        string details = unsaved == 0 ? "" : "\n\n" + L.Format("Dabei werden die ungespeicherten Daten von {0} Foto(s) verworfen.", unsaved);
        if (!Ask(L.Format("Stapel „{0}“ aus dem Arbeitsstand löschen?", batch.Name) + details, "Stapel löschen")) return;

        int index = _batches.IndexOf(batch);
        _batches.RemoveAt(index);
        if (_batches.Count > 0) BatchList.SelectedIndex = Math.Min(index, _batches.Count - 1);
        RecordHistory("Stapel gelöscht", () => { _batches.Insert(index, batch); BatchList.SelectedItem = batch; }, () => _batches.Remove(batch));
        SetStatus($"Stapel „{batch.Name}“ aus dem Arbeitsstand gelöscht.");
        RefreshControls();
    }

    private async void SaveSelectedClick(object sender, RoutedEventArgs e)
    {
        var selected = SelectedPhotos.ToHashSet();
        await SaveAsync(ActiveBatch?.Photos.Where(selected.Contains).ToArray() ?? []);
    }
    private async void SaveBatchClick(object sender, RoutedEventArgs e) => await SaveAsync(ActiveBatch?.Photos.ToArray() ?? []);

    private void RemoveClick(object sender, RoutedEventArgs e) => RemoveSelectedPhotos();

    private void RemoveSelectedPhotos()
    {
        if (_operation is not null || _closing || ActiveBatch is not Batch batch || SelectedPhotos is not { Length: > 0 } selected) return;
        if (!_skipPhotoDeletePrompt)
        {
            if (Dialogs.ConfirmPhotoDeletion(this, selected) is not bool skip) return;
            _skipPhotoDeletePrompt = skip;
        }
        int index = PhotoList.SelectedIndex;
        var before = batch.Photos.ToArray();
        foreach (var photo in selected) batch.Photos.Remove(photo);
        if (PhotoList.Items.Count > 0) PhotoList.SelectedIndex = Math.Clamp(index, 0, PhotoList.Items.Count - 1);
        RecordPhotoOrder("Fotos gelöscht", batch, before, selected);
        SetStatus(selected.Length == 1 ? "Foto aus dem Stapel gelöscht." : $"{selected.Length} Fotos aus dem Stapel gelöscht.");
        RefreshControls();
    }

    private async Task RunOperationAsync(string status, Func<CancellationToken, Task> execute)
    {
        if (_operation is not null || _closing) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operation = operation;
        SetStatus(status);
        RefreshControls();
        try { await execute(operation.Token); }
        catch (OperationCanceledException) { SetStatus("Vorgang gestoppt."); }
        catch (Exception error)
        {
            SetStatus("Vorgang konnte nicht abgeschlossen werden.");
            Warn(error.GetBaseException().Message, App.DisplayName);
        }
        finally { _operation = null; RefreshControls(); }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => _operation?.Cancel();

    private void OptionsClick(object sender, RoutedEventArgs e)
    {
        var setting = Dialogs.Options(this, _options);
        if (setting is null) return;
        _options = setting;
        SaveOptions();
        RefreshControls();
    }

    private void ViewChanged(object sender, RoutedEventArgs e)
    {
        MetadataFields fields = MetadataFields.None;
        if (ShowDateToggle.IsChecked == true) fields |= MetadataFields.Date;
        if (ShowTitleToggle.IsChecked == true) fields |= MetadataFields.Title;
        if (ShowDescriptionToggle.IsChecked == true) fields |= MetadataFields.Description;
        if (ShowKeywordsToggle.IsChecked == true) fields |= MetadataFields.Keywords;
        _options = _options with
        {
            ShowBatches = ShowBatchesToggle.IsChecked == true,
            ShowPhotos = ShowPhotosToggle.IsChecked == true,
            ShowMetadata = ShowMetadataToggle.IsChecked == true,
            VisibleMetadata = fields
        };
        ApplyViewOptions();
        RefreshControls();
        SaveOptions();
    }

    private void ApplyViewOptions()
    {
        static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        BatchColumn.Visibility = Show(_options.ShowBatches);
        PhotoColumn.Visibility = Show(_options.ShowPhotos);
        MetadataColumn.Visibility = Show(_options.ShowMetadata);
        DateField.Visibility = Show(_options.VisibleMetadata.HasFlag(MetadataFields.Date));
        TitleField.Visibility = Show(_options.VisibleMetadata.HasFlag(MetadataFields.Title));
        DescriptionField.Visibility = Show(_options.VisibleMetadata.HasFlag(MetadataFields.Description));
        KeywordsField.Visibility = Show(_options.VisibleMetadata.HasFlag(MetadataFields.Keywords));
        ArrangeWorkspace();
    }

    private void SaveOptions()
    {
        try { _options.Save(); }
        catch (Exception error) { Warn(error.Message, "Einstellungen speichern"); }
    }

    private void BatchChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PhotoList is null) return;
        SetPhotoView(ActiveBatch);
        if (PhotoList.Items.Count > 0) PhotoList.SelectedIndex = 0;
        RefreshControls();
        ScheduleSessionSave();
        ScheduleReviewRefresh();
    }

    private void BatchRightClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(BatchList, e.OriginalSource as DependencyObject) is not ListBoxItem item) return;
        item.IsSelected = true;
        e.Handled = true;
    }

    private void BatchLeftClick(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? hit = e.OriginalSource as DependencyObject;
        while (hit is Visual && hit != BatchList)
        {
            if (hit is ListBoxItem or ScrollBar) return;
            hit = VisualTreeHelper.GetParent(hit);
        }
        if (hit == BatchList) BatchList.SelectedItem = null;
    }

    private void BatchMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_operation is not null || ActiveBatch is not Batch batch || !IsItemContextMenu(BatchList, e))
        {
            e.Handled = true;
            return;
        }
        SaveBatchMenuItem.IsEnabled = batch.Photos.Count > 0;
        BatchDateMenuItem.IsEnabled = SaveBatchMenuItem.IsEnabled && _options.VisibleMetadata.HasFlag(MetadataFields.Date);
        RecognizeBatchMenu.IsEnabled = batch.Photos.Any(photo => photo.HasBack);
        AlignBatchMenu.IsEnabled = SaveBatchMenuItem.IsEnabled;
    }

    private void PhotoChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MetadataPanel is null) return;
        if (_shown != ActivePhoto)
        {
            if (_shown is not null) _shown.PropertyChanged -= ShownChanged;
            _shown = ActivePhoto;
            if (_shown is not null) _shown.PropertyChanged += ShownChanged;
            _backShown = false;
            if (_shown?.HasBack != true) CompareButton.IsChecked = false;
            MetadataPanel.DataContext = _shown;
            LoadPreview();
        }
        RefreshControls();
        ScheduleSessionSave();
    }

    private void ShownChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Photo.Turn) or nameof(Photo.Corrections) && !_backShown) LoadPreview();
        if (e.PropertyName == nameof(Photo.Stamp)) RefreshOverlay();
        if (e.PropertyName is nameof(Photo.SuggestedDate) or nameof(Photo.OriginalDate) or nameof(Photo.NeedsReview) or nameof(Photo.AnalysisFinished)) RefreshControls();
    }

    private void SideClick(object sender, RoutedEventArgs e)
    {
        if (CompareButton.IsChecked == true) CompareButton.IsChecked = false;
        _backShown = !_backShown;
        LoadPreview();
    }

    private void RefreshOverlay()
    {
        StampImage.Source = ActivePhoto?.Stamp;
        StampOverlay.Visibility = !_backShown && CompareButton.IsChecked != true && StampImage.Source is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TurnLeftClick(object sender, RoutedEventArgs e) => Turn(-90);
    private void TurnRightClick(object sender, RoutedEventArgs e) => Turn(90);
    private void Turn(int angle)
    {
        if (_operation is not null) return;
        var photos = SelectedPhotos;
        EditPhotos("Fotos gedreht", photos, () =>
        {
            foreach (var photo in photos) photo.SetRotation(photo.Turn + angle, manual: true);
        });
    }

    private void DateChanged(object sender, TextChangedEventArgs e) => UpdateDateHint();

    private void UpdateDateHint()
    {
        if (DateHint is null) return;
        bool valid = PhotoDate.TryParse(DateBox.Text, out _);
        DateHint.Text = L.Text(valid ? "JJJJ, JJJJ-MM oder JJJJ-MM-TT" : "Datum prüfen · JJJJ, JJJJ-MM oder JJJJ-MM-TT");
        DateHint.Foreground = valid ? (Brush)FindResource("Muted") : Brushes.Firebrick;
    }

    private void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_started || LanguageList.SelectedValue is not string code || code == _options.Language) return;
        _options = _options with { Language = code };
        L.Select(code);
        foreach (var batch in _batches)
        {
            batch.RefreshLanguage();
            foreach (var photo in batch.Photos) photo.RefreshLanguage();
        }
        UpdateDateHint();
        SetStatus(_statusSource);
        UpdatePreviewLabels();
        UpdateExportSummary();
        ArrangeWorkspace();
        RefreshControls();
        ScheduleReviewRefresh();
        ScheduleRibbonMeasure();
        SaveOptions();
    }

    private async void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsActive || _operation is not null || _closing) return;
        var modifiers = Keyboard.Modifiers;
        var pressed = e.Key == Key.System ? e.SystemKey : e.Key;
        if (modifiers == ModifierKeys.Control && pressed == Key.S && ActiveBatch is { Photos.Count: > 0 } batch)
        {
            e.Handled = true;
            if (!e.IsRepeat) await SaveAsync(batch.Photos.ToArray());
            return;
        }
        if (Keyboard.FocusedElement is TextBoxBase or ComboBox) return;
        if (modifiers == ModifierKeys.Control && pressed is Key.Z or Key.Y)
        {
            e.Handled = true;
            if (pressed == Key.Z) UndoEdit(); else RedoEdit();
            return;
        }
        if (modifiers == ModifierKeys.None && pressed == Key.F8)
        {
            e.Handled = true;
            NextIssue();
            return;
        }
        if (Keyboard.FocusedElement is TabItem or ToggleButton or Thumb || PhotoList.Items.Count == 0) return;
        if (modifiers == ModifierKeys.Alt && pressed is Key.Up or Key.Down && !BatchList.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            MoveSelectedPhotos(pressed == Key.Up ? -1 : 1);
            return;
        }
        if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None && !BatchList.IsKeyboardFocusWithin &&
            PhotoList.SelectedItems.Count > 0)
        {
            e.Handled = true;
            if (!e.IsRepeat) RemoveSelectedPhotos();
            return;
        }
        if (_options.Previous.Matches(e)) Navigate(-1);
        else if (_options.Next.Matches(e)) Navigate(1);
        else if (_options.Clockwise.Matches(e)) Turn(90);
        else if (_options.CounterClockwise.Matches(e)) Turn(-90);
        else return;
        e.Handled = true;
    }

    private void Navigate(int step)
    {
        int position = Math.Clamp(PhotoList.SelectedIndex + step, 0, PhotoList.Items.Count - 1);
        PhotoList.SelectedItems.Clear();
        PhotoList.SelectedIndex = position;
        PhotoList.ScrollIntoView(PhotoList.SelectedItem);
        if (PhotoList.IsVisible) PhotoList.Focus();
    }

    private void PhotoRightClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(PhotoList, e.OriginalSource as DependencyObject) is not ListBoxItem item) return;
        if (!item.IsSelected)
        {
            PhotoList.SelectedItems.Clear();
            item.IsSelected = true;
        }
        e.Handled = true;
    }

    private void PhotoMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_operation is not null || PhotoList.SelectedItems.Count == 0 || !IsItemContextMenu(PhotoList, e))
        {
            e.Handled = true;
            return;
        }
        bool single = PhotoList.SelectedItems.Count == 1;
        MovePhotoUpMenu.IsEnabled = MovePhotoDownMenu.IsEnabled = ReviewFilterButton.IsChecked != true;
        BulkMetadataMenuItem.IsEnabled = _options.VisibleMetadata != MetadataFields.None;
        CropFrontMenu.IsEnabled = StraightenMenu.IsEnabled = AssignBackMenu.IsEnabled = single;
        ResetFrontMenu.IsEnabled = single && ActivePhoto is { Corrections.IsEmpty: false };
        SwapSidesMenu.IsEnabled = SplitPairMenu.IsEnabled = single && ActivePhoto?.HasBack == true;
        RecognizePhotosMenu.IsEnabled = SelectedPhotos.Any(photo => photo.HasBack);
    }

    private static bool IsItemContextMenu(ListBox list, ContextMenuEventArgs e) => e.CursorLeft < 0 ||
        ItemsControl.ContainerFromElement(list, list.InputHitTest(Mouse.GetPosition(list)) as DependencyObject) is ListBoxItem;

    private void PhotoMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragPoint = e.GetPosition(PhotoList);
        var container = ItemsControl.ContainerFromElement(PhotoList, e.OriginalSource as DependencyObject) as ListBoxItem;
        _dragPhotos = container?.Content is Photo picked
            ? container.IsSelected && Keyboard.Modifiers == ModifierKeys.None ? SelectedPhotos : [picked] : null;
    }

    private void PhotoMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _operation is not null || ReviewFilterButton.IsChecked == true || _dragPhotos is not { Length: > 0 } items) return;
        Point current = e.GetPosition(PhotoList);
        if (Math.Abs(current.X - _dragPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragPoint.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragPhotos = null;
        DragDrop.DoDragDrop(PhotoList, new DataObject(typeof(Photo[]), items), DragDropEffects.Move);
    }

    private void PhotoDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(Photo[])) && _operation is null && ReviewFilterButton.IsChecked != true ? DragDropEffects.Move : DragDropEffects.None;
        if (e.Effects == DragDropEffects.Move && VisualTreeHelper.GetChildrenCount(PhotoList) > 0)
        {
            var scroll = FindVisual<ScrollViewer>(PhotoList);
            double y = e.GetPosition(PhotoList).Y;
            if (y < 28) scroll?.LineUp();
            else if (y > PhotoList.ActualHeight - 28) scroll?.LineDown();
        }
        e.Handled = true;
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T hit) return hit;
            if (FindVisual<T>(child) is T found) return found;
        }
        return null;
    }

    private void PhotoDrop(object sender, DragEventArgs e)
    {
        if (_operation is not null || ReviewFilterButton.IsChecked == true || ActiveBatch is not Batch batch ||
            e.Data.GetData(typeof(Photo[])) is not Photo[] entrained) return;
        var before = batch.Photos.ToArray();
        var previousSelection = SelectedPhotos;
        var moving = batch.Photos.Where(entrained.Contains).ToArray();
        if (moving.Length == 0) return;
        var container = ItemsControl.ContainerFromElement(PhotoList, e.OriginalSource as DependencyObject) as ListBoxItem;
        int position = container?.Content is Photo target
            ? batch.Photos.IndexOf(target) + (e.GetPosition(container).Y > container.ActualHeight / 2 ? 1 : 0)
            : batch.Photos.Count;
        if (position < 0) return;
        position -= batch.Photos.Take(position).Count(moving.Contains);
        foreach (var photo in moving) batch.Photos.Remove(photo);
        foreach (var photo in moving) batch.Photos.Insert(position++, photo);
        PhotoList.SelectedItems.Clear();
        foreach (var photo in moving) PhotoList.SelectedItems.Add(photo);
        RecordPhotoOrder("Fotos umsortiert", batch, before, previousSelection);
        e.Handled = true;
    }

    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closeReady) return;
        e.Cancel = true;
        if (_closing) return;
        if (_operation is not null)
        {
            Warn("Ein Vorgang läuft. Warte bis er fertig ist oder drücke Stopp.", App.DisplayName + " schließen");
            return;
        }
        int dirty = _batches.SelectMany(batch => batch.Photos).Count(photo => photo.Dirty);
        var close = dirty > 0 ? Dialogs.PickCloseWorkspace(this, dirty) : CloseWorkspace.Keep;
        if (close is null) return;
        if (close == CloseWorkspace.Keep && !SaveWorkingSession())
        {
            Warn(StatusText.Text, App.DisplayName + " schließen");
            return;
        }
        _closing = true;
        _sessionTimer.Stop();
        _lifetime.Cancel();
        _queue.Writer.TryComplete();
        SetStatus(App.DisplayName + " wird geschlossen …");
        try
        {
            await Task.WhenAll(_analysisWorker, _scannerSearch);
            if (close == CloseWorkspace.Discard) _session.Discard();
            _options.Save();
        }
        catch (Exception error) { Warn(error.GetBaseException().Message, App.DisplayName + " schließen"); }
        finally
        {
            try { await _services.DisposeAsync(); }
            catch (Exception error) { Debug.WriteLine(error); }
            _session.Dispose();
            _lifetime.Dispose();
            _closeReady = true;
            Close();
        }
    }

    private void RibbonLoaded(object sender, RoutedEventArgs e) => ScheduleRibbonMeasure();

    private void RibbonSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) ScheduleRibbonMeasure();
    }

    private void RibbonSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == Ribbon) ScheduleRibbonMeasure();
    }

    private void ScheduleRibbonMeasure()
    {
        if (_ribbonMeasurePending || Ribbon is not { IsLoaded: true }) return;
        _ribbonMeasurePending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _ribbonMeasurePending = false;
            if (Ribbon.ActualWidth <= 0 || Ribbon.SelectedContent is not Border band || band.Child is not FrameworkElement commands) return;
            RibbonDisplay.SetCompact(band, false);
            commands.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double required = commands.DesiredSize.Width + band.Padding.Left + band.Padding.Right +
                band.BorderThickness.Left + band.BorderThickness.Right;
            double workspaceWidth = Workspace.ActualWidth + Workspace.Margin.Left + Workspace.Margin.Right;
            double available = Math.Min(Ribbon.ActualWidth, Math.Min(workspaceWidth > 24 ? workspaceWidth : ActualWidth, ActualWidth - 28));
            RibbonDisplay.SetCompact(band, Math.Ceiling(required) > Math.Floor(available));
        }, DispatcherPriority.Loaded);
    }

    private void RefreshControls()
    {
        if (ScanButton is null || MetadataPanel is null) return;
        bool idle = _operation is null && !_closing;
        var photo = ActivePhoto;
        var batch = ActiveBatch;
        int selected = PhotoList.SelectedItems.Count;
        ScanButton.IsEnabled = idle && CanUseScanner;
        string scanLabel = L.Text(batch is null ? "Scannen" : "Weiter scannen");
        if (!Equals(ScanButton.Content, scanLabel))
        {
            ScanButton.Content = scanLabel;
            ScheduleRibbonMeasure();
        }
        ScanButton.ToolTip = L.Format(_options.NativeTwain
            ? "{0} im Herstellerdialog. Bei Duplex die Leerseitenentfernung ausschalten."
            : "{0} im Duplexmodus mit den Programmeinstellungen.", scanLabel);
        FindButton.IsEnabled = idle && !_listing;
        ScannerList.IsEnabled = idle && ScannerList.HasItems;
        ImportButton.IsEnabled = idle;
        BatchList.IsEnabled = idle;
        PhotoList.IsEnabled = idle;
        CancelButton.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        SaveSelectedButton.IsEnabled = idle && selected > 0;
        SaveBatchButton.IsEnabled = SaveFromStackButton.IsEnabled = idle && batch is { Photos.Count: > 0 };
        BulkMetadataButton.IsEnabled = idle && selected > 0 && _options.VisibleMetadata != MetadataFields.None;
        BatchDateButton.IsEnabled = idle && batch is { Photos.Count: > 0 } && _options.VisibleMetadata.HasFlag(MetadataFields.Date);
        AutoDateToggle.IsEnabled = AutoOrientationToggle.IsEnabled = idle;
        AutoDateToggle.IsChecked = _options.AutoDate;
        AutoOrientationToggle.IsChecked = _options.AutoOrientation;
        AlignPhotosButton.IsEnabled = idle && selected > 0;
        RecognizePhotosButton.IsEnabled = idle && SelectedPhotos.Any(item => item.HasBack);
        AlignBatchButton.IsEnabled = idle && batch is { Photos.Count: > 0 };
        RecognizeBatchButton.IsEnabled = idle && batch?.Photos.Any(item => item.HasBack) == true;
        RemoveButton.IsEnabled = idle && selected > 0;
        CropFrontButton.IsEnabled = StraightenButton.IsEnabled = idle && selected == 1;
        UndoButton.IsEnabled = idle && _undo.Count > 0;
        RedoButton.IsEnabled = idle && _redo.Count > 0;
        ReviewFilterButton.IsEnabled = idle && batch is not null;
        NextIssueButton.IsEnabled = idle && batch?.Photos.Any(item => item.NeedsReview) == true;
        MarkReviewedButton.IsEnabled = idle && SelectedPhotos.Any(item => item.CanConfirmReview);
        AssignBackButton.IsEnabled = idle && selected == 1;
        SwapSidesButton.IsEnabled = SplitPairButton.IsEnabled = idle && selected == 1 && photo?.HasBack == true;
        ReplaceButton.IsEnabled = idle && selected == 1 && CanUseScanner;
        NewBatchButton.IsEnabled = idle;
        RenameBatchButton.IsEnabled = DeleteBatchButton.IsEnabled = idle && batch is not null;
        SideButton.IsEnabled = photo?.HasBack == true;
        CompareButton.IsEnabled = photo?.HasBack == true;
        ZoomButton.IsEnabled = photo is not null;
        UseExifButton.IsEnabled = idle && photo?.OriginalDate is not null;
        UseStampButton.IsEnabled = idle && photo?.SuggestedDate is not null;
        MetadataPanel.IsEnabled = idle && photo is not null;
        CropButton.IsEnabled = photo?.HasBack == true && idle;
        RetryButton.IsEnabled = photo?.HasBack == true && idle;
        TurnLeftButton.IsEnabled = TurnRightButton.IsEnabled = idle && selected > 0;
        SelectionCount.Text = selected > 0 ? L.Format("{0} markiert", selected) : "";
        ShortcutHint.Text = L.Format("{0} / {1} wechseln    {2} / {3} drehen",
            _options.Previous, _options.Next, _options.Clockwise, _options.CounterClockwise);
    }

    private void SetStatus(string status)
    {
        _statusSource = status;
        if (StatusText is not null) StatusText.Text = L.Display(status);
    }
    private bool Ask(string text, string title) => Dialogs.Confirm(this, text, title);
    private void Warn(string text, string title) => Dialogs.ShowWarning(this, text, title);
}
