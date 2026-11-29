using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShapeRectangle = System.Windows.Shapes.Rectangle;
using DrawingRectangle = System.Drawing.RectangleF;

namespace PhotoScan;

internal sealed record AppOptions
{
    private const int CurrentShortcutSchema = 1;

    public bool NativeTwain { get; init; } = true;
    public bool BackFirst { get; init; }
    public bool AutoOrientation { get; init; } = true;
    public bool AutoDate { get; init; } = true;
    public int Dpi { get; init; } = 600;
    public int YearPivot { get; init; } = DateTime.Today.Year % 100;
    public string ScannerId { get; init; } = "";
    public SavedScanner[]? CachedScanners { get; init; }
    public string ExportFolder { get; init; } = "";
    public string ExportNameTemplate { get; init; } = ExportFileNameTemplate.DefaultText;
    public string Language { get; init; } = "system";
    public bool ShowBatches { get; init; } = true;
    public bool ShowPhotos { get; init; } = true;
    public bool ShowMetadata { get; init; } = true;
    public MetadataFields VisibleMetadata { get; init; } = MetadataFields.All;
    public WorkspaceLayout Layout { get; init; } = new();
    public int ShortcutSchema { get; init; }
    public Shortcut Previous { get; init; } = new(Key.Up);
    public Shortcut Next { get; init; } = new(Key.Down);
    public Shortcut Clockwise { get; init; } = new(Key.Right);
    public Shortcut CounterClockwise { get; init; } = new(Key.Left);

    private static string SettingsPath => ProfilePaths.Settings;

    public static AppOptions Load()
    {
        try
        {
            var options = File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<AppOptions>(File.ReadAllText(SettingsPath)) ?? new AppOptions() : new AppOptions();
            if (options.ShortcutSchema >= CurrentShortcutSchema) return options;
            bool oldDefaults = options.Previous == new Shortcut(Key.Left) && options.Next == new Shortcut(Key.Right) &&
                options.Clockwise == new Shortcut(Key.Up) && options.CounterClockwise == new Shortcut(Key.Down);
            var defaults = new AppOptions();
            return oldDefaults ? options with
            {
                ShortcutSchema = CurrentShortcutSchema, Previous = defaults.Previous, Next = defaults.Next,
                Clockwise = defaults.Clockwise, CounterClockwise = defaults.CounterClockwise
            } : options with { ShortcutSchema = CurrentShortcutSchema };
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppOptions { ShortcutSchema = CurrentShortcutSchema };
        }
    }

    public void Save()
    {
        string file = SettingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string draft = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(draft, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(draft, file, overwrite: true);
        }
        finally { File.Delete(draft); }
    }
}

internal readonly record struct Shortcut(Key Key, ModifierKeys Modifiers = ModifierKeys.None)
{
    public bool Matches(KeyEventArgs args) => (args.Key == Key.System ? args.SystemKey : args.Key) == Key &&
        Keyboard.Modifiers == Modifiers;

    public override string ToString()
    {
        string key = Key switch { Key.Left => "←", Key.Right => "→", Key.Up => "↑", Key.Down => "↓", _ => Key.ToString() };
        return $"{(Modifiers.HasFlag(ModifierKeys.Control) ? L.Text("Strg+") : "")}{(Modifiers.HasFlag(ModifierKeys.Shift) ? L.Text("Umschalt+") : "")}" +
            $"{(Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "")}{(Modifiers.HasFlag(ModifierKeys.Windows) ? "Win+" : "")}{key}";
    }
}

internal enum ScanDestination { SelectedBatch, NewBatch }
internal enum CloseWorkspace { Keep, Discard }

