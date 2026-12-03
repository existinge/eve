using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Eve.Core
{
    public enum ProcessContentionRole
    {
        Foreground,
        ProtectedUserWorkload,
        ActiveBackgroundContender,
        IdleBackground
    }

    public class ProcessContentionFinding
    {
        public string ProcessName = "";
        public int InstanceCount;
        public double WorkingSetMB;
        public double MeasuredCpuPct;
        public ProcessContentionRole Role = ProcessContentionRole.IdleBackground;
        public bool IsProtectedUserWorkload { get { return Role == ProcessContentionRole.ProtectedUserWorkload || Role == ProcessContentionRole.Foreground; } }
        public bool EligibleForEcoQos { get { return Role == ProcessContentionRole.ActiveBackgroundContender; } }
        public string Reason = "";
    }

    public class ProcessEcoQosSnapshot
    {
        public int Pid;
        public string ProcessName = "";
        public DateTime StartTimeUtc;
        public bool EcoQosEnabled;
    }

    // Contextual process optimization using documented Windows EcoQoS (ProcessPowerThrottling).
    // NEVER uses memory consumption alone as evidence of CPU contention; requires measured CPU activity.
    // NEVER blindly assigns games High priority and NEVER pins processes to fixed CPU cores.
    // Explicitly distinguishes Foreground, ProtectedUserWorkload (OBS/Discord/Audio/Peripherals), ActiveBackgroundContender, and IdleBackground.
    // Captures process StartTimeUtc to prevent PID-reuse corruption on restoration.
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

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        public static int GetForegroundProcessId()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return -1;
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                return unchecked((int)pid);
            }
            catch { return -1; }
        }

        // Analyzes actual CPU contention (NOT memory alone!) while protecting foreground & user-approved workloads.
        public static List<ProcessContentionFinding> AnalyzeContention(SystemCapabilities cap)
        {
            var results = new List<ProcessContentionFinding>();
            if (cap == null || cap.TopMemoryProcesses == null) return results;

            foreach (var grp in cap.TopMemoryProcesses)
            {
                if (string.IsNullOrEmpty(grp.ProcessName)) continue;
                if (grp.IsForeground)
                {
                    results.Add(new ProcessContentionFinding
                    {
                        ProcessName = grp.ProcessName,
                        InstanceCount = grp.InstanceCount,
                        WorkingSetMB = grp.TotalWorkingSetMB,
                        MeasuredCpuPct = grp.CpuPct,
                        Role = ProcessContentionRole.Foreground,
                        Reason = "Active foreground window — never throttled."
                    });
                    continue;
                }
                if (ProtectedWorkloads.Contains(grp.ProcessName))
                {
                    results.Add(new ProcessContentionFinding
                    {
                        ProcessName = grp.ProcessName,
                        InstanceCount = grp.InstanceCount,
                        WorkingSetMB = grp.TotalWorkingSetMB,
                        MeasuredCpuPct = grp.CpuPct,
                        Role = ProcessContentionRole.ProtectedUserWorkload,
                        Reason = "Protected user workload (recording, communication, audio, or peripheral utility) — never throttled."
                    });
                    continue;
                }
                if (BackgroundContenders.Contains(grp.ProcessName))
                {
                    // Require ACTUAL measured CPU contention (>= 3.0% CPU), never memory footprint alone!
                    bool activeCpu = grp.CpuPct >= 3.0;
                    results.Add(new ProcessContentionFinding
                    {
                        ProcessName = grp.ProcessName,
                        InstanceCount = grp.InstanceCount,
                        WorkingSetMB = grp.TotalWorkingSetMB,
                        MeasuredCpuPct = grp.CpuPct,
                        Role = activeCpu ? ProcessContentionRole.ActiveBackgroundContender : ProcessContentionRole.IdleBackground,
                        Reason = activeCpu
                            ? string.Format("Active background CPU contention ({0:0.0}% CPU, {1:0} MB RAM) — eligible for reversible EcoQoS.", grp.CpuPct, grp.TotalWorkingSetMB)
                            : string.Format("Idle background memory footprint ({0:0} MB RAM, {1:0.0}% CPU) — no CPU contention observed; not throttled.", grp.TotalWorkingSetMB, grp.CpuPct)
                    });
                }
            }
            return results;
        }

        public static bool TryApplyEcoQos(int pid, out ProcessEcoQosSnapshot snapshot, out string detail)
        {
            snapshot = null;
            detail = "";
            if (pid == GetForegroundProcessId()) { detail = "Refused: PID " + pid + " is the active foreground window."; return false; }
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (ProtectedWorkloads.Contains(p.ProcessName))
                    { detail = "Refused: " + p.ProcessName + " is a protected user workload."; return false; }
                    DateTime startUtc = p.StartTime.ToUniversalTime();
                    if (!TrySetEcoQosRaw(pid, true, out detail)) return false;
                    snapshot = new ProcessEcoQosSnapshot { Pid = pid, ProcessName = p.ProcessName, StartTimeUtc = startUtc, EcoQosEnabled = true };
                    return true;
                }
            }
            catch (Exception ex) { detail = "Could not inspect/apply EcoQoS to PID " + pid + ": " + ex.Message; return false; }
        }

        // Safely restores original scheduling policy ONLY if the exact process instance (PID + Name + StartTimeUtc) is still running.
        public static bool TryRestoreEcoQos(ProcessEcoQosSnapshot snapshot, out string detail)
        {
            detail = "";
            if (snapshot == null) { detail = "No snapshot provided."; return false; }
            try
            {
                using (var p = Process.GetProcessById(snapshot.Pid))
                {
                    bool sameInstance = string.Equals(p.ProcessName, snapshot.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                                        Math.Abs((p.StartTime.ToUniversalTime() - snapshot.StartTimeUtc).TotalSeconds) < 2.0;
                    if (!sameInstance)
                    {
                        detail = "Original process exited and PID " + snapshot.Pid + " was reused (" + p.ProcessName + "); safely skipped.";
                        return true;
                    }
                    return TrySetEcoQosRaw(snapshot.Pid, false, out detail);
                }
            }
            catch (ArgumentException)
            {
                detail = "Process " + snapshot.ProcessName + " (PID " + snapshot.Pid + ") already exited; no restoration needed.";
                return true;
            }
            catch (Exception ex) { detail = ex.Message; return false; }
        }

        static bool TrySetEcoQosRaw(int pid, bool enable, out string detail)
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
