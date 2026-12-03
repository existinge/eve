using System;
using System.Collections.Generic;
using System.Linq;

namespace Eve.Core
{
    // EVE Cortex — Deterministic Contextual Reasoning & Cross-System Reconciliation Engine.
    // Operates 100% offline with zero LLM dependency. Builds a shared fact graph, distinguishes
    // observations requiring investigation from proven conclusions, and reconciles across stages.
    public static class EveCortex
    {
        // Capability-aware GPU desktop power threshold scaled to GPU TDP (never a single hardcoded RTX constant!)
        // E.g. ~22W on 75W laptop GPU, ~31W on 220W mid-range desktop, ~45W on 320W flagship, ~55W on 450W class.
        public static double GetElevatedDesktopPowerThresholdW(GpuInfo gpu, FormFactor formFactor)
        {
            if (gpu != null && gpu.PowerLimitW.HasValue && gpu.PowerLimitW.Value > 0)
                return Math.Round(Math.Max(22.0, Math.Min(55.0, gpu.PowerLimitW.Value * 0.14)), 1);
            return formFactor == FormFactor.Laptop || formFactor == FormFactor.Handheld ? 25.0 : 38.0;
        }

        public static void PopulateFactGraph(SystemIntelligenceModel model)
        {
            var cap = model.Capabilities;
            model.Unknowns.Clear();
            model.AddFact("sys.form_factor", "Discovery", cap.FormFactor.ToString(), "Stage 1");
            if (cap.OnBatteryPower) model.AddFact("sys.on_battery", "Discovery", "true", "Stage 1");
            if (cap.IsThermallyConstrained) model.AddFact("sys.thermal_constrained", "Thermal", "true", "Stage 1");

            // CPU facts
            if (cap.Cpu.PhysicalCores > 0)
            {
                model.AddFact("cpu.vendor", "Processor", cap.Cpu.Vendor, "Stage 2");
                model.AddFact("cpu.cores", "Processor", cap.Cpu.PhysicalCores.ToString(), "Stage 2");
                model.AddFact("cpu.hybrid", "Processor", cap.Cpu.IsHybrid ? "true" : "false", "Stage 2");
                if (cap.Cpu.Name.IndexOf("X3D", StringComparison.OrdinalIgnoreCase) >= 0)
                    model.AddFact("cpu.x3d_cache", "Processor", "true", "Stage 2");
            }
            else
            {
                model.Unknowns.Add("Processor topology unavailable");
            }

            // GPU & Display facts (No superficial conclusions!)
            var gpu = cap.PrimaryGpu;
            if (gpu != null)
            {
                model.AddFact("gpu.vendor", "Graphics", gpu.Vendor, "Stage 3");
                model.AddFact("gpu.integrated_only", "Graphics", gpu.IsIntegrated ? "true" : "false", "Stage 3");

                if (gpu.PcieGenCurrent > 0 && gpu.PcieWidthCurrent > 0)
                    model.AddFact("gpu.pcie_link", "Graphics", string.Format("PCIe {0}.0 x{1}", gpu.PcieGenCurrent, gpu.PcieWidthCurrent), "Stage 3");

                if (gpu.TempC.HasValue)
                {
                    model.AddFact("gpu.temp_c", "Graphics", gpu.TempC.Value.ToString("0.0"), "Stage 3");
                    bool underLoad = (gpu.UtilPct.HasValue && gpu.UtilPct.Value >= 70) ||
                                     (gpu.PowerDrawW.HasValue && gpu.PowerLimitW.HasValue && gpu.PowerLimitW.Value > 0 && (gpu.PowerDrawW.Value / gpu.PowerLimitW.Value) >= 0.70);
                    if (gpu.IsThermallyThrottled == true || (underLoad && gpu.TempC.Value >= 83.0))
                        model.AddFact("gpu.thermal_confirmed", "Thermal", gpu.TempC.Value.ToString("0.0") + "C", "Stage 3");
                    else
                        model.AddFact("gpu.cooling_unmeasured", "Thermal", "Sustained load measurement required", "Stage 3");
                }
                else
                {
                    model.Unknowns.Add("Live GPU temperature telemetry unavailable (" + gpu.Vendor + ")");
                }

                if (gpu.PowerDrawW.HasValue)
                {
                    model.AddFact("gpu.power_w", "Graphics", gpu.PowerDrawW.Value.ToString("0.0"), "Stage 3");
                    double thresholdW = GetElevatedDesktopPowerThresholdW(gpu, cap.FormFactor);
                    if (gpu.PowerDrawW.Value >= thresholdW && (!gpu.UtilPct.HasValue || gpu.UtilPct.Value < 65))
                    {
                        model.AddFact("gpu.elevated_desktop_power", "Graphics", gpu.PowerDrawW.Value.ToString("0.0") + "W", "Stage 3");
                        if (gpu.UtilPct.HasValue && gpu.UtilPct.Value <= 8)
                            model.AddFact("gpu.true_idle_baseline", "Graphics", "true", "Stage 3");
                    }
                }
                else
                {
                    model.Unknowns.Add("Live GPU power telemetry unavailable (" + gpu.Vendor + ")");
                }

                if (!string.IsNullOrEmpty(gpu.PState) && gpu.PState != "Unknown")
                    model.AddFact("gpu.pstate", "Graphics", gpu.PState, "Stage 3");
                if (gpu.MemClockMHz.HasValue)
                    model.AddFact("gpu.mem_clock_mhz", "Graphics", gpu.MemClockMHz.Value.ToString(), "Stage 3");
                if (gpu.EncPct.HasValue && gpu.EncPct.Value >= 2)
                    model.AddFact("gpu.encoder_active", "Graphics", gpu.EncPct.Value + "%", "Stage 3");
            }
            else
            {
                model.Unknowns.Add("Primary graphics device unavailable");
            }

            // Display topology (informational — mixed refresh is NOT automatically an error)
            if (cap.Displays.Count > 1)
                model.AddFact("display.multi_monitor", "Display", cap.Displays.Count.ToString(), "Stage 3");

            // Memory & Storage facts
            if (cap.TotalRamGB > 0)
            {
                model.AddFact("mem.total_gb", "Memory", cap.TotalRamGB.ToString("0.0"), "Stage 4");
                if (cap.TotalRamGB < 16.0) model.AddFact("mem.low_capacity", "Memory", "true", "Stage 4");
            }
            if (cap.Drives.Any(d => d.SizeGB > 0 && (d.FreeGB / d.SizeGB) < 0.15))
                model.AddFact("storage.low_headroom", "Storage", "true", "Stage 4");

            // Background & Capture facts
            var activeRecorders = new[] { "obs64", "NVIDIA Overlay", "discord_clips", "MedalEncoder" }
                .Where(k => cap.RunningProcesses.Any(p => p.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList();
            if (activeRecorders.Count > 0)
                model.AddFact("media.active_recorders", "Background", string.Join(",", activeRecorders), "Stage 5");
            if (activeRecorders.Count > 1)
                model.AddFact("media.duplicate_recorders", "Background", activeRecorders.Count.ToString(), "Stage 5");

            // Network & Audio facts
            if (cap.Networks.Count > 0)
                model.AddFact("net.adapters", "Network", cap.Networks.Count.ToString(), "Stage 6");
            else
                model.Unknowns.Add("Active network adapter speed unavailable");

            if (cap.Os.MpoDisabled == true) model.AddFact("gfx.mpo_disabled", "Graphics", "true", "Stage 3");
            if (cap.Os.FseGloballyDisabled == true) model.AddFact("gfx.fse_disabled", "Graphics", "true", "Stage 3");
            if (cap.Os.TrimDisabled == true) model.AddFact("storage.trim_disabled", "Storage", "true", "Stage 4");
        }

        public static void GenerateHypotheses(SystemIntelligenceModel model)
        {
            model.Hypotheses.Clear();
            var gpu = model.Capabilities.PrimaryGpu;

            // Hypothesis 1: Unnecessary graphics activity outside a game -> actionable Investigation (NOT premature idle conclusion)
            if (model.HasFact("gpu.elevated_desktop_power"))
            {
                bool isTrueIdle = model.HasFact("gpu.true_idle_baseline");
                var h = new CortexHypothesis
                {
                    Id = "hyp.gpu_unnecessary_activity",
                    Title = "Unnecessary graphics activity",
                    PriorityWeight = 0.78,
                    InvestigationId = "inv.gpu_activity",
                    SupportingFacts = new List<string> { "gpu.elevated_desktop_power" }
                };

                if (!isTrueIdle && gpu != null && gpu.UtilPct.HasValue)
                    h.ContradictoryFacts.Add("GPU utilization is " + gpu.UtilPct.Value + "% — not a pure idle baseline.");
                if (model.HasFact("display.multi_monitor"))
                    h.SupportingFacts.Add("display.multi_monitor");
                if (model.HasFact("media.active_recorders"))
                    h.SupportingFacts.Add("media.active_recorders");
                if (model.HasFact("gpu.encoder_active"))
                    h.SupportingFacts.Add("gpu.encoder_active");

                if (!model.HasFact("inv.gpu_activity.completed"))
                {
                    h.MissingEvidence.Add("Multi-sample GPU clock, P-state, and per-process GPU Engine attribution");
                    h.Explanation = string.Format("Your graphics card is consuming {0} outside of a game. EVE can investigate whether your displays, background applications or driver settings are contributing.",
                        model.GetFact("gpu.elevated_desktop_power"));
                }
                else
                {
                    h.Explanation = model.GetFact("inv.gpu_activity.conclusion");
                }

                h.RecommendedRuleIds.Add("gfx.unnecessary_activity");
                if (model.HasFact("media.duplicate_recorders")) h.RecommendedRuleIds.Add("media.duplicate_capture");
                model.Hypotheses.Add(h);
            }

            // Hypothesis 2: Confirmed thermal constraint ONLY when actually throttled or hot under sustained load
            if (model.HasFact("gpu.thermal_confirmed") || model.HasFact("sys.thermal_constrained"))
            {
                model.Hypotheses.Add(new CortexHypothesis
                {
                    Id = "hyp.thermal_constraint",
                    Title = "Confirmed cooling limitation",
                    Explanation = "Sustained load temperatures or hardware throttle telemetry indicate a physical cooling limitation. Software tweaks will not resolve physical thermal throttling.",
                    PriorityWeight = 0.92,
                    InvestigationId = "inv.cooling_efficiency",
                    SupportingFacts = new List<string> { model.HasFact("gpu.thermal_confirmed") ? "gpu.thermal_confirmed" : "sys.thermal_constrained" },
                    RecommendedRuleIds = new List<string> { "gfx.cooling_efficiency" }
                });
            }

            model.Hypotheses = model.Hypotheses.OrderByDescending(h => h.PriorityWeight).ToList();
        }

        // STAGE 8: Cross-System Reconciliation (bounded, deterministic, updates earlier stages when new context arrives)
        public static void Reconcile(SystemIntelligenceModel model, List<RuleEvaluation> evals, TriageStageRecord graphicsStage)
        {
            model.ReconciliationLog.Clear();

            // 1. Thermally or electrically constrained hardware suppresses aggressive power/scheduling changes
            if (model.HasFact("sys.thermal_constrained") || model.HasFact("sys.on_battery"))
            {
                foreach (var ev in evals)
                {
                    if (ev.Meta.Id == "cpu.graphics_scheduling" && !ev.AlreadyOptimal)
                    {
                        ev.SuppressedByReconciliation = true;
                        ev.SuppressionReason = "Suppressed on thermally or electrically constrained hardware.";
                        model.ReconciliationLog.Add("Reconciled: suppressed custom graphics scheduling under thermal/battery constraint.");
                    }
                }
            }

            // 2. Cross-stage link: Stage 5 duplicate capture + Stage 3 elevated desktop GPU power -> revisit Stage 3
            if (model.HasFact("media.duplicate_recorders") && model.HasFact("gpu.elevated_desktop_power"))
            {
                if (graphicsStage != null)
                {
                    graphicsStage.RevisitCount++;
                    graphicsStage.CrossComponentInputs.Add("Stage 5 (Windows & Background): duplicate capture engines (" + model.GetFact("media.active_recorders") + ") contribute to GPU power draw.");
                    graphicsStage.Activities.Add("Revisited with Stage 5 discovery: resolve duplicate capture before changing GPU settings.");
                }
                model.ReconciliationLog.Add("Cross-component link: Stage 5 duplicate capture explains Stage 3 elevated GPU activity — resolve duplicate capture first.");
            }
            else if (model.HasFact("media.active_recorders") && model.HasFact("gpu.elevated_desktop_power"))
            {
                if (graphicsStage != null)
                    graphicsStage.CrossComponentInputs.Add("Stage 5 (Windows & Background): active recorder (" + model.GetFact("media.active_recorders") + ") uses GPU video encode.");
            }

            // 3. Low RAM (<16 GB) protects Windows caching services
            if (model.HasFact("mem.low_capacity"))
            {
                var sm = evals.FirstOrDefault(e => e.Meta.Id == "os.sysmain_ssd");
                if (sm != null && sm.IsApplicable)
                {
                    sm.IsApplicable = false;
                    sm.SuppressedByReconciliation = true;
                    sm.SuppressionReason = "Preserved Windows caching on <16 GB RAM system.";
                    model.ReconciliationLog.Add("Reconciled: preserved SysMain on low-memory machine (<16 GB).");
                }
            }

            // 4. Investigation feedback loop: if inv.gpu_activity completed, enrich Stage 3 with attributed cause
            if (model.HasFact("inv.gpu_activity.completed") && graphicsStage != null)
            {
                graphicsStage.RevisitCount++;
                graphicsStage.Activities.Add("Investigation completed: " + model.GetFact("inv.gpu_activity.conclusion"));
                model.ReconciliationLog.Add("Reconciled active investigation findings into Graphics & Displays.");
            }

            // 5. Disabled DWM MPO + elevated desktop GPU power -> cross-component explanation
            if (model.HasFact("gfx.mpo_disabled") && model.HasFact("gpu.elevated_desktop_power") && graphicsStage != null)
            {
                graphicsStage.CrossComponentInputs.Add("Stage 3 (Graphics & Displays): OverlayTestMode=5 disables Multi-Plane Overlays (MPO), forcing full DWM composition overhead.");
                model.ReconciliationLog.Add("Cross-component link: disabled DWM MPO (OverlayTestMode=5) may contribute to elevated desktop GPU composition load.");
            }
        }
    }
}
