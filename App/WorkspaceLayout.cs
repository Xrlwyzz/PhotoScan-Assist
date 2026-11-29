namespace FotoStapel;

internal enum WorkspacePane { Batches = 1, Photos = 2, Metadata = 4 }

internal enum DockPosition { OuterLeft, PreviewLeft, PreviewRight, OuterRight, LeftOf, RightOf, Above, Below }

internal readonly record struct DockTarget(DockPosition Position, WorkspacePane? Anchor = null);

internal sealed record PanePlacement(WorkspacePane[][] Left, WorkspacePane[][] Right)
{
    public static PanePlacement Automatic(bool stacked) => new(
        stacked ? [[WorkspacePane.Batches, WorkspacePane.Photos]] : [[WorkspacePane.Batches], [WorkspacePane.Photos]],
        [[WorkspacePane.Metadata]]);

    public bool IsComplete()
    {
        if (Left is null || Right is null || Left.Concat(Right).Any(group => group is null || group.Length == 0)) return false;
        var panes = Left.Concat(Right).SelectMany(group => group).Order().ToArray();
        return panes.SequenceEqual(Enum.GetValues<WorkspacePane>());
    }

    public PanePlacement Move(WorkspacePane pane, DockTarget target)
    {
        var left = Left.Select(group => group.ToList()).ToList();
        var right = Right.Select(group => group.ToList()).ToList();
        var groups = left.Concat(right).ToArray();
        var anchorGroup = target.Anchor is WorkspacePane anchor
            ? groups.First(group => group.Contains(anchor)) : null;

        if (target.Anchor == pane && target.Position is DockPosition.Above or DockPosition.Below) return this;
        foreach (var group in groups) group.Remove(pane);

        switch (target.Position)
        {
            case DockPosition.OuterLeft: left.Insert(0, [pane]); break;
            case DockPosition.PreviewLeft: left.Add([pane]); break;
            case DockPosition.PreviewRight: right.Insert(0, [pane]); break;
            case DockPosition.OuterRight: right.Add([pane]); break;
            case DockPosition.LeftOf:
            case DockPosition.RightOf:
                var side = left.Contains(anchorGroup!) ? left : right;
                side.Insert(side.IndexOf(anchorGroup!) + (target.Position == DockPosition.RightOf ? 1 : 0), [pane]);
                break;
            case DockPosition.Above:
            case DockPosition.Below:
                anchorGroup!.Insert(anchorGroup.IndexOf(target.Anchor!.Value) + (target.Position == DockPosition.Below ? 1 : 0), pane);
                break;
        }

        static WorkspacePane[][] Build(List<List<WorkspacePane>> side) =>
            side.Where(group => group.Count > 0).Select(group => group.ToArray()).ToArray();

        static bool Same(WorkspacePane[][] first, WorkspacePane[][] second) =>
            first.Length == second.Length && first.Zip(second).All(pair => pair.First.SequenceEqual(pair.Second));

        var result = new PanePlacement(Build(left), Build(right));
        return Same(result.Left, Left) && Same(result.Right, Right) ? this : result;
    }
}

internal sealed record WorkspaceLayout
{
    public bool Automatic { get; init; } = true;
    public PanePlacement? ManualPlacement { get; init; }
    public Dictionary<int, double> ColumnWidths { get; init; } = [];
    public Dictionary<WorkspacePane, double> PanelWeights { get; init; } = [];
}
