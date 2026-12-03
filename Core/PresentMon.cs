using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Eve.Core
{
    public class PresentMonWorkloadMonitor : IWorkloadMonitor
    {
        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        public string BinaryPath { get; private set; }
        public bool IsAvailable { get { return !string.IsNullOrEmpty(BinaryPath) && File.Exists(BinaryPath); } }

        public PresentMonWorkloadMonitor(string customBinaryPath = null)
        {
            BinaryPath = !string.IsNullOrEmpty(customBinaryPath) && File.Exists(customBinaryPath)
                ? customBinaryPath
                : DiscoverPresentMonBinary();
        }

        public static string DiscoverPresentMonBinary()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new List<string>
            {
                Path.Combine(baseDir, "tools", "PresentMon.exe"),
                Path.Combine(baseDir, "tools", "PresentMon_x64.exe"),
                @"C:\Program Files\NVIDIA Corporation\FrameViewSDK\bin\PresentMon_x64.exe",
                @"C:\Program Files\Intel\PresentMon\PresentMon.exe",
                @"C:\Program Files\Intel\PresentMon\PresentMon-2.0.0-x64.exe"
            };

            foreach (string c in candidates)
                if (File.Exists(c)) return c;

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    foreach (string name in new[] { "PresentMon.exe", "PresentMon_x64.exe" })
                    {
                        string p = Path.Combine(dir.Trim(), name);
                        if (File.Exists(p)) return p;
                    }
                }
                catch { }
            }
            return null;
        }

        static string TryGetProcessWindowResolution(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return null;
            string stem = Path.GetFileNameWithoutExtension(processName);
            try
            {
                foreach (var p in Process.GetProcessesByName(stem))
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                        {
                            RECT r;
                            if (GetClientRect(p.MainWindowHandle, out r))
                            {
                                int w = r.Right - r.Left;
                                int h = r.Bottom - r.Top;
                                if (w >= 640 && h >= 480) return w + "x" + h;
                            }
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            return null;
        }

        // On-demand PresentMon capture (never runs continuously in background)
        public WorkloadCaptureSession CaptureProcess(string processName, int durationSeconds, SystemCapabilities context, string qualityContext, out string error)
        {
            error = "";
            if (!IsAvailable)
            {
                error = "PresentMon binary not found. Place PresentMon.exe in tools\\ or install NVIDIA FrameView / Intel PresentMon.";
                return null;
            }
            if (string.IsNullOrWhiteSpace(processName))
            {
                error = "A target process name (e.g., r5apex.exe or Overwatch.exe) is required.";
                return null;
            }
            if (durationSeconds < 3) durationSeconds = 3;
            if (durationSeconds > 120) durationSeconds = 120;

            string measuredWinRes = TryGetProcessWindowResolution(processName);
            string tempCsv = Path.Combine(Path.GetTempPath(), "eve_pm_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".csv");
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = BinaryPath,
                    Arguments = string.Format("--process_name \"{0}\" --timed {1} --output_file \"{2}\" --no_console_stats --terminate_after_timed",
                        processName, durationSeconds, tempCsv),
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };

                using (var proc = Process.Start(psi))
                {
                    string stderr = proc.StandardError.ReadToEnd();
                    if (!proc.WaitForExit((durationSeconds + 10) * 1000))
                    {
                        try { proc.Kill(); } catch { }
                        error = "PresentMon timed out waiting for capture to complete.";
                        return null;
                    }
                    if (!File.Exists(tempCsv))
                    {
                        error = string.IsNullOrWhiteSpace(stderr)
                            ? "PresentMon did not produce a CSV (ETW capture typically requires Administrator privileges or an active rendering process)."
                            : stderr.Trim();
                        return null;
                    }
                }

                string csv = File.ReadAllText(tempCsv);
                var session = AnalyzePresentMonCsv(csv, processName, context, qualityContext, measuredWinRes);
                session.DataSource = "PresentMon (" + Path.GetFileName(BinaryPath) + ")";
                return session;
            }
            catch (Exception ex)
            {
                error = "PresentMon capture failed: " + ex.Message;
                return null;
            }
            finally
            {
                try { if (File.Exists(tempCsv)) File.Delete(tempCsv); } catch { }
            }
        }

        // RFC-4180 CSV parser supporting quoted fields containing commas
        public static string[] ParseCsvLine(string line)
        {
            var cols = new List<string>();
            if (line == null) return cols.ToArray();
            var sb = new System.Text.StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = !inQuotes;
                }
                else if (c == ',' && !inQuotes)
                {
                    cols.Add(sb.ToString());
                    sb.Length = 0;
                }
                else sb.Append(c);
            }
            cols.Add(sb.ToString());
            return cols.ToArray();
        }

        // Supports PresentMon v1 (MsBetweenPresents) and v2 (FrameTime / GPUBusy / MsGPUBusy) CSV schemas.
        public static WorkloadCaptureSession AnalyzePresentMonCsv(string csvText, string processName, SystemCapabilities context, string qualityContext, string measuredWindowResolution = null)
        {
            var session = new WorkloadCaptureSession
            {
                SessionId = "wk-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 4),
                ProcessName = processName ?? "Unknown",
                QualityContext = string.IsNullOrWhiteSpace(qualityContext) ? "Unlabeled" : qualityContext,
                CapturedAtUtc = DateTime.UtcNow
            };

            if (!string.IsNullOrEmpty(measuredWindowResolution))
            {
                session.Resolution = measuredWindowResolution;
                session.ResolutionSource = "ProcessWindowClientRect";
            }

            if (context != null)
            {
                session.DisplayCount = context.Displays.Count;
                var prim = context.Displays.FirstOrDefault(d => d.IsPrimary) ?? context.Displays.FirstOrDefault();
                if (prim != null)
                {
                    if (session.Resolution == "Unknown")
                    {
                        session.Resolution = prim.Width + "x" + prim.Height;
                        session.ResolutionSource = "PrimaryDisplayFallback (render resolution not directly verified)";
                    }
                    session.RefreshHz = prim.RefreshHz;
                }
                if (context.PrimaryGpu != null)
                {
                    session.GpuDriverVersion = context.PrimaryGpu.DriverVersion ?? "";
                    session.AvgGpuTempC = context.PrimaryGpu.TempC;
                    session.AvgGpuPowerW = context.PrimaryGpu.PowerDrawW;
                    session.AvgGpuUtilPct = context.PrimaryGpu.UtilPct;
                }
                session.AvgCpuUtilPct = context.Cpu.UtilizationPct;
            }

            if (string.IsNullOrWhiteSpace(csvText))
            {
                session.ConfoundingFactors.Add("Empty capture CSV");
                session.IsValidForComparison = false;
                return session;
            }

            string[] lines = csvText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2)
            {
                session.ConfoundingFactors.Add("InsufficientSamples: no frame records present");
                session.IsValidForComparison = false;
                return session;
            }

            string[] headers = ParseCsvLine(lines[0]).Select(h => h.Trim()).ToArray();
            int idxFrameTime = FindCol(headers, "MsBetweenPresents", "FrameTime");
            int idxTimeSec = FindCol(headers, "TimeInSeconds", "CPUStartTime");
            int idxGpuBusy = FindCol(headers, "MsGPUBusy", "GPUBusy");
            int idxApp = FindCol(headers, "Application");

            if (idxFrameTime < 0)
            {
                session.ConfoundingFactors.Add("Unrecognized PresentMon CSV schema (missing MsBetweenPresents/FrameTime)");
                session.IsValidForComparison = false;
                return session;
            }

            var frameTimes = new List<double>();
            var gpuBusyTimes = new List<double>();
            var timeStamps = new List<double>();
            double firstTime = -1, lastTime = -1;

            for (int i = 1; i < lines.Length; i++)
            {
                string[] cols = ParseCsvLine(lines[i]);
                if (cols.Length <= idxFrameTime) continue;
                if (idxApp >= 0 && !string.IsNullOrEmpty(processName) && processName != "Any")
                {
                    string appCol = cols[idxApp].Trim();
                    if (!appCol.Equals(processName, StringComparison.OrdinalIgnoreCase) &&
                        !appCol.Equals(Path.GetFileNameWithoutExtension(processName), StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                double ft;
                if (!double.TryParse(cols[idxFrameTime].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out ft)) continue;
                if (ft <= 0.05 || ft > 5000.0) continue; // Filter invalid 0ms or multi-second alt-tab pauses
                frameTimes.Add(ft);

                if (idxTimeSec >= 0 && idxTimeSec < cols.Length)
                {
                    double t;
                    if (double.TryParse(cols[idxTimeSec].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out t))
                    {
                        if (firstTime < 0) firstTime = t;
                        lastTime = t;
                        timeStamps.Add(t - firstTime);
                    }
                }

                if (idxGpuBusy >= 0 && idxGpuBusy < cols.Length)
                {
                    double gb;
                    if (double.TryParse(cols[idxGpuBusy].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out gb) && gb > 0 && gb < 5000.0)
                        gpuBusyTimes.Add(gb);
                }
            }

            session.SampleCount = frameTimes.Count;
            if (frameTimes.Count == 0)
            {
                session.ConfoundingFactors.Add("InsufficientSamples: 0 valid frames captured");
                session.IsValidForComparison = false;
                return session;
            }

            session.DurationSeconds = (firstTime >= 0 && lastTime > firstTime)
                ? Math.Round(lastTime - firstTime, 2)
                : Math.Round(frameTimes.Sum() / 1000.0, 2);

            double avgFt = frameTimes.Average();
            session.AvgFrameTimeMs = Math.Round(avgFt, 3);
            session.AvgFps = Math.Round(1000.0 / avgFt, 1);

            // Compute 1-second FPS block means (for autocorrelation-robust Welch t comparisons)
            if (timeStamps.Count == frameTimes.Count)
            {
                var blockBuckets = new Dictionary<int, List<double>>();
                for (int i = 0; i < frameTimes.Count; i++)
                {
                    int secIdx = (int)Math.Floor(timeStamps[i]);
                    List<double> b;
                    if (!blockBuckets.TryGetValue(secIdx, out b)) { b = new List<double>(); blockBuckets[secIdx] = b; }
                    b.Add(frameTimes[i]);
                }
                foreach (var kv in blockBuckets.OrderBy(k => k.Key))
                    if (kv.Value.Count >= 5) session.BlockMeanFps.Add(Math.Round(1000.0 / kv.Value.Average(), 2));
            }

            // Standard deviation & stall counts
            double variance = frameTimes.Select(x => (x - avgFt) * (x - avgFt)).Average();
            session.FrameTimeStdDevMs = Math.Round(Math.Sqrt(variance), 3);
            session.StallCount33Ms = frameTimes.Count(x => x > 33.33);
            session.SevereStallCount50Ms = frameTimes.Count(x => x > 50.0);

            // Percentiles (sorted ascending: P99 = 99th percentile worst frame time -> 1% low FPS)
            var sorted = new List<double>(frameTimes);
            sorted.Sort();
            session.P50Ms = Math.Round(Percentile(sorted, 0.50), 3);
            session.P95Ms = Math.Round(Percentile(sorted, 0.95), 3);
            session.P99Ms = Math.Round(Percentile(sorted, 0.99), 3);
            session.P999Ms = Math.Round(Percentile(sorted, 0.999), 3);

            session.Low1PctFps = Math.Round(1000.0 / Math.Max(0.1, session.P99Ms), 1);
            session.Low01PctFps = Math.Round(1000.0 / Math.Max(0.1, session.P999Ms), 1);

            int worst1Count = Math.Max(1, (int)Math.Ceiling(sorted.Count * 0.01));
            double worst1Avg = sorted.Skip(sorted.Count - worst1Count).Average();
            session.Low1PctAvgFps = Math.Round(1000.0 / Math.Max(0.1, worst1Avg), 1);

            if (gpuBusyTimes.Count > 0)
            {
                double avgGb = gpuBusyTimes.Average();
                session.AvgGpuBusyMs = Math.Round(avgGb, 3);
                session.GpuBoundPct = Math.Round(Math.Min(100.0, (avgGb / avgFt) * 100.0), 1);
            }

            // Preliminary / confounding-factor rigor
            session.Low01PctPreliminary = session.SampleCount < 3000;
            if (session.SampleCount < 600 || session.DurationSeconds < 10.0)
                session.ConfoundingFactors.Add(string.Format("InsufficientSamples ({0} frames / {1:0.0}s — minimum 600 frames & 10s required)", session.SampleCount, session.DurationSeconds));

            // Shader compilation heuristic: front-loaded severe stalls in first 15% of session
            int earlyCount = Math.Max(1, (int)(frameTimes.Count * 0.15));
            int earlyStalls = frameTimes.Take(earlyCount).Count(x => x > 50.0);
            int lateStalls = frameTimes.Skip(earlyCount).Count(x => x > 50.0);
            double earlyRate = (double)earlyStalls / earlyCount;
            double lateRate = (frameTimes.Count > earlyCount) ? (double)lateStalls / (frameTimes.Count - earlyCount) : 0;
            if (earlyStalls >= 3 && earlyRate > (lateRate * 3.0 + 0.005))
                session.ConfoundingFactors.Add("ShaderCompilationLikely (front-loaded >50ms stalls in first 15% of capture)");

            if (session.FrameTimeStdDevMs > session.AvgFrameTimeMs * 0.65)
                session.ConfoundingFactors.Add("HighFrameTimeVariance (scene/menu transitions or instability may skew comparison)");

            session.IsValidForComparison = session.SampleCount >= 600 && session.DurationSeconds >= 10.0 && !session.ConfoundingFactors.Any(c => c.StartsWith("ShaderCompilationLikely"));
            return session;
        }

        public static WorkloadComparison CompareSessions(WorkloadCaptureSession baseline, WorkloadCaptureSession followup, string interveningSessionId = null)
        {
            var cmp = new WorkloadComparison
            {
                BaselineSessionId = baseline != null ? baseline.SessionId : "",
                FollowUpSessionId = followup != null ? followup.SessionId : "",
                AttributableToEve = false,
                AttributionNote = string.IsNullOrEmpty(interveningSessionId)
                    ? "No EVE tuning session ran between these captures; any difference reflects gameplay or system variance."
                    : "Observed difference between two gameplay sessions with EVE tuning (" + interveningSessionId + ") in between; uncontrolled map/match variance prevents proving EVE alone caused the delta."
            };

            if (baseline == null || followup == null)
            {
                cmp.Verdict = VerificationOutcome.InsufficientEvidence;
                cmp.Summary = "Both a baseline and follow-up workload capture are required for empirical verification.";
                return cmp;
            }

            if (!string.Equals(baseline.ProcessName, followup.ProcessName, StringComparison.OrdinalIgnoreCase))
                cmp.IncomparabilityReasons.Add("Different applications (" + baseline.ProcessName + " vs " + followup.ProcessName + ")");
            if (string.IsNullOrWhiteSpace(baseline.Resolution) || baseline.Resolution.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(followup.Resolution) || followup.Resolution.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                cmp.IncomparabilityReasons.Add("Resolution was Unknown on one or both captures");
            else if (!string.Equals(baseline.Resolution, followup.Resolution, StringComparison.OrdinalIgnoreCase))
                cmp.IncomparabilityReasons.Add("Different resolutions (" + baseline.Resolution + " vs " + followup.Resolution + ")");
            if (baseline.DisplayCount > 0 && followup.DisplayCount > 0 && baseline.DisplayCount != followup.DisplayCount)
                cmp.IncomparabilityReasons.Add("Display topology count changed (" + baseline.DisplayCount + " -> " + followup.DisplayCount + ")");
            if (baseline.RefreshHz > 0 && followup.RefreshHz > 0 && baseline.RefreshHz != followup.RefreshHz)
                cmp.IncomparabilityReasons.Add("Display refresh rate changed (" + baseline.RefreshHz + " Hz -> " + followup.RefreshHz + " Hz)");
            if (!string.Equals(baseline.QualityContext, followup.QualityContext, StringComparison.OrdinalIgnoreCase))
                cmp.IncomparabilityReasons.Add("Different quality labels (" + baseline.QualityContext + " vs " + followup.QualityContext + ")");
            bool hasBaseDrv = !string.IsNullOrWhiteSpace(baseline.GpuDriverVersion);
            bool hasFolDrv = !string.IsNullOrWhiteSpace(followup.GpuDriverVersion);
            if (hasBaseDrv != hasFolDrv)
                cmp.IncomparabilityReasons.Add("GPU driver version missing on one capture");
            else if (hasBaseDrv && !string.Equals(baseline.GpuDriverVersion, followup.GpuDriverVersion, StringComparison.OrdinalIgnoreCase))
                cmp.IncomparabilityReasons.Add("GPU driver version changed (" + baseline.GpuDriverVersion + " -> " + followup.GpuDriverVersion + ")");
            if (!baseline.IsValidForComparison)
                cmp.IncomparabilityReasons.Add("Baseline capture confounded: " + string.Join("; ", baseline.ConfoundingFactors));
            if (!followup.IsValidForComparison)
                cmp.IncomparabilityReasons.Add("Follow-up capture confounded: " + string.Join("; ", followup.ConfoundingFactors));
            if (baseline.AvgGpuTempC.HasValue && followup.AvgGpuTempC.HasValue && Math.Abs(baseline.AvgGpuTempC.Value - followup.AvgGpuTempC.Value) > 12.0)
                cmp.IncomparabilityReasons.Add("Thermal condition drift >12C between captures");

            if (cmp.IncomparabilityReasons.Count > 0)
            {
                cmp.Verdict = VerificationOutcome.IncomparableWorkload;
                cmp.Summary = "Captures are not directly comparable: " + string.Join("; ", cmp.IncomparabilityReasons);
                return cmp;
            }
            if (double.IsNaN(baseline.AvgFps) || double.IsNaN(followup.AvgFps) || baseline.AvgFps <= 0 || followup.AvgFps <= 0 ||
                double.IsNaN(baseline.Low1PctFps) || double.IsNaN(followup.Low1PctFps) || baseline.Low1PctFps <= 0 || followup.Low1PctFps <= 0)
            {
                cmp.Verdict = VerificationOutcome.InsufficientEvidence;
                cmp.Summary = "Baseline or follow-up FPS metrics were non-positive or invalid.";
                return cmp;
            }

            cmp.AvgFpsDeltaPct = Math.Round(((followup.AvgFps - baseline.AvgFps) / Math.Max(0.1, baseline.AvgFps)) * 100.0, 2);
            cmp.Low1PctFpsDeltaPct = Math.Round(((followup.Low1PctFps - baseline.Low1PctFps) / Math.Max(0.1, baseline.Low1PctFps)) * 100.0, 2);
            cmp.Low01PctFpsDeltaPct = Math.Round(((followup.Low01PctFps - baseline.Low01PctFps) / Math.Max(0.1, baseline.Low01PctFps)) * 100.0, 2);
            cmp.P99MsDelta = Math.Round(followup.P99Ms - baseline.P99Ms, 3);

            // Welch t over 1-second FPS block means
            cmp.TStatistic = ComputeWelchT(baseline.BlockMeanFps, followup.BlockMeanFps);
            bool statSignificant = Math.Abs(cmp.TStatistic) >= 2.1;
            cmp.Confidence = statSignificant && baseline.SampleCount >= 1800 && followup.SampleCount >= 1800 ? "High"
                           : (statSignificant ? "Moderate" : "Low");

            if (baseline.ResolutionSource != "ProcessWindowClientRect" || followup.ResolutionSource != "ProcessWindowClientRect")
                cmp.Limitations.Add("Render resolution inferred from display/window dimensions; in-game render scale was not directly read.");
            if (baseline.Low01PctPreliminary || followup.Low01PctPreliminary)
                cmp.Limitations.Add("0.1% low FPS is preliminary (<3000 frames captured).");
            if (baseline.QualityContext == "Unlabeled" || followup.QualityContext == "Unlabeled")
                cmp.Limitations.Add("Graphics quality settings were unlabeled.");

            if (cmp.AvgFpsDeltaPct <= -3.0 || cmp.Low1PctFpsDeltaPct <= -3.0)
            {
                cmp.Verdict = VerificationOutcome.RegressionDetected;
                cmp.Summary = string.Format("Observed regression ({0} confidence): Avg {1:+0.0;-0.0}% · 1% Low {2:+0.0;-0.0}%", cmp.Confidence, cmp.AvgFpsDeltaPct, cmp.Low1PctFpsDeltaPct);
            }
            else if (cmp.AvgFpsDeltaPct >= 3.0 || cmp.Low1PctFpsDeltaPct >= 3.0)
            {
                cmp.Verdict = VerificationOutcome.ImprovementVerified;
                cmp.Summary = string.Format("Observed improvement ({0} confidence): Avg {1:+0.0;-0.0}% · 1% Low {2:+0.0;-0.0}%", cmp.Confidence, cmp.AvgFpsDeltaPct, cmp.Low1PctFpsDeltaPct);
            }
            else
            {
                cmp.Verdict = VerificationOutcome.NoMeaningfulDifference;
                cmp.Summary = string.Format("No meaningful difference (within +/-3%): Avg {0:+0.0;-0.0}% · 1% Low {1:+0.0;-0.0}%", cmp.AvgFpsDeltaPct, cmp.Low1PctFpsDeltaPct);
            }
            return cmp;
        }

        static double ComputeWelchT(List<double> a, List<double> b)
        {
            if (a == null || b == null || a.Count < 4 || b.Count < 4) return 0;
            double ma = a.Average(), mb = b.Average();
            double va = a.Sum(x => (x - ma) * (x - ma)) / (a.Count - 1);
            double vb = b.Sum(x => (x - mb) * (x - mb)) / (b.Count - 1);
            double se = Math.Sqrt(va / a.Count + vb / b.Count);
            if (se <= 1e-6) return 0;
            return Math.Round((mb - ma) / se, 2);
        }

        static int FindCol(string[] headers, params string[] names)
        {
            for (int i = 0; i < headers.Length; i++)
                foreach (string n in names)
                    if (headers[i].Equals(n, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        static double Percentile(List<double> sorted, double p)
        {
            if (sorted.Count == 0) return 0;
            double idx = p * (sorted.Count - 1);
            int lo = (int)Math.Floor(idx);
            int hi = (int)Math.Ceiling(idx);
            if (lo == hi) return sorted[lo];
            return sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
        }

        static readonly HashSet<string> NonGameProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "dwm", "explorer", "obs64", "obs32", "chrome", "msedge", "firefox", "brave", "Discord",
            "steam", "steamwebhelper", "EpicGamesLauncher", "RiotClientServices", "EVE", "eve-cli",
            "NVIDIA Overlay", "svchost", "SearchHost", "ShellExperienceHost", "StartMenuExperienceHost"
        };

        public static string FindCandidateGameProcess(SystemCapabilities cap)
        {
            if (cap == null) return null;
            if (cap.PrimaryGpu != null && cap.PrimaryGpu.ActiveGpuProcesses != null)
            {
                var gpu3D = cap.PrimaryGpu.ActiveGpuProcesses
                    .Where(p => p.Util3DPct >= 8.0 && !string.IsNullOrEmpty(p.ProcessName) && !NonGameProcesses.Contains(p.ProcessName))
                    .OrderByDescending(p => p.Util3DPct)
                    .FirstOrDefault();
                if (gpu3D != null) return gpu3D.ProcessName + ".exe";
            }
            if (cap.DiscoveredGameExes != null && cap.RunningProcesses != null)
            {
                var runSet = new HashSet<string>(cap.RunningProcesses, StringComparer.OrdinalIgnoreCase);
                foreach (var g in cap.DiscoveredGameExes)
                {
                    string stem = Path.GetFileNameWithoutExtension(g);
                    if (!string.IsNullOrEmpty(stem) && runSet.Contains(stem)) return Path.GetFileName(g);
                }
            }
            return null;
        }
    }
}
