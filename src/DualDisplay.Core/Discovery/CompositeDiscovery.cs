using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Discovery;

/// <summary>Runs several discovery mechanisms in parallel and merges their results.</summary>
public sealed class CompositeDiscovery(params IReceiverDiscovery[] sources) : IReceiverDiscovery
{
    public static CompositeDiscovery CreateDefault() => new(new SsdpDiscovery(), new MdnsDiscovery());

    public async Task<IReadOnlyList<Receiver>> DiscoverAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var tasks = sources.Select(async s =>
        {
            try { return await s.DiscoverAsync(timeout, cancellationToken).ConfigureAwait(false); }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { return []; }
        });
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        return results
            .SelectMany(r => r)
            .GroupBy(r => (r.Protocol, r.Id))
            .Select(g => g.First())
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
