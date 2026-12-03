using System;
using System.Collections.Generic;
using System.Linq;

namespace Eve.Core
{
    public class CapabilityMaturity
    {
        public bool Researched;
        public bool Implemented;
        public bool UnitTested;
        public bool SimulationTested;
        public bool WindowsIntegrationTested;
        public bool PhysicallyTested;
        public bool PerformanceValidated;

        public string SummaryFlags()
        {
            return string.Format("R:{0} I:{1} U:{2} S:{3} W:{4} P:{5} V:{6}",
                Researched ? "Y" : "-",
                Implemented ? "Y" : "-",
                UnitTested ? "Y" : "-",
                SimulationTested ? "Y" : "-",
                WindowsIntegrationTested ? "Y" : "-",
                PhysicallyTested ? "Y" : "-",
                PerformanceValidated ? "Y" : "-");
        }
    }

    public class ExpectedCapability
    {
        public string CapabilityId;
        public string Name;
        public int StageNumber;
        public string Applicability;
        public string RequiredContext;
        public string RequiredMeasurements;
        public string ResolutionPathway;
        public string SupportedEnvironments;
        public string[] CoveredByRuleIds = new string[0];
        public CapabilityMaturity Maturity = new CapabilityMaturity();
    }

    public class SubsystemCoverageContract
    {
        public int StageNumber;
        public string StageName;
        public List<ExpectedCapability> ExpectedCapabilities = new List<ExpectedCapability>();
    }

    public class StageCoverageReport
    {
        public int StageNumber;
        public string StageName;
        public int ContractTotal;
        public int ImplementedCount;
        public int ExecutedCount;
        public int UnimplementedCount;
        public int UnsupportedCount;
        public string CoverageLabel; // "Fully evaluated", "Partially evaluated (X/Y)", "Not evaluated"
    }

