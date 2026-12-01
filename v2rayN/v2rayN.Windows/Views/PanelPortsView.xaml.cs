using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Controls;
using ServiceLib.Helper;
using ServiceLib.Services;
using ServiceLib.Services.Panel;
using v2rayN.Panel;

namespace v2rayN.Views;

public partial class PanelPortsView : UserControl, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Func<string, PanelTarget, Task> _activatePrimary;
    private PanelPortWorkspace? _workspace;
    private PanelPortRuntime? _runtime;
    private List<TargetRow> _targets = [];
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
        FilterTargets(this, new RoutedEventArgs());
        statusText.Text = "导入聚合面板订阅可查看目标并设置本地端口。";
        _statusTimer.Tick += async (_, _) =>
        {
            RefreshActivePorts();
            await RefreshMihomoSelectionsAsync();
        };
        IsVisibleChanged += RefreshPrimaryOnVisibility;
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
        RefreshTargets();
        return _workspace is null
            ? "导入聚合面板订阅可查看目标并设置本地端口。"
            : SubscriptionStatus();
    });

    internal async Task StartPortsWithAppAsync()
    {
        await LoadWorkspaceAsync();
        if (_workspace is { StartPortsWithApp: true, Bindings.Count: > 0 } workspace)
        {
            await StartConfiguredPortsAsync(workspace);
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
            var nextWorkspace = _workspace is { } current && source.Matches(PanelSubscription.FromLink(current.Link))
                ? current with { Link = link, Snapshot = snapshot }
                : new PanelPortWorkspace
                {
                    Link = link,
                    Snapshot = snapshot,
                    Bindings = SuggestedBindings(snapshot),
                    StartPortsWithApp = _workspace?.StartPortsWithApp ?? false,
                };
            await SaveWorkspaceAsync(nextWorkspace);
            subscriptionLink.Clear();
            RefreshTargets();
            var pending = _runtime?.ActiveBindings.Count > 0 ? " 点击「启动 / 应用全部」可应用新快照。" : "";
            return SubscriptionStatus() + pending;
        });
    }

    private static List<PanelPortBinding> SuggestedBindings(PanelSnapshot snapshot)
    {
        var used = new HashSet<int>();
        var bindings = new List<PanelPortBinding>();
        foreach (var target in snapshot.Targets)
        {
            var core = PanelPortConfiguration.Cores.FirstOrDefault(target.Supports);
            if (core != default && target.SuggestedPort is >= 1 and <= 65535 and var port && used.Add(port))
            {
                bindings.Add(new PanelPortBinding(port, target.Id, core));
            }
        }
        return bindings;
    }

    private void AddPort(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not { CoreOptions.Count: > 0 } row)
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
            await PersistBindingAsync(workspace, editor, binding);
            _runtime ??= new PanelPortRuntime(PanelTrafficLedger.Instance);
            await Task.Run(() => _runtime.StartBindingAsync(workspace, binding, _lifetime.Token));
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

    private async Task PersistBindingAsync(PanelPortWorkspace workspace, PortEditor editor, PanelPortBinding? binding)
    {
        if (binding != editor.Saved)
        {
            var bindings = workspace.Bindings.Where(current => current != editor.Saved).ToList();
            if (binding is not null)
            {
                bindings.Add(binding);
                PanelPortConfiguration.ValidatePorts(bindings);
                PanelLocalPorts.EnsureSeparateFromMain([binding]);
            }
            await SaveWorkspaceAsync(workspace with { Bindings = bindings });
        }
        editor.Accept(binding);
    }

    private async void SetPrimary(object sender, RoutedEventArgs e) => await SetSelectedPrimaryAsync();

    private Task SetSelectedPrimaryAsync()
    {
        if (_workspace is not { } workspace || SelectedRow is not { Target: { } target } row)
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
        var canTestProxy = selection.Any(row => row.CanTestProxy);
        menuSetPrimary.IsEnabled = PanelPrimaryProfile.CoreFor(selected?.Target) is not null;
        menuViewNode.Visibility = selected is { Category: "node", Target: not null } ? Visibility.Visible : Visibility.Collapsed;
        menuTcpLatency.IsEnabled = selection.Any(row => row.CanTestTcp);
        menuProxyLatency.IsEnabled = canTestProxy;
        menuSpeed.IsEnabled = canTestProxy;
        menuAddPort.IsEnabled = selected is { CoreOptions.Count: > 0 };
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

    private async void TestTcpLatency(object sender, RoutedEventArgs e) => await TestSelectedTcpLatencyAsync();

    private Task TestSelectedTcpLatencyAsync() => TestSelectedTargetsAsync("TCP 延时", row => row.CanTestTcp,
        async row =>
        {
            var latency = await SpeedtestService.GetTcpingTime(row.Server, row.RemotePort!.Value, _lifetime.Token);
            row.RecordLatency(latency);
            return new TargetMeasurement(latency >= 0, latency >= 0 ? $"TCP 延时 {latency} ms。" : "TCP 连接失败。");
        }, row => row.RecordLatency(-1));

    private async void TestProxyLatency(object sender, RoutedEventArgs e) => await TestSelectedProxyLatencyAsync();

    private Task TestSelectedProxyLatencyAsync() =>
        TestSelectedProxiesAsync("真连接延时和 IP", async (row, proxyPort) =>
        {
            var proxyHandler = HttpClientHelper.CreateProxySocketsHttpHandler(proxyPort);
            proxyHandler.ConnectTimeout = Global.LocalFetch;
            using var client = new HttpClient(proxyHandler);
            var latency = await ConnectionHandler.GetRealPingTime(client, _lifetime.Token);
            row.RecordLatency(latency);
            var latencyLabel = latency < 0 ? "延时测试失败" : $"真连接延时 {latency} ms";
            var exit = await PanelExitIpQuery.QueryAsync(proxyPort, _lifetime.Token);
            if (exit is { Ip: { } address } && IPAddress.TryParse(address, out var parsedAddress))
            {
                var country = exit.Value.Country;
                row.RecordExitDetails(string.IsNullOrWhiteSpace(country) || country == "unknown"
                    ? parsedAddress.ToString()
                    : $"{parsedAddress} · {country}");
                return new TargetMeasurement(latency >= 0, $"{latencyLabel}，已更新出口 IP。");
            }
            row.RecordExitDetails("查询失败");
            return new TargetMeasurement(false, $"{latencyLabel}，IP 查询没有返回有效地址。");
        }, row =>
        {
            row.RecordLatency(-1);
            row.RecordExitDetails("查询失败");
        });

    private async void TestSpeed(object sender, RoutedEventArgs e) => await TestSelectedSpeedAsync();

    private Task TestSelectedSpeedAsync() =>
        TestSelectedProxiesAsync("下载速度", async (row, proxyPort) =>
        {
            var settings = ConfigTextHandler.Config.SpeedTestItem;
            using var download = new DownloadService
            {
                Handler = HttpClientHelper.CreateProxySocketsHttpHandler(proxyPort),
                DisposeHandler = true,
            };
            var speed = await download.MeasureDownloadSpeedAsync(
                settings.SpeedTestUrl, TimeSpan.FromSeconds(settings.SpeedTestTimeout), _lifetime.Token);
            row.RecordSpeed(speed);
            return new TargetMeasurement(speed > 0, speed > 0 ? $"下载速度 {speed:0.##} MB/s。" : "测速未取得下载数据。");
        }, row => row.RecordSpeed(0));

    private Task TestSelectedProxiesAsync(string testName, Func<TargetRow, int, Task<TargetMeasurement>> measure,
        Action<TargetRow> markFailed)
    {
        if (_workspace is not { } workspace)
        {
            return Task.CompletedTask;
        }

        var activeBindings = _runtime?.ActiveBindings ?? [];
        return TestSelectedTargetsAsync(testName, row => row.CanTestProxy, async row =>
        {
            if (row.PrimaryTargetKey is { } targetKey && targetKey == ActivePrimaryTargetKey)
            {
                return await measure(row, AppManager.Instance.GetLocalPort(EInboundProtocol.socks));
            }

            var active = activeBindings.Where(binding => binding.TargetId == row.Id).MinBy(binding => binding.Port);
            if (active is not null)
            {
                return await measure(row, active.Port);
            }

            using var temporaryRuntime = new PanelPortRuntime();
            var binding = PanelLocalPorts.CreateProbeBinding(row.Target!, workspace.Bindings.Concat(activeBindings));
            await Task.Run(() => temporaryRuntime.StartBindingAsync(workspace, binding, _lifetime.Token));
            return await measure(row, binding.Port);
        }, markFailed);
    }

    private Task TestSelectedTargetsAsync(string testName, Func<TargetRow, bool> canTest,
        Func<TargetRow, Task<TargetMeasurement>> measure, Action<TargetRow> markFailed)
    {
        var selection = targetList.SelectedItems.Cast<TargetRow>().ToArray();
        var targets = selection.Where(canTest).ToArray();
        if (targets.Length == 0)
        {
            return Task.CompletedTask;
        }

        return RunOperationAsync($"正在测试{testName}…", async () =>
        {
            var successful = 0;
            string? firstFailure = null;
            string? lastMessage = null;
            for (var index = 0; index < targets.Length; index++)
            {
                _lifetime.Token.ThrowIfCancellationRequested();
                var row = targets[index];
                statusText.Text = $"正在测试{testName} {index + 1}/{targets.Length} · {row.Name}";
                TargetMeasurement measurement;
                try
                {
                    measurement = await measure(row);
                }
                catch (Exception error) when (error is InvalidDataException or HttpRequestException or IOException
                    or JsonException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    markFailed(row);
                    Logging.SaveLog(nameof(PanelPortsView), error);
                    measurement = new TargetMeasurement(false, error is InvalidDataException
                        ? error.Message
                        : $"测试失败（{error.GetType().Name}）。");
                }

                if (measurement.Succeeded)
                {
                    successful++;
                }
                else
                {
                    firstFailure ??= $"{row.Name}：{measurement.Message}";
                }
                lastMessage = measurement.Message;
            }

            if (selection.Length == 1)
            {
                return lastMessage!;
            }
            var skipped = selection.Length - targets.Length;
            var summary = $"{testName}测试完成。成功 {successful}，未成功 {targets.Length - successful}，跳过 {skipped}。";
            return firstFailure is null ? summary : $"{summary} {firstFailure}";
        });
    }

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
        RunOperationAsync("正在校验并启动本地端口…", async () =>
        {
            _runtime ??= new PanelPortRuntime(PanelTrafficLedger.Instance);
            await Task.Run(() => _runtime.ApplyAsync(workspace, workspace.Bindings, _lifetime.Token));
            var active = _runtime.ActiveBindings;
            return $"{active.Count} 个 SOCKS5 端口已监听 127.0.0.1，使用 {active.Select(binding => binding.Core).Distinct().Count()} 种内核。";
        });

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
        catch (InvalidDataException error)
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
            IsEnabled = !_closed;
            RefreshActivePorts();
        }
    }

    private string SubscriptionStatus() => $"已导入 {_workspace!.Snapshot.Targets.Count} 个目标。";

    private void RefreshTargets()
    {
        startPortsWithApp.IsEnabled = _workspace is not null;
        startPortsWithApp.IsChecked = _workspace?.StartPortsWithApp ?? false;
        _targets = [];
        if (_workspace is { } workspace)
        {
            var endpoint = PanelSubscription.FromLink(workspace.Link).Endpoint;
            var bindings = workspace.Bindings.ToLookup(binding => binding.TargetId, StringComparer.Ordinal);
            foreach (var layout in PanelRouteLayout.Build(workspace.Snapshot))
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
                _targets.Add(row);
            }
            var known = workspace.Snapshot.Targets.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
            _targets.AddRange(bindings.Where(group => !known.Contains(group.Key))
                .Select(group => new TargetRow(group.Key, null, group, null)));
        }
        ReadPoolSettings();
        FilterTargets(this, new RoutedEventArgs());
        RefreshActivePorts();
    }

    private void ChangeTargetCategory(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == targetKind)
        {
            FilterTargets(sender, e);
        }
    }

    private void FilterTargets(object sender, RoutedEventArgs e)
    {
        if (targetList is null || targetSearch is null)
        {
            return;
        }
        var selectedIds = targetList.SelectedItems.Cast<TargetRow>().Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        var category = (targetKind.SelectedItem as TabItem)?.Tag as string ?? "node";
        ConfigureTargetColumns(category);
        var search = targetSearch.Text.Trim();
        var listed = _targets.Where(row => row.Category == category
            && (search.Length == 0 || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || row.TypeLabel.Contains(search, StringComparison.OrdinalIgnoreCase)
                || row.Server?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                || row.Upstream?.Label.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                || row.Landing?.Label.Contains(search, StringComparison.OrdinalIgnoreCase) == true)).ToList();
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
        var active = (_runtime?.ActiveBindings ?? []).ToHashSet();
        var primaryKey = ActivePrimaryTargetKey;
        var traffic = PanelTrafficLedger.Instance.ReadCurrent();
        foreach (var row in _targets)
        {
            if (row.UpdateActive(active))
            {
                row.UpdateMihomoGroups(_poolSettings, row.IsMihomoListening ? _liveGroups : GroupCell.NoGroups);
            }
            row.MarkPrimary(primaryKey);
            if (row.PrimaryTargetKey is { } targetKey)
            {
                row.UpdateTraffic(traffic.GetValueOrDefault(targetKey));
            }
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
        _lifetime.Cancel();
        _runtime?.Dispose();
        GC.SuppressFinalize(this);
    }

    private readonly record struct TargetMeasurement(bool Succeeded, string Message);

    private sealed record CoreOption(ECoreType Core, string Label);

    private sealed class TargetRow : INotifyPropertyChanged
    {
        private int[] _listeningPorts = [];
        private int? _testedLatencyMs;
        private double? _testedSpeed;
        private string? _testedExitDetails;
        public PanelTrafficTotals Traffic { get; private set; }
        public TargetRow(string id, PanelTarget? target, IEnumerable<PanelPortBinding> bindings, string? primaryTargetKey,
            PanelRouteLayout? layout = null)
        {
            Id = id;
            Target = target;
            PrimaryTargetKey = primaryTargetKey;
            Category = layout?.Category ?? "node";
            MemberCount = layout?.MemberCount;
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
        public string TypeLabel => Target?.Protocol?.ToUpperInvariant() ?? "—";
        public string? Server => Target?.Server;
        public int? RemotePort => Target?.RemotePort;
        public string? Transport => Target?.Transport;
        public string? Tls => Target?.Tls;
        public int? LatencyMs => _testedLatencyMs ?? Target?.LatencyMs;
        public string? Delay => LatencyMs switch
        {
            null => null,
            < 0 => "失败",
            int latency => $"{latency} ms",
        };
        public double? SpeedMbPerSecond => _testedSpeed ?? Target?.SpeedMbPerSecond;
        public string DownloadSpeed => _testedSpeed is <= 0 ? "失败" : SpeedMbPerSecond?.ToString("0.##") ?? "—";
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
        public IEnumerable<string> ListeningProxyAddresses => _listeningPorts.Select(port => $"socks5://127.0.0.1:{port}");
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
            var activeBindings = PortEditors.Select(editor => editor.Saved).OfType<PanelPortBinding>().Where(active.Contains).ToArray();
            _listeningPorts = activeBindings.Select(binding => binding.Port).Order().ToArray();
            var wasListening = IsMihomoListening;
            IsMihomoListening = activeBindings.Any(binding => binding.Core == ECoreType.mihomo);
            foreach (var editor in PortEditors)
            {
                editor.MarkListening(editor.Saved is { } binding && active.Contains(binding));
            }
            return wasListening != IsMihomoListening;
        }

        public void UpdateMihomoGroups(IReadOnlyDictionary<string, PanelPoolSettings> pools, IReadOnlyDictionary<string, PanelMihomoGroup> groups)
        {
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
        public string PortEditingHint => transitTarget is null ? "输入端口后按 Enter 保存，也可直接启动。"
            : $"前置端口 · {transitTarget.Name}";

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
