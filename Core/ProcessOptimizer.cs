using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace Eve.Core
{
    public class ProcessContentionFinding
    {
        public string ProcessName = "";
        public int InstanceCount;
        public double WorkingSetMB;
        public bool IsProtectedUserWorkload;
        public bool EligibleForEcoQos;
        public string Reason = "";
    }

    // Contextual process optimization using documented Windows EcoQoS (ProcessPowerThrottling).
    // NEVER blindly assigns games High priority and NEVER pins processes to fixed CPU cores.
    // Explicitly protects user-approved recording (OBS), communication (Discord/Teams), audio, and peripheral software.
    public static class ProcessOptimizer
    {
        static readonly HashSet<string> ProtectedWorkloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "obs64", "obs32", "Discord", "Teams", "dwm", "explorer", "audiodg", "svchost",
            "lghub", "iCUE", "RazerSynapse", "SteelSeriesGG", "Voicemeeter", "EqualizerAPO"
        };

        static readonly HashSet<string> BackgroundContenders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "msedge", "brave", "OneDrive", "Dropbox", "EpicGamesLauncher",
            "EADesktop", "RiotClientServices", "steamwebhelper", "Spotify", "SearchIndexer"
        };

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
        const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
        const uint PROCESS_SET_INFORMATION = 0x0200;
        const int ProcessPowerThrottling = 4;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref PROCESS_POWER_THROTTLING_STATE info, uint infoSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        public static List<ProcessContentionFinding> AnalyzeContention(SystemCapabilities cap)
        {
            var results = new List<ProcessContentionFinding>();
            if (cap == null || cap.TopMemoryProcesses == null) return results;

            foreach (var grp in cap.TopMemoryProcesses)
            {
                if (string.IsNullOrEmpty(grp.ProcessName)) continue;
                bool isProtected = ProtectedWorkloads.Contains(grp.ProcessName);
                bool isContender = !isProtected && BackgroundContenders.Contains(grp.ProcessName) && grp.TotalWorkingSetMB >= 350.0;
                if (isProtected || isContender)
                {
                    results.Add(new ProcessContentionFinding
                    {
                        ProcessName = grp.ProcessName,
                        InstanceCount = grp.InstanceCount,
                        WorkingSetMB = grp.TotalWorkingSetMB,
                        IsProtectedUserWorkload = isProtected,
                        EligibleForEcoQos = isContender,
                        Reason = isProtected
                            ? "Protected user workload (recording, communication, audio, or peripheral utility) — never throttled."
                            : string.Format("Heavy background contender ({0:0} MB across {1} processes) — eligible for reversible EcoQoS during active 3D workloads.", grp.TotalWorkingSetMB, grp.InstanceCount)
                    });
                }
            }
            return results;
        }

        public static bool TrySetEcoQos(int pid, bool enable, out string detail)
        {
            detail = "";
            IntPtr h = IntPtr.Zero;
            try
            {
                h = OpenProcess(PROCESS_SET_INFORMATION, false, pid);
                if (h == IntPtr.Zero) { detail = "Could not open process handle (PID " + pid + ")."; return false; }
                var st = new PROCESS_POWER_THROTTLING_STATE
                {
                    Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                    ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                    StateMask = enable ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u
                };
                bool ok = SetProcessInformation(h, ProcessPowerThrottling, ref st, (uint)Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE)));
                detail = ok
                    ? (enable ? ("Enabled Windows EcoQoS Efficiency Mode on PID " + pid) : ("Restored default scheduling on PID " + pid))
                    : ("SetProcessInformation returned error " + Marshal.GetLastWin32Error());
                return ok;
            }
            catch (Exception ex) { detail = ex.Message; return false; }
            finally { if (h != IntPtr.Zero) CloseHandle(h); }
        }
    }
}
