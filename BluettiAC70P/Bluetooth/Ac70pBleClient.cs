using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using BluettiAC70P.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Storage.Streams;

namespace BluettiAC70P.Bluetooth;

internal sealed class Ac70pBleClient : IAsyncDisposable
{
    private static readonly Guid ServiceUuid = new("0000ff00-0000-1000-8000-00805f9b34fb");
    private static readonly Guid NotifyUuid = new("0000ff01-0000-1000-8000-00805f9b34fb");
    private static readonly Guid WriteUuid = new("0000ff02-0000-1000-8000-00805f9b34fb");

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
        [1151] = ("سنسور دمای محیط / NTC1", "دما"),
        [1152] = ("سنسور دمای اینورتر / NTC2", "دما"),
        [1153] = ("سنسور دمای DC-DC / وضعیت", "دما"),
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
    private readonly Action<string> _log;

    private BluetoothLEDevice? _device;
    private readonly List<GattDeviceService> _services = [];
    private GattCharacteristic? _notifyChar;
    private GattCharacteristic? _writeChar;

    private BluettiCrypto? _crypto;
    private bool _isEncrypted;
    private TaskCompletionSource<bool>? _kexReadyTcs;

    private readonly List<byte> _plainRxBuffer = [];
    private TaskCompletionSource<byte[]>? _pendingFrameTcs;
    private byte _expectedFunction;
    private string _connectedMac = string.Empty;
    private string _deviceName = string.Empty;

    public string ConnectedMac => _connectedMac;
    public string ConnectedName => _deviceName;

    public bool IsConnected =>
        _device is not null &&
        _device.ConnectionStatus == BluetoothConnectionStatus.Connected &&
        _notifyChar is not null &&
        _writeChar is not null &&
        (!_isEncrypted || (_crypto?.IsReadyForCommands ?? false));

    public Ac70pBleClient(Action<string> log)
    {
        _log = log;
    }

    public static async Task<BleScanResult> ScanAsync(
        TimeSpan duration,
        CancellationToken ct,
        BleDeviceCandidate? activeConnected = null)
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(ct);
        if (adapter is null)
            return new BleScanResult("none", []);

        var radio = await adapter.GetRadioAsync().AsTask(ct);
        if (radio is null || radio.State != RadioState.On)
            return new BleScanResult("off", []);

        await _scanLock.WaitAsync(ct);
        try
        {
            var found = new Dictionary<ulong, BleDeviceCandidate>();
            var sync = new object();

            if (activeConnected is not null && TryParseMac(activeConnected.Address, out ulong activeAddr))
                found[activeAddr] = activeConnected;

            // Include already-connected and Windows-paired BLE devices (BLUETTI stops advertising while connected)
            foreach (bool onlyConnected in new[] { true, false })
            {
                try
                {
                    var selector = onlyConnected
                        ? BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected)
                        : BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
                    var infos = await DeviceInformation.FindAllAsync(selector).AsTask(ct);
                    foreach (var info in infos)
                    {
                        var addrStr = ExtractMacFromDeviceId(info.Id);
                        if (string.IsNullOrEmpty(addrStr) || !TryParseMac(addrStr, out ulong addr))
                            continue;

                        var name = info.Name?.Trim() ?? string.Empty;
                        var model = DetectModel(name);
                        if (string.IsNullOrEmpty(model) && !onlyConnected) continue;

                        bool isBluetti = !string.IsNullOrEmpty(model);
                        lock (sync)
                        {
                            if (found.TryGetValue(addr, out var prev))
                            {
                                found[addr] = prev with
                                {
                                    Name = string.IsNullOrWhiteSpace(name) ? prev.Name : name,
                                    Model = string.IsNullOrEmpty(model) ? prev.Model : model,
                                    IsBluetti = prev.IsBluetti || isBluetti
                                };
                            }
                            else
                            {
                                found[addr] = new BleDeviceCandidate(
                                    addrStr,
                                    string.IsNullOrEmpty(name) ? "Unknown BLE Device" : name,
                                    model,
                                    0,
                                    isBluetti,
                                    EncryptedLikely: isBluetti,
                                    IsConnected: false);
                            }
                        }
                    }
                }
                catch when (!ct.IsCancellationRequested)
                {
                    // Fallback gracefully to advertisement watcher if enumeration fails
                }
            }

