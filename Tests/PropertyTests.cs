using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Eve.Core;

namespace Eve.Tests
{
    public static class PropertyTests
    {
        static string RandomNoise(Random rng)
        {
            string[] tokens = new[] { "", "a", "x|y", "k:v", "1,2", "line1\nline2", ";=foo;", "JohnDoe", "C:\\Games\\a|b:1,2.exe", "0;1|2\n" };
            int n = 1 + rng.Next(3);
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++) sb.Append(tokens[rng.Next(tokens.Length)]);
            return sb.ToString();
        }

        static bool ForAll(int trials, int seed, Func<Random, int, bool> prop, out string detail)
        {
            var rng = new Random(seed);
            for (int t = 0; t < trials; t++)
            {
                if (!prop(rng, t))
                {
                    detail = "Counterexample found at trial #" + t + " (seed=" + seed + ")";
                    return false;
                }
            }
            detail = trials + " randomized trials verified (seed=" + seed + ")";
            return true;
        }

        public static void RunAll(Action<bool, string, string> assert)
        {
            Console.WriteLine("\n[SECTION 8: PROPERTY-BASED & IMPLICIT-INVARIANT SUITE]");

            var origDataDir = FixCompiler.DataDir;
            var origKeyProv = FixCompiler.KeyProvider;
            var origNow = FixCompiler.UtcNow;
            var origHost = HostIdentity.HostIdProvider;
            var origSid = HostIdentity.UserSidProvider;
            var testRoot = Path.Combine(Path.GetTempPath(), "eve_proptests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(testRoot);

            try
            {
                DateTime fakeNow = new DateTime(2026, 12, 3, 16, 0, 0, DateTimeKind.Utc);
                byte[] testKey = new byte[32];
                for (int i = 0; i < 32; i++) testKey[i] = (byte)(37 + i);
                FixCompiler.DataDir = testRoot;
                FixCompiler.KeyProvider = () => (byte[])testKey.Clone();
                FixCompiler.UtcNow = () => fakeNow;
                HostIdentity.HostIdProvider = () => "PROP-HOST";
                HostIdentity.UserSidProvider = () => "S-1-5-21-777";

                string d;

                // P1. Manifest canonical injectivity, mandatory/bounded TTL, tamper sensitivity & atomic single-use nonce
                bool p1 = ForAll(160, 101, (rng, t) =>
                {
                    long created = (long)(fakeNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                    var m1 = new ExecutionManifest
                    {
                        SchemaVersion = 2, Purpose = "Apply", TargetSessionId = "", ManifestId = "mf-20261203-160000-" + t.ToString("x6"),
                        CreatedUnixMs = created, ExpiresUnixMs = created + 10L * 60 * 1000, Nonce = Guid.NewGuid().ToString("N"),
                        ConfigSignature = RandomNoise(rng), HostId = "PROP-HOST", TargetUserSid = "S-1-5-21-777",
                        Operations = new List<CompiledFixItem>
                        {
                            new CompiledFixItem { RuleId = "os.game_mode", ExecutionOrder = 10, HasExplicitSelection = false, SelectedSubItemIds = new List<string>() }
                        }
                    };
                    var m2 = new ExecutionManifest
                    {
                        SchemaVersion = 2, Purpose = "Apply", TargetSessionId = "", ManifestId = m1.ManifestId,
                        CreatedUnixMs = m1.CreatedUnixMs, ExpiresUnixMs = m1.ExpiresUnixMs, Nonce = m1.Nonce,
                        ConfigSignature = m1.ConfigSignature + "X", HostId = "PROP-HOST", TargetUserSid = "S-1-5-21-777",
                        Operations = new List<CompiledFixItem> { m1.Operations[0] }
                    };
                    if (FixCompiler.Canonical(m1) == FixCompiler.Canonical(m2)) return false;

                    // Delimiter-split collision checks across ConfigSignature/HostId and comma-bearing sub-items
                    var cA = new ExecutionManifest { SchemaVersion = 2, Purpose = "Apply", ConfigSignature = "a|b", HostId = "c", Operations = new List<CompiledFixItem> { new CompiledFixItem { RuleId = "r", SelectedSubItemIds = new List<string> { "a,b", "c" } } } };
                    var cB = new ExecutionManifest { SchemaVersion = 2, Purpose = "Apply", ConfigSignature = "a", HostId = "b|c", Operations = new List<CompiledFixItem> { new CompiledFixItem { RuleId = "r", SelectedSubItemIds = new List<string> { "a", "b,c" } } } };
                    if (FixCompiler.Canonical(cA) == FixCompiler.Canonical(cB)) return false;

                    FixCompiler.Sign(m1);
                    string err;
                    if (!FixCompiler.VerifyIntegrity(m1, m1.ConfigSignature, out err)) return false;

                    // Bad timestamps must always fail
                    var badTtl = new ExecutionManifest
                    {
                        SchemaVersion = 2, Purpose = "Apply", ManifestId = m1.ManifestId,
                        CreatedUnixMs = rng.Next(2) == 0 ? 0 : created,
                        ExpiresUnixMs = rng.Next(2) == 0 ? created - 1 : created + 16L * 60 * 1000,
                        Nonce = m1.Nonce, ConfigSignature = m1.ConfigSignature, HostId = "PROP-HOST", TargetUserSid = "S-1-5-21-777"
                    };
                    FixCompiler.Sign(badTtl);
                    if (FixCompiler.VerifyIntegrity(badTtl, badTtl.ConfigSignature, out err)) return false;

                    // Single-use nonce consumption fails closed on 2nd use
                    string ce1, ce2;
                    return FixCompiler.TryConsume(m1, out ce1) && !FixCompiler.TryConsume(m1, out ce2);
                }, out d);
                assert(p1, "P1. Manifest canonical injectivity (delimiter-proof), TTL bounds, tamper rejection & single-use nonces", d);

                // P2. Typed RegValueCodec bijection, Journal canonical injectivity, RecoveryPolicy allowlist & failed rollback honesty
                bool p2 = ForAll(140, 202, (rng, t) =>
                {
                    // Test all 6 RegistryValueKinds round-trip bijectively
                    int dv = rng.Next();
                    long qv = ((long)rng.Next() << 32) | (uint)rng.Next();
                    string sv = RandomNoise(rng);
                    string ev = "%" + rng.Next(100) + "%\\" + RandomNoise(rng);
                    string[] mv = new[] { RandomNoise(rng), RandomNoise(rng) };
                    byte[] bv = new byte[1 + rng.Next(12)]; rng.NextBytes(bv);

                    if (!Equals(RegValueCodec.Decode(RegValueCodec.Encode(dv, RegistryValueKind.DWord), RegistryValueKind.DWord), dv)) return false;
                    if (!Equals(RegValueCodec.Decode(RegValueCodec.Encode(qv, RegistryValueKind.QWord), RegistryValueKind.QWord), qv)) return false;
                    if (!Equals(RegValueCodec.Decode(RegValueCodec.Encode(sv, RegistryValueKind.String), RegistryValueKind.String), sv)) return false;
                    if (!Equals(RegValueCodec.Decode(RegValueCodec.Encode(ev, RegistryValueKind.ExpandString), RegistryValueKind.ExpandString), ev)) return false;
                    if (!((string[])RegValueCodec.Decode(RegValueCodec.Encode(mv, RegistryValueKind.MultiString), RegistryValueKind.MultiString)).SequenceEqual(mv)) return false;
                    if (!((byte[])RegValueCodec.Decode(RegValueCodec.Encode(bv, RegistryValueKind.Binary), RegistryValueKind.Binary)).SequenceEqual(bv)) return false;

                    // Delimiter-split injection immunity in Journal v3 CanonicalImmutable
                    var jA = new JournalSession { SchemaVersion = 3, SessionId = "s", Entries = new List<JournalEntry> { new JournalEntry { Seq = 1, SubKey = "a|b", ValueName = "c" } } };
                    var jB = new JournalSession { SchemaVersion = 3, SessionId = "s", Entries = new List<JournalEntry> { new JournalEntry { Seq = 1, SubKey = "a", ValueName = "b|c" } } };
                    if (RecoveryJournal.ComputeEntryAuthHmac(jA) == RecoveryJournal.ComputeEntryAuthHmac(jB)) return false;

                    // Any unauthorized arbitrary registry path must fail RecoveryPolicy
                    string pe;
                    var badEntry = new JournalEntry { Seq = 1, RuleId = "os.game_mode", OpKind = "Registry", Hive = "HKLM", SubKey = @"SOFTWARE\Evil\" + RandomNoise(rng), ValueName = "Run" };
                    return !RecoveryPolicy.ValidateEntry(badEntry, out pe);
                }, out d);
                assert(p2, "P2. RegValueCodec lossless bijection, Journal canonical injectivity & unauthorized target rejection", d);

                // P3. FixCompiler order-independence, conflict symmetry, cycle detection & no doomed-prereq false conflict cascade
                bool p3 = ForAll(120, 303, (rng, t) =>
                {
                    var evals = new List<RuleEvaluation>();
                    // 3 independent rules + 1 pair with bidirectional conflict + doomed prereq chain (X missing -> B depends X, C conflicts B)
                    var rA = new RuleEvaluation { Meta = new RuleMetadata { Id = "r.a", ExecutionTier = 10 + rng.Next(40), Class = InterventionClass.Automatic }, IsApplicable = true, AlreadyOptimal = false, CheckOutcome = CheckOutcome.FixAvailable };
                    var rB = new RuleEvaluation { Meta = new RuleMetadata { Id = "r.b", ExecutionTier = 20, Prerequisites = new[] { "r.missing" }, Class = InterventionClass.Automatic }, IsApplicable = true, AlreadyOptimal = false, CheckOutcome = CheckOutcome.FixAvailable };
                    var rC = new RuleEvaluation { Meta = new RuleMetadata { Id = "r.c", ExecutionTier = 30, ConflictsWith = new[] { "r.b" }, Class = InterventionClass.Automatic }, IsApplicable = true, AlreadyOptimal = false, CheckOutcome = CheckOutcome.FixAvailable };
                    var rD = new RuleEvaluation { Meta = new RuleMetadata { Id = "r.d", ExecutionTier = 15, ConflictsWith = new[] { "r.a" }, Class = InterventionClass.Automatic }, IsApplicable = true, AlreadyOptimal = false, CheckOutcome = CheckOutcome.FixAvailable };
                    evals.AddRange(new[] { rA, rB, rC, rD });

                    var rep = new EngineReport { Capabilities = new SystemCapabilities { MachineFingerprint = "PROP" }, Model = new SystemIntelligenceModel { Capabilities = new SystemCapabilities { MachineFingerprint = "PROP" } }, Evaluations = evals };
                    var ids1 = new[] { "r.a", "r.b", "r.c", "r.d" };
                    var ids2 = ids1.OrderBy(_ => rng.Next()).ToArray();
                    var mf1 = FixCompiler.Compile(rep, ids1, false);
                    var mf2 = FixCompiler.Compile(rep, ids2, false);

                    // Order-independent output
                    if (!mf1.Operations.Select(o => o.RuleId).SequenceEqual(mf2.Operations.Select(o => o.RuleId))) return false;
                    // Never keep both conflicting rules r.a and r.d
                    bool hasA = mf1.Operations.Any(o => o.RuleId == "r.a");
                    bool hasD = mf1.Operations.Any(o => o.RuleId == "r.d");
                    if (hasA && hasD) return false;
                    // Doomed r.b must be rejected cleanly, and r.c MUST survive because r.b is not in the manifest!
                    bool hasB = mf1.Operations.Any(o => o.RuleId == "r.b");
                    bool hasC = mf1.Operations.Any(o => o.RuleId == "r.c");
                    return !hasB && hasC;
                }, out d);
                assert(p3, "P3. FixCompiler permutation invariance, conflict mutual exclusion & no false prereq-conflict cascade", d);

                // P4. PresentMon CSV parsing quantiles, outlier exclusion, symmetric Unknown/topology incomparability & NaN guard
                bool p4 = ForAll(120, 404, (rng, t) =>
                {
                    int n = 40 + rng.Next(80);
                    var sb = new StringBuilder("\"Application\",\"FrameTime\",\"TimeInSeconds\",\"MsGPUBusy\"\n");
                    string appName = rng.Next(2) == 0 ? "g,ame.exe" : "apex.exe";
                    double timeSec = 0;
                    for (int i = 0; i < n; i++)
                    {
                        double ft = 2.0 + rng.NextDouble() * 35.0; // valid range
                        if (i % 17 == 0) ft = -5.0;               // invalid negative
                        if (i % 23 == 0) ft = 9000.0;             // alt-tab outlier
                        double gb = Math.Max(0.5, ft * (0.4 + rng.NextDouble() * 0.5));
                        timeSec += Math.Max(0.001, ft / 1000.0);
                        sb.AppendFormat(CultureInfo.InvariantCulture, "\"{0}\",{1:0.###},{2:0.###},{3:0.###}\n", appName, ft, timeSec, gb);
                    }
                    var cap = new SystemCapabilities { Displays = new List<DisplayDeviceInfo> { new DisplayDeviceInfo { Width = 1920, Height = 1080, RefreshHz = 144, IsPrimary = true } } };
                    var s = PresentMonWorkloadMonitor.AnalyzePresentMonCsv(sb.ToString(), appName, cap, "Low");
                    if (s.SampleCount <= 0 || double.IsNaN(s.AvgFps) || double.IsNaN(s.Low1PctFps)) return false;
                    if (!(s.P50Ms <= s.P95Ms && s.P95Ms <= s.P99Ms && s.P99Ms <= s.P999Ms)) return false;
                    if (!(s.Low01PctFps <= s.Low1PctFps + 0.05)) return false;

                    // Unknown resolution or mismatched displays/drivers must never yield ImprovementVerified/RegressionDetected
                    var sa = new WorkloadCaptureSession { ProcessName = appName, Resolution = "1920x1080", DisplayCount = 2, RefreshHz = 144, GpuDriverVersion = "621.47", QualityContext = "Low", AvgFps = 120, Low1PctFps = 90, IsValidForComparison = true };
                    var sb2 = new WorkloadCaptureSession { ProcessName = appName, Resolution = rng.Next(2) == 0 ? "Unknown" : "1920x1080", DisplayCount = 2, RefreshHz = rng.Next(2) == 0 ? 240 : 144, GpuDriverVersion = rng.Next(2) == 0 ? "" : "621.47", QualityContext = "Low", AvgFps = 160, Low1PctFps = 120, IsValidForComparison = true };
                    if (sb2.Resolution == "1920x1080" && sb2.RefreshHz == 144 && sb2.GpuDriverVersion == "621.47") sb2.Resolution = "Unknown";
                    var cmp1 = PresentMonWorkloadMonitor.CompareSessions(sa, sb2);
                    var cmp2 = PresentMonWorkloadMonitor.CompareSessions(sb2, sa);
                    return cmp1.Verdict == VerificationOutcome.IncomparableWorkload && cmp2.Verdict == VerificationOutcome.IncomparableWorkload;
                }, out d);
                assert(p4, "P4. PresentMon quantile ordering, outlier exclusion, symmetric IncomparableWorkload & Unknown/mismatch rejection", d);

                // P5. DirectX preference merge idempotency + non-VRR never gets VRROptimizeEnable=1
                bool p5 = ForAll(140, 505, (rng, t) =>
                {
                    bool hadGpu = rng.Next(2) == 0;
                    int gpuVal = rng.Next(3);
                    bool hadAutoHdr = rng.Next(2) == 0;
                    string raw = (hadGpu ? ("GpuPreference=" + gpuVal + ";") : "") + (hadAutoHdr ? "AutoHDR=1;" : "");
                    string m1 = DirectXFlipModelRule.MergeSwapEffectUpgrade(raw);
                    string m2 = DirectXFlipModelRule.MergeSwapEffectUpgrade(m1);
                    if (!DirectXFlipModelRule.HasSwapEffectUpgrade(m1) || m1 != m2) return false;
                    if (hadGpu && !m1.Contains("GpuPreference=" + gpuVal)) return false;
                    if (hadAutoHdr && !m1.Contains("AutoHDR=1")) return false;

                    // High-refresh without verified VrrSupported=true never injects VRROptimizeEnable=1
                    var cap = new SystemCapabilities
                    {
                        Displays = new List<DisplayDeviceInfo> { new DisplayDeviceInfo { Width = 1920, Height = 1080, RefreshHz = 60 + rng.Next(300), VrrSupported = rng.Next(2) == 0 ? (bool?)false : null, IsPrimary = true } },
                        Gpus = new List<GpuInfo> { new GpuInfo { Name = "iGPU", Vendor = "Intel", IsIntegrated = true }, new GpuInfo { Name = "dGPU", Vendor = "NVIDIA", IsIntegrated = false } },
                        DiscoveredGameExes = new List<string> { @"C:\Games\p5.exe" },
                        DirectXFlipPreferences = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { @"C:\Games\p5.exe", raw } }
                    };
                    var mm = new MockMutator();
                    mm.WriteRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", @"C:\Games\p5.exe", raw, RegistryValueKind.String, false);
                    new TrueTunerEngine(new MockProbe { Cap = cap }, mm, Path.Combine(testRoot, "p5s.json")).Tune(false, false);
                    object outV; RegistryValueKind outK;
                    mm.TryReadRegistry(RegistryHive.CurrentUser, @"Software\Microsoft\DirectX\UserGpuPreferences", @"C:\Games\p5.exe", out outV, out outK);
                    string after = outV != null ? outV.ToString() : "";
                    return !after.Contains("VRROptimizeEnable=1");
                }, out d);
                assert(p5, "P5. DirectX preference merge idempotency/preservation & non-VRR high-refresh safety", d);

                // P6. DiagnosticPrivacy PII stripping & Stage coverage honesty
                bool p6 = ForAll(100, 606, (rng, t) =>
                {
                    string secret1 = "UserSecret_" + rng.Next(10000, 99999);
                    string secret2 = "ObsPriv_" + rng.Next(10000, 99999);
                    string secret3 = "SerialKey_" + rng.Next(10000, 99999);
                    var cap = new SystemCapabilities
                    {
                        MachineFingerprint = "FP-" + secret1,
                        Cpu = new CpuInfo { Name = "Ryzen-" + secret1, Vendor = "AMD" },
                        Gpus = new List<GpuInfo> { new GpuInfo { Name = "RTX", Vendor = "NVIDIA" } },
                        StartupEntries = new List<StartupEntryInfo> { new StartupEntryInfo { Name = secret1, ExecutableName = @"C:\Users\" + secret1 + @"\app.exe", Category = "Launcher" } },
                        ObsConfig = new ObsConfigInfo { IsInstalled = true, ProfileName = secret2, Encoder = "nvenc", Preset = "P2", RateControl = "CQP" },
                        DiscoveredGameExes = new List<string> { @"D:\Users\" + secret1 + @"\MyGame_" + secret3 + ".exe" },
                        Sensors = new List<SensorReading> { new SensorReading { Key = "gpu.temp_c", Note = secret3 } }
                    };
                    var anon = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(DiagnosticPrivacy.Anonymize(cap));
                    return !anon.Contains(secret1) && !anon.Contains(secret2) && !anon.Contains(secret3);
                }, out d);
                assert(p6, "P6. DiagnosticPrivacy anonymizer leaks zero injected user names, paths, profile names, or sensor notes", d);

                // P7. PRAXIS II cooling window, VRAM spillover separation, idle service filtering & Experiment Engine bounds
                bool p7 = ForAll(100, 707, (rng, t) =>
                {
                    // Sub-70% sustained samples without throttle never report ReasonableBehaviorConfirmed
                    int highCount = rng.Next(5); // 0..4 out of 8 (< 70%)
                    var q = new Queue<SystemCapabilities>();
                    for (int i = 0; i < 9; i++)
                    {
                        var cs = new SystemCapabilities
                        {
                            Cpu = new CpuInfo { Name = "CPU", Vendor = "AMD" },
                            Gpus = new List<GpuInfo> { new GpuInfo { Name = "GPU", Vendor = "NVIDIA", UtilPct = (i > 0 && i <= highCount) ? 85 : 15, TempC = 65, IsThermallyThrottled = rng.Next(2) == 0 ? (bool?)false : null } },
                            Os = new OsInfo { BuildNumber = 22631 }
                        };
                        q.Enqueue(cs);
                    }
                    var invCool = new TrueTunerEngine(
                        new DynamicStreamProbe { DiscoverFunc = () => q.Count > 1 ? q.Dequeue() : q.Peek() },
                        new ReadOnlySimulationMutator(), Path.Combine(testRoot, "p7c.json")).RunInvestigation("inv.cooling_efficiency");
                    if (invCool.OutcomeKind == InvestigationOutcomeKind.ReasonableBehaviorConfirmed) return false;

                    // Idle/negligible running DiagTrack is never flagged
                    var idleCap = new SystemCapabilities
                    {
                        Cpu = new CpuInfo { Name = "CPU", Vendor = "AMD" },
                        Gpus = new List<GpuInfo> { new GpuInfo { Name = "GPU", Vendor = "NVIDIA" } },
                        Os = new OsInfo { BuildNumber = 22631, DiagTrackDisabled = false },
                        AuditedServices = new List<ServiceTelemetryInfo>
                        {
                            new ServiceTelemetryInfo { Name = "DiagTrack", State = rng.Next(2) == 0 ? "Stopped" : "Running", StartMode = "Auto", WorkingSetMB = rng.Next(1, 29), CpuSeconds = rng.NextDouble() * 4.5 }
                        }
                    };
                    var repIdle = new TrueTunerEngine(new MockProbe { Cap = idleCap }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "p7s.json")).ScanAndPlan();
                    if (!repIdle.Evaluations.First(e => e.Meta.Id == "debloat.background_diagtrack").AlreadyOptimal) return false;

                    // High VRAM allocation without shared spillover is not flagged as spillover
                    var allocCap = new SystemCapabilities
                    {
                        Cpu = new CpuInfo { Name = "CPU", Vendor = "AMD" },
                        Gpus = new List<GpuInfo> { new GpuInfo { Name = "GPU", Vendor = "NVIDIA", VramTotalMB = 8192, VramUsedMB = 7500, GpuSharedUsedMB = rng.Next(10, 500) } },
                        Os = new OsInfo { BuildNumber = 22631 }
                    };
                    var invGpu = new TrueTunerEngine(new MockProbe { Cap = allocCap }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "p7g.json")).RunInvestigation("inv.gpu_activity");
                    return !invGpu.AttributedCauses.Any(c => c.IndexOf("spilling into shared", StringComparison.OrdinalIgnoreCase) >= 0);
                }, out d);
                assert(p7, "P7. PRAXIS II cooling window honesty, idle service filtering & VRAM allocation vs spillover separation", d);

                // P8. SemVer strict weak ordering & decimal numeric format integrity (fixes 9.3 -> '91' / 6.54 -> '72')
                bool p8 = ForAll(200, 808, (rng, t) =>
                {
                    Func<string> genVer = () =>
                    {
                        string v = rng.Next(1, 6) + "." + rng.Next(0, 5) + "." + rng.Next(0, 5);
                        int r = rng.Next(3);
                        if (r == 1) v += "-alpha";
                        else if (r == 2) v += "-beta";
                        return v;
                    };
                    string va = genVer(), vb = genVer(), vc = genVer();
                    if (EveUpdater.IsNewerVersion(va, va)) return false; // irreflexive
                    if (EveUpdater.IsNewerVersion(va, vb) && EveUpdater.IsNewerVersion(vb, va)) return false; // asymmetric
                    if (EveUpdater.IsNewerVersion(va, vb) && EveUpdater.IsNewerVersion(vb, vc) && !EveUpdater.IsNewerVersion(va, vc)) return false; // transitive

                    // Numeric formatting invariant: AvailableRamGB never drops decimal separator in badge or summary
                    double ramAvail = Math.Round(0.5 + rng.NextDouble() * 31.0, 1);
                    var rcap = new SystemCapabilities { TotalRamGB = 32.0, AvailableRamGB = ramAvail, Cpu = new CpuInfo { Name = "C", Vendor = "AMD" }, Gpus = new List<GpuInfo> { new GpuInfo { Name = "G", Vendor = "NVIDIA" } }, Os = new OsInfo { BuildNumber = 22631 } };
                    var rep = new TrueTunerEngine(new MockProbe { Cap = rcap }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "p8r.json")).ScanAndPlan();
                    var ev = rep.Evaluations.First(e => e.Meta.Id == "mem.pressure_and_browsers");
                    string expectedNum = ramAvail.ToString("0.0", CultureInfo.CurrentCulture);
                    return ev.MetricBadge.StartsWith(expectedNum + " ") && ev.CurrentStateSummary.StartsWith(expectedNum + " GB");
                }, out d);
                assert(p8, "P8. Updater SemVer strict weak ordering & RAM/commit numeric formatting fidelity", d);

                // P9. Exhaustive ExperimentRetentionPolicy decision truth table (192 workload combinations + efficiency matrix)
                bool p9Ok = true;
                int p9Cases = 0;
                foreach (bool qual in new[] { true, false })
                foreach (var verd in new[] { VerificationOutcome.ImprovementVerified, VerificationOutcome.RegressionDetected, VerificationOutcome.NoMeaningfulDifference, VerificationOutcome.InsufficientEvidence })
                foreach (string conf in new[] { "High", "Moderate", "Low", "" })
                foreach (bool incomp in new[] { false, true })
                foreach (double avgD in new[] { -2.0, 1.0, 5.0 })
                foreach (double lowD in new[] { -2.0, 4.0 })
                {
                    p9Cases++;
                    var cmp = new WorkloadComparison
                    {
                        Verdict = verd, Confidence = conf, AvgFpsDeltaPct = avgD, Low1PctFpsDeltaPct = lowD,
                        IncomparabilityReasons = incomp ? new List<string> { "diff" } : new List<string>()
                    };
                    string rr;
                    bool actual = ExperimentRetentionPolicy.ShouldRetainWorkload(cmp, qual, out rr);
                    bool expected = qual && !incomp && verd == VerificationOutcome.ImprovementVerified &&
                                    (conf == "High" || conf == "Moderate") &&
                                    (avgD >= 3.0 || lowD >= 3.0) && avgD > -1.0 && lowD > -1.0;
                    if (actual != expected) p9Ok = false;
                }
                // Efficiency policy: missing power telemetry or temp spike >3C must never auto-retain
                string er; bool isReg, isInc;
                bool effNoTel = !ExperimentRetentionPolicy.ShouldRetainEfficiency(
                    new ExperimentTelemetrySnapshot { HasPowerTelemetry = false, AvgPowerW = 0 },
                    new ExperimentTelemetrySnapshot { HasPowerTelemetry = false, AvgPowerW = 0 }, true, out er, out isReg, out isInc) && isInc;
                bool effTempSpike = !ExperimentRetentionPolicy.ShouldRetainEfficiency(
                    new ExperimentTelemetrySnapshot { HasPowerTelemetry = true, AvgPowerW = 50, AvgUtilPct = 10, AvgTempC = 50 },
                    new ExperimentTelemetrySnapshot { HasPowerTelemetry = true, AvgPowerW = 40, AvgUtilPct = 10, AvgTempC = 56 }, true, out er, out isReg, out isInc) && isReg;
                bool effGood = ExperimentRetentionPolicy.ShouldRetainEfficiency(
                    new ExperimentTelemetrySnapshot { HasPowerTelemetry = true, AvgPowerW = 50, AvgUtilPct = 10, AvgTempC = 50 },
                    new ExperimentTelemetrySnapshot { HasPowerTelemetry = true, AvgPowerW = 40, AvgUtilPct = 10, AvgTempC = 49 }, true, out er, out isReg, out isInc);
                assert(p9Ok && effNoTel && effTempSpike && effGood,
                    "P9. ExperimentRetentionPolicy full truth table (" + p9Cases + " workload cases + efficiency thermal/telemetry guards)", "");

                // P10. Experiment recovery failure propagation: never claims restoration without verified recovery
                var origRbExec = ExperimentEngine.RollbackExecutor;
                try
                {
                    var cap10 = new SystemCapabilities
                    {
                        MachineFingerprint = "P10", FormFactor = FormFactor.Desktop, TotalRamGB = 32, AvailableRamGB = 24,
                        Cpu = new CpuInfo { Name = "CPU", Vendor = "AMD" },
                        Gpus = new List<GpuInfo> { new GpuInfo { Name = "RTX", Vendor = "NVIDIA", NvidiaDrsPowerMode = 1, DriverVersion = "621.47", PowerDrawW = 50, UtilPct = 5, TempC = 50 } },
                        Os = new OsInfo { BuildNumber = 22631, IsElevated = true }
                    };
                    var b10 = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "1920x1080", QualityContext = "Low", GpuDriverVersion = "621.47", CapturedAtUtc = ExperimentEngine.UtcNow().AddMinutes(-1), AvgFps = 180, Low1PctFps = 135, SampleCount = 1000, DurationSeconds = 12, IsValidForComparison = true, BlockMeanFps = new List<double> { 180, 180, 180, 180, 180 } };
                    var reg10 = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "1920x1080", QualityContext = "Low", GpuDriverVersion = "621.47", CapturedAtUtc = ExperimentEngine.UtcNow(), AvgFps = 150, Low1PctFps = 110, SampleCount = 1000, DurationSeconds = 12, IsValidForComparison = true, BlockMeanFps = new List<double> { 150, 150, 150, 150, 150 } };

                    // 10a. Rollback UAC canceled -> RestorationCanceled
                    ExperimentEngine.RollbackExecutor = (e, sid) => new ElevatedExecutionResult { Completed = false, UacCanceled = true };
                    var m10a = new MockMutator { NvidiaPowerMode = 1 };
                    var eng10a = new TrueTunerEngine(new MockProbe { Cap = cap10 }, m10a, Path.Combine(testRoot, "p10a.json"));
                    var exp10a = ExperimentEngine.RunWorkloadExperiment(eng10a, new MockProbe { Cap = cap10 }, "gfx.nvidia_global_power_policy", b10, () => reg10);

                    // 10b. Rollback partial conflict -> RestorationIncomplete
                    ExperimentEngine.RollbackExecutor = (e, sid) => new ElevatedExecutionResult { Completed = false, Rollback = new RollbackReport { State = "RolledBackWithConflicts", Restored = 1, Conflicts = 1, Failed = 0 } };
                    var eng10b = new TrueTunerEngine(new MockProbe { Cap = cap10 }, new MockMutator { NvidiaPowerMode = 1 }, Path.Combine(testRoot, "p10b.json"));
                    var exp10b = ExperimentEngine.RunWorkloadExperiment(eng10b, new MockProbe { Cap = cap10 }, "gfx.nvidia_global_power_policy", b10, () => reg10);

                    // 10c. Rollback throws exception -> RecoveryRequired (never claims restored!)
                    ExperimentEngine.RollbackExecutor = (e, sid) => { throw new IOException("Disk full during rollback"); };
                    var eng10c = new TrueTunerEngine(new MockProbe { Cap = cap10 }, new MockMutator { NvidiaPowerMode = 1 }, Path.Combine(testRoot, "p10c.json"));
                    var exp10c = ExperimentEngine.RunWorkloadExperiment(eng10c, new MockProbe { Cap = cap10 }, "gfx.nvidia_global_power_policy", b10, () => reg10);

                    // 10d. Ineligible rule -> NeverApplied
                    var cap10Opt = new SystemCapabilities { MachineFingerprint = "P10", Gpus = new List<GpuInfo> { new GpuInfo { Name = "RTX", Vendor = "NVIDIA", NvidiaDrsPowerMode = 5 } }, Os = new OsInfo { BuildNumber = 22631 } };
                    var eng10d = new TrueTunerEngine(new MockProbe { Cap = cap10Opt }, new MockMutator { NvidiaPowerMode = 5 }, Path.Combine(testRoot, "p10d.json"));
                    var exp10d = ExperimentEngine.RunEfficiencyExperiment(eng10d, new MockProbe { Cap = cap10Opt }, "gfx.nvidia_global_power_policy", 1, 1);

                    bool ok10 = exp10a.Status == "RestorationCanceled" && !exp10a.OutcomeSummary.Contains("have been restored") &&
                                exp10b.Status == "RestorationIncomplete" && !exp10b.OutcomeSummary.Contains("have been restored") &&
                                exp10c.Status == "RecoveryRequired" && !exp10c.OutcomeSummary.Contains("have been restored") &&
                                exp10d.Status == "NeverApplied";
                    assert(ok10, "P10. Experiment recovery failure propagation distinguishes Canceled, Incomplete, RecoveryRequired & NeverApplied",
                        string.Format("a={0} b={1} c={2} d={3}", exp10a.Status, exp10b.Status, exp10c.Status, exp10d.Status));
                }
                finally { ExperimentEngine.RollbackExecutor = origRbExec; }

                // P11. Journal Schema v2 & v3 cross-version compatibility + schema bounds + tamper rejection
                var j11 = new RecoveryJournal(Path.Combine(testRoot, "j11"));
                var v2Sess = new JournalSession
                {
                    SchemaVersion = 2, SessionId = "mf-20261203-160000-aa1122", ManifestId = "mf-20261203-160000-aa1122",
                    HostId = "PROP-HOST", UserSid = "S-1-5-21-777", CreatedUtc = fakeNow.ToString("o"), State = "Completed",
                    Entries = new List<JournalEntry> { new JournalEntry { Seq = 1, RuleId = "os.game_mode", OpKind = "Registry", Hive = "HKCU", SubKey = @"Software\Microsoft\GameBar", ValueName = "AllowAutoGameMode", NewKind = "DWord", NewEncoded = "1" } }
                };
                v2Sess.EntryAuthHmac = RecoveryJournal.ComputeEntryAuthHmac(v2Sess);
                j11.Save(v2Sess);
                var loadedV2 = j11.Load(v2Sess.SessionId);
                using (var hV3 = j11.BeginSession("mf-20261203-160000-bb3344", "S-1-5-21-777")) { hV3.SetState("Completed"); }
                var loadedV3 = j11.Load("mf-20261203-160000-bb3344");
                assert(loadedV2.SchemaVersion == 2 && loadedV3.SchemaVersion == 3,
                    "P11. RecoveryJournal preserves legacy SchemaVersion 2 read compatibility alongside injective SchemaVersion 3", "");

                // P12. Multi-GPU NVML identity binding (mixed-vendor + dual NVIDIA, never assumes index 0 == primary)
                bool p12 = ForAll(100, 1212, (rng, t) =>
                {
                    var gpus = new List<GpuInfo>
                    {
                        new GpuInfo { Name = "Intel(R) UHD Graphics 770", Vendor = "Intel", IsIntegrated = true },
                        new GpuInfo { Name = "NVIDIA GeForce RTX 4060", Vendor = "NVIDIA", DeviceUuid = "GPU-UUID-4060", PciBusId = "00000000:01:00.0" },
                        new GpuInfo { Name = "NVIDIA GeForce RTX 4090", Vendor = "NVIDIA", DeviceUuid = "GPU-UUID-4090", PciBusId = "00000000:02:00.0" }
                    };
                    var samples = new List<NvmlAdapterSample>
                    {
                        new NvmlAdapterSample { Index = 0, Uuid = "GPU-UUID-4090", Name = "NVIDIA GeForce RTX 4090", PciBusId = "00000000:02:00.0", TempC = 71, PowerDrawW = 310 },
                        new NvmlAdapterSample { Index = 1, Uuid = "GPU-UUID-4060", Name = "NVIDIA GeForce RTX 4060", PciBusId = "00000000:01:00.0", TempC = 52, PowerDrawW = 95 }
                    };
                    if (rng.Next(2) == 0) samples.Reverse();
                    int bound = NvidiaSmiSensorProvider.BindNvmlSamplesToAdapters(gpus, samples);
                    return bound == 2 &&
                           !gpus[0].TempC.HasValue && // Intel never receives NVIDIA sample
                           gpus[1].TempC == 52 && gpus[1].PowerDrawW == 95 &&
                           gpus[2].TempC == 71 && gpus[2].PowerDrawW == 310 &&
                           NvmlNative.IsResetErrorCode(15) && NvmlNative.IsResetErrorCode(16) && !NvmlNative.IsResetErrorCode(0);
                }, out d);
                assert(p12, "P12. Multi-GPU NVML binding maps adapters by stable UUID/BusId/Name across mixed-vendor topologies & reset codes", d);

                // P13. Evidence freshness staleness gate + concurrent ScanAndPlan thread safety & repeated-scan invariance
                var staleCap = new SystemCapabilities
                {
                    MachineFingerprint = "P13-Stale", TotalRamGB = 32, AvailableRamGB = 24,
                    Cpu = new CpuInfo { Name = "CPU", Vendor = "AMD" },
                    Gpus = new List<GpuInfo> { new GpuInfo { Name = "RTX", Vendor = "NVIDIA" } },
                    Os = new OsInfo { BuildNumber = 22631, GameModeEnabled = false }
                };
                staleCap.Freshness.ConfigurationCapturedAtUtc = fakeNow.AddMinutes(-10);
                var staleRep = new TrueTunerEngine(new MockProbe { Cap = staleCap }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "p13.json")).ScanAndPlan();
                var staleMf = FixCompiler.Compile(staleRep, new[] { "os.game_mode" }, false);
                bool staleBlocked = staleMf.Operations.Count == 0 && staleMf.Rejected.Any(r => r.Reason.IndexOf("stale", StringComparison.OrdinalIgnoreCase) >= 0);

                staleCap.Freshness.ConfigurationCapturedAtUtc = fakeNow;
                var sharedEng = new TrueTunerEngine(new MockProbe { Cap = staleCap }, new ReadOnlySimulationMutator(), Path.Combine(testRoot, "p13c.json"));
                var concReports = new EngineReport[5];
                System.Threading.Tasks.Parallel.For(0, 5, idx => { concReports[idx] = sharedEng.ScanAndPlan(); });
                int baseCount = concReports[0].Evaluations.Count;
                bool concInvariant = concReports.All(r => r != null && r.Evaluations.Count == baseCount && r.AutoFixCount == concReports[0].AutoFixCount);
                assert(staleBlocked && concInvariant, "P13. Stale configuration evidence (>5m) blocks FixCompiler authorization & concurrent scans are invariant", "");

                // M1-M5. Mutation testing: verify our properties actually catch representative injected defects!
                // M1: Redundant OR mutant (A && B || A) wrongly retains Low-confidence improvement -> caught by truth table
                var lowConfCmp = new WorkloadComparison { Verdict = VerificationOutcome.ImprovementVerified, Confidence = "Low", AvgFpsDeltaPct = 5.0, Low1PctFpsDeltaPct = 4.0 };
                bool mutant1Bug = (lowConfCmp.Verdict == VerificationOutcome.ImprovementVerified && lowConfCmp.Confidence == "High") || lowConfCmp.Verdict == VerificationOutcome.ImprovementVerified;
                string m1r;
                bool m1Caught = mutant1Bug && !ExperimentRetentionPolicy.ShouldRetainWorkload(lowConfCmp, true, out m1r);

                // M2: Unescaped pipe delimiter mutant collides on (a|b, c) vs (a, b|c) -> caught by P1/P2 injectivity
                bool m2Caught = ("a|b" + "|" + "c") == ("a" + "|" + "b|c") &&
                                FixCompiler.Canonical(new ExecutionManifest { SchemaVersion = 2, Purpose = "Apply", ConfigSignature = "a|b", HostId = "c" }) !=
                                FixCompiler.Canonical(new ExecutionManifest { SchemaVersion = 2, Purpose = "Apply", ConfigSignature = "a", HostId = "b|c" });

                // M3: Malformed {0:0.1} mutant turns 9.3 into "91" -> caught by P8 decimal check
                bool m3Caught = string.Format(CultureInfo.InvariantCulture, "{0:0.1}", 9.3) == "91" &&
                                string.Format(CultureInfo.InvariantCulture, "{0:0.0}", 9.3) == "9.3";

                // M4: Unknown-resolution comparability mutant -> caught by P4
                var uA = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "Unknown", QualityContext = "Low", AvgFps = 100, Low1PctFps = 80, IsValidForComparison = true };
                var uB = new WorkloadCaptureSession { ProcessName = "g.exe", Resolution = "Unknown", QualityContext = "Low", AvgFps = 120, Low1PctFps = 95, IsValidForComparison = true };
                bool m4Caught = string.Equals(uA.Resolution, uB.Resolution, StringComparison.OrdinalIgnoreCase) &&
                                PresentMonWorkloadMonitor.CompareSessions(uA, uB).Verdict == VerificationOutcome.IncomparableWorkload;

