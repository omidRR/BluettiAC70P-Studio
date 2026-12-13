using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using BluettiAC70P.Models;
using BluettiAC70P.Services;
using BluettiAC70P.Storage;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.FileProviders;

Console.OutputEncoding = Encoding.UTF8;

int port = 18950;
bool noBrowser = false;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int p) && p is > 0 and <= 65535)
    {
        port = p;
        i++;
    }
    else if (args[i] == "--no-browser")
    {
        noBrowser = true;
    }
}

var diskWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
if (!Directory.Exists(diskWebRoot))
    diskWebRoot = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Directory.Exists(diskWebRoot) ? diskWebRoot : AppContext.BaseDirectory
});

var embeddedProvider = new EmbeddedWwwrootFileProvider(Assembly.GetExecutingAssembly());
IFileProvider webFileProvider = Directory.Exists(diskWebRoot)
    ? new CompositeFileProvider(new PhysicalFileProvider(diskWebRoot), embeddedProvider)
    : embeddedProvider;

builder.Environment.WebRootFileProvider = webFileProvider;
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton<TelemetryStore>();
builder.Services.AddSingleton<StationMonitorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StationMonitorService>());

var app = builder.Build();
var launchUrl = $"http://127.0.0.1:{port}/";

app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webFileProvider });
app.UseStaticFiles(new StaticFileOptions { FileProvider = webFileProvider });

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

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine($"BLUETTI AC70P Studio is running at {launchUrl}");
    Console.WriteLine("Press Ctrl+C to stop.");
    if (!noBrowser)
        TryOpenBrowser(launchUrl);
});

try
{
    app.Run();
}
catch (Exception ex) when (IsAddressInUse(ex))
{
    Console.WriteLine($"BLUETTI AC70P Studio is already running at {launchUrl}");
    if (!noBrowser)
        TryOpenBrowser(launchUrl);
}

static bool IsAddressInUse(Exception ex)
{
    for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
    {
        if (cur is AddressInUseException || (cur is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse))
            return true;
    }
    return false;
}

static void TryOpenBrowser(string url)
{
    try
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
    catch
    {
        // Headless or restricted environment
    }
}

internal sealed record ConnectRequest(string MacAddress, string? DeviceName);
internal sealed record SettingsRequest(int PollIntervalSeconds, bool AutoHibernateEnabled, int HibernateAtSoc);
