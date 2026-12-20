using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

internal sealed record CatalogTalk(int Number, string Title, DateOnly? ValidThrough)
{
    internal static bool IsActive(DateOnly? validThrough, DateOnly date) => validThrough is null || validThrough >= date;
}

internal sealed record CatalogCheck(bool Updated, string Version)
{
    internal string StatusMessage
    {
        get
        {
            var stand = TalkCatalogService.ReadIsoDate(Version)?.ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE")) ?? Version;
            return Updated ? $"Vortragsthemen auf Stand {stand} aktualisiert." : $"Keine neueren Daten verfügbar. Stand {stand}.";
        }
    }
}

internal sealed class TalkCatalogService(LegacyDatabaseImporter database, AppSettings settings)
{
    private const string Source = "https://raw.githubusercontent.com/thomasramm/Vortragsmanager/refs/heads/master/vortraege.md";
    private const string VersionKey = "TalkCatalogVersion";
    private const string HashKey = "TalkCatalogHash";
    private const string CheckedKey = "TalkCatalogCheckedUtc";
    private const string ModifiedKey = "TalkCatalogLocallyModified";
    private const string CentralNumberPrefix = "TalkCatalogCentralNumber:";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    internal const string ExpirySql = "(SELECT NULLIF(Value,'') FROM AppMetadata WHERE [Key]='TalkValidThrough:'||t.Nummer)";
    internal const string ActiveSql = "COALESCE(" + ExpirySql + ",'9999-12-31')>=date('now','localtime')";

    internal event EventHandler? Changed;

    internal async Task<IReadOnlyList<CatalogTalk>> GetTalksAsync()
    {
        var status = await database.GetStatusAsync();
        if (!status.HasDatabase) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        using var db = Open(status.DatabasePath!);
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT t.Nummer,t.Thema,{ExpirySql} FROM Talks t WHERE t.Nummer IS NOT NULL ORDER BY t.Nummer;";
        using var reader = command.ExecuteReader();
        var rows = new List<CatalogTalk>();
        while (reader.Read())
            rows.Add(new(reader.GetInt32(0), reader.IsDBNull(1) ? "" : reader.GetString(1),
                reader.IsDBNull(2) ? null : ReadIsoDate(reader.GetString(2))));
        return rows.DistinctBy(talk => talk.Number).ToArray();
    }

