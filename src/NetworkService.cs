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
            catch
            {
            }
            return set;
        }

        public static bool IsPhysicalAdapterReady(YeLinkConfig config, out string activeName)
        {
            activeName = "";
            var adapters = GetAdapters().Where(a => a.IsPhysical && a.Status == "Up").ToList();
            if (!string.IsNullOrWhiteSpace(config.PhysicalAdapterName))
            {
                var matched = adapters.FirstOrDefault(a => string.Equals(a.Name, config.PhysicalAdapterName, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                {
                    activeName = matched.Name;
                    return true;
                }
                return false;
            }

            // Prefer wired Ethernet over Wi-Fi if unbound
            var wired = adapters.FirstOrDefault(a => !a.IsWifi);
            var pick = wired ?? adapters.FirstOrDefault();
            if (pick != null)
            {
                activeName = pick.Name;
                return true;
            }
            return false;
        }

        public static bool HasOtherPhysicalInternet(string excludePppoeName, out string otherInterface)
        {
            otherInterface = "";
            try
            {
                var physicalNames = new HashSet<string>(
                    GetAdapters().Where(a => a.IsPhysical && a.Status == "Up").Select(a => a.Name),
                    StringComparer.OrdinalIgnoreCase);

                if (physicalNames.Count == 0) return false;

                // IPv4Connectivity == 4 means Internet in MSFT_NetConnectionProfile
                using (var searcher = new ManagementObjectSearcher("root\\StandardCimv2", "SELECT InterfaceAlias, IPv4Connectivity FROM MSFT_NetConnectionProfile"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        string alias = obj["InterfaceAlias"] as string;
                        object connVal = obj["IPv4Connectivity"];
                        int conn = connVal != null ? Convert.ToInt32(connVal) : 0;
                        if (conn == 4 &&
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
            catch
            {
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
