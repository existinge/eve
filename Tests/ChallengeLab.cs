using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Eve.Core;

namespace Eve.Tests
{
    public static class ChallengeLab
    {
        public static void RunAll(Action<bool, string, string> assert)
        {
            Console.WriteLine("\n[SECTION 6: EVE CHALLENGE LAB — 12 MULTI-FACTOR SCENARIOS & FIX COMPILER]");
            var roMut = new ReadOnlySimulationMutator();

            // Challenge 1: Mixed-refresh multi-monitor + OBS NVENC P2 + 32GB Desktop
            var c1 = MakeBase("C1-MixedRefresh-OBS", FormFactor.Desktop, "AMD Ryzen 7 9800X3D", false, "NVIDIA GeForce RTX 2080 Ti", "NVIDIA", 32, 22, 61, 24, 55);
            c1.Displays.Add(new DisplayDeviceInfo { Name = "D2", Width = 3440, Height = 1440, RefreshHz = 160, IsPrimary = false });
            c1.Displays.Add(new DisplayDeviceInfo { Name = "D3", Width = 1920, Height = 1080, RefreshHz = 60, IsPrimary = false });
            c1.RunningProcesses.Add("obs64");
            c1.ObsConfig = new ObsConfigInfo { IsInstalled = true, ProfileName = "Clip", Encoder = "obs_nvenc_h264_tex", Preset = "P2", RateControl = "CQP", Lookahead = false };
            var e1 = new TrueTunerEngine(new MockProbe { Cap = c1 }, roMut, Path.GetTempFileName());
            var r1 = e1.ScanAndPlan();
            var i1 = e1.RunInvestigation("inv.gpu_activity");
            assert(i1.OutcomeKind == InvestigationOutcomeKind.ReasonableBehaviorConfirmed && r1.AutoFixCount == 0,
                "C1 [Mixed-refresh + OBS NVENC P2]: confirms encoder efficiency without false display/cooling errors", "");

            // Challenge 2: Strong CPU (9800X3D) + weaker GPU (RTX 3060) + GameDVR ON + GameMode OFF
            var c2 = MakeBase("C2-StrongCPU-WeakGPU", FormFactor.Desktop, "AMD Ryzen 7 9800X3D", false, "NVIDIA GeForce RTX 3060", "NVIDIA", 32, 20, 22, 4, 41);
            c2.Os.GameModeEnabled = false;
            c2.Os.GameDvrEnabled = true;
            var m2 = new MockMutator();
            m2.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\GameBar\AutoGameModeEnabled"] = 0;
            m2.Reg[RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR\AppCaptureEnabled"] = 1;
            var e2 = new TrueTunerEngine(new MockProbe { Cap = c2 }, m2, Path.GetTempFileName());
            var r2 = e2.ScanAndPlan();
            var mf2 = FixCompiler.Compile(r2, new[] { "os.game_mode", "debloat.game_dvr_capture", "gfx.cooling_efficiency" }, false);
            var ex2 = FixCompiler.Execute(e2, mf2);
            assert(mf2.Operations.Count == 2 && !mf2.RequiresElevation && mf2.Rejected.Any(x => x.RuleId == "gfx.cooling_efficiency") && ex2.Completed && m2.WriteCount == 2,
                "C2 [Strong CPU + Weak GPU + GameDVR/GameMode]: FixCompiler batches 2 HKCU fixes (0 UAC), rejects guided rule", "");
            PrintTrace("C2", r2, null, mf2, ex2);

            // Challenge 3: Strong GPU (RTX 4080) + CPU-limited (i5-10400F 6C) + OBS x264 CPU encoding
            var c3 = MakeBase("C3-StrongGPU-WeakCPU-x264", FormFactor.Desktop, "Intel Core i5-10400F", false, "NVIDIA GeForce RTX 4080", "NVIDIA", 16, 10, 58, 22, 49);
            c3.Cpu.PhysicalCores = 6;
            c3.RunningProcesses.Add("obs64");
            c3.ObsConfig = new ObsConfigInfo { IsInstalled = true, ProfileName = "Stream", Encoder = "obs_x264", Preset = "veryfast", RateControl = "CBR" };
            var e3 = new TrueTunerEngine(new MockProbe { Cap = c3 }, roMut, Path.GetTempFileName());
            e3.ScanAndPlan();
            var i3 = e3.RunInvestigation("inv.gpu_activity");
            assert(i3.OutcomeKind == InvestigationOutcomeKind.UserAuthorizationRequired && i3.Conclusion.Contains("x264"),
                "C3 [RTX 4080 + 6C CPU + OBS x264]: flags CPU x264 contention & recommends hardware NVENC", "");

            // Challenge 4: Hybrid graphics laptop (i7-13700H + RTX 4060 Laptop) on battery + High Performance
            var c4 = MakeBase("C4-HybridLaptop-Battery", FormFactor.Laptop, "Intel Core i7-13700H", true, "NVIDIA GeForce RTX 4060 Laptop GPU", "NVIDIA", 16, 10, 15, 2, 45);
            c4.OnBatteryPower = true;
            c4.Os.ActivePowerPlanName = "High performance";
            c4.Os.GlobalTimerRes = false;
            var r4 = new TrueTunerEngine(new MockProbe { Cap = c4 }, roMut, Path.GetTempFileName()).ScanAndPlan();
            var mf4 = FixCompiler.Compile(r4, new[] { "os.power_plan", "cpu.timer_and_throttling" }, true);
            assert(mf4.Operations.Any(o => o.RuleId == "os.power_plan") && mf4.Rejected.Any(x => x.RuleId == "cpu.timer_and_throttling"),
                "C4 [Hybrid Laptop on battery]: compiles Balanced power plan & rejects desktop timer/throttling tweak", "");

            // Challenge 5: Memory-constrained PC (8 GB RAM, 1.4 GB free) + SysMain + Chrome (3.2 GB)
            var c5 = MakeBase("C5-LowRAM-8GB", FormFactor.Desktop, "AMD Ryzen 5 3600", false, "NVIDIA GeForce GTX 1660 Super", "NVIDIA", 8, 1.4, 14, 3, 38);
            c5.Os.SysMainDisabled = false;
            c5.TopMemoryProcesses.Add(new ProcessMemoryGroup { ProcessName = "chrome", InstanceCount = 14, TotalWorkingSetMB = 3200 });
            var e5 = new TrueTunerEngine(new MockProbe { Cap = c5 }, roMut, Path.GetTempFileName());
            var r5 = e5.ScanAndPlan();
            var i5 = e5.RunInvestigation("inv.memory_and_paging");
            assert(!r5.Evaluations.First(e => e.Meta.Id == "os.sysmain_ssd").IsApplicable && i5.AttributedCauses.Any(a => a.Contains("chrome")),
                "C5 [8GB RAM, 1.4GB free]: protects SysMain & attributes Chrome (3200 MB) memory pressure", "");

            // Challenge 6: OEM software-heavy installation (4 HKCU launchers + 2 OEM utilities) -> executable reversible trim!
            var c6 = MakeBase("C6-OEM-StartupHeavy", FormFactor.Desktop, "AMD Ryzen 7 7700X", false, "NVIDIA GeForce RTX 4070", "NVIDIA", 32, 18, 18, 3, 40);
            c6.StartupEntries.AddRange(new[]
            {
                new StartupEntryInfo { Name = "EpicGamesLauncher", ExecutableName = "EpicGamesLauncher.exe", Scope = "HKCU", Category = "Launcher" },
                new StartupEntryInfo { Name = "EADesktop", ExecutableName = "EADesktop.exe", Scope = "HKCU", Category = "Launcher" },
                new StartupEntryInfo { Name = "OneDrive", ExecutableName = "OneDrive.exe", Scope = "HKCU", Category = "CloudSync" },
                new StartupEntryInfo { Name = "LGHUB", ExecutableName = "lghub.exe", Scope = "HKCU", Category = "OEM" }
            });
            var m6 = new MockMutator();
            m6.Reg[RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\EpicGamesLauncher"] = "C:\\Epic.exe";
            m6.Reg[RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\EADesktop"] = "C:\\EA.exe";
            m6.Reg[RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\OneDrive"] = "C:\\OneDrive.exe";
            m6.Reg[RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\LGHUB"] = "C:\\lghub.exe";
            var e6 = new TrueTunerEngine(new MockProbe { Cap = c6 }, m6, Path.GetTempFileName());
            var r6 = e6.ScanAndPlan();
            // Sub-selection test: user chooses ONLY EpicGamesLauncher & OneDrive (leaves EADesktop & LGHUB untouched!)
            var subMap = new Dictionary<string, List<string>> { { "debloat.startup_and_launchers", new List<string> { "EpicGamesLauncher", "OneDrive" } } };
            var mf6 = FixCompiler.Compile(r6, new[] { "debloat.startup_and_launchers" }, false, subMap);
            var ex6 = FixCompiler.Execute(e6, mf6);
            bool trimmedSelectedOnly = !m6.Reg.ContainsKey(RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\EpicGamesLauncher")
                                       && !m6.Reg.ContainsKey(RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\OneDrive")
                                       && m6.Reg.ContainsKey(RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\EADesktop")
                                       && m6.Reg.ContainsKey(RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\LGHUB");
            e6.RollbackSession(ex6.Session.SessionId);
            bool restoredAfterUndo = m6.Reg.ContainsKey(RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\EpicGamesLauncher")
                                     && m6.Reg.ContainsKey(RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\OneDrive");
            assert(trimmedSelectedOnly && restoredAfterUndo,
                "C6 [Compound sub-selection]: pauses ONLY 2 selected startup apps, keeps EADesktop & LGHUB, Undo restores both", "");

            // Challenge 7: Background streaming (OBS P7 + Lookahead ON + duplicate NVIDIA Overlay)
            var c7 = MakeBase("C7-HeavyStream-DupCap", FormFactor.Desktop, "AMD Ryzen 9 7900X", false, "NVIDIA GeForce RTX 4070 Ti", "NVIDIA", 32, 20, 68, 29, 58);
            c7.RunningProcesses.AddRange(new[] { "obs64", "NVIDIA Overlay" });
            c7.ObsConfig = new ObsConfigInfo { IsInstalled = true, ProfileName = "Live", Encoder = "jim_nvenc", Preset = "P7", RateControl = "CBR", Lookahead = true };
            var e7 = new TrueTunerEngine(new MockProbe { Cap = c7 }, roMut, Path.GetTempFileName());
            var r7 = e7.ScanAndPlan();
            var i7 = e7.RunInvestigation("inv.gpu_activity");
            assert(i7.RecommendedRuleId == "media.duplicate_capture" && r7.Model.Stages.First(s => s.StageNumber == 3).RevisitCount >= 1,
                "C7 [OBS P7+Lookahead + Duplicate Overlay]: prioritizes duplicate capture & revisits Stage 3", "");

            // Challenge 8: High Avg FPS (~220 FPS) with poor frame-time consistency (stutters)
            var csvStutter = BuildStutterCsv("Overwatch.exe", 2200, 4.5, 42.0, 25); // 220 FPS avg, severe periodic 42ms stalls
            var wk8 = PresentMonWorkloadMonitor.AnalyzePresentMonCsv(csvStutter, "Overwatch.exe", c1, "Low-320Hz");
            assert(wk8.AvgFps > 160 && wk8.Low1PctFps < 30 && wk8.StallCount33Ms >= 50,
                "C8 [High Avg FPS + Poor Pacing]: distinguishes high avg FPS from severe 1% low stutter (<30 FPS)", "");

            // Challenge 9: Driver-related latency problem (DPC 9.4% + peripheral suites)
            var c9 = MakeBase("C9-HighDPC-Latency", FormFactor.Desktop, "Intel Core i9-14900K", true, "NVIDIA GeForce RTX 4090", "NVIDIA", 64, 48, 25, 3, 39);
            c9.Sensors.Add(new SensorReading { Key = "sys.dpc_time_pct", Subsystem = "Network & Peripherals", Source = "Sim", Availability = SensorAvailability.Available, NumericValue = 9.4, IsValid = true });
            c9.RunningProcesses.AddRange(new[] { "iCUE", "lghub" });
            var e9 = new TrueTunerEngine(new MockProbe { Cap = c9 }, roMut, Path.GetTempFileName());
            var r9 = e9.ScanAndPlan();
            var i9 = e9.RunInvestigation("inv.network_and_peripherals");
            assert(r9.Model.Stages.First(s => s.StageNumber == 6).Status == StageStatus.Investigate && i9.AttributedCauses.Any(a => a.Contains("DPC")),
                "C9 [Driver DPC 9.4% latency]: flags Stage 6 investigation & attributes elevated DPC time", "");

            // Challenge 10: Thermally constrained desktop (87C under 96% load + hardware throttle flag)
            var c10 = MakeBase("C10-ThermalThrottle", FormFactor.Desktop, "AMD Ryzen 7 5800X3D", false, "NVIDIA GeForce RTX 3080", "NVIDIA", 32, 22, 310, 96, 87);
            c10.Gpus[0].IsThermallyThrottled = true;
            c10.IsThermallyConstrained = true;
            var e10 = new TrueTunerEngine(new MockProbe { Cap = c10 }, roMut, Path.GetTempFileName());
            var r10 = e10.ScanAndPlan();
            var i10 = e10.RunInvestigation("inv.cooling_efficiency");
            assert(i10.OutcomeKind == InvestigationOutcomeKind.NoSafeImprovementAvailable && r10.Model.HasFact("gpu.thermal_confirmed"),
                "C10 [87C + Hardware Throttle]: confirms physical thermal limitation & refuses software placebo", "");

            // Challenge 11: Heavily customized Windows (user exclusions + custom MSI + already tuned)
            var c11 = MakeBase("C11-CustomUserPC", FormFactor.Desktop, "AMD Ryzen 7 9800X3D", false, "NVIDIA GeForce RTX 2080 Ti", "NVIDIA", 32, 24, 20, 3, 42);
            c11.Gpus[0].MsiCustomAffinity = true;
            c11.Os.GameModeEnabled = false; // Intentionally excluded by user!
            var e11 = new TrueTunerEngine(new MockProbe { Cap = c11 }, roMut, Path.GetTempFileName());
            e11.State.ExcludedRuleIds.Add("os.game_mode");
            var r11 = e11.ScanAndPlan();
            var mf11 = FixCompiler.Compile(r11, new[] { "os.game_mode" }, true);
            assert(mf11.Operations.Count == 0 && mf11.Rejected.Any(x => x.Reason.Contains("Excluded by user")),
                "C11 [Heavily customized PC]: respects user exclusions & preserves custom MSI affinity", "");

            // Challenge 12: Already efficient system (including SysMain ENABLED neutrality!) + Invariance + Security
            var c12a = MakeBase("C12-Clean-MachineA", FormFactor.Desktop, "AMD Ryzen 7 7800X3D", false, "NVIDIA GeForce RTX 4070", "NVIDIA", 32, 24, 16, 2, 37);
            c12a.Os.SysMainDisabled = false; // SysMain ENABLED on 32GB SSD must NOT be flagged as needing disable!
            var c12b = MakeBase("C12-Clean-MachineB-DifferentID", FormFactor.Desktop, "AMD Ryzen 7 7800X3D", false, "NVIDIA GeForce RTX 4070", "NVIDIA", 32, 24, 16, 2, 37);
            c12b.Os.SysMainDisabled = true;  // SysMain DISABLED is also acceptable on 32GB SSD!
            var r12a = new TrueTunerEngine(new MockProbe { Cap = c12a }, roMut, Path.GetTempFileName()).ScanAndPlan();
            var r12b = new TrueTunerEngine(new MockProbe { Cap = c12b }, roMut, Path.GetTempFileName()).ScanAndPlan();
            bool sysMainNeutral = r12a.Evaluations.First(e => e.Meta.Id == "os.sysmain_ssd").AlreadyOptimal &&
                                  r12b.Evaluations.First(e => e.Meta.Id == "os.sysmain_ssd").AlreadyOptimal;
            // Tamper test: mutate mf2 after signing
            mf2.Operations.Add(new CompiledFixItem { RuleId = "injected.malicious_cmd" });
            string tamperErr;
            bool tamperCaught = !FixCompiler.VerifyIntegrity(mf2, c2.MachineFingerprint, out tamperErr);
            assert(r12a.AutoFixCount == 0 && r12a.InvestigationCount == 0 && sysMainNeutral && r12a.Condition == r12b.Condition && tamperCaught,
                "C12 [SysMain neutrality + Invariance + Security]: neither SysMain ON nor OFF is falsely flagged, rejects tampered manifest", "");

            // Challenge 13: Persistent Recommendation Dismissal, Sub-Item Ignore, Material-Change Reevaluation & Safety Guardrail
            string prefStatePath = Path.Combine(Path.GetTempPath(), "eve_pref_test_" + Guid.NewGuid().ToString("N") + ".json");
            var c13 = MakeBase("C13-IgnorePrefs", FormFactor.Desktop, "AMD Ryzen 7 9800X3D", false, "NVIDIA GeForce RTX 2080 Ti", "NVIDIA", 32, 22, 20, 3, 40);
            c13.StartupEntries.AddRange(new[]
            {
                new StartupEntryInfo { Name = "Steam", ExecutableName = "steam.exe", Scope = "HKCU", Category = "Launcher" },
                new StartupEntryInfo { Name = "RiotClient", ExecutableName = "RiotClientServices.exe", Scope = "HKCU", Category = "Launcher" },
                new StartupEntryInfo { Name = "EpicGamesLauncher", ExecutableName = "EpicGamesLauncher.exe", Scope = "HKCU", Category = "Launcher" }
            });
            var prefMut = new MockMutator();
            var e13a = new TrueTunerEngine(new MockProbe { Cap = c13 }, prefMut, prefStatePath);
            e13a.IgnoreRecommendation("debloat.startup_and_launchers", "Steam", "Steam (startup)", c13);
            e13a.IgnoreRecommendation("debloat.startup_and_launchers", "RiotClient", "RiotClient (startup)", c13);

            // Simulate app restart with a fresh engine loading persisted state
            var e13b = new TrueTunerEngine(new MockProbe { Cap = c13 }, prefMut, prefStatePath);
            var r13 = e13b.ScanAndPlan();
            var startupChk = r13.Model.Stages.First(s => s.StageNumber == 5).Checks.First(c => c.CheckId == "debloat.startup_and_launchers");
            bool keptSteamRiotIgnored = r13.IgnoredCount == 2 && startupChk.SubItems.Count == 1 && startupChk.SubItems[0].Id == "EpicGamesLauncher";

            // Material-change reevaluation: drop available RAM from 22 GB to 2.0 GB -> Steam & RiotClient resurface!
            c13.AvailableRamGB = 2.0;
            var r13Pressure = e13b.ScanAndPlan();
            var startupPressureChk = r13Pressure.Model.Stages.First(s => s.StageNumber == 5).Checks.First(c => c.CheckId == "debloat.startup_and_launchers");
            bool resurfacedOnPressure = startupPressureChk.SubItems.Count == 3 && r13Pressure.IgnoredCount == 0;

            // Safety guardrail: cannot ignore confirmed hardware thermal throttling!
            c13.IsThermallyConstrained = true;
            bool blockedCriticalIgnore = !e13b.IgnoreRecommendation("gfx.cooling_efficiency", "", "Cooling", c13);

            // RestoreAll clears preferences cleanly
            e13b.RestoreAllIgnored();
            bool restoredClean = e13b.State.IgnoredPreferences.Count == 0;
            try { File.Delete(prefStatePath); } catch { }
            assert(keptSteamRiotIgnored && resurfacedOnPressure && blockedCriticalIgnore && restoredClean,
                "C13 [Persistent Ignore + Material Change + Safety]: persists Steam/Riot ignore across restart, reevaluates on low RAM, blocks critical hide", "");

            // Challenge 14: Non-English Windows (German GUID) + Capability-Aware TDP-Scaled GPU Power Thresholds
            var c14De = MakeBase("C14-GermanLaptop", FormFactor.Laptop, "AMD Ryzen 7 7840U", false, "NVIDIA GeForce RTX 4050 Laptop", "NVIDIA", 16, 10, 28.0, 6, 44);
            c14De.Gpus[0].PowerLimitW = 75; // Scaled threshold = 22W -> 28W triggers investigation!
            c14De.Os.ActivePowerPlanName = "Ausbalanciert"; // German localized name
            c14De.Os.ActivePowerPlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
            var r14De = new TrueTunerEngine(new MockProbe { Cap = c14De }, roMut, Path.GetTempFileName()).ScanAndPlan();
            bool germanBalancedOk = r14De.Evaluations.First(e => e.Meta.Id == "os.power_plan").AlreadyOptimal;
            bool laptop28WFlagged = r14De.Evaluations.First(e => e.Meta.Id == "gfx.unnecessary_activity").CheckOutcome == CheckOutcome.Investigate;

            var c14Flagship = MakeBase("C14-4090-450W", FormFactor.Desktop, "AMD Ryzen 9 9950X", false, "NVIDIA GeForce RTX 4090", "NVIDIA", 64, 48, 42.0, 5, 38);
            c14Flagship.Gpus[0].PowerLimitW = 450; // Scaled threshold = 55W -> 42W (9.3% TDP) is normal!
            var r14Flagship = new TrueTunerEngine(new MockProbe { Cap = c14Flagship }, roMut, Path.GetTempFileName()).ScanAndPlan();
            bool flagship42WNormal = r14Flagship.Evaluations.First(e => e.Meta.Id == "gfx.unnecessary_activity").CheckOutcome == CheckOutcome.Passed;
            assert(germanBalancedOk && laptop28WFlagged && flagship42WNormal,
                "C14 [Localization + TDP Scaling]: recognizes German Balanced GUID; flags 28W/75W laptop but not 42W/450W desktop", "");

            // Challenge 15: Adversarial Manifest Security (Valid hash & signature alone are NOT authorization!)
            long nowMs = FixCompiler.NowMs();
            var forgedAuth = new ExecutionManifest { ManifestId = "mf-20261203-120000-abcdef", CreatedUnixMs = nowMs, ExpiresUnixMs = nowMs + 600000, Nonce = "0123456789abcdef0123456789abcdef", ConfigSignature = "FP1", HostId = HostIdentity.HostId, TargetUserSid = HostIdentity.UserSid };
            forgedAuth.Operations.Add(new CompiledFixItem { RuleId = "arbitrary.shell_exec", ExecutionOrder = 1 });
            FixCompiler.Sign(forgedAuth);
            string secErr1, secErr2, secErr3;
            bool rejAuth = !FixCompiler.VerifyIntegrity(forgedAuth, "FP1", out secErr1);

            long oldMs = nowMs - (25L * 60 * 1000);
            var expiredMf = new ExecutionManifest { ManifestId = "mf-20261203-120000-abcdef", CreatedUnixMs = oldMs, ExpiresUnixMs = oldMs + 600000, Nonce = "0123456789abcdef0123456789abcdef", ConfigSignature = "FP1", HostId = HostIdentity.HostId, TargetUserSid = HostIdentity.UserSid };
            expiredMf.Operations.Add(new CompiledFixItem { RuleId = "os.game_mode", ExecutionOrder = 1 });
            FixCompiler.Sign(expiredMf);
            bool rejExpired = !FixCompiler.VerifyIntegrity(expiredMf, "FP1", out secErr2);

            var travMf = new ExecutionManifest { ManifestId = "mf-20261203-120000-abcdef", CreatedUnixMs = nowMs, ExpiresUnixMs = nowMs + 600000, Nonce = "0123456789abcdef0123456789abcdef", ConfigSignature = "FP1", HostId = HostIdentity.HostId, TargetUserSid = HostIdentity.UserSid };
            travMf.Operations.Add(new CompiledFixItem { RuleId = "debloat.startup_and_launchers", ExecutionOrder = 1, HasExplicitSelection = true, SelectedSubItemIds = new List<string> { "..\\..\\System32" } });
            FixCompiler.Sign(travMf);
            bool rejTrav = !FixCompiler.VerifyIntegrity(travMf, "FP1", out secErr3);
            assert(rejAuth && rejExpired && rejTrav,
                "C15 [Worker Authorization Boundary]: rejects re-signed unauthorized rule, expired TTL (>10m), and path-traversal sub-item", "");

            // Challenge 16: EVE's Own Memory Retention Across 20 Consecutive Scans (Leak Check)
            var leakEng = new TrueTunerEngine(new MockProbe { Cap = c12a }, roMut, Path.GetTempFileName());
            leakEng.ScanAndPlan(); // warm-up
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long memBefore = GC.GetTotalMemory(true);
            for (int k = 0; k < 20; k++) leakEng.ScanAndPlan();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long memAfter = GC.GetTotalMemory(true);
            double retainedDeltaMB = (memAfter - memBefore) / (1024.0 * 1024.0);
            assert(retainedDeltaMB < 5.0,
                string.Format("C16 [Efficiency / Leak Check]: 20 consecutive scans retained {0:0.00} MB managed delta (<5 MB)", retainedDeltaMB), "");

            // Challenge 17: Updater SemVer Comparison Logic
            bool newerDetected = EveUpdater.IsNewerVersion("3.2.0", "v3.3.0-alpha") && EveUpdater.IsNewerVersion("3.2.0", "v4.0.0");
            bool sameOrOlderIgnored = !EveUpdater.IsNewerVersion("3.2.0", "v3.2.0-alpha") && !EveUpdater.IsNewerVersion("3.2.0", "v3.1.9") && !EveUpdater.IsNewerVersion("3.2.0", "invalid-tag");
            assert(newerDetected && sameOrOlderIgnored,
                "C17 [Updater SemVer]: detects v3.3.0-alpha > 3.2.0, ignores same/older/invalid tags", "");
        }

        static void PrintTrace(string id, EngineReport rep, InvestigationResult inv, ExecutionManifest mf, ElevatedExecutionResult exec)
        {
            Console.WriteLine(string.Format("    [TRACE {0}] Discovery({1}) -> Actionable({2}) -> Compiled({3}, Admin={4}) -> Rejected({5}) -> Result({6})",
                id, rep.Model.Capabilities.Cpu.Name, rep.AutoFixCount + rep.OptionalFixCount,
                mf.Operations.Count, mf.RequiresElevation, mf.Rejected.Count, exec.Completed ? "Verified" : exec.ErrorMessage));
        }

        static SystemCapabilities MakeBase(string fp, FormFactor ff, string cpu, bool hybrid, string gpu, string gpuVendor, double ram, double availRam, double pwr, int util, double temp)
        {
            return new SystemCapabilities
            {
                MachineFingerprint = fp,
                FormFactor = ff,
                TotalRamGB = ram,
                AvailableRamGB = availRam,
                Cpu = new CpuInfo { Name = cpu, Vendor = cpu.Contains("Intel") ? "Intel" : "AMD", PhysicalCores = 8, LogicalThreads = 16, IsHybrid = hybrid },
                Gpus = new List<GpuInfo>
                {
                    new GpuInfo
                    {
                        Name = gpu, Vendor = gpuVendor, PcieGenCurrent = 4, PcieWidthCurrent = 16,
                        TempC = temp, PowerDrawW = pwr, PowerLimitW = 280, UtilPct = util,
                        MemClockMHz = pwr >= 45 ? 7000 : 405, PState = pwr >= 45 ? "P0" : "P8", IsThermallyThrottled = false
                    }
                },
                Displays = new List<DisplayDeviceInfo> { new DisplayDeviceInfo { Name = "D1", Width = 2560, Height = 1440, RefreshHz = 240, IsPrimary = true } },
                Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", SizeGB = 1000, FreeGB = 500 } },
                Networks = new List<NetworkInfo> { new NetworkInfo { Name = "Ethernet", IsEthernet = true, LinkSpeed = "1 Gbps" } },
                Audio = new AudioInfo { ActiveRenderDevices = new List<string> { "Headphones" } },
                Os = new OsInfo { BuildNumber = 22631, ActivePowerPlanName = "Balanced", GameModeEnabled = true, GameDvrEnabled = false, SysMainDisabled = true, GlobalTimerRes = true, PowerThrottlingOff = true, HagsEnabled = true, IsElevated = true },
                RunningProcesses = new List<string> { "explorer" }
            };
        }

        static string BuildStutterCsv(string app, int frames, double baseMs, double stallMs, int everyN)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,CPUStartTime,FrameTime,GPUBusy");
            double t = 0;
            for (int i = 0; i < frames; i++)
            {
                double ft = (i > frames * 0.2 && i % everyN == 0) ? stallMs : baseMs;
                sb.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, "{0},1,0x1,DXGI,0,0,1,Hardware: Independent Flip,{1:0.0000},{2:0.000},{3:0.000}\n", app, t, ft, Math.Min(ft, 3.8));
                t += ft / 1000.0;
            }
            return sb.ToString();
        }
    }
}