            var watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active
            };

            void OnReceived(BluetoothLEAdvertisementWatcher _, BluetoothLEAdvertisementReceivedEventArgs args)
            {
                var localName = args.Advertisement.LocalName?.Trim() ?? string.Empty;
                bool mfgBluetti = false;
                bool encryptedHint = false;

                foreach (var section in args.Advertisement.ManufacturerData)
                {
                    var bytes = section.Data.ToArray();
                    var ascii = Encoding.ASCII.GetString(bytes);
                    if (ascii.Contains("BLUETTE", StringComparison.OrdinalIgnoreCase))
                    {
                        mfgBluetti = true;
                        encryptedHint = true;
                    }
                    else if (ascii.Contains("BLUETTI", StringComparison.OrdinalIgnoreCase))
                    {
                        mfgBluetti = true;
                    }
                }

                var model = DetectModel(localName);
                bool isBluetti = mfgBluetti || !string.IsNullOrEmpty(model);
                var addrStr = FormatMac(args.BluetoothAddress);

                lock (sync)
                {
                    if (found.TryGetValue(args.BluetoothAddress, out var prev))
                    {
                        found[args.BluetoothAddress] = prev with
                        {
                            Name = string.IsNullOrEmpty(localName) ? prev.Name : localName,
                            Model = string.IsNullOrEmpty(model) ? prev.Model : model,
                            Rssi = prev.Rssi < 0 ? Math.Max(prev.Rssi, args.RawSignalStrengthInDBm) : args.RawSignalStrengthInDBm,
                            IsBluetti = prev.IsBluetti || isBluetti,
                            EncryptedLikely = prev.EncryptedLikely || encryptedHint
                        };
                    }
                    else
                    {
                        found[args.BluetoothAddress] = new BleDeviceCandidate(
                            addrStr,
                            string.IsNullOrEmpty(localName) ? "Unknown BLE Device" : localName,
                            model,
                            args.RawSignalStrengthInDBm,
                            isBluetti,
                            encryptedHint,
                            IsConnected: false);
                    }
                }
            }

            watcher.Received += OnReceived;
            try
            {
                watcher.Start();
                await Task.Delay(duration, ct);
            }
            finally
            {
                watcher.Received -= OnReceived;
                try { watcher.Stop(); } catch { /* ignore */ }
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

    private static string ExtractMacFromDeviceId(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return string.Empty;

        int dash = deviceId.LastIndexOf('-');
        string tail = dash >= 0 ? deviceId[(dash + 1)..] : deviceId;
        var clean = tail.Replace(":", "", StringComparison.Ordinal).Trim();
        if (clean.Length != 12 || !ulong.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            return string.Empty;

        return string.Join(':', Enumerable.Range(0, 6).Select(i => clean.Substring(i * 2, 2).ToUpperInvariant()));
    }

    private static bool TryParseMac(string mac, out ulong addr)
    {
        addr = 0;
        if (string.IsNullOrWhiteSpace(mac)) return false;
        var clean = mac.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return ulong.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr);
    }

    public async Task ConnectAsync(string macAddress, CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            if (IsConnected && string.Equals(_connectedMac, macAddress, StringComparison.OrdinalIgnoreCase))
                return;

            await DisconnectInternalAsync();

            ulong address = ParseMac(macAddress);
            _log($"در حال اتصال بلوتوث به {macAddress}...");

            _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(ct);
            if (_device is null)
            {
                _log("دستگاه در کش ویندوز نبود؛ در حال اسکن کوتاه فعال برای یافتن آن...");
                _ = await ScanAsync(TimeSpan.FromSeconds(5), ct);
                _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(ct);
            }

            if (_device is null)
                throw new IOException($"دستگاه بلوتوث {macAddress} پیدا نشد.");

            _deviceName = _device.Name ?? macAddress;
            _connectedMac = macAddress;
            _device.ConnectionStatusChanged += OnConnectionStatusChanged;

            var (notify, write) = await DiscoverCharacteristicsAsync(_device, ct);
            if (notify is null || write is null)
            {
                await Task.Delay(450, ct);
                (notify, write) = await DiscoverCharacteristicsAsync(_device, ct);
            }
            if (notify is null || write is null)
                throw new IOException("سرویس GATT بلوتی (FF01/FF02) روی دستگاه یافت نشد (ممکن است دستگاه به موبایل یا برنامه دیگری متصل باشد).");

            _notifyChar = notify;
            _writeChar = write;
            _crypto = new BluettiCrypto();
            _isEncrypted = false;
            _kexReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _plainRxBuffer.Clear();

            _notifyChar.ValueChanged += OnCharacteristicValueChanged;
            var subStatus = await _notifyChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct);
            if (subStatus != GattCommunicationStatus.Success)
                throw new IOException($"خطا در اشتراک نوتیفیکیشن FF01: {subStatus}");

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
                    // Probe once to verify whether device speaks plain Modbus or triggers delayed KEX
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
                        throw new IOException("دستگاه AC70P به دست‌دهی بلوتوث پاسخ نداد (ممکن است هنوز به گوشی یا نشست قبلی متصل باشد).");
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
            await DisconnectInternalAsync();
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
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

            // 1. Core battery + identity (100..119 => 20 regs)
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

            // 2. Alarms + live powers (122..147 => 26 regs)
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

            // 3. Total energy generation/usage (154)
            var b154 = await TryReadBlockAsync(154, 1, ct);
            if (b154 is { Length: >= 2 })
            {
                totalEnergyKwh = ModbusCodec.ReadUInt16(b154, 154, 154) / 10.0;
                CollectBlockRegisters(hidden, 154, b154);
            }

            // 4. Temperatures (1151..1153 => 3 regs)
            var b1151 = await TryReadBlockAsync(1151, 3, ct);
            if (b1151 is { Length: >= 6 })
            {
                tAmb = ModbusCodec.DecodeCelsius(ModbusCodec.ReadUInt16(b1151, 1151, 1151));
                tInv = ModbusCodec.DecodeCelsius(ModbusCodec.ReadUInt16(b1151, 1151, 1152));
                tPv = ModbusCodec.DecodeCelsius(ModbusCodec.ReadUInt16(b1151, 1151, 1153));
                CollectBlockRegisters(hidden, 1151, b1151);
            }

            // 5. DC Input V/A (1213..1214)
            var b1213 = await TryReadBlockAsync(1213, 2, ct);
            if (b1213 is { Length: >= 4 })
            {
                dcInV = ModbusCodec.ReadUInt16(b1213, 1213, 1213) / 10.0;
                dcInA = ModbusCodec.ReadUInt16(b1213, 1213, 1214) / 10.0;
            }

            // 6. AC Input details (1300..1315)
            var b1300 = await TryReadBlockAsync(1300, 16, ct);
            if (b1300 is { Length: >= 32 })
            {
                acInHz = ModbusCodec.ReadUInt16(b1300, 1300, 1300) / 10.0;
                acInV = ModbusCodec.ReadUInt16(b1300, 1300, 1314) / 10.0;
                acInA = ModbusCodec.ReadUInt16(b1300, 1300, 1315) / 10.0;
            }

            // 7. AC Output details (1500..1511)
            var b1500 = await TryReadBlockAsync(1500, 12, ct);
            if (b1500 is { Length: >= 24 })
            {
                acOutHz = ModbusCodec.ReadUInt16(b1500, 1500, 1500) / 10.0;
                acOutV = ModbusCodec.ReadUInt16(b1500, 1500, 1511) / 10.0;
            }

            // 8. Extended Control Block (2000..2030 => 31 regs) + Display/Hidden (2060..2072 => 13 regs)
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

            // 9. Hidden Grid / Generator Block (2220..2249 => 30 regs)
            var b2220 = await TryReadBlockAsync(2220, 30, ct);
            if (b2220 is { Length: >= 60 })
            {
                gridEnhOn = ModbusCodec.ReadUInt16(b2220, 2220, 2225) != 0;
                genModeOn = ModbusCodec.ReadUInt16(b2220, 2220, 2246) != 0;
                CollectBlockRegisters(hidden, 2220, b2220);
            }

            // 10. Battery Pack Identity, Health, Cycle Count, Cell Voltages & NTC Temperatures (6003..6009, 6101..6110, 6175..6185, 6204..6218)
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
                    if (mv is > 1500 and < 5000)
                        cellVoltages.Add(Math.Round(mv / 1000.0, 3));
                }
                if (ntcCount >= 1)
                {
                    var ntc1 = ModbusCodec.DecodeCelsius(ModbusCodec.ReadUInt16(b6204, 6204, 6206 + cellCount));
                    if (ntc1.HasValue) tAmb = ntc1;
                }
                if (ntcCount >= 2)
                {
                    var ntc2 = ModbusCodec.DecodeCelsius(ModbusCodec.ReadUInt16(b6204, 6204, 6207 + cellCount));
                    if (ntc2.HasValue) tInv = ntc2;
                }
                CollectBlockRegisters(hidden, 6204, b6204);
            }

            if (remainingTenthsHr is > 0 and < 1000)
            {
                int mins = remainingTenthsHr.Value * 6;
                int totalIn = (acInW ?? 0) + (dcInW ?? 0);
                int totalOut = (acOutW ?? 0) + (dcOutW ?? 0);
                if (totalIn > totalOut)
                    minFull = mins;
                else
                    minEmpty = mins;
            }

            if (!soc.HasValue && !packVolt.HasValue && b100 is null && b122 is null)
                throw new IOException("پاسخی از رجیسترهای AC70P دریافت نشد؛ نشست بلوتوث بازنشانی می‌شود.");

            var resolvedCapacityWh = DeviceCatalog.ResolveCapacityWh(deviceType, _deviceName);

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
                CapacityWh = resolvedCapacityWh,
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
        if (_writeChar is null)
            throw new IOException("لینک بلوتوث بسته شده است.");

        using var writer = new DataWriter();
        writer.WriteBytes(bytes);
        var option = _writeChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
            ? GattWriteOption.WriteWithoutResponse
            : GattWriteOption.WriteWithResponse;

        var res = await _writeChar.WriteValueWithResultAsync(writer.DetachBuffer(), option).AsTask(ct);
        if (res.Status != GattCommunicationStatus.Success)
            throw new IOException($"خطا در ارسال به بلوتوث: {res.Status}");
    }

    private async void OnCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        try
        {
            var bytes = args.CharacteristicValue.ToArray();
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

    private async Task<(GattCharacteristic? Notify, GattCharacteristic? Write)> DiscoverCharacteristicsAsync(
        BluetoothLEDevice dev,
        CancellationToken ct)
    {
        // Query FF00 directly uncached first to avoid stale Windows GATT cache after reconnects
        try
        {
            var direct = await dev.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached).AsTask(ct);
            if (direct.Status == GattCommunicationStatus.Success)
            {
                foreach (var svc in direct.Services)
                {
                    _services.Add(svc);
                    var nRes = await svc.GetCharacteristicsForUuidAsync(NotifyUuid, BluetoothCacheMode.Uncached).AsTask(ct);
                    var wRes = await svc.GetCharacteristicsForUuidAsync(WriteUuid, BluetoothCacheMode.Uncached).AsTask(ct);
                    if (nRes.Status == GattCommunicationStatus.Success && nRes.Characteristics.Count > 0 &&
                        wRes.Status == GattCommunicationStatus.Success && wRes.Characteristics.Count > 0)
                    {
                        return (nRes.Characteristics[0], wRes.Characteristics[0]);
                    }
                }
            }
        }
        catch when (!ct.IsCancellationRequested) { /* fall through to full service enumeration */ }

        foreach (var mode in new[] { BluetoothCacheMode.Uncached, BluetoothCacheMode.Cached })
        {
            var svcRes = await dev.GetGattServicesAsync(mode).AsTask(ct);
            if (svcRes.Status != GattCommunicationStatus.Success || svcRes.Services.Count == 0)
                continue;

            foreach (var svc in svcRes.Services)
                _services.Add(svc);

            GattCharacteristic? notify = null;
            GattCharacteristic? write = null;

            foreach (var svc in svcRes.Services)
            {
                if (notify is null)
                {
                    var r = await svc.GetCharacteristicsForUuidAsync(NotifyUuid, mode).AsTask(ct);
                    if (r.Status == GattCommunicationStatus.Success && r.Characteristics.Count > 0)
                        notify = r.Characteristics[0];
                }
                if (write is null)
                {
                    var r = await svc.GetCharacteristicsForUuidAsync(WriteUuid, mode).AsTask(ct);
                    if (r.Status == GattCommunicationStatus.Success && r.Characteristics.Count > 0)
                        write = r.Characteristics[0];
                }
                if (notify is not null && write is not null)
                    return (notify, write);
            }
        }
        return (null, null);
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
        {
            _log($"اتصال بلوتوث با {_deviceName} قطع شد.");
            _pendingFrameTcs?.TrySetException(new IOException("ارتباط بلوتوث قطع شد."));
            _kexReadyTcs?.TrySetException(new IOException("ارتباط بلوتوث هنگام دست‌دهی قطع شد."));
        }
    }

    public async Task DisconnectAsync()
    {
        await _ioLock.WaitAsync();
        try
        {
            await DisconnectInternalAsync();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private Task DisconnectInternalAsync()
    {
        if (_notifyChar is not null)
        {
            try { _notifyChar.ValueChanged -= OnCharacteristicValueChanged; } catch { /* ignore */ }
            _notifyChar = null;
        }
        _writeChar = null;
        _crypto?.Dispose();
        _crypto = null;
        _isEncrypted = false;
        _plainRxBuffer.Clear();

        foreach (var svc in _services)
        {
            try { svc.Dispose(); } catch { /* ignore */ }
        }
        _services.Clear();

        if (_device is not null)
        {
            try { _device.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { /* ignore */ }
            try { _device.Dispose(); } catch { /* ignore */ }
            _device = null;
        }

        return Task.CompletedTask;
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

    private static string FormatMac(ulong addr)
    {
        var bytes = BitConverter.GetBytes(addr);
        return string.Format(CultureInfo.InvariantCulture,
            "{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
            bytes[5], bytes[4], bytes[3], bytes[2], bytes[1], bytes[0]);
    }

    private static ulong ParseMac(string mac)
    {
        var clean = mac.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return ulong.Parse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }
}
