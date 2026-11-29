using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PhotoScan;

internal sealed record ExportRow(string Source, string Status, string FileName);
internal sealed record ExportItem(Photo Photo, ExportPhoto Snapshot, string FileName);
internal sealed record ExportPlan(string Folder, ExportItem[] Items, int AlreadySaved, string[] Deferred, ExportFileNameTemplate NameTemplate);

internal static partial class Dialogs
{
    public static ExportPlan? ReviewExport(Window owner, Photo[] photos, IReadOnlyDictionary<Photo, string> batchNames,
        string previousFolder, string? defaultTemplate)
    {
        var (dialog, form) = Form(owner, "JPEG-Export prüfen", 840);
        Label(form, "Kontrolliere die Dateinamen und wähle den Zielordner.");
        var folderRow = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
        var browse = new Button { Content = L.Text("Zielordner wählen…"), Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        folderRow.Children.Add(browse);
        var folderBox = new TextBox { IsReadOnly = true, Text = Directory.Exists(previousFolder) ? previousFolder : "" };
        AutomationProperties.SetName(folderBox, L.Text("Zielordner"));
        folderRow.Children.Add(folderBox);
        form.Children.Add(folderRow);
        var templateBox = ExportTemplateField(dialog, form, defaultTemplate);
        var include = Check(form, "Auch Fotos mit Prüfhinweis exportieren", false);
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 5) };
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        form.Children.Add(summary);
        var list = new ListView { Height = 300, Margin = new Thickness(0, 2, 0, 0) };
        AutomationProperties.SetName(list, L.Text("Fotos und Dateinamen für den Export"));
        list.View = new GridView
        {
            Columns =
            {
                new GridViewColumn { Header = L.Text("Foto"), Width = 200, DisplayMemberBinding = new Binding(nameof(ExportRow.Source)) },
                new GridViewColumn { Header = "Status", Width = 300, DisplayMemberBinding = new Binding(nameof(ExportRow.Status)) },
                new GridViewColumn { Header = L.Text("Dateiname"), Width = 270, DisplayMemberBinding = new Binding(nameof(ExportRow.FileName)) }
            }
        };
        form.Children.Add(list);

        ExportPlan? plan = null;
        string? folderError = null;
        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var accept = Buttons(dialog, form, "Bereite Fotos exportieren", () => plan is { Items.Length: > 0 } && Directory.Exists(plan.Folder));
        void LoadFolder()
        {
            existingNames.Clear();
            folderError = null;
            if (folderBox.Text.Length == 0) return;
            try { existingNames = Exporter.ExistingNames(folderBox.Text); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException)
            {
                folderError = L.Format("Zielordner prüfen · {0}", error.Message);
            }
        }

        void Rebuild()
        {
            plan = null;
            accept.IsEnabled = false;
            if (!ExportFileNameTemplate.TryParse(templateBox.Text, out var template, out string templateError))
            {
                summary.Text = templateError;
                list.ItemsSource = null;
                return;
            }
            int already = 0;
            long number;
            try { number = template.IsDefault ? Exporter.NextNumber(existingNames) : 1; }
            catch (OverflowException)
            {
                summary.Text = L.Text("Für diese Vorlage ist keine weitere laufende Nummer verfügbar.");
                list.ItemsSource = null;
                return;
            }
            var reservedNames = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
            var rows = new List<ExportRow>();
            var items = new List<ExportItem>();
            var deferred = new List<string>();
            foreach (var photo in photos)
            {
                string reason;
                string batchName = batchNames.GetValueOrDefault(photo) ?? "";
                if (folderBox.Text.Length > 0 && photo.SavedIn(folderBox.Text, template, batchName))
                {
                    already++;
                    rows.Add(new ExportRow(photo.Name, L.Text("Bereits im Zielordner"), Path.GetFileName(photo.ExportedPath) ?? ""));
                    continue;
                }
                if (!File.Exists(photo.Front)) reason = "Quelldatei fehlt";
                else if (!photo.ValidDate) reason = "Ungültiges Datum";
                else if (!photo.AnalysisFinished) reason = "Auswertung läuft";
                else if (photo.NeedsReview && include.IsChecked != true) reason = photo.ReviewReason;
                else
                {
                    var snapshot = ExportPhoto.From(photo, batchName);
                    string fileName;
                    try { fileName = template.Reserve(snapshot, reservedNames, ref number); }
                    catch (OverflowException)
                    {
                        summary.Text = L.Text("Für diese Vorlage ist keine weitere laufende Nummer verfügbar.");
                        list.ItemsSource = rows;
                        return;
                    }
                    items.Add(new ExportItem(photo, snapshot, fileName));
                    rows.Add(new ExportRow(photo.Name, photo.NeedsReview ? L.Format("Wird exportiert · {0}", photo.ReviewReasonLabel) :
                        L.Text("Exportbereit"), fileName));
                    continue;
                }
                rows.Add(new ExportRow(photo.Name, L.Text(reason), "—"));
                deferred.Add($"Zurückgestellt · {photo.Name} · {reason}");
            }
            plan = new ExportPlan(folderBox.Text, items.ToArray(), already, deferred.ToArray(), template);
            list.ItemsSource = rows;
            summary.Text = folderError ?? L.Format("{0} exportbereit · {1} zurückgestellt · {2} bereits im Zielordner", items.Count, deferred.Count, already);
            accept.IsEnabled = items.Count > 0 && folderBox.Text.Length > 0 && folderError is null;
            accept.Content = L.Text(include.IsChecked == true ? "Angezeigte Auswahl exportieren" : "Bereite Fotos exportieren");
        }

        browse.Click += (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = L.Text("Zielordner für JPEG-Fotos wählen") };
            if (Directory.Exists(folderBox.Text)) picker.InitialDirectory = folderBox.Text;
            if (picker.ShowDialog(dialog) != true) return;
            folderBox.Text = picker.FolderName;
            LoadFolder();
            Rebuild();
        };
        include.Checked += (_, _) => Rebuild();
        include.Unchecked += (_, _) => Rebuild();
        templateBox.TextChanged += (_, _) => Rebuild();
        int finished = photos.Count(photo => photo.AnalysisFinished);
        var refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        refresh.Tick += (_, _) =>
        {
            int current = photos.Count(photo => photo.AnalysisFinished);
            if (current == finished) return;
            finished = current;
            Rebuild();
            if (finished == photos.Length) refresh.Stop();
        };
        dialog.Closed += (_, _) => refresh.Stop();
        LoadFolder();
        Rebuild();
        if (finished < photos.Length) refresh.Start();
        return dialog.ShowDialog() == true ? plan : null;
    }

    public static void ExportDetails(Window owner, IReadOnlyList<string> results)
    {
        var (dialog, form) = Form(owner, "Exportdetails", 730);
        var items = new ListBox { ItemsSource = results.Select(L.Display).ToArray(), Height = 340, Margin = new Thickness(0, 0, 0, 9),
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(items, L.Text("Exportierte Dateien und Fehlermeldungen"));
        form.Children.Add(items);
        var close = new Button { Content = L.Text("Schließen"), IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        form.Children.Add(close);
        dialog.ShowDialog();
    }
}
