using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace Eve.Core
{
    public static class RuleLibrary
    {
        public static List<IOptimizationRule> CreateAll()
        {
            return new List<IOptimizationRule>
            {
                new PowerPlanSuitabilityRule(),
                new GraphicsSchedulingRule(),
                new Win11TimerAndThrottlingRule(),
                new GpuUnnecessaryActivityRule(),
                new CoolingEfficiencyRule(),
                new PcieLinkVerificationRule(),
                new DisplayCapabilitiesRule(),
                new HagsAssessmentRule(),
                new StorageHeadroomRule(),
                new StorageTrimRule(),
                new MemoryPressureAndBrowsersRule(),
                new WindowsGameModeRule(),
                new GameDvrCaptureDebloatRule(),
                new BackgroundServicesRule(),
                new DuplicateCaptureOverlayRule(),
                new StartupAndLaunchersDebloatRule(),
                new NetworkAndAudioCheckRule(),
                new FullscreenOptimizationsRule(),
                new MpoRestorationRule(),
                new DirectXFlipModelRule(),
                new WindowedGameOptimizationsRule()
            };
        }
    }

    // STAGE 2: Processor & Power Plan (Hardware-adaptive, GUID-first for non-English Windows universality!)
    public class PowerPlanSuitabilityRule : IOptimizationRule
    {
        const string BalancedGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
        const string HighPerfGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
        const string UltimateGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61";
        public RuleMetadata Meta { get; private set; }
        public PowerPlanSuitabilityRule()
        {
            Meta = new RuleMetadata
            {
                Id = "os.power_plan",
                StageNumber = 2,
                Domain = "Processor & Scheduling",
                OutcomeGroup = "Better power efficiency",
                Title = "Align Windows power plan with your hardware",
                VerifiedConditionTitle = "Power plan matches your hardware",
                Summary = "Uses Balanced on laptops or thermally constrained systems to preserve boost headroom and battery, while allowing high-responsiveness plans on plugged-in desktops.",
                WhyItMatters = "Forcing aggressive power plans on laptops or hot systems wastes power and triggers thermal throttling.",
                TechnicalDetail = "Evaluates active power scheme against form factor (Desktop vs Laptop), battery state, and thermal telemetry.",
                ExpectedBenefit = "Matches processor boost behavior to actual electrical and thermal constraints.",
                Tradeoff = "Minimal; fully reversible.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                ExecutionTier = 20,
                DependsOnFacts = new[] { "sys.form_factor" }
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = "Applicable on all Windows systems.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            var cap = model.Capabilities;
            string cur = cap.Os.ActivePowerPlanName ?? "Unknown";
            string guid = (cap.Os.ActivePowerPlanGuid ?? "").Trim('{', '}');
            // Check language-invariant stock Power Scheme GUIDs AND friendly name (covers cloned custom GUIDs like duplicated Ultimate Performance)
            bool isBal = guid.Equals(BalancedGuid, StringComparison.OrdinalIgnoreCase)
                         || cur.IndexOf("Balanced", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isPerf = guid.Equals(HighPerfGuid, StringComparison.OrdinalIgnoreCase)
                          || guid.Equals(UltimateGuid, StringComparison.OrdinalIgnoreCase)
                          || cur.IndexOf("High", StringComparison.OrdinalIgnoreCase) >= 0
                          || cur.IndexOf("Ultimate", StringComparison.OrdinalIgnoreCase) >= 0;
            bool needBalanced = cap.FormFactor == FormFactor.Laptop || cap.OnBatteryPower || cap.IsThermallyConstrained;
            bool opt = needBalanced ? isBal : (isBal || isPerf);

            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = true,
                ApplicabilityReason = "Checked power plan against hardware form factor.",
                AlreadyOptimal = opt,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = cur,
                PlannedActionSummary = opt ? "Power plan matches your system" : "Switch to Balanced to reduce heat and idle power draw"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            string err;
            bool ok = mutator.SetPowerPlan(BalancedGuid, dryRun, out err);
            res.Success = ok;
            res.Message = ok ? (dryRun ? "[Dry-Run] Would switch to Balanced power plan." : "Switched to Balanced power plan.") : ("Failed: " + err);
            res.Verification = ok && !dryRun ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.NotRun;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            if (after == null) return VerificationOutcome.InsufficientEvidence;
            string guid = (after.Os.ActivePowerPlanGuid ?? "").Trim('{', '}');
            string name = after.Os.ActivePowerPlanName ?? "";
            bool isBal = guid.Equals(BalancedGuid, StringComparison.OrdinalIgnoreCase) ||
                         (string.IsNullOrEmpty(guid) && name.IndexOf("Balanced", StringComparison.OrdinalIgnoreCase) >= 0);
            return isBal ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 2: Graphics Scheduling (Never forces fixed core masks!)
    public class GraphicsSchedulingRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public GraphicsSchedulingRule()
        {
            Meta = new RuleMetadata
            {
                Id = "cpu.graphics_scheduling",
                StageNumber = 2,
                Domain = "Processor & Scheduling",
                OutcomeGroup = "Improved stability",
                Title = "Graphics scheduling",
                Summary = "Reports whether graphics interrupts are Windows-managed or pinned to a custom core. EVE never forces fixed core masks automatically.",
                WhyItMatters = "Fixed core affinity can cause regressions on hybrid or low-core CPUs and may reset on driver updates.",
                TechnicalDetail = "Inspects PCI Display device Interrupt Management Affinity Policy.",
                ExpectedBenefit = "Hardware-dependent; no universal automatic improvement.",
                Tradeoff = "No automatic changes.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Medium,
                Evidence = EvidenceQuality.HardwareDependent,
                RequiresAdmin = true,
                RequiresRestart = true,
                DependsOnFacts = new[] { "cpu.hybrid", "gpu.vendor" }
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var cap = model.Capabilities;
            if (cap.PrimaryGpu == null || cap.PrimaryGpu.IsIntegrated || cap.Cpu.IsHybrid || cap.Cpu.PhysicalCores < 6)
            {
                reason = "Windows-managed scheduling is recommended on integrated, hybrid, or <6-core processors.";
                return false;
            }
            reason = "Discrete GPU paired with multi-core desktop processor.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var g = model.Capabilities.PrimaryGpu;
            string cur = (g != null && g.MsiCustomAffinity == true) ? "Custom core affinity" : "Windows-managed";
            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = app,
                ApplicabilityReason = reason,
                AlreadyOptimal = true,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = cur,
                PlannedActionSummary = "No verified automatic change required"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Windows-managed scheduling preserved." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return VerificationOutcome.NoMeaningfulDifference;
        }
    }

    // STAGE 3: Unnecessary Graphics Activity (Observation -> Active Investigation, never premature conclusion)
    public class GpuUnnecessaryActivityRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public GpuUnnecessaryActivityRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.unnecessary_activity",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Better power efficiency",
                Title = "Unnecessary graphics activity",
                Summary = "Your graphics card is drawing elevated power outside of a game. EVE can investigate whether your displays, background applications or driver settings are contributing.",
                WhyItMatters = "Unattributed background GPU activity raises temperatures, fan noise, and power draw before you even launch a game.",
                TechnicalDetail = "Checks desktop GPU power draw (>=38W outside full 3D load) and launches a multi-sample P-state, memory clock, encoder, and per-process GPU Engine investigation.",
                ExpectedBenefit = "Identifies the exact cause of elevated desktop GPU power before suggesting any change.",
                Tradeoff = "Non-disruptive investigation · No automatic changes.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                InvestigationId = "inv.gpu_activity",
                DependsOnFacts = new[] { "gpu.power_w" }
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var g = model.Capabilities.PrimaryGpu;
            if (g == null || !g.PowerDrawW.HasValue)
            {
                reason = "Live GPU power sensor unavailable (" + (g != null ? g.Vendor : "Unknown") + ").";
                return false;
            }
            reason = "Live GPU power telemetry available.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var g = model.Capabilities.PrimaryGpu;
            if (!app)
            {
                return new RuleEvaluation
                {
                    Meta = Meta,
                    IsApplicable = false,
                    ApplicabilityReason = reason,
                    AlreadyOptimal = true,
                    CheckOutcome = CheckOutcome.Unsupported,
                    CurrentStateSummary = "Power sensor unavailable",
                    PlannedActionSummary = "Cannot assess without live GPU power telemetry"
                };
            }

            double thresholdW = EveCortex.GetElevatedDesktopPowerThresholdW(g, model.Capabilities.FormFactor);
            bool elevated = g.PowerDrawW.Value >= thresholdW && (!g.UtilPct.HasValue || g.UtilPct.Value < 65);
            string badge = g.UtilPct.HasValue
                ? string.Format("{0:0} W · {1}% utilization", g.PowerDrawW.Value, g.UtilPct.Value)
                : string.Format("{0:0} W", g.PowerDrawW.Value);

            bool investigated = model.HasFact("inv.gpu_activity.completed");
            string actionSummary = !elevated
                ? "Desktop graphics power draw is normal"
                : (investigated ? model.GetFact("inv.gpu_activity.conclusion") : "Investigate displays, background GPU processes, and driver power settings");

            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = true,
                ApplicabilityReason = reason,
                AlreadyOptimal = !elevated,
                CheckOutcome = elevated ? CheckOutcome.Investigate : CheckOutcome.Passed,
                MetricBadge = badge,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = badge,
                PlannedActionSummary = actionSummary
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Requires active investigation before any change." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            var b = before.PrimaryGpu; var a = after.PrimaryGpu;
            if (b != null && a != null && b.PowerDrawW.HasValue && a.PowerDrawW.HasValue && a.PowerDrawW.Value < b.PowerDrawW.Value - 8.0)
                return VerificationOutcome.ImprovementVerified;
            return VerificationOutcome.InsufficientEvidence;
        }
    }

    // STAGE 3: Cooling Efficiency (Never diagnoses a cooling problem from light desktop temperature alone!)
    public class CoolingEfficiencyRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public CoolingEfficiencyRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.cooling_efficiency",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Improved stability",
                Title = "Cooling efficiency",
                Summary = "EVE needs a sustained workload measurement to determine whether temperatures are limiting performance.",
                WhyItMatters = "Light desktop temperatures cannot prove a cooling defect; sustained load telemetry and throttle flags are required.",
                TechnicalDetail = "Evaluates GPU temperature and NVML thermal throttle flags under sustained load (>=70% utilization or >=70% power limit).",
                ExpectedBenefit = "Distinguishes healthy cooling from genuine thermal throttling.",
                Tradeoff = "Manual hardware maintenance if thermal throttling is confirmed.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                InvestigationId = "inv.cooling_efficiency",
                DependsOnFacts = new[] { "gpu.temp_c" }
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var g = model.Capabilities.PrimaryGpu;
            if (g == null || !g.TempC.HasValue)
            {
                reason = "GPU thermal sensor unavailable (" + (g != null ? g.Vendor : "Unknown") + ").";
                return false;
            }
            reason = "GPU thermal sensor available.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var g = model.Capabilities.PrimaryGpu;
            if (!app)
            {
                return new RuleEvaluation
                {
                    Meta = Meta,
                    IsApplicable = false,
                    ApplicabilityReason = reason,
                    AlreadyOptimal = true,
                    CheckOutcome = CheckOutcome.Unsupported,
                    CurrentStateSummary = "Thermal sensor unavailable",
                    PlannedActionSummary = "Cannot assess cooling without thermal telemetry"
                };
            }

            bool underLoad = (g.UtilPct.HasValue && g.UtilPct.Value >= 70) ||
                             (g.PowerDrawW.HasValue && g.PowerLimitW.HasValue && g.PowerLimitW.Value > 0 && (g.PowerDrawW.Value / g.PowerLimitW.Value) >= 0.70);
            bool confirmedHot = g.IsThermallyThrottled == true || model.Capabilities.IsThermallyConstrained || (underLoad && g.TempC.Value >= 83.0);

            if (confirmedHot)
            {
                return new RuleEvaluation
                {
                    Meta = Meta,
                    IsApplicable = true,
                    ApplicabilityReason = reason,
                    AlreadyOptimal = false,
                    CheckOutcome = CheckOutcome.Investigate,
                    MetricBadge = string.Format("{0:0.0} C (thermal limit)", g.TempC.Value),
                    ExcludedByUser = excludedByUser,
                    CurrentStateSummary = string.Format("{0:0.0} C under load / throttling", g.TempC.Value),
                    PlannedActionSummary = "Physical cooling limitation confirmed — inspect airflow, dust, or thermal paste"
                };
            }

            if (!underLoad)
            {
                return new RuleEvaluation
                {
                    Meta = Meta,
                    IsApplicable = true,
                    ApplicabilityReason = reason,
                    AlreadyOptimal = true,
                    CheckOutcome = CheckOutcome.MeasurementNeeded,
                    MetricBadge = "Additional measurement required",
                    ExcludedByUser = excludedByUser,
                    CurrentStateSummary = string.Format("{0:0.0} C at light load ({1}%)", g.TempC.Value, g.UtilPct.HasValue ? g.UtilPct.Value.ToString() : "?"),
                    PlannedActionSummary = "Capture a sustained gaming/compute workload to verify thermal headroom"
                };
            }

            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = true,
                ApplicabilityReason = reason,
                AlreadyOptimal = true,
                CheckOutcome = CheckOutcome.Passed,
                MetricBadge = string.Format("{0:0.0} C under load", g.TempC.Value),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = string.Format("{0:0.0} C under sustained load (no throttling)", g.TempC.Value),
                PlannedActionSummary = "Cooling efficiency verified under load"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Hardware cooling requires physical maintenance or workload measurement." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            var b = before.PrimaryGpu; var a = after.PrimaryGpu;
            if (b != null && a != null && b.TempC.HasValue && a.TempC.HasValue && a.TempC.Value <= b.TempC.Value - 4.0)
                return VerificationOutcome.ImprovementVerified;
            return VerificationOutcome.InsufficientEvidence;
        }
    }

    // STAGE 3: PCIe Link Verification
    public class PcieLinkVerificationRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public PcieLinkVerificationRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.pcie_link",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Improved stability",
                Title = "PCIe connection verified",
                Summary = "Verifies that the primary graphics card negotiated a healthy PCIe bus width.",
                WhyItMatters = "A GPU running at x1 or x4 due to a loose slot or bifurcation bottleneck severely limits frame pacing.",
                TechnicalDetail = "Reads current PCIe link generation and lane width.",
                ExpectedBenefit = "Confirms full host-to-GPU bus bandwidth.",
                Tradeoff = "Read-only hardware verification.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var g = model.Capabilities.PrimaryGpu;
            if (g == null || g.IsIntegrated || g.PcieGenCurrent <= 0 || g.PcieWidthCurrent <= 0)
            {
                reason = "PCIe link telemetry unavailable on this GPU/provider.";
                return false;
            }
            reason = "Discrete GPU PCIe link detected.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var g = model.Capabilities.PrimaryGpu;
            if (!app)
            {
                return new RuleEvaluation
                {
                    Meta = Meta, IsApplicable = false, ApplicabilityReason = reason, AlreadyOptimal = true,
                    CheckOutcome = CheckOutcome.Unsupported, CurrentStateSummary = "Unavailable", PlannedActionSummary = "Not supported"
                };
            }
            bool healthy = g.PcieWidthCurrent >= 8;
            string link = string.Format("PCIe {0}.0 x{1}", g.PcieGenCurrent, g.PcieWidthCurrent);
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = true, ApplicabilityReason = reason, AlreadyOptimal = healthy,
                CheckOutcome = healthy ? CheckOutcome.Passed : CheckOutcome.Investigate,
                MetricBadge = link,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = link,
                PlannedActionSummary = healthy ? "Full PCIe lane width active" : "Narrow PCIe link (" + link + ") — verify motherboard slot & BIOS lane allocation"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Hardware link verification only." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after) { return VerificationOutcome.ConfigVerifiedPerformanceUnmeasured; }
    }

    // STAGE 3: Display Capabilities Detection (Mixed refresh rates are NOT treated as an automatic problem!)
    public class DisplayCapabilitiesRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public DisplayCapabilitiesRule()
        {
            Meta = new RuleMetadata
            {
                Id = "display.capabilities",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Smoother gaming",
                Title = "Display capabilities detected",
                Summary = "Records connected display resolutions and refresh rates as shared context for graphics power and frame-pacing investigations.",
                WhyItMatters = "Multi-monitor high-refresh setups are valid configurations; they are only flagged if linked to a verified power or frame-pacing issue.",
                TechnicalDetail = "Enumerates active display resolutions, refresh rates, and primary display assignment.",
                ExpectedBenefit = "Provides accurate display context without false warnings.",
                Tradeoff = "No automatic changes.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = model.Capabilities.Displays.Count > 0 ? "Active displays enumerated." : "No display information available.";
            return model.Capabilities.Displays.Count > 0;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            var prim = model.Capabilities.Displays.FirstOrDefault(d => d.IsPrimary) ?? model.Capabilities.Displays.FirstOrDefault();
            string cur = prim != null
                ? string.Format("{0}x{1} @ {2} Hz ({3} display{4})", prim.Width, prim.Height, prim.RefreshHz, model.Capabilities.Displays.Count, model.Capabilities.Displays.Count == 1 ? "" : "s")
                : "Unknown";
            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = prim != null,
                ApplicabilityReason = "Enumerated active display modes.",
                AlreadyOptimal = true,
                CheckOutcome = prim != null ? CheckOutcome.Passed : CheckOutcome.Unsupported,
                MetricBadge = prim != null ? (prim.RefreshHz + " Hz primary") : "",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = cur,
                PlannedActionSummary = "Display topology recorded"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Informational display check." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after) { return VerificationOutcome.ConfigVerifiedPerformanceUnmeasured; }
    }

    // STAGE 4: Memory & Storage Headroom
    public class StorageHeadroomRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public StorageHeadroomRule()
        {
            Meta = new RuleMetadata
            {
                Id = "storage.headroom",
                StageNumber = 4,
                Domain = "Memory & Storage",
                OutcomeGroup = "Improved stability",
                Title = "Preserve SSD free-space headroom",
                VerifiedConditionTitle = "SSD free space is healthy",
                Summary = "Solid-state drives slow down and struggle with shader caching when free space drops below 15%.",
                WhyItMatters = "Low free space increases asset-streaming stutter and reduces drive longevity.",
                TechnicalDetail = "Checks fixed volume free space percentage.",
                ExpectedBenefit = "Consistent asset streaming and shader cache writes.",
                Tradeoff = "Manual cleanup — EVE never deletes personal files automatically.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = model.Capabilities.Drives.Count > 0 ? "Fixed storage volumes detected." : "No fixed volumes detected.";
            return model.Capabilities.Drives.Count > 0;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            var tight = model.Capabilities.Drives.Where(d => d.SizeGB > 0 && (d.FreeGB / d.SizeGB) < 0.15).ToList();
            bool opt = tight.Count == 0;
            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = model.Capabilities.Drives.Count > 0,
                ApplicabilityReason = "Checked fixed volumes.",
                AlreadyOptimal = opt,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = opt ? "Healthy free space" : ("Low space on " + string.Join(", ", tight.Select(d => d.DriveLetter + ":\\"))),
                PlannedActionSummary = opt ? "No change needed" : "Free up space on low-headroom drives"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Manual cleanup only." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return Evaluate(new SystemIntelligenceModel { Capabilities = after }, false).AlreadyOptimal ? VerificationOutcome.ImprovementVerified : VerificationOutcome.InsufficientEvidence;
        }
    }

    // STAGE 5: Windows Game Mode (Automatic, reversible)
    public class WindowsGameModeRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public WindowsGameModeRule()
        {
            Meta = new RuleMetadata
            {
                Id = "os.game_mode",
                StageNumber = 5,
                Domain = "Windows & Background",
                OutcomeGroup = "Smoother gaming",
                Title = "Enable Windows Game Mode",
                VerifiedConditionTitle = "Windows Game Mode is active",
                Summary = "Prevents Windows Update restarts and background notifications from interrupting active full-screen workloads.",
                WhyItMatters = "Reduces unexpected background interruptions with zero visual or quality tradeoff.",
                TechnicalDetail = "Sets HKCU\\Software\\Microsoft\\GameBar\\AllowAutoGameMode = 1 (DWORD).",
                ExpectedBenefit = "Fewer background interruptions during demanding workloads.",
                Tradeoff = "None.",
                Class = InterventionClass.Automatic,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 25
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = "Applicable on Windows 10/11.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            bool opt = model.Capabilities.Os.GameModeEnabled == true;
            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = true,
                ApplicabilityReason = "Checked Windows Game Mode.",
                AlreadyOptimal = opt,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = opt ? "Enabled" : (model.Capabilities.Os.GameModeEnabled == false ? "Disabled" : "Windows default"),
                PlannedActionSummary = opt ? "No change needed" : "Enable Windows Game Mode"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (model.Capabilities.Os.GameModeEnabled == true) { res.Success = true; res.Skipped = true; res.Message = "Already enabled."; return res; }
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", 1, RegistryValueKind.DWord, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would enable Windows Game Mode." : "Enabled Windows Game Mode.";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return after.Os.GameModeEnabled == true ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.InsufficientEvidence;
        }
    }

    // STAGE 5: Contextual SysMain Appropriateness (NEVER treats "disabled" as inherently optimized!)
    public class BackgroundServicesRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public BackgroundServicesRule()
        {
            Meta = new RuleMetadata
            {
                Id = "os.sysmain_ssd",
                StageNumber = 5,
                Domain = "Windows & Background",
                OutcomeGroup = "Lower background usage",
                Title = "Verify Windows prefetching (SysMain)",
                VerifiedConditionTitle = "Windows prefetching (SysMain) is appropriate for your system",
                Summary = "Evaluates whether Windows SysMain preloading matches your memory and storage. Disabling SysMain is not assumed universally beneficial.",
                WhyItMatters = "SysMain improves responsiveness on <16 GB RAM or HDDs; on >=16 GB SSD systems, either enabled or disabled is acceptable unless active disk contention occurs.",
                TechnicalDetail = "Inspects HKLM\\SYSTEM\\CurrentControlSet\\Services\\SysMain\\Start against RAM capacity and storage media type.",
                ExpectedBenefit = "Preserves useful Windows caching where beneficial and avoids unnecessary service changes.",
                Tradeoff = "No automatic service changes without evidence of disk contention.",
                Class = InterventionClass.Optional,
                Justification = JustificationTier.Supported,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                RequiresAdmin = true,
                RequiresRestart = true,
                DependsOnFacts = new[] { "mem.total_gb" }
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            if (model.Capabilities.TotalRamGB < 16.0)
            {
                reason = "SysMain caching is preserved on systems with less than 16 GB RAM.";
                return false;
            }
            reason = "Checked SysMain configuration against >=16 GB RAM and SSD storage.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            bool? isDisabled = model.Capabilities.Os.SysMainDisabled;
            string curState = isDisabled == true ? "Disabled (acceptable on >=16 GB SSD)" : (isDisabled == false ? "Enabled (appropriate Windows default)" : "Unknown");
            // Never assume disabled == optimized! On >=16 GB SSD, either state is acceptable unless disk thrashing is observed.
            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = app,
                ApplicabilityReason = reason,
                AlreadyOptimal = true,
                CheckOutcome = app ? CheckOutcome.Passed : CheckOutcome.Passed,
                MetricBadge = isDisabled == true ? "Disabled" : (isDisabled == false ? "Enabled" : "Unknown"),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = curState,
                PlannedActionSummary = "Current SysMain configuration is appropriate for your hardware"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "No SysMain change required." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
        }
    }

    // STAGE 5 / 6: Contextual True Debloating — Duplicate Capture Detection
    public class DuplicateCaptureOverlayRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public DuplicateCaptureOverlayRule()
        {
            Meta = new RuleMetadata
            {
                Id = "media.duplicate_capture",
                StageNumber = 5,
                Domain = "Windows & Background",
                OutcomeGroup = "Lower background usage",
                Title = "Resolve duplicate clip recorders",
                VerifiedConditionTitle = "No duplicate clip recorders running",
                Summary = "Running more than one background replay buffer simultaneously duplicates hardware video encoder and memory load.",
                WhyItMatters = "Redundant video encoders add idle power draw and compete for encoder bandwidth.",
                TechnicalDetail = "Detects multiple simultaneous capture processes (obs64, NVIDIA Overlay, discord_clips, MedalEncoder).",
                ExpectedBenefit = "Frees hardware video encoder capacity and reduces background overhead.",
                Tradeoff = "Keep the single recorder you rely on; EVE never disables active user tools automatically.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High
            };
        }

        List<string> ActiveRecorders(SystemCapabilities cap)
        {
            return new[] { "obs64", "NVIDIA Overlay", "discord_clips", "MedalEncoder" }
                .Where(k => cap.RunningProcesses.Any(p => p.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = "Checked active capture processes.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            var active = ActiveRecorders(model.Capabilities);
            bool dup = active.Count > 1;
            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = true,
                ApplicabilityReason = "Checked active capture processes.",
                AlreadyOptimal = !dup,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = active.Count == 0 ? "None active" : string.Join(", ", active),
                PlannedActionSummary = dup ? ("Keep one recorder and turn off duplicates (" + string.Join(", ", active) + ")") : "No duplicate capture detected"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Guided — disable duplicate recorder in its settings." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return ActiveRecorders(after).Count <= 1 ? VerificationOutcome.ImprovementVerified : VerificationOutcome.InsufficientEvidence;
        }
    }

    // STAGE 7: Application & Workload Refinement — DirectX Flip-Model (Merges without clobbering existing preferences!)
    public class DirectXFlipModelRule : IOptimizationRule, IScopedVerification
    {
        public RuleMetadata Meta { get; private set; }
        public DirectXFlipModelRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.directx_flip_model",
                StageNumber = 7,
                Domain = "Applications & Workloads",
                OutcomeGroup = "Smoother gaming",
                Title = "Optimize windowed game presentation",
                VerifiedConditionTitle = "DirectX Flip-Model presentation is enabled",
                Summary = "Enables Windows Flip-Model swap-effect upgrades for discovered games while preserving your existing per-app GPU and display preferences.",
                WhyItMatters = "Bypasses legacy composition copies in windowed/borderless modes while leaving hybrid-GPU routing and custom flags intact.",
                TechnicalDetail = "Parses semicolon-separated keys in HKCU\\Software\\Microsoft\\DirectX\\UserGpuPreferences and merges SwapEffectUpgradeEnable=1 without removing existing keys.",
                ExpectedBenefit = "Lower windowed/borderless presentation overhead when supported by the game.",
                Tradeoff = "Requires restarting already-running games; merges non-destructively into existing UserGpuPreferences.",
                Class = InterventionClass.Automatic,
                Justification = JustificationTier.Applicable,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 35
            };
        }

        public static List<KeyValuePair<string, string>> ParsePrefs(string raw)
        {
            var list = new List<KeyValuePair<string, string>>();
            foreach (string part in (raw ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string k = part.Substring(0, eq).Trim();
                string v = part.Substring(eq + 1).Trim();
                if (string.IsNullOrEmpty(k)) continue;
                int idx = list.FindIndex(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) list[idx] = new KeyValuePair<string, string>(list[idx].Key, v);
                else list.Add(new KeyValuePair<string, string>(k, v));
            }
            return list;
        }

        public static bool HasSwapEffectUpgrade(string raw)
        {
            return ParsePrefs(raw).Any(kv => kv.Key.Equals("SwapEffectUpgradeEnable", StringComparison.OrdinalIgnoreCase) && kv.Value == "1");
        }

        public static string MergeSwapEffectUpgrade(string existingRaw)
        {
            var list = ParsePrefs(existingRaw);
            int idx = list.FindIndex(kv => kv.Key.Equals("SwapEffectUpgradeEnable", StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) list[idx] = new KeyValuePair<string, string>("SwapEffectUpgradeEnable", "1");
            else list.Add(new KeyValuePair<string, string>("SwapEffectUpgradeEnable", "1"));
            return string.Join(";", list.Select(kv => kv.Key + "=" + kv.Value)) + ";";
        }

        List<string> GetUnbound(SystemCapabilities cap)
        {
            var missing = new List<string>();
            foreach (var exe in cap.DiscoveredGameExes)
            {
                string val;
                if (!cap.DirectXFlipPreferences.TryGetValue(exe, out val) || !HasSwapEffectUpgrade(val))
                    missing.Add(exe);
            }
            return missing;
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var cap = model.Capabilities;
            bool hasPerGamePrefs = cap.DirectXFlipPreferences.Keys.Any(k => !string.Equals(k, "DirectXUserGlobalSettings", StringComparison.OrdinalIgnoreCase));
            if (cap.DiscoveredGameExes.Count == 0 && !hasPerGamePrefs)
            {
                reason = "No game binaries discovered.";
                return false;
            }
            reason = "Applicable to discovered DirectX games (preserves existing GPU/display preferences).";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var missing = GetUnbound(model.Capabilities);
            int bound = model.Capabilities.DirectXFlipPreferences.Values.Count(HasSwapEffectUpgrade);
            bool opt = missing.Count == 0;
            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = app,
                ApplicabilityReason = reason,
                AlreadyOptimal = opt,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = bound > 0 ? (bound + " games configured") : "Default presentation",
                PlannedActionSummary = opt ? "No change needed" : ("Merge SwapEffectUpgradeEnable=1 for " + missing.Count + " game(s) without overwriting existing settings")
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            var missing = GetUnbound(model.Capabilities);
            if (missing.Count == 0) { res.Success = true; res.Skipped = true; res.Message = "All discovered games configured."; return res; }
            foreach (var exe in missing)
            {
                string existing = "";
                model.Capabilities.DirectXFlipPreferences.TryGetValue(exe, out existing);
                string merged = MergeSwapEffectUpgrade(existing);
                res.Changes.Add(mutator.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", exe, merged, RegistryValueKind.String, dryRun));
            }
            res.Success = true;
            res.Message = dryRun
                ? ("[Dry-Run] Would merge Flip-Model setting for " + missing.Count + " game(s).")
                : ("Merged Flip-Model setting for " + missing.Count + " game(s) (existing preferences preserved).");
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return GetUnbound(after).Count == 0 ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }

        public OperationVerification VerifyScoped(SystemCapabilities before, SystemCapabilities after, RuleExecutionResult result)
        {
            if (after == null) return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Unverified, Detail = "No post-change capabilities available." };
            foreach (var ch in result.Changes)
            {
                string val;
                if (!after.DirectXFlipPreferences.TryGetValue(ch.ValueName, out val) || !HasSwapEffectUpgrade(val))
                    return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Failed, Detail = "SwapEffectUpgradeEnable=1 not confirmed for " + System.IO.Path.GetFileName(ch.ValueName) };
            }
            return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Verified, Detail = "Merged DirectX Flip-Model setting verified." };
        }
    }

    // STAGE 6: Network & Peripherals (8-layer check: Discovery, Capability, Config, DPC Behavior, Peripheral Overhead)
    public class NetworkAndAudioCheckRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public NetworkAndAudioCheckRule()
        {
            Meta = new RuleMetadata
            {
                Id = "net.adapter_and_audio",
                StageNumber = 6,
                Domain = "Network & Peripherals",
                OutcomeGroup = "Lower latency",
                Title = "Network link, DPC behavior & peripherals",
                Summary = "Evaluates active network link speed, Windows DPC/Interrupt time, audio stack, and peripheral software overhead. Can run a live local-vs-external latency & jitter investigation.",
                WhyItMatters = "Elevated DPC/ISR time or local link jitter degrades audio stability and game frame-time consistency, whereas external ISP latency cannot be fixed locally.",
                TechnicalDetail = "Inspects active NICs, % DPC Time / % Interrupt Time counters, Equalizer APO hooks, and peripheral helper suites; inv.network_and_peripherals separates local gateway jitter from ISP latency.",
                ExpectedBenefit = "Identifies local link, power-saving, or peripheral software overhead without speculative TCP registry tweaks.",
                Tradeoff = "Non-disruptive investigation; never applies placebo network tweaks.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                InvestigationId = "inv.network_and_peripherals"
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            bool hasAny = model.Capabilities.Networks.Count > 0 || model.Capabilities.Audio.ActiveRenderDevices.Count > 0;
            reason = hasAny ? "Active network/audio interfaces discovered." : "No active network or audio telemetry available.";
            return hasAny;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            if (!app)
            {
                return new RuleEvaluation
                {
                    Meta = Meta, IsApplicable = false, ApplicabilityReason = reason, AlreadyOptimal = true,
                    CheckOutcome = CheckOutcome.Unsupported, CurrentStateSummary = "Unavailable", PlannedActionSummary = "No network/audio telemetry"
                };
            }
            var primaryNet = model.Capabilities.Networks.FirstOrDefault(n => n.IsEthernet) ?? model.Capabilities.Networks.FirstOrDefault();
            var dpcSensor = model.Capabilities.Sensors.FirstOrDefault(s => s.Key == "sys.dpc_time_pct" && s.IsValid && s.NumericValue.HasValue);
            double? dpcPct = dpcSensor != null ? dpcSensor.NumericValue : null;
            bool highDpc = dpcPct.HasValue && dpcPct.Value >= 5.0;

            string netDesc = primaryNet != null ? ((primaryNet.IsEthernet ? "Ethernet" : "Wi-Fi") + " (" + primaryNet.LinkSpeed + ")") : "No active NIC";
            string dpcDesc = dpcPct.HasValue ? (" · DPC " + dpcPct.Value.ToString("0.0") + "%") : "";
            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = true,
                ApplicabilityReason = reason,
                AlreadyOptimal = !highDpc,
                CheckOutcome = highDpc ? CheckOutcome.Investigate : CheckOutcome.Passed,
                MetricBadge = netDesc + dpcDesc,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = netDesc + dpcDesc,
                PlannedActionSummary = highDpc ? "Elevated DPC time detected — run network & peripheral investigation" : "Local link & DPC time look healthy"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Run inv.network_and_peripherals for live gateway/ISP latency & jitter analysis." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after) { return VerificationOutcome.ConfigVerifiedPerformanceUnmeasured; }
    }

    // STAGE 2: Win11 22H2+ Experimental Timer & Desktop Throttling
    // Evidence-dependent: OS build + desktop AC power alone NEVER justify altering kernel timer policies without measured frame-time variance!
    public class Win11TimerAndThrottlingRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public Win11TimerAndThrottlingRule()
        {
            Meta = new RuleMetadata
            {
                Id = "cpu.timer_and_throttling",
                StageNumber = 2,
                Domain = "Processor & Scheduling",
                OutcomeGroup = "Smoother gaming",
                Title = "Windows 11 timer resolution & desktop throttling (experimental)",
                VerifiedConditionTitle = "Windows 11 timer & throttling evaluated",
                Summary = "Experimental desktop adjustment requiring measured frame-time variance evidence before changing global timer resolution requests.",
                WhyItMatters = "Supported on plugged-in Win11 22H2+ desktops, but modifying OS timer policies without measured frame-time variance risks wasted idle wakeups for zero gain.",
                TechnicalDetail = "Gated on valid workload capture showing frame-time variance (StdDev > 25% of mean or >=5 >33ms stalls). Reversible HKLM write + isolated restart.",
                ExpectedBenefit = "Potential frame-pacing stability improvement when timer throttling is empirically implicated.",
                Tradeoff = "Higher idle power/wakeups; requires restart and follow-up workload verification.",
                Class = InterventionClass.Optional,
                Justification = JustificationTier.Supported,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.HardwareDependent,
                RequiresAdmin = true,
                RequiresRestart = true,
                RequiresIsolation = true,
                ExecutionTier = 90,
                DependsOnFacts = new[] { "sys.form_factor" }
            };
        }

        static bool HasMeasuredVarianceEvidence(SystemIntelligenceModel model)
        {
            return model != null && model.WorkloadSessions != null &&
                   model.WorkloadSessions.Any(w => w.IsValidForComparison &&
                       (w.ConfoundingFactors == null || w.ConfoundingFactors.Count == 0) &&
                       (w.FrameTimeStdDevMs > w.AvgFrameTimeMs * 0.25 || w.StallCount33Ms >= 5));
        }

        // Frame-time variance alone does NOT establish a kernel timer issue: investigate competing explanations first!
        public static string DiagnoseCompetingCauses(SystemIntelligenceModel model)
        {
            if (model == null || model.Capabilities == null) return "";
            var cap = model.Capabilities;
            var pg = cap.PrimaryGpu;

            if (cap.IsThermallyConstrained || (pg != null && pg.IsThermallyThrottled == true) ||
                (model.WorkloadSessions != null && model.WorkloadSessions.Any(w => w.AvgGpuTempC.HasValue && w.AvgGpuTempC.Value >= 83.0)))
                return "thermal throttling / high GPU temperature under load";

            if (cap.TotalRamGB > 0 && (cap.AvailableRamGB < 4.0 || (cap.AvailableRamGB / cap.TotalRamGB) < 0.22))
                return "low available memory / paging headroom (<22% or <4 GB free)";

            if (model.HasFact("media.duplicate_recorders"))
                return "duplicate background capture engines";

            var varianceSessions = (model.WorkloadSessions ?? new List<WorkloadCaptureSession>())
                .Where(w => w.IsValidForComparison && (w.FrameTimeStdDevMs > w.AvgFrameTimeMs * 0.25 || w.StallCount33Ms >= 5)).ToList();
            if (varianceSessions.Count > 0 && varianceSessions.All(w => (w.AvgGpuUtilPct.HasValue && w.AvgGpuUtilPct.Value >= 95.0) || (w.GpuBoundPct.HasValue && w.GpuBoundPct.Value >= 90.0)))
                return "heavy GPU saturation (>=90% GPU-bound — GPU-limited rather than timer-limited)";

            return "";
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var cap = model.Capabilities;
            if (cap.FormFactor == FormFactor.Laptop || cap.OnBatteryPower || cap.IsThermallyConstrained)
            {
                reason = "Skipped on laptops, battery power, or thermally constrained systems to preserve battery and thermals.";
                return false;
            }
            if (cap.Os.BuildNumber > 0 && cap.Os.BuildNumber < 22621)
            {
                reason = "Only applicable on Windows 11 22H2+ (build 22621+).";
                return false;
            }
            reason = "Supported on plugged-in Windows 11 22H2+ desktop.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            if (!app)
                return new RuleEvaluation { Meta = Meta, IsApplicable = false, ApplicabilityReason = reason, AlreadyOptimal = true, CheckOutcome = CheckOutcome.Passed, CurrentStateSummary = "Preserved Windows default (" + reason + ")", PlannedActionSummary = "No change needed" };

            bool alreadyConfigured = model.Capabilities.Os.GlobalTimerRes == true && model.Capabilities.Os.PowerThrottlingOff == true;
            if (alreadyConfigured)
                return new RuleEvaluation { Meta = Meta, IsApplicable = true, ApplicabilityReason = reason, AlreadyOptimal = true, CheckOutcome = CheckOutcome.Passed, MetricBadge = "Configured", ExcludedByUser = excludedByUser, CurrentStateSummary = "GlobalTimerRes=1 · PowerThrottlingOff=1", PlannedActionSummary = "Custom Win11 timer/throttling policy already present" };

            bool hasEvidence = HasMeasuredVarianceEvidence(model);
            if (!hasEvidence)
            {
                return new RuleEvaluation
                {
                    Meta = Meta, IsApplicable = true,
                    ApplicabilityReason = "Supported on Win11 desktop, but not justified without workload variance evidence.",
                    AlreadyOptimal = true,
                    CheckOutcome = CheckOutcome.MeasurementNeeded,
                    MetricBadge = "Experimental · measurement needed",
                    ExcludedByUser = excludedByUser,
                    CurrentStateSummary = "Windows default timer/throttling (no variance evidence)",
                    PlannedActionSummary = "Capture a PresentMon workload session before testing experimental timer policy changes"
                };
            }

            string competing = DiagnoseCompetingCauses(model);
            if (!string.IsNullOrEmpty(competing))
            {
                return new RuleEvaluation
                {
                    Meta = Meta, IsApplicable = true,
                    ApplicabilityReason = "Frame-time variance overlaps competing explanation (" + competing + "); timer tweak withheld.",
                    AlreadyOptimal = true,
                    CheckOutcome = CheckOutcome.MeasurementNeeded,
                    MetricBadge = "Competing cause detected",
                    ExcludedByUser = excludedByUser,
                    CurrentStateSummary = "Variance confounded by " + competing,
                    PlannedActionSummary = "Address or rule out " + competing + " before testing kernel timer policy changes"
                };
            }

            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = true,
                ApplicabilityReason = "Frame-time variance measured on plugged-in Win11 desktop with thermal, memory, capture, and GPU-saturation causes cleared.",
                AlreadyOptimal = false,
                CheckOutcome = CheckOutcome.FixAvailable,
                MetricBadge = "Experimental · variance cleared",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = "Windows default (isolated workload jitter detected)",
                PlannedActionSummary = "Test GlobalTimerResolutionRequests=1 & PowerThrottlingOff=1 (requires follow-up A/B workload verify)"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (!mutator.IsElevated && !dryRun) { res.Success = false; res.Message = "Requires Administrator privileges."; return res; }
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests", 1, RegistryValueKind.DWord, dryRun));
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff", 1, RegistryValueKind.DWord, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would configure Win11 desktop timer & throttling keys." : "Configured Win11 desktop timer & throttling keys (restart required).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.RestartRequired;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return (after.Os.GlobalTimerRes == true && after.Os.PowerThrottlingOff == true)
                ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.RestartRequired;
        }
    }

    // STAGE 3: HAGS (Hardware-Accelerated GPU Scheduling) Context-Aware Assessment
    public class HagsAssessmentRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public HagsAssessmentRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.hags_assessment",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Smoother gaming",
                Title = "Hardware GPU scheduling (HAGS)",
                Summary = "Evaluates Hardware-Accelerated GPU Scheduling in context of active recording/VR workloads and GPU generation rather than applying a blind preset.",
                WhyItMatters = "HAGS is required for DLSS 3 Frame Generation, but on older GPUs running OBS or VRAM-heavy workloads it can occasionally increase encoder/stutter contention.",
                TechnicalDetail = "Reads HKLM\\SYSTEM\\CurrentControlSet\\Control\\GraphicsDrivers\\HwSchMode (2=Enabled, 1=Disabled).",
                ExpectedBenefit = "Preserves stability and feature compatibility without blind toggling.",
                Tradeoff = "No automatic changes without workload verification.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = model.Capabilities.Os.HagsEnabled.HasValue ? "WDDM 2.7+ HAGS registry detected." : "HAGS registry state unavailable.";
            return model.Capabilities.Os.HagsEnabled.HasValue;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            if (!app)
                return new RuleEvaluation { Meta = Meta, IsApplicable = false, ApplicabilityReason = reason, AlreadyOptimal = true, CheckOutcome = CheckOutcome.Unsupported, CurrentStateSummary = "Unavailable", PlannedActionSummary = "Not supported" };

            bool enabled = model.Capabilities.Os.HagsEnabled.Value;
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = true, ApplicabilityReason = reason, AlreadyOptimal = true,
                CheckOutcome = CheckOutcome.Passed,
                MetricBadge = enabled ? "HAGS On" : "HAGS Off",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = enabled ? "Enabled (HwSchMode=2)" : "Disabled (HwSchMode=1)",
                PlannedActionSummary = "Recorded as graphics scheduling context"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Informational HAGS assessment." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after) { return VerificationOutcome.ConfigVerifiedPerformanceUnmeasured; }
    }

    // STAGE 4: Memory Pressure & Background Browser/App Attribution (Never blames apps when RAM is plentiful!)
    public class MemoryPressureAndBrowsersRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public MemoryPressureAndBrowsersRule()
        {
            Meta = new RuleMetadata
            {
                Id = "mem.pressure_and_browsers",
                StageNumber = 4,
                Domain = "Memory & Storage",
                OutcomeGroup = "Improved stability",
                Title = "Memory pressure & background RAM usage",
                VerifiedConditionTitle = "Memory headroom is healthy",
                Summary = "Checks whether low available memory is being driven by background browsers or Electron apps. Never flags background apps when ample RAM is free.",
                WhyItMatters = "Running out of physical RAM forces Windows to page active game assets to disk, causing severe frame-time stalls.",
                TechnicalDetail = "Correlates AvailableRamGB / TotalRamGB (<25% or <4 GB free) with top process group working sets.",
                ExpectedBenefit = "Prevents paging stutter under tight memory headroom.",
                Tradeoff = "Non-destructive investigation; never terminates user browsers automatically.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                InvestigationId = "inv.memory_and_paging"
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = model.Capabilities.TotalRamGB > 0 ? "Memory telemetry available." : "RAM capacity unavailable.";
            return model.Capabilities.TotalRamGB > 0;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            var cap = model.Capabilities;
            double freePct = cap.TotalRamGB > 0 ? (cap.AvailableRamGB / cap.TotalRamGB) * 100.0 : 100.0;
            bool pressure = cap.TotalRamGB > 0 && (cap.AvailableRamGB < 4.0 || freePct < 22.0);
            var top = cap.TopMemoryProcesses.FirstOrDefault();
            string topStr = top != null ? string.Format(" · Top: {0} ({1:0} MB)", top.ProcessName, top.TotalWorkingSetMB) : "";
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = cap.TotalRamGB > 0, ApplicabilityReason = "Checked available physical RAM and top process working sets.",
                AlreadyOptimal = !pressure,
                CheckOutcome = pressure ? CheckOutcome.Investigate : CheckOutcome.Passed,
                MetricBadge = string.Format("{0:0.1} / {1:0.0} GB free", cap.AvailableRamGB, cap.TotalRamGB),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = string.Format("{0:0.1} GB free ({1:0}%){2}", cap.AvailableRamGB, freePct, topStr),
                PlannedActionSummary = pressure ? "Investigate top RAM consumers before launching memory-intensive games" : "Healthy memory headroom"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            return new RuleExecutionResult { RuleId = Meta.Id, Success = true, Skipped = true, DryRun = dryRun, Message = "Run inv.memory_and_paging to inspect top memory consumers." };
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return after.AvailableRamGB > before.AvailableRamGB + 1.0 ? VerificationOutcome.ImprovementVerified : VerificationOutcome.InsufficientEvidence;
        }
    }

    // STAGE 5 (True Debloater): Windows Background Game DVR Capture Overhead (Executable, Reversible HKCU Fix!)
    public class GameDvrCaptureDebloatRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public GameDvrCaptureDebloatRule()
        {
            Meta = new RuleMetadata
            {
                Id = "debloat.game_dvr_capture",
                StageNumber = 5,
                Domain = "Windows & Background",
                OutcomeGroup = "Smoother gaming",
                Title = "Disable redundant Windows Game DVR background recording",
                VerifiedConditionTitle = "Windows background recording is off",
                Summary = "Windows Game DVR background recording continuously encodes frames in the background, adding GPU encoder/composition overhead — especially when OBS or another recorder is already used.",
                WhyItMatters = "Eliminates hidden background video capture overhead while preserving OBS, NVIDIA/AMD capture, and manual screenshots.",
                TechnicalDetail = "Sets HKCU\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\GameDVR\\AppCaptureEnabled = 0 (reversible, no Admin required).",
                ExpectedBenefit = "Removes redundant Windows background capture hook and GPU encoder contention.",
                Tradeoff = "Disables automatic Xbox Game Bar 'Record what happened' background clips; fully reversible.",
                Class = InterventionClass.Automatic,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 15,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = model.Capabilities.Os.GameDvrEnabled.HasValue ? "Windows Game DVR state detected." : "Game DVR registry state not present (already inactive).";
            return model.Capabilities.Os.GameDvrEnabled.HasValue;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            bool dvrOn = app && model.Capabilities.Os.GameDvrEnabled == true;
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = !dvrOn,
                CheckOutcome = !app ? CheckOutcome.Passed : (dvrOn ? CheckOutcome.FixAvailable : CheckOutcome.Passed),
                MetricBadge = dvrOn ? "Background capture ON" : "Inactive",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = dvrOn ? "Windows Game DVR background recording enabled" : "Background Game DVR disabled",
                PlannedActionSummary = dvrOn ? "Disable background Game DVR (reversible HKCU change)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, RegistryValueKind.DWord, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would disable Windows background Game DVR recording." : "Disabled Windows background Game DVR recording (reversible).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return after.Os.GameDvrEnabled != true ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.InsufficientEvidence;
        }
    }

    // STAGE 5 (True Debloater): Executable, Reversible Startup Launcher Reduction
    // Enforces explicit sub-selection and scoped verification so partial selections verify accurately and zero selection makes zero changes.
    public class StartupAndLaunchersDebloatRule : IOptimizationRule, IScopedVerification
    {
        const string HkcuRun = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        public RuleMetadata Meta { get; private set; }
        public StartupAndLaunchersDebloatRule()
        {
            Meta = new RuleMetadata
            {
                Id = "debloat.startup_and_launchers",
                StageNumber = 5,
                Domain = "Windows & Background",
                OutcomeGroup = "Less background clutter",
                Title = "Reduce unnecessary startup activity",
                VerifiedConditionTitle = "Startup activity looks clean",
                Summary = "Stop unused launchers and sync tools from starting with Windows while keeping them installed and ready when you open them.",
                WhyItMatters = "Reduces boot time, background RAM usage, and CPU wakeups without uninstalling anything or breaking peripheral controls.",
                TechnicalDetail = "Reversibly removes selected HKCU\\...\\Run entries categorized as Launcher or CloudSync (preserves OEM hardware control suites, audio, drivers, and security).",
                ExpectedBenefit = "Cleaner startup and lower idle background overhead.",
                Tradeoff = "Selected launchers open on-demand when you click them instead of at sign-in.",
                Class = InterventionClass.Optional,
                Justification = JustificationTier.Applicable,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                ExecutionTier = 15,
                SupportsSubSelection = true,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        static List<StartupEntryInfo> GetSafeTrimmableEntries(SystemCapabilities cap)
        {
            return cap.StartupEntries
                .Where(s => string.Equals(s.Scope, "HKCU", StringComparison.OrdinalIgnoreCase) &&
                            (s.Category == "Launcher" || s.Category == "CloudSync"))
                .ToList();
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = "Audited Windows startup registry entries.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            var allTrimmable = GetSafeTrimmableEntries(model.Capabilities);
            string ignoredRaw = model.GetFact("prefs.ignored_subitems." + Meta.Id, "");
            var ignoredSet = new HashSet<string>(ignoredRaw.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

            var trimmable = allTrimmable.Where(t => !ignoredSet.Contains(t.Name)).ToList();
            int ignoredSubCount = allTrimmable.Count - trimmable.Count;
            var oemCount = model.Capabilities.StartupEntries.Count(s => s.Category == "OEM");

            bool hasClutter = !excludedByUser && (trimmable.Count >= 2 || (trimmable.Count >= 1 && model.Capabilities.TotalRamGB > 0 && model.Capabilities.AvailableRamGB < 6.0) || (trimmable.Count >= 1 && ignoredSubCount > 0));
            bool allIgnoredByUser = excludedByUser || (allTrimmable.Count > 0 && trimmable.Count == 0 && ignoredSubCount > 0);
            string names = string.Join(", ", trimmable.Select(h => h.Name).Take(4));
            var subItems = trimmable.Select(t => new SelectableSubItem
            {
                Id = t.Name,
                Label = t.Name,
                Detail = t.Category == "CloudSync" ? "Cloud sync · starts at sign-in" : "Game launcher · starts at sign-in",
                DefaultSelected = false
            }).ToList();

            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = true,
                ApplicabilityReason = string.Format("Audited {0} startup entries ({1} optional; {2} ignored by user; {3} OEM utilities preserved).", model.Capabilities.StartupEntries.Count, trimmable.Count, ignoredSubCount, oemCount),
                AlreadyOptimal = !hasClutter,
                CheckOutcome = hasClutter ? CheckOutcome.FixAvailable : CheckOutcome.Passed,
                MetricBadge = trimmable.Count + " optional startup item" + (trimmable.Count == 1 ? "" : "s"),
                SubItems = subItems,
                ExcludedByUser = allIgnoredByUser,
                CurrentStateSummary = allIgnoredByUser ? "Kept by user preference" : (trimmable.Count == 0 ? "No redundant HKCU startup launchers" : (trimmable.Count + " optional (" + names + ")")),
                PlannedActionSummary = hasClutter ? ("Select which startup apps to pause: " + names) : (allIgnoredByUser ? "Ignored by user preference" : "Startup footprint looks reasonable")
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            string isExplicit = model.GetFact("fix.subitems.explicit." + Meta.Id, "");
            if (isExplicit != "true")
            {
                // Backend safeguard: absent selection MUST NOT default to selecting everything!
                res.Success = true;
                res.Skipped = true;
                res.Message = "No explicit startup app selection was provided; zero changes made.";
                return res;
            }

            string subSelection = model.GetFact("fix.subitems." + Meta.Id, "");
            var allowed = new HashSet<string>(subSelection.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            if (allowed.Count == 0)
            {
                res.Success = true;
                res.Skipped = true;
                res.Message = "Explicitly empty selection: zero startup apps chosen.";
                return res;
            }

            string ignoredRaw = model.GetFact("prefs.ignored_subitems." + Meta.Id, "");
            var ignoredSet = new HashSet<string>(ignoredRaw.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            var trimmable = GetSafeTrimmableEntries(model.Capabilities)
                .Where(t => !ignoredSet.Contains(t.Name) && allowed.Contains(t.Name))
                .ToList();

            if (trimmable.Count == 0) { res.Success = true; res.Skipped = true; res.Message = "Selected startup entries are no longer present or are ignored."; return res; }
            foreach (var entry in trimmable)
                res.Changes.Add(mutator.DeleteRegistry(RegistryHive.CurrentUser, HkcuRun, entry.Name, dryRun));
            res.Success = true;
            res.Message = dryRun
                ? ("[Dry-Run] Would pause auto-start for " + trimmable.Count + " selected startup app(s).")
                : ("Paused auto-start for " + trimmable.Count + " selected startup app(s) (Undo restores anytime).");
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return GetSafeTrimmableEntries(after).Count == 0 ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.InsufficientEvidence;
        }

        // Scoped verification: checks ONLY the startup items actually modified in result.Changes,
        // so leaving unchosen startup apps enabled STILL verifies cleanly!
        public OperationVerification VerifyScoped(SystemCapabilities before, SystemCapabilities after, RuleExecutionResult result)
        {
            if (after == null)
                return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Unverified, Detail = "No post-change capabilities available." };
            if (result.Changes == null || result.Changes.Count == 0)
                return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Skipped, Detail = "No startup apps were requested for removal." };

            var remaining = new HashSet<string>(after.StartupEntries.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
            var notRemoved = result.Changes.Where(c => remaining.Contains(c.ValueName)).Select(c => c.ValueName).ToList();
            if (notRemoved.Count > 0)
                return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Failed, Detail = "Selected startup entry still present: " + string.Join(", ", notRemoved) };

            return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Verified, Detail = string.Format("Verified {0} selected startup entry(s) paused.", result.Changes.Count) };
        }
    }

    // STAGE 3: Restore Windows Fullscreen Optimizations (fixes legacy script overrides breaking Independent Flip / VRR)
    public class FullscreenOptimizationsRule : IOptimizationRule
    {
        const string StoreKey = @"System\GameConfigStore";
        public RuleMetadata Meta { get; private set; }
        public FullscreenOptimizationsRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.fullscreen_optimizations",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Smoother gaming",
                Title = "Restore Windows Fullscreen Optimizations",
                VerifiedConditionTitle = "Fullscreen Optimizations follow Windows defaults",
                Summary = "Clears global GameConfigStore overrides left by legacy tweak scripts so DX11/DX12 games can use Windows Independent Flip, faster Alt-Tab, and VRR cleanly.",
                WhyItMatters = "Globally disabling Fullscreen Optimizations forces legacy exclusive/composition paths that increase Alt-Tab stalls and break windowed-borderless flip upgrades.",
                TechnicalDetail = "Removes global FSO disable flags under HKCU\\System\\GameConfigStore (GameDVR_FSEBehaviorMode, GameDVR_HonorUserFSEBehaviorMode, GameDVR_DXGIHonorFSEWindowsCompatible).",
                ExpectedBenefit = "Smoother DXGI presentation, faster Alt-Tab transitions, and working AutoHDR/VRR without per-game quality loss.",
                Tradeoff = "Reversible; per-exe Compatibility flags set directly by the user are left untouched.",
                Class = InterventionClass.Automatic,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 20,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = "Applicable on Windows 10/11.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            bool disabled = model.Capabilities.Os.FseGloballyDisabled == true;
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = true, ApplicabilityReason = "Audited HKCU GameConfigStore global FSO overrides.",
                AlreadyOptimal = !disabled,
                CheckOutcome = disabled ? CheckOutcome.FixAvailable : CheckOutcome.Passed,
                MetricBadge = disabled ? "FSO globally disabled" : "Windows default",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = disabled ? "Global GameConfigStore override disables Fullscreen Optimizations" : "Fullscreen Optimizations active (Windows default)",
                PlannedActionSummary = disabled ? "Restore Windows Fullscreen Optimizations defaults (reversible HKCU change)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (model.Capabilities.Os.FseGloballyDisabled != true) { res.Success = true; res.Skipped = true; res.Message = "Fullscreen Optimizations already at Windows default."; return res; }
            res.Changes.Add(mutator.DeleteRegistry(RegistryHive.CurrentUser, StoreKey, "GameDVR_FSEBehaviorMode", dryRun));
            res.Changes.Add(mutator.DeleteRegistry(RegistryHive.CurrentUser, StoreKey, "GameDVR_HonorUserFSEBehaviorMode", dryRun));
            res.Changes.Add(mutator.DeleteRegistry(RegistryHive.CurrentUser, StoreKey, "GameDVR_DXGIHonorFSEWindowsCompatible", dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would clear global FSO disable overrides." : "Restored Windows Fullscreen Optimizations defaults (reversible).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return (after != null && after.Os.FseGloballyDisabled != true) ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 3: Restore DWM Multi-Plane Overlay (MPO) when explicitly disabled by OverlayTestMode=5
    public class MpoRestorationRule : IOptimizationRule
    {
        const string DwmKey = @"SOFTWARE\Microsoft\Windows\Dwm";
        public RuleMetadata Meta { get; private set; }
        public MpoRestorationRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.mpo_default",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Smoother gaming",
                Title = "Restore DWM Multi-Plane Overlay (MPO)",
                VerifiedConditionTitle = "DWM Multi-Plane Overlay follows Windows defaults",
                Summary = "Multi-Plane Overlay allows Windows to scan out windowed/borderless apps and overlays with lower composition overhead and lower desktop power draw.",
                WhyItMatters = "OverlayTestMode=5 is sometimes left behind from old driver workarounds, disabling hardware MPO planes and forcing heavier DWM GPU composition.",
                TechnicalDetail = "Removes HKLM\\SOFTWARE\\Microsoft\\Windows\\Dwm\\OverlayTestMode (Admin & restart required; journal preserves original DWord for Undo).",
                ExpectedBenefit = "Restores hardware overlay scan-out for lower windowed latency and desktop power.",
                Tradeoff = "Re-enable OverlayTestMode via Undo if you previously added it to work around a specific display flicker issue.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                ExecutionTier = 45,
                RequiresAdmin = true,
                RequiresRestart = true
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            bool hasOverride = model.Capabilities.Os.MpoDisabled == true;
            reason = hasOverride ? "OverlayTestMode=5 override detected in HKLM\\...\\Dwm." : "No global MPO disable override detected.";
            return hasOverride;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason,
                AlreadyOptimal = !app,
                CheckOutcome = app ? CheckOutcome.FixAvailable : CheckOutcome.Passed,
                MetricBadge = app ? "MPO disabled (OverlayTestMode=5)" : "Windows default",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = app ? "DWM Multi-Plane Overlay disabled by registry override" : "DWM Multi-Plane Overlay enabled (Windows default)",
                PlannedActionSummary = app ? "Remove OverlayTestMode=5 to restore Windows MPO (optional, restart required)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (!mutator.IsElevated && !dryRun) { res.Success = false; res.Message = "Requires Administrator privileges."; return res; }
            if (model.Capabilities.Os.MpoDisabled != true) { res.Success = true; res.Skipped = true; res.Message = "MPO already enabled."; return res; }
            res.Changes.Add(mutator.DeleteRegistry(RegistryHive.LocalMachine, DwmKey, "OverlayTestMode", dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would remove OverlayTestMode=5 to restore DWM MPO." : "Removed OverlayTestMode override (restart required to restore DWM MPO).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.RestartRequired;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return (after != null && after.Os.MpoDisabled != true) ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.RestartRequired;
        }
    }

    // STAGE 4: Ensure NTFS SSD TRIM is enabled when SSD storage is present
    public class StorageTrimRule : IOptimizationRule
    {
        const string FsKey = @"SYSTEM\CurrentControlSet\Control\FileSystem";
        public RuleMetadata Meta { get; private set; }
        public StorageTrimRule()
        {
            Meta = new RuleMetadata
            {
                Id = "storage.trim_enabler",
                StageNumber = 4,
                Domain = "Memory & Storage",
                OutcomeGroup = "Improved stability",
                Title = "Ensure SSD TRIM is enabled",
                VerifiedConditionTitle = "SSD TRIM is enabled",
                Summary = "Ensures Windows sends TRIM/Deallocate notifications to solid-state drives so garbage collection and write speeds stay consistent.",
                WhyItMatters = "If NtfsDisableDeleteNotify is non-zero on an SSD system, deleted blocks aren't trimmed, increasing write amplification and asset-loading latency over time.",
                TechnicalDetail = "Checks HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem\\NtfsDisableDeleteNotify and sets 0 (enabled) if disabled on an SSD system.",
                ExpectedBenefit = "Preserves sustained SSD write speeds and shader/asset streaming consistency.",
                Tradeoff = "None on SSDs; reversible via Recovery Journal.",
                Class = InterventionClass.Automatic,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 20,
                RequiresAdmin = true,
                RequiresRestart = false
            };
        }

        static bool HasSsd(SystemCapabilities cap)
        {
            return cap != null && cap.Drives != null && cap.Drives.Any(d =>
                (d.MediaType ?? "").IndexOf("SSD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (d.MediaType ?? "").IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (d.MediaType ?? "").IndexOf("Solid", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            if (!HasSsd(model.Capabilities) || !model.Capabilities.Os.TrimDisabled.HasValue)
            {
                reason = "SSD TRIM policy state not flagged on this drive configuration.";
                return false;
            }
            reason = "SSD volume and NTFS TRIM policy state detected.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            bool disabled = app && model.Capabilities.Os.TrimDisabled == true;
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason,
                AlreadyOptimal = !disabled,
                CheckOutcome = !app ? CheckOutcome.Passed : (disabled ? CheckOutcome.FixAvailable : CheckOutcome.Passed),
                MetricBadge = !app ? "Windows default" : (disabled ? "TRIM disabled" : "TRIM active"),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = disabled ? "NtfsDisableDeleteNotify != 0 (TRIM disabled)" : "Windows SSD TRIM active",
                PlannedActionSummary = disabled ? "Enable SSD TRIM (NtfsDisableDeleteNotify=0)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (!mutator.IsElevated && !dryRun) { res.Success = false; res.Message = "Requires Administrator privileges."; return res; }
            if (model.Capabilities.Os.TrimDisabled != true) { res.Success = true; res.Skipped = true; res.Message = "SSD TRIM already enabled."; return res; }
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.LocalMachine, FsKey, "NtfsDisableDeleteNotify", 0, RegistryValueKind.DWord, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would enable NTFS SSD TRIM (NtfsDisableDeleteNotify=0)." : "Enabled NTFS SSD TRIM (NtfsDisableDeleteNotify=0).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return (after != null && after.Os.TrimDisabled == false) ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 7: Windows 11 22H2+ Global Optimizations for Windowed Games + VRR preference (non-destructive merge)
    public class WindowedGameOptimizationsRule : IOptimizationRule
    {
        const string PrefsKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
        const string GlobalVal = "DirectXUserGlobalSettings";
        public RuleMetadata Meta { get; private set; }
        public WindowedGameOptimizationsRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.windowed_game_optimizations",
                StageNumber = 7,
                Domain = "Applications & Workloads",
                OutcomeGroup = "Smoother gaming",
                Title = "Enable Windows 11 Optimizations for Windowed Games",
                VerifiedConditionTitle = "Win11 Optimizations for Windowed Games active",
                Summary = "Enables global DX10/DX11 Flip-Model upgrades (and VRR optimization on >=100 Hz displays) while preserving existing DirectX flags like AutoHDR.",
                WhyItMatters = "Reduces borderless/windowed presentation latency across games on Windows 11 22H2+ without needing per-game manual shortcuts.",
                TechnicalDetail = "Non-destructively merges SwapEffectUpgradeEnable=1 (and VRROptimizeEnable=1 on high-refresh displays) into HKCU\\Software\\Microsoft\\DirectX\\UserGpuPreferences\\DirectXUserGlobalSettings.",
                ExpectedBenefit = "Lower windowed/borderless presentation latency and smoother variable refresh rate pacing.",
                Tradeoff = "Reversible HKCU preference; existing custom flags are kept intact.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 30,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var cap = model.Capabilities;
            if (cap.Os.BuildNumber > 0 && cap.Os.BuildNumber < 22621)
            {
                reason = "Global DirectXUserGlobalSettings requires Windows 11 22H2+ (build 22621+).";
                return false;
            }
            if (!cap.Os.Win11WindowedGamesEnabled.HasValue)
            {
                reason = "Global windowed-game settings key not flagged.";
                return false;
            }
            reason = "Windows 11 22H2+ global windowed-game presentation preference detected.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            bool disabled = app && model.Capabilities.Os.Win11WindowedGamesEnabled == false;
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason,
                AlreadyOptimal = !disabled,
                CheckOutcome = !app ? CheckOutcome.Passed : (disabled ? CheckOutcome.FixAvailable : CheckOutcome.Passed),
                MetricBadge = disabled ? "Windowed Opt Off" : (app ? "Enabled" : "Not required"),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = disabled ? "Win11 global Optimizations for Windowed Games disabled" : "Windowed game flip optimization active",
                PlannedActionSummary = disabled ? "Merge SwapEffectUpgradeEnable=1 into DirectXUserGlobalSettings (optional HKCU)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (model.Capabilities.Os.Win11WindowedGamesEnabled != false) { res.Success = true; res.Skipped = true; res.Message = "Already active or not applicable."; return res; }
            string cur = "";
            model.Capabilities.DirectXFlipPreferences.TryGetValue(GlobalVal, out cur);
            var list = DirectXFlipModelRule.ParsePrefs(cur);
            UpsertPref(list, "SwapEffectUpgradeEnable", "1");
            bool highHz = model.Capabilities.Displays != null && model.Capabilities.Displays.Any(d => d.RefreshHz >= 100);
            if (highHz && !list.Any(kv => kv.Key.Equals("VRROptimizeEnable", StringComparison.OrdinalIgnoreCase)))
                UpsertPref(list, "VRROptimizeEnable", "1");
            string merged = string.Join(";", list.Select(kv => kv.Key + "=" + kv.Value)) + ";";
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.CurrentUser, PrefsKey, GlobalVal, merged, RegistryValueKind.String, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would enable Win11 global Optimizations for Windowed Games." : "Enabled Win11 global Optimizations for Windowed Games (existing flags preserved).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        static void UpsertPref(List<KeyValuePair<string, string>> list, string k, string v)
        {
            int idx = list.FindIndex(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) list[idx] = new KeyValuePair<string, string>(k, v);
            else list.Add(new KeyValuePair<string, string>(k, v));
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            if (after == null) return VerificationOutcome.InsufficientEvidence;
            string raw;
            if (after.Os.Win11WindowedGamesEnabled == true) return VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            if (after.DirectXFlipPreferences.TryGetValue(GlobalVal, out raw) && DirectXFlipModelRule.HasSwapEffectUpgrade(raw))
                return VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return VerificationOutcome.ConfigurationFailed;
        }
    }
}
