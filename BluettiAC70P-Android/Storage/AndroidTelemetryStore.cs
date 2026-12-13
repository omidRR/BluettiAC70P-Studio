using System.Text.Json;
using Android.Content;
using Android.Database;
using Android.Database.Sqlite;
using BluettiAC70P.Models;

namespace BluettiAC70P.Android.Storage;

internal sealed class AndroidTelemetryStore : SQLiteOpenHelper
{
    private const string DbName = "bluetti_ac70p.db";
    private const int DbVersion = 1;
    private readonly string _configPath;
    private readonly object _lock = new();

    public AndroidTelemetryStore(Context context)
        : base(context.ApplicationContext, DbName, null, DbVersion)
    {
        var dir = context.ApplicationContext!.FilesDir!.AbsolutePath;
        _configPath = Path.Combine(dir, "config.json");
    }

    public override void OnCreate(SQLiteDatabase? db)
    {
        if (db is null) return;
        db.ExecSQL("""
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
            """);
        db.ExecSQL("""
            CREATE TABLE IF NOT EXISTS events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_ms INTEGER NOT NULL,
                kind TEXT NOT NULL,
                message TEXT NOT NULL
            );
            """);
    }

    public override void OnUpgrade(SQLiteDatabase? db, int oldVersion, int newVersion)
    {
        OnCreate(db);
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
            var db = WritableDatabase!;
            using var cv = new ContentValues();
            cv.Put("ts_ms", t.Timestamp.ToUnixTimeMilliseconds());
            cv.Put("soc", t.Soc.Value);
            cv.Put("ac_in", t.AcInputPower ?? 0);
            cv.Put("dc_in", t.DcInputPower ?? 0);
            cv.Put("ac_out", t.AcOutputPower ?? 0);
            cv.Put("dc_out", t.DcOutputPower ?? 0);
            if (t.PackVoltage.HasValue) cv.Put("pack_volt", t.PackVoltage.Value); else cv.PutNull("pack_volt");
            if (t.TempAmbient.HasValue) cv.Put("temp_ambient", t.TempAmbient.Value); else cv.PutNull("temp_ambient");
            if (t.TempInverter.HasValue) cv.Put("temp_inverter", t.TempInverter.Value); else cv.PutNull("temp_inverter");
            db.InsertWithOnConflict("telemetry", null, cv, Conflict.Replace);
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
            var db = ReadableDatabase!;
            using ICursor cursor = db.RawQuery(
                "SELECT ts_ms, soc, ac_in, dc_in, ac_out, dc_out, pack_volt, temp_ambient, temp_inverter FROM telemetry WHERE ts_ms >= ? ORDER BY ts_ms ASC;",
                [cutoff.ToString(System.Globalization.CultureInfo.InvariantCulture)])!;

            while (cursor.MoveToNext())
            {
                raw.Add(new TelemetryPoint(
                    cursor.GetLong(0),
                    cursor.GetInt(1),
                    cursor.GetInt(2),
                    cursor.GetInt(3),
                    cursor.GetInt(4),
                    cursor.GetInt(5),
                    cursor.IsNull(6) ? null : cursor.GetDouble(6),
                    cursor.IsNull(7) ? null : cursor.GetDouble(7),
                    cursor.IsNull(8) ? null : cursor.GetDouble(8)));
            }
            cursor.Close();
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
            var db = WritableDatabase!;
            using var cv = new ContentValues();
            cv.Put("ts_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cv.Put("kind", kind);
            cv.Put("message", message);
            db.Insert("events", null, cv);
            db.ExecSQL("DELETE FROM events WHERE id NOT IN (SELECT id FROM events ORDER BY id DESC LIMIT 200);");
        }
    }

    public List<(long TsMs, string Kind, string Message)> GetRecentEvents(int limit = 40)
    {
        var list = new List<(long, string, string)>();
        lock (_lock)
        {
            var db = ReadableDatabase!;
            using ICursor cursor = db.RawQuery(
                "SELECT ts_ms, kind, message FROM events ORDER BY id DESC LIMIT ?;",
                [limit.ToString(System.Globalization.CultureInfo.InvariantCulture)])!;
            while (cursor.MoveToNext())
                list.Add((cursor.GetLong(0), cursor.GetString(1) ?? "ble", cursor.GetString(2) ?? string.Empty));
            cursor.Close();
        }
        return list;
    }
}