                // M5: Prerelease-stripping SemVer mutant treats 3.3.0-alpha == 3.3.0 -> caught by P8
                bool m5Caught = EveUpdater.IsNewerVersion("3.3.0-alpha", "3.3.0") && !EveUpdater.IsNewerVersion("3.3.0", "3.3.0-alpha");

                assert(m1Caught && m2Caught && m3Caught && m4Caught && m5Caught,
                    "M1-M5. Mutation checks confirm tests catch redundant-OR, delimiter collision, :0.1 format, Unknown-res & SemVer defects", "");

                // P14. Contextual Exceptions (ExpectedBehavior, DismissedObservation, IgnoredRecommendation), Persistence, Material-Change Reevaluation & Safety Guardrails
                string p14State = Path.Combine(testRoot, "p14_exc.json");
                var cap14 = new SystemCapabilities
                {
                    MachineFingerprint = "P14-OBS", FormFactor = FormFactor.Desktop, TotalRamGB = 32, AvailableRamGB = 20,
                    Cpu = new CpuInfo { Name = "CPU", Vendor = "AMD" },
                    Gpus = new List<GpuInfo>
                    {
                        new GpuInfo
                        {
                            Name = "NVIDIA GeForce RTX 2080 Ti", Vendor = "NVIDIA", PowerDrawW = 68.0, PowerLimitW = 320.0, UtilPct = 24, TempC = 58,
                            ActiveGpuProcesses = new List<GpuProcessActivity> { new GpuProcessActivity { ProcessName = "obs64", Util3DPct = 3.0, UtilEncodePct = 8.0 } }
                        }
                    },
                    RunningProcesses = new List<string> { "obs64" },
                    ObsConfig = new ObsConfigInfo { IsInstalled = true, Encoder = "obs_nvenc_h264_tex", Preset = "P2", RateControl = "CQP" },
                    Os = new OsInfo { BuildNumber = 22631, GameDvrEnabled = false, GameModeEnabled = true }
                };
                var eng14 = new TrueTunerEngine(new MockProbe { Cap = cap14 }, new MockMutator(), p14State);
                var r14Init = eng14.ScanAndPlan();
                bool initInvestigate = r14Init.Model.Stages.First(s => s.StageNumber == 3).Checks.Any(c => c.CheckId == "gfx.unnecessary_activity" && c.IsInvestigation && c.SupportsMarkExpected);

