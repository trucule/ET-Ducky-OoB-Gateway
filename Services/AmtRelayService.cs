using ETDucky.Gateway.Models;
using ETDucky.Gateway.AmtClient;
using System.Net.Sockets;

namespace ETDucky.Gateway.Services;

/// <summary>
/// Executes OOB commands over the LAN directly to the target BMC (WS-Man for Intel AMT / DASH; IPMI path separate).
/// DASH targets use the same Intel ME WS-Management stack as AMT once a port is chosen (discovery may use 623 or 16992/16993).
/// </summary>
public class AmtRelayService : IAmtRelayService
{
    private readonly ILogger<AmtRelayService> _logger;
    private readonly WsManClient _wsManClient;
    private readonly AmtPowerManager _powerManager;

    public AmtRelayService(
        ILogger<AmtRelayService> logger,
        WsManClient wsManClient,
        AmtPowerManager powerManager)
    {
        _logger = logger;
        _wsManClient = wsManClient;
        _powerManager = powerManager;
    }

    public async Task<AmtCommandResult> ExecuteAsync(AmtCommandRequest request, CancellationToken cancellationToken = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        _logger.LogInformation(
            "AMT command received. Action={Action}, Target={Target}:{Port}, CommandId={CommandId}",
            request.Action, request.TargetIp, request.TargetPort, request.CommandId);

        try
        {
            var provider = (request.ProviderType ?? OobProviderType.Amt).Trim().ToLowerInvariant();
            if (provider is not (OobProviderType.Amt or OobProviderType.Dash or OobProviderType.Ipmi))
            {
                provider = OobProviderType.Amt;
            }

            var useTls = request.TargetPort == 16993;
            var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();

            if (provider == OobProviderType.Ipmi)
            {
                return await ExecuteIpmiAsync(request, action, sw, cancellationToken);
            }

            if (action == "identify")
            {
                var identify = await _wsManClient.IdentifyAsync(
                    request.TargetIp,
                    request.TargetPort,
                    useTls,
                    request.Timeout,
                    cancellationToken);

                sw.Stop();
                return new AmtCommandResult
                {
                    MessageId = request.MessageId,
                    CommandId = request.CommandId,
                    ProviderType = provider,
                    Success = identify != null,
                    Data = identify,
                    Error = identify == null ? "AMT identify failed" : null,
                    ErrorCode = identify == null ? "AMT_IDENTIFY_FAILED" : null,
                    ExecutionTimeMs = (int)sw.ElapsedMilliseconds
                };
            }

            if (request.Credentials == null ||
                string.IsNullOrWhiteSpace(request.Credentials.Username) ||
                string.IsNullOrWhiteSpace(request.Credentials.Password))
            {
                sw.Stop();
                return new AmtCommandResult
                {
                    MessageId = request.MessageId,
                    CommandId = request.CommandId,
                    ProviderType = provider,
                    Success = false,
                    Error = "AMT credentials are required for this action.",
                    ErrorCode = "MISSING_CREDENTIALS",
                    ExecutionTimeMs = (int)sw.ElapsedMilliseconds
                };
            }

            switch (action)
            {
                case "power_status":
                {
                    var state = await _powerManager.GetPowerStateAsync(
                        request.TargetIp, request.TargetPort, useTls,
                        request.Credentials, request.Timeout, cancellationToken);
                    sw.Stop();
                    return new AmtCommandResult
                    {
                        MessageId = request.MessageId,
                        CommandId = request.CommandId,
                        ProviderType = provider,
                        Success = state.HasValue,
                        Data = new { powerState = state, powerStateName = ToPowerStateName(state) },
                        Error = state.HasValue ? null : "Power state was not returned.",
                        ErrorCode = state.HasValue ? null : "AMT_NO_POWER_STATE",
                        ExecutionTimeMs = (int)sw.ElapsedMilliseconds
                    };
                }
                case "power_on":
                case "power_off":
                case "power_reset":
                case "power_graceful_shutdown":
                {
                    var targetState = action switch
                    {
                        "power_on" => 2,
                        "power_reset" => 5,
                        "power_off" => 8,
                        "power_graceful_shutdown" => 12,
                        _ => 2
                    };

                    var ret = await _powerManager.RequestPowerStateChangeAsync(
                        request.TargetIp, request.TargetPort, useTls,
                        request.Credentials, targetState, request.Timeout, cancellationToken);

                    sw.Stop();
                    return new AmtCommandResult
                    {
                        MessageId = request.MessageId,
                        CommandId = request.CommandId,
                        ProviderType = provider,
                        Success = ret.GetValueOrDefault(-1) == 0,
                        Data = new { targetPowerState = targetState, returnValue = ret },
                        Error = ret.GetValueOrDefault(-1) == 0 ? null : $"AMT returned {ret}",
                        ErrorCode = ret.GetValueOrDefault(-1) == 0 ? null : "AMT_POWER_ACTION_FAILED",
                        ExecutionTimeMs = (int)sw.ElapsedMilliseconds
                    };
                }
                default:
                    sw.Stop();
                    return new AmtCommandResult
                    {
                        MessageId = request.MessageId,
                        CommandId = request.CommandId,
                        ProviderType = provider,
                        Success = false,
                        Error = $"OOB action '{request.Action}' is not supported for provider '{provider}' in this build.",
                        ErrorCode = "UNSUPPORTED_ACTION",
                        ExecutionTimeMs = (int)sw.ElapsedMilliseconds
                    };
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "AMT command failed. Action={Action} CommandId={CommandId}", request.Action, request.CommandId);
            return new AmtCommandResult
            {
                MessageId = request.MessageId,
                CommandId = request.CommandId,
                ProviderType = request.ProviderType ?? OobProviderType.Amt,
                Success = false,
                Error = ex.Message,
                ErrorCode = "AMT_EXECUTION_EXCEPTION",
                ExecutionTimeMs = (int)sw.ElapsedMilliseconds
            };
        }
    }

