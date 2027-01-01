using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace PhotoScan;

internal readonly record struct PhotoDate(int Year, int? Month, int? Day)
{
    public override string ToString() => Day is int day
        ? $"{Year:0000}-{Month:00}-{day:00}"
        : Month is int month ? $"{Year:0000}-{month:00}" : $"{Year:0000}";

    public static bool TryParse(string? value, out PhotoDate? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        var match = Regex.Match(value.Trim(), @"^(?<y>[0-9]{4})(?:-(?<m>[0-9]{1,2})(?:-(?<d>[0-9]{1,2}))?)?$");
        if (!match.Success) return false;
        int year = int.Parse(match.Groups["y"].Value, CultureInfo.InvariantCulture);
        int? month = match.Groups["m"].Success ? int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture) : null;
        int? day = match.Groups["d"].Success ? int.Parse(match.Groups["d"].Value, CultureInfo.InvariantCulture) : null;
        if (year == 0 || month is < 1 or > 12 ||
            (day is int actualDay && (actualDay < 1 || actualDay > DateTime.DaysInMonth(year, month!.Value)))) return false;
        date = new PhotoDate(year, month, day);
        return true;
    }

    public static PhotoDate? FromMetadata(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var prefix = Regex.Match(value, @"^\d{4}(?:[:-]\d{2}(?:[:-]\d{2})?)?");
        return prefix.Success && TryParse(prefix.Value.Replace(':', '-'), out var date) ? date : null;
    }
}

internal abstract class Notify : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

[Flags]
internal enum MetadataFields
{
    None = 0,
    Date = 1,
    Title = 2,
    Description = 4,
    Keywords = 8,
    All = Date | Title | Description | Keywords
}

internal sealed record MetadataEdit(string? Date, string? Title, string? Description, string? Keywords);

internal readonly record struct ImageRegion(double X, double Y, double Width, double Height)
{
    public ImageRegion Clockwise() => new(1 - Y - Height, X, Height, Width);
}

internal sealed record ImageCorrections(double Straighten = 0, ImageRegion? Crop = null)
{
    public bool IsEmpty => Straighten == 0 && Crop is null;
}

internal sealed record StampRegion(int Angle, ImageRegion Region);

[Flags]
internal enum ReviewIssue { None = 0, Pairing = 1, Date = 2, Orientation = 4, ReadError = 8, Source = 16 }

internal enum PhotoProcessingStage { Waiting, Preparing, Rotating, ReadingMetadata, ReadingDate }

internal sealed record PhotoChanges(string Date, string Title, string Description, string Keywords, int Turn,
    ImageCorrections Corrections, MetadataFields Edited, bool RotationEdited, bool Reviewed);

internal sealed record PhotoExportState(string Front, string? Back, string Date, string Title, string Description,
    string Keywords, int Turn, ImageCorrections Corrections, string Backprint, PhotoDate? OriginalDate, string? OriginalExifTime);

internal sealed record PhotoExportRecord(string Path, PhotoExportState State, string? NameTemplate = null, string? BatchName = null,
    string? UndatedText = null);

internal sealed record PhotoState(string Front, string? Back, bool MissingBack, bool ScanModeUnclear, PhotoChanges Changes,
    PhotoDate? OriginalDate, string? OriginalExifTime, PhotoDate? SuggestedDate, string Backprint, StampRegion? StampRegion,
    string Analysis, bool AnalysisFinished, ReviewIssue Issues, PhotoExportRecord? Export);

internal sealed class Photo : Notify
{
    private string _date = "", _title = "", _description = "", _keywords = "";
    private string _analysis = "Wartet auf Auswertung";
    private int _turn;
    private BitmapSource? _thumbnail, _stamp;
    private PhotoExportRecord? _export;
    private MetadataFields _editedMetadata;
    private bool _analysisFinished, _reviewed;
    private PhotoProcessingStage _processingStage;
    private PhotoProcessingStage? _manualProcessingStage;
    private ReviewIssue _issues;
    private ImageCorrections _corrections = new();

    public Photo(string front, string? back = null, bool missingBack = false, bool scanModeUnclear = false)
    {
        Front = front;
        Back = back;
        MissingBack = missingBack;
        ScanModeUnclear = scanModeUnclear;
        if (missingBack || scanModeUnclear) _issues = ReviewIssue.Pairing;
    }

