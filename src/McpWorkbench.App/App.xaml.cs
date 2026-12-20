using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using McpWorkbench.App.Services;
using McpWorkbench.App.ViewModels;
using McpWorkbench.Core;
using Loc = McpWorkbench.Core.Localization;
using McpWorkbench.Data;
using McpWorkbench.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace McpWorkbench.App;

public partial class App : Application
{
    private const string MutexName = "Local\\McpWorkbench.SingleInstance.v1";
    private Mutex? _instanceMutex;
    private ServiceProvider? _services;
    private WorkbenchLog? _log;
    private string[] _startupArgs = Array.Empty<string>();
    private bool _restartRequested;

    /// <summary>语言切换等需要重载界面的场景：释放单实例与资源后拉起新进程。</summary>
    public static void RequestRestart()
    {
        if (Application.Current is App app)
        {
            app._restartRequested = true;
            app.Shutdown();
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _startupArgs = e.Args;

        // 更新模式：由暂存目录中的新版本可执行文件启动，替换安装目录文件并重启，不进入主界面
        if (UpdateApplier.TryParse(e.Args, out var payloadDir, out var installDir, out var waitPid))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var exitCode = UpdateApplier.Run(payloadDir, installDir, waitPid);
            Shutdown(exitCode);
            return;
        }

        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(Loc.Translate("McpWorkbench 已在运行中，请切换到已打开的窗口。"), "McpWorkbench", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => _log?.Error("未处理的异常", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _log?.Error("未观察的任务异常", args.Exception);
            args.SetObserved();
        };

        try
        {
            var paths = WorkspacePaths.Resolve(DataDirFromArgs(e.Args));
            paths.EnsureCreated();
            _log = new WorkbenchLog(paths);
            _log.Info($"启动 McpWorkbench，数据目录：{paths.Root}");

            _services = BuildServices(paths, _log);
            _services.GetRequiredService<WorkbenchDatabase>().InitializeAsync().GetAwaiter().GetResult();

            // 界面语言在建窗口前生效；英文模式下安装运行时文本翻译器
            var startupSettings = _services.GetRequiredService<SettingsService>().LoadAsync().GetAwaiter().GetResult();
            Loc.SetLanguage(startupSettings.Language);
            if (Loc.IsEnglish) UiTextTranslator.Install();

            // 本地 Agent 守护：托管桥事件 + hooks 端口 + 日志 tailer + 进程兜底
            var monitor = _services.GetRequiredService<AgentMonitorService>();
            _ = monitor.StartAsync();

            var window = new MainWindow();
            var viewModel = _services.GetRequiredService<MainViewModel>();
            window.DataContext = viewModel;
            MainWindow = window;
            window.Show();
            _ = viewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            _log?.Error("启动失败", ex);
            MessageBox.Show(Loc.Translate("McpWorkbench 启动失败：") + ex.Message, "McpWorkbench", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>支持 --data-dir &lt;dir&gt; 或 --data-dir=&lt;dir&gt; 覆盖数据目录，便于多实例测试与便携运行。</summary>
    private static string? DataDirFromArgs(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--data-dir", StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]) ? args[i + 1] : null;
            const string prefix = "--data-dir=";
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = arg[prefix.Length..].Trim();
                return value.Length > 0 ? value : null;
            }
        }
        return null;
    }

    private static ServiceProvider BuildServices(WorkspacePaths paths, WorkbenchLog log)
    {
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton(log);

        // 数据层
        services.AddSingleton<WorkbenchDatabase>();
        services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        services.AddSingleton<WorkbenchRepository>();
        services.AddSingleton<IWorkbenchRepository>(sp => sp.GetRequiredService<WorkbenchRepository>());
        services.AddSingleton<IReadOnlyServerRepository>(sp => sp.GetRequiredService<WorkbenchRepository>());
        services.AddSingleton<ExportTargetRepository>();
        services.AddSingleton<IExportTargetRepository>(sp => sp.GetRequiredService<ExportTargetRepository>());
        services.AddSingleton<IReadOnlyExportTargetRepository>(sp => sp.GetRequiredService<ExportTargetRepository>());
        services.AddSingleton<SqliteAuditRepository>();
        services.AddSingleton<IAuditRepository>(sp => sp.GetRequiredService<SqliteAuditRepository>());
        services.AddSingleton<JsonlExportAuditSink>();
        services.AddSingleton<IExportAuditSink>(sp => sp.GetRequiredService<JsonlExportAuditSink>());
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<ISettingsStore>(sp => sp.GetRequiredService<SettingsStore>());

        // 领域服务
        services.AddSingleton<IValidationProbe, McpServerProbe>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<SnapshotService>();
        services.AddSingleton<ServerService>();
        services.AddSingleton<ImportService>();
        services.AddSingleton<ValidationService>();
        services.AddSingleton<ExportService>();
        services.AddSingleton<IRiskConfirmation, WpfRiskConfirmation>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<DiagnosticsService>();
        services.AddSingleton<AgentMonitorService>(sp => new AgentMonitorService(sp.GetRequiredService<WorkspacePaths>()));

        // 界面服务
        services.AddSingleton<AppBus>();
        services.AddSingleton<IAppDialogs, WpfDialogService>();

        // 视图模型
        services.AddSingleton<OverviewViewModel>();
        services.AddSingleton<ServersViewModel>();
        services.AddSingleton<TestBenchViewModel>();
        services.AddSingleton<SnapshotsViewModel>();
        services.AddSingleton<ExportsViewModel>();
        services.AddSingleton<AuditViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AgentViewModel>();
        services.AddSingleton<MainViewModel>();
        return services.BuildServiceProvider();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log?.Error("界面线程未处理异常", e.Exception);
        try
        {
            MessageBox.Show(Loc.Translate("操作出现异常：") + e.Exception.Message, "McpWorkbench", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch
        {
            // 弹窗失败时只记录日志
        }
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _log?.Info("退出 McpWorkbench"); } catch { /* 忽略 */ }
        try { _services?.Dispose(); } catch { /* 忽略 */ }
        try { _instanceMutex?.ReleaseMutex(); } catch { /* 非持有者忽略 */ }
        _instanceMutex?.Dispose();
        _instanceMutex = null;
        base.OnExit(e);
        if (_restartRequested) LaunchRestart();
    }

    private void LaunchRestart()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
                exe = Path.Combine(AppContext.BaseDirectory, "McpWorkbench.exe");
            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false
            };
            foreach (var arg in _startupArgs) startInfo.ArgumentList.Add(arg);
            Process.Start(startInfo)?.Dispose();
        }
        catch
        {
            // 重启失败时静默退出，用户可手动重新打开
        }
    }
}
