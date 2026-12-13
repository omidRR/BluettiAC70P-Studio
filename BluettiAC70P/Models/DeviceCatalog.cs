namespace BluettiAC70P.Models;

/// <summary>
/// Resolves battery capacity automatically from the station's BLE-reported
/// <c>DEVICE_TYPE</c> (register 110..115) or advertised device name.
/// </summary>
internal static class DeviceCatalog
{
    private static readonly (string Prefix, int CapacityWh)[] ModelCapacities =
    [
        ("AC200MAX", 2048),
        ("AC200PL", 2304),
        ("AC200L", 2048),
        ("AC200P", 2000),
        ("AC180P", 1440),
        ("AC180T", 1433),
        ("AC180", 1152),
        ("AC70P", 864),
        ("AC70", 768),
        ("AC60P", 504),
        ("AC60", 403),
        ("AC50B", 448),
        ("AC2P", 230),
        ("AC2A", 204),
        ("EB3A", 268),
        ("EB70", 716),
        ("EP600", 9920),
        ("EP760", 9920),
        ("EP800", 9920),
        ("EL100V2", 1024),
        ("EL30V2", 288)
    ];

    public static int? ResolveCapacityWh(string? deviceType, string? deviceName = null)
    {
        foreach (var candidate in new[] { deviceType, deviceName })
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var upper = candidate.Trim().ToUpperInvariant();
            foreach (var (prefix, capWh) in ModelCapacities)
            {
                if (upper.StartsWith(prefix, StringComparison.Ordinal))
                    return capWh;
            }
        }
        return null;
    }
}
