using System;
using System.Collections.Generic;
using System.Linq;

namespace Eve.Core
{
    public enum PerformanceProblemKind
    {
        LowSustainedFps,
        PoorFramePacing,
        CpuBottleneck,
        GpuBottleneck,
        MemoryPressure,
        VramPressure,
        ThermalLimitation,
        BackgroundContention,
        ExcessiveIdlePower,
        NetworkLatencyJitter,
        SlowAppResponsiveness
    }

    public class PerformanceProblemDiagnosis
    {
        public PerformanceProblemKind Kind;
        public string Title = "";
        public string Severity = "Moderate"; // Info | Moderate | High
        public double Confidence = 0.5;
        public bool UnresolvedDespiteDefaults = false;
        public List<string> Symptoms = new List<string>();
        public List<string> CausalChain = new List<string>();
        public List<string> CompetingExplanations = new List<string>();
        public List<string> RecommendedRuleIds = new List<string>();
        public string Guidance = "";
    }

    public class WorkloadCharacteristic
    {
        public string ExecutableName = "";
        public string DisplayName = "";
        public string RenderingApi = "Unknown";          // DX9 | DX11 | DX12 | Vulkan | Unknown
        public bool? NativeReflexSupported = null;
        public string BottleneckTendency = "Balanced";   // CpuSensitive | GpuSensitive | Balanced
        public int TargetRefreshHz = 60;
        public bool DisplayVrrSupported = false;
        public string RecommendedPerAppActions = "";
    }

    // Derives workload-hardware relationships dynamically without static optimization profiles.
    public static class WorkloadClassifier
    {
        struct KnownTitle
        {
            public string Exe;
            public string Name;
            public string Api;
            public bool? Reflex;
            public string Tendency;
        }

        static readonly KnownTitle[] KnownTitles = new[]
        {
            new KnownTitle { Exe = "cs2.exe", Name = "Counter-Strike 2", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "VALORANT-Win64-Shipping.exe", Name = "VALORANT", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "Overwatch.exe", Name = "Overwatch 2", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "r5apex.exe", Name = "Apex Legends", Api = "DX11", Reflex = true, Tendency = "Balanced" },
            new KnownTitle { Exe = "FortniteClient-Win64-Shipping.exe", Name = "Fortnite", Api = "DX12", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "Cyberpunk2077.exe", Name = "Cyberpunk 2077", Api = "DX12", Reflex = true, Tendency = "GpuSensitive" },
            new KnownTitle { Exe = "eldenring.exe", Name = "Elden Ring", Api = "DX12", Reflex = false, Tendency = "Balanced" },
            new KnownTitle { Exe = "GTA5.exe", Name = "Grand Theft Auto V", Api = "DX11", Reflex = false, Tendency = "Balanced" },
            new KnownTitle { Exe = "dota2.exe", Name = "Dota 2", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "League of Legends.exe", Name = "League of Legends", Api = "DX11", Reflex = false, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "RocketLeague.exe", Name = "Rocket League", Api = "DX11", Reflex = false, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "EscapeFromTarkov.exe", Name = "Escape from Tarkov", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "TslGame.exe", Name = "PUBG", Api = "DX11", Reflex = false, Tendency = "Balanced" },
            new KnownTitle { Exe = "RainbowSix.exe", Name = "Rainbow Six Siege", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "bg3.exe", Name = "Baldur's Gate 3", Api = "Vulkan", Reflex = false, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "bg3_dx11.exe", Name = "Baldur's Gate 3 (DX11)", Api = "DX11", Reflex = false, Tendency = "CpuSensitive" }
        };

        public static List<WorkloadCharacteristic> Classify(SystemCapabilities cap)
        {
            var list = new List<WorkloadCharacteristic>();
            if (cap == null) return list;
            var primaryDisp = cap.Displays != null ? (cap.Displays.FirstOrDefault(d => d.IsPrimary) ?? cap.Displays.FirstOrDefault()) : null;
            int hz = primaryDisp != null && primaryDisp.RefreshHz > 0 ? primaryDisp.RefreshHz : 60;
            bool vrr = primaryDisp != null && primaryDisp.VrrSupported == true;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<string>();
            if (cap.DiscoveredGameExes != null)
            {
                foreach (var p in cap.DiscoveredGameExes)
                {
                    try
                    {
                        string exe = System.IO.Path.GetFileName(p);
                        if (!string.IsNullOrEmpty(exe) && seen.Add(exe)) candidates.Add(exe);
                    }
                    catch { }
                }
            }
            if (cap.RunningProcesses != null)
            {
                foreach (var proc in cap.RunningProcesses)
                {
                    string exe = proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? proc : (proc + ".exe");
                    if (KnownTitles.Any(k => k.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase)) && seen.Add(exe))
                        candidates.Add(exe);
                }
            }

