using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ETDucky.Gateway.Models;
using Microsoft.Extensions.Options;

namespace ETDucky.Gateway.Services;

public class CloudConnectionService : BackgroundService, ICloudConnectionService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<CloudConnectionService> _logger;
    private readonly GatewayConfig _config;
    private readonly IAmtRelayService _amtRelayService;
    private readonly Lazy<IDiscoveryService> _discoveryService;
    private readonly IRedundancyLeaseService _leaseService;
    private readonly CredentialStoreService _credentialStore;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Channel<string> _outboundQueue;
    private ClientWebSocket? _socket;

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    public CloudConnectionService(
        ILogger<CloudConnectionService> logger,
        IOptions<GatewayConfig> config,
        IAmtRelayService amtRelayService,
        IServiceProvider serviceProvider,
        IRedundancyLeaseService leaseService,
        CredentialStoreService credentialStore,
        IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _config = config.Value;
        _amtRelayService = amtRelayService;
        _discoveryService = new Lazy<IDiscoveryService>(
            () => serviceProvider.GetRequiredService<IDiscoveryService>());
        _leaseService = leaseService;
        _credentialStore = credentialStore;
        _httpClientFactory = httpClientFactory;
        _outboundQueue = Channel.CreateUnbounded<string>();
    }

    public Task QueueMessageAsync(object payload, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return _outboundQueue.Writer.WriteAsync(json, cancellationToken).AsTask();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backoffSeconds = 1;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConnectAsync(stoppingToken);
                backoffSeconds = 1;

                var receiveTask = ReceiveLoopAsync(stoppingToken);
                var sendTask = SendLoopAsync(stoppingToken);
                var completed = await Task.WhenAny(receiveTask, sendTask);

                if (completed.Exception != null)
                {
                    _logger.LogWarning(completed.Exception, "Cloud connection loop ended with exception");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cloud WebSocket connection failed");
            }
            finally
            {
                await DisconnectAsync();
            }

            var delay = TimeSpan.FromSeconds(Math.Min(60, backoffSeconds));
            _logger.LogInformation("Reconnecting to cloud in {DelaySeconds}s", delay.TotalSeconds);
            await Task.Delay(delay, stoppingToken);
            backoffSeconds = Math.Min(60, backoffSeconds * 2);
        }
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        _socket = new ClientWebSocket();
        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        _socket.Options.SetRequestHeader("Authorization", $"Bearer {_config.AgentToken}");

        var wsUri = new Uri(_config.CloudWsUrl);
        _logger.LogInformation("Connecting to gateway cloud socket: {Uri}", wsUri);
        await _socket.ConnectAsync(wsUri, cancellationToken);

        _logger.LogInformation("Connected to gateway cloud socket");
    }

    private async Task DisconnectAsync()
    {
        if (_socket == null)
        {
            return;
        }

        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                await _socket.CloseAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "Gateway reconnecting",
                    CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error while closing gateway socket");
        }
        finally
        {
            _socket.Dispose();
            _socket = null;
        }
    }

    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && IsConnected)
        {
            var json = await _outboundQueue.Reader.ReadAsync(cancellationToken);
            var bytes = Encoding.UTF8.GetBytes(json);
            await _socket!.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        while (!cancellationToken.IsCancellationRequested && IsConnected)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await _socket!.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _logger.LogInformation("Cloud closed gateway socket");
                    return;
                }

                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var payload = Encoding.UTF8.GetString(ms.ToArray());
            await HandleInboundMessageAsync(payload, cancellationToken);
        }
    }

    private async Task HandleInboundMessageAsync(string payload, CancellationToken cancellationToken)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (!doc.RootElement.TryGetProperty("type", out var typeElement))
            {
                _logger.LogDebug("Ignoring inbound gateway message without type");
                return;
            }

            var type = typeElement.GetString();
            switch (type)
            {
                case "heartbeat_ack":
                    _logger.LogDebug("Received heartbeat_ack");
                    break;

                case "discovery_scan":
                {
                    var req = JsonSerializer.Deserialize<DiscoveryScanRequest>(payload, JsonOptions);
                    await _discoveryService.Value.TriggerScanAsync("cloud-command", req?.Subnets, cancellationToken);
                    break;
                }

                case "amt_command":
                case "oob_command":
                {
                    var req = JsonSerializer.Deserialize<AmtCommandRequest>(payload, JsonOptions);
                    if (req == null)
                    {
                        _logger.LogWarning("Invalid amt_command payload");
                        return;
                    }

                    await TryResolveOobRelayCredentialsAsync(req, cancellationToken);

                    var provider = string.IsNullOrWhiteSpace(req.ProviderType) ? OobProviderType.Amt : req.ProviderType!.Trim().ToLowerInvariant();
                    var resourceKey = $"oob:{provider}:{req.TargetIp}";
                    var leaseAcquired = await _leaseService.TryAcquireAsync(resourceKey, leaseSeconds: 30, cancellationToken);
                    AmtCommandResult result;
                    if (!leaseAcquired)
                    {
                        result = new AmtCommandResult
                        {
                            MessageId = req.MessageId,
                            CommandId = req.CommandId,
                            ProviderType = provider,
                            Success = false,
                            Error = "Gateway lease not acquired for target.",
                            ErrorCode = "LEASE_NOT_ACQUIRED",
                            ExecutionTimeMs = 0
                        };
                    }
                    else
                    {
                        try
                        {
                            result = await _amtRelayService.ExecuteAsync(req, cancellationToken);
                        }
                        finally
                        {
                            await _leaseService.ReleaseAsync(resourceKey, cancellationToken);
                        }
                    }

                    result.Type = result.Success ? "amt_result" : "amt_error";
                    await QueueMessageAsync(result, cancellationToken);
                    await PostCommandResultAsync(req, result, cancellationToken);
                    break;
                }

                case "config_update":
                {
                    if (!_config.AllowCloudConfig)
                    {
                        _logger.LogInformation(
                            "Ignoring config_update (AllowCloudConfig=false). LocalUi={LocalUiEnabled}:{Port}",
                            _config.LocalUiEnabled, _config.LocalUiPort);
                        break;
                    }

                    var cfgMsg = JsonSerializer.Deserialize<GatewayConfigUpdateMessage>(payload, JsonOptions);
                    if (!string.IsNullOrWhiteSpace(cfgMsg?.AmtDefaultUsername) ||
                        !string.IsNullOrWhiteSpace(cfgMsg?.AmtDefaultPassword))
                    {
                        _credentialStore.SetAmtOrgDefaultCredentials(cfgMsg!.AmtDefaultUsername, cfgMsg.AmtDefaultPassword);
                        _logger.LogInformation("Applied config_update: in-memory AMT default credentials refreshed.");
                    }
                    else
                    {
                        _logger.LogInformation("config_update received with no recognized fields.");
                    }

                    break;
                }

                default:
                    _logger.LogDebug("Unknown inbound gateway message type: {Type}", type);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process inbound gateway message");
        }
    }

    private async Task TryResolveOobRelayCredentialsAsync(AmtCommandRequest req, CancellationToken cancellationToken)
    {
        var cred = req.Credentials;
        if (cred == null || string.IsNullOrWhiteSpace(cred.RelayToken) || !string.IsNullOrEmpty(cred.Password))
            return;

        var baseUrl = (_config.CloudApiUrl ?? string.Empty).TrimEnd('/');
        var endpoint = $"{baseUrl}/api/gateway/oob-relay/consume";
        try
        {
            using var http = _httpClientFactory.CreateClient();
            using var msg = new HttpRequestMessage(HttpMethod.Post, endpoint);
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.AgentToken);
            msg.Content = new StringContent(
                JsonSerializer.Serialize(new { relayToken = cred.RelayToken }, JsonOptions),
                Encoding.UTF8,
                "application/json");

            using var resp = await http.SendAsync(msg, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "OOB relay consume failed for command {CommandId}: HTTP {Status}",
                    req.CommandId, (int)resp.StatusCode);
                cred.Username = "";
                cred.Password = "";
                return;
            }

            var body = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            cred.Username = root.GetProperty("username").GetString() ?? "";
            cred.Password = root.GetProperty("password").GetString() ?? "";
            if (root.TryGetProperty("scope", out var scopeEl) && scopeEl.ValueKind == JsonValueKind.String)
                cred.Scope = scopeEl.GetString() ?? cred.Scope;
            if (root.TryGetProperty("scopeId", out var sid) && sid.ValueKind == JsonValueKind.String)
                cred.ScopeId = sid.GetString();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OOB relay consume error for command {CommandId}", req.CommandId);
            cred.Username = "";
            cred.Password = "";
        }
    }

    private async Task PostCommandResultAsync(
        AmtCommandRequest request,
        AmtCommandResult result,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result.CommandId))
        {
            return;
        }

        try
        {
            var status = result.Success ? "succeeded" : "failed";
            var payload = new
            {
                status,
                success = result.Success,
                error = result.Error,
                result = result.Data
            };

            var baseUrl = (_config.CloudApiUrl ?? string.Empty).TrimEnd('/');
            var endpoint = $"{baseUrl}/api/gateway/command/{Uri.EscapeDataString(result.CommandId)}/result";
            using var http = _httpClientFactory.CreateClient();
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _config.AgentToken);
            req.Content = new StringContent(
                JsonSerializer.Serialize(payload, JsonOptions),
                Encoding.UTF8,
                "application/json");

            using var resp = await http.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(cancellationToken);
                var safe = RedactLogBody(body);
                _logger.LogWarning(
                    "Failed posting gateway command result. CommandId={CommandId}, Status={StatusCode}, Body={Body}",
                    result.CommandId, (int)resp.StatusCode, safe);
            }
            else
            {
                _logger.LogDebug("Posted command result to cloud for {CommandId}", result.CommandId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error posting command result to cloud for {CommandId}", result.CommandId);
        }
    }

    private static string RedactLogBody(string? body, int maxLen = 256)
    {
        if (string.IsNullOrEmpty(body))
            return string.Empty;
        var s = body.Trim();
        if (s.Length > maxLen)
            s = s[..maxLen] + "...";
        return System.Text.RegularExpressions.Regex.Replace(
            s,
            @"(?i)(""password""\s*:\s*"")[^""]*("")",
            m => m.Groups[1].Value + "[REDACTED]" + m.Groups[2].Value);
    }
}
