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

            if (gpuOk || dpcOk) System.Threading.Thread.Sleep(220);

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
            var nvGpus = cap.Gpus.Where(g => string.Equals(g.Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase)).ToList();
            if (nvGpus.Count == 0) return readings;

            var nvSamples = NvmlNative.EnumerateAndReadAll();
            int boundCount = BindNvmlSamplesToAdapters(cap.Gpus, nvSamples);
            var nvGpu = cap.PrimaryGpu != null && string.Equals(cap.PrimaryGpu.Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase)
                ? cap.PrimaryGpu
                : nvGpus[0];

            if (boundCount == 0)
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

            // Documented NVAPI DRS BaseProfile Power Mode, Shader Cache Size, Low Latency Mode & Driver Branch
            try
            {
                string branch; int drsMode; uint? shaderCache; int? lowLatency;
                if (NvidiaDrsApi.TryReadGlobalState(out branch, out drsMode, out shaderCache, out lowLatency))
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
                    if (shaderCache.HasValue)
                    {
                        nvGpu.NvidiaShaderCacheMB = shaderCache.Value;
                        string scName = shaderCache.Value == 0xFFFFFFFFu ? "Unlimited" : (shaderCache.Value == 0 ? "Driver Default" : (shaderCache.Value >= 1024 ? ((shaderCache.Value / 1024) + " GB") : (shaderCache.Value + " MB")));
                        readings.Add(new SensorReading
                        {
                            Key = "gpu.nvapi_drs_shader_cache_mb", Subsystem = "Graphics", Source = "NVAPI DRS",
                            Availability = SensorAvailability.Available, NumericValue = shaderCache.Value == 0xFFFFFFFFu ? -1 : (double)shaderCache.Value, StringValue = scName, TimestampUtc = now, IsValid = true
                        });
                    }
                    if (lowLatency.HasValue)
                    {
                        nvGpu.NvidiaLowLatencyMode = lowLatency.Value;
                        string llName = lowLatency.Value == 2 ? "Ultra" : (lowLatency.Value == 1 ? "On" : "Off");
                        readings.Add(new SensorReading
                        {
                            Key = "gpu.nvapi_drs_low_latency", Subsystem = "Graphics", Source = "NVAPI DRS",
                            Availability = SensorAvailability.Available, NumericValue = lowLatency.Value, StringValue = llName, TimestampUtc = now, IsValid = true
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
        public static int BindNvmlSamplesToAdapters(List<GpuInfo> gpus, List<NvmlAdapterSample> samples)
        {
            if (gpus == null || samples == null || gpus.Count == 0 || samples.Count == 0) return 0;
            var nvGpus = gpus.Where(g => g != null && string.Equals(g.Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase)).ToList();
            if (nvGpus.Count == 0) return 0;

            var assignedGpus = new HashSet<GpuInfo>();
            var assignedSamples = new HashSet<NvmlAdapterSample>();
            int bound = 0;

            // 1. Exact stable DeviceUuid match
            foreach (var g in nvGpus)
            {
                if (string.IsNullOrWhiteSpace(g.DeviceUuid)) continue;
                var m = samples.FirstOrDefault(s => !assignedSamples.Contains(s) && string.Equals(s.Uuid, g.DeviceUuid, StringComparison.OrdinalIgnoreCase));
                if (m != null) { ApplyNvmlSample(g, m); assignedGpus.Add(g); assignedSamples.Add(m); bound++; }
            }

            // 2. Exact PCI BusId match
            foreach (var g in nvGpus)
            {
                if (assignedGpus.Contains(g) || string.IsNullOrWhiteSpace(g.PciBusId)) continue;
                var m = samples.FirstOrDefault(s => !assignedSamples.Contains(s) && string.Equals(s.PciBusId, g.PciBusId, StringComparison.OrdinalIgnoreCase));
                if (m != null) { ApplyNvmlSample(g, m); assignedGpus.Add(g); assignedSamples.Add(m); bound++; }
            }

            // 3. Unambiguous normalized NVIDIA adapter Name match ONLY (rejects identical multi-GPU models lacking UUID/BusId!)
            foreach (var g in nvGpus)
            {
                if (assignedGpus.Contains(g) || string.IsNullOrWhiteSpace(g.Name)) continue;
                string gNorm = NormalizeGpuName(g.Name);
                int matchingGpuCount = nvGpus.Count(x => !assignedGpus.Contains(x) && NormalizeGpuName(x.Name) == gNorm);
                var matchingSamples = samples.Where(s => !assignedSamples.Contains(s) && !string.IsNullOrWhiteSpace(s.Name) &&
                    (NormalizeGpuName(s.Name) == gNorm || gNorm.Contains(NormalizeGpuName(s.Name)) || NormalizeGpuName(s.Name).Contains(gNorm))).ToList();
                if (matchingGpuCount == 1 && matchingSamples.Count == 1)
                {
                    var m = matchingSamples[0];
                    ApplyNvmlSample(g, m); assignedGpus.Add(g); assignedSamples.Add(m); bound++;
                }
            }

            // 4. Single-NVIDIA-adapter unambiguous fallback ONLY (never guesses index order on multi-NVIDIA systems!)
            if (nvGpus.Count == 1 && samples.Count == 1 && !assignedGpus.Contains(nvGpus[0]) && !assignedSamples.Contains(samples[0]))
            {
                ApplyNvmlSample(nvGpus[0], samples[0]);
                bound++;
            }
            return bound;
        }

        static string NormalizeGpuName(string name)
        {
            return (name ?? "").Replace("NVIDIA", "").Replace("GeForce", "").Replace("(R)", "").Replace("(TM)", "").Trim().ToLowerInvariant();
        }

        static void ApplyNvmlSample(GpuInfo g, NvmlAdapterSample s)
        {
            if (!string.IsNullOrEmpty(s.Uuid)) g.DeviceUuid = s.Uuid;
            if (!string.IsNullOrEmpty(s.PciBusId)) g.PciBusId = s.PciBusId;
            if (!string.IsNullOrEmpty(s.DriverVersion)) g.DriverVersion = s.DriverVersion;
            if (s.TempC.HasValue) g.TempC = s.TempC;
            if (s.PowerDrawW.HasValue) g.PowerDrawW = s.PowerDrawW;
            if (s.PowerLimitW.HasValue) g.PowerLimitW = s.PowerLimitW;
            if (s.PowerMaxW.HasValue) g.PowerMaxW = s.PowerMaxW;
            if (s.ClockMHz.HasValue) g.ClockMHz = s.ClockMHz;
            if (s.MemClockMHz.HasValue) g.MemClockMHz = s.MemClockMHz;
            if (s.UtilPct.HasValue) g.UtilPct = s.UtilPct;
            if (s.EncPct.HasValue) g.EncPct = s.EncPct;
            if (s.FanPct.HasValue) g.FanPct = s.FanPct;
            if (s.VramTotalMB.HasValue) g.VramTotalMB = s.VramTotalMB;
            if (s.VramUsedMB.HasValue) g.VramUsedMB = s.VramUsedMB;
            if (!string.IsNullOrEmpty(s.PState)) g.PState = s.PState;
            if (s.PcieGen.HasValue) g.PcieGenCurrent = s.PcieGen.Value;
            if (s.PcieWidth.HasValue) g.PcieWidthCurrent = s.PcieWidth.Value;
            if (!string.IsNullOrEmpty(s.ThrottleHex)) g.ThrottleReasonHex = s.ThrottleHex;
            if (s.IsThermallyThrottled.HasValue) g.IsThermallyThrottled = s.IsThermallyThrottled;
        }
    }

    public class NvmlAdapterSample
    {
        public int Index;
        public string Uuid = "";
        public string Name = "";
        public string PciBusId = "";
        public string DriverVersion = "";
        public double? TempC;
        public double? PowerDrawW;
        public double? PowerLimitW;
        public double? PowerMaxW;
        public int? ClockMHz;
        public int? MemClockMHz;
        public int? UtilPct;
        public int? EncPct;
        public int? FanPct;
        public int? VramTotalMB;
        public int? VramUsedMB;
        public string PState = "";
        public int? PcieGen;
        public int? PcieWidth;
        public string ThrottleHex = "";
        public bool? IsThermallyThrottled;
    }

    // Multi-GPU native NVML binding with handle invalidation on driver reset / GPU lost errors.
    public static class NvmlNative
    {
        [StructLayout(LayoutKind.Sequential)] struct NvmlUtil { public uint gpu; public uint memory; }
        [StructLayout(LayoutKind.Sequential)] struct NvmlMem { public ulong total; public ulong free; public ulong used; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        struct NvmlPciInfo
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] public string busIdLegacy;
            public uint domain;
            public uint bus;
            public uint device;
            public uint pciDeviceId;
            public uint pciSubSystemId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string busId;
        }

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlInit_v2();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlShutdown();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetCount_v2(out uint count);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint idx, out IntPtr dev);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] static extern int nvmlDeviceGetUUID(IntPtr d, StringBuilder sb, uint len);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] static extern int nvmlDeviceGetName(IntPtr d, StringBuilder sb, uint len);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetPciInfo_v3(IntPtr d, out NvmlPciInfo pci);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] static extern int nvmlSystemGetDriverVersion(StringBuilder sb, uint len);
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
        static bool _initialized = false;
        static string _driverVer = "";
        static List<Tuple<IntPtr, string, string, string>> _handles = new List<Tuple<IntPtr, string, string, string>>();

        public static bool IsResetErrorCode(int rc)
        {
            // NVML_ERROR_UNINITIALIZED=1, INVALID_ARGUMENT=2, GPU_IS_LOST=15, RESET_REQUIRED=16
            return rc == 1 || rc == 2 || rc == 15 || rc == 16;
        }

        public static void InvalidateCache()
        {
            lock (LockObj)
            {
                if (_initialized) { try { nvmlShutdown(); } catch { } }
                _initialized = false;
                _driverVer = "";
                _handles.Clear();
            }
        }

        static bool EnsureHandles()
        {
            lock (LockObj)
            {
                if (_initialized && _handles.Count > 0) return true;
                try
                {
                    if (nvmlInit_v2() != 0) return false;
                    _initialized = true;
                    var sbDrv = new StringBuilder(64);
                    if (nvmlSystemGetDriverVersion(sbDrv, 64) == 0) _driverVer = sbDrv.ToString().Trim();
                    uint count;
                    if (nvmlDeviceGetCount_v2(out count) != 0 || count == 0) return false;
                    _handles.Clear();
                    for (uint i = 0; i < count; i++)
                    {
                        IntPtr dev;
                        if (nvmlDeviceGetHandleByIndex_v2(i, out dev) != 0 || dev == IntPtr.Zero) continue;
                        var sbUuid = new StringBuilder(96);
                        var sbName = new StringBuilder(96);
                        string uuid = nvmlDeviceGetUUID(dev, sbUuid, 96) == 0 ? sbUuid.ToString().Trim() : ("NVML-" + i);
                        string name = nvmlDeviceGetName(dev, sbName, 96) == 0 ? sbName.ToString().Trim() : "";
                        string busId = "";
                        try
                        {
                            NvmlPciInfo pci;
                            if (nvmlDeviceGetPciInfo_v3(dev, out pci) == 0)
                                busId = !string.IsNullOrEmpty(pci.busId) ? pci.busId.Trim() : (pci.busIdLegacy ?? "").Trim();
                        }
                        catch { }
                        _handles.Add(Tuple.Create(dev, uuid, name, busId));
                    }
                    return _handles.Count > 0;
                }
                catch { return false; }
            }
        }

        public static List<NvmlAdapterSample> EnumerateAndReadAll()
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!EnsureHandles()) return new List<NvmlAdapterSample>();
                List<Tuple<IntPtr, string, string, string>> snapshot;
                string drv;
                lock (LockObj)
                {
                    snapshot = new List<Tuple<IntPtr, string, string, string>>(_handles);
                    drv = _driverVer;
                }

                var list = new List<NvmlAdapterSample>();
                bool needsReset = false;
                for (int i = 0; i < snapshot.Count; i++)
                {
                    var h = snapshot[i];
                    IntPtr dev = h.Item1;
                    var s = new NvmlAdapterSample { Index = i, Uuid = h.Item2, Name = h.Item3, PciBusId = h.Item4, DriverVersion = drv };
                    try
                    {
                        uint temp; int rcT = nvmlDeviceGetTemperature(dev, 0, out temp);
                        if (rcT == 0) s.TempC = temp; else if (IsResetErrorCode(rcT)) { needsReset = true; break; }
                        uint mw; int rcP = nvmlDeviceGetPowerUsage(dev, out mw);
                        if (rcP == 0) s.PowerDrawW = Math.Round(mw / 1000.0, 2); else if (IsResetErrorCode(rcP)) { needsReset = true; break; }
                        uint pl; if (nvmlDeviceGetEnforcedPowerLimit(dev, out pl) == 0) s.PowerLimitW = Math.Round(pl / 1000.0, 1);
                        uint minMw, maxMw; if (nvmlDeviceGetPowerManagementLimitConstraints(dev, out minMw, out maxMw) == 0) s.PowerMaxW = Math.Round(maxMw / 1000.0, 1);
                        uint gr; if (nvmlDeviceGetClockInfo(dev, 0, out gr) == 0) s.ClockMHz = (int)gr;
                        uint mc; if (nvmlDeviceGetClockInfo(dev, 2, out mc) == 0) s.MemClockMHz = (int)mc;
                        NvmlUtil ut; if (nvmlDeviceGetUtilizationRates(dev, out ut) == 0) s.UtilPct = (int)ut.gpu;
                        uint eu, ep; if (nvmlDeviceGetEncoderUtilization(dev, out eu, out ep) == 0) s.EncPct = (int)eu;
                        uint fan; if (nvmlDeviceGetFanSpeed(dev, out fan) == 0) s.FanPct = (int)fan;
                        NvmlMem mem; if (nvmlDeviceGetMemoryInfo(dev, out mem) == 0) { s.VramTotalMB = (int)Math.Round(mem.total / 1048576.0); s.VramUsedMB = (int)Math.Round(mem.used / 1048576.0); }
                        int ps; if (nvmlDeviceGetPerformanceState(dev, out ps) == 0 && ps >= 0 && ps <= 15) s.PState = "P" + ps;
                        uint pg; if (nvmlDeviceGetCurrPcieLinkGeneration(dev, out pg) == 0) s.PcieGen = (int)pg;
                        uint pw; if (nvmlDeviceGetCurrPcieLinkWidth(dev, out pw) == 0) s.PcieWidth = (int)pw;
                        ulong thr;
                        if (nvmlDeviceGetCurrentClocksThrottleReasons(dev, out thr) == 0)
                        {
                            s.ThrottleHex = "0x" + thr.ToString("x16");
                            s.IsThermallyThrottled = ((thr & 0x60UL) != 0);
                        }
                        if (s.TempC.HasValue || s.PowerDrawW.HasValue) list.Add(s);
                    }
                    catch { needsReset = true; break; }
                }

                if (needsReset)
                {
                    InvalidateCache();
                    continue;
                }
                return list;
            }
            return new List<NvmlAdapterSample>();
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

    // Documented NVIDIA NVAPI Driver Settings (DRS) interface for reading/reversibly setting BaseProfile settings:
    //   0x1057EB71 (Power Management Mode), 0x10834FEE (Shader Cache Size), 0x00A879CF (Low Latency Mode).
    public static class NvidiaDrsApi
    {
        public const uint PREFERRED_PSTATE_ID = 0x1057EB71;
        public const uint SHADER_CACHE_SIZE_ID = 0x10834FEE;
        public const uint LOW_LATENCY_MODE_ID = 0x00A879CF;
        public const uint MAX_FRAME_RATE_ID = 0x10835002;

        public static bool IsAuthorizedSettingAndValue(uint settingId, uint value)
        {
            if (settingId == PREFERRED_PSTATE_ID) return value == 0 || value == 1 || value == 5;
            if (settingId == SHADER_CACHE_SIZE_ID) return value == 0 || value == 1024 || value == 5120 || value == 10240 || value == 102400 || value == 0xFFFFFFFFu;
            if (settingId == LOW_LATENCY_MODE_ID) return value == 0 || value == 1 || value == 2;
            if (settingId == MAX_FRAME_RATE_ID) return value == 0 || (value >= 40 && value <= 500);
            return false;
        }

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
            uint? sc; int? ll;
            return TryReadGlobalState(out driverBranch, out powerMode, out sc, out ll);
        }

        public static bool TryReadGlobalState(out string driverBranch, out int powerMode, out uint? shaderCacheMB, out int? lowLatencyMode)
        {
            driverBranch = ""; powerMode = -1; shaderCacheMB = null; lowLatencyMode = null;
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
                            var getSet = (NvGetSet)Marshal.GetDelegateForFunctionPointer(qi(0x73BF8338), typeof(NvGetSet));
                            var stP = NewSetting(PREFERRED_PSTATE_ID, 0);
                            if (getSet(sess, prof, PREFERRED_PSTATE_ID, ref stP) == 0)
                                powerMode = unchecked((int)stP.currentValue);
                            var stSc = NewSetting(SHADER_CACHE_SIZE_ID, 0);
                            if (getSet(sess, prof, SHADER_CACHE_SIZE_ID, ref stSc) == 0)
                                shaderCacheMB = stSc.currentValue;
                            var stLl = NewSetting(LOW_LATENCY_MODE_ID, 0);
                            if (getSet(sess, prof, LOW_LATENCY_MODE_ID, ref stLl) == 0)
                                lowLatencyMode = unchecked((int)stLl.currentValue);
                        }
                    }
                }
                finally { ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xDAD9CFF8), typeof(NvSessOp)))(sess); }
                return true;
            }
            catch { return false; }
        }

        public static bool TryReadGlobalSetting(uint settingId, out uint value)
        {
            value = 0;
            NvQueryInterface qi;
            if (!Init(out qi)) return false;
            try
            {
                IntPtr sess = IntPtr.Zero;
                if (((NvCreateSess)Marshal.GetDelegateForFunctionPointer(qi(0x0694D52E), typeof(NvCreateSess)))(out sess) != 0 || sess == IntPtr.Zero)
                    return false;
                try
                {
                    if (((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0x375DBD6B), typeof(NvSessOp)))(sess) != 0) return false;
                    IntPtr prof;
                    if (((NvGetProf)Marshal.GetDelegateForFunctionPointer(qi(0xDA8466A0), typeof(NvGetProf)))(sess, out prof) != 0 || prof == IntPtr.Zero) return false;
                    var st = NewSetting(settingId, 0);
                    if (((NvGetSet)Marshal.GetDelegateForFunctionPointer(qi(0x73BF8338), typeof(NvGetSet)))(sess, prof, settingId, ref st) == 0)
                    {
                        value = st.currentValue;
                        return true;
                    }
                    return false;
                }
                finally { ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xDAD9CFF8), typeof(NvSessOp)))(sess); }
            }
            catch { return false; }
        }

        public static bool TrySetGlobalPowerMode(int mode, bool dryRun, out string error)
        {
            return TrySetGlobalSetting(PREFERRED_PSTATE_ID, unchecked((uint)mode), dryRun, out error);
        }

        public static bool TrySetGlobalSetting(uint settingId, uint value, bool dryRun, out string error)
        {
            error = "";
            if (!IsAuthorizedSettingAndValue(settingId, value))
            {
                error = string.Format("Rejected unsupported NVIDIA DRS setting 0x{0:X8} value {1}.", settingId, value);
                return false;
            }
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
                    var st = NewSetting(settingId, value);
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
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct NVDRS_PROFILE
        {
            public uint version;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string profileName;
            public uint gpuSupport;
            public uint isPredefined;
            public uint numOfApps;
            public uint numOfSettings;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct NVDRS_APPLICATION_V1
        {
            public uint version;
            public uint isPredefined;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string appName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string userFriendlyName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string launcher;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvFindApp(IntPtr sess, [MarshalAs(UnmanagedType.LPWStr)] string appName, out IntPtr prof, ref NVDRS_APPLICATION_V1 app);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvCreateProf(IntPtr sess, ref NVDRS_PROFILE profInfo, out IntPtr prof);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvCreateApp(IntPtr sess, IntPtr prof, ref NVDRS_APPLICATION_V1 app);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvDelSet(IntPtr sess, IntPtr prof, uint id);

        static NVDRS_APPLICATION_V1 NewApp(string exeName)
        {
            var a = new NVDRS_APPLICATION_V1 { appName = exeName, userFriendlyName = exeName, launcher = "" };
            a.version = (uint)Marshal.SizeOf(typeof(NVDRS_APPLICATION_V1)) | (1u << 16);
            return a;
        }

        public static bool TryReadAppSetting(string appExeName, uint settingId, out bool existed, out uint value)
        {
            existed = false; value = 0;
            if (string.IsNullOrWhiteSpace(appExeName)) return false;
            NvQueryInterface qi;
            if (!Init(out qi)) return false;
            try
            {
                IntPtr sess = IntPtr.Zero;
                if (((NvCreateSess)Marshal.GetDelegateForFunctionPointer(qi(0x0694D52E), typeof(NvCreateSess)))(out sess) != 0 || sess == IntPtr.Zero) return false;
                try
                {
                    if (((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0x375DBD6B), typeof(NvSessOp)))(sess) != 0) return false;
                    IntPtr prof;
                    var app = NewApp(appExeName);
                    if (((NvFindApp)Marshal.GetDelegateForFunctionPointer(qi(0xEEE566B2), typeof(NvFindApp)))(sess, appExeName, out prof, ref app) != 0 || prof == IntPtr.Zero)
                        return true; // Profile not found -> setting does not exist yet
                    var st = NewSetting(settingId, 0);
                    if (((NvGetSet)Marshal.GetDelegateForFunctionPointer(qi(0x73BF8338), typeof(NvGetSet)))(sess, prof, settingId, ref st) == 0 && st.isCurrentPredefined == 0)
                    {
                        existed = true;
                        value = st.currentValue;
                    }
                    return true;
                }
                finally { ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xDAD9CFF8), typeof(NvSessOp)))(sess); }
            }
            catch { return false; }
        }

        public static bool TrySetAppSetting(string appExeName, uint settingId, uint value, bool dryRun, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(appExeName) || appExeName.IndexOf('\\') >= 0 || appExeName.IndexOf('/') >= 0)
            { error = "Invalid application executable name for NVAPI DRS profile."; return false; }
            if (!IsAuthorizedSettingAndValue(settingId, value))
            { error = string.Format("Rejected unsupported NVIDIA DRS per-app setting 0x{0:X8} value {1}.", settingId, value); return false; }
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
                    var app = NewApp(appExeName);
                    if (((NvFindApp)Marshal.GetDelegateForFunctionPointer(qi(0xEEE566B2), typeof(NvFindApp)))(sess, appExeName, out prof, ref app) != 0 || prof == IntPtr.Zero)
                    {
                        var pInfo = new NVDRS_PROFILE { profileName = "EVE_" + appExeName, gpuSupport = 1 };
                        pInfo.version = (uint)Marshal.SizeOf(typeof(NVDRS_PROFILE)) | (1u << 16);
                        if (((NvCreateProf)Marshal.GetDelegateForFunctionPointer(qi(0xCC176068), typeof(NvCreateProf)))(sess, ref pInfo, out prof) != 0 || prof == IntPtr.Zero)
                        { error = "Could not create NVAPI DRS profile for " + appExeName; return false; }
                        var newApp = NewApp(appExeName);
                        if (((NvCreateApp)Marshal.GetDelegateForFunctionPointer(qi(0x4347A9DE), typeof(NvCreateApp)))(sess, prof, ref newApp) != 0)
                        { error = "Could not associate " + appExeName + " with NVAPI DRS profile."; return false; }
                    }
                    var st = NewSetting(settingId, value);
                    int rcSet = ((NvSetSet)Marshal.GetDelegateForFunctionPointer(qi(0x577DD202), typeof(NvSetSet)))(sess, prof, ref st);
                    if (rcSet != 0) { error = "NvAPI_DRS_SetSetting failed for " + appExeName + " (code " + rcSet + ")."; return false; }
                    int rcSave = ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xFCBC7E14), typeof(NvSessOp)))(sess);
                    if (rcSave != 0) { error = "NvAPI_DRS_SaveSettings failed (code " + rcSave + ")."; return false; }
                    return true;
                }
                finally { ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xDAD9CFF8), typeof(NvSessOp)))(sess); }
            }
            catch (Exception ex) { error = "NVAPI DRS per-app modification failed: " + ex.Message; return false; }
        }

        public static bool TryDeleteAppSetting(string appExeName, uint settingId, bool dryRun, out string error)
        {
            error = "";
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
                    var app = NewApp(appExeName);
                    if (((NvFindApp)Marshal.GetDelegateForFunctionPointer(qi(0xEEE566B2), typeof(NvFindApp)))(sess, appExeName, out prof, ref app) != 0 || prof == IntPtr.Zero)
                        return true;
                    ((NvDelSet)Marshal.GetDelegateForFunctionPointer(qi(0xE4A26362), typeof(NvDelSet)))(sess, prof, settingId);
                    int rcSave = ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xFCBC7E14), typeof(NvSessOp)))(sess);
                    if (rcSave != 0) { error = "NvAPI_DRS_SaveSettings failed (code " + rcSave + ")."; return false; }
                    return true;
                }
                finally { ((NvSessOp)Marshal.GetDelegateForFunctionPointer(qi(0xDAD9CFF8), typeof(NvSessOp)))(sess); }
            }
            catch (Exception ex) { error = "NVAPI DRS per-app delete failed: " + ex.Message; return false; }
        }
    }
}