    public string Front { get; }
    public string? Back { get; }
    public bool MissingBack { get; }
    public bool ScanModeUnclear { get; }
    public string Name => Path.GetFileName(Front);
    public bool Dirty => _export is null || _export.State != ExportState();
    public bool DateEdited => _editedMetadata.HasFlag(MetadataFields.Date);
    public bool RotationEdited { get; private set; }
    public bool HasBack => Back is not null;
    public string? OriginalExifTime { get; private set; }
    public PhotoDate? OriginalDate { get; private set; }
    public PhotoDate? SuggestedDate { get; private set; }
    public string ExifDateLabel => OriginalDate?.ToString() ?? "—";
    public string StampDateLabel => SuggestedDate?.ToString() ?? "—";
    public string Backprint { get; private set; } = "";
    public StampRegion? StampRegion { get; private set; }
    public bool AnalysisFinished
    {
        get => _analysisFinished;
        set { if (_analysisFinished == value) return; _analysisFinished = value; Raise(); RefreshReview(); }
    }
    public bool Reviewed => _reviewed;
    public ReviewIssue Issues => _issues;
    public bool ValidDate => PhotoDate.TryParse(Date, out _);
    public ReviewIssue ActiveIssues => _issues & ~(DateEdited && ValidDate && !string.IsNullOrWhiteSpace(Date) ? ReviewIssue.Date : ReviewIssue.None)
        & ~(RotationEdited ? ReviewIssue.Orientation : ReviewIssue.None);
    public bool NeedsReview => !ValidDate || ActiveIssues.HasFlag(ReviewIssue.Source) || (!_reviewed && ActiveIssues != ReviewIssue.None);
    public bool CanConfirmReview => NeedsReview && AnalysisFinished && ValidDate && !ActiveIssues.HasFlag(ReviewIssue.Source);
    public string ReviewReason => !ValidDate ? "Ungültiges Datum" : ActiveIssues switch
    {
        var issues when issues.HasFlag(ReviewIssue.Source) => "Quelldatei fehlt",
        var issues when issues.HasFlag(ReviewIssue.Pairing) => "Seitenzuordnung prüfen",
        var issues when issues.HasFlag(ReviewIssue.Date) => "Datum prüfen",
        var issues when issues.HasFlag(ReviewIssue.Orientation) => "Ausrichtung prüfen",
        var issues when issues.HasFlag(ReviewIssue.ReadError) => "Auswertung prüfen",
        _ => ""
    };
    public string ReviewReasonLabel => L.Text(ReviewReason);
    public string State => L.Text(Dirty ? "Verarbeitet" : "Gespeichert");
    public string ListStatus => AnalysisFinished && _manualProcessingStage is null
        ? NeedsReview ? L.Format("Prüfen · {0}", State) : State
        : L.Text((_manualProcessingStage ?? _processingStage) switch
        {
            PhotoProcessingStage.Preparing => "Wird ausgewertet",
            PhotoProcessingStage.Rotating => "Automatische Drehung",
            PhotoProcessingStage.ReadingMetadata => "Metadaten werden gelesen",
            PhotoProcessingStage.ReadingDate => "Datum wird erkannt",
            _ => "Offen"
        });

    public void SetProcessingStage(PhotoProcessingStage stage)
    {
        if (_processingStage == stage) return;
        _processingStage = stage;
        Raise(nameof(ListStatus));
    }

    public void SetManualProcessingStage(PhotoProcessingStage? stage)
    {
        _manualProcessingStage = stage;
        Raise(nameof(ListStatus));
    }
    public string? ExportedPath => _export?.Path;
    public string DateLabel => string.IsNullOrWhiteSpace(Date) ? L.Text("Ohne Datum") : Date;
    public string Date
    {
        get => _date;
        set
        {
            _editedMetadata |= MetadataFields.Date;
            UpdateDate(value);
            RefreshReview();
        }
    }

    public string Title { get => _title; set => Edit(ref _title, value, MetadataFields.Title); }
    public string Description { get => _description; set => Edit(ref _description, value, MetadataFields.Description); }
    public string Keywords { get => _keywords; set => Edit(ref _keywords, value, MetadataFields.Keywords); }
    public int Turn => _turn;
    public ImageCorrections Corrections => _corrections;
    public BitmapSource? Thumbnail => _thumbnail;
    public BitmapSource? Stamp => _stamp;
    public bool HasStamp => _stamp is not null;
    public string Analysis
    {
        get => _analysis;
        set { if (_analysis != value) { _analysis = value; Raise(); Raise(nameof(AnalysisLabel)); } }
    }
    public string AnalysisLabel => L.Display(Analysis);

