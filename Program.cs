using ETDucky.Gateway.Models;
using ETDucky.Gateway.Services;
using Microsoft.Extensions.Options;
using Serilog;

namespace ETDucky.Gateway;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.Console()
            .WriteTo.File(
                path: Path.Combine(AppContext.BaseDirectory, "logs", "gateway-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7)
            .CreateLogger();

        try
        {
            var builder = Host.CreateApplicationBuilder(args);
            builder.Services.AddSerilog();

            builder.Services
                .AddOptions<GatewayConfig>()
                .Bind(builder.Configuration.GetSection("Gateway"))
                .ValidateDataAnnotations()
                .Validate(static c => !string.IsNullOrWhiteSpace(c.CloudApiUrl), "Gateway:CloudApiUrl is required")
                .Validate(static c => !string.IsNullOrWhiteSpace(c.CloudWsUrl), "Gateway:CloudWsUrl is required")
                .Validate(static c => !string.IsNullOrWhiteSpace(c.AgentToken), "Gateway:AgentToken is required")
                .ValidateOnStart();

            builder.Services.AddSingleton<CredentialStoreService>();
            builder.Services.AddHttpClient();
            builder.Services.AddSingleton<AmtClient.WsManClient>();
            builder.Services.AddSingleton<AmtClient.AmtInventoryClient>();
            builder.Services.AddSingleton<AmtClient.AmtPowerManager>();
            builder.Services.AddSingleton<IAmtRelayService, AmtRelayService>();
            builder.Services.AddSingleton<IDiscoveryService, DiscoveryService>();
            builder.Services.AddSingleton<ICloudConnectionService, CloudConnectionService>();
            builder.Services.AddSingleton<IHeartbeatService, HeartbeatService>();
            builder.Services.AddSingleton<IRedundancyLeaseService, RedundancyLeaseService>();
            builder.Services.AddSingleton<LocalUiService>();
            builder.Services.AddSingleton<UpdateService>();

            // Hosted service registration order matters for startup logs only.
            builder.Services.AddHostedService(sp => (CloudConnectionService)sp.GetRequiredService<ICloudConnectionService>());
            builder.Services.AddHostedService(sp => (DiscoveryService)sp.GetRequiredService<IDiscoveryService>());
            builder.Services.AddHostedService(sp => (HeartbeatService)sp.GetRequiredService<IHeartbeatService>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<LocalUiService>());

            var host = builder.Build();

            var cfg = host.Services.GetRequiredService<IOptions<GatewayConfig>>().Value;
            Log.Information(
                "Starting ETDucky.Gateway | CloudApi: {Api} | ScanInterval: {ScanMinutes}m | Heartbeat: {Heartbeat}s",
                cfg.CloudApiUrl, cfg.ScanIntervalMinutes, cfg.HeartbeatIntervalSeconds);

            await host.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "ETDucky.Gateway terminated unexpectedly");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }
}
