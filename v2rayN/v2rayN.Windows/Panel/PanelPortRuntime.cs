using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ServiceLib.Services;
using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

internal sealed class PanelPortRuntime(PanelTrafficLedger? traffic = null) : IDisposable
{
    private readonly WindowsJobService _job = new();
    private readonly SemaphoreSlim _coreChanges = new(1);
    private volatile Dictionary<ECoreType, RunningCore> _running = [];
    private bool _disposed;

    public IReadOnlyList<PanelPortBinding> ActiveBindings => _running.Values.Where(core => core.IsRunning)
        .SelectMany(core => core.Bindings).ToArray();

    public IReadOnlyList<PanelPortBinding> ProbeBindingsFor(PanelPortWorkspace workspace) => _running.Values
        .Where(launch => launch.IsRunning && ReferenceEquals(launch.Workspace.Snapshot, workspace.Snapshot)
            && (launch.MihomoSelections is not { } selections
                || !ChangedPoolPreferences(launch.Workspace, workspace, selections.GroupNames)))
        .SelectMany(launch => launch.Bindings).ToArray();

    private PanelMihomoSelections? ActiveMihomoSelections =>
        _running.GetValueOrDefault(ECoreType.mihomo) is { IsRunning: true } launch ? launch.MihomoSelections : null;

    public async Task<Dictionary<string, PanelMihomoGroup>> ReadMihomoGroupsAsync(CancellationToken cancellationToken)
    {
        if (ActiveMihomoSelections is not { } selections)
        {
            return [];
        }

        var groups = await selections.ReadAsync(cancellationToken).ConfigureAwait(false);
        return ReferenceEquals(selections, ActiveMihomoSelections) ? groups : [];
    }

    public Task<bool> ApplyPoolPreferenceAsync(PanelPortWorkspace workspace, string groupName, CancellationToken cancellationToken) =>
        ChangeCoresAsync(() => ApplyPoolPreferenceToCoreAsync(workspace, groupName, cancellationToken), cancellationToken);

