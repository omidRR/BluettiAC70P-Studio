using System.Text;
using Android;
using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Android.Content.PM;
using BluettiAC70P.Bluetooth;
using BluettiAC70P.Models;
using Java.Util;

namespace BluettiAC70P.Android.Bluetooth;

internal sealed class AndroidBleClient : IAsyncDisposable
{
    private static readonly UUID NotifyUuid = UUID.FromString("0000ff01-0000-1000-8000-00805f9b34fb")!;
    private static readonly UUID WriteUuid = UUID.FromString("0000ff02-0000-1000-8000-00805f9b34fb")!;
    private static readonly UUID CccdUuid = UUID.FromString("00002902-0000-1000-8000-00805f9b34fb")!;

    private static readonly string[] BluettiPrefixes =
        ["AC70P", "AC70", "AC180", "AC200", "AC60", "AC50", "AC2A", "AC2P", "EB3A", "EB70", "EP", "EL", "AP", "PR", "BLUETTI", "HANDSFREE"];

    private static readonly Dictionary<int, (string Label, string Category)> KnownRegisterCatalog = new()
    {
        [100] = ("ولتاژ کل پک باتری (×0.01 V)", "باتری"),
        [101] = ("جریان پک باتری (×0.1 A)", "باتری"),
        [102] = ("درصد شارژ باتری (SoC %)", "باتری"),
        [104] = ("زمان باقی‌مانده تخمینی (×0.1 ساعت)", "باتری"),
        [122] = ("نوع جدول اینورتر / وضعیت پایه", "تشخیصی"),
        [140] = ("توان خروجی DC (W)", "خروجی"),
        [142] = ("توان خروجی AC (W)", "خروجی"),
        [144] = ("توان ورودی DC / خورشیدی (W)", "ورودی"),
        [146] = ("توان ورودی AC / برق شهر (W)", "ورودی"),
        [154] = ("مجموع انرژی تولیدی/مصرفی (×0.1 kWh)", "انرژی"),
        [1213] = ("ولتاژ ورودی DC (×0.1 V)", "ورودی"),
        [1214] = ("جریان ورودی DC (×0.1 A)", "ورودی"),
        [1300] = ("فرکانس ورودی AC (×0.1 Hz)", "ورودی"),
        [1314] = ("ولتاژ ورودی AC (×0.1 V)", "ورودی"),
        [1315] = ("جریان ورودی AC (×0.1 A)", "ورودی"),
        [1500] = ("فرکانس خروجی AC (×0.1 Hz)", "خروجی"),
        [1511] = ("ولتاژ خروجی AC (×0.1 V)", "خروجی"),
        [2011] = ("سوییچ خروجی AC", "کنترل"),
        [2012] = ("سوییچ خروجی DC / USB", "کنترل"),
        [2014] = ("حالت DC ECO", "کنترل مخفی"),
        [2015] = ("تایمر DC ECO (ساعت)", "کنترل مخفی"),
        [2016] = ("حداقل وات آستانه DC ECO", "کنترل مخفی"),
        [2017] = ("حالت AC ECO", "کنترل مخفی"),
        [2018] = ("تایمر AC ECO (ساعت)", "کنترل مخفی"),
        [2019] = ("حداقل وات آستانه AC ECO", "کنترل مخفی"),
        [2020] = ("حالت سرعت شارژ (0=استاندارد,1=بی‌صدا,2=توربو)", "کنترل"),
        [2021] = ("حالت Power Lifting (2000W)", "کنترل"),
        [2022] = ("حد پایین شارژ باتری (SoC Min %)", "کنترل مخفی"),
        [2023] = ("حد بالای شارژ باتری (SoC Max %)", "کنترل مخفی"),
        [2067] = ("تایمر خاموشی صفحه نمایش (2=30s..5=همیشه)", "کنترل مخفی"),
        [2225] = ("تقویت پایداری شبکه (Grid Enhancement)", "کنترل مخفی"),
        [2246] = ("حالت ژنراتور / شبکه ضعیف (Generator Mode)", "کنترل مخفی"),
        [6003] = ("ولتاژ پک BMS (×0.01 V)", "BMS باتری"),
        [6004] = ("جریان پک BMS (×0.1 A)", "BMS باتری"),
        [6005] = ("درصد شارژ BMS (%)", "BMS باتری"),
        [6006] = ("سلامت باتری SoH (%)", "BMS باتری"),
        [6007] = ("تعداد سایکل کامل BMS", "BMS باتری"),
        [6175] = ("نسخه فریم‌ور BMS / BCU", "فریم‌ور"),
        [6178] = ("نسخه فریم‌ور BMU", "فریم‌ور"),
        [6181] = ("نسخه ماژول ایمنی (Safety)", "فریم‌ور"),
        [6184] = ("نسخه ماژول ولتاژ بالا (HV)", "فریم‌ور"),
        [6204] = ("تعداد سلول‌های سری باتری", "BMS باتری"),
        [6205] = ("تعداد سنسور دمای NTC", "BMS باتری"),
        [6216] = ("دمای سنسور NTC 1 باتری (°C + 40)", "دما"),
        [6217] = ("دمای سنسور NTC 2 باتری (°C + 40)", "دما")
    };

    private static readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Context _context;
    private readonly Action<string> _log;

    private BluetoothGatt? _gatt;
    private GattCallback? _callback;
    private BluetoothGattCharacteristic? _notifyChar;
    private BluetoothGattCharacteristic? _writeChar;
    private volatile bool _gattConnected;
    private int _maxWriteBytes = 20;

    private BluettiCrypto? _crypto;
    private bool _isEncrypted;
    private TaskCompletionSource<bool>? _connectTcs;
    private TaskCompletionSource<bool>? _servicesTcs;
    private TaskCompletionSource<int>? _mtuTcs;
    private TaskCompletionSource<bool>? _descWriteTcs;
    private TaskCompletionSource<bool>? _charWriteTcs;
    private TaskCompletionSource<bool>? _kexReadyTcs;

