using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace FotoStapel;

public partial class MainWindow
{
    private sealed record HistoryEntry(string Label, Action Undo, Action Redo);
    private readonly List<HistoryEntry> _undo = [];
    private readonly Stack<HistoryEntry> _redo = new();
    private readonly HashSet<string> _committedCaptures = new(StringComparer.OrdinalIgnoreCase);
    private readonly SessionStore _session;
    private readonly SessionState? _previousSession;
    private readonly DispatcherTimer _sessionTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(750) };
    private (Photo Photo, PhotoChanges Changes)? _metadataBefore;
    private bool _reviewRefreshPending;

    private void InitializeSession()
    {
        _sessionTimer.Tick += (_, _) => { _sessionTimer.Stop(); SaveWorkingSession(); };
        _batches.CollectionChanged += (_, _) => { ScheduleSessionSave(); ScheduleReviewRefresh(); };
    }

    private void RestoreWorkingSession()
    {
        if (_previousSession is { } previous)
        {
            _scanBatches = previous.BatchNumber;
            _committedCaptures.UnionWith(previous.CommittedCaptures);
            foreach (var saved in previous.Batches)
            {
                var batch = AddBatch(saved.Name);
                foreach (var state in saved.Photos)
                {
                    var photo = Photo.Restore(state);
                    batch.Photos.Add(photo);
                    QueuePhoto(photo, imported: true, restoreImages: state.AnalysisFinished);
                }
            }
            if (previous.SelectedBatch >= 0 && previous.SelectedBatch < _batches.Count)
            {
                BatchList.SelectedIndex = previous.SelectedBatch;
                if (previous.SelectedPhoto >= 0 && previous.SelectedPhoto < PhotoList.Items.Count)
                    PhotoList.SelectedIndex = previous.SelectedPhoto;
            }
            else BatchList.SelectedIndex = -1;
            if (previous.Export is { } export) RestoreExportResult(export);
        }

        int recovered = 0;
        foreach (var capture in _session.UnfinishedCaptures(_committedCaptures))
        {
            var batch = AddBatch(L.Format("Unterbrochener Scan {0}", ++_scanBatches));
            AddPhotos(batch, capture.Pages.Select(path => new Photo(path, scanModeUnclear: true)), imported: false);
            _committedCaptures.Add(capture.Id);
            recovered += capture.Pages.Length;
        }
        if (recovered > 0)
        {
            SaveWorkingSession();
            SetStatus($"{recovered} Seiten aus einem unterbrochenen Scan wiederhergestellt.");
        }
        ScheduleReviewRefresh();
    }

    private void TrackBatch(Batch batch)
    {
        batch.PropertyChanged += (_, _) => ScheduleSessionSave();
        batch.Photos.CollectionChanged += (_, e) => BatchPhotosChanged(e);
    }

    private void BatchPhotosChanged(NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
            foreach (Photo photo in e.NewItems)
            {
                photo.PropertyChanged -= SessionPhotoChanged;
                photo.PropertyChanged += SessionPhotoChanged;
            }
        ScheduleSessionSave();
        ScheduleReviewRefresh();
    }

    private void SessionPhotoChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Photo.Thumbnail) or nameof(Photo.Stamp) or nameof(Photo.HasStamp)) return;
        ScheduleSessionSave();
        if (e.PropertyName is nameof(Photo.NeedsReview) or nameof(Photo.AnalysisFinished)) ScheduleReviewRefresh();
    }

    private void ScheduleSessionSave()
    {
        if (!_started || _closing || _sessionTimer.IsEnabled) return;
        _sessionTimer.Start();
    }

    private bool SaveWorkingSession()
    {
        try
        {
            int selected = ActiveBatch is { } batch && ActivePhoto is { } photo ? batch.Photos.IndexOf(photo) : -1;
            _session.Write(new SessionState(_batches.Select(batch => new BatchState(batch.Name,
                batch.Photos.Select(photo => photo.Snapshot()).ToArray())).ToArray(),
                _committedCaptures.ToArray(), BatchList.SelectedIndex, selected, _scanBatches, SnapshotExportResult()));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetStatus("Arbeitsstand konnte nicht gesichert werden · " + error.Message);
            return false;
        }
    }

    private void SaveSessionClick(object sender, RoutedEventArgs e)
    {
        if (SaveWorkingSession()) SetStatus("Arbeitsstand gesichert.");
    }

    private void CommitCapture(IReadOnlyList<string> pages)
    {
        if (pages.Count == 0 || Path.GetDirectoryName(pages[0]) is not string directory) return;
        _committedCaptures.Add(Path.GetFileName(directory));
        SaveWorkingSession();
    }

    private void RecordHistory(string label, Action undo, Action redo)
    {
        _undo.Add(new HistoryEntry(label, undo, redo));
        if (_undo.Count > 100) _undo.RemoveAt(0);
        _redo.Clear();
        RefreshControls();
        ScheduleSessionSave();
    }

    private void UndoClick(object sender, RoutedEventArgs e) => UndoEdit();
    private void RedoClick(object sender, RoutedEventArgs e) => RedoEdit();

    private void UndoEdit()
    {
        if (_operation is not null || _undo.Count == 0) return;
        var entry = _undo[^1];
        entry.Undo();
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Push(entry);
        SetStatus($"Rückgängig · {entry.Label}");
        RefreshControls();
        ScheduleSessionSave();
    }

    private void RedoEdit()
    {
        if (_operation is not null || !_redo.TryPop(out var entry)) return;
        entry.Redo();
        _undo.Add(entry);
        SetStatus($"Wiederholt · {entry.Label}");
        RefreshControls();
        ScheduleSessionSave();
    }

    private void EditPhotos(string label, IReadOnlyList<Photo> photos, Action edit)
    {
        var before = photos.Select(photo => photo.Changes()).ToArray();
        edit();
        var after = photos.Select(photo => photo.Changes()).ToArray();
        if (before.SequenceEqual(after)) return;
        void Restore(PhotoChanges[] states)
        {
            for (int i = 0; i < photos.Count; i++) photos[i].RestoreChanges(states[i]);
        }
        RecordHistory(label, () => Restore(before), () => Restore(after));
    }

    private void BeginMetadataEdit(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ActivePhoto is { } photo) _metadataBefore = (photo, photo.Changes());
    }

    private void EndMetadataEdit(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_metadataBefore is not { } before) return;
        _metadataBefore = null;
        var after = before.Photo.Changes();
        if (before.Changes != after)
            RecordHistory("Metadaten geändert", () => before.Photo.RestoreChanges(before.Changes), () => before.Photo.RestoreChanges(after));
    }

    private void RecordPhotoOrder(string label, Batch batch, Photo[] before, Photo[] previousSelection)
    {
        Photo[] after = batch.Photos.ToArray();
        if (before.SequenceEqual(after)) return;
        Photo[] nextSelection = SelectedPhotos;
        void Restore(Photo[] items, Photo[] selection)
        {
            BatchList.SelectedItem = batch;
            batch.Photos.Clear();
            foreach (var photo in items) batch.Photos.Add(photo);
            SelectPhotos(selection);
        }
        RecordHistory(label, () => Restore(before, previousSelection), () => Restore(after, nextSelection));
    }

    private void SelectPhotos(IEnumerable<Photo> photos)
    {
        PhotoList.SelectedItems.Clear();
        foreach (var photo in photos.Where(PhotoList.Items.Contains)) PhotoList.SelectedItems.Add(photo);
        if (ActivePhoto is null && PhotoList.Items.Count > 0) PhotoList.SelectedIndex = 0;
        if (ActivePhoto is not null) PhotoList.ScrollIntoView(ActivePhoto);
    }
}
