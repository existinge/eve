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

    // Replaces uncalibrated arbitrary confidence constants with honest evidence tiers.
    public enum DiagnosisEvidenceLevel
    {
        Hypothesis,            // Plausible based on static hardware/config; not yet empirically confirmed
        SupportedExplanation,  // Multiple cross-component signals align
        ConfirmedLimitation    // Directly measured under active workload telemetry
    }

    public class PerformanceProblemDiagnosis
    {
        public PerformanceProblemKind Kind;
        public string Title = "";
        public string Severity = "Moderate"; // Info | Moderate | High
        public DiagnosisEvidenceLevel EvidenceLevel = DiagnosisEvidenceLevel.Hypothesis;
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
        public string EngineClass = "General";           // CompetitiveEsports | UnrealEngine5 | HeavyAAA | General
        public string RenderingApi = "Unknown";          // DX9 | DX11 | DX12 | Vulkan | Unknown
        public bool? NativeReflexSupported = null;
        public string BottleneckTendency = "Balanced";   // CpuSensitive | GpuSensitive | Balanced
        public int TargetRefreshHz = 60;
        public bool DisplayVrrSupported = false;
        public string RecommendedPerAppActions = "";
        public string QualityTradeoffGuidance = "";      // Explicit choices when target FPS exceeds hardware without quality reduction
    }

    // Derives workload-hardware relationships dynamically without static optimization profiles.
    // Distinguishes CPU-limited competitive titles (e.g. Valorant, CS2) from GPU-heavy Unreal Engine 5 / AAA workloads.
    public static class WorkloadClassifier
    {
        struct KnownTitle
        {
            public string Exe;
            public string Name;
            public string Engine;
            public string Api;
            public bool? Reflex;
            public string Tendency;
        }

        static readonly KnownTitle[] KnownTitles = new[]
        {
            new KnownTitle { Exe = "cs2.exe", Name = "Counter-Strike 2", Engine = "CompetitiveEsports", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "VALORANT-Win64-Shipping.exe", Name = "VALORANT", Engine = "CompetitiveEsports", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "Overwatch.exe", Name = "Overwatch 2", Engine = "CompetitiveEsports", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "r5apex.exe", Name = "Apex Legends", Engine = "CompetitiveEsports", Api = "DX11", Reflex = true, Tendency = "Balanced" },
            new KnownTitle { Exe = "FortniteClient-Win64-Shipping.exe", Name = "Fortnite", Engine = "UnrealEngine5", Api = "DX12", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "Cyberpunk2077.exe", Name = "Cyberpunk 2077", Engine = "HeavyAAA", Api = "DX12", Reflex = true, Tendency = "GpuSensitive" },
            new KnownTitle { Exe = "AlanWake2.exe", Name = "Alan Wake 2", Engine = "HeavyAAA", Api = "DX12", Reflex = true, Tendency = "GpuSensitive" },
            new KnownTitle { Exe = "BlackMythWukong-Win64-Shipping.exe", Name = "Black Myth: Wukong", Engine = "UnrealEngine5", Api = "DX12", Reflex = true, Tendency = "GpuSensitive" },
            new KnownTitle { Exe = "Remnant2-Win64-Shipping.exe", Name = "Remnant 2", Engine = "UnrealEngine5", Api = "DX12", Reflex = true, Tendency = "GpuSensitive" },
            new KnownTitle { Exe = "Stalker2-Win64-Shipping.exe", Name = "S.T.A.L.K.E.R. 2", Engine = "UnrealEngine5", Api = "DX12", Reflex = true, Tendency = "GpuSensitive" },
            new KnownTitle { Exe = "SilentHill2-Win64-Shipping.exe", Name = "Silent Hill 2", Engine = "UnrealEngine5", Api = "DX12", Reflex = true, Tendency = "GpuSensitive" },
            new KnownTitle { Exe = "eldenring.exe", Name = "Elden Ring", Engine = "HeavyAAA", Api = "DX12", Reflex = false, Tendency = "Balanced" },
            new KnownTitle { Exe = "GTA5.exe", Name = "Grand Theft Auto V", Engine = "HeavyAAA", Api = "DX11", Reflex = false, Tendency = "Balanced" },
            new KnownTitle { Exe = "dota2.exe", Name = "Dota 2", Engine = "CompetitiveEsports", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "League of Legends.exe", Name = "League of Legends", Engine = "CompetitiveEsports", Api = "DX11", Reflex = false, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "RocketLeague.exe", Name = "Rocket League", Engine = "CompetitiveEsports", Api = "DX11", Reflex = false, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "EscapeFromTarkov.exe", Name = "Escape from Tarkov", Engine = "HeavyAAA", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "TslGame.exe", Name = "PUBG", Engine = "CompetitiveEsports", Api = "DX11", Reflex = false, Tendency = "Balanced" },
            new KnownTitle { Exe = "RainbowSix.exe", Name = "Rainbow Six Siege", Engine = "CompetitiveEsports", Api = "DX11", Reflex = true, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "bg3.exe", Name = "Baldur's Gate 3", Engine = "HeavyAAA", Api = "Vulkan", Reflex = false, Tendency = "CpuSensitive" },
            new KnownTitle { Exe = "bg3_dx11.exe", Name = "Baldur's Gate 3 (DX11)", Engine = "HeavyAAA", Api = "DX11", Reflex = false, Tendency = "CpuSensitive" }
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
                    EngineClass = !string.IsNullOrEmpty(known.Engine) ? known.Engine : "General",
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

                if (wc.EngineClass == "UnrealEngine5" || wc.BottleneckTendency == "GpuSensitive")
                    wc.QualityTradeoffGuidance = "GPU/shader-heavy title: if FPS is below your target even after OS/driver tuning, use in-game DLSS/FSR/XeSS Quality or lower Lumen/Ray Tracing rather than expecting OS tweaks to raise peak FPS.";
                else if (wc.EngineClass == "CompetitiveEsports")
                    wc.QualityTradeoffGuidance = "CPU & latency-sensitive title: prioritize background CPU contention removal, native Reflex, and consistent 1% lows over lowering GPU settings.";
                else
                    wc.QualityTradeoffGuidance = "Verify whether CPU or GPU is the active bottleneck via PresentMon before making quality tradeoffs.";

                list.Add(wc);
            }
            return list;
        }
    }

    // Performance-problem-driven causal reasoning engine across 11 concrete performance problems.
    // Distinguishes Hypothesis vs SupportedExplanation vs ConfirmedLimitation (no arbitrary probabilities).
    // Respects intentional FPS limits and never confuses shared GPU memory allocation with confirmed VRAM eviction.
    public static class PerformanceDiagnosisEngine
    {
        static bool IsLikelyIntentionalFpsCap(WorkloadCaptureSession w)
        {
            if (w == null || w.AvgFps <= 0) return false;
            // Flat frame-time variance (< 0.8ms stddev) near a standard cap (30, 60, 75, 90, 120, 144, 165, 240)
            // OR low GPU-bound % with very tight frame pacing indicates an intentional FPS cap or V-Sync.
            int[] commonCaps = new[] { 30, 60, 75, 90, 120, 144, 165, 240 };
            bool nearCap = commonCaps.Any(c => Math.Abs(w.AvgFps - c) <= 3.5);
            bool verySteady = w.FrameTimeStdDevMs > 0 && w.FrameTimeStdDevMs < 0.8 && w.StallCount33Ms <= 1;
            return nearCap && verySteady;
        }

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
                bool confirmed = gpu != null && gpu.IsThermallyThrottled == true;
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.ThermalLimitation,
                    Title = confirmed ? "Confirmed hardware thermal throttling" : "Elevated GPU temperature (thermal hypothesis)",
                    Severity = confirmed ? "High" : "Moderate",
                    EvidenceLevel = confirmed ? DiagnosisEvidenceLevel.ConfirmedLimitation : DiagnosisEvidenceLevel.Hypothesis,
                    UnresolvedDespiteDefaults = true,
                    Guidance = "Physical airflow, cooler mounting, fan curve, or chassis thermal limit must be addressed before expecting software gains."
                };
                if (gpu != null && gpu.TempC.HasValue) d.Symptoms.Add("GPU temperature " + gpu.TempC.Value.ToString("0.0") + " C");
                if (confirmed) d.CausalChain.Add("Hardware thermal throttle flag active (" + gpu.ThrottleReasonHex + ")");
                if (cap.FormFactor == FormFactor.Laptop) d.RecommendedRuleIds.Add("os.power_plan");
                d.CompetingExplanations.Add("High ambient temperature or dust-restricted cooler");
                d.CompetingExplanations.Add("Quiet fan curve target without clock throttling");
                list.Add(d);
            }

            // 2. VRAM Pressure — explicitly distinguishes shared GPU memory allocation from confirmed VRAM eviction!
            if (gpu != null && gpu.VramTotalMB.HasValue && gpu.VramTotalMB.Value > 0 && gpu.VramUsedMB.HasValue)
            {
                double vramPct = 100.0 * gpu.VramUsedMB.Value / gpu.VramTotalMB.Value;
                bool highShared = gpu.GpuSharedUsedMB.HasValue && gpu.GpuSharedUsedMB.Value >= 768.0;
                bool measuredStalls = latestW != null && (latestW.StallCount33Ms >= 5 || (latestW.AvgFps > 0 && latestW.Low1PctFps / latestW.AvgFps < 0.65));
                if (vramPct >= 88.0)
                {
                    bool confirmedEviction = vramPct >= 92.0 && highShared && measuredStalls;
                    var d = new PerformanceProblemDiagnosis
                    {
                        Kind = PerformanceProblemKind.VramPressure,
                        Title = confirmedEviction ? "Confirmed VRAM pressure with frame-time stalls" : "High dedicated VRAM allocation (potential pressure)",
                        Severity = confirmedEviction ? "High" : "Moderate",
                        EvidenceLevel = confirmedEviction
                            ? DiagnosisEvidenceLevel.ConfirmedLimitation
                            : (highShared ? DiagnosisEvidenceLevel.SupportedExplanation : DiagnosisEvidenceLevel.Hypothesis),
                        UnresolvedDespiteDefaults = true,
                        Guidance = confirmedEviction
                            ? "Dedicated VRAM is saturated alongside shared-memory commit and measured frame-time stalls. Lower in-game texture pool / ray tracing or close GPU-accelerated background browsers."
                            : "High VRAM allocation alone does not prove eviction (engines often pre-allocate pools). Capture a workload session to confirm whether frame-time stalls occur."
                    };
                    d.Symptoms.Add(string.Format("Dedicated VRAM {0}/{1} MB ({2:0}%)", gpu.VramUsedMB.Value, gpu.VramTotalMB.Value, vramPct));
                    if (highShared) d.CausalChain.Add("Shared system GPU memory allocated at " + gpu.GpuSharedUsedMB.Value.ToString("0") + " MB (allocation alone does not confirm eviction without frame-time stalls)");
                    d.CompetingExplanations.Add("Game engine pre-allocating unused VRAM pool without active PCIe eviction");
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
                    EvidenceLevel = cap.AvailableRamGB < 2.5 ? DiagnosisEvidenceLevel.ConfirmedLimitation : DiagnosisEvidenceLevel.SupportedExplanation,
                    UnresolvedDespiteDefaults = true,
                    Guidance = "Low available RAM increases hard page faults and stutter during gaming and app switching."
                };
                d.Symptoms.Add(string.Format("{0:0.0} GB free of {1:0.0} GB RAM", cap.AvailableRamGB, cap.TotalRamGB));
                if (topProc != null) d.CausalChain.Add(string.Format("Top memory consumer: {0} ({1:0} MB across {2} process(es))", topProc.ProcessName, topProc.TotalWorkingSetMB, topProc.InstanceCount));
                d.CompetingExplanations.Add("Intentional active browser tabs or creative workload");
                d.RecommendedRuleIds.Add("debloat.browser_background_mode");
                d.RecommendedRuleIds.Add("debloat.startup_and_launchers");
                list.Add(d);
            }

            // 4. Background Workload Contention (OBS x264, duplicate capture, measured CPU contenders)
            bool obsRunning = cap.RunningProcesses.Any(p => p.Equals("obs64", StringComparison.OrdinalIgnoreCase) || p.Equals("obs32", StringComparison.OrdinalIgnoreCase));
            bool obsX264 = cap.ObsConfig != null && cap.ObsConfig.IsInstalled && (cap.ObsConfig.Encoder ?? "").IndexOf("x264", StringComparison.OrdinalIgnoreCase) >= 0 && gpu != null && gpu.SupportsNvenc;
            bool dupCapture = obsRunning && (cap.Os.GameDvrEnabled == true || cap.RunningProcesses.Any(p => p.Equals("NVIDIA Overlay", StringComparison.OrdinalIgnoreCase) || p.Equals("MedalEncoder", StringComparison.OrdinalIgnoreCase)));
            var activeCpuContenders = ProcessOptimizer.AnalyzeContention(cap).Where(f => f.EligibleForEcoQos).ToList();
            if (obsX264 || dupCapture || activeCpuContenders.Count > 0)
            {
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.BackgroundContention,
                    Title = obsX264 ? "OBS software x264 encoding contending with CPU" : (dupCapture ? "Concurrent background capture contention" : "Active background CPU contention"),
                    Severity = (obsX264 || dupCapture) ? "High" : "Moderate",
                    EvidenceLevel = (dupCapture || activeCpuContenders.Count > 0) ? DiagnosisEvidenceLevel.SupportedExplanation : DiagnosisEvidenceLevel.Hypothesis,
                    Guidance = obsX264
                        ? "Switching OBS from CPU x264 to hardware NVENC eliminates CPU thread contention (review a short test recording to verify visual quality matches your preference)."
                        : "Consolidate duplicate capture tools or restrict active background CPU contenders while preserving OBS/Discord."
                };
                if (obsX264) { d.CausalChain.Add("OBS profile uses software x264 despite NVENC-capable GPU (" + gpu.Name + ")"); d.RecommendedRuleIds.Add("app.obs_optimization"); }
                if (cap.Os.GameDvrEnabled == true) { d.CausalChain.Add("Windows Game DVR background recording is enabled alongside OBS"); d.RecommendedRuleIds.Add("debloat.game_dvr_capture"); }
                foreach (var c in activeCpuContenders.Take(2)) d.CausalChain.Add(c.Reason);
                d.CompetingExplanations.Add("User may intentionally capture separate sources or run background work");
                list.Add(d);
            }

            // 5. Excessive Idle Power
            if (gpu != null && gpu.PowerDrawW.HasValue && gpu.UtilPct.HasValue && gpu.UtilPct.Value < 35 && gpu.PowerDrawW.Value >= 45.0)
            {
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.ExcessiveIdlePower,
                    Title = "Elevated desktop GPU power draw",
                    Severity = "Moderate",
                    EvidenceLevel = gpu.NvidiaDrsPowerMode == 1 ? DiagnosisEvidenceLevel.SupportedExplanation : DiagnosisEvidenceLevel.Hypothesis,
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

            // 6. Workload-Measured Frame Pacing, GPU Bottleneck & CPU Bottleneck (respects intentional FPS caps!)
            if (latestW != null)
            {
                bool intentionalCap = IsLikelyIntentionalFpsCap(latestW);
                bool pacingBad = (latestW.AvgFps > 0 && latestW.Low1PctFps > 0 && (latestW.Low1PctFps / latestW.AvgFps) < 0.65) || latestW.StallCount33Ms >= 5;
                if (pacingBad)
                {
                    var d = new PerformanceProblemDiagnosis
                    {
                        Kind = PerformanceProblemKind.PoorFramePacing,
                        Title = "Confirmed poor frame pacing (1% low stutter)",
                        Severity = "High",
                        EvidenceLevel = DiagnosisEvidenceLevel.ConfirmedLimitation,
                        UnresolvedDespiteDefaults = true,
                        Guidance = "Investigate shader compilation stalls, VRAM pressure, background contention, and presentation mode (Flip-Model)."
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
                        Title = "Confirmed GPU-bound workload",
                        Severity = "Moderate",
                        EvidenceLevel = DiagnosisEvidenceLevel.ConfirmedLimitation,
                        UnresolvedDespiteDefaults = true,
                        Guidance = "GPU is saturated (>=90% GPU busy). OS/CPU tweaks will not raise peak FPS; enable in-game DLSS/FSR/XeSS, reduce heavy GPU settings (ray tracing/volumetrics), or cap FPS slightly below refresh rate for lower input latency."
                    };
                    d.Symptoms.Add(string.Format("{0}: {1:0}% GPU-bound at {2:0.0} FPS", latestW.ProcessName, latestW.GpuBoundPct.Value, latestW.AvgFps));
                    d.RecommendedRuleIds.Add("gfx.nvidia_app_profiles");
                    list.Add(d);
                }
                else if (!intentionalCap && latestW.GpuBoundPct.HasValue && latestW.GpuBoundPct.Value < 65.0 && latestW.AvgFps > 0 && disp != null && latestW.AvgFps < disp.RefreshHz * 0.85)
                {
                    var d = new PerformanceProblemDiagnosis
                    {
                        Kind = PerformanceProblemKind.CpuBottleneck,
                        Title = "CPU or engine-limited workload",
                        Severity = "Moderate",
                        EvidenceLevel = DiagnosisEvidenceLevel.SupportedExplanation,
                        UnresolvedDespiteDefaults = true,
                        Guidance = "GPU is under-utilized without an obvious FPS cap. Check background CPU contention, memory speed (XMP/EXPO), and single-thread engine limits."
                    };
                    d.Symptoms.Add(string.Format("{0}: {1:0}% GPU-bound at {2:0.0} FPS", latestW.ProcessName, latestW.GpuBoundPct.Value, latestW.AvgFps));
                    d.CompetingExplanations.Add("In-game frame limiter, V-Sync, or engine tick cap");
                    d.RecommendedRuleIds.Add("cpu.core_parking_ac");
                    d.RecommendedRuleIds.Add("app.obs_optimization");
                    list.Add(d);
                }
            }

            // 7. Network Latency & Jitter
            var ethIssue = cap.Networks != null ? cap.Networks.FirstOrDefault(n => n.IsEthernet && ((n.EeeEnabled == true && n.EeeValidated) || (n.RssEnabled == false && n.RssValidated))) : null;
            var dpcReading = cap.Sensors != null ? cap.Sensors.FirstOrDefault(s => s.Key == "sys.dpc_time_pct" && s.IsValid && s.NumericValue.HasValue && s.NumericValue.Value >= 5.0) : null;
            if (ethIssue != null || dpcReading != null)
            {
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.NetworkLatencyJitter,
                    Title = dpcReading != null ? "Elevated kernel DPC latency" : "Ethernet adapter EEE/RSS configuration (latency hypothesis)",
                    Severity = dpcReading != null ? "High" : "Moderate",
                    EvidenceLevel = dpcReading != null ? DiagnosisEvidenceLevel.SupportedExplanation : DiagnosisEvidenceLevel.Hypothesis,
                    Guidance = dpcReading != null
                        ? "High DPC time indicates a driver ISR/DPC latency bottleneck; inspect storage, network, and audio drivers."
                        : "Validated Ethernet EEE/RSS configuration may contribute to packet-wake jitter; verify with latency measurement."
                };
                if (ethIssue != null) { d.CausalChain.Add("Wired Ethernet adapter has validated EEE=On or RSS=Off"); d.RecommendedRuleIds.Add("net.adapter_power_saving"); }
                if (dpcReading != null) d.Symptoms.Add("DPC time " + dpcReading.NumericValue.Value.ToString("0.0") + "%");
                list.Add(d);
            }

            // 8. Slow App Responsiveness
            bool narrowPcie = gpu != null && !gpu.IsIntegrated && gpu.PcieWidthCurrent > 0 && gpu.PcieWidthCurrent <= 4;
            bool lowDisk = cap.Drives != null && cap.Drives.Any(dr => dr.SizeGB > 0 && (dr.FreeGB / dr.SizeGB) < 0.12);
            if (narrowPcie || lowDisk || cap.Os.TrimDisabled == true)
            {
                var d = new PerformanceProblemDiagnosis
                {
                    Kind = PerformanceProblemKind.SlowAppResponsiveness,
                    Title = "I/O or bus bandwidth constraint",
                    Severity = "Moderate",
                    EvidenceLevel = DiagnosisEvidenceLevel.SupportedExplanation,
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
