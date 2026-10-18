using System.Net;
using DualDisplay.Core.Receivers;
using Zeroconf;

namespace DualDisplay.Core.Discovery;

/// <summary>Finds Google Cast and AirPlay receivers via mDNS / DNS-SD.</summary>
public sealed class MdnsDiscovery : IReceiverDiscovery
{
    internal const string GoogleCastService = "_googlecast._tcp.local.";
    internal const string AirPlayService = "_airplay._tcp.local.";

    public async Task<IReadOnlyList<Receiver>> DiscoverAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var hosts = await ZeroconfResolver.ResolveAsync(
            [GoogleCastService, AirPlayService], timeout, cancellationToken: cancellationToken).ConfigureAwait(false);

        var receivers = new List<Receiver>();
        foreach (var host in hosts)
        {
            if (!IPAddress.TryParse(host.IPAddress, out var address)) continue;
            foreach (var (serviceName, service) in host.Services)
            {
                var txt = service.Properties.SelectMany(p => p).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
                var receiver = ToReceiver(serviceName, host.DisplayName, address, service.Port, txt);
                if (receiver is not null) receivers.Add(receiver);
            }
        }
        return receivers;
    }

    /// <summary>Maps one DNS-SD service record to a receiver, or null for services we don't cast to.</summary>
    internal static Receiver? ToReceiver(string serviceName, string displayName, IPAddress address, int port, IReadOnlyDictionary<string, string> txt)
    {
        if (serviceName.EndsWith(GoogleCastService, StringComparison.OrdinalIgnoreCase))
        {
            return new Receiver(
                Id: txt.GetValueOrDefault("id") ?? displayName,
                Name: txt.GetValueOrDefault("fn") ?? displayName,
                Protocol: ReceiverProtocol.GoogleCast,
                Address: address,
                Port: port,
                Model: txt.GetValueOrDefault("md"));
        }

        if (serviceName.EndsWith(AirPlayService, StringComparison.OrdinalIgnoreCase))
        {
            return new Receiver(
                Id: txt.GetValueOrDefault("deviceid") ?? displayName,
                Name: displayName,
                Protocol: ReceiverProtocol.AirPlay,
                Address: address,
                Port: port,
                Model: txt.GetValueOrDefault("model"));
        }

        return null;
    }
}
