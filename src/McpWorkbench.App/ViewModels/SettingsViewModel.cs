using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public sealed record MaskOption(string Value, string Label);

public sealed record LanguageChoice(string Code, string Label);

public partial class SettingsViewModel : ObservableObject
{
    private const string SampleSecret = "sk-demo-secret-9x7q";
    private readonly SettingsService _settings;
    private readonly WorkspacePaths _paths;
    private readonly AppBus _bus;
    private readonly UpdateService _updates;
    private readonly IAppDialogs _dialogs;
    private readonly DiagnosticsService _diagnostics;
    private readonly AgentMonitorService _monitor;
    private UpdateManifest? _pendingUpdate;

    public ObservableCollection<MaskOption> MaskOptions { get; } = new()
    {
        new MaskOption("dots_tail", "•••• 加末 4 位（默认）"),
        new MaskOption("tail_only", "仅显示末 4 位")
    };

    public ObservableCollection<LanguageChoice> LanguageOptions { get; } = new()
    {
        new LanguageChoice(Localization.SystemDefault, "跟随系统"),
        new LanguageChoice(Localization.ChineseSimplified, "简体中文"),
        new LanguageChoice(Localization.English, "English")
    };

    [ObservableProperty] private int requestTimeoutSeconds = 15;
    [ObservableProperty] private int validationTimeoutSeconds = 10;
    [ObservableProperty] private MaskOption? selectedMaskOption;
    [ObservableProperty] private LanguageChoice? selectedLanguage;
    [ObservableProperty] private string saveMessage = string.Empty;
    [ObservableProperty] private string dataRoot = string.Empty;
    [ObservableProperty] private string databaseInfo = string.Empty;
    [ObservableProperty] private string logDir = string.Empty;
    [ObservableProperty] private string exportAuditFile = string.Empty;
    [ObservableProperty] private string dotsPreview = string.Empty;
    [ObservableProperty] private string tailPreview = string.Empty;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string updateFeedUrl = string.Empty;
    [ObservableProperty] private string currentVersionText = "v" + AppInfo.Version;
    [ObservableProperty] private string updateStatus = "尚未检查更新。填写更新源地址（updates.json）后可手动检查。";
    [ObservableProperty] private string updateProgressText = string.Empty;
    [ObservableProperty] private bool isUpdateBusy;
    [ObservableProperty] private bool canInstallUpdate;
    [ObservableProperty] private string agentHookUrl = string.Empty;
    [ObservableProperty] private string agentHookStatus = string.Empty;

