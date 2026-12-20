using System.Collections;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using McpWorkbench.Core;
using Microsoft.Win32.SafeHandles;

namespace McpWorkbench.Runtime;

public sealed class ProcessStartException : Exception
{
    public ProcessStartException(string message) : base(message) { }
    public ProcessStartException(string message, Exception inner) : base(message, inner) { }
}

public sealed class ProcessLaunchOptions
{
    public string Command { get; set; } = string.Empty;
    public IReadOnlyList<string> Args { get; set; } = Array.Empty<string>();
    public string WorkingDirectory { get; set; } = string.Empty;
    public IReadOnlyList<ConfigEntry> Env { get; set; } = Array.Empty<ConfigEntry>();
    public Action<string>? StderrHandler { get; set; }
}

public sealed record ResolvedCommand(string ApplicationPath, string CommandLine, string? WorkingDirectory);

/// <summary>Windows 命令行解析：按 PATH/PATHEXT 解析可执行文件；.cmd/.bat 自动经 cmd.exe /d /s /c 启动。</summary>
public static class CommandResolver
{
    public static ResolvedCommand Resolve(string command, IReadOnlyList<string> args, string? workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        if (string.IsNullOrWhiteSpace(command)) throw new ProcessStartException("启动命令为空");
        command = command.Trim();
        args ??= Array.Empty<string>();

        var cwd = string.IsNullOrWhiteSpace(workingDirectory) ? null : Path.GetFullPath(workingDirectory);
        if (cwd is not null && !Directory.Exists(cwd)) throw new ProcessStartException($"工作目录不存在：{cwd}");

        var pathext = environment.TryGetValue("PATHEXT", out var pe) && !string.IsNullOrWhiteSpace(pe)
            ? pe.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.StartsWith('.')).ToList()
            : new List<string> { ".COM", ".EXE", ".BAT", ".CMD" };
        if (!pathext.Any(e => e.Equals(".CMD", StringComparison.OrdinalIgnoreCase))) pathext.Add(".CMD");
        if (!pathext.Any(e => e.Equals(".EXE", StringComparison.OrdinalIgnoreCase))) pathext.Add(".EXE");

        var found = FindExecutable(command, cwd, environment, pathext)
                    ?? throw new ProcessStartException($"找不到可执行文件“{command}”（已搜索当前目录与 PATH）");

        var ext = Path.GetExtension(found);
        if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var comspec = (environment.TryGetValue("ComSpec", out var cs) && !string.IsNullOrWhiteSpace(cs))
                ? cs
                : Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var inner = QuoteArgument(found);
            if (args.Count > 0) inner += " " + string.Join(" ", args.Select(QuoteArgument));
            var commandLine = $"{QuoteArgument(comspec)} /d /s /c \"{inner}\"";
            return new ResolvedCommand(comspec, commandLine, cwd);
        }

        var line = QuoteArgument(found);
        if (args.Count > 0) line += " " + string.Join(" ", args.Select(QuoteArgument));
        return new ResolvedCommand(found, line, cwd);
    }

    private static string? FindExecutable(string command, string? cwd, IReadOnlyDictionary<string, string> environment, List<string> pathext)
    {
        bool HasSeparator(string s) => s.Contains('\\') || s.Contains('/');
        string? Probe(string candidate)
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            if (string.IsNullOrEmpty(Path.GetExtension(candidate)))
            {
                foreach (var ext in pathext)
                {
                    var withExt = candidate + ext;
                    if (File.Exists(withExt)) return Path.GetFullPath(withExt);
                }
            }
            return null;
        }

        if (Path.IsPathRooted(command) || HasSeparator(command))
        {
            var baseCandidate = Path.IsPathRooted(command)
                ? command
                : Path.Combine(cwd ?? Environment.CurrentDirectory, command);
            return Probe(baseCandidate);
        }

        var dirs = new List<string>();
        if (cwd is not null) dirs.Add(cwd);
        dirs.Add(Environment.CurrentDirectory);
        if (environment.TryGetValue("PATH", out var path) && !string.IsNullOrWhiteSpace(path))
        {
            foreach (var entry in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
                if (!string.IsNullOrWhiteSpace(dir)) dirs.Add(dir);
            }
        }
        dirs.Add(AppContext.BaseDirectory);

        foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var candidate = Path.Combine(dir, command);
                var hit = Probe(candidate);
                if (hit is not null) return hit;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 忽略非法 PATH 项
            }
        }
        return null;
    }

    /// <summary>按 CommandLineToArgvW / MSVC CRT 规则为单个参数加引号转义。</summary>
    public static string QuoteArgument(string? arg)
    {
        arg ??= string.Empty;
        if (arg.Length == 0) return "\"\"";
        if (!arg.Any(c => c == ' ' || c == '\t' || c == '"' || c == '\n' || c == '\v')) return arg;
        var sb = new StringBuilder();
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }
            if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
                continue;
            }
            if (backslashes > 0)
            {
                sb.Append('\\', backslashes);
                backslashes = 0;
            }
            sb.Append(ch);
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}