    internal void RefreshLanguage()
    {
        Raise(nameof(DateLabel));
        Raise(nameof(AnalysisLabel));
        Raise(nameof(State));
        Raise(nameof(ListStatus));
        Raise(nameof(ReviewReasonLabel));
    }

    public void PopulateMetadata(ExistingMetadata metadata)
    {
        OriginalExifTime = metadata.ExifTime;
        OriginalDate = metadata.Date;
        Raise(nameof(ExifDateLabel));
        Raise(nameof(OriginalDate));
        if (!DateEdited && metadata.Date is PhotoDate date) UpdateDate(date.ToString());
        if (!_editedMetadata.HasFlag(MetadataFields.Title)) Change(ref _title, metadata.Title, nameof(Title));
        if (!_editedMetadata.HasFlag(MetadataFields.Description)) Change(ref _description, metadata.Description, nameof(Description));
        if (!_editedMetadata.HasFlag(MetadataFields.Keywords)) Change(ref _keywords, metadata.Keywords, nameof(Keywords));
        Raise(nameof(Dirty));
    }

    public void ApplyMetadata(MetadataEdit edit)
    {
        if (edit.Date is not null) Date = edit.Date;
        if (edit.Title is not null) Title = edit.Title;
        if (edit.Description is not null) Description = edit.Description;
        if (edit.Keywords is not null) Keywords = edit.Keywords;
    }

    public void SetStamp(StampResult result, bool replaceDate)
    {
        _stamp = result.Image;
        StampRegion = result.Region;
        SuggestedDate = result.Date;
        if (Backprint != result.Printed)
        {
            Backprint = result.Printed;
            MarkDirty();
        }
        Raise(nameof(Stamp));
        Raise(nameof(HasStamp));
        Raise(nameof(Backprint));
        Raise(nameof(StampRegion));
        Raise(nameof(SuggestedDate));
        Raise(nameof(StampDateLabel));
        if (replaceDate && result.Date is PhotoDate date)
            UpdateDate(date.ToString());
    }

    public void SetStampImage(BitmapSource image)
    {
        _stamp = image;
        Raise(nameof(Stamp));
        Raise(nameof(HasStamp));
    }

    public void SetThumbnail(BitmapSource thumbnail)
    {
        _thumbnail = thumbnail;
        Raise(nameof(Thumbnail));
    }

    public void SetRotation(int degrees, bool manual)
    {
        if (!manual && RotationEdited) return;
        if (manual) RotationEdited = true;
        int next = (degrees % 360 + 360) % 360;
        if (_turn == next) return;
        if (_corrections.Crop is ImageRegion crop)
        {
            int quarters = (next - _turn + 360) % 360 / 90;
            for (int step = 0; step < quarters; step++) crop = crop.Clockwise();
            _corrections = _corrections with { Crop = crop };
        }
        _turn = next;
        MarkDirty();
        Raise(nameof(Turn));
        if (manual) RefreshReview();
    }

    public void SetCorrections(ImageCorrections corrections)
    {
        if (_corrections == corrections) return;
        _corrections = corrections;
        MarkDirty();
        Raise(nameof(Corrections));
    }

    public void UpdateIssue(ReviewIssue issue, bool present)
    {
        var next = present ? _issues | issue : _issues & ~issue;
        if (next == _issues) return;
        _issues = next;
        if (present) _reviewed = false;
        Raise(nameof(Issues));
        RefreshReview();
    }

    public void SetReviewed(bool reviewed)
    {
        if (reviewed == _reviewed) return;
        _reviewed = reviewed;
        RefreshReview();
    }

    public bool SavedIn(string folder, ExportFileNameTemplate template, string batchName) =>
        !Dirty && _export is not null && File.Exists(_export.Path) &&
        string.Equals(Path.GetDirectoryName(_export.Path), folder, StringComparison.OrdinalIgnoreCase) &&
        (_export.NameTemplate ?? ExportFileNameTemplate.DefaultText) == template.Text &&
        (!template.UsesBatch || _export.BatchName == batchName) &&
        (!template.UsesUndatedFallback || !string.IsNullOrWhiteSpace(Date) ||
            (_export.UndatedText ?? ExportFileNameTemplate.LegacyUndatedText) == ExportFileNameTemplate.UndatedText);