    public SettingsViewModel(SettingsService settings, WorkspacePaths paths, AppBus bus, UpdateService updates, IAppDialogs dialogs, DiagnosticsService diagnostics, AgentMonitorService monitor)
    {
        _settings = settings;
        _paths = paths;
        _bus = bus;
        _updates = updates;
        _dialogs = dialogs;
        _diagnostics = diagnostics;
        _monitor = monitor;
        DataRoot = paths.Root;
        LogDir = paths.LogsDir;
        ExportAuditFile = paths.ExportAuditFile;
        DotsPreview = Masking.DotsAndTail(SampleSecret);
        TailPreview = Masking.TailOnly(SampleSecret);
        bus.DataChanged += RefreshAsync;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var settings = await _settings.LoadAsync();
            RequestTimeoutSeconds = settings.RequestTimeoutSeconds;
            ValidationTimeoutSeconds = settings.ValidationTimeoutSeconds;
            SelectedMaskOption = MaskOptions.FirstOrDefault(o => o.Value == settings.MaskStyle) ?? MaskOptions[0];
            SelectedLanguage = LanguageOptions.FirstOrDefault(o => o.Code == settings.Language) ?? LanguageOptions[0];
            UpdateFeedUrl = settings.UpdateFeedUrl;
            var db = _paths.DatabasePath;
            var exists = File.Exists(db);
            var size = exists ? new FileInfo(db).Length : 0;
            DatabaseInfo = exists
                ? $"{db}（{size / 1024.0:0.0} KB）"
                : $"{db}（尚未创建）";
            var status = _monitor.GetStatus();
            AgentHookUrl = $"http://127.0.0.1:{status.HookPort}/hook/claude-code";
            AgentHookStatus = status.HookListening
                ? $"监听中 · 127.0.0.1:{status.HookPort} · 已发现日志源 {status.WatchedSources}/{status.ConfiguredSources}"
                : "未监听" + (string.IsNullOrWhiteSpace(status.HookError) ? string.Empty : "：" + status.HookError);
        }
        catch (Exception ex)
        {
            SaveMessage = "读取设置失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var previous = await _settings.LoadAsync();
            var newLanguage = SelectedLanguage?.Code ?? Localization.SystemDefault;
            await _settings.SaveAsync(new WorkbenchSettings
            {
                RequestTimeoutSeconds = RequestTimeoutSeconds,
                ValidationTimeoutSeconds = ValidationTimeoutSeconds,
                MaskStyle = SelectedMaskOption?.Value ?? "dots_tail",
                AutoSnapshotBeforeDelete = true,
                UpdateFeedUrl = UpdateFeedUrl,
                Language = newLanguage
            });
            await RefreshAsync();
            SaveMessage = $"已保存（{DateTime.Now:HH:mm:ss}）。请求超时 {RequestTimeoutSeconds} 秒，校验超时 {ValidationTimeoutSeconds} 秒，掩码样式：{SelectedMaskOption?.Label}。";
            _bus.Notify("设置已保存");
            await _bus.NotifyDataChangedAsync();

            var languageChanged = !string.Equals(
                Localization.EffectiveLanguage(previous.Language),
                Localization.EffectiveLanguage(newLanguage),
                StringComparison.OrdinalIgnoreCase);
            if (languageChanged)
            {
                SaveMessage = "界面语言已保存，重启应用后生效。";
                var restart = await _dialogs.ConfirmAsync(
                    "重启应用",
                    "界面语言已保存，需要重启应用后生效。\n现在重启吗？",
                    "立即重启");
                if (restart)
                {
                    SaveMessage = "正在重启应用…";
                    global::McpWorkbench.App.App.RequestRestart();
                }
                else
                {
                    SaveMessage = "界面语言已保存，下次启动应用时生效。";
                }
            }
        }
        catch (WorkbenchValidationException ex)
        {
            SaveMessage = "保存失败：" + ex.Message;
        }
        catch (Exception ex)
        {
            SaveMessage = "保存失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnUpdateFeedUrlChanged(string value)
    {
        if (_pendingUpdate is not null)
        {
            _pendingUpdate = null;
            CanInstallUpdate = false;
        }
    }

    [RelayCommand]
    private void CopyAgentHookUrl()
    {
        try
        {
            System.Windows.Clipboard.SetText(AgentHookUrl);
            _bus.Notify("已复制到剪贴板");
        }
        catch (Exception ex)
        {
            _bus.Notify("复制失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出脱敏诊断报告",
            Filter = "JSON 文件|*.json|所有文件|*.*",
            FileName = $"McpWorkbench-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var path = await _diagnostics.ExportAsync(dialog.FileName, AppInfo.Version);
            _bus.Notify($"诊断报告已导出：{path}");
        }
        catch (Exception ex)
        {
            _bus.Notify("导出诊断报告失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        if (IsUpdateBusy) return;
        var feed = (UpdateFeedUrl ?? string.Empty).Trim();
        _pendingUpdate = null;
        CanInstallUpdate = false;
        UpdateProgressText = string.Empty;
        if (feed.Length == 0)
        {
            UpdateStatus = "请先填写更新源地址（updates.json 的 https 链接）并保存设置。";
            return;
        }
        IsUpdateBusy = true;
        UpdateStatus = "正在检查更新…";
        try
        {
            var result = await _updates.CheckAsync(AppInfo.Version, feed);
            if (result.IsError)
            {
                UpdateStatus = "检查更新失败：" + (result.Error ?? "未知错误");
                return;
            }
            if (!result.HasUpdate || result.Manifest is null)
            {
                UpdateStatus = $"当前已是最新版本 v{result.CurrentVersion}。";
                return;
            }
            _pendingUpdate = result.Manifest;
            var notes = string.IsNullOrWhiteSpace(result.Manifest.Notes) ? "（无更新说明）" : result.Manifest.Notes.Trim();
            UpdateStatus = $"发现新版本 v{result.Manifest.Version}（当前 v{result.CurrentVersion}）：\n{notes}";
            CanInstallUpdate = true;
        }
        catch (Exception ex)
        {
            UpdateStatus = "检查更新失败：" + ex.Message;
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (IsUpdateBusy || _pendingUpdate is null) return;
        var manifest = _pendingUpdate;
        var confirmed = await _dialogs.ConfirmAsync(
            "安装更新",
            $"将下载并安装 v{manifest.Version} 更新包，校验 SHA-256 后自动重启应用。\n更新来自：{manifest.Url}",
            "下载并安装");
        if (!confirmed) return;

        IsUpdateBusy = true;
        CanInstallUpdate = false;
        try
        {
            UpdateStatus = $"正在下载 v{manifest.Version} 更新包…";
            var progress = new Progress<double>(p => UpdateProgressText = $"下载进度 {p:P0}");
            var payloadDir = await _updates.DownloadAndStageAsync(manifest, Path.Combine(_paths.Root, "updates"), progress);
            UpdateProgressText = string.Empty;
            UpdateStatus = "更新包校验通过，正在重启并应用更新…";

            var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var stagedExe = Path.Combine(payloadDir, "McpWorkbench.exe");
            var startInfo = new ProcessStartInfo
            {
                FileName = stagedExe,
                WorkingDirectory = payloadDir,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("--apply-update");
            startInfo.ArgumentList.Add(payloadDir);
            startInfo.ArgumentList.Add(installDir);
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
            Process.Start(startInfo)?.Dispose();

            System.Windows.Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateStatus = "更新失败：" + ex.Message;
            UpdateProgressText = string.Empty;
            CanInstallUpdate = true;
        }
        finally
        {
            IsUpdateBusy = false;
        }
    }
}
