using System;
using System.Collections.Generic;
using System.Linq;

namespace Eve.Core
{
    // Explicit, independently testable retention decision policy for empirical experiments.
    // Every condition is conjunctive and verifiable across the full decision truth table.
    public static class ExperimentRetentionPolicy
    {
        public const double MinWorkloadImprovementPct = 3.0;
        public const double MaxAllowedSecondaryDropPct = -1.0;
        public const double MaxEfficiencyUtilDriftPct = 15.0;
        public const double MinEfficiencyPowerReductionW = 3.0;
        public const double MinEfficiencyPowerReductionRatio = 0.08;
        public const double MaxEfficiencyTempIncreaseC = 3.0;

        public static bool ShouldRetainWorkload(WorkloadComparison cmp, bool qualityOk, out string reason)
        {
            if (!qualityOk) { reason = "Quality or existing user preferences were disrupted."; return false; }
            if (cmp == null) { reason = "No follow-up comparison available."; return false; }
            if (cmp.IncomparabilityReasons != null && cmp.IncomparabilityReasons.Count > 0)
            { reason = "Sessions were not comparable."; return false; }
            if (cmp.Verdict != VerificationOutcome.ImprovementVerified)
            { reason = "Comparison verdict was " + cmp.Verdict + ", not ImprovementVerified."; return false; }
            bool confidenceMet = string.Equals(cmp.Confidence, "High", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(cmp.Confidence, "Moderate", StringComparison.OrdinalIgnoreCase);
            if (!confidenceMet)
            { reason = "Statistical confidence (" + (cmp.Confidence ?? "Unknown") + ") is insufficient for automatic retention."; return false; }
            bool magnitudeMet = cmp.AvgFpsDeltaPct >= MinWorkloadImprovementPct || cmp.Low1PctFpsDeltaPct >= MinWorkloadImprovementPct;
            bool noSecondaryDrop = cmp.AvgFpsDeltaPct > MaxAllowedSecondaryDropPct && cmp.Low1PctFpsDeltaPct > MaxAllowedSecondaryDropPct;
            if (!magnitudeMet || !noSecondaryDrop)
            { reason = "Improvement magnitude or secondary pacing guard not met."; return false; }
            reason = "Verified comparable improvement with " + cmp.Confidence + " confidence and preserved quality.";
            return true;
        }

        public static bool ShouldRetainEfficiency(
            ExperimentTelemetrySnapshot before,
            ExperimentTelemetrySnapshot after,
            bool qualityOk,
            out string reason,
            out bool isRegression,
            out bool isIncomparable)
        {
            isRegression = false;
            isIncomparable = false;
            if (!qualityOk) { isRegression = true; reason = "Quality or display mode was disrupted."; return false; }
            if (before == null || after == null || !before.HasPowerTelemetry || !after.HasPowerTelemetry)
            { isIncomparable = true; reason = "GPU power telemetry unavailable before or after adjustment."; return false; }
            double utilDrift = Math.Abs(after.AvgUtilPct - before.AvgUtilPct);
            double maxAllowedDrift = before.AvgUtilPct < 20.0 ? 10.0 : MaxEfficiencyUtilDriftPct;
            if (utilDrift > maxAllowedDrift)
            { isIncomparable = true; reason = string.Format("Background GPU load shifted by {0:0}% during testing (limit {1:0}%).", utilDrift, maxAllowedDrift); return false; }
            double powerDeltaW = Math.Round(after.AvgPowerW - before.AvgPowerW, 1);
            double scaledMinDeltaW = Math.Max(2.0, Math.Min(8.0, before.AvgPowerW * MinEfficiencyPowerReductionRatio));
            if (powerDeltaW >= scaledMinDeltaW || after.AvgTempC > before.AvgTempC + MaxEfficiencyTempIncreaseC)
            { isRegression = true; reason = string.Format("Power ({0:0.0} -> {1:0.0} W) or temperature ({2:0.0} -> {3:0.0} C) regressed.", before.AvgPowerW, after.AvgPowerW, before.AvgTempC, after.AvgTempC); return false; }
            bool improved = powerDeltaW <= -scaledMinDeltaW;
            if (!improved)
            { reason = "No meaningful efficiency difference observed."; return false; }
            reason = string.Format("Measured lower power draw ({0:0.0} W -> {1:0.0} W) at comparable load ({2:0}%).", before.AvgPowerW, after.AvgPowerW, after.AvgUtilPct);
            return true;
        }
    }

