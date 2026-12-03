using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace Eve.Core
{
    public class SnapshotReplayProbe : ISystemProbe
    {
        readonly SystemCapabilities _cap;
        public string ProviderKind { get { return "SnapshotReplay"; } }
        public SnapshotReplayProbe(SystemCapabilities cap) { _cap = cap; }
        public SystemCapabilities Discover() { return _cap; }
        public PerformanceBaseline CaptureBaseline()
        {
            var g = _cap.PrimaryGpu;
            return new PerformanceBaseline
            {
                CapturedAtUtc = DateTime.UtcNow,
                GpuTempC = g != null ? g.TempC : null,
                GpuPowerW = g != null ? g.PowerDrawW : null,
                GpuClockMHz = g != null ? g.ClockMHz : null,
                GpuUtilPct = g != null ? g.UtilPct : null,
                AvailableRamGB = _cap.AvailableRamGB,
                BackgroundProcessCount = _cap.RunningProcesses.Count
            };
        }
    }

    public class ReadOnlySimulationMutator : ISystemMutator
    {
        public bool IsElevated { get { return false; } }
        public bool IsSimulationOnly { get { return true; } }
        public bool TryReadRegistry(Microsoft.Win32.RegistryHive h, string sk, string vn, out object v, out Microsoft.Win32.RegistryValueKind k)
        {
            v = null; k = Microsoft.Win32.RegistryValueKind.Unknown; return false;
        }
        public RegistryChangeRecord WriteRegistry(Microsoft.Win32.RegistryHive h, string sk, string vn, object v, Microsoft.Win32.RegistryValueKind k, bool dryRun)
        {
            if (!dryRun) throw new InvalidOperationException("EVE LAB isolation: simulation/replay provider cannot modify the live OS.");
            return new RegistryChangeRecord { Hive = h.ToString(), SubKey = sk, ValueName = vn, NewValue = v != null ? v.ToString() : "" };
        }
        public RegistryChangeRecord DeleteRegistry(Microsoft.Win32.RegistryHive h, string sk, string vn, bool dryRun)
        {
            if (!dryRun) throw new InvalidOperationException("EVE LAB isolation: simulation/replay provider cannot modify the live OS.");
            return new RegistryChangeRecord { Hive = h.ToString(), SubKey = sk, ValueName = vn, NewValue = "<DELETED>" };
        }
        public bool RollbackRegistry(RegistryChangeRecord c)
        {
            throw new InvalidOperationException("EVE LAB isolation: simulation/replay provider cannot modify the live OS.");
        }
        public bool SetPowerPlan(string guid, bool dryRun, out string error)
        {
            if (!dryRun) throw new InvalidOperationException("EVE LAB isolation: simulation/replay provider cannot modify the live OS.");
            error = ""; return true;
        }
    }

    public class TrueTunerEngine
    {
        readonly ISystemProbe _probe;
        readonly ISystemMutator _mutator;
        readonly List<IOptimizationRule> _rules;
        readonly string _statePath;
        readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };

        public EngineState State { get; private set; }
        public ICortexAdvisor OptionalAdvisor { get; set; }

        public TrueTunerEngine(ISystemProbe probe, ISystemMutator mutator, string statePath = null, List<IOptimizationRule> rules = null)
        {
            _probe = probe;
            _mutator = mutator;
            _rules = rules ?? RuleLibrary.CreateAll();
            _statePath = statePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"EVE\state.json");
            LoadState();
        }

        public void LoadState()
        {
            try
            {
                if (File.Exists(_statePath))
                {
                    var loaded = _json.Deserialize<EngineState>(File.ReadAllText(_statePath));
                    if (loaded != null) { State = loaded; return; }
                }
            }
            catch { }
            State = new EngineState();
        }

        public void SaveState()
        {
            if (_mutator.IsSimulationOnly) return; // Never pollute live state during read-only replay
            try
            {
                var dir = Path.GetDirectoryName(_statePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_statePath, _json.Serialize(State));
            }
            catch { }
        }

        public void ExcludeRule(string ruleId)
        {
            if (!State.ExcludedRuleIds.Contains(ruleId, StringComparer.OrdinalIgnoreCase))
            {
                State.ExcludedRuleIds.Add(ruleId);
                SaveState();
            }
        }

        public void IncludeRule(string ruleId)
        {
            State.ExcludedRuleIds.RemoveAll(r => r.Equals(ruleId, StringComparison.OrdinalIgnoreCase));
            SaveState();
        }

        public string ExportAnonymizedSnapshot(string filePath = null)
        {
            var cap = _probe.Discover();
            cap.MachineFingerprint = "ANONYMIZED";
            cap.DiscoveredGameExes = cap.DiscoveredGameExes
                .Where(p => !string.IsNullOrEmpty(p))
                .Select(Path.GetFileName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var anonFlip = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in cap.DirectXFlipPreferences)
            {
                string keyName = string.IsNullOrEmpty(kv.Key) ? "unknown" : Path.GetFileName(kv.Key);
                if (string.IsNullOrEmpty(keyName)) keyName = kv.Key;
                anonFlip[keyName] = kv.Value;
            }
            cap.DirectXFlipPreferences = anonFlip;
            string txt = _json.Serialize(cap);
            if (!string.IsNullOrEmpty(filePath)) File.WriteAllText(filePath, txt);
            return txt;
        }

        // Portable read-only diagnostic bundle for unfamiliar computers (technically incapable of modifying host OS)
        public PortableDiagnosticBundle ExportPortableDiagnosticBundle(string filePath = null)
        {
            var cap = _probe.Discover();
            cap.MachineFingerprint = "ANONYMIZED";
            cap.DiscoveredGameExes = cap.DiscoveredGameExes
                .Where(p => !string.IsNullOrEmpty(p))
                .Select(Path.GetFileName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var anonFlip = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in cap.DirectXFlipPreferences)
            {
                string keyName = string.IsNullOrEmpty(kv.Key) ? "unknown" : Path.GetFileName(kv.Key);
                if (string.IsNullOrEmpty(keyName)) keyName = kv.Key;
                anonFlip[keyName] = kv.Value;
            }
            cap.DirectXFlipPreferences = anonFlip;
            if (cap.ObsConfig != null) cap.ObsConfig.ProfileName = string.IsNullOrEmpty(cap.ObsConfig.ProfileName) ? "" : "ANONYMIZED_PROFILE";

            var roEngine = new TrueTunerEngine(new SnapshotReplayProbe(cap), new ReadOnlySimulationMutator());
            var rep = roEngine.ScanAndPlan(null, OperationMode.ComprehensiveTriage);

            var bundle = new PortableDiagnosticBundle
            {
                AnonymizedCapabilities = cap,
                Coverage = rep.Model.Stages.Where(s => s.Coverage != null).Select(s => s.Coverage).ToList(),
                Observations = rep.Model.Hypotheses.Select(h => h.Title + ": " + h.Explanation).ToList(),
                ProposedInvestigations = rep.Model.Stages.SelectMany(s => s.Checks)
                    .Where(c => c.Outcome == CheckOutcome.Investigate && c.IsInvestigation)
                    .Select(c => c.ActionId + " (" + c.Title + ")").ToList(),
                IntendedInterventions = rep.Evaluations
                    .Where(e => e.IsApplicable && !e.AlreadyOptimal && !e.SuppressedByReconciliation && e.Meta.Class != InterventionClass.Guided)
                    .Select(e => e.Meta.Id + " (" + e.Meta.Title + ")").ToList()
            };

            if (!string.IsNullOrEmpty(filePath))
                File.WriteAllText(filePath, _json.Serialize(bundle));
            return bundle;
        }

        public static SystemCapabilities LoadSnapshot(string filePath)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            return js.Deserialize<SystemCapabilities>(File.ReadAllText(filePath));
        }

        public IWorkloadMonitor WorkloadMonitor { get; set; }
        public SystemIntelligenceModel LastModel { get; private set; }

        public EngineReport QuickVerify(Action<TriageStageRecord> onStageUpdate = null)
        {
            return ScanAndPlan(onStageUpdate, OperationMode.QuickVerify);
        }

        public InvestigationResult RunInvestigation(string investigationId, Action<TriageStageRecord> onStageUpdate = null)
        {
            if (LastModel == null) ScanAndPlan(onStageUpdate, OperationMode.ComprehensiveTriage);
            var result = InvestigationEngine.Run(investigationId, LastModel, _probe);
            // Re-run triage synthesis over updated model so stages reflect new investigation evidence
            EvaluateModelStages(LastModel, OperationMode.ActiveInvestigation, onStageUpdate);
            return result;
        }

        public WorkloadCaptureSession CaptureWorkload(string processName, int durationSeconds, string qualityContext, out WorkloadComparison comparison, out string error)
        {
            comparison = null;
            var mon = WorkloadMonitor ?? new PresentMonWorkloadMonitor();
            var cap = _probe.Discover();
            var session = mon.CaptureProcess(processName, durationSeconds, cap, qualityContext, out error);
            if (session == null) return null;

            var prior = State.WorkloadBaselines.LastOrDefault(b =>
                string.Equals(b.ProcessName, session.ProcessName, StringComparison.OrdinalIgnoreCase) && b.IsValidForComparison);
            if (prior != null)
            {
                comparison = PresentMonWorkloadMonitor.CompareSessions(prior, session);
                State.LastVerification = comparison.Verdict;
                State.LastVerificationSummary = comparison.Summary;
                State.LastVerifiedAtUtc = DateTime.UtcNow;
            }
            State.WorkloadBaselines.Add(session);
            if (State.WorkloadBaselines.Count > 20) State.WorkloadBaselines.RemoveAt(0);
            SaveState();
            return session;
        }

        // 10-STAGE HOLISTIC TRIAGING PIPELINE (Stages 1..8 during Scan & Plan)
        public EngineReport ScanAndPlan(Action<TriageStageRecord> onStageUpdate = null, OperationMode mode = OperationMode.ComprehensiveTriage)
        {
            var sw = Stopwatch.StartNew();
            var model = new SystemIntelligenceModel();
            if (LastModel != null && LastModel.Investigations.Count > 0)
            {
                // Preserve recent active investigation conclusions within the same session
                foreach (var inv in LastModel.Investigations)
                    model.Investigations.Add(inv);
                foreach (var kv in LastModel.Facts.Where(f => f.Key.StartsWith("inv.", StringComparison.OrdinalIgnoreCase)))
                    model.Facts[kv.Key] = kv.Value;
            }

            model.Capabilities = _probe.Discover();
            EveCortex.PopulateFactGraph(model);
            LastModel = model;
            var report = EvaluateModelStages(model, mode, onStageUpdate);
            sw.Stop();
            report.ScanDurationMs = sw.ElapsedMilliseconds;
            return report;
        }

        EngineReport EvaluateModelStages(SystemIntelligenceModel model, OperationMode mode, Action<TriageStageRecord> onStageUpdate)
        {
            model.Stages.Clear();
            var s1 = new TriageStageRecord { StageNumber = 1, Name = "System discovery", Status = StageStatus.Investigating };
            var s2 = new TriageStageRecord { StageNumber = 2, Name = "Processor & scheduling" };
            var s3 = new TriageStageRecord { StageNumber = 3, Name = "Graphics & displays" };
            var s4 = new TriageStageRecord { StageNumber = 4, Name = "Memory & storage" };
            var s5 = new TriageStageRecord { StageNumber = 5, Name = "Windows & background" };
            var s6 = new TriageStageRecord { StageNumber = 6, Name = "Network & peripherals" };
            var s7 = new TriageStageRecord { StageNumber = 7, Name = "Applications & workloads" };
            var s8 = new TriageStageRecord { StageNumber = 8, Name = "Cross-system reconciliation" };
            model.Stages.AddRange(new[] { s1, s2, s3, s4, s5, s6, s7, s8 });

            // Stage 1: Discovery
            if (onStageUpdate != null) onStageUpdate(s1);
            s1.Checks.Add(new StageCheckRecord
            {
                CheckId = "disc.inventory",
                Title = "Hardware & OS inventory",
                Outcome = CheckOutcome.Passed,
                MetricBadge = _probe.ProviderKind,
                Summary = model.Capabilities.Cpu.Name + " · " + (model.Capabilities.PrimaryGpu != null ? model.Capabilities.PrimaryGpu.Name : "No GPU"),
                TechnicalEvidence = "Form factor: " + model.Capabilities.FormFactor + " · " + model.Facts.Count + " facts · " + model.Capabilities.Sensors.Count + " sensors"
            });
            foreach (var u in model.Unknowns) s1.Unknowns.Add(u);
            s1.Activities.Add("Provider: " + _probe.ProviderKind + " · Mode: " + mode);
            s1.Activities.Add("Collected " + model.Facts.Count + " verified facts (" + model.Unknowns.Count + " unknown)");
            s1.Status = StageStatus.Complete;
            s1.Summary = "Complete";
            if (onStageUpdate != null) onStageUpdate(s1);

            // Inject active ignored sub-item preferences into model facts (excluding any whose context materially changed)
            var activeIgnoredList = new List<IgnoredPreference>();
            if (State.IgnoredPreferences != null)
            {
                var subGroups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var pref in State.IgnoredPreferences)
                {
                    if (IsCriticalSafetyFinding(pref.RuleId, model.Capabilities)) continue;
                    if (HasMateriallyChanged(pref, model.Capabilities))
                    {
                        model.ReconciliationLog.Add("Reevaluated previously ignored item '" + pref.Label + "' due to materially changed system conditions.");
                        continue;
                    }
                    activeIgnoredList.Add(pref);
                    if (!string.IsNullOrEmpty(pref.SubItemId))
                    {
                        List<string> list;
                        if (!subGroups.TryGetValue(pref.RuleId, out list)) { list = new List<string>(); subGroups[pref.RuleId] = list; }
                        list.Add(pref.SubItemId);
                    }
                }
                foreach (var kv in subGroups)
                    model.AddFact("prefs.ignored_subitems." + kv.Key, "Preferences", string.Join("|", kv.Value), "UserPreferences");
            }

            // Evaluate rules grouped by stage (Stages 2..7) with explicit check-level coverage
            var evals = new List<RuleEvaluation>();
            foreach (var stage in new[] { s2, s3, s4, s5, s6, s7 })
            {
                stage.Status = StageStatus.Investigating;
                if (onStageUpdate != null) onStageUpdate(stage);

                var stageRules = _rules.Where(r => r.Meta.StageNumber == stage.StageNumber).ToList();
                var stageEvals = new List<RuleEvaluation>();
                foreach (var r in stageRules)
                {
                    bool excl = IsRuleActivelyIgnored(r.Meta.Id, model.Capabilities);
                    var ev = r.Evaluate(model, excl);
                    ev.Drift = ClassifyDrift(r, ev, model.Capabilities);
                    // Derive CheckOutcome if rule didn't set a specialized one
                    if (ev.CheckOutcome == CheckOutcome.Passed)
                    {
                        if (!ev.IsApplicable)
                            ev.CheckOutcome = CheckOutcome.Unsupported;
                        else if (!ev.AlreadyOptimal && !ev.ExcludedByUser)
                            ev.CheckOutcome = (ev.Meta.Class == InterventionClass.Automatic || ev.Meta.Class == InterventionClass.Optional)
                                ? CheckOutcome.FixAvailable
                                : CheckOutcome.Investigate;
                    }

                    evals.Add(ev);
                    stageEvals.Add(ev);

                    bool isCritical = IsCriticalSafetyFinding(r.Meta.Id, model.Capabilities);
                    var chk = new StageCheckRecord
                    {
                        CheckId = r.Meta.Id,
                        Title = r.Meta.Title,
                        VerifiedConditionTitle = !string.IsNullOrEmpty(r.Meta.VerifiedConditionTitle) ? r.Meta.VerifiedConditionTitle : r.Meta.Title,
                        Outcome = ev.ExcludedByUser ? CheckOutcome.Passed : ev.CheckOutcome,
                        IsOptionalFix = ev.CheckOutcome == CheckOutcome.FixAvailable && ev.Meta.Class == InterventionClass.Optional,
                        MetricBadge = !string.IsNullOrEmpty(ev.MetricBadge) ? ev.MetricBadge : ev.CurrentStateSummary,
                        Summary = ev.CheckOutcome == CheckOutcome.Passed ? ev.CurrentStateSummary : r.Meta.Summary,
                        Consequence = r.Meta.WhyItMatters,
                        TechnicalEvidence = r.Meta.TechnicalDetail + " · Current: " + ev.CurrentStateSummary,
                        DecisionReason = ev.ApplicabilityReason + (ev.SuppressedByReconciliation ? (" · " + ev.SuppressionReason) : ""),
                        ActionId = !string.IsNullOrEmpty(r.Meta.InvestigationId) ? r.Meta.InvestigationId : r.Meta.Id,
                        ActionLabel = ev.CheckOutcome == CheckOutcome.Investigate ? "Investigate" : (ev.CheckOutcome == CheckOutcome.FixAvailable ? "Fix" : ""),
                        IsInvestigation = !ev.ExcludedByUser && ev.CheckOutcome == CheckOutcome.Investigate && !string.IsNullOrEmpty(r.Meta.InvestigationId),
                        IsFix = !ev.ExcludedByUser && ev.CheckOutcome == CheckOutcome.FixAvailable,
                        IsAutoSelected = !ev.ExcludedByUser && ev.CheckOutcome == CheckOutcome.FixAvailable && ev.Meta.Class == InterventionClass.Automatic,
                        CanIgnore = !isCritical,
                        IsIgnoredByUser = ev.ExcludedByUser,
                        SubItems = ev.SubItems ?? new List<SelectableSubItem>()
                    };
                    stage.Checks.Add(chk);
                    stage.Activities.Add(r.Meta.Title + ": " + ev.CurrentStateSummary);
                    if (ev.CheckOutcome == CheckOutcome.Unsupported)
                        stage.Unknowns.Add(r.Meta.Title + ": " + ev.ApplicabilityReason);
                }

                // Explicit unimplemented check honesty for Stage 6 (Network bufferbloat / DPC latency)
                if (stage.StageNumber == 6)
                {
                    stage.Checks.Add(new StageCheckRecord
                    {
                        CheckId = "net.dpc_bufferbloat",
                        Title = "Network latency & DPC jitter",
                        Outcome = CheckOutcome.Unimplemented,
                        MetricBadge = "Not yet implemented",
                        Summary = "Automated packet jitter and DPC/ISR latency measurement are not yet implemented.",
                        TechnicalEvidence = "EVE does not claim network latency health without active measurement."
                    });
                }

                AssignHonestStageStatus(stage);
                if (onStageUpdate != null) onStageUpdate(stage);
            }

            // Stage 8: Cross-System Reconciliation (EVE Cortex)
            s8.Status = StageStatus.Investigating;
            if (onStageUpdate != null) onStageUpdate(s8);
            EveCortex.GenerateHypotheses(model);
            EveCortex.Reconcile(model, evals, s3);

            // Re-evaluate Stage 3 status if reconciliation changed suppression or added investigation results
            AssignHonestStageStatus(s3);

            // Optional constrained Cortex advisor (only if explicitly attached)
            if (OptionalAdvisor != null)
            {
                var authIds = evals.Where(e => e.IsApplicable && !e.AlreadyOptimal && !e.ExcludedByUser && !e.SuppressedByReconciliation).Select(e => e.Meta.Id).ToList();
                var adv = OptionalAdvisor.Advise(model, authIds, InvestigationEngine.AuthorizedInvestigations);
                if (adv != null && !string.IsNullOrEmpty(adv.Explanation))
                    model.ReconciliationLog.Add("Advisor (" + OptionalAdvisor.ModelName + "): " + adv.Explanation);
            }

            s8.Checks.Add(new StageCheckRecord
            {
                CheckId = "cortex.reconcile",
                Title = "Cross-component reconciliation",
                Outcome = CheckOutcome.Passed,
                MetricBadge = model.Hypotheses.Count + " hypotheses",
                Summary = model.ReconciliationLog.Count == 0 ? "No cross-system conflicts detected." : string.Join(" | ", model.ReconciliationLog),
                TechnicalEvidence = "Synthesized " + model.Facts.Count + " facts across 7 subsystems."
            });
            s8.Activities.Add("Generated " + model.Hypotheses.Count + " cross-component hypotheses");
            if (model.ReconciliationLog.Count == 0) s8.Activities.Add("No cross-system conflicts detected");
            else s8.Activities.AddRange(model.ReconciliationLog);
            s8.Status = StageStatus.Complete;
            s8.Summary = "Complete";
            if (onStageUpdate != null) onStageUpdate(s8);

            // Compute exact, consistent counts from Checks & Evaluations (ZERO contradictions!)
            var actionableChecks = model.Stages.SelectMany(st => st.Checks).ToList();
            int invCount = actionableChecks.Count(c => c.Outcome == CheckOutcome.Investigate);
            int measCount = actionableChecks.Count(c => c.Outcome == CheckOutcome.MeasurementNeeded);
            int autoFixes = evals.Count(e => e.IsApplicable && !e.AlreadyOptimal && !e.ExcludedByUser && !e.SuppressedByReconciliation && e.Meta.Class == InterventionClass.Automatic);
            int optFixes = evals.Count(e => e.IsApplicable && !e.AlreadyOptimal && !e.ExcludedByUser && !e.SuppressedByReconciliation && e.Meta.Class == InterventionClass.Optional);
            int guidedCount = evals.Count(e => e.IsApplicable && !e.AlreadyOptimal && !e.ExcludedByUser && !e.SuppressedByReconciliation && e.Meta.Class == InterventionClass.Guided);

            SystemCondition cond;
            string headline, subtext, primaryLabel, primaryKind;

            if (State.LastVerification == VerificationOutcome.RestartRequired)
            {
                cond = SystemCondition.RestartRequired;
                headline = "Restart required";
                subtext = "Restart Windows to finish applying and verifying recent changes.";
                primaryLabel = "Restart & verify";
                primaryKind = "verify";
            }
            else if ((autoFixes > 0 || optFixes > 0) && invCount > 0)
            {
                cond = SystemCondition.ImprovementsAvailable;
                int totalFixes = autoFixes + optFixes;
                headline = (totalFixes + invCount) + " opportunities found";
                subtext = string.Format("{0} ready to apply · {1} to investigate.", totalFixes, invCount);
                primaryLabel = "Investigate & tune";
                primaryKind = "investigate_and_tune";
            }
            else if (autoFixes > 0 || optFixes > 0)
            {
                cond = SystemCondition.ImprovementsAvailable;
                int totalFixes = autoFixes + optFixes;
                headline = totalFixes + (totalFixes == 1 ? " improvement available" : " improvements available");
                subtext = string.Format("{0} safe reversible {1} ready to apply.", totalFixes, totalFixes == 1 ? "change is" : "changes are");
                primaryLabel = "Apply improvements";
                primaryKind = "apply";
            }
            else if (invCount > 0)
            {
                cond = SystemCondition.InvestigationNeeded;
                headline = invCount + (invCount == 1 ? " opportunity to investigate" : " opportunities to investigate");
                subtext = measCount > 0
                    ? string.Format("{0} active investigation ready · {1} requires workload measurement.", invCount, measCount)
                    : "EVE can run a targeted diagnostic before recommending changes.";
                primaryLabel = "Investigate & tune";
                primaryKind = "investigate_and_tune";
            }
            else if (measCount > 0)
            {
                cond = SystemCondition.VerificationNeeded;
                headline = "Checks passed · measurement needed";
                subtext = "No automatic changes needed. Capture a workload session to verify sustained performance & cooling.";
                primaryLabel = mode == OperationMode.QuickVerify ? "Run full triage" : "Verify system";
                primaryKind = mode == OperationMode.QuickVerify ? "triage" : "verify";
            }
            else
            {
                cond = SystemCondition.RunningWell;
                headline = "All checked items passed";
                subtext = "No beneficial automatic changes are currently available.";
                primaryLabel = mode == OperationMode.QuickVerify ? "Run full triage" : "Verify system";
                primaryKind = mode == OperationMode.QuickVerify ? "triage" : "verify";
            }

            return new EngineReport
            {
                Operation = mode,
                ProviderKind = _probe.ProviderKind,
                Capabilities = model.Capabilities,
                Model = model,
                Condition = cond,
                ConditionHeadline = headline,
                ConditionSubtext = subtext,
                PrimaryActionLabel = primaryLabel,
                PrimaryActionKind = primaryKind,
                Evaluations = evals,
                AutoFixCount = autoFixes,
                OptionalFixCount = optFixes,
                InvestigationCount = invCount,
                MeasurementNeededCount = measCount,
                GuidedCount = guidedCount,
                IgnoredCount = activeIgnoredList.Count,
                ActiveIgnored = activeIgnoredList,
                LastVerification = State.LastVerification,
                LastVerificationSummary = State.LastVerificationSummary
            };
        }

        // Coverage integrity invariant measured against the independent CoverageRegistry contract!
        // A stage NEVER reports fully Healthy when contract capabilities remain unimplemented or unsupported.
        static void AssignHonestStageStatus(TriageStageRecord stage)
        {
            stage.Coverage = CoverageRegistry.EvaluateStageCoverage(stage);
            int executed = stage.ExecutedCheckCount;
            int inv = stage.Checks.Count(c => c.Outcome == CheckOutcome.Investigate);
            int fixes = stage.Checks.Count(c => c.Outcome == CheckOutcome.FixAvailable);
            int meas = stage.Checks.Count(c => c.Outcome == CheckOutcome.MeasurementNeeded);
            int gaps = stage.Checks.Count(c => c.Outcome == CheckOutcome.Unsupported || c.Outcome == CheckOutcome.Unimplemented) + stage.Coverage.UnimplementedCount;

            if (executed == 0)
            {
                stage.Status = StageStatus.NotEvaluated;
                stage.Summary = "Not evaluated";
            }
            else if (fixes > 0)
            {
                stage.Status = StageStatus.FixAvailable;
                bool allOptional = stage.Checks.Where(c => c.Outcome == CheckOutcome.FixAvailable).All(c => c.IsOptionalFix);
                stage.Summary = allOptional
                    ? (fixes + (fixes == 1 ? " optional" : " optional"))
                    : (fixes + (fixes == 1 ? " fix ready" : " fixes ready"));
            }
            else if (inv > 0)
            {
                stage.Status = StageStatus.Investigate;
                stage.Summary = "Investigate";
            }
            else if (meas > 0)
            {
                stage.Status = StageStatus.MeasurementNeeded;
                stage.Summary = "Measurement needed";
            }
            else if (gaps > 0)
            {
                stage.Status = StageStatus.PartiallyChecked;
                stage.Summary = string.Format("Partial ({0}/{1})", stage.Coverage.ImplementedCount, stage.Coverage.ContractTotal);
            }
            else
            {
                stage.Status = StageStatus.Healthy;
                stage.Summary = "Healthy";
            }
        }

        DriftKind ClassifyDrift(IOptimizationRule rule, RuleEvaluation ev, SystemCapabilities cap)
        {
            if (ev.ExcludedByUser) return DriftKind.IntentionalUserOverride;
            var lastSession = State.Sessions.LastOrDefault(s => !s.RolledBack && s.Results.Any(r => r.RuleId == rule.Meta.Id && r.Success && !r.Skipped && !r.DryRun));
            if (lastSession == null) return DriftKind.None;
            if (!string.IsNullOrEmpty(lastSession.MachineFingerprint) && lastSession.MachineFingerprint != cap.MachineFingerprint) return DriftKind.HardwareChanged;
            if (!ev.IsApplicable) return DriftKind.ObsoleteRule;
            if (!ev.AlreadyOptimal) return DriftKind.RevertedOptimization;
            return DriftKind.None;
        }

        public bool IsMutatorElevated { get { return _mutator.IsElevated; } }
        public void ReloadState() { LoadState(); }

        // --- PERSISTENT RECOMMENDATION DISMISSAL (ZERO UAC, MATERIAL-CHANGE REEVALUATION, SAFETY GUARDRAILS) ---
        public bool IsCriticalSafetyFinding(string ruleId, SystemCapabilities cap)
        {
            if (cap == null || string.IsNullOrEmpty(ruleId)) return false;
            if (ruleId.Equals("gfx.cooling_efficiency", StringComparison.OrdinalIgnoreCase) &&
                (cap.IsThermallyConstrained || (cap.PrimaryGpu != null && cap.PrimaryGpu.IsThermallyThrottled == true)))
                return true;
            if (ruleId.Equals("storage.headroom", StringComparison.OrdinalIgnoreCase) &&
                cap.Drives.Any(d => d.SizeGB > 0 && (d.FreeGB / d.SizeGB) < 0.05))
                return true;
            return false;
        }

        static string BuildContextSnapshot(string ruleId, SystemCapabilities cap)
        {
            if (cap == null) return "default";
            bool ramPressure = cap.TotalRamGB > 0 && (cap.AvailableRamGB < 4.0 || (cap.AvailableRamGB / cap.TotalRamGB) < 0.20);
            if (ruleId.Equals("debloat.startup_and_launchers", StringComparison.OrdinalIgnoreCase))
                return ramPressure ? "ram_pressure" : "ram_ok";
            return "default";
        }

        static bool HasMateriallyChanged(IgnoredPreference pref, SystemCapabilities cap)
        {
            if (pref == null || cap == null) return false;
            if (pref.ContextSnapshot == "ram_ok" && cap.TotalRamGB > 0)
            {
                bool nowPressure = cap.AvailableRamGB < 4.0 || (cap.AvailableRamGB / cap.TotalRamGB) < 0.20;
                if (nowPressure) return true; // Materially changed: user now has memory pressure!
            }
            return false;
        }

        public bool IgnoreRecommendation(string ruleId, string subItemId, string label, SystemCapabilities currentCap = null)
        {
            var cap = currentCap ?? (LastModel != null ? LastModel.Capabilities : null);
            if (IsCriticalSafetyFinding(ruleId, cap)) return false; // Never conceal critical hardware/stability risks!

            if (State.IgnoredPreferences == null) State.IgnoredPreferences = new List<IgnoredPreference>();
            subItemId = subItemId ?? "";
            bool exists = State.IgnoredPreferences.Any(p =>
                p.RuleId.Equals(ruleId, StringComparison.OrdinalIgnoreCase) &&
                (p.SubItemId ?? "").Equals(subItemId, StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                State.IgnoredPreferences.Add(new IgnoredPreference
                {
                    RuleId = ruleId,
                    SubItemId = subItemId,
                    Label = !string.IsNullOrEmpty(label) ? label : (string.IsNullOrEmpty(subItemId) ? ruleId : subItemId),
                    IgnoredAtUtc = DateTime.UtcNow,
                    ContextSnapshot = BuildContextSnapshot(ruleId, cap)
                });
                SaveState();
            }
            return true;
        }

        public int IgnoreRemainingRecommendations(EngineReport report)
        {
            if (report == null) return 0;
            int count = 0;
            foreach (var st in report.Model.Stages)
            {
                foreach (var chk in st.Checks)
                {
                    if (!chk.IsFix || chk.IsIgnoredByUser || !chk.CanIgnore) continue;
                    if (chk.SubItems != null && chk.SubItems.Count > 0)
                    {
                        foreach (var si in chk.SubItems)
                            if (IgnoreRecommendation(chk.ActionId, si.Id, si.Label + " (startup)", report.Capabilities)) count++;
                    }
                    else
                    {
                        if (IgnoreRecommendation(chk.ActionId, "", chk.Title, report.Capabilities)) count++;
                    }
                }
            }
            return count;
        }

        public void RestoreIgnored(string ruleId, string subItemId)
        {
            if (State.IgnoredPreferences == null) return;
            subItemId = subItemId ?? "";
            State.IgnoredPreferences.RemoveAll(p =>
                p.RuleId.Equals(ruleId, StringComparison.OrdinalIgnoreCase) &&
                (p.SubItemId ?? "").Equals(subItemId, StringComparison.OrdinalIgnoreCase));
            SaveState();
        }

        public void RestoreAllIgnored()
        {
            if (State.IgnoredPreferences == null) return;
            State.IgnoredPreferences.Clear();
            SaveState();
        }

        bool IsRuleActivelyIgnored(string ruleId, SystemCapabilities cap)
        {
            if (State.ExcludedRuleIds.Contains(ruleId, StringComparer.OrdinalIgnoreCase)) return true;
            if (State.IgnoredPreferences == null) return false;
            var pref = State.IgnoredPreferences.FirstOrDefault(p =>
                p.RuleId.Equals(ruleId, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(p.SubItemId));
            if (pref == null) return false;
            if (IsCriticalSafetyFinding(ruleId, cap)) return false;
            return !HasMateriallyChanged(pref, cap);
        }

        public TuningSessionRecord ExecuteManifest(ExecutionManifest manifest)
        {
            if (!manifest.DryRun && _mutator.IsSimulationOnly)
                throw new InvalidOperationException("Cannot execute non-dry-run manifest against read-only simulation provider.");

            var liveReport = ScanAndPlan(null, OperationMode.TuneAndVerify);
            string err;
            if (!FixCompiler.VerifyIntegrity(manifest, liveReport.Model.Capabilities.MachineFingerprint, out err))
                throw new InvalidOperationException("Manifest verification failed: " + err);

            if (!manifest.DryRun) State.LastBaseline = _probe.CaptureBaseline();
            var session = new TuningSessionRecord
            {
                SessionId = manifest.ManifestId,
                TimestampUtc = DateTime.UtcNow,
                MachineFingerprint = liveReport.Model.Capabilities.MachineFingerprint,
                DryRun = manifest.DryRun
            };

            var evalById = liveReport.Evaluations.ToDictionary(e => e.Meta.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var op in manifest.Operations.OrderBy(o => o.ExecutionOrder))
            {
                RuleEvaluation ev;
                if (!evalById.TryGetValue(op.RuleId, out ev) || !ev.IsApplicable || ev.AlreadyOptimal || ev.ExcludedByUser || ev.SuppressedByReconciliation)
                    continue;
                var rule = _rules.FirstOrDefault(r => r.Meta.Id.Equals(op.RuleId, StringComparison.OrdinalIgnoreCase));
                if (rule == null) continue;
                if (op.SelectedSubItemIds != null && op.SelectedSubItemIds.Count > 0)
                    liveReport.Model.AddFact("fix.subitems." + op.RuleId, "Manifest", string.Join("|", op.SelectedSubItemIds), "FixCompiler");
                try
                {
                    var res = rule.Apply(liveReport.Model, _mutator, manifest.DryRun);
                    session.Results.Add(res);
                }
                catch (Exception ex)
                {
                    session.Results.Add(new RuleExecutionResult { RuleId = op.RuleId, Success = false, DryRun = manifest.DryRun, Message = "Failed: " + ex.Message });
                    if (!manifest.DryRun)
                    {
                        for (int ri = session.Results.Count - 1; ri >= 0; ri--)
                            for (int ci = session.Results[ri].Changes.Count - 1; ci >= 0; ci--)
                                try { _mutator.RollbackRegistry(session.Results[ri].Changes[ci]); } catch { }
                        session.RolledBack = true;
                        session.RolledBackAtUtc = DateTime.UtcNow;
                        break;
                    }
                }
            }

            if (!manifest.DryRun && !session.RolledBack && session.Results.Any(r => r.Changes.Count > 0 || (r.Success && !r.Skipped)))
            {
                State.Sessions.Add(session);
                bool needsRestart = session.Results.Any(r => r.Verification == VerificationOutcome.RestartRequired);
                State.LastVerification = needsRestart ? VerificationOutcome.RestartRequired : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
                State.LastVerificationSummary = needsRestart ? "Restart required to complete verification" : "Configuration verified";
                State.LastVerifiedAtUtc = DateTime.UtcNow;
                SaveState();
            }
            return session;
        }

        // STAGE 9: Resolution (Transactional, Idempotent, DryRun-capable)
        public TuningSessionRecord Tune(bool includeOptional = false, bool dryRun = false)
        {
            if (!dryRun && _mutator.IsSimulationOnly)
                throw new InvalidOperationException("Cannot run non-dry-run Tune() against a read-only simulation provider.");

            if (!dryRun) State.LastBaseline = _probe.CaptureBaseline();
            var report = ScanAndPlan();
            var session = new TuningSessionRecord
            {
                SessionId = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6),
                TimestampUtc = DateTime.UtcNow,
                MachineFingerprint = report.Model.Capabilities.MachineFingerprint
            };

            var appliedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ev in report.Evaluations)
            {
                if (!ev.IsApplicable || ev.AlreadyOptimal || ev.ExcludedByUser || ev.SuppressedByReconciliation) continue;
                if (ev.Meta.Class == InterventionClass.Guided) continue;
                if (ev.Meta.Class == InterventionClass.Optional && !includeOptional) continue;
                if (ev.Meta.ConflictsWith != null && ev.Meta.ConflictsWith.Any(c => appliedIds.Contains(c))) continue;

                var rule = _rules.First(r => r.Meta.Id == ev.Meta.Id);
                try
                {
                    var res = rule.Apply(report.Model, _mutator, dryRun);
                    session.Results.Add(res);
                    if (res.Success && !res.Skipped) appliedIds.Add(ev.Meta.Id);
                }
                catch (Exception ex)
                {
                    session.Results.Add(new RuleExecutionResult { RuleId = ev.Meta.Id, Success = false, DryRun = dryRun, Message = "Failed: " + ex.Message });
                    // Transactional safety: if an unexpected error occurs mid-session, roll back prior writes in this session
                    if (!dryRun)
                    {
                        for (int ri = session.Results.Count - 1; ri >= 0; ri--)
                            for (int ci = session.Results[ri].Changes.Count - 1; ci >= 0; ci--)
                                try { _mutator.RollbackRegistry(session.Results[ri].Changes[ci]); } catch { }
                        session.RolledBack = true;
                        session.RolledBackAtUtc = DateTime.UtcNow;
                        break;
                    }
                }
            }

            if (!dryRun && session.Results.Any(r => r.Changes.Count > 0 || (r.Success && !r.Skipped)))
            {
                State.Sessions.Add(session);
                bool needsRestart = session.Results.Any(r => r.Verification == VerificationOutcome.RestartRequired);
                State.LastVerification = needsRestart ? VerificationOutcome.RestartRequired : VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
                State.LastVerificationSummary = needsRestart ? "Restart required to complete verification" : "Configuration verified";
                State.LastVerifiedAtUtc = DateTime.UtcNow;
                SaveState();
            }
            return session;
        }

        public VerificationOutcome Verify()
        {
            var after = _probe.Discover();
            var last = State.Sessions.LastOrDefault(s => !s.RolledBack);
            if (last == null)
            {
                State.LastVerification = VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
                State.LastVerificationSummary = "Configuration verified (no active tuning session)";
                State.LastVerifiedAtUtc = DateTime.UtcNow;
                SaveState();
                return State.LastVerification;
            }
            bool allOk = true;
            foreach (var r in last.Results.Where(x => x.Success && !x.Skipped))
            {
                var rule = _rules.FirstOrDefault(x => x.Meta.Id == r.RuleId);
                if (rule != null && rule.Verify(after, after) == VerificationOutcome.InsufficientEvidence) allOk = false;
            }
            State.LastVerification = allOk ? VerificationOutcome.ConfigVerifiedPerformanceUnmeasured : VerificationOutcome.InsufficientEvidence;
            State.LastVerificationSummary = allOk ? "Configuration verified" : "Some changes could not be verified";
            State.LastVerifiedAtUtc = DateTime.UtcNow;
            SaveState();
            return State.LastVerification;
        }

        public bool RollbackSession(string sessionId = null)
        {
            var session = string.IsNullOrEmpty(sessionId)
                ? State.Sessions.LastOrDefault(s => !s.RolledBack)
                : State.Sessions.FirstOrDefault(s => s.SessionId == sessionId && !s.RolledBack);
            if (session == null) return false;

            bool allOk = true;
            for (int i = session.Results.Count - 1; i >= 0; i--)
                for (int j = session.Results[i].Changes.Count - 1; j >= 0; j--)
                    if (!_mutator.RollbackRegistry(session.Results[i].Changes[j])) allOk = false;

            session.RolledBack = true;
            session.RolledBackAtUtc = DateTime.UtcNow;
            State.LastVerification = VerificationOutcome.NotRun;
            State.LastVerificationSummary = "Session rolled back";
            SaveState();
            return allOk;
        }

        public string ExportPortableProfile(string filePath = null)
        {
            var pp = new PortableProfile { ExcludedRuleIds = new List<string>(State.ExcludedRuleIds), ExportedAtUtc = DateTime.UtcNow };
            string payload = _json.Serialize(pp);
            if (!string.IsNullOrEmpty(filePath)) File.WriteAllText(filePath, payload);
            return payload;
        }

        public EngineReport ImportPortableProfile(string filePath)
        {
            var pp = _json.Deserialize<PortableProfile>(File.ReadAllText(filePath));
            if (pp == null) throw new InvalidDataException("Invalid portable EVE profile.");
            State.ExcludedRuleIds = pp.ExcludedRuleIds ?? new List<string>();
            SaveState();
            return ScanAndPlan();
        }
    }
}
