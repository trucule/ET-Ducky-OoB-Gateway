using System.Net;
using System.Text;
using System.Text.Json;
using ETDucky.Gateway.Models;
using Microsoft.Extensions.Options;

namespace ETDucky.Gateway.Services;

public class LocalUiService : BackgroundService
{
    private readonly ILogger<LocalUiService> _logger;
    private readonly GatewayConfig _config;
    private readonly ICloudConnectionService _cloudConnectionService;
    private readonly IDiscoveryService _discoveryService;
    private readonly string _localUiRoot;
    private HttpListener? _listener;

    public LocalUiService(
        ILogger<LocalUiService> logger,
        IOptions<GatewayConfig> config,
        ICloudConnectionService cloudConnectionService,
        IDiscoveryService discoveryService)
    {
        _logger = logger;
        _config = config.Value;
        _cloudConnectionService = cloudConnectionService;
        _discoveryService = discoveryService;
        _localUiRoot = Path.Combine(AppContext.BaseDirectory, "LocalUi");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.LocalUiEnabled)
        {
            _logger.LogInformation("Local UI disabled by configuration.");
            return;
        }

        var port = Math.Clamp(_config.LocalUiPort, 1, 65535);
        var prefix = $"http://+:{port}/";
        _listener = new HttpListener();
        _listener.Prefixes.Add(prefix);

        try
        {
            _listener.Start();
            _logger.LogInformation("Local UI started on {Prefix}", prefix);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed starting Local UI listener on {Prefix}", prefix);
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var contextTask = _listener.GetContextAsync();
                var completed = await Task.WhenAny(contextTask, Task.Delay(1000, stoppingToken));
                if (completed != contextTask)
                {
                    continue;
                }

                var context = await contextTask;
                _ = HandleRequestAsync(context, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // expected on shutdown
        }
        finally
        {
            if (_listener.IsListening)
            {
                _listener.Stop();
            }
            _listener.Close();
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken cancellationToken)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath?.TrimEnd('/').ToLowerInvariant() ?? "/";
            if (string.IsNullOrEmpty(path))
            {
                path = "/";
            }

            if (path == "/health")
            {
                await WriteJsonAsync(ctx.Response, new
                {
                    status = "ok",
                    cloudConnected = _cloudConnectionService.IsConnected,
                    lastDiscovery = _discoveryService.LastDiscoveryUtc?.ToString("O"),
                    timestamp = DateTime.UtcNow.ToString("O")
                }, cancellationToken);
                return;
            }

            if (path.StartsWith("/local-ui/", StringComparison.Ordinal))
            {
                var rel = path["/local-ui/".Length..];
                if (rel.Contains("..", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(rel))
                {
                    await NotFoundAsync(ctx.Response, cancellationToken);
                    return;
                }

                var filePath = Path.Combine(_localUiRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(filePath))
                {
                    await NotFoundAsync(ctx.Response, cancellationToken);
                    return;
                }

                var ext = Path.GetExtension(filePath).ToLowerInvariant();
                var contentType = ext switch
                {
                    ".css" => "text/css; charset=utf-8",
                    ".js" => "application/javascript; charset=utf-8",
                    ".html" => "text/html; charset=utf-8",
                    ".svg" => "image/svg+xml",
                    _ => "application/octet-stream"
                };
                await WriteFileAsync(ctx.Response, filePath, contentType, cancellationToken);
                return;
            }

            var accept = ctx.Request.Headers["Accept"]?.ToString() ?? "";
            var wantsHtml = accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
            if (path == "/ui" || (path == "/" && wantsHtml))
            {
                var indexPath = Path.Combine(_localUiRoot, "index.html");
                if (File.Exists(indexPath))
                {
                    await WriteFileAsync(ctx.Response, indexPath, "text/html; charset=utf-8", cancellationToken);
                    return;
                }
            }

            if (path == "/summary" || path == "/")
            {
                var devices = _discoveryService.Snapshot();
                await WriteJsonAsync(ctx.Response, new
                {
                    gateway = new
                    {
                        name = _config.GatewayName,
                        clusterId = _config.GatewayClusterId,
                        redundancyEnabled = _config.EnableGatewayRedundancy
                    },
                    cloudConnected = _cloudConnectionService.IsConnected,
                    lastDiscovery = _discoveryService.LastDiscoveryUtc?.ToString("O"),
                    devices = new
                    {
                        total = devices.Count,
                        amt = devices.Count(d => d.ProviderType == OobProviderType.Amt),
                        dash = devices.Count(d => d.ProviderType == OobProviderType.Dash),
                        ipmi = devices.Count(d => d.ProviderType == OobProviderType.Ipmi)
                    },
                    timestamp = DateTime.UtcNow.ToString("O")
                }, cancellationToken);
                return;
            }

            await NotFoundAsync(ctx.Response, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Local UI request handling failed");
            try
            {
                ctx.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                await WriteJsonAsync(ctx.Response, new { error = "internal_error" }, cancellationToken);
            }
            catch
            {
                // ignore write failures
            }
        }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private static async Task NotFoundAsync(HttpListenerResponse response, CancellationToken cancellationToken)
    {
        response.StatusCode = (int)HttpStatusCode.NotFound;
        await WriteJsonAsync(response, new { error = "Not found" }, cancellationToken);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, object payload, CancellationToken cancellationToken)
    {
        response.ContentType = "application/json";
        var json = JsonSerializer.Serialize(payload);
        var bytes = Encoding.UTF8.GetBytes(json);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken);
    }

    private static async Task WriteFileAsync(
        HttpListenerResponse response,
        string path,
        string contentType,
        CancellationToken cancellationToken)
    {
        response.ContentType = contentType;
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken);
    }
}
