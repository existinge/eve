using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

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
        public List<string> SelectedSubItemIds = new List<string>();
    }

    public class RejectedFixItem
    {
        public string RuleId;
        public string Reason;
    }

    public class ExecutionManifest
    {
        public string ManifestId;
        public DateTime CreatedUtc;
        public string MachineFingerprint;
        public bool RequiresElevation;
        public bool DryRun;
        public List<CompiledFixItem> Operations = new List<CompiledFixItem>();
        public List<RejectedFixItem> Rejected = new List<RejectedFixItem>();
        public string IntegrityHash;
    }

    public class ElevatedExecutionResult
    {
        public string ManifestId;
        public bool Completed;
        public bool UacCanceled;
        public bool UsedElevation;
        public string ErrorMessage = "";
        public TuningSessionRecord Session;
        public VerificationOutcome PostVerification = VerificationOutcome.NotRun;
    }

    // Unified Fix Compiler: compiles ONLY validated, authorized rule IDs into a dependency-ordered,
    // conflict-free, SHA-256 verified execution manifest. Never generates or executes arbitrary shell commands.
    public static class FixCompiler
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };

        public static ExecutionManifest Compile(EngineReport report, IEnumerable<string> requestedRuleIds, bool dryRun = false, Dictionary<string, List<string>> subSelections = null)
        {
            var manifest = new ExecutionManifest
            {
                ManifestId = "mf-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6),
                CreatedUtc = DateTime.UtcNow,
                MachineFingerprint = report.Model.Capabilities.MachineFingerprint ?? "UNKNOWN",
                DryRun = dryRun
            };

            var requested = new HashSet<string>(requestedRuleIds ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var evalById = report.Evaluations.ToDictionary(e => e.Meta.Id, StringComparer.OrdinalIgnoreCase);
            var acceptedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Validate each requested rule against current applicability, safety, exclusions, and conflicts
            foreach (string id in requested)
            {
                RuleEvaluation ev;
                if (!evalById.TryGetValue(id, out ev))
                {
                    manifest.Rejected.Add(new RejectedFixItem { RuleId = id, Reason = "Not an authorized EVE intervention identifier." });
                    continue;
                }
                if (!ev.IsApplicable)
                {
                    manifest.Rejected.Add(new RejectedFixItem { RuleId = id, Reason = "Not applicable on this hardware/OS: " + ev.ApplicabilityReason });
                    continue;
                }
                if (ev.AlreadyOptimal)
                {
                    manifest.Rejected.Add(new RejectedFixItem { RuleId = id, Reason = "Already optimal — no change needed." });
                    continue;
                }
                if (ev.ExcludedByUser)
                {
                    manifest.Rejected.Add(new RejectedFixItem { RuleId = id, Reason = "Excluded by user preference." });
                    continue;
                }
                if (ev.SuppressedByReconciliation)
                {
                    manifest.Rejected.Add(new RejectedFixItem { RuleId = id, Reason = "Suppressed by cross-system reconciliation: " + ev.SuppressionReason });
                    continue;
                }
                if (ev.Meta.Class == InterventionClass.Guided)
                {
                    manifest.Rejected.Add(new RejectedFixItem { RuleId = id, Reason = "Guided observation/hardware item — cannot be auto-mutated." });
                    continue;
                }
                if (ev.Meta.ConflictsWith != null && ev.Meta.ConflictsWith.Any(c => acceptedIds.Contains(c)))
                {
                    manifest.Rejected.Add(new RejectedFixItem { RuleId = id, Reason = "Conflicts with another selected intervention in this manifest." });
                    continue;
                }

                var grp = ev.Meta.RequiresRestart
                    ? ExecutionGroupKind.IsolatedRestartRequired
                    : (ev.Meta.Class == InterventionClass.Optional ? ExecutionGroupKind.IsolatedTradeoff : ExecutionGroupKind.BatchCompatible);

                List<string> subIds = null;
                if (subSelections != null) subSelections.TryGetValue(ev.Meta.Id, out subIds);
                manifest.Operations.Add(new CompiledFixItem
                {
                    RuleId = ev.Meta.Id,
                    Title = ev.Meta.Title,
                    PlainSummary = ev.Meta.Summary,
                    ExecutionOrder = ComputeOrder(ev.Meta),
                    Group = grp,
                    RequiresAdmin = ev.Meta.RequiresAdmin,
                    RequiresRestart = ev.Meta.RequiresRestart,
                    AutoSelected = ev.Meta.Class == InterventionClass.Automatic,
                    SelectedSubItemIds = subIds != null ? new List<string>(subIds) : new List<string>()
                });
                acceptedIds.Add(ev.Meta.Id);
            }

            // Deterministic dependency-aware ordering: Debloat/Capture -> Power -> OS/GameMode -> DirectX -> Restart-requiring isolated items last
            manifest.Operations = manifest.Operations
                .OrderBy(o => o.ExecutionOrder)
                .ThenBy(o => o.RuleId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            manifest.RequiresElevation = manifest.Operations.Any(o => o.RequiresAdmin);
            manifest.IntegrityHash = ComputeIntegrityHash(manifest);
            return manifest;
        }

        static int ComputeOrder(RuleMetadata m)
        {
            if (m.Id.StartsWith("debloat.", StringComparison.OrdinalIgnoreCase)) return 10;
            if (m.Id.StartsWith("os.power_plan", StringComparison.OrdinalIgnoreCase)) return 20;
            if (m.Id.StartsWith("os.game_mode", StringComparison.OrdinalIgnoreCase)) return 30;
            if (m.Id.StartsWith("app.", StringComparison.OrdinalIgnoreCase)) return 40;
            if (m.RequiresRestart) return 90;
            return 50;
        }

        public static string ComputeIntegrityHash(ExecutionManifest m)
        {
            var sb = new StringBuilder();
            sb.Append(m.ManifestId).Append('|').Append(m.MachineFingerprint).Append('|').Append(m.RequiresElevation).Append('|').Append(m.DryRun);
            foreach (var op in m.Operations)
            {
                sb.Append('|').Append(op.RuleId).Append(':').Append(op.ExecutionOrder).Append(':').Append(op.RequiresAdmin);
                if (op.SelectedSubItemIds != null && op.SelectedSubItemIds.Count > 0)
                    sb.Append(':').Append(string.Join(",", op.SelectedSubItemIds));
            }
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        public static bool VerifyIntegrity(ExecutionManifest m, string currentFingerprint, out string error)
        {
            error = "";
            if (m == null) { error = "Manifest is null."; return false; }

            // 1. Integrity hash check
            string expected = ComputeIntegrityHash(m);
            if (!string.Equals(expected, m.IntegrityHash, StringComparison.OrdinalIgnoreCase))
            {
                error = "Manifest integrity hash mismatch — possible tampering detected.";
                return false;
            }

            // 2. Replay / staleness TTL check (10-minute execution window)
            if (m.CreatedUtc != DateTime.MinValue && Math.Abs((DateTime.UtcNow - m.CreatedUtc).TotalMinutes) > 10.0)
            {
                error = "Expired manifest (>10 minutes old). Re-scan and recompile before applying.";
                return false;
            }

            // 3. Hardware fingerprint binding
            if (!string.IsNullOrEmpty(currentFingerprint) && !string.Equals(m.MachineFingerprint, currentFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                error = "Stale manifest: machine hardware fingerprint changed since compilation.";
                return false;
            }

            // 4. Independent authorization boundary: an integrity hash alone is NEVER authorization!
            // Validate every operation against compiled-in non-Guided rules & sanitize sub-item identifiers.
            var allowedRules = new HashSet<string>(
                RuleLibrary.CreateAll().Where(r => r.Meta.Class != InterventionClass.Guided).Select(r => r.Meta.Id),
                StringComparer.OrdinalIgnoreCase);

            foreach (var op in m.Operations)
            {
                if (string.IsNullOrEmpty(op.RuleId) || !allowedRules.Contains(op.RuleId))
                {
                    error = "Unauthorized operation identifier rejected by worker: " + op.RuleId;
                    return false;
                }
                if (op.SelectedSubItemIds != null)
                {
                    foreach (var sid in op.SelectedSubItemIds)
                    {
                        if (string.IsNullOrWhiteSpace(sid) || sid.Length > 128 || sid.Contains("\\") || sid.Contains("/") || sid.Contains(".."))
                        {
                            error = "Invalid or unsafe sub-item identifier rejected by worker.";
                            return false;
                        }
                    }
                }
            }
            return true;
        }

        public static string SaveManifest(ExecutionManifest m, string path = null)
        {
            if (string.IsNullOrEmpty(path))
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EVE", "manifests");
                Directory.CreateDirectory(dir);
                path = Path.Combine(dir, m.ManifestId + ".json");
            }
            File.WriteAllText(path, Json.Serialize(m));
            return path;
        }

        public static ExecutionManifest LoadManifest(string path)
        {
            return Json.Deserialize<ExecutionManifest>(File.ReadAllText(path));
        }

        // Executes a compiled manifest: runs in-process when no admin is required, or launches ONE
        // temporary elevated eve-cli.exe worker when RequiresElevation == true. Handles UAC cancel gracefully.
        public static ElevatedExecutionResult Execute(TrueTunerEngine engine, ExecutionManifest manifest, Action<string> onProgress = null)
        {
            var outRes = new ElevatedExecutionResult { ManifestId = manifest.ManifestId };
            if (manifest.Operations.Count == 0)
            {
                outRes.Completed = true;
                return outRes;
            }

            if (onProgress != null) onProgress("Preserving original settings...");

            // If no elevation is needed OR we are already elevated OR dryRun, execute directly in-process
            if (!manifest.RequiresElevation || manifest.DryRun || engine.IsMutatorElevated)
            {
                if (onProgress != null) onProgress("Applying selected fixes...");
                outRes.Session = engine.ExecuteManifest(manifest);
                if (onProgress != null) onProgress("Verifying changes...");
                outRes.PostVerification = manifest.DryRun ? VerificationOutcome.NotRun : engine.Verify();
                outRes.Completed = true;
                return outRes;
            }

            // Single-elevation temporary worker (never keeps EVE.exe elevated!)
            string cliPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "eve-cli.exe");
            if (!File.Exists(cliPath))
            {
                outRes.ErrorMessage = "Elevated worker (eve-cli.exe) not found alongside EVE.exe.";
                return outRes;
            }

            string mfPath = SaveManifest(manifest);
            string resPath = Path.Combine(Path.GetDirectoryName(mfPath), manifest.ManifestId + ".result.json");
            try
            {
                if (onProgress != null) onProgress("Waiting for administrator approval...");
                var psi = new ProcessStartInfo
                {
                    FileName = cliPath,
                    Arguments = string.Format("--apply-manifest \"{0}\" --result \"{1}\"", mfPath, resPath),
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var proc = Process.Start(psi))
                {
                    if (onProgress != null) onProgress("Applying selected fixes...");
                    proc.WaitForExit(60000);
                }

                if (File.Exists(resPath))
                {
                    var workerRes = Json.Deserialize<ElevatedExecutionResult>(File.ReadAllText(resPath));
                    if (workerRes != null)
                    {
                        workerRes.UsedElevation = true;
                        engine.ReloadState();
                        return workerRes;
                    }
                }
                outRes.ErrorMessage = "Elevated worker finished without returning a verification result.";
                return outRes;
            }
            catch (System.ComponentModel.Win32Exception wex)
            {
                if (wex.NativeErrorCode == 1223)
                {
                    outRes.UacCanceled = true;
                    outRes.ErrorMessage = "Administrator approval was canceled. No changes were made.";
                    return outRes;
                }
                outRes.ErrorMessage = "Elevation failed: " + wex.Message;
                return outRes;
            }
            catch (Exception ex)
            {
                outRes.ErrorMessage = "Execution failed: " + ex.Message;
                return outRes;
            }
            finally
            {
                try { if (File.Exists(mfPath)) File.Delete(mfPath); } catch { }
                try { if (File.Exists(resPath)) File.Delete(resPath); } catch { }
            }
        }
    }
}
