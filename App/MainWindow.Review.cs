using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace FotoStapel;

public partial class MainWindow
{
    private ICollectionView? _photoView;

    private void SetPhotoView(Batch? batch)
    {
        _photoView = batch is null ? null : CollectionViewSource.GetDefaultView(batch.Photos);
        PhotoList.ItemsSource = _photoView;
        ApplyReviewFilter();
    }

    private void ReviewFilterClick(object sender, RoutedEventArgs e) => ApplyReviewFilter();

    private void ApplyReviewFilter()
    {
        if (_photoView is null) return;
        bool enabled = ReviewFilterButton.IsChecked == true;
        _photoView.Filter = enabled ? item => item is Photo { NeedsReview: true } : null;
        if (ActivePhoto is null && PhotoList.Items.Count > 0) PhotoList.SelectedIndex = 0;
        RefreshControls();
    }

    private void ScheduleReviewRefresh()
    {
        if (_reviewRefreshPending || !_started || _closing) return;
        _reviewRefreshPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _reviewRefreshPending = false;
            if (_closing) return;
            var photos = ActiveBatch?.Photos;
            int count = photos?.Count ?? 0;
            int issues = photos?.Count(photo => photo.NeedsReview) ?? 0;
            ReviewProgressText.Text = count > 0 ? L.Format("{0} von {1} ausgewertet · {2} prüfen",
                photos!.Count(photo => photo.AnalysisFinished), count, issues) : "";
            NextIssueButton.IsEnabled = issues != 0 && _operation is null;
            if (ReviewFilterButton.IsChecked == true && _photoView is not null)
            {
                var selection = SelectedPhotos;
                _photoView.Refresh();
                SelectPhotos(selection);
            }
        }, DispatcherPriority.Background);
    }

    private void NextIssueClick(object sender, RoutedEventArgs e) => NextIssue();

    private void NextIssue()
    {
        var items = PhotoList.Items.Cast<Photo>().ToArray();
        int start = PhotoList.SelectedIndex;
        for (int offset = 1; offset <= items.Length; offset++)
        {
            int index = (start + offset) % items.Length;
            if (!items[index].NeedsReview) continue;
            SelectPhotos([items[index]]);
            if (PhotoList.IsVisible) PhotoList.Focus();
            return;
        }
        SetStatus("Keine weiteren Auffälligkeiten in diesem Stapel.");
    }

    private void MarkReviewedClick(object sender, RoutedEventArgs e)
    {
        var photos = SelectedPhotos.Where(photo => photo.CanConfirmReview).ToArray();
        if (photos.Length == 0 || _operation is not null) return;
        EditPhotos("Prüfung bestätigt", photos, () =>
        {
            foreach (var photo in photos) photo.SetReviewed(true);
        });
    }

    private void UseExifDateClick(object sender, RoutedEventArgs e)
    {
        if (ActivePhoto is { OriginalDate: PhotoDate date } photo)
            EditPhotos("EXIF-Datum übernommen", [photo], () => photo.Date = date.ToString());
    }

    private void UseStampDateClick(object sender, RoutedEventArgs e)
    {
        if (ActivePhoto is { SuggestedDate: PhotoDate date } photo)
            EditPhotos("Datum vom Aufdruck übernommen", [photo], () => photo.Date = date.ToString());
    }

    private async Task RestorePhotoImagesAsync(Photo photo)
    {
        if (!File.Exists(photo.Front)) throw new FileNotFoundException("Die Vorderseite fehlt.", photo.Front);
        var thumbnail = BitmapTools.Preview(photo.Front, 200);
        var stamp = photo.Back is { } back && File.Exists(back) && photo.StampRegion is { } region
            ? BitmapTools.StampPreview(back, region) : null;
        await Dispatcher.InvokeAsync(() =>
        {
            photo.SetThumbnail(thumbnail);
            if (stamp is not null) photo.SetStampImage(stamp);
            bool sourceMissing = photo.Back is { } rear && !File.Exists(rear);
            photo.UpdateIssue(ReviewIssue.Source, sourceMissing);
            if (sourceMissing) photo.Analysis = "Die Rückseite fehlt.";
        });
    }

    private void AssignBackClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || ActivePhoto is not { } front || ActiveBatch is not { } batch || SelectedPhotos.Length != 1) return;
        var candidates = batch.Photos.Where(photo => photo != front && !photo.HasBack && File.Exists(photo.Front)).ToArray();
        if (candidates.Length == 0)
        {
            SetStatus("Als Rückseite brauchst du ein weiteres Einzelbild in diesem Stapel. Bestehende Paare kannst du trennen.");
            return;
        }
        if (Dialogs.PickBack(this, front, candidates) is not { } rear) return;
        var before = batch.Photos.ToArray();
        var paired = RepairedPhoto(front, front.Front, rear.Front);
        batch.Photos[batch.Photos.IndexOf(front)] = paired;
        batch.Photos.Remove(rear);
        if (front.Back is { } oldBack)
        {
            var detached = new Photo(oldBack, scanModeUnclear: true);
            batch.Photos.Insert(batch.Photos.IndexOf(paired) + 1, detached);
            QueuePhoto(detached, imported: false);
        }
        QueuePhoto(paired, imported: true);
        SelectPhotos([paired]);
        RecordPhotoOrder("Rückseite zugeordnet", batch, before, [front]);
        SetStatus("Rückseite zugeordnet.");
    }

    private void SwapSidesClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || ActivePhoto is not { Back: string back } photo ||
            ActiveBatch is not { } batch || SelectedPhotos.Length != 1) return;
        var before = batch.Photos.ToArray();
        var updated = RepairedPhoto(photo, back, photo.Front);
        batch.Photos[batch.Photos.IndexOf(photo)] = updated;
        QueuePhoto(updated, imported: true);
        SelectPhotos([updated]);
        RecordPhotoOrder("Vorder- und Rückseite getauscht", batch, before, [photo]);
        SetStatus("Vorder- und Rückseite getauscht.");
    }

    private void SplitPairClick(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || ActivePhoto is not { Back: string back } photo ||
            ActiveBatch is not { } batch || SelectedPhotos.Length != 1) return;
        var before = batch.Photos.ToArray();
        int index = batch.Photos.IndexOf(photo);
        var front = RepairedPhoto(photo, photo.Front, null, missingBack: true);
        var rear = new Photo(back, scanModeUnclear: true);
        batch.Photos[index] = front;
        batch.Photos.Insert(index + 1, rear);
        QueuePhoto(front, imported: true);
        QueuePhoto(rear, imported: false);
        SelectPhotos([front]);
        RecordPhotoOrder("Fotopaar getrennt", batch, before, [photo]);
        SetStatus("Paar in zwei Einzelbilder aufgeteilt.");
    }

    private static Photo RepairedPhoto(Photo original, string front, string? back, bool missingBack = false)
    {
        var state = original.Changes();
        var photo = new Photo(front, back, missingBack);
        bool sameFront = original.Front == front;
        photo.RestoreChanges(state with
        {
            Date = original.DateEdited ? state.Date : "",
            Turn = sameFront ? state.Turn : 0, Corrections = sameFront ? state.Corrections : new ImageCorrections(),
            RotationEdited = sameFront && state.RotationEdited, Reviewed = false
        });
        return photo;
    }

    private void MovePhotoUpClick(object sender, RoutedEventArgs e) => MoveSelectedPhotos(-1);
    private void MovePhotoDownClick(object sender, RoutedEventArgs e) => MoveSelectedPhotos(1);

    private void MoveSelectedPhotos(int direction)
    {
        if (_operation is not null || ActiveBatch is not { } batch || ReviewFilterButton.IsChecked == true) return;
        var selected = SelectedPhotos;
        var targets = selected.ToHashSet();
        var before = batch.Photos.ToArray();
        var order = direction < 0 ? before : before.Reverse();
        foreach (var photo in order.Where(targets.Contains))
        {
            int from = batch.Photos.IndexOf(photo), to = from + direction;
            if (to >= 0 && to < batch.Photos.Count && !targets.Contains(batch.Photos[to])) batch.Photos.Move(from, to);
        }
        SelectPhotos(selected);
        RecordPhotoOrder("Fotos umsortiert", batch, before, selected);
    }
}
