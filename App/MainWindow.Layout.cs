using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace FotoStapel;

public partial class MainWindow
{
    private const double SplitGap = 8, PreviewMinimum = 285, StackHeight = 645;
    private const string PaneDragFormat = "FotoStapel.WorkspacePane";
    private static readonly WorkspacePane[] Panes = Enum.GetValues<WorkspacePane>();
    private readonly List<RenderedColumn> _workspaceColumns = [];
    private bool _workspaceReady, _stacked;
    private Point? _paneGrab;

    private sealed record RenderedColumn(WorkspacePane[] Panes, ColumnDefinition Size)
    {
        public int WidthKey => Panes.Aggregate(0, (key, pane) => key | (int)pane);
    }

    private void InitializeWorkspace()
    {
        if (_options.Layout is null) _options = _options with { Layout = new WorkspaceLayout() };
        AutoLayoutToggle.IsChecked = _options.Layout.Automatic;
        foreach (var (pane, header) in new[]
        {
            (WorkspacePane.Batches, BatchHeader), (WorkspacePane.Photos, PhotoHeader), (WorkspacePane.Metadata, MetadataHeader)
        })
        {
            header.PreviewMouseLeftButtonDown += (_, e) =>
            {
                header.Focus();
                if (header.CaptureMouse()) _paneGrab = e.GetPosition(header);
            };
            header.PreviewMouseLeftButtonUp += (_, _) => header.ReleaseMouseCapture();
            header.LostMouseCapture += (_, _) => _paneGrab = null;
            header.PreviewMouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || _paneGrab is not Point start) return;
                var cursor = e.GetPosition(header);
                if (Math.Abs(start.X - cursor.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(start.Y - cursor.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                _paneGrab = null;
                header.ReleaseMouseCapture();
                try { DragDrop.DoDragDrop(header, new DataObject(PaneDragFormat, pane.ToString()), DragDropEffects.Move); }
                finally { DockOverlay.Visibility = Visibility.Collapsed; }
            };
            var menu = new ContextMenu();
            header.ContextMenu = menu;
            menu.Opened += (_, _) => FillDockMenu(menu, pane);
        }
        _workspaceReady = true;
    }

    private bool ShouldStack => (Workspace.ActualHeight > 0 ? Workspace.ActualHeight : Height - 175) >= StackHeight;

    private PanePlacement CurrentPlacement => !_options.Layout.Automatic && _options.Layout.ManualPlacement is { } saved && saved.IsComplete()
        ? saved : PanePlacement.Automatic(ShouldStack);

    private static string PaneTitle(WorkspacePane pane) => L.Text(pane switch
    {
        WorkspacePane.Batches => "Stapel", WorkspacePane.Photos => "Fotos", _ => "Metadaten"
    });

    private Border PaneElement(WorkspacePane pane) => pane switch
    {
        WorkspacePane.Batches => BatchColumn, WorkspacePane.Photos => PhotoColumn, _ => MetadataColumn
    };

    private void WorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_workspaceReady) return;
        if (_options.Layout.Automatic && _stacked != ShouldStack) ArrangeWorkspace();
        else if (e.WidthChanged) ApplyColumnWidths();
    }

    private void ArrangeWorkspace()
    {
        if (!_workspaceReady) return;
        _stacked = ShouldStack;
        foreach (var pane in Panes.Select(PaneElement))
            if (pane.Parent is Grid parent) parent.Children.Remove(pane);
        Workspace.Children.Clear();
        Workspace.ColumnDefinitions.Clear();
        _workspaceColumns.Clear();

        var placement = CurrentPlacement;
        var left = placement.Left.Select(VisiblePanes).Where(group => group.Length > 0).ToArray();
        var right = placement.Right.Select(VisiblePanes).Where(group => group.Length > 0).ToArray();

        foreach (var group in left)
        {
            var column = AddWorkspaceColumn(group);
            AddWorkspaceSplitter(ColumnSplitter(column, 1));
        }
        int previewIndex = Workspace.ColumnDefinitions.Count;
        Workspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = PreviewMinimum });
        Grid.SetColumn(PreviewColumn, previewIndex);
        Workspace.Children.Add(PreviewColumn);
        foreach (var group in right)
        {
            int splitterIndex = Workspace.ColumnDefinitions.Count;
            Workspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SplitGap) });
            var column = AddWorkspaceColumn(group);
            var splitter = ColumnSplitter(column, -1);
            Grid.SetColumn(splitter, splitterIndex);
            Workspace.Children.Add(splitter);
        }

        Grid.SetColumnSpan(DockOverlay, Workspace.ColumnDefinitions.Count);
        Workspace.Children.Add(DockOverlay);
        ApplyColumnWidths();
    }

    private WorkspacePane[] VisiblePanes(WorkspacePane[] group) =>
        group.Where(pane => PaneElement(pane).Visibility == Visibility.Visible).ToArray();

    private RenderedColumn AddWorkspaceColumn(WorkspacePane[] group)
    {
        int index = Workspace.ColumnDefinitions.Count;
        var definition = new ColumnDefinition { MinWidth = group.Max(MinimumWidth) };
        Workspace.ColumnDefinitions.Add(definition);
        var column = new RenderedColumn(group, definition);
        var lane = new Grid();
        var rows = new List<(WorkspacePane Pane, RowDefinition Row)>();
        foreach (var pane in group)
        {
            if (rows.Count != 0)
            {
                var separator = RowSplitter(rows[^1].Pane, pane, rows);
                Grid.SetRow(separator, lane.RowDefinitions.Count);
                lane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(SplitGap) });
                lane.Children.Add(separator);
            }
            var row = new RowDefinition { MinHeight = MinimumHeight(pane), Height = Weight(pane) };
            var element = PaneElement(pane);
            Grid.SetRow(element, lane.RowDefinitions.Count);
            lane.RowDefinitions.Add(row);
            lane.Children.Add(element);
            rows.Add((pane, row));
        }
        Grid.SetColumn(lane, index);
        Workspace.Children.Add(lane);
        _workspaceColumns.Add(column);
        return column;
    }

    private void AddWorkspaceSplitter(Thumb splitter)
    {
        Grid.SetColumn(splitter, Workspace.ColumnDefinitions.Count);
        Workspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SplitGap) });
        Workspace.Children.Add(splitter);
    }

    private static double MinimumWidth(WorkspacePane pane) => pane switch
    {
        WorkspacePane.Batches => 142, WorkspacePane.Photos => 163, _ => 211
    };

    private static double DefaultWidth(WorkspacePane pane) => pane switch
    {
        WorkspacePane.Batches => 183, WorkspacePane.Photos => 225, _ => 281
    };

    private static double MinimumHeight(WorkspacePane pane) => pane == WorkspacePane.Batches ? 108 : 137;
    private static double DefaultWeight(WorkspacePane pane) => pane == WorkspacePane.Batches ? 0.33 : 0.67;
    private GridLength Weight(WorkspacePane pane) => new(
        Math.Clamp(_options.Layout.PanelWeights?.GetValueOrDefault(pane, DefaultWeight(pane)) ?? DefaultWeight(pane), 0.05, 1),
        GridUnitType.Star);

    private double AvailableSideWidth => (Workspace.ActualWidth > 0 ? Workspace.ActualWidth : Width - 24) -
        PreviewMinimum - SplitGap * _workspaceColumns.Count;

    private void ApplyColumnWidths()
    {
        double desired(RenderedColumn column) => Math.Clamp(_options.Layout.ColumnWidths?.GetValueOrDefault(column.WidthKey,
            column.Panes.Max(DefaultWidth)) ?? column.Panes.Max(DefaultWidth), column.Size.MinWidth, 620);
        var widths = _workspaceColumns.Select(desired).ToArray();
        double minimum = _workspaceColumns.Sum(column => column.Size.MinWidth);
        double extra = widths.Sum() - minimum;
        double scale = extra <= 0 ? 1 : Math.Clamp((AvailableSideWidth - minimum) / extra, 0, 1);
        for (int i = 0; i < widths.Length; i++)
        {
            var column = _workspaceColumns[i];
            column.Size.Width = new GridLength(column.Size.MinWidth + (widths[i] - column.Size.MinWidth) * scale);
        }
    }

    private Thumb ColumnSplitter(RenderedColumn column, int direction)
    {
        var splitter = new Thumb { Cursor = Cursors.SizeWE, Style = (Style)FindResource("PaneSplitter"),
            ToolTip = L.Text("Ziehen: Breite ändern · Doppelklick: Standardbreite") };
        AutomationProperties.SetName(splitter, L.Format("Breite ändern – {0}", string.Join($" {L.Text("und")} ", column.Panes.Select(PaneTitle))));
        double startX = 0, startWidth = 0;
        void Resize(double width)
        {
            double other = _workspaceColumns.Where(item => item != column).Sum(item => item.Size.Width.Value);
            double maximum = Math.Max(column.Size.MinWidth, Math.Min(620, AvailableSideWidth - other));
            column.Size.Width = new GridLength(Math.Clamp(width, column.Size.MinWidth, maximum));
        }
        void StoreWidth(double? width)
        {
            var sizes = new Dictionary<int, double>(_options.Layout.ColumnWidths ?? []);
            if (width is double pixels) sizes[column.WidthKey] = pixels;
            else sizes.Remove(column.WidthKey);
            _options = _options with { Layout = _options.Layout with { ColumnWidths = sizes } };
            SaveOptions();
        }
        splitter.DragStarted += (_, _) => { startX = Mouse.GetPosition(Workspace).X; startWidth = column.Size.Width.Value; };
        splitter.DragDelta += (_, _) => Resize(startWidth + direction * (Mouse.GetPosition(Workspace).X - startX));
        splitter.DragCompleted += (_, e) =>
        {
            if (e.Canceled) column.Size.Width = new GridLength(startWidth);
            else if (Math.Abs(column.Size.Width.Value - startWidth) >= 1) StoreWidth(column.Size.Width.Value);
        };
        splitter.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2) return;
            e.Handled = true;
            StoreWidth(null);
            ApplyColumnWidths();
        };
        splitter.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Right)) return;
            Resize(column.Size.Width.Value + direction * (e.Key == Key.Left ? -16 : 16));
            StoreWidth(column.Size.Width.Value);
            e.Handled = true;
        };
        return splitter;
    }

    private GridSplitter RowSplitter(WorkspacePane above, WorkspacePane below, List<(WorkspacePane Pane, RowDefinition Row)> rows)
    {
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Style = (Style)FindResource("PaneSplitter"), Cursor = Cursors.SizeNS, Tag = "Rows",
            ToolTip = L.Text("Ziehen: Höhe ändern · Doppelklick: Standardhöhe") };
        AutomationProperties.SetName(splitter, L.Format("Höhe ändern – {0} und {1}", PaneTitle(above), PaneTitle(below)));
        void StoreHeights(bool reset)
        {
            var weights = new Dictionary<WorkspacePane, double>(_options.Layout.PanelWeights ?? []);
            double total = rows.Sum(item => item.Row.Height.Value);
            foreach (var (pane, row) in rows)
            {
                if (reset) { weights.Remove(pane); row.Height = new GridLength(DefaultWeight(pane), GridUnitType.Star); }
                else if (total > 0) weights[pane] = row.Height.Value / total;
            }
            _options = _options with { Layout = _options.Layout with { PanelWeights = weights } };
            SaveOptions();
        }
        splitter.DragCompleted += (_, e) => { if (!e.Canceled && e.VerticalChange != 0) StoreHeights(false); };
        splitter.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2) return;
            e.Handled = true;
            StoreHeights(true);
        };
        splitter.AddHandler(KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key is Key.Up or Key.Down) StoreHeights(false);
        }), handledEventsToo: true);
        return splitter;
    }

    private void AutoLayoutChanged(object sender, RoutedEventArgs e)
    {
        var settings = _options.Layout;
        bool automatic = AutoLayoutToggle.IsChecked == true;
        _options = _options with { Layout = settings with { Automatic = automatic,
            ManualPlacement = settings.ManualPlacement ?? CurrentPlacement } };
        ArrangeWorkspace();
        SaveOptions();
    }

    private void ResetLayoutClick(object sender, RoutedEventArgs e)
    {
        _options = _options with { ShowBatches = true, ShowPhotos = true, ShowMetadata = true, Layout = new WorkspaceLayout() };
        ShowBatchesToggle.IsChecked = ShowPhotosToggle.IsChecked = ShowMetadataToggle.IsChecked = AutoLayoutToggle.IsChecked = true;
        ApplyViewOptions();
        SaveOptions();
        SetStatus("Standardlayout wiederhergestellt.");
    }

    private void FillDockMenu(ContextMenu menu, WorkspacePane pane)
    {
        menu.Items.Clear();
        void Add(string label, Action execute)
        {
            var entry = new MenuItem { Header = L.Display(label) };
            entry.Click += (_, _) => execute();
            menu.Items.Add(entry);
        }
        Add("Links als Spalte", () => MovePane(pane, new(DockPosition.OuterLeft)));
        Add("Rechts als Spalte", () => MovePane(pane, new(DockPosition.OuterRight)));
        foreach (var anchor in Panes.Where(item => item != pane && PaneElement(item).IsVisible))
        {
            Add($"Über {PaneTitle(anchor)}", () => MovePane(pane, new(DockPosition.Above, anchor)));
            Add($"Unter {PaneTitle(anchor)}", () => MovePane(pane, new(DockPosition.Below, anchor)));
        }
        menu.Items.Add(new Separator());
        Add("Bereich ausblenden", () =>
        {
            var toggle = pane switch { WorkspacePane.Batches => ShowBatchesToggle, WorkspacePane.Photos => ShowPhotosToggle, _ => ShowMetadataToggle };
            toggle.IsChecked = false;
            ViewChanged(toggle, new RoutedEventArgs());
        });
    }

    private void MovePane(WorkspacePane pane, DockTarget target)
    {
        var current = CurrentPlacement;
        var result = current.Move(pane, target);
        if (ReferenceEquals(current, result)) return;
        _options = _options with { Layout = _options.Layout with { Automatic = false, ManualPlacement = result } };
        AutoLayoutToggle.IsChecked = false;
        ArrangeWorkspace();
        SaveOptions();
        SetStatus($"{PaneTitle(pane)} neu angedockt.");
    }

    private static bool TryReadPane(DragEventArgs e, out WorkspacePane pane)
    {
        pane = default;
        return e.Data.GetDataPresent(PaneDragFormat, false) &&
            Enum.TryParse(e.Data.GetData(PaneDragFormat, false) as string, out pane) && Enum.IsDefined(pane);
    }

    private void WorkspaceDragOver(object sender, DragEventArgs e)
    {
        if (!TryReadPane(e, out var pane)) return;
        var (target, zone, label) = LocateDockTarget(e.GetPosition(Workspace));
        bool allowed = target is DockTarget spot && (spot.Anchor != pane || spot.Position is DockPosition.LeftOf or DockPosition.RightOf);
        e.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        if (allowed) ShowDockOverlay(zone, label);
        else DockOverlay.Visibility = Visibility.Collapsed;
    }

    private void WorkspaceDragLeave(object sender, DragEventArgs e)
    {
        if (TryReadPane(e, out _) && !new Rect(Workspace.RenderSize).Contains(e.GetPosition(Workspace)))
            DockOverlay.Visibility = Visibility.Collapsed;
    }

    private void WorkspaceDrop(object sender, DragEventArgs e)
    {
        if (!TryReadPane(e, out var pane)) return;
        DockOverlay.Visibility = Visibility.Collapsed;
        if (LocateDockTarget(e.GetPosition(Workspace)).Target is DockTarget target) MovePane(pane, target);
        e.Handled = true;
    }

    private (DockTarget? Target, Rect Zone, string Label) LocateDockTarget(Point point)
    {
        var content = new Rect(Workspace.RenderSize);
        if (!content.Contains(point)) return (null, Rect.Empty, "");
        static Rect VerticalZone(Rect bounds, bool left, double width) => new(left ? bounds.Left : bounds.Right - width,
            bounds.Top, width, bounds.Height);
        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(new Point(), Workspace), element.RenderSize);
        if (point.X < 19) return (new(DockPosition.OuterLeft), VerticalZone(content, true, 70), "Als Spalte links außen");
        if (point.X > content.Right - 19) return (new(DockPosition.OuterRight), VerticalZone(content, false, 70), "Als Spalte rechts außen");
        foreach (var pane in Panes.Where(item => PaneElement(item).IsVisible))
        {
            var region = Bounds(PaneElement(pane));
            if (!region.Contains(point)) continue;
            if (point.X - region.Left < region.Width * 0.20)
                return (new(DockPosition.LeftOf, pane), VerticalZone(region, true, region.Width * 0.24), $"Links neben {PaneTitle(pane)}");
            if (region.Right - point.X < region.Width * 0.20)
                return (new(DockPosition.RightOf, pane), VerticalZone(region, false, region.Width * 0.24), $"Rechts neben {PaneTitle(pane)}");
            bool above = point.Y < region.Top + region.Height / 2;
            double middle = region.Top + region.Height / 2;
            var half = new Rect(region.Left, above ? region.Top : middle, region.Width, region.Height / 2);
            return (new(above ? DockPosition.Above : DockPosition.Below, pane), half, $"{(above ? "Über" : "Unter")} {PaneTitle(pane)}");
        }
        var preview = Bounds(PreviewColumn);
        bool left = point.X < preview.Left + preview.Width / 2;
        return (new(left ? DockPosition.PreviewLeft : DockPosition.PreviewRight), VerticalZone(preview, left, 70),
            left ? "Links von der Vorschau" : "Rechts von der Vorschau");
    }

    private void ShowDockOverlay(Rect region, string label)
    {
        DockOverlay.Visibility = Visibility.Visible;
        DockHighlight.Width = region.Width;
        DockHighlight.Height = region.Height;
        Canvas.SetLeft(DockHighlight, region.Left);
        Canvas.SetTop(DockHighlight, region.Top);
        DockLabelText.Text = L.Display(label);
        DockLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = DockLabel.DesiredSize;
        Canvas.SetLeft(DockLabel, Math.Clamp(region.Left + (region.Width - size.Width) / 2, 0, Math.Max(0, Workspace.ActualWidth - size.Width)));
        Canvas.SetTop(DockLabel, Math.Clamp(region.Top + (region.Height - size.Height) / 2, 0, Math.Max(0, Workspace.ActualHeight - size.Height)));
    }
}
