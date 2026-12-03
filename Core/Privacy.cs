using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Eve.Core
{
    // Explicit export ALLOWLIST. The anonymized snapshot is built field-by-field into a brand-new object, so any
    // field that is not listed here (including fields added in the future) is absent from every export by
    // construction. Free-form identifiers are replaced with stable pseudonyms; free-text notes are dropped.
    public static class DiagnosticPrivacy
    {
        static readonly HashSet<string> KnownProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "obs64", "obs32", "NVIDIA Overlay", "discord_clips", "MedalEncoder", "chrome", "msedge", "firefox", "brave",
            "Discord", "steam", "steamwebhelper", "EpicGamesLauncher", "RiotClientServices", "OneDrive", "lghub", "iCUE",
            "RazerSynapse", "ArmouryCrate", "SteelSeriesGG", "dwm", "explorer", "Spotify", "Teams"
        };

        static readonly HashSet<string> KnownStartup = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Steam", "EpicGamesLauncher", "EADesktop", "RiotClient", "OneDrive", "Discord", "LGHUB", "iCUE",
            "Battle.net", "GOG Galaxy", "Ubisoft Connect", "Dropbox", "Spotify"
        };

        static readonly HashSet<string> AllowedSensorKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "gpu.temp_c", "gpu.power_w", "gpu.clock_mhz", "gpu.mem_clock_mhz", "gpu.util_pct", "gpu.enc_pct", "gpu.vram_used_pct",
            "gpu.dedicated_mem_mb", "gpu.shared_mem_mb", "gpu.nvapi_drs_power_mode", "gpu.nvapi_drs_shader_cache_mb", "gpu.nvapi_drs_low_latency",
            "gpu.pstate", "gpu.thermal_throttle", "gpu.win_engine_3d_pct", "gpu.win_engine_encode_pct", "sys.dpc_time_pct", "sys.interrupt_time_pct"
        };

        static readonly HashSet<string> AllowedGpuPrefKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "GpuPreference", "SwapEffectUpgradeEnable", "VRROptimizeEnable"
        };

        static readonly Regex SafeToken = new Regex("^[A-Za-z0-9_.\\-]{1,24}$", RegexOptions.Compiled);
        static readonly Regex SafeShortText = new Regex("^[A-Za-z0-9 ._()\\-@,/+]{1,80}$", RegexOptions.Compiled);

        static string KnownProcessOrOther(string name)
        {
            return !string.IsNullOrEmpty(name) && KnownProcesses.Contains(name) ? name : "other-app";
        }

        static string PowerPlanName(string guid, string friendlyName)
        {
            string g = (guid ?? "").Trim('{', '}').ToLowerInvariant();
            if (g == "381b4222-f694-41f0-9685-ff5bb260df2e") return "Balanced";
            if (g == "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c") return "High performance";
            if (g == "e9a42b02-d5df-448d-aa00-03f14749eb61") return "Ultimate Performance";
            if (g == "a1841308-3541-4fab-bc81-f71556f20b4a") return "Power saver";
            // Cloned Windows stock plans (e.g. powercfg -duplicatescheme Ultimate Performance) keep a custom GUID
            // while retaining a standard category label; map strictly to the 4 stock labels to preserve replay parity without leaking custom names.
            string fn = friendlyName ?? "";
            if (fn.IndexOf("Ultimate", StringComparison.OrdinalIgnoreCase) >= 0) return "Ultimate Performance";
            if (fn.IndexOf("High", StringComparison.OrdinalIgnoreCase) >= 0) return "High performance";
            if (fn.IndexOf("Balanced", StringComparison.OrdinalIgnoreCase) >= 0) return "Balanced";
            if (fn.IndexOf("Power saver", StringComparison.OrdinalIgnoreCase) >= 0) return "Power saver";
            return "Custom plan";
        }

        static string StockGuidOrEmpty(string guid)
        {
            string g = (guid ?? "").Trim('{', '}').ToLowerInvariant();
            return (g == "381b4222-f694-41f0-9685-ff5bb260df2e" || g == "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c" ||
                    g == "e9a42b02-d5df-448d-aa00-03f14749eb61" || g == "a1841308-3541-4fab-bc81-f71556f20b4a") ? g : "";
        }

        static string SanitizePrefString(string v)
        {
            var parts = new List<string>();
            foreach (string seg in (v ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = seg.IndexOf('=');
                if (eq <= 0) continue;
                string k = seg.Substring(0, eq).Trim();
                string val = seg.Substring(eq + 1).Trim();
                if (AllowedGpuPrefKeys.Contains(k) && Regex.IsMatch(val, "^[0-9]{1,2}$")) parts.Add(k + "=" + val);
            }
            return parts.Count == 0 ? "" : string.Join(";", parts) + ";";
        }

        static readonly Regex KnownHardwareName = new Regex("^(Intel|AMD|ARM|Qualcomm|Snapdragon|NVIDIA|GeForce|Radeon|Apple|Microsoft|VMware|VirtualBox|QEMU|Test CPU|Test GPU)\\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static string SafeHardwareModel(string s, string fallback)
        {
            return !string.IsNullOrEmpty(s) && SafeShortText.IsMatch(s) && KnownHardwareName.IsMatch(s.Trim()) ? s.Trim() : fallback;
        }

        static string SafeText(string s, string fallback)
        {
            return !string.IsNullOrEmpty(s) && SafeShortText.IsMatch(s) ? s : fallback;
        }

        public static SystemCapabilities Anonymize(SystemCapabilities src)
        {
            var o = new SystemCapabilities();
            o.CapturedAt = src.CapturedAt.Date;                // date only
            o.MachineFingerprint = "ANONYMIZED";
            o.FormFactor = src.FormFactor;
            o.OnBatteryPower = src.OnBatteryPower;
            o.IsThermallyConstrained = src.IsThermallyConstrained;
            o.TotalRamGB = src.TotalRamGB;
            o.AvailableRamGB = src.AvailableRamGB;
            o.TotalCommitLimitGB = src.TotalCommitLimitGB;
            o.AvailableCommitGB = src.AvailableCommitGB;
            o.RamSpeedMHz = src.RamSpeedMHz;

            o.Cpu = new CpuInfo
            {
                Name = SafeHardwareModel(src.Cpu.Name, "Unknown CPU"),
                Vendor = SafeText(src.Cpu.Vendor, "Unknown"),
                PhysicalCores = src.Cpu.PhysicalCores,
                LogicalThreads = src.Cpu.LogicalThreads,
                HasSmt = src.Cpu.HasSmt,
                IsHybrid = src.Cpu.IsHybrid,
                L3CacheKB = src.Cpu.L3CacheKB,
                MaxClockMHz = src.Cpu.MaxClockMHz,
                UtilizationPct = src.Cpu.UtilizationPct
            };

            foreach (var g in src.Gpus)
            {
                var ng = new GpuInfo
                {
                    Name = SafeHardwareModel(g.Name, "Unknown GPU"),
                    Vendor = SafeText(g.Vendor, "Unknown"),
                    DriverVersion = SafeText(g.DriverVersion, "Unknown"),
                    IsIntegrated = g.IsIntegrated,
                    PcieGenCurrent = g.PcieGenCurrent,
                    PcieWidthCurrent = g.PcieWidthCurrent,
                    TempC = g.TempC,
                    PowerDrawW = g.PowerDrawW,
                    PowerLimitW = g.PowerLimitW,
                    PowerMaxW = g.PowerMaxW,
                    ClockMHz = g.ClockMHz,
                    MemClockMHz = g.MemClockMHz,
                    PState = SafeText(g.PState, "Unknown"),
                    FanPct = g.FanPct,
                    UtilPct = g.UtilPct,
                    EncPct = g.EncPct,
                    ThrottleReasonHex = Regex.IsMatch(g.ThrottleReasonHex ?? "", "^0x[0-9A-Fa-f]{1,16}$") ? g.ThrottleReasonHex : "",
                    IsThermallyThrottled = g.IsThermallyThrottled,
                    MsiCustomAffinity = g.MsiCustomAffinity,
                    VramTotalMB = g.VramTotalMB,
                    VramUsedMB = g.VramUsedMB,
                    HotspotTempC = g.HotspotTempC,
                    ThrottleTempLimitC = g.ThrottleTempLimitC,
                    GpuDedicatedUsedMB = g.GpuDedicatedUsedMB,
                    GpuSharedUsedMB = g.GpuSharedUsedMB,
                    NvidiaDrsPowerMode = g.NvidiaDrsPowerMode,
                    NvidiaShaderCacheMB = g.NvidiaShaderCacheMB,
                    NvidiaLowLatencyMode = g.NvidiaLowLatencyMode,
                    DriverBranch = SafeText(g.DriverBranch, "")
                };
                foreach (var p in (g.ActiveGpuProcesses ?? new List<GpuProcessActivity>()))
                    ng.ActiveGpuProcesses.Add(new GpuProcessActivity
                    {
                        Pid = 0,
                        ProcessName = KnownProcessOrOther(p.ProcessName),
                        Util3DPct = p.Util3DPct, UtilEncodePct = p.UtilEncodePct, UtilDecodePct = p.UtilDecodePct, UtilCopyPct = p.UtilCopyPct
                    });
                o.Gpus.Add(ng);
            }

            int di = 0;
            foreach (var d in src.Displays)
                o.Displays.Add(new DisplayDeviceInfo { Name = "Display " + (++di), Width = d.Width, Height = d.Height, RefreshHz = d.RefreshHz, IsPrimary = d.IsPrimary, VrrSupported = d.VrrSupported });

            int dr = 0;
            foreach (var d in src.Drives)
                o.Drives.Add(new StorageInfo { DriveLetter = "Drive" + (++dr), DiskNumber = d.DiskNumber, MediaType = SafeText(d.MediaType, "Unknown"), BusType = SafeText(d.BusType, "Unknown"), SizeGB = d.SizeGB, FreeGB = d.FreeGB, HealthStatus = SafeText(d.HealthStatus, "Unknown"), TrimSupported = d.TrimSupported });

            int ni = 0;
            foreach (var n in src.Networks)
                o.Networks.Add(new NetworkInfo { Name = "Adapter " + (++ni), Description = "", IsEthernet = n.IsEthernet, LinkSpeed = SafeText(n.LinkSpeed, "Unknown"), EeeParamName = SafeToken.IsMatch(n.EeeParamName ?? "") ? n.EeeParamName : "*EEE", EeeValidated = n.EeeValidated, RssValidated = n.RssValidated, EeeEnabled = n.EeeEnabled, RssEnabled = n.RssEnabled });

            o.Audio = new AudioInfo { EqualizerApoHooks = src.Audio.EqualizerApoHooks, HasBluetoothAudio = src.Audio.HasBluetoothAudio };
            for (int i = 0; i < (src.Audio.ActiveRenderDevices != null ? src.Audio.ActiveRenderDevices.Count : 0); i++)
                o.Audio.ActiveRenderDevices.Add("Audio device " + (i + 1));

            o.Os = new OsInfo
            {
                ProductName = SafeText(src.Os.ProductName, "Windows"),
                BuildNumber = src.Os.BuildNumber,
                ActivePowerPlanName = PowerPlanName(src.Os.ActivePowerPlanGuid, src.Os.ActivePowerPlanName),
                ActivePowerPlanGuid = StockGuidOrEmpty(src.Os.ActivePowerPlanGuid),
                VbsStatus = src.Os.VbsStatus, HvciEnabled = src.Os.HvciEnabled, GameModeEnabled = src.Os.GameModeEnabled,
                GameDvrEnabled = src.Os.GameDvrEnabled, HagsEnabled = src.Os.HagsEnabled, MpoDisabled = src.Os.MpoDisabled,
                PowerThrottlingOff = src.Os.PowerThrottlingOff, GlobalTimerRes = src.Os.GlobalTimerRes,
                SysMainDisabled = src.Os.SysMainDisabled, DiagTrackDisabled = src.Os.DiagTrackDisabled,
                MemoryCompressionEnabled = src.Os.MemoryCompressionEnabled, FseGloballyDisabled = src.Os.FseGloballyDisabled,
                TrimDisabled = src.Os.TrimDisabled, Win11WindowedGamesEnabled = src.Os.Win11WindowedGamesEnabled,
                AcCoreParkingMinPct = src.Os.AcCoreParkingMinPct,
                ChromeBackgroundModeEnabled = src.Os.ChromeBackgroundModeEnabled,
                EdgeBackgroundModeEnabled = src.Os.EdgeBackgroundModeEnabled,
                BraveBackgroundModeEnabled = src.Os.BraveBackgroundModeEnabled,
                GameBarEnabled = src.Os.GameBarEnabled,
                IsElevated = src.Os.IsElevated
            };

            o.RunningProcesses = src.RunningProcesses.Where(p => KnownProcesses.Contains(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var m in src.TopMemoryProcesses)
                o.TopMemoryProcesses.Add(new ProcessMemoryGroup { ProcessName = KnownProcessOrOther(m.ProcessName), InstanceCount = m.InstanceCount, TotalWorkingSetMB = m.TotalWorkingSetMB });

            int si = 0;
            foreach (var s in src.StartupEntries)
                o.StartupEntries.Add(new StartupEntryInfo
                {
                    Name = KnownStartup.Contains(s.Name ?? "") ? s.Name : "Startup item " + (++si),
                    ExecutableName = "",
                    Scope = s.Scope == "HKLM" ? "HKLM" : "HKCU",
                    Category = SafeText(s.Category, "Other")
                });

            var ob = src.ObsConfig ?? new ObsConfigInfo();
            o.ObsConfig = new ObsConfigInfo
            {
                IsInstalled = ob.IsInstalled,
                ProfileName = "",
                Encoder = SafeToken.IsMatch(ob.Encoder ?? "") ? ob.Encoder : "custom",
                Preset = SafeToken.IsMatch(ob.Preset ?? "") ? ob.Preset : "custom",
                RateControl = SafeToken.IsMatch(ob.RateControl ?? "") ? ob.RateControl : "custom",
                Lookahead = ob.Lookahead,
                ReplayBufferEnabled = ob.ReplayBufferEnabled
            };

            // Games: stable pseudonyms; the same mapping is applied to the DirectX preference keys.
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int gi = 0;
            Func<string, string> pseudo = delegate (string path)
            {
                string key = path ?? "";
                string val;
                if (!map.TryGetValue(key, out val)) { val = "game-" + (++gi) + ".exe"; map[key] = val; }
                return val;
            };
            foreach (var g in src.DiscoveredGameExes) o.DiscoveredGameExes.Add(pseudo(g));
            foreach (var kv in src.DirectXFlipPreferences)
            {
                string outKey = string.Equals(kv.Key, "DirectXUserGlobalSettings", StringComparison.OrdinalIgnoreCase)
                    ? "DirectXUserGlobalSettings" : pseudo(kv.Key);
                o.DirectXFlipPreferences[outKey] = SanitizePrefString(kv.Value);
            }

            foreach (var s in src.Sensors)
            {
                if (!AllowedSensorKeys.Contains(s.Key ?? "")) continue;
                o.Sensors.Add(new SensorReading
                {
                    Key = s.Key,
                    Subsystem = SafeText(s.Subsystem, ""),
                    Source = SafeText(s.Source, ""),
                    Availability = s.Availability,
                    NumericValue = s.NumericValue,
                    StringValue = SafeText(s.StringValue, ""),
                    Units = SafeText(s.Units, ""),
                    TimestampUtc = s.TimestampUtc.Date,
                    IsValid = s.IsValid,
                    Note = ""
                });
            }
            return o;
        }
    }
}