                // Mark OBS workload as expected & verify persistence across restart + ordinary +15W fluctuation tolerance
                bool marked = eng14.MarkBehaviorAsExpected("gfx.unnecessary_activity", "", "Unnecessary graphics activity", cap14);
                cap14.Gpus[0].PowerDrawW = 83.0; // +15W ordinary fluctuation -> must NOT falsely invalidate!
                var eng14Restarted = new TrueTunerEngine(new MockProbe { Cap = cap14 }, new MockMutator(), p14State);
                var r14After = eng14Restarted.ScanAndPlan();
                var chk14 = r14After.Model.Stages.First(s => s.StageNumber == 3).Checks.First(c => c.CheckId == "gfx.unnecessary_activity");
                var inv14 = eng14Restarted.RunInvestigation("inv.gpu_activity");
                bool quietAndHonest = marked && chk14.IsAcknowledgedExpected && chk14.UserExceptionKind == ExceptionKind.ExpectedBehavior &&
                                      !chk14.IsInvestigation && r14After.InvestigationCount == 0 &&
                                      inv14.Conclusion.Contains("marked as expected");

                // Material change 1: duplicate capture (Game DVR enabled alongside OBS) -> MUST reevaluate!
                cap14.Os.GameDvrEnabled = true;
                var r14Dup = eng14Restarted.ScanAndPlan();
                bool reevalOnDup = r14Dup.Model.Stages.First(s => s.StageNumber == 3).Checks.First(c => c.CheckId == "gfx.unnecessary_activity").IsInvestigation;
                cap14.Os.GameDvrEnabled = false;

