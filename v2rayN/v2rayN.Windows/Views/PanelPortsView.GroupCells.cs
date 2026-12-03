using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ServiceLib.Services.Panel;
using v2rayN.Panel;

namespace v2rayN.Views;

public partial class PanelPortsView
{
    private IReadOnlyDictionary<string, PanelPoolSettings> _poolSettings = new Dictionary<string, PanelPoolSettings>();
    private IReadOnlyDictionary<string, PanelMihomoGroup> _liveGroups = GroupCell.NoGroups;
    private long _poolSettingsRevision;
    private long _liveGroupsRevision;

    private void SetPoolSettings(IReadOnlyDictionary<string, PanelPoolSettings> pools)
    {
        _poolSettings = pools;
        _poolSettingsRevision++;
    }

    private void UpdateMihomoGroupRows(IReadOnlyDictionary<string, PanelMihomoGroup> groups)
    {
        if (_liveGroups.Count == groups.Count && groups.All(group => _liveGroups.GetValueOrDefault(group.Key) == group.Value))
        {
            return;
        }
        _liveGroups = groups;
        _liveGroupsRevision++;
        UpdateVisibleGroupRows();
    }

    private void UpdateVisibleGroupRows()
    {
        foreach (var row in _visibleTargets)
        {
            UpdateGroupRow(row);
        }
    }

    private void UpdateGroupRow(TargetRow row) =>
        row.UpdateMihomoGroups(_poolSettings, row.IsMihomoListening ? _liveGroups : GroupCell.NoGroups,
            (_poolSettingsRevision, row.IsMihomoListening ? _liveGroupsRevision : 0));

