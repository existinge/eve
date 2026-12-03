using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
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

    public enum ElevationSupportKind
    {
        AlreadyElevated,
        SplitTokenSameUser,
        StandardUserSeparateAdmin
    }

    public static class HostIdentity
    {
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, out int TokenInformation, int TokenInformationLength, out int ReturnLength);

        public static Func<string> HostIdProvider = DefaultHostId;
        public static Func<string> UserSidProvider = DefaultUserSid;
        public static Func<ElevationSupportKind> ElevationSupportProvider = DefaultElevationSupport;

        public static string HostId { get { return HostIdProvider(); } }
        public static string UserSid { get { return UserSidProvider(); } }
        public static ElevationSupportKind ElevationSupport { get { return ElevationSupportProvider(); } }

        static string DefaultHostId()
        {
            string guid = "";
            try
            {
                using (var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var k = b.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
                    if (k != null) guid = (k.GetValue("MachineGuid") as string) ?? "";
            }
            catch { }
            return DurableFile.Sha256Hex("eve-host|" + guid).Substring(0, 32);
        }

        static string DefaultUserSid()
        {
            try { using (var id = WindowsIdentity.GetCurrent()) return id.User != null ? id.User.Value : ""; }
            catch { return ""; }
        }

        static ElevationSupportKind DefaultElevationSupport()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    if (new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
                        return ElevationSupportKind.AlreadyElevated;
                    int elevType;
                    int retLen;
                    // TokenElevationType (18): 1=Default, 2=Full, 3=Limited (split-token admin)
                    if (GetTokenInformation(id.Token, 18, out elevType, sizeof(int), out retLen))
                    {
                        if (elevType == 2) return ElevationSupportKind.AlreadyElevated;
                        if (elevType == 3) return ElevationSupportKind.SplitTokenSameUser;
                    }
                    return ElevationSupportKind.StandardUserSeparateAdmin;
                }
            }
            catch { return ElevationSupportKind.StandardUserSeparateAdmin; }
        }
    }

    // Shared DPAPI-backed HMAC key store & directory/reparse security checks for both FixCompiler and RecoveryJournal.
    public static class RecoverySecurity
    {
        public static string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EVE");
        public static Func<byte[]> KeyProvider = DefaultKey;
        public static bool EnforceDirectoryAclAudit = true;

        static readonly string[] BroadUnsafeSids = new[]
        {
            "S-1-1-0",      // Everyone
            "S-1-5-32-545", // BUILTIN\Users
            "S-1-5-11",     // Authenticated Users
            "S-1-5-7"       // Anonymous Logon
        };

        const FileSystemRights WriteRights =
            FileSystemRights.WriteData |
            FileSystemRights.AppendData |
            FileSystemRights.WriteExtendedAttributes |
            FileSystemRights.WriteAttributes |
            FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.Delete |
            FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;

        static byte[] DefaultKey()
        {
            string err;
            Directory.CreateDirectory(DataDir);
            if (!ValidateDirectorySafe(DataDir, out err))
                throw new PersistenceException("Unsafe EVE data directory: " + err);

            string path = Path.Combine(DataDir, "manifest.key");
            try
            {
                if (File.Exists(path))
                {
                    if (IsReparsePoint(path)) throw new PersistenceException("Signing key file is a reparse point.");
                    return ProtectedData.Unprotect(File.ReadAllBytes(path), Encoding.UTF8.GetBytes("eve-manifest-v2"), DataProtectionScope.CurrentUser);
                }
                var key = new byte[32];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
                byte[] blob = ProtectedData.Protect(key, Encoding.UTF8.GetBytes("eve-manifest-v2"), DataProtectionScope.CurrentUser);
                try
                {
                    using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(blob, 0, blob.Length);
                        fs.Flush(true);
                    }
                    return key;
                }
                catch (IOException)
                {
                    if (IsReparsePoint(path)) throw new PersistenceException("Signing key file is a reparse point.");
                    return ProtectedData.Unprotect(File.ReadAllBytes(path), Encoding.UTF8.GetBytes("eve-manifest-v2"), DataProtectionScope.CurrentUser);
                }
            }
            catch (PersistenceException) { throw; }
            catch (Exception ex)
            {
                throw new PersistenceException("Cannot access the EVE cryptographic signing key: " + ex.Message, ex);
            }
        }

        public static string HmacSha256Hex(string data)
        {
            byte[] key = KeyProvider();
            using (var h = new HMACSHA256(key))
                return BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(data))).Replace("-", "").ToLowerInvariant();
        }

        public static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static bool IsReparsePoint(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch { return true; }
        }

        public static bool ValidateDirectorySafe(string dir, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(dir)) { error = "Empty directory path."; return false; }
            try
            {
                string full = Path.GetFullPath(dir);
                if (!Directory.Exists(full)) return true;
                if (IsReparsePoint(full)) { error = "Directory is a reparse point: " + full; return false; }
                string parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && IsReparsePoint(parent))
                {
                    error = "Parent directory is a reparse point: " + parent;
                    return false;
                }

                if (!EnforceDirectoryAclAudit) return true;

                var acl = Directory.GetAccessControl(full, AccessControlSections.Access);
                var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
                string curSid = HostIdentity.UserSid;
                foreach (FileSystemAccessRule r in rules)
                {
                    if (r.AccessControlType != AccessControlType.Allow) continue;
                    string sid = r.IdentityReference != null ? r.IdentityReference.Value : "";
                    if (string.IsNullOrEmpty(sid)) continue;
                    if (BroadUnsafeSids.Contains(sid, StringComparer.OrdinalIgnoreCase))
                    {
                        if ((r.FileSystemRights & WriteRights) != 0)
                        {
                            error = "Directory grants write permissions to a broad Windows group (" + sid + ").";
                            return false;
                        }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Could not verify directory permissions: " + ex.Message;
                return false;
            }
        }

        public static void EnsureProtectedDirectory(string dir)
        {
            string err;
            Directory.CreateDirectory(dir);
            if (!ValidateDirectorySafe(dir, out err))
                throw new PersistenceException(err);
        }
    }

    // Independent allowlist authorizing ONLY EVE's known rule destinations in forward AND recovery paths.
    // A valid checksum/HMAC still cannot authorize an arbitrary registry key or unpermitted operation.
    public static class RecoveryPolicy
    {
        static readonly Regex SafeValName = new Regex("^[^\\\\/]{1,128}$", RegexOptions.Compiled);
        static readonly Regex SafePathVal = new Regex("^[A-Za-z0-9 .:_\\\\/\\-()+&']{1,260}$", RegexOptions.Compiled);
        static readonly Regex SafeCoreParkingKey = new Regex(@"^SYSTEM\\CurrentControlSet\\Control\\Power\\User\\PowerSchemes\\[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\\54533251-82be-4824-96c1-47b60b740d00\\0cc5b647-c1df-4637-891a-dec35c318583$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SafeNicClassKey = new Regex(@"^SYSTEM\\CurrentControlSet\\Control\\Class\\\{4d36e972-e325-11ce-bfc1-08002be10318\}\\[0-9]{4}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SafeExeName = new Regex(@"^[A-Za-z0-9._\- ]{1,80}\.exe$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool ValidateEntry(JournalEntry e, out string error)
        {
            error = "";
            if (e == null) { error = "Null journal entry."; return false; }
            if (string.IsNullOrWhiteSpace(e.RuleId)) { error = "Missing RuleId in recovery entry."; return false; }

            if (e.OpKind == "PowerPlan")
            {
                if (!e.RuleId.Equals("os.power_plan", StringComparison.OrdinalIgnoreCase))
                { error = "Unauthorized rule for PowerPlan recovery: " + e.RuleId; return false; }
                Guid g1, g2;
                if (!Guid.TryParse((e.PreviousPlanGuid ?? "").Trim('{', '}'), out g1) || !Guid.TryParse((e.NewPlanGuid ?? "").Trim('{', '}'), out g2))
                { error = "Invalid power plan GUID in recovery entry."; return false; }
                return true;
            }

            if (e.OpKind == "NvapiDrs")
            {
                uint settingId = 0;
                bool authorizedRule =
                    (e.RuleId.Equals("gfx.nvidia_global_power_policy", StringComparison.OrdinalIgnoreCase) && Eq(e.SubKey, "0x1057EB71") && (settingId = NvidiaDrsApi.PREFERRED_PSTATE_ID) != 0) ||
                    (e.RuleId.Equals("gfx.nvidia_shader_cache_size", StringComparison.OrdinalIgnoreCase) && Eq(e.SubKey, "0x10834FEE") && (settingId = NvidiaDrsApi.SHADER_CACHE_SIZE_ID) != 0) ||
                    (e.RuleId.Equals("gfx.nvidia_low_latency_mode", StringComparison.OrdinalIgnoreCase) && Eq(e.SubKey, "0x00A879CF") && (settingId = NvidiaDrsApi.LOW_LATENCY_MODE_ID) != 0);
                if (!authorizedRule)
                { error = "Unauthorized NVAPI DRS recovery target: " + e.RuleId + " -> " + e.SubKey; return false; }
                uint prevV, newV;
                if (!uint.TryParse(e.PreviousPlanGuid ?? "", NumberStyles.Integer, CultureInfo.InvariantCulture, out prevV) ||
                    !uint.TryParse(e.NewPlanGuid ?? "", NumberStyles.Integer, CultureInfo.InvariantCulture, out newV) ||
                    !NvidiaDrsApi.IsAuthorizedSettingAndValue(settingId, prevV) ||
                    !NvidiaDrsApi.IsAuthorizedSettingAndValue(settingId, newV))
                { error = "Invalid NVAPI DRS setting value in recovery entry."; return false; }
                return true;
            }

            if (e.OpKind == "NvapiAppDrs")
            {
                if (!e.RuleId.Equals("gfx.nvidia_app_profiles", StringComparison.OrdinalIgnoreCase) || !SafeExeName.IsMatch(e.ValueName ?? ""))
                { error = "Unauthorized NVAPI per-app recovery target: " + e.RuleId + " -> " + e.ValueName; return false; }
                uint settingId = 0;
                bool okId =
                    (Eq(e.SubKey, "0x1057EB71") && (settingId = NvidiaDrsApi.PREFERRED_PSTATE_ID) != 0) ||
                    (Eq(e.SubKey, "0x00A879CF") && (settingId = NvidiaDrsApi.LOW_LATENCY_MODE_ID) != 0) ||
                    (Eq(e.SubKey, "0x10835002") && (settingId = NvidiaDrsApi.MAX_FRAME_RATE_ID) != 0);
                if (!okId) { error = "Unauthorized NVAPI per-app setting ID: " + e.SubKey; return false; }
                uint newV, prevV = 0;
                if (!uint.TryParse(e.NewPlanGuid ?? "", NumberStyles.Integer, CultureInfo.InvariantCulture, out newV) ||
                    !NvidiaDrsApi.IsAuthorizedSettingAndValue(settingId, newV))
                { error = "Invalid NVAPI per-app new value."; return false; }
                if (e.ExistedBefore && (!uint.TryParse(e.PreviousPlanGuid ?? "", NumberStyles.Integer, CultureInfo.InvariantCulture, out prevV) ||
                    !NvidiaDrsApi.IsAuthorizedSettingAndValue(settingId, prevV)))
                { error = "Invalid NVAPI per-app original value."; return false; }
                return true;
            }

            if (e.OpKind == "ObsConfig")
            {
                if (!e.RuleId.Equals("app.obs_optimization", StringComparison.OrdinalIgnoreCase))
                { error = "Unauthorized rule for ObsConfig: " + e.RuleId; return false; }
                if (!(Eq(e.ValueName, "RecEncoder") || Eq(e.ValueName, "SimpleOutputRecEncoder") || Eq(e.ValueName, "StreamEncoder")))
                { error = "Unauthorized OBS key: " + e.ValueName; return false; }
                if (string.IsNullOrWhiteSpace(e.SubKey) || !e.SubKey.EndsWith("basic.ini", StringComparison.OrdinalIgnoreCase) || e.SubKey.Contains(".."))
                { error = "Unauthorized OBS config path: " + e.SubKey; return false; }
                return true;
            }

            if (e.OpKind != "Registry") { error = "Unsupported recovery operation kind: " + e.OpKind; return false; }
            if (e.View != "Registry64") { error = "Unsupported registry view in recovery entry: " + e.View; return false; }
            if (e.Hive != "HKCU" && e.Hive != "HKLM") { error = "Unsupported registry hive: " + e.Hive; return false; }
            if (string.IsNullOrEmpty(e.SubKey) || e.SubKey.Contains("..") || string.IsNullOrEmpty(e.ValueName))
            { error = "Invalid registry path in recovery entry."; return false; }

            if (e.ExistedBefore)
            {
                RegistryValueKind ok;
                if (!Enum.TryParse<RegistryValueKind>(e.OriginalKind, out ok) || ok == RegistryValueKind.Unknown || ok == RegistryValueKind.None)
                { error = "Unsupported original value kind in recovery entry: " + e.OriginalKind; return false; }
            }
            if (e.NewKind != "Deleted")
            {
                RegistryValueKind nk;
                if (!Enum.TryParse<RegistryValueKind>(e.NewKind, out nk) || nk == RegistryValueKind.Unknown || nk == RegistryValueKind.None)
                { error = "Unsupported target value kind in recovery entry: " + e.NewKind; return false; }
            }

            string rid = e.RuleId.ToLowerInvariant();
            switch (rid)
            {
                case "os.game_mode":
                    if (e.Hive == "HKCU" && Eq(e.SubKey, @"Software\Microsoft\GameBar") && Eq(e.ValueName, "AllowAutoGameMode")) return true;
                    break;
                case "debloat.game_dvr_capture":
                    if (e.Hive == "HKCU" && Eq(e.SubKey, @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR") && Eq(e.ValueName, "AppCaptureEnabled")) return true;
                    break;
                case "debloat.startup_and_launchers":
                    if (e.Hive == "HKCU" && Eq(e.SubKey, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run") && SafeValName.IsMatch(e.ValueName)) return true;
                    break;
                case "gfx.directx_flip_model":
                    if (e.Hive == "HKCU" && Eq(e.SubKey, @"Software\Microsoft\DirectX\UserGpuPreferences") && SafePathVal.IsMatch(e.ValueName)) return true;
                    break;
                case "gfx.windowed_game_optimizations":
                    if (e.Hive == "HKCU" && Eq(e.SubKey, @"Software\Microsoft\DirectX\UserGpuPreferences") && Eq(e.ValueName, "DirectXUserGlobalSettings")) return true;
                    break;
                case "gfx.hybrid_gpu_routing":
                    if (e.Hive == "HKCU" && Eq(e.SubKey, @"Software\Microsoft\DirectX\UserGpuPreferences") && SafePathVal.IsMatch(e.ValueName)) return true;
                    break;
                case "gfx.fullscreen_optimizations":
                    if (e.Hive == "HKCU" && Eq(e.SubKey, @"System\GameConfigStore") &&
                        (Eq(e.ValueName, "GameDVR_FSEBehaviorMode") || Eq(e.ValueName, "GameDVR_HonorUserFSEBehaviorMode") || Eq(e.ValueName, "GameDVR_DXGIHonorFSEWindowsCompatible")))
                        return true;
                    break;
                case "gfx.mpo_default":
                    if (e.Hive == "HKLM" && Eq(e.SubKey, @"SOFTWARE\Microsoft\Windows\Dwm") && Eq(e.ValueName, "OverlayTestMode")) return true;
                    break;
                case "storage.trim_enabler":
                    if (e.Hive == "HKLM" && Eq(e.SubKey, @"SYSTEM\CurrentControlSet\Control\FileSystem") && Eq(e.ValueName, "NtfsDisableDeleteNotify")) return true;
                    break;
                case "cpu.timer_and_throttling":
                    if (e.Hive == "HKLM" && ((Eq(e.SubKey, @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel") && Eq(e.ValueName, "GlobalTimerResolutionRequests")) ||
                        (Eq(e.SubKey, @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling") && Eq(e.ValueName, "PowerThrottlingOff"))))
                        return true;
                    break;
                case "os.sysmain_ssd":
                    if (e.Hive == "HKLM" && Eq(e.SubKey, @"SYSTEM\CurrentControlSet\Services\SysMain") && Eq(e.ValueName, "Start")) return true;
                    break;
                case "debloat.background_diagtrack":
                    if (e.Hive == "HKLM" && Eq(e.SubKey, @"SYSTEM\CurrentControlSet\Services\DiagTrack") && Eq(e.ValueName, "Start")) return true;
                    break;
                case "cpu.core_parking_ac":
                    if (e.Hive == "HKLM" && SafeCoreParkingKey.IsMatch(e.SubKey) && Eq(e.ValueName, "ACSettingIndex")) return true;
                    break;
                case "debloat.browser_background_mode":
                    if (e.Hive == "HKCU" && Eq(e.ValueName, "BackgroundModeEnabled") &&
                        (Eq(e.SubKey, @"SOFTWARE\Policies\Google\Chrome") ||
                         Eq(e.SubKey, @"SOFTWARE\Policies\Microsoft\Edge") ||
                         Eq(e.SubKey, @"SOFTWARE\Policies\BraveSoftware\Brave")))
                        return true;
                    break;
                case "debloat.redundant_overlays":
                    if (e.Hive == "HKCU" && Eq(e.SubKey, @"Software\Microsoft\GameBar") && Eq(e.ValueName, "UseNexusForGameBarEnabled")) return true;
                    break;
                case "net.adapter_power_saving":
                    if (e.Hive == "HKLM" && SafeNicClassKey.IsMatch(e.SubKey) &&
                        (Eq(e.ValueName, "*EEE") || Eq(e.ValueName, "EEELinkAdvertisement") || Eq(e.ValueName, "*RSS")))
                        return true;
                    break;
            }
            error = "Unauthorized registry target in recovery journal (" + e.RuleId + " -> " + e.Hive + "\\" + e.SubKey + "\\" + e.ValueName + ").";
            return false;
        }

        public static bool RequiresElevation(JournalSession s)
        {
            if (s == null || s.Entries == null) return false;
            return s.Entries.Any(e => e.OpKind == "PowerPlan" || string.Equals(e.Hive, "HKLM", StringComparison.OrdinalIgnoreCase));
        }

        static bool Eq(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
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
            if (!string.IsNullOrEmpty(dir)) RecoverySecurity.EnsureProtectedDirectory(dir);
            if (File.Exists(path) && RecoverySecurity.IsReparsePoint(path))
                throw new PersistenceException("Refusing to write through reparse point: " + Path.GetFileName(path));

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
                if (RecoverySecurity.IsReparsePoint(path)) return false;
                if (new FileInfo(path).Length > 16 * 1024 * 1024) return false;
                string text = File.ReadAllText(path, Encoding.UTF8);
                int idx = text.LastIndexOf(Marker, StringComparison.Ordinal);
                if (idx < 0) return false;
                string body = text.Substring(0, idx);
                string hash = text.Substring(idx + Marker.Length).Trim();
                if (!RecoverySecurity.ConstantTimeEquals(hash, Sha256Hex(body))) return false;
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
        public int SchemaVersion = 2;
        public string SessionId = "";
        public string ManifestId = "";
        public string HostId = "";
        public string UserSid = "";
        public string CreatedUtc = "";
        public string State = "Open";               // Open | Completed | RolledBack | RolledBackWithConflicts | RecoveryRequired
        public List<JournalEntry> Entries = new List<JournalEntry>();
        public string EntryAuthHmac = "";           // HMAC-SHA256 over immutable header + entry operations/originals
        public string SessionHmac = "";             // HMAC-SHA256 over full mutable session state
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

        // Write-ahead: validates destination allowlist and persists EntryAuthHmac BEFORE mutating OS state.
        public JournalEntry Append(JournalEntry e)
        {
            string policyErr;
            if (!RecoveryPolicy.ValidateEntry(e, out policyErr))
                throw new UnauthorizedAccessException(policyErr);

            e.Seq = Session.Entries.Count + 1;
            e.Status = "Pending";
            Session.Entries.Add(e);
            string prevAuth = Session.EntryAuthHmac;
            try
            {
                Session.EntryAuthHmac = RecoveryJournal.ComputeEntryAuthHmac(Session);
                Journal.Save(Session);
            }
            catch
            {
                Session.Entries.Remove(e);
                Session.EntryAuthHmac = prevAuth;
                throw;
            }
            return e;
        }

        public void Persist() { Journal.Save(Session); }

        public void SetState(string state)
        {
            Session.State = state;
            Journal.Save(Session);
        }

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

        public string SessionPath(string id)
        {
            if (string.IsNullOrEmpty(id) || !IdRegex.IsMatch(id)) throw new PersistenceException("Invalid journal session id.");
            return Path.Combine(Dir, id + ".journal.json");
        }

        string LockPath { get { return Path.Combine(Dir, "session.lock"); } }

        FileStream AcquireLock()
        {
            try { RecoverySecurity.EnsureProtectedDirectory(Dir); }
            catch (PersistenceException) { throw; }
            catch (Exception ex) { throw new PersistenceException("Recovery journal location is not safe/writable: " + ex.Message, ex); }

            if (File.Exists(LockPath) && RecoverySecurity.IsReparsePoint(LockPath))
                throw new PersistenceException("Recovery lock file is a reparse point.");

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

        static void AppendToken(StringBuilder sb, string val)
        {
            string s = val ?? "";
            sb.Append(s.Length).Append(':').Append(s).Append(';');
        }

        // Injective length-prefixed canonical serializer (v3) with read-only legacy v2 compatibility for existing on-disk journals
        internal static string CanonicalImmutable(JournalSession s)
        {
            var sb = new StringBuilder();
            if (s.SchemaVersion == 2)
            {
                sb.Append("j").Append(s.SchemaVersion).Append('|').Append(s.SessionId).Append('|').Append(s.ManifestId)
                  .Append('|').Append(s.HostId).Append('|').Append(s.UserSid).Append('|').Append(s.CreatedUtc);
                if (s.Entries != null)
                {
                    foreach (var e in s.Entries)
                    {
                        sb.Append('\n').Append(e.Seq).Append('|').Append(e.RuleId).Append('|').Append(e.OpKind)
                          .Append('|').Append(e.Hive).Append('|').Append(e.SubKey).Append('|').Append(e.ValueName)
                          .Append('|').Append(e.View).Append('|').Append(e.ExistedBefore ? 1 : 0)
                          .Append('|').Append(e.OriginalKind).Append('|').Append(e.OriginalEncoded)
                          .Append('|').Append(e.NewKind).Append('|').Append(e.NewEncoded)
                          .Append('|').Append(e.PreviousPlanGuid).Append('|').Append(e.NewPlanGuid);
                    }
                }
                return sb.ToString();
            }

            sb.Append("j").Append(s.SchemaVersion).Append(';');
            AppendToken(sb, s.SessionId);
            AppendToken(sb, s.ManifestId);
            AppendToken(sb, s.HostId);
            AppendToken(sb, s.UserSid);
            AppendToken(sb, s.CreatedUtc);
            int n = s.Entries != null ? s.Entries.Count : 0;
            sb.Append(n).Append(';');
            if (s.Entries != null)
            {
                foreach (var e in s.Entries)
                {
                    sb.Append(e.Seq).Append(';');
                    AppendToken(sb, e.RuleId);
                    AppendToken(sb, e.OpKind);
                    AppendToken(sb, e.Hive);
                    AppendToken(sb, e.SubKey);
                    AppendToken(sb, e.ValueName);
                    AppendToken(sb, e.View);
                    sb.Append(e.ExistedBefore ? 1 : 0).Append(';');
                    AppendToken(sb, e.OriginalKind);
                    AppendToken(sb, e.OriginalEncoded);
                    AppendToken(sb, e.NewKind);
                    AppendToken(sb, e.NewEncoded);
                    AppendToken(sb, e.PreviousPlanGuid);
                    AppendToken(sb, e.NewPlanGuid);
                }
            }
            return sb.ToString();
        }

        internal static string CanonicalFullState(JournalSession s)
        {
            var sb = new StringBuilder(CanonicalImmutable(s));
            if (s.SchemaVersion == 2)
            {
                sb.Append("||").Append(s.State);
                if (s.Entries != null)
                    foreach (var e in s.Entries)
                        sb.Append('|').Append(e.Seq).Append(':').Append(e.Status).Append(':').Append(e.Error);
                return sb.ToString();
            }

            AppendToken(sb, s.State);
            if (s.Entries != null)
            {
                foreach (var e in s.Entries)
                {
                    sb.Append(e.Seq).Append(';');
                    AppendToken(sb, e.Status);
                    AppendToken(sb, e.Error);
                }
            }
            return sb.ToString();
        }

        public static string ComputeEntryAuthHmac(JournalSession s) { return RecoverySecurity.HmacSha256Hex(CanonicalImmutable(s)); }
        public static string ComputeSessionHmac(JournalSession s) { return RecoverySecurity.HmacSha256Hex(CanonicalFullState(s)); }

        public JournalSessionHandle BeginSession(string sessionId, string userSid, string manifestId = null)
        {
            SessionPath(sessionId);
            FileStream lk = AcquireLock();
            try
            {
                var s = new JournalSession
                {
                    SchemaVersion = 3,
                    SessionId = sessionId,
                    ManifestId = string.IsNullOrEmpty(manifestId) ? sessionId : manifestId,
                    HostId = HostIdentity.HostId,
                    UserSid = string.IsNullOrEmpty(userSid) ? HostIdentity.UserSid : userSid,
                    CreatedUtc = DateTime.UtcNow.ToString("o")
                };
                s.EntryAuthHmac = ComputeEntryAuthHmac(s);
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
            catch (PersistenceException) { return false; }
        }

        public void Save(JournalSession s)
        {
            try
            {
                string dirErr;
                RecoverySecurity.EnsureProtectedDirectory(Dir);
                if (!RecoverySecurity.ValidateDirectorySafe(Dir, out dirErr))
                    throw new PersistenceException(dirErr);
                s.SessionHmac = ComputeSessionHmac(s);
                DurableFile.WriteChecksummed(SessionPath(s.SessionId), Js.Serialize(s));
            }
            catch (PersistenceException) { throw; }
            catch (Exception ex) { throw new PersistenceException("Could not persist recovery journal: " + ex.Message, ex); }
        }

        public JournalSession Load(string sessionId)
        {
            string dirErr;
            if (!RecoverySecurity.ValidateDirectorySafe(Dir, out dirErr))
                throw new PersistenceException("Recovery journal directory failed security verification: " + dirErr);

            bool usedBackup;
            string payload = DurableFile.ReadValidated(SessionPath(sessionId), out usedBackup);
            if (payload == null) throw new PersistenceException("Recovery journal not found for session " + sessionId);
            JournalSession s;
            try { s = Js.Deserialize<JournalSession>(payload); }
            catch (Exception ex) { throw new PersistenceException("Recovery journal is unreadable: " + ex.Message, ex); }

            if (s == null || (s.SchemaVersion != 2 && s.SchemaVersion != 3) || !string.Equals(s.SessionId, sessionId, StringComparison.Ordinal) ||
                string.IsNullOrEmpty(s.ManifestId) || s.Entries == null)
                throw new PersistenceException("Recovery journal failed schema v2/v3 validation.");

            if (!string.Equals(s.HostId, HostIdentity.HostId, StringComparison.Ordinal))
                throw new PersistenceException("Recovery journal belongs to a different Windows installation.");
            string curSid = HostIdentity.UserSid;
            if (string.IsNullOrEmpty(curSid) || !string.Equals(s.UserSid, curSid, StringComparison.Ordinal))
                throw new PersistenceException("Recovery journal belongs to a different Windows user account (" + s.UserSid + ").");

            DateTime created;
            if (!DateTime.TryParse(s.CreatedUtc ?? "", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out created))
                throw new PersistenceException("Recovery journal is missing a valid creation timestamp.");

            string expectedEntryHmac = ComputeEntryAuthHmac(s);
            if (!RecoverySecurity.ConstantTimeEquals(expectedEntryHmac, s.EntryAuthHmac ?? ""))
                throw new PersistenceException("Recovery journal authorization HMAC mismatch — entries may have been altered.");
            string expectedSessionHmac = ComputeSessionHmac(s);
            if (!RecoverySecurity.ConstantTimeEquals(expectedSessionHmac, s.SessionHmac ?? ""))
                throw new PersistenceException("Recovery journal state HMAC mismatch — metadata may have been tampered with.");

            var seenSeq = new HashSet<int>();
            foreach (var e in s.Entries)
            {
                if (!seenSeq.Add(e.Seq) || e.Seq <= 0)
                    throw new PersistenceException("Recovery journal contains invalid or duplicate sequence numbers.");
                string policyErr;
                if (!RecoveryPolicy.ValidateEntry(e, out policyErr))
                    throw new PersistenceException(policyErr);
            }
            return s;
        }

        public List<string> ListSessionIds()
        {
            var ids = new List<string>();
            if (!Directory.Exists(Dir)) return ids;
            string dirErr;
            if (!RecoverySecurity.ValidateDirectorySafe(Dir, out dirErr)) return ids;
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

        // Reverse-order restoration of every validated, authorized journal entry. Never overwrites a value modified
        // outside EVE (reported as Conflict). Sets RolledBack ONLY when every entry is restored and read back cleanly.
        public static RollbackReport Run(JournalSessionHandle handle, ISystemMutator inner)
        {
            var rep = new RollbackReport { SessionId = handle.Session.SessionId };
            var entries = handle.Session.Entries.OrderByDescending(e => e.Seq).ToList();
            foreach (var e in entries)
            {
                if (e.Status == "RolledBack" || e.Status == "NotApplied") continue;
                string policyErr;
                if (!RecoveryPolicy.ValidateEntry(e, out policyErr))
                {
                    e.Status = "RollbackFailed";
                    e.Error = policyErr;
                    rep.Failed++;
                    rep.Messages.Add(policyErr);
                    continue;
                }

                string next;
                try { next = RestoreEntry(e, inner); }
                catch (Exception ex) { e.Error = ex.Message; next = "RollbackFailed"; }
                e.Status = next;
                if (next == "RolledBack") rep.Restored++;
                else if (next == "NotApplied") rep.NotApplied++;
                else if (next == "Conflict") { rep.Conflicts++; rep.Messages.Add(Describe(e) + ": " + e.Error); }
                else { rep.Failed++; rep.Messages.Add(Describe(e) + ": " + e.Error); }
                try { handle.Persist(); } catch { }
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
            if (e.OpKind == "PowerPlan") return "Power plan";
            if (e.OpKind == "NvapiDrs") return "NVIDIA DRS (" + e.SubKey + ")";
            if (e.OpKind == "NvapiAppDrs") return "NVIDIA App Profile (" + e.ValueName + " " + e.SubKey + ")";
            if (e.OpKind == "ObsConfig") return "OBS Studio (" + e.ValueName + ")";
            return e.Hive + "\\" + e.SubKey + "\\" + e.ValueName;
        }

        static bool TryParseDrsSettingId(string hex, out uint id)
        {
            id = 0;
            if (string.IsNullOrWhiteSpace(hex)) return false;
            string s = hex.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
            return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id);
        }

        static string RestoreEntry(JournalEntry e, ISystemMutator inner)
        {
            if (e.OpKind == "NvapiDrs")
            {
                var drs = inner as INvidiaDrsMutator;
                if (drs == null) { e.Error = "NVAPI DRS mutator is unavailable for restoration."; return "RollbackFailed"; }
                uint settingId;
                if (!TryParseDrsSettingId(e.SubKey, out settingId)) { e.Error = "Invalid NVAPI DRS setting ID: " + e.SubKey; return "RollbackFailed"; }
                uint prevV = uint.Parse(e.PreviousPlanGuid, CultureInfo.InvariantCulture);
                uint newV = uint.Parse(e.NewPlanGuid, CultureInfo.InvariantCulture);
                uint curDrs;
                if (!drs.TryGetGlobalSetting(settingId, out curDrs)) { e.Error = "Cannot read current NVIDIA DRS setting " + e.SubKey + "."; return "RollbackFailed"; }
                if (curDrs == prevV) return e.Status == "Pending" ? "NotApplied" : "RolledBack";
                if (curDrs != newV) { e.Error = "NVIDIA DRS setting " + e.SubKey + " was changed outside EVE; not overwritten."; return "Conflict"; }
                string err;
                if (!drs.SetGlobalSetting(settingId, prevV, false, out err)) { e.Error = "Could not restore NVIDIA DRS setting " + e.SubKey + ": " + err; return "RollbackFailed"; }
                uint afterDrs;
                if (!drs.TryGetGlobalSetting(settingId, out afterDrs) || afterDrs != prevV) { e.Error = "NVIDIA DRS readback did not match original value."; return "RollbackFailed"; }
                return "RolledBack";
            }

            if (e.OpKind == "NvapiAppDrs")
            {
                var drs = inner as INvidiaDrsMutator;
                if (drs == null) { e.Error = "NVAPI DRS mutator unavailable for per-app restoration."; return "RollbackFailed"; }
                uint settingId;
                if (!TryParseDrsSettingId(e.SubKey, out settingId)) { e.Error = "Invalid NVAPI per-app setting ID: " + e.SubKey; return "RollbackFailed"; }
                uint newV = uint.Parse(e.NewPlanGuid, CultureInfo.InvariantCulture);
                uint prevV = e.ExistedBefore ? uint.Parse(e.PreviousPlanGuid, CultureInfo.InvariantCulture) : 0u;
                bool curEx; uint curVal;
                if (!drs.TryGetAppSetting(e.ValueName, settingId, out curEx, out curVal)) { e.Error = "Cannot read current NVIDIA per-app setting for " + e.ValueName; return "RollbackFailed"; }
                bool atOrig = e.ExistedBefore ? (curEx && curVal == prevV) : !curEx;
                if (atOrig) return e.Status == "Pending" ? "NotApplied" : "RolledBack";
                if (!curEx || curVal != newV) { e.Error = "NVIDIA per-app setting for " + e.ValueName + " was modified outside EVE; not overwritten."; return "Conflict"; }
                string err;
                bool ok = e.ExistedBefore
                    ? drs.SetAppSetting(e.ValueName, settingId, prevV, false, out err)
                    : drs.DeleteAppSetting(e.ValueName, settingId, false, out err);
                if (!ok) { e.Error = "Could not restore NVIDIA per-app setting: " + err; return "RollbackFailed"; }
                bool afterEx; uint afterVal;
                if (!drs.TryGetAppSetting(e.ValueName, settingId, out afterEx, out afterVal)) return "RollbackFailed";
                bool appRestored = e.ExistedBefore ? (afterEx && afterVal == prevV) : !afterEx;
                if (!appRestored) { e.Error = "NVIDIA per-app readback did not match original state."; return "RollbackFailed"; }
                return "RolledBack";
            }

            if (e.OpKind == "ObsConfig")
            {
                var cfg = inner as IAppConfigMutator;
                if (cfg == null) { e.Error = "OBS config mutator unavailable for restoration."; return "RollbackFailed"; }
                string curVal;
                if (!cfg.TryReadObsKey(e.SubKey, e.ValueName, out curVal)) { e.Error = "Cannot read current OBS key: " + e.ValueName; return "RollbackFailed"; }
                if (string.Equals(curVal, e.OriginalEncoded, StringComparison.Ordinal)) return e.Status == "Pending" ? "NotApplied" : "RolledBack";
                if (!string.Equals(curVal, e.NewEncoded, StringComparison.Ordinal)) { e.Error = "OBS key " + e.ValueName + " was changed outside EVE; not overwritten."; return "Conflict"; }
                string err;
                if (!cfg.WriteObsKey(e.SubKey, e.ValueName, e.OriginalEncoded, false, out err)) { e.Error = "Could not restore OBS key: " + err; return "RollbackFailed"; }
                string afterVal;
                if (!cfg.TryReadObsKey(e.SubKey, e.ValueName, out afterVal) || !string.Equals(afterVal, e.OriginalEncoded, StringComparison.Ordinal))
                { e.Error = "OBS config readback did not match original value."; return "RollbackFailed"; }
                return "RolledBack";
            }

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

    // Wraps the real mutator. Every modification is authorized and recorded in the HMAC-signed write-ahead
    // journal BEFORE touching OS state, so an interruption halfway through never loses recovery data.
    public class JournalingMutator : ISystemMutator, INvidiaDrsMutator, IAppConfigMutator
    {
        public ISystemMutator Inner { get; private set; }
        public JournalSessionHandle Active { get; set; }
        public string CurrentRuleId { get; set; }

        public JournalingMutator(ISystemMutator inner) { Inner = inner; }

        public bool IsElevated { get { return Inner.IsElevated; } }
        public bool IsSimulationOnly { get { return Inner.IsSimulationOnly; } }
        public bool TryReadRegistry(RegistryHive h, string sk, string vn, out object v, out RegistryValueKind k) { return Inner.TryReadRegistry(h, sk, vn, out v, out k); }
        public string GetActivePowerPlanGuid() { return Inner.GetActivePowerPlanGuid(); }

        public bool TryGetGlobalPowerMode(out int mode)
        {
            mode = -1;
            var drs = Inner as INvidiaDrsMutator;
            return drs != null && drs.TryGetGlobalPowerMode(out mode);
        }

        public bool SetGlobalPowerMode(int mode, bool dryRun, out string error)
        {
            return SetGlobalSetting(NvidiaDrsApi.PREFERRED_PSTATE_ID, unchecked((uint)mode), dryRun, out error);
        }

        public bool TryGetGlobalSetting(uint settingId, out uint value)
        {
            value = 0;
            var drs = Inner as INvidiaDrsMutator;
            return drs != null && drs.TryGetGlobalSetting(settingId, out value);
        }

        public bool SetGlobalSetting(uint settingId, uint value, bool dryRun, out string error)
        {
            var drs = Inner as INvidiaDrsMutator;
            if (drs == null) { error = "NVAPI DRS mutator unavailable on this provider."; return false; }
            if (dryRun) return drs.SetGlobalSetting(settingId, value, true, out error);
            var session = RequireSession();
            uint prev;
            if (!drs.TryGetGlobalSetting(settingId, out prev))
            {
                error = string.Format("Cannot determine original NVIDIA DRS setting 0x{0:X8}; refusing unjournaled write.", settingId);
                return false;
            }
            if (prev == value) { error = ""; return true; }
            var entry = new JournalEntry
            {
                RuleId = CurrentRuleId ?? "",
                OpKind = "NvapiDrs",
                SubKey = string.Format("0x{0:X8}", settingId),
                PreviousPlanGuid = prev.ToString(CultureInfo.InvariantCulture),
                NewPlanGuid = value.ToString(CultureInfo.InvariantCulture)
            };
            session.Append(entry);
            bool ok;
            try { ok = drs.SetGlobalSetting(settingId, value, false, out error); }
            catch
            {
                uint cur;
                entry.Status = (drs.TryGetGlobalSetting(settingId, out cur) && cur == prev) ? "NotApplied" : "Applied";
                try { session.Persist(); } catch { }
                throw;
            }
            if (!ok)
            {
                uint cur;
                entry.Status = (drs.TryGetGlobalSetting(settingId, out cur) && cur == prev) ? "NotApplied" : "Applied";
                try { session.Persist(); } catch { }
                return false;
            }
            FinishApplied(session, entry);
            return true;
        }

        public bool TryGetAppSetting(string appExeName, uint settingId, out bool existed, out uint value)
        {
            existed = false; value = 0;
            var drs = Inner as INvidiaDrsMutator;
            return drs != null && drs.TryGetAppSetting(appExeName, settingId, out existed, out value);
        }

        public bool SetAppSetting(string appExeName, uint settingId, uint value, bool dryRun, out string error)
        {
            var drs = Inner as INvidiaDrsMutator;
            if (drs == null) { error = "NVAPI DRS mutator unavailable on this provider."; return false; }
            if (dryRun) return drs.SetAppSetting(appExeName, settingId, value, true, out error);
            var session = RequireSession();
            bool existed; uint prev;
            if (!drs.TryGetAppSetting(appExeName, settingId, out existed, out prev))
            {
                error = "Cannot inspect original NVIDIA per-app profile for " + appExeName + "; refusing unjournaled write.";
                return false;
            }
            if (existed && prev == value) { error = ""; return true; }
            var entry = new JournalEntry
            {
                RuleId = CurrentRuleId ?? "",
                OpKind = "NvapiAppDrs",
                SubKey = string.Format("0x{0:X8}", settingId),
                ValueName = appExeName,
                ExistedBefore = existed,
                PreviousPlanGuid = existed ? prev.ToString(CultureInfo.InvariantCulture) : "",
                NewPlanGuid = value.ToString(CultureInfo.InvariantCulture)
            };
            session.Append(entry);
            bool ok;
            try { ok = drs.SetAppSetting(appExeName, settingId, value, false, out error); }
            catch
            {
                bool curEx; uint curVal;
                bool unchanged = drs.TryGetAppSetting(appExeName, settingId, out curEx, out curVal) && (existed ? (curEx && curVal == prev) : !curEx);
                entry.Status = unchanged ? "NotApplied" : "Applied";
                try { session.Persist(); } catch { }
                throw;
            }
            if (!ok)
            {
                bool curEx; uint curVal;
                bool unchanged = drs.TryGetAppSetting(appExeName, settingId, out curEx, out curVal) && (existed ? (curEx && curVal == prev) : !curEx);
                entry.Status = unchanged ? "NotApplied" : "Applied";
                try { session.Persist(); } catch { }
                return false;
            }
            FinishApplied(session, entry);
            return true;
        }

        public bool DeleteAppSetting(string appExeName, uint settingId, bool dryRun, out string error)
        {
            var drs = Inner as INvidiaDrsMutator;
            if (drs == null) { error = "NVAPI DRS mutator unavailable."; return false; }
            return drs.DeleteAppSetting(appExeName, settingId, dryRun, out error);
        }

        public bool TryReadObsKey(string filePath, string key, out string value)
        {
            value = "";
            var cfg = Inner as IAppConfigMutator;
            return cfg != null && cfg.TryReadObsKey(filePath, key, out value);
        }

        public bool WriteObsKey(string filePath, string key, string value, bool dryRun, out string error)
        {
            var cfg = Inner as IAppConfigMutator;
            if (cfg == null) { error = "OBS config mutator unavailable on this provider."; return false; }
            if (dryRun) return cfg.WriteObsKey(filePath, key, value, true, out error);
            var session = RequireSession();
            string prev;
            if (!cfg.TryReadObsKey(filePath, key, out prev))
            {
                error = "Cannot read original OBS key " + key + "; refusing unjournaled write.";
                return false;
            }
            if (string.Equals(prev, value, StringComparison.Ordinal)) { error = ""; return true; }
            var entry = new JournalEntry
            {
                RuleId = CurrentRuleId ?? "",
                OpKind = "ObsConfig",
                SubKey = filePath,
                ValueName = key,
                ExistedBefore = true,
                OriginalKind = "String",
                OriginalEncoded = prev,
                NewKind = "String",
                NewEncoded = value ?? ""
            };
            session.Append(entry);
            bool ok;
            try { ok = cfg.WriteObsKey(filePath, key, value, false, out error); }
            catch
            {
                string cur;
                entry.Status = (cfg.TryReadObsKey(filePath, key, out cur) && string.Equals(cur, prev, StringComparison.Ordinal)) ? "NotApplied" : "Applied";
                try { session.Persist(); } catch { }
                throw;
            }
            if (!ok)
            {
                string cur;
                entry.Status = (cfg.TryReadObsKey(filePath, key, out cur) && string.Equals(cur, prev, StringComparison.Ordinal)) ? "NotApplied" : "Applied";
                try { session.Persist(); } catch { }
                return false;
            }
            FinishApplied(session, entry);
            return true;
        }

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
            session.Append(entry);                       // policy-validated + HMAC-signed BEFORE OS mutation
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
                return Inner.DeleteRegistry(h, sk, vn, false); // nothing exists: no-op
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
                error = ""; return true;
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
            session.Persist();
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
                entry.Status = unchanged ? "NotApplied" : "Applied";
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
