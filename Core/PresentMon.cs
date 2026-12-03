using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Eve.Core
{
    public class PresentMonWorkloadMonitor : IWorkloadMonitor
    {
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

            // Search PATH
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
                var session = AnalyzePresentMonCsv(csv, processName, context, qualityContext);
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

        // Supports PresentMon v1 (MsBetweenPresents) and v2 (FrameTime / GPUBusy / MsGPUBusy) CSV schemas.
        public static WorkloadCaptureSession AnalyzePresentMonCsv(string csvText, string processName, SystemCapabilities context, string qualityContext)
        {
            var session = new WorkloadCaptureSession
            {
                SessionId = "wk-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 4),
                ProcessName = processName ?? "Unknown",
                QualityContext = string.IsNullOrWhiteSpace(qualityContext) ? "Unlabeled" : qualityContext,
                CapturedAtUtc = DateTime.UtcNow
            };

            if (context != null)
            {
                var prim = context.Displays.FirstOrDefault(d => d.IsPrimary) ?? context.Displays.FirstOrDefault();
                if (prim != null)
                {
                    session.Resolution = prim.Width + "x" + prim.Height;
                    session.RefreshHz = prim.RefreshHz;
                }
                if (context.PrimaryGpu != null)
                {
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

            string[] headers = lines[0].Split(',').Select(h => h.Trim()).ToArray();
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
            double firstTime = -1, lastTime = -1;

            for (int i = 1; i < lines.Length; i++)
            {
                string[] cols = lines[i].Split(',');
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

            // Confounding-factor detection
            if (session.SampleCount < 300 || session.DurationSeconds < 10.0)
                session.ConfoundingFactors.Add(string.Format("InsufficientSamples ({0} frames / {1:0.0}s — minimum 300 frames & 10s recommended)", session.SampleCount, session.DurationSeconds));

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

            session.IsValidForComparison = session.SampleCount >= 300 && session.DurationSeconds >= 10.0 && !session.ConfoundingFactors.Any(c => c.StartsWith("ShaderCompilationLikely"));
            return session;
        }

        public static WorkloadComparison CompareSessions(WorkloadCaptureSession baseline, WorkloadCaptureSession followup)
        {
            var cmp = new WorkloadComparison
            {
                BaselineSessionId = baseline != null ? baseline.SessionId : "",
                FollowUpSessionId = followup != null ? followup.SessionId : ""
            };

            if (baseline == null || followup == null)
            {
                cmp.Verdict = VerificationOutcome.InsufficientEvidence;
                cmp.Summary = "Both a baseline and follow-up workload capture are required for empirical verification.";
                return cmp;
            }

            if (!string.Equals(baseline.ProcessName, followup.ProcessName, StringComparison.OrdinalIgnoreCase))
                cmp.IncomparabilityReasons.Add("Different applications (" + baseline.ProcessName + " vs " + followup.ProcessName + ")");
            if (!string.Equals(baseline.Resolution, followup.Resolution, StringComparison.OrdinalIgnoreCase))
                cmp.IncomparabilityReasons.Add("Different rendering resolutions (" + baseline.Resolution + " vs " + followup.Resolution + ")");
            if (!string.Equals(baseline.QualityContext, followup.QualityContext, StringComparison.OrdinalIgnoreCase))
                cmp.IncomparabilityReasons.Add("Different graphics quality contexts (" + baseline.QualityContext + " vs " + followup.QualityContext + ")");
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

            cmp.AvgFpsDeltaPct = Math.Round(((followup.AvgFps - baseline.AvgFps) / Math.Max(0.1, baseline.AvgFps)) * 100.0, 2);
            cmp.Low1PctFpsDeltaPct = Math.Round(((followup.Low1PctFps - baseline.Low1PctFps) / Math.Max(0.1, baseline.Low1PctFps)) * 100.0, 2);
            cmp.Low01PctFpsDeltaPct = Math.Round(((followup.Low01PctFps - baseline.Low01PctFps) / Math.Max(0.1, baseline.Low01PctFps)) * 100.0, 2);
            cmp.P99MsDelta = Math.Round(followup.P99Ms - baseline.P99Ms, 3);

            if (cmp.AvgFpsDeltaPct <= -3.0 || cmp.Low1PctFpsDeltaPct <= -3.0)
            {
                cmp.Verdict = VerificationOutcome.RegressionDetected;
                cmp.Summary = string.Format("Regression detected: Avg {0:+0.0;-0.0}% · 1% Low {1:+0.0;-0.0}%", cmp.AvgFpsDeltaPct, cmp.Low1PctFpsDeltaPct);
            }
            else if (cmp.AvgFpsDeltaPct >= 3.0 || cmp.Low1PctFpsDeltaPct >= 3.0)
            {
                cmp.Verdict = VerificationOutcome.ImprovementVerified;
                cmp.Summary = string.Format("Measured improvement: Avg {0:+0.0;-0.0}% · 1% Low {1:+0.0;-0.0}%", cmp.AvgFpsDeltaPct, cmp.Low1PctFpsDeltaPct);
            }
            else
            {
                cmp.Verdict = VerificationOutcome.NoMeaningfulDifference;
                cmp.Summary = string.Format("No meaningful difference (within +/-3%): Avg {0:+0.0;-0.0}% · 1% Low {1:+0.0;-0.0}%", cmp.AvgFpsDeltaPct, cmp.Low1PctFpsDeltaPct);
            }
            return cmp;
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
    }
}