    private void ShowPoolMenu(Button anchor, IReadOnlyList<PanelPoolSettings> pools, Action<ItemCollection, PanelPoolSettings> addChoices)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            MaxHeight = 420,
            Style = (Style)FindResource("DefContextMenu"),
        };
        foreach (var pool in pools)
        {
            if (pools.Count == 1)
            {
                addChoices(menu.Items, pool);
            }
            else
            {
                var poolItem = new MenuItem { Header = pool.Name };
                addChoices(poolItem.Items, pool);
                menu.Items.Add(poolItem);
            }
        }
        menu.IsOpen = true;
    }

    private void OpenStrategyMenu(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GroupCell { HasPools: true } cell } button && !_busy && !_closed)
        {
            ShowPoolMenu(button, cell.Pools, AddStrategyOptions);
        }
    }

    private void OpenMemberMenu(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GroupCell { CanChooseMember: true } cell } button && !_busy && !_closed)
        {
            ShowPoolMenu(button, cell.Pools.Where(pool => pool.CanChooseMember).ToArray(), AddMemberOptions);
        }
    }

    private void AddMemberOptions(ItemCollection options, PanelPoolSettings pool)
    {
        foreach (var member in pool.Members)
        {
            var option = new MenuItem
            {
                Header = GroupCell.MemberLabel(member),
                ToolTip = member,
                IsCheckable = true,
                IsChecked = member == pool.PreferredMember,
            };
            option.Click += async (_, _) => await SavePoolMemberAsync(pool.Name, member);
            options.Add(option);
        }
    }

    private void AddStrategyOptions(ItemCollection options, PanelPoolSettings pool)
    {
        foreach (var (strategy, label) in PanelPoolSettings.StrategyNames)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = strategy == pool.Strategy };
            item.Click += async (_, _) => await SavePoolStrategyAsync(pool.Name, strategy);
            options.Add(item);
        }
        if (pool.PreferredMember is not null)
        {
            options.Add(new Separator());
            var clearPreferred = new MenuItem
            {
                Header = "清除首选节点",
                ToolTip = pool.Strategy == "select" ? "使用订阅中的首个成员" : "由当前策略选择成员",
            };
            clearPreferred.Click += async (_, _) => await SavePoolMemberAsync(pool.Name, null);
            options.Add(clearPreferred);
        }
    }

    private Task SavePoolStrategyAsync(string groupName, string strategy)
    {
        var current = _workspace?.PoolPreferences.GetValueOrDefault(groupName);
        var preference = new PanelPoolPreference(strategy, strategy == "load-balance" ? null : current?.Member);
        return SavePoolPreferenceAsync(groupName, preference);
    }

    private Task SavePoolMemberAsync(string groupName, string? member)
    {
        var strategy = _workspace?.PoolPreferences.GetValueOrDefault(groupName)?.Strategy;
        return SavePoolPreferenceAsync(groupName, new PanelPoolPreference(strategy, member));
    }

    private Task SavePoolPreferenceAsync(string groupName, PanelPoolPreference preference)
    {
        if (_workspace is not { } workspace)
        {
            return Task.CompletedTask;
        }

        return RunOperationAsync("正在应用节点池设置…", async () =>
        {
            var nextWorkspace = workspace.WithPoolPreference(groupName, preference);
            await SaveWorkspaceAsync(nextWorkspace);
            SetPoolSettings(await Task.Run(() => PanelPoolSettings.Read(nextWorkspace), _lifetime.Token));
            UpdateVisibleGroupRows();
            try
            {
                if (_runtime is { } runtime
                    && await Task.Run(() => runtime.ApplyPoolPreferenceAsync(nextWorkspace, groupName, _lifetime.Token)))
                {
                    UpdateMihomoGroupRows(await runtime.ReadMihomoGroupsAsync(_lifetime.Token));
                    return $"「{groupName}」设置已应用。";
                }
                return $"「{groupName}」设置已保存，启动端口时应用。";
            }
            catch (Exception error) when (error is InvalidDataException or PanelCoreUnavailableException)
            {
                return $"设置已保存，当前端口未应用。{error.Message}";
            }
        });
    }

    private sealed class GroupCell(IReadOnlyList<string> routeNames, string? idleLabel = null, bool includePoolDetails = true) : INotifyPropertyChanged
    {
        public static IReadOnlyDictionary<string, PanelMihomoGroup> NoGroups { get; } = new Dictionary<string, PanelMihomoGroup>();

        private string _label = idleLabel ?? (routeNames.Count == 0 ? "—" : string.Join(" / ", routeNames));
        private string _details = "";
        private string _toolTip = "";
        private string _strategyLabel = "";

        public string Label => _label;
        public string Details => _details;
        public string ToolTip => _toolTip;
        public string StrategyLabel => _strategyLabel;
        public IReadOnlyList<PanelPoolSettings> Pools { get; private set; } = [];
        public bool HasPools => Pools.Count > 0;
        public bool CanChooseMember => Pools.Any(pool => pool.CanChooseMember);
        public bool CanChangeStageStrategy => includePoolDetails && HasPools;
        public event PropertyChangedEventHandler? PropertyChanged;

        public void UpdateGroups(IReadOnlyDictionary<string, PanelPoolSettings> pools, IReadOnlyDictionary<string, PanelMihomoGroup> groups)
        {
            var hadPools = HasPools;
            var couldChooseMember = CanChooseMember;
            Pools = routeNames.Select(pools.GetValueOrDefault).OfType<PanelPoolSettings>().ToArray();
            var names = new List<string>();
            var details = new List<string>();
            var hasDefaultMember = false;
            foreach (var name in routeNames)
            {
                if (!pools.TryGetValue(name, out var pool))
                {
                    names.Add(name);
                    continue;
                }
                var liveGroup = groups.GetValueOrDefault(name);
                var liveMember = liveGroup is not null ? PanelMihomoSelections.ResolveSelection(groups, liveGroup) : null;
                hasDefaultMember |= liveMember is null;
                names.Add(liveMember ?? PreviewMember(pool, pools));
                if (includePoolDetails)
                {
                    var strategy = liveGroup is null ? pool.StrategyLabel : PanelPoolSettings.StrategyNames.GetValueOrDefault(liveGroup.Strategy, pool.StrategyLabel);
                    details.Add($"{name} · {strategy}");
                }
            }

            var label = names.Count > 0 ? string.Join(" / ", names.Select(MemberLabel)) : idleLabel ?? "—";
            if (hasDefaultMember)
            {
                details.Add("默认");
            }

            SetText(ref _label, label, nameof(Label));
            SetText(ref _details, string.Join(" · ", details), nameof(Details));
            SetText(ref _toolTip, string.Join(Environment.NewLine, names.Concat(details).DefaultIfEmpty(label)), nameof(ToolTip));
            SetText(ref _strategyLabel, Pools.Count == 1 ? Pools[0].StrategyLabel : "", nameof(StrategyLabel));
            if (HasPools != hadPools)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasPools)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanChangeStageStrategy)));
            }
            if (CanChooseMember != couldChooseMember)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanChooseMember)));
            }
        }

        private static string PreviewMember(PanelPoolSettings pool, IReadOnlyDictionary<string, PanelPoolSettings> pools)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { pool.Name };
            while (pool.DefaultMember is { } member && visited.Add(member))
            {
                if (!pools.TryGetValue(member, out var nestedPool))
                {
                    return member;
                }
                pool = nestedPool;
            }
            return pool.Strategy == "load-balance" ? "按连接分配" : "—";
        }

        public static string MemberLabel(string name)
        {
            var separator = name.LastIndexOf(" → ", StringComparison.Ordinal);
            return name.StartsWith("🔗 ", StringComparison.Ordinal) && separator >= 0 ? name[(separator + 3)..] : name;
        }

        private void SetText(ref string current, string text, string property)
        {
            if (current != text)
            {
                current = text;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
            }
        }
    }
}
