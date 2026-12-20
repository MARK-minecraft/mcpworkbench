using McpWorkbench.Core;
using McpWorkbench.Runtime;

namespace McpWorkbench.TestHost;

/// <summary>模拟“工作台宿主”进程：通过 ManagedProcess 启动 mock server 后常驻，用于验证宿主被强杀时 Job 内的子进程树同步消失。</summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var exe = Value(args, "--exe");
        var outFile = Value(args, "--out");
        if (string.IsNullOrWhiteSpace(exe) || string.IsNullOrWhiteSpace(outFile))
        {
            Console.Error.WriteLine("usage: mcpwb-testhost --exe <mock-server.exe> --out <pid-file>");
            return 2;
        }
        try
        {
            var options = new ProcessLaunchOptions
            {
                Command = exe,
                Args = new List<string> { "--mode", "tree" },
                Env = new List<ConfigEntry> { new("MOCK_PID_FILE", outFile) }
            };
            using var process = ManagedProcess.Start(options);
            Console.WriteLine($"HOST_READY pid={process.ProcessId} childTarget={outFile}");
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("TESTHOST_ERROR " + ex.Message);
            return 1;
        }
    }

    private static string? Value(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++) if (args[i] == name) return args[i + 1];
        return null;
    }
}
