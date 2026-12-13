using BluettiAC70P.Models;
using BluettiAC70P.Services;
using BluettiAC70P.Storage;

var builder = WebApplication.CreateBuilder(args);

int port = 18950;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--port" && int.TryParse(args[i + 1], out int p) && p is > 0 and <= 65535)
        port = p;
}

builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton<TelemetryStore>();
builder.Services.AddSingleton<StationMonitorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StationMonitorService>());

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new { ok = true, service = "BluettiAC70P" }));

app.MapGet("/api/now", (StationMonitorService monitor) =>
{
    return Results.Ok(new
    {
        telemetry = monitor.LatestTelemetry,
        config = monitor.CurrentConfig,
        scanning = monitor.IsScanning,
        consecutiveFailures = monitor.ConsecutiveFailures,
        events = monitor.RecentEvents
    });
});

app.MapGet("/api/history", (int? hours, TelemetryStore store) =>
{
    return Results.Ok(store.GetHistoryResponse(hours ?? 24));
});

app.MapPost("/api/ble/scan", async (StationMonitorService monitor, CancellationToken ct) =>
{
    try
    {
        var res = await monitor.ScanAsync(ct);
        return Results.Ok(res);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.BadRequest(new { ok = false, error = ex.Message });
    }
});

app.MapPost("/api/ble/auto-connect", async (StationMonitorService monitor, CancellationToken ct) =>
{
    try
    {
        var (connected, alreadyConnected, selected, scan) = await monitor.AutoDetectAndConnectAsync(ct);
        return Results.Ok(new
        {
            ok = true,
            connected,
            alreadyConnected,
            selected,
            scan,
            telemetry = monitor.LatestTelemetry
        });
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.BadRequest(new { ok = false, connected = false, error = ex.Message });
    }
});

app.MapPost("/api/ble/connect", async (ConnectRequest req, StationMonitorService monitor, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.MacAddress))
        return Results.BadRequest(new { ok = false, error = "آدرس MAC الزامی است." });

    try
    {
        await monitor.ConnectToDeviceAsync(req.MacAddress, req.DeviceName, ct);
        return Results.Ok(new { ok = true, telemetry = monitor.LatestTelemetry });
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        return Results.BadRequest(new { ok = false, error = ex.Message });
    }
});

app.MapPost("/api/ble/disconnect", async (StationMonitorService monitor) =>
{
    try
    {
        await monitor.DisconnectAsync();
        return Results.Ok(new { ok = true });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { ok = false, error = ex.Message });
    }
});

app.MapPost("/api/control", async (ControlWriteRequest req, StationMonitorService monitor, CancellationToken ct) =>
{
    try
    {
        var updated = await monitor.WriteControlAsync(req, ct);
        return Results.Ok(new { ok = true, telemetry = updated });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { ok = false, error = ex.Message });
    }
});

app.MapGet("/api/ble/probe", async (StationMonitorService monitor, CancellationToken ct) =>
{
    try
    {
        var list = await monitor.ProbeRegistersAsync(ct);
        return Results.Ok(new { count = list.Count, registers = list });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/register", async (RawRegisterWriteRequest req, StationMonitorService monitor, CancellationToken ct) =>
{
    try
    {
        var updated = await monitor.WriteRawRegisterAsync(req.Address, req.Value, ct);
        return Results.Ok(new { ok = true, telemetry = updated });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { ok = false, error = ex.Message });
    }
});

app.MapPost("/api/settings", (SettingsRequest req, StationMonitorService monitor) =>
{
    monitor.UpdateSettings(req.PollIntervalSeconds, req.AutoHibernateEnabled, req.HibernateAtSoc);
    return Results.Ok(new { ok = true, config = monitor.CurrentConfig });
});

app.Run();

internal sealed record ConnectRequest(string MacAddress, string? DeviceName);
internal sealed record SettingsRequest(int PollIntervalSeconds, bool AutoHibernateEnabled, int HibernateAtSoc);
