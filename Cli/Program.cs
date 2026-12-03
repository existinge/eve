using System;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Eve.Core;

namespace Eve.Cli
{
    class Program
    {
        static int Main(string[] args)
        {
            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "scan";
            bool jsonOut = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
            bool dryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
            bool includeOpt = args.Any(a => a.Equals("--include-optional", StringComparison.OrdinalIgnoreCase));

            var engine = new TrueTunerEngine(new WindowsSystemProbe(), new WindowsSystemMutator());
            var js = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };

            switch (cmd)
            {
                case "--apply-manifest":
                {
                    if (args.Length < 2) { Console.Error.WriteLine("Missing manifest path."); return 2; }
                    string mfPath = args[1];
                    string loadErr;
                    var mf = FixCompiler.LoadManifestForWorker(mfPath, out loadErr);
                    if (mf == null)
                    {
                        Console.Error.WriteLine("Manifest rejected: " + loadErr);
                        return 2;
                    }

                    var outRes = new ElevatedExecutionResult
                    {
                        ManifestId = mf.ManifestId,
                        UsedElevation = engine.IsMutatorElevated
                    };
                    try
                    {
                        if (mf.Purpose == "Rollback")
                        {
                            outRes = engine.ExecuteRollbackManifest(mf);
                        }
                        else
                        {
                            outRes.Session = engine.ExecuteManifest(mf);
                            outRes.Verification = outRes.Session != null ? outRes.Session.Verification : null;
                            outRes.PostVerification = outRes.Verification != null ? outRes.Verification.Overall : VerificationOutcome.NotRun;
                            outRes.RollbackState = outRes.Session != null ? outRes.Session.RollbackState : "";
                            outRes.Completed = outRes.Session != null && (outRes.Session.Outcome == "Completed" || outRes.Session.Outcome == "DryRun");
                            if (!outRes.Completed && outRes.Session != null)
                                outRes.ErrorMessage = outRes.Session.FailureReason;
                        }
                    }
                    catch (Exception ex)
                    {
                        outRes.Completed = false;
                        outRes.ErrorMessage = ex.Message;
                    }
                    FixCompiler.WriteWorkerResult(mf.ManifestId, outRes);
                    return outRes.Completed ? 0 : 1;
                }
                case "scan":
                case "triage":
                case "plan":
                case "status":
                {
                    var report = engine.ScanAndPlan(null, OperationMode.ComprehensiveTriage);
                    if (jsonOut) { Console.WriteLine(js.Serialize(report)); return 0; }
                    PrintReport(report, "LIVE");
                    return 0;
                }
                case "quick":
                {
                    var report = engine.QuickVerify();
                    if (jsonOut) { Console.WriteLine(js.Serialize(report)); return 0; }
                    PrintReport(report, "LIVE · QUICK VERIFY");
                    return 0;
                }
                case "investigate":
                {
                    string invId = args.Length > 1 ? args[1] : "inv.gpu_activity";
                    engine.ScanAndPlan(null, OperationMode.ComprehensiveTriage);
                    var res = engine.RunInvestigation(invId);
                    if (jsonOut) { Console.WriteLine(js.Serialize(res)); return 0; }
                    Console.WriteLine("EVE [ACTIVE INVESTIGATION] — " + res.Title + " (" + res.DurationMs + " ms, " + res.SamplesCollected + " samples)");
                    Console.WriteLine("  Outcome: " + res.OutcomeKind);
                    Console.WriteLine("  Conclusion: " + res.Conclusion);
                    if (res.AttributedCauses.Count > 0)
                    {
                        Console.WriteLine("  Attributed Causes:");
                        foreach (var c in res.AttributedCauses) Console.WriteLine("    • " + c);
                    }
                    if (res.SupportingEvidence.Count > 0)
                    {
                        Console.WriteLine("  Supporting Evidence:");
                        foreach (var s in res.SupportingEvidence) Console.WriteLine("    + " + s);
                    }
                    if (res.ContradictoryEvidence.Count > 0)
                    {
                        Console.WriteLine("  Contradictory / Qualifying Evidence:");
                        foreach (var c in res.ContradictoryEvidence) Console.WriteLine("    - " + c);
                    }
                    Console.WriteLine("  Termination: " + res.TerminationReason);
                    return 0;
                }
                case "capture":
                {
                    if (args.Length < 2)
                    {
                        Console.Error.WriteLine("Usage: eve-cli capture <process.exe> [seconds=15] [qualityLabel]");
                        return 2;
                    }
                    string proc = args[1];
                    int sec = 15;
                    if (args.Length > 2) int.TryParse(args[2], out sec);
                    string qual = args.Length > 3 ? args[3] : "Default";
                    WorkloadComparison cmp;
                    string err;
                    var sess = engine.CaptureWorkload(proc, sec, qual, out cmp, out err);
                    if (sess == null)
                    {
                        Console.Error.WriteLine("Capture failed: " + err);
                        return 1;
                    }
                    if (jsonOut) { Console.WriteLine(js.Serialize(new { Session = sess, Comparison = cmp })); return 0; }
                    Console.WriteLine("EVE [WORKLOAD CAPTURE] — " + sess.ProcessName + " (" + sess.Resolution + " @ " + sess.RefreshHz + "Hz · " + sess.QualityContext + ")");
                    Console.WriteLine(string.Format("  Samples: {0} frames over {1:0.0}s · Source: {2}", sess.SampleCount, sess.DurationSeconds, sess.DataSource));
                    Console.WriteLine(string.Format("  Avg FPS: {0:0.0} ({1:0.00} ms) · 1% Low: {2:0.0} FPS (P99 {3:0.00} ms) · 0.1% Low: {4:0.0} FPS",
                        sess.AvgFps, sess.AvgFrameTimeMs, sess.Low1PctFps, sess.P99Ms, sess.Low01PctFps));
                    Console.WriteLine(string.Format("  Method: {0}", sess.LowFpsMethod));
                    Console.WriteLine(string.Format("  Stalls (>33ms / >50ms): {0} / {1} · StdDev: {2:0.00} ms{3}",
                        sess.StallCount33Ms, sess.SevereStallCount50Ms, sess.FrameTimeStdDevMs,
                        sess.GpuBoundPct.HasValue ? (" · GPU Busy: " + sess.GpuBoundPct.Value.ToString("0.0") + "%") : ""));
                    if (sess.ConfoundingFactors.Count > 0)
                        Console.WriteLine("  Confounding factors: " + string.Join("; ", sess.ConfoundingFactors));
                    if (cmp != null)
                        Console.WriteLine("  Comparison vs baseline (" + cmp.BaselineSessionId + "): [" + cmp.Verdict + "] " + cmp.Summary);
                    return 0;
                }
                case "tune":
                {
                    var session = engine.Tune(includeOpt, dryRun);
                    if (jsonOut) { Console.WriteLine(js.Serialize(session)); return 0; }
                    Console.WriteLine((dryRun ? "[DRY-RUN] " : "") + "Session: " + session.SessionId);
                    if (session.Results.Count == 0) Console.WriteLine("  No automatic changes are necessary.");
                    foreach (var r in session.Results) Console.WriteLine(string.Format("  [{0}] {1}: {2}", r.Success ? "OK" : "ERR", r.RuleId, r.Message));
                    return 0;
                }
                case "verify":
                {
                    var rep = engine.VerifyDetailed();
                    if (jsonOut) { Console.WriteLine(js.Serialize(rep)); return 0; }
                    Console.WriteLine("Verification: " + TrueTunerEngine.HumanizeVerification(rep.Overall) + " — " + rep.Summary);
                    foreach (var op in rep.Operations)
                        Console.WriteLine("  [" + op.Verdict + "] " + op.RuleId + ": " + op.Detail);
                    return 0;
                }
                case "measure":
                {
                    string actionId = args.Length > 1 ? args[1] : "measure.cooling";
                    if (actionId == "cooling") actionId = "measure.cooling";
                    else if (actionId == "pacing" || actionId == "frame_pacing") actionId = "measure.frame_pacing";
                    string msg = engine.ExecuteMeasurementAction(actionId);
                    Console.WriteLine(msg);
                    return 0;
                }
                case "experiment":
                {
                    if (args.Length < 2) { Console.Error.WriteLine("Usage: eve-cli experiment <ruleId> [--keep-inconclusive]"); return 2; }
                    string ruleId = args[1];
                    bool keepInc = args.Any(a => a.Equals("--keep-inconclusive", StringComparison.OrdinalIgnoreCase));
                    var rec = engine.RunExperiment(ruleId, keepInc, 3, 500);
                    if (jsonOut) { Console.WriteLine(js.Serialize(rec)); return rec.Status == "Kept" || rec.Status == "RestoredInconclusive" || rec.Status == "RestoredRegression" || rec.Status == "RestoredQualityDisruption" ? 0 : 1; }
                    Console.WriteLine("Experiment [" + rec.Status + "] for " + rec.RuleId);
                    if (!string.IsNullOrEmpty(rec.Hypothesis)) Console.WriteLine("  Hypothesis: " + rec.Hypothesis);
                    if (rec.BaselineTelemetry != null && rec.FollowUpTelemetry != null)
                    {
                        Console.WriteLine(string.Format("  Before: GPU {0:0.0}W, {1:0.0}C, {2:0}% util, {3:0}MHz core, {4:0}MHz mem, Dedicated {5:0}MB, Shared {6:0}MB ({7} samples, P-state {8})",
                            rec.BaselineTelemetry.AvgPowerW, rec.BaselineTelemetry.AvgTempC, rec.BaselineTelemetry.AvgUtilPct,
                            rec.BaselineTelemetry.AvgClockMHz, rec.BaselineTelemetry.AvgMemClockMHz,
                            rec.BaselineTelemetry.DedicatedVramMB, rec.BaselineTelemetry.SharedVramMB,
                            rec.BaselineTelemetry.SampleCount, rec.BaselineTelemetry.PState));
                        Console.WriteLine(string.Format("  After : GPU {0:0.0}W, {1:0.0}C, {2:0}% util, {3:0}MHz core, {4:0}MHz mem, Dedicated {5:0}MB, Shared {6:0}MB ({7} samples, P-state {8})",
                            rec.FollowUpTelemetry.AvgPowerW, rec.FollowUpTelemetry.AvgTempC, rec.FollowUpTelemetry.AvgUtilPct,
                            rec.FollowUpTelemetry.AvgClockMHz, rec.FollowUpTelemetry.AvgMemClockMHz,
                            rec.FollowUpTelemetry.DedicatedVramMB, rec.FollowUpTelemetry.SharedVramMB,
                            rec.FollowUpTelemetry.SampleCount, rec.FollowUpTelemetry.PState));
                    }
                    Console.WriteLine("  Outcome: " + rec.OutcomeSummary);
                    if (engine.LastRollbackReport != null && rec.Status != "Kept")
                        Console.WriteLine(string.Format("  Rollback [{0}]: {1} restored, {2} failed", engine.LastRollbackReport.State, engine.LastRollbackReport.Restored, engine.LastRollbackReport.Failed));
                    return 0;
                }
                case "rollback":
                {
                    string sid = args.Length > 1 && !args[1].StartsWith("-") ? args[1] : null;
                    var execRb = FixCompiler.ExecuteRollback(engine, sid, Console.WriteLine);
                    if (jsonOut) { Console.WriteLine(js.Serialize(execRb)); return execRb.Completed ? 0 : 1; }
                    var rb = execRb.Rollback ?? engine.LastRollbackReport;
                    if (rb != null)
                    {
                        Console.WriteLine("Rollback [" + rb.State + "]: " + rb.Restored + " restored, " + rb.Conflicts + " conflict(s), " + rb.Failed + " failed.");
                        foreach (var m in rb.Messages) Console.WriteLine("  ! " + m);
                    }
                    else
                    {
                        Console.WriteLine(execRb.Completed ? "Rollback completed successfully." : (string.IsNullOrEmpty(execRb.ErrorMessage) ? "No active session to roll back." : execRb.ErrorMessage));
                    }
                    return execRb.Completed ? 0 : 1;
                }
                case "diagnose":
                {
                    string outPath = args.Length > 1 ? args[1] : Path.Combine(Environment.CurrentDirectory, "eve-diagnostic-bundle.json");
                    var bundle = engine.ExportPortableDiagnosticBundle(outPath);
                    Console.WriteLine("Exported portable read-only diagnostic bundle (0 host modifications) to " + outPath);
                    Console.WriteLine("  Observations: " + bundle.Observations.Count + " · Proposed investigations: " + bundle.ProposedInvestigations.Count + " · Intended fixes: " + bundle.IntendedInterventions.Count);
                    return 0;
                }
                case "update":
                case "check-update":
                {
                    var upd = EveUpdater.CheckForUpdates();
                    if (jsonOut) { Console.WriteLine(js.Serialize(upd)); return 0; }
                    Console.WriteLine(upd.StatusMessage);
                    if (upd.UpdateAvailable) Console.WriteLine("  Release: " + upd.ReleaseUrl);
                    return 0;
                }
                case "--version":
                case "version":
                    Console.WriteLine("EVE " + EveUpdater.GetCurrentVersionString());
                    return 0;
                case "benchmark":
                {
                    int runs = 15;
                    if (args.Length > 1) int.TryParse(args[1], out runs);
                    runs = Math.Max(5, Math.Min(50, runs));
                    RunBenchmarks(runs);
                    return 0;
                }
                case "ledger":
                {
                    Console.WriteLine("EVE CAPABILITY MATURITY LEDGER (R=Researched I=Impl U=Unit S=Sim W=WinInteg P=Physical V=PerfValidated)\n");
                    foreach (var contract in CoverageRegistry.GetAllContracts())
                    {
                        Console.WriteLine(string.Format("Stage {0}: {1}", contract.StageNumber, contract.StageName));
                        foreach (var cap in contract.ExpectedCapabilities)
                            Console.WriteLine(string.Format("  [{0}] {1,-32} — {2}", cap.Maturity.SummaryFlags(), cap.CapabilityId, cap.Name));
                    }
                    return 0;
                }
                case "snapshot":
                {
                    string outPath = args.Length > 1 ? args[1] : Path.Combine(Environment.CurrentDirectory, "eve-snapshot.json");
                    engine.ExportAnonymizedSnapshot(outPath);
                    Console.WriteLine("Exported anonymized read-only snapshot to " + outPath);
                    return 0;
                }
                case "replay":
                {
                    if (args.Length < 2) { Console.Error.WriteLine("Usage: eve-cli replay <snapshot.json>"); return 2; }
                    var snapCap = TrueTunerEngine.LoadSnapshot(args[1]);
                    var replayEngine = new TrueTunerEngine(new SnapshotReplayProbe(snapCap), new ReadOnlySimulationMutator());
                    var rep = replayEngine.ScanAndPlan(null, OperationMode.ComprehensiveTriage);
                    if (jsonOut) { Console.WriteLine(js.Serialize(rep)); return 0; }
                    PrintReport(rep, "REPLAY (Read-Only Simulation)");
                    return 0;
                }
                case "export":
                {
                    string outPath = args.Length > 1 ? args[1] : Path.Combine(Environment.CurrentDirectory, "eve-profile.json");
                    engine.ExportPortableProfile(outPath);
                    Console.WriteLine("Exported portable profile to " + outPath);
                    return 0;
                }
                case "import":
                {
                    if (args.Length < 2) { Console.Error.WriteLine("Usage: eve-cli import <file.json>"); return 2; }
                    var rep = engine.ImportPortableProfile(args[1]);
                    Console.WriteLine("Imported portable profile. Condition: " + rep.ConditionHeadline);
                    return 0;
                }
                case "expect":
                case "dismiss":
                case "restore-exception":
                {
                    if (args.Length < 2) { Console.Error.WriteLine("Usage: eve-cli " + cmd + " <ruleId>"); return 2; }
                    if (cmd == "restore-exception")
                    {
                        engine.RestoreIgnored(args[1], "");
                        Console.WriteLine("Restored exception for: " + args[1]);
                        return 0;
                    }
                    var rep = engine.ScanAndPlan(null, OperationMode.ComprehensiveTriage);
                    bool ok = cmd == "expect"
                        ? engine.MarkBehaviorAsExpected(args[1], "", args[1], rep.Capabilities)
                        : engine.DismissObservation(args[1], args[1], rep.Capabilities);
                    Console.WriteLine(ok ? ("Recorded " + cmd + " exception for: " + args[1]) : ("Refused: '" + args[1] + "' is a critical safety finding and cannot be hidden."));
                    return ok ? 0 : 1;
                }
                case "exclude":
                case "include":
                {
                    if (args.Length < 2) { Console.Error.WriteLine("Usage: eve-cli " + cmd + " <ruleId>"); return 2; }
                    if (cmd == "exclude" && !engine.State.ExcludedRuleIds.Contains(args[1], StringComparer.OrdinalIgnoreCase))
                        engine.State.ExcludedRuleIds.Add(args[1]);
                    if (cmd == "include")
                        engine.State.ExcludedRuleIds.RemoveAll(x => x.Equals(args[1], StringComparison.OrdinalIgnoreCase));
                    engine.SaveState();
                    Console.WriteLine("Updated exclusion list for rule: " + args[1]);
                    return 0;
                }
                default:
                    Console.WriteLine("EVE True Tuner CLI");
                    Console.WriteLine("Commands: scan | quick | investigate [id] | measure [cooling|frame_pacing] | experiment <ruleId> | benchmark [runs] | capture <exe> [sec] [quality] | tune [--dry-run] [--include-optional] | verify | rollback | snapshot <file> | replay <file> | export <file> | import <file> | exclude <ruleId> | include <ruleId>");
                    return 0;
            }
        }

