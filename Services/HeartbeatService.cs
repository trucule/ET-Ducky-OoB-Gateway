using ETDucky.Gateway.Models;
using Microsoft.Extensions.Options;

namespace ETDucky.Gateway.Services;

public class HeartbeatService : BackgroundService, IHeartbeatService
{
    private readonly ILogger<HeartbeatService> _logger;
    private readonly GatewayConfig _config;
    private readonly ICloudConnectionService _cloudConnectionService;
    private readonly IDiscoveryService _discoveryService;
    private readonly DateTime _startedAtUtc = DateTime.UtcNow;

    public HeartbeatService(
        ILogger<HeartbeatService> logger,
        IOptions<GatewayConfig> config,
        ICloudConnectionService cloudConnectionService,
        IDiscoveryService discoveryService)
    {
        _logger = logger;
        _config = config.Value;
        _cloudConnectionService = cloudConnectionService;
        _discoveryService = discoveryService;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, _config.HeartbeatIntervalSeconds));
        _logger.LogInformation("Heartbeat service started. Interval={Seconds}s", interval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var devices = _discoveryService.Snapshot();
                var payload = new
                {
                    type = "heartbeat",
                    messageId = Guid.NewGuid().ToString(),
                    timestamp = DateTime.UtcNow.ToString("O"),
                    gatewayIdentity = new
                    {
                        name = _config.GatewayName,
                        clusterId = string.IsNullOrWhiteSpace(_config.GatewayClusterId) ? null : _config.GatewayClusterId,
                        redundancyEnabled = _config.EnableGatewayRedundancy
                    },
                    gateway = new
                    {
                        cpuPercent = 0.0,
                        memoryMB = (int)(GC.GetTotalMemory(false) / (1024 * 1024)),
                        uptimeSeconds = (int)(DateTime.UtcNow - _startedAtUtc).TotalSeconds,
                        temperature = 0.0
                    },
                    amtDevicesReachable = devices.Count(d => d.PowerState != null),
                    amtDevicesTotal = devices.Count,
                    providers = new
                    {
                        amt = devices.Count(d => d.ProviderType == OobProviderType.Amt),
                        dash = devices.Count(d => d.ProviderType == OobProviderType.Dash),
                        ipmi = devices.Count(d => d.ProviderType == OobProviderType.Ipmi)
                    },
                    lastDiscovery = _discoveryService.LastDiscoveryUtc?.ToString("O")
                };

                await _cloudConnectionService.QueueMessageAsync(payload, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed sending heartbeat");
            }

            await Task.Delay(interval, stoppingToken);
        }
    }
}
