using System.ComponentModel;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Prfl.App;

/// <summary>The size of the window and its panels, as shares of the space. The same for all recordings.</summary>
public sealed record WindowLayout(double Width, double Height, bool IsMaximized, double[] Panels);

public partial class MainWindow
{
    private const string LayoutName = "window";

    /// <summary>Everything that a splitter can resize.</summary>
    private (Func<GridLength> Get, Action<GridLength> Set)[] Panels => [
        .. new[] { 0, 2 }.Select(i => Workspace.ColumnDefinitions[i]).Select(c => ((Func<GridLength>)(() => c.Width), (Action<GridLength>)(w => c.Width = w))),
        .. new[] { LeftPane.RowDefinitions[0], LeftPane.RowDefinitions[2], RightPane.RowDefinitions[1], RightPane.RowDefinitions[3], HistogramPane.RowDefinitions[1], HistogramPane.RowDefinitions[3] }
            .Select(r => ((Func<GridLength>)(() => r.Height), (Action<GridLength>)(h => r.Height = h)))];

    private void SaveViews()
    {
        ViewModel.SaveView();
        ViewModel.SaveTabs();
        // The size of a maximized window isn't the one to go back to.
        if (WindowState == WindowState.Minimized) return;
        var old = ViewModel.Views.Load<WindowLayout>(LayoutName);
        var isNormal = WindowState == WindowState.Normal;
        ViewModel.Views.Save(LayoutName, new WindowLayout(
            isNormal ? ClientSize.Width : old?.Width ?? Width, isNormal ? ClientSize.Height : old?.Height ?? Height,
            WindowState == WindowState.Maximized, [.. Panels.Select(p => p.Get().Value)]));
    }

    private void RestoreLayout()
    {
        if (ViewModel.Views.Load<WindowLayout>(LayoutName) is not { } layout) return;
        // It may have been saved with a larger screen.
        var screen = Screens.Primary is { } s ? s.WorkingArea.Size.ToSize(s.Scaling) : new Avalonia.Size(double.MaxValue, double.MaxValue);
        if (double.IsFinite(layout.Width) && double.IsFinite(layout.Height))
            (Width, Height) = (Math.Max(MinWidth, Math.Min(layout.Width, screen.Width)), Math.Max(MinHeight, Math.Min(layout.Height, screen.Height)));
        if (layout.IsMaximized) WindowState = WindowState.Maximized;
        var panels = Panels;
        if (layout.Panels?.Length != panels.Length || layout.Panels.Any(p => !double.IsFinite(p) || p <= 0)) return;
        for (var i = 0; i < panels.Length; i++) panels[i].Set(new GridLength(layout.Panels[i], GridUnitType.Star));
    }

    private void CaptureWindow(RecordingView view)
    {
        (view.TimelineOffset, view.CollapsedThreads) = (Timeline.RestorableOffset, Timeline.CollapsedThreads);
        (view.FunctionSort, view.CallSort) = (SortOf(FunctionGrid), SortOf(CallGrid));
        if (ViewModel.ShowsCode && ViewModel.ShowsSource) view.CodeOffset = SourceCode.VerticalOffset;
    }

    private void RestoreWindow(RecordingView view)
    {
        Sort(FunctionGrid, view.FunctionSort);
        Sort(CallGrid, view.CallSort);
        Timeline.Restore(view.TimelineOffset, view.CollapsedThreads);
        // The lists and the code can only scroll once they have been laid out.
        Dispatcher.UIThread.Post(() =>
        {
            UpdateLayout();
            if (ViewModel.GridSelection is { } function) FunctionGrid.ScrollIntoView(function, null);
            if (ViewModel.SelectedCall is { } call) CallGrid.ScrollIntoView(call, null);
            if (ViewModel.SelectedStackRow is { } row) StackGrid.ScrollIntoView(row, null);
            if (view.CodeOffset is { } offset && ViewModel.ShowsSource) SourceCode.ScrollDownTo(offset);
        }, DispatcherPriority.Background);
    }

    private static string? SortPath(DataGridColumn column) =>
        column.SortMemberPath is { Length: > 0 } path ? path : (column as DataGridBoundColumn)?.Binding is Avalonia.Data.CompiledBinding b ? b.Path?.ToString() : null;

    private static SavedSort? SortOf(DataGrid grid)
    {
        if (grid.CollectionView?.SortDescriptions is not [var sort, ..]) return null;
        var column = grid.Columns.ToList().FindIndex(c => SortPath(c) == sort.PropertyPath);
        return column < 0 ? null : new SavedSort(column, sort.Direction == ListSortDirection.Descending);
    }

    // DataGridColumn.Sort would do it later, after everything else was restored.
    private void Sort(DataGrid grid, SavedSort? sort) => ViewModel.WhileSorting(() =>
    {
        if (grid.CollectionView is not { } view) return;
        if (view.SortDescriptions.Count > 0) view.SortDescriptions.Clear();
        if (sort is null || sort.Column < 0 || sort.Column >= grid.Columns.Count || SortPath(grid.Columns[sort.Column]) is not { } path) return;
        view.SortDescriptions.Add(DataGridSortDescription.FromPath(path, sort.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending));
    });
}
