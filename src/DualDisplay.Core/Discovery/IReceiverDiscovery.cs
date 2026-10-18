using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Discovery;

public interface IReceiverDiscovery
{
    /// <summary>Searches the local network for <paramref name="timeout"/> and returns what answered.</summary>
    Task<IReadOnlyList<Receiver>> DiscoverAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}
