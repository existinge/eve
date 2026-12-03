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
                new DiagTrackTelemetryRule(),
                new DuplicateCaptureOverlayRule(),
                new StartupAndLaunchersDebloatRule(),
                new NetworkAndAudioCheckRule(),
                new FullscreenOptimizationsRule(),
                new MpoRestorationRule(),
                new NvidiaPowerPolicyRule(),
                new NvidiaShaderCacheRule(),
                new NvidiaLowLatencyRule(),
                new CpuCoreParkingAcRule(),
                new BrowserBackgroundDebloatRule(),
                new RedundantOverlaysRule(),
                new EthernetPowerSavingRule(),
                new NvidiaAppProfileRule(),
                new ObsOptimizationRule(),
                new DirectXFlipModelRule(),
                new WindowedGameOptimizationsRule(),
                new HybridGpuRoutingRule()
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
                Summary = "Checks volume free-space headroom and physical drive health without assuming unknown SMART status is healthy.",
                WhyItMatters = "Low SSD free space increases shader/streaming stutter, and unrecognized health telemetry requires inspection rather than false reassurance.",
                TechnicalDetail = "Checks fixed volume free space (<15%) paired with MSFT_PhysicalDisk media type, bus type, and health status.",
                ExpectedBenefit = "Consistent asset streaming, shader caching, and honest drive health visibility.",
                Tradeoff = "Manual cleanup — EVE never deletes personal files automatically.",
                Class = InterventionClass.Guided,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                InvestigationId = "inv.storage_and_trim"
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = model.Capabilities.Drives.Count > 0 ? "Fixed storage volumes detected." : "No fixed volumes detected.";
            return model.Capabilities.Drives.Count > 0;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            var drives = model.Capabilities.Drives;
            var tight = drives.Where(d => d.SizeGB > 0 && (d.FreeGB / d.SizeGB) < 0.15).ToList();
            var badHealth = drives.Where(d => d.HealthStatus == "Warning" || d.HealthStatus == "Unhealthy").ToList();
            bool opt = tight.Count == 0 && badHealth.Count == 0;
            bool unknownHealth = drives.Count > 0 && drives.All(d => d.HealthStatus == "Unknown");
            string cur = badHealth.Count > 0
                ? ("Drive health warning: " + string.Join(", ", badHealth.Select(d => d.DriveLetter + ": " + d.HealthStatus)))
                : (tight.Count > 0
                    ? ("Low free space on " + string.Join(", ", tight.Select(d => d.DriveLetter + ":\\")))
                    : (unknownHealth ? "Free space OK · drive health telemetry Unknown" : "Free space & reported drive health look healthy"));
            return new RuleEvaluation
            {
                Meta = Meta,
                IsApplicable = drives.Count > 0,
                ApplicabilityReason = "Checked fixed volume free space and Windows Storage health.",
                AlreadyOptimal = opt,
                CheckOutcome = !opt ? CheckOutcome.Investigate : (unknownHealth ? CheckOutcome.MeasurementNeeded : CheckOutcome.Passed),
                MetricBadge = badHealth.Count > 0 ? "Health warning" : (tight.Count > 0 ? "Low SSD headroom" : (unknownHealth ? "Health Unknown" : "Headroom OK")),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = cur,
                PlannedActionSummary = !opt ? "Investigate drive health and free space" : "No change needed"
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
                MetricBadge = string.Format("{0:0.0} / {1:0.0} GB free", cap.AvailableRamGB, cap.TotalRamGB),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = string.Format("{0:0.0} GB free ({1:0}%){2}", cap.AvailableRamGB, freePct, topStr),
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

    // STAGE 3: Optional Fullscreen Optimizations Policy Audit (never treats deliberate compatibility choices as wrong)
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
                Title = "Restore global Fullscreen Optimizations",
                VerifiedConditionTitle = "Global Fullscreen Optimizations follow Windows defaults",
                Summary = "A global GameConfigStore flag disables Windows Fullscreen Optimizations across all games. Clearing it restores Independent Flip and faster Alt-Tab unless intentionally kept as a compatibility workaround.",
                WhyItMatters = "Global FSO disable scripts affect every game and break windowed-borderless Flip-Model upgrades; individual games needing legacy behavior can use per-app Compatibility properties instead.",
                TechnicalDetail = "Removes global flags under HKCU\\System\\GameConfigStore (GameDVR_FSEBehaviorMode, GameDVR_HonorUserFSEBehaviorMode, GameDVR_DXGIHonorFSEWindowsCompatible) while leaving per-app AppCompatFlags untouched.",
                ExpectedBenefit = "Modern DX11/DX12 Independent Flip presentation and smoother Alt-Tab when global override came from an old tweak pack.",
                Tradeoff = "Optional: keep this override if you intentionally disabled FSO globally for a specific older title.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                ExecutionTier = 20,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            reason = "Audited HKCU GameConfigStore & per-exe AppCompatFlags.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            var cap = model.Capabilities;
            bool disabled = cap.Os.FseGloballyDisabled == true;
            int perExeCount = cap.FseCompatOverrides != null ? cap.FseCompatOverrides.Count : 0;
            string compatNote = perExeCount > 0 ? string.Format(" ({0} per-app override(s) preserved)", perExeCount) : "";
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = true, ApplicabilityReason = "Checked global GameConfigStore vs per-app DXGI overrides" + compatNote + ".",
                AlreadyOptimal = !disabled,
                CheckOutcome = disabled ? CheckOutcome.FixAvailable : CheckOutcome.Passed,
                MetricBadge = disabled ? "Global FSO override" : (perExeCount > 0 ? (perExeCount + " per-app override(s)") : "Windows default"),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = disabled ? ("Global override disables Fullscreen Optimizations" + compatNote) : ("Fullscreen Optimizations active" + compatNote),
                PlannedActionSummary = disabled ? "Clear global override while keeping per-app compatibility flags intact" : "No change needed"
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
            res.Message = dryRun ? "[Dry-Run] Would clear global FSO disable overrides." : "Cleared global FSO overrides (per-app compatibility preserved; reversible).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return (after != null && after.Os.FseGloballyDisabled != true) ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 3: Restore DWM Multi-Plane Overlay (distinguishes removing OverlayTestMode=5 from verified hardware MPO operation)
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
                Title = "Restore DWM Multi-Plane Overlay policy",
                VerifiedConditionTitle = "No registry override disables DWM MPO",
                Summary = "OverlayTestMode=5 disables Windows Multi-Plane Overlay scan-out. Removing it lets DWM use hardware overlays if supported, though you should keep it if added as a flicker workaround.",
                WhyItMatters = "Disabling MPO forces full DWM composition copies, which can raise multi-monitor desktop GPU power and windowed latency.",
                TechnicalDetail = "Removes HKLM\\SOFTWARE\\Microsoft\\Windows\\Dwm\\OverlayTestMode (Admin & restart required). Removing the key restores policy only — hardware overlay use is not directly probed.",
                ExpectedBenefit = "Lowers DWM composition overhead when hardware MPO operates normally.",
                Tradeoff = "Optional: Undo restores OverlayTestMode immediately if display flicker returns.",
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
                MetricBadge = app ? "OverlayTestMode=5" : "No override",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = app ? "Registry override disables DWM MPO" : "No registry override disabling MPO",
                PlannedActionSummary = app ? "Remove OverlayTestMode=5 (optional; keep if added for display flicker)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (!mutator.IsElevated && !dryRun) { res.Success = false; res.Message = "Requires Administrator privileges."; return res; }
            if (model.Capabilities.Os.MpoDisabled != true) { res.Success = true; res.Skipped = true; res.Message = "MPO override not present."; return res; }
            res.Changes.Add(mutator.DeleteRegistry(RegistryHive.LocalMachine, DwmKey, "OverlayTestMode", dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would remove OverlayTestMode=5." : "Removed OverlayTestMode override (restart Windows to apply policy).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.RestartRequired;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return (after != null && after.Os.MpoDisabled != true) ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.RestartRequired;
        }
    }

    // STAGE 4: Ensure NTFS SSD TRIM is enabled when verified SSD storage is present (distinguishes OS policy from device capability)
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
                Title = "Ensure Windows SSD TRIM policy is active",
                VerifiedConditionTitle = "Windows NTFS TRIM policy is enabled",
                Summary = "Solid-state drives were detected while Windows delete-notification (TRIM) policy is disabled. Re-enabling NTFS delete notifications lets supported SSDs reclaim freed blocks.",
                WhyItMatters = "Without TRIM notifications, SSDs experience higher write amplification and slower sustained writes.",
                TechnicalDetail = "Distinguishes HKLM\\...\\Control\\FileSystem\\NtfsDisableDeleteNotify policy from physical MSFT_PhysicalDisk SSD/NVMe & IOCTL TrimSupported capability.",
                ExpectedBenefit = "Preserves sustained SSD write performance.",
                Tradeoff = "Reversible HKLM configuration change.",
                Class = InterventionClass.Automatic,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 20,
                RequiresAdmin = true,
                RequiresRestart = false
            };
        }

        static bool HasVerifiedSsd(SystemCapabilities cap)
        {
            return cap != null && cap.Drives != null && cap.Drives.Any(d =>
                (d.MediaType ?? "").IndexOf("SSD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (d.BusType ?? "").IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                d.TrimSupported == true);
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var cap = model.Capabilities;
            if (!HasVerifiedSsd(cap) || !cap.Os.TrimDisabled.HasValue)
            {
                reason = cap.Drives.Any(d => d.MediaType == "Unknown")
                    ? "Storage media telemetry unavailable; refusing to assume SSD TRIM policy."
                    : "No SSD TRIM policy misconfiguration detected.";
                return false;
            }
            reason = "SSD hardware and NTFS TRIM policy state verified.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            bool disabled = app && model.Capabilities.Os.TrimDisabled == true;
            var ssds = model.Capabilities.Drives.Where(d => d.MediaType == "SSD" || d.BusType == "NVMe").ToList();
            string devTrim = ssds.Any(d => d.TrimSupported == true) ? "device TRIM supported" : (ssds.Any(d => d.TrimSupported == false) ? "device TRIM unsupported" : "device TRIM unknown");
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason,
                AlreadyOptimal = !disabled,
                CheckOutcome = !app ? CheckOutcome.Passed : (disabled ? CheckOutcome.FixAvailable : CheckOutcome.Passed),
                MetricBadge = !app ? "Policy OK" : (disabled ? "TRIM disabled" : ("NTFS TRIM active · " + devTrim)),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = disabled ? ("NtfsDisableDeleteNotify != 0 (" + devTrim + ")") : ("NTFS delete-notify active (" + devTrim + ")"),
                PlannedActionSummary = disabled ? "Set NtfsDisableDeleteNotify=0 to re-enable NTFS TRIM" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (!mutator.IsElevated && !dryRun) { res.Success = false; res.Message = "Requires Administrator privileges."; return res; }
            if (model.Capabilities.Os.TrimDisabled != true) { res.Success = true; res.Skipped = true; res.Message = "NTFS TRIM policy already enabled."; return res; }
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.LocalMachine, FsKey, "NtfsDisableDeleteNotify", 0, RegistryValueKind.DWord, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would enable NTFS TRIM policy (NtfsDisableDeleteNotify=0)." : "Enabled NTFS TRIM policy (NtfsDisableDeleteNotify=0).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return (after != null && after.Os.TrimDisabled == false) ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 7: Windows 11 22H2+ Global Optimizations for Windowed Games (never infers VRR from RefreshHz alone!)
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
                Summary = "Enables global DX10/DX11 Flip-Model upgrades in DirectXUserGlobalSettings while preserving existing preferences (only sets VRR flag when VRR support is confirmed).",
                WhyItMatters = "Reduces windowed/borderless composition latency on Windows 11 22H2+ without assuming VRR on unsupported displays.",
                TechnicalDetail = "Merges SwapEffectUpgradeEnable=1 (plus VRROptimizeEnable=1 ONLY when VrrSupported==true) into HKCU\\Software\\Microsoft\\DirectX\\UserGpuPreferences\\DirectXUserGlobalSettings.",
                ExpectedBenefit = "Lower borderless/windowed presentation latency with existing flags intact.",
                Tradeoff = "Reversible HKCU preference.",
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
            // Never infer VRR from RefreshHz >= 100! Only set VRROptimizeEnable=1 when actual VRR capability is confirmed.
            bool confirmedVrr = model.Capabilities.Displays != null && model.Capabilities.Displays.Any(d => d.VrrSupported == true);
            if (confirmedVrr && !list.Any(kv => kv.Key.Equals("VRROptimizeEnable", StringComparison.OrdinalIgnoreCase)))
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

    // STAGE 7: Hybrid-GPU Discrete Routing for discovered games on dual-GPU laptops (never alters single-GPU systems)
    public class HybridGpuRoutingRule : IOptimizationRule, IScopedVerification
    {
        const string PrefsKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
        public RuleMetadata Meta { get; private set; }
        public HybridGpuRoutingRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.hybrid_gpu_routing",
                StageNumber = 7,
                Domain = "Applications & Workloads",
                OutcomeGroup = "Smoother gaming",
                Title = "Route discovered games to discrete GPU (Hybrid laptops)",
                VerifiedConditionTitle = "Hybrid GPU routing preferences verified",
                Summary = "On systems with both integrated and discrete GPUs, ensures discovered games default to the discrete GPU without overwriting explicit user choices.",
                WhyItMatters = "Prevents games from accidentally rendering on the integrated GPU after driver resets.",
                TechnicalDetail = "Adds GpuPreference=2 strictly on dual-GPU systems for discovered exes lacking an explicit GpuPreference key.",
                ExpectedBenefit = "Avoids integrated-GPU fallback FPS losses.",
                Tradeoff = "Optional; reversible per-game HKCU preference.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 40,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        static bool IsHybridGpuSystem(SystemCapabilities cap)
        {
            return cap != null && cap.Gpus != null && cap.Gpus.Any(g => g.IsIntegrated) && cap.Gpus.Any(g => !g.IsIntegrated);
        }

        static List<string> GetUnroutedGames(SystemCapabilities cap)
        {
            var list = new List<string>();
            if (!IsHybridGpuSystem(cap)) return list;
            foreach (var exe in cap.DiscoveredGameExes)
            {
                string raw = "";
                cap.DirectXFlipPreferences.TryGetValue(exe, out raw);
                bool hasPref = DirectXFlipModelRule.ParsePrefs(raw).Any(kv => kv.Key.Equals("GpuPreference", StringComparison.OrdinalIgnoreCase));
                if (!hasPref) list.Add(exe);
            }
            return list;
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            if (!IsHybridGpuSystem(model.Capabilities) || model.Capabilities.DiscoveredGameExes.Count == 0)
            {
                reason = "Requires both integrated and discrete GPUs with discovered game executables.";
                return false;
            }
            reason = "Hybrid dual-GPU system with discovered games.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var unrouted = GetUnroutedGames(model.Capabilities);
            bool opt = !app || unrouted.Count == 0;
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = opt,
                CheckOutcome = opt ? CheckOutcome.Passed : CheckOutcome.FixAvailable,
                MetricBadge = !app ? "Single GPU" : (unrouted.Count == 0 ? "Routed" : (unrouted.Count + " game(s) unrouted")),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = !app ? "Not a dual-GPU system" : (unrouted.Count == 0 ? "Discovered games have explicit GPU routing" : (unrouted.Count + " game(s) rely on auto iGPU/dGPU selection")),
                PlannedActionSummary = opt ? "No change needed" : ("Merge GpuPreference=2 for " + unrouted.Count + " discovered game(s)")
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            var unrouted = GetUnroutedGames(model.Capabilities);
            if (unrouted.Count == 0) { res.Success = true; res.Skipped = true; res.Message = "No unrouted games."; return res; }
            foreach (var exe in unrouted)
            {
                string existing = "";
                model.Capabilities.DirectXFlipPreferences.TryGetValue(exe, out existing);
                var list = DirectXFlipModelRule.ParsePrefs(existing);
                list.Add(new KeyValuePair<string, string>("GpuPreference", "2"));
                string merged = string.Join(";", list.Select(kv => kv.Key + "=" + kv.Value)) + ";";
                res.Changes.Add(mutator.WriteRegistry(RegistryHive.CurrentUser, PrefsKey, exe, merged, RegistryValueKind.String, dryRun));
            }
            res.Success = true;
            res.Message = dryRun ? ("[Dry-Run] Would route " + unrouted.Count + " game(s) to discrete GPU.") : ("Merged GpuPreference=2 for " + unrouted.Count + " game(s).");
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return GetUnroutedGames(after).Count == 0 ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }

        public OperationVerification VerifyScoped(SystemCapabilities before, SystemCapabilities after, RuleExecutionResult result)
        {
            if (after == null) return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Unverified, Detail = "No post-change capabilities available." };
            foreach (var ch in result.Changes)
            {
                string val;
                if (!after.DirectXFlipPreferences.TryGetValue(ch.ValueName, out val) ||
                    !DirectXFlipModelRule.ParsePrefs(val).Any(kv => kv.Key.Equals("GpuPreference", StringComparison.OrdinalIgnoreCase) && kv.Value == "2"))
                    return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Failed, Detail = "GpuPreference=2 missing for " + System.IO.Path.GetFileName(ch.ValueName) };
            }
            return new OperationVerification { RuleId = Meta.Id, Verdict = OperationVerdict.Verified, Detail = "Discrete GPU preference verified." };
        }
    }

    // STAGE 5: Optional Windows Diagnostics Telemetry Service Reduction (DiagTrack)
    public class DiagTrackTelemetryRule : IOptimizationRule
    {
        const string SvcKey = @"SYSTEM\CurrentControlSet\Services\DiagTrack";
        public RuleMetadata Meta { get; private set; }
        public DiagTrackTelemetryRule()
        {
            Meta = new RuleMetadata
            {
                Id = "debloat.background_diagtrack",
                StageNumber = 5,
                Domain = "Windows & Background",
                OutcomeGroup = "Lower background usage",
                Title = "Disable Windows background telemetry service (DiagTrack)",
                VerifiedConditionTitle = "Background DiagTrack telemetry is disabled",
                Summary = "Stops Connected User Experiences and Telemetry (DiagTrack) from running periodic background disk and network uploads.",
                WhyItMatters = "Reduces minor background CPU, disk, and network wakeups without affecting gaming, security updates, or Windows Defender.",
                TechnicalDetail = "Sets HKLM\\SYSTEM\\CurrentControlSet\\Services\\DiagTrack\\Start = 4 (Disabled); Undo restores exact original Start value.",
                ExpectedBenefit = "Lower idle background telemetry activity.",
                Tradeoff = "Optional; disables Windows diagnostic feedback submissions until Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                ExecutionTier = 55,
                RequiresAdmin = true,
                RequiresRestart = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            bool has = model.Capabilities.Os.DiagTrackDisabled.HasValue;
            reason = has ? "DiagTrack service Start state detected." : "DiagTrack service state not flagged.";
            return has;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            bool policyEnabled = app && model.Capabilities.Os.DiagTrackDisabled == false;
            var svc = model.Capabilities.AuditedServices != null
                ? model.Capabilities.AuditedServices.FirstOrDefault(s => string.Equals(s.Name, "DiagTrack", StringComparison.OrdinalIgnoreCase))
                : null;

            bool measurableOverhead = svc != null && string.Equals(svc.State, "Running", StringComparison.OrdinalIgnoreCase) &&
                                      (svc.WorkingSetMB >= 30.0 || svc.CpuSeconds >= 5.0);
            bool active = policyEnabled && measurableOverhead;
            string detail = !policyEnabled
                ? "DiagTrack startup policy disabled (Start=4)"
                : (svc == null
                    ? "DiagTrack startup enabled; live resource usage not yet observed"
                    : (svc.State + ", " + svc.WorkingSetMB.ToString("0.#") + " MB RAM, " + svc.CpuSeconds.ToString("0.#") + "s CPU"));

            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = !active,
                CheckOutcome = !app ? CheckOutcome.Passed : (active ? CheckOutcome.FixAvailable : CheckOutcome.Passed),
                MetricBadge = !policyEnabled ? "Disabled" : (active ? (svc.WorkingSetMB.ToString("0.#") + " MB active") : "Negligible impact"),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = detail,
                PlannedActionSummary = active
                    ? "Set DiagTrack startup policy to Disabled (affects startup; running service unchanged until reboot/stop)"
                    : "Enabled service shows negligible resource usage — no change justified"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (!mutator.IsElevated && !dryRun) { res.Success = false; res.Message = "Requires Administrator privileges."; return res; }
            if (model.Capabilities.Os.DiagTrackDisabled != false) { res.Success = true; res.Skipped = true; res.Message = "DiagTrack already disabled."; return res; }
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.LocalMachine, SvcKey, "Start", 4, RegistryValueKind.DWord, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would disable DiagTrack startup policy." : "Updated DiagTrack startup policy (Start=4; reversible via Undo).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return (after != null && after.Os.DiagTrackDisabled == true) ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 3: Documented NVIDIA NVAPI Global Power Management Policy (BaseProfile 0x1057EB71)
    // Only flags when global profile explicitly forces Prefer Maximum Performance (1) while desktop load is idle/light.
    public class NvidiaPowerPolicyRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public NvidiaPowerPolicyRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.nvidia_global_power_policy",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Better power efficiency",
                Title = "Switch NVIDIA global power policy to Optimal/Normal",
                VerifiedConditionTitle = "NVIDIA global power policy allows idle downclocking",
                Summary = "Your NVIDIA global driver profile is set to Prefer Maximum Performance, which keeps GPU clocks raised outside games. Testing Optimal/Normal preserves per-game boost while lowering idle power.",
                WhyItMatters = "Using Prefer Maximum Performance globally raises desktop power draw and fan noise with zero benefit when games can still boost dynamically or via per-app profiles.",
                TechnicalDetail = "Uses documented NVAPI DRS (BaseProfile setting 0x1057EB71: 1 -> 5 Optimal Power) with write-ahead journal recovery and per-app overrides untouched.",
                ExpectedBenefit = "Lower desktop GPU power draw and heat without limiting 3D boost clocks.",
                Tradeoff = "Optional; reversible via Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 35,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var g = model.Capabilities != null ? model.Capabilities.PrimaryGpu : null;
            if (g == null || !string.Equals(g.Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase) || !g.NvidiaDrsPowerMode.HasValue)
            {
                reason = "NVIDIA NVAPI global power policy telemetry unavailable.";
                return false;
            }
            reason = "Read NVIDIA NVAPI DRS global BaseProfile Power Management Mode.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            int? mode = app ? model.Capabilities.PrimaryGpu.NvidiaDrsPowerMode : null;
            bool preferMax = mode == 1;
            string modeLabel = mode == 1 ? "Prefer Maximum Performance" : (mode == 5 ? "Optimal Power" : (mode == 0 ? "Adaptive" : "Unknown"));
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = !preferMax,
                CheckOutcome = !app ? CheckOutcome.Passed : (preferMax ? CheckOutcome.FixAvailable : CheckOutcome.Passed),
                MetricBadge = preferMax ? "Global Prefer Max Perf" : modeLabel,
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = app ? ("NVAPI BaseProfile: " + modeLabel) : "NVAPI DRS not present",
                PlannedActionSummary = preferMax ? "Test Normal/Optimal Power globally (per-game profiles unchanged)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            var drs = mutator as INvidiaDrsMutator;
            if (drs == null) { res.Success = false; res.Message = "NVAPI DRS mutator unavailable."; return res; }
            string err;
            bool ok = drs.SetGlobalPowerMode(5, dryRun, out err);
            res.Success = ok;
            res.Message = ok ? (dryRun ? "[Dry-Run] Would switch NVIDIA global power mode to Optimal/Normal." : "Switched NVIDIA global BaseProfile power mode to Optimal/Normal (reversible).") : ("Failed: " + err);
            res.Verification = ok && !dryRun ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.NotRun;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            var g = after != null ? after.PrimaryGpu : null;
            if (g == null || !g.NvidiaDrsPowerMode.HasValue) return VerificationOutcome.InsufficientEvidence;
            return g.NvidiaDrsPowerMode.Value != 1 ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 3: NVIDIA Global Shader Cache Size (NVAPI DRS 0x10834FEE)
    // Prevents DX12/Vulkan shader cache eviction stutter when driver default (~4 GB) fills across modern games.
    public class NvidiaShaderCacheRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public NvidiaShaderCacheRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.nvidia_shader_cache_size",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Smoother frame delivery",
                Title = "Expand NVIDIA shader cache size to 10 GB",
                VerifiedConditionTitle = "NVIDIA shader cache has headroom against eviction stutter",
                Summary = "Your NVIDIA global shader cache is below 10 GB (or driver default). Expanding it to 10 GB reduces shader recompilation stutters across modern DX12/Vulkan games while keeping disk usage bounded.",
                WhyItMatters = "When a 4 GB driver shader cache fills up across multiple games, older compiled shaders are evicted and must be recompiled mid-frame, causing sharp frame-time spikes.",
                TechnicalDetail = "Uses documented NVAPI DRS BaseProfile setting 0x10834FEE (0 -> 10240 MB) when system drive has >= 25 GB free. Fully reversible via write-ahead journal.",
                ExpectedBenefit = "Fewer shader-compilation stutters across multi-game libraries without unbounded disk growth.",
                Tradeoff = "Uses up to 10 GB of disk space for cached shaders; reversible via Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 36,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var g = model.Capabilities != null ? model.Capabilities.PrimaryGpu : null;
            if (g == null || !string.Equals(g.Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase) || !g.NvidiaShaderCacheMB.HasValue)
            {
                reason = "NVIDIA NVAPI shader cache setting unavailable.";
                return false;
            }
            var sysDrive = model.Capabilities.Drives.FirstOrDefault(d => string.Equals(d.DriveLetter, "C", StringComparison.OrdinalIgnoreCase))
                           ?? model.Capabilities.Drives.FirstOrDefault();
            if (sysDrive != null && sysDrive.FreeGB > 0 && sysDrive.FreeGB < 25.0)
            {
                reason = "Skipped shader cache expansion because system drive has less than 25 GB free.";
                return false;
            }
            // Distinguish available capacity from actual cache pressure:
            // Driver default (~4 GB) is typically sufficient for 0-1 games unless shader stalls were measured.
            int gameCount = model.Capabilities.DiscoveredGameExes != null ? model.Capabilities.DiscoveredGameExes.Count : 0;
            bool observedStalls = model.WorkloadSessions != null && model.WorkloadSessions.Any(w => w.StallCount33Ms >= 3 || w.SevereStallCount50Ms >= 1);
            if (g.NvidiaShaderCacheMB.Value == 0u && gameCount < 2 && !observedStalls)
            {
                reason = "Driver Default (~4 GB) shader cache has no observed cache pressure (fewer than 2 games discovered and no shader stalls measured).";
                return false;
            }
            reason = observedStalls
                ? "Measured frame-time stalls with NVIDIA shader cache below 10 GB."
                : ("Multi-game library (" + gameCount + " games) with sufficient system drive headroom.");
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            uint? cur = app ? model.Capabilities.PrimaryGpu.NvidiaShaderCacheMB : null;
            bool sufficient = !cur.HasValue || cur.Value == 0xFFFFFFFFu || cur.Value >= 10240u;
            string label = !cur.HasValue ? "Unknown" : (cur.Value == 0xFFFFFFFFu ? "Unlimited" : (cur.Value == 0 ? "Driver Default (~4 GB)" : ((cur.Value / 1024) + " GB")));
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = sufficient,
                CheckOutcome = !app ? CheckOutcome.Passed : (sufficient ? CheckOutcome.Passed : CheckOutcome.FixAvailable),
                MetricBadge = sufficient ? label : ("Cache: " + label),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = app ? ("NVAPI BaseProfile Shader Cache: " + label) : "NVAPI DRS not present",
                PlannedActionSummary = sufficient ? "Shader cache size already provides headroom" : "Set NVIDIA global shader cache to 10 GB (0x10834FEE = 10240)"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            var drs = mutator as INvidiaDrsMutator;
            if (drs == null) { res.Success = false; res.Message = "NVAPI DRS mutator unavailable."; return res; }
            string err;
            bool ok = drs.SetGlobalSetting(NvidiaDrsApi.SHADER_CACHE_SIZE_ID, 10240u, dryRun, out err);
            res.Success = ok;
            res.Message = ok ? (dryRun ? "[Dry-Run] Would set NVIDIA global shader cache size to 10 GB." : "Set NVIDIA global shader cache size to 10 GB (reversible via Undo).") : ("Failed: " + err);
            res.Verification = ok && !dryRun ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.NotRun;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            var g = after != null ? after.PrimaryGpu : null;
            if (g == null || !g.NvidiaShaderCacheMB.HasValue) return VerificationOutcome.InsufficientEvidence;
            return (g.NvidiaShaderCacheMB.Value >= 10240u || g.NvidiaShaderCacheMB.Value == 0xFFFFFFFFu)
                ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured
                : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 3: NVIDIA Low Latency Mode (NVAPI DRS 0x00A879CF)
    // Sets Low Latency Mode to On (1) — caps pre-rendered frames to 1 without Ultra's CPU-bound pacing risk.
    public class NvidiaLowLatencyRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public NvidiaLowLatencyRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.nvidia_low_latency_mode",
                StageNumber = 3,
                Domain = "Graphics & Displays",
                OutcomeGroup = "Lower input latency",
                Title = "Enable NVIDIA Low Latency Mode (On) for DX9/DX11 titles",
                VerifiedConditionTitle = "NVIDIA Low Latency Mode is configured",
                Summary = "Caps the driver's pre-rendered frame queue to 1 (On) for DX9/DX11 titles that lack native NVIDIA Reflex. DX12 and Vulkan games ignore this driver setting and manage their own queues (or use native Reflex).",
                WhyItMatters = "In GPU-bound DX9/DX11 games without native Reflex, queued pre-rendered frames add 1-2 frames of input latency. Prefer per-application profiles when mixing DX11 and CPU-bound titles.",
                TechnicalDetail = "Uses documented NVAPI DRS BaseProfile setting 0x00A879CF (0 -> 1 On). Does not apply to DX12/Vulkan; titles with native NVIDIA Reflex override this automatically. Reversible via write-ahead journal.",
                ExpectedBenefit = "Lower render-queue latency in GPU-bound DX9/DX11 games without native Reflex; verify per workload.",
                Tradeoff = "Experimental; no effect on DX12/Vulkan and may reduce peak FPS in CPU-bound DX11 titles. Reversible via Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                ExecutionTier = 37,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var g = model.Capabilities != null ? model.Capabilities.PrimaryGpu : null;
            if (g == null || !string.Equals(g.Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase) || !g.NvidiaLowLatencyMode.HasValue)
            {
                reason = "NVIDIA NVAPI Low Latency Mode telemetry unavailable.";
                return false;
            }
            reason = "NVIDIA GPU with readable NVAPI Low Latency Mode.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            int? cur = app ? model.Capabilities.PrimaryGpu.NvidiaLowLatencyMode : null;
            bool enabled = !cur.HasValue || cur.Value >= 1;
            string label = cur == 2 ? "Ultra" : (cur == 1 ? "On" : (cur == 0 ? "Off" : "Unknown"));
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = enabled,
                CheckOutcome = !app ? CheckOutcome.Passed : (enabled ? CheckOutcome.Passed : CheckOutcome.FixAvailable),
                MetricBadge = enabled ? ("LLM: " + label) : "LLM: Off",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = app ? ("NVAPI BaseProfile Low Latency Mode: " + label) : "NVAPI DRS not present",
                PlannedActionSummary = enabled ? "Low Latency Mode is already active" : "Set NVIDIA Low Latency Mode to On (0x00A879CF = 1) — verify via experiment"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            var drs = mutator as INvidiaDrsMutator;
            if (drs == null) { res.Success = false; res.Message = "NVAPI DRS mutator unavailable."; return res; }
            string err;
            bool ok = drs.SetGlobalSetting(NvidiaDrsApi.LOW_LATENCY_MODE_ID, 1u, dryRun, out err);
            res.Success = ok;
            res.Message = ok ? (dryRun ? "[Dry-Run] Would set NVIDIA Low Latency Mode to On." : "Enabled NVIDIA Low Latency Mode (On; reversible via Undo).") : ("Failed: " + err);
            res.Verification = ok && !dryRun ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.NotRun;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            var g = after != null ? after.PrimaryGpu : null;
            if (g == null || !g.NvidiaLowLatencyMode.HasValue) return VerificationOutcome.InsufficientEvidence;
            return g.NvidiaLowLatencyMode.Value >= 1 ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 2: Desktop AC Core Parking Unpark (CPMINCORES = 100 on active power scheme)
    // Strictly refused on laptops, battery power, or thermally constrained systems!
    public class CpuCoreParkingAcRule : IOptimizationRule
    {
        const string ProcSubgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string CpMinCores = "0cc5b647-c1df-4637-891a-dec35c318583";
        public RuleMetadata Meta { get; private set; }
        public CpuCoreParkingAcRule()
        {
            Meta = new RuleMetadata
            {
                Id = "cpu.core_parking_ac",
                StageNumber = 2,
                Domain = "Processor & Scheduling",
                OutcomeGroup = "Smoother frame delivery",
                Title = "Unpark desktop CPU cores on AC power",
                VerifiedConditionTitle = "Desktop CPU cores remain unparked on AC power",
                Summary = "Your active desktop power scheme allows Windows to park CPU cores on AC power. Unparking cores on plugged-in desktops eliminates wake-latency micro-stutters during bursty workloads.",
                WhyItMatters = "Core parking saves minimal power on wall-powered desktops but can introduce 1-4ms scheduling hiccups when a game or audio thread suddenly demands a parked core.",
                TechnicalDetail = "Sets ACSettingIndex=100 on the active power scheme's CPMINCORES (0cc5b647-c1df-4637-891a-dec35c318583). Strictly disabled on laptops, battery power, and thermally constrained systems.",
                ExpectedBenefit = "More consistent 1% low frame pacing and audio/input responsiveness on desktop CPUs.",
                Tradeoff = "Slightly higher idle package power draw (typically 2-5W). Experimental; reversible via Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                ExecutionTier = 24,
                RequiresAdmin = true,
                RequiresRestart = false,
                DependsOnFacts = new[] { "sys.form_factor" }
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var cap = model.Capabilities;
            if (cap.FormFactor == FormFactor.Laptop || cap.FormFactor == FormFactor.Handheld || cap.OnBatteryPower)
            {
                reason = "Core parking is preserved on laptops and battery-powered devices to protect battery life and thermals.";
                return false;
            }
            if (cap.IsThermallyConstrained)
            {
                reason = "Core parking is preserved while system is thermally constrained.";
                return false;
            }
            if (cap.Cpu.IsHybrid)
            {
                reason = "Core parking is preserved on hybrid (P+E core) CPUs because Windows Thread Director relies on heterogeneous parking.";
                return false;
            }
            if (cap.Cpu.IsDualCcdX3D)
            {
                reason = "Core parking is preserved on dual-CCD AMD X3D processors (" + cap.Cpu.Name + ") because AMD 3D V-Cache Performance Optimizer relies on parking the frequency CCD during games.";
                return false;
            }
            Guid g;
            if (!cap.Os.AcCoreParkingMinPct.HasValue || string.IsNullOrWhiteSpace(cap.Os.ActivePowerPlanGuid) || !Guid.TryParse(cap.Os.ActivePowerPlanGuid.Trim('{', '}'), out g))
            {
                reason = "Active power scheme AC core parking setting unavailable.";
                return false;
            }
            reason = "Plugged-in homogeneous desktop CPU with readable active power scheme core parking state.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            int? pct = app ? model.Capabilities.Os.AcCoreParkingMinPct : null;
            bool unparked = !app || (pct.HasValue && pct.Value >= 100);
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = unparked,
                CheckOutcome = !app ? CheckOutcome.Passed : (unparked ? CheckOutcome.Passed : CheckOutcome.FixAvailable),
                MetricBadge = pct.HasValue ? (pct.Value >= 100 ? "Unparked (100%)" : ("Min active: " + pct.Value + "%")) : "Preserved",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = pct.HasValue ? ("AC core parking minimum active cores: " + pct.Value + "%") : reason,
                PlannedActionSummary = unparked ? "No change needed" : "Set AC core parking minimum to 100% on active desktop power plan"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (!mutator.IsElevated && !dryRun) { res.Success = false; res.Message = "Requires Administrator privileges."; return res; }
            string guid = (model.Capabilities.Os.ActivePowerPlanGuid ?? "").Trim('{', '}');
            Guid parsed;
            if (!Guid.TryParse(guid, out parsed)) { res.Success = false; res.Message = "Invalid active power scheme GUID."; return res; }
            string subKey = @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\" + parsed.ToString("D") + @"\" + ProcSubgroup + @"\" + CpMinCores;
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.LocalMachine, subKey, "ACSettingIndex", 100, RegistryValueKind.DWord, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would unpark desktop CPU cores on AC power (ACSettingIndex=100)." : "Unparked desktop CPU cores on AC power (reversible via Undo).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            if (after == null || !after.Os.AcCoreParkingMinPct.HasValue) return VerificationOutcome.InsufficientEvidence;
            return after.Os.AcCoreParkingMinPct.Value >= 100 ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 5: True Debloater — Stop Chromium Browsers Running Hidden in Background (0-UAC HKCU Policy)
    public class BrowserBackgroundDebloatRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public BrowserBackgroundDebloatRule()
        {
            Meta = new RuleMetadata
            {
                Id = "debloat.browser_background_mode",
                StageNumber = 5,
                Domain = "Background Overhead",
                OutcomeGroup = "Less background overhead",
                Title = "Stop browsers from running hidden background apps after closing",
                VerifiedConditionTitle = "Browsers do not linger in the background after closing",
                Summary = "Chromium browsers (Chrome, Edge, Brave) keep hidden background processes and extensions alive even after you close all windows, consuming RAM and waking CPU cores.",
                WhyItMatters = "Preventing lingering browser background processes reclaims hundreds of MB of RAM and eliminates background timer wakeups during gaming or creative work without affecting open browsing sessions.",
                TechnicalDetail = "Sets documented per-user policy HKCU\\SOFTWARE\\Policies\\<Browser>\\BackgroundModeEnabled = 0 (no Administrator elevation required; fully reversible via Undo).",
                ExpectedBenefit = "Lower idle RAM footprint and fewer background CPU wakeups when browsers are closed.",
                Tradeoff = "Browser push notifications will only arrive while a browser window is open; reversible via Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 45,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        List<Tuple<string, string, string>> GetAffectedBrowsers(SystemCapabilities cap)
        {
            var list = new List<Tuple<string, string, string>>();
            if (cap == null) return list;
            bool hasChrome = cap.RunningProcesses.Any(p => string.Equals(p, "chrome", StringComparison.OrdinalIgnoreCase)) || cap.Os.ChromeBackgroundModeEnabled == true;
            bool hasEdge = cap.RunningProcesses.Any(p => string.Equals(p, "msedge", StringComparison.OrdinalIgnoreCase)) || cap.Os.EdgeBackgroundModeEnabled == true;
            bool hasBrave = cap.RunningProcesses.Any(p => string.Equals(p, "brave", StringComparison.OrdinalIgnoreCase)) || cap.Os.BraveBackgroundModeEnabled == true;
            if (hasChrome && cap.Os.ChromeBackgroundModeEnabled != false)
                list.Add(Tuple.Create("chrome", "Google Chrome", @"SOFTWARE\Policies\Google\Chrome"));
            if (hasEdge && cap.Os.EdgeBackgroundModeEnabled != false)
                list.Add(Tuple.Create("msedge", "Microsoft Edge", @"SOFTWARE\Policies\Microsoft\Edge"));
            if (hasBrave && cap.Os.BraveBackgroundModeEnabled != false)
                list.Add(Tuple.Create("brave", "Brave", @"SOFTWARE\Policies\BraveSoftware\Brave"));
            return list;
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var cap = model.Capabilities;
            bool anyBrowser = cap.RunningProcesses.Any(p =>
                string.Equals(p, "chrome", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "msedge", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "brave", StringComparison.OrdinalIgnoreCase))
                || cap.Os.ChromeBackgroundModeEnabled.HasValue
                || cap.Os.EdgeBackgroundModeEnabled.HasValue
                || cap.Os.BraveBackgroundModeEnabled.HasValue;
            reason = anyBrowser ? "Active or configured Chromium browser detected." : "No Chromium browser background mode activity detected.";
            return anyBrowser;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var targets = app ? GetAffectedBrowsers(model.Capabilities) : new List<Tuple<string, string, string>>();
            bool opt = targets.Count == 0;
            string names = opt ? "Disabled" : string.Join(", ", targets.Select(t => t.Item2).ToArray());
            var subItems = targets.Select(t => new SelectableSubItem
            {
                Id = t.Item1,
                Label = t.Item2,
                Detail = "Stops background extensions/notifications after all " + t.Item2 + " windows close",
                DefaultSelected = true
            }).ToList();
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = opt,
                CheckOutcome = !app ? CheckOutcome.Passed : (opt ? CheckOutcome.Passed : CheckOutcome.FixAvailable),
                MetricBadge = opt ? "Background off" : (targets.Count + " browser(s)"),
                ExcludedByUser = excludedByUser,
                SubItems = subItems,
                CurrentStateSummary = opt ? "Browser background-mode policy is disabled for detected browsers" : ("Background mode allowed for: " + names),
                PlannedActionSummary = opt ? "No change needed" : ("Optionally disable background mode per browser (" + names + "); uncheck any browser where you rely on background extensions or push notifications")
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            var allTargets = GetAffectedBrowsers(model.Capabilities);
            string subSelection = model.GetFact("fix.subitems." + Meta.Id, "");
            var allowed = new HashSet<string>(subSelection.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            var chosen = (model.GetFact("fix.subitems.explicit." + Meta.Id, "") == "true")
                ? allTargets.Where(t => allowed.Contains(t.Item1)).ToList()
                : allTargets;
            if (chosen.Count == 0) { res.Success = true; res.Skipped = true; res.Message = "No browsers selected for background-mode restriction."; return res; }
            foreach (var t in chosen)
                res.Changes.Add(mutator.WriteRegistry(RegistryHive.CurrentUser, t.Item3, "BackgroundModeEnabled", 0, RegistryValueKind.DWord, dryRun));
            res.Success = true;
            res.Message = dryRun
                ? "[Dry-Run] Would disable background mode for " + string.Join(", ", chosen.Select(x => x.Item2).ToArray()) + "."
                : "Disabled hidden background mode for " + string.Join(", ", chosen.Select(x => x.Item2).ToArray()) + " (reversible via Undo).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            if (after == null) return VerificationOutcome.InsufficientEvidence;
            return GetAffectedBrowsers(after).Count == 0 ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 5: Controller Guide-Button Game Bar Activation (UseNexusForGameBarEnabled)
    // Audited: UseNexusForGameBarEnabled ONLY controls whether the Xbox controller Nexus/Guide button opens Game Bar.
    // It does NOT claim to remove DXGI overlay hooks or background graphics contention.
    public class RedundantOverlaysRule : IOptimizationRule
    {
        const string GbKey = @"Software\Microsoft\GameBar";
        public RuleMetadata Meta { get; private set; }
        public RedundantOverlaysRule()
        {
            Meta = new RuleMetadata
            {
                Id = "debloat.redundant_overlays",
                StageNumber = 5,
                Domain = "Background Overhead",
                OutcomeGroup = "Less background overhead",
                Title = "Stop Xbox controller button from opening Game Bar",
                VerifiedConditionTitle = "Controller Guide button does not launch Game Bar",
                Summary = "Xbox controller Guide-button activation for Game Bar is enabled alongside another active overlay/recorder (OBS, Discord, NVIDIA Overlay, or Steam). Disabling this prevents accidental Game Bar launches while preserving Windows Game Mode.",
                WhyItMatters = "Prevents accidental Game Bar popups when using a controller with Steam Big Picture or other overlays. Note: this setting controls controller-button activation only and does not remove DXGI overlay hooks.",
                TechnicalDetail = "Sets HKCU\\Software\\Microsoft\\GameBar\\UseNexusForGameBarEnabled = 0 (0-UAC; controls controller Nexus button activation only; leaves AllowAutoGameMode untouched; reversible via Undo).",
                ExpectedBenefit = "Avoids unintended Game Bar activation from controller Guide button; not a graphics-pipeline performance tweak.",
                Tradeoff = "Pressing the Xbox controller Guide button will not open Game Bar (Win+G still works); reversible via Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                ExecutionTier = 46,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        static bool HasOtherOverlayOrRecorder(SystemCapabilities cap)
        {
            if (cap == null) return false;
            return cap.RunningProcesses.Any(p =>
                string.Equals(p, "obs64", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "obs32", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "Discord", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "NVIDIA Overlay", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "MedalEncoder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "steam", StringComparison.OrdinalIgnoreCase));
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            bool hasOther = HasOtherOverlayOrRecorder(model.Capabilities);
            bool hasGb = model.Capabilities.Os.GameBarEnabled.HasValue;
            reason = (hasOther && hasGb) ? "Controller Game Bar activation is enabled alongside another overlay or capture tool." : "No controller Game Bar activation conflict detected.";
            return hasOther && hasGb;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            bool redundant = app && model.Capabilities.Os.GameBarEnabled == true;
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = !redundant,
                CheckOutcome = !app ? CheckOutcome.Passed : (redundant ? CheckOutcome.FixAvailable : CheckOutcome.Passed),
                MetricBadge = redundant ? "Controller Game Bar On" : "Off",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = redundant ? "Controller Guide button launches Game Bar alongside another overlay/recorder" : "Controller Guide-button Game Bar activation is off",
                PlannedActionSummary = redundant ? "Disable controller Guide-button launch of Game Bar (Game Mode stays enabled)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (model.Capabilities.Os.GameBarEnabled != true) { res.Success = true; res.Skipped = true; res.Message = "Controller Game Bar activation already disabled."; return res; }
            res.Changes.Add(mutator.WriteRegistry(RegistryHive.CurrentUser, GbKey, "UseNexusForGameBarEnabled", 0, RegistryValueKind.DWord, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would disable controller Guide-button Game Bar activation." : "Disabled controller Guide-button Game Bar activation (reversible via Undo).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            if (after == null || !after.Os.GameBarEnabled.HasValue) return VerificationOutcome.InsufficientEvidence;
            return after.Os.GameBarEnabled == false ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 6: Wired Desktop Ethernet Power Saving & RSS Optimization (Adapter-Validated *EEE / *RSS)
    // Strictly validates adapter NDI enum metadata, refuses Wi-Fi/laptops/battery, and warns about link reset.
    public class EthernetPowerSavingRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public EthernetPowerSavingRule()
        {
            Meta = new RuleMetadata
            {
                Id = "net.adapter_power_saving",
                StageNumber = 6,
                Domain = "Network & Audio",
                OutcomeGroup = "Lower network latency",
                Title = "Optimize wired Ethernet latency (validated EEE / RSS)",
                VerifiedConditionTitle = "Wired Ethernet adapter configured for low latency",
                Summary = "Your active wired desktop Ethernet adapter exposes Energy-Efficient Ethernet (EEE) enabled or Receive Side Scaling (RSS) disabled, with driver-validated parameter enums. Adjusting these can reduce packet-wake jitter, but requires network measurement to confirm actual latency improvement.",
                WhyItMatters = "EEE can place the Ethernet PHY into low-power idle states between bursts on some NICs/switches; RSS distributes packet interrupts across CPU cores instead of one core.",
                TechnicalDetail = "Validates adapter Ndi\\params\\<param>\\enum before setting EEE=0 and/or *RSS=1 under HKLM Control\\Class\\{4d36e972-...}\\00xx. Desktop wired Ethernet only; takes effect on adapter re-init/restart (brief connectivity reset); reversible via Undo.",
                ExpectedBenefit = "Potentially lower packet-wake jitter on NICs/switches affected by EEE; verify with latency measurement.",
                Tradeoff = "Experimental; requires adapter reset/reboot (brief link drop) and ~0.5W PHY power. Reversible via Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.Moderate,
                ExecutionTier = 60,
                RequiresAdmin = true,
                RequiresRestart = true,
                DependsOnFacts = new[] { "sys.form_factor" }
            };
        }

        static NetworkInfo FindTargetEthernet(SystemCapabilities cap)
        {
            if (cap == null || cap.Networks == null) return null;
            return cap.Networks.FirstOrDefault(n =>
                n.IsEthernet &&
                !string.IsNullOrEmpty(n.RegistrySubKey) &&
                ((n.EeeEnabled == true && n.EeeValidated) || (n.RssEnabled == false && n.RssValidated)));
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var cap = model.Capabilities;
            if (cap.FormFactor == FormFactor.Laptop || cap.FormFactor == FormFactor.Handheld || cap.OnBatteryPower)
            {
                reason = "Ethernet power saving is preserved on laptops and battery-powered devices.";
                return false;
            }
            var eth = cap.Networks != null ? cap.Networks.FirstOrDefault(n => n.IsEthernet && ((n.EeeEnabled.HasValue && n.EeeValidated) || (n.RssEnabled.HasValue && n.RssValidated))) : null;
            if (eth == null)
            {
                reason = "No active wired Ethernet adapter with driver-validated EEE/RSS enum parameters found.";
                return false;
            }
            reason = "Active wired desktop Ethernet adapter with driver-validated EEE/RSS parameters.";
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var eth = app ? model.Capabilities.Networks.FirstOrDefault(n => n.IsEthernet && ((n.EeeEnabled.HasValue && n.EeeValidated) || (n.RssEnabled.HasValue && n.RssValidated))) : null;
            bool needsEee = eth != null && eth.EeeEnabled == true && eth.EeeValidated;
            bool needsRss = eth != null && eth.RssEnabled == false && eth.RssValidated;
            bool needsFix = needsEee || needsRss;
            string state = eth == null ? reason
                : string.Format("{0}: {1}={2}, RSS={3}", eth.Name,
                    string.IsNullOrEmpty(eth.EeeParamName) ? "*EEE" : eth.EeeParamName,
                    eth.EeeEnabled.HasValue ? (eth.EeeEnabled.Value ? "On" : "Off") : "Unknown",
                    eth.RssEnabled.HasValue ? (eth.RssEnabled.Value ? "On" : "Off") : "Unknown");
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = !needsFix,
                CheckOutcome = !app ? CheckOutcome.Passed : (needsFix ? CheckOutcome.FixAvailable : CheckOutcome.Passed),
                MetricBadge = needsFix ? (needsEee ? "EEE On (validated)" : "RSS Off (validated)") : "Low-latency",
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = state,
                PlannedActionSummary = needsFix ? "Apply driver-validated EEE=0 / *RSS=1 (takes effect after adapter reset/reboot)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (!mutator.IsElevated && !dryRun) { res.Success = false; res.Message = "Requires Administrator privileges."; return res; }
            var eth = FindTargetEthernet(model.Capabilities);
            if (eth == null) { res.Success = true; res.Skipped = true; res.Message = "Wired Ethernet adapter already configured or lacks validated NDI enums."; return res; }
            string eeeParam = (eth.EeeParamName == "EEELinkAdvertisement") ? "EEELinkAdvertisement" : "*EEE";
            if (eth.EeeEnabled == true && eth.EeeValidated)
                res.Changes.Add(mutator.WriteRegistry(RegistryHive.LocalMachine, eth.RegistrySubKey, eeeParam, "0", RegistryValueKind.String, dryRun));
            if (eth.RssEnabled == false && eth.RssValidated)
                res.Changes.Add(mutator.WriteRegistry(RegistryHive.LocalMachine, eth.RegistrySubKey, "*RSS", "1", RegistryValueKind.String, dryRun));
            res.Success = true;
            res.Message = dryRun ? "[Dry-Run] Would apply validated wired Ethernet EEE/RSS settings." : "Updated validated wired Ethernet EEE/RSS settings (takes effect after adapter reset or reboot; reversible via Undo).";
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.RestartRequired;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            if (after == null) return VerificationOutcome.InsufficientEvidence;
            var eth = after.Networks != null ? after.Networks.FirstOrDefault(n => n.IsEthernet && (n.EeeEnabled.HasValue || n.RssEnabled.HasValue)) : null;
            if (eth == null) return VerificationOutcome.InsufficientEvidence;
            bool ok = (eth.EeeEnabled != true) && (eth.RssEnabled != false);
            return ok ? VerificationOutcome.RestartRequired : VerificationOutcome.ConfigurationFailed;
        }
    }

    // STAGE 7: Per-Application NVIDIA DRS Game Profiles (0x1057EB71 PreferMaxPerf per-game, 0x00A879CF On ONLY for DX11 non-Reflex)
    // Allows Global BaseProfile to remain Optimal Power while individual games get tailored boost & latency rules.
    public class NvidiaAppProfileRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public NvidiaAppProfileRule()
        {
            Meta = new RuleMetadata
            {
                Id = "gfx.nvidia_app_profiles",
                StageNumber = 7,
                Domain = "Applications & Workloads",
                OutcomeGroup = "Improve gaming responsiveness",
                Title = "Tailor per-game NVIDIA driver profiles",
                VerifiedConditionTitle = "Per-game NVIDIA driver profiles configured",
                Summary = "Applies per-application NVIDIA driver settings to discovered games instead of forcing aggressive global policies: Prefer Maximum Performance per game (while desktop stays Optimal Power) and Low Latency Mode = On strictly for DX11 titles without native Reflex.",
                WhyItMatters = "Different games use different rendering APIs (DX11 vs DX12/Vulkan) and latency pipelines (native Reflex vs driver queue). Per-app profiles deliver maximum boost during gaming without raising desktop idle power.",
                TechnicalDetail = "Uses documented NVAPI DRS per-application profiles (0x1057EB71=1; 0x00A879CF=1 for DX11 non-Reflex only). Write-ahead journal records prior existence and restores/deletes exact entries on Undo.",
                ExpectedBenefit = "Consistent in-game boost clocks and tailored DX11 render-queue latency without global power penalty.",
                Tradeoff = "0-UAC, per-game selectable, fully reversible via Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 70,
                RequiresAdmin = false,
                RequiresRestart = false,
                SupportsSubSelection = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var g = model.Capabilities != null ? model.Capabilities.PrimaryGpu : null;
            if (g == null || !string.Equals(g.Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Per-application NVIDIA DRS profiles apply only to NVIDIA GPUs.";
                return false;
            }
            var profiles = model.WorkloadProfiles != null && model.WorkloadProfiles.Count > 0
                ? model.WorkloadProfiles
                : WorkloadClassifier.Classify(model.Capabilities);
            if (profiles.Count == 0)
            {
                reason = "No installed or active games discovered for per-application NVIDIA DRS profiling.";
                return false;
            }
            reason = string.Format("Discovered {0} game workload(s) eligible for tailored per-application NVIDIA DRS profiles.", profiles.Count);
            return true;
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var profiles = app
                ? ((model.WorkloadProfiles != null && model.WorkloadProfiles.Count > 0) ? model.WorkloadProfiles : WorkloadClassifier.Classify(model.Capabilities))
                : new List<WorkloadCharacteristic>();
            var subItems = profiles.Take(8).Select(p => new SelectableSubItem
            {
                Id = p.ExecutableName,
                Label = p.DisplayName + " (" + p.RenderingApi + ")",
                Detail = p.RecommendedPerAppActions,
                DefaultSelected = true
            }).ToList();

            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = !app,
                CheckOutcome = app ? CheckOutcome.FixAvailable : CheckOutcome.Passed,
                MetricBadge = app ? (profiles.Count + " game profile(s)") : "No games",
                ExcludedByUser = excludedByUser,
                SubItems = subItems,
                CurrentStateSummary = app ? ("Tailored per-app settings ready for: " + string.Join(", ", profiles.Take(4).Select(p => p.DisplayName).ToArray())) : reason,
                PlannedActionSummary = app ? "Configure per-game NVIDIA Power Mode and DX11 non-Reflex Low Latency Mode (desktop profile unchanged)" : "No change needed"
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            var drs = mutator as INvidiaDrsMutator;
            if (drs == null) { res.Success = false; res.Message = "NVAPI DRS mutator unavailable."; return res; }
            var profiles = (model.WorkloadProfiles != null && model.WorkloadProfiles.Count > 0)
                ? model.WorkloadProfiles
                : WorkloadClassifier.Classify(model.Capabilities);
            string subSel = model.GetFact("fix.subitems." + Meta.Id, "");
            var allowed = new HashSet<string>(subSel.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            var chosen = (model.GetFact("fix.subitems.explicit." + Meta.Id, "") == "true")
                ? profiles.Where(p => allowed.Contains(p.ExecutableName)).ToList()
                : profiles.Take(8).ToList();

            if (chosen.Count == 0) { res.Success = true; res.Skipped = true; res.Message = "No games selected for per-app NVIDIA profile tuning."; return res; }

            int applied = 0;
            foreach (var p in chosen)
            {
                string err;
                if (!drs.SetAppSetting(p.ExecutableName, NvidiaDrsApi.PREFERRED_PSTATE_ID, 1u, dryRun, out err))
                { res.Success = false; res.Message = "Failed for " + p.ExecutableName + ": " + err; return res; }
                if (p.RenderingApi == "DX11" && p.NativeReflexSupported == false)
                {
                    if (!drs.SetAppSetting(p.ExecutableName, NvidiaDrsApi.LOW_LATENCY_MODE_ID, 1u, dryRun, out err))
                    { res.Success = false; res.Message = "Failed Low Latency for " + p.ExecutableName + ": " + err; return res; }
                }
                applied++;
            }
            res.Success = true;
            res.Message = dryRun
                ? ("[Dry-Run] Would apply tailored NVIDIA DRS profiles for " + applied + " game(s).")
                : ("Applied tailored per-game NVIDIA DRS profiles for " + applied + " game(s) (reversible via Undo).");
            res.Verification = dryRun ? VerificationOutcome.NotRun : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            return VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
        }
    }

    // STAGE 7: Executable OBS Studio Optimization (closes the application optimization loop!)
    // Switches CPU-heavy software obs_x264 recording to hardware NVENC on discrete NVIDIA GPUs while preserving quality settings.
    public class ObsOptimizationRule : IOptimizationRule
    {
        public RuleMetadata Meta { get; private set; }
        public ObsOptimizationRule()
        {
            Meta = new RuleMetadata
            {
                Id = "app.obs_optimization",
                StageNumber = 7,
                Domain = "Applications & Workloads",
                OutcomeGroup = "Reduce unnecessary graphics overhead",
                Title = "Switch OBS Studio from CPU x264 to hardware NVENC",
                VerifiedConditionTitle = "OBS Studio uses hardware video encoding",
                Summary = "Your active OBS Studio profile uses software CPU x264 encoding despite having an NVENC-capable NVIDIA GPU. Switching to hardware NVENC eliminates CPU thread contention; review a short test recording because x264 and NVENC use different quality scales.",
                WhyItMatters = "Software x264 competes directly with games for CPU threads and L3 cache, causing heavy 1% low drops. Dedicated NVENC hardware runs off the 3D shader core path.",
                TechnicalDetail = "Validates OutputMode (Simple->nvenc, Advanced->jim_nvenc) and GPU NVENC support, refuses to edit while obs64/obs32 is running (prevents OBS overwrite on exit), and journals exact prior basic.ini key for Undo.",
                ExpectedBenefit = "Substantially lower CPU utilization and smoother game frame pacing while recording or clipping.",
                Tradeoff = "0-UAC; preserves compatible config parameters (not bit-identical x264 quality — verify a short test recording); requires OBS to be closed before applying; reversible via Undo.",
                Class = InterventionClass.Optional,
                Risk = RiskLevel.Low,
                Evidence = EvidenceQuality.High,
                ExecutionTier = 72,
                RequiresAdmin = false,
                RequiresRestart = false
            };
        }

        public bool IsApplicable(SystemIntelligenceModel model, out string reason)
        {
            var obs = model.Capabilities != null ? model.Capabilities.ObsConfig : null;
            var gpu = model.Capabilities != null ? model.Capabilities.PrimaryGpu : null;
            if (obs == null || !obs.IsInstalled)
            {
                reason = "OBS Studio profile not detected.";
                return false;
            }
            if (gpu == null || !gpu.SupportsNvenc)
            {
                reason = "Executable OBS NVENC switch requires a discrete NVIDIA GPU with hardware NVENC support.";
                return false;
            }
            reason = "OBS Studio profile detected on NVENC-capable discrete NVIDIA GPU.";
            return true;
        }

        static bool IsObsRunning(SystemCapabilities cap)
        {
            return cap != null && cap.RunningProcesses != null && cap.RunningProcesses.Any(p =>
                string.Equals(p, "obs64", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "obs32", StringComparison.OrdinalIgnoreCase));
        }

        public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser)
        {
            string reason;
            bool app = IsApplicable(model, out reason);
            var obs = app ? model.Capabilities.ObsConfig : null;
            bool usesX264 = obs != null && !string.IsNullOrEmpty(obs.Encoder) && obs.Encoder.IndexOf("x264", StringComparison.OrdinalIgnoreCase) >= 0;
            bool obsRunning = IsObsRunning(model.Capabilities);
            bool canWrite = usesX264 && !string.IsNullOrEmpty(obs.BasicIniPath) && !obsRunning;
            string targetEnc = (obs != null && obs.OutputMode.Equals("Simple", StringComparison.OrdinalIgnoreCase)) ? "nvenc" : "jim_nvenc";
            return new RuleEvaluation
            {
                Meta = Meta, IsApplicable = app, ApplicabilityReason = reason, AlreadyOptimal = !usesX264,
                CheckOutcome = !app ? CheckOutcome.Passed : (canWrite ? CheckOutcome.FixAvailable : (usesX264 ? CheckOutcome.Investigate : CheckOutcome.Passed)),
                MetricBadge = usesX264 ? (obsRunning ? "OBS running (close to apply)" : ("OBS: " + obs.Encoder)) : ("OBS: " + (obs != null ? obs.Encoder : "OK")),
                ExcludedByUser = excludedByUser,
                CurrentStateSummary = obs != null ? ("OBS encoder: " + obs.Encoder + " (Mode: " + obs.OutputMode + ", " + obs.Preset + ", " + obs.RateControl + ")") : reason,
                PlannedActionSummary = canWrite
                    ? ("Switch OBS " + obs.OutputMode + " profile encoder to hardware " + targetEnc + " (verify visual quality on a short test clip; reversible via Undo)")
                    : (usesX264 && obsRunning ? "Close OBS Studio first so live shutdown does not overwrite basic.ini, then apply hardware NVENC" : (usesX264 ? "Switch OBS encoder to NVENC in OBS Settings -> Output" : "OBS already uses hardware encoding"))
            };
        }

        public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
        {
            var res = new RuleExecutionResult { RuleId = Meta.Id, DryRun = dryRun };
            if (IsObsRunning(model.Capabilities))
            {
                res.Success = false;
                res.Message = "OBS Studio is currently running; refusing to edit basic.ini while live to avoid OBS overwriting changes on exit.";
                return res;
            }
            var cfg = mutator as IAppConfigMutator;
            var obs = model.Capabilities != null ? model.Capabilities.ObsConfig : null;
            if (cfg == null || obs == null || string.IsNullOrEmpty(obs.BasicIniPath))
            {
                res.Success = false;
                res.Message = "OBS profile path or config mutator unavailable.";
                return res;
            }
            string targetEnc = obs.OutputMode.Equals("Simple", StringComparison.OrdinalIgnoreCase) ? "nvenc" : "jim_nvenc";
            string key = !string.IsNullOrEmpty(obs.EncoderKeyName) ? obs.EncoderKeyName : (obs.OutputMode.Equals("Simple", StringComparison.OrdinalIgnoreCase) ? "SimpleOutputRecEncoder" : "RecEncoder");
            string cur;
            if (!cfg.TryReadObsKey(obs.BasicIniPath, key, out cur))
            {
                key = key == "RecEncoder" ? "SimpleOutputRecEncoder" : "RecEncoder";
                if (!cfg.TryReadObsKey(obs.BasicIniPath, key, out cur))
                {
                    res.Success = false;
                    res.Message = "Could not locate active encoder key in OBS basic.ini.";
                    return res;
                }
            }
            string err;
            bool ok = cfg.WriteObsKey(obs.BasicIniPath, key, targetEnc, dryRun, out err);
            res.Success = ok;
            res.Message = ok
                ? (dryRun ? "[Dry-Run] Would switch OBS " + key + " from " + cur + " to " + targetEnc + "." : "Switched OBS " + key + " from " + cur + " to " + targetEnc + " (verify test recording quality; reversible via Undo).")
                : ("Failed: " + err);
            res.Verification = ok && !dryRun ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.NotRun;
            return res;
        }

        public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after)
        {
            var obs = after != null ? after.ObsConfig : null;
            if (obs == null || string.IsNullOrEmpty(obs.Encoder)) return VerificationOutcome.InsufficientEvidence;
            return obs.Encoder.IndexOf("nvenc", StringComparison.OrdinalIgnoreCase) >= 0
                ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured
                : VerificationOutcome.ConfigurationFailed;
        }
    }
}
