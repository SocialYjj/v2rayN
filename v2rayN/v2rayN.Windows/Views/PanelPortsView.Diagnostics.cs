using System.Net;
using System.Net.Http;
using System.Text.Json;
using ServiceLib.Helper;
using ServiceLib.Services;
using ServiceLib.Services.Panel;
using v2rayN.Panel;

namespace v2rayN.Views;

public partial class PanelPortsView
{
    private CancellationTokenSource? _diagnosticCancellation;

    private static int DiagnosticConcurrency => Math.Clamp(ConfigTextHandler.Config.SpeedTestItem.MixedConcurrencyCount, 1, 16);

    private async void TestTcpLatency(object sender, RoutedEventArgs e) => await TestSelectedTcpLatencyAsync();

    private Task TestSelectedTcpLatencyAsync() => RunSelectedTestAsync("TCP 延迟", row => row.CanTestTcp,
        async (targets, report, token) =>
        {
            await MeasureTargetsAsync(targets, DiagnosticConcurrency, async row =>
            {
                var latency = await SpeedtestService.GetTcpingTime(row.Server, row.RemotePort!.Value, token);
                token.ThrowIfCancellationRequested();
                row.RecordLatency(latency);
                return LatencyReading(latency);
            }, row => row.RecordLatency(-1), report, token);
            return null;
        });

    private async void TestProxyLatency(object sender, RoutedEventArgs e) => await TestSelectedProxyLatencyAsync();

    private Task TestSelectedProxyLatencyAsync() =>
        TestSelectedProxiesAsync("真连接延迟", DiagnosticConcurrency, async (row, proxyPort, token) =>
        {
            var connector = HttpClientHelper.CreateProxySocketsHttpHandler(proxyPort);
            connector.ConnectTimeout = Global.LocalFetch;
            connector.MaxResponseDrainSize = 0;
            using var client = new HttpClient(connector);
            var latency = await PanelLatencyProbe.MeasureAsync(
                client, ConfigTextHandler.Config.SpeedTestItem.SpeedPingTestUrl, Global.LocalFetch, token);
            token.ThrowIfCancellationRequested();
            row.RecordLatency(latency);
            return LatencyReading(latency);
        }, row => row.RecordLatency(-1));

    private async void TestExitIp(object sender, RoutedEventArgs e) => await TestSelectedExitIpAsync();

    private Task TestSelectedExitIpAsync() =>
        TestSelectedProxiesAsync("出口 IP", DiagnosticConcurrency, async (row, proxyPort, token) =>
        {
            var exit = await PanelExitIpQuery.QueryAsync(proxyPort, token);
            token.ThrowIfCancellationRequested();
            if (exit is not { Ip: { } address } || !IPAddress.TryParse(address, out var parsedAddress))
            {
                row.RecordExitDetails("-1");
                return TargetMeasurement.Unavailable;
            }
            var country = exit.Value.Country;
            var label = string.IsNullOrWhiteSpace(country) || country == "unknown"
                ? parsedAddress.ToString()
                : $"{parsedAddress} · {country}";
            row.RecordExitDetails(label);
            return new TargetMeasurement(true, label);
        }, row => row.RecordExitDetails("-1"));

    private async void TestSpeed(object sender, RoutedEventArgs e) => await TestSelectedSpeedAsync();

    private Task TestSelectedSpeedAsync() =>
        TestSelectedProxiesAsync("下载速度", 1, async (row, proxyPort, token) =>
        {
            var settings = ConfigTextHandler.Config.SpeedTestItem;
            using var download = new DownloadService
            {
                Handler = HttpClientHelper.CreateProxySocketsHttpHandler(proxyPort),
                DisposeHandler = true,
            };
            var speed = await download.MeasureDownloadSpeedAsync(
                settings.SpeedTestUrl, TimeSpan.FromSeconds(settings.SpeedTestTimeout), token);
            token.ThrowIfCancellationRequested();
            row.RecordSpeed(speed);
            return speed > 0 ? new TargetMeasurement(true, $"{speed:0.##} MB/s") : TargetMeasurement.Unavailable;
        }, row => row.RecordSpeed(0));

    private Task TestSelectedProxiesAsync(string testName, int concurrency,
        Func<TargetRow, int, CancellationToken, Task<TargetMeasurement>> measure, Action<TargetRow> markUnavailable)
    {
        if (_workspace is not { } workspace)
        {
            return Task.CompletedTask;
        }
        return RunSelectedTestAsync(testName, row => row.CanTestProxy, async (targets, report, token) =>
        {
            var activeBindings = _runtime?.ActiveBindings ?? [];
            // The main SOCKS port follows application routing and doesn't identify a specific outbound.
            var runningPorts = (_runtime?.ProbeBindingsFor(workspace) ?? []).GroupBy(binding => binding.TargetId)
                .ToDictionary(group => group.Key, group => group.MinBy(binding => binding.Port)!, StringComparer.Ordinal);

            var pageSize = Math.Clamp(ConfigTextHandler.Config.SpeedTestItem.SpeedTestPageSize ?? 24, 1, 32);
            var probes = new PanelProbePorts(workspace, activeBindings);
            var warmTargets = targets.Where(row => runningPorts.ContainsKey(row.Id)).ToArray();
            using var probeSlots = new SemaphoreSlim(concurrency, concurrency);
            await Task.WhenAll(
                MeasureTargetsAsync(warmTargets, concurrency, row => MeasurePortAsync(row, runningPorts[row.Id]),
                    markUnavailable, report, token),
                MeasureColdTargetsAsync());
            return probes.CoreFailureNotice;

            async Task<TargetMeasurement> MeasurePortAsync(TargetRow row, PanelPortBinding binding)
            {
                await probeSlots.WaitAsync(token);
                try
                {
                    var reading = await measure(row, binding.Port, token);
                    return reading with { Label = $"{reading.Label} · {PanelPortConfiguration.CoreLabel(binding.Core)}" };
                }
                finally
                {
                    probeSlots.Release();
                }
            }

            async Task MeasureColdTargetsAsync()
            {
                foreach (var page in targets.Where(row => !runningPorts.ContainsKey(row.Id)).Chunk(pageSize))
                {
                    token.ThrowIfCancellationRequested();
                    var profiles = page.Select(row => row.Target!).ToArray();
                    var temporaryPorts = await Task.Run(() => probes.OpenBatchAsync(profiles, token), token);
                    try
                    {
                        await MeasureTargetsAsync(page, concurrency, row =>
                        {
                            if (temporaryPorts.GetBinding(row.Id) is { } binding)
                            {
                                return MeasurePortAsync(row, binding);
                            }
                            markUnavailable(row);
                            return Task.FromResult(new TargetMeasurement(false, "-1（没有可用的检测内核或端口）"));
                        }, markUnavailable, report, token);
                    }
                    finally
                    {
                        await Task.Run(temporaryPorts.Dispose);
                    }
                }
            }
        });
    }

