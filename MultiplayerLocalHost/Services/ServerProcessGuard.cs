using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MultiplayerLocalHost.Services
{
    /// <summary>
    /// v3.6.7: on Windows, put the child UnifiedServer process into a Job Object with
    /// JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so it is terminated when the game process exits
    /// (including crashes). Best effort: on Wine/Proton or if the API fails, it is a no-op.
    /// </summary>
    internal static class ServerProcessGuard
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;

        private static readonly object _lock = new object();
        private static IntPtr _jobHandle = IntPtr.Zero;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        public static void Assign(Process process)
        {
            if (process == null)
                return;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                return;
            try
            {
                lock (_lock)
                {
                    if (_jobHandle == IntPtr.Zero)
                    {
                        _jobHandle = CreateJobObject(IntPtr.Zero, null);
                        if (_jobHandle == IntPtr.Zero)
                        {
                            ModLog.Warn($"ServerProcessGuard: CreateJobObject failed (err={Marshal.GetLastWin32Error()})");
                            return;
                        }
                        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                        info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
                        var size = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                        var ptr = Marshal.AllocHGlobal(size);
                        try
                        {
                            Marshal.StructureToPtr(info, ptr, false);
                            if (!SetInformationJobObject(_jobHandle, JobObjectExtendedLimitInformation, ptr, (uint)size))
                                ModLog.Warn($"ServerProcessGuard: SetInformationJobObject failed (err={Marshal.GetLastWin32Error()})");
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(ptr);
                        }
                    }
                    if (!AssignProcessToJobObject(_jobHandle, process.Handle))
                        ModLog.Warn($"ServerProcessGuard: AssignProcessToJobObject failed (err={Marshal.GetLastWin32Error()})");
                }
            }
            catch (Exception e)
            {
                ModLog.Warn($"ServerProcessGuard: job object setup failed: {e.Message}");
            }
        }
    }
}
