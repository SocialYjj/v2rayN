using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Controls;
using ServiceLib.Services.Panel;
using v2rayN.Panel;

namespace v2rayN.Views;

public partial class PanelPortsView : UserControl, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _searchTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly Func<string, PanelTarget, Task> _activatePrimary;
    private PanelPortWorkspace? _workspace;
    private PanelPortRuntime? _runtime;
    private ILookup<string, TargetRow> _targetsByCategory = Enumerable.Empty<TargetRow>().ToLookup(row => row.Category);
    private List<TargetRow> _visibleTargets = [];
    private Dictionary<string, TargetRow> _visibleTrafficRows = new(StringComparer.Ordinal);
    private PanelTrafficReadVersion? _trafficReadVersion;
    private HashSet<PanelPortBinding> _listeningBindings = [];
    private string? _displayedPrimaryKey;
    private bool _visiblePortStatesDirty;
    private string? _managedPrimaryKey;
    private int _operationVersion;
    private Task? _workspaceLoad;
    private bool _busy;
    private bool _closed;
    private bool _refreshingMihomoSelections;

    private TargetRow? SelectedRow => targetList.SelectedItems.Count == 1 ? targetList.SelectedItem as TargetRow : null;

    private string? ActivePrimaryTargetKey
    {
        get
        {
            var primaryIndex = ConfigTextHandler.Config.IndexId;
            return primaryIndex == PanelTargetIdentity.ManagedProfileId ? _managedPrimaryKey : primaryIndex;
        }
    }

    public PanelPortsView(Func<string, PanelTarget, Task> activatePrimary)
    {
        _activatePrimary = activatePrimary;
        InitializeComponent();
        _searchTimer.Tick += (_, _) => FilterTargets();
        FilterTargets();
        statusText.Text = "导入聚合面板订阅可查看目标并设置本地端口。";
        _statusTimer.Tick += async (_, _) =>
        {
            RefreshActivePorts();
            await RefreshMihomoSelectionsAsync();
        };
        IsVisibleChanged += RefreshPrimaryOnVisibility;
    }

    private PanelPortRuntime GetOrCreateRuntime()
    {
        if (_runtime is null)
        {
            _runtime = new PanelPortRuntime(PanelTrafficLedger.Instance);
            _ = _runtime.MonitorUnexpectedExitsAsync(_lifetime.Token);
        }
        return _runtime;
    }

    private async void RefreshPrimaryOnVisibility(object sender, DependencyPropertyChangedEventArgs e)
    {
        _statusTimer.IsEnabled = IsVisible;
        if (!IsVisible || _workspaceLoad is null || _busy || _closed)
        {
            return;
        }
        var previousKey = _managedPrimaryKey;
        try
        {
            var key = await PanelPrimaryProfile.ReadManagedTargetKeyAsync();
            if (!_busy && !_closed && previousKey == _managedPrimaryKey)
            {
                _managedPrimaryKey = key;
                RefreshActivePorts();
            }
        }
        catch (Exception error)
        {
            Logging.SaveLog(nameof(PanelPortsView), error);
        }
    }

    private async void LoadWorkspace(object sender, RoutedEventArgs e) => await LoadWorkspaceAsync();

    private Task LoadWorkspaceAsync() => _workspaceLoad ??= RunOperationAsync("正在读取面板配置…", async () =>
    {
        _workspace = await Task.Run(PanelPortWorkspace.LoadAsync);
        _managedPrimaryKey = await PanelPrimaryProfile.ReadManagedTargetKeyAsync();
        await RefreshTargetsAsync();
        return _workspace is null
            ? "导入聚合面板订阅可查看目标并设置本地端口。"
            : SubscriptionStatus();
    });

    internal async Task StartPortsWithAppAsync()
    {
        await LoadWorkspaceAsync();
        if (_workspace is { StartPortsWithApp: true, Bindings.Count: > 0 } workspace)
        {
            await RunOperationAsync("正在恢复本地端口…", async () =>
            {
                var runtime = GetOrCreateRuntime();
                var failures = await Task.Run(() => runtime.ApplyConfiguredBindingsAsync(workspace, _lifetime.Token));
                var summary = $"已恢复 {runtime.ActiveBindings.Count} 个 SOCKS5 端口。";
                return summary + DescribeBindingFailures(failures);
            });
            Logging.SaveLog($"启动软件时开启本地端口 - {statusText.Text}");
        }
    }

    private async void SyncSubscription(object sender, RoutedEventArgs e)
    {
        var link = string.IsNullOrWhiteSpace(subscriptionLink.Password)
            ? _workspace?.Link
            : subscriptionLink.Password.Trim();
        if (link is null)
        {
            statusText.Text = "请粘贴聚合面板的订阅链接。";
            return;
        }

        await RunOperationAsync("正在同步面板订阅…", async () =>
        {
            var source = PanelSubscription.FromLink(link);
            var snapshot = await source.DownloadAsync(_lifetime.Token);
            var current = _workspace;
            var previousSource = current is not null ? PanelSubscription.FromLink(current.Link) : null;
            var replaced = current is not null && !source.SharesWorkspace(previousSource!, current.Snapshot, snapshot);
            var reservedMainPorts = PanelLocalPorts.ReservedMainPorts();
            PanelPortWorkspace nextWorkspace;
            PanelPortSyncResult syncResult;
            if (current is null || replaced)
            {
                syncResult = PanelPortConfiguration.ApplySuggestedBindings(snapshot, null, reservedMainPorts);
                nextWorkspace = new PanelPortWorkspace
                {
                    Link = link,
                    Snapshot = snapshot,
                    Bindings = syncResult.Bindings,
                    StartPortsWithApp = current?.StartPortsWithApp ?? false,
                };
            }
            else
            {
                var bindings = PanelPortConfiguration.MoveXrayOnlyRealityBindings(snapshot, current.Bindings);
                if (!source.Matches(previousSource!))
                {
                    var targetsById = snapshot.Targets.ToDictionary(target => target.Id, StringComparer.Ordinal);
                    bindings.RemoveAll(binding => !targetsById.TryGetValue(binding.TargetId, out var target)
                        || !target.Supports(binding.Core));
                }
                syncResult = PanelPortConfiguration.SyncSuggestedBindings(snapshot, current.Snapshot, bindings, reservedMainPorts);
                nextWorkspace = current with { Link = link, Snapshot = snapshot, Bindings = syncResult.Bindings };
            }

            var hadActiveBindings = _runtime is { ActiveBindings.Count: > 0 };
            await StopObsoleteBindingsAsync(nextWorkspace.Bindings);
            if (replaced)
            {
                await nextWorkspace.SaveReplacementAsync();
                _workspace = nextWorkspace;
            }
            else
            {
                await SaveWorkspaceAsync(nextWorkspace);
            }
            subscriptionLink.Clear();
            await RefreshTargetsAsync();
            var previousSaved = replaced ? " 订阅身份不同或无法确认，原工作区已在配置目录加密备份。" : "";
            var divergentPanelPorts = current is null || replaced
                ? 0
                : CountDivergentSuggestedPorts(snapshot, nextWorkspace.Bindings);
            var syncSummary = DescribePortSync(syncResult, initial: current is null || replaced, divergentPanelPorts);
            var applySummary = await ReapplyActiveBindingsIfNeededAsync(nextWorkspace, hadActiveBindings, " 点击「启动 / 应用全部」可应用新快照。");
            return SubscriptionStatus() + syncSummary + previousSaved + applySummary;
        });
    }

    private async void SyncPanelPorts(object sender, RoutedEventArgs e)
    {
        var current = _workspace;
        var link = string.IsNullOrWhiteSpace(subscriptionLink.Password)
            ? current?.Link
            : subscriptionLink.Password.Trim();
        if (link is null)
        {
            statusText.Text = "请先同步聚合面板订阅。";
            return;
        }

        await RunOperationAsync("正在从面板拉取最新端口映射…", async () =>
        {
            var source = PanelSubscription.FromLink(link);
            var snapshot = await source.DownloadAsync(_lifetime.Token);
            if (!PanelPortConfiguration.HasSuggestedPorts(snapshot))
            {
                return "当前面板订阅未设置端口映射，本地绑定保持不变。";
            }

            var previousSource = current is not null ? PanelSubscription.FromLink(current.Link) : null;
            var replaced = current is not null && !source.SharesWorkspace(previousSource!, current.Snapshot, snapshot);
            var syncResult = PanelPortConfiguration.ApplySuggestedBindings(
                snapshot, replaced ? null : current?.Bindings, PanelLocalPorts.ReservedMainPorts());
            if (syncResult.Bindings.Count == 0 && syncResult.SkippedConflictCount > 0)
            {
                return "面板端口均与 v2rayN 主节点端口冲突，未修改本地绑定。";
            }

            var hadActiveBindings = _runtime is { ActiveBindings.Count: > 0 };
            var nextWorkspace = current is null || replaced
                ? new PanelPortWorkspace
                {
                    Link = link,
                    Snapshot = snapshot,
                    Bindings = syncResult.Bindings,
                    StartPortsWithApp = current?.StartPortsWithApp ?? false,
                }
                : current with { Link = link, Snapshot = snapshot, Bindings = syncResult.Bindings };

            await StopObsoleteBindingsAsync(nextWorkspace.Bindings);
            if (replaced)
            {
                await nextWorkspace.SaveReplacementAsync();
                _workspace = nextWorkspace;
            }
            else
            {
                await SaveWorkspaceAsync(nextWorkspace);
            }
            subscriptionLink.Clear();
            await RefreshTargetsAsync();
            var conflicts = syncResult.SkippedConflictCount > 0
                ? $" 跳过 {syncResult.SkippedConflictCount} 个冲突端口。"
                : "";
            var previousSaved = replaced ? " 订阅身份不同或无法确认，原工作区已在配置目录加密备份。" : "";
            var applySummary = await ReapplyActiveBindingsIfNeededAsync(nextWorkspace, hadActiveBindings, " 点击「启动 / 应用全部」可应用变更。");
            return $"已从面板同步 {syncResult.Bindings.Count} 个端口映射。{conflicts}{previousSaved}{applySummary}";
        });
    }

    private async Task<string> ReapplyActiveBindingsIfNeededAsync(
        PanelPortWorkspace workspace, bool hadActiveBindings, string idleHint)
    {
        if (!hadActiveBindings)
        {
            return idleHint;
        }
        if (workspace.Bindings.Count == 0)
        {
            return " 原有监听已停止。";
        }
        var runtime = GetOrCreateRuntime();
        var failures = await Task.Run(() => runtime.ApplyConfiguredBindingsAsync(workspace, _lifetime.Token));
        var active = runtime.ActiveBindings;
        var portStatus = active.Count == 0
            ? " 没有正在监听的独立端口。"
            : $" 已自动重新应用 {active.Count} 个监听端口。";
        return portStatus + DescribeBindingFailures(failures);
    }

    private async Task StopObsoleteBindingsAsync(IReadOnlyList<PanelPortBinding> desiredBindings)
    {
        if (_runtime is not { } runtime)
        {
            return;
        }
        var desired = desiredBindings.ToHashSet();
        var obsolete = runtime.ActiveBindings.Where(active => !desired.Contains(active)).ToArray();
        foreach (var binding in obsolete)
        {
            await Task.Run(() => runtime.StopBindingAsync(binding, _lifetime.Token));
        }
    }

    private static int CountDivergentSuggestedPorts(PanelSnapshot snapshot, IReadOnlyList<PanelPortBinding> bindings)
    {
        var boundPortsByTarget = bindings.ToLookup(binding => binding.TargetId, binding => binding.Port, StringComparer.Ordinal);
        return snapshot.Targets.Count(target =>
            target.SuggestedPort is >= 1 and <= 65535 and var port
            && PanelPortConfiguration.Cores.Any(target.Supports)
            && !boundPortsByTarget[target.Id].Contains(port));
    }

    private static string DescribePortSync(PanelPortSyncResult result, bool initial, int divergentPanelPorts = 0)
    {
        var parts = new List<string>();
        if (initial)
        {
            if (result.AddedCount > 0)
            {
                parts.Add($"已载入 {result.AddedCount} 个面板端口映射");
            }
        }
        else
        {
            if (result.AddedCount > 0)
            {
                parts.Add($"新增 {result.AddedCount} 个面板端口");
            }
            if (result.UpdatedCount > 0)
            {
                parts.Add($"更新 {result.UpdatedCount} 个面板端口");
            }
            if (result.RemovedCount > 0)
            {
                parts.Add($"移除 {result.RemovedCount} 个面板端口");
            }
        }
        if (result.SkippedConflictCount > 0)
        {
            parts.Add($"跳过 {result.SkippedConflictCount} 个冲突端口");
        }
        if (!initial && divergentPanelPorts > 0)
        {
            parts.Add($"有 {divergentPanelPorts} 个目标与面板端口不一致（点击「同步面板端口」可按面板覆盖）");
        }
        return parts.Count == 0 ? "" : " " + string.Join("，", parts) + "。";
    }

    private void AddPort(object sender, RoutedEventArgs e)
    {
        if (_busy || SelectedRow is not { CoreOptions.Count: > 0 } row)
        {
            return;
        }
        var reusableDraft = row.PortEditors.Any(editor => editor.Saved is null && string.IsNullOrWhiteSpace(editor.PortText));
        if (!reusableDraft)
        {
            row.PortEditors.Add(new PortEditor(row, null, canDiscardDraft: true));
        }
        targetList.ScrollIntoView(row, localPortsColumn);
    }

    private async void HandlePortEditorKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyboardDevice.Modifiers == ModifierKeys.None
            && sender is TextBox { DataContext: PortEditor editor })
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                await CommitPortAsync(editor);
            }
        }
    }

    private async void ChangePortCore(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: PortEditor editor, SelectedValue: ECoreType core } picker
            || !(picker.IsDropDownOpen || picker.IsKeyboardFocusWithin))
        {
            return;
        }
        editor.SelectedCore = core;
        if (editor.Saved is { } saved && saved.Core != core)
        {
            await CommitPortAsync(editor);
        }
    }

    private Task CommitPortAsync(PortEditor editor)
    {
        if (_workspace is not { } workspace || !editor.CanEdit)
        {
            return Task.CompletedTask;
        }
        return RunOperationAsync("正在保存端口…", async () =>
        {
            var binding = editor.ReadBinding();
            await PersistBindingAsync(workspace, editor, binding);
            return $"已保存端口 {binding.Port}。";
        });
    }

    private async void TogglePort(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || sender is not Button { DataContext: PortEditor editor })
        {
            return;
        }
        if (editor.IsListening && editor.Saved is { } active && _runtime is { } runtime)
        {
            await RunOperationAsync("正在停止本地端口…", async () =>
            {
                await Task.Run(() => runtime.StopBindingAsync(active, _lifetime.Token));
                return $"端口 {active.Port} 已停止。";
            });
            return;
        }
        if (!editor.CanEdit)
        {
            return;
        }
        await RunOperationAsync("正在启动本地端口…", async () =>
        {
            var binding = editor.ReadBinding();
            var nextWorkspace = await PersistBindingAsync(workspace, editor, binding);
            var runtime = GetOrCreateRuntime();
            await Task.Run(() => runtime.StartBindingAsync(nextWorkspace, binding, _lifetime.Token));
            return $"端口 {binding.Port} 已监听。";
        });
    }

    private async void RemovePort(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || sender is not Button { DataContext: PortEditor { CanRemove: true } editor })
        {
            return;
        }
        await RunOperationAsync("正在移除端口绑定…", async () =>
        {
            await PersistBindingAsync(workspace, editor, null);
            editor.Row.PortEditors.Remove(editor);
            editor.Row.EnsurePortEditor();
            return "已移除端口绑定。";
        });
    }

    private async Task<PanelPortWorkspace> PersistBindingAsync(PanelPortWorkspace workspace, PortEditor editor, PanelPortBinding? binding)
    {
        if (binding != editor.Saved)
        {
            var bindings = workspace.Bindings.Where(current => current != editor.Saved).ToList();
            PanelPortBinding? replacedConflict = null;
            if (binding is not null)
            {
                PanelLocalPorts.EnsureSeparateFromMain([binding]);
                var conflict = bindings.FirstOrDefault(current => current.Port == binding.Port);
                if (conflict is not null)
                {
                    var isKnownTarget = workspace.Snapshot.Targets.Any(target => target.Id == conflict.TargetId);
                    if (!isKnownTarget)
                    {
                        bindings.Remove(conflict);
                        replacedConflict = conflict;
                    }
                    else
                    {
                        var owner = DescribeConflictOwner(workspace, conflict, binding.TargetId);
                        var confirmed = UI.ShowYesNo(
                            $"端口 {binding.Port} 当前已被{owner}占用。\n\n是否改为绑定到「{editor.Row.Name}」？") == MessageBoxResult.Yes;
                        if (!confirmed)
                        {
                            throw new InvalidDataException($"端口 {binding.Port} 已被{owner}占用。");
                        }
                        bindings.Remove(conflict);
                        replacedConflict = conflict;
                    }
                }
                bindings.Add(binding);
                PanelPortConfiguration.ValidatePorts(bindings);
            }
            if (replacedConflict is not null && _runtime is { } conflictRuntime)
            {
                await Task.Run(() => conflictRuntime.StopBindingAsync(replacedConflict, _lifetime.Token));
            }
            if (editor.Saved is { } previous && _runtime is { } runtime)
            {
                // A failed core can still own a pending restart for this binding.
                await Task.Run(() => runtime.StopBindingAsync(previous, _lifetime.Token));
            }
            var nextWorkspace = workspace with { Bindings = bindings };
            await SaveWorkspaceAsync(nextWorkspace);
            if (replacedConflict is not null)
            {
                await RefreshTargetsAsync();
            }
            else
            {
                editor.Accept(binding);
            }
            return nextWorkspace;
        }
        editor.Accept(binding);
        return workspace;
    }

    private static string DescribeConflictOwner(PanelPortWorkspace workspace, PanelPortBinding conflict, string currentTargetId)
    {
        if (conflict.TargetId == currentTargetId)
        {
            return "当前目标的另一条绑定";
        }
        var target = workspace.Snapshot.Targets.FirstOrDefault(item => item.Id == conflict.TargetId);
        if (target is null)
        {
            return "已下线的目标";
        }
        var category = target.Source == "vpngate" ? "VPN Gate" : target.Kind switch
        {
            "pool" => "节点池",
            "chain" => "链式代理",
            _ => "节点",
        };
        return $"「{target.Name}（{category}）」";
    }

    private async void SetPrimary(object sender, RoutedEventArgs e) => await SetSelectedPrimaryAsync();

    private Task SetSelectedPrimaryAsync()
    {
        if (_busy || _workspace is not { } workspace || SelectedRow is not { Target: { } target } row)
        {
            return Task.CompletedTask;
        }

        if (PanelPrimaryProfile.CoreFor(target) is null)
        {
            statusText.Text = "请选择支持 Xray 或 sing-box 的单节点作为主节点。";
            return Task.CompletedTask;
        }

        return RunOperationAsync("正在应用主节点…", async () =>
        {
            await _activatePrimary(workspace.Link, target);
            _managedPrimaryKey = row.PrimaryTargetKey;
            var mainPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
            return $"已设为主节点：{target.Name}。主节点本地端口 {mainPort}。";
        });
    }

    private async void HandleTargetShortcut(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: PortEditor or CoreOption or GroupCell })
        {
            return;
        }
        Task? operation = (e.KeyboardDevice.Modifiers, e.Key) switch
        {
            (ModifierKeys.None, Key.Enter) when !e.IsRepeat => SetSelectedPrimaryAsync(),
            (ModifierKeys.Control, Key.O) => TestSelectedTcpLatencyAsync(),
            (ModifierKeys.Control, Key.R) => TestSelectedProxyLatencyAsync(),
            (ModifierKeys.Control, Key.T) => TestSelectedSpeedAsync(),
            (ModifierKeys.Control, Key.I) => TestSelectedExitIpAsync(),
            _ => null,
        };
        if (operation is not null)
        {
            e.Handled = true;
            await operation;
        }
    }

    private void OpenTargetMenu(object sender, ContextMenuEventArgs e)
    {
        if (e.CursorLeft >= 0)
        {
            if (e.OriginalSource is not DependencyObject origin
                || ItemsControl.ContainerFromElement(targetList, origin) is not DataGridRow row)
            {
                e.Handled = true;
                return;
            }
            if (!row.IsSelected)
            {
                targetList.UnselectAll();
                targetList.SelectedItem = row.Item;
            }
        }

        var selection = targetList.SelectedItems.Cast<TargetRow>().ToArray();
        if (selection.Length == 0)
        {
            e.Handled = true;
            return;
        }

        var selected = SelectedRow;
        var canTestProxy = !_busy && selection.Any(row => row.CanTestProxy);
        menuSetPrimary.IsEnabled = !_busy && PanelPrimaryProfile.CoreFor(selected?.Target) is not null;
        menuViewNode.Visibility = selected is { Category: "node", Target: not null } ? Visibility.Visible : Visibility.Collapsed;
        menuTcpLatency.IsEnabled = !_busy && selection.Any(row => row.CanTestTcp);
        menuProxyLatency.IsEnabled = canTestProxy;
        menuSpeed.IsEnabled = canTestProxy;
        menuExitIp.IsEnabled = canTestProxy;
        menuAddPort.IsEnabled = !_busy && selected is { CoreOptions.Count: > 0 };
        menuCopyEndpoints.IsEnabled = selection.Any(row => row.ServerEndpoint is not null);
        menuCopyProxy.IsEnabled = selection.Any(row => row.ListeningProxyAddresses.Any());
    }

    private void SelectAllTargets(object sender, RoutedEventArgs e) => targetList.SelectAll();

    private void CopyTargetNames(object sender, RoutedEventArgs e) =>
        WindowsUtils.SetClipboardData(string.Join(Environment.NewLine, targetList.SelectedItems.Cast<TargetRow>().Select(row => row.Name)));

    private void CopyTargetEndpoints(object sender, RoutedEventArgs e) =>
        WindowsUtils.SetClipboardData(string.Join(Environment.NewLine,
            targetList.SelectedItems.Cast<TargetRow>().Select(row => row.ServerEndpoint).OfType<string>()));

    private void CopyLocalProxyAddresses(object sender, RoutedEventArgs e) =>
        WindowsUtils.SetClipboardData(string.Join(Environment.NewLine,
            targetList.SelectedItems.Cast<TargetRow>().SelectMany(row => row.ListeningProxyAddresses)));

    private async Task SaveWorkspaceAsync(PanelPortWorkspace workspace)
    {
        await Task.Run(workspace.SaveAsync);
        _workspace = workspace;
    }

    private async void ChangeStartPortsWithApp(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace)
        {
            return;
        }

        var startWithApp = startPortsWithApp.IsChecked == true;
        await RunOperationAsync("正在保存端口启动设置…", async () =>
        {
            await SaveWorkspaceAsync(workspace with { StartPortsWithApp = startWithApp });
            return startWithApp ? "已设置启动软件时开启端口。" : "已关闭随软件启动端口。";
        });
        startPortsWithApp.IsChecked = _workspace.StartPortsWithApp;
    }

    private async void ApplyPorts(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace)
        {
            statusText.Text = "请先同步聚合面板订阅。";
            return;
        }
        await StartConfiguredPortsAsync(workspace);
    }

    private Task StartConfiguredPortsAsync(PanelPortWorkspace workspace) =>
        RunOperationAsync("正在应用订阅配置…", async () =>
        {
            string primaryStatus;
            try
            {
                primaryStatus = await PanelPrimaryProfile.RefreshActiveAsync(workspace, _activatePrimary);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or JsonException or Win32Exception
                or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                Logging.SaveLog(nameof(PanelPortsView), error);
                primaryStatus = error is InvalidDataException ? $"主节点更新失败：{error.Message} " : "主节点更新失败，详情见日志。";
            }
            if (workspace.Bindings.Count == 0 && _runtime is null)
            {
                return primaryStatus + "没有要启动的独立端口。";
            }
            var runtime = GetOrCreateRuntime();
            var failures = await Task.Run(() => runtime.ApplyConfiguredBindingsAsync(workspace, _lifetime.Token));
            var active = runtime.ActiveBindings;
            var portStatus = active.Count == 0 ? "没有正在监听的独立端口。"
                : $"{active.Count} 个 SOCKS5 端口已监听 127.0.0.1，使用 {active.Select(binding => binding.Core).Distinct().Count()} 种内核。";
            return primaryStatus + portStatus + DescribeBindingFailures(failures);
        });

    private static string DescribeBindingFailures(IReadOnlyList<PanelBindingFailure> failures)
    {
        if (failures.Count == 0)
        {
            return "";
        }
        foreach (var failure in failures)
        {
            Logging.SaveLog($"本地端口 {failure.Binding.Port} 未应用：{failure.Reason}");
        }
        var details = string.Join("；", failures.Take(3).Select(failure => $"{failure.Binding.Port}：{failure.Reason}"));
        return $" {failures.Count} 个绑定未应用：{details}{(failures.Count > 3 ? "；其余端口见日志。" : "。")}";
    }

    private async void StopPorts(object sender, RoutedEventArgs e)
    {
        await RunOperationAsync("正在停止本地端口…", async () =>
        {
            if (_runtime is not null)
            {
                await Task.Run(_runtime.StopAsync);
            }
            return "本地端口已停止。";
        });
    }

    private async Task RunOperationAsync(string caption, Func<Task<string>> operation)
    {
        if (_busy || _closed)
        {
            return;
        }
        _busy = true;
        _operationVersion++;
        IsEnabled = false;
        statusText.Text = caption;
        try
        {
            statusText.Text = await operation();
        }
        catch (Exception error) when (error is InvalidDataException or PanelCoreUnavailableException)
        {
            statusText.Text = error.Message;
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) when (error is IOException or CryptographicException or JsonException or Win32Exception
            or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            statusText.Text = $"操作失败（{error.GetType().Name}）。";
        }
        finally
        {
            _busy = false;
            _visiblePortStatesDirty = true;
            IsEnabled = !_closed;
            RefreshActivePorts();
        }
    }

    private string SubscriptionStatus() => $"已导入 {_workspace!.Snapshot.Targets.Count} 个目标。";

    private async Task RefreshTargetsAsync()
    {
        var workspace = _workspace;
        syncPanelPortsButton.IsEnabled = workspace is not null;
        startPortsWithApp.IsEnabled = workspace is not null;
        startPortsWithApp.IsChecked = workspace?.StartPortsWithApp ?? false;
        if (workspace is null)
        {
            return;
        }

        // The row models have no WPF thread affinity until their collections are bound.
        var (targets, pools) = await Task.Run(() => (BuildTargetRows(workspace), PanelPoolSettings.Read(workspace)), _lifetime.Token);
        _lifetime.Token.ThrowIfCancellationRequested();
        _targetsByCategory = targets;
        SetPoolSettings(pools);
        FilterTargets();
    }

    private static ILookup<string, TargetRow> BuildTargetRows(PanelPortWorkspace workspace)
    {
        var endpoint = PanelSubscription.FromLink(workspace.Link).Endpoint;
        var bindings = workspace.Bindings.ToLookup(binding => binding.TargetId, StringComparer.Ordinal);
        var layouts = PanelRouteLayout.Build(workspace.Snapshot);
        var rows = new List<TargetRow>(layouts.Count);
        foreach (var layout in layouts)
        {
            var target = layout.Target;
            var row = new TargetRow(target.Id, target, bindings[target.Id],
                PanelTargetIdentity.ForTarget(endpoint, target.Id), layout);
            foreach (var transit in layout.AttachedTransitTargets)
            {
                foreach (var binding in bindings[transit.Id].OrderBy(binding => binding.Port))
                {
                    row.PortEditors.Add(new PortEditor(row, binding, transitTarget: transit));
                }
            }
            rows.Add(row);
        }
        var known = workspace.Snapshot.Targets.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
        rows.AddRange(bindings.Where(group => !known.Contains(group.Key))
            .Select(group => new TargetRow(group.Key, null, group, null)));
        return rows.ToLookup(row => row.Category, StringComparer.Ordinal);
    }

    private void ChangeTargetCategory(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == targetKind)
        {
            FilterTargets();
        }
    }

    private void ScheduleTargetSearch(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void FilterTargets()
    {
        _searchTimer.Stop();
        if (targetList is null || targetSearch is null)
        {
            return;
        }
        var category = (targetKind.SelectedItem as TabItem)?.Tag as string ?? "node";
        ConfigureTargetColumns(category);
        var search = targetSearch.Text.Trim();
        var candidates = _targetsByCategory[category];
        if (search.Length > 0 && category == "chain")
        {
            ReadListeningBindings();
            foreach (var row in candidates)
            {
                row.UpdateActive(_listeningBindings);
                UpdateGroupRow(row);
            }
        }
        var listed = candidates.Where(row => search.Length == 0 || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || row.TypeLabel.Contains(search, StringComparison.OrdinalIgnoreCase)
                || row.Server?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                || row.Upstream?.Label.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                || row.Landing?.Label.Contains(search, StringComparison.OrdinalIgnoreCase) == true).ToList();
        if (_visibleTargets.SequenceEqual(listed))
        {
            return;
        }
        var selectedIds = targetList.SelectedItems.Cast<TargetRow>().Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        _visibleTargets = listed;
        _visiblePortStatesDirty = true;
        _visibleTrafficRows = listed.Where(row => row.PrimaryTargetKey is not null)
            .ToDictionary(row => row.PrimaryTargetKey!, StringComparer.Ordinal);
        _trafficReadVersion = null;
        RefreshActivePorts();
        UpdateVisibleGroupRows();
        targetList.ItemsSource = listed;
        foreach (var row in listed.Where(row => selectedIds.Contains(row.Id)))
        {
            targetList.SelectedItems.Add(row);
        }
        if (targetList.SelectedItems.Count == 0)
        {
            targetList.SelectedItem = listed.FirstOrDefault();
        }
    }

    private void ConfigureTargetColumns(string category)
    {
        static Visibility Show(bool enabled) => enabled ? Visibility.Visible : Visibility.Collapsed;
        var single = category == "node";
        var vpnGate = category == "vpngate";
        var pool = category == "pool";
        var chain = category == "chain";
        protocolColumn.Visibility = tlsColumn.Visibility = Show(single);
        addressColumn.Visibility = remotePortColumn.Visibility = transportColumn.Visibility = Show(single || vpnGate);
        strategyColumn.Visibility = memberCountColumn.Visibility = poolMemberColumn.Visibility = Show(pool);
        upstreamColumn.Visibility = landingColumn.Visibility = Show(chain);
        todayUploadColumn.Visibility = todayDownloadColumn.Visibility
            = totalUploadColumn.Visibility = totalDownloadColumn.Visibility
            = Show(ConfigTextHandler.Config.GuiItem.EnableStatistics);
        nameColumn.Header = category switch
        {
            "pool" => "池名",
            "chain" => "链式代理",
            "vpngate" => "节点名称",
            _ => "别名",
        };
        addressColumn.Header = vpnGate ? "服务器地址" : "地址";
    }

    private void RefreshActivePorts()
    {
        if (_busy || _closed)
        {
            return;
        }
        ReadListeningBindings();
        var primaryKey = ActivePrimaryTargetKey;
        if (_visiblePortStatesDirty || _displayedPrimaryKey != primaryKey)
        {
            _visiblePortStatesDirty = false;
            _displayedPrimaryKey = primaryKey;
            foreach (var row in _visibleTargets)
            {
                if (row.UpdateActive(_listeningBindings))
                {
                    UpdateGroupRow(row);
                }
                row.MarkPrimary(primaryKey);
            }
        }

        if (!ConfigTextHandler.Config.GuiItem.EnableStatistics || _visibleTrafficRows.Count == 0)
        {
            _trafficReadVersion = null;
            return;
        }
        var (version, changes) = PanelTrafficLedger.Instance.ReadChangesFor(_visibleTrafficRows.Keys, _trafficReadVersion);
        _trafficReadVersion = version;
        if (changes is not null)
        {
            foreach (var (key, traffic) in changes)
            {
                _visibleTrafficRows[key].UpdateTraffic(traffic);
            }
        }
    }

    private void ReadListeningBindings()
    {
        var active = _runtime?.ActiveBindings ?? [];
        if (active.Count != _listeningBindings.Count || !_listeningBindings.IsSupersetOf(active))
        {
            _listeningBindings = active.ToHashSet();
            _visiblePortStatesDirty = true;
        }
    }

    private async Task RefreshMihomoSelectionsAsync()
    {
        if (_busy || _closed || _refreshingMihomoSelections || _runtime is not { } runtime)
        {
            return;
        }
        _refreshingMihomoSelections = true;
        var operationVersion = _operationVersion;
        try
        {
            var groups = await runtime.ReadMihomoGroupsAsync(_lifetime.Token);
            if (!_busy && !_closed && operationVersion == _operationVersion)
            {
                UpdateMihomoGroupRows(groups);
            }
        }
        catch (OperationCanceledException) when (_closed) { }
        finally
        {
            _refreshingMihomoSelections = false;
        }
    }

    public void Dispose()
    {
        _closed = true;
        _statusTimer.Stop();
        _searchTimer.Stop();
        _lifetime.Cancel();
        _runtime?.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed record CoreOption(ECoreType Core, string Label);

    private sealed class TargetRow : INotifyPropertyChanged
    {
        private int? _testedLatencyMs;
        private double? _testedSpeed;
        private string? _testedExitDetails;
        private (long Pools, long Live) _groupRevision = (-1, -1);
        public PanelTrafficTotals Traffic { get; private set; }
        public TargetRow(string id, PanelTarget? target, IEnumerable<PanelPortBinding> bindings, string? primaryTargetKey,
            PanelRouteLayout? layout = null)
        {
            Id = id;
            Target = target;
            PrimaryTargetKey = primaryTargetKey;
            Category = layout?.Category ?? "node";
            MemberCount = layout?.MemberCount;
            TypeLabel = target?.Protocol?.ToUpperInvariant() ?? "—";
            if (Category == "pool" && target?.Mihomo is { } poolName)
            {
                PoolMember = new GroupCell([poolName], includePoolDetails: false);
            }
            if (layout is { Category: "chain" })
            {
                Upstream = new GroupCell(layout.UpstreamNames);
                Landing = layout.LandingLabel is { } address
                    ? new GroupCell([], address)
                    : new GroupCell(target?.Mihomo is { } landingName ? [landingName] : []);
            }
            CoreOptions = target is null ? [] : PanelPortConfiguration.Cores.Where(target.Supports)
                .Select(core => new CoreOption(core, PanelPortConfiguration.CoreLabel(core))).ToArray();
            PortEditors = new ObservableCollection<PortEditor>(bindings.OrderBy(binding => binding.Port)
                .Select(binding => new PortEditor(this, binding)));
            EnsurePortEditor();
        }

        public string Id { get; }
        public PanelTarget? Target { get; }
        public string? PrimaryTargetKey { get; }
        public string Category { get; }
        public int? MemberCount { get; }
        public GroupCell? PoolMember { get; }
        public GroupCell? Upstream { get; }
        public GroupCell? Landing { get; }
        public IReadOnlyList<CoreOption> CoreOptions { get; }
        public ObservableCollection<PortEditor> PortEditors { get; }
        public bool IsActive { get; private set; }
        public bool IsMihomoListening { get; private set; }
        public string Name => Target?.Name ?? "已下线的目标";
        public string TypeLabel { get; }
        public string? Server => Target?.Server;
        public int? RemotePort => Target?.RemotePort;
        public string? Transport => Target?.Transport;
        public string? Tls => Target?.Tls;
        public int? LatencyMs => _testedLatencyMs ?? Target?.LatencyMs;
        public string? Delay => LatencyMs switch
        {
            null => null,
            < 0 => "-1",
            int latency => $"{latency} ms",
        };
        public double? SpeedMbPerSecond => _testedSpeed ?? Target?.SpeedMbPerSecond;
        public string DownloadSpeed => _testedSpeed is <= 0 ? "-1" : SpeedMbPerSecond?.ToString("0.##") ?? "—";
        public string TodayUpload => FormatTraffic(Traffic.TodayUpload);
        public string TodayDownload => FormatTraffic(Traffic.TodayDownload);
        public string TotalUpload => FormatTraffic(Traffic.TotalUpload);
        public string TotalDownload => FormatTraffic(Traffic.TotalDownload);
        public string ExitDetails => _testedExitDetails ?? SnapshotExitDetails;
        private string SnapshotExitDetails => Target?.ExitIp is not { Length: > 0 } ip
            ? "—"
            : string.IsNullOrWhiteSpace(Target.IpLocation) ? ip : $"{ip} · {Target.IpLocation}";
        public string? ServerEndpoint => Server is { Length: > 0 } host && RemotePort is > 0
            ? $"{(host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host)}:{RemotePort}"
            : null;
        public bool CanTestTcp => ServerEndpoint is not null && Transport is not ("QUIC" or "UDP" or "H3");
        public bool CanTestProxy => CoreOptions.Count > 0;
        public IEnumerable<string> ListeningProxyAddresses => PortEditors.Where(editor => editor.IsListening)
            .Select(editor => editor.Saved!.Port).Order().Select(port => $"socks5://127.0.0.1:{port}");
        public event PropertyChangedEventHandler? PropertyChanged;

        public void EnsurePortEditor()
        {
            if (CoreOptions.Count > 0 && !PortEditors.Any(editor => editor.TargetId == Id))
            {
                PortEditors.Add(new PortEditor(this, null));
            }
        }

        public void MarkPrimary(string? primaryTargetKey)
        {
            var isActive = PrimaryTargetKey is not null && PrimaryTargetKey == primaryTargetKey;
            if (IsActive != isActive)
            {
                IsActive = isActive;
                NotifyPropertyChanged(nameof(IsActive));
            }
        }

        public void RecordLatency(int latencyMs)
        {
            _testedLatencyMs = latencyMs;
            NotifyPropertyChanged(nameof(LatencyMs));
            NotifyPropertyChanged(nameof(Delay));
        }

        public void RecordSpeed(double speed)
        {
            _testedSpeed = speed;
            NotifyPropertyChanged(nameof(SpeedMbPerSecond));
            NotifyPropertyChanged(nameof(DownloadSpeed));
        }

        public void RecordExitDetails(string exitDetails)
        {
            _testedExitDetails = exitDetails;
            NotifyPropertyChanged(nameof(ExitDetails));
        }

        public void UpdateTraffic(PanelTrafficTotals traffic)
        {
            if (Traffic == traffic)
            {
                return;
            }
            Traffic = traffic;
            NotifyPropertyChanged(nameof(Traffic));
            NotifyPropertyChanged(nameof(TodayUpload));
            NotifyPropertyChanged(nameof(TodayDownload));
            NotifyPropertyChanged(nameof(TotalUpload));
            NotifyPropertyChanged(nameof(TotalDownload));
        }

        private static string FormatTraffic(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024d:0.0} KB",
            _ => Utils.HumanFy(bytes / 1024),
        };

        public bool UpdateActive(IReadOnlySet<PanelPortBinding> active)
        {
            var wasListening = IsMihomoListening;
            IsMihomoListening = false;
            for (var i = 0; i < PortEditors.Count; i++)
            {
                var editor = PortEditors[i];
                if (editor.Saved is { } binding && active.Contains(binding))
                {
                    IsMihomoListening |= binding.Core == ECoreType.mihomo;
                    editor.MarkListening(true);
                }
                else
                {
                    editor.MarkListening(false);
                }
            }
            return wasListening != IsMihomoListening;
        }

        public void UpdateMihomoGroups(IReadOnlyDictionary<string, PanelPoolSettings> pools,
            IReadOnlyDictionary<string, PanelMihomoGroup> groups, (long Pools, long Live) revision)
        {
            if (_groupRevision == revision)
            {
                return;
            }
            _groupRevision = revision;
            PoolMember?.UpdateGroups(pools, groups);
            Upstream?.UpdateGroups(pools, groups);
            Landing?.UpdateGroups(pools, groups);
        }

        private void NotifyPropertyChanged(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    private sealed class PortEditor(TargetRow row, PanelPortBinding? saved, bool canDiscardDraft = false,
        PanelTarget? transitTarget = null) : INotifyPropertyChanged
    {
        private string _portText = saved?.Port.ToString(CultureInfo.InvariantCulture) ?? "";

        public TargetRow Row { get; } = row;
        public string TargetId => transitTarget?.Id ?? Row.Id;
        public IReadOnlyList<CoreOption> CoreOptions => Row.CoreOptions;
        public bool HasCoreChoice => CoreOptions.Count > 1;
        public string FixedCoreLabel => CoreOptions.Count == 1 ? CoreOptions[0].Label : "—";
        public PanelPortBinding? Saved { get; private set; } = saved;
        public ECoreType? SelectedCore { get; set; } = saved?.Core ?? row.CoreOptions.FirstOrDefault()?.Core;
        public bool IsListening { get; private set; }
        public bool CanEdit => CoreOptions.Count > 0 && !IsListening;
        public bool CanToggle => IsListening || (CanEdit && !string.IsNullOrWhiteSpace(PortText));
        public bool ShowRemove => Saved is not null || canDiscardDraft;
        public bool CanRemove => !IsListening;
        public string ListenerAction => IsListening ? "停止" : "启动";
        public string ListenerStatus => IsListening ? "停止此端口的监听" : "启动此端口的监听";
        public string PortEditingHint => transitTarget is not null
            ? $"前置端口 · {transitTarget.Name}"
            : Saved is null && Row.Target?.SuggestedPort is >= 1 and <= 65535 and var suggested
                ? $"面板建议端口：{suggested}。输入端口后按 Enter 保存，也可直接启动。"
                : "输入端口后按 Enter 保存，也可直接启动。";

        public string PortText
        {
            get => _portText;
            set
            {
                if (value == _portText)
                {
                    return;
                }
                _portText = value;
                NotifyPropertyChanged(nameof(PortText));
                NotifyPropertyChanged(nameof(CanToggle));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public PanelPortBinding ReadBinding()
        {
            if (!int.TryParse(PortText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            {
                throw new InvalidDataException("请输入 1 到 65535 之间的端口号。");
            }
            if (SelectedCore is not { } core || !CoreOptions.Any(option => option.Core == core))
            {
                throw new InvalidDataException("请选择支持该节点的内核。");
            }
            return new PanelPortBinding(port, TargetId, core);
        }

        public void Accept(PanelPortBinding? binding)
        {
            Saved = binding;
            if (binding is not null)
            {
                PortText = binding.Port.ToString(CultureInfo.InvariantCulture);
            }
            NotifyPropertyChanged(nameof(ShowRemove));
            NotifyPropertyChanged(nameof(PortEditingHint));
        }

        public void MarkListening(bool listening)
        {
            if (IsListening == listening)
            {
                return;
            }
            IsListening = listening;
            NotifyPropertyChanged(nameof(CanEdit));
            NotifyPropertyChanged(nameof(CanToggle));
            NotifyPropertyChanged(nameof(CanRemove));
            NotifyPropertyChanged(nameof(ListenerAction));
            NotifyPropertyChanged(nameof(ListenerStatus));
        }

        private void NotifyPropertyChanged(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}
