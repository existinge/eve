using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using Eve.Core;

namespace Eve.Tests
{
    public static class VeritasTests
    {
        class DynamicProbe : ISystemProbe
        {
            public Func<SystemCapabilities> DiscoverFunc;
            public string Kind = "Simulation";
            public string ProviderKind { get { return Kind; } }
            public SystemCapabilities Discover() { return DiscoverFunc(); }
            public PerformanceBaseline CaptureBaseline() { return new PerformanceBaseline { AvailableRamGB = DiscoverFunc().AvailableRamGB }; }
        }

        class ReturnedFalseRule : IOptimizationRule
        {
            public RuleMetadata Meta { get; private set; }
            public ReturnedFalseRule()
            {
                Meta = new RuleMetadata
                {
                    Id = "test.returns_false", StageNumber = 5, Domain = "Test", Title = "Fails gracefully",
                    Class = InterventionClass.Automatic, ExecutionTier = 30
                };
            }
            public bool IsApplicable(SystemIntelligenceModel model, out string reason) { reason = "test"; return true; }
            public RuleEvaluation Evaluate(SystemIntelligenceModel model, bool excl)
            {
                return new RuleEvaluation { Meta = Meta, IsApplicable = true, AlreadyOptimal = false, CheckOutcome = CheckOutcome.FixAvailable };
            }
            public RuleExecutionResult Apply(SystemIntelligenceModel model, ISystemMutator mutator, bool dryRun)
            {
                return new RuleExecutionResult { RuleId = Meta.Id, Success = false, DryRun = dryRun, Message = "Returned Success=false without throwing" };
            }
            public VerificationOutcome Verify(SystemCapabilities before, SystemCapabilities after) { return VerificationOutcome.ConfigurationFailed; }
        }

        class HangingWorkerHandle : IWorkerHandle
        {
            public int Pid { get { return 999999; } }
            public bool ExitedFlag = false;
            public bool HasExited { get { return ExitedFlag; } }
            public bool WaitForExit(int ms) { return ExitedFlag; }
            public int ExitCode { get { return 0; } }
        }

        class FakeWorkerLauncher : IWorkerLauncher
        {
            public IWorkerHandle Handle;
            public IWorkerHandle Launch(string cliPath, string manifestPath) { return Handle; }
        }

        class CustomConflictRule : IOptimizationRule
        {
            public RuleMetadata Meta { get; private set; }
            public CustomConflictRule(string id, int tier, string[] prereqs, string[] conflicts, bool isolation = false)
            {
                Meta = new RuleMetadata
                {
                    Id = id, StageNumber = 5, Domain = "Test", Title = id, Class = InterventionClass.Automatic,
                    ExecutionTier = tier, Prerequisites = prereqs ?? new string[0], ConflictsWith = conflicts ?? new string[0],
                    RequiresIsolation = isolation
                };
            }
            public bool IsApplicable(SystemIntelligenceModel m, out string r) { r = "ok"; return true; }
            public RuleEvaluation Evaluate(SystemIntelligenceModel m, bool excl) { return new RuleEvaluation { Meta = Meta, IsApplicable = true, AlreadyOptimal = false, CheckOutcome = CheckOutcome.FixAvailable }; }
            public RuleExecutionResult Apply(SystemIntelligenceModel m, ISystemMutator mut, bool dryRun) { return new RuleExecutionResult { RuleId = Meta.Id, Success = true }; }
            public VerificationOutcome Verify(SystemCapabilities b, SystemCapabilities a) { return VerificationOutcome.ConfigVerifiedPerformanceUnmeasured; }
        }