    private readonly List<byte> _plainRxBuffer = [];
    private TaskCompletionSource<byte[]>? _pendingFrameTcs;
    private byte _expectedFunction;
    private string _connectedMac = string.Empty;
    private string _deviceName = string.Empty;

    public string ConnectedMac => _connectedMac;
    public string ConnectedName => _deviceName;

    public bool IsConnected =>
        _gattConnected &&
        _gatt is not null &&
        _notifyChar is not null &&
        _writeChar is not null &&
        (!_isEncrypted || (_crypto?.IsReadyForCommands ?? false));

    public AndroidBleClient(Context context, Action<string> log)
    {
        _context = context.ApplicationContext!;
        _log = log;
    }

    public static bool HasBlePermissions(Context ctx)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            return ctx.CheckSelfPermission(Manifest.Permission.BluetoothScan) == Permission.Granted
                && ctx.CheckSelfPermission(Manifest.Permission.BluetoothConnect) == Permission.Granted;
        }
        return ctx.CheckSelfPermission(Manifest.Permission.AccessFineLocation) == Permission.Granted
            || ctx.CheckSelfPermission(Manifest.Permission.AccessCoarseLocation) == Permission.Granted;
    }

    public static async Task<BleScanResult> ScanAsync(
        Context ctx,
        TimeSpan duration,
        CancellationToken ct,
        BleDeviceCandidate? activeConnected = null)
    {
        var bm = ctx.GetSystemService(Context.BluetoothService) as BluetoothManager;
        var adapter = bm?.Adapter;
        if (adapter is null)
            return new BleScanResult("none", []);

        if (!adapter.IsEnabled)
            return new BleScanResult("off", []);

        if (!HasBlePermissions(ctx))
            return new BleScanResult("permission", []);

        await _scanLock.WaitAsync(ct);
        try
        {
            var found = new Dictionary<string, BleDeviceCandidate>(StringComparer.OrdinalIgnoreCase);
            var sync = new object();

            if (activeConnected is not null && !string.IsNullOrWhiteSpace(activeConnected.Address))
                found[activeConnected.Address] = activeConnected;

            // Include currently connected GATT devices and bonded devices
            try
            {
                var connectedDevs = bm?.GetConnectedDevices(ProfileType.Gatt);
                if (connectedDevs is not null)
                {
                    foreach (var dev in connectedDevs)
                    {
                        var addr = dev.Address?.ToUpperInvariant() ?? string.Empty;
                        if (string.IsNullOrEmpty(addr)) continue;
                        string name = SafeDeviceName(dev);
                        string model = DetectModel(name);
                        bool isBluetti = !string.IsNullOrEmpty(model);
                        if (!isBluetti && string.IsNullOrEmpty(name)) continue;

                        lock (sync)
                        {
                            if (!found.ContainsKey(addr))
                            {
                                found[addr] = new BleDeviceCandidate(
                                    addr,
                                    string.IsNullOrEmpty(name) ? addr : name,
                                    model,
                                    0,
                                    isBluetti,
                                    EncryptedLikely: isBluetti,
                                    IsConnected: true);
                            }
                        }
                    }
                }

                var bonded = adapter.BondedDevices;
                if (bonded is not null)
                {
                    foreach (var dev in bonded)
                    {
                        var addr = dev.Address?.ToUpperInvariant() ?? string.Empty;
                        if (string.IsNullOrEmpty(addr)) continue;
                        string name = SafeDeviceName(dev);
                        string model = DetectModel(name);
                        if (string.IsNullOrEmpty(model)) continue;

                        lock (sync)
                        {
                            if (!found.ContainsKey(addr))
                            {
                                found[addr] = new BleDeviceCandidate(
                                    addr,
                                    name,
                                    model,
                                    0,
                                    IsBluetti: true,
                                    EncryptedLikely: true,
                                    IsConnected: false);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore enumeration error on restricted ROMs; active scan will still run
            }

            var scanner = adapter.BluetoothLeScanner;
            if (scanner is not null)
            {
                var scanCb = new BleScanCallback((addr, localName, rssi, mfgBluetti, encHint) =>
                {
                    var model = DetectModel(localName);
                    bool isBluetti = mfgBluetti || !string.IsNullOrEmpty(model);
                    lock (sync)
                    {
                        if (found.TryGetValue(addr, out var prev))
                        {
                            found[addr] = prev with
                            {
                                Name = string.IsNullOrEmpty(localName) ? prev.Name : localName,
                                Model = string.IsNullOrEmpty(model) ? prev.Model : model,
                                Rssi = prev.Rssi < 0 ? (short)Math.Max(prev.Rssi, rssi) : rssi,
                                IsBluetti = prev.IsBluetti || isBluetti,
                                EncryptedLikely = prev.EncryptedLikely || encHint
                            };
                        }
                        else
                        {
                            found[addr] = new BleDeviceCandidate(
                                addr,
                                string.IsNullOrEmpty(localName) ? "Unknown BLE Device" : localName,
                                model,
                                rssi,
                                isBluetti,
                                encHint,
                                IsConnected: false);
                        }
                    }
                });

                var settings = new ScanSettings.Builder()!
                    .SetScanMode(global::Android.Bluetooth.LE.ScanMode.LowLatency)!
                    .Build()!;

                scanner.StartScan(null, settings, scanCb);
                try
                {
                    await Task.Delay(duration, ct);
                }
                finally
                {
                    try { scanner.StopScan(scanCb); } catch { /* ignore */ }
                    scanCb.Dispose();
                }
            }

            List<BleDeviceCandidate> ordered;
            lock (sync)
            {
                ordered = found.Values
                    .Where(d => d.IsConnected || d.IsBluetti || d.Name != "Unknown BLE Device")
                    .OrderByDescending(d => d.IsBluetti && d.IsConnected)
                    .ThenByDescending(d => d.IsBluetti)
                    .ThenByDescending(d => d.IsConnected)
                    .ThenByDescending(d => d.Model.Contains("AC70P", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(d => d.Rssi == 0 ? (short)-40 : d.Rssi)
                    .ToList();
            }

            return new BleScanResult("on", ordered);
        }
        finally
        {
            _scanLock.Release();
        }
    }

    public async Task ConnectAsync(string macAddress, CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            if (IsConnected && string.Equals(_connectedMac, macAddress, StringComparison.OrdinalIgnoreCase))
                return;

            DisconnectInternal();

            if (!HasBlePermissions(_context))
                throw new InvalidOperationException("دسترسی بلوتوث اندروید صادر نشده است.");

            var bm = _context.GetSystemService(Context.BluetoothService) as BluetoothManager;
            var adapter = bm?.Adapter;
            if (adapter is null || !adapter.IsEnabled)
                throw new IOException("بلوتوث گوشی خاموش است.");

            var normalizedMac = macAddress.Trim().ToUpperInvariant();
            var device = adapter.GetRemoteDevice(normalizedMac)
                ?? throw new IOException($"دستگاه بلوتوث {normalizedMac} پیدا نشد.");

            _deviceName = SafeDeviceName(device);
            if (string.IsNullOrEmpty(_deviceName)) _deviceName = normalizedMac;
            _connectedMac = normalizedMac;
            _maxWriteBytes = 20;

            using var connTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connTimeout.CancelAfter(TimeSpan.FromSeconds(14));

            for (int attempt = 0; attempt < 2; attempt++)
            {
                _crypto ??= new BluettiCrypto();
                _isEncrypted = false;
                _plainRxBuffer.Clear();
                _connectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _servicesTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _mtuTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _kexReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                _log(attempt == 0
                    ? $"در حال اتصال بلوتوث گوشی به {normalizedMac}..."
                    : $"تلاش مجدد سریع بلوتوث به {normalizedMac}...");
                _callback = new GattCallback(this);
                _gatt = device.ConnectGatt(_context, false, _callback, BluetoothTransports.Le)
                    ?? throw new IOException("ایجاد نشست GATT در اندروید ناموفق بود.");

                try
                {
                    await _connectTcs.Task.WaitAsync(connTimeout.Token);
                    break;
                }
                catch (IOException ex) when (attempt == 0 && ex.Message.Contains("133", StringComparison.Ordinal))
                {
                    // Android Bluetooth stack frequently yields transient status=133 on first cold ConnectGatt; close and retry once.
                    DisconnectInternal();
                    await Task.Delay(350, ct);
                }
            }

            // Attempt larger MTU cleanly with brief fallback
            try
            {
                if (_gatt.RequestMtu(256))
                {
                    var mtuDone = await Task.WhenAny(_mtuTcs.Task, Task.Delay(1200, connTimeout.Token));
                    if (mtuDone == _mtuTcs.Task)
                    {
                        int mtu = await _mtuTcs.Task;
                        if (mtu > 23) _maxWriteBytes = Math.Max(20, mtu - 3);
                    }
                }
            }
            catch { /* keep 20 byte fallback */ }

            if (!_gatt.DiscoverServices())
                throw new IOException("شروع کشف سرویس‌های GATT ناموفق بود.");

            await _servicesTcs.Task.WaitAsync(connTimeout.Token);

            var service = _gatt.Services?.FirstOrDefault(s =>
                s.GetCharacteristic(NotifyUuid) is not null &&
                s.GetCharacteristic(WriteUuid) is not null);

            BluetoothGattCharacteristic? notify = service?.GetCharacteristic(NotifyUuid);
            BluetoothGattCharacteristic? write = service?.GetCharacteristic(WriteUuid);

            if ((notify is null || write is null) && _gatt.Services is not null)
            {
                foreach (var s in _gatt.Services!)
                {
                    notify ??= s.GetCharacteristic(NotifyUuid);
                    write ??= s.GetCharacteristic(WriteUuid);
                }
            }

            if (notify is null || write is null)
            {
                await Task.Delay(450, ct);
                _servicesTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_gatt.DiscoverServices())
                {
                    await _servicesTcs.Task.WaitAsync(connTimeout.Token);
                    var retrySvc = _gatt.Services?.FirstOrDefault(s =>
                        s.GetCharacteristic(NotifyUuid) is not null &&
                        s.GetCharacteristic(WriteUuid) is not null);
                    notify ??= retrySvc?.GetCharacteristic(NotifyUuid);
                    write ??= retrySvc?.GetCharacteristic(WriteUuid);
                    if ((notify is null || write is null) && _gatt.Services is not null)
                    {
                        foreach (var s in _gatt.Services!)
                        {
                            notify ??= s.GetCharacteristic(NotifyUuid);
                            write ??= s.GetCharacteristic(WriteUuid);
                        }
                    }
                }
            }

            if (notify is null || write is null)
                throw new IOException("سرویس GATT بلوتی (FF01/FF02) روی دستگاه یافت نشد (ممکن است دستگاه به سیستم یا برنامه دیگری متصل باشد).");

            _notifyChar = notify;
            _writeChar = write;

            await EnableNotificationsAsync(_gatt, notify, connTimeout.Token);

            using var kexWaitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            kexWaitCts.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var firstWait = Task.Delay(3500, ct);
                var completed = await Task.WhenAny(_kexReadyTcs.Task, firstWait);
                if (completed == _kexReadyTcs.Task)
                {
                    await _kexReadyTcs.Task;
                    _log($"دستگاه {_deviceName}: دست‌دهی رمزنگاری بلوتی (ECDH/AES) با موفقیت تکمیل شد.");
                }
                else if (_isEncrypted || _crypto.HasStartedHandshake)
                {
                    await _kexReadyTcs.Task.WaitAsync(kexWaitCts.Token);
                    _log($"دستگاه {_deviceName}: دست‌دهی رمزنگاری بلوتی تکمیل شد.");
                }
                else
                {
                    // Probe once to trigger delayed KEX or verify plain Modbus
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probeCts.CancelAfter(TimeSpan.FromMilliseconds(2500));
                    byte[]? probeResp = null;
                    try
                    {
                        probeResp = await SendModbusCommandAsync(ModbusCodec.BuildReadRequest(102, 1), ModbusCodec.FunctionRead, probeCts.Token);
                    }
                    catch { /* handled below */ }

                    if (_isEncrypted || _crypto.HasStartedHandshake)
                    {
                        await _kexReadyTcs.Task.WaitAsync(kexWaitCts.Token);
                        _log($"دستگاه {_deviceName}: دست‌دهی رمزنگاری بلوتی تکمیل شد.");
                    }
                    else if (probeResp is { Length: >= 2 })
                    {
                        _log($"دستگاه {_deviceName}: اتصال باز آماده شد.");
                    }
                    else
                    {
                        throw new IOException("دستگاه AC70P به دست‌دهی بلوتوث پاسخ نداد (ممکن است هنوز به دستگاه دیگری متصل باشد).");
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("اتصال برقرار شد ولی زمان دست‌دهی رمزنگاری بلوتوث تمام شد.");
            }
        }
        catch
        {
            DisconnectInternal();
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task EnableNotificationsAsync(BluetoothGatt gatt, BluetoothGattCharacteristic notify, CancellationToken ct)
    {
        if (!gatt.SetCharacteristicNotification(notify, true))
            throw new IOException("فعال‌سازی دریافت نوتیفیکیشن FF01 ناموفق بود.");

        var cccd = notify.GetDescriptor(CccdUuid);
        if (cccd is null)
            return;

        _descWriteTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enableBytes = BluetoothGattDescriptor.EnableNotificationValue!.ToArray();

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            int status = gatt.WriteDescriptor(cccd, enableBytes);
            if (status != (int)CurrentBluetoothStatusCodes.Success)
                throw new IOException($"خطا در ثبت CCCD FF01 (کد {status})");
        }
        else
        {
#pragma warning disable CA1422
            cccd.SetValue(enableBytes);
            if (!gatt.WriteDescriptor(cccd))
                throw new IOException("خطا در ثبت CCCD FF01.");
#pragma warning restore CA1422
        }

        await _descWriteTcs.Task.WaitAsync(ct);
    }

    public async Task<Ac70pTelemetry> PollAc70pAsync(CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            if (!IsConnected)
                throw new IOException("اتصال بلوتوث برقرار نیست.");

            var hidden = new List<Ac70pRegisterEntry>();
            var warnings = new List<string>();
            var faults = new List<string>();
            string deviceType = "AC70P";
            string serial = string.Empty;
            string bmsVer = string.Empty, bmuVer = string.Empty, safetyVer = string.Empty, hvVer = string.Empty;
            string packType = string.Empty, packSn = string.Empty;

            int? soc = null, minFull = null, minEmpty = null;
            int? sohPercent = null, cycleCount = null;
            double? packVolt = null, packAmp = null, totalEnergyKwh = null;
            int? dcOutW = null, acOutW = null, dcInW = null, acInW = null;
            double? dcInV = null, dcInA = null, acInHz = null, acInV = null, acInA = null, acOutHz = null, acOutV = null;
            double? tAmb = null, tInv = null, tPv = null;
            var cellVoltages = new List<double>();

            int? remainingTenthsHr = null;
            var b100 = await TryReadBlockAsync(100, 20, ct);
            if (b100 is { Length: >= 40 })
            {
                ushort rawVolt = ModbusCodec.ReadUInt16(b100, 100, 100);
                packVolt = rawVolt > 1000 ? rawVolt / 100.0 : rawVolt / 10.0;
                packAmp = ModbusCodec.ReadInt16(b100, 100, 101) / 10.0;
                ushort rawSoc = ModbusCodec.ReadUInt16(b100, 100, 102);
                if (rawSoc <= 100) soc = rawSoc;
                remainingTenthsHr = ModbusCodec.ReadUInt16(b100, 100, 104);
                var parsedType = ModbusCodec.ReadSwappedAscii(b100, 100, 110, 6);
                if (!string.IsNullOrWhiteSpace(parsedType)) deviceType = parsedType;
                serial = ModbusCodec.ReadSerialNumber(b100, 100, 116);
                CollectBlockRegisters(hidden, 100, b100, skipStart: 110, skipEnd: 119);
            }

            var b122 = await TryReadBlockAsync(122, 26, ct);
            if (b122 is { Length: >= 52 })
            {
                (warnings, faults) = ModbusCodec.DecodeAlarms(b122.AsSpan(0, 34));
                dcOutW = ModbusCodec.ReadUInt16(b122, 122, 140);
                acOutW = ModbusCodec.ReadUInt16(b122, 122, 142);
                dcInW = ModbusCodec.ReadUInt16(b122, 122, 144);
                acInW = ModbusCodec.ReadUInt16(b122, 122, 146);
                CollectBlockRegisters(hidden, 122, b122);
            }
            else
            {
                var b140 = await TryReadBlockAsync(140, 7, ct);
                if (b140 is { Length: >= 14 })
                {
                    dcOutW = ModbusCodec.ReadUInt16(b140, 140, 140);
                    acOutW = ModbusCodec.ReadUInt16(b140, 140, 142);
                    dcInW = ModbusCodec.ReadUInt16(b140, 140, 144);
                    acInW = ModbusCodec.ReadUInt16(b140, 140, 146);
                }
            }

            if (b100 is null && b122 is null && dcOutW is null)
                throw new IOException("ارتباط با رجیسترهای اصلی AC70P برقرار نشد؛ اتصال مجدد انجام می‌شود.");

            var b154 = await TryReadBlockAsync(154, 1, ct);
            if (b154 is { Length: >= 2 })
            {
                totalEnergyKwh = ModbusCodec.ReadUInt16(b154, 154, 154) / 10.0;
                CollectBlockRegisters(hidden, 154, b154);
            }

            var b1100 = await TryReadBlockAsync(1100, 56, ct);
            if (b1100 is { Length: >= 106 })
                CollectBlockRegisters(hidden, 1100, b1100);

            var b1213 = await TryReadBlockAsync(1213, 2, ct);
            if (b1213 is { Length: >= 4 })
            {
                dcInV = ModbusCodec.ReadUInt16(b1213, 1213, 1213) / 10.0;
                dcInA = ModbusCodec.ReadUInt16(b1213, 1213, 1214) / 10.0;
            }

            var b1300 = await TryReadBlockAsync(1300, 16, ct);
            if (b1300 is { Length: >= 32 })
            {
                acInHz = ModbusCodec.ReadUInt16(b1300, 1300, 1300) / 10.0;
                acInV = ModbusCodec.ReadUInt16(b1300, 1300, 1314) / 10.0;
                acInA = ModbusCodec.ReadUInt16(b1300, 1300, 1315) / 10.0;
            }

            var b1500 = await TryReadBlockAsync(1500, 12, ct);
            if (b1500 is { Length: >= 24 })
            {
                acOutHz = ModbusCodec.ReadUInt16(b1500, 1500, 1500) / 10.0;
                acOutV = ModbusCodec.ReadUInt16(b1500, 1500, 1511) / 10.0;
            }

            bool? acOn = null, dcOn = null, ecoDcOn = null, ecoAcOn = null, liftOn = null;
            int? ecoDcHrs = null, ecoDcMinW = null, ecoAcHrs = null, ecoAcMinW = null, chgMode = null, socMin = null, socMax = null;
            int? dispTimeout = null;
            bool? gridEnhOn = null, genModeOn = null;

            var b2000 = await TryReadBlockAsync(2000, 31, ct);
            if (b2000 is { Length: >= 62 })
            {
                acOn = ModbusCodec.ReadUInt16(b2000, 2000, 2011) != 0;
                dcOn = ModbusCodec.ReadUInt16(b2000, 2000, 2012) != 0;
                ecoDcOn = ModbusCodec.ReadUInt16(b2000, 2000, 2014) != 0;
                ecoDcHrs = ModbusCodec.ReadUInt16(b2000, 2000, 2015);
                ecoDcMinW = ModbusCodec.ReadUInt16(b2000, 2000, 2016);
                ecoAcOn = ModbusCodec.ReadUInt16(b2000, 2000, 2017) != 0;
                ecoAcHrs = ModbusCodec.ReadUInt16(b2000, 2000, 2018);
                ecoAcMinW = ModbusCodec.ReadUInt16(b2000, 2000, 2019);
                chgMode = ModbusCodec.ReadUInt16(b2000, 2000, 2020);
                liftOn = ModbusCodec.ReadUInt16(b2000, 2000, 2021) != 0;
                ushort rawMin = ModbusCodec.ReadUInt16(b2000, 2000, 2022);
                ushort rawMax = ModbusCodec.ReadUInt16(b2000, 2000, 2023);
                if (rawMin <= 100) socMin = rawMin;
                if (rawMax is > 0 and <= 100) socMax = rawMax;
                CollectBlockRegisters(hidden, 2000, b2000);
            }

            var b2060 = await TryReadBlockAsync(2060, 13, ct);
            if (b2060 is { Length: >= 26 })
            {
                dispTimeout = ModbusCodec.ReadUInt16(b2060, 2060, 2067);
                CollectBlockRegisters(hidden, 2060, b2060);
            }

            var b2220 = await TryReadBlockAsync(2220, 30, ct);
            if (b2220 is { Length: >= 60 })
            {
                gridEnhOn = ModbusCodec.ReadUInt16(b2220, 2220, 2225) != 0;
                genModeOn = ModbusCodec.ReadUInt16(b2220, 2220, 2246) != 0;
                CollectBlockRegisters(hidden, 2220, b2220);
            }

            var b6003 = await TryReadBlockAsync(6003, 7, ct);
            if (b6003 is { Length: >= 14 })
            {
                ushort rawSoh = ModbusCodec.ReadUInt16(b6003, 6003, 6006);
                if (rawSoh is > 0 and <= 100) sohPercent = rawSoh;
                cycleCount = ModbusCodec.ReadUInt16(b6003, 6003, 6007);
                CollectBlockRegisters(hidden, 6003, b6003);
            }

            var b6101 = await TryReadBlockAsync(6101, 10, ct);
            if (b6101 is { Length: >= 20 })
            {
                var pt = ModbusCodec.ReadSwappedAscii(b6101, 6101, 6101, 6);
                if (!string.IsNullOrWhiteSpace(pt)) packType = pt;
                var psn = ModbusCodec.ReadSerialNumber(b6101, 6101, 6107);
                if (psn != "0") packSn = psn;
            }

            var b6175 = await TryReadBlockAsync(6175, 11, ct);
            if (b6175 is { Length: >= 22 })
            {
                bmsVer = ModbusCodec.ReadVersion(b6175, 6175, 6175);
                var bmu = ModbusCodec.ReadVersion(b6175, 6175, 6178);
                if (bmu != "0.00") bmuVer = bmu;
                var safe = ModbusCodec.ReadVersion(b6175, 6175, 6181);
                if (safe != "0.00") safetyVer = safe;
                var hv = ModbusCodec.ReadVersion(b6175, 6175, 6184);
                if (hv != "0.00") hvVer = hv;
            }

            var b6204 = await TryReadBlockAsync(6204, 15, ct);
            if (b6204 is { Length: >= 30 })
            {
                int cellCount = Math.Clamp((int)ModbusCodec.ReadUInt16(b6204, 6204, 6204), 0, 10);
                int ntcCount = Math.Clamp((int)ModbusCodec.ReadUInt16(b6204, 6204, 6205), 0, 4);

                for (int i = 0; i < cellCount; i++)
                {
                    ushort mv = ModbusCodec.ReadUInt16(b6204, 6204, 6206 + i);
                    if (mv is >= 2000 and <= 4200)
                        cellVoltages.Add(Math.Round(mv / 1000.0, 3));
                }

                if (ntcCount >= 1)
                {
                    ushort rawT1 = ModbusCodec.ReadUInt16(b6204, 6204, 6216);
                    if (rawT1 is >= 10 and <= 150) tAmb = rawT1 - 40.0;
                }
                if (ntcCount >= 2)
                {
                    ushort rawT2 = ModbusCodec.ReadUInt16(b6204, 6204, 6217);
                    if (rawT2 is >= 10 and <= 150) tInv = rawT2 - 40.0;
                }

                CollectBlockRegisters(hidden, 6204, b6204);
            }

            int totalIn = (acInW ?? 0) + (dcInW ?? 0);
            int totalOut = (acOutW ?? 0) + (dcOutW ?? 0);
            int capWh = DeviceCatalog.ResolveCapacityWh(deviceType, _deviceName) ?? 864;

            if (remainingTenthsHr is > 0 and < 6000)
            {
                int remMins = remainingTenthsHr.Value * 6;
                if (totalIn > totalOut) minFull = remMins;
                else minEmpty = remMins;
            }
            else if (soc.HasValue)
            {
                if (totalIn > totalOut)
                    minFull = (int)Math.Round(((100 - soc.Value) / 100.0 * capWh) / Math.Max(totalIn - totalOut, 1) * 60.0);
                else if (totalOut > totalIn)
                    minEmpty = (int)Math.Round((soc.Value / 100.0 * capWh) / Math.Max(totalOut - totalIn, 1) * 60.0);
            }

            if (!soc.HasValue && !packVolt.HasValue && b100 is null && b122 is null)
                throw new IOException("پاسخی از رجیسترهای AC70P دریافت نشد؛ نشست بلوتوث بازنشانی می‌شود.");

            return new Ac70pTelemetry
            {
                Timestamp = DateTimeOffset.UtcNow,
                Connected = true,
                Encrypted = _isEncrypted,
                MacAddress = _connectedMac,
                DeviceName = _deviceName,
                DeviceType = deviceType,
                SerialNumber = serial,
                BmsVersion = bmsVer,
                BmuVersion = bmuVer,
                SafetyVersion = safetyVer,
                HvVersion = hvVer,
                PackType = packType,
                PackSerial = packSn,
                CapacityWh = capWh,
                Soc = soc,
                PackVoltage = packVolt,
                PackCurrent = packAmp,
                MinutesToFull = minFull,
                MinutesToEmpty = minEmpty,
                TotalEnergyKwh = totalEnergyKwh,
                BatterySohPercent = sohPercent,
                CycleCount = cycleCount,
                CellVoltages = cellVoltages,
                AcInputPower = acInW,
                AcInputVoltage = acInV,
                AcInputCurrent = acInA,
                AcInputFrequency = acInHz,
                DcInputPower = dcInW,
                DcInputVoltage = dcInV,
                DcInputCurrent = dcInA,
                AcOutputPower = acOutW,
                AcOutputVoltage = acOutV,
                AcOutputFrequency = acOutHz,
                DcOutputPower = dcOutW,
                TempAmbient = tAmb,
                TempInverter = tInv,
                TempPvDcDc = tPv,
                Warnings = warnings,
                Faults = faults,
                Controls = new Ac70pControlsState
                {
                    AcOutputOn = acOn,
                    DcOutputOn = dcOn,
                    DcEcoOn = ecoDcOn,
                    DcEcoHours = ecoDcHrs,
                    DcEcoMinPower = ecoDcMinW,
                    AcEcoOn = ecoAcOn,
                    AcEcoHours = ecoAcHrs,
                    AcEcoMinPower = ecoAcMinW,
                    ChargingMode = chgMode,
                    PowerLiftingOn = liftOn,
                    SocMinPercent = socMin,
                    SocMaxPercent = socMax,
                    DisplayTimeoutMode = dispTimeout,
                    GridEnhancementOn = gridEnhOn,
                    GeneratorModeOn = genModeOn
                },
                HiddenRegisters = hidden,
                StatusNote = _isEncrypted ? "متصل · رمزنگاری‌شده" : "متصل · استاندارد"
            };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static void CollectBlockRegisters(
        List<Ac70pRegisterEntry> target,
        int baseAddress,
        byte[] body,
        int skipStart = -1,
        int skipEnd = -1)
    {
        int count = body.Length / 2;
        for (int i = 0; i < count; i++)
        {
            int addr = baseAddress + i;
            if (addr >= skipStart && addr <= skipEnd)
                continue;
            ushort raw = ModbusCodec.ReadUInt16(body, baseAddress, addr);
            if (raw == 0 && !KnownRegisterCatalog.ContainsKey(addr))
                continue;

            var (label, cat) = KnownRegisterCatalog.TryGetValue(addr, out var info)
                ? info
                : ($"رجیستر داخلی #{addr}", addr >= 2000 ? "کنترل مخفی" : "تله‌متری خام");
            target.Add(new Ac70pRegisterEntry(addr, raw, $"0x{raw:X4}", label, cat));
        }
    }

    public async Task<List<Ac70pRegisterEntry>> ProbeReadOnlyRangesAsync(CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            if (!IsConnected)
                throw new IOException("اتصال بلوتوث برقرار نیست.");

            var found = new List<Ac70pRegisterEntry>();
            var ranges = new (ushort Start, ushort Count)[]
            {
                (148, 32), (180, 32),
                (700, 32), (732, 32),
                (1100, 32), (1132, 32),
                (6000, 32), (6032, 32), (6064, 32), (6096, 32), (6128, 32), (6160, 26),
                (6186, 32), (6218, 32), (6250, 32), (6282, 32), (6314, 32)
            };

            foreach (var (start, count) in ranges)
            {
                var body = await TryReadBlockAsync(start, count, ct);
                if (body is null) continue;
                int actual = body.Length / 2;
                for (int i = 0; i < actual; i++)
                {
                    int addr = start + i;
                    ushort raw = ModbusCodec.ReadUInt16(body, start, addr);
                    if (raw == 0) continue;
                    found.Add(new Ac70pRegisterEntry(addr, raw, $"0x{raw:X4}", $"Probe #{addr}", "probe"));
                }
            }
            return found;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task WriteRegisterAsync(ushort address, ushort value, CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            if (!IsConnected)
                throw new IOException("اتصال بلوتوث برقرار نیست.");

            var rawFrame = ModbusCodec.BuildWriteSingleRegister(address, value);
            var response = await SendModbusCommandAsync(rawFrame, ModbusCodec.FunctionWrite, ct);
            if (response is null)
                throw new IOException($"پاسخی برای نوشتن رجیستر {address} دریافت نشد.");
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<byte[]?> TryReadBlockAsync(ushort start, ushort count, CancellationToken ct)
    {
        try
        {
            var frame = ModbusCodec.BuildReadRequest(start, count);
            return await SendModbusCommandAsync(frame, ModbusCodec.FunctionRead, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<byte[]?> SendModbusCommandAsync(byte[] modbusFrame, byte expectedFn, CancellationToken ct)
    {
        if (_writeChar is null)
            throw new InvalidOperationException("Write characteristic not initialized.");

        _plainRxBuffer.Clear();
        _expectedFunction = expectedFn;
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingFrameTcs = tcs;

        var wirePayload = _isEncrypted
            ? _crypto!.EncryptCommand(modbusFrame)
            : modbusFrame;

        await WriteGattAsync(wirePayload, ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            var result = await tcs.Task.WaitAsync(timeoutCts.Token);
            if (result.Length == 0 && _isEncrypted && _kexReadyTcs is not null)
            {
                await _kexReadyTcs.Task.WaitAsync(timeoutCts.Token);
                _plainRxBuffer.Clear();
                tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingFrameTcs = tcs;
                await WriteGattAsync(_crypto!.EncryptCommand(modbusFrame), timeoutCts.Token);
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            return result;
        }
        finally
        {
            if (ReferenceEquals(_pendingFrameTcs, tcs))
                _pendingFrameTcs = null;
        }
    }

    private async Task WriteGattAsync(byte[] bytes, CancellationToken ct)
    {
        if (_gatt is null || _writeChar is null)
            throw new IOException("لینک بلوتوث بسته شده است.");

        var writeType = _writeChar.Properties.HasFlag(GattProperty.WriteNoResponse)
            ? GattWriteType.NoResponse
            : GattWriteType.Default;

        int chunkLimit = Math.Max(20, _maxWriteBytes);
        for (int offset = 0; offset < bytes.Length; offset += chunkLimit)
        {
            int len = Math.Min(chunkLimit, bytes.Length - offset);
            byte[] chunk = bytes.AsSpan(offset, len).ToArray();

            _charWriteTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                int status = _gatt.WriteCharacteristic(_writeChar, chunk, (int)writeType);
                if (status != (int)CurrentBluetoothStatusCodes.Success)
                    throw new IOException($"خطا در ارسال پکت بلوتوث (کد {status})");
            }
            else
            {
#pragma warning disable CA1422
                _writeChar.WriteType = writeType;
                _writeChar.SetValue(chunk);
                if (!_gatt.WriteCharacteristic(_writeChar))
                    throw new IOException("ارسال پکت بلوتوث ناموفق بود.");
#pragma warning restore CA1422
            }

            await _charWriteTcs.Task.WaitAsync(ct);
        }
    }

    private async Task HandleNotifyBytesAsync(byte[] bytes)
    {
        try
        {
            if (bytes.Length == 0 || _crypto is null)
                return;

            if (!_isEncrypted && !_crypto.HasStartedHandshake && BluettiCrypto.IsPreKeyExchange(bytes))
            {
                _isEncrypted = true;
                _pendingFrameTcs?.TrySetResult([]);
            }

            if (_isEncrypted)
            {
                var (kexOutbound, payloads) = _crypto.ProcessNotification(bytes);
                if (kexOutbound is not null)
                    await WriteGattAsync(kexOutbound, CancellationToken.None);

                if (_crypto.IsReadyForCommands)
                    _kexReadyTcs?.TrySetResult(true);

                foreach (var payload in payloads)
                    FeedPlainModbusBytes(payload);
            }
            else
            {
                FeedPlainModbusBytes(bytes);
            }
        }
        catch (Exception ex)
        {
            _log($"خطا در پردازش پکت بلوتوث: {ex.Message}");
            _kexReadyTcs?.TrySetException(ex);
            _pendingFrameTcs?.TrySetException(ex);
        }
    }

    private void FeedPlainModbusBytes(byte[] bytes)
    {
        var tcs = _pendingFrameTcs;
        if (tcs is null)
            return;

        _plainRxBuffer.AddRange(bytes);
        var (complete, isException, exCode, body) = ModbusCodec.TryParseResponse(
            _plainRxBuffer.ToArray(),
            _expectedFunction);

        if (!complete)
            return;

        _plainRxBuffer.Clear();
        if (isException)
            tcs.TrySetException(new IOException($"Modbus exception 0x{exCode:X2}"));
        else if (body is not null)
            tcs.TrySetResult(body);
    }

    public async Task DisconnectAsync()
    {
        await _ioLock.WaitAsync();
        try
        {
            DisconnectInternal();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private void DisconnectInternal()
    {
        _gattConnected = false;
        _notifyChar = null;
        _writeChar = null;
        _crypto?.Dispose();
        _crypto = null;
        _isEncrypted = false;
        _plainRxBuffer.Clear();

        if (_gatt is not null)
        {
            try { _gatt.Disconnect(); } catch { /* ignore */ }
            try { _gatt.Close(); } catch { /* ignore */ }
            try { _gatt.Dispose(); } catch { /* ignore */ }
            _gatt = null;
        }
        if (_callback is not null)
        {
            try { _callback.Dispose(); } catch { /* ignore */ }
            _callback = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _ioLock.Dispose();
    }

    public static string DetectModel(string localName)
    {
        if (string.IsNullOrWhiteSpace(localName))
            return string.Empty;

        foreach (var prefix in BluettiPrefixes)
        {
            if (localName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return prefix == "BLUETTI" ? "BLUETTI" : prefix;
        }
        return string.Empty;
    }

    private static string SafeDeviceName(BluetoothDevice? dev)
    {
        if (dev is null) return string.Empty;
        try { return dev.Name?.Trim() ?? string.Empty; }
        catch { return string.Empty; }
    }

    private sealed class GattCallback(AndroidBleClient owner) : BluetoothGattCallback
    {
        public override void OnConnectionStateChange(BluetoothGatt? gatt, GattStatus status, ProfileState newState)
        {
            if (newState == ProfileState.Connected && status == GattStatus.Success)
            {
                owner._gattConnected = true;
                owner._connectTcs?.TrySetResult(true);
            }
            else if (newState == ProfileState.Disconnected)
            {
                owner._gattConnected = false;
                var msg = status == GattStatus.Success ? "ارتباط بلوتوث قطع شد." : $"ارتباط بلوتوث قطع شد (کد {status}).";
                owner._log(msg);
                owner._connectTcs?.TrySetException(new IOException(msg));
                owner._servicesTcs?.TrySetException(new IOException(msg));
                owner._kexReadyTcs?.TrySetException(new IOException(msg));
                owner._pendingFrameTcs?.TrySetException(new IOException(msg));
            }
        }

        public override void OnMtuChanged(BluetoothGatt? gatt, int mtu, GattStatus status)
        {
            owner._mtuTcs?.TrySetResult(status == GattStatus.Success ? mtu : 23);
        }

        public override void OnServicesDiscovered(BluetoothGatt? gatt, GattStatus status)
        {
            if (status == GattStatus.Success)
                owner._servicesTcs?.TrySetResult(true);
            else
                owner._servicesTcs?.TrySetException(new IOException($"خطا در کشف سرویس‌های بلوتوث: {status}"));
        }

        public override void OnDescriptorWrite(BluetoothGatt? gatt, BluetoothGattDescriptor? descriptor, GattStatus status)
        {
            if (status == GattStatus.Success)
                owner._descWriteTcs?.TrySetResult(true);
            else
                owner._descWriteTcs?.TrySetException(new IOException($"خطا در نوشتن Descriptor: {status}"));
        }

        public override void OnCharacteristicWrite(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, GattStatus status)
        {
            if (status == GattStatus.Success)
                owner._charWriteTcs?.TrySetResult(true);
            else
                owner._charWriteTcs?.TrySetException(new IOException($"خطا در نوشتن بلوتوث: {status}"));
        }

        public override void OnCharacteristicChanged(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] value)
        {
            if (value is { Length: > 0 })
                _ = owner.HandleNotifyBytesAsync(value);
        }

#pragma warning disable CA1422
        public override void OnCharacteristicChanged(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                return;
            var value = characteristic?.GetValue();
            if (value is { Length: > 0 })
                _ = owner.HandleNotifyBytesAsync(value);
        }
#pragma warning restore CA1422
    }

    private sealed class BleScanCallback(Action<string, string, short, bool, bool> onFound) : ScanCallback
    {
        public override void OnScanResult(ScanCallbackType callbackType, ScanResult? result)
        {
            if (result?.Device is null) return;
            var addr = result.Device.Address?.ToUpperInvariant() ?? string.Empty;
            if (string.IsNullOrEmpty(addr)) return;

            string name = result.ScanRecord?.DeviceName?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(name))
                name = SafeDeviceName(result.Device);

            bool mfgBluetti = false;
            bool encHint = false;
            var mfg = result.ScanRecord?.ManufacturerSpecificData;
            if (mfg is not null)
            {
                for (int i = 0; i < mfg.Size(); i++)
                {
                    int mfgId = mfg.KeyAt(i);
                    var bytes = result.ScanRecord?.GetManufacturerSpecificData(mfgId);
                    if (bytes is null || bytes.Length == 0) continue;
                    var ascii = Encoding.ASCII.GetString(bytes);
                    if (ascii.Contains("BLUETTE", StringComparison.OrdinalIgnoreCase))
                    {
                        mfgBluetti = true;
                        encHint = true;
                    }
                    else if (ascii.Contains("BLUETTI", StringComparison.OrdinalIgnoreCase))
                    {
                        mfgBluetti = true;
                    }
                }
            }

            onFound(addr, name, (short)result.Rssi, mfgBluetti, encHint);
        }

        public override void OnBatchScanResults(IList<ScanResult>? results)
        {
            if (results is null) return;
            foreach (var r in results)
                OnScanResult(ScanCallbackType.AllMatches, r);
        }
    }
}
