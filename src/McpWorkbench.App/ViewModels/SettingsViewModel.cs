using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public sealed record MaskOption(string Value, string Label);

public partial class SettingsViewModel : ObservableObject
{
    private const string SampleSecret = "sk-demo-secret-9x7q";
    private readonly SettingsService _settings;
    private readonly WorkspacePaths _paths;
    private readonly AppBus _bus;
    private readonly UpdateService _updates;
    private readonly IAppDialogs _dialogs;
    private UpdateManifest? _pendingUpdate;

    public ObservableCollection<MaskOption> MaskOptions { get; } = new()
    {
        new MaskOption("dots_tail", "•••• 加末 4 位（默认）"),
        new MaskOption("tail_only", "仅显示末 4 位")
    };

    [ObservableProperty] private int requestTimeoutSeconds = 15;
    [ObservableProperty] private int validationTimeoutSeconds = 10;
    [ObservableProperty] private MaskOption? selectedMaskOption;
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

    public SettingsViewModel(SettingsService settings, WorkspacePaths paths, AppBus bus, UpdateService updates, IAppDialogs dialogs)
    {
        _settings = settings;
        _paths = paths;
        _bus = bus;
        _updates = updates;
        _dialogs = dialogs;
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
            UpdateFeedUrl = settings.UpdateFeedUrl;
            var db = _paths.DatabasePath;
            var exists = File.Exists(db);
            var size = exists ? new FileInfo(db).Length : 0;
            DatabaseInfo = exists
                ? $"{db}（{size / 1024.0:0.0} KB）"
                : $"{db}（尚未创建）";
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
            await _settings.SaveAsync(new WorkbenchSettings
            {
                RequestTimeoutSeconds = RequestTimeoutSeconds,
                ValidationTimeoutSeconds = ValidationTimeoutSeconds,
                MaskStyle = SelectedMaskOption?.Value ?? "dots_tail",
                AutoSnapshotBeforeDelete = true,
                UpdateFeedUrl = UpdateFeedUrl
            });
            await RefreshAsync();
            SaveMessage = $"已保存（{DateTime.Now:HH:mm:ss}）。请求超时 {RequestTimeoutSeconds} 秒，校验超时 {ValidationTimeoutSeconds} 秒，掩码样式：{SelectedMaskOption?.Label}。";
            _bus.Notify("设置已保存");
            await _bus.NotifyDataChangedAsync();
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
