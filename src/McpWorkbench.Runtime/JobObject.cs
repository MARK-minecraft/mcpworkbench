using System.ComponentModel;
using System.Runtime.InteropServices;

namespace McpWorkbench.Runtime;

/// <summary>Windows Job Object；设置 KILL_ON_JOB_CLOSE，句柄关闭（含进程崩溃）时整棵进程树被内核终止。</summary>
public sealed class JobObject : IDisposable
{
    private readonly object _gate = new();
    private IntPtr _handle;
    private bool _disposed;

    public JobObject()
    {
        _handle = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
        if (_handle == IntPtr.Zero) throw NativeMethods.LastError();

        var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        var length = Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!NativeMethods.SetInformationJobObject(_handle, NativeMethods.JobObjectExtendedLimitInformation, buffer, (uint)length))
                throw NativeMethods.LastError();
        }
        catch
        {
            Marshal.FreeHGlobal(buffer);
            NativeMethods.CloseHandle(_handle);
            _handle = IntPtr.Zero;
            throw;
        }
        Marshal.FreeHGlobal(buffer);
    }

    public void AssignProcess(IntPtr processHandle)
    {
        lock (_gate)
        {
            if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(JobObject));
            if (!NativeMethods.AssignProcessToJobObject(_handle, processHandle))
                throw NativeMethods.LastError();
        }
    }

    public void Terminate(uint exitCode = 1)
    {
        lock (_gate)
        {
            if (_handle != IntPtr.Zero) NativeMethods.TerminateJobObject(_handle, exitCode);
        }
    }

    /// <summary>把 Job 句柄所有权移交给 ManagedProcess，调用后本对象不再关闭该句柄。</summary>
    public IntPtr TransferHandle()
    {
        lock (_gate)
        {
            if (_disposed || _handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(JobObject));
            var handle = _handle;
            _handle = IntPtr.Zero;
            _disposed = true;
            return handle;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_handle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
        }
    }
}
