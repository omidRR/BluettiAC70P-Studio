using System.Text.Json;
using BluettiAC70P.Models;
using Microsoft.Data.Sqlite;

namespace BluettiAC70P.Storage;

internal sealed class TelemetryStore
{
    private readonly string _dbPath;
    private readonly string _configPath;
    private readonly object _lock = new();

    public TelemetryStore()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BluettiAC70P");
        Directory.CreateDirectory(root);
        _dbPath = Path.Combine(root, "telemetry.db");
        _configPath = Path.Combine(root, "config.json");
        SQLitePCL.Batteries_V2.Init();
        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        return conn;
    }

    private void InitializeSchema()
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS telemetry (
                    ts_ms INTEGER PRIMARY KEY,
                    soc INTEGER NOT NULL,
                    ac_in INTEGER NOT NULL,
                    dc_in INTEGER NOT NULL,
                    ac_out INTEGER NOT NULL,
                    dc_out INTEGER NOT NULL,
                    pack_volt REAL,
                    temp_ambient REAL,
                    temp_inverter REAL
                );
                CREATE TABLE IF NOT EXISTS events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ts_ms INTEGER NOT NULL,
                    kind TEXT NOT NULL,
                    message TEXT NOT NULL
                );
                UPDATE telemetry SET pack_volt = ROUND(pack_volt / 10.0, 2) WHERE pack_volt > 100;
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public AppConfig LoadConfig()
    {
        lock (_lock)
        {
            if (!File.Exists(_configPath))
                return new AppConfig();
            try
            {
                var json = File.ReadAllText(_configPath);
                return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
            }
            catch
            {
                return new AppConfig();
            }
        }
    }

    public void SaveConfig(AppConfig cfg)
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_configPath, json);
        }
    }

    public void AddTelemetry(Ac70pTelemetry t)
    {
        if (!t.Soc.HasValue)
            return;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO telemetry
                (ts_ms, soc, ac_in, dc_in, ac_out, dc_out, pack_volt, temp_ambient, temp_inverter)
                VALUES ($ts, $soc, $acIn, $dcIn, $acOut, $dcOut, $pv, $ta, $ti);
                """;
            cmd.Parameters.AddWithValue("$ts", t.Timestamp.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$soc", t.Soc.Value);
            cmd.Parameters.AddWithValue("$acIn", t.AcInputPower ?? 0);
            cmd.Parameters.AddWithValue("$dcIn", t.DcInputPower ?? 0);
            cmd.Parameters.AddWithValue("$acOut", t.AcOutputPower ?? 0);
            cmd.Parameters.AddWithValue("$dcOut", t.DcOutputPower ?? 0);
            cmd.Parameters.AddWithValue("$pv", (object?)t.PackVoltage ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ta", (object?)t.TempAmbient ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ti", (object?)t.TempInverter ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public object GetHistoryResponse(int hours)
    {
        int clampedHours = Math.Clamp(hours, 1, 720);
        long toMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long cutoff = DateTimeOffset.UtcNow.AddHours(-clampedHours).ToUnixTimeMilliseconds();
        var raw = new List<TelemetryPoint>();

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT ts_ms, soc, ac_in, dc_in, ac_out, dc_out, pack_volt, temp_ambient, temp_inverter
                FROM telemetry
                WHERE ts_ms >= $cutoff
                ORDER BY ts_ms ASC;
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoff);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                raw.Add(new TelemetryPoint(
                    r.GetInt64(0),
                    r.GetInt32(1),
                    r.GetInt32(2),
                    r.GetInt32(3),
                    r.GetInt32(4),
                    r.GetInt32(5),
                    r.IsDBNull(6) ? null : r.GetDouble(6),
                    r.IsDBNull(7) ? null : r.GetDouble(7),
                    r.IsDBNull(8) ? null : r.GetDouble(8)));
            }
        }

        if (raw.Count == 0)
        {
            return new
            {
                hours = clampedHours,
                bucketSeconds = 0,
                totalSamples = 0,
                fromMs = cutoff,
                toMs,
                points = Array.Empty<TelemetryPoint>(),
                stats = new
                {
                    minSoc = (int?)null,
                    maxSoc = (int?)null,
                    avgOutW = (int?)null,
                    maxOutW = (int?)null,
                    avgInW = (int?)null,
                    maxInW = (int?)null,
                    minPackV = (double?)null,
                    maxPackV = (double?)null
                }
            };
        }

        // Bucket size scales with range so 1h shows fine detail and 24h/7d smooth out noise cleanly
        int bucketSec = clampedHours switch
        {
            <= 1 => 20,
            <= 4 => 60,
            <= 24 => 300,
            _ => 1800
        };
        long bucketMs = bucketSec * 1000L;

        List<TelemetryPoint> points;
        if (raw.Count <= 40 && clampedHours <= 1)
        {
            points = raw;
        }
        else
        {
            points = raw
                .GroupBy(p => p.TsMs / bucketMs)
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    var items = g.ToList();
                    var volts = items.Where(x => x.PackVolt.HasValue).Select(x => x.PackVolt!.Value).ToList();
                    var amb = items.Where(x => x.TempAmbient.HasValue).Select(x => x.TempAmbient!.Value).ToList();
                    var inv = items.Where(x => x.TempInverter.HasValue).Select(x => x.TempInverter!.Value).ToList();
                    return new TelemetryPoint(
                        (long)items.Average(x => x.TsMs),
                        (int)Math.Round(items.Average(x => x.Soc)),
                        (int)Math.Round(items.Average(x => x.AcIn)),
                        (int)Math.Round(items.Average(x => x.DcIn)),
                        (int)Math.Round(items.Average(x => x.AcOut)),
                        (int)Math.Round(items.Average(x => x.DcOut)),
                        volts.Count > 0 ? Math.Round(volts.Average(), 2) : null,
                        amb.Count > 0 ? Math.Round(amb.Average(), 1) : null,
                        inv.Count > 0 ? Math.Round(inv.Average(), 1) : null);
                })
                .ToList();
        }

        var rawVolts = raw.Where(x => x.PackVolt.HasValue).Select(x => x.PackVolt!.Value).ToList();
        return new
        {
            hours = clampedHours,
            bucketSeconds = bucketSec,
            totalSamples = raw.Count,
            fromMs = raw[0].TsMs,
            toMs = raw[^1].TsMs,
            points,
            stats = new
            {
                minSoc = raw.Min(x => x.Soc),
                maxSoc = raw.Max(x => x.Soc),
                avgOutW = (int)Math.Round(raw.Average(x => x.AcOut + x.DcOut)),
                maxOutW = raw.Max(x => x.AcOut + x.DcOut),
                avgInW = (int)Math.Round(raw.Average(x => x.AcIn + x.DcIn)),
                maxInW = raw.Max(x => x.AcIn + x.DcIn),
                minPackV = rawVolts.Count > 0 ? Math.Round(rawVolts.Min(), 2) : (double?)null,
                maxPackV = rawVolts.Count > 0 ? Math.Round(rawVolts.Max(), 2) : (double?)null
            }
        };
    }

    public void AddEvent(string kind, string message)
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO events (ts_ms, kind, message) VALUES ($ts, $kind, $msg);
                DELETE FROM events WHERE id NOT IN (SELECT id FROM events ORDER BY id DESC LIMIT 200);
                """;
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$msg", message);
            cmd.ExecuteNonQuery();
        }
    }

    public List<(long TsMs, string Kind, string Message)> GetRecentEvents(int limit = 40)
    {
        var list = new List<(long, string, string)>();
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT ts_ms, kind, message FROM events ORDER BY id DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$lim", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }
        return list;
    }
}
