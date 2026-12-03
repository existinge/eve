using System;
using System.Collections.Generic;
using Microsoft.Win32;

namespace Eve.Core
{
    public interface ISensorProvider
    {
        string Name { get; }
        string VendorScope { get; } // "Windows", "NVIDIA", "AMD", "Intel"
        bool IsRelevantFor(SystemCapabilities cap);
        List<SensorReading> ReadSensors(SystemCapabilities cap);
    }

    public interface IWorkloadMonitor
    {
        bool IsAvailable { get; }
        string BinaryPath { get; }
        WorkloadCaptureSession CaptureProcess(string processName, int durationSeconds, SystemCapabilities context, string qualityContext, out string error);
    }

    public interface ISystemProbe
    {
        string ProviderKind { get; } // "Live", "Simulation", "SnapshotReplay", "MockOS"
        SystemCapabilities Discover();
        PerformanceBaseline CaptureBaseline();
    }

    public interface ISystemMutator
    {
        bool IsElevated { get; }
        bool IsSimulationOnly { get; }
        bool TryReadRegistry(RegistryHive hive, string subKey, string valueName, out object value, out RegistryValueKind kind);
        RegistryChangeRecord WriteRegistry(RegistryHive hive, string subKey, string valueName, object value, RegistryValueKind kind, bool dryRun);
        RegistryChangeRecord DeleteRegistry(RegistryHive hive, string subKey, string valueName, bool dryRun);
        bool SetPowerPlan(string planGuid, bool dryRun, out string error);
        string GetActivePowerPlanGuid();   // Empty when it cannot be determined
    }

    // Optional capability: rules whose success depends on which sub-items were requested (compound fixes)
    // implement scoped verification so partial selections are verified against what was actually requested.
    public interface IScopedVerification
    {
        OperationVerification VerifyScoped(SystemCapabilities before, SystemCapabilities after, RuleExecutionResult result);
    }

    // Optional bounded NVIDIA Driver Settings (NVAPI DRS) interface for reversible BaseProfile & per-app setting discovery/adjustment.
    public interface INvidiaDrsMutator
    {
        bool TryGetGlobalPowerMode(out int mode);
        bool SetGlobalPowerMode(int mode, bool dryRun, out string error);
        bool TryGetGlobalSetting(uint settingId, out uint value);
        bool SetGlobalSetting(uint settingId, uint value, bool dryRun, out string error);
        bool TryGetAppSetting(string appExeName, uint settingId, out bool existed, out uint value);
        bool SetAppSetting(string appExeName, uint settingId, uint value, bool dryRun, out string error);
        bool DeleteAppSetting(string appExeName, uint settingId, bool dryRun, out string error);
    }

    // Optional bounded file-key mutator strictly for reversible application config optimization (e.g. OBS basic.ini).
    public interface IAppConfigMutator
    {
        bool TryReadObsKey(string filePath, string key, out string value);
        bool WriteObsKey(string filePath, string key, string value, bool dryRun, out string error);
    }

    public interface IOptimizationRule
    {
        RuleMetadata Meta { get; }
        bool IsApplicable(SystemIntelligenceModel model, out string reason);
        RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excludedByUser);
        RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun);
        VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after);
    }

    // Optional bounded advisor interface for EVE Cortex experiments.
    // The core engine MUST operate 100% deterministically without any ICortexAdvisor attached.
    public class CortexAdvisorSuggestion
    {
        public string ProposedHypothesisTitle;
        public string Explanation;
        public List<string> SuggestedRuleIds = new List<string>();
        public List<string> SuggestedInvestigations = new List<string>();
        public long LatencyMs;
        public double PeakMemoryMB;
    }

    public interface ICortexAdvisor
    {
        string ModelName { get; }
        CortexAdvisorSuggestion Advise(SystemIntelligenceModel model, IEnumerable<string> allowedRuleIds, IEnumerable<string> allowedInvestigations);
    }
}
