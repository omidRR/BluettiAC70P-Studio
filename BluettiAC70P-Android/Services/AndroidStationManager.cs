using System.Text.Json;
using Android.Content;
using BluettiAC70P.Android.Bluetooth;
using BluettiAC70P.Android.Storage;
using BluettiAC70P.Models;

namespace BluettiAC70P.Android.Services;

internal sealed class AndroidStationManager : IAsyncDisposable
{
    private static readonly Dictionary<string, ushort> ControlRegisters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ac"] = 2011,
        ["dc"] = 2012,
        ["eco_dc"] = 2014,
        ["eco_dc_hours"] = 2015,
        ["eco_ac"] = 2017,
        ["eco_ac_hours"] = 2018,
        ["charging_mode"] = 2020,
        ["power_lifting"] = 2021,
        ["soc_min"] = 2022,
        ["soc_max"] = 2023,
        ["display_timeout"] = 2067,
        ["grid_enhancement"] = 2225,
        ["generator_mode"] = 2246
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Context _context;
    private readonly AndroidTelemetryStore _store;
    private readonly AndroidBleClient _ble;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly SemaphoreSlim _pollLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    private AppConfig _config;
    private Ac70pTelemetry _latest;
    private bool _isScanning;
    private int _consecutiveFailures;
    private bool _started;
    private DateTimeOffset _lastSavedHistoryAt = DateTimeOffset.MinValue;
    private long _connectionEpoch;

    public AndroidStationManager(Context context)
    {
        _context = context.ApplicationContext!;
        _store = new AndroidTelemetryStore(_context);
        _config = _store.LoadConfig();
        _latest = new Ac70pTelemetry
        {
            Connected = false,
            MacAddress = _config.MacAddress,
            DeviceName = _config.DeviceName,
            CapacityWh = DeviceCatalog.ResolveCapacityWh(null, _config.DeviceName),
            StatusNote = string.IsNullOrEmpty(_config.MacAddress)
                ? "در انتظار انتخاب دستگاه"
                : "در حال اتصال بلوتوث..."
        };
        _ble = new AndroidBleClient(_context, msg => _store.AddEvent("ble", msg));
    }

    public AppConfig CurrentConfig { get { lock (_stateLock) return _config; } }
    public Ac70pTelemetry LatestTelemetry { get { lock (_stateLock) return _latest; } }
    public bool IsScanning { get { lock (_stateLock) return _isScanning; } }
    public int ConsecutiveFailures { get { lock (_stateLock) return _consecutiveFailures; } }

