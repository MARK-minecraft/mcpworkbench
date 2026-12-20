using System.Reflection;
using McpWorkbench.Core;
using McpWorkbench.Data;

namespace McpWorkbench.App.Services;

public static class AppInfo
{
    /// <summary>应用版本（与 csproj 的 Version 一致，如 1.0.0）。</summary>
    public static string Version { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var assembly = typeof(AppInfo).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            if (plus >= 0) info = info[..plus];
            info = info.Trim();
            if (info.Length > 0) return info;
        }
        var v = assembly.GetName().Version ?? new Version(1, 0, 0);
        return $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";
    }
}

/// <summary>
/// 命令行入口：McpWorkbench.exe --apply-update &lt;payloadDir&gt; &lt;installDir&gt; &lt;waitPid&gt;
/// 由已下载并校验通过的新版本可执行文件以该模式启动，等待旧进程退出后替换安装目录中的文件并重启应用。
/// </summary>
public static class UpdateApplier
{
    public static bool TryParse(string[] args, out string payloadDir, out string installDir, out int waitPid)
    {
        payloadDir = string.Empty;
        installDir = string.Empty;
        waitPid = 0;
        if (args.Length < 4 || !string.Equals(args[0], "--apply-update", StringComparison.OrdinalIgnoreCase)) return false;
        if (!int.TryParse(args[3], out waitPid)) return false;
        payloadDir = args[1];
        installDir = args[2];
        return !string.IsNullOrWhiteSpace(payloadDir) && !string.IsNullOrWhiteSpace(installDir);
    }

    public static int Run(string payloadDir, string installDir, int waitPid)
    {
        WorkbenchLog? log = null;
        try
        {
            var paths = WorkspacePaths.Resolve();
            paths.EnsureCreated();
            log = new WorkbenchLog(paths, "update.log");
            log.Info($"开始应用更新：{payloadDir} → {installDir}（等待进程 {waitPid} 退出）");
        }
        catch
        {
            // 日志初始化失败不阻止更新
        }
        var code = UpdateInstaller.Apply(payloadDir, installDir, waitPid, message => log?.Info(message), restart: true);
        if (code != 0) log?.Error($"更新未完成，退出码 {code}");
        return code;
    }
}
