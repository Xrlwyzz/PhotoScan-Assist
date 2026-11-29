using System.Windows;

namespace FotoStapel;

public partial class MainWindow
{
    private string _lastExportFolder = "";
    private string _lastExportSummary = "";
    private Photo[] _lastExportFailures = [];
    private string[] _lastExportDetails = [];

    private async Task SaveAsync(Photo[] photos)
    {
        if (_operation is not null || _closing || photos.Length == 0) return;
        if (Dialogs.ReviewExport(this, photos, _options.ExportFolder) is not { } plan) return;
        _options = _options with { ExportFolder = plan.Folder };
        await RunOperationAsync("JPEGs werden exportiert …", async token =>
        {
            int saved = 0, visited = 0, next = 1;
            var failed = new List<Photo>();
            var details = new List<string>();
            foreach (var item in plan.Items)
            {
                if (token.IsCancellationRequested) break;
                int sequence = Math.Max(item.Number, next);
                try
                {
                    string path = await Task.Run(() => _services.Exporter.SaveAsync(item.Snapshot, plan.Folder, sequence, token), token);
                    item.Photo.RecordExport(path, item.Snapshot.State);
                    string written = Path.GetFileNameWithoutExtension(path);
                    if (int.TryParse(written.AsSpan(written.LastIndexOf('_') + 1), out int last)) next = last == int.MaxValue ? last : last + 1;
                    saved++;
                    details.Add($"Gespeichert · {Path.GetFileName(path)}");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    failed.Add(item.Photo);
                    details.Add($"Fehler · {item.Photo.Name} · {error.GetBaseException().Message}");
                }
                SetStatus($"{++visited} von {plan.Items.Length} Fotos verarbeitet");
            }
            int stopped = plan.Items.Length - visited;
            if (stopped > 0)
            {
                failed.AddRange(plan.Items.Skip(visited).Select(item => item.Photo));
                details.Add($"{stopped} Fotos nach Abbruch offen.");
            }
            details.AddRange(plan.Deferred);
            string summary = L.Combine($"{saved} gespeichert · {plan.AlreadySaved} bereits vorhanden · {plan.Deferred.Length} zurückgestellt",
                failed.Count > stopped ? $"{failed.Count - stopped} fehlgeschlagen" : "", stopped > 0 ? $"{stopped} nach Stopp offen" : "");
            SetExportResult(plan.Folder, summary, details.ToArray(), failed.ToArray(), visible: true);
            SaveWorkingSession();
            SaveOptions();
        });
    }

    private void SetExportResult(string folder, string summary, string[] details, Photo[] failures, bool visible)
    {
        _lastExportFolder = folder;
        _lastExportDetails = details;
        _lastExportFailures = failures;
        ExportFolderText.Text = folder;
        ExportFolderText.ToolTip = folder;
        _lastExportSummary = summary;
        UpdateExportSummary();
        RetryExportButton.IsEnabled = failures.Length > 0;
        ExportDetailsButton.IsEnabled = details.Length > 0;
        ExportResultBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateExportSummary()
    {
        ExportSummaryText.Text = L.Display(_lastExportSummary);
        ExportSummaryText.ToolTip = ExportSummaryText.Text;
    }

    private ExportResultState? SnapshotExportResult()
    {
        if (_lastExportFolder.Length == 0) return null;
        var failed = _lastExportFailures.ToHashSet();
        var locations = _batches.SelectMany((batch, batchIndex) => batch.Photos.Select((photo, index) =>
            (photo, location: new PhotoLocation(batchIndex, index)))).Where(entry => failed.Contains(entry.photo))
            .Select(entry => entry.location).ToArray();
        return new ExportResultState(_lastExportFolder, _lastExportSummary, _lastExportDetails,
            locations, ExportResultBar.Visibility == Visibility.Visible);
    }

    private void RestoreExportResult(ExportResultState result)
    {
        var failures = result.Failures.Where(location => location.Batch >= 0 && location.Batch < _batches.Count &&
            location.Photo >= 0 && location.Photo < _batches[location.Batch].Photos.Count)
            .Select(location => _batches[location.Batch].Photos[location.Photo]).ToArray();
        SetExportResult(result.Folder, result.Summary, result.Details, failures, result.Visible);
    }

    private void OpenExportFolderClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(_lastExportFolder) { UseShellExecute = true }); }
        catch (Exception error) { Warn(error.GetBaseException().Message, "Zielordner öffnen"); }
    }

    private async void RetryExportClick(object sender, RoutedEventArgs e)
    {
        var current = _batches.SelectMany(batch => batch.Photos).ToHashSet();
        var ready = _lastExportFailures.Where(current.Contains).ToArray();
        if (ready.Length == 0)
        {
            SetStatus("Die betroffenen Fotos liegen nicht mehr im Arbeitsstand.");
            return;
        }
        await SaveAsync(ready);
    }

    private void ExportDetailsClick(object sender, RoutedEventArgs e) => Dialogs.ExportDetails(this, _lastExportDetails);

    private void DismissExportClick(object sender, RoutedEventArgs e)
    {
        ExportResultBar.Visibility = Visibility.Collapsed;
        ScheduleSessionSave();
    }
}
