using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Channels;
using ETDucky.Gateway.Models;
using ETDucky.Gateway.AmtClient;
using Microsoft.Extensions.Options;

namespace ETDucky.Gateway.Services;

public class DiscoveryService : BackgroundService, IDiscoveryService
{
    private readonly ILogger<DiscoveryService> _logger;
    private readonly GatewayConfig _config;
    private readonly ICloudConnectionService _cloudConnectionService;
    private readonly IRedundancyLeaseService _leaseService;
    private readonly WsManClient _wsManClient;
    private readonly AmtInventoryClient _amtInventoryClient;
    private readonly CredentialStoreService _credentialStore;
    private readonly Channel<ScanRequest> _scanRequests;
    private readonly ConcurrentDictionary<string, DiscoveredDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? _lastDiscoveryUtc;
    public DateTime? LastDiscoveryUtc => _lastDiscoveryUtc;

    public DiscoveryService(
        ILogger<DiscoveryService> logger,
        IOptions<GatewayConfig> config,
        ICloudConnectionService cloudConnectionService,
        IRedundancyLeaseService leaseService,
        WsManClient wsManClient,
        AmtInventoryClient amtInventoryClient,
        CredentialStoreService credentialStore)
    {
        _logger = logger;
        _config = config.Value;
        _cloudConnectionService = cloudConnectionService;
        _leaseService = leaseService;
        _wsManClient = wsManClient;
        _amtInventoryClient = amtInventoryClient;
        _credentialStore = credentialStore;
        _scanRequests = Channel.CreateUnbounded<ScanRequest>();
    }

    public Task TriggerScanAsync(string reason, string[]? explicitSubnets = null, CancellationToken cancellationToken = default)
    {
        var request = new ScanRequest(reason, explicitSubnets);
        return _scanRequests.Writer.WriteAsync(request, cancellationToken).AsTask();
    }