            foreach (var exe in candidates)
            {
                var known = KnownTitles.FirstOrDefault(k => k.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase));
                var wc = new WorkloadCharacteristic
                {
                    ExecutableName = exe,
                    DisplayName = !string.IsNullOrEmpty(known.Name) ? known.Name : exe,
                    RenderingApi = !string.IsNullOrEmpty(known.Api) ? known.Api : "Unknown",
                    NativeReflexSupported = !string.IsNullOrEmpty(known.Exe) ? known.Reflex : null,
                    BottleneckTendency = !string.IsNullOrEmpty(known.Tendency) ? known.Tendency : "Balanced",
                    TargetRefreshHz = hz,
                    DisplayVrrSupported = vrr
                };
                var actions = new List<string>();
                actions.Add("Per-app Prefer Max Performance");
                if (wc.RenderingApi == "DX11" && wc.NativeReflexSupported == false)
                    actions.Add("Per-app Low Latency Mode = On (DX11 without native Reflex)");
                else if (wc.NativeReflexSupported == true)
                    actions.Add("Defer to native in-game NVIDIA Reflex");
                if (vrr && hz >= 120)
                    actions.Add("Optional VRR frame cap (" + (hz - 3) + " FPS)");
                wc.RecommendedPerAppActions = string.Join("; ", actions.ToArray());
                list.Add(wc);
            }
            return list;
        }
    }

    // Performance-problem-driven causal reasoning engine across 11 concrete performance problems.
    // A subsystem's settings matching expected defaults NEVER terminates investigation of an unresolved limitation.
    public static class PerformanceDiagnosisEngine
    {
        public static List<PerformanceProblemDiagnosis> Diagnose(SystemIntelligenceModel model)
        {
            var list = new List<PerformanceProblemDiagnosis>();
            if (model == null || model.Capabilities == null) return list;
            var cap = model.Capabilities;
            var gpu = cap.PrimaryGpu;
            var disp = cap.Displays != null ? (cap.Displays.FirstOrDefault(d => d.IsPrimary) ?? cap.Displays.FirstOrDefault()) : null;
            var latestW = model.WorkloadSessions != null ? model.WorkloadSessions.LastOrDefault(w => w.IsValidForComparison) : null;

            // 1. Thermal Limitation
            if (cap.IsThermallyConstrained || (gpu != null && (gpu.IsThermallyThrottled == true || (gpu.TempC.HasValue && gpu.TempC.Value >= 83))))
            {
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.ThermalLimitation,
                    Title = "Thermal headroom limitation",
                    Severity = (gpu != null && gpu.IsThermallyThrottled == true) ? "High" : "Moderate",
                    Confidence = (gpu != null && gpu.IsThermallyThrottled == true) ? 0.95 : 0.72,
                    UnresolvedDespiteDefaults = true,
                    Guidance = "Physical airflow, cooler mounting, fan curve, or chassis thermal limit must be addressed before expecting software gains."
                };
                if (gpu != null && gpu.TempC.HasValue) d.Symptoms.Add("GPU temperature " + gpu.TempC.Value.ToString("0.0") + " C");
                if (gpu != null && gpu.IsThermallyThrottled == true) d.CausalChain.Add("Hardware thermal throttle flag active (" + gpu.ThrottleReasonHex + ")");
                if (cap.FormFactor == FormFactor.Laptop) d.RecommendedRuleIds.Add("os.power_plan");
                d.CompetingExplanations.Add("High ambient temperature or dust-restricted cooler");
                d.CompetingExplanations.Add("Aggressive fan curve target or chassis power limit");
                list.Add(d);
            }

            // 2. VRAM Pressure (distinguishing allocated VRAM vs actual shared-memory spillover)
            if (gpu != null && gpu.VramTotalMB.HasValue && gpu.VramTotalMB.Value > 0)
            {
                double vramPct = gpu.VramUsedMB.HasValue ? (100.0 * gpu.VramUsedMB.Value / gpu.VramTotalMB.Value) : 0;
                bool spillover = gpu.GpuSharedUsedMB.HasValue && gpu.GpuSharedUsedMB.Value >= 768.0;
                bool smallVramHighRes = gpu.VramTotalMB.Value <= 8192 && disp != null && disp.Width >= 2560;
                if (vramPct >= 88.0 || spillover || (smallVramHighRes && vramPct >= 75.0))
                {
                    var d = new PerformanceProblemDiagnosis
                    {
                        Kind = PerformanceProblemKind.VramPressure,
                        Title = spillover ? "Active VRAM exhaustion (spilling to system RAM)" : "High VRAM pressure",
                        Severity = spillover ? "High" : "Moderate",
                        Confidence = spillover ? 0.92 : 0.75,
                        UnresolvedDespiteDefaults = true,
                        Guidance = "Even with optimal Windows settings, exceeding dedicated VRAM forces PCIe transfers to system RAM and causes severe frame-time spikes. Lower texture pool / ray tracing or close background GPU-accelerated browsers."
                    };
                    d.Symptoms.Add(string.Format("VRAM {0}/{1} MB ({2:0}%)", gpu.VramUsedMB ?? 0, gpu.VramTotalMB.Value, vramPct));
                    if (spillover) d.CausalChain.Add("Shared system GPU memory spillover at " + gpu.GpuSharedUsedMB.Value.ToString("0") + " MB");
                    if (smallVramHighRes) d.CausalChain.Add("8 GB or smaller VRAM paired with " + disp.Width + "x" + disp.Height + " display");
                    d.CompetingExplanations.Add("Game engine pre-allocating unused VRAM pool without active eviction");
                    d.RecommendedRuleIds.Add("debloat.browser_background_mode");
                    list.Add(d);
                }
            }

            // 3. Memory Pressure
            if (cap.TotalRamGB > 0 && (cap.AvailableRamGB < 4.0 || (cap.AvailableRamGB / cap.TotalRamGB) < 0.22))
            {
                var topProc = cap.TopMemoryProcesses != null ? cap.TopMemoryProcesses.FirstOrDefault() : null;
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.MemoryPressure,
                    Title = "System memory pressure",
                    Severity = cap.AvailableRamGB < 2.5 ? "High" : "Moderate",
                    Confidence = 0.88,
                    UnresolvedDespiteDefaults = true,
                    Guidance = "Low available RAM causes hard page faults and stutter during gaming and app switching."
                };
                d.Symptoms.Add(string.Format("{0:0.0} GB free of {1:0.0} GB RAM", cap.AvailableRamGB, cap.TotalRamGB));
                if (topProc != null) d.CausalChain.Add(string.Format("Top memory consumer: {0} ({1:0} MB across {2} process(es))", topProc.ProcessName, topProc.TotalWorkingSetMB, topProc.InstanceCount));
                d.CompetingExplanations.Add("Intentional active browser tabs or creative workload");
                d.RecommendedRuleIds.Add("debloat.browser_background_mode");
                d.RecommendedRuleIds.Add("debloat.startup_and_launchers");
                list.Add(d);
            }

            // 4. Background Workload Contention (OBS x264, duplicate capture, lingering browsers)
            bool obsRunning = cap.RunningProcesses.Any(p => p.Equals("obs64", StringComparison.OrdinalIgnoreCase) || p.Equals("obs32", StringComparison.OrdinalIgnoreCase));
            bool obsX264 = cap.ObsConfig != null && cap.ObsConfig.IsInstalled && (cap.ObsConfig.Encoder ?? "").IndexOf("x264", StringComparison.OrdinalIgnoreCase) >= 0 && gpu != null && !gpu.IsIntegrated;
            bool dupCapture = obsRunning && (cap.Os.GameDvrEnabled == true || cap.RunningProcesses.Any(p => p.Equals("NVIDIA Overlay", StringComparison.OrdinalIgnoreCase) || p.Equals("MedalEncoder", StringComparison.OrdinalIgnoreCase)));
            if (obsX264 || dupCapture)
            {
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.BackgroundContention,
                    Title = obsX264 ? "OBS software x264 encoding contending with CPU" : "Concurrent background capture contention",
                    Severity = "High",
                    Confidence = 0.88,
                    Guidance = obsX264
                        ? "Switching OBS from CPU x264 to hardware NVENC/AMF preserves recording quality while eliminating CPU frame-time contention."
                        : "Consolidating to a single capture engine eliminates redundant video encoding and composition overhead."
                };
                if (obsX264) { d.CausalChain.Add("OBS profile uses software x264 despite discrete GPU (" + gpu.Name + ")"); d.RecommendedRuleIds.Add("app.obs_optimization"); }
                if (cap.Os.GameDvrEnabled == true) { d.CausalChain.Add("Windows Game DVR background recording is enabled alongside OBS"); d.RecommendedRuleIds.Add("debloat.game_dvr_capture"); }
                d.CompetingExplanations.Add("User may intentionally capture separate sources");
                list.Add(d);
            }

            // 5. Excessive Idle Power
            if (gpu != null && gpu.PowerDrawW.HasValue && gpu.UtilPct.HasValue && gpu.UtilPct.Value < 35 && gpu.PowerDrawW.Value >= 45.0)
            {
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.ExcessiveIdlePower,
                    Title = "Elevated idle/desktop GPU power draw",
                    Severity = "Moderate",
                    Confidence = 0.80,
                    Guidance = "Inspect active GPU processes, multi-monitor refresh-rate memory clock locks, and NVIDIA Global Power Management Mode."
                };
                d.Symptoms.Add(string.Format("{0:0.0}W at {1}% GPU utilization ({2})", gpu.PowerDrawW.Value, gpu.UtilPct.Value, gpu.PState));
                if (gpu.NvidiaDrsPowerMode == 1)
                {
                    d.CausalChain.Add("NVIDIA Global BaseProfile is set to Prefer Maximum Performance (0x1057EB71=1)");
                    d.RecommendedRuleIds.Add("gfx.nvidia_global_power_policy");
                    d.RecommendedRuleIds.Add("gfx.nvidia_app_profiles");
                }
                if (cap.Displays != null && cap.Displays.Count >= 2 && cap.Displays.Select(x => x.RefreshHz).Distinct().Count() > 1)
                    d.CompetingExplanations.Add("Mixed refresh-rate multi-monitor topology often requires elevated memory clocks by hardware design");
                if (obsRunning) d.CompetingExplanations.Add("Active OBS preview/replay buffer keeps GPU encode/3D engines awake");
                list.Add(d);
            }

            // 6. Poor Frame Pacing / 7. Low Sustained FPS / 8. CPU vs GPU Bottleneck (from workload telemetry or topology)
            if (latestW != null)
            {
                bool pacingBad = (latestW.AvgFps > 0 && latestW.Low1PctFps > 0 && (latestW.Low1PctFps / latestW.AvgFps) < 0.65) || latestW.StallCount33Ms >= 5;
                if (pacingBad)
                {
                    var d = new PerformanceProblemDiagnosis
                    {
                        Kind = PerformanceProblemKind.PoorFramePacing,
                        Title = "Poor frame pacing (1% low stutter)",
                        Severity = "High",
                        Confidence = 0.86,
                        UnresolvedDespiteDefaults = true,
                        Guidance = "Investigate shader compilation stalls, background contention, presentation mode (Flip-Model), and CPU scheduling."
                    };
                    d.Symptoms.Add(string.Format("{0}: Avg {1:0.0} FPS, 1% Low {2:0.0} FPS, {3} stalls >33ms", latestW.ProcessName, latestW.AvgFps, latestW.Low1PctFps, latestW.StallCount33Ms));
                    d.RecommendedRuleIds.Add("gfx.directx_flip_model");
                    d.RecommendedRuleIds.Add("gfx.nvidia_shader_cache_size");
                    list.Add(d);
                }

                if (latestW.GpuBoundPct.HasValue && latestW.GpuBoundPct.Value >= 90.0)
                {
                    var d = new PerformanceProblemDiagnosis
                    {
                        Kind = PerformanceProblemKind.GpuBottleneck,
                        Title = "GPU-bound workload",
                        Severity = "Moderate",
                        Confidence = 0.85,
                        UnresolvedDespiteDefaults = true,
                        Guidance = "GPU is saturated (>=90% GPU busy). OS/CPU tweaks will not increase peak FPS; reduce render resolution, enable DLSS/FSR/XeSS, or cap FPS slightly below refresh rate for lower input latency."
                    };
                    d.Symptoms.Add(string.Format("{0}: {1:0}% GPU-bound at {2:0.0} FPS", latestW.ProcessName, latestW.GpuBoundPct.Value, latestW.AvgFps));
                    d.RecommendedRuleIds.Add("gfx.nvidia_app_profiles");
                    list.Add(d);
                }
                else if (latestW.GpuBoundPct.HasValue && latestW.GpuBoundPct.Value < 65.0 && latestW.AvgFps < (disp != null && disp.RefreshHz > 0 ? disp.RefreshHz * 0.85 : 120))
                {
                    var d = new PerformanceProblemDiagnosis
                    {
                        Kind = PerformanceProblemKind.CpuBottleneck,
                        Title = "CPU or engine-limited workload",
                        Severity = "Moderate",
                        Confidence = 0.78,
                        UnresolvedDespiteDefaults = true,
                        Guidance = "GPU is under-utilized while frame rate is below display refresh. Check background CPU contention, memory speed (XMP/EXPO), and single-thread engine limits."
                    };
                    d.Symptoms.Add(string.Format("{0}: only {1:0}% GPU-bound at {2:0.0} FPS", latestW.ProcessName, latestW.GpuBoundPct.Value, latestW.AvgFps));
                    d.RecommendedRuleIds.Add("cpu.core_parking_ac");
                    d.RecommendedRuleIds.Add("app.obs_optimization");
                    list.Add(d);
                }

                if (disp != null && disp.RefreshHz >= 120 && latestW.AvgFps > 0 && latestW.AvgFps < disp.RefreshHz * 0.5)
                {
                    list.Add(new PerformanceProblemDiagnosis
                    {
                        Kind = PerformanceProblemKind.LowSustainedFps,
                        Title = "Sustained FPS well below display refresh capability",
                        Severity = "Moderate",
                        Confidence = 0.80,
                        UnresolvedDespiteDefaults = true,
                        Symptoms = new List<string> { string.Format("Avg {0:0.0} FPS on {1}Hz display", latestW.AvgFps, disp.RefreshHz) },
                        Guidance = "Check whether GPU saturation, thermal throttling, or in-game render scale is limiting sustained frame rate."
                    });
                }
            }

            // 9. Network Latency & Jitter
            var ethIssue = cap.Networks != null ? cap.Networks.FirstOrDefault(n => n.IsEthernet && ((n.EeeEnabled == true && n.EeeValidated) || (n.RssEnabled == false && n.RssValidated))) : null;
            var dpcReading = cap.Sensors != null ? cap.Sensors.FirstOrDefault(s => s.Key == "sys.dpc_time_pct" && s.IsValid && s.NumericValue.HasValue && s.NumericValue.Value >= 5.0) : null;
            if (ethIssue != null || dpcReading != null)
            {
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.NetworkLatencyJitter,
                    Title = dpcReading != null ? "Elevated kernel DPC latency" : "Ethernet adapter power-saving / RSS configuration",
                    Severity = dpcReading != null ? "High" : "Moderate",
                    Confidence = dpcReading != null ? 0.85 : 0.65,
                    Guidance = dpcReading != null
                        ? "High DPC time indicates a driver ISR/DPC latency bottleneck; inspect storage, network, and audio drivers."
                        : "Validated Ethernet EEE/RSS configuration may contribute to packet-wake jitter; verify with latency measurement."
                };
                if (ethIssue != null) { d.CausalChain.Add("Wired Ethernet adapter has validated EEE=On or RSS=Off"); d.RecommendedRuleIds.Add("net.adapter_power_saving"); }
                if (dpcReading != null) d.Symptoms.Add("DPC time " + dpcReading.NumericValue.Value.ToString("0.0") + "%");
                list.Add(d);
            }

            // 10. Slow App Responsiveness (PCIe narrow link, SSD headroom, TRIM off, heavy startup)
            bool narrowPcie = gpu != null && !gpu.IsIntegrated && gpu.PcieWidthCurrent > 0 && gpu.PcieWidthCurrent <= 4;
            bool lowDisk = cap.Drives != null && cap.Drives.Any(dr => dr.SizeGB > 0 && (dr.FreeGB / dr.SizeGB) < 0.12);
            if (narrowPcie || lowDisk || cap.Os.TrimDisabled == true)
            {
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.SlowAppResponsiveness,
                    Title = "I/O or bus bandwidth constraint affecting responsiveness",
                    Severity = "Moderate",
                    Confidence = 0.82,
                    UnresolvedDespiteDefaults = narrowPcie || lowDisk,
                    Guidance = "Resolve SSD free-space exhaustion, disabled TRIM, or narrow PCIe link width to prevent asset-streaming stalls."
                };
                if (narrowPcie) d.Symptoms.Add("Discrete GPU running at PCIe x" + gpu.PcieWidthCurrent);
                if (lowDisk) d.Symptoms.Add("Fixed drive below 12% free space");
                if (cap.Os.TrimDisabled == true) { d.CausalChain.Add("NTFS TRIM disabled"); d.RecommendedRuleIds.Add("storage.trim_enabler"); }
                list.Add(d);
            }

            return list;
        }
    }
}
