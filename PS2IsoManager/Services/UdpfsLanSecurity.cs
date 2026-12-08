using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PS2IsoManager.Services;

/// <summary>
/// LAN-only IPv4 filtering, local interface enumeration, and strict folder sandboxing for UDPFS.
/// </summary>
public static class UdpfsLanSecurity
{
    public readonly record struct LanInterfaceInfo(
        string Name,
        IPAddress Address,
        IPAddress SubnetMask,
        IPAddress BroadcastAddress,
        bool IsEthernet);

    /// <summary>
    /// Allows ONLY IPv4 private LAN (RFC 1918), link-local (169.254.0.0/16), and loopback (127.0.0.0/8).
    /// Rejects all public/routable Internet addresses, multicast, and IPv6.
    /// </summary>
    public static bool IsPrivateLanAddress(IPAddress? address)
    {
        if (address == null)
            return false;

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        byte[] b = address.GetAddressBytes();
        if (b.Length != 4)
            return false;

        // 10.0.0.0/8 (RFC 1918)
        if (b[0] == 10)
            return true;

        // 172.16.0.0/12 (RFC 1918)
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            return true;

        // 192.168.0.0/16 (RFC 1918)
        if (b[0] == 192 && b[1] == 168)
            return true;

        // 169.254.0.0/16 (APIPA / direct Ethernet cable link-local)
        if (b[0] == 169 && b[1] == 254)
            return true;

        // 127.0.0.0/8 (loopback for local diagnostics/unit tests)
        if (b[0] == 127)
            return true;

        return false;
    }

    public static bool IsSameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork ||
            b.AddressFamily != AddressFamily.InterNetwork ||
            mask.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        byte[] ab = a.GetAddressBytes();
        byte[] bb = b.GetAddressBytes();
        byte[] mb = mask.GetAddressBytes();

        for (int i = 0; i < 4; i++)
        {
            if ((ab[i] & mb[i]) != (bb[i] & mb[i]))
                return false;
        }
        return true;
    }

    public static IPAddress ComputeBroadcastAddress(IPAddress ip, IPAddress mask)
    {
        byte[] ipb = ip.GetAddressBytes();
        byte[] maskb = mask.GetAddressBytes();
        byte[] bcast = new byte[4];
        for (int i = 0; i < 4; i++)
            bcast[i] = (byte)(ipb[i] | ~maskb[i]);
        return new IPAddress(bcast);
    }

    public static List<LanInterfaceInfo> GetActiveLanInterfaces()
    {
        var results = new List<LanInterfaceInfo>();

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch { continue; }

                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));
                bool isEthernet = nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                    or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetT
                    or NetworkInterfaceType.FastEthernetFx;

                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    if (!IsPrivateLanAddress(uni.Address))
                        continue;
                    if (IPAddress.IsLoopback(uni.Address))
                        continue;

                    IPAddress mask = uni.IPv4Mask ?? IPAddress.Parse("255.255.255.0");
                    IPAddress bcast = ComputeBroadcastAddress(uni.Address, mask);

                    // Prefer interfaces with a gateway first, then Ethernet, then Wi-Fi
                    var info = new LanInterfaceInfo(nic.Name, uni.Address, mask, bcast, isEthernet || hasGateway);
                    results.Add(info);
                }
            }
        }
        catch
        {
            // Fall through with whatever interfaces were collected
        }

        // Sort so real RFC 1918 LAN adapters appear ahead of link-local / virtual adapters
        results.Sort((x, y) =>
        {
            int Score(LanInterfaceInfo i)
            {
                byte[] b = i.Address.GetAddressBytes();
                int s = 0;
                if (b[0] == 192 && b[1] == 168) s += 30;
                else if (b[0] == 10) s += 25;
                else if (b[0] == 172) s += 20;
                else if (b[0] == 169) s += 5;
                if (i.IsEthernet) s += 10;
                string lower = i.Name.ToLowerInvariant();
                if (lower.Contains("virtual") || lower.Contains("vethernet") || lower.Contains("wsl") ||
                    lower.Contains("vmware") || lower.Contains("virtualbox") || lower.Contains("docker"))
                    s -= 20;
                return s;
            }
            return Score(y).CompareTo(Score(x));
        });

        return results;
    }

    public static bool IsInAnyLocalSubnet(IPAddress remoteAddress, IReadOnlyList<LanInterfaceInfo> interfaces)
    {
        if (IPAddress.IsLoopback(remoteAddress))
            return true;

        foreach (var iface in interfaces)
        {
            if (IsSameSubnet(remoteAddress, iface.Address, iface.SubnetMask))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Resolves a client-supplied UDPFS relative path strictly inside <paramref name="rootFolder"/>.
    /// Blocks path traversal (..), drive letters, UNC paths, NUL bytes, and NTFS alternate data streams (:).
    /// </summary>
    public static bool TryResolveSafePath(string rootFolder, string? relativePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rootFolder))
            return false;

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(rootFolder);
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrEmpty(fullRoot))
            return false;

        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        string normalizedRoot = fullRoot.Length > 3
            ? fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : rootWithSep;

        if (string.IsNullOrEmpty(relativePath))
        {
            fullPath = normalizedRoot;
            return true;
        }

        // Reject NUL chars or NTFS alternate data streams / drive prefixes (e.g. "C:\..." or "file.iso:stream")
        if (relativePath.IndexOf('\0') >= 0 || relativePath.IndexOf(':') >= 0)
            return false;

        // Reject explicit UNC prefix before trimming
        if (relativePath.StartsWith("\\\\", StringComparison.Ordinal) ||
            relativePath.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        // Normalize separators and trim leading slashes
        string cleaned = relativePath.Replace('/', Path.DirectorySeparatorChar)
                                     .Replace('\\', Path.DirectorySeparatorChar)
                                     .TrimStart(Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(cleaned) || cleaned == ".")
        {
            fullPath = normalizedRoot;
            return true;
        }

        // Validate every path segment explicitly
        string[] segments = cleaned.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var safeSegments = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg == ".")
                continue;
            if (seg == "..")
                return false;
            if (seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;
            safeSegments.Add(seg);
        }

        if (safeSegments.Count == 0)
        {
            fullPath = normalizedRoot;
            return true;
        }

        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(rootWithSep, Path.Combine(safeSegments.ToArray())));
        }
        catch
        {
            return false;
        }

        bool isRoot = candidate.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                      candidate.Equals(rootWithSep, StringComparison.OrdinalIgnoreCase);
        if (!isRoot && !candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }
}
