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
            var list = (providers ?? CreateDefaultProviders()).Where(p => p.IsRelevantFor(cap)).ToList();
            cap.Sensors.Clear();
            if (list.Count == 0) return;
            var results = new List<SensorReading>[list.Count];
            System.Threading.Tasks.Parallel.For(0, list.Count, idx =>
            {
                var p = list[idx];
                try
                {
                    results[idx] = p.ReadSensors(cap);
                }
                catch (Exception ex)
                {
                    results[idx] = new List<SensorReading>
                    {
                        new SensorReading
                        {
                            Key = "provider." + p.VendorScope.ToLowerInvariant() + ".error",
                            Subsystem = p.VendorScope,
                            Source = p.Name,
                            Availability = SensorAvailability.Error,
                            IsValid = false,
                            Note = ex.Message
                        }
                    };
                }
            });
            for (int i = 0; i < results.Length; i++)
                if (results[i] != null) cap.Sensors.AddRange(results[i]);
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

            // Sample PDH GPU Engine + DPC/Interrupt counters together with one shared 160ms delta window (cuts ~210ms sequential wait)
            PerformanceCounterCategory gpuCat = null;
            Dictionary<string, CounterSample> gpuT0 = null;
            PerformanceCounter pcDpc = null, pcInt = null;
            bool gpuOk = false, dpcOk = false;
            try
            {
                if (PerformanceCounterCategory.Exists("GPU Engine"))
                {
                    gpuCat = new PerformanceCounterCategory("GPU Engine");
                    var data = gpuCat.ReadCategory();
                    if (data.Contains("Utilization Percentage"))
                    {
                        gpuT0 = new Dictionary<string, CounterSample>(StringComparer.OrdinalIgnoreCase);
                        foreach (InstanceData inst in data["Utilization Percentage"].Values)
                            gpuT0[inst.InstanceName] = inst.Sample;
                        gpuOk = true;
                    }
                }
            }
            catch { }

            try
            {
                pcDpc = new PerformanceCounter("Processor", "% DPC Time", "_Total");
                pcInt = new PerformanceCounter("Processor", "% Interrupt Time", "_Total");
                pcDpc.NextValue();
                pcInt.NextValue();
                dpcOk = true;
            }
            catch (Exception ex)
            {
                readings.Add(new SensorReading
                {
                    Key = "sys.dpc_time_pct", Subsystem = "Network & Peripherals", Source = Name,
                    Availability = SensorAvailability.Unavailable, TimestampUtc = DateTime.UtcNow, IsValid = false,
                    Note = "DPC counter unavailable on this locale/OS: " + ex.GetType().Name
                });
            }

            if (gpuOk || dpcOk) System.Threading.Thread.Sleep(160);

            if (gpuOk && gpuCat != null && gpuT0 != null)
            {
                try
                {
                    var gpuProcs = CollectGpuProcessesFromDelta(gpuCat, gpuT0);
                    if (cap.PrimaryGpu != null) cap.PrimaryGpu.ActiveGpuProcesses = gpuProcs;
                    double total3D = gpuProcs.Sum(p => p.Util3DPct);
                    double totalEnc = gpuProcs.Sum(p => p.UtilEncodePct);
                    double totalDec = gpuProcs.Sum(p => p.UtilDecodePct);
                    readings.Add(new SensorReading { Key = "gpu.win_engine_3d_pct", Subsystem = "Graphics", Source = Name, Availability = SensorAvailability.Available, NumericValue = Math.Round(Math.Min(100.0, total3D), 1), Units = "%", TimestampUtc = now, IsValid = true, Note = gpuProcs.Count + " active GPU processes" });
                    readings.Add(new SensorReading { Key = "gpu.win_engine_encode_pct", Subsystem = "Graphics", Source = Name, Availability = SensorAvailability.Available, NumericValue = Math.Round(Math.Min(100.0, totalEnc), 1), Units = "%", TimestampUtc = now, IsValid = true });
                    if (cap.PrimaryGpu != null && !cap.PrimaryGpu.EncPct.HasValue && totalEnc > 0) cap.PrimaryGpu.EncPct = (int)Math.Round(Math.Min(100.0, totalEnc));
                    if (cap.PrimaryGpu != null && !cap.PrimaryGpu.UtilPct.HasValue && gpuProcs.Count > 0) cap.PrimaryGpu.UtilPct = (int)Math.Round(Math.Min(100.0, Math.Max(total3D, Math.Max(totalEnc, totalDec))));
                }
                catch (Exception ex)
                {
                    readings.Add(new SensorReading { Key = "gpu.win_engine_3d_pct", Subsystem = "Graphics", Source = Name, Availability = SensorAvailability.Unavailable, TimestampUtc = now, IsValid = false, Note = "GPU Engine counters unavailable: " + ex.Message });
                }
            }
            else
            {
                readings.Add(new SensorReading { Key = "gpu.win_engine_3d_pct", Subsystem = "Graphics", Source = Name, Availability = SensorAvailability.Unavailable, TimestampUtc = now, IsValid = false, Note = "GPU Engine counters unavailable" });
            }

            if (dpcOk && pcDpc != null && pcInt != null)
            {
                try
                {
                    double dpc = Math.Round(pcDpc.NextValue(), 2);
                    double intr = Math.Round(pcInt.NextValue(), 2);
                    readings.Add(new SensorReading { Key = "sys.dpc_time_pct", Subsystem = "Network & Peripherals", Source = Name, Availability = SensorAvailability.Available, NumericValue = dpc, Units = "%", TimestampUtc = DateTime.UtcNow, IsValid = true });
                    readings.Add(new SensorReading { Key = "sys.interrupt_time_pct", Subsystem = "Network & Peripherals", Source = Name, Availability = SensorAvailability.Available, NumericValue = intr, Units = "%", TimestampUtc = DateTime.UtcNow, IsValid = true });
                }
                catch { }
                finally { try { pcDpc.Dispose(); pcInt.Dispose(); } catch { } }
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

        static List<GpuProcessActivity> CollectGpuProcessesFromDelta(PerformanceCounterCategory cat, Dictionary<string, CounterSample> firstSamples)
        {
            var byPid = new Dictionary<int, GpuProcessActivity>();
            Dictionary<int, string> pidNames = null;
            var data2 = cat.ReadCategory();
            if (!data2.Contains("Utilization Percentage")) return new List<GpuProcessActivity>();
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
                    if (pidNames == null)
                    {
                        pidNames = new Dictionary<int, string>();
                        foreach (var pr in Process.GetProcesses())
                        {
                            try { pidNames[pr.Id] = pr.ProcessName; } catch { }
                            finally { try { pr.Dispose(); } catch { } }
                        }
                    }
                    string pname;
                    if (!pidNames.TryGetValue(pid, out pname)) pname = "pid_" + pid;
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

            bool gotTelemetry = NvmlNative.TryReadGpu(nvGpu);
            if (!gotTelemetry)
            {
                string line = RunNvidiaSmi();
                if (string.IsNullOrWhiteSpace(line))
                {
                    readings.Add(new SensorReading
                    {
                        Key = "gpu.nvml.status", Subsystem = "Graphics", Source = Name,
                        Availability = SensorAvailability.Unavailable, TimestampUtc = now, IsValid = false,
                        Note = "nvml.dll and nvidia-smi did not return telemetry"
                    });
                    return readings;
                }

                string[] p = line.Split(',');
                if (p.Length < 11) return readings;

                nvGpu.TempC = NvidiaParseUtil.ParseD(p[0]);
                nvGpu.PowerDrawW = NvidiaParseUtil.ParseD(p[1]);
                nvGpu.PowerLimitW = NvidiaParseUtil.ParseD(p[2]);
                nvGpu.PowerMaxW = NvidiaParseUtil.ParseD(p[3]);
                nvGpu.ClockMHz = NvidiaParseUtil.ParseI(p[4]);
                nvGpu.MemClockMHz = NvidiaParseUtil.ParseI(p[5]);
                nvGpu.PState = p[6].Trim();
                nvGpu.FanPct = NvidiaParseUtil.ParseI(p[7]);
                nvGpu.UtilPct = NvidiaParseUtil.ParseI(p[8]);
                nvGpu.EncPct = NvidiaParseUtil.ParseI(p[9]);
                nvGpu.ThrottleReasonHex = p[10].Trim();
                if (p.Length >= 13)
                {
                    nvGpu.VramTotalMB = NvidiaParseUtil.ParseI(p[11]);
                    nvGpu.VramUsedMB = NvidiaParseUtil.ParseI(p[12]);
                }
                if (p.Length >= 16)
                {
                    if (!string.IsNullOrWhiteSpace(p[13])) nvGpu.DriverVersion = p[13].Trim();
                    int? pg = NvidiaParseUtil.ParseI(p[14]); if (pg.HasValue) nvGpu.PcieGenCurrent = pg.Value;
                    int? pw = NvidiaParseUtil.ParseI(p[15]); if (pw.HasValue) nvGpu.PcieWidthCurrent = pw.Value;
                }

                try
                {
                    string hex = nvGpu.ThrottleReasonHex.Replace("0x", "").Replace("0X", "");
                    ulong mask = Convert.ToUInt64(hex, 16);
                    nvGpu.IsThermallyThrottled = ((mask & 0x60UL) != 0);
                }
                catch { nvGpu.IsThermallyThrottled = null; }
            }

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
                    Arguments = "--query-gpu=temperature.gpu,power.draw,power.limit,power.max_limit,clocks.gr,clocks.mem,pstate,fan.speed,utilization.gpu,utilization.encoder,clocks_throttle_reasons.active,memory.total,memory.used,driver_version,pcie.link.gen.current,pcie.link.width.current --format=csv,noheader,nounits",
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
    }

    // Fast in-process native NVML binding (avoids spawning nvidia-smi.exe on every scan; cached handle across calls).
    internal static class NvmlNative
    {
        [StructLayout(LayoutKind.Sequential)] struct NvmlUtil { public uint gpu; public uint memory; }
        [StructLayout(LayoutKind.Sequential)] struct NvmlMem { public ulong total; public ulong free; public ulong used; }
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlInit_v2();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint idx, out IntPtr dev);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlSystemGetDriverVersion(StringBuilder sb, uint len);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetTemperature(IntPtr d, int sensor, out uint temp);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetPowerUsage(IntPtr d, out uint mw);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr d, out uint mw);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr d, out uint minMw, out uint maxMw);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetClockInfo(IntPtr d, int type, out uint mhz);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetUtilizationRates(IntPtr d, out NvmlUtil u);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetEncoderUtilization(IntPtr d, out uint util, out uint period);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetFanSpeed(IntPtr d, out uint speed);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetMemoryInfo(IntPtr d, out NvmlMem m);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetPerformanceState(IntPtr d, out int pstate);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr d, out ulong reasons);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr d, out uint gen);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr d, out uint width);

        static readonly object LockObj = new object();
        static bool _initAttempted = false;
        static IntPtr _dev0 = IntPtr.Zero;
        static string _driverVer = "";

        public static bool TryReadGpu(GpuInfo nvGpu)
        {
            try
            {
                IntPtr dev;
                lock (LockObj)
                {
                    if (!_initAttempted)
                    {
                        _initAttempted = true;
                        if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _dev0) == 0)
                        {
                            var sb = new StringBuilder(64);
                            if (nvmlSystemGetDriverVersion(sb, 64) == 0) _driverVer = sb.ToString().Trim();
                        }
                    }
                    dev = _dev0;
                }
                if (dev == IntPtr.Zero) return false;

                if (!string.IsNullOrEmpty(_driverVer)) nvGpu.DriverVersion = _driverVer;
                uint temp; if (nvmlDeviceGetTemperature(dev, 0, out temp) == 0) nvGpu.TempC = temp;
                uint mw; if (nvmlDeviceGetPowerUsage(dev, out mw) == 0) nvGpu.PowerDrawW = Math.Round(mw / 1000.0, 2);
                uint pl; if (nvmlDeviceGetEnforcedPowerLimit(dev, out pl) == 0) nvGpu.PowerLimitW = Math.Round(pl / 1000.0, 1);
                uint minMw, maxMw; if (nvmlDeviceGetPowerManagementLimitConstraints(dev, out minMw, out maxMw) == 0) nvGpu.PowerMaxW = Math.Round(maxMw / 1000.0, 1);
                uint gr; if (nvmlDeviceGetClockInfo(dev, 0, out gr) == 0) nvGpu.ClockMHz = (int)gr;
                uint mc; if (nvmlDeviceGetClockInfo(dev, 2, out mc) == 0) nvGpu.MemClockMHz = (int)mc;
                NvmlUtil ut; if (nvmlDeviceGetUtilizationRates(dev, out ut) == 0) nvGpu.UtilPct = (int)ut.gpu;
                uint eu, ep; if (nvmlDeviceGetEncoderUtilization(dev, out eu, out ep) == 0) nvGpu.EncPct = (int)eu;
                uint fan; if (nvmlDeviceGetFanSpeed(dev, out fan) == 0) nvGpu.FanPct = (int)fan;
                NvmlMem mem; if (nvmlDeviceGetMemoryInfo(dev, out mem) == 0) { nvGpu.VramTotalMB = (int)Math.Round(mem.total / 1048576.0); nvGpu.VramUsedMB = (int)Math.Round(mem.used / 1048576.0); }
                int ps; if (nvmlDeviceGetPerformanceState(dev, out ps) == 0 && ps >= 0 && ps <= 15) nvGpu.PState = "P" + ps;
                uint pg; if (nvmlDeviceGetCurrPcieLinkGeneration(dev, out pg) == 0) nvGpu.PcieGenCurrent = (int)pg;
                uint pw; if (nvmlDeviceGetCurrPcieLinkWidth(dev, out pw) == 0) nvGpu.PcieWidthCurrent = (int)pw;
                ulong thr;
                if (nvmlDeviceGetCurrentClocksThrottleReasons(dev, out thr) == 0)
                {
                    nvGpu.ThrottleReasonHex = "0x" + thr.ToString("x16");
                    nvGpu.IsThermallyThrottled = ((thr & 0x60UL) != 0);
                }
                return nvGpu.TempC.HasValue || nvGpu.PowerDrawW.HasValue;
            }
            catch { return false; }
        }
    }

    internal static class NvidiaParseUtil
    {
        public static double? ParseD(string s)
        {
            double v;
            return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? (double?)v : null;
        }
        public static int? ParseI(string s)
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