    internal async Task SaveAsync(IReadOnlyList<CatalogTalk> talks, bool adding = false)
    {
        foreach (var talk in talks)
            if (talk.Number <= 0 || string.IsNullOrWhiteSpace(talk.Title))
                throw new InvalidOperationException($"Gib für Vortrag {talk.Number} eine positive Nummer und ein Thema ein.");
        var status = await database.GetStatusAsync();
        if (!status.HasDatabase) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        using var db = Open(status.DatabasePath!);
        using var tx = db.BeginTransaction();
        foreach (var talk in talks)
        {
            if (adding && Execute(db, tx, "SELECT 1 FROM Talks WHERE Nummer=$number;", ("$number", talk.Number)) is not null)
                throw new InvalidOperationException($"Die Vortragsnummer {talk.Number} ist bereits vergeben.");
            PutTalk(db, tx, talk);
        }
        SetMetadata(db, tx, ModifiedKey, "1");
        tx.Commit();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal async Task<CatalogCheck> CheckForUpdatesAsync() =>
        await CheckAsync(force: true) ?? throw new InvalidOperationException("Die Datenbank wurde zwischenzeitlich gewechselt.");

    internal async Task<CatalogCheck?> CheckAsync(bool force = false)
    {
        await _checkGate.WaitAsync();
        try
        {
            var initial = await database.GetStatusAsync();
            if (!initial.HasDatabase)
            {
                if (force) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
                return null;
            }

            using (var db = Open(initial.DatabasePath!))
            {
                if (!force && (settings.CatalogUpdateDays == 0 ||
                    DateTimeOffset.TryParse(Metadata(db, null, CheckedKey), out var last)
                    && DateTimeOffset.UtcNow - last < TimeSpan.FromDays(settings.CatalogUpdateDays)))
                    return null;
            }

            var source = await Client.GetStringAsync(Source);
            var (version, talks) = Parse(source);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
            var current = await database.GetStatusAsync();
            if (!current.HasDatabase || current.DeviceId != initial.DeviceId || current.ImportedUtc != initial.ImportedUtc)
                return null;
            using var connection = Open(current.DatabasePath!);
            using var transaction = connection.BeginTransaction();
            if (!force && settings.CatalogUpdateDays == 0) return null;
            var updated = Metadata(connection, transaction, VersionKey) != version
                || Metadata(connection, transaction, HashKey) != hash
                || force && Metadata(connection, transaction, ModifiedKey) == "1";
            if (updated)
            {
                var oldNumbers = new List<int>();
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = "SELECT [Key] FROM AppMetadata WHERE [Key] LIKE $prefix;";
                    command.Parameters.AddWithValue("$prefix", CentralNumberPrefix + "%");
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                        if (int.TryParse(reader.GetString(0)[CentralNumberPrefix.Length..], out var number)) oldNumbers.Add(number);
                }
                var retiredBy = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
                foreach (var removed in oldNumbers.Except(talks.Select(talk => talk.Number)))
                {
                    var existing = ReadIsoDate(Metadata(connection, transaction, "TalkValidThrough:" + removed) ?? "");
                    if (existing is null || existing > retiredBy)
                        SetMetadata(connection, transaction, "TalkValidThrough:" + removed, retiredBy.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    Execute(connection, transaction, "UPDATE Talks SET Gultig=0 WHERE Nummer=$number;", ("$number", removed));
                }
                StoreCatalog(connection, transaction, version, hash, talks);
            }
            SetMetadata(connection, transaction, CheckedKey, DateTimeOffset.UtcNow.ToString("O"));
            transaction.Commit();
            if (updated) Changed?.Invoke(this, EventArgs.Empty);
            return new(updated, version);
        }
        finally { _checkGate.Release(); }
    }

    internal static IReadOnlyList<CatalogTalk> InitializeCatalog(SqliteConnection connection, SqliteTransaction transaction, string source)
    {
        var (version, talks) = Parse(source);
        StoreCatalog(connection, transaction, version, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))), talks);
        return talks;
    }

    private static void StoreCatalog(SqliteConnection connection, SqliteTransaction transaction,
        string version, string hash, IReadOnlyList<CatalogTalk> talks)
    {
        foreach (var talk in talks)
        {
            PutTalk(connection, transaction, talk);
            SetMetadata(connection, transaction, CentralNumberPrefix + talk.Number, "1");
        }
        SetMetadata(connection, transaction, VersionKey, version);
        SetMetadata(connection, transaction, HashKey, hash);
        SetMetadata(connection, transaction, ModifiedKey, "0");
    }

    internal static (string Version, List<CatalogTalk> Talks) Parse(string source)
    {
        var lines = source.Replace("\r", "").Split('\n');
        if (lines.Length < 5 || !lines[1].Trim().StartsWith("Stand ", StringComparison.OrdinalIgnoreCase)
            || !TryGermanDate(lines[1].Trim()[6..], out var version))
            throw new InvalidDataException("In Zeile 2 der zentralen Liste wird ein Stand im Format „Stand TT.MM.JJJJ“ erwartet.");
        var talks = new List<CatalogTalk>();
        var numbers = new HashSet<int>();
        var foundHeader = false;
        foreach (var line in lines.Skip(2).Select(line => line.Trim()))
        {
            if (line.Length == 0) continue;
            var columns = RegexSplit(line.Trim('|')).Select(value => value.Trim().Replace("\\|", "|")).ToArray();
            if (columns.Length == 3 && columns[0] == "Nummer" && columns[1] == "Thema")
            {
                foundHeader = true;
                continue;
            }
            if (columns.Length == 3 && columns.All(value => value.Trim(':', '-').Length == 0)) continue;
            if (!foundHeader || !line.StartsWith('|') || columns.Length != 3 ||
                !int.TryParse(columns[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number <= 0 || !numbers.Add(number) || columns[1].Length == 0)
                throw new InvalidDataException($"Ungültiger oder doppelter Eintrag in der Vortragsliste: {line}");
            DateOnly? validThrough = null;
            if (columns[2].Length > 0)
            {
                if (!TryGermanDate(columns[2], out var date))
                    throw new InvalidDataException($"Ungültiges Ablaufdatum bei Vortrag {number}.");
                validThrough = date;
            }
            talks.Add(new(number, columns[1], validThrough));
        }
        if (talks.Count == 0) throw new InvalidDataException("Die zentrale Liste enthält keine Vortragsthemen.");
        talks.Add(new(-1, "Unbekannt", null));
        return (version.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), talks);
    }

    private static string[] RegexSplit(string line) => System.Text.RegularExpressions.Regex.Split(line, @"(?<!\\)\|");
    private static bool TryGermanDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "dd.MM.yyyy", German, DateTimeStyles.None, out date);
    internal static DateOnly? ReadIsoDate(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    internal static string? Warning(string expiry, DateTime date)
    {
        if (ReadIsoDate(expiry) is { } through && DateOnly.FromDateTime(date) > through)
            return $"Vortrag nur bis {through:dd.MM.yyyy} gültig";
        return null;
    }

    private static void PutTalk(SqliteConnection db, SqliteTransaction tx, CatalogTalk talk)
    {
        Execute(db, tx, """
            UPDATE Talks SET Thema=$title,Gultig=$valid WHERE Nummer=$number;
            INSERT INTO Talks(Nummer,Thema,Gultig) SELECT $number,$title,$valid
            WHERE NOT EXISTS(SELECT 1 FROM Talks WHERE Nummer=$number);
            """, ("$number", talk.Number), ("$title", talk.Title), ("$valid", CatalogTalk.IsActive(talk.ValidThrough, DateOnly.FromDateTime(DateTime.Today)) ? 1 : 0));
        SetMetadata(db, tx, "TalkValidThrough:" + talk.Number, talk.ValidThrough?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "");
    }

    private static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static string? Metadata(SqliteConnection db, SqliteTransaction? tx, string key) =>
        Execute(db, tx, "SELECT Value FROM AppMetadata WHERE [Key]=$key;", ("$key", key)) as string;

    private static void SetMetadata(SqliteConnection db, SqliteTransaction tx, string key, string value) =>
        Execute(db, tx, "INSERT INTO AppMetadata([Key],Value) VALUES($key,$value) ON CONFLICT([Key]) DO UPDATE SET Value=excluded.Value;",
            ("$key", key), ("$value", value));

    private static object? Execute(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return command.ExecuteScalar();
    }
}