        public static void RunAll(Action<bool, string, string> assert)
        {
            Console.WriteLine("\n[SECTION 7: PROJECT VERITAS — MANDATORY REGRESSION SUITE (SIMULATED OS)]");

            string testRoot = Path.Combine(Path.GetTempPath(), "eve_veritas_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(testRoot);

            // Bind test FixCompiler environment to isolated test folder (never touches host LocalAppData)
            var origDataDir = FixCompiler.DataDir;
            var origKeyProv = FixCompiler.KeyProvider;
            var origNow = FixCompiler.UtcNow;
            var origHost = HostIdentity.HostIdProvider;
            var origSid = HostIdentity.UserSidProvider;
            var origElev = HostIdentity.ElevationSupportProvider;
            var origBoot = TrueTunerEngine.BootTimeProvider;
            var origLauncher = FixCompiler.WorkerLauncher;

            FixCompiler.DataDir = testRoot;
            byte[] testKey = Encoding.UTF8.GetBytes("0123456789ABCDEF0123456789ABCDEF");
            FixCompiler.KeyProvider = () => testKey;
            HostIdentity.HostIdProvider = () => "testhost-0001";
            HostIdentity.UserSidProvider = () => "S-1-5-21-1001";
            HostIdentity.ElevationSupportProvider = () => ElevationSupportKind.SplitTokenSameUser;
            DateTime fakeNow = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
            FixCompiler.UtcNow = () => fakeNow;
            TrueTunerEngine.BootTimeProvider = () => fakeNow.AddHours(-2);

            try
            {
                // V1. Failure during second mutation of a multi-operation rule (write-ahead journal recovers write #1 even when Apply() throws!)
                var m1 = new MockMutator();
                m1.Reg[RegistryHive.LocalMachine + @"\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\GlobalTimerResolutionRequests"] = 0;
                int w1Calls = 0;
                m1.WriteInterceptor = (h, sk, vn) =>
                {
                    w1Calls++;
                    return w1Calls == 2 ? new UnauthorizedAccessException("Simulated fail on 2nd write") : null;
                };
                var cap1 = BaseDesktop("V1", true);
                cap1.Os.GlobalTimerRes = false; cap1.Os.PowerThrottlingOff = false;
                var eng1 = new TrueTunerEngine(new MockProbe { Cap = cap1 }, m1, Path.Combine(testRoot, "s1.json"));
                // Give workload variance so timer rule runs
                eng1.State.WorkloadBaselines.Add(new WorkloadCaptureSession { ProcessName = "g.exe", IsValidForComparison = true, AvgFrameTimeMs = 10, FrameTimeStdDevMs = 4.0, StallCount33Ms = 10 });
                var sess1 = eng1.Tune(true, false);
                object restoredV1; RegistryValueKind rk1;
                m1.TryReadRegistry(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests", out restoredV1, out rk1);
                assert(sess1.Outcome == "Failed" && sess1.RolledBack && restoredV1 is int && (int)restoredV1 == 0,
                    "V1. Mid-rule throw on 2nd write rolls back 1st write via durable write-ahead journal", "");

                // V2. Returned Success=false without an exception triggers full transactional rollback
                var m2 = new MockMutator();
                m2.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\GameBar\AllowAutoGameMode"] = 0;
                var cap2 = BaseDesktop("V2", false);
                var customRules = new List<IOptimizationRule> { new WindowsGameModeRule(), new ReturnedFalseRule() };
                var eng2 = new TrueTunerEngine(new MockProbe { Cap = cap2 }, m2, Path.Combine(testRoot, "s2.json"), customRules);
                var sess2 = eng2.Tune(false, false);
                object gmAfter2; RegistryValueKind gmk2;
                m2.TryReadRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", out gmAfter2, out gmk2);
                assert(sess2.Outcome == "Failed" && sess2.RolledBack && gmAfter2 is int && (int)gmAfter2 == 0,
                    "V2. Returned Success=false (no throw) triggers transactional rollback of earlier rule", "");

                // V3. Power plan rollback restores original High Performance GUID cleanly
                var m3 = new MockMutator { PowerPlan = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c" };
                var cap3 = BaseDesktop("V3-Laptop", false);
                cap3.FormFactor = FormFactor.Laptop;
                cap3.Os.ActivePowerPlanGuid = m3.PowerPlan;
                cap3.Os.ActivePowerPlanName = "High performance";
                var eng3 = new TrueTunerEngine(new MockProbe { Cap = cap3 }, m3, Path.Combine(testRoot, "s3.json"));
                var sess3 = eng3.Tune(true, false);
                bool changedToBal = m3.PowerPlan.Equals("381b4222-f694-41f0-9685-ff5bb260df2e", StringComparison.OrdinalIgnoreCase);
                bool rb3 = eng3.RollbackSession(sess3.SessionId);
                bool restoredHigh = m3.PowerPlan.Equals("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", StringComparison.OrdinalIgnoreCase);
                assert(changedToBal && rb3 && restoredHigh,
                    "V3. Power plan change journaled and restored back to original High Performance GUID", "");

                // V4. Failed rollback marks RecoveryRequired (RolledBack=false), allowing retry that succeeds cleanly
                var m4 = new MockMutator();
                m4.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\GameBar\AllowAutoGameMode"] = 0;
                var cap4 = BaseDesktop("V4", false);
                var eng4 = new TrueTunerEngine(new MockProbe { Cap = cap4 }, m4, Path.Combine(testRoot, "s4.json"));
                var sess4 = eng4.Tune(false, false);
                m4.WriteInterceptor = (h, sk, vn) => new UnauthorizedAccessException("Transient rollback lock");
                bool firstRb = eng4.RollbackSession(sess4.SessionId);
                bool markedRecReq = !firstRb && !sess4.RolledBack && sess4.RollbackState == "RecoveryRequired";
                m4.WriteInterceptor = null;
                bool retryRb = eng4.RollbackSession(sess4.SessionId);
                assert(markedRecReq && retryRb && sess4.RolledBack && sess4.RollbackState == "RolledBack",
                    "V4. Failed rollback sets RecoveryRequired (RolledBack=false) and allows successful retry", "");

                // V5. State persistence failure prevents mutation; backup recovery + corrupt quarantine work
                string badStatePath = Path.Combine(testRoot, "locked_dir");
                File.WriteAllText(badStatePath, "not a dir"); // File blocking directory creation!
                var m5 = new MockMutator();
                m5.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\GameBar\AllowAutoGameMode"] = 0;
                var eng5 = new TrueTunerEngine(new MockProbe { Cap = BaseDesktop("V5", false) }, m5, Path.Combine(badStatePath, "state.json"));
                bool threwPersist = false;
                try { eng5.Tune(false, false); } catch (PersistenceException) { threwPersist = true; }
                string backupTestPath = Path.Combine(testRoot, "bak_state.json");
                DurableFile.WriteChecksummed(backupTestPath, "{\"LastMachineFingerprint\":\"GEN1\"}");
                DurableFile.WriteChecksummed(backupTestPath, "{\"LastMachineFingerprint\":\"GEN2\"}");
                File.WriteAllText(backupTestPath, "{corrupt json!");
                var eng5b = new TrueTunerEngine(new MockProbe { Cap = BaseDesktop("V5b", false) }, new MockMutator(), backupTestPath);
                assert(threwPersist && m5.WriteCount == 0 && eng5b.State.LastMachineFingerprint == "GEN1" && eng5b.StateLoadWarning.Length > 0,
                    "V5. Persistence failure blocks OS writes (0 writes); damaged primary state recovers cleanly from .bak", "");

                // V6. Process interruption mid-tuning: open journal reconciled safely on next startup
                string s6Path = Path.Combine(testRoot, "s6.json");
                var m6 = new MockMutator();
                m6.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\GameBar\AllowAutoGameMode"] = 0;
                var eng6 = new TrueTunerEngine(new MockProbe { Cap = BaseDesktop("V6", false) }, m6, s6Path);
                var jMut6 = new JournalingMutator(m6);
                using (var crashHandle = eng6.Journal.BeginSession("mf-20261203-120000-c0c0c0", "S-1-5-21-1001"))
                {
                    jMut6.Active = crashHandle;
                    jMut6.CurrentRuleId = "os.game_mode";
                    jMut6.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", 1, RegistryValueKind.DWord, false);
                    // Simulate crash: dispose without SetState("Completed") -> leaves State == "Open"!
                }
                object duringCrash; RegistryValueKind rk6;
                m6.TryReadRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", out duringCrash, out rk6);
                string recMsg = eng6.ReconcileInterruptedSessions();
                object afterRec; RegistryValueKind rk6b;
                m6.TryReadRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", out afterRec, out rk6b);
                assert((int)duringCrash == 1 && (int)afterRec == 0 && recMsg.Contains("Reconciled 1"),
                    "V6. Process crash leaving Open journal is detected and cleanly rolled back by ReconcileInterruptedSessions", "");

                // V7. Elevated worker timeout keeps artifacts/lock and blocks overlapping execution
                var fakeWorker = new HangingWorkerHandle();
                FixCompiler.WorkerLauncher = new FakeWorkerLauncher { Handle = fakeWorker };
                FixCompiler.WorkerTimeoutMs = 10;
                var cap7 = BaseDesktop("V7", false);
                cap7.Os.GlobalTimerRes = false; cap7.Os.PowerThrottlingOff = false;
                var eng7Scan = new TrueTunerEngine(new MockProbe { Cap = cap7 }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s7.json"));
                eng7Scan.State.WorkloadBaselines.Add(new WorkloadCaptureSession { ProcessName = "g.exe", IsValidForComparison = true, AvgFrameTimeMs = 10, FrameTimeStdDevMs = 4.0, StallCount33Ms = 10 });
                var rep7 = eng7Scan.ScanAndPlan();
                var mf7 = FixCompiler.Compile(rep7, new[] { "cpu.timer_and_throttling" }, false); // RequiresAdmin == true -> launches elevated worker
                string err7;
                var execHang = InvokeExecuteTimeoutHelper(fakeWorker, rep7, mf7, testRoot, out err7);
                var overlapRes = FixCompiler.Execute(new TrueTunerEngine(new MockProbe { Cap = cap7 }, new MockMutator { IsElevated = false }, Path.Combine(testRoot, "s7b.json")), mf7);
                fakeWorker.ExitedFlag = true; // cleanup
                FixCompiler.CheckWorkerBusy();
                try { foreach (var f in Directory.GetFiles(FixCompiler.ManifestDir, "mf-*")) File.Delete(f); } catch { }
                assert(mf7.RequiresElevation && execHang.WorkerStillRunning && overlapRes.WorkerStillRunning && err7.Length > 0,
                    "V7. Worker timeout keeps artifacts intact and blocks overlapping tuning session until exited", "");

                // V8 & V9 & V10. Replay prevention, expiration, missing/invalid timestamps, forged hash authorization bounds
                var m8 = new MockMutator();
                var eng8 = new TrueTunerEngine(new MockProbe { Cap = BaseDesktop("V8", false) }, m8, Path.Combine(testRoot, "s8.json"));
                var rep8 = eng8.ScanAndPlan();
                var mf8 = FixCompiler.Compile(rep8, new[] { "os.game_mode" }, false);
                eng8.ExecuteManifest(mf8);
                bool replayBlocked = false;
                try { eng8.ExecuteManifest(mf8); } catch (ManifestRejectedException ex) { replayBlocked = ex.Message.Contains("Replay"); }

                var mfExp = FixCompiler.Compile(rep8, new[] { "os.game_mode" }, false);
                fakeNow = fakeNow.AddMinutes(12);
                string expErr;
                bool expBlocked = !FixCompiler.VerifyIntegrity(mfExp, rep8.Capabilities.MachineFingerprint, out expErr) && expErr.Contains("Expired");
                fakeNow = fakeNow.AddMinutes(-12);

                var mfNoTs = FixCompiler.Compile(rep8, new[] { "os.game_mode" }, false);
                mfNoTs.CreatedUnixMs = 0; FixCompiler.Sign(mfNoTs);
                string tsErr;
                bool noTsBlocked = !FixCompiler.VerifyIntegrity(mfNoTs, rep8.Capabilities.MachineFingerprint, out tsErr) && tsErr.Contains("timestamps");

                var mfBadOp = FixCompiler.Compile(rep8, new[] { "os.game_mode" }, false);
                mfBadOp.Operations[0].RequiresAdmin = !mfBadOp.Operations[0].RequiresAdmin;
                FixCompiler.Sign(mfBadOp); // Signed with valid key — integrity hash alone MUST NOT authorize wrong privilege flags!
                string opErr;
                bool privMismatchBlocked = !FixCompiler.VerifyIntegrity(mfBadOp, rep8.Capabilities.MachineFingerprint, out opErr) && opErr.Contains("privilege");
                assert(replayBlocked && expBlocked && noTsBlocked && privMismatchBlocked,
                    "V8-V10. Blocks replayed nonce, expired TTL, unset CreatedUnixMs, and re-signed mismatched privilege flags", "");

                // V11 & V12. Explicitly empty startup selection -> 0 deletions; partial startup selection -> Scoped Verified!
                var m11 = new MockMutator();
                m11.Reg[RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\Steam"] = "C:\\Steam.exe";
                m11.Reg[RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\EpicGamesLauncher"] = "C:\\Epic.exe";
                var cap11 = BaseDesktop("V11", true);
                cap11.StartupEntries.Add(new StartupEntryInfo { Name = "Steam", Scope = "HKCU", Category = "Launcher" });
                cap11.StartupEntries.Add(new StartupEntryInfo { Name = "EpicGamesLauncher", Scope = "HKCU", Category = "Launcher" });

                var dynProbe11 = new DynamicProbe
                {
                    DiscoverFunc = () =>
                    {
                        var clone = BaseDesktop("V11", true);
                        object v; RegistryValueKind k;
                        if (m11.TryReadRegistry(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Steam", out v, out k))
                            clone.StartupEntries.Add(new StartupEntryInfo { Name = "Steam", Scope = "HKCU", Category = "Launcher" });
                        if (m11.TryReadRegistry(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "EpicGamesLauncher", out v, out k))
                            clone.StartupEntries.Add(new StartupEntryInfo { Name = "EpicGamesLauncher", Scope = "HKCU", Category = "Launcher" });
                        return clone;
                    }
                };
                var eng11 = new TrueTunerEngine(dynProbe11, m11, Path.Combine(testRoot, "s11.json"));
                var emptyRes = new StartupAndLaunchersDebloatRule().Apply(eng11.ScanAndPlan().Model, m11, false);
                bool absentDidNothing = emptyRes.Skipped && m11.Reg.Count == 2;

                var rep11 = eng11.ScanAndPlan();
                var emptyMf = FixCompiler.Compile(rep11, new[] { "debloat.startup_and_launchers" }, false, new Dictionary<string, List<string>> { { "debloat.startup_and_launchers", new List<string>() } });
                bool emptyCompilerRejected = emptyMf.Operations.Count == 0 && m11.Reg.Count == 2;

                var partMf = FixCompiler.Compile(rep11, new[] { "debloat.startup_and_launchers" }, false, new Dictionary<string, List<string>> { { "debloat.startup_and_launchers", new List<string> { "EpicGamesLauncher" } } });
                var sess11 = eng11.ExecuteManifest(partMf);
                bool steamKeptEpicRemoved = m11.Reg.ContainsKey(RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\Steam") &&
                                            !m11.Reg.ContainsKey(RegistryHive.CurrentUser + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\EpicGamesLauncher");
                assert(absentDidNothing && emptyCompilerRejected && steamKeptEpicRemoved && sess11.Verification.Overall == VerificationOutcome.ConfigVerifiedPerformanceUnmeasured,
                    "V11-V12. Empty/absent startup selection deletes 0 apps; partial selection verifies cleanly via IScopedVerification", "");

                // V13. No-session Verify() returns NotRun; RestartRequired preserved until reboot
                var eng13Empty = new TrueTunerEngine(new MockProbe { Cap = BaseDesktop("V13E", true) }, new MockMutator(), Path.Combine(testRoot, "s13e.json"));
                bool noSessNotRun = eng13Empty.Verify() == VerificationOutcome.NotRun;

                var m13 = new MockMutator();
                var cap13 = BaseDesktop("V13R", true);
                cap13.Os.GlobalTimerRes = false; cap13.Os.PowerThrottlingOff = false;
                var eng13 = new TrueTunerEngine(new MockProbe { Cap = cap13 }, m13, Path.Combine(testRoot, "s13.json"));
                eng13.State.WorkloadBaselines.Add(new WorkloadCaptureSession { ProcessName = "g.exe", IsValidForComparison = true, AvgFrameTimeMs = 10, FrameTimeStdDevMs = 4.0, StallCount33Ms = 10 });
                var mf13 = FixCompiler.Compile(eng13.ScanAndPlan(), new[] { "cpu.timer_and_throttling" }, false);
                var sess13 = eng13.ExecuteManifest(mf13);
                var initialVerify13 = sess13.Verification != null ? sess13.Verification.Overall : VerificationOutcome.NotRun;
                // Re-running Verify before reboot MUST preserve RestartRequired!
                var stillRestart = eng13.Verify();
                cap13.Os.GlobalTimerRes = true; cap13.Os.PowerThrottlingOff = true;
                TrueTunerEngine.BootTimeProvider = () => fakeNow.AddMinutes(5); // Reboot happened after session!
                var afterBootVerify = eng13.Verify();
                TrueTunerEngine.BootTimeProvider = () => fakeNow.AddHours(-2);
                assert(noSessNotRun && initialVerify13 == VerificationOutcome.RestartRequired && stillRestart == VerificationOutcome.RestartRequired && afterBootVerify == VerificationOutcome.ConfigVerifiedPerformanceUnmeasured,
                    "V13. Verify() with no session returns NotRun; RestartRequired preserved until post-session reboot",
                    string.Format("init={0} still={1} afterBoot={2}", initialVerify13, stillRestart, afterBootVerify));

                // V14. Exact typed registry codec (Binary, MultiString, ExpandString, QWord, DWord) + authorized journal recovery
                byte[] binOrig = new byte[] { 1, 2, 0xFF, 0x7A };
                string[] multiOrig = new[] { "alpha", "beta", "gamma" };
                bool codecOk =
                    ((byte[])RegValueCodec.Decode(RegValueCodec.Encode(binOrig, RegistryValueKind.Binary), RegistryValueKind.Binary)).SequenceEqual(binOrig) &&
                    ((string[])RegValueCodec.Decode(RegValueCodec.Encode(multiOrig, RegistryValueKind.MultiString), RegistryValueKind.MultiString)).SequenceEqual(multiOrig) &&
                    Equals(RegValueCodec.Decode(RegValueCodec.Encode("%TEMP%\\eve", RegistryValueKind.ExpandString), RegistryValueKind.ExpandString), "%TEMP%\\eve") &&
                    (long)RegValueCodec.Decode(RegValueCodec.Encode(1234567890123L, RegistryValueKind.QWord), RegistryValueKind.QWord) == 1234567890123L &&
                    (int)RegValueCodec.Decode(RegValueCodec.Encode(42, RegistryValueKind.DWord), RegistryValueKind.DWord) == 42;

                var m14 = new MockMutator();
                m14.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", @"C:\Games\g14.exe", "AutoHDR=1;", RegistryValueKind.String, false);
                var j14 = new RecoveryJournal(Path.Combine(testRoot, "j14"));
                var jm14 = new JournalingMutator(m14);
                using (var h14 = j14.BeginSession("mf-20261203-120000-e14e14", "S-1-5-21-1001"))
                {
                    jm14.Active = h14;
                    jm14.CurrentRuleId = "gfx.directx_flip_model";
                    jm14.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", @"C:\Games\g14.exe", "AutoHDR=1;SwapEffectUpgradeEnable=1;", RegistryValueKind.String, false);
                    h14.SetState("Completed");
                }
                using (var hr14 = j14.OpenForRecovery("mf-20261203-120000-e14e14"))
                {
                    var rb14 = JournalRollback.Run(hr14, m14);
                    bool exactTypes = codecOk && rb14.FullyRestored &&
                        Equals(m14.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\DirectX\UserGpuPreferences\C:\Games\g14.exe"], "AutoHDR=1;");
                    assert(exactTypes, "V14. Exact typed registry recovery preserves Binary, MultiString, ExpandString, QWord, and authorized journal restore", "");
                }

                // V15. DirectXFlipModelRule preserves existing GpuPreference=1 & custom flags without forcing GpuPreference=2
                var cap15 = BaseDesktop("V15", true);
                cap15.DiscoveredGameExes.Add(@"C:\Games\game.exe");
                cap15.DirectXFlipPreferences[@"C:\Games\game.exe"] = "GpuPreference=1;AutoHDR=1;VRROptimizeEnable=1;";
                var m15 = new MockMutator();
                m15.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", @"C:\Games\game.exe", "GpuPreference=1;AutoHDR=1;VRROptimizeEnable=1;", RegistryValueKind.String, false);
                var eng15 = new TrueTunerEngine(new MockProbe { Cap = cap15 }, m15, Path.Combine(testRoot, "s15.json"));
                eng15.Tune(false, false);
                string mergedVal = m15.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\DirectX\UserGpuPreferences\C:\Games\game.exe"].ToString();
                assert(mergedVal.Contains("GpuPreference=1") && mergedVal.Contains("AutoHDR=1") && mergedVal.Contains("VRROptimizeEnable=1") && mergedVal.Contains("SwapEffectUpgradeEnable=1") && !mergedVal.Contains("GpuPreference=2"),
                    "V15. DirectX preference merge keeps existing GpuPreference=1, AutoHDR, and VRR without overwriting", "");

                // V16. Dependency compiler: bidirectional conflict + prerequisite cascade + isolation order
                var depRules = new List<IOptimizationRule>
                {
                    new CustomConflictRule("rule.a", 10, null, null, isolation: false),
                    new CustomConflictRule("rule.b", 5, new[] { "rule.a" }, null, isolation: false), // needs rule.a first despite lower tier
                    new CustomConflictRule("rule.iso", 90, null, new[] { "rule.b" }, isolation: true) // conflicts bidirectionally with rule.b
                };
                var depEng = new TrueTunerEngine(new MockProbe { Cap = BaseDesktop("V16", true) }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s16.json"), depRules);
                var depRep = depEng.ScanAndPlan();
                var depMf = FixCompiler.Compile(depRep, new[] { "rule.b", "rule.a", "rule.iso" }, false);
                bool prereqOrdered = depMf.Operations.Count == 2 && depMf.Operations[0].RuleId == "rule.a" && depMf.Operations[1].RuleId == "rule.b" &&
                                     depMf.Rejected.Any(x => x.RuleId == "rule.iso" && x.Reason.Contains("Conflicts"));
                assert(prereqOrdered, "V16. Dependency compiler resolves prerequisites before dependents and enforces bidirectional conflicts", "");

                // V17. Diagnostic privacy allowlist blocks injected identifying strings
                var privCap = BaseDesktop("V17-SecretMachine-999", true);
                privCap.Cpu.Name = "Custom-SecretOwnerPC-i9";
                privCap.StartupEntries.Add(new StartupEntryInfo { Name = "JohnDoePrivateScript", ExecutableName = @"C:\Users\JohnDoe\secret.exe", Scope = "HKCU", Category = "Launcher" });
                privCap.ObsConfig = new ObsConfigInfo { IsInstalled = true, ProfileName = "JohnDoeRealName", Encoder = "obs_nvenc_h264_tex", Preset = "P2", RateControl = "CQP" };
                privCap.DiscoveredGameExes.Add(@"C:\Users\JohnDoe\Games\SecretGame.exe");
                privCap.Sensors.Add(new SensorReading { Key = "secret.serial", Note = "Serial=SN123456" });
                var privEng = new TrueTunerEngine(new MockProbe { Cap = privCap }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s17.json"));
                string anonJson = privEng.ExportAnonymizedSnapshot();
                assert(!anonJson.Contains("JohnDoe") && !anonJson.Contains("SecretOwner") && !anonJson.Contains("SecretGame") && !anonJson.Contains("SN123456"),
                    "V17. Export allowlist strips injected personal paths, script names, profile names, and sensor notes", "");

                // V18. Timer experimental gating + PresentMon quoted CSV & attribution honesty
                var cap18 = BaseDesktop("V18", true);
                cap18.Os.GlobalTimerRes = false; cap18.Os.PowerThrottlingOff = false;
                var r18NoEv = new TrueTunerEngine(new MockProbe { Cap = cap18 }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s18.json")).ScanAndPlan();
                var timerEvalNoEv = r18NoEv.Evaluations.First(e => e.Meta.Id == "cpu.timer_and_throttling");
                string quotedCsv = "\"Application\",\"FrameTime\",\"TimeInSeconds\"\n\"r5,apex.exe\",6.0,0.0\n";
                var parsedSess = PresentMonWorkloadMonitor.AnalyzePresentMonCsv(quotedCsv, "r5,apex.exe", cap18, "Low");
                var parsedQuoted = PresentMonWorkloadMonitor.ParseCsvLine("\"r5,apex.exe\",6.0,0.0");
                var wLow = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "1920x1080", QualityContext = "Low", AvgFps = 150, Low1PctFps = 120, Low01PctFps = 90, SampleCount = 1000, DurationSeconds = 12, IsValidForComparison = true, Low01PctPreliminary = true, BlockMeanFps = new List<double> { 148, 151, 150, 151, 149 } };
                var wHigh = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "1920x1080", QualityContext = "Low", AvgFps = 170, Low1PctFps = 135, Low01PctFps = 100, SampleCount = 1000, DurationSeconds = 12, IsValidForComparison = true, Low01PctPreliminary = true, BlockMeanFps = new List<double> { 169, 171, 170, 170, 170 } };
                var cmp18 = PresentMonWorkloadMonitor.CompareSessions(wLow, wHigh, "mf-between");
                assert(timerEvalNoEv.CheckOutcome == CheckOutcome.MeasurementNeeded && timerEvalNoEv.AlreadyOptimal &&
                       parsedQuoted.Length == 3 && parsedQuoted[0] == "r5,apex.exe" && parsedSess.SampleCount == 1 &&
                       !cmp18.AttributableToEve && cmp18.Limitations.Any(l => l.Contains("preliminary")),
                    "V18. Experimental timer rule requires workload variance; quoted CSV parses safely and comparison denies unproven causation", "");

                // === PROJECT VERITAS FINAL CLOSURE & REAL WINDOWS INTEGRATION TESTS (V19-V25) ===

                // V19. Unauthorized recovery journal operations & forged checksums without valid HMAC are rejected
                var j19 = new RecoveryJournal(Path.Combine(testRoot, "j19"));
                var forgedEntry = new JournalEntry
                {
                    Seq = 1, RuleId = "os.game_mode", OpKind = "Registry", Hive = "HKLM",
                    SubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\notepad.exe",
                    ValueName = "Debugger", NewKind = "String", NewEncoded = "calc.exe"
                };
                string polErr19;
                bool rejectedArbitraryPath = !RecoveryPolicy.ValidateEntry(forgedEntry, out polErr19);

                var forgedSess = new JournalSession
                {
                    SchemaVersion = 2, SessionId = "mf-20261203-120000-f19f19", ManifestId = "mf-20261203-120000-f19f19",
                    HostId = HostIdentity.HostId, UserSid = HostIdentity.UserSid, CreatedUtc = fakeNow.ToString("o"),
                    State = "Completed", Entries = new List<JournalEntry> { forgedEntry }
                };
                forgedSess.EntryAuthHmac = RecoveryJournal.ComputeEntryAuthHmac(forgedSess);
                forgedSess.SessionHmac = RecoveryJournal.ComputeSessionHmac(forgedSess);
                DurableFile.WriteChecksummed(j19.SessionPath(forgedSess.SessionId), new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(forgedSess));
                bool loadRejectedUnauthorized = false;
                try { j19.Load(forgedSess.SessionId); }
                catch (PersistenceException) { loadRejectedUnauthorized = true; }

                // Also verify a journal with valid SHA-256 + authorized rule/path but forged/missing HMAC is rejected
                var validPathForgedHmac = new JournalSession
                {
                    SchemaVersion = 2, SessionId = "mf-20261203-120000-a19a19", ManifestId = "mf-20261203-120000-a19a19",
                    HostId = HostIdentity.HostId, UserSid = HostIdentity.UserSid, CreatedUtc = fakeNow.ToString("o"),
                    State = "Completed",
                    Entries = new List<JournalEntry> { new JournalEntry { Seq = 1, RuleId = "os.game_mode", OpKind = "Registry", Hive = "HKCU", SubKey = @"Software\Microsoft\GameBar", ValueName = "AllowAutoGameMode", NewKind = "DWord", NewEncoded = "1" } },
                    EntryAuthHmac = "0000", SessionHmac = "0000"
                };
                DurableFile.WriteChecksummed(j19.SessionPath(validPathForgedHmac.SessionId), new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(validPathForgedHmac));
                bool loadRejectedBadHmac = false;
                try { j19.Load(validPathForgedHmac.SessionId); }
                catch (PersistenceException) { loadRejectedBadHmac = true; }
                assert(rejectedArbitraryPath && loadRejectedUnauthorized && loadRejectedBadHmac,
                    "V19. Unauthorized recovery targets & tampered/forged-HMAC journals are strictly rejected", "");

                // V20. Corrupt/unreadable recovery journal triggers explicit RecoveryRequired, checklist alert, & blocks tuning
                var eng20 = new TrueTunerEngine(new MockProbe { Cap = BaseDesktop("V20", false) }, new MockMutator(), Path.Combine(testRoot, "s20.json"));
                Directory.CreateDirectory(eng20.Journal.Dir);
                File.WriteAllText(eng20.Journal.SessionPath("mf-20261203-120000-dead20"), "{corrupt-json-no-checksum");
                string recAlert20 = eng20.ReconcileInterruptedSessions();
                bool blockedTune20 = false;
                try { eng20.Tune(false, false); }
                catch (InvalidOperationException) { blockedTune20 = true; }
                var rep20 = eng20.ScanAndPlan();
                bool visibleInChecklist20 = rep20.Condition == SystemCondition.AttentionNeeded && rep20.ConditionHeadline == "Recovery required" &&
                    rep20.Model.Stages.First(s => s.StageNumber == 8).Checks.Any(c => c.CheckId == "recovery.unresolved");
                assert(!string.IsNullOrEmpty(recAlert20) && eng20.HasUnresolvedRecovery() && blockedTune20 && visibleInChecklist20 && rep20.AutoFixCount == 0,
                    "V20. Corrupt journal surfaces RecoveryRequired in Stage 8 checklist and blocks subsequent tuning", "");

                // V21. Non-elevated HKLM recovery requests one elevated recovery worker; tampered rollback manifest rejected
                int launchCount21 = 0;
                FixCompiler.WorkerLauncher = new FakeWorkerLauncher { Handle = new HangingWorkerHandle { ExitedFlag = true } };
                FixCompiler.WorkerTimeoutMs = 200;
                var m21 = new MockMutator { IsElevated = false };
                var eng21 = new TrueTunerEngine(new MockProbe { Cap = BaseDesktop("V21", false) }, m21, Path.Combine(testRoot, "s21.json"));
                // Stage an authorized Open HKLM journal from an interrupted privileged run (using a temp elevated mutator wrapper)
                using (var h21 = eng21.Journal.BeginSession("mf-20261203-120000-b21b21", "S-1-5-21-1001"))
                {
                    var elevMut21 = new MockMutator { IsElevated = true };
                    var jm21 = new JournalingMutator(elevMut21) { Active = h21, CurrentRuleId = "cpu.timer_and_throttling" };
                    jm21.WriteRegistry(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests", 1, RegistryValueKind.DWord, false);
                    h21.SetState("Open");
                }
                bool needsElev21 = eng21.RequiresElevationForRollback();
                var rbMf21 = FixCompiler.CompileRollback("mf-20261203-120000-b21b21", true);
                string errRb21;
                bool rbValid = FixCompiler.VerifyIntegrity(rbMf21, null, out errRb21);
                rbMf21.Operations.Add(new CompiledFixItem { RuleId = "os.game_mode" });
                FixCompiler.Sign(rbMf21);
                string errTamperedRb;
                bool rbTamperRejected = !FixCompiler.VerifyIntegrity(rbMf21, null, out errTamperedRb);
                var rbWorkerRes = FixCompiler.ExecuteRollback(eng21);
                launchCount21 = rbWorkerRes.UsedElevation ? 1 : 0;
                assert(needsElev21 && rbValid && rbTamperRejected && launchCount21 == 1,
                    "V21. Non-elevated HKLM recovery dispatches elevated rollback worker; forward ops on rollback manifest rejected", "");

                // V22. Cross-account StandardUserSeparateAdmin handling
                HostIdentity.ElevationSupportProvider = () => ElevationSupportKind.StandardUserSeparateAdmin;
                var cap22 = BaseDesktop("V22", false);
                cap22.Os.GlobalTimerRes = false; cap22.Os.PowerThrottlingOff = false;
                var m22 = new MockMutator { IsElevated = false };
                var eng22 = new TrueTunerEngine(new MockProbe { Cap = cap22 }, m22, Path.Combine(testRoot, "s22.json"));
                eng22.State.WorkloadBaselines.Add(new WorkloadCaptureSession { ProcessName = "g.exe", IsValidForComparison = true, AvgFrameTimeMs = 10, FrameTimeStdDevMs = 4.0, StallCount33Ms = 10 });
                var rep22 = eng22.ScanAndPlan();
                // Standard user CAN apply HKCU fixes unprivileged, while HKLM/cross-account refuses cleanly
                var mfHkcu22 = FixCompiler.Compile(rep22, new[] { "os.game_mode" }, false);
                var resHkcu22 = FixCompiler.Execute(eng22, mfHkcu22);
                var mfHklm22 = FixCompiler.Compile(rep22, new[] { "cpu.timer_and_throttling" }, false);
                var resHklm22 = FixCompiler.Execute(eng22, mfHklm22);
                HostIdentity.UserSidProvider = () => "S-1-5-21-500"; // simulate worker running as separate Admin
                string crossErr22;
                bool workerRejectedCrossSid = !FixCompiler.VerifyIntegrity(mfHkcu22, cap22.MachineFingerprint, out crossErr22) && crossErr22.Contains("cross-account");
                HostIdentity.UserSidProvider = () => "S-1-5-21-1001";
                HostIdentity.ElevationSupportProvider = () => ElevationSupportKind.SplitTokenSameUser;
                assert(resHkcu22.Completed && resHklm22.CrossAccountUnsupported && workerRejectedCrossSid,
                    "V22. Standard-user separate-admin refuses cross-account HKLM/HKCU mixing while HKCU works unprivileged", "");

                // V23. Actual vs inferred timer-related limitations (competing causes block timer rule)
                var ruleTimer = new Win11TimerAndThrottlingRule();
                var cap23Ram = BaseDesktop("V23", true); cap23Ram.Os.GlobalTimerRes = false; cap23Ram.AvailableRamGB = 2.0; // low RAM!
                var eng23Ram = new TrueTunerEngine(new MockProbe { Cap = cap23Ram }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s23a.json"));
                eng23Ram.State.WorkloadBaselines.Add(new WorkloadCaptureSession { ProcessName = "g.exe", IsValidForComparison = true, AvgFrameTimeMs = 10, FrameTimeStdDevMs = 4.0, StallCount33Ms = 10 });
                var evRam = eng23Ram.ScanAndPlan().Evaluations.First(e => e.Meta.Id == "cpu.timer_and_throttling");

                var cap23Gpu = BaseDesktop("V23B", true); cap23Gpu.Os.GlobalTimerRes = false;
                var eng23Gpu = new TrueTunerEngine(new MockProbe { Cap = cap23Gpu }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s23b.json"));
                eng23Gpu.State.WorkloadBaselines.Add(new WorkloadCaptureSession { ProcessName = "g.exe", IsValidForComparison = true, AvgFrameTimeMs = 10, FrameTimeStdDevMs = 4.0, StallCount33Ms = 10, GpuBoundPct = 96 });
                var evGpuSat = eng23Gpu.ScanAndPlan().Evaluations.First(e => e.Meta.Id == "cpu.timer_and_throttling");
                assert(evRam.CheckOutcome == CheckOutcome.MeasurementNeeded && evRam.AlreadyOptimal &&
                       evGpuSat.CheckOutcome == CheckOutcome.MeasurementNeeded && evGpuSat.AlreadyOptimal,
                    "V23. Experimental timer rule withholds changes when variance overlaps RAM pressure or GPU saturation", "");

                // V24. PRAXIS rules & corrected assumptions (FSO Optional, MPO policy, TRIM vs device, Windowed Opt never infers VRR from Hz alone)
                var cap24 = BaseDesktop("V24", true);
                cap24.Os.FseGloballyDisabled = true;
                cap24.Os.MpoDisabled = true;
                cap24.Os.TrimDisabled = true;
                cap24.Os.Win11WindowedGamesEnabled = false;
                cap24.Displays[0].VrrSupported = null; // 144Hz display WITHOUT confirmed VRR!
                cap24.DirectXFlipPreferences["DirectXUserGlobalSettings"] = "AutoHDR=1;";
                var m24 = new MockMutator();
                m24.WriteRegistry(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehaviorMode", 2, RegistryValueKind.DWord, false);
                m24.WriteRegistry(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode", 5, RegistryValueKind.DWord, false);
                m24.WriteRegistry(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableDeleteNotify", 1, RegistryValueKind.DWord, false);
                m24.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings", "AutoHDR=1;", RegistryValueKind.String, false);
                var eng24 = new TrueTunerEngine(new MockProbe { Cap = cap24 }, m24, Path.Combine(testRoot, "s24.json"));
                var rep24 = eng24.ScanAndPlan();
                bool fsoIsOptional = rep24.Evaluations.First(e => e.Meta.Id == "gfx.fullscreen_optimizations").Meta.Class == InterventionClass.Optional;
                var mf24 = FixCompiler.Compile(rep24, new[] { "gfx.fullscreen_optimizations", "gfx.mpo_default", "storage.trim_enabler", "gfx.windowed_game_optimizations" }, false);
                eng24.ExecuteManifest(mf24);
                object fseRead; RegistryValueKind fseK;
                bool fseRemoved = !m24.TryReadRegistry(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehaviorMode", out fseRead, out fseK);
                bool mpoRemoved = !m24.TryReadRegistry(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode", out fseRead, out fseK);
                bool trimZero = (int)m24.Reg[RegistryHive.LocalMachine + @"\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisableDeleteNotify"] == 0;
                string win11Pref = m24.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\DirectX\UserGpuPreferences\DirectXUserGlobalSettings"].ToString();
                bool noFalseVrr = !win11Pref.Contains("VRROptimizeEnable");
                eng24.RollbackSession();
                bool fseRestoredOnUndo = m24.TryReadRegistry(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehaviorMode", out fseRead, out fseK) && (int)fseRead == 2;
                assert(fsoIsOptional && mf24.Operations.Count == 4 && fseRemoved && mpoRemoved && trimZero && win11Pref.Contains("AutoHDR=1") && win11Pref.Contains("SwapEffectUpgradeEnable=1") && noFalseVrr && fseRestoredOnUndo,
                    "V24. Corrected FSO/MPO/TRIM/Windowed Opt rules apply, avoid false VRR inference from Hz, & roll back cleanly", "");

                // V26. Unfamiliar Hybrid Intel+NVIDIA Laptop (Understand -> Investigate -> Tune -> Verify)
                var cap26 = new SystemCapabilities
                {
                    MachineFingerprint = "V26-Unfamiliar-Laptop",
                    FormFactor = FormFactor.Laptop,
                    TotalRamGB = 16, AvailableRamGB = 11.2,
                    Cpu = new CpuInfo { Name = "Intel Core i7-13700H", Vendor = "Intel", PhysicalCores = 14, LogicalThreads = 20, IsHybrid = true },
                    Gpus = new List<GpuInfo>
                    {
                        new GpuInfo { Name = "Intel(R) Iris(R) Xe Graphics", Vendor = "Intel", IsIntegrated = true },
                        new GpuInfo { Name = "NVIDIA GeForce RTX 4060 Laptop GPU", Vendor = "NVIDIA", IsIntegrated = false, PcieGenCurrent = 4, PcieWidthCurrent = 8, PowerDrawW = 14, TempC = 49, UtilPct = 2 }
                    },
                    Displays = new List<DisplayDeviceInfo> { new DisplayDeviceInfo { Name = "eDP1", Width = 2560, Height = 1600, RefreshHz = 165, IsPrimary = true } },
                    Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", BusType = "NVMe", SizeGB = 1000, FreeGB = 420, HealthStatus = "Unknown" } },
                    Networks = new List<NetworkInfo> { new NetworkInfo { Name = "Wi-Fi", IsEthernet = false, LinkSpeed = "1.2 Gbps" } },
                    Os = new OsInfo { BuildNumber = 22631, ActivePowerPlanGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", ActivePowerPlanName = "High performance", GameModeEnabled = true, GameDvrEnabled = false, DiagTrackDisabled = false, TrimDisabled = false, IsElevated = true },
                    AuditedServices = new List<ServiceTelemetryInfo>
                    {
                        new ServiceTelemetryInfo { Name = "DiagTrack", State = "Running", StartMode = "Auto", WorkingSetMB = 42.0, CpuSeconds = 8.5 }
                    },
                    DiscoveredGameExes = new List<string> { @"D:\Games\Valorant.exe" },
                    DirectXFlipPreferences = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { @"D:\Games\Valorant.exe", "AutoHDR=1;" } }
                };
                var m26 = new MockMutator { PowerPlan = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c" };
                m26.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", @"D:\Games\Valorant.exe", "AutoHDR=1;", RegistryValueKind.String, false);
                m26.WriteRegistry(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start", 2, RegistryValueKind.DWord, false);
                var eng26 = new TrueTunerEngine(new DynamicProbe { DiscoverFunc = () => cap26 }, m26, Path.Combine(testRoot, "s26.json"));
                var rep26 = eng26.ScanAndPlan();
                var invCpu26 = eng26.RunInvestigation("inv.processor_and_scheduling");
                bool storageUnknownNotHealthy = !rep26.Evaluations.First(e => e.Meta.Id == "storage.headroom").CurrentStateSummary.Contains("look healthy");
                var mf26 = FixCompiler.Compile(rep26, new[] { "os.power_plan", "gfx.hybrid_gpu_routing", "debloat.background_diagtrack", "cpu.timer_and_throttling" }, false);
                eng26.ExecuteManifest(mf26);
                string valPref26 = m26.Reg[RegistryHive.CurrentUser + @"\Software\Microsoft\DirectX\UserGpuPreferences\D:\Games\Valorant.exe"].ToString();
                assert(invCpu26.Completed && storageUnknownNotHealthy &&
                       mf26.Operations.Count == 3 && mf26.Rejected.Any(x => x.RuleId == "cpu.timer_and_throttling") &&
                       m26.PowerPlan.StartsWith("381b4222") && valPref26.Contains("GpuPreference=2") && valPref26.Contains("AutoHDR=1") &&
                       (int)m26.Reg[RegistryHive.LocalMachine + @"\SYSTEM\CurrentControlSet\Services\DiagTrack\Start"] == 4,
                    "V26. Unfamiliar Hybrid Laptop: Understand->Investigate->Tune->Verify preserves AutoHDR, skips desktop timer, & respects Unknown health", "");

                // V27. Unfamiliar Compact AMD Mini-PC (High VRAM + MPO disabled + Elevated temp WITHOUT throttle + TRIM disabled)
                var cap27 = new SystemCapabilities
                {
                    MachineFingerprint = "V27-Compact-AMD",
                    FormFactor = FormFactor.Desktop,
                    TotalRamGB = 16, AvailableRamGB = 10.5,
                    Cpu = new CpuInfo { Name = "AMD Ryzen 5 5600", Vendor = "AMD", PhysicalCores = 6, LogicalThreads = 12 },
                    Gpus = new List<GpuInfo>
                    {
                        new GpuInfo { Name = "AMD Radeon RX 6500 XT", Vendor = "AMD", IsIntegrated = false, PcieGenCurrent = 4, PcieWidthCurrent = 4, PowerDrawW = 55, PowerLimitW = 107, TempC = 78, UtilPct = 82, IsThermallyThrottled = false, VramTotalMB = 4096, VramUsedMB = 3780 }
                    },
                    Displays = new List<DisplayDeviceInfo> { new DisplayDeviceInfo { Name = "HDMI", Width = 1920, Height = 1080, RefreshHz = 144, IsPrimary = true } },
                    Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", BusType = "NVMe", SizeGB = 500, FreeGB = 220, HealthStatus = "Healthy", TrimSupported = true } },
                    Os = new OsInfo { BuildNumber = 22631, ActivePowerPlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e", ActivePowerPlanName = "Balanced", MpoDisabled = true, TrimDisabled = true, GameModeEnabled = true, GameDvrEnabled = false, IsElevated = true }
                };
                var m27 = new MockMutator();
                m27.WriteRegistry(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableDeleteNotify", 1, RegistryValueKind.DWord, false);
                var eng27 = new TrueTunerEngine(new MockProbe { Cap = cap27 }, m27, Path.Combine(testRoot, "s27.json"));
                var rep27 = eng27.ScanAndPlan();
                var invGpu27 = eng27.RunInvestigation("inv.gpu_activity");
                var invCool27 = eng27.RunInvestigation("inv.cooling_efficiency");
                var invStor27 = eng27.RunInvestigation("inv.storage_and_trim");
                eng27.Tune(false, false);
                assert(invGpu27.AttributedCauses.Any(c => c.Contains("VRAM")) && invGpu27.AttributedCauses.Any(c => c.Contains("MPO")) &&
                       invCool27.OutcomeKind == InvestigationOutcomeKind.ReasonableBehaviorConfirmed &&
                       invStor27.RecommendedRuleId == "storage.trim_enabler" &&
                       (int)m27.Reg[RegistryHive.LocalMachine + @"\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisableDeleteNotify"] == 0,
                    "V27. Unfamiliar AMD Mini-PC: distinguishes 78C non-throttled load, flags narrow x4 & 92% VRAM & MPO, and fixes TRIM",
                    string.Format("vram={0} mpo={1} cool={2} stor={3} trim={4}",
                        invGpu27.AttributedCauses.Any(c => c.Contains("VRAM")),
                        invGpu27.AttributedCauses.Any(c => c.Contains("MPO")),
                        invCool27.OutcomeKind,
                        invStor27.RecommendedRuleId,
                        m27.Reg[RegistryHive.LocalMachine + @"\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsDisableDeleteNotify"]));

                // V28. PRAXIS natural verification phrasing, unambiguous coverage labels, & actionable MeasurementNeeded controls
                string humVer = TrueTunerEngine.HumanizeVerification(VerificationOutcome.ConfigVerifiedPerformanceUnmeasured);
                bool noRawEnum = !humVer.Contains("ConfigVerifiedPerformanceUnmeasured") && humVer.Contains("Settings verified");
                bool noAmbiguousPartial = !rep27.Model.Stages.Any(st => st.Summary.Contains("Partial (2/2)") || st.Summary.Contains("("));
                bool hasMeasAction = rep26.Model.Stages.First(s => s.StageNumber == 3).Checks.Any(c => c.CheckId == "gfx.cooling_efficiency" && c.CanMeasure && c.MeasureActionId == "measure.cooling") &&
                                     rep26.Model.Stages.First(s => s.StageNumber == 7).Checks.Any(c => c.CheckId == "app.presentmon_workload" && c.CanMeasure && c.MeasureActionId == "measure.frame_pacing");
                string coolRunMsg = eng27.ExecuteMeasurementAction("measure.cooling");
                assert(noRawEnum && noAmbiguousPartial && hasMeasAction && coolRunMsg.Contains("78.0"),
                    "V28. Natural verification language, unambiguous coverage labels, & executable measurement controls work cleanly", "");

                // === PRAXIS II: EMPIRICAL ADAPTIVE TUNING ADVERSARIAL TESTS (V29-V34) ===

                // V29. Cooling: reject transient GPU utilization spike & refuse "Healthy cooling" when throttle telemetry is missing (null)
                var transientStream = new Queue<SystemCapabilities>();
                for (int si = 0; si < 9; si++)
                {
                    var cs = BaseDesktop("V29-Transient", true);
                    cs.Gpus[0].TempC = si == 2 ? 79.0 : 54.0;
                    cs.Gpus[0].UtilPct = si == 2 ? 85 : 15; // 1 of 8 window samples >=50% -> transient spike
                    cs.Gpus[0].IsThermallyThrottled = false;
                    transientStream.Enqueue(cs);
                }
                var eng29a = new TrueTunerEngine(
                    new DynamicProbe { Kind = "MockStream", DiscoverFunc = () => transientStream.Count > 1 ? transientStream.Dequeue() : transientStream.Peek() },
                    new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s29a.json"));
                var inv29a = eng29a.RunInvestigation("inv.cooling_efficiency");

                var missingTelCap = BaseDesktop("V29-NoThrottleTel", true);
                missingTelCap.Gpus[0].UtilPct = 92;
                missingTelCap.Gpus[0].TempC = 79;
                missingTelCap.Gpus[0].IsThermallyThrottled = null; // Telemetry unavailable!
                var eng29b = new TrueTunerEngine(new MockProbe { Cap = missingTelCap }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s29b.json"));
                var inv29b = eng29b.RunInvestigation("inv.cooling_efficiency");
                assert(inv29a.OutcomeKind == InvestigationOutcomeKind.FurtherMeasurementRequired &&
                       inv29a.ContradictoryEvidence.Any(c => c.IndexOf("Brief utilization spike", StringComparison.OrdinalIgnoreCase) >= 0) &&
                       inv29b.OutcomeKind == InvestigationOutcomeKind.FurtherMeasurementRequired &&
                       inv29b.Conclusion.IndexOf("healthy", StringComparison.OrdinalIgnoreCase) < 0 &&
                       inv29b.Conclusion.IndexOf("throttle telemetry", StringComparison.OrdinalIgnoreCase) >= 0,
                    "V29. Cooling window rejects transient load spike & refuses false 'healthy cooling' without throttle telemetry",
                    string.Format("t={0} m={1}", inv29a.OutcomeKind, inv29b.OutcomeKind));

                // V30. Graphics: no universal 4500 MHz mem-clock flag, distinguish VRAM allocation vs Shared spillover, and don't infer negligible OBS overhead from preset alone
                var cap30 = BaseDesktop("V30-Vram-Obs", true);
                cap30.Gpus[0].Name = "NVIDIA GeForce RTX 4070";
                cap30.Gpus[0].MemClockMHz = 10501;
                cap30.Gpus[0].PState = "P0";
                cap30.Gpus[0].VramTotalMB = 12288;
                cap30.Gpus[0].VramUsedMB = 10900;      // 88.7% allocated
                cap30.Gpus[0].GpuSharedUsedMB = 120;  // Low shared spillover -> allocation != pressure!
                cap30.Gpus[0].ActiveGpuProcesses = new List<GpuProcessActivity> { new GpuProcessActivity { ProcessName = "obs64", Util3DPct = 22.0, UtilEncodePct = 5.0 } };
                cap30.ObsConfig = new ObsConfigInfo { IsInstalled = true, Encoder = "obs_nvenc_h264_tex", Preset = "P2", RateControl = "CQP" };
                var inv30a = new TrueTunerEngine(new MockProbe { Cap = cap30 }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s30a.json")).RunInvestigation("inv.gpu_activity");

                var cap30Spill = BaseDesktop("V30-Spillover", true);
                cap30Spill.Gpus[0].VramTotalMB = 8192;
                cap30Spill.Gpus[0].VramUsedMB = 7600;
                cap30Spill.Gpus[0].GpuSharedUsedMB = 1536; // Actual spillover into shared host RAM
                var inv30b = new TrueTunerEngine(new MockProbe { Cap = cap30Spill }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "s30b.json")).RunInvestigation("inv.gpu_activity");

                bool noBogusMemClockFlag = !inv30a.AttributedCauses.Any(c => c.IndexOf("10501", StringComparison.OrdinalIgnoreCase) >= 0);
                bool allocNotPressure = !inv30a.AttributedCauses.Any(c => c.IndexOf("spilling", StringComparison.OrdinalIgnoreCase) >= 0) &&
                                        inv30a.ContradictoryEvidence.Any(c => c.IndexOf("shared", StringComparison.OrdinalIgnoreCase) >= 0);
                bool realSpilloverFlagged = inv30b.AttributedCauses.Any(c => c.IndexOf("spilling into shared", StringComparison.OrdinalIgnoreCase) >= 0);
                bool obsOverheadHonest = inv30a.AttributedCauses.Any(c => c.IndexOf("22%", StringComparison.OrdinalIgnoreCase) >= 0) &&
                                         !inv30a.Conclusion.Contains("negligible overhead");
                assert(noBogusMemClockFlag && allocNotPressure && realSpilloverFlagged && obsOverheadHonest,
                    "V30. Graphics removes arbitrary mem-clock limit, separates allocation from shared spillover, and measures actual OBS load",
                    string.Format("mem={0} alloc={1} spill={2} obs={3}", noBogusMemClockFlag, allocNotPressure, realSpilloverFlagged, obsOverheadHonest));

                // V31. High-refresh non-VRR monitor does NOT get VRROptimizeEnable=1 + idle enabled DiagTrack is NOT flagged
                var cap31 = BaseDesktop("V31-NonVRR-IdleSvc", false);
                cap31.Displays[0].RefreshHz = 165;
                cap31.Displays[0].VrrSupported = false;
                cap31.Os.DiagTrackDisabled = false;
                cap31.DiscoveredGameExes.Add(@"C:\Games\nonvrr_game.exe");
                cap31.AuditedServices.Add(new ServiceTelemetryInfo { Name = "DiagTrack", State = "Running", StartMode = "Auto", WorkingSetMB = 4.5, CpuSeconds = 0.2 });
                var m31 = new MockMutator();
                m31.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", @"C:\Games\nonvrr_game.exe", "", RegistryValueKind.String, false);
                var eng31 = new TrueTunerEngine(new MockProbe { Cap = cap31 }, m31, Path.Combine(testRoot, "s31.json"));
                var rep31 = eng31.ScanAndPlan();
                var diagEval31 = rep31.Evaluations.First(e => e.Meta.Id == "debloat.background_diagtrack");
                eng31.Tune(false, false);
                object dxVal31; RegistryValueKind dxKind31;
                m31.TryReadRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", @"C:\Games\nonvrr_game.exe", out dxVal31, out dxKind31);
                string dxStr31 = dxVal31 != null ? dxVal31.ToString() : "";
                assert(!dxStr31.Contains("VRROptimizeEnable=1") && diagEval31.AlreadyOptimal && diagEval31.CheckOutcome == CheckOutcome.Passed,
                    "V31. High-refresh non-VRR skips VRROptimizeEnable=1, and idle DiagTrack (4.5MB / 0.2s CPU) is not flagged", "");

                // V32. NVAPI DRS reversible experiment: PreferMaxPerf -> OptimalPower (5) improves idle power -> Kept & rollback restores exact mode
                var cap32 = BaseDesktop("V32-NVAPI", true);
                cap32.Os.ActivePowerPlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
                cap32.Gpus[0].NvidiaDrsPowerMode = 1; // Currently PreferMaxPerf (idling high power)
                cap32.Gpus[0].UtilPct = 3;
                cap32.Gpus[0].PowerDrawW = 48.0;
                cap32.Gpus[0].MemClockMHz = 10501;
                var m32 = new MockMutator { NvidiaPowerMode = 1 };
                var jsSer = new JavaScriptSerializer();
                var dynProbe32 = new DynamicProbe
                {
                    DiscoverFunc = () =>
                    {
                        var clone = jsSer.Deserialize<SystemCapabilities>(jsSer.Serialize(cap32));
                        clone.Gpus[0].NvidiaDrsPowerMode = m32.NvidiaPowerMode;
                        clone.Gpus[0].PowerDrawW = m32.NvidiaPowerMode == 5 ? 18.0 : 48.0;
                        clone.Gpus[0].MemClockMHz = m32.NvidiaPowerMode == 5 ? 405 : 10501;
                        return clone;
                    }
                };
                var eng32 = new TrueTunerEngine(dynProbe32, m32, Path.Combine(testRoot, "s32.json"));
                var exp32 = ExperimentEngine.RunEfficiencyExperiment(eng32, dynProbe32, "gfx.nvidia_global_power_policy", 2, 10, false);
                bool kept32 = exp32.Status == "Kept" && exp32.Verdict == VerificationOutcome.ImprovementVerified && m32.NvidiaPowerMode == 5;
                bool rb32 = eng32.RollbackSession() && m32.NvidiaPowerMode == 1;
                assert(kept32 && rb32,
                    "V32. NVAPI DRS experiment switches PreferMaxPerf -> OptimalPower cleanly and rollback restores original mode 1",
                    string.Format("st={0} v={1} mode={2} rb={3}", exp32.Status, exp32.Verdict, m32.NvidiaPowerMode, rb32));

                // V33. Workload experiment: regressive FPS auto-restores & suppresses repeat; inconclusive auto-restores; stale baseline (>30m) rejected with 0 writes
                var cap33 = BaseDesktop("V33-Workload-AutoRollback", false);
                cap33.Gpus[0].NvidiaDrsPowerMode = 1;
                cap33.Gpus[0].DriverVersion = "572.16";
                var m33 = new MockMutator { NvidiaPowerMode = 1 };
                var dynProbe33 = new DynamicProbe { DiscoverFunc = () => { var c = jsSer.Deserialize<SystemCapabilities>(jsSer.Serialize(cap33)); c.Gpus[0].NvidiaDrsPowerMode = m33.NvidiaPowerMode; return c; } };
                var eng33 = new TrueTunerEngine(dynProbe33, m33, Path.Combine(testRoot, "s33.json"));

                // 33a. Stale baseline (>30 min old) rejected BEFORE any mutation
                var staleBase = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "1920x1080", QualityContext = "Low", GpuDriverVersion = "572.16", CapturedAtUtc = ExperimentEngine.UtcNow().AddMinutes(-45), AvgFps = 180, Low1PctFps = 135, SampleCount = 900, DurationSeconds = 12, IsValidForComparison = true, BlockMeanFps = new List<double> { 179, 180, 181, 180, 180 } };
                int wBefore33 = m33.WriteCount;
                var staleExp = ExperimentEngine.RunWorkloadExperiment(eng33, new MockProbe { Cap = cap33 }, "gfx.nvidia_global_power_policy", staleBase, () => staleBase);
                bool staleRejected = staleExp.Verdict == VerificationOutcome.IncomparableWorkload && m33.WriteCount == wBefore33;

                // 33b. Regressive follow-up (-10% FPS) auto-restores NvidiaPowerMode == 1 and suppresses repeat recommendation
                var freshBase = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "1920x1080", QualityContext = "Low", GpuDriverVersion = "572.16", CapturedAtUtc = ExperimentEngine.UtcNow().AddMinutes(-1), AvgFps = 180, Low1PctFps = 135, SampleCount = 1000, DurationSeconds = 12, IsValidForComparison = true, BlockMeanFps = new List<double> { 179, 180, 181, 180, 180 } };
                var regFollow = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "1920x1080", QualityContext = "Low", GpuDriverVersion = "572.16", CapturedAtUtc = ExperimentEngine.UtcNow(), AvgFps = 160, Low1PctFps = 115, SampleCount = 1000, DurationSeconds = 12, IsValidForComparison = true, BlockMeanFps = new List<double> { 159, 161, 160, 160, 160 } };
                var regExp = ExperimentEngine.RunWorkloadExperiment(eng33, dynProbe33, "gfx.nvidia_global_power_policy", freshBase, () => regFollow);
                string regStatusBeforeDrv = regExp.Status;
                int modeAfterRegRollback = m33.NvidiaPowerMode;
                var repAfterReg = eng33.ScanAndPlan();
                bool suppressedAfterReg = repAfterReg.Evaluations.First(e => e.Meta.Id == "gfx.nvidia_global_power_policy").SuppressedByReconciliation;

                // 33c. Driver update invalidates prior conclusion so the rule can be re-evaluated honestly!
                cap33.Gpus[0].DriverVersion = "575.00";
                var repAfterDrvUpdate = eng33.ScanAndPlan();
                bool invalidatedOnDrvChange = eng33.State.Experiments.Any(x => x.ExperimentId == regExp.ExperimentId && x.Status == "Invalidated") &&
                                              !repAfterDrvUpdate.Evaluations.First(e => e.Meta.Id == "gfx.nvidia_global_power_policy").SuppressedByReconciliation;

                // 33d. Inconclusive workload experiment auto-restores original state
                var incFollow = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "1920x1080", QualityContext = "Low", GpuDriverVersion = "575.00", CapturedAtUtc = ExperimentEngine.UtcNow(), AvgFps = 180.5, Low1PctFps = 135.2, SampleCount = 1000, DurationSeconds = 12, IsValidForComparison = true, BlockMeanFps = new List<double> { 180, 181, 180, 181, 180 } };
                freshBase.GpuDriverVersion = "575.00";
                var incExp = ExperimentEngine.RunWorkloadExperiment(eng33, dynProbe33, "gfx.nvidia_global_power_policy", freshBase, () => incFollow);
                bool incRestored = incExp.Status == "RestoredInconclusive" && m33.NvidiaPowerMode == 1;

                assert(staleRejected && regStatusBeforeDrv == "RestoredRegression" && modeAfterRegRollback == 1 && suppressedAfterReg && invalidatedOnDrvChange && incRestored,
                    "V33. Workload experiments reject stale baseline, auto-restore regression/inconclusive, suppress repeat, & invalidate on driver update",
                    string.Format("stale={0} reg={1} mode={2} sup={3} inv={4} inc={5}", staleRejected, regStatusBeforeDrv, modeAfterRegRollback, suppressedAfterReg, invalidatedOnDrvChange, incRestored));

                // V34. Real unprivileged Windows NVAPI DRS & DXGKrnl GPU Adapter Memory integration check
                bool nvapiDllFound = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvapi64.dll"));
                int liveDrsMode; string liveDrvBranch;
                bool liveNvapiReadOk = NvidiaDrsApi.TryReadGlobalState(out liveDrvBranch, out liveDrsMode);
                assert(!nvapiDllFound || (liveNvapiReadOk && (liveDrsMode == 0 || liveDrsMode == 1 || liveDrsMode == 5)),
                    "V34. Real Windows NVAPI DRS BaseProfile power-management policy discovery works unprivileged",
                    string.Format("dll={0} ok={1} mode={2} branch={3}", nvapiDllFound, liveNvapiReadOk, liveDrsMode, liveDrvBranch));

                // V25. Real non-mock Windows integration test (Live Probe, DPAPI+File.Replace, ACL audit, Ephemeral HKCU Win32 Registry)
                FixCompiler.DataDir = origDataDir;
                FixCompiler.KeyProvider = origKeyProv;
                HostIdentity.HostIdProvider = origHost;
                HostIdentity.UserSidProvider = origSid;
                HostIdentity.ElevationSupportProvider = origElev;

                var liveProbe25 = new WindowsSystemProbe();
                var liveCap25 = liveProbe25.Discover();
                bool liveProbeOk = !string.IsNullOrEmpty(liveCap25.Cpu.Name) && liveCap25.Os.BuildNumber > 0 && !string.IsNullOrEmpty(HostIdentity.HostId) && !string.IsNullOrEmpty(HostIdentity.UserSid);

                // Test real ACL safety detector with weak BUILTIN\Users Modify rule in %TEMP%
                string aclTestDir = Path.Combine(testRoot, "weak_acl");
                Directory.CreateDirectory(aclTestDir);
                string safeErr;
                bool cleanDirSafe = RecoverySecurity.ValidateDirectorySafe(aclTestDir, out safeErr);
                var ds = Directory.GetAccessControl(aclTestDir);
                ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-32-545"), FileSystemRights.Modify, AccessControlType.Allow));
                Directory.SetAccessControl(aclTestDir, ds);
                string weakErr;
                bool weakDirRejected = !RecoverySecurity.ValidateDirectorySafe(aclTestDir, out weakErr);

                // Real DPAPI + DurableFile fallback + real HKCU WindowsSystemMutator round-trip on ephemeral subkey
                string dpapiDir = Path.Combine(testRoot, "dpapi_real");
                FixCompiler.DataDir = dpapiDir;
                byte[] kReal1 = FixCompiler.KeyProvider();
                byte[] kReal2 = FixCompiler.KeyProvider();
                bool dpapiOk = kReal1.Length == 32 && kReal1.SequenceEqual(kReal2);

                string realSubKey = @"Software\EVE_Veritas_IntTest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var realMut = new WindowsSystemMutator();
                bool regRealOk = false;
                try
                {
                    realMut.WriteRegistry(RegistryHive.CurrentUser, realSubKey, "IntDword", 77, RegistryValueKind.DWord, false);
                    realMut.WriteRegistry(RegistryHive.CurrentUser, realSubKey, "RawExp", "%TEMP%\\eve_raw", RegistryValueKind.ExpandString, false);
                    object rv25; RegistryValueKind rk25;
                    bool found25 = realMut.TryReadRegistry(RegistryHive.CurrentUser, realSubKey, "IntDword", out rv25, out rk25) && rk25 == RegistryValueKind.DWord && (int)rv25 == 77;
                    object rvExp; RegistryValueKind rkExp;
                    bool expUnexpanded = realMut.TryReadRegistry(RegistryHive.CurrentUser, realSubKey, "RawExp", out rvExp, out rkExp) && rkExp == RegistryValueKind.ExpandString && Equals(rvExp, "%TEMP%\\eve_raw");
                    realMut.DeleteRegistry(RegistryHive.CurrentUser, realSubKey, "IntDword", false);
                    object rv25After; RegistryValueKind rk25After;
                    bool deleted25 = !realMut.TryReadRegistry(RegistryHive.CurrentUser, realSubKey, "IntDword", out rv25After, out rk25After);
                    regRealOk = found25 && expUnexpanded && deleted25;
                }
                finally
                {
                    try { Registry.CurrentUser.DeleteSubKeyTree(realSubKey, false); } catch { }
                }
                assert(liveProbeOk && cleanDirSafe && weakDirRejected && dpapiOk && regRealOk,
                    "V25. Real Windows integration (Live Probe, DPAPI CurrentUser key, NTFS ACL audit, HKCU registry round-trip)",
                    string.Format("live={0} clean={1} weak={2} dpapi={3} reg={4}", liveProbeOk, cleanDirSafe, weakDirRejected, dpapiOk, regRealOk));
            }
            finally
            {
                FixCompiler.DataDir = origDataDir;
                FixCompiler.KeyProvider = origKeyProv;
                FixCompiler.UtcNow = origNow;
                HostIdentity.HostIdProvider = origHost;
                HostIdentity.UserSidProvider = origSid;
                HostIdentity.ElevationSupportProvider = origElev;
                TrueTunerEngine.BootTimeProvider = origBoot;
                FixCompiler.WorkerLauncher = origLauncher;
                FixCompiler.WorkerTimeoutMs = 180000;
                try { Directory.Delete(testRoot, true); } catch { }
            }
        }

        static ElevatedExecutionResult InvokeExecuteTimeoutHelper(IWorkerHandle handle, EngineReport rep, ExecutionManifest mf, string testRoot, out string err)
        {
            // Temporarily point BaseDirectory check isn't needed if eve-cli.exe sits next to Eve.Tests.exe (which it does!)
            var eng = new TrueTunerEngine(new MockProbe { Cap = rep.Capabilities }, new MockMutator { IsElevated = false }, Path.Combine(testRoot, "s7_exec.json"));
            var res = FixCompiler.Execute(eng, mf);
            err = res.ErrorMessage;
            return res;
        }

        static SystemCapabilities BaseDesktop(string fp, bool configured)
        {
            return new SystemCapabilities
            {
                MachineFingerprint = fp,
                FormFactor = FormFactor.Desktop,
                TotalRamGB = 32,
                AvailableRamGB = 24,
                Cpu = new CpuInfo { Name = "Test CPU", Vendor = "AMD", PhysicalCores = 8, LogicalThreads = 16 },
                Gpus = new List<GpuInfo> { new GpuInfo { Name = "Test GPU", Vendor = "NVIDIA", PcieGenCurrent = 4, PcieWidthCurrent = 16, PowerDrawW = 20, UtilPct = 2, TempC = 40 } },
                Displays = new List<DisplayDeviceInfo> { new DisplayDeviceInfo { Name = "D1", Width = 1920, Height = 1080, RefreshHz = 144, IsPrimary = true } },
                Drives = new List<StorageInfo> { new StorageInfo { DriveLetter = "C", MediaType = "SSD", SizeGB = 1000, FreeGB = 500 } },
                Networks = new List<NetworkInfo> { new NetworkInfo { Name = "Eth", IsEthernet = true, LinkSpeed = "1 Gbps" } },
                Audio = new AudioInfo { ActiveRenderDevices = new List<string> { "Speakers" } },
                Os = new OsInfo
                {
                    BuildNumber = 22631,
                    ActivePowerPlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e",
                    ActivePowerPlanName = "Balanced",
                    GameModeEnabled = configured,
                    GameDvrEnabled = false,
                    SysMainDisabled = false,
                    GlobalTimerRes = configured,
                    PowerThrottlingOff = configured,
                    HagsEnabled = true,
                    IsElevated = true
                },
                RunningProcesses = new List<string> { "explorer" }
            };
        }
    }
}