    public PhotoExportState ExportState() => new(Front, Back, Date, Title, Description, Keywords, Turn,
        Corrections, Backprint, OriginalDate, OriginalExifTime);

    public void RecordExport(string path, ExportPhoto photo, ExportFileNameTemplate template, string undatedText)
    {
        _export = new PhotoExportRecord(path, photo.State, template.Text, template.UsesBatch ? photo.BatchName : null,
            template.UsesUndatedFallback && photo.Date is null ? undatedText : null);
        Raise(nameof(Dirty));
        Raise(nameof(State));
        Raise(nameof(ListStatus));
        Raise(nameof(ExportedPath));
    }

    public PhotoChanges Changes() => new(Date, Title, Description, Keywords, Turn, Corrections, _editedMetadata, RotationEdited, _reviewed);

    public PhotoState Snapshot() => new(Front, Back, MissingBack, ScanModeUnclear, Changes(), OriginalDate, OriginalExifTime,
        SuggestedDate, Backprint, StampRegion, Analysis, AnalysisFinished, _issues, _export);

    public static Photo Restore(PhotoState state)
    {
        var photo = new Photo(state.Front, state.Back, state.MissingBack, state.ScanModeUnclear)
        {
            OriginalDate = state.OriginalDate, OriginalExifTime = state.OriginalExifTime, SuggestedDate = state.SuggestedDate,
            Backprint = state.Backprint, StampRegion = state.StampRegion, _analysis = state.Analysis,
            _analysisFinished = state.AnalysisFinished, _issues = state.Issues, _export = state.Export
        };
        photo.RestoreChanges(state.Changes);
        return photo;
    }

    public void RestoreChanges(PhotoChanges state)
    {
        _date = state.Date;
        _title = state.Title;
        _description = state.Description;
        _keywords = state.Keywords;
        _turn = state.Turn;
        _corrections = state.Corrections;
        _editedMetadata = state.Edited;
        RotationEdited = state.RotationEdited;
        _reviewed = state.Reviewed;
        MarkDirty();
        foreach (var property in new[] { nameof(Date), nameof(DateLabel), nameof(Title), nameof(Description), nameof(Keywords), nameof(Turn), nameof(Corrections) })
            Raise(property);
        RefreshReview();
    }

    private void UpdateDate(string value)
    {
        if (_date == value) return;
        _date = value;
        MarkDirty();
        Raise(nameof(Date));
        Raise(nameof(DateLabel));
        RefreshReview();
    }

    private void Change(ref string field, string value, [CallerMemberName] string? property = null)
    {
        if (field == value) return;
        field = value;
        MarkDirty();
        Raise(property);
    }

    private void Edit(ref string field, string value, MetadataFields flag, [CallerMemberName] string? property = null)
    {
        _editedMetadata |= flag;
        Change(ref field, value, property);
    }

    private void MarkDirty()
    {
        Raise(nameof(Dirty));
        Raise(nameof(State));
        Raise(nameof(ListStatus));
    }

    private void RefreshReview()
    {
        Raise(nameof(NeedsReview));
        Raise(nameof(ReviewReason));
        Raise(nameof(ReviewReasonLabel));
        Raise(nameof(ListStatus));
        Raise(nameof(Reviewed));
    }
}

internal sealed class Batch : Notify
{
    private string _name;
    public Batch(string name)
    {
        _name = name;
        Photos.CollectionChanged += (_, _) => Raise(nameof(Summary));
    }

    public ObservableCollection<Photo> Photos { get; } = new();
    public string Name { get => _name; set { _name = value; Raise(); } }
    public string Summary => Photos.Count == 1 ? L.Text("1 Foto") : L.Format("{0} Fotos", Photos.Count);
    public void RefreshLanguage() => Raise(nameof(Summary));
}

internal sealed record ExistingMetadata(PhotoDate? Date, string? ExifTime, string Title, string Description, string Keywords);
internal sealed record StampResult(PhotoDate? Date, string Printed, BitmapSource? Image, bool Conflicting = false, StampRegion? Region = null);
