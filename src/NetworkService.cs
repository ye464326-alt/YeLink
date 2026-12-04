using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace YeLink
{
    public enum AdapterReadinessState { Ready, Unplugged, BoundMissing }

    public sealed class AdapterReadinessResult
    {
        public AdapterReadinessState State { get; set; }
        public string MatchedAdapterName { get; set; }
        public string BoundName { get; set; }
        public string Detail { get; set; }
    }

    public static class NetworkService
    {
        private static readonly object AdapterCacheLock = new object();
        private static DateTime _hardwareCacheExpiresUtc;
        private static Dictionary<string, AdapterInfo> _hardwareAdapters;

        private static readonly string[] VirtualKeywords = new[]
        {
            "wintun", "vgate", "mihomo", "clash", "meta tunnel", "tap-windows",
            "virtual", "vmware", "virtualbox", "hyper-v", "wsl", "tailscale",
            "wireguard", "zerotier", "nordlynx", "openvpn", "loopback", "teredo", "isatap"
        };

        public static void InvalidateAdapterCache()
        {
            lock (AdapterCacheLock)
                _hardwareAdapters = null;
        }

        public static List<AdapterInfo> GetAdapters(bool forceFresh = false)
        {
            var result = new List<AdapterInfo>();
            var hardwareMap = GetHardwareAdapters(forceFresh);
            var detectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                {
                    continue;
                }

                detectedNames.Add(nic.Name);
                bool isVirtual = HasVirtualKeyword(nic.Name, nic.Description);
                bool isPhysical = !isVirtual && (hardwareMap.Count == 0 || hardwareMap.ContainsKey(nic.Name));
                bool isWifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;

                result.Add(new AdapterInfo
                {
                    Name = nic.Name,
                    Description = nic.Description,
                    Status = nic.OperationalStatus == OperationalStatus.Up ? "Up" : "Down",
                    IsPhysical = isPhysical,
                    IsVirtual = isVirtual,
                    IsWifi = isWifi
                });
            }

            // Disabled hardware can disappear from NetworkInterface while WMI still knows its binding name.
            foreach (AdapterInfo hardware in hardwareMap.Values)
            {
                if (detectedNames.Contains(hardware.Name)) continue;
                result.Add(new AdapterInfo
                {
                    Name = hardware.Name,
                    Description = hardware.Description,
                    Status = "Down",
                    IsPhysical = hardware.IsPhysical,
                    IsVirtual = hardware.IsVirtual,
                    IsWifi = hardware.IsWifi
                });
            }

            return result
                .OrderByDescending(a => a.IsPhysical)
                .ThenBy(a => a.IsWifi)
                .ThenByDescending(a => a.Status == "Up")
                .ThenBy(a => a.Name)
                .ToList();
        }

        private static bool HasVirtualKeyword(string name, string description)
        {
            string descLower = (description ?? "").ToLowerInvariant();
            string nameLower = (name ?? "").ToLowerInvariant();
            return VirtualKeywords.Any(k => descLower.Contains(k) || nameLower.Contains(k));
        }

        private static Dictionary<string, AdapterInfo> GetHardwareAdapters(bool forceFresh)
        {
            lock (AdapterCacheLock)
            {
                if (forceFresh || _hardwareAdapters == null || DateTime.UtcNow >= _hardwareCacheExpiresUtc)
                {
                    _hardwareAdapters = LoadHardwareAdapters();
                    _hardwareCacheExpiresUtc = DateTime.UtcNow.AddSeconds(15);
                }
                return _hardwareAdapters;
            }
        }

        private static Dictionary<string, AdapterInfo> LoadHardwareAdapters()
        {
            var adapters = new Dictionary<string, AdapterInfo>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var searcher = new ManagementObjectSearcher("root\\StandardCimv2",
                    "SELECT Name, InterfaceDescription, InterfaceType, InterfaceOperationalStatus FROM MSFT_NetAdapter WHERE HardwareInterface = true"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string name = obj["Name"] as string;
                            if (string.IsNullOrWhiteSpace(name) ||
                                Convert.ToInt32(obj["InterfaceOperationalStatus"]) == (int)OperationalStatus.NotPresent)
                                continue;
                            string description = obj["InterfaceDescription"] as string;
                            bool isVirtual = HasVirtualKeyword(name, description);
                            adapters[name] = new AdapterInfo
                            {
                                Name = name,
                                Description = description ?? "",
                                IsPhysical = !isVirtual,
                                IsVirtual = isVirtual,
                                IsWifi = Convert.ToInt32(obj["InterfaceType"]) == (int)NetworkInterfaceType.Wireless80211
                            };
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("通过 WMI 查询物理硬件网卡列表失败，将回退到关键词识别：" + ex.Message);
            }
            return adapters;
        }

        /// <summary>
        /// 判定物理有线网卡是否就绪。未手动绑定网卡时，仅匹配在线的物理有线网卡（绝不把 Wi-Fi 当作网线就绪）。
        /// </summary>
        public static AdapterReadinessResult CheckPhysicalAdapterReadiness(YeLinkConfig config, List<AdapterInfo> cachedAdapters = null)
        {
            var adapters = cachedAdapters ?? GetAdapters();
            string boundName = config == null ? "" : (config.PhysicalAdapterName ?? "").Trim();
            var result = new AdapterReadinessResult { BoundName = boundName, MatchedAdapterName = "", Detail = "" };
            if (boundName.Length > 0)
            {
                var matched = adapters.FirstOrDefault(a => string.Equals(a.Name, boundName, StringComparison.OrdinalIgnoreCase));
                if (matched == null)
                {
                    result.State = AdapterReadinessState.BoundMissing;
                    result.Detail = "已绑定网卡已改名或不存在";
                }
                else
                {
                    result.MatchedAdapterName = matched.Name;
                    result.State = matched.Status == "Up" ? AdapterReadinessState.Ready : AdapterReadinessState.Unplugged;
                    if (result.State == AdapterReadinessState.Unplugged)
                        result.Detail = "已绑定网卡未插线或已禁用";
                }
                return result;
            }

            // 自动模式只认物理有线网卡（避免未插网线连认证 Wi-Fi 时反复强拨 PPPoE）
            var wired = adapters.FirstOrDefault(a => a.IsPhysical && !a.IsWifi && a.Status == "Up");
            if (wired != null)
            {
                result.State = AdapterReadinessState.Ready;
                result.MatchedAdapterName = wired.Name;
            }
            else
            {
                result.State = AdapterReadinessState.Unplugged;
                result.Detail = "等待有线网卡就绪";
            }
            return result;
        }

        public static bool IsPhysicalAdapterReady(YeLinkConfig config, out string activeName, List<AdapterInfo> preloaded = null)
        {
            var readiness = CheckPhysicalAdapterReadiness(config, preloaded);
            bool ready = readiness.State == AdapterReadinessState.Ready;
            activeName = ready ? readiness.MatchedAdapterName : "";
            return ready;
        }

        public static bool HasOtherPhysicalInternet(string excludePppoeName, out string otherInterface, List<AdapterInfo> preloaded = null)
        {
            otherInterface = "";
            try
            {
                var physicalNames = new HashSet<string>(
                    (preloaded ?? GetAdapters()).Where(a => a.IsPhysical && a.Status == "Up").Select(a => a.Name),
                    StringComparer.OrdinalIgnoreCase);

                if (physicalNames.Count == 0) return false;

                // IPv4Connectivity == 4 or IPv6Connectivity == 4 means Internet in MSFT_NetConnectionProfile
                using (var searcher = new ManagementObjectSearcher("root\\StandardCimv2", "SELECT InterfaceAlias, IPv4Connectivity, IPv6Connectivity FROM MSFT_NetConnectionProfile"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        string alias = obj["InterfaceAlias"] as string;
                        object v4 = obj["IPv4Connectivity"];
                        object v6 = obj["IPv6Connectivity"];
                        int c4 = v4 != null ? Convert.ToInt32(v4) : 0;
                        int c6 = v6 != null ? Convert.ToInt32(v6) : 0;
                        if ((c4 == 4 || c6 == 4) &&
                            !string.IsNullOrWhiteSpace(alias) &&
                            !string.Equals(alias, excludePppoeName, StringComparison.OrdinalIgnoreCase) &&
                            physicalNames.Contains(alias))
                        {
                            otherInterface = alias;
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("通过 WMI 查询其他物理网卡联网状态失败：" + ex.Message);
            }
            return false;
        }

        public static string GetInterfaceIpv4(string interfaceName)
        {
            if (string.IsNullOrWhiteSpace(interfaceName)) return "";
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (!string.Equals(nic.Name, interfaceName, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ip = ua.Address.ToString();
                            if (!ip.StartsWith("169.254.")) return ip;
                        }
                    }
                }
            }
            catch
            {
            }
            return "";
        }

        public static string GetInterfaceIpv6(string interfaceName)
        {
            if (string.IsNullOrWhiteSpace(interfaceName)) return "";
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (!string.Equals(nic.Name, interfaceName, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6 && !ua.Address.IsIPv6LinkLocal)
                        {
                            return ua.Address.ToString();
                        }
                    }
                }
            }
            catch
            {
            }
            return "";
        }

        public static string DetectDefaultEthernetName()
        {
            var wired = GetAdapters().FirstOrDefault(a => a.IsPhysical && !a.IsWifi);
            return wired != null ? wired.Name : "";
        }
    }
}
