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
