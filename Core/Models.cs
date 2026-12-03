using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;

namespace Eve.Core
{
    public enum OperationVerdict
    {
        Verified,          // Post-change state independently confirms the requested configuration
        RestartRequired,   // Configuration present; effect cannot be confirmed until restart
        Failed,            // Operation failed or post-change state does not match request
        Skipped,           // Nothing was changed (not needed, nothing selected, dry run)
        NotAttempted,      // Requested but never reached (earlier failure aborted the session)
        Unverified         // Applied, but available evidence cannot confirm it
    }

    public class OperationVerification
    {
        public string RuleId;
        public OperationVerdict Verdict;
        public string Detail = "";
    }

    public class SessionVerificationReport
    {
        public string SessionId = "";
        public List<OperationVerification> Operations = new List<OperationVerification>();
        public VerificationOutcome Overall = VerificationOutcome.NotRun;
        public bool BeforeEvidenceAvailable;
        public bool PerformanceMeasured = false;   // Configuration verification NEVER implies measured performance
        public string Summary = "";
    }

    public enum FormFactor { Unknown, Desktop, Laptop, Workstation, Handheld }
    public enum InterventionClass { Automatic, Optional, Guided }
    public enum JustificationTier { Supported, Applicable, Justified, Beneficial, VerifiedBeneficial }
    public enum RiskLevel { Low, Medium, High }
    public enum EvidenceQuality { High, Moderate, Low, HardwareDependent }
    public enum SystemCondition { RunningWell, ImprovementsAvailable, InvestigationNeeded, VerificationNeeded, AttentionNeeded, RestartRequired }

    public enum OperationMode
    {
        QuickVerify,
        ComprehensiveTriage,
        ActiveInvestigation,
        TuneAndVerify
    }

    public enum StageStatus
    {
        Pending,
        Investigating,
        Rechecking,
        Complete,
        Healthy,
        PartiallyChecked,
        Investigate,
        FixAvailable,
        MeasurementNeeded,
        Resolving,
        Verified,
        NotEvaluated
    }

    public enum CheckOutcome
    {
        Passed,
        Investigate,
        FixAvailable,
        MeasurementNeeded,
        Unsupported,
        Unimplemented
    }

    public enum SensorAvailability
    {
        Available,
        Unsupported,
        PermissionDenied,
        Unavailable,
        Error
    }

    public enum VerificationOutcome
    {
        NotRun,
        ImprovementVerified,
        ConfigVerifiedPerformanceUnmeasured,
        NoMeaningfulDifference,
        RegressionDetected,
        InsufficientEvidence,
        IncomparableWorkload,
        RestartRequired,
        PartiallyVerified,
        ConfigurationFailed
    }

    public enum DriftKind
    {
        None,
        RevertedOptimization,
        IntentionalUserOverride,
        DriverOrOsDefaultChanged,
        ObsoleteRule,
        HardwareChanged,
        ValidDifferentState
    }

    public class SensorReading
    {
        public string Key;
        public string Subsystem;
        public string Source;
        public SensorAvailability Availability = SensorAvailability.Unavailable;
        public double? NumericValue;
        public string StringValue;
        public string Units = "";
        public DateTime TimestampUtc = DateTime.UtcNow;
        public bool IsValid;
        public string Note = "";
    }

    public class GpuProcessActivity
    {
        public int Pid;
        public string ProcessName = "Unknown";
        public double Util3DPct;
        public double UtilEncodePct;
        public double UtilDecodePct;
        public double UtilCopyPct;
        public double TotalPct { get { return Util3DPct + UtilEncodePct + UtilDecodePct + UtilCopyPct; } }
    }

    public class CpuInfo
    {
        public string Name = "Unknown";
        public string Vendor = "Unknown";
        public int PhysicalCores = 0;
        public int LogicalThreads = 0;
        public bool HasSmt = false;
        public bool IsHybrid = false;
        public int L3CacheKB = 0;
        public int MaxClockMHz = 0;
        public double? UtilizationPct = null;

