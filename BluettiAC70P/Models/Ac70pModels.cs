namespace BluettiAC70P.Models;

public sealed record Ac70pControlsState
{
    public bool? AcOutputOn { get; init; }
    public bool? DcOutputOn { get; init; }
    public bool? DcEcoOn { get; init; }
    public int? DcEcoHours { get; init; }
    public int? DcEcoMinPower { get; init; }
    public bool? AcEcoOn { get; init; }
    public int? AcEcoHours { get; init; }
    public int? AcEcoMinPower { get; init; }
    public int? ChargingMode { get; init; } // 0=Standard, 1=Silent, 2=Turbo, 4=Custom
    public bool? PowerLiftingOn { get; init; }
    public int? SocMinPercent { get; init; } // 2022
    public int? SocMaxPercent { get; init; } // 2023
    public int? DisplayTimeoutMode { get; init; } // 2=30s, 3=1m, 4=5m, 5=Never
    public bool? GridEnhancementOn { get; init; } // 2225
    public bool? GeneratorModeOn { get; init; } // 2246
}

public sealed record Ac70pRegisterEntry(int Address, ushort Raw, string Hex, string Label, string Category);

public sealed record Ac70pTelemetry
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public bool Connected { get; init; }
    public bool Encrypted { get; init; }
    public string MacAddress { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public string DeviceType { get; init; } = "AC70P";
    public string SerialNumber { get; init; } = string.Empty;
    public string BmsVersion { get; init; } = string.Empty;
    public string BmuVersion { get; init; } = string.Empty;
    public string SafetyVersion { get; init; } = string.Empty;
    public string HvVersion { get; init; } = string.Empty;
    public string PackType { get; init; } = string.Empty;
    public string PackSerial { get; init; } = string.Empty;
    public int? CapacityWh { get; init; }

    // Battery & Derived
    public int? Soc { get; init; }
    public int? RemainingWh => Soc.HasValue && CapacityWh.HasValue ? (int)Math.Round(CapacityWh.Value * Soc.Value / 100.0) : null;
    public int? UsedWh => RemainingWh.HasValue && CapacityWh.HasValue ? Math.Max(0, CapacityWh.Value - RemainingWh.Value) : null;
    public double? PackVoltage { get; init; }
    public double? PackCurrent { get; init; }
    public double? PackPowerWatts => PackVoltage.HasValue && PackCurrent.HasValue
        ? Math.Round(PackVoltage.Value * PackCurrent.Value, 1)
        : null;
    public double? EstimatedCellAvgVoltage => PackVoltage.HasValue
        ? Math.Round(PackVoltage.Value / 10.0, 3)
        : null;
    public int? MinutesToFull { get; init; }
    public int? MinutesToEmpty { get; init; }
    public double? TotalEnergyKwh { get; init; }
    public int? BatterySohPercent { get; init; }
    public int? CycleCount { get; init; }
    public double? EquivalentCycles => TotalEnergyKwh.HasValue && CapacityWh is > 0
        ? Math.Round((TotalEnergyKwh.Value * 1000.0) / CapacityWh.Value, 2)
        : null;
    public IReadOnlyList<double> CellVoltages { get; init; } = [];
    public int? CellDeltaMv => CellVoltages.Count > 1
        ? (int)Math.Round((CellVoltages.Max() - CellVoltages.Min()) * 1000.0)
        : null;

    // Inputs
    public int? AcInputPower { get; init; }
    public double? AcInputVoltage { get; init; }
    public double? AcInputCurrent { get; init; }
    public double? AcInputFrequency { get; init; }
    public int? DcInputPower { get; init; }
    public double? DcInputVoltage { get; init; }
    public double? DcInputCurrent { get; init; }

    // Outputs
    public int? AcOutputPower { get; init; }
    public double? AcOutputVoltage { get; init; }
    public double? AcOutputFrequency { get; init; }
    public double? AcOutputEstimatedCurrent => AcOutputPower.HasValue && AcOutputVoltage is > 50
        ? Math.Round(AcOutputPower.Value / AcOutputVoltage.Value, 2)
        : null;
    public int? DcOutputPower { get; init; }

    public int TotalInputPower => (AcInputPower ?? 0) + (DcInputPower ?? 0);
    public int TotalOutputPower => (AcOutputPower ?? 0) + (DcOutputPower ?? 0);
    public int NetBatteryPower => TotalInputPower - TotalOutputPower;
    public double InverterLoadPercent => AcOutputPower.HasValue
        ? Math.Round(Math.Min(200.0, AcOutputPower.Value / 10.0), 1) // 1000W rated = /10
        : 0;

    // Temperatures (°C)
    public double? TempAmbient { get; init; }
    public double? TempInverter { get; init; }
    public double? TempPvDcDc { get; init; }

    // Alarms & Controls
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<string> Faults { get; init; } = [];
    public Ac70pControlsState Controls { get; init; } = new();
    public IReadOnlyList<Ac70pRegisterEntry> HiddenRegisters { get; init; } = [];

    public string StatusNote { get; init; } = string.Empty;
    public string? LastError { get; init; }
}

public sealed record BleDeviceCandidate(
    string Address,
    string Name,
    string Model,
    short Rssi,
    bool IsBluetti,
    bool EncryptedLikely,
    bool IsConnected = false);

public sealed record BleScanResult(
    string RadioState,
    IReadOnlyList<BleDeviceCandidate> Devices);

public sealed record TelemetryPoint(
    long TsMs,
    int Soc,
    int AcIn,
    int DcIn,
    int AcOut,
    int DcOut,
    double? PackVolt,
    double? TempAmbient,
    double? TempInverter);

public sealed record ControlWriteRequest(string Control, int Value);

public sealed record RawRegisterWriteRequest(ushort Address, ushort Value);

public sealed record AppConfig
{
    public string MacAddress { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public int PollIntervalSeconds { get; init; } = 5;
    public bool AutoHibernateEnabled { get; init; }
    public int HibernateAtSoc { get; init; } = 5;
}
