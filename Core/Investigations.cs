using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;

namespace Eve.Core
{
    public static class InvestigationEngine
    {
        public static readonly string[] AuthorizedInvestigations = new[]
        {
            "inv.gpu_activity",
            "inv.cooling_efficiency",
            "inv.network_and_peripherals",
            "inv.memory_and_paging"
        };

        public static InvestigationResult Run(string investigationId, SystemIntelligenceModel model, ISystemProbe probe)
        {
            var sw = Stopwatch.StartNew();
            if (string.Equals(investigationId, "inv.gpu_activity", StringComparison.OrdinalIgnoreCase))
                return InvestigateGpuActivity(model, probe, sw);

            if (string.Equals(investigationId, "inv.cooling_efficiency", StringComparison.OrdinalIgnoreCase))
                return InvestigateCoolingEfficiency(model, sw);

            if (string.Equals(investigationId, "inv.network_and_peripherals", StringComparison.OrdinalIgnoreCase))
                return InvestigateNetworkAndPeripherals(model, probe, sw);

            if (string.Equals(investigationId, "inv.memory_and_paging", StringComparison.OrdinalIgnoreCase))
                return InvestigateMemoryAndPaging(model, sw);

            return new InvestigationResult
            {
                InvestigationId = investigationId ?? "unknown",
                Title = "Unknown investigation",
                Completed = false,
                OutcomeKind = InvestigationOutcomeKind.NoSafeImprovementAvailable,
                DurationMs = sw.ElapsedMilliseconds,
                TerminationReason = "Requested investigation identifier is not authorized."
            };
        }

