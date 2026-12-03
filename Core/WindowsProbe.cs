using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace Eve.Core
{
    public class WindowsSystemProbe : ISystemProbe
    {
        public string ProviderKind { get { return "Live"; } }

        readonly object _staticLock = new object();
        bool _hasStaticCache = false;
        DateTime _staticCapturedAtUtc;
        DateTime _semiStaticCapturedAtUtc;
        int _cachedScreenCount = -1;
        CpuInfo _cachedCpu;
        int _cachedRamSpeedMHz;
        List<GpuInfo> _cachedGpus;
        Dictionary<string, int> _cachedLetterToDisk;
        Dictionary<int, Tuple<string, string, string>> _cachedDiskStatic;
        Dictionary<int, bool?> _cachedTrim;

        public void InvalidateStaticCache()
        {
            lock (_staticLock) { _hasStaticCache = false; _cachedScreenCount = -1; }
            NvmlNative.InvalidateCache();
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [StructLayout(LayoutKind.Sequential)]
        struct STORAGE_PROPERTY_QUERY { public int PropertyId; public int QueryType; public int AdditionalParameters; }

        [StructLayout(LayoutKind.Sequential)]
        struct DEVICE_TRIM_DESCRIPTOR { public int Version; public int Size; public byte TrimEnabled; }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, ref STORAGE_PROPERTY_QUERY lpInBuffer, int nInBufferSize, out DEVICE_TRIM_DESCRIPTOR lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        static bool? QueryDiskTrimSupported(int diskNumber)
        {
            if (diskNumber < 0) return null;
            IntPtr h = CreateFile(@"\\.\PhysicalDrive" + diskNumber, 0, 3 /* FILE_SHARE_READ | FILE_SHARE_WRITE */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
            if (h == IntPtr.Zero || h.ToInt64() == -1) return null;
            try
            {
                var q = new STORAGE_PROPERTY_QUERY { PropertyId = 8 /* StorageDeviceTrimProperty */, QueryType = 0 };
                DEVICE_TRIM_DESCRIPTOR desc;
                int bytes;
                if (DeviceIoControl(h, 0x002D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, ref q, Marshal.SizeOf(typeof(STORAGE_PROPERTY_QUERY)), out desc, Marshal.SizeOf(typeof(DEVICE_TRIM_DESCRIPTOR)), out bytes, IntPtr.Zero))
                    return desc.TrimEnabled != 0;
            }
            catch { }
            finally { CloseHandle(h); }
            return null;
        }

        static object ReadReg(RegistryHive hive, string subKey, string name)
        {
            try
            {
                using (var b = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (var k = b.OpenSubKey(subKey))
                    return k != null ? k.GetValue(name) : null;
            }
            catch { return null; }
        }

        static bool IsElevatedProcess()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        static bool? CheckActiveGpuMsiCore(string vendorHex)
        {
            try
            {
                using (var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var pci = b.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI"))
                {
                    if (pci == null) return null;
                    bool foundDisplay = false;
                    foreach (var dev in pci.GetSubKeyNames())
                    {
                        if (!dev.StartsWith(vendorHex, StringComparison.OrdinalIgnoreCase)) continue;
                        using (var devKey = pci.OpenSubKey(dev))
                        {
                            if (devKey == null) continue;
                            foreach (var inst in devKey.GetSubKeyNames())
                            {
                                using (var instKey = devKey.OpenSubKey(inst))
                                {
                                    if (instKey == null) continue;
                                    var cls = instKey.GetValue("Class") as string;
                                    var svc = instKey.GetValue("Service") as string;
                                    if (!string.Equals(cls, "Display", StringComparison.OrdinalIgnoreCase) &&
                                        !string.Equals(svc, "nvlddmkm", StringComparison.OrdinalIgnoreCase) &&
                                        !string.Equals(svc, "amdwddmg", StringComparison.OrdinalIgnoreCase))
                                        continue;
                                    foundDisplay = true;
                                    using (var aff = instKey.OpenSubKey(@"Device Parameters\Interrupt Management\Affinity Policy"))
                                    {
                                        if (aff == null) continue;
                                        var pol = aff.GetValue("DevicePolicy");
                                        var mask = aff.GetValue("AssignmentSetOverride") as byte[];
                                        if (pol is int && (int)pol == 4 && mask != null && mask.Length > 0 && mask[0] > 1)
                                            return true;
                                    }
                                }
                            }
                        }
                    }
                    return foundDisplay ? (bool?)false : null;
                }
            }
            catch { return null; }
        }

        public SystemCapabilities Discover()
        {
            var cap = new SystemCapabilities { CapturedAt = DateTime.UtcNow };

            // Form factor & battery
            try
            {
                SYSTEM_POWER_STATUS sps;
                if (GetSystemPowerStatus(out sps))
                {
                    bool hasBattery = (sps.BatteryFlag & 128) == 0 && sps.BatteryFlag != 255;
                    cap.FormFactor = hasBattery ? FormFactor.Laptop : FormFactor.Desktop;
                    cap.OnBatteryPower = hasBattery && sps.ACLineStatus == 0;
                }
            }
            catch { cap.FormFactor = FormFactor.Unknown; }

            // Memory (physical RAM + Windows commit headroom)
            try
            {
                var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                if (GlobalMemoryStatusEx(ref ms))
                {
                    cap.TotalRamGB = Math.Round(ms.ullTotalPhys / 1073741824.0, 1);
                    cap.AvailableRamGB = Math.Round(ms.ullAvailPhys / 1073741824.0, 1);
                    cap.TotalCommitLimitGB = Math.Round(ms.ullTotalPageFile / 1073741824.0, 1);
                    cap.AvailableCommitGB = Math.Round(ms.ullAvailPageFile / 1073741824.0, 1);
                }
            }
            catch { }

            // CPU, RAM speed, static GPU list, & static Storage partition/TRIM mapping (cached once per probe instance)
            // Automatically invalidated when display topology count changes or InvalidateStaticCache() is called.
            int curScreenCount = 0;
            try { curScreenCount = System.Windows.Forms.Screen.AllScreens.Length; } catch { }
            Dictionary<string, int> letterToDisk;
            Dictionary<int, Tuple<string, string, string>> diskStatic;
            Dictionary<int, bool?> trimCache;
            bool staticFromCache = false;
            lock (_staticLock)
            {
                if (_hasStaticCache && _cachedScreenCount >= 0 && curScreenCount > 0 && curScreenCount != _cachedScreenCount)
                    _hasStaticCache = false;

                if (!_hasStaticCache)
                {
                    var cpuTmp = new CpuInfo();
                    int ramTmp = 0;
                    var gpusTmp = new List<GpuInfo>();
                    var l2dTmp = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var dStatTmp = new Dictionary<int, Tuple<string, string, string>>();
                    var trimTmp = new Dictionary<int, bool?>();

                    System.Threading.Tasks.Parallel.Invoke(
                        () =>
                        {
                            try
                            {
                                using (var s = new ManagementObjectSearcher("SELECT Name, Manufacturer, NumberOfCores, NumberOfLogicalProcessors, L3CacheSize, MaxClockSpeed FROM Win32_Processor"))
                                foreach (ManagementObject o in s.Get())
                                {
                                    cpuTmp.Name = (o["Name"] ?? "Unknown").ToString().Trim();
                                    string mfg = (o["Manufacturer"] ?? "").ToString();
                                    cpuTmp.Vendor = mfg.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 ? "AMD"
                                        : (mfg.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0 ? "Intel" : "Unknown");
                                    cpuTmp.PhysicalCores = Convert.ToInt32(o["NumberOfCores"] ?? 0);
                                    cpuTmp.LogicalThreads = Convert.ToInt32(o["NumberOfLogicalProcessors"] ?? 0);
                                    cpuTmp.HasSmt = cpuTmp.LogicalThreads > cpuTmp.PhysicalCores;
                                    cpuTmp.L3CacheKB = Convert.ToInt32(o["L3CacheSize"] ?? 0);
                                    cpuTmp.MaxClockMHz = Convert.ToInt32(o["MaxClockSpeed"] ?? 0);
                                    cpuTmp.IsHybrid = (cpuTmp.Vendor == "Intel" && cpuTmp.Name.IndexOf("12", StringComparison.Ordinal) >= 0) ||
                                                      (cpuTmp.Vendor == "Intel" && (cpuTmp.Name.Contains("13th") || cpuTmp.Name.Contains("14th") || cpuTmp.Name.Contains("Ultra")));
                                    break;
                                }
                            }
                            catch { }
                        },
                        () =>
                        {
                            try
                            {
                                using (var s = new ManagementObjectSearcher("SELECT ConfiguredClockSpeed FROM Win32_PhysicalMemory"))
                                foreach (ManagementObject o in s.Get())
                                {
                                    int spd = Convert.ToInt32(o["ConfiguredClockSpeed"] ?? 0);
                                    if (spd > 0) { ramTmp = spd; break; }
                                }
                            }
                            catch { }
                        },
                        () =>
                        {
                            try
                            {
                                using (var s = new ManagementObjectSearcher("SELECT Name, DriverVersion, AdapterCompatibility, PNPDeviceID FROM Win32_VideoController"))
                                foreach (ManagementObject o in s.Get())
                                {
                                    string name = (o["Name"] ?? "Unknown").ToString().Trim();
                                    string vendor = name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0 ? "NVIDIA"
                                        : (name.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0 ? "AMD"
                                        : (name.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0 ? "Intel" : "Unknown"));
                                    bool isIgpu = (vendor == "Intel" && !name.Contains("Arc")) ||
                                                  (vendor == "AMD" && (name.Equals("AMD Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) || name.Contains("Vega 8") || name.Contains("780M")));
                                    gpusTmp.Add(new GpuInfo
                                    {
                                        Name = name,
                                        Vendor = vendor,
                                        DriverVersion = (o["DriverVersion"] ?? "Unknown").ToString(),
                                        PnpDeviceId = (o["PNPDeviceID"] ?? "").ToString(),
                                        IsIntegrated = isIgpu,
                                        MsiCustomAffinity = vendor == "NVIDIA" ? CheckActiveGpuMsiCore("VEN_10DE") : (vendor == "AMD" ? CheckActiveGpuMsiCore("VEN_1002") : null)
                                    });
                                }
                            }
                            catch { }
                        },
                        () =>
                        {
                            try
                            {
                                using (var sPart = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DriveLetter, DiskNumber FROM MSFT_Partition"))
                                foreach (ManagementObject p in sPart.Get())
                                {
                                    var dlObj = p["DriveLetter"];
                                    var dnObj = p["DiskNumber"];
                                    if (dlObj != null && dnObj != null)
                                    {
                                        string dl = dlObj.ToString().Trim('\0', ' ');
                                        int dn = Convert.ToInt32(dnObj);
                                        if (!string.IsNullOrEmpty(dl) && dl != "\0") l2dTmp[dl] = dn;
                                    }
                                }
                                using (var sDisk = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId, FriendlyName, MediaType, BusType FROM MSFT_PhysicalDisk"))
                                foreach (ManagementObject d in sDisk.Get())
                                {
                                    int idNum;
                                    if (!int.TryParse((d["DeviceId"] ?? "").ToString(), out idNum)) continue;
                                    string model = (d["FriendlyName"] ?? "").ToString().Trim();
                                    int mt = d["MediaType"] != null ? Convert.ToInt32(d["MediaType"]) : 0;
                                    int bt = d["BusType"] != null ? Convert.ToInt32(d["BusType"]) : 0;
                                    string media = mt == 4 ? "SSD" : (mt == 3 ? "HDD" : (mt == 5 ? "SCM" : "Unknown"));
                                    string bus = bt == 17 ? "NVMe" : (bt == 11 ? "SATA" : (bt == 7 ? "USB" : (bt == 10 ? "SAS" : "Unknown")));
                                    dStatTmp[idNum] = Tuple.Create(model, media, bus);
                                    trimTmp[idNum] = QueryDiskTrimSupported(idNum);
                                }
                            }
                            catch { }
                        });

                    _cachedCpu = cpuTmp;
                    _cachedRamSpeedMHz = ramTmp;
                    _cachedGpus = gpusTmp;
                    _cachedLetterToDisk = l2dTmp;
                    _cachedDiskStatic = dStatTmp;
                    _cachedTrim = trimTmp;
                    _cachedScreenCount = curScreenCount;
                    _staticCapturedAtUtc = DateTime.UtcNow;
                    _semiStaticCapturedAtUtc = _staticCapturedAtUtc;
                    _hasStaticCache = true;
                }
                else
                {
                    staticFromCache = true;
                }

                cap.Cpu = new CpuInfo
                {
                    Name = _cachedCpu.Name, Vendor = _cachedCpu.Vendor, PhysicalCores = _cachedCpu.PhysicalCores,
                    LogicalThreads = _cachedCpu.LogicalThreads, HasSmt = _cachedCpu.HasSmt, L3CacheKB = _cachedCpu.L3CacheKB,
                    MaxClockMHz = _cachedCpu.MaxClockMHz, IsHybrid = _cachedCpu.IsHybrid
                };
                cap.RamSpeedMHz = _cachedRamSpeedMHz;
                foreach (var g in _cachedGpus)
                    cap.Gpus.Add(new GpuInfo { Name = g.Name, Vendor = g.Vendor, DriverVersion = g.DriverVersion, PnpDeviceId = g.PnpDeviceId, IsIntegrated = g.IsIntegrated, MsiCustomAffinity = g.MsiCustomAffinity });
                letterToDisk = _cachedLetterToDisk;
                diskStatic = _cachedDiskStatic;
                trimCache = _cachedTrim;
                cap.Freshness.StaticTopologyCapturedAtUtc = _staticCapturedAtUtc;
                cap.Freshness.SemiStaticDriverCapturedAtUtc = _semiStaticCapturedAtUtc;
                cap.Freshness.StaticTopologyFromCache = staticFromCache;
            }

            // Collect live sensors, storage health, & Windows service telemetry concurrently (overlapping PDH wait with WMI!)
            var diskHealth = new Dictionary<int, string>();
            var auditedServices = new List<ServiceTelemetryInfo>();
            System.Threading.Tasks.Parallel.Invoke(
                () => SensorHub.CollectRelevant(cap),
                () =>
                {
                    try
                    {
                        using (var sDisk = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId, HealthStatus FROM MSFT_PhysicalDisk"))
                        foreach (ManagementObject d in sDisk.Get())
                        {
                            int idNum;
                            if (!int.TryParse((d["DeviceId"] ?? "").ToString(), out idNum)) continue;
                            int hs = d["HealthStatus"] != null ? Convert.ToInt32(d["HealthStatus"]) : 5;
                            diskHealth[idNum] = hs == 0 ? "Healthy" : (hs == 1 ? "Warning" : (hs == 2 ? "Unhealthy" : "Unknown"));
                        }
                    }
                    catch { }
                },
                () =>
                {
                    try
                    {
                        using (var ss = new ManagementObjectSearcher("SELECT Name, StartMode, State, ProcessId FROM Win32_Service WHERE Name='DiagTrack' OR Name='SysMain'"))
                        foreach (ManagementObject o in ss.Get())
                        {
                            var stInfo = new ServiceTelemetryInfo
                            {
                                Name = (o["Name"] ?? "").ToString(),
                                StartMode = (o["StartMode"] ?? "Unknown").ToString(),
                                State = (o["State"] ?? "Unknown").ToString(),
                                ProcessId = o["ProcessId"] != null ? Convert.ToInt32(o["ProcessId"]) : 0
                            };
                            if (stInfo.ProcessId > 0)
                            {
                                try
                                {
                                    using (var sp = Process.GetProcessById(stInfo.ProcessId))
                                    {
                                        stInfo.WorkingSetMB = Math.Round(sp.WorkingSet64 / 1048576.0, 1);
                                        stInfo.CpuSeconds = Math.Round(sp.TotalProcessorTime.TotalSeconds, 1);
                                    }
                                }
                                catch { }
                            }
                            auditedServices.Add(stInfo);
                        }
                    }
                    catch { }
                });
            cap.AuditedServices.AddRange(auditedServices);

            if (cap.PrimaryGpu != null && (cap.PrimaryGpu.IsThermallyThrottled == true || (cap.PrimaryGpu.TempC.HasValue && cap.PrimaryGpu.TempC.Value >= 83.0)))
                cap.IsThermallyConstrained = true;

            // Displays
            try
            {
                foreach (var scr in System.Windows.Forms.Screen.AllScreens)
                {
                    var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf(typeof(DEVMODE)) };
                    if (EnumDisplaySettings(scr.DeviceName, -1, ref dm))
                    {
                        cap.Displays.Add(new DisplayDeviceInfo
                        {
                            Name = scr.DeviceName.Replace(@"\\.\", ""),
                            Width = dm.dmPelsWidth,
                            Height = dm.dmPelsHeight,
                            RefreshHz = dm.dmDisplayFrequency,
                            IsPrimary = scr.Primary
                        });
                    }
                }
                cap.Displays = cap.Displays.OrderByDescending(d => d.IsPrimary).ToList();
            }
            catch { }

            // Storage volumes combined with cached static disk metadata + live health
            try
            {
                foreach (var di in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
                {
                    string dl = di.Name.Substring(0, 1);
                    int dn = -1;
                    Tuple<string, string, string> meta = null;
                    string health = "Unknown";
                    bool? trimSup = null;
                    if (letterToDisk.TryGetValue(dl, out dn))
                    {
                        diskStatic.TryGetValue(dn, out meta);
                        string h; if (diskHealth.TryGetValue(dn, out h)) health = h;
                        trimCache.TryGetValue(dn, out trimSup);
                    }
                    cap.Drives.Add(new StorageInfo
                    {
                        DriveLetter = dl,
                        DiskNumber = dn,
                        Model = meta != null ? meta.Item1 : "",
                        MediaType = meta != null ? meta.Item2 : "Unknown",
                        BusType = meta != null ? meta.Item3 : "Unknown",
                        HealthStatus = health,
                        TrimSupported = trimSup,
                        SizeGB = Math.Round(di.TotalSize / 1073741824.0, 1),
                        FreeGB = Math.Round(di.AvailableFreeSpace / 1073741824.0, 1)
                    });
                }
            }
            catch { }

            // Active network interfaces (fast managed API, zero WMI overhead)
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                    bool isEth = ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet ||
                                 ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet ||
                                 ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.FastEthernetT;
                    string spd = ni.Speed >= 1000000000 ? (Math.Round(ni.Speed / 1e9, 1) + " Gbps") : (Math.Round(ni.Speed / 1e6, 0) + " Mbps");
                    var netInfo = new NetworkInfo
                    {
                        Name = ni.Name,
                        Description = ni.Description,
                        IsEthernet = isEth,
                        LinkSpeed = spd
                    };
                    if (isEth) ProbeEthernetAdapterPowerSettings(ni.Id, netInfo);
                    cap.Networks.Add(netInfo);
                }
            }
            catch { }

            // OS & Registry state
            cap.Os.IsElevated = IsElevatedProcess();
            cap.Os.BuildNumber = Environment.OSVersion.Version.Build;
            var activeGuid = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes", "ActivePowerScheme") as string;
            cap.Os.ActivePowerPlanGuid = activeGuid ?? "";
            if (!string.IsNullOrEmpty(activeGuid))
            {
                var fn = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\" + activeGuid, "FriendlyName") as string;
                if (fn != null && fn.Contains(",")) fn = fn.Substring(fn.LastIndexOf(',') + 1);
                cap.Os.ActivePowerPlanName = !string.IsNullOrEmpty(fn) ? fn : activeGuid;

                // Read active power scheme AC Core Parking minimum cores (CPMINCORES: 0..100; 100 = all cores unparked on AC)
                const string procSub = "54533251-82be-4824-96c1-47b60b740d00";
                const string cpMin = "0cc5b647-c1df-4637-891a-dec35c318583";
                object cpVal = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\" + activeGuid + @"\" + procSub + @"\" + cpMin, "ACSettingIndex")
                               ?? ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\" + procSub + @"\" + cpMin + @"\DefaultPowerSchemeValues\" + activeGuid, "ACSettingIndex");
                if (cpVal is int) cap.Os.AcCoreParkingMinPct = (int)cpVal;
            }

            var hvci = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled");
            cap.Os.HvciEnabled = hvci is int ? ((int)hvci == 1) : (bool?)null;

            var gm = ReadReg(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode");
            cap.Os.GameModeEnabled = gm is int ? ((int)gm == 1) : (bool?)null;

            var gb = ReadReg(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "UseNexusForGameBarEnabled");
            cap.Os.GameBarEnabled = gb is int ? ((int)gb == 1) : (bool?)null;

            var chromeBg = ReadReg(RegistryHive.CurrentUser, @"SOFTWARE\Policies\Google\Chrome", "BackgroundModeEnabled");
            cap.Os.ChromeBackgroundModeEnabled = chromeBg is int ? ((int)chromeBg != 0) : (bool?)null;
            var edgeBg = ReadReg(RegistryHive.CurrentUser, @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled");
            cap.Os.EdgeBackgroundModeEnabled = edgeBg is int ? ((int)edgeBg != 0) : (bool?)null;
            var braveBg = ReadReg(RegistryHive.CurrentUser, @"SOFTWARE\Policies\BraveSoftware\Brave", "BackgroundModeEnabled");
            cap.Os.BraveBackgroundModeEnabled = braveBg is int ? ((int)braveBg != 0) : (bool?)null;

            var dvr = ReadReg(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled");
            cap.Os.GameDvrEnabled = dvr is int ? ((int)dvr == 1) : (bool?)null;

            var hags = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode");
            cap.Os.HagsEnabled = hags is int ? ((int)hags == 2) : (bool?)null;

            var mpo = ReadReg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode");
            cap.Os.MpoDisabled = mpo is int ? ((int)mpo == 5) : (bool?)null;

            var trim = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableDeleteNotify");
            if (trim is int) cap.Os.TrimDisabled = ((int)trim != 0);

            var fseMode = ReadReg(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehaviorMode");
            var fseHonor = ReadReg(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_HonorUserFSEBehaviorMode");
            var dxgiHonor = ReadReg(RegistryHive.CurrentUser, @"System\GameConfigStore", "GameDVR_DXGIHonorFSEWindowsCompatible");
            cap.Os.FseGloballyDisabled = ((fseMode is int && (int)fseMode == 2) ||
                                          (fseHonor is int && (int)fseHonor == 1) ||
                                          (dxgiHonor is int && (int)dxgiHonor == 1));

            // Check per-executable AppCompatFlags\Layers for intentional per-app DXGI FSO compatibility overrides
            try
            {
                using (var ak = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64).OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"))
                    if (ak != null)
                        foreach (var vn in ak.GetValueNames())
                        {
                            string v = ak.GetValue(vn) as string;
                            if (!string.IsNullOrEmpty(v) && v.IndexOf("DISABLEDXMAXIMIZEDWINDOWEDMODE", StringComparison.OrdinalIgnoreCase) >= 0)
                                cap.FseCompatOverrides.Add(Path.GetFileName(vn));
                        }
            }
            catch { }

            var pt = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff");
            cap.Os.PowerThrottlingOff = pt is int ? ((int)pt == 1) : (bool?)null;

            var gtr = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests");
            cap.Os.GlobalTimerRes = gtr is int ? ((int)gtr == 1) : (bool?)null;

            var sm = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\SysMain", "Start");
            cap.Os.SysMainDisabled = sm is int ? ((int)sm == 4) : (bool?)null;

            var dt = ReadReg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start");
            cap.Os.DiagTrackDisabled = dt is int ? ((int)dt == 4) : (bool?)null;

            // DirectX UserGpuPreferences (per-app + Win11 22H2+ global DirectXUserGlobalSettings)
            try
            {
                using (var k = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64).OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences"))
                    if (k != null)
                        foreach (var vn in k.GetValueNames())
                        {
                            var val = k.GetValue(vn) as string;
                            if (!string.IsNullOrEmpty(val)) cap.DirectXFlipPreferences[vn] = val;
                        }
            }
            catch { }

            if (cap.Os.BuildNumber >= 22621)
            {
                string gset;
                if (cap.DirectXFlipPreferences.TryGetValue("DirectXUserGlobalSettings", out gset))
                    cap.Os.Win11WindowedGamesEnabled = DirectXFlipModelRule.HasSwapEffectUpgrade(gset);
            }

            // Audio APO
            try
            {
                using (var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SOFTWARE\EqualizerAPO\Child APOs"))
                    if (k != null) cap.Audio.EqualizerApoHooks = k.GetSubKeyNames().Length;
            }
            catch { }

            // Running processes + aggregated RAM footprint (for memory pressure attribution)
            try
            {
                var allProcs = Process.GetProcesses();
                var memMap = new Dictionary<string, ProcessMemoryGroup>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in allProcs)
                {
                    try
                    {
                        string pn = p.ProcessName;
                        double mb = p.WorkingSet64 / (1024.0 * 1024.0);
                        ProcessMemoryGroup grp;
                        if (!memMap.TryGetValue(pn, out grp))
                        {
                            grp = new ProcessMemoryGroup { ProcessName = pn };
                            memMap[pn] = grp;
                        }
                        grp.InstanceCount++;
                        grp.TotalWorkingSetMB += mb;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
                cap.RunningProcesses = memMap.Keys.ToList();
                cap.TopMemoryProcesses = memMap.Values
                    .OrderByDescending(g => g.TotalWorkingSetMB)
                    .Take(8)
                    .Select(g => new ProcessMemoryGroup { ProcessName = g.ProcessName, InstanceCount = g.InstanceCount, TotalWorkingSetMB = Math.Round(g.TotalWorkingSetMB, 1) })
                    .ToList();
            }
            catch { }

            // Startup entries (basename + category only; never stores full personal paths)
            ReadStartupEntries(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "HKCU", cap.StartupEntries);
            ReadStartupEntries(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "HKLM", cap.StartupEntries);

            // OBS Studio configuration inspection (read-only, never reads stream keys or personal paths)
            InspectObsConfig(cap.ObsConfig);

            cap.Freshness.ConfigurationCapturedAtUtc = FixCompiler.UtcNow();
            cap.Freshness.DynamicTelemetryCapturedAtUtc = DateTime.UtcNow;
            cap.Freshness.TelemetryFromCache = false;
            var pg = cap.PrimaryGpu;
            cap.MachineFingerprint = string.Format("{0}|{1}|{2}|{3:0}GB|b{4}|{5}|{6}disp",
                cap.Cpu.Name, pg != null ? pg.Name : "NoGPU", pg != null ? pg.DriverVersion : "",
                cap.TotalRamGB, cap.Os.BuildNumber, cap.FormFactor, cap.Displays.Count);
            return cap;
        }

        static void ReadStartupEntries(RegistryHive hive, string subKey, string scope, List<StartupEntryInfo> target)
        {
            try
            {
                using (var b = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (var k = b.OpenSubKey(subKey))
                {
                    if (k == null) return;
                    foreach (var name in k.GetValueNames())
                    {
                        var val = k.GetValue(name) as string;
                        if (string.IsNullOrWhiteSpace(val)) continue;
                        string exe = ExtractExeBasename(val);
                        target.Add(new StartupEntryInfo
                        {
                            Name = name,
                            ExecutableName = exe,
                            Scope = scope,
                            Category = ClassifyStartup(name, exe)
                        });
                    }
                }
            }
            catch { }
        }

        static string ExtractExeBasename(string cmdLine)
        {
            string s = cmdLine.Trim();
            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                if (end > 1) s = s.Substring(1, end - 1);
            }
            else
            {
                int sp = s.IndexOf(' ');
                if (sp > 0) s = s.Substring(0, sp);
            }
            try { return Path.GetFileName(s); } catch { return s; }
        }

        static string ClassifyStartup(string name, string exe)
        {
            string joined = (name + " " + exe).ToLowerInvariant();
            if (joined.Contains("steam") || joined.Contains("epic") || joined.Contains("eadesktop") || joined.Contains("riot") || joined.Contains("battle.net") || joined.Contains("ubisoft") || joined.Contains("gog"))
                return "Launcher";
            if (joined.Contains("icue") || joined.Contains("razer") || joined.Contains("synapse") || joined.Contains("lghub") || joined.Contains("armoury") || joined.Contains("dragoncenter") || joined.Contains("nzxt") || joined.Contains("steelseries"))
                return "OEM";
            if (joined.Contains("onedrive") || joined.Contains("dropbox") || joined.Contains("googledrive"))
                return "CloudSync";
            if (joined.Contains("discord") || joined.Contains("medal") || joined.Contains("overwolf") || joined.Contains("obs"))
                return "Overlay";
            return "Other";
        }

        static void InspectObsConfig(ObsConfigInfo obs)
        {
            try
            {
                string profilesDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio", "basic", "profiles");
                if (!Directory.Exists(profilesDir)) return;
                obs.IsInstalled = true;
                var iniFiles = Directory.GetFiles(profilesDir, "basic.ini", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .ToList();
                if (iniFiles.Count == 0) return;

                string ini = iniFiles[0];
                obs.BasicIniPath = ini;
                obs.ProfileName = Path.GetFileName(Path.GetDirectoryName(ini));
                string curSec = "";
                string simpleEnc = "", simpleKey = "";
                string advEnc = "", advKey = "";
                foreach (var rawLine in File.ReadAllLines(ini))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith("[") && line.EndsWith("]"))
                    {
                        curSec = line.Substring(1, line.Length - 2).Trim();
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    if (curSec.Equals("Output", StringComparison.OrdinalIgnoreCase) && key.Equals("Mode", StringComparison.OrdinalIgnoreCase))
                        obs.OutputMode = val;
                    else if (curSec.Equals("SimpleOutput", StringComparison.OrdinalIgnoreCase) && (key.Equals("RecEncoder", StringComparison.OrdinalIgnoreCase) || key.Equals("SimpleOutputRecEncoder", StringComparison.OrdinalIgnoreCase) || key.Equals("StreamEncoder", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (string.IsNullOrEmpty(simpleEnc) || key.IndexOf("RecEncoder", StringComparison.OrdinalIgnoreCase) >= 0)
                        { simpleEnc = val; simpleKey = key; }
                    }
                    else if (curSec.Equals("AdvOut", StringComparison.OrdinalIgnoreCase) && (key.Equals("RecEncoder", StringComparison.OrdinalIgnoreCase) || key.Equals("Encoder", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (string.IsNullOrEmpty(advEnc) || key.Equals("RecEncoder", StringComparison.OrdinalIgnoreCase))
                        { advEnc = val; advKey = key; }
                    }
                    else if (key.Equals("RecRB", StringComparison.OrdinalIgnoreCase))
                    {
                        obs.ReplayBufferEnabled = val.Equals("true", StringComparison.OrdinalIgnoreCase);
                    }
                }
                if (obs.OutputMode.Equals("Advanced", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(advEnc))
                { obs.Encoder = advEnc; obs.EncoderSection = "AdvOut"; obs.EncoderKeyName = advKey; }
                else if (obs.OutputMode.Equals("Simple", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(simpleEnc))
                { obs.Encoder = simpleEnc; obs.EncoderSection = "SimpleOutput"; obs.EncoderKeyName = simpleKey; }
                else if (!string.IsNullOrEmpty(advEnc))
                { obs.Encoder = advEnc; obs.EncoderSection = "AdvOut"; obs.EncoderKeyName = advKey; }
                else if (!string.IsNullOrEmpty(simpleEnc))
                { obs.Encoder = simpleEnc; obs.EncoderSection = "SimpleOutput"; obs.EncoderKeyName = simpleKey; }

                // Also check recordEncoder.json if present for NVENC preset / rate_control / lookahead
                string encJson = Path.Combine(Path.GetDirectoryName(ini), "recordEncoder.json");
                if (File.Exists(encJson))
                {
                    obs.EncoderJsonPath = encJson;
                    string txt = File.ReadAllText(encJson);
                    if (txt.IndexOf("\"rate_control\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (txt.IndexOf("CQP", StringComparison.OrdinalIgnoreCase) >= 0) obs.RateControl = "CQP";
                        else if (txt.IndexOf("CBR", StringComparison.OrdinalIgnoreCase) >= 0) obs.RateControl = "CBR";
                        else if (txt.IndexOf("VBR", StringComparison.OrdinalIgnoreCase) >= 0) obs.RateControl = "VBR";
                    }
                    for (int p = 1; p <= 7; p++)
                        if (txt.IndexOf("\"p" + p + "\"", StringComparison.OrdinalIgnoreCase) >= 0) obs.Preset = "P" + p;
                    if (txt.IndexOf("\"lookahead\":true", StringComparison.OrdinalIgnoreCase) >= 0 || txt.IndexOf("\"lookahead\": true", StringComparison.OrdinalIgnoreCase) >= 0)
                        obs.Lookahead = true;
                    else if (txt.IndexOf("\"lookahead\":false", StringComparison.OrdinalIgnoreCase) >= 0 || txt.IndexOf("\"lookahead\": false", StringComparison.OrdinalIgnoreCase) >= 0)
                        obs.Lookahead = false;
                }
            }
            catch { }
        }

        static void ProbeEthernetAdapterPowerSettings(string interfaceId, NetworkInfo info)
        {
            if (string.IsNullOrWhiteSpace(interfaceId) || info == null) return;
            try
            {
                const string classBase = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
                using (var cls = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(classBase))
                {
                    if (cls == null) return;
                    foreach (var sub in cls.GetSubKeyNames())
                    {
                        if (sub.Length != 4) continue;
                        int num;
                        if (!int.TryParse(sub, out num)) continue;
                        using (var nk = cls.OpenSubKey(sub))
                        {
                            if (nk == null) continue;
                            var netCfgId = nk.GetValue("NetCfgInstanceId") as string;
                            if (!string.Equals(netCfgId, interfaceId, StringComparison.OrdinalIgnoreCase)) continue;
                            info.RegistrySubKey = classBase + @"\" + sub;
                            object eee = nk.GetValue("*EEE");
                            string eeeParam = "*EEE";
                            if (eee == null)
                            {
                                eee = nk.GetValue("EEELinkAdvertisement");
                                if (eee != null) eeeParam = "EEELinkAdvertisement";
                            }
                            if (eee != null)
                            {
                                info.EeeParamName = eeeParam;
                                string s = eee.ToString().Trim();
                                info.EeeEnabled = (s != "0");
                                using (var ek = nk.OpenSubKey(@"Ndi\params\" + eeeParam + @"\enum"))
                                    info.EeeValidated = (ek != null && ek.GetValue("0") != null);
                            }
                            var rss = nk.GetValue("*RSS");
                            if (rss != null)
                            {
                                string s = rss.ToString().Trim();
                                info.RssEnabled = (s == "1");
                                using (var rk = nk.OpenSubKey(@"Ndi\params\*RSS\enum"))
                                    info.RssValidated = (rk != null && rk.GetValue("1") != null);
                            }
                            return;
                        }
                    }
                }
            }
            catch { }
        }

        public PerformanceBaseline CaptureBaseline()
        {
            var cap = Discover();
            var g = cap.PrimaryGpu;
            return new PerformanceBaseline
            {
                CapturedAtUtc = DateTime.UtcNow,
                GpuTempC = g != null ? g.TempC : null,
                GpuPowerW = g != null ? g.PowerDrawW : null,
                GpuClockMHz = g != null ? g.ClockMHz : null,
                GpuUtilPct = g != null ? g.UtilPct : null,
                AvailableRamGB = cap.AvailableRamGB,
                BackgroundProcessCount = cap.RunningProcesses.Count
            };
        }
    }

    public class WindowsSystemMutator : ISystemMutator, INvidiaDrsMutator, IAppConfigMutator
    {
        public bool IsSimulationOnly { get { return false; } }

        public bool TryGetGlobalPowerMode(out int mode)
        {
            string branch;
            return NvidiaDrsApi.TryReadGlobalState(out branch, out mode) && mode >= 0;
        }

        public bool SetGlobalPowerMode(int mode, bool dryRun, out string error)
        {
            return NvidiaDrsApi.TrySetGlobalPowerMode(mode, dryRun, out error);
        }

        public bool TryGetGlobalSetting(uint settingId, out uint value)
        {
            return NvidiaDrsApi.TryReadGlobalSetting(settingId, out value);
        }

        public bool SetGlobalSetting(uint settingId, uint value, bool dryRun, out string error)
        {
            return NvidiaDrsApi.TrySetGlobalSetting(settingId, value, dryRun, out error);
        }

        public bool TryGetAppSetting(string appExeName, uint settingId, out bool existed, out uint value)
        {
            return NvidiaDrsApi.TryReadAppSetting(appExeName, settingId, out existed, out value);
        }

        public bool SetAppSetting(string appExeName, uint settingId, uint value, bool dryRun, out string error)
        {
            return NvidiaDrsApi.TrySetAppSetting(appExeName, settingId, value, dryRun, out error);
        }

        public bool DeleteAppSetting(string appExeName, uint settingId, bool dryRun, out string error)
        {
            return NvidiaDrsApi.TryDeleteAppSetting(appExeName, settingId, dryRun, out error);
        }

        public static bool IsAuthorizedObsProfilePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string full = Path.GetFullPath(path);
                if (full.Contains("..")) return false;
                string fileName = Path.GetFileName(full);
                if (!string.Equals(fileName, "basic.ini", StringComparison.OrdinalIgnoreCase)) return false;
                string appData = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio", "basic", "profiles"));
                return full.StartsWith(appData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public bool TryReadObsKey(string filePath, string key, out string value)
        {
            value = "";
            if (!IsAuthorizedObsProfilePath(filePath) || string.IsNullOrWhiteSpace(key) || !File.Exists(filePath)) return false;
            try
            {
                foreach (var raw in File.ReadAllLines(filePath))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    if (raw.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    {
                        value = raw.Substring(eq + 1).Trim();
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public bool WriteObsKey(string filePath, string key, string value, bool dryRun, out string error)
        {
            error = "";
            if (!IsAuthorizedObsProfilePath(filePath)) { error = "Rejected unauthorized OBS config path."; return false; }
            if (string.IsNullOrWhiteSpace(key) || !File.Exists(filePath)) { error = "OBS profile file not found."; return false; }
            if (dryRun) return true;
            try
            {
                var lines = File.ReadAllLines(filePath).ToList();
                bool replaced = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    int eq = lines[i].IndexOf('=');
                    if (eq > 0 && lines[i].Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = key + "=" + (value ?? "");
                        replaced = true;
                        break;
                    }
                }
                if (!replaced) { error = "OBS key not found in basic.ini: " + key; return false; }
                string tmp = filePath + ".eve.tmp";
                File.WriteAllLines(tmp, lines.ToArray(), new System.Text.UTF8Encoding(false));
                File.Replace(tmp, filePath, filePath + ".eve.bak", true);
                return true;
            }
            catch (Exception ex) { error = "Could not update OBS basic.ini: " + ex.Message; return false; }
        }
        public bool IsElevated
        {
            get
            {
                try
                {
                    using (var id = WindowsIdentity.GetCurrent())
                        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
                catch { return false; }
            }
        }

        public bool TryReadRegistry(RegistryHive hive, string subKey, string valueName, out object value, out RegistryValueKind kind)
        {
            value = null;
            kind = RegistryValueKind.Unknown;
            try
            {
                using (var b = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (var k = b.OpenSubKey(subKey))
                {
                    if (k == null) return false;
                    value = k.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (value == null) return false;
                    kind = k.GetValueKind(valueName);
                    return true;
                }
            }
            catch { return false; }
        }

        public RegistryChangeRecord WriteRegistry(RegistryHive hive, string subKey, string valueName, object value, RegistryValueKind kind, bool dryRun)
        {
            object orig;
            RegistryValueKind origKind;
            bool existed = TryReadRegistry(hive, subKey, valueName, out orig, out origKind);

            var rec = new RegistryChangeRecord
            {
                Hive = hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU",
                SubKey = subKey,
                ValueName = valueName,
                ExistedBefore = existed,
                OriginalValueType = existed ? origKind.ToString() : "None",
                OriginalValue = existed ? RegValueCodec.Encode(orig, origKind) : "",
                NewValueType = kind.ToString(),
                NewValue = RegValueCodec.Encode(value, kind),
                View = "Registry64"
            };

            if (!dryRun)
            {
                using (var b = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (var k = b.CreateSubKey(subKey))
                {
                    if (k == null) throw new UnauthorizedAccessException("Cannot open registry key: " + subKey);
                    k.SetValue(valueName, value, kind);
                }
            }
            return rec;
        }

        public RegistryChangeRecord DeleteRegistry(RegistryHive hive, string subKey, string valueName, bool dryRun)
        {
            object orig;
            RegistryValueKind origKind;
            bool existed = TryReadRegistry(hive, subKey, valueName, out orig, out origKind);
            var rec = new RegistryChangeRecord
            {
                Hive = hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU",
                SubKey = subKey,
                ValueName = valueName,
                ExistedBefore = existed,
                OriginalValueType = existed ? origKind.ToString() : "None",
                OriginalValue = existed ? RegValueCodec.Encode(orig, origKind) : "",
                NewValueType = "Deleted",
                NewValue = "<DELETED>",
                View = "Registry64"
            };
            if (!dryRun && existed)
            {
                using (var b = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (var k = b.OpenSubKey(subKey, true))
                {
                    if (k == null) throw new UnauthorizedAccessException("Cannot open registry key for deletion: " + subKey);
                    k.DeleteValue(valueName, false);
                }
            }
            return rec;
        }

        public string GetActivePowerPlanGuid()
        {
            try
            {
                using (var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var k = b.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes"))
                {
                    var val = k != null ? k.GetValue("ActivePowerScheme") as string : null;
                    Guid parsed;
                    if (!string.IsNullOrWhiteSpace(val) && Guid.TryParse(val.Trim('{', '}'), out parsed))
                        return parsed.ToString("D");
                }
            }
            catch { }
            return "";
        }

        public bool SetPowerPlan(string guid, bool dryRun, out string error)
        {
            error = "";
            Guid parsed;
            if (string.IsNullOrWhiteSpace(guid) || !Guid.TryParse(guid.Trim('{', '}'), out parsed))
            {
                error = "Rejected invalid power scheme GUID.";
                return false;
            }
            if (dryRun) return true;
            try
            {
                var psi = new ProcessStartInfo("powercfg", "/setactive " + parsed.ToString("D"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    error = p.StandardError.ReadToEnd().Trim();
                    p.WaitForExit(3000);
                    return p.ExitCode == 0;
                }
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }
    }
}