    private async Task<AmtCommandResult> ExecuteIpmiAsync(
        AmtCommandRequest request,
        string action,
        System.Diagnostics.Stopwatch sw,
        CancellationToken cancellationToken)
    {
        if (action != "identify")
        {
            sw.Stop();
            return new AmtCommandResult
            {
                MessageId = request.MessageId,
                CommandId = request.CommandId,
                ProviderType = OobProviderType.Ipmi,
                Success = false,
                Error = "IPMI provider currently supports identify only in this build.",
                ErrorCode = "UNSUPPORTED_ACTION",
                ExecutionTimeMs = (int)sw.ElapsedMilliseconds
            };
        }

        var reachable = await IsTcpReachableAsync(request.TargetIp, request.TargetPort <= 0 ? 623 : request.TargetPort, request.Timeout, cancellationToken);
        sw.Stop();
        return new AmtCommandResult
        {
            MessageId = request.MessageId,
            CommandId = request.CommandId,
            ProviderType = OobProviderType.Ipmi,
            Success = reachable,
            Data = new { protocol = "ipmi", reachable, port = request.TargetPort <= 0 ? 623 : request.TargetPort },
            Error = reachable ? null : "IPMI endpoint unreachable",
            ErrorCode = reachable ? null : "IPMI_UNREACHABLE",
            ExecutionTimeMs = (int)sw.ElapsedMilliseconds
        };
    }

    private static async Task<bool> IsTcpReachableAsync(string ip, int port, int timeoutMs, CancellationToken cancellationToken)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(250, timeoutMs)));
            await tcp.ConnectAsync(ip, port, cts.Token);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static string ToPowerStateName(int? state) => state switch
    {
        2 => "On",
        3 => "SleepLight",
        4 => "SleepDeep",
        6 => "OffHard",
        7 => "Hibernate",
        8 => "OffSoft",
        13 => "OffHardGraceful",
        _ => "Unknown"
    };
}
