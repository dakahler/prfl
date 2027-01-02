using System.Collections.ObjectModel;
using Avalonia;
using Prfl.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Prfl.App;

/// <summary>A visible line of the call stack panel: a function, or a label next to the selected function.</summary>
public sealed partial class StackRow(
    CallTreeNode node, FunctionInfo function, int depth, int level, double totalMs, string? label = null) : ObservableObject
{
    [ObservableProperty] private bool _isExpanded;

    public CallTreeNode Node => node;
    public int FunctionId => function.Id;
    /// <summary>Distance from the outermost function.</summary>
    public int Depth => depth;
    /// <summary>Steps of indentation, which is less than the depth where there is only one chain of callers.</summary>
    public int Level => level;
    public Thickness Indent => new(level * 14, 0, 0, 0);
    public bool IsLabel => label is not null;
    public bool HasChildren => !IsLabel && node.Children.Count > 0;
    public bool IsTarget => !IsLabel && node.IsTarget;
    public string Name => label ?? function.Name;
    public string? Tip => IsLabel ? null : function.Module.Length > 0 ? $"{function.Name}\n{function.Module}" : function.Name;
    public string Total => IsLabel ? "" : DurationFormat.Format(node.TotalMs);
    public string Self => IsLabel ? "" : DurationFormat.Format(node.SelfMs);
    public string Share => !IsLabel && totalMs > 0 ? $"{100 * node.TotalMs / totalMs:0.0}%" : "";
}

public sealed partial class MainViewModel
{
    // Functions called for less than this part of the time start collapsed.
    private const double MinExpandedShare = 0.05;

    /// <summary>The callers of the selected call, or of all calls shown, and the functions called during it.</summary>
    [ObservableProperty] private ObservableCollection<StackRow> _stackRows = [];
    [ObservableProperty] private StackRow? _selectedStackRow;
    [ObservableProperty] private string? _stackNote;

    private double _stackTotalMs;

    private void RebuildStack()
    {
        ShowAllStacksCommand.NotifyCanExecuteChanged();
        _stackToggles.Clear();
        var rows = new List<StackRow>();
        if (_profile is not null && SelectedFunction is not null && Calls.Count > 0)
        {
            var root = CallTree.Build(_profile, SelectedCall is { } one ? [one.Call] : Calls.Select(c => c.Call), TimelineRange?.ToTime(), HidesLibraries);
            _stackTotalMs = root.TotalMs;
            AddChildren(rows, root, depth: -1, level: -1, indent: true, expand: true);
        }
        StackNote = rows.Count == 0 ? null
            : SelectedCall is { } call ? $"{call.Duration} call at {call.Start}"
            : Calls.Count == 1 ? "1 call" : $"{Calls.Count:N0} calls combined";
        StackRows = new ObservableCollection<StackRow>(rows);
        SelectedStackRow = rows.FirstOrDefault(r => r.IsTarget);
        RebuildCode();
    }

    private void AddChildren(List<StackRow> rows, CallTreeNode parent, int depth, int level, bool indent, bool expand)
    {
        var childLevel = indent ? level + 1 : level;
        StackRow Row(CallTreeNode node, string? label = null) =>
            new(node, _profile!.Functions[node.FunctionId], depth + 1, childLevel, _stackTotalMs, label);

        if (parent.IsTarget && parent.Children.Count > 0) rows.Add(Row(parent, "↓ Calls"));
        foreach (var node in parent.Children.OrderByDescending(c => c.TotalMs))
        {
            if (node.IsTarget && depth >= 0) rows.Add(Row(node, "↑ Called by"));
            var row = Row(node);
            rows.Add(row);
            var isCaller = ContainsTarget(node);
            if (!row.HasChildren || !(expand && (isCaller || node.TotalMs >= MinExpandedShare * _stackTotalMs))) continue;
            row.IsExpanded = true;
            AddChildren(rows, node, row.Depth, row.Level, !isCaller || node.Children.Count > 1, expand);
        }
    }

    // Callers can be many levels above, but each level has few nodes.
    private static bool ContainsTarget(CallTreeNode node) => !node.IsTarget && node.Children.Any(c => c.IsTarget || ContainsTarget(c));

    public void ToggleStackRow(StackRow row)
    {
        var index = StackRows.IndexOf(row);
        if (index < 0 || !row.HasChildren) return;
        _stackToggles.Add(index);
        row.IsExpanded = !row.IsExpanded;
        if (!row.IsExpanded)
        {
            while (index + 1 < StackRows.Count && StackRows[index + 1].Depth > row.Depth) StackRows.RemoveAt(index + 1);
            return;
        }
        var added = new List<StackRow>();
        AddChildren(added, row.Node, row.Depth, row.Level, !ContainsTarget(row.Node) || row.Node.Children.Count > 1, expand: false);
        foreach (var child in added) StackRows.Insert(++index, child);
    }

    /// <summary>Selects the function on a line of the call stack.</summary>
    public void GoToFunction(StackRow row)
    {
        if (!row.IsLabel && _allFunctions.FirstOrDefault(f => f.Function.Id == row.FunctionId) is { } function) SelectedFunction = function;
    }

    private bool HasSelectedCall => SelectedCall is not null;

    [RelayCommand(CanExecute = nameof(HasSelectedCall))]
    private void ShowAllStacks() => SelectedCall = null;
}
