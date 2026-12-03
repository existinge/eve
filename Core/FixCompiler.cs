using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace Eve.Core
{
    public enum ExecutionGroupKind
    {
        BatchCompatible,
        IsolatedRestartRequired,
        IsolatedTradeoff
    }

    public class CompiledFixItem
    {
        public string RuleId;
        public string Title;
        public string PlainSummary;
        public int ExecutionOrder;
        public ExecutionGroupKind Group;
        public bool RequiresAdmin;
        public bool RequiresRestart;
        public bool AutoSelected;
        public bool HasExplicitSelection;                 // true => SelectedSubItemIds is the COMPLETE authorization (empty means none)
        public List<string> SelectedSubItemIds = new List<string>();
    }

    public class RejectedFixItem
    {
        public string RuleId;
        public string Reason;
    }

    public class ExecutionManifest
    {
        public int SchemaVersion = 2;
        public string Purpose = "Apply";      // Apply | Rollback
        public string TargetSessionId = "";   // Required when Purpose == "Rollback"
        public string ManifestId = "";
        public long CreatedUnixMs;
        public long ExpiresUnixMs;
        public string Nonce = "";
        public string ConfigSignature = "";   // Hardware/configuration signature used to detect stale plans (NOT a machine identity)
        public string HostId = "";            // Hash of the Windows MachineGuid
        public string TargetUserSid = "";     // Intended user: HKCU operations only make sense for this account
        public bool RequiresElevation;
        public bool DryRun;
        public List<CompiledFixItem> Operations = new List<CompiledFixItem>();
        public List<RejectedFixItem> Rejected = new List<RejectedFixItem>();
        public string IntegrityHash = "";     // SHA-256 over canonical content: INTEGRITY only
        public string Signature = "";         // HMAC-SHA256 with a per-user DPAPI-protected key: AUTHENTICITY across users/tampering
    }

    public class ElevatedExecutionResult
    {
        public string ManifestId;
        public bool Completed;
        public bool UacCanceled;
        public bool UsedElevation;
        public bool WorkerStillRunning;
        public bool CrossAccountUnsupported;
        public string ErrorMessage = "";
        public string RollbackState = "";
        public RollbackReport Rollback;
        public TuningSessionRecord Session;
        public SessionVerificationReport Verification;
        public VerificationOutcome PostVerification = VerificationOutcome.NotRun;
    }

    public class ManifestRejectedException : Exception
    {
        public ManifestRejectedException(string message) : base(message) { }
    }

    public interface IWorkerHandle
    {
        int Pid { get; }
        bool HasExited { get; }
        bool WaitForExit(int milliseconds);   // returns false on timeout
        int ExitCode { get; }
    }

    public interface IWorkerLauncher
    {
        // Throws Win32Exception(1223) when the user cancels the UAC prompt.
        IWorkerHandle Launch(string cliPath, string manifestPath);
    }

    class ProcessWorkerHandle : IWorkerHandle
    {
        readonly Process _p;
        public ProcessWorkerHandle(Process p) { _p = p; }
        public int Pid { get { return _p.Id; } }
        public bool HasExited { get { try { return _p.HasExited; } catch { return true; } } }
        public bool WaitForExit(int ms) { return _p.WaitForExit(ms); }
        public int ExitCode { get { return _p.ExitCode; } }
    }

    class RunAsWorkerLauncher : IWorkerLauncher
    {
        public IWorkerHandle Launch(string cliPath, string manifestPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = cliPath,
                Arguments = "--apply-manifest \"" + manifestPath + "\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            return new ProcessWorkerHandle(Process.Start(psi));
        }
    }

    // Unified Fix Compiler. Compiles ONLY validated, authorized rule identifiers (or authorized rollback targets)
    // into a signed, single-use, dependency-ordered execution manifest.
    public static class FixCompiler
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        static readonly Regex ManifestIdRegex = new Regex("^mf-\\d{8}-\\d{6}-[0-9a-f]{6}$", RegexOptions.Compiled);
        static readonly Regex ManifestFileRegex = new Regex("^(mf-\\d{8}-\\d{6}-[0-9a-f]{6})\\.json$", RegexOptions.Compiled);
        static readonly Regex SessionIdRegex = new Regex("^[A-Za-z0-9\\-]{1,80}$", RegexOptions.Compiled);
        static readonly Regex NonceRegex = new Regex("^[0-9a-f]{32}$", RegexOptions.Compiled);
        static readonly Regex SubItemRegex = new Regex("^[A-Za-z0-9 ._\\-()+&']{1,128}$", RegexOptions.Compiled);

        public const int ManifestTtlMinutes = 10;
        public const int MaxOperations = 32;
        public const int MaxSubItems = 64;

        public static string DataDir
        {
            get { return RecoverySecurity.DataDir; }
            set { RecoverySecurity.DataDir = value; }
        }
        public static Func<byte[]> KeyProvider
        {
            get { return RecoverySecurity.KeyProvider; }
            set { RecoverySecurity.KeyProvider = value; }
        }
        public static Func<DateTime> UtcNow = delegate { return DateTime.UtcNow; };
        public static IWorkerLauncher WorkerLauncher = new RunAsWorkerLauncher();
        public static int WorkerTimeoutMs = 180000;

        static IWorkerHandle _activeWorker;

        // ---------- time / canonical / signing ----------
        static long ToUnixMs(DateTime utc) { return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }
        public static long NowMs() { return ToUnixMs(UtcNow()); }

        static void AppendToken(StringBuilder sb, string val)
        {
            string s = val ?? "";
            sb.Append(s.Length).Append(':').Append(s).Append(';');
        }

        // Injective length-prefixed canonical serializer (prevents delimiter collision attacks)
        public static string Canonical(ExecutionManifest m)
        {
            var sb = new StringBuilder();
            sb.Append("v").Append(m.SchemaVersion).Append(';');
            AppendToken(sb, m.Purpose);
            AppendToken(sb, m.TargetSessionId);
            AppendToken(sb, m.ManifestId);
            sb.Append(m.CreatedUnixMs).Append(';').Append(m.ExpiresUnixMs).Append(';');
            AppendToken(sb, m.Nonce);
            AppendToken(sb, m.ConfigSignature);
            AppendToken(sb, m.HostId);
            AppendToken(sb, m.TargetUserSid);
            sb.Append(m.RequiresElevation ? 1 : 0).Append(';').Append(m.DryRun ? 1 : 0).Append(';');
            sb.Append(m.Operations != null ? m.Operations.Count : 0).Append(';');
            if (m.Operations != null)
            {
                foreach (var op in m.Operations)
                {
                    AppendToken(sb, op.RuleId);
                    sb.Append(op.ExecutionOrder).Append(';').Append((int)op.Group).Append(';')
                      .Append(op.RequiresAdmin ? 1 : 0).Append(';').Append(op.RequiresRestart ? 1 : 0).Append(';')
                      .Append(op.HasExplicitSelection ? 1 : 0).Append(';');
                    var orderedSubs = (op.SelectedSubItemIds ?? new List<string>()).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    sb.Append(orderedSubs.Count).Append(';');
                    foreach (var sub in orderedSubs) AppendToken(sb, sub);
                }
            }
            return sb.ToString();
        }

        public static string ComputeIntegrityHash(ExecutionManifest m) { return DurableFile.Sha256Hex(Canonical(m)); }

        static string ComputeSignature(ExecutionManifest m, string integrityHash)
        {
            return RecoverySecurity.HmacSha256Hex(Canonical(m) + "|" + integrityHash);
        }

        public static void Sign(ExecutionManifest m)
        {
            m.IntegrityHash = ComputeIntegrityHash(m);
            m.Signature = ComputeSignature(m, m.IntegrityHash);
        }

        static bool ConstantTimeEquals(string a, string b) { return RecoverySecurity.ConstantTimeEquals(a, b); }

        // ---------- compilation ----------
        public static ExecutionManifest Compile(EngineReport report, IEnumerable<string> requestedRuleIds, bool dryRun = false, Dictionary<string, List<string>> subSelections = null)
        {
            DateTime now = UtcNow();
            var manifest = new ExecutionManifest
            {
                ManifestId = "mf-" + now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6),
                CreatedUnixMs = ToUnixMs(now),
                ExpiresUnixMs = ToUnixMs(now.AddMinutes(ManifestTtlMinutes)),
                Nonce = Guid.NewGuid().ToString("N"),
                ConfigSignature = report.Model.Capabilities.MachineFingerprint ?? "",
                HostId = HostIdentity.HostId,
                TargetUserSid = HostIdentity.UserSid,
                DryRun = dryRun
            };

            // Enforce freshness: never authorize live mutations from stale configuration evidence (> 5 minutes old).
            if (report.Model != null && report.Model.Capabilities != null && report.Model.Capabilities.Freshness != null &&
                !report.Model.Capabilities.Freshness.IsConfigurationFresh(now, 300))
            {
                foreach (string id in (requestedRuleIds ?? Enumerable.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
                    Reject(manifest, id, "Configuration evidence is stale (>5 minutes old); re-scan before applying changes.");
                Sign(manifest);
                return manifest;
            }

            var evalById = report.Evaluations.ToDictionary(e => e.Meta.Id, StringComparer.OrdinalIgnoreCase);
            var distinct = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in (requestedRuleIds ?? Enumerable.Empty<string>()))
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (!seen.Add(id))
                {
                    manifest.Rejected.Add(new RejectedFixItem { RuleId = id, Reason = "Duplicate request ignored." });
                    continue;
                }
                distinct.Add(id);
            }

            // Deterministic order independent of caller enumeration order: (tier, id)
            distinct = distinct.OrderBy(id => { RuleEvaluation e; return evalById.TryGetValue(id, out e) ? e.Meta.ExecutionTier : 999; })
                               .ThenBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();

            var accepted = new List<CompiledFixItem>();
            var acceptedEvals = new Dictionary<string, RuleEvaluation>(StringComparer.OrdinalIgnoreCase);

            foreach (string id in distinct)
            {
                RuleEvaluation ev;
                if (!evalById.TryGetValue(id, out ev)) { Reject(manifest, id, "Not an authorized EVE intervention identifier."); continue; }
                if (!ev.IsApplicable) { Reject(manifest, id, "Not applicable on this hardware/OS: " + ev.ApplicabilityReason); continue; }
                if (ev.AlreadyOptimal) { Reject(manifest, id, "Already optimal — no change needed."); continue; }
                if (ev.ExcludedByUser) { Reject(manifest, id, "Excluded by user preference."); continue; }
                if (ev.SuppressedByReconciliation) { Reject(manifest, id, "Suppressed by cross-system reconciliation: " + ev.SuppressionReason); continue; }
                if (ev.Meta.Class == InterventionClass.Guided) { Reject(manifest, id, "Guided observation/hardware item — cannot be auto-mutated."); continue; }

                var item = new CompiledFixItem
                {
                    RuleId = ev.Meta.Id,
                    Title = ev.Meta.Title,
                    PlainSummary = ev.Meta.Summary,
                    Group = ev.Meta.RequiresRestart ? ExecutionGroupKind.IsolatedRestartRequired
                          : (ev.Meta.RequiresIsolation ? ExecutionGroupKind.IsolatedTradeoff : ExecutionGroupKind.BatchCompatible),
                    RequiresAdmin = ev.Meta.RequiresAdmin,
                    RequiresRestart = ev.Meta.RequiresRestart,
                    AutoSelected = ev.Meta.Class == InterventionClass.Automatic
                };

                if (ev.SubItems != null && ev.SubItems.Count > 0)
                {
                    // Compound fix: the selection is explicit and validated against CURRENTLY eligible items.
                    List<string> supplied = null;
                    if (subSelections != null) subSelections.TryGetValue(ev.Meta.Id, out supplied);
                    var eligible = new HashSet<string>(ev.SubItems.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
                    var chosen = new List<string>();
                    foreach (string s in (supplied ?? new List<string>()))
                    {
                        if (eligible.Contains(s)) { if (!chosen.Contains(s, StringComparer.OrdinalIgnoreCase)) chosen.Add(eligible.First(x => x.Equals(s, StringComparison.OrdinalIgnoreCase))); }
                        else manifest.Rejected.Add(new RejectedFixItem { RuleId = ev.Meta.Id + "/" + s, Reason = "Not currently eligible (ignored, removed, or stale selection)." });
                    }
                    if (chosen.Count == 0) { Reject(manifest, id, "No items selected."); continue; }
                    item.HasExplicitSelection = true;
                    item.SelectedSubItemIds = chosen;
                }

                accepted.Add(item);
                acceptedEvals[item.RuleId] = ev;
            }

            // Prerequisites + Conflicts fixed-point closure:
            // Prune unsatisfied prerequisites FIRST so doomed candidates cannot falsely reject valid non-conflicting rules.
            bool stable = false;
            while (!stable)
            {
                stable = true;
                bool changed = true;
                while (changed)
                {
                    changed = false;
                    foreach (var a in accepted.ToList())
                    {
                        foreach (string p in (acceptedEvals[a.RuleId].Meta.Prerequisites ?? new string[0]))
                        {
                            bool inManifest = accepted.Any(x => x.RuleId.Equals(p, StringComparison.OrdinalIgnoreCase));
                            RuleEvaluation pe;
                            bool alreadyOk = evalById.TryGetValue(p, out pe) && pe.AlreadyOptimal;
                            if (!inManifest && !alreadyOk)
                            {
                                Reject(manifest, a.RuleId, "Prerequisite not satisfied: " + p);
                                accepted.Remove(a);
                                acceptedEvals.Remove(a.RuleId);
                                changed = true;
                                stable = false;
                                break;
                            }
                        }
                        if (changed) break;
                    }
                }

                var kept = new List<CompiledFixItem>();
                foreach (var cand in accepted)
                {
                    RuleEvaluation ev = acceptedEvals[cand.RuleId];
                    string conflictWith = null;
                    foreach (var a in kept)
                    {
                        RuleEvaluation ae = acceptedEvals[a.RuleId];
                        bool c1 = ev.Meta.ConflictsWith != null && ev.Meta.ConflictsWith.Contains(a.RuleId, StringComparer.OrdinalIgnoreCase);
                        bool c2 = ae.Meta.ConflictsWith != null && ae.Meta.ConflictsWith.Contains(ev.Meta.Id, StringComparer.OrdinalIgnoreCase);
                        if (c1 || c2) { conflictWith = a.RuleId; break; }
                    }
                    if (conflictWith != null)
                    {
                        Reject(manifest, cand.RuleId, "Conflicts with " + conflictWith + " in this manifest.");
                        acceptedEvals.Remove(cand.RuleId);
                        stable = false;
                    }
                    else kept.Add(cand);
                }
                accepted = kept;
            }

            // Deterministic topological ordering (Kahn): batch before isolated, then tier, then id.
            var ordered = new List<CompiledFixItem>();
            var remaining = new List<CompiledFixItem>(accepted);
            while (remaining.Count > 0)
            {
                var ready = remaining.Where(r =>
                    (acceptedEvals[r.RuleId].Meta.Prerequisites ?? new string[0])
                        .Where(p => remaining.Any(x => x.RuleId.Equals(p, StringComparison.OrdinalIgnoreCase)))
                        .Count() == 0).ToList();
                if (ready.Count == 0)
                {
                    foreach (var r in remaining) Reject(manifest, r.RuleId, "Dependency cycle detected.");
                    break;
                }
                var next = ready.OrderBy(r => (int)r.Group)
                                .ThenBy(r => acceptedEvals[r.RuleId].Meta.ExecutionTier)
                                .ThenBy(r => r.RuleId, StringComparer.OrdinalIgnoreCase).First();
                ordered.Add(next);
                remaining.Remove(next);
            }
            for (int i = 0; i < ordered.Count; i++) ordered[i].ExecutionOrder = (i + 1) * 10;

            manifest.Operations = ordered;
            manifest.RequiresElevation = ordered.Any(o => o.RequiresAdmin);
            Sign(manifest);
            return manifest;
        }

        static void Reject(ExecutionManifest m, string id, string reason)
        {
            m.Rejected.Add(new RejectedFixItem { RuleId = id, Reason = reason });
        }

        public static ExecutionManifest CompileRollback(string targetSessionId, bool requiresElevation = true)
        {
            if (string.IsNullOrEmpty(targetSessionId) || !SessionIdRegex.IsMatch(targetSessionId))
                throw new ManifestRejectedException("Invalid target session id for recovery.");

            DateTime now = UtcNow();
            var manifest = new ExecutionManifest
            {
                Purpose = "Rollback",
                TargetSessionId = targetSessionId,
                ManifestId = "mf-" + now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6),
                CreatedUnixMs = ToUnixMs(now),
                ExpiresUnixMs = ToUnixMs(now.AddMinutes(ManifestTtlMinutes)),
                Nonce = Guid.NewGuid().ToString("N"),
                ConfigSignature = "rollback",
                HostId = HostIdentity.HostId,
                TargetUserSid = HostIdentity.UserSid,
                RequiresElevation = requiresElevation,
                DryRun = false
            };
            Sign(manifest);
            return manifest;
        }

        // ---------- validation & one-time authorization ----------
        // Pure validation. An integrity hash alone is never authorization: schema, signature, expiry, host/user
        // binding, staleness and per-operation authorization are all checked independently.
        public static bool VerifyIntegrity(ExecutionManifest m, string currentConfigSignature, out string error)
        {
            error = "";
            if (m == null) { error = "Schema: manifest is null."; return false; }

            if (m.SchemaVersion != 2) { error = "Schema: unsupported manifest version."; return false; }
            if (m.Purpose != "Apply" && m.Purpose != "Rollback") { error = "Schema: invalid manifest purpose."; return false; }
            if (string.IsNullOrEmpty(m.ManifestId) || !ManifestIdRegex.IsMatch(m.ManifestId)) { error = "Schema: invalid manifest id."; return false; }
            if (string.IsNullOrEmpty(m.Nonce) || !NonceRegex.IsMatch(m.Nonce)) { error = "Schema: invalid nonce."; return false; }
            if (m.CreatedUnixMs <= 0 || m.ExpiresUnixMs <= m.CreatedUnixMs || (m.ExpiresUnixMs - m.CreatedUnixMs) > 15L * 60 * 1000)
            { error = "Schema: missing or invalid timestamps."; return false; }
            if (m.Operations == null || m.Operations.Count > MaxOperations) { error = "Schema: invalid operation list."; return false; }

            string expectedHash = ComputeIntegrityHash(m);
            if (!ConstantTimeEquals(expectedHash, m.IntegrityHash ?? "")) { error = "Signature: integrity hash mismatch — possible tampering."; return false; }
            string expectedSig;
            try { expectedSig = ComputeSignature(m, expectedHash); }
            catch (PersistenceException pex) { error = "Signature: " + pex.Message; return false; }
            if (!ConstantTimeEquals(expectedSig, m.Signature ?? "")) { error = "Signature: manifest was not signed by this user's EVE installation."; return false; }

            long now = NowMs();
            if (now > m.ExpiresUnixMs) { error = "Expired: manifest is older than " + ManifestTtlMinutes + " minutes. Re-scan and apply again."; return false; }
            if (now < m.CreatedUnixMs - 2L * 60 * 1000) { error = "Expired: manifest timestamp is in the future."; return false; }

            if (!string.Equals(m.HostId, HostIdentity.HostId, StringComparison.Ordinal)) { error = "Binding: manifest was created for a different Windows installation."; return false; }
            string sid = HostIdentity.UserSid;
            if (string.IsNullOrEmpty(sid) || !string.Equals(m.TargetUserSid, sid, StringComparison.Ordinal))
            { error = "Binding: cross-account elevation is unsupported (" + sid + " != " + m.TargetUserSid + "). EVE refuses to modify another user's HKCU or bypass user DPAPI binding."; return false; }

            if (m.Purpose == "Rollback")
            {
                if (m.DryRun) { error = "Schema: rollback manifest cannot be dry-run."; return false; }
                if (string.IsNullOrEmpty(m.TargetSessionId) || !SessionIdRegex.IsMatch(m.TargetSessionId))
                { error = "Schema: invalid target session id for rollback."; return false; }
                if (m.Operations.Count != 0)
                { error = "Unauthorized: rollback manifest cannot carry forward operations."; return false; }
                return true;
            }

            if (!string.IsNullOrEmpty(currentConfigSignature) && !string.Equals(m.ConfigSignature, currentConfigSignature, StringComparison.OrdinalIgnoreCase))
            { error = "Stale: hardware configuration changed since this plan was compiled."; return false; }

            var library = RuleLibrary.CreateAll().ToDictionary(r => r.Meta.Id, r => r.Meta, StringComparer.OrdinalIgnoreCase);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in m.Operations)
            {
                RuleMetadata meta;
                if (string.IsNullOrEmpty(op.RuleId) || !library.TryGetValue(op.RuleId, out meta) || meta.Class == InterventionClass.Guided)
                { error = "Unauthorized: operation is not an authorized EVE intervention: " + op.RuleId; return false; }
                if (!seenIds.Add(op.RuleId)) { error = "Schema: duplicate operation " + op.RuleId; return false; }
                if (op.RequiresAdmin != meta.RequiresAdmin || op.RequiresRestart != meta.RequiresRestart)
                { error = "Unauthorized: operation privilege flags do not match the rule definition for " + op.RuleId; return false; }
                var ids = op.SelectedSubItemIds ?? new List<string>();
                if (ids.Count > MaxSubItems) { error = "Schema: too many sub-items for " + op.RuleId; return false; }
                if (ids.Count > 0 && !meta.SupportsSubSelection) { error = "Unauthorized: " + op.RuleId + " does not accept sub-items."; return false; }
                if (meta.SupportsSubSelection && !op.HasExplicitSelection) { error = "Schema: compound operation requires an explicit selection: " + op.RuleId; return false; }
                var dupes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string sid2 in ids)
                {
                    if (string.IsNullOrWhiteSpace(sid2) || !SubItemRegex.IsMatch(sid2) || sid2.Contains("..") || !dupes.Add(sid2))
                    { error = "Unauthorized: invalid or duplicate sub-item identifier for " + op.RuleId; return false; }
                }
            }
            return true;
        }

        // One-time authorization: atomically claims the manifest nonce (FileMode.CreateNew). A second use of the
        // same manifest fails closed, as does any failure to record the claim.
        public static bool TryConsume(ExecutionManifest m, out string error)
        {
            error = "";
            try
            {
                string dir = Path.Combine(DataDir, "consumed");
                RecoverySecurity.EnsureProtectedDirectory(dir);
                try
                {
                    foreach (var f in Directory.GetFiles(dir, "*.used"))
                        if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalHours > 24) File.Delete(f);
                }
                catch { }
                string path = Path.Combine(dir, m.Nonce + ".used");
                using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] b = Encoding.UTF8.GetBytes(m.ManifestId);
                    fs.Write(b, 0, b.Length);
                    fs.Flush(true);
                }
                return true;
            }
            catch (PersistenceException pex)
            {
                error = "Replay: unsafe nonce tracking location: " + pex.Message;
                return false;
            }
            catch (IOException)
            {
                error = "Replay: this manifest was already used (or its use could not be recorded).";
                return false;
            }
            catch (Exception ex)
            {
                error = "Replay: cannot record manifest consumption: " + ex.Message;
                return false;
            }
        }

        // ---------- worker file boundaries ----------
        public static string ManifestDir { get { return Path.Combine(DataDir, "manifests"); } }
        public static string ResultPathFor(string manifestId) { return Path.Combine(ManifestDir, manifestId + ".result.json"); }
        static string ActiveMarkerPath { get { return Path.Combine(DataDir, "active-worker.json"); } }

        static bool IsReparsePoint(string path) { return RecoverySecurity.IsReparsePoint(path); }

        public static string SaveManifest(ExecutionManifest m)
        {
            if (!ManifestIdRegex.IsMatch(m.ManifestId)) throw new ManifestRejectedException("Schema: invalid manifest id.");
            RecoverySecurity.EnsureProtectedDirectory(ManifestDir);
            string path = Path.Combine(ManifestDir, m.ManifestId + ".json");
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] b = new UTF8Encoding(false).GetBytes(Json.Serialize(m));
                fs.Write(b, 0, b.Length);
                fs.Flush(true);
            }
            return path;
        }

        // The elevated worker accepts ONLY a manifest located in EVE's own manifest directory, named by a strictly
        // validated id, not behind a reparse point, ACL-safe, and size-capped. It never writes to a caller-chosen path.
        public static ExecutionManifest LoadManifestForWorker(string path, out string error)
        {
            error = "";
            try
            {
                string full = Path.GetFullPath(path);
                string expectedDir = Path.GetFullPath(ManifestDir).TrimEnd('\\');
                string actualDir = Path.GetDirectoryName(full) ?? "";
                if (!string.Equals(actualDir.TrimEnd('\\'), expectedDir, StringComparison.OrdinalIgnoreCase))
                {
                    if (HostIdentity.UserSid != "" && actualDir.IndexOf("\\AppData\\Local\\EVE\\manifests", StringComparison.OrdinalIgnoreCase) >= 0)
                        error = "Binding: cross-account elevation is unsupported. Standard user accounts requiring separate admin credentials cannot execute manifests across user profiles.";
                    else
                        error = "Manifest path is outside EVE's manifest directory.";
                    return null;
                }
                var nameMatch = ManifestFileRegex.Match(Path.GetFileName(full));
                if (!nameMatch.Success) { error = "Manifest file name is not a valid manifest id."; return null; }
                if (!File.Exists(full)) { error = "Manifest file not found."; return null; }
                string dirErr;
                if (!RecoverySecurity.ValidateDirectorySafe(expectedDir, out dirErr)) { error = dirErr; return null; }
                if (IsReparsePoint(full)) { error = "Manifest location is a reparse point; refusing."; return null; }
                if (new FileInfo(full).Length > 256 * 1024) { error = "Manifest file is too large."; return null; }
                var m = Json.Deserialize<ExecutionManifest>(File.ReadAllText(full, Encoding.UTF8));
                if (m == null || !string.Equals(m.ManifestId, nameMatch.Groups[1].Value, StringComparison.Ordinal)) { error = "Manifest id does not match its file name."; return null; }
                return m;
            }
            catch (Exception ex) { error = "Manifest could not be loaded: " + ex.Message; return null; }
        }

        public static void WriteWorkerResult(string manifestId, ElevatedExecutionResult result)
        {
            if (!ManifestIdRegex.IsMatch(manifestId ?? "")) return;
            RecoverySecurity.EnsureProtectedDirectory(ManifestDir);
            string path = ResultPathFor(manifestId);
            if (File.Exists(path) && IsReparsePoint(path)) return;
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] b = new UTF8Encoding(false).GetBytes(Json.Serialize(result));
                fs.Write(b, 0, b.Length);
                fs.Flush(true);
            }
        }

        // ---------- execution ----------
        public static string CheckWorkerBusy()
        {
            if (_activeWorker != null)
            {
                if (!_activeWorker.HasExited) return "A previous elevated tuning session is still running. EVE will not start another until it finishes.";
                _activeWorker = null;
            }
            try
            {
                if (File.Exists(ActiveMarkerPath))
                {
                    var d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(ActiveMarkerPath));
                    int pid = d != null && d.ContainsKey("Pid") ? Convert.ToInt32(d["Pid"]) : 0;
                    bool alive = false;
                    try
                    {
                        using (var p = Process.GetProcessById(pid))
                            alive = !p.HasExited && p.ProcessName.StartsWith("eve", StringComparison.OrdinalIgnoreCase);
                    }
                    catch { alive = false; }
                    if (alive) return "A previous elevated tuning session is still running. EVE will not start another until it finishes.";
                    File.Delete(ActiveMarkerPath); // stale marker: process is gone; journal reconciliation handles any partial work
                }
            }
            catch { }
            return null;
        }

        const string CrossAccountMsg =
            "Standard Windows user account detected: administrator actions require separate credentials and cannot share your account's HKCU or DPAPI signing boundary. Apply HKCU changes unprivileged, or run EVE under an administrator account for system-wide HKLM changes or recovery.";

        public static ElevatedExecutionResult Execute(TrueTunerEngine engine, ExecutionManifest manifest, Action<string> onProgress = null)
        {
            var outRes = new ElevatedExecutionResult { ManifestId = manifest.ManifestId };
            if (manifest.Operations.Count == 0 && manifest.Purpose == "Apply") { outRes.Completed = true; return outRes; }

            if (!manifest.DryRun && manifest.Purpose == "Apply" && engine.HasUnresolvedRecovery())
            {
                outRes.ErrorMessage = "Unresolved prior recovery requires attention before applying new tuning changes.";
                return outRes;
            }

            string busy = CheckWorkerBusy();
            if (busy != null) { outRes.WorkerStillRunning = true; outRes.ErrorMessage = busy; return outRes; }

            if (!manifest.RequiresElevation || manifest.DryRun || engine.IsMutatorElevated)
                return ExecuteInProcess(engine, manifest, outRes, onProgress);

            if (HostIdentity.ElevationSupport == ElevationSupportKind.StandardUserSeparateAdmin)
            {
                outRes.CrossAccountUnsupported = true;
                outRes.ErrorMessage = CrossAccountMsg;
                return outRes;
            }

            return ExecuteElevated(engine, manifest, outRes, onProgress);
        }

        public static ElevatedExecutionResult ExecuteRollback(TrueTunerEngine engine, string sessionId = null, Action<string> onProgress = null)
        {
            var outRes = new ElevatedExecutionResult();
            string busy = CheckWorkerBusy();
            if (busy != null) { outRes.WorkerStillRunning = true; outRes.ErrorMessage = busy; return outRes; }

            string targetId = engine.ResolveRollbackTargetId(sessionId);
            if (string.IsNullOrEmpty(targetId))
            {
                outRes.ErrorMessage = "No active or recoverable session found to roll back.";
                return outRes;
            }

            bool needsAdmin = engine.RequiresElevationForRollback(targetId);
            if (!needsAdmin || engine.IsMutatorElevated)
            {
                if (onProgress != null) onProgress("Restoring original settings...");
                bool ok = engine.RollbackSession(targetId);
                var rb = engine.LastRollbackReport;
                outRes.Rollback = rb;
                outRes.RollbackState = rb != null ? rb.State : "";
                outRes.Completed = ok;
                if (!ok && rb != null && rb.Messages.Count > 0) outRes.ErrorMessage = string.Join("; ", rb.Messages.Take(3));
                else if (!ok) outRes.ErrorMessage = "Rollback could not complete cleanly.";
                return outRes;
            }

            if (HostIdentity.ElevationSupport == ElevationSupportKind.StandardUserSeparateAdmin)
            {
                outRes.CrossAccountUnsupported = true;
                outRes.ErrorMessage = CrossAccountMsg;
                return outRes;
            }

            var mf = CompileRollback(targetId, true);
            outRes.ManifestId = mf.ManifestId;
            return ExecuteElevated(engine, mf, outRes, onProgress);
        }

        static ElevatedExecutionResult ExecuteInProcess(TrueTunerEngine engine, ExecutionManifest manifest, ElevatedExecutionResult outRes, Action<string> onProgress)
        {
            try
            {
                if (onProgress != null) onProgress("Preserving original settings...");
                var session = engine.ExecuteManifest(manifest);
                if (onProgress != null) onProgress("Verifying changes...");
                outRes.Session = session;
                outRes.Verification = session.Verification;
                outRes.PostVerification = session.Verification != null ? session.Verification.Overall : VerificationOutcome.NotRun;
                outRes.RollbackState = session.RollbackState;
                outRes.Completed = session.Outcome == "Completed" || session.Outcome == "DryRun";
                if (!outRes.Completed) outRes.ErrorMessage = string.IsNullOrEmpty(session.FailureReason) ? "Tuning session did not complete." : session.FailureReason;
            }
            catch (ManifestRejectedException ex) { outRes.ErrorMessage = "Manifest rejected: " + ex.Message; }
            catch (SessionBusyException ex) { outRes.ErrorMessage = ex.Message; }
            catch (PersistenceException ex) { outRes.ErrorMessage = "No changes were made: " + ex.Message; }
            catch (InvalidOperationException ex) { outRes.ErrorMessage = ex.Message; }
            return outRes;
        }

        static ElevatedExecutionResult ExecuteElevated(TrueTunerEngine engine, ExecutionManifest manifest, ElevatedExecutionResult outRes, Action<string> onProgress)
        {
            string cliPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "eve-cli.exe");
            if (!File.Exists(cliPath)) { outRes.ErrorMessage = "Elevated worker (eve-cli.exe) not found alongside EVE.exe."; return outRes; }

            string mfPath;
            try { mfPath = SaveManifest(manifest); }
            catch (Exception ex) { outRes.ErrorMessage = "No changes were made: could not stage the manifest: " + ex.Message; return outRes; }

            IWorkerHandle handle;
            try
            {
                if (onProgress != null) onProgress("Waiting for administrator approval...");
                handle = WorkerLauncher.Launch(cliPath, mfPath);
            }
            catch (Win32Exception wex)
            {
                TryDelete(mfPath);
                if (wex.NativeErrorCode == 1223) { outRes.UacCanceled = true; outRes.ErrorMessage = "Administrator approval was canceled. No changes were made."; }
                else outRes.ErrorMessage = "Elevation failed: " + wex.Message;
                return outRes;
            }
            catch (Exception ex)
            {
                TryDelete(mfPath);
                outRes.ErrorMessage = "Execution failed to start: " + ex.Message;
                return outRes;
            }

            _activeWorker = handle;
            try { File.WriteAllText(ActiveMarkerPath, Json.Serialize(new Dictionary<string, object> { { "ManifestId", manifest.ManifestId }, { "Pid", handle.Pid } })); } catch { }

            if (onProgress != null) onProgress(manifest.Purpose == "Rollback" ? "Restoring administrator-level settings..." : "Applying selected fixes...");
            bool exited = handle.WaitForExit(WorkerTimeoutMs);
            if (!exited)
            {
                // The elevated process may still be modifying the system: keep every artifact, keep the busy
                // marker, and refuse overlapping sessions until it is confirmed gone and reconciled.
                outRes.WorkerStillRunning = true;
                outRes.UsedElevation = true;
                outRes.ErrorMessage = "The elevated worker session is still running. EVE will not start another session until it finishes.";
                return outRes;
            }

            _activeWorker = null;
            try { File.Delete(ActiveMarkerPath); } catch { }

            string resPath = ResultPathFor(manifest.ManifestId);
            ElevatedExecutionResult workerRes = null;
            try
            {
                if (File.Exists(resPath) && !IsReparsePoint(resPath) && new FileInfo(resPath).Length <= 1024 * 1024)
                    workerRes = Json.Deserialize<ElevatedExecutionResult>(File.ReadAllText(resPath, Encoding.UTF8));
            }
            catch { workerRes = null; }

            TryDelete(mfPath);
            TryDelete(resPath);
            engine.ReloadState();

            if (workerRes == null)
            {
                // No trustworthy result: reconcile the journal so a half-finished session is restored, never assumed good.
                string reconcile = engine.ReconcileInterruptedSessions();
                outRes.UsedElevation = true;
                outRes.ErrorMessage = "The elevated worker ended without reporting a result (exit code " + SafeExit(handle) + "). " + reconcile;
                return outRes;
            }
            workerRes.UsedElevation = true;
            return workerRes;
        }

        static int SafeExit(IWorkerHandle h) { try { return h.ExitCode; } catch { return -1; } }
        static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
    }
}