    // Independently maintained subsystem coverage contracts & 7-dimension capability maturity ledger.
    // Subsystem health is ALWAYS measured against these contracts, never merely against currently implemented rules.
    public static class CoverageRegistry
    {
        public static List<SubsystemCoverageContract> GetAllContracts()
        {
            return new List<SubsystemCoverageContract>
            {
                // STAGE 2: Processor & Scheduling
                new SubsystemCoverageContract
                {
                    StageNumber = 2,
                    StageName = "Processor & scheduling",
                    ExpectedCapabilities = new List<ExpectedCapability>
                    {
                        new ExpectedCapability
                        {
                            CapabilityId = "cpu.power_plan_alignment",
                            Name = "Power plan vs. form factor & thermal state",
                            StageNumber = 2,
                            Applicability = "All Windows systems",
                            RequiredContext = "FormFactor, OnBattery, ThermalState, ActivePowerPlan",
                            RequiredMeasurements = "Active power scheme GUID",
                            ResolutionPathway = "Switch to Balanced on laptops/thermally constrained systems",
                            SupportedEnvironments = "Windows 10/11 (AMD, Intel)",
                            CoveredByRuleIds = new[] { "os.power_plan" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "cpu.interrupt_scheduling",
                            Name = "Graphics interrupt scheduling safety",
                            StageNumber = 2,
                            Applicability = "Discrete GPU + non-hybrid >=6-core CPU",
                            RequiredContext = "CPU core topology, Hybrid flag, PCIe display interrupt policy",
                            RequiredMeasurements = "Interrupt Management Affinity Policy registry",
                            ResolutionPathway = "Audit only; never force universal fixed core masks",
                            SupportedEnvironments = "Windows 10/11",
                            CoveredByRuleIds = new[] { "cpu.graphics_scheduling" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "cpu.win11_timer_and_throttling",
                            Name = "Win11 timer resolution & desktop power throttling",
                            StageNumber = 2,
                            Applicability = "Plugged-in desktops on Windows 11 22H2+ (build >= 22621)",
                            RequiredContext = "OS build, FormFactor, OnBattery, PowerThrottlingOff, GlobalTimerResolutionRequests",
                            RequiredMeasurements = "Registry state + workload frame-pacing verification",
                            ResolutionPathway = "Reversible HKLM registry configuration (Admin required)",
                            SupportedEnvironments = "Windows 11 22H2+ desktops",
                            CoveredByRuleIds = new[] { "cpu.timer_and_throttling" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "cpu.core_parking_desktop_ac",
                            Name = "Desktop AC CPU core parking unpark (CPMINCORES)",
                            StageNumber = 2,
                            Applicability = "Plugged-in, non-thermally-constrained desktops",
                            RequiredContext = "FormFactor, OnBattery, ThermalState, ActivePowerPlanGuid, ACSettingIndex",
                            RequiredMeasurements = "Active power scheme CPMINCORES ACSettingIndex",
                            ResolutionPathway = "Reversible HKLM ACSettingIndex=100 (Admin required; refused on laptops/battery/thermal)",
                            SupportedEnvironments = "Windows 10/11 plugged-in desktops",
                            CoveredByRuleIds = new[] { "cpu.core_parking_ac" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = false, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "cpu.sustained_boost_thermal",
                            Name = "CPU sustained boost & package thermal throttling",
                            StageNumber = 2,
                            Applicability = "All Windows systems",
                            RequiredContext = "CPU package temperature, effective clocks, PPT/PL1/PL2 limits",
                            RequiredMeasurements = "Vendor MSR/SMU telemetry under sustained load",
                            ResolutionPathway = "Identify thermal or power throttling; manual cooling/BIOS guidance",
                            SupportedEnvironments = "Not yet implemented (requires safe non-WinRing0 telemetry)",
                            CoveredByRuleIds = new string[0],
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = false }
                        }
                    }
                },

                // STAGE 3: Graphics & Displays
                new SubsystemCoverageContract
                {
                    StageNumber = 3,
                    StageName = "Graphics & displays",
                    ExpectedCapabilities = new List<ExpectedCapability>
                    {
                        new ExpectedCapability
                        {
                            CapabilityId = "gfx.desktop_activity_attribution",
                            Name = "Unnecessary desktop graphics activity attribution",
                            StageNumber = 3,
                            Applicability = "Systems with GPU power telemetry",
                            RequiredContext = "GPU power, util, encoder util, P-state, VRAM clock, per-PID GPU Engine counters, displays, OBS config",
                            RequiredMeasurements = "Multi-sample telemetry + Windows GPU Engine per-PID counters",
                            ResolutionPathway = "Bounded investigation -> attribute cause -> resolve duplicate capture or suboptimal encoder config",
                            SupportedEnvironments = "NVIDIA live + vendor-independent Windows GPU Engine counters",
                            CoveredByRuleIds = new[] { "gfx.unnecessary_activity" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "gfx.cooling_under_load",
                            Name = "GPU cooling efficiency under sustained load",
                            StageNumber = 3,
                            Applicability = "Systems with GPU thermal telemetry",
                            RequiredContext = "GPU temp, fan %, util %, power % of limit, NVML throttle reasons",
                            RequiredMeasurements = "Sustained workload capture (>=70% load)",
                            ResolutionPathway = "Require workload measurement at low load; flag physical maintenance only when confirmed",
                            SupportedEnvironments = "NVIDIA live; AMD ADL P/Invoke (unvalidated on AMD hardware)",
                            CoveredByRuleIds = new[] { "gfx.cooling_efficiency" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "gfx.pcie_link_width",
                            Name = "PCIe link generation & lane width verification",
                            StageNumber = 3,
                            Applicability = "Discrete GPUs",
                            RequiredContext = "PCIe current gen & width",
                            RequiredMeasurements = "NVML/driver PCIe link query",
                            ResolutionPathway = "Alert on narrow link (<=x4) for physical slot/BIOS inspection",
                            SupportedEnvironments = "NVIDIA live; AMD/Intel unsupported",
                            CoveredByRuleIds = new[] { "gfx.pcie_link" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "gfx.display_and_hags",
                            Name = "Display topology & HAGS (WDDM 2.7+) assessment",
                            StageNumber = 3,
                            Applicability = "Windows 10 2004+ / Windows 11",
                            RequiredContext = "Display modes, refresh rates, HwSchMode, active capture/VR",
                            RequiredMeasurements = "EnumDisplaySettings + GraphicsDrivers HwSchMode",
                            ResolutionPathway = "Context-aware assessment; avoid blind HAGS toggling",
                            SupportedEnvironments = "All Windows 10/11 GPUs",
                            CoveredByRuleIds = new[] { "display.capabilities", "gfx.hags_assessment" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "gfx.fse_and_mpo",
                            Name = "Fullscreen Optimizations & DWM Multi-Plane Overlay (MPO) integrity",
                            StageNumber = 3,
                            Applicability = "Windows 10/11 systems with global FSO or MPO registry overrides",
                            RequiredContext = "GameConfigStore FSEBehaviorMode flags, Dwm OverlayTestMode",
                            RequiredMeasurements = "HKCU GameConfigStore & HKLM Dwm registry state",
                            ResolutionPathway = "Reversible restore of Windows default FSO/MPO presentation",
                            SupportedEnvironments = "Windows 10/11",
                            CoveredByRuleIds = new[] { "gfx.fullscreen_optimizations", "gfx.mpo_default" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "gfx.nvidia_driver_power_policy",
                            Name = "NVIDIA NVAPI global driver profile (Power Mode, Shader Cache, Low Latency)",
                            StageNumber = 3,
                            Applicability = "NVIDIA GPUs with NVAPI DRS access",
                            RequiredContext = "NVDRS BaseProfile 0x1057EB71, 0x10834FEE, 0x00A879CF, drive free space, GPU telemetry",
                            RequiredMeasurements = "Live NVAPI DRS settings + pre/post power and workload telemetry",
                            ResolutionPathway = "Bounded reversible NVAPI BaseProfile adjustments (0-UAC) with write-ahead journal",
                            SupportedEnvironments = "Windows 10/11 NVIDIA R470+ (nvapi64.dll)",
                            CoveredByRuleIds = new[] { "gfx.nvidia_global_power_policy", "gfx.nvidia_shader_cache_size", "gfx.nvidia_low_latency_mode" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        }
                    }
                },

                // STAGE 4: Memory & Storage
                new SubsystemCoverageContract
                {
                    StageNumber = 4,
                    StageName = "Memory & storage",
                    ExpectedCapabilities = new List<ExpectedCapability>
                    {
                        new ExpectedCapability
                        {
                            CapabilityId = "storage.ssd_headroom",
                            Name = "SSD free-space headroom (>=15%)",
                            StageNumber = 4,
                            Applicability = "Fixed storage volumes",
                            RequiredContext = "Volume size & free bytes",
                            RequiredMeasurements = "DriveInfo free-space ratio",
                            ResolutionPathway = "Guided cleanup alert; never deletes user files automatically",
                            SupportedEnvironments = "All Windows systems",
                            CoveredByRuleIds = new[] { "storage.headroom" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "mem.pressure_and_hogs",
                            Name = "Memory pressure & background browser/app RAM attribution",
                            StageNumber = 4,
                            Applicability = "All Windows systems",
                            RequiredContext = "Total RAM, Available RAM, top process group working sets",
                            RequiredMeasurements = "GlobalMemoryStatusEx + process working-set aggregation",
                            ResolutionPathway = "Flag only under genuine memory pressure (<25% free or <4 GB free); never blame idle apps when RAM is plentiful",
                            SupportedEnvironments = "All Windows systems",
                            CoveredByRuleIds = new[] { "mem.pressure_and_browsers" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "storage.smart_and_nvme_health",
                            Name = "NVMe SMART wear, thermal & TRIM health",
                            StageNumber = 4,
                            Applicability = "NVMe / SATA SSDs",
                            RequiredContext = "SMART attributes & NVMe temperature",
                            RequiredMeasurements = "Storage reliability counters (Admin WMI MSFT_StorageReliabilityCounter)",
                            ResolutionPathway = "Not yet implemented",
                            SupportedEnvironments = "Requires Admin storage query",
                            CoveredByRuleIds = new string[0],
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "storage.trim_policy",
                            Name = "SSD NTFS TRIM policy (NtfsDisableDeleteNotify)",
                            StageNumber = 4,
                            Applicability = "Systems with SSD storage where TRIM was disabled",
                            RequiredContext = "Fixed drive MediaType, NtfsDisableDeleteNotify",
                            RequiredMeasurements = "HKLM Control\\FileSystem\\NtfsDisableDeleteNotify",
                            ResolutionPathway = "Reversible HKLM restore of TRIM (NtfsDisableDeleteNotify=0)",
                            SupportedEnvironments = "Windows 10/11 (Admin required to change)",
                            CoveredByRuleIds = new[] { "storage.trim_enabler" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        }
                    }
                },

                // STAGE 5: Windows & Background (True Debloater)
                new SubsystemCoverageContract
                {
                    StageNumber = 5,
                    StageName = "Windows & background",
                    ExpectedCapabilities = new List<ExpectedCapability>
                    {
                        new ExpectedCapability
                        {
                            CapabilityId = "win.game_mode",
                            Name = "Windows Game Mode",
                            StageNumber = 5,
                            Applicability = "All Windows 10/11 systems",
                            RequiredContext = "AllowAutoGameMode registry",
                            RequiredMeasurements = "HKCU GameBar registry check",
                            ResolutionPathway = "Automatic reversible HKCU write",
                            SupportedEnvironments = "Windows 10/11",
                            CoveredByRuleIds = new[] { "os.game_mode" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "debloat.game_dvr",
                            Name = "Windows background Game DVR capture overhead",
                            StageNumber = 5,
                            Applicability = "Windows 10/11 systems with Game DVR background recording enabled",
                            RequiredContext = "AppCaptureEnabled, active third-party recorders (OBS/NVIDIA/Medal)",
                            RequiredMeasurements = "HKCU GameDVR registry + active process list",
                            ResolutionPathway = "Reversible HKCU disable of background Game DVR (preserves OBS & manual capture)",
                            SupportedEnvironments = "Windows 10/11",
                            CoveredByRuleIds = new[] { "debloat.game_dvr_capture" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "debloat.duplicate_capture",
                            Name = "Redundant background capture/overlay engines",
                            StageNumber = 5,
                            Applicability = "Systems running >=2 capture/replay engines simultaneously",
                            RequiredContext = "Running processes, GPU encoder utilization",
                            RequiredMeasurements = "Process list + GPU VideoEncode counter",
                            ResolutionPathway = "Guided single-recorder consolidation",
                            SupportedEnvironments = "All Windows systems",
                            CoveredByRuleIds = new[] { "media.duplicate_capture" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "debloat.startup_and_launchers",
                            Name = "Startup clutter, browser background apps & redundant overlays",
                            StageNumber = 5,
                            Applicability = "All Windows systems",
                            RequiredContext = "HKCU/HKLM Run entries, Chromium BackgroundModeEnabled policy, Game Bar & active overlays, RAM pressure",
                            RequiredMeasurements = "Registry Run/Policies/GameBar keys + active process list",
                            ResolutionPathway = "Reversible 0-UAC HKCU startup/policy/overlay disable; preserves security, audio, and driver utilities",
                            SupportedEnvironments = "All Windows systems",
                            CoveredByRuleIds = new[] { "debloat.startup_and_launchers", "debloat.browser_background_mode", "debloat.redundant_overlays" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "win.sysmain_ssd_highram",
                            Name = "SysMain caching vs. >=16 GB RAM + SSD",
                            StageNumber = 5,
                            Applicability = "Desktops with >=16 GB RAM and SSDs (automatically suppressed on <16 GB RAM)",
                            RequiredContext = "TotalRamGB, Drive MediaType, SysMain Start mode",
                            RequiredMeasurements = "Service registry Start value",
                            ResolutionPathway = "Optional reversible service configuration",
                            SupportedEnvironments = "Windows 10/11",
                            CoveredByRuleIds = new[] { "os.sysmain_ssd" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        }
                    }
                },

                // STAGE 6: Network & Peripherals
                new SubsystemCoverageContract
                {
                    StageNumber = 6,
                    StageName = "Network & peripherals",
                    ExpectedCapabilities = new List<ExpectedCapability>
                    {
                        new ExpectedCapability
                        {
                            CapabilityId = "net.interface_and_audio",
                            Name = "Active network link, wired Ethernet EEE/RSS & audio device stack",
                            StageNumber = 6,
                            Applicability = "All Windows systems (EEE/RSS optimization restricted to plugged-in desktop Ethernet)",
                            RequiredContext = "Active NIC type/speed, NIC class *EEE/*RSS keys, audio render devices, Equalizer APO hooks",
                            RequiredMeasurements = "NetworkInterface + HKLM Control\\Class\\{4d36e972-...} adapter parameters",
                            ResolutionPathway = "Reversible wired desktop *EEE=0 / *RSS=1 (Admin); avoids speculative TCP registry hacks",
                            SupportedEnvironments = "All Windows systems (EEE/RSS: wired desktop Ethernet)",
                            CoveredByRuleIds = new[] { "net.adapter_and_audio", "net.adapter_power_saving" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = false, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "net.dpc_and_bufferbloat",
                            Name = "DPC/ISR latency & network bufferbloat measurement",
                            StageNumber = 6,
                            Applicability = "All Windows systems",
                            RequiredContext = "ETW ISR/DPC latency trace + active RTT under load",
                            RequiredMeasurements = "ETW kernel trace (Admin) + controlled ping/throughput probe",
                            ResolutionPathway = "Not yet implemented",
                            SupportedEnvironments = "Planned",
                            CoveredByRuleIds = new string[0],
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = false }
                        }
                    }
                },

                // STAGE 7: Applications & Workloads
                new SubsystemCoverageContract
                {
                    StageNumber = 7,
                    StageName = "Applications & workloads",
                    ExpectedCapabilities = new List<ExpectedCapability>
                    {
                        new ExpectedCapability
                        {
                            CapabilityId = "app.dx_flip_model",
                            Name = "DirectX Flip-Model presentation for discovered games",
                            StageNumber = 7,
                            Applicability = "Windows 10/11 with discovered game executables",
                            RequiredContext = "Discovered game executables, DirectX UserGpuPreferences",
                            RequiredMeasurements = "HKCU UserGpuPreferences registry",
                            ResolutionPathway = "Automatic reversible HKCU per-game & Win11 global windowed-game Flip-Model preference",
                            SupportedEnvironments = "Windows 10/11",
                            CoveredByRuleIds = new[] { "gfx.directx_flip_model", "gfx.windowed_game_optimizations" },
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = true, PhysicallyTested = true, PerformanceValidated = false }
                        },
                        new ExpectedCapability
                        {
                            CapabilityId = "app.presentmon_workload_verify",
                            Name = "On-demand PresentMon empirical workload capture & comparison",
                            StageNumber = 7,
                            Applicability = "Active 3D games/applications with PresentMon available",
                            RequiredContext = "Target exe, resolution, refresh rate, quality context, GPU/CPU telemetry",
                            RequiredMeasurements = "PresentMon CSV (Avg FPS, 1%/0.1% Low FPS, P99, GPU Busy, stalls)",
                            ResolutionPathway = "Compare baseline vs follow-up; detect shader compilation & incomparability",
                            SupportedEnvironments = "Windows 10/11 (Admin ETW required for live PresentMon)",
                            CoveredByRuleIds = new string[0],
                            Maturity = new CapabilityMaturity { Researched = true, Implemented = true, UnitTested = true, SimulationTested = true, WindowsIntegrationTested = false, PhysicallyTested = false, PerformanceValidated = false }
                        }
                    }
                }
            };
        }

        public static StageCoverageReport EvaluateStageCoverage(TriageStageRecord stage)
        {
            var contract = GetAllContracts().FirstOrDefault(c => c.StageNumber == stage.StageNumber);
            if (contract == null)
            {
                return new StageCoverageReport
                {
                    StageNumber = stage.StageNumber,
                    StageName = stage.Name,
                    ContractTotal = stage.Checks.Count,
                    ImplementedCount = stage.Checks.Count,
                    ExecutedCount = stage.ExecutedCheckCount,
                    CoverageLabel = "Complete"
                };
            }

            int total = contract.ExpectedCapabilities.Count;
            int impl = contract.ExpectedCapabilities.Count(c => c.Maturity.Implemented);
            int unimpl = total - impl;
            int executed = stage.ExecutedCheckCount;
            int unsupported = stage.Checks.Count(c => c.Outcome == CheckOutcome.Unsupported);

            string label;
            if (executed == 0)
                label = string.Format("{0}/{1} capabilities implemented · not yet evaluated here", impl, total);
            else if (unimpl > 0)
                label = string.Format("{0}/{1} capabilities implemented · {2} checked on this PC", impl, total, executed);
            else if (unsupported > 0)
                label = string.Format("{0}/{1} capabilities implemented · {2} active check(s), {3} unsupported on this hardware", impl, total, executed, unsupported);
            else
                label = string.Format("{0}/{1} capabilities implemented · all {2} checked on this PC", impl, total, executed);

            return new StageCoverageReport
            {
                StageNumber = stage.StageNumber,
                StageName = stage.Name,
                ContractTotal = total,
                ImplementedCount = impl,
                ExecutedCount = executed,
                UnimplementedCount = unimpl,
                UnsupportedCount = unsupported,
                CoverageLabel = label
            };
        }
    }
}
