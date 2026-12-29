// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ChromaBridge.Service;

/// <summary>
/// A Windows job object that ends its processes when this process goes away, however that
/// happens: Windows closes the job's only handle, and closing it kills what is inside.
///
/// Only for children that cannot notice by themselves that the helper is gone, which is
/// OpenRGB. The provider hosts are left out on purpose: they stop when their standard input
/// closes, which also happens when the helper crashes, and they need that moment to hand
/// lighting control back. An ASUS host killed outright stays recorded as the holder of Aura
/// until LightingService restarts. The helper itself must stay out too, or the update
/// installer it starts would be killed with it.
///
/// One job per process, never reused: a process started through the Secondary Logon service
/// already sits in a job of its own, and Windows refuses to put a second such process in a
/// job that has held the first.
/// </summary>
internal sealed class KillOnCloseJob : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint LimitKillOnJobClose = 0x2000;

    private readonly SafeFileHandle _handle;

    public KillOnCloseJob()
    {
        // No security attributes, so the handle is not inherited. A child holding a copy
        // would keep the job open after the helper is gone.
        _handle = CreateJobObjectW(IntPtr.Zero, null);

        if (_handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create the job object.");

        var limits = new ExtendedLimits { Basic = { LimitFlags = LimitKillOnJobClose } };

        if (!SetInformationJobObject(_handle, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not configure the job object.");
    }

    /// <summary>Ends whatever is still in the job.</summary>
    public void Dispose() => _handle.Dispose();

    /// <summary>Puts a running process in the job. Throws <see cref="Win32Exception"/> when Windows refuses.</summary>
    public void Add(Process process)
    {
        if (!AssignProcessToJobObject(_handle, process.SafeHandle))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not add the process to the job object.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
