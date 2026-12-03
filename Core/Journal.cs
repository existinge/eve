using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace Eve.Core
{
    public class PersistenceException : Exception
    {
        public PersistenceException(string message, Exception inner) : base(message, inner) { }
        public PersistenceException(string message) : base(message) { }
    }

    public class SessionBusyException : Exception
    {
        public SessionBusyException(string message) : base(message) { }
    }

    // Durable, checksummed, atomic file writes. A reader never observes a half-written file, and a corrupt
    // primary file falls back to the previous generation (.bak) before the caller treats it as lost.
    public static class DurableFile
    {
        const string Marker = "\n#sha256:";

        public static string Sha256Hex(string s)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").ToLowerInvariant();
        }

        public static void WriteChecksummed(string path, string payload)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string framed = payload + Marker + Sha256Hex(payload);
            byte[] bytes = new UTF8Encoding(false).GetBytes(framed);
            string tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", true);
                else File.Move(tmp, path);
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }

        // Returns null when the file does not exist; throws PersistenceException when neither generation validates.
        public static string ReadValidated(string path, out bool usedBackup)
        {
            usedBackup = false;
            bool primaryExists = File.Exists(path);
            bool backupExists = File.Exists(path + ".bak");
            if (!primaryExists && !backupExists) return null;

            string payload;
            if (primaryExists && TryValidate(path, out payload)) return payload;
            if (backupExists && TryValidate(path + ".bak", out payload)) { usedBackup = true; return payload; }
            throw new PersistenceException("File failed integrity validation and no valid backup exists: " + Path.GetFileName(path));
        }

        static bool TryValidate(string path, out string payload)
        {
            payload = null;
            try
            {
                string text = File.ReadAllText(path, Encoding.UTF8);
                int idx = text.LastIndexOf(Marker, StringComparison.Ordinal);
                if (idx < 0) return false;
                string body = text.Substring(0, idx);
                string hash = text.Substring(idx + Marker.Length).Trim();
                if (!string.Equals(hash, Sha256Hex(body), StringComparison.OrdinalIgnoreCase)) return false;
                payload = body;
                return true;
            }
            catch { return false; }
        }
    }

    // Exact typed registry value encoding. Strings, expandable strings, DWORD, QWORD, binary and multi-string
    // values all round-trip without ToString() lossy conversion.
    public static class RegValueCodec
    {
        static readonly JavaScriptSerializer Js = new JavaScriptSerializer();

        public static string Encode(object v, RegistryValueKind kind)
        {
            switch (kind)
            {
                case RegistryValueKind.String:
                case RegistryValueKind.ExpandString:
                    return v == null ? "" : v.ToString();
                case RegistryValueKind.DWord:
                    if (v is uint) return unchecked((int)(uint)v).ToString(CultureInfo.InvariantCulture);
                    return Convert.ToInt32(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                case RegistryValueKind.QWord:
                    if (v is ulong) return unchecked((long)(ulong)v).ToString(CultureInfo.InvariantCulture);
                    return Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                case RegistryValueKind.Binary:
                    return Convert.ToBase64String(v as byte[] ?? new byte[0]);
                case RegistryValueKind.MultiString:
                    return Js.Serialize(v as string[] ?? new string[0]);
                default:
                    throw new NotSupportedException("Registry value kind not supported for recovery: " + kind);
            }
        }

        public static object Decode(string encoded, RegistryValueKind kind)
        {
            switch (kind)
            {
                case RegistryValueKind.String:
                case RegistryValueKind.ExpandString:
                    return encoded ?? "";
                case RegistryValueKind.DWord:
                    return int.Parse(encoded, CultureInfo.InvariantCulture);
                case RegistryValueKind.QWord:
                    return long.Parse(encoded, CultureInfo.InvariantCulture);
                case RegistryValueKind.Binary:
                    return Convert.FromBase64String(encoded ?? "");
                case RegistryValueKind.MultiString:
                    return Js.Deserialize<string[]>(encoded ?? "[]");
                default:
                    throw new NotSupportedException("Registry value kind not supported for recovery: " + kind);
            }
        }
    }

    public class JournalEntry
    {
        public int Seq;
        public string RuleId = "";
        public string OpKind = "Registry";          // Registry | PowerPlan
        public string Hive = "";                    // HKLM | HKCU
        public string SubKey = "";
        public string ValueName = "";
        public string View = "Registry64";
        public bool ExistedBefore;
        public string OriginalKind = "";
        public string OriginalEncoded = "";
        public string NewKind = "";                 // RegistryValueKind name, or "Deleted"
        public string NewEncoded = "";
        public string PreviousPlanGuid = "";
        public string NewPlanGuid = "";
        public string Status = "Pending";           // Pending | Applied | NotApplied | RolledBack | RollbackFailed | Conflict
        public string Error = "";
    }

    public class JournalSession
    {
        public int SchemaVersion = 1;
        public string SessionId = "";
        public string UserSid = "";
        public string CreatedUtc = "";
        public string State = "Open";               // Open | Completed | RolledBack | RolledBackWithConflicts | RecoveryRequired
        public List<JournalEntry> Entries = new List<JournalEntry>();
    }

    public class RollbackReport
    {
        public string SessionId = "";
        public int Restored;
        public int NotApplied;
        public int Failed;
        public int Conflicts;
        public string State = "";
        public List<string> Messages = new List<string>();
        public bool FullyRestored { get { return State == "RolledBack"; } }
    }

    public class JournalSessionHandle : IDisposable
    {
        public RecoveryJournal Journal { get; private set; }
        public JournalSession Session { get; private set; }
        FileStream _lock;

        internal JournalSessionHandle(RecoveryJournal journal, JournalSession session, FileStream lockStream)
        {
            Journal = journal; Session = session; _lock = lockStream;
        }

        // Write-ahead: the entry is durable on disk BEFORE the caller mutates anything.
        public JournalEntry Append(JournalEntry e)
        {
            e.Seq = Session.Entries.Count + 1;
            e.Status = "Pending";
            Session.Entries.Add(e);
            try { Journal.Save(Session); }
            catch { Session.Entries.Remove(e); throw; }
            return e;
        }

        public void Persist() { Journal.Save(Session); }

        public void SetState(string state)
        {
            Session.State = state;
            Journal.Save(Session);
        }

        // Disposing WITHOUT SetState leaves the session Open, exactly like a process that died mid-session.
        public void Dispose()
        {
            if (_lock != null) { _lock.Dispose(); _lock = null; }
        }
    }

    public class RecoveryJournal
    {
        static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        static readonly Regex IdRegex = new Regex("^[A-Za-z0-9\\-]{1,80}$", RegexOptions.Compiled);

        public string Dir { get; private set; }
        public RecoveryJournal(string dir) { Dir = dir; }

        string SessionPath(string id)
        {
            if (string.IsNullOrEmpty(id) || !IdRegex.IsMatch(id)) throw new PersistenceException("Invalid journal session id.");
            return Path.Combine(Dir, id + ".journal.json");
        }

        string LockPath { get { return Path.Combine(Dir, "session.lock"); } }

        FileStream AcquireLock()
        {
            try { Directory.CreateDirectory(Dir); }
            catch (Exception ex) { throw new PersistenceException("Recovery journal location is not writable: " + ex.Message, ex); }
            try
            {
                return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                int code = ex.HResult & 0xFFFF;
                if (code == 32 || code == 33) throw new SessionBusyException("Another EVE tuning or recovery session is still active.");
                throw new PersistenceException("Could not lock the recovery journal: " + ex.Message, ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new PersistenceException("Recovery journal lock is not accessible: " + ex.Message, ex);
            }
        }

        public JournalSessionHandle BeginSession(string sessionId, string userSid)
        {
            SessionPath(sessionId); // validates id
            FileStream lk = AcquireLock();
            try
            {
                var s = new JournalSession { SessionId = sessionId, UserSid = userSid ?? "", CreatedUtc = DateTime.UtcNow.ToString("o") };
                Save(s);
                return new JournalSessionHandle(this, s, lk);
            }
            catch { lk.Dispose(); throw; }
        }

        public JournalSessionHandle OpenForRecovery(string sessionId)
        {
            FileStream lk = AcquireLock();
            try { return new JournalSessionHandle(this, Load(sessionId), lk); }
            catch { lk.Dispose(); throw; }
        }

        public bool IsLockHeld()
        {
            try { using (AcquireLock()) { return false; } }
            catch (SessionBusyException) { return true; }
        }

        public void Save(JournalSession s)
        {
            try { DurableFile.WriteChecksummed(SessionPath(s.SessionId), Js.Serialize(s)); }
            catch (PersistenceException) { throw; }
            catch (Exception ex) { throw new PersistenceException("Could not persist recovery journal: " + ex.Message, ex); }
        }

        public JournalSession Load(string sessionId)
        {
            bool usedBackup;
            string payload = DurableFile.ReadValidated(SessionPath(sessionId), out usedBackup);
            if (payload == null) throw new PersistenceException("Recovery journal not found for session " + sessionId);
            JournalSession s;
            try { s = Js.Deserialize<JournalSession>(payload); }
            catch (Exception ex) { throw new PersistenceException("Recovery journal is unreadable: " + ex.Message, ex); }
            if (s == null || s.SchemaVersion != 1 || !string.Equals(s.SessionId, sessionId, StringComparison.Ordinal) || s.Entries == null)
                throw new PersistenceException("Recovery journal failed schema validation.");
            return s;
        }

        public List<string> ListSessionIds()
        {
            var ids = new List<string>();
            if (!Directory.Exists(Dir)) return ids;
            foreach (var f in Directory.GetFiles(Dir, "*.journal.json"))
            {
                string name = Path.GetFileName(f);
                ids.Add(name.Substring(0, name.Length - ".journal.json".Length));
            }
            ids.Sort(StringComparer.Ordinal);
            return ids;
        }
    }

    public static class JournalRollback
    {
        static bool SameGuid(string a, string b)
        {
            Guid ga, gb;
            if (!Guid.TryParse((a ?? "").Trim('{', '}'), out ga) || !Guid.TryParse((b ?? "").Trim('{', '}'), out gb)) return false;
            return ga == gb;
        }

        // Reverse-order restoration of every journaled operation. Never overwrites a value that was changed by
        // someone else after EVE's change (reported as Conflict). RolledBack is reported ONLY when every
        // operation was restored and read back successfully.
        public static RollbackReport Run(JournalSessionHandle handle, ISystemMutator inner)
        {
            var rep = new RollbackReport { SessionId = handle.Session.SessionId };
            var entries = handle.Session.Entries.OrderByDescending(e => e.Seq).ToList();
            foreach (var e in entries)
            {
                if (e.Status == "RolledBack" || e.Status == "NotApplied") continue;
                string before = e.Status;
                string next;
                try { next = RestoreEntry(e, inner); }
                catch (Exception ex) { e.Error = ex.Message; next = "RollbackFailed"; }
                e.Status = next;
                if (next == "RolledBack") rep.Restored++;
                else if (next == "NotApplied") rep.NotApplied++;
                else if (next == "Conflict") { rep.Conflicts++; rep.Messages.Add(Describe(e) + ": " + e.Error); }
                else { rep.Failed++; rep.Messages.Add(Describe(e) + ": " + e.Error); }
                try { handle.Persist(); } catch { /* keep restoring; final state save below reports the failure */ }
            }

            if (handle.Session.Entries.Any(x => x.Status == "RollbackFailed" || x.Status == "Pending" || x.Status == "Applied")) rep.State = "RecoveryRequired";
            else if (handle.Session.Entries.Any(x => x.Status == "Conflict")) rep.State = "RolledBackWithConflicts";
            else rep.State = "RolledBack";

            try { handle.SetState(rep.State); }
            catch (PersistenceException pex)
            {
                rep.State = "RecoveryRequired";
                rep.Messages.Add("Rollback finished but its result could not be recorded: " + pex.Message);
            }
            return rep;
        }

        static string Describe(JournalEntry e)
        {
            return e.OpKind == "PowerPlan" ? "Power plan" : (e.Hive + "\\" + e.SubKey + "\\" + e.ValueName);
        }

        static string RestoreEntry(JournalEntry e, ISystemMutator inner)
        {
            if (e.OpKind == "PowerPlan")
            {
                string cur = inner.GetActivePowerPlanGuid();
                if (string.IsNullOrEmpty(cur)) { e.Error = "Cannot read the active power plan."; return "RollbackFailed"; }
                if (SameGuid(cur, e.PreviousPlanGuid)) return e.Status == "Pending" ? "NotApplied" : "RolledBack";
                if (!SameGuid(cur, e.NewPlanGuid)) { e.Error = "Active power plan was changed by something else after EVE's change; not overwritten."; return "Conflict"; }
                string err; bool ok;
                try { ok = inner.SetPowerPlan(e.PreviousPlanGuid, false, out err); }
                catch (Exception ex) { ok = false; err = ex.Message; }
                if (!ok) { e.Error = "Could not restore original power plan: " + err; return "RollbackFailed"; }
                if (!SameGuid(inner.GetActivePowerPlanGuid(), e.PreviousPlanGuid)) { e.Error = "Power plan did not return to the original after restore."; return "RollbackFailed"; }
                return "RolledBack";
            }

            RegistryHive hive = e.Hive == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            object curV; RegistryValueKind curK;
            bool exists = inner.TryReadRegistry(hive, e.SubKey, e.ValueName, out curV, out curK);
            string curEnc = exists ? RegValueCodec.Encode(curV, curK) : null;

            bool matchesOriginal = e.ExistedBefore
                ? (exists && curK.ToString() == e.OriginalKind && curEnc == e.OriginalEncoded)
                : !exists;
            if (matchesOriginal) return e.Status == "Pending" ? "NotApplied" : "RolledBack";

            bool matchesNew = e.NewKind == "Deleted"
                ? !exists
                : (exists && curK.ToString() == e.NewKind && curEnc == e.NewEncoded);
            if (!matchesNew) { e.Error = "Value was changed by another process after EVE's change; not overwritten."; return "Conflict"; }

            try
            {
                if (e.ExistedBefore)
                {
                    RegistryValueKind ok = (RegistryValueKind)Enum.Parse(typeof(RegistryValueKind), e.OriginalKind);
                    inner.WriteRegistry(hive, e.SubKey, e.ValueName, RegValueCodec.Decode(e.OriginalEncoded, ok), ok, false);
                }
                else
                {
                    inner.DeleteRegistry(hive, e.SubKey, e.ValueName, false);
                }
            }
            catch (Exception ex) { e.Error = ex.Message; return "RollbackFailed"; }

            object afterV; RegistryValueKind afterK;
            bool afterExists = inner.TryReadRegistry(hive, e.SubKey, e.ValueName, out afterV, out afterK);
            bool restored = e.ExistedBefore
                ? (afterExists && afterK.ToString() == e.OriginalKind && RegValueCodec.Encode(afterV, afterK) == e.OriginalEncoded)
                : !afterExists;
            if (!restored) { e.Error = "Read-back after restore did not match the original value."; return "RollbackFailed"; }
            return "RolledBack";
        }
    }

    // Wraps the real mutator. Every modification is recorded in the durable journal BEFORE it happens, so an
    // exception or crash halfway through a multi-operation rule never loses the originals of earlier writes.
    public class JournalingMutator : ISystemMutator
    {
        public ISystemMutator Inner { get; private set; }
        public JournalSessionHandle Active { get; set; }
        public string CurrentRuleId { get; set; }

        public JournalingMutator(ISystemMutator inner) { Inner = inner; }

        public bool IsElevated { get { return Inner.IsElevated; } }
        public bool IsSimulationOnly { get { return Inner.IsSimulationOnly; } }
        public bool TryReadRegistry(RegistryHive h, string sk, string vn, out object v, out RegistryValueKind k) { return Inner.TryReadRegistry(h, sk, vn, out v, out k); }
        public string GetActivePowerPlanGuid() { return Inner.GetActivePowerPlanGuid(); }

        JournalSessionHandle RequireSession()
        {
            if (Active == null)
                throw new InvalidOperationException("No active recovery journal session: refusing to modify the system without write-ahead recovery.");
            return Active;
        }

        public RegistryChangeRecord WriteRegistry(RegistryHive h, string sk, string vn, object v, RegistryValueKind k, bool dryRun)
        {
            if (dryRun) return Inner.WriteRegistry(h, sk, vn, v, k, true);
            var session = RequireSession();
            var entry = NewRegistryEntry(h, sk, vn);
            entry.NewKind = k.ToString();
            entry.NewEncoded = RegValueCodec.Encode(v, k);
            session.Append(entry);                       // durable BEFORE the write; throws PersistenceException on failure
            RegistryChangeRecord rec;
            try { rec = Inner.WriteRegistry(h, sk, vn, v, k, false); }
            catch { ClassifyAfterFailure(session, entry, h); throw; }
            FinishApplied(session, entry);
            return rec;
        }

        public RegistryChangeRecord DeleteRegistry(RegistryHive h, string sk, string vn, bool dryRun)
        {
            if (dryRun) return Inner.DeleteRegistry(h, sk, vn, true);
            object cv; RegistryValueKind ck;
            if (!Inner.TryReadRegistry(h, sk, vn, out cv, out ck))
                return Inner.DeleteRegistry(h, sk, vn, false); // nothing exists: no-op, nothing to journal
            var session = RequireSession();
            var entry = NewRegistryEntry(h, sk, vn);
            entry.NewKind = "Deleted";
            session.Append(entry);
            RegistryChangeRecord rec;
            try { rec = Inner.DeleteRegistry(h, sk, vn, false); }
            catch { ClassifyAfterFailure(session, entry, h); throw; }
            FinishApplied(session, entry);
            return rec;
        }

        public bool SetPowerPlan(string guid, bool dryRun, out string error)
        {
            if (dryRun) return Inner.SetPowerPlan(guid, true, out error);
            var session = RequireSession();
            string prev = Inner.GetActivePowerPlanGuid();
            if (string.IsNullOrEmpty(prev))
            {
                error = "Cannot determine the current power plan; refusing to change it without a recoverable original.";
                return false;
            }
            Guid gp, gn;
            if (Guid.TryParse(prev.Trim('{', '}'), out gp) && Guid.TryParse((guid ?? "").Trim('{', '}'), out gn) && gp == gn)
            {
                error = ""; return true; // already active: nothing to change or journal
            }
            var entry = new JournalEntry
            {
                RuleId = CurrentRuleId ?? "",
                OpKind = "PowerPlan",
                PreviousPlanGuid = prev,
                NewPlanGuid = (guid ?? "").Trim('{', '}')
            };
            session.Append(entry);
            bool ok;
            try { ok = Inner.SetPowerPlan(guid, false, out error); }
            catch
            {
                ClassifyPowerAfterFailure(session, entry);
                throw;
            }
            if (!ok) { ClassifyPowerAfterFailure(session, entry); return false; }
            FinishApplied(session, entry);
            return true;
        }

        JournalEntry NewRegistryEntry(RegistryHive h, string sk, string vn)
        {
            object ov; RegistryValueKind ok;
            bool existed = Inner.TryReadRegistry(h, sk, vn, out ov, out ok);
            return new JournalEntry
            {
                RuleId = CurrentRuleId ?? "",
                OpKind = "Registry",
                Hive = h == RegistryHive.LocalMachine ? "HKLM" : "HKCU",
                SubKey = sk,
                ValueName = vn,
                ExistedBefore = existed,
                OriginalKind = existed ? ok.ToString() : "",
                OriginalEncoded = existed ? RegValueCodec.Encode(ov, ok) : ""
            };
        }

        void FinishApplied(JournalSessionHandle session, JournalEntry entry)
        {
            entry.Status = "Applied";
            try { session.Persist(); }
            catch (PersistenceException)
            {
                // The change DID happen but we could not record that. The entry stays Pending on disk, which recovery
                // classifies by comparing live state. Abort the session so it gets rolled back.
                throw;
            }
        }

        void ClassifyAfterFailure(JournalSessionHandle session, JournalEntry entry, RegistryHive h)
        {
            try
            {
                object cv; RegistryValueKind ck;
                bool exists = Inner.TryReadRegistry(h, entry.SubKey, entry.ValueName, out cv, out ck);
                bool unchanged = entry.ExistedBefore
                    ? (exists && ck.ToString() == entry.OriginalKind && RegValueCodec.Encode(cv, ck) == entry.OriginalEncoded)
                    : !exists;
                entry.Status = unchanged ? "NotApplied" : "Applied"; // uncertain => treat as applied so rollback inspects it
                session.Persist();
            }
            catch { }
        }

        void ClassifyPowerAfterFailure(JournalSessionHandle session, JournalEntry entry)
        {
            try
            {
                string cur = Inner.GetActivePowerPlanGuid();
                Guid gc, gp;
                bool unchanged = Guid.TryParse((cur ?? "").Trim('{', '}'), out gc) && Guid.TryParse(entry.PreviousPlanGuid.Trim('{', '}'), out gp) && gc == gp;
                entry.Status = unchanged ? "NotApplied" : "Applied";
                session.Persist();
            }
            catch { }
        }
    }
}