    // Empirical Adaptive Experiment & Local Knowledge Engine.
    // Every experiment uses authorized FixCompiler manifests and write-ahead RecoveryJournal safety.
    // Regressions, quality disruptions, or inconclusive outcomes automatically restore original settings
    // and NEVER claim restoration without verified recovery.
    public static class ExperimentEngine
    {
        public const int MaxBaselineAgeMinutes = 30;
        public static Func<DateTime> UtcNow = delegate { return DateTime.UtcNow; };
        public static Func<TrueTunerEngine, string, ElevatedExecutionResult> RollbackExecutor =
            delegate(TrueTunerEngine eng, string sid) { return FixCompiler.ExecuteRollback(eng, sid); };

        public static string BuildContextSignature(SystemCapabilities cap)
        {
            if (cap == null) return "";
            var pg = cap.PrimaryGpu;
            string drv = pg != null ? (pg.DriverVersion ?? "") : "";
            return string.Format("{0}|drv:{1}|b:{2}|bat:{3}|plan:{4}|disp:{5}",
                cap.MachineFingerprint ?? "",
                drv,
                cap.Os != null ? cap.Os.BuildNumber : 0,
                cap.OnBatteryPower ? 1 : 0,
                cap.Os != null ? (cap.Os.ActivePowerPlanGuid ?? "").Trim('{', '}').ToLowerInvariant() : "",
                cap.Displays != null ? cap.Displays.Count : 0);
        }

        public static string CurrentDriverVersion(SystemCapabilities cap)
        {
            var pg = cap != null ? cap.PrimaryGpu : null;
            return pg != null ? (pg.DriverVersion ?? "") : "";
        }

        public static int InvalidateStaleConclusions(EngineState state, SystemCapabilities cap)
        {
            if (state == null || state.Experiments == null || cap == null) return 0;
            int invalidated = 0;
            string curDrv = CurrentDriverVersion(cap);
            string curFp = cap.MachineFingerprint ?? "";
            int curBuild = cap.Os != null ? cap.Os.BuildNumber : 0;

            foreach (var exp in state.Experiments)
            {
                if (exp.Status == "Invalidated" || exp.Status == "Planned") continue;
                bool drvChanged = !string.IsNullOrEmpty(exp.DriverVersion) && !string.IsNullOrEmpty(curDrv) &&
                                  !string.Equals(exp.DriverVersion, curDrv, StringComparison.OrdinalIgnoreCase);
                bool hwChanged = !string.IsNullOrEmpty(exp.HardwareFingerprint) && !string.IsNullOrEmpty(curFp) &&
                                 !string.Equals(exp.HardwareFingerprint, curFp, StringComparison.OrdinalIgnoreCase);
                bool osChanged = exp.OsBuild > 0 && curBuild > 0 && exp.OsBuild != curBuild;
                if (drvChanged || hwChanged || osChanged)
                {
                    exp.Status = "Invalidated";
                    string why = drvChanged
                        ? string.Format("GPU driver changed ({0} -> {1})", exp.DriverVersion, curDrv)
                        : (osChanged ? string.Format("Windows build changed ({0} -> {1})", exp.OsBuild, curBuild) : "Hardware/display configuration changed");
                    exp.Limitations.Add("Prior conclusion invalidated: " + why + ".");
                    invalidated++;
                }
            }
            return invalidated;
        }