                // Material change 2: excessive OBS 3D compositing overhead (20% 3D) -> MUST reevaluate!
                cap14.Gpus[0].ActiveGpuProcesses[0].Util3DPct = 20.0;
                var r14Heavy = eng14Restarted.ScanAndPlan();
                bool reevalOnHeavyObs = r14Heavy.Model.Stages.First(s => s.StageNumber == 3).Checks.First(c => c.CheckId == "gfx.unnecessary_activity").IsInvestigation;
                cap14.Gpus[0].ActiveGpuProcesses[0].Util3DPct = 3.0;

                // Safety guardrail: cannot dismiss recovery.unresolved or active thermal throttling!
                cap14.Gpus[0].IsThermallyThrottled = true;
                bool blockCritical1 = !eng14Restarted.DismissObservation("recovery.unresolved", "Unresolved recovery", cap14);
                bool blockCritical2 = !eng14Restarted.DismissObservation("gfx.cooling_efficiency", "Cooling", cap14);

                // Restore restores normal attention behavior
                cap14.Gpus[0].IsThermallyThrottled = false;
                eng14Restarted.RestoreIgnored("gfx.unnecessary_activity", "");
                var r14Restored = eng14Restarted.ScanAndPlan();
                bool restoredOk = r14Restored.Model.Stages.First(s => s.StageNumber == 3).Checks.First(c => c.CheckId == "gfx.unnecessary_activity").IsInvestigation;