    private async Task RunSelectedTestAsync(string testName, Func<TargetRow, bool> canTest,
        Func<TargetRow[], Action<TargetMeasurement>, CancellationToken, Task<string?>> run)
    {
        if (_busy || _closed)
        {
            return;
        }
        var selection = targetList.SelectedItems.Cast<TargetRow>().ToArray();
        var targets = selection.Where(canTest).ToArray();
        if (targets.Length == 0)
        {
            return;
        }
        using var diagnosticCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _diagnosticCancellation = diagnosticCancellation;
        _busy = true;
        _operationVersion++;
        workspaceToolbar.IsEnabled = false;
        cancelDiagnostics.Visibility = Visibility.Visible;
        statusText.Text = $"正在检测{testName}…";
        var completed = 0;
        var reachable = 0;
        string? readingLabel = null;
        var displayThrottle = Stopwatch.StartNew();
        try
        {
            var notice = await run(targets, reading =>
            {
                completed++;
                reachable += reading.Reachable ? 1 : 0;
                readingLabel = reading.Label;
                if (displayThrottle.ElapsedMilliseconds >= 80)
                {
                    statusText.Text = $"正在检测{testName} {completed}/{targets.Length}";
                    displayThrottle.Restart();
                }
            }, diagnosticCancellation.Token);
            var skipped = selection.Length - targets.Length;
            statusText.Text = selection.Length == 1 ? $"{testName}：{readingLabel}"
                : $"{testName}：已测 {completed} 个，{completed - reachable} 个为 -1，跳过 {skipped} 个。";
            if (notice is not null)
            {
                statusText.Text += $" {notice}";
            }
        }
        catch (OperationCanceledException) when (diagnosticCancellation.IsCancellationRequested)
        {
            if (!_closed)
            {
                statusText.Text = $"已停止{testName}检测（{completed}/{targets.Length}）。";
            }
        }
        catch (Exception error) when (IsProbeException(error))
        {
            Logging.SaveLog(nameof(PanelPortsView), error);
            statusText.Text = error is InvalidDataException ? error.Message : $"未完成{testName}检测。";
        }
        finally
        {
            _diagnosticCancellation = null;
            _busy = false;
            workspaceToolbar.IsEnabled = !_closed;
            cancelDiagnostics.Visibility = Visibility.Collapsed;
            RefreshActivePorts();
        }
    }

    private static Task MeasureTargetsAsync(IReadOnlyList<TargetRow> targets, int concurrency,
        Func<TargetRow, Task<TargetMeasurement>> measure, Action<TargetRow> markUnavailable,
        Action<TargetMeasurement> report, CancellationToken token)
    {
        // Start and resume workers on the dispatcher; only the underlying network work is concurrent.
        var next = 0;
        return Task.WhenAll(Enumerable.Range(0, Math.Min(concurrency, targets.Count)).Select(_ => RunWorkerAsync()));

        async Task RunWorkerAsync()
        {
            while (next < targets.Count)
            {
                token.ThrowIfCancellationRequested();
                var target = targets[next++];
                TargetMeasurement reading;
                try
                {
                    reading = await measure(target);
                }
                catch (Exception error) when (IsProbeException(error))
                {
                    token.ThrowIfCancellationRequested();
                    markUnavailable(target);
                    Logging.SaveLog(nameof(PanelPortsView), error);
                    reading = error is InvalidDataException
                        ? new TargetMeasurement(false, $"-1（{error.Message}）") : TargetMeasurement.Unavailable;
                }
                report(reading);
            }
        }
    }

    private static bool IsProbeException(Exception error) => error is InvalidDataException or HttpRequestException
        or IOException or JsonException or Win32Exception or UnauthorizedAccessException or InvalidOperationException
        or ArgumentException;

    private static TargetMeasurement LatencyReading(int latency) =>
        latency < 0 ? TargetMeasurement.Unavailable : new TargetMeasurement(true, $"{latency} ms");

    private void StopDiagnostics(object sender, RoutedEventArgs e) => _diagnosticCancellation?.Cancel();

    private void HandleDiagnosticsEscape(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _diagnosticCancellation is { } cancellation)
        {
            e.Handled = true;
            cancellation.Cancel();
        }
    }

    private readonly record struct TargetMeasurement(bool Reachable, string Label)
    {
        public static TargetMeasurement Unavailable => new(false, "-1");
    }
}