        [ScriptIgnore]
        public bool IsDualCcdX3D
        {
            get
            {
                string n = Name ?? "";
                return n.IndexOf("7900X3D", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       n.IndexOf("7950X3D", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       n.IndexOf("9900X3D", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       n.IndexOf("9950X3D", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
    }

    public class GpuInfo
    {
        public string Name = "Unknown";
        public string Vendor = "Unknown";
        public string DriverVersion = "Unknown";
        public bool IsIntegrated = false;
        public int PcieGenCurrent = -1;
        public int PcieWidthCurrent = -1;
        public double? TempC = null;
        public double? PowerDrawW = null;
        public double? PowerLimitW = null;
        public double? PowerMaxW = null;
        public int? ClockMHz = null;
        public int? MemClockMHz = null;
        public string PState = "Unknown";
        public int? FanPct = null;
        public int? UtilPct = null;
        public int? EncPct = null;
        public string ThrottleReasonHex = "";
        public bool? IsThermallyThrottled = null;
        public bool? MsiCustomAffinity = null;
        public int? VramTotalMB = null;
        public int? VramUsedMB = null;
        public double? HotspotTempC = null;
        public double? ThrottleTempLimitC = null;
        public double? GpuDedicatedUsedMB = null;
        public double? GpuSharedUsedMB = null;
        public int? NvidiaDrsPowerMode = null; // 0=Adaptive, 1=PreferMaxPerf, 5=OptimalPower
        public uint? NvidiaShaderCacheMB = null; // NVAPI 0x10834FEE: 0=Default, 10240=10GB, 102400=100GB, 0xFFFFFFFF=Unlimited
        public int? NvidiaLowLatencyMode = null; // NVAPI 0x00A879CF: 0=Off, 1=On, 2=Ultra
        public string DriverBranch = "";
        public string DeviceUuid = "";         // Stable NVML/adapter UUID for multi-GPU binding (stripped on export)
        public string PciBusId = "";           // Stable PCIe bus identifier
        public string PnpDeviceId = "";        // Windows PnP PCI device ID
        public List<GpuProcessActivity> ActiveGpuProcesses = new List<GpuProcessActivity>();

        [ScriptIgnore]
        public bool SupportsNvenc
        {
            get
            {
                if (!string.Equals(Vendor, "NVIDIA", StringComparison.OrdinalIgnoreCase) || IsIntegrated) return false;
                string n = (Name ?? "").ToUpperInvariant();
                // Discrete NVIDIA cards without NVENC hardware encoder silicon
                if (n.Contains("GT 1030") || n.Contains("GT 710") || n.Contains("GT 730") ||
                    n.Contains("MX110") || n.Contains("MX130") || n.Contains("MX150") ||
                    n.Contains("MX230") || n.Contains("MX250") || n.Contains("MX330") ||
                    n.Contains("MX350") || n.Contains("MX450") || n.Contains("MX550"))
                    return false;
                return true;
            }
        }
    }

    public class ServiceTelemetryInfo
    {
        public string Name = "";
        public string StartMode = "Unknown";
        public string State = "Unknown";
        public int ProcessId = 0;
        public double WorkingSetMB = 0;
        public double CpuSeconds = 0;
    }

    public class DisplayDeviceInfo
    {
        public string Name = "Unknown";
        public int Width = 0;
        public int Height = 0;
        public int RefreshHz = 0;
        public bool IsPrimary = false;
        public bool? VrrSupported = null;
    }

    public class StorageInfo
    {
        public string DriveLetter = "";
        public int DiskNumber = -1;
        public string Model = "";
        public string MediaType = "Unknown";
        public string BusType = "Unknown";
        public double SizeGB = 0;
        public double FreeGB = 0;
        public string HealthStatus = "Unknown";
        public bool? TrimSupported = null;
    }

    public class NetworkInfo
    {
        public string Name = "Unknown";
        public string Description = "Unknown";
        public bool IsEthernet = false;
        public string LinkSpeed = "Unknown";
        public string RegistrySubKey = ""; // HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-...}\00xx (stripped on export)
        public string EeeParamName = "*EEE"; // Adapter-specific NDI parameter name (*EEE or EEELinkAdvertisement)
        public bool EeeValidated = false;  // True only when Ndi\params\<EeeParamName>\enum confirms "0" is supported
        public bool RssValidated = false;  // True only when Ndi\params\*RSS\enum confirms "1" is supported
        public bool? EeeEnabled = null;    // Energy-Efficient Ethernet (*EEE / EEELinkAdvertisement)
        public bool? RssEnabled = null;    // Receive Side Scaling (*RSS)
    }

    public class AudioInfo
    {
        public int EqualizerApoHooks = 0;
        public bool HasBluetoothAudio = false;
        public List<string> ActiveRenderDevices = new List<string>();
    }

    public class StartupEntryInfo
    {
        public string Name = "";
        public string ExecutableName = ""; // Basename only (no personal paths)
        public string Scope = "HKCU";      // HKCU or HKLM
        public string Category = "Other";  // Launcher, OEM, CloudSync, Overlay, Other
    }

    public class ProcessMemoryGroup
    {
        public string ProcessName = "";
        public int InstanceCount = 0;
        public double TotalWorkingSetMB = 0;
        public double CpuPct = 0;          // Measured CPU utilization % (not inferred from memory!)
        public bool IsForeground = false;  // True when owning the active foreground window
    }

    public class ObsConfigInfo
    {
        public bool IsInstalled = false;
        public string ProfileName = "";
        public string BasicIniPath = "";       // Stripped on anonymization
        public string EncoderJsonPath = "";    // Stripped on anonymization
        public string OutputMode = "Unknown";  // Simple | Advanced | Unknown
        public string EncoderKeyName = "";     // Exact active INI key (RecEncoder vs SimpleOutputRecEncoder)
        public string EncoderSection = "";     // Exact active INI section ([AdvOut] vs [SimpleOutput])
        public string Encoder = "Unknown";
        public string Preset = "Unknown";
        public string RateControl = "Unknown";
        public bool? Lookahead = null;
        public bool? ReplayBufferEnabled = null;
    }

    public class OsInfo
    {
        public string ProductName = "Windows";
        public int BuildNumber = 0;
        public string ActivePowerPlanName = "Unknown";
        public string ActivePowerPlanGuid = "";
        public int? VbsStatus = null;
        public bool? HvciEnabled = null;
        public bool? GameModeEnabled = null;
        public bool? GameDvrEnabled = null;
        public bool? HagsEnabled = null;
        public bool? MpoDisabled = null;
        public bool? PowerThrottlingOff = null;
        public bool? GlobalTimerRes = null;
        public bool? SysMainDisabled = null;
        public bool? DiagTrackDisabled = null;
        public bool? MemoryCompressionEnabled = null;
        public bool? FseGloballyDisabled = null;
        public bool? TrimDisabled = null;
        public bool? Win11WindowedGamesEnabled = null;
        public int? AcCoreParkingMinPct = null;      // Active power scheme AC CPMINCORES (0..100; 100 = unparked)
        public bool? ChromeBackgroundModeEnabled = null;
        public bool? EdgeBackgroundModeEnabled = null;
        public bool? BraveBackgroundModeEnabled = null;
        public bool? GameBarEnabled = null;          // HKCU\Software\Microsoft\GameBar\UseNexusForGameBarEnabled
        public bool IsElevated = false;
    }

    // Explicit evidence freshness tracking across 5 lifetime categories.
    // ConfigurationState is NEVER cached across scans or authorizations.
    public class EvidenceFreshness
    {
        public DateTime? StaticTopologyCapturedAtUtc;
        public DateTime? SemiStaticDriverCapturedAtUtc;
        public DateTime? ConfigurationCapturedAtUtc;
        public DateTime? DynamicTelemetryCapturedAtUtc;
        public bool StaticTopologyFromCache = false;
        public bool TelemetryFromCache = false;

        public bool IsConfigurationFresh(DateTime nowUtc, int maxAgeSeconds = 120)
        {
            if (!ConfigurationCapturedAtUtc.HasValue) return true;
            return (nowUtc - ConfigurationCapturedAtUtc.Value).TotalSeconds <= maxAgeSeconds;
        }
    }

    public class SystemCapabilities
    {
        public DateTime CapturedAt = DateTime.UtcNow;
        public EvidenceFreshness Freshness = new EvidenceFreshness();
        public string MachineFingerprint = "";
        public FormFactor FormFactor = FormFactor.Unknown;
        public bool OnBatteryPower = false;
        public bool IsThermallyConstrained = false;
        public CpuInfo Cpu = new CpuInfo();
        public List<GpuInfo> Gpus = new List<GpuInfo>();
        public double TotalRamGB = 0;
        public double AvailableRamGB = 0;
        public double TotalCommitLimitGB = 0;
        public double AvailableCommitGB = 0;
        public int RamSpeedMHz = 0;
        public List<DisplayDeviceInfo> Displays = new List<DisplayDeviceInfo>();
        public List<StorageInfo> Drives = new List<StorageInfo>();
        public List<NetworkInfo> Networks = new List<NetworkInfo>();
        public AudioInfo Audio = new AudioInfo();
        public OsInfo Os = new OsInfo();
        public List<string> RunningProcesses = new List<string>();
        public List<string> FseCompatOverrides = new List<string>();
        public List<ServiceTelemetryInfo> AuditedServices = new List<ServiceTelemetryInfo>();
        public List<ProcessMemoryGroup> TopMemoryProcesses = new List<ProcessMemoryGroup>();
        public List<StartupEntryInfo> StartupEntries = new List<StartupEntryInfo>();
        public ObsConfigInfo ObsConfig = new ObsConfigInfo();
        public List<string> DiscoveredGameExes = new List<string>();
        public Dictionary<string, string> DirectXFlipPreferences = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<SensorReading> Sensors = new List<SensorReading>();

        public GpuInfo PrimaryGpu
        {
            get
            {
                if (Gpus.Count == 0) return null;
                foreach (var g in Gpus) if (!g.IsIntegrated) return g;
                return Gpus[0];
            }
        }
    }

    // --- SHARED SYSTEM INTELLIGENCE MODEL (EVE CORTEX) ---
    public class SystemFact
    {
        public string Key;
        public string Domain;
        public string Value;
        public double Confidence = 1.0;
        public string SourceStage;
    }

    public class CortexHypothesis
    {
        public string Id;
        public string Title;
        public string Explanation;
        public double PriorityWeight; // 0..1
        public List<string> SupportingFacts = new List<string>();
        public List<string> ContradictoryFacts = new List<string>();
        public List<string> MissingEvidence = new List<string>();
        public List<string> RecommendedRuleIds = new List<string>();
        public string InvestigationId; // Actionable diagnostic investigation EVE can execute
        public bool TerminatedByReconciliation;
        public string ReconciliationNote;
    }

    public class SelectableSubItem
    {
        public string Id = "";
        public string Label = "";
        public string Detail = "";
        public bool DefaultSelected = false;
    }

    public class StageCheckRecord
    {
        public string CheckId;
        public string Title;
        public string VerifiedConditionTitle = ""; // Established condition wording when Outcome == Passed
        public CheckOutcome Outcome;
        public bool IsOptionalFix;                 // Uses neutral visual treatment instead of warning color
        public string MetricBadge = "";
        public string Summary = "";
        public string Consequence = "";
        public string TechnicalEvidence = "";
        public string ActionId = "";        // InvestigationId or RuleId
        public string ActionLabel = "";     // "Investigate", "Fix", etc.
        public string MeasureActionId = ""; // Executable measurement action ID when MeasurementNeeded
        public string MeasureActionLabel = "";
        public bool CanMeasure;
        public bool IsInvestigation;
        public bool IsFix;
        public bool IsAutoSelected;
        public bool CanIgnore = true;       // False for critical stability/safety findings
        public bool IsIgnoredByUser;
        public List<SelectableSubItem> SubItems = new List<SelectableSubItem>();
        public string DecisionReason = "";  // Why accepted, rejected, or deferred
        public bool SupportsExperiment = false;
        public string ExperimentProposalText = "";
        public string ExperimentOutcomeNote = "";
        public ExceptionKind? UserExceptionKind = null;
        public bool SupportsMarkExpected = false;
        public bool SupportsDismiss = false;
        public bool IsAcknowledgedExpected = false;
        public bool IsDismissedByUser = false;
        public string TrustBadge = ""; // Concise indicator e.g. "Reversible · Verified config" or "Reversible · Experimental"
        public string OutcomeGroup = ""; // Natural-language outcome grouping e.g. "Improve gaming responsiveness"
    }

    public enum InvestigationOutcomeKind
    {
        InProgress,
        ResolvedAndVerified,
        AppliedPendingWorkloadVerification,
        ReasonableBehaviorConfirmed,
        NoSafeImprovementAvailable,
        FurtherMeasurementRequired,
        UserAuthorizationRequired
    }

    public class TriageStageRecord
    {
        public int StageNumber;
        public string Name;
        public StageStatus Status = StageStatus.Pending;
        public StageCoverageReport Coverage;
        public List<StageCheckRecord> Checks = new List<StageCheckRecord>();
        public List<string> CrossComponentInputs = new List<string>();
        public List<string> Unknowns = new List<string>();
        public List<string> Activities = new List<string>();
        public int RevisitCount = 0;
        public string Summary = "";

        public int ExecutedCheckCount
        {
            get { return Checks.Count(c => c.Outcome != CheckOutcome.Unsupported && c.Outcome != CheckOutcome.Unimplemented); }
        }
        public int PassedCheckCount
        {
            get { return Checks.Count(c => c.Outcome == CheckOutcome.Passed); }
        }
        public int ActionableCount
        {
            get { return Checks.Count(c => c.Outcome == CheckOutcome.Investigate || c.Outcome == CheckOutcome.FixAvailable); }
        }
        public int MeasurementNeededCount
        {
            get { return Checks.Count(c => c.Outcome == CheckOutcome.MeasurementNeeded); }
        }
    }

    public class InvestigationResult
    {
        public string InvestigationId;
        public string Title;
        public bool Completed;
        public InvestigationOutcomeKind OutcomeKind = InvestigationOutcomeKind.InProgress;
        public int SamplesCollected;
        public long DurationMs;
        public List<string> SupportingEvidence = new List<string>();
        public List<string> ContradictoryEvidence = new List<string>();
        public List<string> AttributedCauses = new List<string>();
        public string Conclusion = "";
        public string NextActionLabel = "";
        public string RecommendedRuleId = "";
        public string TerminationReason = "";
        public List<int> UpdatedStages = new List<int>();
    }

    public class PortableDiagnosticBundle
    {
        public string SchemaVersion = "3.1-readonly";
        public DateTime CapturedAtUtc = DateTime.UtcNow;
        public SystemCapabilities AnonymizedCapabilities;
        public List<StageCoverageReport> Coverage = new List<StageCoverageReport>();
        public List<string> Observations = new List<string>();
        public List<string> ProposedInvestigations = new List<string>();
        public List<string> IntendedInterventions = new List<string>();
    }

    // --- EMPIRICAL WORKLOAD CAPTURE (PRESENTMON) ---
    public class WorkloadCaptureSession
    {
        public string SessionId;
        public string ProcessName;
        public string Resolution = "Unknown";
        public string ResolutionSource = "Unknown";   // ProcessWindowClientRect (measured) | PrimaryDisplayFallback (NOT proof of render resolution)
        public string GpuDriverVersion = "";
        public int DisplayCount;
        public bool Low01PctPreliminary = true;       // 0.1% low needs >= 3000 frames to be treated as more than preliminary
        public List<double> BlockMeanFps = new List<double>(); // Per-second mean FPS blocks used for confidence estimation
        public int RefreshHz;
        public string QualityContext = "Unlabeled";
        public DateTime CapturedAtUtc = DateTime.UtcNow;
        public double DurationSeconds;
        public int SampleCount;
        public double AvgFps;
        public double AvgFrameTimeMs;
        public double P50Ms;
        public double P95Ms;
        public double P99Ms;
        public double P999Ms;
        public double Low1PctFps;
        public double Low01PctFps;
        public double Low1PctAvgFps;
        public string LowFpsMethod = "1000 / P99 (and P99.9) frame time percentile; Low1PctAvgFps = 1000 / mean(worst 1% frames)";
        public double FrameTimeStdDevMs;
        public int StallCount33Ms;
        public int SevereStallCount50Ms;
        public double? AvgGpuBusyMs;
        public double? GpuBoundPct;
        public double? AvgGpuUtilPct;
        public double? AvgCpuUtilPct;
        public double? AvgGpuTempC;
        public double? AvgGpuPowerW;
        public string DataSource = "PresentMon";
        public List<string> ConfoundingFactors = new List<string>();
        public bool IsValidForComparison;
    }

    public class WorkloadComparison
    {
        public string BaselineSessionId;
        public string FollowUpSessionId;
        public VerificationOutcome Verdict;
        public double AvgFpsDeltaPct;
        public double Low1PctFpsDeltaPct;
        public double Low01PctFpsDeltaPct;
        public double P99MsDelta;
        public double TStatistic;                       // Welch t over per-second FPS blocks (autocorrelation-robust)
        public string Confidence = "Low";               // Low | Moderate | High
        public bool AttributableToEve = false;          // Observed difference between sessions is NOT proof EVE caused it
        public string AttributionNote = "";
        public List<string> Limitations = new List<string>();
        public List<string> IncomparabilityReasons = new List<string>();
        public string Summary = "";
    }

    public class SystemIntelligenceModel
    {
        public SystemCapabilities Capabilities;
        public Dictionary<string, SystemFact> Facts = new Dictionary<string, SystemFact>(StringComparer.OrdinalIgnoreCase);
        public List<CortexHypothesis> Hypotheses = new List<CortexHypothesis>();
        public List<PerformanceProblemDiagnosis> ProblemDiagnoses = new List<PerformanceProblemDiagnosis>();
        public List<WorkloadCharacteristic> WorkloadProfiles = new List<WorkloadCharacteristic>();
        public List<TriageStageRecord> Stages = new List<TriageStageRecord>();
        public List<InvestigationResult> Investigations = new List<InvestigationResult>();
        public List<WorkloadCaptureSession> WorkloadSessions = new List<WorkloadCaptureSession>();
        public List<string> ReconciliationLog = new List<string>();
        public List<string> Unknowns = new List<string>();

        public void AddFact(string key, string domain, string value, string sourceStage, double confidence = 1.0)
        {
            Facts[key] = new SystemFact { Key = key, Domain = domain, Value = value, SourceStage = sourceStage, Confidence = confidence };
        }

        public bool HasFact(string key) { return Facts.ContainsKey(key); }
        public string GetFact(string key, string fallback = "") { SystemFact f; return Facts.TryGetValue(key, out f) ? f.Value : fallback; }
    }

    public class RuleMetadata
    {
        public string Id;
        public string Version = "3.0.0";
        public string Domain;
        public int StageNumber;
        public string OutcomeGroup;
        public string Title;
        public string VerifiedConditionTitle; // Used when Passed (established condition, not imperative instruction)
        public string Summary;
        public string WhyItMatters;
        public string TechnicalDetail;
        public string ExpectedBenefit;
        public string Tradeoff;
        public InterventionClass Class;
        public JustificationTier Justification = JustificationTier.Applicable;
        public RiskLevel Risk;
        public EvidenceQuality Evidence;
        public bool RequiresAdmin;
        public bool RequiresRestart;
        public string InvestigationId = "";
        public string[] DependsOnFacts = new string[0];
        public string[] ConflictsWith = new string[0];
        public string[] Prerequisites = new string[0];  // Rule IDs that must be applied in the same manifest or already optimal
        public int ExecutionTier = 50;                   // Deterministic ordering tier (lower runs first); not name-based
        public bool RequiresIsolation = false;           // Executes in its own revalidated phase after batch operations
        public bool SupportsSubSelection = false;        // Compound fix: requires an explicit sub-item selection (empty means none)
    }

    public class RuleEvaluation
    {
        public RuleMetadata Meta;
        public bool IsApplicable;
        public string ApplicabilityReason;
        public bool AlreadyOptimal;
        public CheckOutcome CheckOutcome = CheckOutcome.Passed;
        public string MetricBadge = "";
        public List<SelectableSubItem> SubItems = new List<SelectableSubItem>();
        public string CurrentStateSummary;
        public string PlannedActionSummary;
        public bool ExcludedByUser;
        public bool SuppressedByReconciliation;
        public string SuppressionReason;
        public DriftKind Drift = DriftKind.None;
    }

    public class PerformanceBaseline
    {
        public DateTime CapturedAtUtc = DateTime.UtcNow;
        public double? GpuTempC;
        public double? GpuPowerW;
        public int? GpuClockMHz;
        public int? GpuUtilPct;
        public double AvailableRamGB;
        public int BackgroundProcessCount;
    }

    public class RegistryChangeRecord
    {
        public string Hive;
        public string SubKey;
        public string ValueName;
        public bool ExistedBefore;
        public string OriginalValueType;
        public string OriginalValue;
        public string NewValueType;
        public string NewValue;
        public string View = "Registry64";
    }

    public class RuleExecutionResult
    {
        public string RuleId;
        public bool Success;
        public bool Skipped;
        public bool DryRun;
        public string Message;
        public VerificationOutcome Verification = VerificationOutcome.NotRun;
        public List<RegistryChangeRecord> Changes = new List<RegistryChangeRecord>();
    }

    public class TuningSessionRecord
    {
        public string SessionId;
        public DateTime TimestampUtc;
        public string MachineFingerprint;
        public bool DryRun;
        public PerformanceBaseline BaselineBefore;
        public PerformanceBaseline BaselineAfter;
        public List<RuleExecutionResult> Results = new List<RuleExecutionResult>();
        public List<string> RequestedRuleIds = new List<string>();
        public bool RolledBack;                 // True ONLY when every journaled operation was verified restored
        public string RollbackState = "";       // "", RolledBack, RolledBackWithConflicts, RecoveryRequired
        public string Outcome = "";             // Completed, Failed, DryRun
        public string FailureReason = "";
        public string PersistenceWarning = "";
        public DateTime? RolledBackAtUtc;
        public SessionVerificationReport Verification;

        [ScriptIgnore]
        public SystemCapabilities PreInterventionSnapshot;   // In-memory pre-change evidence (journal holds durable originals)
    }

    public class PortableProfile
    {
        public string SchemaVersion = "3.0";
        public DateTime ExportedAtUtc = DateTime.UtcNow;
        public List<string> ExcludedRuleIds = new List<string>();
    }

    public enum ExceptionKind
    {
        IgnoredRecommendation,
        DismissedObservation,
        ExpectedBehavior
    }

    public class IgnoredPreference
    {
        public string RuleId = "";
        public string SubItemId = "";     // Empty for rule-level exception; app/item ID for compound sub-item
        public string Label = "";
        public ExceptionKind Kind = ExceptionKind.IgnoredRecommendation;
        public DateTime IgnoredAtUtc = DateTime.UtcNow;
        public string ContextSnapshot = ""; // Captures baseline condition (e.g. "ram_ok", "gpu_expected") to detect material changes
        public double BaselinePowerW = 0;   // Baseline GPU power when workload was marked expected
        public string ContextDetail = "";   // Concise explanation of acknowledged intent
    }

    public class ExperimentTelemetrySnapshot
    {
        public DateTime CapturedAtUtc = DateTime.UtcNow;
        public string HardwareFingerprint = "";
        public string DriverVersion = "";
        public string PState = "Unknown";
        public bool HasPowerTelemetry = false;
        public double AvgPowerW;
        public double AvgUtilPct;
        public double AvgClockMHz;
        public double AvgMemClockMHz;
        public double AvgTempC;
        public double DedicatedVramMB;
        public double SharedVramMB;
        public int SampleCount;
    }

    public class ExperimentRecord
    {
        public string ExperimentId = "";
        public string RuleId = "";
        public string Kind = "Workload";      // Workload | Efficiency
        public string TargetProcess = "";
        public string ContextSignature = "";
        public string HardwareFingerprint = "";
        public string DriverVersion = "";
        public int OsBuild;
        public string Hypothesis = "";
        public List<string> SupportingEvidence = new List<string>();
        public List<string> ContradictoryEvidence = new List<string>();
        public WorkloadCaptureSession BaselineWorkload;
        public WorkloadCaptureSession FollowUpWorkload;
        public ExperimentTelemetrySnapshot BaselineTelemetry;
        public ExperimentTelemetrySnapshot FollowUpTelemetry;
        // Distinct outcomes: Kept | RestoredRegression | RestoredInconclusive | RestoredQualityDisruption |
        //                    RestorationCanceled | RestorationIncomplete | RecoveryRequired |
        //                    NeverApplied | InterventionStillRunning | Invalidated
        public string Status = "Planned";
        public string RecoveryState = "";     // "" | VerifiedRestored | RestorationCanceled | RestorationIncomplete | RecoveryRequired
        public VerificationOutcome Verdict = VerificationOutcome.NotRun;
        public bool Attributable = false;
        public string OutcomeSummary = "";
        public List<string> Limitations = new List<string>();
        public DateTime CreatedAtUtc = DateTime.UtcNow;
        public DateTime? CompletedAtUtc;
        public bool KeepInconclusiveExplicitly = false;
    }

    public class EngineState
    {
        public string LastMachineFingerprint = "";
        public DateTime? LastVerifiedAtUtc = null;
        public VerificationOutcome LastVerification = VerificationOutcome.NotRun;
        public string LastVerificationSummary = "Not yet verified";
        public PerformanceBaseline LastBaseline = null;
        public List<string> ExcludedRuleIds = new List<string>();
        public List<IgnoredPreference> IgnoredPreferences = new List<IgnoredPreference>();
        public List<string> AppliedRuleIds = new List<string>();
        public List<TuningSessionRecord> Sessions = new List<TuningSessionRecord>();
        public List<WorkloadCaptureSession> WorkloadBaselines = new List<WorkloadCaptureSession>();
        public List<ExperimentRecord> Experiments = new List<ExperimentRecord>();
        public string PendingRestartSessionId = "";
        public string UnresolvedRecoverySummary = "";
        public string LastWorkloadVerdict = "";
        public string LastWorkloadSummary = "";
    }

    public class EngineReport
    {
        public DateTime GeneratedUtc = DateTime.UtcNow;
        public OperationMode Operation = OperationMode.ComprehensiveTriage;
        public string ProviderKind = "Live";
        public SystemCapabilities Capabilities;
        public SystemIntelligenceModel Model;
        public SystemCondition Condition;
        public string ConditionHeadline;
        public string ConditionSubtext;
        public string PrimaryActionLabel = "Run full triage";
        public string PrimaryActionKind = "triage"; // "triage", "investigate_and_tune", "apply", "verify"
        public VerificationOutcome LastVerification = VerificationOutcome.NotRun;
        public string LastVerificationSummary = "";
        public List<RuleEvaluation> Evaluations = new List<RuleEvaluation>();
        public int AutoFixCount;
        public int OptionalFixCount;
        public int InvestigationCount;
        public int MeasurementNeededCount;
        public int GuidedCount;
        public int IgnoredCount;
        public List<IgnoredPreference> ActiveIgnored = new List<IgnoredPreference>();
        public long ScanDurationMs;
    }
}