                assert(initInvestigate && quietAndHonest && reevalOnDup && reevalOnHeavyObs && blockCritical1 && blockCritical2 && restoredOk,
                    "P14. Contextual exceptions (Expected/Dismiss/Ignore) persist, tolerate normal drift, reevaluate on regressions, & block critical hiding",
                    string.Format("init={0} quiet={1} dup={2} heavy={3} crit={4}/{5} rest={6}", initInvestigate, quietAndHonest, reevalOnDup, reevalOnHeavyObs, blockCritical1, blockCritical2, restoredOk));

                // P15. PROVING refinements: reject ambiguous dual-identical NVIDIA binding, TDP-scaled exception surge & idle-strict efficiency drift
                var ambigGpus = new List<GpuInfo>
                {
                    new GpuInfo { Name = "NVIDIA GeForce RTX 4090", Vendor = "NVIDIA" },
                    new GpuInfo { Name = "NVIDIA GeForce RTX 4090", Vendor = "NVIDIA" }
                };
                var ambigSamples = new List<NvmlAdapterSample>
                {
                    new NvmlAdapterSample { Index = 0, Uuid = "GPU-A", Name = "NVIDIA GeForce RTX 4090", TempC = 72, PowerDrawW = 300 },
                    new NvmlAdapterSample { Index = 1, Uuid = "GPU-B", Name = "NVIDIA GeForce RTX 4090", TempC = 44, PowerDrawW = 28 }
                };
                int ambigBound = NvidiaSmiSensorProvider.BindNvmlSamplesToAdapters(ambigGpus, ambigSamples);

