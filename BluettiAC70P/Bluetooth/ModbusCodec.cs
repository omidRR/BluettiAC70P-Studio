using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BluettiAC70P.Bluetooth;

/// <summary>
/// Builds and decodes Modbus RTU frames (0x03 Read Holding Registers, 0x06 Write Single Register)
/// specifically tailored for BLUETTI AC70P (IoT V2 protocol).
/// </summary>
internal static class ModbusCodec
{
    public const byte UnitId = 0x01;
    public const byte FunctionRead = 0x03;
    public const byte FunctionWrite = 0x06;

    public static byte[] BuildReadRequest(ushort startAddress, ushort quantity)
    {
        var frame = new byte[8];
        frame[0] = UnitId;
        frame[1] = FunctionRead;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), quantity);
        ushort crc = ComputeCrc(frame.AsSpan(0, 6));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), crc);
        return frame;
    }

    public static byte[] BuildWriteSingleRegister(ushort address, ushort value)
    {
        var frame = new byte[8];
        frame[0] = UnitId;
        frame[1] = FunctionWrite;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), address);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), value);
        ushort crc = ComputeCrc(frame.AsSpan(0, 6));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), crc);
        return frame;
    }

    public static (bool IsComplete, bool IsException, byte ExceptionCode, byte[]? Body) TryParseResponse(
        ReadOnlySpan<byte> frame,
        byte expectedFunction)
    {
        if (frame.Length < 5 || frame[0] != UnitId)
            return (false, false, 0, null);

        byte fn = frame[1];
        if (fn == (byte)(expectedFunction | 0x80))
        {
            if (frame.Length < 5 || !VerifyCrc(frame[..5]))
                return (false, false, 0, null);
            return (true, true, frame[2], null);
        }

        if (fn != expectedFunction)
            return (false, false, 0, null);

        if (expectedFunction == FunctionRead)
        {
            int byteCount = frame[2];
            int totalLen = byteCount + 5;
            if (frame.Length < totalLen)
                return (false, false, 0, null);
            if (!VerifyCrc(frame[..totalLen]))
                return (false, false, 0, null);
            return (true, false, 0, frame.Slice(3, byteCount).ToArray());
        }

        if (expectedFunction == FunctionWrite)
        {
            if (frame.Length < 8 || !VerifyCrc(frame[..8]))
                return (false, false, 0, null);
            return (true, false, 0, frame.Slice(2, 4).ToArray());
        }

        return (false, false, 0, null);
    }

    public static ushort ComputeCrc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                bool lsb = (crc & 1) != 0;
                crc >>= 1;
                if (lsb) crc ^= 0xA001;
            }
        }
        return crc;
    }

    private static bool VerifyCrc(ReadOnlySpan<byte> frame)
    {
        ushort expected = ComputeCrc(frame[..^2]);
        ushort actual = BinaryPrimitives.ReadUInt16LittleEndian(frame[^2..]);
        return expected == actual;
    }

    public static ushort ReadUInt16(ReadOnlySpan<byte> body, int baseAddress, int targetAddress)
    {
        int offset = (targetAddress - baseAddress) * 2;
        return BinaryPrimitives.ReadUInt16BigEndian(body.Slice(offset, 2));
    }

    public static short ReadInt16(ReadOnlySpan<byte> body, int baseAddress, int targetAddress)
    {
        int offset = (targetAddress - baseAddress) * 2;
        return BinaryPrimitives.ReadInt16BigEndian(body.Slice(offset, 2));
    }

    public static string ReadSwappedAscii(ReadOnlySpan<byte> body, int baseAddress, int targetAddress, int registerCount)
    {
        int offset = (targetAddress - baseAddress) * 2;
        var slice = body.Slice(offset, registerCount * 2).ToArray();
        for (int i = 0; i + 1 < slice.Length; i += 2)
            (slice[i], slice[i + 1]) = (slice[i + 1], slice[i]);

        int len = Array.IndexOf(slice, (byte)0);
        if (len < 0) len = slice.Length;
        return Encoding.ASCII.GetString(slice, 0, len).Trim();
    }

    public static string ReadSerialNumber(ReadOnlySpan<byte> body, int baseAddress, int targetAddress)
    {
        ulong w0 = ReadUInt16(body, baseAddress, targetAddress);
        ulong w1 = ReadUInt16(body, baseAddress, targetAddress + 1);
        ulong w2 = ReadUInt16(body, baseAddress, targetAddress + 2);
        ulong w3 = ReadUInt16(body, baseAddress, targetAddress + 3);
        ulong sn = w0 | (w1 << 16) | (w2 << 32) | (w3 << 48);
        return sn.ToString(CultureInfo.InvariantCulture);
    }

    public static string ReadVersion(ReadOnlySpan<byte> body, int baseAddress, int targetAddress)
    {
        uint w0 = ReadUInt16(body, baseAddress, targetAddress);
        uint w1 = ReadUInt16(body, baseAddress, targetAddress + 1);
        double ver = (w0 | (w1 << 16)) / 100.0;
        return ver.ToString("0.00", CultureInfo.InvariantCulture);
    }

    public static double? DecodeCelsius(ushort raw) => raw is < 20 or > 160 ? null : raw - 40.0;

    public static (List<string> Warnings, List<string> Faults) DecodeAlarms(ReadOnlySpan<byte> body122)
    {
        // Base 122, length 17 registers: 122 low byte = invPowerType, 126..129 warnings, 133..138 faults
        bool highPower = body122[1] == 3;
        string prefix = highPower ? "B" : "E";
        int warnFirst = highPower ? 97 : 113;

        var warnings = DecodeBitMask(body122, 122, 126, 4, prefix, warnFirst);
        var faults = DecodeBitMask(body122, 122, 133, 6, prefix, 1);
        return (warnings, faults);
    }

    private static List<string> DecodeBitMask(
        ReadOnlySpan<byte> body,
        int baseAddress,
        int startReg,
        int regCount,
        string prefix,
        int firstCode)
    {
        var list = new List<string>();
        for (int i = 0; i < regCount; i++)
        {
            ushort word = ReadUInt16(body, baseAddress, startReg + i);
            for (int bit = 0; bit < 16; bit++)
            {
                if ((word & (1 << bit)) != 0)
                    list.Add($"{prefix}{firstCode + 16 * i + bit}");
            }
        }
        return list;
    }
}