    public void StartIfNeeded()
    {
        lock (_stateLock)
        {
            if (_started) return;
            _started = true;
        }
        _ = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public void NotifyPermissionsGranted()
    {
        StartIfNeeded();
        if (string.IsNullOrEmpty(CurrentConfig.MacAddress))
        {
            _ = Task.Run(async () =>
            {
                try { await AutoDetectAndConnectAsync(_cts.Token); }
                catch { /* logged in events */ }
            });
        }
        else
        {
            TriggerImmediatePoll();
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(CurrentConfig.MacAddress) && AndroidBleClient.HasBlePermissions(_context))
        {
            try
            {
                _store.AddEvent("boot", "در حال جستجوی خودکار اولیه برای یافتن BLUETTI AC70P...");
                var (ok, _, dev, _) = await AutoDetectAndConnectAsync(ct);
                if (ok && dev is not null)
                    _store.AddEvent("boot", $"دستگاه {dev.Name} ({dev.Address}) به‌صورت خودکار پیدا و متصل شد.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _store.AddEvent("boot", $"جستجوی اولیه ناموفق بود: {ex.Message}");
            }
        }

        while (!ct.IsCancellationRequested)
        {
            if (!string.IsNullOrEmpty(CurrentConfig.MacAddress) && AndroidBleClient.HasBlePermissions(_context))
                await PollOnceAsync(ct);

            int fails = ConsecutiveFailures;
            var delay = fails is > 0 and < 4
                ? TimeSpan.FromSeconds(3)
                : TimeSpan.FromSeconds(fails >= 4 ? Math.Max(6, CurrentConfig.PollIntervalSeconds) : CurrentConfig.PollIntervalSeconds);

            try { await _wakeSignal.WaitAsync(delay, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    public async Task<(int StatusCode, string Json)> HandleApiAsync(string method, string pathAndQuery, string bodyJson)
    {
        try
        {
            string path = pathAndQuery;
            string query = string.Empty;
            int qIdx = pathAndQuery.IndexOf('?');
            if (qIdx >= 0)
            {
                path = pathAndQuery[..qIdx];
                query = pathAndQuery[(qIdx + 1)..];
            }

            if (path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
            {
                return (200, JsonSerializer.Serialize(new { ok = true, platform = "android", hasPermissions = AndroidBleClient.HasBlePermissions(_context) }, JsonOpts));
            }

            if (path.Equals("/api/now", StringComparison.OrdinalIgnoreCase))
            {
                var events = _store.GetRecentEvents(35).Select(e => new { tsMs = e.TsMs, kind = e.Kind, message = e.Message }).ToList();
                var payload = new
                {
                    telemetry = LatestTelemetry,
                    config = CurrentConfig,
                    scanning = IsScanning,
                    consecutiveFailures = ConsecutiveFailures,
                    hasBlePermissions = AndroidBleClient.HasBlePermissions(_context),
                    events
                };
                return (200, JsonSerializer.Serialize(payload, JsonOpts));
            }

            if (path.Equals("/api/history", StringComparison.OrdinalIgnoreCase))
            {
                int hours = 24;
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length == 2 && kv[0] == "hours" && int.TryParse(kv[1], out int h))
                        hours = h;
                }
                return (200, JsonSerializer.Serialize(_store.GetHistoryResponse(hours), JsonOpts));
            }

            if (path.Equals("/api/ble/scan", StringComparison.OrdinalIgnoreCase))
            {
                var scan = await ScanAsync(_cts.Token);
                return (200, JsonSerializer.Serialize(scan, JsonOpts));
            }

            if (path.Equals("/api/ble/auto-connect", StringComparison.OrdinalIgnoreCase))
            {
                var (connected, already, selected, scan) = await AutoDetectAndConnectAsync(_cts.Token);
                return (200, JsonSerializer.Serialize(new
                {
                    ok = true,
                    connected,
                    alreadyConnected = already,
                    selected,
                    scan,
                    telemetry = LatestTelemetry
                }, JsonOpts));
            }

            if (path.Equals("/api/ble/connect", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<ConnectReq>(bodyJson, JsonOpts);
                if (req is null || string.IsNullOrWhiteSpace(req.MacAddress))
                    return (400, JsonSerializer.Serialize(new { ok = false, error = "آدرس MAC الزامی است." }, JsonOpts));

                await ConnectToDeviceAsync(req.MacAddress, req.DeviceName, _cts.Token);
                return (200, JsonSerializer.Serialize(new { ok = true, telemetry = LatestTelemetry }, JsonOpts));
            }

            if (path.Equals("/api/ble/disconnect", StringComparison.OrdinalIgnoreCase))
            {
                await DisconnectAsync();
                return (200, JsonSerializer.Serialize(new { ok = true }, JsonOpts));
            }

            if (path.Equals("/api/control", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<ControlWriteRequest>(bodyJson, JsonOpts)
                    ?? throw new ArgumentException("درخواست نامعتبر است.");
                var updated = await WriteControlAsync(req, _cts.Token);
                return (200, JsonSerializer.Serialize(new { ok = true, telemetry = updated }, JsonOpts));
            }

            if (path.Equals("/api/register", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<RawRegisterWriteRequest>(bodyJson, JsonOpts)
                    ?? throw new ArgumentException("درخواست نامعتبر است.");
                var updated = await WriteRawRegisterAsync(req.Address, req.Value, _cts.Token);
                return (200, JsonSerializer.Serialize(new { ok = true, telemetry = updated }, JsonOpts));
            }

            if (path.Equals("/api/settings", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<SettingsReq>(bodyJson, JsonOpts)
                    ?? throw new ArgumentException("درخواست نامعتبر است.");
                UpdateSettings(req.PollIntervalSeconds, req.AutoHibernateEnabled, req.HibernateAtSoc);
                return (200, JsonSerializer.Serialize(new { ok = true, config = CurrentConfig }, JsonOpts));
            }

            return (404, JsonSerializer.Serialize(new { ok = false, error = $"مسیر ناشناخته: {path}" }, JsonOpts));
        }
        catch (Exception ex)
        {
            return (400, JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts));
        }
    }

    private BleDeviceCandidate? BuildActiveConnectedCandidate()
    {
        if (!_ble.IsConnected || string.IsNullOrEmpty(_ble.ConnectedMac))
            return null;

        var cfg = CurrentConfig;
        var tel = LatestTelemetry;
        var name = !string.IsNullOrWhiteSpace(_ble.ConnectedName)
            ? _ble.ConnectedName
            : (string.IsNullOrWhiteSpace(cfg.DeviceName) ? "AC70P" : cfg.DeviceName);
        var model = AndroidBleClient.DetectModel(name);
        if (string.IsNullOrEmpty(model)) model = tel.DeviceType;

        return new BleDeviceCandidate(
            _ble.ConnectedMac,
            name,
            string.IsNullOrWhiteSpace(model) ? "BLUETTI" : model,
            0,
            IsBluetti: true,
            EncryptedLikely: tel.Encrypted,
            IsConnected: true);
    }

    public async Task<BleScanResult> ScanAsync(CancellationToken ct)
    {
        lock (_stateLock) _isScanning = true;
        try
        {
            var result = await AndroidBleClient.ScanAsync(_context, TimeSpan.FromSeconds(5), ct, BuildActiveConnectedCandidate());
            var bluettiCount = result.Devices.Count(d => d.IsBluetti);
            _store.AddEvent("scan", $"اسکن بلوتوث ({result.RadioState}): {result.Devices.Count} دستگاه یافت شد ({bluettiCount} بلوتی).");
            return result;
        }
        finally
        {
            lock (_stateLock) _isScanning = false;
        }
    }

    public async Task<(bool Connected, bool AlreadyConnected, BleDeviceCandidate? Selected, BleScanResult Scan)> AutoDetectAndConnectAsync(CancellationToken ct)
    {
        if (BuildActiveConnectedCandidate() is { } active && LatestTelemetry.Connected && LatestTelemetry.Soc.HasValue)
        {
            await PollOnceAsync(ct);
            if (LatestTelemetry.Connected && LatestTelemetry.Soc.HasValue)
                return (true, true, active, new BleScanResult("on", [active]));
        }

        var scan = await ScanAsync(ct);
        var best = scan.Devices
            .Where(d => d.IsBluetti)
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.Model.Contains("AC70P", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(d => d.Rssi == 0 ? (short)-40 : d.Rssi)
            .FirstOrDefault();

        if (best is null)
            return (false, false, null, scan);

        await ConnectToDeviceAsync(best.Address, best.Name, ct);
        bool connectedNow = LatestTelemetry.Connected;
        return (connectedNow, false, best with { IsConnected = connectedNow }, scan);
    }

    public async Task ConnectToDeviceAsync(string macAddress, string? deviceName, CancellationToken ct)
    {
        string normalizedMac = macAddress.Trim().ToUpperInvariant();
        string normalizedName = string.IsNullOrWhiteSpace(deviceName) ? "AC70P" : deviceName.Trim();
        bool alreadyTarget = _ble.IsConnected && string.Equals(_ble.ConnectedMac, normalizedMac, StringComparison.OrdinalIgnoreCase);

        AppConfig updated;
        lock (_stateLock)
        {
            _consecutiveFailures = 0;
            if (!alreadyTarget)
                _connectionEpoch++;
            _config = _config with { MacAddress = normalizedMac, DeviceName = normalizedName };
            updated = _config;
            if (!alreadyTarget)
            {
                _latest = _latest with
                {
                    Connected = false,
                    MacAddress = updated.MacAddress,
                    DeviceName = updated.DeviceName,
                    StatusNote = "در حال اتصال بلوتوث...",
                    LastError = null
                };
            }
        }
        _store.SaveConfig(updated);

        if (!alreadyTarget)
        {
            _store.AddEvent("connect", $"تنظیم دستگاه روی {updated.DeviceName} ({updated.MacAddress})");
            await _ble.DisconnectAsync();
        }

        await PollOnceAsync(ct);
        if (!LatestTelemetry.Connected)
            throw new IOException(LatestTelemetry.LastError ?? "اتصال به دستگاه بلوتوث برقرار نشد.");
    }

    public async Task DisconnectAsync()
    {
        lock (_stateLock)
        {
            _connectionEpoch++;
            _consecutiveFailures = 0;
            _config = _config with { MacAddress = string.Empty, DeviceName = string.Empty };
            _latest = _latest with
            {
                Connected = false,
                MacAddress = string.Empty,
                DeviceName = string.Empty,
                StatusNote = "اتصال قطع شد",
                LastError = null
            };
        }
        _store.SaveConfig(_config);
        await _ble.DisconnectAsync();
        lock (_stateLock)
        {
            _latest = _latest with
            {
                Connected = false,
                MacAddress = string.Empty,
                DeviceName = string.Empty,
                StatusNote = "اتصال قطع شد",
                LastError = null
            };
        }
        _store.AddEvent("disconnect", "اتصال توسط کاربر قطع شد.");
    }

    public void UpdateSettings(int pollIntervalSeconds, bool autoHibernateEnabled, int hibernateAtSoc)
    {
        lock (_stateLock)
        {
            _config = _config with
            {
                PollIntervalSeconds = Math.Clamp(pollIntervalSeconds, 2, 120),
                AutoHibernateEnabled = autoHibernateEnabled,
                HibernateAtSoc = Math.Clamp(hibernateAtSoc, 2, 50)
            };
        }
        _store.SaveConfig(_config);
        _store.AddEvent("settings", $"تنظیمات ذخیره شد (بازه خوانش: {_config.PollIntervalSeconds} ثانیه).");
        TriggerImmediatePoll();
    }

    public async Task<Ac70pTelemetry> WriteControlAsync(ControlWriteRequest req, CancellationToken ct)
    {
        if (!ControlRegisters.TryGetValue(req.Control, out ushort reg))
            throw new ArgumentException($"کنترل نامعتبر: {req.Control}");

        ushort val = (ushort)Math.Clamp(req.Value, 0, ushort.MaxValue);
        if (!_ble.IsConnected)
        {
            var mac = CurrentConfig.MacAddress;
            if (string.IsNullOrEmpty(mac))
                throw new InvalidOperationException("ابتدا به دستگاه AC70P متصل شوید.");
            await _ble.ConnectAsync(mac, ct);
        }

        await _ble.WriteRegisterAsync(reg, val, ct);
        _store.AddEvent("control", $"فرمان {req.Control} = {val} به رجیستر {reg} ارسال شد.");
        await Task.Delay(350, ct);
        await PollOnceAsync(ct);
        return LatestTelemetry;
    }

    public async Task<Ac70pTelemetry> WriteRawRegisterAsync(ushort address, ushort value, CancellationToken ct)
    {
        if (address < 2000)
            throw new ArgumentException("نوشتن فقط روی رجیسترهای کنترلی (>= 2000) مجاز است.");
        if (!_ble.IsConnected)
        {
            var mac = CurrentConfig.MacAddress;
            if (string.IsNullOrEmpty(mac))
                throw new InvalidOperationException("ابتدا به دستگاه AC70P متصل شوید.");
            await _ble.ConnectAsync(mac, ct);
        }

        await _ble.WriteRegisterAsync(address, value, ct);
        _store.AddEvent("control", $"نوشتن مستقیم رجیستر مخفی #{address} = {value} (0x{value:X4}) انجام شد.");
        await Task.Delay(350, ct);
        await PollOnceAsync(ct);
        return LatestTelemetry;
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        await _pollLock.WaitAsync(ct);
        try
        {
            AppConfig cfg;
            long epoch;
            lock (_stateLock)
            {
                cfg = _config;
                epoch = _connectionEpoch;
            }
            if (string.IsNullOrEmpty(cfg.MacAddress))
                return;

            try
            {
                if (!_ble.IsConnected)
                    await _ble.ConnectAsync(cfg.MacAddress, ct);

                var reading = await _ble.PollAc70pAsync(ct);
                lock (_stateLock)
                {
                    if (epoch != _connectionEpoch || string.IsNullOrEmpty(_config.MacAddress))
                        return;
                    _consecutiveFailures = 0;
                    _latest = reading;
                }

                if ((DateTimeOffset.UtcNow - _lastSavedHistoryAt).TotalSeconds >= 10)
                {
                    _store.AddTelemetry(reading);
                    _lastSavedHistoryAt = DateTimeOffset.UtcNow;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                int failCount = 0;
                bool stale;
                lock (_stateLock)
                {
                    stale = epoch != _connectionEpoch || string.IsNullOrEmpty(_config.MacAddress);
                    if (!stale)
                    {
                        _consecutiveFailures++;
                        failCount = _consecutiveFailures;
                    }
                }
                if (stale)
                {
                    await _ble.DisconnectAsync();
                    return;
                }
                lock (_stateLock)
                {
                    _latest = _latest with
                    {
                        Connected = false,
                        Timestamp = DateTimeOffset.UtcNow,
                        StatusNote = failCount < 4
                            ? $"تلاش مجدد اتصال بلوتوث ({failCount} از ۴)..."
                            : "اتصال بلوتوث پس از ۴ تلاش برقرار نشد",
                        LastError = ex.Message
                    };
                }
                _store.AddEvent("error", $"تلاش ناموفق بلوتوث ({failCount}/4): {ex.Message}");
                if (failCount == 4)
                    _store.AddEvent("disconnect", "هشدار: پس از ۴ تلاش متوالی ارتباط با AC70P برقرار نشد (پایش خودکار ادامه دارد).");
                await _ble.DisconnectAsync();
            }
        }
        finally
        {
            _pollLock.Release();
        }
    }

    private void TriggerImmediatePoll()
    {
        try { _wakeSignal.Release(); } catch (SemaphoreFullException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _ble.DisposeAsync();
        _store.Dispose();
        _cts.Dispose();
    }

    private sealed record ConnectReq(string MacAddress, string? DeviceName);
    private sealed record SettingsReq(int PollIntervalSeconds, bool AutoHibernateEnabled, int HibernateAtSoc);
}