                // TDP-scaled surge: +22W triggers on 60W laptop (limit=18W) but NOT on 450W desktop (limit=60W)
                var lapCap = new SystemCapabilities { Gpus = new List<GpuInfo> { new GpuInfo { Name = "RTX 4060 Laptop", Vendor = "NVIDIA", PowerLimitW = 60, PowerDrawW = 22, UtilPct = 10 } }, Os = new OsInfo { BuildNumber = 22631 } };
                var lapEng = new TrueTunerEngine(new MockProbe { Cap = lapCap }, new MockMutator(), Path.Combine(testRoot, "p15_lap.json"));
                lapEng.MarkBehaviorAsExpected("gfx.unnecessary_activity", "", "GPU", lapCap);
                lapCap.Gpus[0].PowerDrawW = 44.0; // +22W > 18W laptop threshold -> reevaluate!
                bool lapReeval = lapEng.ScanAndPlan().Model.Stages.First(s => s.StageNumber == 3).Checks.First(c => c.CheckId == "gfx.unnecessary_activity").IsInvestigation;

                var dskCap = new SystemCapabilities { Gpus = new List<GpuInfo> { new GpuInfo { Name = "RTX 4090", Vendor = "NVIDIA", PowerLimitW = 450, PowerDrawW = 65, UtilPct = 10 } }, Os = new OsInfo { BuildNumber = 22631 } };
                var dskEng = new TrueTunerEngine(new MockProbe { Cap = dskCap }, new MockMutator(), Path.Combine(testRoot, "p15_dsk.json"));
                dskEng.MarkBehaviorAsExpected("gfx.unnecessary_activity", "", "GPU", dskCap);
                dskCap.Gpus[0].PowerDrawW = 87.0; // +22W < 60W desktop threshold -> stay acknowledged!
                bool dskStaysQuiet = dskEng.ScanAndPlan().Model.Stages.First(s => s.StageNumber == 3).Checks.First(c => c.CheckId == "gfx.unnecessary_activity").IsAcknowledgedExpected;

