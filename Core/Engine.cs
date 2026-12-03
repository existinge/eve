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
        public string GetActivePowerPlanGuid() { return ""; }
        public bool SetPowerPlan(string guid, bool dryRun, out string error)
        {
            if (!dryRun) throw new InvalidOperationException("EVE LAB isolation: simulation/replay provider cannot modify the live OS.");
            error = ""; return true;
        }
    }

    public class TrueTunerEngine
    {
        readonly ISystemProbe _probe;
        readonly ISystemMutator _rawMutator;          // The real (or simulated) mutator: used for recovery and capability checks
        readonly JournalingMutator _journalMutator;   // Every rule mutation goes through the write-ahead journal
        readonly RecoveryJournal _journal;
        readonly List<IOptimizationRule> _rules;
        readonly string _statePath;
        readonly object _stateLock = new object();
        readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };

        public static Func<DateTime?> BootTimeProvider = DefaultBootTime;

        public EngineState State { get; private set; }
        public RecoveryJournal Journal { get { return _journal; } }
        public ICortexAdvisor OptionalAdvisor { get; set; }
        public string StateLoadWarning { get; private set; }
        public string LastPersistenceError { get; private set; }
        public RollbackReport LastRollbackReport { get; private set; }

        public TrueTunerEngine(ISystemProbe probe, ISystemMutator mutator, string statePath = null, List<IOptimizationRule> rules = null)
        {
            _probe = probe;
            _rawMutator = mutator;
            _journalMutator = new JournalingMutator(mutator);
            _rules = rules ?? RuleLibrary.CreateAll();
            _statePath = statePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"EVE\state.json");
            string stateDir = Path.GetDirectoryName(_statePath) ?? "";
            _journal = new RecoveryJournal(Path.Combine(stateDir, Path.GetFileNameWithoutExtension(_statePath) + "-journal"));
            LoadState();
        }

        static DateTime? DefaultBootTime()
        {
            try
            {
                using (var s = new System.Management.ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem"))
                foreach (System.Management.ManagementObject o in s.Get())
                    return System.Management.ManagementDateTimeConverter.ToDateTime(o["LastBootUpTime"].ToString()).ToUniversalTime();
            }
            catch { }
            return null;
        }

        static SystemCapabilities CloneCapabilities(SystemCapabilities c)
        {
            if (c == null) return null;
            var js = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            var copy = js.Deserialize<SystemCapabilities>(js.Serialize(c));
            var flip = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in copy.DirectXFlipPreferences) flip[kv.Key] = kv.Value;
            copy.DirectXFlipPreferences = flip;
            return copy;
        }

        public void LoadState()
        {
            lock (_stateLock)
            {
                StateLoadWarning = "";
                try
                {
                    if (File.Exists(_statePath) && new FileInfo(_statePath).Length == 0 && !File.Exists(_statePath + ".bak"))
                    {
                        State = new EngineState();       // empty placeholder file (nothing recorded yet)
                        return;
                    }
                    bool usedBackup;
                    string payload = DurableFile.ReadValidated(_statePath, out usedBackup);
                    if (payload != null)
                    {
                        var loaded = _json.Deserialize<EngineState>(payload);
                        if (loaded != null)
                        {
                            State = loaded;
                            if (usedBackup) StateLoadWarning = "EVE's state file was damaged; the previous generation was restored.";
                            return;
                        }
                    }
                    else { State = new EngineState(); return; }
                }
                catch (PersistenceException)
                {
                    try
                    {
                        // Legacy, un-checksummed state files from earlier versions
                        var legacy = _json.Deserialize<EngineState>(File.ReadAllText(_statePath));
                        if (legacy != null) { State = legacy; StateLoadWarning = "State migrated from an older format."; return; }
                    }
                    catch { }
                    QuarantineCorruptState();
                }
                catch { QuarantineCorruptState(); }
                if (State == null) State = new EngineState();
            }
        }

        void QuarantineCorruptState()
        {
            string moved = "";
            try
            {
                moved = _statePath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                File.Move(_statePath, moved);
            }
            catch { moved = ""; }
            State = new EngineState();
            StateLoadWarning = "EVE's state file was corrupt and was set aside" + (moved.Length > 0 ? " (" + Path.GetFileName(moved) + ")" : "") +
                               ". Recovery journals are stored separately and are unaffected.";
        }

        // Atomic, checksummed write. Returns false (and records the reason) instead of failing silently.
        public bool SaveState()
        {
            if (_rawMutator.IsSimulationOnly) return true; // Never pollute live state during read-only replay
            lock (_stateLock)
            {
                try
                {
                    DurableFile.WriteChecksummed(_statePath, _json.Serialize(State));
                    LastPersistenceError = "";
                    return true;
                }
                catch (Exception ex)
                {
                    LastPersistenceError = ex.Message;
                    return false;
                }
            }
        }

        public void SaveStateOrThrow()
        {
            if (!SaveState()) throw new PersistenceException("EVE could not persist its state, so no changes were made: " + LastPersistenceError);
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
            // Allowlist-based anonymization: builds a brand-new object, never mutates the live capability data.
            var cap = DiagnosticPrivacy.Anonymize(_probe.Discover());
            string txt = _json.Serialize(cap);
            if (!string.IsNullOrEmpty(filePath)) File.WriteAllText(filePath, txt);
            return txt;
        }

        // Portable read-only diagnostic bundle for unfamiliar computers (technically incapable of modifying host OS)
        public PortableDiagnosticBundle ExportPortableDiagnosticBundle(string filePath = null)
        {
            var cap = DiagnosticPrivacy.Anonymize(_probe.Discover());

            var roEngine = new TrueTunerEngine(new SnapshotReplayProbe(cap), new ReadOnlySimulationMutator());
            var rep = roEngine.ScanAndPlan(null, OperationMode.ComprehensiveTriage);

            var bundle = new PortableDiagnosticBundle
            {
                CapturedAtUtc = DateTime.UtcNow.Date,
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
                var between = State.Sessions.LastOrDefault(s => s.Outcome == "Completed" && !s.RolledBack && !s.DryRun &&
                                                                s.TimestampUtc > prior.CapturedAtUtc && s.TimestampUtc < session.CapturedAtUtc);
                comparison = PresentMonWorkloadMonitor.CompareSessions(prior, session, between != null ? between.SessionId : null);
                // Workload evidence is stored separately: it must never overwrite configuration/restart verification state.
                State.LastWorkloadVerdict = comparison.Verdict.ToString();
                State.LastWorkloadSummary = comparison.Summary;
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

            ResolvePendingRestart();
            model.Capabilities = _probe.Discover();
            if (ExperimentEngine.InvalidateStaleConclusions(State, model.Capabilities) > 0)
                SaveState();
            EveCortex.PopulateFactGraph(model);
            // Real captured workload evidence (never synthetic) is available to rules that require measurement
            model.WorkloadSessions.AddRange(State.WorkloadBaselines.Where(w => w.IsValidForComparison));
            model.WorkloadProfiles = WorkloadClassifier.Classify(model.Capabilities);
            model.ProblemDiagnoses = PerformanceDiagnosisEngine.Diagnose(model);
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
            string eveMem = "";
            try { eveMem = " · EVE memory: " + Math.Round(Process.GetCurrentProcess().WorkingSet64 / 1048576.0, 1).ToString("0.0") + " MB"; } catch { }
            s1.Checks.Add(new StageCheckRecord
            {
                CheckId = "disc.inventory",
                Title = "Hardware & OS inventory",
                Outcome = CheckOutcome.Passed,
                MetricBadge = _probe.ProviderKind,
                Summary = model.Capabilities.Cpu.Name + " · " + (model.Capabilities.PrimaryGpu != null ? model.Capabilities.PrimaryGpu.Name : "No GPU"),
                TechnicalEvidence = "Form factor: " + model.Capabilities.FormFactor + " · " + model.Facts.Count + " facts · " + model.Capabilities.Sensors.Count + " sensors" + eveMem
            });
            foreach (var u in model.Unknowns) s1.Unknowns.Add(u);
            s1.Activities.Add("Provider: " + _probe.ProviderKind + " · Mode: " + mode);
            s1.Activities.Add("Collected " + model.Facts.Count + " verified facts (" + model.Unknowns.Count + " unknown)");
            s1.Status = StageStatus.Complete;
            s1.Summary = "Complete";
            if (onStageUpdate != null) onStageUpdate(s1);

            // Inject active contextual exceptions (Ignored, Dismissed, ExpectedBehavior) into model facts
            // Reevaluate automatically when relevant circumstances materially change; never hide critical safety issues.
            var activeIgnoredList = new List<IgnoredPreference>();
            if (State.IgnoredPreferences != null)
            {
                var subGroups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var pref in State.IgnoredPreferences)
                {
                    if (IsCriticalSafetyFinding(pref.RuleId, model.Capabilities)) continue;
                    if (HasMateriallyChanged(pref, model.Capabilities))
                    {
                        model.ReconciliationLog.Add("Reevaluated '" + pref.Label + "' because system conditions materially changed.");
                        continue;
                    }
                    activeIgnoredList.Add(pref);
                    if (pref.Kind == ExceptionKind.ExpectedBehavior && string.IsNullOrEmpty(pref.SubItemId))
                        model.AddFact("user.expected." + pref.RuleId, "Preferences", !string.IsNullOrEmpty(pref.ContextDetail) ? pref.ContextDetail : pref.Label, "UserPreferences");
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
                    var activePref = GetActiveRuleException(r.Meta.Id, model.Capabilities);
                    bool excl = activePref != null || State.ExcludedRuleIds.Contains(r.Meta.Id, StringComparer.OrdinalIgnoreCase);
                    bool isExpected = activePref != null && activePref.Kind == ExceptionKind.ExpectedBehavior;
                    bool isDismissed = activePref != null && activePref.Kind == ExceptionKind.DismissedObservation;
                    var ev = r.Evaluate(model, excl);
                    string expSuppressSummary;
                    if (!excl && ExperimentEngine.IsSuppressedByHistory(State, r.Meta.Id, model.Capabilities, out expSuppressSummary))
                    {
                        ev.SuppressedByReconciliation = true;
                        ev.SuppressionReason = expSuppressSummary;
                        ev.AlreadyOptimal = true;
                        ev.CheckOutcome = CheckOutcome.Passed;
                        ev.MetricBadge = "Tested · restored";
                        ev.CurrentStateSummary = expSuppressSummary;
                    }
                    ev.Drift = ClassifyDrift(r, ev, model.Capabilities);
                    // Derive actionable CheckOutcome when rule returned default Passed despite !AlreadyOptimal
                    if (ev.CheckOutcome == CheckOutcome.Passed && ev.IsApplicable && !ev.AlreadyOptimal && !ev.ExcludedByUser)
                    {
                        ev.CheckOutcome = (ev.Meta.Class == InterventionClass.Automatic || ev.Meta.Class == InterventionClass.Optional)
                            ? CheckOutcome.FixAvailable
                            : CheckOutcome.Investigate;
                    }

                    evals.Add(ev);
                    stageEvals.Add(ev);

                    var latestExp = ExperimentEngine.FindLatestForRule(State, r.Meta.Id);
                    bool expEligible = !ev.ExcludedByUser && !ev.SuppressedByReconciliation &&
                        (ev.CheckOutcome == CheckOutcome.FixAvailable || ev.CheckOutcome == CheckOutcome.MeasurementNeeded) &&
                        (r.Meta.Id == "gfx.nvidia_global_power_policy" || r.Meta.Id == "gfx.nvidia_low_latency_mode" ||
                         r.Meta.Id == "cpu.timer_and_throttling" || r.Meta.Id == "cpu.core_parking_ac" ||
                         r.Meta.Id == "net.adapter_power_saving" || r.Meta.Id == "gfx.fullscreen_optimizations" ||
                         r.Meta.Id == "gfx.windowed_game_optimizations" || r.Meta.Id == "gfx.mpo_default" ||
                         r.Meta.Id == "os.game_mode");
                    string expProposal = expEligible
                        ? "Test this setting in a bounded reversible trial and keep it only if efficiency or frame pacing holds."
                        : "";
                    string expNote = latestExp != null && !string.IsNullOrEmpty(latestExp.OutcomeSummary) ? latestExp.OutcomeSummary : "";
                    string trustBadge = "";
                    if (!ev.ExcludedByUser && ev.CheckOutcome == CheckOutcome.FixAvailable)
                    {
                        trustBadge = expEligible ? "Reversible · Experimental" : "Reversible · Verified config";
                        if (r.Meta.RequiresAdmin) trustBadge += " · Admin";
                        if (r.Meta.RequiresRestart) trustBadge += " · Restart";
                    }

                    bool isCritical = IsCriticalSafetyFinding(r.Meta.Id, model.Capabilities);
                    string measId = "", measLbl = "";
                    bool canMeas = false;
                    if (!ev.ExcludedByUser && ev.CheckOutcome == CheckOutcome.MeasurementNeeded)
                    {
                        if (r.Meta.Id == "gfx.cooling_efficiency") { canMeas = true; measId = "measure.cooling"; measLbl = "Measure load"; }
                        else if (r.Meta.Id == "cpu.timer_and_throttling") { canMeas = true; measId = "measure.frame_pacing"; measLbl = "Measure game"; }
                        else if (r.Meta.Id == "storage.headroom") { canMeas = true; measId = "inv.storage_and_trim"; measLbl = "Inspect storage"; }
                    }
                    bool isInv = !ev.ExcludedByUser && ev.CheckOutcome == CheckOutcome.Investigate && !string.IsNullOrEmpty(r.Meta.InvestigationId);
                    bool supportsMarkExpected = !isCritical && isInv && r.Meta.Id.Equals("gfx.unnecessary_activity", StringComparison.OrdinalIgnoreCase);
                    bool supportsDismiss = !isCritical && (isInv || (!ev.ExcludedByUser && ev.CheckOutcome == CheckOutcome.MeasurementNeeded));

                    string verifiedTitle = isExpected
                        ? (!string.IsNullOrEmpty(activePref.ContextDetail) ? activePref.ContextDetail : (activePref.Label + " (expected behavior)"))
                        : (!string.IsNullOrEmpty(r.Meta.VerifiedConditionTitle) ? r.Meta.VerifiedConditionTitle : r.Meta.Title);

                    var chk = new StageCheckRecord
                    {
                        CheckId = r.Meta.Id,
                        Title = r.Meta.Title,
                        VerifiedConditionTitle = verifiedTitle,
                        Outcome = ev.ExcludedByUser ? CheckOutcome.Passed : ev.CheckOutcome,
                        IsOptionalFix = ev.CheckOutcome == CheckOutcome.FixAvailable && ev.Meta.Class == InterventionClass.Optional,
                        MetricBadge = isExpected ? "Expected behavior" : (!string.IsNullOrEmpty(ev.MetricBadge) ? ev.MetricBadge : ev.CurrentStateSummary),
                        Summary = isExpected
                            ? ("Acknowledged as expected (" + ev.CurrentStateSummary + "). EVE still monitors for regressions or excessive overhead.")
                            : (ev.CheckOutcome == CheckOutcome.Passed ? ev.CurrentStateSummary : r.Meta.Summary),
                        Consequence = r.Meta.WhyItMatters,
                        TechnicalEvidence = r.Meta.TechnicalDetail + " · Current: " + ev.CurrentStateSummary,
                        DecisionReason = isExpected
                            ? "Marked as expected by user preference; excluded from attention alerts unless workload regresses."
                            : (isDismissed ? "Dismissed by user observation preference." : (ev.ApplicabilityReason + (ev.SuppressedByReconciliation ? (" · " + ev.SuppressionReason) : ""))),
                        ActionId = !string.IsNullOrEmpty(r.Meta.InvestigationId) ? r.Meta.InvestigationId : r.Meta.Id,
                        ActionLabel = ev.CheckOutcome == CheckOutcome.Investigate ? "Investigate" : (ev.CheckOutcome == CheckOutcome.FixAvailable ? "Fix" : ""),
                        MeasureActionId = measId,
                        MeasureActionLabel = measLbl,
                        CanMeasure = canMeas,
                        SupportsExperiment = expEligible,
                        ExperimentProposalText = expProposal,
                        ExperimentOutcomeNote = expNote,
                        UserExceptionKind = activePref != null ? (ExceptionKind?)activePref.Kind : null,
                        SupportsMarkExpected = supportsMarkExpected,
                        SupportsDismiss = supportsDismiss,
                        IsAcknowledgedExpected = isExpected,
                        IsDismissedByUser = isDismissed,
                        IsInvestigation = isInv,
                        IsFix = !ev.ExcludedByUser && ev.CheckOutcome == CheckOutcome.FixAvailable,
                        IsAutoSelected = !ev.ExcludedByUser && ev.CheckOutcome == CheckOutcome.FixAvailable && ev.Meta.Class == InterventionClass.Automatic,
                        CanIgnore = !isCritical,
                        IsIgnoredByUser = ev.ExcludedByUser && !isExpected,
                        TrustBadge = trustBadge,
                        OutcomeGroup = NormalizeOutcomeGroup(r.Meta.OutcomeGroup, r.Meta.StageNumber),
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

                // Actionable Stage 7 PresentMon frame-pacing measurement check when no valid baseline exists
                if (stage.StageNumber == 7 && model.WorkloadSessions.Count == 0 && !stage.Checks.Any(c => c.CheckId == "app.presentmon_workload"))
                {
                    string cand = PresentMonWorkloadMonitor.FindCandidateGameProcess(model.Capabilities);
                    bool pmAvail = (WorkloadMonitor ?? new PresentMonWorkloadMonitor()).IsAvailable;
                    stage.Checks.Add(new StageCheckRecord
                    {
                        CheckId = "app.presentmon_workload",
                        Title = "Frame-pacing baseline (PresentMon)",
                        Outcome = CheckOutcome.MeasurementNeeded,
                        CanMeasure = true,
                        MeasureActionId = "measure.frame_pacing",
                        MeasureActionLabel = "Measure game",
                        ActionId = "measure.frame_pacing",
                        MetricBadge = cand != null ? ("Detected: " + cand) : (pmAvail ? "Ready when game runs" : "PresentMon not found"),
                        Summary = cand != null
                            ? ("Capture a 10-second frame-time baseline for " + cand + " before changing presentation settings.")
                            : "Launch a game and capture a short PresentMon baseline so EVE can measure real frame-pacing changes.",
                        TechnicalEvidence = "Uses PresentMon CSV telemetry (Avg FPS, 1%/0.1% lows, >33 ms stalls, GPU Busy %)."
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

            string unresolvedMsg;
            bool hasUnresolved = HasUnresolvedRecovery(out unresolvedMsg);
            if (hasUnresolved)
            {
                s8.Checks.Add(new StageCheckRecord
                {
                    CheckId = "recovery.unresolved",
                    Title = "Unresolved recovery state",
                    Outcome = CheckOutcome.Investigate,
                    MetricBadge = "Recovery required",
                    Summary = unresolvedMsg,
                    Consequence = "EVE blocks new tuning changes until prior modifications are verified or restored.",
                    TechnicalEvidence = "Recovery journal check reported incomplete, tampered, or unreadable state.",
                    CanIgnore = false
                });
                s8.Activities.Add("Unresolved recovery: " + unresolvedMsg);
            }

            s8.Activities.Add("Generated " + model.Hypotheses.Count + " cross-component hypotheses");
            if (model.ReconciliationLog.Count == 0) s8.Activities.Add("No cross-system conflicts detected");
            else s8.Activities.AddRange(model.ReconciliationLog);
            s8.Status = hasUnresolved ? StageStatus.Investigate : StageStatus.Complete;
            s8.Summary = hasUnresolved ? "Recovery required" : "Complete";
            if (onStageUpdate != null) onStageUpdate(s8);

            // Compute exact, consistent counts from Checks & Evaluations (ZERO contradictions!)
            var actionableChecks = model.Stages.SelectMany(st => st.Checks).ToList();
            int invCount = actionableChecks.Count(c => c.Outcome == CheckOutcome.Investigate);
            int measCount = actionableChecks.Count(c => c.Outcome == CheckOutcome.MeasurementNeeded);
            int autoFixes = hasUnresolved ? 0 : evals.Count(e => e.IsApplicable && !e.AlreadyOptimal && !e.ExcludedByUser && !e.SuppressedByReconciliation && e.Meta.Class == InterventionClass.Automatic);
            int optFixes = hasUnresolved ? 0 : evals.Count(e => e.IsApplicable && !e.AlreadyOptimal && !e.ExcludedByUser && !e.SuppressedByReconciliation && e.Meta.Class == InterventionClass.Optional);
            int guidedCount = evals.Count(e => e.IsApplicable && !e.AlreadyOptimal && !e.ExcludedByUser && !e.SuppressedByReconciliation && e.Meta.Class == InterventionClass.Guided);

            SystemCondition cond;
            string headline, subtext, primaryLabel, primaryKind;

            if (hasUnresolved)
            {
                cond = SystemCondition.AttentionNeeded;
                headline = "Recovery required";
                subtext = unresolvedMsg;
                primaryLabel = "Refresh status";
                primaryKind = "triage";
            }
            else if (State.LastVerification == VerificationOutcome.RestartRequired)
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

        static string NormalizeOutcomeGroup(string raw, int stageNumber)
        {
            string s = (raw ?? "").ToLowerInvariant();
            if (s.Contains("latency") || s.Contains("responsive") || s.Contains("gaming")) return "Improve gaming responsiveness";
            if (s.Contains("pacing") || s.Contains("frame") || s.Contains("smooth")) return "Improve frame pacing";
            if (s.Contains("power") || s.Contains("graphic") || s.Contains("efficiency")) return "Reduce unnecessary graphics overhead";
            if (s.Contains("background") || s.Contains("overhead") || s.Contains("debloat")) return "Reduce background contention";
            if (stageNumber == 3) return "Reduce unnecessary graphics overhead";
            if (stageNumber == 5) return "Reduce background contention";
            if (stageNumber == 7) return "Improve gaming responsiveness";
            return "Improve system efficiency";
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
                stage.Summary = stage.Coverage.UnimplementedCount > 0 ? "Partial coverage" : "Partial check";
            }
            else
            {
                stage.Status = StageStatus.Healthy;
                stage.Summary = "Healthy";
            }
        }

        public static string HumanizeVerification(VerificationOutcome o)
        {
            switch (o)
            {
                case VerificationOutcome.ConfigVerifiedPerformanceUnmeasured:
                    return "Settings verified · performance not yet measured";
                case VerificationOutcome.ImprovementVerified:
                    return "Settings & performance improvement verified";
                case VerificationOutcome.RestartRequired:
                    return "Restart Windows to finish verification";
                case VerificationOutcome.PartiallyVerified:
                    return "Partially verified — review details";
                case VerificationOutcome.ConfigurationFailed:
                    return "Verification check failed";
                case VerificationOutcome.RegressionDetected:
                    return "Performance regression detected";
                case VerificationOutcome.NoMeaningfulDifference:
                    return "Settings verified · no meaningful FPS change";
                default:
                    return "No active changes";
            }
        }

        public string ExecuteMeasurementAction(string measureActionId)
        {
            if (LastModel == null) ScanAndPlan(null, OperationMode.ComprehensiveTriage);
            if (string.Equals(measureActionId, "measure.cooling", StringComparison.OrdinalIgnoreCase))
            {
                var r = RunInvestigation("inv.cooling_efficiency");
                return r != null ? r.Conclusion : "Cooling measurement completed.";
            }
            if (string.Equals(measureActionId, "measure.frame_pacing", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = PresentMonWorkloadMonitor.FindCandidateGameProcess(LastModel != null ? LastModel.Capabilities : _probe.Discover());
                if (string.IsNullOrEmpty(candidate))
                    return "No active 3D game detected. Launch a game and click 'Measure game' again.";
                WorkloadComparison cmp;
                string err;
                var wk = CaptureWorkload(candidate, 10, "Default", out cmp, out err);
                if (wk == null) return "Frame-pacing measurement unavailable: " + err;
                return cmp != null
                    ? cmp.Summary
                    : string.Format("Measured {0}: {1:0.0} Avg FPS · {2:0.0} FPS 1% Low ({3} frames).", wk.ProcessName, wk.AvgFps, wk.Low1PctFps, wk.SampleCount);
            }
            if (!string.IsNullOrEmpty(measureActionId) && measureActionId.StartsWith("inv.", StringComparison.OrdinalIgnoreCase))
            {
                var r = RunInvestigation(measureActionId);
                return r != null ? r.Conclusion : "Inspection completed.";
            }
            return "Unknown measurement action.";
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

        public bool IsMutatorElevated { get { return _rawMutator.IsElevated; } }
        public void ReloadState() { LoadState(); }

        // --- CONTEXTUAL EXCEPTIONS (IGNORE / DISMISS / EXPECTED BEHAVIOR, MATERIAL-CHANGE REEVALUATION, SAFETY GUARDRAILS) ---
        public bool IsCriticalSafetyFinding(string ruleId, SystemCapabilities cap)
        {
            if (string.IsNullOrEmpty(ruleId)) return false;
            if (ruleId.Equals("recovery.unresolved", StringComparison.OrdinalIgnoreCase)) return true;
            if (cap == null) return false;
            if (ruleId.Equals("gfx.cooling_efficiency", StringComparison.OrdinalIgnoreCase) &&
                (cap.IsThermallyConstrained || (cap.PrimaryGpu != null && cap.PrimaryGpu.IsThermallyThrottled == true)))
                return true;
            if (ruleId.Equals("storage.headroom", StringComparison.OrdinalIgnoreCase) &&
                cap.Drives.Any(d => d.SizeGB > 0 && (d.FreeGB / d.SizeGB) < 0.05))
                return true;
            return false;
        }

        static string BuildContextSnapshot(string ruleId, SystemCapabilities cap, ExceptionKind kind, out double baselinePowerW, out string detail)
        {
            baselinePowerW = 0;
            detail = "";
            if (cap == null) return "default";
            bool ramPressure = cap.TotalRamGB > 0 && (cap.AvailableRamGB < 4.0 || (cap.AvailableRamGB / cap.TotalRamGB) < 0.20);
            if (ruleId.Equals("debloat.startup_and_launchers", StringComparison.OrdinalIgnoreCase))
                return ramPressure ? "ram_pressure" : "ram_ok";
            if (kind == ExceptionKind.ExpectedBehavior && ruleId.Equals("gfx.unnecessary_activity", StringComparison.OrdinalIgnoreCase))
            {
                var pg = cap.PrimaryGpu;
                baselinePowerW = (pg != null && pg.PowerDrawW.HasValue) ? Math.Round(pg.PowerDrawW.Value, 1) : 65.0;
                bool obs = cap.RunningProcesses.Any(p => p.Equals("obs64", StringComparison.OrdinalIgnoreCase) || p.Equals("obs32", StringComparison.OrdinalIgnoreCase)) ||
                           (pg != null && pg.ActiveGpuProcesses.Any(p => p.ProcessName.Equals("obs64", StringComparison.OrdinalIgnoreCase)));
                detail = obs ? "Background recording (OBS) marked as expected" : "Background graphics workload marked as expected";
                return obs ? "gpu_expected_obs" : "gpu_expected_general";
            }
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
            if (pref.Kind == ExceptionKind.ExpectedBehavior && pref.RuleId.Equals("gfx.unnecessary_activity", StringComparison.OrdinalIgnoreCase))
            {
                var pg = cap.PrimaryGpu;
                if (pg != null && pg.IsThermallyThrottled == true) return true;
                // Reevaluate if duplicate capture turns on (e.g., Game DVR enabled alongside OBS)
                bool obsRunning = cap.RunningProcesses.Any(p => p.Equals("obs64", StringComparison.OrdinalIgnoreCase)) ||
                                  (pg != null && pg.ActiveGpuProcesses.Any(p => p.ProcessName.Equals("obs64", StringComparison.OrdinalIgnoreCase)));
                if (obsRunning && cap.Os != null && cap.Os.GameDvrEnabled == true) return true;
                // Reevaluate if OBS switched to software x264 on discrete GPU or has genuinely excessive 3D compositing overhead (>=15%)
                if (obsRunning && cap.ObsConfig != null && !string.IsNullOrEmpty(cap.ObsConfig.Encoder) &&
                    cap.ObsConfig.Encoder.IndexOf("x264", StringComparison.OrdinalIgnoreCase) >= 0 && pg != null && !pg.IsIntegrated)
                    return true;
                if (pg != null && pg.ActiveGpuProcesses.Any(p => p.ProcessName.Equals("obs64", StringComparison.OrdinalIgnoreCase) && p.Util3DPct >= 15.0))
                    return true;
                // Reevaluate if GPU power surges well beyond acknowledged baseline (scaled to hardware TDP rather than fixed universal watts)
                double surgeLimitW = (pg != null && pg.PowerLimitW.HasValue && pg.PowerLimitW.Value > 0)
                    ? Math.Max(18.0, Math.Min(60.0, pg.PowerLimitW.Value * 0.15))
                    : 35.0;
                if (pg != null && pg.PowerDrawW.HasValue && pref.BaselinePowerW > 0 && pg.PowerDrawW.Value > pref.BaselinePowerW + surgeLimitW)
                    return true;
            }
            return false;
        }

        public bool RecordException(string ruleId, string subItemId, string label, ExceptionKind kind, SystemCapabilities currentCap = null)
        {
            var cap = currentCap ?? (LastModel != null ? LastModel.Capabilities : null);
            if (IsCriticalSafetyFinding(ruleId, cap)) return false; // Never conceal critical hardware/stability/recovery risks!

            if (State.IgnoredPreferences == null) State.IgnoredPreferences = new List<IgnoredPreference>();
            subItemId = subItemId ?? "";
            double basePower; string detail;
            string snap = BuildContextSnapshot(ruleId, cap, kind, out basePower, out detail);
            var existing = State.IgnoredPreferences.FirstOrDefault(p =>
                p.RuleId.Equals(ruleId, StringComparison.OrdinalIgnoreCase) &&
                (p.SubItemId ?? "").Equals(subItemId, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Kind = kind;
                existing.ContextSnapshot = snap;
                existing.BaselinePowerW = basePower;
                existing.ContextDetail = detail;
                existing.IgnoredAtUtc = DateTime.UtcNow;
                if (!string.IsNullOrEmpty(label)) existing.Label = label;
                return SaveState();
            }

            var pref = new IgnoredPreference
            {
                RuleId = ruleId,
                SubItemId = subItemId,
                Label = !string.IsNullOrEmpty(label) ? label : (string.IsNullOrEmpty(subItemId) ? ruleId : subItemId),
                Kind = kind,
                IgnoredAtUtc = DateTime.UtcNow,
                ContextSnapshot = snap,
                BaselinePowerW = basePower,
                ContextDetail = detail
            };
            State.IgnoredPreferences.Add(pref);
            if (!SaveState())
            {
                State.IgnoredPreferences.Remove(pref);
                return false;
            }
            return true;
        }

        public bool IgnoreRecommendation(string ruleId, string subItemId, string label, SystemCapabilities currentCap = null)
        {
            return RecordException(ruleId, subItemId, label, ExceptionKind.IgnoredRecommendation, currentCap);
        }

        public bool DismissObservation(string ruleId, string label, SystemCapabilities currentCap = null)
        {
            return RecordException(ruleId, "", label, ExceptionKind.DismissedObservation, currentCap);
        }

        public bool MarkBehaviorAsExpected(string ruleId, string subItemId, string label, SystemCapabilities currentCap = null)
        {
            return RecordException(ruleId, subItemId, label, ExceptionKind.ExpectedBehavior, currentCap);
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

        IgnoredPreference GetActiveRuleException(string ruleId, SystemCapabilities cap)
        {
            if (State.IgnoredPreferences == null) return null;
            var pref = State.IgnoredPreferences.FirstOrDefault(p =>
                p.RuleId.Equals(ruleId, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(p.SubItemId));
            if (pref == null) return null;
            if (IsCriticalSafetyFinding(ruleId, cap)) return null;
            return HasMateriallyChanged(pref, cap) ? null : pref;
        }

        bool IsRuleActivelyIgnored(string ruleId, SystemCapabilities cap)
        {
            if (State.ExcludedRuleIds.Contains(ruleId, StringComparer.OrdinalIgnoreCase)) return true;
            return GetActiveRuleException(ruleId, cap) != null;
        }

        public TuningSessionRecord ExecuteManifest(ExecutionManifest manifest)
        {
            if (manifest != null && manifest.Purpose == "Rollback")
                throw new ManifestRejectedException("Use ExecuteRollbackManifest() for recovery manifests.");

            if (!manifest.DryRun && _rawMutator.IsSimulationOnly)
                throw new InvalidOperationException("Cannot execute non-dry-run manifest against read-only simulation provider.");

            var liveReport = ScanAndPlan(null, OperationMode.TuneAndVerify);
            string err;
            if (!FixCompiler.VerifyIntegrity(manifest, liveReport.Model.Capabilities.MachineFingerprint, out err))
                throw new ManifestRejectedException(err);

            if (!manifest.DryRun)
            {
                if (_journal.IsLockHeld())
                    throw new SessionBusyException("Another EVE tuning or recovery session is currently active.");

                string unresolvedErr;
                if (HasUnresolvedRecovery(out unresolvedErr))
                    throw new InvalidOperationException("Previous session requires recovery before starting a new tuning session: " + unresolvedErr);

                if (!FixCompiler.TryConsume(manifest, out err))
                    throw new ManifestRejectedException(err);

                // Ensure state location is writable before touching any OS configuration
                SaveStateOrThrow();
            }

            return ExecuteOperationsInternal(
                manifest.ManifestId,
                manifest.Operations,
                manifest.DryRun,
                liveReport,
                null);
        }

        public ElevatedExecutionResult ExecuteRollbackManifest(ExecutionManifest manifest)
        {
            var res = new ElevatedExecutionResult { ManifestId = manifest != null ? manifest.ManifestId : "", UsedElevation = _rawMutator.IsElevated };
            if (_rawMutator.IsSimulationOnly)
                throw new InvalidOperationException("Cannot execute recovery manifest against read-only simulation provider.");

            string err;
            if (!FixCompiler.VerifyIntegrity(manifest, null, out err))
                throw new ManifestRejectedException(err);
            if (manifest.Purpose != "Rollback")
                throw new ManifestRejectedException("Schema: expected a rollback manifest.");

            if (_journal.IsLockHeld())
                throw new SessionBusyException("Another EVE tuning or recovery session is currently active.");
            if (!FixCompiler.TryConsume(manifest, out err))
                throw new ManifestRejectedException(err);

            bool ok = RollbackSession(manifest.TargetSessionId);
            res.Rollback = LastRollbackReport;
            res.RollbackState = LastRollbackReport != null ? LastRollbackReport.State : "";
            res.Completed = ok;
            if (!ok && LastRollbackReport != null && LastRollbackReport.Messages.Count > 0)
                res.ErrorMessage = string.Join("; ", LastRollbackReport.Messages.Take(3));
            else if (!ok)
                res.ErrorMessage = "Recovery could not be completed.";
            return res;
        }

        // STAGE 9: Resolution (Transactional, Write-Ahead Journaled, Idempotent, DryRun-capable)
        public TuningSessionRecord Tune(bool includeOptional = false, bool dryRun = false, Dictionary<string, List<string>> subSelections = null)
        {
            if (!dryRun && _rawMutator.IsSimulationOnly)
                throw new InvalidOperationException("Cannot run non-dry-run Tune() against a read-only simulation provider.");

            var report = ScanAndPlan(null, OperationMode.TuneAndVerify);
            var eligibleIds = report.Evaluations
                .Where(ev => ev.IsApplicable && !ev.AlreadyOptimal && !ev.ExcludedByUser && !ev.SuppressedByReconciliation &&
                             ev.Meta.Class != InterventionClass.Guided &&
                             (ev.Meta.Class != InterventionClass.Optional || includeOptional))
                .Select(ev => ev.Meta.Id)
                .ToList();

            var manifest = FixCompiler.Compile(report, eligibleIds, dryRun, subSelections);
            if (!dryRun)
            {
                if (_journal.IsLockHeld())
                    throw new SessionBusyException("Another EVE tuning or recovery session is currently active.");
                string unresolvedErr;
                if (HasUnresolvedRecovery(out unresolvedErr))
                    throw new InvalidOperationException("Previous session requires recovery before starting a new tuning session: " + unresolvedErr);
                SaveStateOrThrow();
            }

            return ExecuteOperationsInternal(
                manifest.ManifestId,
                manifest.Operations,
                dryRun,
                report,
                null);
        }

        TuningSessionRecord ExecuteOperationsInternal(
            string sessionId,
            List<CompiledFixItem> orderedOps,
            bool dryRun,
            EngineReport initialReport,
            JournalSessionHandle existingHandle)
        {
            var beforeCap = CloneCapabilities(initialReport.Model.Capabilities);
            var session = new TuningSessionRecord
            {
                SessionId = sessionId,
                TimestampUtc = FixCompiler.UtcNow(),
                MachineFingerprint = beforeCap.MachineFingerprint,
                DryRun = dryRun,
                RequestedRuleIds = orderedOps.Select(o => o.RuleId).ToList(),
                PreInterventionSnapshot = beforeCap
            };

            if (!dryRun) State.LastBaseline = _probe.CaptureBaseline();

            JournalSessionHandle jh = null;
            bool ownsHandle = false;
            try
            {
                if (!dryRun)
                {
                    jh = existingHandle ?? _journal.BeginSession(sessionId, HostIdentity.UserSid);
                    ownsHandle = existingHandle == null;
                    _journalMutator.Active = jh;
                }

                ISystemMutator activeMutator = dryRun ? (ISystemMutator)_rawMutator : _journalMutator;
                EngineReport curReport = initialReport;
                var evalById = curReport.Evaluations.ToDictionary(e => e.Meta.Id, StringComparer.OrdinalIgnoreCase);
                ExecutionGroupKind? lastGroup = null;
                bool aborted = false;

                foreach (var op in orderedOps.OrderBy(o => o.ExecutionOrder))
                {
                    // Revalidate between batch phase and isolated phase so state/prerequisites stay current
                    if (lastGroup.HasValue && lastGroup.Value != op.Group && !dryRun)
                    {
                        curReport = ScanAndPlan(null, OperationMode.TuneAndVerify);
                        evalById = curReport.Evaluations.ToDictionary(e => e.Meta.Id, StringComparer.OrdinalIgnoreCase);
                    }
                    lastGroup = op.Group;

                    RuleEvaluation ev;
                    if (!evalById.TryGetValue(op.RuleId, out ev) || !ev.IsApplicable || ev.AlreadyOptimal || ev.ExcludedByUser || ev.SuppressedByReconciliation)
                    {
                        session.Results.Add(new RuleExecutionResult { RuleId = op.RuleId, Success = true, Skipped = true, DryRun = dryRun, Message = "No longer applicable or already optimal on revalidation." });
                        continue;
                    }

                    var rule = _rules.FirstOrDefault(r => r.Meta.Id.Equals(op.RuleId, StringComparison.OrdinalIgnoreCase));
                    if (rule == null) continue;

                    if (rule.Meta.SupportsSubSelection || op.HasExplicitSelection || (op.SelectedSubItemIds != null && op.SelectedSubItemIds.Count > 0))
                    {
                        curReport.Model.AddFact("fix.subitems.explicit." + op.RuleId, "Manifest", "true", "FixCompiler");
                        curReport.Model.AddFact("fix.subitems." + op.RuleId, "Manifest", string.Join("|", op.SelectedSubItemIds ?? new List<string>()), "FixCompiler");
                    }

                    _journalMutator.CurrentRuleId = op.RuleId;
                    RuleExecutionResult res = null;
                    try
                    {
                        res = rule.Apply(curReport.Model, activeMutator, dryRun);
                        if (res == null)
                            res = new RuleExecutionResult { RuleId = op.RuleId, Success = false, DryRun = dryRun, Message = "Rule returned null result." };
                        session.Results.Add(res);
                    }
                    catch (Exception ex)
                    {
                        res = new RuleExecutionResult { RuleId = op.RuleId, Success = false, DryRun = dryRun, Message = "Failed: " + ex.Message };
                        session.Results.Add(res);
                    }

                    // Rollback BOTH on thrown exceptions AND on returned Success == false!
                    if (!res.Success)
                    {
                        aborted = true;
                        session.Outcome = "Failed";
                        session.FailureReason = res.Message;
                        if (!dryRun && jh != null)
                        {
                            var rb = JournalRollback.Run(jh, _rawMutator);
                            LastRollbackReport = rb;
                            session.RolledBack = rb.FullyRestored;
                            session.RollbackState = rb.State;
                            session.RolledBackAtUtc = DateTime.UtcNow;
                        }
                        break;
                    }
                }

                // Backfill exact Changes from durable journal entries so mid-rule partial writes are never lost
                if (!dryRun && jh != null)
                {
                    foreach (var r in session.Results)
                    {
                        if (r.Changes == null) r.Changes = new List<RegistryChangeRecord>();
                        if (r.Changes.Count == 0)
                        {
                            foreach (var je in jh.Session.Entries.Where(x => x.RuleId.Equals(r.RuleId, StringComparison.OrdinalIgnoreCase) && x.OpKind == "Registry"))
                            {
                                r.Changes.Add(new RegistryChangeRecord
                                {
                                    Hive = je.Hive, SubKey = je.SubKey, ValueName = je.ValueName,
                                    ExistedBefore = je.ExistedBefore, OriginalValueType = je.OriginalKind, OriginalValue = je.OriginalEncoded,
                                    NewValueType = je.NewKind, NewValue = je.NewEncoded, View = je.View
                                });
                            }
                        }
                    }
                }

                if (!aborted)
                {
                    session.Outcome = dryRun ? "DryRun" : "Completed";
                    if (!dryRun && jh != null) jh.SetState("Completed");
                }
            }
            finally
            {
                _journalMutator.CurrentRuleId = null;
                _journalMutator.Active = null;
                if (ownsHandle && jh != null) jh.Dispose();
            }

            if (!dryRun && (session.Results.Any(r => r.Changes.Count > 0 || !r.Success || (r.Success && !r.Skipped)) || !string.IsNullOrEmpty(session.RollbackState)))
            {
                State.Sessions.Add(session);
                if (session.Outcome == "Completed")
                {
                    var vRep = VerifySessionInternal(session, beforeCap);
                    session.Verification = vRep;
                    State.LastVerification = vRep.Overall;
                    State.LastVerificationSummary = vRep.Summary;
                    State.LastVerifiedAtUtc = DateTime.UtcNow;
                    if (vRep.Overall == VerificationOutcome.RestartRequired)
                        State.PendingRestartSessionId = session.SessionId;
                }
                else
                {
                    State.LastVerification = VerificationOutcome.NotRun;
                    State.LastVerificationSummary = session.RolledBack
                        ? "Changes failed and were rolled back."
                        : "Session failed — recovery may be required.";
                }

                if (!SaveState())
                    session.PersistenceWarning = "Changes were logged in the recovery journal, but state.json could not be updated: " + LastPersistenceError;
            }
            return session;
        }

        public VerificationOutcome Verify()
        {
            return VerifyDetailed().Overall;
        }

        public SessionVerificationReport VerifyDetailed()
        {
            var last = State.Sessions.LastOrDefault(s => !s.RolledBack && s.Outcome == "Completed");
            if (last == null)
            {
                State.LastVerification = VerificationOutcome.NotRun;
                State.LastVerificationSummary = "No active tuning session to verify.";
                SaveState();
                return new SessionVerificationReport { Overall = VerificationOutcome.NotRun, Summary = State.LastVerificationSummary };
            }

            var vRep = VerifySessionInternal(last, last.PreInterventionSnapshot);
            last.Verification = vRep;
            State.LastVerification = vRep.Overall;
            State.LastVerificationSummary = vRep.Summary;
            State.LastVerifiedAtUtc = DateTime.UtcNow;
            SaveState();
            return vRep;
        }

        SessionVerificationReport VerifySessionInternal(TuningSessionRecord session, SystemCapabilities beforeCap)
        {
            var after = _probe.Discover();
            var rep = new SessionVerificationReport
            {
                SessionId = session.SessionId,
                BeforeEvidenceAvailable = beforeCap != null,
                PerformanceMeasured = false
            };

            bool restartedSinceSession = false;
            var boot = BootTimeProvider();
            if (boot.HasValue && boot.Value > session.TimestampUtc)
                restartedSinceSession = true;

            var requested = (session.RequestedRuleIds != null && session.RequestedRuleIds.Count > 0)
                ? session.RequestedRuleIds
                : session.Results.Select(r => r.RuleId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            foreach (string rid in requested)
            {
                var r = session.Results.LastOrDefault(x => x.RuleId.Equals(rid, StringComparison.OrdinalIgnoreCase));
                if (r == null)
                {
                    rep.Operations.Add(new OperationVerification { RuleId = rid, Verdict = OperationVerdict.NotAttempted, Detail = "Operation was not reached." });
                    continue;
                }
                if (!r.Success)
                {
                    rep.Operations.Add(new OperationVerification { RuleId = rid, Verdict = OperationVerdict.Failed, Detail = r.Message });
                    continue;
                }
                if (r.Skipped || r.DryRun)
                {
                    rep.Operations.Add(new OperationVerification { RuleId = rid, Verdict = OperationVerdict.Skipped, Detail = r.Message });
                    continue;
                }

                // Preserve RestartRequired until an actual OS reboot has happened OR live probe already reflects post-reboot value
                bool requiresRestart = r.Verification == VerificationOutcome.RestartRequired;
                var rule = _rules.FirstOrDefault(x => x.Meta.Id.Equals(rid, StringComparison.OrdinalIgnoreCase));
                if (rule == null)
                {
                    rep.Operations.Add(new OperationVerification { RuleId = rid, Verdict = OperationVerdict.Unverified, Detail = "Rule not found for post-verification." });
                    continue;
                }

                OperationVerification ov;
                if (rule is IScopedVerification)
                {
                    ov = ((IScopedVerification)rule).VerifyScoped(beforeCap, after, r);
                }
                else
                {
                    var rv = rule.Verify(beforeCap ?? after, after);
                    if (rv == VerificationOutcome.RestartRequired || (requiresRestart && !restartedSinceSession && rv == VerificationOutcome.ConfigVerifiedPerformanceUnmeasured))
                        ov = new OperationVerification { RuleId = rid, Verdict = requiresRestart && !restartedSinceSession ? OperationVerdict.RestartRequired : OperationVerdict.RestartRequired, Detail = "Restart Windows to confirm effect." };
                    else if (rv == VerificationOutcome.InsufficientEvidence || rv == VerificationOutcome.ConfigurationFailed)
                        ov = new OperationVerification { RuleId = rid, Verdict = OperationVerdict.Failed, Detail = "Post-change readback did not match the requested state." };
                    else
                        ov = new OperationVerification { RuleId = rid, Verdict = OperationVerdict.Verified, Detail = "Configuration verified (performance improvement not measured)." };
                }

                if (requiresRestart && !restartedSinceSession && ov.Verdict == OperationVerdict.Verified)
                {
                    ov.Verdict = OperationVerdict.RestartRequired;
                    ov.Detail = "Configuration written; restart Windows to complete verification.";
                }
                rep.Operations.Add(ov);
            }

            if (rep.Operations.Any(o => o.Verdict == OperationVerdict.Failed))
            {
                bool anyOk = rep.Operations.Any(o => o.Verdict == OperationVerdict.Verified || o.Verdict == OperationVerdict.RestartRequired);
                rep.Overall = anyOk ? VerificationOutcome.PartiallyVerified : VerificationOutcome.ConfigurationFailed;
                rep.Summary = "Some requested configurations failed verification.";
            }
            else if (rep.Operations.Any(o => o.Verdict == OperationVerdict.NotAttempted || o.Verdict == OperationVerdict.Unverified))
            {
                rep.Overall = VerificationOutcome.PartiallyVerified;
                rep.Summary = "Session only partially verified.";
            }
            else if (rep.Operations.Any(o => o.Verdict == OperationVerdict.RestartRequired))
            {
                rep.Overall = VerificationOutcome.RestartRequired;
                rep.Summary = "Restart required to complete verification.";
            }
            else if (rep.Operations.All(o => o.Verdict == OperationVerdict.Skipped))
            {
                rep.Overall = VerificationOutcome.NotRun;
                rep.Summary = "No changes were applied.";
            }
            else
            {
                rep.Overall = VerificationOutcome.ConfigVerifiedPerformanceUnmeasured;
                rep.Summary = "Configuration verified (performance unmeasured).";
            }
            return rep;
        }

        void ResolvePendingRestart()
        {
            if (string.IsNullOrEmpty(State.PendingRestartSessionId)) return;
            var sess = State.Sessions.FirstOrDefault(s => s.SessionId == State.PendingRestartSessionId && !s.RolledBack);
            if (sess == null) { State.PendingRestartSessionId = ""; return; }
            var boot = BootTimeProvider();
            if (boot.HasValue && boot.Value > sess.TimestampUtc)
            {
                State.PendingRestartSessionId = "";
                Verify();
            }
        }

        public bool HasUnresolvedRecovery()
        {
            string ignored;
            return HasUnresolvedRecovery(out ignored);
        }

        public bool HasUnresolvedRecovery(out string summary)
        {
            summary = "";
            var reqSess = State.Sessions.LastOrDefault(s => !s.RolledBack && s.RollbackState == "RecoveryRequired");
            if (reqSess != null)
            {
                summary = string.IsNullOrEmpty(reqSess.FailureReason)
                    ? ("Session " + reqSess.SessionId + " requires recovery.")
                    : reqSess.FailureReason;
                return true;
            }

            if (Directory.Exists(_journal.Dir))
            {
                string dirErr;
                if (!RecoverySecurity.ValidateDirectorySafe(_journal.Dir, out dirErr))
                {
                    summary = "Recovery journal directory failed security verification: " + dirErr;
                    return true;
                }
                foreach (var f in Directory.GetFiles(_journal.Dir, "*.journal.json"))
                {
                    string name = Path.GetFileName(f);
                    string sid = name.Substring(0, name.Length - ".journal.json".Length);
                    try
                    {
                        var js = _journal.Load(sid);
                        if (js.State == "Open" || js.State == "RecoveryRequired")
                        {
                            summary = "Interrupted or unfinished tuning session " + sid + " requires recovery.";
                            return true;
                        }
                    }
                    catch (Exception ex)
                    {
                        summary = "Recovery journal " + sid + " could not be validated: " + ex.Message;
                        return true;
                    }
                }
            }

            if (!string.IsNullOrEmpty(State.UnresolvedRecoverySummary))
            {
                summary = State.UnresolvedRecoverySummary;
                return true;
            }
            return false;
        }

        public string ResolveRollbackTargetId(string sessionId = null)
        {
            if (!string.IsNullOrEmpty(sessionId)) return sessionId;
            var rec = State.Sessions.LastOrDefault(s => !s.RolledBack && s.RollbackState == "RecoveryRequired");
            if (rec != null) return rec.SessionId;
            var active = State.Sessions.LastOrDefault(s => !s.RolledBack && s.Outcome == "Completed");
            if (active != null) return active.SessionId;

            foreach (var sid in _journal.ListSessionIds().OrderByDescending(x => x, StringComparer.Ordinal))
            {
                try
                {
                    var js = _journal.Load(sid);
                    if (js.State == "Open" || js.State == "RecoveryRequired" || js.State == "Completed")
                        return sid;
                }
                catch { }
            }
            return null;
        }

        public bool RequiresElevationForRollback(string sessionId = null)
        {
            string sid = ResolveRollbackTargetId(sessionId);
            if (string.IsNullOrEmpty(sid)) return false;
            try
            {
                var js = _journal.Load(sid);
                return RecoveryPolicy.RequiresElevation(js);
            }
            catch
            {
                var sess = State.Sessions.FirstOrDefault(s => s.SessionId == sid);
                if (sess != null)
                    return sess.Results.Any(r => r.RuleId == "os.power_plan" || r.Changes.Any(c => string.Equals(c.Hive, "HKLM", StringComparison.OrdinalIgnoreCase)));
                return false;
            }
        }

        public string ReconcileInterruptedSessions()
        {
            if (_rawMutator.IsSimulationOnly) return "";
            if (_journal.IsLockHeld()) return "Recovery skipped: another worker is active.";

            int fixedCount = 0;
            var alerts = new List<string>();
            if (Directory.Exists(_journal.Dir))
            {
                string dirErr;
                if (!RecoverySecurity.ValidateDirectorySafe(_journal.Dir, out dirErr))
                {
                    State.UnresolvedRecoverySummary = "Recovery journal directory failed security check: " + dirErr;
                    SaveState();
                    return State.UnresolvedRecoverySummary;
                }

                var files = Directory.GetFiles(_journal.Dir, "*.journal.json").OrderBy(f => f, StringComparer.Ordinal).ToList();
                foreach (var f in files)
                {
                    string name = Path.GetFileName(f);
                    string sid = name.Substring(0, name.Length - ".journal.json".Length);
                    JournalSession js;
                    try { js = _journal.Load(sid); }
                    catch (Exception ex)
                    {
                        string msg = "Recovery journal '" + sid + "' is unreadable or failed security validation: " + ex.Message;
                        alerts.Add(msg);
                        MarkSessionRecoveryRequired(sid, msg);
                        continue;
                    }

                    if (js.State == "Open" || js.State == "RecoveryRequired")
                    {
                        if (RecoveryPolicy.RequiresElevation(js) && !_rawMutator.IsElevated)
                        {
                            string msg = "Interrupted session '" + sid + "' modified administrator settings and requires elevated recovery.";
                            alerts.Add(msg);
                            MarkSessionRecoveryRequired(sid, msg);
                            continue;
                        }

                        try
                        {
                            using (var jh = _journal.OpenForRecovery(sid))
                            {
                                var rb = JournalRollback.Run(jh, _rawMutator);
                                LastRollbackReport = rb;
                                var stSess = EnsureSessionRecord(sid);
                                stSess.RolledBack = rb.FullyRestored;
                                stSess.RollbackState = rb.State;
                                stSess.RolledBackAtUtc = DateTime.UtcNow;
                                if (!rb.FullyRestored)
                                {
                                    string msg = "Recovery incomplete for session '" + sid + "' (" + rb.State + "): " + string.Join("; ", rb.Messages.Take(2));
                                    stSess.FailureReason = msg;
                                    alerts.Add(msg);
                                }
                                else
                                {
                                    stSess.FailureReason = "";
                                }
                                fixedCount++;
                            }
                        }
                        catch (Exception ex)
                        {
                            string msg = "Recovery failed for session '" + sid + "': " + ex.Message;
                            alerts.Add(msg);
                            MarkSessionRecoveryRequired(sid, msg);
                        }
                    }
                }
            }

            if (alerts.Count > 0)
                State.UnresolvedRecoverySummary = string.Join(" | ", alerts);
            else if (fixedCount > 0 && !State.Sessions.Any(s => !s.RolledBack && s.RollbackState == "RecoveryRequired"))
                State.UnresolvedRecoverySummary = "";

            if (fixedCount > 0 || alerts.Count > 0) SaveState();
            if (alerts.Count > 0) return string.Join(" ", alerts);
            return fixedCount > 0 ? ("Reconciled " + fixedCount + " interrupted session(s).") : "";
        }

        TuningSessionRecord EnsureSessionRecord(string sid)
        {
            var st = State.Sessions.FirstOrDefault(s => s.SessionId == sid);
            if (st == null)
            {
                st = new TuningSessionRecord { SessionId = sid, TimestampUtc = DateTime.UtcNow, Outcome = "Interrupted" };
                State.Sessions.Add(st);
            }
            return st;
        }

        void MarkSessionRecoveryRequired(string sid, string reason)
        {
            var st = EnsureSessionRecord(sid);
            st.RolledBack = false;
            st.RollbackState = "RecoveryRequired";
            st.FailureReason = reason;
        }

        public bool RollbackSession(string sessionId = null)
        {
            string targetId = ResolveRollbackTargetId(sessionId);
            if (string.IsNullOrEmpty(targetId)) return false;
            var session = EnsureSessionRecord(targetId);

            try
            {
                using (var jh = _journal.OpenForRecovery(targetId))
                {
                    if (RecoveryPolicy.RequiresElevation(jh.Session) && !_rawMutator.IsElevated)
                    {
                        LastRollbackReport = new RollbackReport
                        {
                            SessionId = targetId,
                            State = "RecoveryRequired",
                            Messages = new List<string> { "Administrator approval is required to restore HKLM/power-plan settings." }
                        };
                        MarkSessionRecoveryRequired(targetId, LastRollbackReport.Messages[0]);
                        State.UnresolvedRecoverySummary = LastRollbackReport.Messages[0];
                        SaveState();
                        return false;
                    }

                    var rb = JournalRollback.Run(jh, _rawMutator);
                    LastRollbackReport = rb;
                    session.RolledBack = rb.FullyRestored;
                    session.RollbackState = rb.State;
                    session.RolledBackAtUtc = DateTime.UtcNow;
                    if (rb.FullyRestored)
                    {
                        session.FailureReason = "";
                        if (State.PendingRestartSessionId == session.SessionId) State.PendingRestartSessionId = "";
                        if (!State.Sessions.Any(s => !s.RolledBack && s.RollbackState == "RecoveryRequired"))
                            State.UnresolvedRecoverySummary = "";
                        State.LastVerification = VerificationOutcome.NotRun;
                        State.LastVerificationSummary = "Session rolled back and verified";
                    }
                    else
                    {
                        session.FailureReason = string.Join("; ", rb.Messages.Take(2));
                        State.UnresolvedRecoverySummary = "Rollback incomplete (" + rb.State + "): " + session.FailureReason;
                        State.LastVerificationSummary = State.UnresolvedRecoverySummary;
                    }
                    SaveState();
                    return rb.FullyRestored;
                }
            }
            catch (Exception ex)
            {
                string msg = "Rollback blocked for session '" + targetId + "': " + ex.Message;
                LastRollbackReport = new RollbackReport
                {
                    SessionId = targetId,
                    State = "RecoveryRequired",
                    Failed = 1,
                    Messages = new List<string> { msg }
                };
                MarkSessionRecoveryRequired(targetId, msg);
                State.UnresolvedRecoverySummary = msg;
                SaveState();
                return false;
            }
        }

        public ExperimentRecord RunExperiment(string ruleId, bool keepInconclusive = false, int sampleCount = 3, int intervalMs = 500)
        {
            return ExperimentEngine.RunEfficiencyExperiment(this, _probe, ruleId, sampleCount, intervalMs, keepInconclusive);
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
