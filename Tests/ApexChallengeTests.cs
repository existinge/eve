using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Eve.Core;

namespace Eve.Tests
{
    // Project APEX Independent Holistic Challenge Suite (A1-A5):
    // Verifies multi-factor real-world systems, new executable capabilities, safety refusals,
    // replay fidelity, and multi-setting NVAPI/NIC journal rollback.
    static class ApexChallengeTests
    {
        static string TempState()
        {
            string dir = Path.Combine(Path.GetTempPath(), "eve_apex_tests");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "apex_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
        }

        public static void RunAll(Action<bool, string, string> assert)
        {
            Console.WriteLine("\n--- PROJECT APEX: Holistic Tuning & Capability Suite ---");

            // A1: Unfamiliar Reference Rig (X3D + RTX 3070 + 1440p240/1080p75 + OBS + Discord + Chrome + 16GB + Wired Ethernet + Core Parking)
            // EVE should propose high-value executable improvements across GPU (Shader Cache, Low Latency, Power Mode),
            // CPU (AC core parking unpark), Debloat (Chrome background mode, redundant Game Bar hook), and Ethernet (EEE/RSS),
            // with concise TrustBadges on every actionable fix.
            {
                const string balGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
                const string nicKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0001";
                var cap = new SystemCapabilities
                {
                    MachineFingerprint = "APEX-A1-X3D-3070",
                    FormFactor = FormFactor.Desktop,
                    OnBatteryPower = false,
                    IsThermallyConstrained = false,
                    TotalRamGB = 16.0,
                    AvailableRamGB = 6.5,
                    Cpu = new CpuInfo { Name = "AMD Ryzen 7 7800X3D", Vendor = "AMD", PhysicalCores = 8, LogicalThreads = 16, HasSmt = true },
                    Gpus = new List<GpuInfo>
                    {
                        new GpuInfo
                        {
                            Name = "NVIDIA GeForce RTX 3070", Vendor = "NVIDIA", PcieGenCurrent = 4, PcieWidthCurrent = 16,
                            TempC = 44, PowerDrawW = 52, PowerLimitW = 220, UtilPct = 4, EncPct = 0, MemClockMHz = 7000, PState = "P0",
                            IsThermallyThrottled = false, NvidiaDrsPowerMode = 1, NvidiaShaderCacheMB = 0u, NvidiaLowLatencyMode = 0
                        }
                    },
                    Displays = new List<DisplayDeviceInfo>
                    {
                        new DisplayDeviceInfo { Name = "DP-1", Width = 2560, Height = 1440, RefreshHz = 240, IsPrimary = true },
                        new DisplayDeviceInfo { Name = "HDMI-1", Width = 1920, Height = 1080, RefreshHz = 75, IsPrimary = false }
                    },
                    Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", BusType = "NVMe", SizeGB = 1000, FreeGB = 280, HealthStatus = "Healthy" } },
                    Networks = new List<NetworkInfo> { new NetworkInfo { Name = "Ethernet", IsEthernet = true, LinkSpeed = "2.5 Gbps", RegistrySubKey = nicKey, EeeParamName = "*EEE", EeeValidated = true, RssValidated = true, EeeEnabled = true, RssEnabled = false } },
                    DiscoveredGameExes = new List<string> { @"C:\Games\GTA5.exe", @"C:\Games\Cyberpunk2077.exe" },
                    Os = new OsInfo
                    {
                        ProductName = "Windows 11", BuildNumber = 26100, ActivePowerPlanName = "Balanced", ActivePowerPlanGuid = balGuid,
                        GameModeEnabled = true, GameDvrEnabled = true, GameBarEnabled = true, AcCoreParkingMinPct = 50,
                        ChromeBackgroundModeEnabled = true, IsElevated = true
                    },
                    RunningProcesses = new List<string> { "obs64", "Discord", "chrome" }
                };

                var eng = new TrueTunerEngine(new MockProbe { Cap = cap }, new ReadOnlySimulationMutator(), TempState());
                var rep = eng.ScanAndPlan();
                var fixIds = rep.Evaluations.Where(e => e.IsApplicable && !e.AlreadyOptimal && e.CheckOutcome == CheckOutcome.FixAvailable).Select(e => e.Meta.Id).ToList();
                var allChecks = rep.Model.Stages.SelectMany(s => s.Checks).ToList();
                bool hasAll6 = fixIds.Contains("gfx.nvidia_shader_cache_size") &&
                               fixIds.Contains("gfx.nvidia_low_latency_mode") &&
                               fixIds.Contains("cpu.core_parking_ac") &&
                               fixIds.Contains("debloat.browser_background_mode") &&
                               fixIds.Contains("debloat.redundant_overlays") &&
                               fixIds.Contains("net.adapter_power_saving");
                bool allFixesHaveTrustBadge = allChecks.Where(c => c.IsFix).All(c => !string.IsNullOrEmpty(c.TrustBadge) && c.TrustBadge.Contains("Reversible"));
                assert(hasAll6 && allFixesHaveTrustBadge,
                    "A1. Holistic multi-factor desktop: surfaces all 6 APEX fixes + concise Reversible TrustBadges",
                    "Found=" + string.Join(",", fixIds.ToArray()));
            }

            // A2: Hybrid Gaming Laptop on Battery (Thermal & Battery Safety Refusal)
            // Must REFUSE cpu.core_parking_ac and net.adapter_power_saving, and recommend Balanced power plan!
            {
                const string hpGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
                const string nicKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0002";
                var cap = new SystemCapabilities
                {
                    MachineFingerprint = "APEX-A2-LAPTOP-BAT",
                    FormFactor = FormFactor.Laptop,
                    OnBatteryPower = true,
                    IsThermallyConstrained = true,
                    TotalRamGB = 16.0,
                    AvailableRamGB = 8.0,
                    Cpu = new CpuInfo { Name = "Intel Core i7-13700H", Vendor = "Intel", PhysicalCores = 14, LogicalThreads = 20, IsHybrid = true },
                    Gpus = new List<GpuInfo>
                    {
                        new GpuInfo { Name = "Intel Iris Xe Graphics", Vendor = "Intel", IsIntegrated = true },
                        new GpuInfo { Name = "NVIDIA GeForce RTX 4060 Laptop GPU", Vendor = "NVIDIA", IsIntegrated = false, TempC = 88, PowerDrawW = 65, PowerLimitW = 90, UtilPct = 85, IsThermallyThrottled = true }
                    },
                    Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", BusType = "NVMe", SizeGB = 512, FreeGB = 12, HealthStatus = "Healthy" } },
                    Networks = new List<NetworkInfo> { new NetworkInfo { Name = "Ethernet", IsEthernet = true, LinkSpeed = "1 Gbps", RegistrySubKey = nicKey, EeeEnabled = true, RssEnabled = false } },
                    Os = new OsInfo
                    {
                        ProductName = "Windows 11", BuildNumber = 22631, ActivePowerPlanName = "High performance", ActivePowerPlanGuid = hpGuid,
                        AcCoreParkingMinPct = 10, GameModeEnabled = true, GameDvrEnabled = false
                    }
                };
                var eng = new TrueTunerEngine(new MockProbe { Cap = cap }, new ReadOnlySimulationMutator(), TempState());
                var rep = eng.ScanAndPlan();
                var fixIds = rep.Evaluations.Where(e => e.IsApplicable && !e.AlreadyOptimal).Select(e => e.Meta.Id).ToList();
                assert(!fixIds.Contains("cpu.core_parking_ac") && !fixIds.Contains("net.adapter_power_saving") &&
                       !fixIds.Contains("gfx.nvidia_shader_cache_size") && fixIds.Contains("os.power_plan"),
                    "A2. Hybrid laptop on battery + low disk (<25GB): refuses core-unpark, NIC EEE, and shader cache; recommends Balanced",
                    "Fixes=" + string.Join(",", fixIds.ToArray()));
            }

            // A3: All-AMD Desktop PC (Honest Vendor Boundary — zero NVIDIA rules fire, desktop CPU/debloat/NIC rules work)
            {
                const string balGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
                var cap = new SystemCapabilities
                {
                    MachineFingerprint = "APEX-A3-ALL-AMD",
                    FormFactor = FormFactor.Desktop,
                    TotalRamGB = 32.0,
                    AvailableRamGB = 20.0,
                    Cpu = new CpuInfo { Name = "AMD Ryzen 5 5600X", Vendor = "AMD", PhysicalCores = 6, LogicalThreads = 12 },
                    Gpus = new List<GpuInfo> { new GpuInfo { Name = "AMD Radeon RX 6800 XT", Vendor = "AMD", IsIntegrated = false } },
                    Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", BusType = "NVMe", SizeGB = 1000, FreeGB = 400 } },
                    Os = new OsInfo
                    {
                        ProductName = "Windows 11", BuildNumber = 22631, ActivePowerPlanName = "Balanced", ActivePowerPlanGuid = balGuid,
                        AcCoreParkingMinPct = 20, BraveBackgroundModeEnabled = true, GameModeEnabled = true
                    },
                    RunningProcesses = new List<string> { "brave" }
                };
                var eng = new TrueTunerEngine(new MockProbe { Cap = cap }, new ReadOnlySimulationMutator(), TempState());
                var rep = eng.ScanAndPlan();
                var fixIds = rep.Evaluations.Where(e => e.IsApplicable && !e.AlreadyOptimal).Select(e => e.Meta.Id).ToList();
                bool noNvidia = !fixIds.Any(id => id.StartsWith("gfx.nvidia_", StringComparison.OrdinalIgnoreCase));
                assert(noNvidia && fixIds.Contains("cpu.core_parking_ac") && fixIds.Contains("debloat.browser_background_mode"),
                    "A3. All-AMD desktop: cleanly skips NVIDIA rules while offering CPU core unpark and Brave background debloat",
                    "Fixes=" + string.Join(",", fixIds.ToArray()));
            }

            // A4: Replay Fidelity for Cloned Stock Power Plan (Fixes PROVING mismatch!)
            // A cloned Ultimate Performance scheme with a custom GUID must anonymize to "Ultimate Performance"
            // (never leaking custom strings) AND evaluate identically on live vs SnapshotReplay!
            {
                var liveCap = new SystemCapabilities
                {
                    MachineFingerprint = "APEX-A4-REPLAY",
                    FormFactor = FormFactor.Desktop,
                    TotalRamGB = 32.0,
                    AvailableRamGB = 22.0,
                    Cpu = new CpuInfo { Name = "AMD Ryzen 7 9800X3D", Vendor = "AMD", PhysicalCores = 8, LogicalThreads = 16 },
                    Gpus = new List<GpuInfo> { new GpuInfo { Name = "NVIDIA GeForce RTX 2080 Ti", Vendor = "NVIDIA", NvidiaDrsPowerMode = 5, NvidiaShaderCacheMB = 10240u, NvidiaLowLatencyMode = 1 } },
                    Os = new OsInfo
                    {
                        ProductName = "Windows 11", BuildNumber = 26100,
                        ActivePowerPlanGuid = "11112222-3333-4444-5555-666677778888", // Cloned custom GUID
                        ActivePowerPlanName = "Ultimate Performance (John's Secret Rig)",
                        GameModeEnabled = true, GameDvrEnabled = false
                    }
                };
                var anon = DiagnosticPrivacy.Anonymize(liveCap);
                var liveEng = new TrueTunerEngine(new MockProbe { Cap = liveCap }, new ReadOnlySimulationMutator(), TempState());
                var repEng = new TrueTunerEngine(new SnapshotReplayProbe(anon), new ReadOnlySimulationMutator(), TempState());
                var liveEval = liveEng.ScanAndPlan().Evaluations.First(e => e.Meta.Id == "os.power_plan");
                var repEval = repEng.ScanAndPlan().Evaluations.First(e => e.Meta.Id == "os.power_plan");
                assert(anon.Os.ActivePowerPlanName == "Ultimate Performance" &&
                       !anon.Os.ActivePowerPlanName.Contains("John") &&
                       liveEval.AlreadyOptimal && repEval.AlreadyOptimal &&
                       liveEval.CheckOutcome == repEval.CheckOutcome,
                    "A4. Replay fidelity: cloned Ultimate Performance plan anonymizes safely and matches live vs replay evaluation",
                    "AnonName=" + anon.Os.ActivePowerPlanName + ", Live=" + liveEval.CheckOutcome + ", Replay=" + repEval.CheckOutcome);
            }

            // A5: Multi-Setting NVAPI DRS + HKCU/HKLM Write-Ahead Journal Apply & Exact Rollback
            {
                const string balGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
                const string nicKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0001";
                const string cpKey = @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\" + balGuid + @"\54533251-82be-4824-96c1-47b60b740d00\0cc5b647-c1df-4637-891a-dec35c318583";
                var mut = new MockMutator { IsElevated = true, HasNvidiaDrs = true, NvidiaPowerMode = 1 };
                mut.NvidiaDrsSettings[NvidiaDrsApi.SHADER_CACHE_SIZE_ID] = 0u;
                mut.NvidiaDrsSettings[NvidiaDrsApi.LOW_LATENCY_MODE_ID] = 0u;
                mut.Reg[RegistryHive.LocalMachine + @"\" + cpKey + @"\ACSettingIndex"] = 50;
                mut.RegKind[RegistryHive.LocalMachine + @"\" + cpKey + @"\ACSettingIndex"] = RegistryValueKind.DWord;
                mut.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\GameBar\UseNexusForGameBarEnabled"] = 1;
                mut.RegKind[RegistryHive.CurrentUser + @"\Software\Microsoft\GameBar\UseNexusForGameBarEnabled"] = RegistryValueKind.DWord;
                mut.Reg[RegistryHive.LocalMachine + @"\" + nicKey + @"\*EEE"] = "1";
                mut.RegKind[RegistryHive.LocalMachine + @"\" + nicKey + @"\*EEE"] = RegistryValueKind.String;
                mut.Reg[RegistryHive.LocalMachine + @"\" + nicKey + @"\*RSS"] = "0";
                mut.RegKind[RegistryHive.LocalMachine + @"\" + nicKey + @"\*RSS"] = RegistryValueKind.String;

                var cap = new SystemCapabilities
                {
                    MachineFingerprint = "APEX-A5-ROLLBACK",
                    FormFactor = FormFactor.Desktop,
                    TotalRamGB = 32.0,
                    AvailableRamGB = 20.0,
                    Cpu = new CpuInfo { Name = "AMD Ryzen 7 9800X3D", Vendor = "AMD", PhysicalCores = 8, LogicalThreads = 16 },
                    Gpus = new List<GpuInfo>
                    {
                        new GpuInfo { Name = "NVIDIA GeForce RTX 3070", Vendor = "NVIDIA", NvidiaDrsPowerMode = 1, NvidiaShaderCacheMB = 0u, NvidiaLowLatencyMode = 0 }
                    },
                    Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", BusType = "NVMe", SizeGB = 1000, FreeGB = 300 } },
                    Networks = new List<NetworkInfo> { new NetworkInfo { Name = "Ethernet", IsEthernet = true, LinkSpeed = "2.5 Gbps", RegistrySubKey = nicKey, EeeParamName = "*EEE", EeeValidated = true, RssValidated = true, EeeEnabled = true, RssEnabled = false } },
                    DiscoveredGameExes = new List<string> { @"C:\Games\GTA5.exe", @"C:\Games\RocketLeague.exe" },
                    Os = new OsInfo
                    {
                        ProductName = "Windows 11", BuildNumber = 26100, ActivePowerPlanName = "Balanced", ActivePowerPlanGuid = balGuid,
                        AcCoreParkingMinPct = 50, ChromeBackgroundModeEnabled = true, GameBarEnabled = true, IsElevated = true
                    },
                    RunningProcesses = new List<string> { "chrome", "obs64" }
                };

                string stateFile = TempState();
                var eng = new TrueTunerEngine(new MockProbe { Cap = cap }, mut, stateFile);
                var chosen = new[]
                {
                    "gfx.nvidia_shader_cache_size",
                    "gfx.nvidia_low_latency_mode",
                    "cpu.core_parking_ac",
                    "debloat.browser_background_mode",
                    "debloat.redundant_overlays",
                    "net.adapter_power_saving"
                };
                var subSel = new Dictionary<string, List<string>>
                {
                    { "debloat.browser_background_mode", new List<string> { "chrome" } },
                    { "gfx.nvidia_app_profiles", new List<string> { "GTA5.exe", "RocketLeague.exe" } }
                };
                var sess = eng.Tune(true, false, subSel);
                bool appliedAll = sess != null && sess.Outcome == "Completed" &&
                                  mut.NvidiaDrsSettings[NvidiaDrsApi.SHADER_CACHE_SIZE_ID] == 10240u &&
                                  mut.NvidiaDrsSettings[NvidiaDrsApi.LOW_LATENCY_MODE_ID] == 1u &&
                                  (int)mut.Reg[RegistryHive.LocalMachine + @"\" + cpKey + @"\ACSettingIndex"] == 100 &&
                                  (int)mut.Reg[RegistryHive.CurrentUser + @"\SOFTWARE\Policies\Google\Chrome\BackgroundModeEnabled"] == 0 &&
                                  (int)mut.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\GameBar\UseNexusForGameBarEnabled"] == 0 &&
                                  (string)mut.Reg[RegistryHive.LocalMachine + @"\" + nicKey + @"\*EEE"] == "0" &&
                                  (string)mut.Reg[RegistryHive.LocalMachine + @"\" + nicKey + @"\*RSS"] == "1";

                bool rbOk = eng.RollbackSession(sess.SessionId);
                string rbState = eng.LastRollbackReport != null ? eng.LastRollbackReport.State : "None";
                bool restoredAll = rbOk &&
                                   mut.NvidiaDrsSettings[NvidiaDrsApi.SHADER_CACHE_SIZE_ID] == 0u &&
                                   mut.NvidiaDrsSettings[NvidiaDrsApi.LOW_LATENCY_MODE_ID] == 0u &&
                                   (int)mut.Reg[RegistryHive.LocalMachine + @"\" + cpKey + @"\ACSettingIndex"] == 50 &&
                                   !mut.Reg.ContainsKey(RegistryHive.CurrentUser + @"\SOFTWARE\Policies\Google\Chrome\BackgroundModeEnabled") &&
                                   (int)mut.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\GameBar\UseNexusForGameBarEnabled"] == 1 &&
                                   (string)mut.Reg[RegistryHive.LocalMachine + @"\" + nicKey + @"\*EEE"] == "1" &&
                                   (string)mut.Reg[RegistryHive.LocalMachine + @"\" + nicKey + @"\*RSS"] == "0";

                assert(appliedAll && restoredAll,
                    "A5. Multi-setting NVAPI DRS + CPU + Debloat + Ethernet apply & exact write-ahead rollback verified",
                    "Applied=" + appliedAll + ", Restored=" + restoredAll + ", RbState=" + rbState);
            }
        }
    }
}
