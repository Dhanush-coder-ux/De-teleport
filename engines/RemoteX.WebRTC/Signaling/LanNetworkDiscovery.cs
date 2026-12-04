using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RemoteX.WebRTC.Signaling;

public sealed record LanInterfaceAddress(
    string InterfaceName,
    NetworkInterfaceType InterfaceType,
    IPAddress Address,
    bool HasDefaultGateway);

/// <summary>
/// Discovers routable physical LAN IPv4 addresses while deprioritizing or filtering virtual switches
/// (such as WSL, Hyper-V, Docker, VMware, and VirtualBox adapters).
/// </summary>
public static class LanNetworkDiscovery
{
    private static readonly string[] VirtualAdapterTokens =
    [
        "vethernet",
        "wsl",
        "hyper-v",
        "virtualbox",
        "vmware",
        "docker",
        "loopback",
        "npcap",
        "tailscale",
        "zerotier"
    ];

    public static IReadOnlyList<LanInterfaceAddress> GetCandidateLanAddresses()
    {
        var candidates = new List<LanInterfaceAddress>();

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                if (IsVirtualAdapter(ni.Name, ni.Description))
                {
                    continue;
                }

                IPInterfaceProperties props = ni.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));

                foreach (UnicastIPAddressInformation unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(unicast.Address) &&
                        !IsLinkLocal169(unicast.Address))
                    {
                        candidates.Add(new LanInterfaceAddress(
                            ni.Name,
                            ni.NetworkInterfaceType,
                            unicast.Address,
                            hasGateway));
                    }
                }
            }
        }
        catch
        {
            // Return whatever was collected
        }

        return candidates
            .OrderByDescending(c => c.HasDefaultGateway)
            .ThenByDescending(c => c.InterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .ToList();
    }

    public static string GetPrimaryLanIpv4OrLoopback()
    {
        IReadOnlyList<LanInterfaceAddress> candidates = GetCandidateLanAddresses();
        return candidates.Count > 0 ? candidates[0].Address.ToString() : "127.0.0.1";
    }

    private static bool IsVirtualAdapter(string name, string description)
    {
        string combined = $"{name} {description}";
        foreach (string token in VirtualAdapterTokens)
        {
            if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsLinkLocal169(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
    }
}
