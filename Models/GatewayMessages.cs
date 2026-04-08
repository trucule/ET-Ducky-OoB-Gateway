using System.Text.Json.Serialization;

namespace ETDucky.Gateway.Models;

public class GatewayMessageEnvelope
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("messageId")]
    public string MessageId { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = DateTime.UtcNow.ToString("O");
}

public class AmtCommandRequest
{
    public string Type { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string CommandId { get; set; } = "";
    public string ProviderType { get; set; } = OobProviderType.Amt;
    public string TargetIp { get; set; } = "";
    public int TargetPort { get; set; } = 16992;
    public string Action { get; set; } = "";
    public int Timeout { get; set; } = 10000;
    public AmtCredentialPayload? Credentials { get; set; }
}

public class AmtCredentialPayload
{
    /// <summary>When set, gateway fetches username/password from the cloud over HTTPS (one-time relay).</summary>
    public string? RelayToken { get; set; }

    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string Scope { get; set; } = CredentialScope.Device;
    public string? ScopeId { get; set; }
}

public class DiscoveryScanRequest
{
    public string Type { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string[]? Subnets { get; set; }
}

/// <summary>Optional fields pushed from cloud for runtime gateway behavior (when <see cref="GatewayConfig.AllowCloudConfig"/> is true).</summary>
public class GatewayConfigUpdateMessage
{
    public string Type { get; set; } = "";

    /// <summary>Stored in the in-memory credential store for discovery enrichment.</summary>
    public string? AmtDefaultUsername { get; set; }

    public string? AmtDefaultPassword { get; set; }
}

public class AmtCommandResult
{
    public string Type { get; set; } = "amt_result";
    public string MessageId { get; set; } = "";
    public string CommandId { get; set; } = "";
    public string ProviderType { get; set; } = OobProviderType.Amt;
    public bool Success { get; set; }
    public object? Data { get; set; }
    public string? Error { get; set; }
    public string? ErrorCode { get; set; }
    public int ExecutionTimeMs { get; set; }
}

public static class OobProviderType
{
    public const string Amt = "amt";
    public const string Dash = "dash";
    public const string Ipmi = "ipmi";
}

public static class CredentialScope
{
    public const string Device = "device";
    public const string OrganizationDefault = "organization_default";
    public const string BulkImport = "bulk_import";
}