        public static ExperimentRecord FindLatestForRule(EngineState state, string ruleId)
        {
            if (state == null || state.Experiments == null || string.IsNullOrEmpty(ruleId)) return null;
            return state.Experiments.LastOrDefault(e => string.Equals(e.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsSuppressedByHistory(EngineState state, string ruleId, SystemCapabilities cap, out string summary)
        {
            summary = "";
            if (state == null || state.Experiments == null || cap == null) return false;
            string sig = BuildContextSignature(cap);
            var prior = state.Experiments.LastOrDefault(e =>
                string.Equals(e.RuleId, ruleId, StringComparison.OrdinalIgnoreCase) &&
                e.Status != "Invalidated" &&
                string.Equals(e.ContextSignature, sig, StringComparison.OrdinalIgnoreCase));
            if (prior == null) return false;
            if (prior.Status == "RestoredRegression" || prior.Status == "RestoredQualityDisruption" ||
                (prior.Status == "RestoredInconclusive" && prior.Verdict == VerificationOutcome.NoMeaningfulDifference))
            {
                summary = prior.OutcomeSummary;
                return true;
            }
            return false;
        }

        public static ExperimentTelemetrySnapshot CaptureTelemetrySnapshot(ISystemProbe probe, int sampleCount = 3, int intervalMs = 500)
        {
            var list = new List<SystemCapabilities>();
            bool isLive = probe != null && string.Equals(probe.ProviderKind, "Live", StringComparison.OrdinalIgnoreCase);
            int n = Math.Max(1, sampleCount);
            for (int i = 0; i < n; i++)
            {
                var snap = probe.Discover();
                if (snap != null) list.Add(snap);
                if (isLive && i < n - 1 && intervalMs > 0) System.Threading.Thread.Sleep(intervalMs);
            }
            var last = list.LastOrDefault() ?? new SystemCapabilities();
            var pg = last.PrimaryGpu;
            var gpuSamples = list.Select(c => c.PrimaryGpu).Where(g => g != null).ToList();
            var powerVals = gpuSamples.Where(g => g.PowerDrawW.HasValue).Select(g => g.PowerDrawW.Value).ToList();
            return new ExperimentTelemetrySnapshot
            {
                CapturedAtUtc = UtcNow(),
                HardwareFingerprint = last.MachineFingerprint ?? "",
                DriverVersion = pg != null ? (pg.DriverVersion ?? "") : "",
                PState = pg != null ? (pg.PState ?? "Unknown") : "Unknown",
                HasPowerTelemetry = powerVals.Count > 0,
                AvgPowerW = powerVals.Count > 0 ? powerVals.Average() : 0.0,
                AvgUtilPct = gpuSamples.Where(g => g.UtilPct.HasValue).Select(g => (double)g.UtilPct.Value).DefaultIfEmpty(0).Average(),
                AvgClockMHz = gpuSamples.Where(g => g.ClockMHz.HasValue).Select(g => (double)g.ClockMHz.Value).DefaultIfEmpty(0).Average(),
                AvgMemClockMHz = gpuSamples.Where(g => g.MemClockMHz.HasValue).Select(g => (double)g.MemClockMHz.Value).DefaultIfEmpty(0).Average(),
                AvgTempC = gpuSamples.Where(g => g.TempC.HasValue).Select(g => g.TempC.Value).DefaultIfEmpty(0).Average(),
                DedicatedVramMB = gpuSamples.Where(g => g.GpuDedicatedUsedMB.HasValue).Select(g => g.GpuDedicatedUsedMB.Value).DefaultIfEmpty(0).Average(),
                SharedVramMB = gpuSamples.Where(g => g.GpuSharedUsedMB.HasValue).Select(g => g.GpuSharedUsedMB.Value).DefaultIfEmpty(0).Average(),
                SampleCount = list.Count
            };
        }

        public static bool VerifyQualityPreserved(SystemCapabilities before, SystemCapabilities after, out string issue)
        {
            issue = "";
            if (before == null || after == null) return true;
            // Ensure primary display resolution / refresh rate were not degraded
            var bp = before.Displays != null ? before.Displays.FirstOrDefault(d => d.IsPrimary) ?? before.Displays.FirstOrDefault() : null;
            var ap = after.Displays != null ? after.Displays.FirstOrDefault(d => d.IsPrimary) ?? after.Displays.FirstOrDefault() : null;
            if (bp != null && ap != null && (bp.Width != ap.Width || bp.Height != ap.Height || ap.RefreshHz < bp.RefreshHz))
            {
                issue = string.Format("Display mode changed ({0}x{1}@{2}Hz -> {3}x{4}@{5}Hz).", bp.Width, bp.Height, bp.RefreshHz, ap.Width, ap.Height, ap.RefreshHz);
                return false;
            }
            // Ensure OBS installed/configured encoder quality wasn't dropped
            if (before.ObsConfig != null && before.ObsConfig.IsInstalled && after.ObsConfig != null &&
                !string.Equals(before.ObsConfig.Encoder, after.ObsConfig.Encoder, StringComparison.OrdinalIgnoreCase))
            {
                issue = "OBS encoder unexpectedly changed (" + before.ObsConfig.Encoder + " -> " + after.ObsConfig.Encoder + ").";
                return false;
            }
            // Ensure pre-existing per-game DirectX GpuPreference=1 / AutoHDR settings were preserved
            foreach (var kv in before.DirectXFlipPreferences)
            {
                string afterVal;
                if (!after.DirectXFlipPreferences.TryGetValue(kv.Key, out afterVal)) continue;
                var bPrefs = DirectXFlipModelRule.ParsePrefs(kv.Value);
                var aPrefs = DirectXFlipModelRule.ParsePrefs(afterVal);
                foreach (var item in bPrefs)
                {
                    if (item.Key.Equals("SwapEffectUpgradeEnable", StringComparison.OrdinalIgnoreCase)) continue;
                    var match = aPrefs.FirstOrDefault(x => x.Key.Equals(item.Key, StringComparison.OrdinalIgnoreCase));
                    if (string.IsNullOrEmpty(match.Key) || !string.Equals(match.Value, item.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        issue = "Existing DirectX preference '" + item.Key + "' was altered for " + System.IO.Path.GetFileName(kv.Key) + ".";
                        return false;
                    }
                }
            }
            return true;
        }

        // Executes a full bounded workload A/B experiment using PresentMon captures + FixCompiler + automatic rollback on regression/inconclusive.
        public static ExperimentRecord RunWorkloadExperiment(
            TrueTunerEngine engine,
            ISystemProbe probe,
            string ruleId,
            WorkloadCaptureSession baseline,
            Func<WorkloadCaptureSession> measureFollowUp,
            bool keepInconclusive = false,
            Dictionary<string, List<string>> subSelections = null)
        {
            var beforeCap = probe.Discover();
            var exp = NewRecord(ruleId, "Workload", baseline != null ? baseline.ProcessName : "", beforeCap);
            exp.BaselineWorkload = baseline;

            if (baseline == null || !baseline.IsValidForComparison)
            {
                exp.Status = "NeverApplied";
                exp.Verdict = VerificationOutcome.InsufficientEvidence;
                exp.OutcomeSummary = "Baseline capture is invalid or confounded; experiment aborted without changes.";
                RecordAndSave(engine, exp);
                return exp;
            }
            if ((UtcNow() - baseline.CapturedAtUtc).TotalMinutes > MaxBaselineAgeMinutes)
            {
                exp.Status = "NeverApplied";
                exp.Verdict = VerificationOutcome.IncomparableWorkload;
                exp.Limitations.Add("Baseline capture was older than " + MaxBaselineAgeMinutes + " minutes (stale baseline rejected).");
                exp.OutcomeSummary = "Baseline capture was too old to safely compare. Re-capture a fresh baseline before testing.";
                RecordAndSave(engine, exp);
                return exp;
            }
            if (!string.IsNullOrEmpty(baseline.GpuDriverVersion) && !string.IsNullOrEmpty(exp.DriverVersion) &&
                !string.Equals(baseline.GpuDriverVersion, exp.DriverVersion, StringComparison.OrdinalIgnoreCase))
            {
                exp.Status = "NeverApplied";
                exp.Verdict = VerificationOutcome.IncomparableWorkload;
                exp.OutcomeSummary = string.Format("GPU driver changed since baseline ({0} -> {1}); stale baseline rejected.", baseline.GpuDriverVersion, exp.DriverVersion);
                RecordAndSave(engine, exp);
                return exp;
            }

            var report = engine.ScanAndPlan(null, OperationMode.TuneAndVerify);
            var mf = FixCompiler.Compile(report, new[] { ruleId }, false, subSelections);
            if (mf.Operations.Count == 0)
            {
                exp.Status = "NeverApplied";
                exp.Verdict = VerificationOutcome.NotRun;
                string rej = mf.Rejected.Count > 0 ? mf.Rejected[0].Reason : "Rule not eligible on current configuration.";
                exp.OutcomeSummary = "Adjustment was not applied: " + rej;
                RecordAndSave(engine, exp);
                return exp;
            }

            var exec = FixCompiler.Execute(engine, mf);
            if (!HandleForwardExecutionOutcome(exec, exp))
            {
                RecordAndSave(engine, exp);
                return exp;
            }

            WorkloadCaptureSession follow = null;
            string measureErr = "";
            try { follow = measureFollowUp != null ? measureFollowUp() : null; }
            catch (Exception mex) { follow = null; measureErr = mex.Message; }
            exp.FollowUpWorkload = follow;
            if (!string.IsNullOrEmpty(measureErr)) exp.Limitations.Add("Follow-up measurement failed: " + measureErr);

            var afterCap = probe.Discover();
            string qualityIssue;
            bool qualityOk = VerifyQualityPreserved(beforeCap, afterCap, out qualityIssue);

            var cmp = (follow != null && follow.IsValidForComparison)
                ? PresentMonWorkloadMonitor.CompareSessions(baseline, follow, exec.Session.SessionId)
                : new WorkloadComparison { Verdict = VerificationOutcome.InsufficientEvidence, Summary = "Follow-up capture did not meet validity requirements." };

            exp.Verdict = cmp.Verdict;
            exp.Limitations.AddRange(cmp.Limitations ?? new List<string>());
            if (cmp.IncomparabilityReasons != null) exp.Limitations.AddRange(cmp.IncomparabilityReasons);

            string retainReason;
            if (!qualityOk)
            {
                exp.Verdict = VerificationOutcome.RegressionDetected;
                ApplyVerifiedRollback(engine, exec.Session.SessionId, exp, "RestoredQualityDisruption",
                    "EVE restored your original settings because quality/preferences were disrupted: " + qualityIssue);
            }
            else if (cmp.Verdict == VerificationOutcome.RegressionDetected)
            {
                ApplyVerifiedRollback(engine, exec.Session.SessionId, exp, "RestoredRegression",
                    string.Format("EVE tested this adjustment, measured lower frame pacing ({0}), and automatically restored your original settings.", cmp.Summary));
            }
            else if (ExperimentRetentionPolicy.ShouldRetainWorkload(cmp, qualityOk, out retainReason))
            {
                exp.Status = "Kept";
                exp.Attributable = true;
                exp.OutcomeSummary = "Frame pacing improved during the test (" + cmp.Summary + "). Your original settings remain available through Undo.";
            }
            else
            {
                if (!string.IsNullOrEmpty(retainReason)) exp.Limitations.Add(retainReason);
                if (keepInconclusive)
                {
                    exp.Status = "Kept";
                    exp.KeepInconclusiveExplicitly = true;
                    exp.OutcomeSummary = "EVE tested this adjustment (" + cmp.Summary + "); kept by explicit user choice.";
                }
                else
                {
                    ApplyVerifiedRollback(engine, exec.Session.SessionId, exp, "RestoredInconclusive",
                        "EVE tested this adjustment but found no verified improvement (" + cmp.Summary + "). Your original settings have been restored.");
                }
            }

            exp.CompletedAtUtc = UtcNow();
            RecordAndSave(engine, exp);
            return exp;
        }

        // Executes a bounded power/clock/efficiency experiment (measures live GPU power, utilization, clocks & quality before/after).
        public static ExperimentRecord RunEfficiencyExperiment(
            TrueTunerEngine engine,
            ISystemProbe probe,
            string ruleId,
            int sampleCount = 3,
            int intervalMs = 500,
            bool keepInconclusive = false)
        {
            var beforeCap = probe.Discover();
            var exp = NewRecord(ruleId, "Efficiency", "", beforeCap);
            var baseTel = CaptureTelemetrySnapshot(probe, sampleCount, intervalMs);
            exp.BaselineTelemetry = baseTel;

            var report = engine.ScanAndPlan(null, OperationMode.TuneAndVerify);
            var mf = FixCompiler.Compile(report, new[] { ruleId }, false);
            if (mf.Operations.Count == 0)
            {
                exp.Status = "NeverApplied";
                exp.Verdict = VerificationOutcome.NotRun;
                string rej = mf.Rejected.Count > 0 ? mf.Rejected[0].Reason : "Rule not eligible on current machine.";
                exp.OutcomeSummary = "Experiment skipped: " + rej;
                RecordAndSave(engine, exp);
                return exp;
            }

            var exec = FixCompiler.Execute(engine, mf);
            if (!HandleForwardExecutionOutcome(exec, exp))
            {
                RecordAndSave(engine, exp);
                return exp;
            }

            ExperimentTelemetrySnapshot followTel = null;
            try { followTel = CaptureTelemetrySnapshot(probe, sampleCount, intervalMs); }
            catch (Exception mex) { exp.Limitations.Add("Follow-up telemetry failed: " + mex.Message); }
            exp.FollowUpTelemetry = followTel;

            var afterCap = probe.Discover();
            string qualityIssue;
            bool qualityOk = VerifyQualityPreserved(beforeCap, afterCap, out qualityIssue);

            string retainReason;
            bool isReg, isInc;
            bool retain = ExperimentRetentionPolicy.ShouldRetainEfficiency(baseTel, followTel, qualityOk, out retainReason, out isReg, out isInc);

            if (!qualityOk)
            {
                exp.Verdict = VerificationOutcome.RegressionDetected;
                ApplyVerifiedRollback(engine, exec.Session.SessionId, exp, "RestoredQualityDisruption",
                    "EVE restored your original settings because quality/display behavior changed: " + qualityIssue);
            }
            else if (isInc)
            {
                exp.Verdict = VerificationOutcome.IncomparableWorkload;
                if (keepInconclusive)
                {
                    exp.Status = "Kept";
                    exp.KeepInconclusiveExplicitly = true;
                    exp.OutcomeSummary = retainReason + " Kept by explicit user choice.";
                }
                else
                {
                    ApplyVerifiedRollback(engine, exec.Session.SessionId, exp, "RestoredInconclusive",
                        retainReason + " Your original settings have been restored.");
                }
            }
            else if (isReg)
            {
                exp.Verdict = VerificationOutcome.RegressionDetected;
                ApplyVerifiedRollback(engine, exec.Session.SessionId, exp, "RestoredRegression",
                    "EVE measured an efficiency/thermal regression (" + retainReason + ") and automatically restored your original settings.");
            }
            else if (retain)
            {
                exp.Status = "Kept";
                exp.Verdict = VerificationOutcome.ImprovementVerified;
                exp.Attributable = true;
                exp.OutcomeSummary = "Efficiency improved during the test (" + retainReason + "). Your original settings remain available through Undo.";
            }
            else
            {
                exp.Verdict = VerificationOutcome.NoMeaningfulDifference;
                if (keepInconclusive)
                {
                    exp.Status = "Kept";
                    exp.KeepInconclusiveExplicitly = true;
                    exp.OutcomeSummary = string.Format("EVE tested this adjustment ({0:0.0} W -> {1:0.0} W at {2:0}% load); kept by explicit user choice.",
                        baseTel.AvgPowerW, followTel.AvgPowerW, followTel.AvgUtilPct);
                }
                else
                {
                    ApplyVerifiedRollback(engine, exec.Session.SessionId, exp, "RestoredInconclusive",
                        string.Format("EVE tested this adjustment but found no meaningful efficiency difference ({0:0.0} W -> {1:0.0} W at {2:0}% load). Your original settings have been restored.",
                            baseTel.AvgPowerW, followTel.AvgPowerW, followTel.AvgUtilPct));
                }
            }

            exp.CompletedAtUtc = UtcNow();
            RecordAndSave(engine, exp);
            return exp;
        }

        // Classifies non-completed forward execution without falsely reporting restoration or hiding running workers.
        static bool HandleForwardExecutionOutcome(ElevatedExecutionResult exec, ExperimentRecord exp)
        {
            if (exec != null && exec.Completed && exec.Session != null) return true;
            if (exec != null && exec.UacCanceled)
            {
                exp.Status = "NeverApplied";
                exp.Verdict = VerificationOutcome.NotRun;
                exp.OutcomeSummary = "Administrator approval was canceled; no settings were changed.";
                return false;
            }
            if (exec != null && exec.WorkerStillRunning)
            {
                exp.Status = "InterventionStillRunning";
                exp.Verdict = VerificationOutcome.InsufficientEvidence;
                exp.RecoveryState = "RecoveryRequired";
                exp.OutcomeSummary = "The elevated tuning worker timed out and may still be running. Wait for it to finish before making further changes.";
                return false;
            }
            bool needsRecovery = exec != null && (exec.RollbackState == "RecoveryRequired" ||
                                 (exec.Session != null && !exec.Session.RolledBack && exec.Session.RollbackState == "RecoveryRequired"));
            exp.Status = needsRecovery ? "RecoveryRequired" : "NeverApplied";
            exp.RecoveryState = needsRecovery ? "RecoveryRequired" : "";
            exp.Verdict = VerificationOutcome.ConfigurationFailed;
            exp.OutcomeSummary = needsRecovery
                ? ("Adjustment failed and requires explicit recovery: " + (exec != null ? exec.ErrorMessage : "Unknown error"))
                : ("Adjustment was not applied cleanly (" + (exec != null ? exec.ErrorMessage : "Unknown error") + ").");
            return false;
        }

        // Executes rollback and NEVER claims restoration unless recovery is explicitly verified.
        static void ApplyVerifiedRollback(TrueTunerEngine engine, string sessionId, ExperimentRecord exp, string verifiedStatus, string verifiedSummary)
        {
            ElevatedExecutionResult rbExec = null;
            string exErr = "";
            try
            {
                rbExec = RollbackExecutor(engine, sessionId);
            }
            catch (Exception ex)
            {
                exErr = ex.Message;
            }

            if (rbExec != null && rbExec.UacCanceled)
            {
                exp.Status = "RestorationCanceled";
                exp.RecoveryState = "RestorationCanceled";
                exp.OutcomeSummary = "Restoration was canceled at administrator approval. The tested change remains active until you run Undo.";
                return;
            }

            var rb = rbExec != null ? (rbExec.Rollback ?? engine.LastRollbackReport) : (engine != null ? engine.LastRollbackReport : null);
            bool verified = rbExec != null && rbExec.Completed && !rbExec.UacCanceled &&
                            (rb == null || rb.FullyRestored);

            if (verified)
            {
                exp.Status = verifiedStatus;
                exp.RecoveryState = "VerifiedRestored";
                exp.OutcomeSummary = verifiedSummary;
                return;
            }

            if (rb != null && !rb.FullyRestored && rb.State == "RolledBackWithConflicts")
            {
                exp.Status = "RestorationIncomplete";
                exp.RecoveryState = "RestorationIncomplete";
                exp.OutcomeSummary = string.Format("Restoration was incomplete ({0} restored, {1} conflict(s), {2} failed). Review Recovery before making new changes.",
                    rb.Restored, rb.Conflicts, rb.Failed);
                return;
            }

            exp.Status = "RecoveryRequired";
            exp.RecoveryState = "RecoveryRequired";
            string why = !string.IsNullOrEmpty(exErr) ? exErr
                       : (rbExec != null && !string.IsNullOrEmpty(rbExec.ErrorMessage) ? rbExec.ErrorMessage
                       : (rb != null && rb.Messages.Count > 0 ? rb.Messages[0] : "Rollback could not be verified."));
            exp.OutcomeSummary = "Automatic restoration failed and recovery is required: " + why;
        }

        static ExperimentRecord NewRecord(string ruleId, string kind, string proc, SystemCapabilities cap)
        {
            return new ExperimentRecord
            {
                ExperimentId = "exp-" + UtcNow().ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6),
                RuleId = ruleId ?? "",
                Kind = kind,
                TargetProcess = proc ?? "",
                ContextSignature = BuildContextSignature(cap),
                HardwareFingerprint = cap != null ? (cap.MachineFingerprint ?? "") : "",
                DriverVersion = CurrentDriverVersion(cap),
                OsBuild = cap != null && cap.Os != null ? cap.Os.BuildNumber : 0,
                Hypothesis = "Testing whether '" + ruleId + "' produces measurable efficiency or pacing improvement under current workload without reducing quality."
            };
        }

        static void RecordAndSave(TrueTunerEngine engine, ExperimentRecord exp)
        {
            if (engine == null || engine.State == null) return;
            engine.State.Experiments.Add(exp);
            if (engine.State.Experiments.Count > 40) engine.State.Experiments.RemoveAt(0);
            try
            {
                engine.SaveState();
            }
            catch (Exception ex)
            {
                exp.Limitations.Add("Experiment history could not be persisted: " + ex.Message);
            }
        }
    }
}
