using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WinModes.App.Controls;
using WinModes.App.Services;
using WinModes.Core;
using WinModes.Core.Planning;
using WinModes.Core.Monitoring;
using WinModes.Core.Text;

namespace WinModes.App.Pages;

/// <summary>
/// Process tree with search, sorting and a right-click menu. A parent row shows the total of its
/// children while collapsed. Refreshes by itself, except while a menu is open.
/// </summary>
public partial class ProcessesPage : Page
{
    private const double MbPerGb = 1024;
    private const double MediumMemoryMb = 300;
    private const double BusyCpuPercent = 5;
    private const double IndentPerLevel = 22;
    private const string Ascending = " ↑";
    private const string Descending = " ↓";
    private const string ChevronCollapsed = "";
    private const string ChevronExpanded = "";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan CpuPrimeGap = TimeSpan.FromMilliseconds(280);

    // Everything hangs under these shells and hosts; treating their children as roots gives a readable list.
    private static readonly HashSet<string> ContainerProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "services", "svchost", "wininit", "winlogon", "System", "smss", "csrss", "sihost", "userinit",
    };

    private readonly DispatcherTimer _timer = new() { Interval = RefreshInterval };
    private readonly HashSet<int> _expanded = [];
    private readonly ObservableCollection<RowHolder<Row>> _rows = [];
    private IReadOnlyList<ProcessNode> _nodes = [];
    private string _sortColumn = "Memory";
    private bool _sortDescending = true;
    private bool _refreshing;
    private bool _menuOpen;
    private bool _cpuPrimed;
    private int _applyVersion;
    private int _searchGeneration;

    public ProcessesPage()
    {
        InitializeComponent();
        Rows.ItemsSource = _rows;
        ProcessColumns.Shared.Apply(AppSettings.Load().ProcessColumns);
        BuildColumnsMenu();
        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            _timer.Start();
            await RefreshAsync();
        };
        Unloaded += (_, _) => _timer.Stop();
    }

    private async Task RefreshAsync()
    {
        // Rebuilding the rows would close an open menu under the pointer.
        if (_refreshing || _menuOpen || !WinModes.App.Services.WindowActivity.IsShown(this))
        {
            return;
        }

        _refreshing = true;
        try
        {
            // The first sample only arms CPU counters (elapsed was 0); a short second pass yields real %.
            _nodes = await Task.Run(SampleForPage);
            if (!_cpuPrimed)
            {
                _cpuPrimed = true;
                await Task.Delay(CpuPrimeGap);
                if (_menuOpen || !WinModes.App.Services.WindowActivity.IsShown(this))
                {
                    return;
                }

                _nodes = await Task.Run(SampleForPage);
            }

            await ApplyRowsAsync();

            // Paint numbers first; fill icons without rebuilding the tree when they arrive.
            if (await IconCache.PreloadAsync(_nodes.Select(node => node.ExecutablePath)))
            {
                ApplyIcons();
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>Always a fresh sample for this page: the 1 s shared cache is for other surfaces, not a 3 s process list.</summary>
    private static IReadOnlyList<ProcessNode> SampleForPage() => ProcessActions.Sample(TimeSpan.Zero);

    /// <summary>One checkable entry per optional column; the menu stays open while columns are ticked.</summary>
    private void BuildColumnsMenu()
    {
        var columns = ProcessColumns.Shared.Settings;
        var menu = new ContextMenu { PlacementTarget = ColumnsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (title, isOn, change) in new (string, bool, Func<ProcessColumnSettings, bool, ProcessColumnSettings>)[]
        {
            (Loc.T("Working set"), columns.WorkingSet, (settings, on) => settings with { WorkingSet = on }),
            (Loc.T("Handles"), columns.Handles, (settings, on) => settings with { Handles = on }),
            (Loc.T("Running for"), columns.RunningFor, (settings, on) => settings with { RunningFor = on }),
            (Loc.T("Priority"), columns.Priority, (settings, on) => settings with { Priority = on }),
        })
        {
            var item = new MenuItem { Header = title, IsCheckable = true, IsChecked = isOn, StaysOpenOnClick = true };
            item.Click += (_, _) =>
            {
                var updated = change(ProcessColumns.Shared.Settings, item.IsChecked);
                ProcessColumns.Shared.Apply(updated);
                (AppSettings.Load() with { ProcessColumns = updated }).SaveUiPreference();
                _ = ApplyRowsAsync();
            };
            menu.Items.Add(item);
        }

        ColumnsButton.ContextMenu = menu;
    }

    private void OnColumnsClick(object sender, RoutedEventArgs e)
    {
        if (ColumnsButton.ContextMenu is { } menu)
        {
            menu.IsOpen = true;
        }
    }

    private async void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        var generation = Interlocked.Increment(ref _searchGeneration);
        await Task.Delay(SearchDebounce);
        if (generation == _searchGeneration)
        {
            await ApplyRowsAsync();
        }
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e) => _ = ApplyRowsAsync();

    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        var column = (string)((Button)sender).Tag;
        if (column == _sortColumn)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = column;
            // Names read best A to Z; figures are most useful largest first.
            _sortDescending = column != "Name";
        }

        _ = ApplyRowsAsync();
    }

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Row row } && !_expanded.Remove(row.Pid))
        {
            _expanded.Add(row.Pid);
        }

        _ = ApplyRowsAsync();
    }

    private async Task ApplyRowsAsync()
    {
        // Filter events fire while the page is still being built.
        if (Rows is null || Summary is null)
        {
            return;
        }

        var version = Interlocked.Increment(ref _applyVersion);
        var culture = CultureInfo.CurrentCulture;
        var search = SearchMatcher.Terms(SearchBox.Text);
        var protectedOnly = ProtectedOnly.IsChecked == true;
        var sortColumn = _sortColumn;
        var sortDescending = _sortDescending;
        var expanded = _expanded.ToHashSet();
        var nodes = _nodes;
        var now = DateTime.Now;

        var built = await Task.Run(() => BuildRows(nodes, search, protectedOnly, sortColumn, sortDescending, expanded, culture, now));
        // Drop a stale build: a newer sample, sort or search started while this one ran.
        if (version != _applyVersion || !ReferenceEquals(_nodes, nodes))
        {
            return;
        }

        _rows.Reconcile(built.Rows, row => row.Pid);
        EmptyState.Visibility = nodes.Count > 0 && built.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Hint = Loc.T("Try another search or clear filters.");
        UpdateSortHeaders();
        Summary.Text = Loc.F("{0} processes use {1:0.0} GB of private memory. Showing {2}. Right-click a row for actions.",
            nodes.Count, built.TotalPrivateGb, built.Rows.Count);
    }

    private void ApplyIcons()
    {
        foreach (var holder in _rows)
        {
            var row = holder.Data;
            var icon = IconCache.Peek(row.Path);
            if (icon is null || ReferenceEquals(row.Icon, icon))
            {
                continue;
            }

            holder.Data = row with { Icon = icon, GlyphVisibility = Visibility.Collapsed };
        }
    }

    private void UpdateSortHeaders()
    {
        SortName.Content = Loc.T("Name") + Arrow("Name");
        SortPid.Content = "PID" + Arrow("Pid");
        SortCpu.Content = "CPU" + Arrow("Cpu");
        SortMemory.Content = Loc.T("Memory") + Arrow("Memory");
        SortWorkingSet.Content = Loc.T("Working set") + Arrow("WorkingSet");
        SortThreads.Content = Loc.T("Threads") + Arrow("Threads");
        SortHandles.Content = Loc.T("Handles") + Arrow("Handles");
        SortRunning.Content = Loc.T("Running for") + Arrow("Running");
        SortPriority.Content = Loc.T("Priority") + Arrow("Priority");
    }

    private static BuiltList BuildRows(
        IReadOnlyList<ProcessNode> nodes,
        string[] search,
        bool protectedOnly,
        string sortColumn,
        bool sortDescending,
        HashSet<int> expanded,
        CultureInfo culture,
        DateTime now)
    {
        var byPid = nodes.ToDictionary(node => node.Pid);
        var children = ProcessSampler.BuildChildren(nodes);
        var totals = new Dictionary<int, Totals>();
        var rows = new List<Row>();

        if (search.Length > 0 || protectedOnly)
        {
            // A filtered view is flat: a match may sit anywhere in the tree.
            var matches = nodes
                .Where(node => search.Length == 0 || Matches(node, search, culture))
                .Where(node => !protectedOnly || AppServices.Policy.IsProtectedProcess(node.Name));
            rows.AddRange(Sort(matches, node => OwnTotals(node, 0), sortColumn, sortDescending)
                .Select(node => ToRow(node, level: 0, OwnTotals(node, 0), hasChildren: false, expanded, culture, now)));
        }
        else
        {
            var roots = nodes.Where(node => node.Pid != 0
                && (!ProcessSampler.HasLiveParent(node, byPid) || ContainerProcesses.Contains(byPid[node.ParentPid].Name)));
            foreach (var root in Sort(roots, node => Subtree(node, children, totals), sortColumn, sortDescending))
            {
                AddTree(root, level: 0, children, totals, rows, expanded, sortColumn, sortDescending, culture, now);
            }
        }

        var totalGb = nodes.Sum(node => node.PrivateMemoryMb) / MbPerGb;
        return new BuiltList(rows, totalGb);
    }

    private static void AddTree(
        ProcessNode node,
        int level,
        ILookup<int, ProcessNode> children,
        Dictionary<int, Totals> totals,
        List<Row> rows,
        HashSet<int> expanded,
        string sortColumn,
        bool sortDescending,
        CultureInfo culture,
        DateTime now)
    {
        // A container's children are listed as roots, so they are not repeated under it.
        var kids = ContainerProcesses.Contains(node.Name) ? Array.Empty<ProcessNode>() : children[node.Pid].ToArray();
        var isExpanded = expanded.Contains(node.Pid);
        var own = OwnTotals(node, kids.Length);
        var shown = kids.Length > 0 && !isExpanded ? Subtree(node, children, totals) : own;
        rows.Add(ToRow(node, level, shown, kids.Length > 0, expanded, culture, now));

        if (isExpanded)
        {
            foreach (var child in Sort(kids, kid => Subtree(kid, children, totals), sortColumn, sortDescending))
            {
                AddTree(child, level + 1, children, totals, rows, expanded, sortColumn, sortDescending, culture, now);
            }
        }
    }

    private static Totals Subtree(ProcessNode node, ILookup<int, ProcessNode> children, Dictionary<int, Totals> cache)
    {
        if (cache.TryGetValue(node.Pid, out var cached))
        {
            return cached;
        }

        var total = OwnTotals(node, 0);
        // Guard against a cycle left by PID reuse.
        cache[node.Pid] = total;
        if (!ContainerProcesses.Contains(node.Name))
        {
            foreach (var child in children[node.Pid])
            {
                var sub = Subtree(child, children, cache);
                total = new Totals(
                    total.MemoryMb + sub.MemoryMb, total.Cpu + sub.Cpu, total.Threads + sub.Threads, total.Descendants + sub.Descendants + 1,
                    total.WorkingSetMb + sub.WorkingSetMb, total.Handles + sub.Handles);
            }
        }

        cache[node.Pid] = total;
        return total;
    }

    private static Totals OwnTotals(ProcessNode node, int descendants) =>
        new(node.PrivateMemoryMb, node.CpuPercent, node.Threads, descendants, node.WorkingSetMb, node.Handles);

    private static IEnumerable<ProcessNode> Sort(
        IEnumerable<ProcessNode> nodes,
        Func<ProcessNode, Totals> totals,
        string sortColumn,
        bool sortDescending)
    {
        // Name + PID keep equal CPU/memory rows from jumping every refresh.
        IOrderedEnumerable<ProcessNode> ordered = (sortColumn, sortDescending) switch
        {
            ("Name", false) => nodes.OrderBy(node => node.Name, StringComparer.CurrentCultureIgnoreCase),
            ("Name", true) => nodes.OrderByDescending(node => node.Name, StringComparer.CurrentCultureIgnoreCase),
            ("Pid", false) => nodes.OrderBy(node => node.Pid),
            ("Pid", true) => nodes.OrderByDescending(node => node.Pid),
            ("Cpu", false) => nodes.OrderBy(node => totals(node).Cpu),
            ("Cpu", true) => nodes.OrderByDescending(node => totals(node).Cpu),
            ("Threads", false) => nodes.OrderBy(node => totals(node).Threads),
            ("Threads", true) => nodes.OrderByDescending(node => totals(node).Threads),
            ("WorkingSet", false) => nodes.OrderBy(node => totals(node).WorkingSetMb),
            ("WorkingSet", true) => nodes.OrderByDescending(node => totals(node).WorkingSetMb),
            ("Handles", false) => nodes.OrderBy(node => totals(node).Handles),
            ("Handles", true) => nodes.OrderByDescending(node => totals(node).Handles),
            // Longest running = earliest StartTime. Unknown start times always sink to the end.
            ("Running", false) => nodes.OrderBy(node => node.StartTime is null).ThenByDescending(node => node.StartTime ?? DateTime.MinValue),
            ("Running", true) => nodes.OrderBy(node => node.StartTime is null).ThenBy(node => node.StartTime ?? DateTime.MaxValue),
            ("Priority", false) => nodes.OrderBy(node => ProcessFacts.PriorityOf(node.BasePriority)),
            ("Priority", true) => nodes.OrderByDescending(node => ProcessFacts.PriorityOf(node.BasePriority)),
            (_, false) => nodes.OrderBy(node => totals(node).MemoryMb),
            _ => nodes.OrderByDescending(node => totals(node).MemoryMb),
        };

        return sortColumn is "Name" or "Pid"
            ? ordered.ThenBy(node => node.Pid)
            : ordered.ThenBy(node => node.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(node => node.Pid);
    }

    private static Row ToRow(
        ProcessNode node,
        int level,
        Totals shown,
        bool hasChildren,
        HashSet<int> expanded,
        CultureInfo culture,
        DateTime now)
    {
        var isProtected = AppServices.Policy.IsProtectedProcess(node.Name);
        var icon = IconCache.Peek(node.ExecutablePath);
        return new Row(
            node.Pid,
            node.Name,
            new Thickness(level * IndentPerLevel + (hasChildren ? 0 : IndentPerLevel), 0, 0, 0),
            expanded.Contains(node.Pid) ? ChevronExpanded : ChevronCollapsed,
            hasChildren ? Visibility.Visible : Visibility.Collapsed,
            hasChildren && shown.Descendants > 0 && !expanded.Contains(node.Pid) ? $"+{shown.Descendants}" : "",
            string.Create(culture, $"{shown.Cpu:0.0} %"),
            shown.Cpu >= BusyCpuPercent ? Palette.Power : Palette.Neutral,
            DashboardPage.FormatMemory(shown.MemoryMb, culture),
            shown.MemoryMb >= MbPerGb ? Palette.Stop : shown.MemoryMb >= MediumMemoryMb ? Palette.Power : Palette.Text,
            shown.Threads.ToString(culture),
            Privacy.CommandLine(node.CommandLine ?? node.ExecutablePath, node.Name),
            icon,
            icon is null ? Visibility.Visible : Visibility.Collapsed,
            isProtected,
            isProtected ? Visibility.Visible : Visibility.Collapsed,
            node.ExecutablePath,
            node.WorkingDirectory,
            DashboardPage.FormatMemory(shown.WorkingSetMb, culture),
            shown.Handles.ToString("N0", culture),
            FormatRunning(ProcessFacts.RunningFor(node.StartTime, now)),
            PriorityName(ProcessFacts.PriorityOf(node.BasePriority)),
            PriorityBrush(ProcessFacts.PriorityOf(node.BasePriority)));
    }

    /// <summary>"3 d 4 h", "5 h 07", "12 min": the unit letters read the same in every language of the app, like on the Usage page.</summary>
    private static string FormatRunning(TimeSpan? running) => running switch
    {
        null => "",
        { TotalDays: >= 1 } days => $"{(int)days.TotalDays} d {days.Hours} h",
        { TotalHours: >= 1 } hours => $"{(int)hours.TotalHours} h {hours.Minutes:00}",
        { TotalMinutes: >= 1 } minutes => $"{(int)minutes.TotalMinutes} min",
        _ => "< 1 min",
    };

    private static string PriorityName(ProcessPriority priority) => priority switch
    {
        ProcessPriority.Idle => Loc.T("Idle"),
        ProcessPriority.BelowNormal => Loc.T("Below normal"),
        ProcessPriority.Normal => Loc.T("Normal"),
        ProcessPriority.AboveNormal => Loc.T("Above normal"),
        ProcessPriority.High => Loc.T("High"),
        ProcessPriority.Realtime => Loc.T("Realtime"),
        _ => "",
    };

    /// <summary>A priority other than the usual one is worth noticing: a raised one in amber, realtime in red.</summary>
    private static Brush PriorityBrush(ProcessPriority priority) => priority switch
    {
        ProcessPriority.AboveNormal or ProcessPriority.High => Palette.Power,
        ProcessPriority.Realtime => Palette.Stop,
        _ => Palette.Neutral,
    };

    // In privacy mode the command line is hidden from the list, so it is also left out of the search: a hidden text must not be findable.
    private static bool Matches(ProcessNode node, IReadOnlyList<string> search, CultureInfo culture) =>
        SearchMatcher.MatchesTerms(search, node.Name, node.Pid.ToString(culture), Privacy.Enabled ? null : node.CommandLine);

    private string Arrow(string column) => column != _sortColumn ? "" : _sortDescending ? Descending : Ascending;

    private void OnMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // The menu belongs to the list: point it at the row under the pointer, or show nothing between rows.
        var row = (e.OriginalSource as DependencyObject)?.FindAncestor<ContentPresenter>()?.Content as RowHolder<Row>;
        if (row is null)
        {
            e.Handled = true;
            return;
        }

        Rows.ContextMenu!.DataContext = row.Data;
        _menuOpen = true;
    }

    private void OnMenuClosing(object sender, ContextMenuEventArgs e) => _menuOpen = false;

    private static Row? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as Row;

    private async void OnEndTask(object sender, RoutedEventArgs e) => await EndAsync(RowOf(sender), wholeTree: false);

    private async void OnEndTree(object sender, RoutedEventArgs e) => await EndAsync(RowOf(sender), wholeTree: true);

    private async Task EndAsync(Row? row, bool wholeTree)
    {
        _menuOpen = false;
        if (row is null)
        {
            return;
        }

        var problem = await ProcessActions.EndAsync(row.Pid, row.Name, wholeTree, row.IsProtected);
        await RefreshAsync();
        if (problem is not null)
        {
            Summary.Text = problem;
        }
    }

    private void OnOpenLocation(object sender, RoutedEventArgs e) => ProcessActions.OpenLocation(RowOf(sender)?.Path);

    private void OnOpenFolder(object sender, RoutedEventArgs e) => ProcessActions.OpenLocation(RowOf(sender)?.Folder);

    private void OnSearchOnline(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            ProcessActions.SearchOnline(row.Name);
        }
    }

    private void OnCopyName(object sender, RoutedEventArgs e) => ProcessActions.Copy(RowOf(sender)?.Name);

    private void OnCopyPid(object sender, RoutedEventArgs e) =>
        ProcessActions.Copy(RowOf(sender)?.Pid.ToString(CultureInfo.InvariantCulture));

    private void OnCopyCommand(object sender, RoutedEventArgs e) => ProcessActions.Copy(RowOf(sender)?.Command);

    private sealed record BuiltList(IReadOnlyList<Row> Rows, double TotalPrivateGb);

    private sealed record Totals(double MemoryMb, double Cpu, int Threads, int Descendants, double WorkingSetMb = 0, int Handles = 0);

    private sealed record Row(
        int Pid, string Name, Thickness Indent, string Chevron, Visibility ChevronVisibility, string ChildText,
        string CpuText, Brush CpuColor, string MemoryText, Brush MemoryColor, string Threads, string Command,
        ImageSource? Icon, Visibility GlyphVisibility, bool IsProtected, Visibility ProtectedVisibility, string? Path, string? Folder,
        string WorkingSetText, string HandlesText, string RunningText, string PriorityText, Brush PriorityColor)
    {
        public bool HasPath => Path is not null;
        public bool HasFolder => Folder is not null;
        public bool HasCommand => Command.Length > 0;
    }
}