/// <summary>
/// 受 JobObject 托管的子进程：CreateProcessW(CREATE_SUSPENDED) → AssignProcessToJobObject → ResumeThread，
/// 消除“创建后、入 Job 前”的孤儿窗口；stdin/stdout/stderr 全部走匿名管道。
/// </summary>
public sealed class ManagedProcess : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _stdinGate = new(1, 1);
    private readonly ConcurrentQueue<string> _stderrTail = new();
    private readonly CancellationTokenSource _stderrCts = new();
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly StreamReader _stderr;
    private readonly Task<int> _exitTask;
    private readonly Task _stderrDrainTask;
    private IntPtr _jobHandle;
    private IntPtr _processHandle;
    private int _disposed;
    private const int MaxStderrLines = 200;

    public int ProcessId { get; }
    public string CommandLine { get; }
    public Task<int> Exited => _exitTask;
    public bool HasExited => _exitTask.IsCompleted;
    public event Action<string>? StderrLine;

    private ManagedProcess(IntPtr jobHandle, IntPtr processHandle, int processId, string commandLine,
        FileStream stdinStream, FileStream stdoutStream, FileStream stderrStream, Action<string>? stderrHandler)
    {
        _jobHandle = jobHandle;
        _processHandle = processHandle;
        ProcessId = processId;
        CommandLine = commandLine;
        if (stderrHandler is not null) StderrLine += stderrHandler;

        _stdin = new StreamWriter(stdinStream, new UTF8Encoding(false), 4096, leaveOpen: false)
        {
            AutoFlush = true,
            NewLine = "\n"
        };
        _stdout = new StreamReader(stdoutStream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);
        _stderr = new StreamReader(stderrStream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);

        _exitTask = Task.Run(WaitForExitCore);
        _stderrDrainTask = Task.Run(DrainStderrAsync);
    }

    public static Task<ManagedProcess> StartAsync(ProcessLaunchOptions options, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Start(options));
    }

    public static ManagedProcess Start(ProcessLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var environment = BuildEnvironment(options.Env);
        var resolved = CommandResolver.Resolve(options.Command, options.Args, options.WorkingDirectory, environment);
        if (resolved.CommandLine.Length > 32000) throw new ProcessStartException("命令行过长（超过 Windows 32K 限制）");
        var envBlock = BuildEnvironmentBlock(environment);

        IntPtr stdinRead = IntPtr.Zero, stdinWrite = IntPtr.Zero;
        IntPtr stdoutRead = IntPtr.Zero, stdoutWrite = IntPtr.Zero;
        IntPtr stderrRead = IntPtr.Zero, stderrWrite = IntPtr.Zero;
        IntPtr envPtr = IntPtr.Zero;
        JobObject? job = null;
        var inheritable = new NativeMethods.SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<NativeMethods.SECURITY_ATTRIBUTES>(),
            bInheritHandle = true
        };

        try
        {
            CreatePipeChecked(out stdinRead, out stdinWrite, ref inheritable);
            CreatePipeChecked(out stdoutRead, out stdoutWrite, ref inheritable);
            CreatePipeChecked(out stderrRead, out stderrWrite, ref inheritable);

            // 父进程持有的端点必须不可继承，否则子进程会继承自己的 stdin 写端 / stdout 读端，导致 EOF 永远不到达
            if (!NativeMethods.SetHandleInformation(stdinWrite, NativeMethods.HANDLE_FLAG_INHERIT, 0) ||
                !NativeMethods.SetHandleInformation(stdoutRead, NativeMethods.HANDLE_FLAG_INHERIT, 0) ||
                !NativeMethods.SetHandleInformation(stderrRead, NativeMethods.HANDLE_FLAG_INHERIT, 0))
                throw NativeMethods.LastError();

            job = new JobObject();
            envPtr = Marshal.StringToHGlobalUni(envBlock);

            var si = new NativeMethods.STARTUPINFO
            {
                cb = Marshal.SizeOf<NativeMethods.STARTUPINFO>(),
                dwFlags = (int)NativeMethods.STARTF_USESTDHANDLES,
                hStdInput = stdinRead,
                hStdOutput = stdoutWrite,
                hStdError = stderrWrite
            };
            var commandLine = new StringBuilder(resolved.CommandLine, resolved.CommandLine.Length + 16);
            uint flags = NativeMethods.CREATE_SUSPENDED | NativeMethods.CREATE_NO_WINDOW | NativeMethods.CREATE_UNICODE_ENVIRONMENT;
            if (!NativeMethods.CreateProcessW(resolved.ApplicationPath, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags, envPtr, resolved.WorkingDirectory, ref si, out var pi))
            {
                var error = NativeMethods.LastError();
                throw new ProcessStartException($"无法启动进程“{options.Command}”：{error.Message}（Win32 {error.NativeErrorCode}）", error);
            }

            // CreateProcess 成功后父进程立刻关闭子进程侧管道端
            CloseLocal(ref stdinRead);
            CloseLocal(ref stdoutWrite);
            CloseLocal(ref stderrWrite);

            try
            {
                // 进程仍处于挂起状态，此时加入 Job 不存在竞态窗口
                job.AssignProcess(pi.hProcess);
                if (NativeMethods.ResumeThread(pi.hThread) == uint.MaxValue)
                    throw NativeMethods.LastError();
            }
            catch (Exception ex)
            {
                NativeMethods.TerminateProcess(pi.hProcess, 1);
                NativeMethods.CloseHandle(pi.hProcess);
                throw new ProcessStartException($"无法把进程加入 JobObject 或恢复运行：{ex.Message}", ex);
            }
            finally
            {
                NativeMethods.CloseHandle(pi.hThread);
            }

            var stdinStream = new FileStream(new SafeFileHandle(stdinWrite, ownsHandle: true), FileAccess.Write, 4096, isAsync: false);
            stdinWrite = IntPtr.Zero;
            var stdoutStream = new FileStream(new SafeFileHandle(stdoutRead, ownsHandle: true), FileAccess.Read, 4096, isAsync: false);
            stdoutRead = IntPtr.Zero;
            var stderrStream = new FileStream(new SafeFileHandle(stderrRead, ownsHandle: true), FileAccess.Read, 4096, isAsync: false);
            stderrRead = IntPtr.Zero;

            var jobHandle = job.TransferHandle();
            job = null;
            var process = new ManagedProcess(jobHandle, pi.hProcess, (int)pi.dwProcessId, resolved.CommandLine, stdinStream, stdoutStream, stderrStream, options.StderrHandler);
            return process;
        }
        catch (ProcessStartException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ProcessStartException($"无法启动进程“{options.Command}”：{ex.Message}", ex);
        }
        finally
        {
            CloseLocal(ref stdinRead);
            CloseLocal(ref stdinWrite);
            CloseLocal(ref stdoutRead);
            CloseLocal(ref stdoutWrite);
            CloseLocal(ref stderrRead);
            CloseLocal(ref stderrWrite);
            if (envPtr != IntPtr.Zero) Marshal.FreeHGlobal(envPtr);
            job?.Dispose();
        }
    }

    private static void CreatePipeChecked(out IntPtr read, out IntPtr write, ref NativeMethods.SECURITY_ATTRIBUTES attributes)
    {
        if (!NativeMethods.CreatePipe(out read, out write, ref attributes, 0))
        {
            read = IntPtr.Zero;
            write = IntPtr.Zero;
            throw NativeMethods.LastError();
        }
    }

    private static void CloseLocal(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }

    private static Dictionary<string, string> BuildEnvironment(IEnumerable<ConfigEntry>? overlay)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry item in Environment.GetEnvironmentVariables())
        {
            if (item.Key is string key && item.Value is string value) map[key] = value;
        }
        foreach (var entry in overlay ?? Array.Empty<ConfigEntry>())
        {
            if (string.IsNullOrWhiteSpace(entry.Key)) continue;
            map[entry.Key.Trim()] = entry.Value ?? string.Empty;
        }
        return map;
    }

    private static string BuildEnvironmentBlock(Dictionary<string, string> environment)
    {
        var sb = new StringBuilder();
        foreach (var pair in environment.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (pair.Key.Contains('=') || pair.Key.Contains('\0'))
                throw new ProcessStartException($"环境变量名非法：{pair.Key}");
            sb.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }
        sb.Append('\0');
        var block = sb.ToString();
        if (block.Length > 32767) throw new ProcessStartException("合并后的环境变量块超过 Windows 32767 字符限制");
        return block;
    }

    public StreamReader StandardOutput => _stdout;

    public async Task WriteLineAsync(string line, CancellationToken ct = default)
    {
        await _stdinGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(ManagedProcess));
            await _stdin.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        }
        finally
        {
            _stdinGate.Release();
        }
    }

    public IReadOnlyList<string> GetStderrSnapshot() => _stderrTail.ToArray();

    public string GetStderrTail(int maxChars = 600)
    {
        var text = string.Join(Environment.NewLine, _stderrTail.ToArray());
        return text.Length <= maxChars ? text : text[^maxChars..];
    }

    /// <summary>终止整个 Job（含子进程树），随后关闭 Job 句柄。</summary>
    public void Terminate(uint exitCode = 1)
    {
        lock (_gate)
        {
            if (_jobHandle != IntPtr.Zero)
            {
                NativeMethods.TerminateJobObject(_jobHandle, exitCode);
            }
        }
    }

    private int WaitForExitCore()
    {
        var code = -1;
        try
        {
            var wait = NativeMethods.WaitForSingleObject(_processHandle, NativeMethods.INFINITE);
            if (wait == NativeMethods.WAIT_OBJECT_0 && NativeMethods.GetExitCodeProcess(_processHandle, out var exitCode))
                code = unchecked((int)exitCode);
        }
        catch
        {
            code = -1;
        }
        finally
        {
            lock (_gate)
            {
                if (_jobHandle != IntPtr.Zero)
                {
                    // 根进程退出后关闭 Job 句柄：KILL_ON_JOB_CLOSE 顺带清理可能残留的子进程
                    NativeMethods.CloseHandle(_jobHandle);
                    _jobHandle = IntPtr.Zero;
                }
                if (_processHandle != IntPtr.Zero)
                {
                    NativeMethods.CloseHandle(_processHandle);
                    _processHandle = IntPtr.Zero;
                }
            }
        }
        return code;
    }

    private async Task DrainStderrAsync()
    {
        try
        {
            while (true)
            {
                var line = await _stderr.ReadLineAsync(_stderrCts.Token).ConfigureAwait(false);
                if (line is null) break;
                _stderrTail.Enqueue(line);
                while (_stderrTail.Count > MaxStderrLines) _stderrTail.TryDequeue(out _);
                try { StderrLine?.Invoke(line); } catch { /* 订阅者异常不影响读取 */ }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // 进程结束或已释放
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Terminate(1); } catch { /* 忽略 */ }
        try { _exitTask.Wait(3000); } catch { /* 忽略 */ }
        lock (_gate)
        {
            if (_jobHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_jobHandle);
                _jobHandle = IntPtr.Zero;
            }
        }
        try { _stderrCts.Cancel(); } catch { /* 忽略 */ }
        try { _stdin.Dispose(); } catch { /* 忽略 */ }
        try { _stdout.Dispose(); } catch { /* 忽略 */ }
        try { _stderr.Dispose(); } catch { /* 忽略 */ }
        try { _stderrDrainTask.Wait(1000); } catch { /* 忽略 */ }
        try { _exitTask.Wait(1000); } catch { /* 忽略 */ }
        _stderrCts.Dispose();
        _stdinGate.Dispose();
    }
}
