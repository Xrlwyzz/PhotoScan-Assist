using System.Windows;

namespace PhotoScan;

public partial class MainWindow
{
    private const double MinimumOrientationConfidence = 0.65;

    private void AutomaticAnalysisChanged(object sender, RoutedEventArgs e)
    {
        _options = _options with { AutoDate = AutoDateToggle.IsChecked == true, AutoOrientation = AutoOrientationToggle.IsChecked == true };
        SaveOptions();
    }

    private async void RecognizePhotosClick(object sender, RoutedEventArgs e) => await RecognizeDatesAsync(SelectedPhotos);
    private async void RecognizeBatchClick(object sender, RoutedEventArgs e) => await RecognizeDatesAsync(ActiveBatch?.Photos.ToArray() ?? []);
    private async void AlignPhotosClick(object sender, RoutedEventArgs e) => await AlignPhotosAsync(SelectedPhotos);
    private async void AlignBatchClick(object sender, RoutedEventArgs e) => await AlignPhotosAsync(ActiveBatch?.Photos.ToArray() ?? []);

    private async Task RecognizeDatesAsync(Photo[] photos)
    {
        var withBacks = photos.Where(photo => photo.HasBack).ToArray();
        int pivot = _options.YearPivot;
        if (withBacks.Length == 1)
        {
            var photo = withBacks[0];
            await ReadStampManuallyAsync(photo, (progress, token) => _services.Stamps.ReadAsync(photo.Back!, pivot, progress, token));
            return;
        }

        var dates = new List<(Photo Photo, PhotoDate Date)>();
        await AnalyzePhotosManuallyAsync(withBacks, PhotoProcessingStage.ReadingDate, async (photo, token) =>
        {
            var stamp = await AnalyzePhotoManuallyAsync(photo, PhotoProcessingStage.ReadingDate,
                () => _services.Stamps.ReadAsync(photo.Back!, pivot, _modelProgress, token), token);
            ApplyStamp(photo, stamp, replaceDate: false);
            if (stamp.Date is PhotoDate date && string.IsNullOrWhiteSpace(photo.Date)) dates.Add((photo, date));
        }, () => EditPhotos("Datum vom Aufdruck übernommen", dates.Select(item => item.Photo).ToArray(), () =>
        {
            foreach (var (photo, date) in dates) photo.Date = date.ToString();
        }));
    }

    private async Task AlignPhotosAsync(Photo[] photos)
    {
        var rotations = new List<(Photo Photo, int Angle)>();
        await AnalyzePhotosManuallyAsync(photos, PhotoProcessingStage.Rotating, async (photo, token) =>
        {
            var (angle, score) = await AnalyzePhotoManuallyAsync(photo, PhotoProcessingStage.Rotating,
                () => Task.FromResult(_services.Orientation.Read(photo.Front)), token);
            photo.UpdateIssue(ReviewIssue.Orientation, score < MinimumOrientationConfidence);
            if (score >= MinimumOrientationConfidence && angle != photo.Turn) rotations.Add((photo, angle));
        }, () => EditPhotos("Fotos automatisch ausgerichtet", rotations.Select(item => item.Photo).ToArray(), () =>
        {
            foreach (var (photo, angle) in rotations) photo.SetRotation(angle, manual: true);
        }));
    }

    private async Task AnalyzePhotosManuallyAsync(Photo[] photos, PhotoProcessingStage stage,
        Func<Photo, CancellationToken, Task> analyze, Action applyChanges)
    {
        if (photos.Length == 0) return;
        bool readingDate = stage == PhotoProcessingStage.ReadingDate;
        string activity = readingDate ? "Datum wird erkannt" : "Automatische Drehung";
        await RunOperationAsync(activity, async token =>
        {
            int missing = 0;
            try
            {
                for (int index = 0; index < photos.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var photo = photos[index];
                    SetStatus(L.Combine(activity, $"Foto {index + 1} von {photos.Length}"));
                    if (File.Exists(readingDate ? photo.Back : photo.Front)) await analyze(photo, token);
                    else
                    {
                        photo.UpdateIssue(ReviewIssue.Source, true);
                        missing++;
                    }
                }
            }
            finally { applyChanges(); }

            string completed = $"{photos.Length - missing} Foto(s) ausgewertet.";
            SetStatus(missing == 0 ? completed : L.Combine(completed, $"Bei {missing} Foto(s) fehlt die Quelldatei."));
        });
    }

    private async Task<T> AnalyzePhotoManuallyAsync<T>(Photo photo, PhotoProcessingStage stage, Func<Task<T>> analyze,
        CancellationToken cancellation)
    {
        if (_analysis.TryGetValue(photo, out var pending)) await pending.WaitAsync(cancellation);
        photo.SetManualProcessingStage(stage);
        try { return await Task.Run(analyze, cancellation); }
        finally { photo.SetManualProcessingStage(null); }
    }
}
