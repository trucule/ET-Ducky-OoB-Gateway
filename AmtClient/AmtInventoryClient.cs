using System.Xml.Linq;
using ETDucky.Gateway.Models;

namespace ETDucky.Gateway.AmtClient;

/// <summary>
/// Second-pass discovery enrichment using authenticated WS-Man (inventory classes).
/// Best-effort: failures are logged at debug and do not fail the scan.
/// </summary>
public class AmtInventoryClient
{
    private static readonly string[] GeneralSettingsInstanceIds =
    [
        "Intel(r) AMT: General Settings",
        "Intel(r) AMT:General Settings"
    ];

    private readonly ILogger<AmtInventoryClient> _logger;
    private readonly WsManClient _wsMan;

    public AmtInventoryClient(ILogger<AmtInventoryClient> logger, WsManClient wsMan)
    {
        _logger = logger;
        _wsMan = wsMan;
    }

    public async Task EnrichDiscoveredDeviceAsync(
        DiscoveredDevice device,
        AmtCredentialPayload credentials,
        int budgetMs,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(device.ProviderType, OobProviderType.Amt, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (device.WsmanPort <= 0)
        {
            return;
        }

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(2500, budgetMs)));

        var ct = budgetCts.Token;
        var perCall = Math.Clamp(Math.Max(2000, budgetMs / 5), 2000, 10_000);

        try
        {
            await ApplySetupServiceAsync(device, credentials, perCall, ct).ConfigureAwait(false);
            await ApplyGeneralSettingsAsync(device, credentials, perCall, ct).ConfigureAwait(false);
            await ApplyComputerSystemAsync(device, credentials, perCall, ct).ConfigureAwait(false);
            await ApplyChassisAsync(device, credentials, perCall, ct).ConfigureAwait(false);
            await ApplyProcessorAsync(device, credentials, perCall, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budgetCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("AMT inventory budget exhausted for {Ip}", device.Ip);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AMT inventory enrichment failed for {Ip}", device.Ip);
        }
    }

    private async Task ApplySetupServiceAsync(
        DiscoveredDevice device,
        AmtCredentialPayload credentials,
        int perCallMs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(device.AmtProvisioningState))
        {
            return;
        }

        var roots = await _wsMan.EnumerateInstancesAsync(
                device.Ip,
                device.WsmanPort,
                device.WsmanUseTls,
                AmtWsmanResources.AmtSetupAndConfigurationService,
                credentials,
                perCallMs,
                ct)
            .ConfigureAwait(false);

        if (roots.Count == 0)
        {
            return;
        }

