using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Eve.Core
{
    public static class SensorHub
    {
        public static List<ISensorProvider> CreateDefaultProviders()
        {
            return new List<ISensorProvider>
            {
                new WindowsPerfCounterSensorProvider(),
                new NvidiaSmiSensorProvider(),
                new AmdCapabilitySensorProvider(),
                new IntelCapabilitySensorProvider()
            };
        }

        public static void CollectRelevant(SystemCapabilities cap, IEnumerable<ISensorProvider> providers = null)
        {
            var list = providers ?? CreateDefaultProviders();
            cap.Sensors.Clear();
            foreach (var p in list)
            {
                if (!p.IsRelevantFor(cap)) continue;
                try
                {
                    var readings = p.ReadSensors(cap);
                    if (readings != null) cap.Sensors.AddRange(readings);
                }
                catch (Exception ex)
                {
                    cap.Sensors.Add(new SensorReading
                    {
                        Key = "provider." + p.VendorScope.ToLowerInvariant() + ".error",
                        Subsystem = p.VendorScope,
                        Source = p.Name,
                        Availability = SensorAvailability.Error,
                        IsValid = false,
                        Note = ex.Message
                    });
                }
            }
        }
    }

    // Vendor-independent Windows telemetry: per-process GPU Engine utilization (3D, VideoEncode, VideoDecode, Copy)
    // Works on NVIDIA, AMD, and Intel with standard user privileges and zero kernel drivers.
    public class WindowsPerfCounterSensorProvider : ISensorProvider
    {
        public string Name { get { return "Windows Performance Counters"; } }
        public string VendorScope { get { return "Windows"; } }
        public bool IsRelevantFor(SystemCapabilities cap) { return true; }

        static readonly Regex GpuInstRegex = new Regex(@"pid_(\d+)_.*engtype_([a-z0-9]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public List<SensorReading> ReadSensors(SystemCapabilities cap)
        {
            var readings = new List<SensorReading>();
            DateTime now = DateTime.UtcNow;

            // 1. Per-process GPU Engine utilization (vendor-independent!)
            try
            {
                var gpuProcs = SampleGpuProcesses();
                if (cap.PrimaryGpu != null)
                    cap.PrimaryGpu.ActiveGpuProcesses = gpuProcs;

                double total3D = gpuProcs.Sum(p => p.Util3DPct);
                double totalEnc = gpuProcs.Sum(p => p.UtilEncodePct);
                double totalDec = gpuProcs.Sum(p => p.UtilDecodePct);

                readings.Add(new SensorReading
                {
                    Key = "gpu.win_engine_3d_pct",
                    Subsystem = "Graphics",
                    Source = Name,
                    Availability = SensorAvailability.Available,
                    NumericValue = Math.Round(Math.Min(100.0, total3D), 1),
                    Units = "%",
                    TimestampUtc = now,
                    IsValid = true,
                    Note = gpuProcs.Count + " active GPU processes"
                });

                readings.Add(new SensorReading
                {
                    Key = "gpu.win_engine_encode_pct",
                    Subsystem = "Graphics",
                    Source = Name,
                    Availability = SensorAvailability.Available,
                    NumericValue = Math.Round(Math.Min(100.0, totalEnc), 1),
                    Units = "%",
                    TimestampUtc = now,
                    IsValid = true
                });

                if (cap.PrimaryGpu != null && !cap.PrimaryGpu.EncPct.HasValue && totalEnc > 0)
                    cap.PrimaryGpu.EncPct = (int)Math.Round(Math.Min(100.0, totalEnc));
                if (cap.PrimaryGpu != null && !cap.PrimaryGpu.UtilPct.HasValue && gpuProcs.Count > 0)
                    cap.PrimaryGpu.UtilPct = (int)Math.Round(Math.Min(100.0, Math.Max(total3D, Math.Max(totalEnc, totalDec))));
            }
            catch (Exception ex)
            {
                readings.Add(new SensorReading
                {
                    Key = "gpu.win_engine_3d_pct",
                    Subsystem = "Graphics",
                    Source = Name,
                    Availability = SensorAvailability.Unavailable,
                    TimestampUtc = now,
                    IsValid = false,
                    Note = "GPU Engine counters unavailable: " + ex.Message
                });
            }

            // 2. Vendor-independent DPC & Interrupt time behavioral counters (links Network/Peripherals -> CPU/Audio/Frame-pacing)
            try
            {
                using (var pcDpc = new PerformanceCounter("Processor", "% DPC Time", "_Total"))
                using (var pcInt = new PerformanceCounter("Processor", "% Interrupt Time", "_Total"))
                {
                    pcDpc.NextValue();
                    pcInt.NextValue();
                    System.Threading.Thread.Sleep(150);
                    double dpc = Math.Round(pcDpc.NextValue(), 2);
                    double intr = Math.Round(pcInt.NextValue(), 2);
                    readings.Add(new SensorReading
                    {
                        Key = "sys.dpc_time_pct",
                        Subsystem = "Network & Peripherals",
                        Source = Name,
                        Availability = SensorAvailability.Available,
                        NumericValue = dpc,
                        Units = "%",
                        TimestampUtc = DateTime.UtcNow,
                        IsValid = true
                    });
                    readings.Add(new SensorReading
                    {
                        Key = "sys.interrupt_time_pct",
                        Subsystem = "Network & Peripherals",
                        Source = Name,
                        Availability = SensorAvailability.Available,
                        NumericValue = intr,
                        Units = "%",
                        TimestampUtc = DateTime.UtcNow,
                        IsValid = true
                    });
                }
            }
            catch (Exception ex)
            {
                readings.Add(new SensorReading
                {
                    Key = "sys.dpc_time_pct",
                    Subsystem = "Network & Peripherals",
                    Source = Name,
                    Availability = SensorAvailability.Unavailable,
                    TimestampUtc = DateTime.UtcNow,
                    IsValid = false,
                    Note = "DPC counter unavailable on this locale/OS: " + ex.GetType().Name
                });
            }

            // 3. DXGKrnl GPU Adapter Memory (Dedicated VRAM vs Shared System-RAM spillover)
            try
            {
                double dedMb, shMb;
                if (SampleGpuAdapterMemoryMb(out dedMb, out shMb))
                {
                    if (cap.PrimaryGpu != null)
                    {
                        cap.PrimaryGpu.GpuDedicatedUsedMB = dedMb;
                        cap.PrimaryGpu.GpuSharedUsedMB = shMb;
                    }
                    readings.Add(new SensorReading { Key = "gpu.dedicated_mem_mb", Subsystem = "Graphics", Source = Name, Availability = SensorAvailability.Available, NumericValue = dedMb, Units = "MB", TimestampUtc = DateTime.UtcNow, IsValid = true });
                    readings.Add(new SensorReading { Key = "gpu.shared_mem_mb", Subsystem = "Graphics", Source = Name, Availability = SensorAvailability.Available, NumericValue = shMb, Units = "MB", TimestampUtc = DateTime.UtcNow, IsValid = true });
                }
            }
            catch { }

            return readings;
        }

        static bool SampleGpuAdapterMemoryMb(out double dedicatedMb, out double sharedMb)
        {
            dedicatedMb = 0; sharedMb = 0;
            if (!PerformanceCounterCategory.Exists("GPU Adapter Memory")) return false;
            var cat = new PerformanceCounterCategory("GPU Adapter Memory");
            var data = cat.ReadCategory();
            if (!data.Contains("Dedicated Usage") && !data.Contains("Shared Usage")) return false;
            long maxDed = 0, maxShared = 0;
            if (data.Contains("Dedicated Usage"))
                foreach (InstanceData inst in data["Dedicated Usage"].Values)
                    if (inst.Sample.RawValue > maxDed) maxDed = inst.Sample.RawValue;
            if (data.Contains("Shared Usage"))
                foreach (InstanceData inst in data["Shared Usage"].Values)
                    if (inst.Sample.RawValue > maxShared) maxShared = inst.Sample.RawValue;
            dedicatedMb = Math.Round(maxDed / 1048576.0, 1);
            sharedMb = Math.Round(maxShared / 1048576.0, 1);
            return maxDed > 0 || maxShared > 0;
        }

        public static List<GpuProcessActivity> SampleGpuProcesses()
        {
            var byPid = new Dictionary<int, GpuProcessActivity>();
            if (!PerformanceCounterCategory.Exists("GPU Engine")) return new List<GpuProcessActivity>();

            var cat = new PerformanceCounterCategory("GPU Engine");
            var data = cat.ReadCategory();
            if (!data.Contains("Utilization Percentage")) return new List<GpuProcessActivity>();

            var col = data["Utilization Percentage"];
            // First snapshot for baseline, brief pause, second snapshot for delta
            var firstSamples = new Dictionary<string, CounterSample>(StringComparer.OrdinalIgnoreCase);
            foreach (InstanceData inst in col.Values)
                firstSamples[inst.InstanceName] = inst.Sample;

            System.Threading.Thread.Sleep(220);

            var data2 = cat.ReadCategory();
            var col2 = data2["Utilization Percentage"];
            foreach (InstanceData inst in col2.Values)
            {
                CounterSample s1;
                if (!firstSamples.TryGetValue(inst.InstanceName, out s1)) continue;
                float val = CounterSample.Calculate(s1, inst.Sample);
                if (val < 0.4f) continue;

                var m = GpuInstRegex.Match(inst.InstanceName);
                if (!m.Success) continue;
                int pid;
                if (!int.TryParse(m.Groups[1].Value, out pid)) continue;
                string eng = m.Groups[2].Value.ToLowerInvariant();

                GpuProcessActivity act;
                if (!byPid.TryGetValue(pid, out act))
                {
                    string pname = "pid_" + pid;
                    try { using (var proc = Process.GetProcessById(pid)) pname = proc.ProcessName; } catch { }
                    act = new GpuProcessActivity { Pid = pid, ProcessName = pname };
                    byPid[pid] = act;
                }
                if (eng == "3d") act.Util3DPct += val;
                else if (eng.Contains("encode")) act.UtilEncodePct += val;
                else if (eng.Contains("decode")) act.UtilDecodePct += val;
                else if (eng.Contains("copy")) act.UtilCopyPct += val;
            }

            foreach (var a in byPid.Values)
            {
                a.Util3DPct = Math.Round(Math.Min(100.0, a.Util3DPct), 1);
                a.UtilEncodePct = Math.Round(Math.Min(100.0, a.UtilEncodePct), 1);
                a.UtilDecodePct = Math.Round(Math.Min(100.0, a.UtilDecodePct), 1);
                a.UtilCopyPct = Math.Round(Math.Min(100.0, a.UtilCopyPct), 1);
            }

            return byPid.Values.OrderByDescending(p => p.TotalPct).Take(8).ToList();
        }
    }

    // NVIDIA telemetry via nvidia-smi (loaded ONLY when an NVIDIA GPU is detected)
    public class NvidiaSmiSensorProvider : ISensorProvider
    {
        public string Name { get { return "NVIDIA SMI (NVML)"; } }
        public string VendorScope { get { return "NVIDIA"; } }

        public bool IsRelevantFor(SystemCapabilities cap)
        {
            return cap.Gpus.Any(g => string.Equals(g.Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase));
        }

        public List<SensorReading> ReadSensors(SystemCapabilities cap)
        {
            var readings = new List<SensorReading>();
            DateTime now = DateTime.UtcNow;
            var nvGpu = cap.Gpus.FirstOrDefault(g => string.Equals(g.Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase));
            if (nvGpu == null) return readings;

            string line = RunNvidiaSmi();
            if (string.IsNullOrWhiteSpace(line))
            {
                readings.Add(new SensorReading
                {
                    Key = "gpu.nvml.status",
                    Subsystem = "Graphics",
                    Source = Name,
                    Availability = SensorAvailability.Unavailable,
                    TimestampUtc = now,
                    IsValid = false,
                    Note = "nvidia-smi did not return telemetry"
                });
                return readings;
            }

            string[] p = line.Split(',');
            if (p.Length < 11) return readings;

            nvGpu.TempC = ParseD(p[0]);
            nvGpu.PowerDrawW = ParseD(p[1]);
            nvGpu.PowerLimitW = ParseD(p[2]);
            nvGpu.PowerMaxW = ParseD(p[3]);
            nvGpu.ClockMHz = ParseI(p[4]);
            nvGpu.MemClockMHz = ParseI(p[5]);
            nvGpu.PState = p[6].Trim();
            nvGpu.FanPct = ParseI(p[7]);
            nvGpu.UtilPct = ParseI(p[8]);
            nvGpu.EncPct = ParseI(p[9]);
            nvGpu.ThrottleReasonHex = p[10].Trim();
            if (p.Length >= 13)
            {
                nvGpu.VramTotalMB = ParseI(p[11]);
                nvGpu.VramUsedMB = ParseI(p[12]);
            }

            // Parse NVML throttle bitmask: 0x20 = SW Thermal Slowdown, 0x40 = HW Thermal Slowdown
            try
            {
                string hex = nvGpu.ThrottleReasonHex.Replace("0x", "").Replace("0X", "");
                ulong mask = Convert.ToUInt64(hex, 16);
                nvGpu.IsThermallyThrottled = ((mask & 0x60UL) != 0);
            }
            catch { nvGpu.IsThermallyThrottled = null; }

            AddNum(readings, "gpu.temp_c", "Graphics", nvGpu.TempC, "C", now);
            AddNum(readings, "gpu.power_w", "Graphics", nvGpu.PowerDrawW, "W", now);
            AddNum(readings, "gpu.clock_mhz", "Graphics", nvGpu.ClockMHz, "MHz", now);
            AddNum(readings, "gpu.mem_clock_mhz", "Graphics", nvGpu.MemClockMHz, "MHz", now);
            AddNum(readings, "gpu.util_pct", "Graphics", nvGpu.UtilPct, "%", now);
            AddNum(readings, "gpu.enc_pct", "Graphics", nvGpu.EncPct, "%", now);
            if (nvGpu.VramTotalMB.HasValue && nvGpu.VramTotalMB.Value > 0 && nvGpu.VramUsedMB.HasValue)
                AddNum(readings, "gpu.vram_used_pct", "Graphics", Math.Round(nvGpu.VramUsedMB.Value * 100.0 / nvGpu.VramTotalMB.Value, 1), "%", now);
            readings.Add(new SensorReading
            {
                Key = "gpu.pstate",
                Subsystem = "Graphics",
                Source = Name,
                Availability = !string.IsNullOrEmpty(nvGpu.PState) ? SensorAvailability.Available : SensorAvailability.Unavailable,
                StringValue = nvGpu.PState,
                TimestampUtc = now,
                IsValid = !string.IsNullOrEmpty(nvGpu.PState)
            });
            readings.Add(new SensorReading
            {
                Key = "gpu.thermal_throttle",
                Subsystem = "Graphics",
                Source = Name,
                Availability = nvGpu.IsThermallyThrottled.HasValue ? SensorAvailability.Available : SensorAvailability.Unavailable,
                StringValue = nvGpu.IsThermallyThrottled.HasValue ? (nvGpu.IsThermallyThrottled.Value ? "Throttling" : "None (" + nvGpu.ThrottleReasonHex + ")") : "Unknown",
                TimestampUtc = now,
                IsValid = nvGpu.IsThermallyThrottled.HasValue
            });

            // Documented NVAPI DRS BaseProfile Power Management Mode & Driver Branch
            try
            {
                string branch; int drsMode;
                if (NvidiaDrsApi.TryReadGlobalState(out branch, out drsMode))
                {
                    if (!string.IsNullOrEmpty(branch)) nvGpu.DriverBranch = branch;
                    if (drsMode >= 0)
                    {
                        nvGpu.NvidiaDrsPowerMode = drsMode;
                        string modeName = drsMode == 1 ? "PreferMaxPerf" : (drsMode == 5 ? "OptimalPower" : (drsMode == 0 ? "Adaptive" : ("Mode" + drsMode)));
                        readings.Add(new SensorReading
                        {
                            Key = "gpu.nvapi_drs_power_mode", Subsystem = "Graphics", Source = "NVAPI DRS",
                            Availability = SensorAvailability.Available, NumericValue = drsMode, StringValue = modeName, TimestampUtc = now, IsValid = true
                        });
                    }
                }
            }
            catch { }

            return readings;
        }

        void AddNum(List<SensorReading> list, string key, string sub, double? val, string units, DateTime ts)
        {
            list.Add(new SensorReading
            {
                Key = key,
                Subsystem = sub,
                Source = Name,
                Availability = val.HasValue ? SensorAvailability.Available : SensorAvailability.Unavailable,
                NumericValue = val,
                Units = units,
                TimestampUtc = ts,
                IsValid = val.HasValue
            });
        }

        static string RunNvidiaSmi()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "nvidia-smi",
                    Arguments = "--query-gpu=temperature.gpu,power.draw,power.limit,power.max_limit,clocks.gr,clocks.mem,pstate,fan.speed,utilization.gpu,utilization.encoder,clocks_throttle_reasons.active,memory.total,memory.used --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    string outp = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(2500);
                    return outp.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                }
            }
            catch { return null; }
        }

        static double? ParseD(string s)
        {
            double v;
            return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? (double?)v : null;
        }
        static int? ParseI(string s)
        {
            int v;
            if (int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            double d;
            return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? (int?)Math.Round(d) : null;
        }
    }

    // AMD native ADL (atiadlxx.dll) P/Invoke provider (loaded ONLY when an AMD GPU is present).
    // Safely degrades to SensorAvailability.Unsupported when atiadlxx.dll is absent or entry points fail.
    public class AmdCapabilitySensorProvider : ISensorProvider
    {
        public string Name { get { return "AMD ADL Native Sensor Provider"; } }
        public string VendorScope { get { return "AMD"; } }

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
        delegate IntPtr AdlMainMallocCallback(int size);

        [System.Runtime.InteropServices.DllImport("atiadlxx.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        static extern int ADL2_Main_Control_Create(AdlMainMallocCallback callback, int enumConnectedAdapters, out IntPtr context);

        [System.Runtime.InteropServices.DllImport("atiadlxx.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        static extern int ADL2_Main_Control_Destroy(IntPtr context);

        [System.Runtime.InteropServices.DllImport("atiadlxx.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        static extern int ADL2_OverdriveN_Temperature_Get(IntPtr context, int adapterIndex, int tempType, out int temperature);

        static IntPtr AdlAlloc(int size) { return System.Runtime.InteropServices.Marshal.AllocHGlobal(size); }

        public bool IsRelevantFor(SystemCapabilities cap)
        {
            return cap.Gpus.Any(g => string.Equals(g.Vendor, "AMD", StringComparison.OrdinalIgnoreCase));
        }

        public List<SensorReading> ReadSensors(SystemCapabilities cap)
        {
            DateTime now = DateTime.UtcNow;
            var readings = new List<SensorReading>();
            var amdGpu = cap.Gpus.FirstOrDefault(g => string.Equals(g.Vendor, "AMD", StringComparison.OrdinalIgnoreCase));
            string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            bool hasAdl = File.Exists(Path.Combine(sys32, "atiadlxx.dll"));
            bool hasAdlx = File.Exists(Path.Combine(sys32, "amdadlx64.dll"));

            double? tempC = null;
            string note = hasAdl
                ? "atiadlxx.dll found; OverdriveN temperature query returned unavailable on this adapter."
                : (hasAdlx ? "AMD ADLX (amdadlx64.dll) installed; ADL legacy fallback absent, sensors remain Unknown."
                           : "AMD ADL/ADLX runtime not active; thermal/power telemetry remains Unknown.");

            if (hasAdl)
            {
                IntPtr ctx = IntPtr.Zero;
                try
                {
                    if (ADL2_Main_Control_Create(AdlAlloc, 1, out ctx) == 0 && ctx != IntPtr.Zero)
                    {
                        int rawMilliC;
                        if (ADL2_OverdriveN_Temperature_Get(ctx, 0, 1, out rawMilliC) == 0 && rawMilliC > 0 && rawMilliC < 150000)
                        {
                            tempC = Math.Round(rawMilliC / 1000.0, 1);
                            if (amdGpu != null) amdGpu.TempC = tempC;
                            note = "Read natively via AMD ADL2_OverdriveN_Temperature_Get";
                        }
                    }
                }
                catch (Exception ex) { note = "AMD ADL call unavailable: " + ex.GetType().Name; }
                finally { if (ctx != IntPtr.Zero) { try { ADL2_Main_Control_Destroy(ctx); } catch { } } }
            }

            readings.Add(new SensorReading
            {
                Key = "gpu.temp_c",
                Subsystem = "Graphics",
                Source = Name,
                Availability = tempC.HasValue ? SensorAvailability.Available : SensorAvailability.Unsupported,
                NumericValue = tempC,
                Units = "C",
                TimestampUtc = now,
                IsValid = tempC.HasValue,
                Note = note
            });
            readings.Add(new SensorReading
            {
                Key = "gpu.power_w",
                Subsystem = "Graphics",
                Source = Name,
                Availability = SensorAvailability.Unsupported,
                Units = "W",
                TimestampUtc = now,
                IsValid = false,
                Note = hasAdlx
                    ? "ADLX runtime present; native ADL/ADLX power & throttle sensors remain unvalidated on physical AMD hardware."
                    : "AMD native power draw requires ADLX/Overdrive8 binding (unvalidated on physical AMD hardware)."
            });
            return readings;
        }
    }

    // Intel honest capability provider (loaded ONLY when an Intel GPU is present; never assumes NVIDIA fields)
    public class IntelCapabilitySensorProvider : ISensorProvider
    {
        public string Name { get { return "Intel IGCL Capability Probe"; } }
        public string VendorScope { get { return "Intel"; } }

        public bool IsRelevantFor(SystemCapabilities cap)
        {
            return cap.Gpus.Any(g => string.Equals(g.Vendor, "Intel", StringComparison.OrdinalIgnoreCase));
        }

        public List<SensorReading> ReadSensors(SystemCapabilities cap)
        {
            DateTime now = DateTime.UtcNow;
            string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            bool hasIgcl = File.Exists(Path.Combine(sys32, "ControlLib.dll"));
            string note = hasIgcl
                ? "Intel IGCL runtime present; native binding not yet enabled — thermal/power sensors remain Unknown."
                : "Intel IGCL runtime not present; thermal/power telemetry remains Unknown.";

            return new List<SensorReading>
            {
                new SensorReading { Key = "gpu.temp_c", Subsystem = "Graphics", Source = Name, Availability = SensorAvailability.Unsupported, Units = "C", TimestampUtc = now, IsValid = false, Note = note },
                new SensorReading { Key = "gpu.power_w", Subsystem = "Graphics", Source = Name, Availability = SensorAvailability.Unsupported, Units = "W", TimestampUtc = now, IsValid = false, Note = note }
            };
        }
    }

    // Documented NVIDIA NVAPI Driver Settings (DRS) interface for reading/reversibly setting BaseProfile Power Mode (0x1057EB71).
    public static class NvidiaDrsApi
    {
        const uint PREFERRED_PSTATE_ID = 0x1057EB71;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct NVDRS_SETTING
        {
            public uint version;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string settingName;
            public uint settingId;
            public uint settingType;
            public uint settingLocation;
            public uint isCurrentPredefined;
            public uint isPredefinedValid;
            public uint predefinedValue;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4096)] public byte[] predefinedPad;
            public uint currentValue;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4096)] public byte[] currentPad;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr LoadLibraryA(string lpFileName);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr hModule, string procName);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr NvQueryInterface(uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvVoid();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvGetVer(out uint ver, StringBuilder branch);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvCreateSess(out IntPtr sess);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvSessOp(IntPtr sess);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvGetProf(IntPtr sess, out IntPtr prof);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvGetSet(IntPtr sess, IntPtr prof, uint id, ref NVDRS_SETTING st);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvSetSet(IntPtr sess, IntPtr prof, ref NVDRS_SETTING st);

        static NVDRS_SETTING NewSetting(uint id, uint val)
        {
            var st = new NVDRS_SETTING { settingId = id, settingType = 0, predefinedPad = new byte[4096], currentPad = new byte[4096], currentValue = val };
            st.version = (uint)Marshal.SizeOf(typeof(NVDRS_SETTING)) | (1u << 16);
            return st;
        }

        static bool Init(out NvQueryInterface qi)
        {
            qi = null;
            try
            {
                IntPtr h = LoadLibraryA("nvapi64.dll");
                if (h == IntPtr.Zero) return false;
                IntPtr p = GetProcAddress(h, "nvapi_QueryInterface");
                if (p == IntPtr.Zero) return false;
                qi = (NvQueryInterface)Marshal.GetDelegateForFunctionPointer(p, typeof(NvQueryInterface));
                IntPtr initPtr = qi(0x0150E828);
                if (initPtr == IntPtr.Zero) return false;
                return ((NvVoid)Marshal.GetDelegateForFunctionPointer(initPtr, typeof(NvVoid)))() == 0;
            }
            catch { return false; }
        }

        public static bool TryReadGlobalState(out string driverBranch, out int powerMode)
        {
            driverBranch = ""; powerMode = -1;
            NvQueryInterface qi;
            if (!Init(out qi)) return false;
            try
            {
                var gv = (NvGetVer)Marshal.GetDelegateForFunctionPointer(qi(0x2926AAAD), typeof(NvGetVer));
                uint dv; var sb = new StringBuilder(64);
                if (gv(out dv, sb) == 0) driverBranch = sb.ToString().Trim();

                IntPtr sess = IntPtr.Zero;
                if (((NvCreateSess)Marshal.GetDelegateForFunctionPointer(qi(0x0694D52E), typeof(NvCreateSess)))(out sess) != 0 || sess == IntPtr.Zero)
                    return !string.IsNullOrEmpty(driverBranch);
                try
                {
                    if (((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0x375DBD6B), typeof(NvSessOp)))(sess) == 0)
                    {
                        IntPtr prof;
                        if (((NvGetProf)Marshal.GetDelegateForFunctionPointer(qi(0xDA8466A0), typeof(NvGetProf)))(sess, out prof) == 0 && prof != IntPtr.Zero)
                        {
                            var st = NewSetting(PREFERRED_PSTATE_ID, 0);
                            if (((NvGetSet)Marshal.GetDelegateForFunctionPointer(qi(0x73BF8338), typeof(NvGetSet)))(sess, prof, PREFERRED_PSTATE_ID, ref st) == 0)
                                powerMode = unchecked((int)st.currentValue);
                        }
                    }
                }
                finally { ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xDAD9CFF8), typeof(NvSessOp)))(sess); }
                return true;
            }
            catch { return false; }
        }

        public static bool TrySetGlobalPowerMode(int mode, bool dryRun, out string error)
        {
            error = "";
            if (mode != 0 && mode != 1 && mode != 5) { error = "Rejected unsupported NVIDIA DRS power mode: " + mode; return false; }
            if (dryRun) return true;
            NvQueryInterface qi;
            if (!Init(out qi)) { error = "NVAPI (nvapi64.dll) unavailable."; return false; }
            try
            {
                IntPtr sess = IntPtr.Zero;
                if (((NvCreateSess)Marshal.GetDelegateForFunctionPointer(qi(0x0694D52E), typeof(NvCreateSess)))(out sess) != 0 || sess == IntPtr.Zero)
                { error = "Could not create NVAPI DRS session."; return false; }
                try
                {
                    if (((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0x375DBD6B), typeof(NvSessOp)))(sess) != 0)
                    { error = "Could not load NVAPI DRS settings."; return false; }
                    IntPtr prof;
                    if (((NvGetProf)Marshal.GetDelegateForFunctionPointer(qi(0xDA8466A0), typeof(NvGetProf)))(sess, out prof) != 0 || prof == IntPtr.Zero)
                    { error = "Could not open NVAPI BaseProfile."; return false; }
                    var st = NewSetting(PREFERRED_PSTATE_ID, unchecked((uint)mode));
                    int rcSet = ((NvSetSet)Marshal.GetDelegateForFunctionPointer(qi(0x577DD202), typeof(NvSetSet)))(sess, prof, ref st);
                    if (rcSet != 0) { error = "NvAPI_DRS_SetSetting failed (code " + rcSet + ")."; return false; }
                    int rcSave = ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xFCBC7E14), typeof(NvSessOp)))(sess);
                    if (rcSave != 0) { error = "NvAPI_DRS_SaveSettings failed (code " + rcSave + ")."; return false; }
                    return true;
                }
                finally { ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xDAD9CFF8), typeof(NvSessOp)))(sess); }
            }
            catch (Exception ex) { error = "NVAPI DRS modification failed: " + ex.Message; return false; }
        }
    }
}
