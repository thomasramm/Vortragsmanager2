using System.Security.Cryptography;
using System.Text.Json;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class LanSyncService
{
    private const int DatabaseChunkBytes = 256 * 1024;

    private static async Task<SyncEnvelope> ReadEnvelopeAsync(Stream stream, byte[] key, CancellationToken token)
    {
        var bytes = await ReadEncryptedAsync(stream, key, token);
        var envelope = JsonSerializer.Deserialize<SyncEnvelope>(bytes)
            ?? throw new InvalidDataException("Das andere Gerät hat keine gültigen Abgleichdaten gesendet.");
        if (envelope.Error is { Length: > 0 } error) throw new InvalidDataException(error);
        return envelope;
    }

    private async Task<LanSyncResult> SendDatabaseAsync(Stream stream, byte[] key, CancellationToken token, Action? startResponse = null)
    {
        var snapshot = await database.CreateBackupAsync(token);
        try
        {
            var progress = await Task.Run(() => ReadSnapshotProgress(snapshot), token);
            await using var file = new FileStream(snapshot, FileMode.Open, FileAccess.Read, FileShare.Read, DatabaseChunkBytes, useAsync: true);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
            file.Position = 0;
            var header = new SyncEnvelope(ProtocolVersion, progress.DeviceId, progress.DatasetId, [], OpenConflicts: progress.OpenConflicts,
                SupportsDatabaseTransfer: true, DatabaseSize: file.Length, DatabaseHash: hash);
            startResponse?.Invoke();
            await WriteEncryptedAsync(stream, key, JsonSerializer.SerializeToUtf8Bytes(header), token);
            var buffer = new byte[DatabaseChunkBytes];
            int read;
            while ((read = await file.ReadAsync(buffer.AsMemory(), token)) > 0)
                await WriteEncryptedAsync(stream, key, read == buffer.Length ? buffer : buffer[..read], token);

            var receipt = await ReadEnvelopeAsync(stream, key, token);
            if (receipt.Version != ProtocolVersion || !receipt.ConfirmsReceipt || !receipt.SupportsDatabaseTransfer ||
                !Guid.TryParse(receipt.DeviceId, out _) || receipt.DeviceId == progress.DeviceId || receipt.DatasetId != progress.DatasetId)
                throw new InvalidDataException("Das andere Gerät hat die Übernahme nicht gültig bestätigt.");
            await Task.Run(() => RecordConfirmedProgress(database.DatabasePath, progress.DeviceId, progress.Sequences), token);
            return new LanSyncResult(0, 0, 0, receipt.DeviceId, progress.OpenConflicts, receipt.OpenConflicts, DatabaseTransfer.Sent);
        }
        finally { File.Delete(snapshot); }
    }

    private async Task<LanSyncResult> ReceiveDatabaseAsync(Stream stream, byte[] key, SyncEnvelope header, CancellationToken token)
    {
        if (header.Version != ProtocolVersion || !header.SupportsDatabaseTransfer || header.DatabaseSize is not > 0 ||
            header.DatabaseHash is not { Length: 64 } || !header.DatabaseHash.All(Uri.IsHexDigit) ||
            !Guid.TryParse(header.DeviceId, out _) || string.IsNullOrWhiteSpace(header.DatasetId))
            throw new InvalidDataException("Das andere Gerät hat keine gültige Datenbank angekündigt.");
        if (database.HasDatabase)
            throw new InvalidOperationException("Auf diesem Gerät ist zwischenzeitlich eine Datenbank eingerichtet worden.");

        var directory = Path.GetDirectoryName(database.DatabasePath)!;
        Directory.CreateDirectory(directory);
        var snapshot = Path.Combine(directory, $"s-{Guid.NewGuid():N}.sqlite3");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None, DatabaseChunkBytes, useAsync: true))
            {
                var remaining = header.DatabaseSize.Value;
                while (remaining > 0)
                {
                    var bytes = await ReadEncryptedAsync(stream, key, token, (int)Math.Min(DatabaseChunkBytes, remaining));
                    if (bytes.Length == 0) throw new InvalidDataException("Die Datenbank wurde nur teilweise übertragen.");
                    await file.WriteAsync(bytes, token);
                    hash.AppendData(bytes);
                    remaining -= bytes.Length;
                }
            }

            var actualHash = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(actualHash, header.DatabaseHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Die Übertragung der Datenbank konnte nicht geprüft werden.");

            await using var source = File.OpenRead(snapshot);
            var result = await database.ImportSyncBackupAsync(source, header.DatasetId, token);
            // The import kept the snapshot's conflict list intact.
            var receipt = new SyncEnvelope(ProtocolVersion, result.DeviceId, header.DatasetId, [], OpenConflicts: header.OpenConflicts,
                ConfirmsReceipt: true, SupportsDatabaseTransfer: true);
            await WriteEncryptedAsync(stream, key, JsonSerializer.SerializeToUtf8Bytes(receipt), token);
            return new LanSyncResult(0, 0, 0, header.DeviceId, header.OpenConflicts ?? 0, header.OpenConflicts, DatabaseTransfer.Received);
        }
        finally { File.Delete(snapshot); }
    }

    private static SnapshotProgress ReadSnapshotProgress(string path)
    {
        using var connection = Open(path);
        var device = ReadMetadata(connection, "DeviceId") ?? throw new InvalidDataException("Die Gerätedaten fehlen.");
        var dataset = ReadMetadata(connection, "DatasetId") ?? throw new InvalidDataException("Die Datenbankkennung fehlt.");
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM SyncConflict WHERE ResolvedUtc IS NULL;";
        var openConflicts = Convert.ToInt32(command.ExecuteScalar());
        command.CommandText = "SELECT OriginDeviceId,MAX(OriginSequence) FROM SyncChange GROUP BY OriginDeviceId;";
        using var reader = command.ExecuteReader();
        var sequences = new Dictionary<string, long>();
        while (reader.Read()) sequences.Add(reader.GetString(0), reader.GetInt64(1));
        return new(device, dataset, openConflicts, sequences);
    }

    private sealed record SnapshotProgress(string DeviceId, string DatasetId, int OpenConflicts, IReadOnlyDictionary<string, long> Sequences);
}
