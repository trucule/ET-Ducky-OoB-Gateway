namespace ETDucky.Gateway.Models;

public class DiscoveredDevice
{
    public string Ip { get; set; } = "";
    public string ProviderType { get; set; } = OobProviderType.Amt;
    public string? Mac { get; set; }
    public string? Hostname { get; set; }
    public string? AmtVersion { get; set; }
    public string? AmtProvisioningState { get; set; }
    public string? CpuModel { get; set; }
    public int? RamMB { get; set; }
    public string? SerialNumber { get; set; }
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public bool TlsSupported { get; set; }

    /// <summary>WS-Man port used for successful AMT identify (e.g. 16992 / 16993).</summary>
    public int WsmanPort { get; set; }

    /// <summary>Whether WS-Man used TLS for the successful identify (matches <see cref="TlsSupported"/>).</summary>
    public bool WsmanUseTls { get; set; }

    public int? PowerState { get; set; }
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
}
