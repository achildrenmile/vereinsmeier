using System.Net;

namespace Vereinsmeier.Api.Platform;

/// <summary>
/// The reverse proxies in front of the app (RateLimit:TrustedProxies: addresses or networks in CIDR notation, as a list
/// or separated by commas). Only from them the header CF-Connecting-IP is believed. Empty: from everybody.
/// </summary>
public sealed class TrustedProxies
{
    private readonly List<IPNetwork> networks = [];

    public TrustedProxies(IConfiguration cfg)
    {
        var section = cfg.GetSection("RateLimit:TrustedProxies");
        var entries = section.GetChildren().Select(c => c.Value).Append(section.Value)
            .SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var entry in entries)
        {
            if (IPNetwork.TryParse(entry, out var network)) networks.Add(network);
            else if (IPAddress.TryParse(entry, out var ip)) networks.Add(new IPNetwork(Plain(ip), Plain(ip).GetAddressBytes().Length * 8));
            else throw new InvalidOperationException($"RateLimit:TrustedProxies: \"{entry}\" is neither an IP address nor a network like 10.0.0.0/8.");
        }
    }

    public bool IsConfigured => networks.Count > 0;

    public bool Trusts(IPAddress? peer) => !IsConfigured || (peer is not null && networks.Any(n => n.Contains(Plain(peer))));

    private static IPAddress Plain(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}
