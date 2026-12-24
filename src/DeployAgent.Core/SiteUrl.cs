using System.Net;
using System.Net.Sockets;
using DeployAgent.Core.Models;

namespace DeployAgent.Core;

public static class SiteUrl
{
    /// <summary>Builds a URL as a browser writes it: no default port, IPv6 in brackets, no trailing slash.</summary>
    public static string Build(WebProtocol protocol, string host, int port, string? path = null)
    {
        var scheme = protocol == WebProtocol.Https ? "https" : "http";
        var defaultPort = protocol == WebProtocol.Https ? 443 : 80;
        host = host.Trim();
        if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            host = $"[{ip}]";

        var portPart = port == defaultPort ? "" : $":{port}";
        var trimmedPath = path?.Trim().Trim('/');
        return $"{scheme}://{host.ToLowerInvariant()}{portPart}{(string.IsNullOrEmpty(trimmedPath) ? "" : "/" + trimmedPath)}";
    }

    public static bool IsLoopback(string host)
    {
        host = host.Trim().Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
    }
}
