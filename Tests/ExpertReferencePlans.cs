using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Eve.Core;

namespace Eve.Tests
{
    // Independent Expert Reference Plan Evaluation Suite (E1-E5):
    // Evaluates EVE against independently reasoned tuning plans on unfamiliar multi-factor systems,
    // verifying causal problem diagnosis, topology protection (dual-CCD X3D & hybrid), per-app NVAPI DRS,
    // executable OBS optimization + rollback, process contention protection, and honest gap reporting.
    static class ExpertReferencePlans
    {
        static string TempState()
        {
            string dir = Path.Combine(Path.GetTempPath(), "eve_expert_eval");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "exp_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
        }

        public static void RunAll(Action<bool, string, string> assert)
        {
            Console.WriteLine("\n--- APEX PERFORMANCE EXTRACTION: Independent Expert Reference Plans ---");

            // E1: Dual-CCD Ryzen 9 7950X3D + RTX 4070 Ti + 1440p240 VRR + OBS x264 + Game DVR + CS2 (Reflex) + GTA5 (DX11 non-Reflex)
            // Independent Expert Plan:
            //   1. DO NOT unpark CPU cores globally — dual-CCD 7950X3D relies on AMD 3D V-Cache core parking!
            //   2. Switch OBS from software obs_x264 to hardware jim_nvenc (preserves recording quality, removes CPU contention).
            //   3. Disable Game DVR background recording (duplicate capture alongside OBS).
            //   4. Apply per-app NVIDIA DRS: PreferMaxPerf for CS2 & GTA5; Low Latency = On ONLY for GTA5 (DX11 non-Reflex), NOT CS2 (native Reflex).
            //   5. Exact write-ahead rollback restores both OBS basic.ini and per-app NVIDIA DRS profiles.
            {
                const string balGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
                string fakeObsIni = @"C:\Users\TestUser\AppData\Roaming\obs-studio\basic\profiles\Streaming\basic.ini";
                var mut = new MockMutator { IsElevated = true, HasNvidiaDrs = true, NvidiaPowerMode = 5 };
                mut.ObsKeys[fakeObsIni + "|RecEncoder"] = "obs_x264";

                var cap = new SystemCapabilities
                {
                    MachineFingerprint = "EXPERT-E1-7950X3D",
                    FormFactor = FormFactor.Desktop,
                    TotalRamGB = 32.0,
                    AvailableRamGB = 20.0,
                    Cpu = new CpuInfo { Name = "AMD Ryzen 9 7950X3D 16-Core Processor", Vendor = "AMD", PhysicalCores = 16, LogicalThreads = 32, HasSmt = true },
                    Gpus = new List<GpuInfo>
                    {
                        new GpuInfo
                        {
                            Name = "NVIDIA GeForce RTX 4070 Ti", Vendor = "NVIDIA", PcieGenCurrent = 4, PcieWidthCurrent = 16,
                            TempC = 58, PowerDrawW = 62, PowerLimitW = 285, UtilPct = 28, EncPct = 0, PState = "P2",
                            IsThermallyThrottled = false, NvidiaDrsPowerMode = 5, NvidiaShaderCacheMB = 10240u, NvidiaLowLatencyMode = 0
                        }
                    },
                    Displays = new List<DisplayDeviceInfo> { new DisplayDeviceInfo { Name = "DP-1", Width = 2560, Height = 1440, RefreshHz = 240, IsPrimary = true, VrrSupported = true } },
                    Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", BusType = "NVMe", SizeGB = 2000, FreeGB = 900 } },
                    DiscoveredGameExes = new List<string> { @"C:\Games\cs2.exe", @"C:\Games\GTA5.exe" },
                    ObsConfig = new ObsConfigInfo { IsInstalled = true, ProfileName = "Streaming", BasicIniPath = fakeObsIni, OutputMode = "Advanced", EncoderKeyName = "RecEncoder", Encoder = "obs_x264", Preset = "veryfast", RateControl = "CQP" },
                    RunningProcesses = new List<string> { "Discord" }, // OBS closed so basic.ini edit is safe from live-exit overwrite
                    Os = new OsInfo
                    {
                        ProductName = "Windows 11", BuildNumber = 26100, ActivePowerPlanName = "Balanced", ActivePowerPlanGuid = balGuid,
                        AcCoreParkingMinPct = 50, GameModeEnabled = true, GameDvrEnabled = true, IsElevated = true
                    }
                };

                var eng = new TrueTunerEngine(new MockProbe { Cap = cap }, mut, TempState());
                var rep = eng.ScanAndPlan();
                var fixIds = rep.Evaluations.Where(e => e.IsApplicable && !e.AlreadyOptimal && e.CheckOutcome == CheckOutcome.FixAvailable).Select(e => e.Meta.Id).ToList();

                bool protectedDualCcd = !fixIds.Contains("cpu.core_parking_ac");
                bool foundObsAndAppDrs = fixIds.Contains("app.obs_optimization") && fixIds.Contains("gfx.nvidia_app_profiles") && fixIds.Contains("debloat.game_dvr_capture");
                bool diagnosedContention = rep.Model.ProblemDiagnoses.Any(d => d.Kind == PerformanceProblemKind.BackgroundContention);

                var subSel = new Dictionary<string, List<string>>
                {
                    { "gfx.nvidia_app_profiles", new List<string> { "cs2.exe", "GTA5.exe" } }
                };
                var sess = eng.Tune(true, false, subSel);
                bool obsSwitched = mut.ObsKeys[fakeObsIni + "|RecEncoder"] == "jim_nvenc";
                bool gtaPower = mut.NvidiaAppSettings.ContainsKey("GTA5.exe|0x1057EB71") && mut.NvidiaAppSettings["GTA5.exe|0x1057EB71"] == 1u;
                bool gtaLlm = mut.NvidiaAppSettings.ContainsKey("GTA5.exe|0x00A879CF") && mut.NvidiaAppSettings["GTA5.exe|0x00A879CF"] == 1u;
                bool cs2Power = mut.NvidiaAppSettings.ContainsKey("cs2.exe|0x1057EB71") && mut.NvidiaAppSettings["cs2.exe|0x1057EB71"] == 1u;
                bool cs2NoLlm = !mut.NvidiaAppSettings.ContainsKey("cs2.exe|0x00A879CF"); // CS2 has native Reflex!

                bool rbOk = eng.RollbackSession(sess.SessionId);
                bool restoredAll = rbOk &&
                                   mut.ObsKeys[fakeObsIni + "|RecEncoder"] == "obs_x264" &&
                                   !mut.NvidiaAppSettings.ContainsKey("GTA5.exe|0x1057EB71") &&
                                   !mut.NvidiaAppSettings.ContainsKey("GTA5.exe|0x00A879CF") &&
                                   !mut.NvidiaAppSettings.ContainsKey("cs2.exe|0x1057EB71");

                assert(protectedDualCcd && foundObsAndAppDrs && diagnosedContention && obsSwitched && gtaPower && gtaLlm && cs2Power && cs2NoLlm && restoredAll,
                    "E1. Dual-CCD 7950X3D + OBS x264 + CS2/GTA5: protects X3D parking, fixes OBS->NVENC & per-app DRS, and rolls back cleanly",
                    string.Format("ProtX3D={0}, Found={1}, Diag={2}, Obs={3}, GtaP={4}, GtaL={5}, Cs2P={6}, Cs2NoL={7}, Rb={8}",
                        protectedDualCcd, foundObsAndAppDrs, diagnosedContention, obsSwitched, gtaPower, gtaLlm, cs2Power, cs2NoLlm, restoredAll));
            }

            // E2: VRAM-Constrained 8 GB GPU at 1440p with ALL OS/Driver Defaults Healthy
            // Independent Expert Plan:
            //   Even though OS & driver settings match expected defaults, EVE MUST NOT terminate as "nothing wrong" —
            //   it must diagnose VramPressure (shared spillover) and GpuBottleneck with UnresolvedDespiteDefaults = true.
            {
                var cap = new SystemCapabilities
                {
                    MachineFingerprint = "EXPERT-E2-VRAM8GB",
                    FormFactor = FormFactor.Desktop,
                    TotalRamGB = 32.0,
                    AvailableRamGB = 18.0,
                    Cpu = new CpuInfo { Name = "AMD Ryzen 7 7800X3D", Vendor = "AMD", PhysicalCores = 8, LogicalThreads = 16 },
                    Gpus = new List<GpuInfo>
                    {
                        new GpuInfo
                        {
                            Name = "NVIDIA GeForce RTX 3070", Vendor = "NVIDIA", PcieGenCurrent = 4, PcieWidthCurrent = 16,
                            TempC = 68, PowerDrawW = 215, PowerLimitW = 220, UtilPct = 98, PState = "P0", IsThermallyThrottled = false,
                            VramTotalMB = 8192, VramUsedMB = 7850, GpuDedicatedUsedMB = 7850, GpuSharedUsedMB = 1420,
                            NvidiaDrsPowerMode = 5, NvidiaShaderCacheMB = 10240u, NvidiaLowLatencyMode = 1
                        }
                    },
                    Displays = new List<DisplayDeviceInfo> { new DisplayDeviceInfo { Name = "DP-1", Width = 2560, Height = 1440, RefreshHz = 165, IsPrimary = true } },
                    Os = new OsInfo { ProductName = "Windows 11", BuildNumber = 26100, ActivePowerPlanName = "Balanced", ActivePowerPlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e", GameModeEnabled = true, GameDvrEnabled = false }
                };
                var eng = new TrueTunerEngine(new MockProbe { Cap = cap }, new ReadOnlySimulationMutator(), TempState());
                eng.State.WorkloadBaselines.Add(new WorkloadCaptureSession
                {
                    SessionId = "w-e2", ProcessName = "Cyberpunk2077.exe", Resolution = "2560x1440", RefreshHz = 165,
                    AvgFps = 54.0, Low1PctFps = 28.0, StallCount33Ms = 9, GpuBoundPct = 96.0, IsValidForComparison = true
                });
                var rep = eng.ScanAndPlan();
                bool hasVram = rep.Model.ProblemDiagnoses.Any(d => d.Kind == PerformanceProblemKind.VramPressure && d.UnresolvedDespiteDefaults);
                bool hasGpuBound = rep.Model.ProblemDiagnoses.Any(d => d.Kind == PerformanceProblemKind.GpuBottleneck && d.UnresolvedDespiteDefaults);
                bool hasPacing = rep.Model.ProblemDiagnoses.Any(d => d.Kind == PerformanceProblemKind.PoorFramePacing);
                assert(hasVram && hasGpuBound && hasPacing,
                    "E2. 8 GB VRAM spillover + 96% GPU-bound with healthy OS defaults: diagnoses VramPressure, GpuBottleneck & PoorFramePacing despite healthy defaults",
                    string.Format("Vram={0}, GpuBound={1}, Pacing={2}", hasVram, hasGpuBound, hasPacing));
            }

            // E3: Hybrid Intel Desktop + Unvalidated NIC Enums + 0 Games + Process Contention Protection
            // Independent Expert Plan:
            //   1. Refuse cpu.core_parking_ac on Intel Hybrid CPU (Windows Thread Director).
            //   2. Refuse net.adapter_power_saving when Ndi\params\*\enum is NOT validated.
            //   3. Refuse gfx.nvidia_shader_cache_size when 0 games discovered and no stalls measured.
            //   4. ProcessOptimizer protects obs64 & Discord while flagging heavy chrome (1800 MB) as EcoQoS-eligible.
            {
                const string balGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
                const string nicKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0003";
                var cap = new SystemCapabilities
                {
                    MachineFingerprint = "EXPERT-E3-HYBRID-GUARD",
                    FormFactor = FormFactor.Desktop,
                    TotalRamGB = 16.0,
                    AvailableRamGB = 7.0,
                    Cpu = new CpuInfo { Name = "13th Gen Intel(R) Core(TM) i7-13700K", Vendor = "Intel", PhysicalCores = 16, LogicalThreads = 24, IsHybrid = true },
                    Gpus = new List<GpuInfo> { new GpuInfo { Name = "NVIDIA GeForce RTX 4070", Vendor = "NVIDIA", NvidiaDrsPowerMode = 5, NvidiaShaderCacheMB = 0u, NvidiaLowLatencyMode = 1 } },
                    Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", BusType = "NVMe", SizeGB = 1000, FreeGB = 500 } },
                    Networks = new List<NetworkInfo> { new NetworkInfo { Name = "Ethernet", IsEthernet = true, LinkSpeed = "2.5 Gbps", RegistrySubKey = nicKey, EeeValidated = false, RssValidated = false, EeeEnabled = true, RssEnabled = false } },
                    TopMemoryProcesses = new List<ProcessMemoryGroup>
                    {
                        new ProcessMemoryGroup { ProcessName = "chrome", InstanceCount = 14, TotalWorkingSetMB = 1850, CpuPct = 11.4, IsForeground = false },
                        new ProcessMemoryGroup { ProcessName = "brave", InstanceCount = 6, TotalWorkingSetMB = 1400, CpuPct = 0.2, IsForeground = false },
                        new ProcessMemoryGroup { ProcessName = "obs64", InstanceCount = 1, TotalWorkingSetMB = 620, CpuPct = 8.0, IsForeground = false },
                        new ProcessMemoryGroup { ProcessName = "Discord", InstanceCount = 4, TotalWorkingSetMB = 480, CpuPct = 4.5, IsForeground = false }
                    },
                    Os = new OsInfo { ProductName = "Windows 11", BuildNumber = 26100, ActivePowerPlanName = "Balanced", ActivePowerPlanGuid = balGuid, AcCoreParkingMinPct = 10, GameModeEnabled = true }
                };
                var eng = new TrueTunerEngine(new MockProbe { Cap = cap }, new ReadOnlySimulationMutator(), TempState());
                var rep = eng.ScanAndPlan();
                var fixIds = rep.Evaluations.Where(e => e.IsApplicable && !e.AlreadyOptimal).Select(e => e.Meta.Id).ToList();
                var procFindings = ProcessOptimizer.AnalyzeContention(cap);
                bool chromeEco = procFindings.Any(f => f.ProcessName == "chrome" && f.EligibleForEcoQos && !f.IsProtectedUserWorkload);
                bool braveIdleNotThrottled = procFindings.Any(f => f.ProcessName == "brave" && !f.EligibleForEcoQos && f.Role == ProcessContentionRole.IdleBackground);
                bool obsProt = procFindings.Any(f => f.ProcessName == "obs64" && f.IsProtectedUserWorkload && !f.EligibleForEcoQos);
                bool discordProt = procFindings.Any(f => f.ProcessName == "Discord" && f.IsProtectedUserWorkload && !f.EligibleForEcoQos);

                assert(!fixIds.Contains("cpu.core_parking_ac") && !fixIds.Contains("net.adapter_power_saving") &&
                       !fixIds.Contains("gfx.nvidia_shader_cache_size") && chromeEco && braveIdleNotThrottled && obsProt && discordProt,
                    "E3. Hybrid Intel + unvalidated NIC + 0 games + CPU-only EcoQoS: ignores idle RAM-only brave, flags active CPU chrome, protects OBS/Discord",
                    "Fixes=" + string.Join(",", fixIds.ToArray()));
            }

            // E4: Audited Accuracy, Intentional FPS Cap Respect, & Valorant vs UE5 Distinction
            {
                var rules = RuleLibrary.CreateAll();
                var gb = rules.First(r => r.Meta.Id == "debloat.redundant_overlays");
                bool honestGb = gb.Meta.Title.IndexOf("controller", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                gb.Meta.Summary.IndexOf("reduces DXGI", StringComparison.OrdinalIgnoreCase) < 0 &&
                                gb.Meta.WhyItMatters.IndexOf("does not remove DXGI", StringComparison.OrdinalIgnoreCase) >= 0;
                bool allGrouped = rules.All(r => !string.IsNullOrWhiteSpace(r.Meta.OutcomeGroup));

                var gameCap = new SystemCapabilities
                {
                    DiscoveredGameExes = new List<string> { @"C:\Games\VALORANT-Win64-Shipping.exe", @"C:\Games\BlackMythWukong-Win64-Shipping.exe" },
                    Displays = new List<DisplayDeviceInfo> { new DisplayDeviceInfo { Width = 2560, Height = 1440, RefreshHz = 240, IsPrimary = true, VrrSupported = true } }
                };
                var wcs = WorkloadClassifier.Classify(gameCap);
                var val = wcs.FirstOrDefault(w => w.ExecutableName == "VALORANT-Win64-Shipping.exe");
                var ue5 = wcs.FirstOrDefault(w => w.ExecutableName == "BlackMythWukong-Win64-Shipping.exe");
                bool distinguishesGames = val != null && ue5 != null &&
                                          val.EngineClass == "CompetitiveEsports" && val.BottleneckTendency == "CpuSensitive" &&
                                          ue5.EngineClass == "UnrealEngine5" && ue5.BottleneckTendency == "GpuSensitive";

                // Intentional 60 FPS cap (tight 0.25ms stddev) on 240Hz monitor must NOT be flagged as CpuBottleneck!
                var capModel = new SystemIntelligenceModel { Capabilities = gameCap };
                capModel.WorkloadSessions.Add(new WorkloadCaptureSession
                {
                    ProcessName = "eldenring.exe", AvgFps = 60.0, Low1PctFps = 58.5, FrameTimeStdDevMs = 0.25, StallCount33Ms = 0, GpuBoundPct = 42.0, IsValidForComparison = true
                });
                var diags = PerformanceDiagnosisEngine.Diagnose(capModel);
                bool respectsCap = !diags.Any(d => d.Kind == PerformanceProblemKind.CpuBottleneck || d.Kind == PerformanceProblemKind.LowSustainedFps);

                assert(honestGb && allGrouped && distinguishesGames && respectsCap,
                    "E4. Audited accuracy, Valorant vs UE5 distinction, and intentional 60 FPS cap respect verified",
                    string.Format("HonestGb={0}, Grouped={1}, ValVsUE5={2}, CapRespect={3}", honestGb, allGrouped, distinguishesGames, respectsCap));
            }
        }
    }
}
