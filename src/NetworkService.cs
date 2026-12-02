using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace YeLink
{
    public static class NetworkService
    {
        private static readonly string[] VirtualKeywords = new[]
        {
            "wintun", "vgate", "mihomo", "clash", "meta tunnel", "tap-windows",
            "virtual", "vmware", "virtualbox", "hyper-v", "wsl", "tailscale",
            "wireguard", "zerotier", "nordlynx", "openvpn", "loopback", "teredo", "isatap"
        };

        public static List<AdapterInfo> GetAdapters()
        {
            var result = new List<AdapterInfo>();
            var hardwareMap = LoadHardwareAdapterNames();

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                {
                    continue;
                }

                string descLower = (nic.Description ?? "").ToLowerInvariant();
                string nameLower = (nic.Name ?? "").ToLowerInvariant();
                bool isVirtual = VirtualKeywords.Any(k => descLower.Contains(k) || nameLower.Contains(k));
                bool isPhysical = !isVirtual && (hardwareMap.Count == 0 || hardwareMap.Contains(nic.Name));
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

            return result
                .OrderByDescending(a => a.IsPhysical)
                .ThenBy(a => a.IsWifi)
                .ThenByDescending(a => a.Status == "Up")
                .ThenBy(a => a.Name)
                .ToList();
        }

        private static HashSet<string> LoadHardwareAdapterNames()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var searcher = new ManagementObjectSearcher("root\\StandardCimv2", "SELECT Name, HardwareInterface FROM MSFT_NetAdapter WHERE HardwareInterface = true"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        string name = obj["Name"] as string;
                        if (!string.IsNullOrWhiteSpace(name)) set.Add(name);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("通过 WMI 查询物理硬件网卡列表失败，将回退到关键词识别：" + ex.Message);
            }
            return set;
        }

        /// <summary>
        /// 判定物理有线网卡是否就绪。未手动绑定网卡时，仅匹配在线的物理有线网卡（绝不把 Wi-Fi 当作网线就绪）。
        /// </summary>
        public static bool IsPhysicalAdapterReady(YeLinkConfig config, out string activeName, List<AdapterInfo> preloaded = null)
        {
            activeName = "";
            var adapters = (preloaded ?? GetAdapters()).Where(a => a.IsPhysical && a.Status == "Up").ToList();
            if (config != null && !string.IsNullOrWhiteSpace(config.PhysicalAdapterName))
            {
                var matched = adapters.FirstOrDefault(a => string.Equals(a.Name, config.PhysicalAdapterName, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                {
                    activeName = matched.Name;
                    return true;
                }
                return false;
            }

            // 自动模式只认物理有线网卡（避免未插网线连认证 Wi-Fi 时反复强拨 PPPoE）
            var wired = adapters.FirstOrDefault(a => !a.IsWifi);
            if (wired != null)
            {
                activeName = wired.Name;
                return true;
            }
            return false;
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
