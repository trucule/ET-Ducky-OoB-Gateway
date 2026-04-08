using ETDucky.Gateway.Models;

namespace ETDucky.Gateway.Services;

public interface IDiscoveryService
{
    Task TriggerScanAsync(string reason, string[]? explicitSubnets = null, CancellationToken cancellationToken = default);
    IReadOnlyCollection<DiscoveredDevice> Snapshot();
    DateTime? LastDiscoveryUtc { get; }
}
