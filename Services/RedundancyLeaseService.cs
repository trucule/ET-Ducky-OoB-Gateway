using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ETDucky.Gateway.Models;
using Microsoft.Extensions.Options;

namespace ETDucky.Gateway.Services;

public interface IRedundancyLeaseService
{
    Task<bool> TryAcquireAsync(string resourceKey, int leaseSeconds, CancellationToken cancellationToken = default);
    Task ReleaseAsync(string resourceKey, CancellationToken cancellationToken = default);
}

public class RedundancyLeaseService : IRedundancyLeaseService
{
    private readonly ILogger<RedundancyLeaseService> _logger;
    private readonly GatewayConfig _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _clusterId;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public RedundancyLeaseService(
        ILogger<RedundancyLeaseService> logger,
        IOptions<GatewayConfig> config,
        IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _config = config.Value;
        _httpClientFactory = httpClientFactory;
        _clusterId = string.IsNullOrWhiteSpace(_config.GatewayClusterId) ? "default" : _config.GatewayClusterId!;
    }

    public async Task<bool> TryAcquireAsync(string resourceKey, int leaseSeconds, CancellationToken cancellationToken = default)
    {
        if (!_config.EnableGatewayRedundancy)
        {
            return true;
        }

        var client = CreateClient();
        var req = new
        {
            clusterId = _clusterId,
            resourceKey,
            leaseSeconds = Math.Clamp(leaseSeconds, 5, 300)
        };

        try
        {
            using var response = await client.PostAsync(
                "/api/gateway/leases/acquire",
                new StringContent(JsonSerializer.Serialize(req, JsonOptions), Encoding.UTF8, "application/json"),
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("Lease acquire failed HTTP {Status} for {ResourceKey}", response.StatusCode, resourceKey);
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("acquired", out var acquiredEl) &&
                   acquiredEl.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lease acquire exception for {ResourceKey}", resourceKey);
            return false;
        }
    }

    public async Task ReleaseAsync(string resourceKey, CancellationToken cancellationToken = default)
    {
        if (!_config.EnableGatewayRedundancy)
        {
            return;
        }

        var client = CreateClient();
        var req = new
        {
            clusterId = _clusterId,
            resourceKey,
            leaseSeconds = 30
        };

        try
        {
            using var _ = await client.PostAsync(
                "/api/gateway/leases/release",
                new StringContent(JsonSerializer.Serialize(req, JsonOptions), Encoding.UTF8, "application/json"),
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lease release exception for {ResourceKey}", resourceKey);
        }
    }

    private HttpClient CreateClient()
    {
        var client = _httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(_config.CloudApiUrl.TrimEnd('/'));
        client.Timeout = TimeSpan.FromSeconds(5);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _config.AgentToken);
        return client;
    }
}