    private async Task<bool> ApplyPoolPreferenceToCoreAsync(
        PanelPortWorkspace workspace, string groupName, CancellationToken cancellationToken)
    {
        if (_running.GetValueOrDefault(ECoreType.mihomo) is not { IsRunning: true, MihomoSelections: { } controller } launch
            || !controller.GroupNames.Contains(groupName, StringComparer.Ordinal)
            || !PanelSubscription.FromLink(launch.Workspace.Link).Matches(PanelSubscription.FromLink(workspace.Link)))
        {
            return false;
        }

        var preference = workspace.PoolPreferences.GetValueOrDefault(groupName) ?? new PanelPoolPreference(null, null);
        var nextWorkspace = launch.Workspace.WithPoolPreference(groupName, preference);
        var current = PanelPoolSettings.Read(launch.Workspace)[groupName];
        var requested = PanelPoolSettings.Read(nextWorkspace)[groupName];
        if (preference.Member is not null && requested.PreferredMember != preference.Member)
        {
            return false;
        }

        if (current.Strategy != requested.Strategy)
        {
            await ReconcileCoresAsync(nextWorkspace, launch.Bindings, [ECoreType.mihomo], cancellationToken).ConfigureAwait(false);
            return true;
        }
        if (current.PreferredMember != requested.PreferredMember && requested.CanChooseMember)
        {
            if ((requested.PreferredMember ?? (requested.Strategy == "select" ? requested.DefaultMember : null)) is { } member)
            {
                await controller.SelectMemberAsync(groupName, member, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await controller.RestoreAutomaticAsync(groupName, cancellationToken).ConfigureAwait(false);
            }
        }

        launch.Workspace = nextWorkspace;
        return true;
    }

    public Task ApplyAsync(PanelPortWorkspace workspace, IReadOnlyList<PanelPortBinding> bindings, CancellationToken cancellationToken) => ChangeCoresAsync(() =>
    {
        var cores = _running.Keys.Union(bindings.Select(binding => binding.Core)).ToArray();
        return ReconcileCoresAsync(workspace, bindings, cores, cancellationToken);
    }, cancellationToken);

    public Task<IReadOnlyList<PanelBindingFailure>> ApplyConfiguredBindingsAsync(
        PanelPortWorkspace workspace, CancellationToken cancellationToken) => ChangeCoresAsync<IReadOnlyList<PanelBindingFailure>>(async () =>
    {
        var source = PanelSubscription.FromLink(workspace.Link);
        var targets = workspace.Snapshot.Targets.ToDictionary(target => target.Id, StringComparer.Ordinal);
        var desired = workspace.Bindings.ToHashSet();
        // Release obsolete ports before another core tries to claim them. Never
        // roll back to a binding that is no longer requested or authorized.
        var obsoleteCores = _running.Where(entry =>
        {
            var launch = entry.Value;
            return !source.SharesWorkspace(PanelSubscription.FromLink(launch.Workspace.Link), launch.Workspace.Snapshot, workspace.Snapshot)
                || launch.Bindings.Any(binding => !desired.Contains(binding)
                    || !targets.TryGetValue(binding.TargetId, out var target) || !target.Supports(binding.Core));
        }).Select(entry => entry.Key).ToArray();
        if (obsoleteCores.Length > 0)
        {
            await ReconcileCoresAsync(workspace, [], obsoleteCores, cancellationToken).ConfigureAwait(false);
        }

        var failures = await PanelBindingBatch.ApplyAsync(workspace.Bindings,
            (core, bindings, token) => ReconcileCoresAsync(workspace, bindings, [core], token), cancellationToken).ConfigureAwait(false);
        var reported = failures.Select(failure => failure.Binding).ToHashSet();
        var active = ActiveBindings.ToHashSet();
        return [.. failures, .. workspace.Bindings.Where(binding => !active.Contains(binding) && !reported.Contains(binding))
            .Select(binding => new PanelBindingFailure(binding, "内核未能保持该端口监听。"))];
    }, cancellationToken);

    public Task StartBindingAsync(PanelPortWorkspace workspace, PanelPortBinding binding, CancellationToken cancellationToken) => ChangeCoresAsync(() =>
    {
        var bindings = ActiveBindings.Where(active => active.Core == binding.Core).Append(binding).Distinct().ToArray();
        return ReconcileCoresAsync(workspace, bindings, [binding.Core], cancellationToken);
    }, cancellationToken);

    public Task StopBindingAsync(PanelPortBinding binding, CancellationToken cancellationToken) => ChangeCoresAsync(() =>
    {
        if (!_running.TryGetValue(binding.Core, out var running) || !running.Bindings.Contains(binding))
        {
            return Task.CompletedTask;
        }
        var remaining = running.Bindings.Where(active => active != binding).ToArray();
        return ReconcileCoresAsync(running.Workspace, remaining, [binding.Core], cancellationToken);
    }, cancellationToken);

    private async Task ReconcileCoresAsync(
        PanelPortWorkspace workspace, IReadOnlyList<PanelPortBinding> bindings,
        IReadOnlyCollection<ECoreType> cores, CancellationToken cancellationToken)
    {
        PanelLocalPorts.EnsureSeparateFromMain(bindings);
        var pools = PanelPoolSettings.Read(workspace);
        var snapshot = PanelPoolSettings.ConfigureSnapshot(workspace.Snapshot, pools);
        var configurations = PanelPortConfiguration.Build(snapshot, bindings).ToDictionary(plan => plan.Core);
        var bindingsByCore = bindings.ToLookup(binding => binding.Core);
        var previous = _running;
        var endpoint = PanelSubscription.FromLink(workspace.Link).Endpoint;
        var retainedPorts = previous.Where(entry => !cores.Contains(entry.Key) && entry.Value.IsRunning)
            .SelectMany(entry => entry.Value.Bindings).Select(binding => binding.Port).ToHashSet();
        foreach (var binding in bindings.Where(binding => retainedPorts.Contains(binding.Port)))
        {
            throw new InvalidDataException($"本地端口 {binding.Port} 已被其他绑定使用。");
        }

        var changedCores = cores.Where(core =>
        {
            previous.TryGetValue(core, out var running);
            return configurations.TryGetValue(core, out var configuration)
                ? running is null || !running.IsRunning || running.Configuration.Contents != configuration.Contents
                    || !running.Bindings.SequenceEqual(bindingsByCore[core].OrderBy(binding => binding.Port))
                    || PanelSubscription.FromLink(running.Workspace.Link).Endpoint != endpoint
                    || (running.MihomoSelections is { } controller && ChangedPoolPreferences(running.Workspace, workspace, controller.GroupNames))
                : running is not null;
        }).ToArray();
        var replaced = changedCores.Where(previous.ContainsKey).Select(core => previous[core]).ToArray();
        var previouslyRunning = replaced.Where(core => core.IsRunning).ToHashSet();
        var reusablePorts = previouslyRunning.SelectMany(core => core.Bindings).Select(binding => binding.Port)
            .Concat(replaced.SelectMany(core => core.MeteredPorts)).ToHashSet();
        var reservedPorts = bindings.Concat(ActiveBindings).ToList();
        var prepared = new Dictionary<ECoreType, RunningCore>();
        try
        {
            foreach (var core in changedCores)
            {
                if (!configurations.TryGetValue(core, out var configuration))
                {
                    continue;
                }
                foreach (var port in configuration.Ports.Where(port => !reusablePorts.Contains(port)))
                {
                    CheckPort(port);
                }
                var coreInfo = CoreInfoManager.Instance.GetCoreInfo(core);
                var executable = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out _);
                if (string.IsNullOrEmpty(executable))
                {
                    throw new PanelCoreUnavailableException($"请在 v2rayN 更新菜单安装 {PanelPortConfiguration.CoreLabel(core)} 内核。");
                }
                var coreBindings = bindingsByCore[core].OrderBy(binding => binding.Port).ToArray();
                var engineBindings = coreBindings;
                var engineConfiguration = configuration;
                if (traffic is { IsInitialized: true })
                {
                    engineBindings = coreBindings.Select(binding =>
                    {
                        var engineBinding = binding with { Port = PanelLocalPorts.AllocateAuxiliaryPort(reservedPorts) };
                        reservedPorts.Add(engineBinding);
                        return engineBinding;
                    }).ToArray();
                    engineConfiguration = PanelPortConfiguration.Build(snapshot, engineBindings).Single();
                }
                PanelMihomoSelections? selections = null;
                if (core == ECoreType.mihomo && snapshot.Mihomo.ProxyGroups.Count > 0)
                {
                    var controllerPort = PanelLocalPorts.AllocateAuxiliaryPort(reservedPorts);
                    reservedPorts.Add(coreBindings[0] with { Port = controllerPort });
                    selections = new PanelMihomoSelections(controllerPort);
                }
                var launch = new RunningCore(Directory.CreateTempSubdirectory("v2rayn-panel-"), workspace,
                    coreBindings, configuration, engineBindings, coreInfo, executable, selections);
                prepared.Add(core, launch);
                var contents = selections?.ConfigureController(engineConfiguration.Contents) ?? engineConfiguration.Contents;
                await File.WriteAllTextAsync(launch.ConfigPath, contents, cancellationToken).ConfigureAwait(false);
                await ValidateCoreAsync(launch, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            foreach (var core in prepared.Values)
            {
                core.DeleteFiles();
            }
            throw;
        }

        var next = previous.Where(entry => !changedCores.Contains(entry.Key)).ToDictionary();
        try
        {
            foreach (var core in replaced)
            {
                await core.StopAsync().ConfigureAwait(false);
            }
            foreach (var (core, launch) in prepared)
            {
                await StartAsync(launch, cancellationToken).ConfigureAwait(false);
                next.Add(core, launch);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            foreach (var (core, launch) in prepared)
            {
                await launch.StopAsync().ConfigureAwait(false);
                launch.DeleteFiles();
                next.Remove(core);
            }
            var rollbackFailed = false;
            foreach (var core in replaced)
            {
                if (previouslyRunning.Contains(core) && !cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        if (!core.IsRunning)
                        {
                            await StartAsync(core, cancellationToken).ConfigureAwait(false);
                        }
                        next.Add(core.Configuration.Core, core);
                        continue;
                    }
                    catch (Exception error)
                    {
                        Logging.SaveLog(nameof(PanelPortRuntime), error);
                        rollbackFailed = true;
                    }
                }
                core.DeleteFiles();
            }
            _running = next;
            if (rollbackFailed && !cancellationToken.IsCancellationRequested)
            {
                throw new PanelCoreUnavailableException("应用端口失败，部分原有监听未能恢复。");
            }
            throw;
        }
        _running = next;
        foreach (var core in cores.Where(core => !changedCores.Contains(core)))
        {
            if (next.TryGetValue(core, out var retained))
            {
                retained.Workspace = workspace;
            }
        }
        foreach (var core in replaced)
        {
            core.DeleteFiles();
        }
    }

    private static bool ChangedPoolPreferences(PanelPortWorkspace current, PanelPortWorkspace desired, IReadOnlyList<string> groupNames) =>
        groupNames.Any(name => current.PoolPreferences.GetValueOrDefault(name) != desired.PoolPreferences.GetValueOrDefault(name));

    public async Task MonitorUnexpectedExitsAsync(CancellationToken cancellationToken)
    {
        using var interval = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await interval.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_running.Count > 0)
                {
                    await ChangeCoresAsync(() => RecoverExitedCoresAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            Logging.SaveLog("聚合面板内核监控已停止。", error);
        }
    }

    private async Task RecoverExitedCoresAsync(CancellationToken cancellationToken)
    {
        foreach (var launch in _running.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = Environment.TickCount64;
            if (!launch.NeedsRecovery(now))
            {
                continue;
            }
            var coreLabel = PanelPortConfiguration.CoreLabel(launch.Configuration.Core);
            try
            {
                if (launch.Process is not null)
                {
                    Logging.SaveLog($"聚合面板 {coreLabel} 内核意外退出。");
                    launch.RecordUnexpectedExit(now);
                    await launch.StopAsync().ConfigureAwait(false);
                }
                if (!launch.CanRestart(now))
                {
                    if (launch.RecoveryExhausted)
                    {
                        Logging.SaveLog($"聚合面板 {coreLabel} 已达到自动恢复次数上限，请手动应用端口。");
                    }
                    continue;
                }
                launch.RecordRecoveryAttempt(now);
                PanelLocalPorts.EnsureSeparateFromMain(launch.Bindings);
                await StartAsync(launch, cancellationToken).ConfigureAwait(false);
                Logging.SaveLog($"聚合面板 {coreLabel} 已自动恢复 {launch.Bindings.Count} 个端口。");
            }
            catch (Exception error) when (error is InvalidDataException or IOException or Win32Exception
                or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
            {
                var message = launch.RecoveryExhausted ? "已达到恢复次数上限，请手动应用端口。" : "稍后重试。";
                Logging.SaveLog($"聚合面板 {coreLabel} 自动恢复失败。{message}", error);
            }
        }
    }

    public Task StopAsync() => ChangeCoresAsync(StopCoresAsync, CancellationToken.None);

    private Task ChangeCoresAsync(Func<Task> changeCores, CancellationToken cancellationToken) => ChangeCoresAsync(async () =>
    {
        await changeCores().ConfigureAwait(false);
        return true;
    }, cancellationToken);

    private async Task<T> ChangeCoresAsync<T>(Func<Task<T>> changeCores, CancellationToken cancellationToken)
    {
        await _coreChanges.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await changeCores().ConfigureAwait(false);
        }
        finally
        {
            _coreChanges.Release();
        }
    }

    private async Task StopCoresAsync()
    {
        var running = _running;
        _running = [];
        foreach (var core in running.Values)
        {
            await core.StopAsync().ConfigureAwait(false);
            core.DeleteFiles();
        }
    }

    private async Task StartAsync(RunningCore launch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var core = launch.Configuration.Core;
        foreach (var binding in launch.EngineBindings)
        {
            CheckPort(binding.Port);
        }
        var directory = launch.Directory.FullName;
        var args = core == ECoreType.mihomo
            ? $"-d {directory.AppendQuotes()} -f {launch.ConfigPath.AppendQuotes()}"
            : string.Format(launch.CoreInfo.Arguments, launch.ConfigPath.AppendQuotes());
        var environment = launch.CoreInfo.Environment.ToDictionary(item => item.Key, item => item.Value ?? "");
        var process = new ProcessService(launch.Executable, args, directory,
            displayLog: false, redirectInput: false, environmentVars: environment, updateFunc: null);
        try
        {
            await process.StartAsync().ConfigureAwait(false);
            if (!_job.AddProcess(process.Handle))
            {
                throw new PanelCoreUnavailableException($"无法接管 {PanelPortConfiguration.CoreLabel(core)} 进程。");
            }
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(TimeSpan.FromSeconds(6));
            await Task.WhenAll(launch.EngineBindings.Select(binding => WaitForSocksAsync(binding.Port, process, startup.Token)))
                .ConfigureAwait(false);
            if (launch.MihomoSelections is { } controller)
            {
                var pools = PanelPoolSettings.Read(launch.Workspace);
                var preferred = controller.GroupNames.Select(pools.GetValueOrDefault)
                    .OfType<PanelPoolSettings>().Where(pool => pool.PreferredMember is not null).ToArray();
                if (preferred.Length > 0)
                {
                    var liveGroups = await controller.ReadAsync(startup.Token).ConfigureAwait(false);
                    while (preferred.Any(pool => !liveGroups.ContainsKey(pool.Name)))
                    {
                        await Task.Delay(50, startup.Token).ConfigureAwait(false);
                        liveGroups = await controller.ReadAsync(startup.Token).ConfigureAwait(false);
                    }
                    foreach (var pool in preferred)
                    {
                        await controller.SelectMemberAsync(pool.Name, pool.PreferredMember!, startup.Token).ConfigureAwait(false);
                    }
                }
            }
            if (traffic is { IsInitialized: true })
            {
                launch.StartTrafficListeners(traffic);
            }
            launch.AttachProcess(process);
        }
        catch (Exception error)
        {
            process.Dispose();
            await launch.StopTrafficListenersAsync().ConfigureAwait(false);
            if (error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new PanelCoreUnavailableException($"{PanelPortConfiguration.CoreLabel(core)} 的端口未能开始监听。", error);
            }
            if (error is InvalidDataException)
            {
                throw new PanelCoreUnavailableException(error.Message, error);
            }
            throw;
        }
    }

    private static void CheckPort(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ExclusiveAddressUse = true,
        };
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
        }
        catch (SocketException)
        {
            throw new InvalidDataException($"本地端口 {port} 已被占用或不可用。");
        }
    }

