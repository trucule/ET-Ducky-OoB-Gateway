using System.ComponentModel.DataAnnotations;

namespace ETDucky.Gateway.Models;

public class GatewayConfig
{
    [Required]
    public string CloudApiUrl { get; set; } = "https://etducky.com";

    [Required]
    public string CloudWsUrl { get; set; } = "wss://etducky.com/ws/gateway";

    [Required]
    public string AgentToken { get; set; } = "";

    public int ScanIntervalMinutes { get; set; } = 15;
    public string[] ScanSubnets { get; set; } = ["auto"];
    public int AmtPort { get; set; } = 16992;
    public int AmtTlsPort { get; set; } = 16993;
    public int DashPort { get; set; } = 623;
    public int IpmiPort { get; set; } = 623;
    public bool PreferTls { get; set; } = true;
    public int HeartbeatIntervalSeconds { get; set; } = 30;
    public bool LocalUiEnabled { get; set; } = true;
    public int LocalUiPort { get; set; } = 8080;
    public bool AllowCloudConfig { get; set; } = true;
    public string DistributionChannel { get; set; } = "package";
    public bool EnableGatewayRedundancy { get; set; } = true;
    public string? GatewayClusterId { get; set; }
    public string GatewayName { get; set; } = "ET Ducky Out of Band Management Gateway";
    public string LogLevel { get; set; } = "Information";

    /// <summary>
    /// Optional org-wide AMT admin user for authenticated discovery enrichment (WS-Man inventory).
    /// Prefer user secrets / env vars; do not commit real passwords.
    /// </summary>
    public string? AmtDefaultUsername { get; set; }

    public string? AmtDefaultPassword { get; set; }

    /// <summary>When true and default credentials are available, run a second WS-Man pass after identify.</summary>
    public bool DiscoveryEnrichWithAmtCredentials { get; set; } = true;

    /// <summary>Overall timeout budget (ms) per device for all enrichment WS-Man calls.</summary>
    public int DiscoveryEnrichTimeoutMs { get; set; } = 12000;

    /// <summary>Max concurrent enrichment operations per scan (limits load on AMT endpoints).</summary>
    public int DiscoveryEnrichMaxConcurrency { get; set; } = 4;
}
