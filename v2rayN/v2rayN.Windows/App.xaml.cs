using ServiceLib.Services.Panel;
using v2rayN.Manager;
using v2rayN.Panel;
using v2rayN.Views;

namespace v2rayN;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App
{
    public static EventWaitHandle ProgramStarted;
    private readonly CancellationTokenSource _trafficPersistence = new();

    public App()
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
    }

    /// <summary>
    /// Open only one process
    /// </summary>
    /// <param name="e"></param>
    protected override async void OnStartup(StartupEventArgs e)
    {
        var executablePath = Utils.GetExePath();
        var exePathKey = Utils.GetMd5(executablePath);

        var rebootas = e.Args.Any(t => t == Global.RebootAs);
        ProgramStarted = new EventWaitHandle(false, EventResetMode.AutoReset, exePathKey, out var bCreatedNew);
        if (!rebootas && !bCreatedNew)
        {
            ProgramStarted.Set();
            Environment.Exit(0);
            return;
        }

        if (!bCreatedNew && e.Args is [Global.RebootAs, var restartSourceId]
            && int.TryParse(restartSourceId, out var previousProcessId) && previousProcessId != Environment.ProcessId)
        {
            // The old instance owns the configured listeners until it exits.
            await WaitForRestartSourceExitAsync(previousProcessId, executablePath);
        }

        if (!AppManager.Instance.InitApp())
        {
            UI.Show($"Loading GUI configuration file is abnormal,please restart the application{Environment.NewLine}加载GUI配置文件异常,请重启应用");
            Environment.Exit(0);
            return;
        }

        AppManager.Instance.WindowDialog = new WindowDialog();

        AppManager.Instance.InitComponents();

        RxAppBuilder.CreateReactiveUIBuilder()
            .WithWpf()
            .BuildApp();

        base.OnStartup(e);

        if (ConfigTextHandler.Config.GuiItem.EnableStatistics)
        {
            try
            {
                await PanelTrafficLedger.Instance.InitializeAsync();
                _ = PanelTrafficLedger.Instance.SavePeriodicallyAsync(_trafficPersistence.Token);
            }
            catch (Exception error)
            {
                Logging.SaveLog(nameof(PanelTrafficLedger), error);
            }
        }

        try
        {
            await PanelPrimaryProfile.PrepareStoredPrimaryAsync();
        }
        catch (Exception error)
        {
            Logging.SaveLog(nameof(PanelPrimaryProfile), error);
        }

        var mainWindowViewModel = new MainWindowViewModel();
        var viewFor = SimpleViewLocator.Instance.ResolveView(mainWindowViewModel);
        viewFor!.ViewModel = mainWindowViewModel;

        var mainWindow = (MainWindow)viewFor;
        mainWindow.Show();
        MainWindow = mainWindow;
        await mainWindow.StartPanelPortsWithAppAsync();
    }

    private static async Task WaitForRestartSourceExitAsync(int processId, string executablePath)
    {
        try
        {
            using var previous = Process.GetProcessById(processId);
            if (string.Equals(previous.MainModule?.FileName, executablePath, StringComparison.OrdinalIgnoreCase))
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await previous.WaitForExitAsync(deadline.Token);
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // The old process can exit while the new instance obtains its handle.
        }
        catch (Exception error) when (error is Win32Exception or OperationCanceledException)
        {
            Logging.SaveLog(nameof(WaitForRestartSourceExitAsync), error);
        }
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Logging.SaveLog("App_DispatcherUnhandledException", e.Exception);
        e.Handled = true;
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject != null)
        {
            Logging.SaveLog("CurrentDomain_UnhandledException", (Exception)e.ExceptionObject);
        }
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Logging.SaveLog("TaskScheduler_UnobservedTaskException", e.Exception);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Logging.SaveLog("OnExit");
        _trafficPersistence.Cancel();
        base.OnExit(e);
        if (PanelTrafficLedger.Instance.IsInitialized)
        {
            try
            {
                PanelTrafficLedger.Instance.SaveAsync().GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                Logging.SaveLog(nameof(PanelTrafficLedger), error);
            }
        }
        _trafficPersistence.Dispose();
        Process.GetCurrentProcess().Kill();
    }
}
