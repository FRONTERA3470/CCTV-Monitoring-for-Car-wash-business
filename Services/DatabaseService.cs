using System.Text;
using CarWashMonitor.Models;
using Microsoft.Data.Sqlite;

namespace CarWashMonitor.Services;

public sealed class DatabaseService
{
    private readonly string _connectionString;
    private readonly object _writeLock = new();

    public string CapturesRoot { get; }

    public DatabaseService(IWebHostEnvironment env)
    {
        AppPaths.EnsureSeeded();
        CapturesRoot = AppPaths.CapturesDir;

        var dbPath = Path.Combine(AppPaths.DataDir, "carwash.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        Initialize();
    }

    private void Initialize()
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA busy_timeout = 5000;
                CREATE TABLE IF NOT EXISTS visits (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    camera_id TEXT NOT NULL,
                    camera_name TEXT NOT NULL,
                    vehicle_type TEXT NOT NULL,
                    confidence REAL NOT NULL,
                    entry_time TEXT NOT NULL,
                    exit_time TEXT NULL,
                    dwell_seconds INTEGER NOT NULL DEFAULT 0,
                    status TEXT NOT NULL DEFAULT 'standing',
                    full_photo_path TEXT NOT NULL DEFAULT '',
                    crop_photo_path TEXT NOT NULL DEFAULT '',
                    plate_photo_path TEXT NOT NULL DEFAULT '',
                    license_plate TEXT NOT NULL DEFAULT '',
                    plate_confidence REAL NOT NULL DEFAULT 0,
                    notes TEXT NOT NULL DEFAULT ''
                );
                CREATE INDEX IF NOT EXISTS idx_visits_entry_time ON visits(entry_time DESC);
                CREATE INDEX IF NOT EXISTS idx_visits_camera_status ON visits(camera_id, status);
                """;
            cmd.ExecuteNonQuery();

            // Safe auto-migration for existing carwash.db databases created before number plate support
            EnsureColumn(conn, "visits", "plate_photo_path", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(conn, "visits", "license_plate", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(conn, "visits", "plate_confidence", "REAL NOT NULL DEFAULT 0");

            // Mark any stale 'standing' rows from a previous crash/restart as completed
            using var cleanup = conn.CreateCommand();
            cleanup.CommandText = """
                UPDATE visits
                SET status = 'completed',
                    exit_time = COALESCE(exit_time, entry_time),
                    notes = CASE WHEN notes = '' THEN 'Closed on app restart' ELSE notes END
                WHERE status = 'standing';
                """;
            cleanup.ExecuteNonQuery();
        }
    }

    private static void EnsureColumn(SqliteConnection conn, string table, string column, string definition)
    {
        using var pragma = conn.CreateCommand();
        pragma.CommandText = $"PRAGMA table_info({table});";
        using var reader = pragma.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        }
        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var busy = conn.CreateCommand();
        busy.CommandText = "PRAGMA busy_timeout = 5000;";
        busy.ExecuteNonQuery();
        return conn;
    }

    public long InsertVisit(VehicleVisit visit)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO visits (
                    camera_id, camera_name, vehicle_type, confidence,
                    entry_time, exit_time, dwell_seconds, status,
                    full_photo_path, crop_photo_path, plate_photo_path,
                    license_plate, plate_confidence, notes
                ) VALUES (
                    $camId, $camName, $type, $conf,
                    $entry, $exit, $dwell, $status,
                    $full, $crop, $platePhoto,
                    $plate, $plateConf, $notes
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$camId", visit.CameraId);
            cmd.Parameters.AddWithValue("$camName", visit.CameraName);
            cmd.Parameters.AddWithValue("$type", visit.VehicleType);
            cmd.Parameters.AddWithValue("$conf", visit.Confidence);
            cmd.Parameters.AddWithValue("$entry", visit.EntryTime);
            cmd.Parameters.AddWithValue("$exit", (object?)visit.ExitTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$dwell", visit.DwellSeconds);
            cmd.Parameters.AddWithValue("$status", visit.Status);
            cmd.Parameters.AddWithValue("$full", visit.FullPhotoPath);
            cmd.Parameters.AddWithValue("$crop", visit.CropPhotoPath);
            cmd.Parameters.AddWithValue("$platePhoto", visit.PlatePhotoPath);
            cmd.Parameters.AddWithValue("$plate", visit.LicensePlate);
            cmd.Parameters.AddWithValue("$plateConf", visit.PlateConfidence);
            cmd.Parameters.AddWithValue("$notes", visit.Notes);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public void UpdateVisitProgress(
        long id, int dwellSeconds, string? fullPhotoPath = null, string? cropPhotoPath = null,
        string? vehicleType = null, double? confidence = null,
        string? platePhotoPath = null, string? licensePlate = null, double? plateConfidence = null)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            var sets = new List<string> { "dwell_seconds = $dwell" };
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$dwell", dwellSeconds);

            if (fullPhotoPath != null)
            {
                sets.Add("full_photo_path = $full");
                cmd.Parameters.AddWithValue("$full", fullPhotoPath);
            }
            if (cropPhotoPath != null)
            {
                sets.Add("crop_photo_path = $crop");
                cmd.Parameters.AddWithValue("$crop", cropPhotoPath);
            }
            if (platePhotoPath != null)
            {
                sets.Add("plate_photo_path = $platePhoto");
                cmd.Parameters.AddWithValue("$platePhoto", platePhotoPath);
            }
            if (licensePlate != null)
            {
                sets.Add("license_plate = $plate");
                cmd.Parameters.AddWithValue("$plate", licensePlate);
            }
            if (plateConfidence != null)
            {
                sets.Add("plate_confidence = $plateConf");
                cmd.Parameters.AddWithValue("$plateConf", plateConfidence.Value);
            }
            if (vehicleType != null)
            {
                sets.Add("vehicle_type = $type");
                cmd.Parameters.AddWithValue("$type", vehicleType);
            }
            if (confidence != null)
            {
                sets.Add("confidence = $conf");
                cmd.Parameters.AddWithValue("$conf", confidence.Value);
            }

            cmd.CommandText = $"UPDATE visits SET {string.Join(", ", sets)} WHERE id = $id;";
            cmd.ExecuteNonQuery();
        }
    }

    public bool UpdatePlate(long id, string licensePlate, double? plateConfidence = null, string? platePhotoPath = null)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            var sets = new List<string> { "license_plate = $plate" };
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$plate", licensePlate.Trim().ToUpperInvariant());
            if (plateConfidence.HasValue)
            {
                sets.Add("plate_confidence = $conf");
                cmd.Parameters.AddWithValue("$conf", plateConfidence.Value);
            }
            if (platePhotoPath != null)
            {
                sets.Add("plate_photo_path = $photo");
                cmd.Parameters.AddWithValue("$photo", platePhotoPath);
            }
            cmd.CommandText = $"UPDATE visits SET {string.Join(", ", sets)} WHERE id = $id;";
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public VehicleVisit? GetVisitById(long id)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, camera_id, camera_name, vehicle_type, confidence,
                   entry_time, exit_time, dwell_seconds, status,
                   full_photo_path, crop_photo_path, plate_photo_path,
                   license_plate, plate_confidence, notes
            FROM visits
            WHERE id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadVisit(reader) : null;
    }

    public string? ResolveCaptureAbsolutePath(string? relativeUrl)
    {
        if (string.IsNullOrWhiteSpace(relativeUrl)) return null;
        try
        {
            var rel = relativeUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            if (rel.StartsWith("captures" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                rel = rel[("captures" + Path.DirectorySeparatorChar).Length..];
            var fullPath = Path.GetFullPath(Path.Combine(CapturesRoot, rel));
            var rootPath = Path.GetFullPath(CapturesRoot) + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase) ? fullPath : null;
        }
        catch
        {
            return null;
        }
    }

    public void CompleteVisit(long id, DateTime exitTime, int dwellSeconds, string? note = null)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE visits
                SET status = 'completed',
                    exit_time = $exit,
                    dwell_seconds = $dwell,
                    notes = CASE WHEN $note <> '' THEN $note ELSE notes END
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$exit", exitTime.ToString("yyyy-MM-dd HH:mm:ss"));
            cmd.Parameters.AddWithValue("$dwell", dwellSeconds);
            cmd.Parameters.AddWithValue("$note", note ?? "");
            cmd.ExecuteNonQuery();
        }
    }

    public bool UpdateNotes(long id, string notes)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE visits SET notes = $notes WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$notes", notes);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public List<VehicleVisit> QueryVisits(string? date = null, string? cameraId = null, string? search = null, int limit = 250)
    {
        var results = new List<VehicleVisit>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();

        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(date) && !string.Equals(date, "all", StringComparison.OrdinalIgnoreCase))
        {
            var trimmedDate = date.Trim();
            // Reject wildcard date inputs so callers cannot bypass date filtering with '%' or '_'
            if (!System.Text.RegularExpressions.Regex.IsMatch(trimmedDate, @"^\d{4}-\d{2}-\d{2}$"))
                return results;
            clauses.Add("entry_time LIKE $datePrefix");
            cmd.Parameters.AddWithValue("$datePrefix", trimmedDate + "%");
        }
        if (!string.IsNullOrWhiteSpace(cameraId) && !string.Equals(cameraId, "all", StringComparison.OrdinalIgnoreCase))
        {
            clauses.Add("camera_id = $camId");
            cmd.Parameters.AddWithValue("$camId", cameraId.Trim());
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var escaped = search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            clauses.Add("(license_plate LIKE $q ESCAPE '\\' OR vehicle_type LIKE $q ESCAPE '\\' OR camera_name LIKE $q ESCAPE '\\' OR notes LIKE $q ESCAPE '\\' OR entry_time LIKE $q ESCAPE '\\')");
            cmd.Parameters.AddWithValue("$q", "%" + escaped + "%");
        }

        var where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : "";
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 20000));
        cmd.CommandText = $"""
            SELECT id, camera_id, camera_name, vehicle_type, confidence,
                   entry_time, exit_time, dwell_seconds, status,
                   full_photo_path, crop_photo_path, plate_photo_path,
                   license_plate, plate_confidence, notes
            FROM visits
            {where}
            ORDER BY entry_time DESC, id DESC
            LIMIT $limit;
            """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadVisit(reader));
        return results;
    }

    private static VehicleVisit ReadVisit(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        CameraId = reader.GetString(1),
        CameraName = reader.GetString(2),
        VehicleType = reader.GetString(3),
        Confidence = reader.GetDouble(4),
        EntryTime = reader.GetString(5),
        ExitTime = reader.IsDBNull(6) ? null : reader.GetString(6),
        DwellSeconds = reader.GetInt32(7),
        Status = reader.GetString(8),
        FullPhotoPath = reader.GetString(9),
        CropPhotoPath = reader.GetString(10),
        PlatePhotoPath = reader.GetString(11),
        LicensePlate = reader.GetString(12),
        PlateConfidence = reader.GetDouble(13),
        Notes = reader.GetString(14)
    };

    public DashboardSummaryDto GetSummary(string date)
    {
        var visits = QueryVisits(date: date, limit: 2000);
        var summary = new DashboardSummaryDto
        {
            Date = date,
            TotalVehicles = visits.Count,
            CurrentlyStanding = visits.Count(v => v.Status == "standing"),
            CompletedVehicles = visits.Count(v => v.Status == "completed"),
            AverageDwellSeconds = visits.Count > 0 ? (int)Math.Round(visits.Average(v => v.DwellSeconds)) : 0,
            LongestDwellSeconds = visits.Count > 0 ? visits.Max(v => v.DwellSeconds) : 0
        };

        foreach (var v in visits)
        {
            summary.ByCamera[v.CameraName] = summary.ByCamera.GetValueOrDefault(v.CameraName) + 1;
            summary.ByType[v.VehicleType] = summary.ByType.GetValueOrDefault(v.VehicleType) + 1;
        }
        return summary;
    }

    public bool DeleteVisit(long id)
    {
        string? full = null;
        string? crop = null;
        string? plate = null;
        int affected;
        lock (_writeLock)
        {
            using var conn = Open();
            using (var fetch = conn.CreateCommand())
            {
                fetch.CommandText = "SELECT full_photo_path, crop_photo_path, plate_photo_path FROM visits WHERE id = $id;";
                fetch.Parameters.AddWithValue("$id", id);
                using var r = fetch.ExecuteReader();
                if (r.Read())
                {
                    full = r.GetString(0);
                    crop = r.GetString(1);
                    plate = r.GetString(2);
                }
            }

            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM visits WHERE id = $id;";
            del.Parameters.AddWithValue("$id", id);
            affected = del.ExecuteNonQuery();
        }

        TryDeletePhoto(full);
        TryDeletePhoto(crop);
        TryDeletePhoto(plate);
        return affected > 0;
    }

    public string ExportCsv(string? date = null, string? cameraId = null)
    {
        var rows = QueryVisits(date: date, cameraId: cameraId, limit: 20000);
        var sb = new StringBuilder();
        sb.AppendLine("ID,Camera,Vehicle Type,Number Plate,Plate Confidence,Vehicle Confidence,Entry Time,Exit Time,Standing Duration (sec),Standing Duration,Status,Full Photo,Crop Photo,Plate Photo,Notes");
        foreach (var r in rows)
        {
            sb.Append(r.Id).Append(',');
            sb.Append(Csv(r.CameraName)).Append(',');
            sb.Append(Csv(r.VehicleType)).Append(',');
            sb.Append(Csv(r.LicensePlate)).Append(',');
            sb.Append((r.PlateConfidence * 100).ToString("0.0")).Append("%,");
            sb.Append((r.Confidence * 100).ToString("0.0")).Append("%,");
            sb.Append(Csv(r.EntryTime)).Append(',');
            sb.Append(Csv(r.ExitTime ?? "")).Append(',');
            sb.Append(r.DwellSeconds).Append(',');
            sb.Append(Csv(FormatDuration(r.DwellSeconds))).Append(',');
            sb.Append(Csv(r.Status)).Append(',');
            sb.Append(Csv(r.FullPhotoPath)).Append(',');
            sb.Append(Csv(r.CropPhotoPath)).Append(',');
            sb.Append(Csv(r.PlatePhotoPath)).Append(',');
            sb.AppendLine(Csv(r.Notes));
        }
        return sb.ToString();
    }

    public static string FormatDuration(int seconds)
    {
        if (seconds < 60) return $"{seconds}s";
        var mins = seconds / 60;
        var secs = seconds % 60;
        if (mins < 60) return $"{mins}m {secs:00}s";
        var hrs = mins / 60;
        mins %= 60;
        return $"{hrs}h {mins:00}m {secs:00}s";
    }

    private void TryDeletePhoto(string? relativeUrl)
    {
        if (string.IsNullOrWhiteSpace(relativeUrl)) return;
        try
        {
            var rel = relativeUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            if (rel.StartsWith("captures" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                rel = rel[("captures" + Path.DirectorySeparatorChar).Length..];

            var fullPath = Path.GetFullPath(Path.Combine(CapturesRoot, rel));
            var rootPath = Path.GetFullPath(CapturesRoot) + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
                File.Delete(fullPath);
        }
        catch
        {
            // Ignore file cleanup errors
        }
    }

    private static string Csv(string value)
    {
        // Neutralize spreadsheet formula injection (=, +, -, @, tab, CR)
        if (value.Length > 0 && (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'))
            value = "'" + value;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }
}