        // Complete Resolution Loop Reference Case: GPU Activity + OBS Encoder/Config Audit
        static InvestigationResult InvestigateGpuActivity(SystemIntelligenceModel model, ISystemProbe probe, Stopwatch sw)
        {
            var res = new InvestigationResult
            {
                InvestigationId = "inv.gpu_activity",
                Title = "Unnecessary graphics activity & encoder investigation",
                UpdatedStages = new List<int> { 3, 5, 8 }
            };

            bool isLive = probe != null && string.Equals(probe.ProviderKind, "Live", StringComparison.OrdinalIgnoreCase);
            var samples = new List<GpuInfo>();
            int targetSamples = isLive ? 3 : 1;

            for (int i = 0; i < targetSamples; i++)
            {
                var snap = (i == 0 && model.Capabilities != null) ? model.Capabilities : (probe != null ? probe.Discover() : model.Capabilities);
                if (snap != null && snap.PrimaryGpu != null)
                {
                    samples.Add(snap.PrimaryGpu);
                    if (i == targetSamples - 1) model.Capabilities = snap;
                }
                if (isLive && i < targetSamples - 1) System.Threading.Thread.Sleep(500);
            }

            res.SamplesCollected = samples.Count;
            if (samples.Count == 0)
            {
                res.Completed = false;
                res.OutcomeKind = InvestigationOutcomeKind.FurtherMeasurementRequired;
                res.DurationMs = sw.ElapsedMilliseconds;
                res.TerminationReason = "No primary graphics telemetry available to investigate.";
                return res;
            }

            var cap = model.Capabilities;
            var latest = samples[samples.Count - 1];
            double avgPower = samples.Where(s => s.PowerDrawW.HasValue).Select(s => s.PowerDrawW.Value).DefaultIfEmpty(0).Average();
            double avgUtil = samples.Where(s => s.UtilPct.HasValue).Select(s => (double)s.UtilPct.Value).DefaultIfEmpty(0).Average();
            double avgEnc = samples.Where(s => s.EncPct.HasValue).Select(s => (double)s.EncPct.Value).DefaultIfEmpty(0).Average();

            res.SupportingEvidence.Add(string.Format("Measured {0:0.0} W average across {1} sample(s) at {2:0}% GPU utilization", avgPower, samples.Count, avgUtil));
            if (!string.IsNullOrEmpty(latest.PState) && latest.PState != "Unknown")
                res.SupportingEvidence.Add(string.Format("GPU power state: {0}{1}", latest.PState, latest.MemClockMHz.HasValue ? (" · Memory clock: " + latest.MemClockMHz.Value + " MHz") : ""));
            if (avgEnc >= 2.0)
                res.SupportingEvidence.Add(string.Format("Video encoder active at {0:0}%", avgEnc));

            // 1. Per-process GPU Engine attribution
            bool obsActive = false;
            var activeProcs = latest.ActiveGpuProcesses ?? new List<GpuProcessActivity>();
            var topProcs = activeProcs.Where(p => p.TotalPct >= 1.5).OrderByDescending(p => p.TotalPct).Take(4).ToList();
            foreach (var p in topProcs)
            {
                res.SupportingEvidence.Add(string.Format("Active GPU process: {0} (3D {1:0.#}% · Enc {2:0.#}% · Dec {3:0.#}%)", p.ProcessName, p.Util3DPct, p.UtilEncodePct, p.UtilDecodePct));
                if (p.ProcessName.Equals("obs64", StringComparison.OrdinalIgnoreCase)) obsActive = true;
                if (p.UtilEncodePct >= 3.0)
                    res.AttributedCauses.Add("Active background video encoding by " + p.ProcessName + " (" + p.UtilEncodePct.ToString("0.#") + "% encode)");
                else if (p.UtilDecodePct >= 3.0)
                    res.AttributedCauses.Add("Active hardware video decode by " + p.ProcessName + " (" + p.UtilDecodePct.ToString("0.#") + "% decode)");
                else if (!p.ProcessName.Equals("dwm", StringComparison.OrdinalIgnoreCase) && p.Util3DPct >= 3.0)
                    res.AttributedCauses.Add("Background 3D rendering by " + p.ProcessName + " (" + p.Util3DPct.ToString("0.#") + "% 3D)");
            }
            if (cap.RunningProcesses.Any(p => p.Equals("obs64", StringComparison.OrdinalIgnoreCase))) obsActive = true;

            // 2. Deep OBS Resolution Loop: don't stop at "obs64 is running" — inspect its actual encoder config & redundancy!
            bool obsAlreadyEfficient = false;
            bool obsNeedsConfigTuning = false;
            string obsTuningAdvice = "";
            if (obsActive && cap.ObsConfig != null && cap.ObsConfig.IsInstalled)
            {
                var obs = cap.ObsConfig;
                res.SupportingEvidence.Add(string.Format("OBS Profile '{0}': Encoder={1}, Preset={2}, RateControl={3}, Lookahead={4}",
                    obs.ProfileName, obs.Encoder, obs.Preset, obs.RateControl, obs.Lookahead.HasValue ? obs.Lookahead.Value.ToString() : "Unknown"));

                bool isX264 = obs.Encoder.IndexOf("x264", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isHeavyPreset = obs.Preset == "P6" || obs.Preset == "P7" || obs.Lookahead == true;
                bool isNvencOrHw = obs.Encoder.IndexOf("nvenc", StringComparison.OrdinalIgnoreCase) >= 0 || obs.Encoder.IndexOf("amf", StringComparison.OrdinalIgnoreCase) >= 0 || obs.Encoder.IndexOf("qsv", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isX264 && !latest.IsIntegrated)
                {
                    obsNeedsConfigTuning = true;
                    obsTuningAdvice = "OBS is using software x264 CPU encoding despite a discrete GPU; switching to hardware NVENC/AMF reduces CPU frame-time contention while preserving recording.";
                    res.AttributedCauses.Add("OBS configured for CPU x264 instead of hardware GPU encoder");
                }
                else if (isHeavyPreset)
                {
                    obsNeedsConfigTuning = true;
                    obsTuningAdvice = string.Format("OBS encoder uses heavy settings (Preset {0}, Lookahead={1}) which increases 3D/CUDA contention; switching to P2/P3 with Lookahead Off preserves quality with lower GPU impact.", obs.Preset, obs.Lookahead);
                    res.AttributedCauses.Add("OBS encoder preset/lookahead causing avoidable 3D/CUDA load");
                }
                else if (isNvencOrHw)
                {
                    obsAlreadyEfficient = true;
                    res.ContradictoryEvidence.Add(string.Format("OBS is already efficiently configured ({0} {1} {2}) — preserving your active capture workflow.", obs.Encoder, obs.Preset, obs.RateControl));
                }
            }

            // 3. Check redundant capture engines (Game DVR or duplicate third-party recorders)
            if (cap.Os.GameDvrEnabled == true && obsActive)
            {
                res.AttributedCauses.Add("Redundant Windows Game DVR background recording enabled alongside OBS");
                res.RecommendedRuleId = "debloat.game_dvr_capture";
                res.NextActionLabel = "Disable redundant Windows Game DVR (keeps OBS intact)";
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
            }
            else if (model.HasFact("media.duplicate_recorders"))
            {
                res.AttributedCauses.Add("Duplicate capture engines running simultaneously (" + model.GetFact("media.active_recorders") + ")");
                res.RecommendedRuleId = "media.duplicate_capture";
                res.NextActionLabel = "Consolidate to one capture engine";
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
            }

            // 4. Multi-monitor high VRAM clock context
            if (cap.Displays.Count > 1 && latest.MemClockMHz.HasValue && latest.MemClockMHz.Value >= 4500)
                res.AttributedCauses.Add(string.Format("Multi-monitor topology ({0} displays) holding VRAM at {1} MHz ({2})", cap.Displays.Count, latest.MemClockMHz.Value, latest.PState));

            if (avgUtil >= 15.0)
                res.ContradictoryEvidence.Add("GPU is actively processing desktop/media work (" + avgUtil.ToString("0") + "% load) rather than idling.");

            // Synthesize bounded resolution outcome
            if (!string.IsNullOrEmpty(res.RecommendedRuleId))
            {
                res.Conclusion = "Redundant capture detected alongside elevated GPU power. Resolve " + res.RecommendedRuleId + " first before altering unrelated GPU settings.";
                res.TerminationReason = "Resolved attribution to a single justified reversible intervention.";
            }
            else if (obsNeedsConfigTuning)
            {
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                res.Conclusion = obsTuningAdvice;
                res.NextActionLabel = "Optimize OBS encoder settings";
                res.TerminationReason = "Identified concrete OBS encoder improvement that preserves recording functionality.";
            }
            else if (obsAlreadyEfficient)
            {
                res.OutcomeKind = InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                res.Conclusion = string.Format("OBS encoder workload is verified efficient ({0} · {1}); current {2:0.0} W reflects active capture + {3} display(s). Note: sustained 3D gaming thermals and frame pacing still require workload measurement.",
                    cap.ObsConfig.Encoder, cap.ObsConfig.Preset, avgPower, cap.Displays.Count);
                res.NextActionLabel = "Encoder verified · 3D load unmeasured";
                res.TerminationReason = "Encoder configuration verified efficient; full graphics optimization remains pending sustained 3D measurement.";
            }
            else if (res.AttributedCauses.Count > 0)
            {
                res.OutcomeKind = InvestigationOutcomeKind.NoSafeImprovementAvailable;
                res.Conclusion = "Attributed to: " + string.Join("; ", res.AttributedCauses) + ".";
                res.NextActionLabel = "Preserve active user apps";
                res.TerminationReason = "Cause identified; EVE preserves active user apps rather than terminating them automatically.";
            }
            else if (avgPower >= 40.0 && avgUtil < 10.0)
            {
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                res.Conclusion = string.Format("True idle power is elevated ({0:0.0} W at {1:0}% load) with no active GPU process. Check NVIDIA/AMD global Power Management Mode (prefer Normal globally, High Performance per-game).", avgPower, avgUtil);
                res.NextActionLabel = "Review global GPU power policy";
                res.TerminationReason = "Isolated to driver global power management mode.";
            }
            else
            {
                res.OutcomeKind = InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                res.Conclusion = string.Format("Graphics power settled to {0:0.0} W at {1:0}% load; no abnormal idle draw confirmed.", avgPower, avgUtil);
                res.TerminationReason = "Power draw normalized during multi-sample verification.";
            }

            model.AddFact("inv.gpu_activity.completed", "Graphics", "true", "Investigation");
            model.AddFact("inv.gpu_activity.outcome", "Graphics", res.OutcomeKind.ToString(), "Investigation");
            model.AddFact("inv.gpu_activity.conclusion", "Graphics", res.Conclusion, "Investigation");
            res.Completed = true;
            res.DurationMs = sw.ElapsedMilliseconds;
            model.Investigations.RemoveAll(x => x.InvestigationId == res.InvestigationId);
            model.Investigations.Add(res);
            return res;
        }

        // Cooling efficiency investigation: refuses to diagnose a cooling problem from light desktop temps!
        static InvestigationResult InvestigateCoolingEfficiency(SystemIntelligenceModel model, Stopwatch sw)
        {
            var res = new InvestigationResult
            {
                InvestigationId = "inv.cooling_efficiency",
                Title = "Cooling efficiency assessment",
                SamplesCollected = 1,
                UpdatedStages = new List<int> { 3, 8 }
            };

            var gpu = model.Capabilities != null ? model.Capabilities.PrimaryGpu : null;
            if (gpu == null || !gpu.TempC.HasValue)
            {
                res.Completed = true;
                res.OutcomeKind = InvestigationOutcomeKind.FurtherMeasurementRequired;
                res.DurationMs = sw.ElapsedMilliseconds;
                res.Conclusion = "Graphics temperature sensor is unavailable on this hardware/provider.";
                res.TerminationReason = "Sensor unsupported; cannot assess cooling without telemetry.";
                model.Investigations.RemoveAll(x => x.InvestigationId == res.InvestigationId);
                model.Investigations.Add(res);
                return res;
            }

            bool underLoad = (gpu.UtilPct.HasValue && gpu.UtilPct.Value >= 70) ||
                             (gpu.PowerDrawW.HasValue && gpu.PowerLimitW.HasValue && gpu.PowerLimitW.Value > 0 && (gpu.PowerDrawW.Value / gpu.PowerLimitW.Value) >= 0.70);

            if (gpu.IsThermallyThrottled == true)
            {
                res.OutcomeKind = InvestigationOutcomeKind.NoSafeImprovementAvailable;
                res.SupportingEvidence.Add(string.Format("Hardware thermal throttling flag active at {0:0.0} C", gpu.TempC.Value));
                res.AttributedCauses.Add("Physical thermal throttling confirmed by GPU telemetry");
                res.Conclusion = "Confirmed physical cooling limitation (thermal throttling active). Improve airflow, clean dust, or service thermal interface material.";
                res.TerminationReason = "Hardware thermal throttling directly confirmed.";
            }
            else if (!underLoad)
            {
                res.OutcomeKind = InvestigationOutcomeKind.FurtherMeasurementRequired;
                res.ContradictoryEvidence.Add(string.Format("Current reading ({0:0.0} C at {1}% utilization) is not a sustained gaming/compute load.", gpu.TempC.Value, gpu.UtilPct.HasValue ? gpu.UtilPct.Value.ToString() : "?"));
                res.Conclusion = "Cannot evaluate cooling efficiency from light desktop load. Run a PresentMon workload capture during a game to measure sustained thermal headroom.";
                res.NextActionLabel = "Capture sustained workload";
                res.TerminationReason = "Insufficient sustained load to draw a cooling conclusion.";
            }
            else if (gpu.TempC.Value >= 83.0)
            {
                res.OutcomeKind = InvestigationOutcomeKind.NoSafeImprovementAvailable;
                res.SupportingEvidence.Add(string.Format("Sustained load temperature reached {0:0.0} C at {1}% utilization", gpu.TempC.Value, gpu.UtilPct.Value));
                res.AttributedCauses.Add("High sustained load temperature reduces boost headroom");
                res.Conclusion = "Sustained load temperature is elevated; inspect case airflow, fan curves, and thermal paste condition.";
                res.TerminationReason = "Elevated sustained load temperature observed.";
            }
            else
            {
                res.OutcomeKind = InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                res.SupportingEvidence.Add(string.Format("Sustained load temperature is {0:0.0} C with no thermal throttling", gpu.TempC.Value));
                res.Conclusion = "Cooling efficiency is healthy under sustained load.";
                res.TerminationReason = "Verified healthy thermal headroom under load.";
            }

            model.AddFact("inv.cooling.completed", "Thermal", "true", "Investigation");
            model.AddFact("inv.cooling.conclusion", "Thermal", res.Conclusion, "Investigation");
            res.Completed = true;
            res.DurationMs = sw.ElapsedMilliseconds;
            model.Investigations.RemoveAll(x => x.InvestigationId == res.InvestigationId);
            model.Investigations.Add(res);
            return res;
        }

        // STAGE 6 (8-layer behavioral investigation): Separates local link / DPC / peripheral overhead from external ISP infrastructure!
        static InvestigationResult InvestigateNetworkAndPeripherals(SystemIntelligenceModel model, ISystemProbe probe, Stopwatch sw)
        {
            var res = new InvestigationResult
            {
                InvestigationId = "inv.network_and_peripherals",
                Title = "Network latency, jitter & DPC behavior investigation",
                UpdatedStages = new List<int> { 2, 6, 8 }
            };

            bool isLive = probe != null && string.Equals(probe.ProviderKind, "Live", StringComparison.OrdinalIgnoreCase);
            var cap = model.Capabilities;

            // Check DPC/Interrupt behavioral telemetry
            var dpcSensor = cap.Sensors.FirstOrDefault(s => s.Key == "sys.dpc_time_pct" && s.IsValid && s.NumericValue.HasValue);
            if (dpcSensor != null)
            {
                res.SupportingEvidence.Add(string.Format("Windows DPC time: {0:0.00}%", dpcSensor.NumericValue.Value));
                if (dpcSensor.NumericValue.Value >= 5.0)
                {
                    res.AttributedCauses.Add("Elevated DPC time (" + dpcSensor.NumericValue.Value.ToString("0.0") + "%) may affect audio stability & frame pacing");
                    model.AddFact("net.dpc_elevated", "Network", dpcSensor.NumericValue.Value.ToString("0.0") + "%", "Investigation");
                }
            }

            // Check peripheral helper suites
            var periphSuites = new[] { "iCUE", "RazerSynapse", "lghub", "ArmouryCrate", "SteelSeriesGG" }
                .Where(k => cap.RunningProcesses.Any(p => p.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            if (periphSuites.Count > 0)
                res.SupportingEvidence.Add("Active peripheral helper suite(s): " + string.Join(", ", periphSuites));

            if (isLive)
            {
                string gwIp = FindDefaultGatewayIp();
                double gwAvg = 0, gwJitter = 0, gwLoss = 0;
                int gwSamples = !string.IsNullOrEmpty(gwIp) ? MeasurePing(gwIp, 4, out gwAvg, out gwJitter, out gwLoss) : 0;
                double extAvg = 0, extJitter = 0, extLoss = 0;
                int extSamples = MeasurePing("1.1.1.1", 4, out extAvg, out extJitter, out extLoss);
                res.SamplesCollected = gwSamples + extSamples;

                if (gwSamples > 0)
                    res.SupportingEvidence.Add(string.Format("Local gateway ({0}): avg {1:0.0} ms · jitter {2:0.0} ms · loss {3:0}%", gwIp, gwAvg, gwJitter, gwLoss));
                if (extSamples > 0)
                    res.SupportingEvidence.Add(string.Format("External probe (1.1.1.1): avg {0:0.0} ms · jitter {1:0.0} ms · loss {2:0}%", extAvg, extJitter, extLoss));

                bool localBad = gwSamples > 0 && (gwLoss > 0 || gwJitter > 5.0 || gwAvg > 10.0);
                bool extBad = extSamples > 0 && (extLoss > 0 || extJitter > 12.0);

                if (localBad)
                {
                    res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                    res.AttributedCauses.Add("Local link instability/jitter to gateway (check Ethernet cable, Wi-Fi signal, or NIC Energy-Efficient Ethernet)");
                    res.Conclusion = "Detected local link latency/jitter between this PC and your router. Inspect Ethernet cabling, Wi-Fi interference, or adapter power-saving settings.";
                    res.TerminationReason = "Isolated latency/jitter to the local hop (PC <-> Router).";
                    model.AddFact("net.local_jitter", "Network", gwJitter.ToString("0.0") + "ms", "Investigation");
                }
                else if (extBad)
                {
                    res.OutcomeKind = InvestigationOutcomeKind.NoSafeImprovementAvailable;
                    res.ContradictoryEvidence.Add("Local gateway hop is clean — issue originates outside this PC.");
                    res.Conclusion = "Local network link is healthy, but external internet jitter/loss was detected. This originates in external ISP/routing infrastructure and cannot be fixed by Windows tweaks.";
                    res.TerminationReason = "External infrastructure limitation; no local OS tweak justified.";
                    model.AddFact("net.local_link_clean", "Network", "true", "Investigation");
                }
                else
                {
                    res.OutcomeKind = InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                    res.Conclusion = "Preliminary local-hop connectivity and DPC probe passed. Sustained under-load bufferbloat and kernel ETW driver attribution remain unmeasured; no local network tweaks justified.";
                    res.TerminationReason = "Preliminary probe healthy; avoiding speculative network registry tweaks.";
                    model.AddFact("net.local_link_clean", "Network", "true", "Investigation");
                }
            }
            else
            {
                res.SamplesCollected = 1;
                res.OutcomeKind = res.AttributedCauses.Count > 0 ? InvestigationOutcomeKind.UserAuthorizationRequired : InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                res.Conclusion = res.AttributedCauses.Count > 0
                    ? string.Join("; ", res.AttributedCauses)
                    : "Simulated network & peripheral checks passed (live gateway ping requires Live provider).";
                res.TerminationReason = "Completed offline network/DPC check.";
            }

            model.AddFact("inv.network.completed", "Network", "true", "Investigation");
            res.Completed = true;
            res.DurationMs = sw.ElapsedMilliseconds;
            model.Investigations.RemoveAll(x => x.InvestigationId == res.InvestigationId);
            model.Investigations.Add(res);
            return res;
        }

        // STAGE 4: Memory & Paging Pressure Attribution
        static InvestigationResult InvestigateMemoryAndPaging(SystemIntelligenceModel model, Stopwatch sw)
        {
            var res = new InvestigationResult
            {
                InvestigationId = "inv.memory_and_paging",
                Title = "Memory pressure & background RAM investigation",
                SamplesCollected = 1,
                UpdatedStages = new List<int> { 4, 5, 8 }
            };

            var cap = model.Capabilities;
            double freePct = cap.TotalRamGB > 0 ? (cap.AvailableRamGB / cap.TotalRamGB) * 100.0 : 100.0;
            res.SupportingEvidence.Add(string.Format("Available RAM: {0:0.1} / {1:0.0} GB ({2:0}% free)", cap.AvailableRamGB, cap.TotalRamGB, freePct));

            var top = cap.TopMemoryProcesses.Take(4).ToList();
            foreach (var p in top)
                res.SupportingEvidence.Add(string.Format("{0}: {1:0} MB ({2} process{3})", p.ProcessName, p.TotalWorkingSetMB, p.InstanceCount, p.InstanceCount == 1 ? "" : "es"));

            bool pressure = cap.TotalRamGB > 0 && (cap.AvailableRamGB < 4.0 || freePct < 22.0);
            if (!pressure)
            {
                res.OutcomeKind = InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                res.Conclusion = string.Format("Memory headroom is healthy ({0:0.1} GB free). Background apps are not causing memory pressure.", cap.AvailableRamGB);
                res.TerminationReason = "Sufficient physical memory available.";
            }
            else
            {
                var hogs = top.Where(p => p.TotalWorkingSetMB >= 800.0).ToList();
                foreach (var h in hogs)
                    res.AttributedCauses.Add(string.Format("{0} using {1:0} MB across {2} process(es)", h.ProcessName, h.TotalWorkingSetMB, h.InstanceCount));
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                res.Conclusion = hogs.Count > 0
                    ? "Low available memory (" + cap.AvailableRamGB.ToString("0.1") + " GB free) driven primarily by " + string.Join(", ", hogs.Select(h => h.ProcessName + " (" + h.TotalWorkingSetMB.ToString("0") + " MB)")) + ". Closing unused browser tabs/apps before gaming will prevent paging stalls."
                    : "Low available memory (" + cap.AvailableRamGB.ToString("0.1") + " GB free); close unused background apps before gaming.";
                res.TerminationReason = "Memory consumers identified; EVE never terminates user browsers automatically.";
            }

            model.AddFact("inv.memory.completed", "Memory", "true", "Investigation");
            res.Completed = true;
            res.DurationMs = sw.ElapsedMilliseconds;
            model.Investigations.RemoveAll(x => x.InvestigationId == res.InvestigationId);
            model.Investigations.Add(res);
            return res;
        }

        static string FindDefaultGatewayIp()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    var gw = ni.GetIPProperties().GatewayAddresses.FirstOrDefault(g => g.Address != null && g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                    if (gw != null) return gw.Address.ToString();
                }
            }
            catch { }
            return null;
        }

        static int MeasurePing(string host, int count, out double avgMs, out double jitterMs, out double lossPct)
        {
            avgMs = 0; jitterMs = 0; lossPct = 100;
            var rtts = new List<double>();
            try
            {
                using (var ping = new Ping())
                {
                    for (int i = 0; i < count; i++)
                    {
                        var reply = ping.Send(host, 1000);
                        if (reply != null && reply.Status == IPStatus.Success) rtts.Add(reply.RoundtripTime);
                    }
                }
            }
            catch { }

            if (rtts.Count == 0) return 0;
            avgMs = Math.Round(rtts.Average(), 1);
            lossPct = Math.Round(((double)(count - rtts.Count) / count) * 100.0, 0);
            if (rtts.Count > 1)
            {
                double sumDelta = 0;
                for (int i = 1; i < rtts.Count; i++) sumDelta += Math.Abs(rtts[i] - rtts[i - 1]);
                jitterMs = Math.Round(sumDelta / (rtts.Count - 1), 1);
            }
            return rtts.Count;
        }
    }
}
