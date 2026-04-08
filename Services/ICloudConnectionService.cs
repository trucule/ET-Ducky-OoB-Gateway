namespace ETDucky.Gateway.Services;

public interface ICloudConnectionService
{
    bool IsConnected { get; }
    Task QueueMessageAsync(object payload, CancellationToken cancellationToken = default);
}