    public IReadOnlyCollection<DiscoveredDevice> Snapshot() => _devices.Values.ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Discovery service started. Interval={Minutes}m",
            _config.ScanIntervalMinutes);

        await TriggerScanAsync("startup", cancellationToken: stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var periodicDelayTask = Task.Delay(TimeSpan.FromMinutes(Math.Max(1, _config.ScanIntervalMinutes)), stoppingToken);
            var readTask = _scanRequests.Reader.ReadAsync(stoppingToken).AsTask();

            var completed = await Task.WhenAny(periodicDelayTask, readTask);
            if (completed == periodicDelayTask)
            {
                await RunScanAsync(new ScanRequest("scheduled", null), stoppingToken);
                continue;
            }

            var request = await readTask;
            await RunScanAsync(request, stoppingToken);
        }
    }

    private async Task RunScanAsync(ScanRequest request, CancellationToken cancellationToken)
    {
        const string leaseResource = "discovery:scan";
        var leaseAcquired = await _leaseService.TryAcquireAsync(leaseResource, leaseSeconds: 45, cancellationToken);
        if (!leaseAcquired)
        {
            _logger.LogInformation("Skipping discovery scan because lease is owned by another gateway.");
            return;
        }

        var scanStopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var subnets = request.ExplicitSubnets ?? _config.ScanSubnets;

            _logger.LogInformation("Starting discovery scan. Reason={Reason}, Subnets={Subnets}", request.Reason, string.Join(",", subnets));

            var devices = await DiscoverDevicesAsync(subnets, cancellationToken);
            _lastDiscoveryUtc = DateTime.UtcNow;

            await EnrichDiscoveredDevicesAsync(devices, cancellationToken);

            foreach (var device in devices)
            {
                _devices[device.Ip] = device;
            }

            scanStopwatch.Stop();
            await _cloudConnectionService.QueueMessageAsync(new
            {
                type = "discovery_result",
                messageId = Guid.NewGuid().ToString(),
                timestamp = DateTime.UtcNow.ToString("O"),
                devicesFound = devices.Length,
                devices = devices,
                scanDurationMs = scanStopwatch.ElapsedMilliseconds
            }, cancellationToken);

            _logger.LogInformation(
                "Discovery scan completed. Reason={Reason}, Found={Found}, DurationMs={Duration}",
                request.Reason, devices.Length, scanStopwatch.ElapsedMilliseconds);
        }
        finally
        {
            await _leaseService.ReleaseAsync(leaseResource, cancellationToken);
        }
    }

    private async Task<DiscoveredDevice[]> DiscoverDevicesAsync(string[] subnets, CancellationToken cancellationToken)
    {
        var targets = ResolveTargets(subnets);
        _logger.LogInformation("Discovery target IP count: {Count}", targets.Count);

        var liveHosts = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = 50, CancellationToken = cancellationToken },
            async (ip, ct) =>
            {
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync(ip, 500);
                    if (reply.Status == IPStatus.Success)
                    {
                        liveHosts.Add(ip);
                    }
                }
                catch
                {
                    // best-effort scan
                }
            });

        _logger.LogInformation("Discovery ping alive hosts: {Count}", liveHosts.Count);

        var discovered = new ConcurrentBag<DiscoveredDevice>();
        await Parallel.ForEachAsync(
            liveHosts,
            new ParallelOptions { MaxDegreeOfParallelism = 20, CancellationToken = cancellationToken },
            async (ip, ct) =>
            {
                var device = await ProbeAmtAsync(ip, ct);
                if (device != null)
                {
                    discovered.Add(device);
                }
            });

        return discovered.ToArray();
    }

    private async Task EnrichDiscoveredDevicesAsync(DiscoveredDevice[] devices, CancellationToken cancellationToken)
    {
        if (!_config.DiscoveryEnrichWithAmtCredentials || devices.Length == 0)
        {
            return;
        }

        var creds = ResolveDefaultAmtCredentials();
        if (creds == null)
        {
            _logger.LogDebug("Discovery enrichment skipped: no AMT default credentials (set Gateway:AmtDefaultUsername/Password or config_update).");
            return;
        }

        var wsmanTargets = devices
            .Where(d =>
                d.WsmanPort > 0 &&
                (string.Equals(d.ProviderType, OobProviderType.Amt, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(d.ProviderType, OobProviderType.Dash, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        if (wsmanTargets.Length == 0)
        {
            return;
        }

        var concurrency = Math.Clamp(_config.DiscoveryEnrichMaxConcurrency, 1, 32);
        using var gate = new SemaphoreSlim(concurrency);
        var budgetMs = Math.Clamp(_config.DiscoveryEnrichTimeoutMs, 3000, 120_000);

        _logger.LogInformation(
            "Discovery enrichment starting for {Count} AMT/DASH host(s) (concurrency={Concurrency}, budgetMs={Budget}).",
            wsmanTargets.Length,
            concurrency,
            budgetMs);

        await Task.WhenAll(wsmanTargets.Select(async d =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _amtInventoryClient.EnrichDiscoveredDeviceAsync(d, creds, budgetMs, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Discovery enrichment failed for {Ip}", d.Ip);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private AmtCredentialPayload? ResolveDefaultAmtCredentials()
    {
        var u = _config.AmtDefaultUsername ?? _credentialStore.Get(CredentialStoreService.KeyAmtDefaultUsername);
        var p = _config.AmtDefaultPassword ?? _credentialStore.Get(CredentialStoreService.KeyAmtDefaultPassword);
        if (string.IsNullOrWhiteSpace(u) || string.IsNullOrWhiteSpace(p))
        {
            return null;
        }

        return new AmtCredentialPayload
        {
            Username = u.Trim(),
            Password = p,
            Scope = CredentialScope.OrganizationDefault
        };
    }

    private async Task<DiscoveredDevice?> ProbeAmtAsync(string ip, CancellationToken cancellationToken)
    {
        var timeoutMs = 2000;
        var tlsFirst = _config.PreferTls;
        var firstPort = tlsFirst ? _config.AmtTlsPort : _config.AmtPort;
        var secondPort = tlsFirst ? _config.AmtPort : _config.AmtTlsPort;
        var firstTls = tlsFirst;
        var secondTls = !tlsFirst;

        var first = await TryIdentifyAsync(ip, firstPort, firstTls, timeoutMs, cancellationToken);
        if (first != null)
        {
            return first;
        }

        var second = await TryIdentifyAsync(ip, secondPort, secondTls, timeoutMs, cancellationToken);
        if (second != null)
        {
            return second;
        }

        // DASH best-effort identify on port 623 (non-TLS by default in many environments).
        var dash = await TryIdentifyAsync(ip, _config.DashPort, false, timeoutMs, cancellationToken);
        if (dash != null)
        {
            dash.ProviderType = OobProviderType.Dash;
            return dash;
        }

        return null;
    }

    private async Task<DiscoveredDevice?> TryIdentifyAsync(
        string ip,
        int port,
        bool useTls,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            var identify = await _wsManClient.IdentifyAsync(ip, port, useTls, timeoutMs, cancellationToken);
            if (identify == null)
            {
                return null;
            }

            // Require Intel AMT signature to reduce false positives.
            var vendor = identify.ProductVendor ?? string.Empty;
            if (!vendor.Contains("Intel", StringComparison.OrdinalIgnoreCase) &&
                !(identify.ProductVersion ?? string.Empty).Contains("AMT", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return new DiscoveredDevice
            {
                Ip = ip,
                Hostname = await TryResolveHostnameAsync(ip, cancellationToken),
                AmtVersion = identify.ProductVersion,
                Manufacturer = identify.ProductVendor,
                Model = identify.ProductVersion,
                TlsSupported = useTls,
                WsmanPort = port,
                WsmanUseTls = useTls,
                ProviderType = OobProviderType.Amt,
                LastSeenUtc = DateTime.UtcNow
            };
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryResolveHostnameAsync(string ip, CancellationToken cancellationToken)
    {
        try
        {
            var entryTask = Dns.GetHostEntryAsync(ip);
            var completed = await Task.WhenAny(entryTask, Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken));
            if (completed != entryTask)
            {
                return null;
            }

            var entry = await entryTask;
            return string.IsNullOrWhiteSpace(entry.HostName) ? null : entry.HostName;
        }
        catch
        {
            return null;
        }
    }

    private List<string> ResolveTargets(string[] configuredSubnets)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subnets = configuredSubnets
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToArray();

        foreach (var subnet in subnets)
        {
            if (string.Equals(subnet, "auto", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var cidr in GetAutoCidrs())
                {
                    foreach (var ip in ExpandCidr(cidr))
                    {
                        targets.Add(ip);
                    }
                }
                continue;
            }

            foreach (var ip in ExpandCidr(subnet))
            {
                targets.Add(ip);
            }
        }

        return targets.ToList();
    }

    private static IEnumerable<string> GetAutoCidrs()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            var props = ni.GetIPProperties();
            foreach (var uni in props.UnicastAddresses)
            {
                if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                if (IPAddress.IsLoopback(uni.Address) || uni.IPv4Mask == null)
                {
                    continue;
                }

                var prefix = PrefixLengthFromMask(uni.IPv4Mask);
                if (prefix is < 8 or > 30)
                {
                    continue;
                }

                yield return $"{uni.Address}/{prefix}";
            }
        }
    }

    private static int PrefixLengthFromMask(IPAddress mask)
    {
        var bytes = mask.GetAddressBytes();
        var bits = 0;
        foreach (var b in bytes)
        {
            var v = b;
            while (v != 0)
            {
                bits += (v & 0x80) == 0x80 ? 1 : 0;
                v <<= 1;
            }
        }

        return bits;
    }

    private static IEnumerable<string> ExpandCidr(string cidr)
    {
        var slash = cidr.IndexOf('/');
        if (slash <= 0)
        {
            yield break;
        }

        var ipPart = cidr[..slash];
        var prefixPart = cidr[(slash + 1)..];
        if (!IPAddress.TryParse(ipPart, out var ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork ||
            !int.TryParse(prefixPart, out var prefix) ||
            prefix is < 8 or > 30)
        {
            yield break;
        }

        var ipBytes = ip.GetAddressBytes();
        var ipUint = ((uint)ipBytes[0] << 24) | ((uint)ipBytes[1] << 16) | ((uint)ipBytes[2] << 8) | ipBytes[3];
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        var network = ipUint & mask;
        var broadcast = network | ~mask;

        // Skip network and broadcast addresses.
        for (var addr = network + 1; addr < broadcast; addr++)
        {
            var bytes = new[]
            {
                (byte)((addr >> 24) & 0xFF),
                (byte)((addr >> 16) & 0xFF),
                (byte)((addr >> 8) & 0xFF),
                (byte)(addr & 0xFF)
            };
            yield return new IPAddress(bytes).ToString();
        }
    }

    private sealed record ScanRequest(string Reason, string[]? ExplicitSubnets);
}