        var ps = FirstInt(roots[0], "ProvisioningState");
        if (ps.HasValue)
        {
            device.AmtProvisioningState = MapProvisioningState(ps.Value);
        }
    }

    private async Task ApplyGeneralSettingsAsync(
        DiscoveredDevice device,
        AmtCredentialPayload credentials,
        int perCallMs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(device.Hostname))
        {
            return;
        }

        foreach (var instanceId in GeneralSettingsInstanceIds)
        {
            ct.ThrowIfCancellationRequested();
            var doc = await _wsMan.TryGetAsync(
                    device.Ip,
                    device.WsmanPort,
                    device.WsmanUseTls,
                    AmtWsmanResources.AmtGeneralSettings,
                    [("InstanceID", instanceId)],
                    credentials,
                    perCallMs,
                    ct)
                .ConfigureAwait(false);

            if (doc == null || doc.Descendants().Any(e => e.Name.LocalName == "Fault"))
            {
                continue;
            }

            var host = doc.Root is { } bodyRoot ? FirstDescendantText(bodyRoot, "HostName") : null;
            if (!string.IsNullOrWhiteSpace(host))
            {
                device.Hostname = host.Trim();
                return;
            }
        }
    }

    private async Task ApplyComputerSystemAsync(
        DiscoveredDevice device,
        AmtCredentialPayload credentials,
        int perCallMs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var roots = await _wsMan.EnumerateInstancesAsync(
                device.Ip,
                device.WsmanPort,
                device.WsmanUseTls,
                AmtWsmanResources.CimComputerSystem,
                credentials,
                perCallMs,
                ct)
            .ConfigureAwait(false);

        if (roots.Count == 0)
        {
            return;
        }

        XElement? best = null;
        var bestScore = -1;
        foreach (var root in roots)
        {
            var mfg = FirstText(root, "Manufacturer");
            var model = FirstText(root, "Model");
            var mem = FirstULong(root, "TotalPhysicalMemory");
            var score = 0;
            if (!string.IsNullOrWhiteSpace(mfg))
            {
                score += 2;
            }

            if (!string.IsNullOrWhiteSpace(model))
            {
                score += 2;
            }

            if (mem.HasValue)
            {
                score += 1;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = root;
            }
        }

        if (best == null || bestScore <= 0)
        {
            return;
        }

        var mf = FirstText(best, "Manufacturer");
        var md = FirstText(best, "Model");
        var ramBytes = FirstULong(best, "TotalPhysicalMemory");

        if (!string.IsNullOrWhiteSpace(mf))
        {
            device.Manufacturer = mf.Trim();
        }

        if (!string.IsNullOrWhiteSpace(md))
        {
            device.Model = md.Trim();
        }

        if (!device.RamMB.HasValue && ramBytes.HasValue)
        {
            device.RamMB = (int)Math.Min(int.MaxValue, ramBytes.Value / (1024UL * 1024UL));
        }
    }

    private async Task ApplyChassisAsync(
        DiscoveredDevice device,
        AmtCredentialPayload credentials,
        int perCallMs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(device.SerialNumber))
        {
            return;
        }

        var roots = await _wsMan.EnumerateInstancesAsync(
                device.Ip,
                device.WsmanPort,
                device.WsmanUseTls,
                AmtWsmanResources.CimChassis,
                credentials,
                perCallMs,
                ct)
            .ConfigureAwait(false);

        foreach (var root in roots)
        {
            var serial = FirstText(root, "SerialNumber");
            if (string.IsNullOrWhiteSpace(serial))
            {
                continue;
            }

            var s = serial.Trim();
            if (s.Equals("Default string", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("To be filled by O.E.M.", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("None", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            device.SerialNumber = s;

            if (string.IsNullOrWhiteSpace(device.Manufacturer))
            {
                var m = FirstText(root, "Manufacturer");
                if (!string.IsNullOrWhiteSpace(m))
                {
                    device.Manufacturer = m.Trim();
                }
            }

            return;
        }
    }

    private async Task ApplyProcessorAsync(
        DiscoveredDevice device,
        AmtCredentialPayload credentials,
        int perCallMs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(device.CpuModel))
        {
            return;
        }

        var roots = await _wsMan.EnumerateInstancesAsync(
                device.Ip,
                device.WsmanPort,
                device.WsmanUseTls,
                AmtWsmanResources.CimProcessor,
                credentials,
                perCallMs,
                ct)
            .ConfigureAwait(false);

        foreach (var root in roots)
        {
            var name = FirstText(root, "Name");
            var brand = FirstText(root, "BrandPartNumber");
            var element = FirstText(root, "ElementName");
            var pick = !string.IsNullOrWhiteSpace(brand)
                ? brand.Trim()
                : !string.IsNullOrWhiteSpace(name)
                    ? name.Trim()
                    : element?.Trim();

            if (string.IsNullOrWhiteSpace(pick))
            {
                continue;
            }

            device.CpuModel = pick;
            return;
        }
    }

    private static string MapProvisioningState(int value) => value switch
    {
        0 => "PreProvisioning",
        1 => "InProvisioning",
        2 => "PostProvisioning",
        _ => $"ProvisioningState({value})"
    };

    private static string? FirstText(XElement root, string localName)
        => root.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;

    private static string? FirstDescendantText(XElement? root, string localName)
    {
        if (root == null)
        {
            return null;
        }

        return root.DescendantsAndSelf().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;
    }

    private static int? FirstInt(XElement root, string localName)
    {
        var t = FirstText(root, localName);
        return int.TryParse(t, out var v) ? v : null;
    }

    private static ulong? FirstULong(XElement root, string localName)
    {
        var t = FirstText(root, localName);
        return ulong.TryParse(t, out var v) ? v : null;
    }
}
