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
            "inv.memory_and_paging",
            "inv.storage_and_trim",
            "inv.processor_and_scheduling"
        };

        public static InvestigationResult Run(string investigationId, SystemIntelligenceModel model, ISystemProbe probe)
        {
            var sw = Stopwatch.StartNew();
            if (string.Equals(investigationId, "inv.gpu_activity", StringComparison.OrdinalIgnoreCase))
                return InvestigateGpuActivity(model, probe, sw);

            if (string.Equals(investigationId, "inv.cooling_efficiency", StringComparison.OrdinalIgnoreCase))
                return InvestigateCoolingEfficiency(model, probe, sw);

            if (string.Equals(investigationId, "inv.network_and_peripherals", StringComparison.OrdinalIgnoreCase))
                return InvestigateNetworkAndPeripherals(model, probe, sw);

            if (string.Equals(investigationId, "inv.memory_and_paging", StringComparison.OrdinalIgnoreCase))
                return InvestigateMemoryAndPaging(model, sw);

            if (string.Equals(investigationId, "inv.storage_and_trim", StringComparison.OrdinalIgnoreCase))
                return InvestigateStorageAndTrim(model, sw);

            if (string.Equals(investigationId, "inv.processor_and_scheduling", StringComparison.OrdinalIgnoreCase))
                return InvestigateProcessorAndScheduling(model, sw);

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

            // 2. Deep OBS Resolution Loop: preset efficiency never proves negligible actual GPU/compositor overhead!
            bool obsAlreadyEfficient = false;
            bool obsNeedsConfigTuning = false;
            bool obsHighActualOverhead = false;
            string obsTuningAdvice = "";
            if (obsActive && cap.ObsConfig != null && cap.ObsConfig.IsInstalled)
            {
                var obs = cap.ObsConfig;
                res.SupportingEvidence.Add(string.Format("OBS Profile '{0}': Encoder={1}, Preset={2}, RateControl={3}, Lookahead={4}",
                    obs.ProfileName, obs.Encoder, obs.Preset, obs.RateControl, obs.Lookahead.HasValue ? obs.Lookahead.Value.ToString() : "Unknown"));

                var obsProc = activeProcs.FirstOrDefault(p => p.ProcessName.Equals("obs64", StringComparison.OrdinalIgnoreCase) || p.ProcessName.Equals("obs32", StringComparison.OrdinalIgnoreCase));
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
                    if (obsProc != null && (obsProc.Util3DPct >= 8.0 || obsProc.TotalPct >= 18.0))
                    {
                        obsHighActualOverhead = true;
                        res.AttributedCauses.Add(string.Format("OBS preset ({0}) is efficient, but actual scene/compositing GPU overhead is elevated (3D {1:0.#}% · Enc {2:0.#}%)", obs.Preset, obsProc.Util3DPct, obsProc.UtilEncodePct));
                    }
                    else
                    {
                        obsAlreadyEfficient = true;
                        res.ContradictoryEvidence.Add(string.Format("OBS encoder preset ({0} {1} {2}) is efficient; note scene compositing impact still depends on live workload.", obs.Encoder, obs.Preset, obs.RateControl));
                    }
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

            // 4. Power-state & display-topology interpretation (no arbitrary universal MemClock threshold!)
            if (latest.NvidiaDrsPowerMode == 1 && avgUtil < 25.0)
            {
                res.AttributedCauses.Add("NVIDIA global Power Management Mode is set to Prefer Maximum Performance (forcing high P0 clocks at low load)");
                if (string.IsNullOrEmpty(res.RecommendedRuleId))
                {
                    res.RecommendedRuleId = "gfx.nvidia_global_power_policy";
                    res.NextActionLabel = "Test switching global NVIDIA power policy to Optimal/Normal";
                    res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                }
            }
            else if (cap.Displays.Count > 1 && string.Equals(latest.PState, "P0", StringComparison.OrdinalIgnoreCase) && avgUtil < 15.0)
            {
                res.SupportingEvidence.Add(string.Format("Hypothesis: {0} display(s) active alongside P0 idle power state{1} — driver clock scaling depends on display blanking/refresh rather than fixed clock thresholds.",
                    cap.Displays.Count, latest.MemClockMHz.HasValue ? (" (" + latest.MemClockMHz.Value + " MHz VRAM)") : ""));
            }

            // Distinguish allocated VRAM from actual shared host-RAM spillover / memory pressure
            if (latest.VramTotalMB.HasValue && latest.VramTotalMB.Value > 0 && latest.VramUsedMB.HasValue)
            {
                double vramPct = Math.Round(latest.VramUsedMB.Value * 100.0 / latest.VramTotalMB.Value, 1);
                res.SupportingEvidence.Add(string.Format("VRAM allocated: {0} / {1} MB ({2:0.#}%){3}",
                    latest.VramUsedMB.Value, latest.VramTotalMB.Value, vramPct,
                    latest.GpuSharedUsedMB.HasValue ? string.Format(" · Shared host spill: {0:0} MB", latest.GpuSharedUsedMB.Value) : ""));
                bool highSpill = latest.GpuSharedUsedMB.HasValue && latest.GpuSharedUsedMB.Value >= 768.0;
                if (vramPct >= 85.0 && (highSpill || !latest.GpuSharedUsedMB.HasValue))
                {
                    res.AttributedCauses.Add(highSpill
                        ? string.Format("VRAM memory pressure: {0:0.#}% dedicated allocation with {1:0} MB spilling into shared RAM", vramPct, latest.GpuSharedUsedMB.Value)
                        : string.Format("High VRAM allocation ({0:0.#}% of {1} MB) — monitor shared host-RAM spillover during gameplay", vramPct, latest.VramTotalMB.Value));
                }
                else if (vramPct >= 85.0 && !highSpill)
                {
                    res.ContradictoryEvidence.Add(string.Format("High VRAM allocation ({0:0.#}%), but shared host-RAM spillover is minimal ({1:0} MB) — likely pre-allocated pools rather than eviction.", vramPct, latest.GpuSharedUsedMB.Value));
                }
            }

            if (cap.Os.MpoDisabled == true)
            {
                res.AttributedCauses.Add("DWM Multi-Plane Overlay (MPO) disabled (OverlayTestMode=5) — increases composition overhead");
                if (string.IsNullOrEmpty(res.RecommendedRuleId))
                {
                    res.RecommendedRuleId = "gfx.mpo_default";
                    res.NextActionLabel = "Optionally restore DWM Multi-Plane Overlay";
                }
            }

            if (avgUtil >= 15.0)
                res.ContradictoryEvidence.Add("GPU is actively processing desktop/media work (" + avgUtil.ToString("0") + "% load) rather than idling.");

            // Synthesize bounded outcome without overclaiming from OBS alone
            if (!string.IsNullOrEmpty(res.RecommendedRuleId) && res.RecommendedRuleId != "gfx.mpo_default")
            {
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                res.Conclusion = "Hypothesis supported: " + res.RecommendedRuleId + " is an actionable candidate for elevated GPU activity. Original settings remain recoverable.";
                res.TerminationReason = "Isolated actionable reversible intervention.";
            }
            else if (obsNeedsConfigTuning)
            {
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                res.Conclusion = obsTuningAdvice;
                res.NextActionLabel = "Optimize OBS encoder settings";
                res.TerminationReason = "Identified concrete OBS encoder improvement that preserves recording functionality.";
            }
            else if (obsHighActualOverhead)
            {
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                res.Conclusion = string.Format("OBS encoder preset ({0}) is efficient, but actual scene/compositing GPU overhead is elevated at {1:0.0} W. Check complex browser/capture sources or scaling filters.",
                    cap.ObsConfig.Preset, avgPower);
                res.NextActionLabel = "Inspect heavy OBS scene sources";
                res.TerminationReason = "Efficient encoder preset did not prevent high actual scene compositing load.";
            }
            else if (obsAlreadyEfficient)
            {
                bool userMarkedExpected = model.HasFact("user.expected.gfx.unnecessary_activity");
                res.OutcomeKind = cap.Os.MpoDisabled == true ? InvestigationOutcomeKind.UserAuthorizationRequired : InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                string extra = cap.Os.MpoDisabled == true ? " Note: DWM MPO is also disabled (OverlayTestMode=5)." : "";
                res.Conclusion = userMarkedExpected
                    ? string.Format("Background recording is marked as expected ({0} · {1}, {2:0.0} W across {3} display(s)); no excessive overhead or duplicate capture detected.{4}",
                        cap.ObsConfig.Encoder, cap.ObsConfig.Preset, avgPower, cap.Displays.Count, extra)
                    : string.Format("OBS encoder workload is efficient ({0} · {1}); {2:0.0} W reflects active capture + {3} display(s).{4} Sustained 3D thermals & pacing remain unmeasured.",
                        cap.ObsConfig.Encoder, cap.ObsConfig.Preset, avgPower, cap.Displays.Count, extra);
                res.NextActionLabel = cap.Os.MpoDisabled == true ? "Review optional MPO restoration" : "Capture 3D workload";
                res.TerminationReason = userMarkedExpected
                    ? "Acknowledged expected recording workload verified within normal bounds."
                    : "OBS and background GPU causes attributed; sustained 3D load not yet measured.";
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

        public static int LiveCoolingWindowSamples = 8;
        public static int LiveCoolingIntervalMs = 800;

        static bool IsSustainedSample(GpuInfo s)
        {
            return (s.UtilPct.HasValue && s.UtilPct.Value >= 70) ||
                   (s.PowerDrawW.HasValue && s.PowerLimitW.HasValue && s.PowerLimitW.Value > 0 && (s.PowerDrawW.Value / s.PowerLimitW.Value) >= 0.70);
        }

        // Cooling efficiency investigation: bounded sustained-load window, thermal trend, clock behavior,
        // hotspot/throttle distinction. Rejects transient spikes and missing throttle telemetry!
        static InvestigationResult InvestigateCoolingEfficiency(SystemIntelligenceModel model, ISystemProbe probe, Stopwatch sw)
        {
            var res = new InvestigationResult
            {
                InvestigationId = "inv.cooling_efficiency",
                Title = "Cooling efficiency & sustained thermal measurement",
                UpdatedStages = new List<int> { 3, 8 }
            };

            bool isLive = probe != null && string.Equals(probe.ProviderKind, "Live", StringComparison.OrdinalIgnoreCase);
            bool isMultiStream = isLive || (probe != null && string.Equals(probe.ProviderKind, "MockStream", StringComparison.OrdinalIgnoreCase));
            var samples = new List<GpuInfo>();
            int count = isMultiStream ? LiveCoolingWindowSamples : 1;
            for (int i = 0; i < count; i++)
            {
                var snap = (i == 0 && !isMultiStream && model.Capabilities != null)
                    ? model.Capabilities
                    : (probe != null ? probe.Discover() : model.Capabilities);
                if (snap != null && snap.PrimaryGpu != null)
                {
                    samples.Add(snap.PrimaryGpu);
                    if (i == count - 1) model.Capabilities = snap;
                }
                if (isLive && i < count - 1) System.Threading.Thread.Sleep(LiveCoolingIntervalMs);
            }

            res.SamplesCollected = samples.Count;
            var gpu = samples.LastOrDefault();
            if (gpu == null || !gpu.TempC.HasValue)
            {
                res.Completed = true;
                res.OutcomeKind = InvestigationOutcomeKind.FurtherMeasurementRequired;
                res.DurationMs = sw.ElapsedMilliseconds;
                res.Conclusion = "Graphics temperature telemetry is unavailable on this hardware/provider.";
                res.TerminationReason = "Sensor unsupported; cannot assess cooling without telemetry.";
                model.Investigations.RemoveAll(x => x.InvestigationId == res.InvestigationId);
                model.Investigations.Add(res);
                return res;
            }

            double firstT = samples.Where(s => s.TempC.HasValue).Select(s => s.TempC.Value).First();
            double lastT = samples.Where(s => s.TempC.HasValue).Select(s => s.TempC.Value).Last();
            double maxT = samples.Where(s => s.TempC.HasValue).Select(s => s.TempC.Value).Max();
            double deltaT = Math.Round(lastT - firstT, 1);
            double avgUtil = samples.Where(s => s.UtilPct.HasValue).Select(s => (double)s.UtilPct.Value).DefaultIfEmpty(0).Average();
            double peakUtil = samples.Where(s => s.UtilPct.HasValue).Select(s => (double)s.UtilPct.Value).DefaultIfEmpty(0).Max();
            int sustainedCount = samples.Count(IsSustainedSample);
            double sustainedFrac = samples.Count > 0 ? (double)sustainedCount / samples.Count : 0;

            bool anyThrottled = samples.Any(s => s.IsThermallyThrottled == true);
            bool hasExplicitThrottleTelemetry = samples.Any(s => s.IsThermallyThrottled.HasValue);
            bool confirmedNotThrottled = hasExplicitThrottleTelemetry && !anyThrottled;
            bool transientSpike = isMultiStream && peakUtil >= 70.0 && sustainedFrac < 0.70;
            bool sustainedWindowMet = isMultiStream ? (samples.Count >= 3 && sustainedFrac >= 0.70) : IsSustainedSample(gpu);
            double limitC = gpu.ThrottleTempLimitC ?? (string.Equals(gpu.Vendor, "AMD", StringComparison.OrdinalIgnoreCase) ? 95.0 : 83.0);

            res.SupportingEvidence.Add(string.Format("Window ({0} sample(s)): Temp {1:0.0}->{2:0.0} C (peak {3:0.0} C, delta {4:+0.0;-0.0;0} C) · Sustained {5}/{0} ({6:0}% avg)",
                samples.Count, firstT, lastT, maxT, deltaT, sustainedCount, avgUtil));
            if (gpu.HotspotTempC.HasValue) res.SupportingEvidence.Add(string.Format("Hotspot/junction: {0:0.0} C", gpu.HotspotTempC.Value));
            var clkSamples = samples.Where(s => s.ClockMHz.HasValue).Select(s => s.ClockMHz.Value).ToList();
            if (clkSamples.Count > 0) res.SupportingEvidence.Add(string.Format("Core clock: {0}->{1} MHz", clkSamples.First(), clkSamples.Last()));
            if (!hasExplicitThrottleTelemetry)
                res.ContradictoryEvidence.Add("Hardware thermal throttling telemetry is unavailable on this adapter/provider (cannot confirm absence of throttling).");

            if (anyThrottled)
            {
                res.OutcomeKind = InvestigationOutcomeKind.NoSafeImprovementAvailable;
                res.AttributedCauses.Add("Hardware thermal throttling confirmed at " + maxT.ToString("0.0") + " C");
                res.Conclusion = "Confirmed physical thermal throttling in GPU telemetry. Clean dust filters, check fan curves, or service thermal paste.";
                res.TerminationReason = "Hardware thermal throttling directly confirmed.";
            }
            else if (transientSpike)
            {
                res.OutcomeKind = InvestigationOutcomeKind.FurtherMeasurementRequired;
                res.ContradictoryEvidence.Add(string.Format("Brief utilization spike ({0:0}% peak, sustained only {1}/{2} samples) is NOT sustained load.", peakUtil, sustainedCount, samples.Count));
                res.Conclusion = "Observed only a brief utilization spike rather than sustained load. Run a continuous 3D workload and re-measure before judging cooling.";
                res.NextActionLabel = "Measure continuous 3D load";
                res.TerminationReason = "Brief spike rejected; sustained load requirement (>=70% of window) not met.";
            }
            else if (!sustainedWindowMet)
            {
                res.OutcomeKind = InvestigationOutcomeKind.FurtherMeasurementRequired;
                res.ContradictoryEvidence.Add(string.Format("Load stayed light ({0:0}% avg, sustained {1}/{2} samples).", avgUtil, sustainedCount, samples.Count));
                res.Conclusion = "Cannot validate sustained cooling from light load. Launch a demanding 3D game and click 'Measure load' again.";
                res.NextActionLabel = "Measure under 3D load";
                res.TerminationReason = "Insufficient sustained load to confirm thermal headroom.";
            }
            else if (!hasExplicitThrottleTelemetry)
            {
                res.OutcomeKind = InvestigationOutcomeKind.FurtherMeasurementRequired;
                res.Conclusion = string.Format("Sustained load reached {0:0.0} C, but hardware thermal throttle telemetry is unavailable on this GPU/provider — cannot verify absence of throttling.", maxT);
                res.NextActionLabel = "Verify hardware sensors";
                res.TerminationReason = "Throttle telemetry unavailable; refused to falsely claim healthy cooling.";
            }
            else if (maxT >= limitC || (deltaT >= 5.0 && lastT >= limitC - 3.0))
            {
                res.OutcomeKind = InvestigationOutcomeKind.NoSafeImprovementAvailable;
                res.AttributedCauses.Add(string.Format("Temperature ({0:0.0} C, trend {1:+0.0;-0.0;0} C) approaching/at limit ({2:0} C)", maxT, deltaT, limitC));
                res.Conclusion = "Sustained load temperature is near or at thermal limit (" + maxT.ToString("0.0") + " C); inspect airflow and fan curves.";
                res.TerminationReason = "Thermal headroom constrained under sustained load.";
            }
            else
            {
                res.OutcomeKind = InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                res.SupportingEvidence.Add(string.Format("Explicit throttle telemetry reports zero thermal throttling under sustained load ({0:0.0} C max < {1:0} C limit).", maxT, limitC));
                res.Conclusion = string.Format("Cooling headroom verified under sustained load ({0:0.0} C max at {1:0}% avg load, no thermal throttling).", maxT, avgUtil);
                res.TerminationReason = "Verified sustained load cooling with explicit non-throttling telemetry.";
            }

            model.AddFact("inv.cooling.completed", "Thermal", "true", "Investigation");
            model.AddFact("inv.cooling.outcome", "Thermal", res.OutcomeKind.ToString(), "Investigation");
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
            res.SupportingEvidence.Add(string.Format("Available RAM: {0:0.0} / {1:0.0} GB ({2:0}% free)", cap.AvailableRamGB, cap.TotalRamGB, freePct));

            var top = cap.TopMemoryProcesses.Take(4).ToList();
            foreach (var p in top)
                res.SupportingEvidence.Add(string.Format("{0}: {1:0} MB ({2} process{3})", p.ProcessName, p.TotalWorkingSetMB, p.InstanceCount, p.InstanceCount == 1 ? "" : "es"));

            bool pressure = cap.TotalRamGB > 0 && (cap.AvailableRamGB < 4.0 || freePct < 22.0);
            if (!pressure)
            {
                res.OutcomeKind = InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                res.Conclusion = string.Format("Memory headroom is healthy ({0:0.0} GB free). Background apps are not causing memory pressure.", cap.AvailableRamGB);
                res.TerminationReason = "Sufficient physical memory available.";
            }
            else
            {
                var hogs = top.Where(p => p.TotalWorkingSetMB >= 800.0).ToList();
                foreach (var h in hogs)
                    res.AttributedCauses.Add(string.Format("{0} using {1:0} MB across {2} process(es)", h.ProcessName, h.TotalWorkingSetMB, h.InstanceCount));
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                res.Conclusion = hogs.Count > 0
                    ? "Low available memory (" + cap.AvailableRamGB.ToString("0.0") + " GB free) driven primarily by " + string.Join(", ", hogs.Select(h => h.ProcessName + " (" + h.TotalWorkingSetMB.ToString("0") + " MB)")) + ". Closing unused browser tabs/apps before gaming will prevent paging stalls."
                    : "Low available memory (" + cap.AvailableRamGB.ToString("0.0") + " GB free); close unused background apps before gaming.";
                res.TerminationReason = "Memory consumers identified; EVE never terminates user browsers automatically.";
            }

            model.AddFact("inv.memory.completed", "Memory", "true", "Investigation");
            if (cap.TotalCommitLimitGB > 0)
            {
                double commitUsed = Math.Max(0, cap.TotalCommitLimitGB - cap.AvailableCommitGB);
                double commitPct = (commitUsed / cap.TotalCommitLimitGB) * 100.0;
                res.SupportingEvidence.Add(string.Format("Virtual commit charge: {0:0.0} / {1:0.0} GB ({2:0}%)", commitUsed, cap.TotalCommitLimitGB, commitPct));
                if (commitPct >= 85.0)
                    res.AttributedCauses.Add(string.Format("High commit charge ({0:0}%) near pagefile limit — risk of allocation stutters", commitPct));
            }
            res.Completed = true;
            res.DurationMs = sw.ElapsedMilliseconds;
            model.Investigations.RemoveAll(x => x.InvestigationId == res.InvestigationId);
            model.Investigations.Add(res);
            return res;
        }

        // STAGE 4: Storage Type, TRIM Policy vs Device Capability, Health & Headroom Investigation
        static InvestigationResult InvestigateStorageAndTrim(SystemIntelligenceModel model, Stopwatch sw)
        {
            var cap = model.Capabilities;
            var res = new InvestigationResult
            {
                InvestigationId = "inv.storage_and_trim",
                Title = "Storage health, TRIM & headroom investigation",
                SamplesCollected = cap.Drives.Count,
                UpdatedStages = new List<int> { 4, 8 }
            };

            foreach (var d in cap.Drives)
            {
                string trimDev = d.TrimSupported.HasValue ? (d.TrimSupported.Value ? "Device TRIM supported" : "Device TRIM unsupported") : "Device TRIM unknown";
                res.SupportingEvidence.Add(string.Format("{0}: {1} ({2}, {3:0}/{4:0} GB free) · Health: {5} · {6}",
                    d.DriveLetter, d.MediaType, d.BusType, d.FreeGB, d.SizeGB, d.HealthStatus, trimDev));
                if (string.Equals(d.HealthStatus, "Warning", StringComparison.OrdinalIgnoreCase) || string.Equals(d.HealthStatus, "Unhealthy", StringComparison.OrdinalIgnoreCase))
                    res.AttributedCauses.Add("Drive " + d.DriveLetter + " reported degraded health (" + d.HealthStatus + ")");
            }

            bool hasSsd = cap.Drives.Any(d => d.MediaType.IndexOf("SSD", StringComparison.OrdinalIgnoreCase) >= 0);
            if (hasSsd && cap.Os.TrimDisabled == true)
            {
                res.OutcomeKind = InvestigationOutcomeKind.UserAuthorizationRequired;
                res.RecommendedRuleId = "storage.trim_enabler";
                res.Conclusion = "SSD storage is present while NTFS TRIM (NtfsDisableDeleteNotify) is disabled. Re-enabling TRIM preserves SSD write speeds.";
            }
            else if (cap.Drives.Any(d => d.HealthStatus == "Warning" || d.HealthStatus == "Unhealthy"))
            {
                res.OutcomeKind = InvestigationOutcomeKind.NoSafeImprovementAvailable;
                res.Conclusion = "Drive health warning reported by Windows storage telemetry — back up data and inspect SMART diagnostics.";
            }
            else if (cap.Drives.All(d => d.HealthStatus == "Unknown"))
            {
                res.OutcomeKind = InvestigationOutcomeKind.FurtherMeasurementRequired;
                res.Conclusion = "Windows storage health telemetry returned Unknown on this configuration; EVE will not assume Healthy without verification.";
            }
            else
            {
                res.OutcomeKind = InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                res.Conclusion = "Storage topology, NTFS TRIM policy, and reported drive health look healthy.";
            }

            model.AddFact("inv.storage.completed", "Storage", "true", "Investigation");
            res.Completed = true;
            res.DurationMs = sw.ElapsedMilliseconds;
            model.Investigations.RemoveAll(x => x.InvestigationId == res.InvestigationId);
            model.Investigations.Add(res);
            return res;
        }

        // STAGE 2: CPU Architecture, Scheduling & Competing Causes Investigation
        static InvestigationResult InvestigateProcessorAndScheduling(SystemIntelligenceModel model, Stopwatch sw)
        {
            var cap = model.Capabilities;
            var res = new InvestigationResult
            {
                InvestigationId = "inv.processor_and_scheduling",
                Title = "CPU topology, power policy & pacing investigation",
                SamplesCollected = 1,
                UpdatedStages = new List<int> { 2, 8 }
            };

            res.SupportingEvidence.Add(string.Format("{0} ({1}C/{2}T, Hybrid={3}, Form={4}, Plan={5})",
                cap.Cpu.Name, cap.Cpu.PhysicalCores, cap.Cpu.LogicalThreads, cap.Cpu.IsHybrid, cap.FormFactor, cap.Os.ActivePowerPlanName));
            string competing = Win11TimerAndThrottlingRule.DiagnoseCompetingCauses(model);
            if (!string.IsNullOrEmpty(competing))
            {
                res.OutcomeKind = InvestigationOutcomeKind.NoSafeImprovementAvailable;
                res.ContradictoryEvidence.Add("Observed variance overlaps competing bottleneck: " + competing);
                res.Conclusion = "Resolve " + competing + " before testing Windows kernel timer or scheduling changes.";
            }
            else
            {
                res.OutcomeKind = InvestigationOutcomeKind.ReasonableBehaviorConfirmed;
                res.Conclusion = "CPU scheduling and power policy align with your hardware topology.";
            }

            model.AddFact("inv.cpu.completed", "Processor", "true", "Investigation");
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