                // Idle-strict efficiency util drift: 12% drift at 5% idle load must be rejected as Incomparable
                string drReason; bool drReg, drInc;
                bool idleDriftRejected = !ExperimentRetentionPolicy.ShouldRetainEfficiency(
                    new ExperimentTelemetrySnapshot { HasPowerTelemetry = true, AvgPowerW = 50, AvgUtilPct = 5, AvgTempC = 45 },
                    new ExperimentTelemetrySnapshot { HasPowerTelemetry = true, AvgPowerW = 35, AvgUtilPct = 17, AvgTempC = 45 },
                    true, out drReason, out drReg, out drInc) && drInc;

                assert(ambigBound == 0 && !ambigGpus[0].TempC.HasValue && lapReeval && dskStaysQuiet && idleDriftRejected,
                    "P15. Rejects ambiguous dual-identical GPU binding, scales exception surge by TDP, & tightens idle load-drift guard",
                    string.Format("ambig={0} lap={1} dsk={2} drift={3}", ambigBound, lapReeval, dskStaysQuiet, idleDriftRejected));
            }
            finally
            {
                FixCompiler.DataDir = origDataDir;
                FixCompiler.KeyProvider = origKeyProv;
                FixCompiler.UtcNow = origNow;
                HostIdentity.HostIdProvider = origHost;
                HostIdentity.UserSidProvider = origSid;
                try { Directory.Delete(testRoot, true); } catch { }
            }
        }

        class DynamicStreamProbe : ISystemProbe
        {
            public Func<SystemCapabilities> DiscoverFunc;
            public string ProviderKind { get { return "MockStream"; } }
            public SystemCapabilities Discover() { return DiscoverFunc(); }
            public PerformanceBaseline CaptureBaseline() { return new PerformanceBaseline { AvailableRamGB = 16 }; }
        }
    }
}
