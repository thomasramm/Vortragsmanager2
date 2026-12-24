using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class LegacyDatabaseImporter(string appDataDirectory)
{
    // Die WPF-App speichert aktuell Format 34. Die letzte Änderung am
    // SQLite-Schema war Format 31; die folgenden Versionen änderten Inhalte.
    public const int CurrentLegacyFormatVersion = 34;
    private const string BackupFormatKey = "VortragsmanagerBackupFormat";
    private const string BackupFormatVersion = "1";
    private static readonly IReadOnlyDictionary<string, string[]> RequiredColumns = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Parameter"] = ["Name", "Wert"],
        ["Conregation"] = ["Id", "Kreis", "Name", "Anschrift1", "Anschrift2", "Anreise", "Entfernung", "Telefon", "Koordinator", "KoordinatorTelefon", "KoordinatorMobil", "KoordinatorMail", "KoordinatorJw", "Zoom", "Aktualisierung"],
        ["Conregation_Zusammenkunftszeiten"] = ["IdConregation", "Jahr", "Tag", "Zeit"],
        ["Invitation"] = ["IdAltester", "IdVortrag", "IdConregation", "Datum", "Status", "LetzteAktion", "Kommentar", "ErinnerungsmailGesendet"],
        ["Events"] = ["Typ", "Name", "Thema", "VORTRAGENDER", "Datum", "IdVortrag"],
        ["Outside"] = ["IdSpeaker", "IdConregation", "Datum", "Reason", "IdTalk"],
        ["Speaker"] = ["Id", "Name", "IdConregation", "Mail", "Telefon", "Mobil", "Altester", "Aktiv", "InfoPrivate", "InfoPublic", "Einladen", "JwMail", "Abstand", "Foto"],
        ["Speaker_Vortrag"] = ["IdSpeaker", "IdTalk", "IdSong1", "IdSong2"],
        ["Talks"] = ["Nummer", "Thema", "Gultig", "ZuletztGehalten"],
        ["Templates"] = ["Id", "Inhalt"],
        ["Inquiry"] = ["Id", "IdConregation", "Status", "AnfrageDatum", "Kommentar", "Mailtext"],
        ["Inquiry_Dates"] = ["IdInquiry", "Datum"],
        ["Inquiry_SpeakerTalk"] = ["IdInquiry", "IdSpeaker", "IdTalk"],
        ["Cancelation"] = ["Datum", "IdSpeaker", "IdLastStatus"],
        ["Activity"] = ["Id", "Datum", "VersammlungId", "RednerId", "VortragId", "KalenderDatum", "Type", "Objekt", "Kommentar", "Mails"],
        ["Aufgaben"] = ["Id", "PersonName", "IsVorsitz", "IsLeser", "SpeakerId", "Rating"],
        ["Aufgaben_Kalender"] = ["Datum", "VorsitzId", "LeserId"],
        ["Abwesenheiten"] = ["PersonId", "Datum"]
    };

    private static readonly IReadOnlyDictionary<string, string[]> RequiredBackupColumns = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["AppMetadata"] = ["Key", "Value"],
        ["AppDevice"] = ["DeviceId", "DisplayName", "CreatedUtc"],
        ["SyncChange"] = ["ChangeId", "OriginDeviceId", "OriginSequence", "EntityType", "EntityId", "Operation", "PayloadJson", "CreatedUtc"],
        ["SyncEntityIdentity"] = ["EntityType", "EntityKey", "EntityId"],
        ["SyncConflict"] = ["ConflictId", "EntityType", "EntityId", "LocalPayloadJson", "RemotePayloadJson", "DetectedUtc", "ResolvedUtc"],
        ["SyncInquiryMap"] = ["EntityId", "InquiryId"],
        ["SyncPeerCursor"] = ["PeerDeviceId", "OriginDeviceId", "LastReceivedSequence", "UpdatedUtc"],
        ["ImportHistory"] = ["ImportId", "SourceFormatVersion", "ImportedUtc", "SourceFileName"]
    };

    private readonly SemaphoreSlim _importLock = new(1, 1);
    public string DatabasePath => Path.Combine(appDataDirectory, "vortragsmanager.sqlite3");

    public bool HasDatabase => File.Exists(DatabasePath);

    public Task<LegacyImportResult> ImportAsync(Stream source, string deviceName, string sourceFileName,
        CancellationToken cancellationToken = default, bool replaceExisting = false) =>
        ImportCoreAsync(source, deviceName, sourceFileName, cancellationToken, replaceExisting, expectedSyncDataset: null);

    internal Task<LegacyImportResult> ImportSyncBackupAsync(Stream source, string datasetId, CancellationToken cancellationToken) =>
        ImportCoreAsync(source, "Dieses Gerät", "Geräteabgleich.sqlite3", cancellationToken, replaceExisting: false, expectedSyncDataset: datasetId);

    private async Task<LegacyImportResult> ImportCoreAsync(Stream source, string deviceName, string sourceFileName,
        CancellationToken cancellationToken, bool replaceExisting, string? expectedSyncDataset)
    {
        ArgumentNullException.ThrowIfNull(source);
        await _importLock.WaitAsync(cancellationToken);
        try
        {
            if (HasDatabase && !replaceExisting)
                throw new InvalidOperationException("Auf diesem Gerät ist bereits eine Datenbank eingerichtet.");

            Directory.CreateDirectory(appDataDirectory);
            var id = Guid.NewGuid().ToString("N");
            var stagedSource = Path.Combine(appDataDirectory, $"legacy-{id}.sqlite3");
            var stagedDatabase = Path.Combine(appDataDirectory, $"database-{id}.sqlite3");

            try
            {
                await using (var destination = new FileStream(stagedSource, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    await source.CopyToAsync(destination, cancellationToken);

                var result = await Task.Run(
                    () => CreateImportedDatabase(stagedSource, stagedDatabase, deviceName, sourceFileName, cancellationToken, expectedSyncDataset),
                    cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (HasDatabase)
                {
                    if (!replaceExisting)
                        throw new InvalidOperationException("Auf diesem Gerät wurde zwischenzeitlich bereits eine Datenbank eingerichtet.");
                    await Task.Run(() => CopyDatabase(stagedDatabase, DatabasePath, SqliteOpenMode.ReadWrite), cancellationToken);
                }
                else File.Move(stagedDatabase, DatabasePath);
                return result with { DatabasePath = DatabasePath };
            }
            finally
            {
                DeleteIfExists(stagedSource);
                DeleteIfExists(stagedDatabase);
            }
        }
        finally
        {
            _importLock.Release();
        }
    }

    public async Task<string> CreateBackupAsync(CancellationToken cancellationToken = default) =>
        (await CreateBackupCoreAsync(automatic: false, cancellationToken))!;

    internal Task<string?> CreateAutomaticBackupAsync() => CreateBackupCoreAsync(automatic: true, CancellationToken.None);

    private async Task<string?> CreateBackupCoreAsync(bool automatic, CancellationToken cancellationToken)
    {
        await _importLock.WaitAsync(cancellationToken);
        var snapshot = Path.Combine(appDataDirectory, $"b-{Guid.NewGuid():N}.sqlite3");
        try
        {
            if (!HasDatabase)
            {
                if (automatic) return null;
                throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
            }
            return await Task.Run(() =>
            {
                if (automatic && ReadStatus(DatabasePath, cancellationToken).IsDemo) return null;
                CopyDatabase(DatabasePath, snapshot, SqliteOpenMode.ReadWriteCreate);
                using var backup = OpenDatabase(snapshot, SqliteOpenMode.ReadWrite);
                using var transaction = backup.BeginTransaction();
                SetMetadata(backup, transaction, BackupFormatKey, BackupFormatVersion);
                transaction.Commit();
                return snapshot;
            }, cancellationToken);
        }
        catch
        {
            DeleteIfExists(snapshot);
            throw;
        }
        finally { _importLock.Release(); }
    }

    private static void CopyDatabase(string sourcePath, string destinationPath, SqliteOpenMode destinationMode)
    {
        using var source = OpenDatabase(sourcePath, SqliteOpenMode.ReadOnly);
        using var destination = OpenDatabase(destinationPath, destinationMode);
        source.BackupDatabase(destination);
    }

    private static SqliteConnection OpenDatabase(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    public async Task<LocalDatabaseStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!HasDatabase)
            return LocalDatabaseStatus.NotConfigured;

        return await Task.Run(() => ReadStatus(DatabasePath, cancellationToken), cancellationToken);
    }

    public async Task DeleteLocalDatabaseAsync(CancellationToken cancellationToken = default)
    {
        await _importLock.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeleteIfExists(DatabasePath);
            DeleteIfExists(DatabasePath + "-wal");
            DeleteIfExists(DatabasePath + "-shm");
            DeleteIfExists(DatabasePath + "-journal");
        }
        finally
        {
            _importLock.Release();
        }
    }

    private static LegacyImportResult CreateImportedDatabase(string sourcePath, string destinationPath, string deviceName, string sourceFileName,
        CancellationToken cancellationToken, string? expectedSyncDataset)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int formatVersion;
        string? datasetId = null;
        bool isBackup;
        using (var source = OpenDatabase(sourcePath, SqliteOpenMode.ReadOnly))
        {
            var backupVersion = TableExists(source, "AppMetadata") ? ReadMetadata(source, BackupFormatKey) : null;
            isBackup = backupVersion is not null;
            if (isBackup && backupVersion != BackupFormatVersion)
                throw new InvalidDataException("Diese Vortragsmanager-Sicherungsdatei verwendet ein unbekanntes Format.");
            if (expectedSyncDataset is not null && (!isBackup || !string.Equals(
                ReadMetadata(source, "DatasetId"), expectedSyncDataset, StringComparison.Ordinal)))
                throw new InvalidDataException("Die empfangene Sicherung gehört nicht zum angekündigten Datenbestand.");

            if (!RequiredColumns["Parameter"].All(GetTableColumns(source, "Parameter").Contains))
                throw new InvalidDataException("Die Datei enthält keine Vortragsmanager-Datenbank.");
            formatVersion = ReadLegacyFormatVersion(source);
            if (formatVersion != CurrentLegacyFormatVersion)
                throw new InvalidDataException(formatVersion < CurrentLegacyFormatVersion && !isBackup
                    ? $"Diese Datenbank hat ein älteres Format ({formatVersion}). Öffne und speichere sie zuerst mit der aktuellen Ausgabe von Vortragsmanager DeLuxe (für Windows). Wähle die Datei danach erneut aus."
                    : $"Diese Datei hat das Format {formatVersion}. Benötigt wird SQLite-Format {CurrentLegacyFormatVersion}.");
            ValidateColumns(source, RequiredColumns);
            if (isBackup)
            {
                ValidateColumns(source, RequiredBackupColumns);
                if (ReadMetadata(source, "LocalSchemaVersion") != "2" || string.IsNullOrWhiteSpace(ReadMetadata(source, "DatasetId")))
                    throw new InvalidDataException("Die Sicherungsdatei enthält keinen unterstützten Vortragsmanager-Datenstand.");
            }
            else
            {
                if (TableExists(source, "AppMetadata"))
                    throw new InvalidDataException("Exportiere diese Datenbank zuerst im Vortragsmanager als Sicherungsdatei.");
                using var file = File.OpenRead(sourcePath);
                datasetId = Convert.ToHexString(SHA256.HashData(file));
            }

            var integrity = ExecuteScalar(source, "PRAGMA integrity_check;") as string;
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Die SQLite-Datei hat die Integritätsprüfung nicht bestanden.");
            using var destination = OpenDatabase(destinationPath, SqliteOpenMode.ReadWriteCreate);
            source.BackupDatabase(destination);
        }

        if (isBackup)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return PrepareRestoredBackup(destinationPath, deviceName, sourceFileName, formatVersion, fromSync: expectedSyncDataset is not null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return InitializeLocalDatabase(destinationPath, deviceName, sourceFileName, formatVersion, datasetId!);
    }

    private static LegacyImportResult InitializeLocalDatabase(string destinationPath, string deviceName,
        string? sourceFileName, int formatVersion, string datasetId)
    {
        var deviceId = Guid.NewGuid().ToString("D");
        var importedUtc = DateTimeOffset.UtcNow;
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString()))
        {
            database.Open();
            using var transaction = database.BeginTransaction();
            Execute(database, transaction, """
                CREATE TABLE IF NOT EXISTS AppMetadata (
                    [Key] TEXT PRIMARY KEY NOT NULL,
                    [Value] TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS SyncEntityIdentity (
                    EntityType TEXT NOT NULL,
                    EntityKey TEXT NOT NULL,
                    EntityId TEXT NOT NULL,
                    PRIMARY KEY(EntityType, EntityKey),
                    UNIQUE(EntityType, EntityId)
                );
                CREATE TABLE IF NOT EXISTS AppDevice (
                    DeviceId TEXT PRIMARY KEY NOT NULL,
                    DisplayName TEXT NOT NULL,
                    CreatedUtc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS SyncChange (
                    ChangeId TEXT PRIMARY KEY NOT NULL,
                    OriginDeviceId TEXT NOT NULL,
                    OriginSequence INTEGER NOT NULL,
                    EntityType TEXT NOT NULL,
                    EntityId TEXT NOT NULL,
                    Operation TEXT NOT NULL CHECK (Operation IN ('Upsert', 'Delete')),
                    PayloadJson TEXT,
                    CreatedUtc TEXT NOT NULL,
                    UNIQUE (OriginDeviceId, OriginSequence)
                );
                CREATE INDEX IF NOT EXISTS IX_SyncChange_Entity ON SyncChange(EntityType, EntityId);
                CREATE TABLE IF NOT EXISTS SyncPeerCursor (
                    PeerDeviceId TEXT NOT NULL,
                    OriginDeviceId TEXT NOT NULL,
                    LastReceivedSequence INTEGER NOT NULL DEFAULT 0,
                    UpdatedUtc TEXT NOT NULL,
                    PRIMARY KEY (PeerDeviceId, OriginDeviceId)
                );
                CREATE TABLE IF NOT EXISTS SyncInquiryMap (
                    EntityId TEXT PRIMARY KEY NOT NULL,
                    InquiryId INTEGER NOT NULL UNIQUE
                );
                CREATE TABLE IF NOT EXISTS SyncConflict (
                    ConflictId TEXT PRIMARY KEY NOT NULL,
                    EntityType TEXT NOT NULL,
                    EntityId TEXT NOT NULL,
                    LocalPayloadJson TEXT,
                    RemotePayloadJson TEXT,
                    DetectedUtc TEXT NOT NULL,
                    ResolvedUtc TEXT
                );
                CREATE TABLE IF NOT EXISTS ImportHistory (
                    ImportId TEXT PRIMARY KEY NOT NULL,
                    SourceFormatVersion INTEGER NOT NULL,
                    ImportedUtc TEXT NOT NULL,
                    SourceFileName TEXT NOT NULL
                );
                """);

            Execute(database, transaction, InquiryOptions.Schema + PlanningHistory.Schema);
            SetMetadata(database, transaction, "LocalSchemaVersion", "2");
            SetMetadata(database, transaction, "DeviceId", deviceId);
            SetMetadata(database, transaction, "LegacyFormatVersion", formatVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (sourceFileName is not null) SetMetadata(database, transaction, "ImportedUtc", importedUtc.ToString("O"));
            SetMetadata(database, transaction, "NextSyncSequence", "1");
            SetMetadata(database, transaction, "DatasetId", datasetId);

            using (var command = database.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM AppMetadata WHERE [Key] IN ($last,$sequence);";
                command.Parameters.AddWithValue("$last", LanSyncService.LastSuccessfulSyncKey);
                command.Parameters.AddWithValue("$sequence", LanSyncService.ConfirmedLocalSequenceKey);
                command.ExecuteNonQuery();
            }

            using (var command = database.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO AppDevice(DeviceId, DisplayName, CreatedUtc) VALUES ($deviceId, $displayName, $createdUtc);";
                command.Parameters.AddWithValue("$deviceId", deviceId);
                command.Parameters.AddWithValue("$displayName", string.IsNullOrWhiteSpace(deviceName) ? "Dieses Gerät" : deviceName);
                command.Parameters.AddWithValue("$createdUtc", importedUtc.ToString("O"));
                command.ExecuteNonQuery();
            }

            if (sourceFileName is not null)
            {
                using var command = database.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO ImportHistory(ImportId, SourceFormatVersion, ImportedUtc, SourceFileName) VALUES ($id, $version, $importedUtc, $fileName);";
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$version", formatVersion);
                command.Parameters.AddWithValue("$importedUtc", importedUtc.ToString("O"));
                command.Parameters.AddWithValue("$fileName", Path.GetFileName(sourceFileName));
                command.ExecuteNonQuery();
            }

            using (var command = database.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "PRAGMA user_version = 1;";
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        return new LegacyImportResult(formatVersion, deviceId, importedUtc, destinationPath);
    }

    private static LegacyImportResult PrepareRestoredBackup(string path, string deviceName, string fileName, int format, bool fromSync)
    {
        using var database = OpenDatabase(path, SqliteOpenMode.ReadWrite);
        using var transaction = database.BeginTransaction();
        var id = Guid.NewGuid().ToString("D");
        var now = DateTimeOffset.UtcNow;
        using var cleanup = database.CreateCommand();
        cleanup.Transaction = transaction;
        cleanup.CommandText = "DELETE FROM AppMetadata WHERE [Key] IN ($marker,$date,$sequence);";
        cleanup.Parameters.AddWithValue("$marker", BackupFormatKey);
        cleanup.Parameters.AddWithValue("$date", LanSyncService.LastSuccessfulSyncKey);
        cleanup.Parameters.AddWithValue("$sequence", LanSyncService.ConfirmedLocalSequenceKey);
        var previousOrigin = ReadMetadata(database, "DeviceId", transaction);
        var confirmed = ReadMetadata(database, LanSyncService.ConfirmedLocalSequenceKey, transaction) ?? "0";
        cleanup.ExecuteNonQuery();

        // A restored copy gets its own origin so later edits cannot reuse sequence numbers from the backup.
        if (fromSync)
        {
            cleanup.CommandText = "DELETE FROM AppMetadata WHERE [Key] GLOB $prefix;";
            cleanup.Parameters.AddWithValue("$prefix", LanSyncService.RestoredSequencePrefix + "*");
            cleanup.ExecuteNonQuery();
            SetMetadata(database, transaction, LanSyncService.LastSuccessfulSyncKey, now.ToString("O"));
        }
        else if (!string.IsNullOrWhiteSpace(previousOrigin))
            SetMetadata(database, transaction, LanSyncService.RestoredSequencePrefix + previousOrigin, confirmed);
        SetMetadata(database, transaction, "DeviceId", id);
        SetMetadata(database, transaction, "NextSyncSequence", "1");
        SetMetadata(database, transaction, "ImportedUtc", now.ToString("O"));
        using var register = database.CreateCommand();
        register.Transaction = transaction;
        register.CommandText = """
            INSERT INTO AppDevice(DeviceId,DisplayName,CreatedUtc) VALUES($id,$name,$now);
            INSERT INTO ImportHistory(ImportId,SourceFormatVersion,ImportedUtc,SourceFileName) VALUES($import,$format,$now,$file);
            """;
        register.Parameters.AddWithValue("$id", id);
        register.Parameters.AddWithValue("$name", deviceName);
        register.Parameters.AddWithValue("$now", now.ToString("O"));
        register.Parameters.AddWithValue("$import", Guid.NewGuid().ToString("D"));
        register.Parameters.AddWithValue("$format", format);
        register.Parameters.AddWithValue("$file", Path.GetFileName(fileName));
        register.ExecuteNonQuery();
        transaction.Commit();
        return new(format, id, now, path);
    }

    private static void ValidateColumns(SqliteConnection source, IReadOnlyDictionary<string, string[]> expected)
    {
        var missing = expected.SelectMany(table => table.Value
            .Except(GetTableColumns(source, table.Key), StringComparer.OrdinalIgnoreCase)
            .Select(column => $"{table.Key}.{column}")).ToArray();
        if (missing.Length > 0) throw new InvalidDataException("In der Datei fehlen erwartete Spalten: " + string.Join(", ", missing));
    }

    private static LocalDatabaseStatus ReadStatus(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        database.Open();
        using (var migration = database.CreateCommand())
        {
            migration.CommandText = "CREATE TABLE IF NOT EXISTS SyncInquiryMap (EntityId TEXT PRIMARY KEY NOT NULL, InquiryId INTEGER NOT NULL UNIQUE); UPDATE AppMetadata SET Value='2' WHERE [Key]='LocalSchemaVersion'; INSERT INTO Talks(Nummer,Thema,Gultig) SELECT -1,'Unbekannt',1 WHERE NOT EXISTS(SELECT 1 FROM Talks WHERE Nummer=-1);" + InquiryOptions.Schema + PlanningHistory.Schema;
            migration.ExecuteNonQuery();
        }
        var formatVersion = ReadLegacyFormatVersion(database);
        var deviceId = ReadMetadata(database, "DeviceId");
        var importedUtc = DateTimeOffset.TryParse(ReadMetadata(database, "ImportedUtc"), out var parsed) ? parsed : (DateTimeOffset?)null;
        return new LocalDatabaseStatus(true, formatVersion, deviceId, importedUtc, path)
        { IsDemo = ReadMetadata(database, DemoKey) == "1" };
    }

    private static int ReadLegacyFormatVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT [Wert] FROM [Parameter] WHERE [Name] = $name LIMIT 1;";
        command.Parameters.AddWithValue("$name", "Version");
        var value = command.ExecuteScalar() as string;
        if (!int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var version))
            throw new InvalidDataException("In der SQLite-Datei konnte keine gültige Formatversion gefunden werden.");
        return version;
    }

    private static bool TableExists(SqliteConnection connection, string tableName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND lower(name) = lower($name) LIMIT 1;";
        command.Parameters.AddWithValue("$name", tableName);
        return command.ExecuteScalar() is not null;
    }

    private static HashSet<string> GetTableColumns(SqliteConnection connection, string tableName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info([{tableName}]);";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            columns.Add(reader.GetString(1));
        return columns;
    }

    private static object? ExecuteScalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private static void SetMetadata(SqliteConnection connection, SqliteTransaction transaction, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO AppMetadata([Key], [Value]) VALUES ($key, $value) ON CONFLICT([Key]) DO UPDATE SET [Value]=excluded.[Value];";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private static string? ReadMetadata(SqliteConnection connection, string key, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT [Value] FROM AppMetadata WHERE [Key] = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }
}

public sealed record LegacyImportResult(int FormatVersion, string DeviceId, DateTimeOffset ImportedUtc, string DatabasePath);

public sealed record LocalDatabaseStatus(bool HasDatabase, int? FormatVersion, string? DeviceId, DateTimeOffset? ImportedUtc, string? DatabasePath)
{
    public bool IsDemo { get; init; }
    public static LocalDatabaseStatus NotConfigured { get; } = new(false, null, null, null, null);
}