internal static partial class Dialogs
{
    public static CloseWorkspace? PickCloseWorkspace(Window owner, int unsaved)
    {
        var (dialog, form) = Form(owner, L.Format("{0} schließen", App.DisplayName), 540);
        Label(form, unsaved == 1 ? "Ein Foto hat Änderungen ohne aktuellen JPEG-Export." :
            $"{unsaved} Fotos haben Änderungen ohne aktuellen JPEG-Export.");
        Label(form, "Mit dem Arbeitsstand kannst du die Stapel beim nächsten Start weiterbearbeiten.", 4);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0) };
        commands.Children.Add(new Button { Content = L.Text("Abbrechen"), IsCancel = true });
        CloseWorkspace? result = null;
        var discard = new Button { Content = L.Text("Verwerfen") };
        discard.Click += (_, _) => { result = CloseWorkspace.Discard; dialog.DialogResult = true; };
        commands.Children.Add(discard);
        var keep = new Button { Content = L.Text("Arbeitsstand sichern"), IsDefault = true, Margin = new Thickness(0),
            Style = (Style)Application.Current.FindResource("Primary") };
        keep.Click += (_, _) => { result = CloseWorkspace.Keep; dialog.DialogResult = true; };
        commands.Children.Add(keep);
        form.Children.Add(commands);
        return dialog.ShowDialog() == true ? result : null;
    }
    public static bool? ConfirmPhotoDeletion(Window owner, IReadOnlyList<Photo> photos)
    {
        var (dialog, form) = Form(owner, photos.Count == 1 ? "Foto löschen" : "Fotos löschen", 430);
        Label(form, photos.Count == 1 ? $"„{photos[0].Name}“ aus dem Stapel löschen?" :
            $"{photos.Count} markierte Fotos aus dem Stapel löschen?");
        var skip = Check(form, "In dieser Sitzung nicht wieder fragen", false);
        Buttons(dialog, form, "Löschen", () => true, defaultAccept: false);
        return dialog.ShowDialog() == true ? skip.IsChecked == true : null;
    }

    public static ScanDestination? PickScanDestination(Window owner, string batchName)
    {
        var (dialog, form) = Form(owner, "Wohin sollen die Scans?", 480);
        Label(form, $"Fotos zu „{batchName}“ hinzufügen oder einen neuen Stapel anlegen?");
        var commands = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0) };
        commands.Children.Add(new Button { Content = L.Text("Abbrechen"), IsCancel = true });

        ScanDestination? result = null;
        void AddChoice(string label, ScanDestination destination, bool primary = false)
        {
            var button = new Button { Content = L.Text(label), IsDefault = primary };
            if (primary)
            {
                button.Style = (Style)Application.Current.FindResource("Primary");
                button.Margin = new Thickness(0);
            }
            button.Click += (_, _) => { result = destination; dialog.DialogResult = true; };
            commands.Children.Add(button);
        }
        AddChoice("Neuer Stapel", ScanDestination.NewBatch);
        AddChoice("Hinzufügen", ScanDestination.SelectedBatch, primary: true);
        form.Children.Add(commands);
        return dialog.ShowDialog() == true ? result : null;
    }

    private sealed record MetadataInput(RadioButton Keep, RadioButton Replace, RadioButton Clear, TextBox Value)
    {
        public bool HasEdit => Replace.IsChecked == true || Clear.IsChecked == true;
        public string? NewValue => Replace.IsChecked == true ? Value.Text : Clear.IsChecked == true ? "" : null;
    }

    public static MetadataEdit? EditMetadata(Window owner, IReadOnlyList<Photo> photos, MetadataFields visible)
    {
        var (dialog, form) = Form(owner, "Metadaten der Auswahl bearbeiten", 530);
        var heading = new TextBlock
        {
            Text = photos.Count == 1 ? L.Text("1 markiertes Foto") : L.Format("{0} markierte Fotos", photos.Count),
            Style = (Style)Application.Current.FindResource("Heading"), Margin = new Thickness(0, 0, 0, 4)
        };
        form.Children.Add(heading);
        Label(form, "Wähle für jedes Feld, das du bearbeiten möchtest, Ersetzen oder Leeren.");

        MetadataInput? AddField(MetadataFields flag, string name, Func<Photo, string> read,
            bool multiline = false)
        {
            if (!visible.HasFlag(flag)) return null;
            name = L.Text(name);
            string[] values = photos.Select(read).Distinct().Take(2).ToArray();
            var row = new DockPanel { Margin = new Thickness(0, 10, 0, 4) };
            var modes = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            RadioButton Choice(string text, bool selected = false)
            {
                text = L.Text(text);
                var choice = new RadioButton { Content = text, IsChecked = selected, Margin = new Thickness(10, 0, 0, 0) };
                AutomationProperties.SetName(choice, $"{name} – {text}");
                modes.Children.Add(choice);
                return choice;
            }
            var keep = Choice("Unverändert", selected: true);
            var replace = Choice("Ersetzen");
            var clear = Choice("Leeren");
            DockPanel.SetDock(modes, Dock.Right);
            row.Children.Add(modes);
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold });
            string? hint = values.Length > 1 ? "Unterschiedliche Werte" : flag switch
            {
                MetadataFields.Date => "JJJJ, JJJJ-MM oder JJJJ-MM-TT",
                MetadataFields.Keywords => "Mit Kommas trennen",
                _ => null
            };
            if (hint is not null)
                labels.Children.Add(new TextBlock { Text = L.Text(hint), TextWrapping = TextWrapping.Wrap,
                    Style = (Style)Application.Current.FindResource("Label") });
            row.Children.Add(labels);
            form.Children.Add(row);

            var value = new TextBox
            {
                Text = values.Length == 1 ? values[0] : "", IsEnabled = false, AcceptsReturn = multiline,
                MaxHeight = multiline ? 85 : double.PositiveInfinity
            };
            if (multiline)
            {
                value.MinHeight = 62;
                value.TextWrapping = TextWrapping.Wrap;
                value.VerticalContentAlignment = VerticalAlignment.Top;
                value.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            }
            AutomationProperties.SetName(value, name);
            replace.Checked += (_, _) => value.IsEnabled = true;
            replace.Unchecked += (_, _) => value.IsEnabled = false;
            form.Children.Add(value);
            return new MetadataInput(keep, replace, clear, value);
        }

        var date = AddField(MetadataFields.Date, "Datum", photo => photo.Date);
        var title = AddField(MetadataFields.Title, "Titel", photo => photo.Title);
        var description = AddField(MetadataFields.Description, "Beschreibung", photo => photo.Description, multiline: true);
        var keywords = AddField(MetadataFields.Keywords, "Schlagwörter", photo => photo.Keywords);
        var inputs = new[] { date, title, description, keywords }.OfType<MetadataInput>().ToArray();

        MetadataEdit? result = null;
        var apply = Buttons(dialog, form, "Auf Auswahl anwenden", () =>
        {
            foreach (var input in inputs)
            {
                if (input.Replace.IsChecked != true || !string.IsNullOrWhiteSpace(input.Value.Text)) continue;
                input.Value.Focus();
                ShowWarning(dialog, "Gib einen neuen Wert ein oder wähle Leeren.", "Wert fehlt");
                return false;
            }
            string? dateValue = date?.NewValue;
            if (!PhotoDate.TryParse(dateValue, out var parsed))
            {
                date?.Value.Focus();
                ShowWarning(dialog, "Verwende JJJJ, JJJJ-MM oder JJJJ-MM-TT.", "Datum prüfen");
                return false;
            }
            result = new MetadataEdit(parsed?.ToString() ?? dateValue, title?.NewValue, description?.NewValue, keywords?.NewValue);
            return true;
        });
        apply.IsEnabled = false;
        void RefreshApply(object sender, RoutedEventArgs e) => apply.IsEnabled = inputs.Any(field => field.HasEdit);
        foreach (var input in inputs)
        {
            input.Keep.Checked += RefreshApply;
            input.Replace.Checked += RefreshApply;
            input.Clear.Checked += RefreshApply;
        }
        dialog.ShowDialog();
        return result;
    }

    public static AppOptions? Options(Window owner, AppOptions options)
    {
        var (dialog, form) = Form(owner, "Einstellungen", 495);
        var native = Check(form, "Herstellerdialog beim Scannen öffnen", options.NativeTwain);
        Label(form, "Die Scanart wird im Herstellerdialog gewählt. Bei Duplex die Leerseitenentfernung ausschalten.");
        var backFirst = Check(form, "Scanner liefert die Rückseite zuerst", options.BackFirst);
        var rotate = Check(form, "Vorderseiten automatisch ausrichten", options.AutoOrientation);
        var ocr = Check(form, "Datum der Rückseite lokal erkennen", options.AutoDate);
        var dpi = Field(form, "Auflösung ohne Herstellerdialog (dpi)", options.Dpi.ToString(CultureInfo.InvariantCulture));
        var pivot = Field(form, "Zweistellige Jahre bis einschließlich dieser Zahl als 2000er lesen",
            options.YearPivot.ToString(CultureInfo.InvariantCulture));
        Label(form, "Tastenfeld anklicken und die gewünschte Taste oder Kombination drücken.", 12);
        var shortcuts = new[] { options.Previous, options.Next, options.Clockwise, options.CounterClockwise };
        string[] names = ["Voriges Foto", "Nächstes Foto", "Im Uhrzeigersinn drehen", "Gegen den Uhrzeigersinn drehen"];
        for (int index = 0; index < shortcuts.Length; index++)
        {
            int slot = index;
            var field = Field(form, names[slot], shortcuts[slot].ToString());
            field.IsReadOnly = true;
            field.PreviewKeyDown += (_, e) =>
            {
                Key pressed = e.Key == Key.System ? e.SystemKey : e.Key;
                if (pressed is Key.Tab or Key.Escape or Key.Enter or Key.None or Key.LeftShift or Key.RightShift or
                    Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
                e.Handled = true;
                shortcuts[slot] = new Shortcut(pressed, Keyboard.Modifiers);
                field.Text = shortcuts[slot].ToString();
            };
        }
        AppOptions? result = null;
        Buttons(dialog, form, "Übernehmen", () =>
        {
            if (!int.TryParse(dpi.Text, out int resolution) || resolution is < 75 or > 1200 ||
                !int.TryParse(pivot.Text, out int century) || century is < 0 or > 99 ||
                shortcuts.Distinct().Count() != shortcuts.Length)
            {
                ShowWarning(dialog, "Auflösung 75–1200 dpi, Jahresgrenze 0–99 und vier unterschiedliche Tasten angeben.",
                    "Einstellungen prüfen");
                return false;
            }
            result = options with
            {
                NativeTwain = native.IsChecked == true, BackFirst = backFirst.IsChecked == true, AutoDate = ocr.IsChecked == true,
                AutoOrientation = rotate.IsChecked == true, Dpi = resolution, YearPivot = century,
                Previous = shortcuts[0], Next = shortcuts[1], Clockwise = shortcuts[2], CounterClockwise = shortcuts[3]
            };
            return true;
        });
        dialog.ShowDialog();
        return result;
    }

    public static (bool Recursive, ImportMode Mode)? Import(Window owner, string folder)
    {
        var (dialog, form) = Form(owner, "Ordner importieren", 470);
        Label(form, folder);
        var recursive = Check(form, "Unterordner einbeziehen (je Ordner ein Stapel)", false);
        Label(form, "Welche Seiten enthält der Ordner?", 9);
        var choices = new ComboBox { Margin = new Thickness(0, 4, 0, 0) };
        choices.ItemsSource = new[]
        {
            "Automatisch erkennen", "Nur Vorderseiten", "Vorderseite, Rückseite im Wechsel",
            "Rückseite, Vorderseite im Wechsel", "Paare nach Dateiendung (_a/_b, _front/_back)"
        }.Select(L.Text).ToArray();
        choices.SelectedIndex = 0;
        form.Children.Add(choices);
        Label(form, "Dateien werden nach Namen sortiert. Ungepaarte Seiten bleiben zur Prüfung sichtbar.", 9);
        Buttons(dialog, form, "Importieren", () => true);
        return dialog.ShowDialog() == true ? (recursive.IsChecked == true, (ImportMode)choices.SelectedIndex) : null;
    }

    public static string? Text(Window owner, string title, string label, string initialValue, Func<string, bool> valid,
        string? prompt = null, string accept = "Übernehmen")
    {
        var (dialog, form) = Form(owner, title, 415);
        if (prompt is not null) Label(form, prompt);
        var field = Field(form, label, initialValue);
        string? result = null;
        Buttons(dialog, form, accept, () =>
        {
            string value = field.Text.Trim();
            if (!valid(value))
            {
                ShowWarning(dialog, "Bitte die Eingabe prüfen.", title);
                return false;
            }
            result = value;
            return true;
        });
        dialog.Loaded += (_, _) => { field.Focus(); field.SelectAll(); };
        dialog.ShowDialog();
        return result;
    }

    public static (int Angle, DrawingRectangle Region)? Crop(Window owner, string imagePath, Photo? front = null)
    {
        var dialog = new Window { Owner = owner, Title = L.Text(front is null ? "Datumsaufdruck auswählen" : "Vorderseite zuschneiden"), Width = 830, Height = 620,
            MinWidth = 480, MinHeight = 380, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var root = new DockPanel { Margin = new Thickness(14) };
        dialog.Content = root;
        var hint = new TextBlock { Text = L.Text(front is null ? "Ziehe einen Rahmen um das Datum. Die Rückseite lässt sich für die Auswahl drehen."
            : "Ziehe einen Rahmen um den Bildbereich, den du behalten möchtest."),
            Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(hint, Dock.Top);
        root.Children.Add(hint);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 9, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        var rotate = new Button { Content = L.Text("↷ Rechts drehen") };
        var cancel = new Button { Content = L.Text("Abbrechen"), IsCancel = true };
        var read = new Button { Content = L.Text(front is null ? "Ausschnitt lesen" : "Ausschnitt übernehmen"), IsDefault = true, IsEnabled = false };
        read.Style = (Style)Application.Current.FindResource("Primary");
        if (front is null) buttons.Children.Add(rotate);
        buttons.Children.Add(cancel);
        buttons.Children.Add(read);

        var surface = new Grid { Background = new SolidColorBrush(Color.FromRgb(223, 231, 232)), ClipToBounds = true };
        var image = new Image { Stretch = Stretch.Uniform };
        var canvas = new Canvas { Background = Brushes.Transparent };
        var selection = new ShapeRectangle { Fill = new SolidColorBrush(Color.FromArgb(45, 21, 94, 85)),
            Stroke = Brushes.DarkCyan, StrokeThickness = 2, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        canvas.Children.Add(selection);
        surface.Children.Add(image); surface.Children.Add(canvas); root.Children.Add(surface);

        int angle = front?.Turn ?? 0;
        (int Angle, DrawingRectangle Region)? result = null;
        Point? start = null;
        Rect picked = Rect.Empty;

        Rect ImageBox()
        {
            var loaded = (BitmapSource)image.Source;
            double scale = Math.Min(canvas.ActualWidth / loaded.PixelWidth, canvas.ActualHeight / loaded.PixelHeight);
            var size = new Size(loaded.PixelWidth * scale, loaded.PixelHeight * scale);
            return new Rect(new Point((canvas.ActualWidth - size.Width) / 2, (canvas.ActualHeight - size.Height) / 2), size);
        }
        void Load()
        {
            image.Source = BitmapTools.Preview(imagePath, 1500, angle, front is null ? null : front.Corrections with { Crop = null });
            selection.Visibility = Visibility.Collapsed;
            picked = Rect.Empty;
            read.IsEnabled = false;
        }
        void Drag(Point position)
        {
            var box = ImageBox();
            var end = new Point(Math.Clamp(position.X, box.Left, box.Right), Math.Clamp(position.Y, box.Top, box.Bottom));
            picked = new Rect(start!.Value, end);
            Canvas.SetLeft(selection, picked.Left);
            Canvas.SetTop(selection, picked.Top);
            selection.Width = picked.Width;
            selection.Height = picked.Height;
            selection.Visibility = Visibility.Visible;
            read.IsEnabled = picked.Width >= 8 && picked.Height >= 8;
        }

        canvas.MouseLeftButtonDown += (_, e) =>
        {
            var point = e.GetPosition(canvas);
            if (!ImageBox().Contains(point)) return;
            start = point;
            canvas.CaptureMouse();
            Drag(point);
        };
        canvas.MouseMove += (_, e) => { if (start.HasValue) Drag(e.GetPosition(canvas)); };
        canvas.MouseLeftButtonUp += (_, e) =>
        {
            if (!start.HasValue) return;
            Drag(e.GetPosition(canvas));
            start = null;
            canvas.ReleaseMouseCapture();
        };
        rotate.Click += (_, _) => { angle = (angle + 90) % 360; Load(); };
        read.Click += (_, _) =>
        {
            var box = ImageBox();
            result = (angle, new DrawingRectangle((float)((picked.Left - box.Left) / box.Width),
                (float)((picked.Top - box.Top) / box.Height), (float)(picked.Width / box.Width), (float)(picked.Height / box.Height)));
            dialog.DialogResult = true;
        };
        Load();
        dialog.ShowDialog();
        return result;
    }

    public static double? Straighten(Window owner, Photo photo)
    {
        var dialog = new Window { Owner = owner, Title = L.Text("Vorderseite gerade richten"), Width = 790, Height = 680,
            MinWidth = 420, MinHeight = 390, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var root = new DockPanel { Margin = new Thickness(14) };
        dialog.Content = root;
        var controls = new StackPanel();
        DockPanel.SetDock(controls, Dock.Bottom);
        root.Children.Add(controls);
        var slider = new Slider { Minimum = -10, Maximum = 10, TickFrequency = 0.1, SmallChange = 0.1,
            LargeChange = 1, Value = photo.Corrections.Straighten, Margin = new Thickness(0, 7, 0, 0) };
        AutomationProperties.SetName(slider, L.Text("Drehwinkel zum Gerade richten"));
        var angle = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
        controls.Children.Add(slider);
        controls.Children.Add(angle);
        Buttons(dialog, controls, "Übernehmen", () => true);
        var image = new Image { Stretch = Stretch.Uniform };
        root.Children.Add(image);
        using var original = BitmapTools.Load(photo.Front, out _);
        BitmapTools.Rotate(original, photo.Turn);
        double scale = Math.Min(1, 900d / Math.Max(original.Width, original.Height));
        using var small = BitmapTools.Resize(original, new System.Drawing.Size(Math.Max(1, (int)(original.Width * scale)),
            Math.Max(1, (int)(original.Height * scale))));
        void Update()
        {
            double value = Math.Round(slider.Value, 1);
            angle.Text = $"{value:0.0}°";
            using var corrected = BitmapTools.Correct(small, photo.Corrections with { Straighten = value });
            image.Source = BitmapTools.Render(corrected);
        }
        slider.ValueChanged += (_, _) => Update();
        Update();
        return dialog.ShowDialog() == true ? Math.Round(slider.Value, 1) : null;
    }

    public static Photo? PickBack(Window owner, Photo front, IReadOnlyList<Photo> candidates)
    {
        var (dialog, form) = Form(owner, "Rückseite zuordnen", 630);
        Label(form, $"Rückseite für „{front.Name}“ wählen.");
        if (front.HasBack) Label(form, "Die bisherige Rückseite wird dabei zum Einzelbild.", 4);
        var picker = new ListBox { Height = 135, ItemsSource = candidates, DisplayMemberPath = nameof(Photo.Name), SelectedIndex = 0,
            Margin = new Thickness(0, 8, 0, 7) };
        AutomationProperties.SetName(picker, L.Text("Verfügbare Einzelbilder"));
        form.Children.Add(picker);
        var preview = new Image { Height = 220, Stretch = Stretch.Uniform };
        form.Children.Add(preview);
        void Load()
        {
            preview.Source = null;
            if (picker.SelectedItem is not Photo photo) return;
            try { preview.Source = BitmapTools.Preview(photo.Front, 700); }
            catch (Exception error) when (error is IOException or ArgumentException or System.Runtime.InteropServices.ExternalException) { Debug.WriteLine(error); }
        }
        picker.SelectionChanged += (_, _) => Load();
        Load();
        Buttons(dialog, form, "Rückseite zuordnen", () => picker.SelectedItem is Photo);
        return dialog.ShowDialog() == true ? picker.SelectedItem as Photo : null;
    }

    public static bool Confirm(Window owner, string text, string title)
    {
        var (dialog, form) = Form(owner, title, 465);
        Label(form, text);
        Buttons(dialog, form, "Ja", () => true, defaultAccept: false, cancelLabel: "Nein");
        return dialog.ShowDialog() == true;
    }

    public static void ShowWarning(Window owner, string text, string title)
    {
        var (dialog, form) = Form(owner, title, 465);
        Label(form, text);
        form.Children.Add(new Button
        {
            Content = "OK", IsDefault = true, IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0)
        });
        dialog.ShowDialog();
    }

    private static (Window Dialog, StackPanel Form) Form(Window owner, string title, int width)
    {
        var dialog = new Window
        {
            Owner = owner, Title = L.Display(title), Width = width, SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height - 60, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        var form = new StackPanel { Margin = new Thickness(15) };
        dialog.Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return (dialog, form);
    }

    private static CheckBox Check(StackPanel form, string text, bool value)
    {
        var check = new CheckBox { Content = new TextBlock { Text = L.Text(text), TextWrapping = TextWrapping.Wrap },
            IsChecked = value, Margin = new Thickness(0, 7, 0, 3) };
        AutomationProperties.SetName(check, L.Text(text));
        form.Children.Add(check);
        return check;
    }

    private static void Label(StackPanel form, string label, double top = 0) =>
        form.Children.Add(new TextBlock { Text = L.Display(label), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 3) });

    private static TextBox Field(StackPanel form, string label, string value)
    {
        Label(form, label, 8);
        var field = new TextBox { Text = value };
        AutomationProperties.SetName(field, L.Text(label));
        form.Children.Add(field);
        return field;
    }

    private static Button Buttons(Window dialog, StackPanel form, string accept, Func<bool> apply, bool defaultAccept = true,
        string cancelLabel = "Abbrechen")
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = L.Text(cancelLabel), IsCancel = true, IsDefault = !defaultAccept };
        var button = new Button { Content = L.Text(accept), IsDefault = defaultAccept, Margin = new Thickness(0) };
        button.Style = (Style)Application.Current.FindResource("Primary");
        button.Click += (_, _) => { if (apply()) dialog.DialogResult = true; };
        panel.Children.Add(cancel);
        panel.Children.Add(button);
        form.Children.Add(panel);
        return button;
    }
}
