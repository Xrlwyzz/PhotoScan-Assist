using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace PhotoScan;

internal static partial class Dialogs
{
    public static string? EditExportNameTemplate(Window owner, string? current)
    {
        var (dialog, form) = Form(owner, "Standardvorlage für Dateinamen", 585);
        Label(form, "Die Standardvorlage wird im Exportdialog vorgeschlagen.");
        var field = ExportTemplateField(dialog, form, current);
        var preview = new TextBlock { Margin = new Thickness(0, 9, 0, 0), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(preview, AutomationLiveSetting.Polite);
        form.Children.Add(preview);

        var sample = ExportPhoto.From(new Photo("IMG_4312.jpg")
        {
            Date = "1999-06-12", Title = L.Text("Strand"), Description = L.Text("Am Meer"), Keywords = L.Text("Sommer")
        }, L.Text("Urlaub")) with { Backprint = "06.99" };
        ExportFileNameTemplate? parsed = null;
        var apply = Buttons(dialog, form, "Übernehmen", () => parsed is not null);
        void Update()
        {
            bool valid = ExportFileNameTemplate.TryParse(field.Text, out parsed, out string error);
            apply.IsEnabled = valid;
            preview.Text = parsed is not null ? L.Format("Beispiel · {0}", parsed.FileName(sample, 1)) : error;
        }
        field.TextChanged += (_, _) => Update();
        Update();
        return dialog.ShowDialog() == true ? parsed?.Text : null;
    }

    private static TextBox ExportTemplateField(Window owner, StackPanel form, string? initial)
    {
        Label(form, "Dateinamenvorlage", 8);
        var line = new DockPanel();
        var help = new Button { Content = L.Text("Vorlagenhilfe…"), Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(help, Dock.Right);
        line.Children.Add(help);
        var field = new TextBox { Text = initial ?? ExportFileNameTemplate.DefaultText, FontFamily = new FontFamily("Consolas") };
        AutomationProperties.SetName(field, L.Text("Dateinamenvorlage"));
        line.Children.Add(field);
        form.Children.Add(line);

        Window? helpWindow = null;
        help.Click += (_, _) =>
        {
            if (helpWindow is not null) { helpWindow.Activate(); return; }
            helpWindow = ExportTemplateHelp(owner);
            helpWindow.Closed += (_, _) => helpWindow = null;
            helpWindow.Show();
        };
        return field;
    }

    private static Window ExportTemplateHelp(Window owner)
    {
        var (help, form) = Form(owner, "Variablen für Dateinamen", 685);
        help.ResizeMode = ResizeMode.CanResizeWithGrip;
        Label(form, "Markiere und kopiere die Variablen oder Beispiele. Eigener Text kann zwischen den Variablen stehen.");

        void Copyable(string label, string text)
        {
            var field = Field(form, label, text);
            field.IsReadOnly = true;
            field.FontFamily = new FontFamily("Consolas");
        }
        Copyable(L.Format("Aufnahmedatum mit den vorhandenen Teilen. DATE verwendet bei fehlendem Datum „{0}“.", ExportFileNameTemplate.UndatedText),
            "{DATE}  {YYYY-MM-DD}  {YYYY-MM}");
        Copyable("Jahr, Monat und Tag. Ein Buchstabe bei Monat oder Tag lässt die führende Null weg.",
            "{YYYY}  {YY}  {MM}  {M}  {DD}  {D}");
        Copyable("Datumsvarianten mit Punkten. Fehlende Datumsteile werden übersprungen.",
            "{DD.MM.YYYY}  {DD.MM.YY}  {MM.YYYY}  {MM.YY}");
        Copyable("Originalname ohne Endung, Stapelname und Metadaten. Bei Scans ist ORIGINAL leer.",
            "{ORIGINAL}  {BATCH}  {TITLE}  {DESCRIPTION}  {KEYWORDS}  {STAMP}");
        Copyable("Laufende Nummer. N verwendet vier Stellen. Mit N und Doppelpunkten gefolgt von Nullen bestimmst du die Mindestbreite.",
            "{N}  {N:0}  {N:000}  {N:00000}");
        Copyable("Beispiele für vollständige Vorlagen", "{DATE}_{N}    {BATCH}_{YYYY-MM}_{N:000}    {ORIGINAL}_{TITLE}");
        Label(form, "Fehlende Metadaten bleiben leer. Doppelte Schweifklammern ergeben eine wörtliche Klammer. Die Endung .jpg wird automatisch ergänzt.", 10);
        Label(form, "Ungültige Zeichen werden ersetzt. Bei Namenskonflikten wird eine freie Nummer verwendet.", 7);
        var close = new Button { Content = L.Text("Schließen"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        close.Click += (_, _) => help.Close();
        form.Children.Add(close);
        return help;
    }
}
