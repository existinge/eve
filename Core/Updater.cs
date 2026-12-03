using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Web.Script.Serialization;

namespace Eve.Core
{
    public class UpdateCheckResult
    {
        public bool CheckedSuccessfully;
        public bool UpdateAvailable;
        public string CurrentVersion = "3.2.0";
        public string LatestTag = "";
        public string ReleaseUrl = "https://github.com/existinge/eve/releases";
        public string ReleaseSummary = "";
        public string StatusMessage = "";
    }

    // Lightweight, non-intrusive GitHub Releases update checker.
    // Never auto-downloads or executes binaries; opens the official GitHub release page on user click.
    public static class EveUpdater
    {
        const string LatestReleaseApi = "https://api.github.com/repos/existinge/eve/releases/latest";
        public const string ReleasesPageUrl = "https://github.com/existinge/eve/releases";

        public static string GetCurrentVersionString()
        {
            try
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v != null) return string.Format("{0}.{1}.{2}", v.Major, v.Minor, v.Build);
            }
            catch { }
            return "3.2.0";
        }

        public static bool IsNewerVersion(string currentVersion, string candidateTag)
        {
            Version cur, cand;
            string curPre, candPre;
            if (!TryParseSemVer(currentVersion, out cur, out curPre) || !TryParseSemVer(candidateTag, out cand, out candPre))
                return false;
            int cmp = cand.CompareTo(cur);
            if (cmp != 0) return cmp > 0;
            bool curIsPre = !string.IsNullOrEmpty(curPre);
            bool candIsPre = !string.IsNullOrEmpty(candPre);
            if (curIsPre != candIsPre) return curIsPre && !candIsPre; // stable 3.2.0 > 3.2.0-alpha
            if (curIsPre && candIsPre) return string.Compare(candPre, curPre, StringComparison.OrdinalIgnoreCase) > 0;
            return false;
        }

        public static bool TryParseSemVer(string raw, out Version version)
        {
            string pre;
            return TryParseSemVer(raw, out version, out pre);
        }

        public static bool TryParseSemVer(string raw, out Version version, out string preRelease)
        {
            version = null;
            preRelease = "";
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int plus = s.IndexOf('+');
            if (plus > 0) s = s.Substring(0, plus);
            int dash = s.IndexOf('-');
            if (dash > 0)
            {
                preRelease = s.Substring(dash + 1);
                s = s.Substring(0, dash);
            }
            string[] parts = s.Split('.');
            if (parts.Length == 2) s = s + ".0";
            return Version.TryParse(s, out version);
        }

        public static UpdateCheckResult CheckForUpdates(int timeoutMs = 4000)
        {
            string cur = GetCurrentVersionString();
            var res = new UpdateCheckResult { CurrentVersion = cur, ReleaseUrl = ReleasesPageUrl };

            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
                var req = (HttpWebRequest)WebRequest.Create(LatestReleaseApi);
                req.Method = "GET";
                req.UserAgent = "EVE-TrueTuner/" + cur;
                req.Accept = "application/vnd.github+json";
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream()))
                {
                    string body = sr.ReadToEnd();
                    var js = new JavaScriptSerializer();
                    var dict = js.Deserialize<Dictionary<string, object>>(body);
                    if (dict != null)
                    {
                        string tag = dict.ContainsKey("tag_name") && dict["tag_name"] != null ? dict["tag_name"].ToString() : "";
                        string url = dict.ContainsKey("html_url") && dict["html_url"] != null ? dict["html_url"].ToString() : ReleasesPageUrl;
                        string notes = dict.ContainsKey("body") && dict["body"] != null ? dict["body"].ToString() : "";

                        res.CheckedSuccessfully = true;
                        res.LatestTag = tag;
                        res.ReleaseUrl = url;
                        res.ReleaseSummary = notes.Length > 140 ? (notes.Substring(0, 140).Trim() + "...") : notes.Trim();
                        res.UpdateAvailable = IsNewerVersion(cur, tag);
                        res.StatusMessage = res.UpdateAvailable
                            ? string.Format("Update available: {0} (current v{1})", tag, cur)
                            : string.Format("EVE v{0} is up to date", cur);
                        return res;
                    }
                }
            }
            catch (WebException wex)
            {
                var http = wex.Response as HttpWebResponse;
                if (http != null && http.StatusCode == HttpStatusCode.NotFound)
                {
                    res.CheckedSuccessfully = true;
                    res.StatusMessage = string.Format("EVE v{0} is up to date (no GitHub releases published yet)", cur);
                    return res;
                }
                res.StatusMessage = "Could not check for updates right now (offline or GitHub unreachable).";
                return res;
            }
            catch
            {
                res.StatusMessage = "Could not check for updates right now.";
                return res;
            }

            res.StatusMessage = string.Format("EVE v{0} is up to date", cur);
            return res;
        }
    }
}