        static double Percentile(System.Collections.Generic.List<double> sorted, double p)
        {
            if (sorted.Count == 0) return 0;
            double idx = (sorted.Count - 1) * p;
            int lo = (int)Math.Floor(idx), hi = (int)Math.Ceiling(idx);
            return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
        }

        static double StdDev(System.Collections.Generic.List<double> vals)
        {
            if (vals.Count < 2) return 0;
            double mean = vals.Average();
            return Math.Sqrt(vals.Sum(v => (v - mean) * (v - mean)) / (vals.Count - 1));
        }

        static void RunBenchmarks(int runs)
        {
            var proc = System.Diagnostics.Process.GetCurrentProcess();
            var probe = new WindowsSystemProbe();
            var mut = new ReadOnlySimulationMutator();
            var eng = new TrueTunerEngine(probe, mut);

            // 0. Process startup latency (5 spawns of eve-cli --version)
            var startupMs = new System.Collections.Generic.List<double>();
            string selfExe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var sw = new System.Diagnostics.Stopwatch();
            for (int i = 0; i < 5; i++)
            {
                sw.Restart();
                var psi = new System.Diagnostics.ProcessStartInfo(selfExe, "--version") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using (var p = System.Diagnostics.Process.Start(psi)) { p.StandardOutput.ReadToEnd(); p.WaitForExit(3000); }
                startupMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            // 1. Cold hardware discovery (invalidated static cache + fresh NVML/PDH)
            probe.InvalidateStaticCache();
            sw.Restart();
            var coldCap = probe.Discover();
            double coldMs = sw.Elapsed.TotalMilliseconds;

            // 2. Warm live discovery (cached static topology, fresh live config + PDH 220ms + NVML + WMI health/services)
            var warmDisc = new System.Collections.Generic.List<double>();
            var fullRecon = new System.Collections.Generic.List<double>();
            var ttfResult = new System.Collections.Generic.List<double>();
            var cpuBefore = proc.TotalProcessorTime;
            long gcBefore = GC.GetTotalMemory(true);
            for (int i = 0; i < runs; i++)
            {
                sw.Restart();
                var c = probe.Discover();
                warmDisc.Add(sw.Elapsed.TotalMilliseconds);

                double firstStageMs = -1;
                sw.Restart();
                eng.ScanAndPlan(st => { if (firstStageMs < 0 && st != null) firstStageMs = sw.Elapsed.TotalMilliseconds; }, OperationMode.ComprehensiveTriage);
                fullRecon.Add(sw.Elapsed.TotalMilliseconds);
                ttfResult.Add(firstStageMs > 0 ? firstStageMs : sw.Elapsed.TotalMilliseconds);
            }
            double cpuDeltaMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            long gcAfter = GC.GetTotalMemory(false);

            // 3. Pure engine computation (in-memory SnapshotReplayProbe, 100 runs)
            var simEng = new TrueTunerEngine(new SnapshotReplayProbe(coldCap), mut);
            var pureComp = new System.Collections.Generic.List<double>();
            for (int i = 0; i < 100; i++)
            {
                sw.Restart();
                simEng.ScanAndPlan(null, OperationMode.ComprehensiveTriage);
                pureComp.Add(sw.Elapsed.TotalMilliseconds);
            }

            startupMs.Sort(); warmDisc.Sort(); fullRecon.Sort(); ttfResult.Sort(); pureComp.Sort();
            proc.Refresh();
            Console.WriteLine(string.Format("EVE PROVING BENCHMARK ({0} live runs, 100 pure-engine runs, 5 startup spawns)", runs));
            Console.WriteLine(string.Format("  Host: {0} | {1} | Sensors: {2}", coldCap.Cpu.Name, coldCap.PrimaryGpu != null ? coldCap.PrimaryGpu.Name : "No GPU", coldCap.Sensors.Count));
            Console.WriteLine(string.Format("  Process startup (--version)  : median {0:0.0} ms | P95 {1:0.0} ms | max {2:0.0} ms", Percentile(startupMs, 0.50), Percentile(startupMs, 0.95), startupMs[startupMs.Count - 1]));
            Console.WriteLine(string.Format("  Cold hardware discovery      : {0:0.0} ms (static cache invalidated)", coldMs));
            Console.WriteLine(string.Format("  Warm live discovery          : median {0:0.0} ms | P95 {1:0.0} ms | P99 {2:0.0} ms | SD {3:0.0} ms | [{4:0.0}..{5:0.0}]", Percentile(warmDisc, 0.50), Percentile(warmDisc, 0.95), Percentile(warmDisc, 0.99), StdDev(warmDisc), warmDisc[0], warmDisc[warmDisc.Count - 1]));
            Console.WriteLine(string.Format("  Time to first stage result   : median {0:0.0} ms | P95 {1:0.0} ms | P99 {2:0.0} ms", Percentile(ttfResult, 0.50), Percentile(ttfResult, 0.95), Percentile(ttfResult, 0.99)));
            Console.WriteLine(string.Format("  Full scan + reconciliation   : median {0:0.0} ms | P95 {1:0.0} ms | P99 {2:0.0} ms | SD {3:0.0} ms", Percentile(fullRecon, 0.50), Percentile(fullRecon, 0.95), Percentile(fullRecon, 0.99), StdDev(fullRecon)));
            Console.WriteLine(string.Format("  Pure engine compute (in-mem) : median {0:0.00} ms | P95 {1:0.00} ms | P99 {2:0.00} ms | SD {3:0.00} ms", Percentile(pureComp, 0.50), Percentile(pureComp, 0.95), Percentile(pureComp, 0.99), StdDev(pureComp)));
            Console.WriteLine(string.Format("  Process resources            : CPU {0:0.0} ms over {1} live cycles | Private {2:0.0} MB | Managed delta {3:+0.00;-0.00;0.00} MB | Handles {4} | Live subprocess spawns: 0 (native NVML)",
                cpuDeltaMs, runs * 2, proc.PrivateMemorySize64 / 1048576.0, (gcAfter - gcBefore) / 1048576.0, proc.HandleCount));
        }

        static void PrintReport(EngineReport r, string modeLabel)
        {
            var cap = r.Model.Capabilities;
            Console.WriteLine(string.Format("EVE [{0}] — {1} ({2} ms)", modeLabel, r.ConditionHeadline, r.ScanDurationMs));
            Console.WriteLine("  " + r.ConditionSubtext);
            Console.WriteLine("  Primary Action: " + r.PrimaryActionLabel);
            Console.WriteLine(string.Format("  Hardware: {0} | {1} | {2:0.0} GB | Sensors: {3}",
                cap.Cpu.Name, cap.PrimaryGpu != null ? cap.PrimaryGpu.Name : "No GPU", cap.TotalRamGB, cap.Sensors.Count));
            Console.WriteLine("\n  Checklist Stages:");
            foreach (var st in r.Model.Stages)
            {
                string revisit = st.RevisitCount > 0 ? (" (revisited x" + st.RevisitCount + ")") : "";
                string cov = st.Coverage != null ? (" · " + st.Coverage.CoverageLabel) : "";
                Console.WriteLine(string.Format("    {0}. {1,-28} [{2}] {3} ({4} checks{5}){6}",
                    st.StageNumber, st.Name, st.Status, st.Summary, st.ExecutedCheckCount, cov, revisit));
                foreach (var chk in st.Checks.Where(c => c.Outcome == CheckOutcome.Investigate || c.Outcome == CheckOutcome.FixAvailable || c.Outcome == CheckOutcome.MeasurementNeeded))
                {
                    Console.WriteLine(string.Format("       -> [{0}] {1} ({2})", chk.Outcome, chk.Title, chk.MetricBadge));
                }
            }
            if (r.Model.Hypotheses.Count > 0)
            {
                Console.WriteLine("\n  EVE Cortex Hypotheses:");
                foreach (var h in r.Model.Hypotheses)
                {
                    Console.WriteLine(string.Format("    ({0:0.00}) {1}: {2}", h.PriorityWeight, h.Title, h.Explanation));
                    if (!string.IsNullOrEmpty(h.InvestigationId))
                        Console.WriteLine("           Action: eve-cli investigate " + h.InvestigationId);
                }
            }
        }
    }
}