    private static async Task WaitForSocksAsync(int port, ProcessService process, CancellationToken cancellationToken)
    {
        byte[] greeting = [5, 1, 0];
        var response = new byte[2];
        while (!process.HasExited)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var peer = new TcpClient();
                await peer.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
                using var stream = peer.GetStream();
                await stream.WriteAsync(greeting, cancellationToken).ConfigureAwait(false);
                await stream.ReadExactlyAsync(response, cancellationToken).ConfigureAwait(false);
                if (response is [5, 0])
                {
                    return;
                }
            }
            catch (SocketException) { }
            catch (IOException) { }
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
        throw new PanelCoreUnavailableException($"监听端口 {port} 的内核已退出。");
    }

    private static async Task ValidateCoreAsync(RunningCore launch, CancellationToken cancellationToken)
    {
        var core = launch.CoreInfo.CoreType;
        var directory = Path.GetDirectoryName(launch.ConfigPath)!;
        var args = core switch
        {
            ECoreType.Xray => new[] { "run", "-test", "-c", launch.ConfigPath },
            ECoreType.sing_box => new[] { "check", "-c", launch.ConfigPath },
            _ => new[] { "-t", "-d", directory, "-f", launch.ConfigPath },
        };
        var start = new ProcessStartInfo(launch.Executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        foreach (var pair in launch.CoreInfo.Environment)
        {
            start.Environment[pair.Key] = pair.Value;
        }
        using var process = Process.Start(start)
            ?? throw new PanelCoreUnavailableException($"无法启动 {PanelPortConfiguration.CoreLabel(core)} 校验配置。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PanelCoreUnavailableException($"{PanelPortConfiguration.CoreLabel(core)} 校验配置超时。");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        if (process.ExitCode != 0)
        {
            throw new InvalidDataException($"{PanelPortConfiguration.CoreLabel(core)} 配置校验失败，请检查所选节点和内核版本。");
        }
    }

    public void Dispose()
    {
        _coreChanges.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _job.Dispose();
            StopCoresAsync().GetAwaiter().GetResult();
            GC.SuppressFinalize(this);
        }
        finally
        {
            _coreChanges.Release();
        }
    }

    private sealed class RunningCore(DirectoryInfo directory, PanelPortWorkspace workspace,
        IReadOnlyList<PanelPortBinding> bindings, PanelCoreConfiguration configuration,
        IReadOnlyList<PanelPortBinding> engineBindings, CoreInfo coreInfo, string executable,
        PanelMihomoSelections? mihomoSelections)
    {
        private const int MaxRecoveryAttempts = 3;
        private readonly List<PanelSocksListener> _trafficListeners = [];
        private long _startedAt;
        private long _retryAfter;
        private int _recoveryAttempts;
        public DirectoryInfo Directory { get; } = directory;
        public PanelPortWorkspace Workspace { get; set; } = workspace;
        public IReadOnlyList<PanelPortBinding> Bindings { get; } = bindings;
        public IReadOnlyList<PanelPortBinding> EngineBindings { get; } = engineBindings;
        public PanelCoreConfiguration Configuration { get; } = configuration;
        public CoreInfo CoreInfo { get; } = coreInfo;
        public string Executable { get; } = executable;
        public PanelMihomoSelections? MihomoSelections { get; } = mihomoSelections;
        public string ConfigPath { get; } = Path.Combine(directory.FullName,
            configuration.Core == ECoreType.mihomo ? "config.yaml" : "config.json");
        public ProcessService? Process { get; private set; }
        public bool IsRunning
        {
            get
            {
                try
                {
                    return Process is { HasExited: false };
                }
                catch (InvalidOperationException)
                {
                    // Status readers can observe a process just as it is disposed.
                    return false;
                }
            }
        }
        public bool RecoveryExhausted => _recoveryAttempts >= MaxRecoveryAttempts;
        public IEnumerable<int> MeteredPorts => _trafficListeners.Select(listener => listener.Port);

        public bool NeedsRecovery(long now) => Process is not null ? !IsRunning : CanRestart(now);
        public bool CanRestart(long now) => !RecoveryExhausted && now >= _retryAfter;

        public void AttachProcess(ProcessService process)
        {
            _startedAt = Environment.TickCount64;
            Process = process;
        }

        public void RecordUnexpectedExit(long now)
        {
            if (now - _startedAt >= 60_000)
            {
                _recoveryAttempts = 0;
                _retryAfter = 0;
            }
        }

        public void RecordRecoveryAttempt(long now)
        {
            _retryAfter = now + (2_000L << _recoveryAttempts);
            _recoveryAttempts++;
        }

        public void StartTrafficListeners(PanelTrafficLedger ledger)
        {
            var endpoint = PanelSubscription.FromLink(Workspace.Link).Endpoint;
            foreach (var (binding, engineBinding) in Bindings.Zip(EngineBindings))
            {
                var targetKey = PanelTargetIdentity.ForTarget(endpoint, binding.TargetId);
                _trafficListeners.Add(new PanelSocksListener(binding.Port, engineBinding.Port,
                    (uploaded, downloaded) => ledger.Record(targetKey, uploaded, downloaded)));
            }
        }

        public async Task StopTrafficListenersAsync()
        {
            foreach (var listener in _trafficListeners)
            {
                await listener.DisposeAsync().ConfigureAwait(false);
            }
            _trafficListeners.Clear();
        }

        public async Task StopAsync()
        {
            await StopTrafficListenersAsync().ConfigureAwait(false);
            if (Process is not { } process)
            {
                return;
            }
            Process = null;
            try
            {
                await process.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                process.Dispose();
            }
        }

        public void DeleteFiles()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles())
                {
                    file.Delete();
                }
                Directory.Delete();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
