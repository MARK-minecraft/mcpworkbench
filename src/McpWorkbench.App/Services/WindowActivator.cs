using System.Diagnostics;
using System.Runtime.InteropServices;

namespace McpWorkbench.App.Services;

/// <summary>按进程把对应应用窗口切到前台（无通用控制接口时的最稳妥降级手段）。</summary>
internal static class WindowActivator
{
    private const int SwRestore = 9;
    private const int SwShow = 5;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    public static bool TryActivate(Process process)
    {
        try
        {
            var handle = process.MainWindowHandle;
            if (handle == IntPtr.Zero)
            {
                process.Refresh();
                handle = process.MainWindowHandle;
            }
            if (handle == IntPtr.Zero) return false;
            if (IsIconic(handle)) ShowWindow(handle, SwRestore);
            else ShowWindow(handle, SwShow);
            SetForegroundWindow(handle);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryActivate(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return TryActivate(process);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryActivateAny(params string[] processNames)
    {
        foreach (var name in processNames)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch { continue; }
            foreach (var process in processes)
            {
                using (process)
                {
                    if (process.MainWindowHandle == IntPtr.Zero) continue;
                    if (TryActivate(process)) return true;
                }
            }
        }
        return false;
    }
}
