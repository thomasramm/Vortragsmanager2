using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

/// <summary>Direct, encrypted peer synchronization. It has no cloud or relay dependency.</summary>
public sealed partial class LanSyncService(LegacyDatabaseImporter database, bool enabled = true) : IAsyncDisposable
{
    internal const int ProtocolVersion = 1;
    public const int DefaultPort = 47636;
    internal const string LastSuccessfulSyncKey = "LastSuccessfulSyncUtc";
    internal const string ConfirmedLocalSequenceKey = "ConfirmedLocalSyncSequence";
    internal const string RestoredSequencePrefix = "RestoredLocalSyncSequence:";
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DatabaseTransferTimeout = TimeSpan.FromMinutes(2);
    private const int MaxMessageBytes = 32 * 1024 * 1024;
    private readonly SemaphoreSlim _serverLock = new(1, 1);
    private readonly SemaphoreSlim _outgoingLock = new(1, 1);
    private TcpListener? _listener;
    private CancellationTokenSource? _serverCancellation;
    private Task? _serverTask;
    private volatile bool _enabled = enabled;

    public async Task SetEnabledAsync(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        if (!enabled) await RunDatabaseMaintenanceAsync(() => Task.CompletedTask);
    }

    private void EnsureEnabled()
    {
        if (!_enabled) throw new InvalidOperationException("Der Geräteabgleich ist in den Programmeinstellungen ausgeschaltet.");
    }

    public bool IsListening => _listener is not null;
    public event EventHandler<LanSyncResult>? IncomingSyncCompleted;
    public event EventHandler<string>? IncomingSyncFailed;

    public async Task<LocalSyncProgress> GetLocalSyncProgressAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return new(false, null, 0);
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT (SELECT Value FROM AppMetadata WHERE [Key]=$last),
                    COUNT(*) FROM SyncChange
                WHERE (OriginDeviceId=(SELECT Value FROM AppMetadata WHERE [Key]='DeviceId')
                    AND OriginSequence>COALESCE((SELECT CAST(Value AS INTEGER) FROM AppMetadata WHERE [Key]=$sequence),0))
                    OR OriginSequence>(SELECT CAST(Value AS INTEGER) FROM AppMetadata WHERE [Key]=$restored || OriginDeviceId);
                """;
            command.Parameters.AddWithValue("$last", LastSuccessfulSyncKey);
            command.Parameters.AddWithValue("$sequence", ConfirmedLocalSequenceKey);
            command.Parameters.AddWithValue("$restored", RestoredSequencePrefix);
            using var reader = command.ExecuteReader();
            reader.Read();
            var last = !reader.IsDBNull(0) && DateTimeOffset.TryParse(reader.GetString(0), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time) ? time : (DateTimeOffset?)null;
            return new LocalSyncProgress(true, last, reader.GetInt64(1));
        }, cancellationToken);
    }

    public static string CreatePairingCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return string.Create(bytes.Length, bytes.ToArray(), (chars, data) =>
        {
            for (var i = 0; i < chars.Length; i++) chars[i] = alphabet[data[i] % alphabet.Length];
        });
    }

    public async Task StartListeningAsync(IPAddress localAddress, string pairingCode, int port = DefaultPort, CancellationToken cancellationToken = default)
    {
        ValidatePairingCode(pairingCode);
        if (!IsPrivateLanAddress(localAddress)) throw new ArgumentException("Der Dienst kann nur an einer privaten lokalen IPv4-Adresse geöffnet werden.", nameof(localAddress));
        await _serverLock.WaitAsync(cancellationToken);
        try
        {
            EnsureEnabled();
            if (_listener is not null) return;
            var listener = new TcpListener(localAddress, port);
            listener.Start();
            _listener = listener;
            _serverCancellation = new CancellationTokenSource();
            _serverTask = AcceptConnectionsAsync(listener, pairingCode, _serverCancellation.Token);
        }
        finally { _serverLock.Release(); }
    }

    public async Task StopListeningAsync()
    {
        await _serverLock.WaitAsync();
        try
        {
            if (_listener is null) return;
            _serverCancellation?.Cancel();
            _listener.Stop();
            _listener = null;
            if (_serverTask is not null)
            {
                try { await _serverTask; }
                catch (OperationCanceledException) { }
                catch (SocketException) { }
            }
            _serverCancellation?.Dispose();
            _serverCancellation = null;
            _serverTask = null;
        }
        finally { _serverLock.Release(); }
    }

    internal async Task RunDatabaseMaintenanceAsync(Func<Task> action)
    {
        await _outgoingLock.WaitAsync();
        try
        {
            await StopListeningAsync();
            await action();
        }
        finally { _outgoingLock.Release(); }
    }

    public async Task<LanSyncResult> ConnectAndSyncAsync(string host, string pairingCode, int port = DefaultPort, CancellationToken cancellationToken = default)
    {
        await _outgoingLock.WaitAsync(cancellationToken);
        try
        {
            EnsureEnabled();
            return await ConnectAsync(host, pairingCode, port, cancellationToken);
        }
        finally { _outgoingLock.Release(); }
    }

    private async Task<LanSyncResult> ConnectAsync(string host, string pairingCode, int port, CancellationToken cancellationToken)
    {
        ValidatePairingCode(pairingCode);
        if (!IPAddress.TryParse(host.Trim(), out var remoteAddress) || !IsPrivateLanAddress(remoteAddress))
            throw new ArgumentException("Gib eine private lokale IPv4-Adresse des anderen Geräts ein (10.x.x.x, 172.16–31.x.x oder 192.168.x.x).", nameof(host));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectionTimeout);
        var token = timeout.Token;
        var status = await database.GetStatusAsync(token);

        using var client = await OpenConnectionAsync(remoteAddress, port, token);
        await using var stream = client.GetStream();
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(pairingCode.Trim().ToUpperInvariant()));
        var sessionKey = await ClientHandshakeAsync(stream, key, token);
        if (!status.HasDatabase) timeout.CancelAfter(DatabaseTransferTimeout);
        var outgoing = status.DatabasePath is { } path
            ? await Task.Run(() => ReadChanges(path, token), token)
            : new SyncEnvelope(ProtocolVersion, "", "", [], WantsDatabase: true);
        var request = outgoing with { ConfirmsReceipt = true, SupportsDatabaseTransfer = true };
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(request);
        var deferred = requestBytes.Length > MaxMessageBytes;
        if (deferred)
            requestBytes = JsonSerializer.SerializeToUtf8Bytes(request with { Changes = [], ChangesDeferred = true });
        await WriteEncryptedAsync(stream, sessionKey, requestBytes, token);
        var remote = await ReadEnvelopeAsync(stream, sessionKey, token);
        if (remote.WantsDatabase && remote.SupportsDatabaseTransfer && status.HasDatabase)
        {
            timeout.CancelAfter(DatabaseTransferTimeout);
            return await SendDatabaseAsync(stream, sessionKey, token);
        }
        if (remote.DatabaseSize.HasValue && !status.HasDatabase)
            return await ReceiveDatabaseAsync(stream, sessionKey, remote, token);
        if (remote.WantsDatabase || remote.DatabaseSize.HasValue)
            throw new InvalidDataException("Das andere Gerät hat einen unerwarteten Übertragungsmodus angekündigt.");
        if (status.DatabasePath is null)
            throw new InvalidDataException("Für die Übernahme auf ein leeres Gerät wird die aktualisierte App auf beiden Geräten benötigt.");
        if (deferred) throw new InvalidDataException("Der Änderungsverlauf ist zu groß.");
        var applied = await Task.Run(() => ApplyChanges(status.DatabasePath, remote, token), token);
        if (remote.ConfirmsReceipt) await WriteEncryptedAsync(stream, sessionKey, new byte[] { 1 }, token);
        await Task.Run(() => RecordSyncCompletion(status.DatabasePath, outgoing, changesConfirmed: true), token);
        return new LanSyncResult(remote.Changes.Count, applied.Applied, applied.Conflicts, remote.DeviceId,
            applied.OpenConflicts, remote.OpenConflicts);
    }

    private static void RecordSyncCompletion(string path, SyncEnvelope sent, bool changesConfirmed) =>
        RecordConfirmedProgress(path, sent.DeviceId, changesConfirmed
            ? sent.Changes.GroupBy(change => change.OriginDeviceId).ToDictionary(group => group.Key, group => group.Max(change => change.OriginSequence))
            : new Dictionary<string, long>());

    private static void RecordConfirmedProgress(string path, string deviceId, IReadOnlyDictionary<string, long> confirmed)
    {
        var through = confirmed.GetValueOrDefault(deviceId);
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AppMetadata([Key],Value)
            SELECT $last,$time WHERE (SELECT Value FROM AppMetadata WHERE [Key]='DeviceId')=$device
            ON CONFLICT([Key]) DO UPDATE SET Value=MAX(AppMetadata.Value,excluded.Value);
            INSERT INTO AppMetadata([Key],Value)
            SELECT $sequence,CAST($through AS TEXT) WHERE (SELECT Value FROM AppMetadata WHERE [Key]='DeviceId')=$device
            ON CONFLICT([Key]) DO UPDATE SET Value=CAST(MAX(CAST(AppMetadata.Value AS INTEGER),CAST(excluded.Value AS INTEGER)) AS TEXT);
            """;
        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$last", LastSuccessfulSyncKey);
        command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$sequence", ConfirmedLocalSequenceKey);
        command.Parameters.AddWithValue("$through", through);
        command.Parameters.AddWithValue("$device", deviceId);
        command.ExecuteNonQuery();
        if (confirmed.Count > 0)
        {
            using var restored = connection.CreateCommand();
            restored.Transaction = transaction;
            restored.CommandText = """
                UPDATE AppMetadata SET Value=CAST(MAX(CAST(Value AS INTEGER),$through) AS TEXT)
                WHERE [Key]=$key AND (SELECT Value FROM AppMetadata WHERE [Key]='DeviceId')=$device;
                """;
            restored.Parameters.AddWithValue("$device", deviceId);
            var originKey = restored.Parameters.AddWithValue("$key", "");
            var lastSequence = restored.Parameters.AddWithValue("$through", 0L);
            foreach (var origin in confirmed.Where(item => item.Key != deviceId))
            {
                originKey.Value = RestoredSequencePrefix + origin.Key;
                lastSequence.Value = origin.Value;
                restored.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    private static async Task<TcpClient> OpenConnectionAsync(IPAddress address, int port, CancellationToken token)
    {
        // iOS may reject the first socket while the local network prompt is still visible.
        // Only retry connection setup, before any sync data is sent.
        for (var attempt = 0; ; attempt++)
        {
            var client = new TcpClient(address.AddressFamily);
            try
            {
                await client.ConnectAsync(address, port, token);
                return client;
            }
            catch (SocketException error) when (OperatingSystem.IsIOS() &&
                error.SocketErrorCode is SocketError.HostUnreachable or SocketError.NetworkUnreachable)
            {
                client.Dispose();
                if (attempt >= 3)
                    throw new InvalidOperationException(
                        $"Das Gerät unter {address} ist nicht erreichbar. Prüfe, ob beide Geräte im selben WLAN sind und sich gegenseitig erreichen dürfen. " +
                        "Prüfe unter Einstellungen → Datenschutz & Sicherheit → Lokales Netzwerk, ob der Vortragsmanager Zugriff hat.", error);
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    private async Task AcceptConnectionsAsync(TcpListener listener, string pairingCode, CancellationToken cancellationToken)
    {
        var sessions = new List<Task>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                sessions.RemoveAll(session => session.IsCompletedSuccessfully);
                sessions.Add(HandleClientAsync(client, pairingCode, cancellationToken));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(sessions); }
    }

    private async Task HandleClientAsync(TcpClient client, string pairingCode, CancellationToken cancellationToken)
    {
        using (client)
        {
            await using var stream = client.GetStream();
            byte[]? sessionKey = null;
            var responseStarted = false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectionTimeout);
            var token = timeout.Token;
            try
            {
                var key = SHA256.HashData(Encoding.UTF8.GetBytes(pairingCode.Trim().ToUpperInvariant()));
                sessionKey = await ServerHandshakeAsync(stream, key, token);
                var request = await ReadEnvelopeAsync(stream, sessionKey, token);
                var status = await database.GetStatusAsync(token);
                if (request.WantsDatabase || status.DatabasePath is null)
                {
                    if (request.WantsDatabase && status.DatabasePath is null)
                        throw new InvalidDataException("Auf beiden Geräten fehlt eine Datenbank. Importiere zuerst auf einem Gerät deine Daten.");
                    if (!request.SupportsDatabaseTransfer)
                        throw new InvalidDataException("Für die Übernahme auf ein leeres Gerät wird die aktualisierte App auf beiden Geräten benötigt.");

                    timeout.CancelAfter(DatabaseTransferTimeout);
                    if (request.WantsDatabase)
                    {
                        IncomingSyncCompleted?.Invoke(this, await SendDatabaseAsync(stream, sessionKey, token, () => responseStarted = true));
                    }
                    else
                    {
                        var want = new SyncEnvelope(ProtocolVersion, "", "", [], SupportsDatabaseTransfer: true, WantsDatabase: true);
                        await WriteEncryptedAsync(stream, sessionKey, JsonSerializer.SerializeToUtf8Bytes(want), token);
                        // The next response is the receipt or an error after the transfer header.
                        var snapshot = await ReadEnvelopeAsync(stream, sessionKey, token);
                        var result = await ReceiveDatabaseAsync(stream, sessionKey, snapshot, token);
                        responseStarted = true;
                        IncomingSyncCompleted?.Invoke(this, result);
                    }
                    return;
                }
                if (request.ChangesDeferred) throw new InvalidDataException("Der Änderungsverlauf ist zu groß.");

                var applied = await Task.Run(() => ApplyChanges(status.DatabasePath, request, token), token);
                var changes = await Task.Run(() => ReadChanges(status.DatabasePath, token), token);
                var response = changes with { OpenConflicts = applied.OpenConflicts, ConfirmsReceipt = request.ConfirmsReceipt, SupportsDatabaseTransfer = request.SupportsDatabaseTransfer };
                var responseBytes = JsonSerializer.SerializeToUtf8Bytes(response);
                if (responseBytes.Length > MaxMessageBytes) throw new InvalidDataException("Der Synchronisationsdatensatz ist zu groß.");
                responseStarted = true;
                await WriteEncryptedAsync(stream, sessionKey, responseBytes, token);
                if (request.ConfirmsReceipt)
                {
                    var receipt = await ReadEncryptedAsync(stream, sessionKey, token);
                    if (receipt is not [1]) throw new InvalidDataException("Das andere Gerät hat den Empfang nicht gültig bestätigt.");
                }
                await Task.Run(() => RecordSyncCompletion(status.DatabasePath, changes, request.ConfirmsReceipt), token);
                IncomingSyncCompleted?.Invoke(this, new LanSyncResult(request.Changes.Count, applied.Applied,
                    applied.Conflicts, request.DeviceId, applied.OpenConflicts));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception exception) when (exception is IOException or SocketException or CryptographicException or JsonException
                or SqliteException or InvalidOperationException or OperationCanceledException or KeyNotFoundException or InvalidDataException)
            {
                if (sessionKey is null) return;
                var message = exception is OperationCanceledException ? "Das andere Gerät hat nicht rechtzeitig geantwortet."
                    : exception is JsonException or KeyNotFoundException ? "Das andere Gerät hat ungültige Abgleichdaten gesendet."
                    : exception.Message;
                if (!responseStarted && !token.IsCancellationRequested)
                {
                    var error = exception is InvalidDataException ? message : "Das bereitstellende Gerät konnte die Abgleichdaten nicht verarbeiten.";
                    try
                    {
                        var response = new SyncEnvelope(ProtocolVersion, "", "", [], Error: error);
                        await WriteEncryptedAsync(stream, sessionKey, JsonSerializer.SerializeToUtf8Bytes(response), token);
                    }
                    catch (Exception sendError) when (sendError is IOException or SocketException or OperationCanceledException) { }
                }
                IncomingSyncFailed?.Invoke(this, message);
            }
        }
    }

    private static async Task<byte[]> ClientHandshakeAsync(Stream stream, byte[] key, CancellationToken token)
    {
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        await stream.WriteAsync("VMS1"u8.ToArray(), token);
        await stream.WriteAsync(clientNonce, token);
        var serverNonce = new byte[32];
        await ReadExactlyAsync(stream, serverNonce, token);
        var proof = new byte[32];
        await ReadExactlyAsync(stream, proof, token);
        var expected = Hmac(key, Combine("server", clientNonce, serverNonce));
        if (!CryptographicOperations.FixedTimeEquals(proof, expected)) throw new CryptographicException("Der Verbindungscode stimmt nicht überein.");
        await stream.WriteAsync(Hmac(key, Combine("client", clientNonce, serverNonce)), token);
        return DeriveSessionKey(key, clientNonce, serverNonce);
    }

    private static async Task<byte[]> ServerHandshakeAsync(Stream stream, byte[] key, CancellationToken token)
    {
        var magic = new byte[4];
        await ReadExactlyAsync(stream, magic, token);
        if (!magic.AsSpan().SequenceEqual("VMS1"u8)) throw new InvalidDataException("Unbekanntes Synchronisationsprotokoll.");
        var clientNonce = new byte[32];
        await ReadExactlyAsync(stream, clientNonce, token);
        var serverNonce = RandomNumberGenerator.GetBytes(32);
        await stream.WriteAsync(serverNonce, token);
        await stream.WriteAsync(Hmac(key, Combine("server", clientNonce, serverNonce)), token);
        var proof = new byte[32];
        await ReadExactlyAsync(stream, proof, token);
        var expected = Hmac(key, Combine("client", clientNonce, serverNonce));
        if (!CryptographicOperations.FixedTimeEquals(proof, expected)) throw new CryptographicException("Der Verbindungscode stimmt nicht überein.");
        return DeriveSessionKey(key, clientNonce, serverNonce);
    }

    private static async Task WriteEncryptedAsync(Stream stream, byte[] key, byte[] plaintext, CancellationToken token)
    {
        if (plaintext.Length > MaxMessageBytes) throw new InvalidDataException("Der Synchronisationsdatensatz ist zu groß.");
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, tagSizeInBytes: 16)) aes.Encrypt(nonce, plaintext, ciphertext, tag);
        var length = BitConverter.GetBytes(ciphertext.Length);
        if (BitConverter.IsLittleEndian) Array.Reverse(length);
        await stream.WriteAsync(length, token);
        await stream.WriteAsync(nonce, token);
        await stream.WriteAsync(ciphertext, token);
        await stream.WriteAsync(tag, token);
        await stream.FlushAsync(token);
    }

    private static async Task<byte[]> ReadEncryptedAsync(Stream stream, byte[] key, CancellationToken token, int maximumLength = MaxMessageBytes)
    {
        var lengthBytes = new byte[4];
        await ReadExactlyAsync(stream, lengthBytes, token);
        if (BitConverter.IsLittleEndian) Array.Reverse(lengthBytes);
        var length = BitConverter.ToInt32(lengthBytes);
        if (length < 0 || length > maximumLength) throw new InvalidDataException("Der Synchronisationsdatensatz ist zu groß.");
        var nonce = new byte[12]; var ciphertext = new byte[length]; var tag = new byte[16];
        await ReadExactlyAsync(stream, nonce, token);
        await ReadExactlyAsync(stream, ciphertext, token);
        await ReadExactlyAsync(stream, tag, token);
        var plaintext = new byte[length];
        using (var aes = new AesGcm(key, tagSizeInBytes: 16)) aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], token);
            if (read == 0) throw new EndOfStreamException("Die Netzwerkverbindung wurde unterbrochen.");
            offset += read;
        }
    }

    private static byte[] DeriveSessionKey(byte[] key, byte[] clientNonce, byte[] serverNonce) => Hmac(key, Combine("Vortragsmanager LAN Sync v1", clientNonce, serverNonce));
    private static byte[] Hmac(byte[] key, byte[] bytes) => HMACSHA256.HashData(key, bytes);
    private static byte[] Combine(string label, byte[] first, byte[] second)
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        var result = new byte[labelBytes.Length + first.Length + second.Length];
        labelBytes.CopyTo(result, 0); first.CopyTo(result, labelBytes.Length); second.CopyTo(result, labelBytes.Length + first.Length);
        return result;
    }

    private static void ValidatePairingCode(string pairingCode)
    {
        if (string.IsNullOrWhiteSpace(pairingCode) || pairingCode.Trim().Length < 12)
            throw new ArgumentException("Der Verbindungscode muss mindestens 12 Zeichen lang sein.", nameof(pairingCode));
    }

    public static bool IsPrivateLanAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    private static SyncEnvelope ReadChanges(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var connection = Open(path);
        var deviceId = ReadMetadata(connection, "DeviceId") ?? throw new InvalidDataException("Die Gerätedaten fehlen.");
        var datasetId = ReadMetadata(connection, "DatasetId") ?? throw new InvalidDataException("Die Datenbankkennung fehlt.");
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ChangeId,OriginDeviceId,OriginSequence,EntityType,EntityId,Operation,PayloadJson,CreatedUtc FROM SyncChange ORDER BY OriginDeviceId,OriginSequence;";
        using var reader = command.ExecuteReader();
        var changes = new List<SyncWireChange>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            changes.Add(new SyncWireChange(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7)));
        }
        return new SyncEnvelope(ProtocolVersion, deviceId, datasetId, changes);
    }

    private static IEnumerable<SyncWireChange> OrderIncomingChanges(IEnumerable<SyncWireChange> changes)
    {
        var sorted = changes.OrderBy(Priority).ThenBy(change => change.OriginDeviceId, StringComparer.Ordinal)
            .ThenBy(change => change.OriginSequence);
        foreach (var group in sorted.GroupBy(Priority))
        {
            var pending = group.ToList();
            var planningIds = pending.Where(change => change.EntityType == PlanningHistory.EntityType)
                .Select(change => change.EntityId).ToHashSet(StringComparer.Ordinal);
            var dependencies = new Dictionary<SyncWireChange, HashSet<string>>();
            foreach (var change in pending.Where(change => change.EntityType == PlanningHistory.EntityType))
            {
                if (change.PayloadJson is null || change.PayloadJson.Length > 1024 * 1024)
                    throw new InvalidDataException("Der Änderungsinhalt ist ungültig oder zu groß.");
                try
                {
                    using var document = JsonDocument.Parse(change.PayloadJson);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Der Änderungsinhalt ist ungültig.");
                    var required = new HashSet<string>(StringComparer.Ordinal);
                    if (root.TryGetProperty("DependsOn", out var parents) && parents.ValueKind == JsonValueKind.Array)
                        foreach (var parent in parents.EnumerateArray())
                            if (parent.ValueKind == JsonValueKind.String && parent.GetString() is { } parentId && planningIds.Contains(parentId))
                                required.Add(parentId);
                    if (root.TryGetProperty("RevertsId", out var original) && original.ValueKind == JsonValueKind.String
                        && original.GetString() is { } originalId && planningIds.Contains(originalId))
                        required.Add(originalId);
                    if (required.Count > 0) dependencies[change] = required;
                }
                catch (JsonException exception) { throw new InvalidDataException("Die Planungsänderung enthält ungültige JSON-Daten.", exception); }
            }

            while (pending.Count > 0)
            {
                var postponed = new List<SyncWireChange>();
                var heldOrigins = new HashSet<string>(StringComparer.Ordinal);
                foreach (var change in pending)
                {
                    if (heldOrigins.Contains(change.OriginDeviceId)
                        || dependencies.TryGetValue(change, out var required) && required.Overlaps(planningIds))
                    {
                        postponed.Add(change);
                        heldOrigins.Add(change.OriginDeviceId);
                        continue;
                    }
                    if (change.EntityType == PlanningHistory.EntityType) planningIds.Remove(change.EntityId);
                    yield return change;
                }
                if (postponed.Count == pending.Count)
                    throw new InvalidDataException("Die Planungsänderungen enthalten einen ungültigen Abhängigkeitszyklus.");
                pending = postponed;
            }
        }

        static int Priority(SyncWireChange change) => change.EntityType switch
        {
            "Congregation" when change.Operation == "Upsert" => 0,
            "Inquiry" or "InquiryWithOptions" => 1,
            "Resolution" => 3,
            _ => 2
        };
    }

    private static SyncApplyResult ApplyChanges(string path, SyncEnvelope envelope, CancellationToken token)
    {
        if (envelope.Version != ProtocolVersion || envelope.Changes.Count > 100_000) throw new InvalidDataException("Die andere Installation verwendet ein inkompatibles Synchronisationsformat.");
        using var connection = Open(path);
        var localDatasetId = ReadMetadata(connection, "DatasetId");
        if (!string.Equals(localDatasetId, envelope.DatasetId, StringComparison.Ordinal))
            throw new InvalidDataException("Die Geräte verwenden nicht dieselbe Ausgangsdatenbank. Importiere auf beiden Geräten dieselbe SQLite-Datei, bevor du sie abgleichst.");
        using var transaction = connection.BeginTransaction();
        var applied = 0; var conflicts = 0;
        foreach (var change in OrderIncomingChanges(envelope.Changes))
        {
            token.ThrowIfCancellationRequested();
            if (change.OriginSequence < 1 || change.OriginDeviceId.Length > 80 || change.EntityId.Length > 80)
                throw new InvalidDataException("Die andere Installation hat einen ungültigen Änderungsdatensatz gesendet.");
            using (var exists = connection.CreateCommand())
            {
                exists.Transaction = transaction;
                exists.CommandText = "SELECT 1 FROM SyncChange WHERE OriginDeviceId=$device AND OriginSequence=$sequence;";
                exists.Parameters.AddWithValue("$device", change.OriginDeviceId); exists.Parameters.AddWithValue("$sequence", change.OriginSequence);
                if (exists.ExecuteScalar() is not null) continue;
            }
            var supportedType = change.EntityType is "Invitation" or "ScheduleWeek" or "Outside" or "Abwesenheit" or "Speaker" or "Activity" or "Inquiry" or "InquiryResponse" or "InquiryWithOptions" or "InquiryOptionResponse" or "Resolution" or "Congregation" or "OwnCongregation" or "RosterSpeaker" or "RosterPhoto"
                or MeetingDutyService.PersonEntity or MeetingDutyService.WeekEntity or PlanningHistory.EntityType;
            var supportedOperation = change.Operation == "Upsert" || ((change.EntityType is "Abwesenheit" or "Outside" or "RosterSpeaker" or "Congregation" or MeetingDutyService.PersonEntity) && change.Operation == "Delete");
            if (!supportedType || !supportedOperation)
                throw new InvalidDataException($"Der Änderungsdatensatz '{change.EntityType}/{change.Operation}' wird nicht unterstützt.");
            if (change.PayloadJson is null || change.PayloadJson.Length > 1024 * 1024) throw new InvalidDataException("Der Änderungsinhalt ist ungültig oder zu groß.");

            string? conflict = null;
            try
            {
                using var payload = JsonDocument.Parse(change.PayloadJson);
                conflict = change.EntityType switch
                {
                    PlanningHistory.EntityType => PlanningHistory.ApplyIncoming(connection, transaction, payload.RootElement, change),
                    "Invitation" => ApplyInvitation(connection, transaction, payload.RootElement, change),
                    "ScheduleWeek" => ApplyScheduleWeek(connection, transaction, payload.RootElement),
                    "Outside" => ApplyOutside(connection, transaction, payload.RootElement, change),
                    "Abwesenheit" => ApplyAbsence(connection, transaction, payload.RootElement, change),
                    "Speaker" => ApplySpeaker(connection, transaction, payload.RootElement, change),
                    "Congregation" or "OwnCongregation" or "RosterSpeaker" or "RosterPhoto" => ManagementService.ApplyRosterChange(connection, transaction, payload.RootElement, change),
                    MeetingDutyService.PersonEntity or MeetingDutyService.WeekEntity => ApplyMeetingDuty(connection, transaction, payload.RootElement, change),
                    "Activity" => ApplyActivityEvent(connection, transaction, payload.RootElement, change),
                    "Inquiry" or "InquiryWithOptions" => ApplyInquiry(connection, transaction, payload.RootElement, change),
                    "InquiryResponse" or "InquiryOptionResponse" => ApplyInquiryResponse(connection, transaction, payload.RootElement, change),
                    _ => ApplyIncomingResolution(connection, transaction, payload.RootElement)
                };
                if (conflict is not null) conflicts++;
                else applied++;
            }
            catch (JsonException exception) { throw new InvalidDataException("Der Änderungsinhalt enthält ungültige JSON-Daten.", exception); }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO SyncChange(ChangeId,OriginDeviceId,OriginSequence,EntityType,EntityId,Operation,PayloadJson,CreatedUtc) VALUES($id,$origin,$sequence,$type,$entity,$operation,$payload,$created);";
                insert.Parameters.AddWithValue("$id", change.ChangeId); insert.Parameters.AddWithValue("$origin", change.OriginDeviceId); insert.Parameters.AddWithValue("$sequence", change.OriginSequence);
                insert.Parameters.AddWithValue("$type", change.EntityType); insert.Parameters.AddWithValue("$entity", change.EntityId); insert.Parameters.AddWithValue("$payload", change.PayloadJson); insert.Parameters.AddWithValue("$created", change.CreatedUtc);
                insert.Parameters.AddWithValue("$operation", change.Operation);
                insert.ExecuteNonQuery();
            }
            if (conflict is not null)
            {
                using var saveConflict = connection.CreateCommand();
                saveConflict.Transaction = transaction;
                saveConflict.CommandText = "INSERT INTO SyncConflict(ConflictId,EntityType,EntityId,LocalPayloadJson,RemotePayloadJson,DetectedUtc) VALUES($id,$type,$entity,$local,$remote,$utc);";
                saveConflict.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D")); saveConflict.Parameters.AddWithValue("$type", change.EntityType); saveConflict.Parameters.AddWithValue("$entity", change.EntityId);
                saveConflict.Parameters.AddWithValue("$local", conflict); saveConflict.Parameters.AddWithValue("$remote", change.PayloadJson); saveConflict.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
                saveConflict.ExecuteNonQuery();
            }
        }
        ManagementService.ReconcileRemovedSpeakers(connection, transaction);
        ManagementService.ReconcileRemovedCongregations(connection, transaction);
        using (var peer = connection.CreateCommand())
        {
            peer.Transaction = transaction;
            peer.CommandText = "INSERT INTO AppDevice(DeviceId,DisplayName,CreatedUtc) VALUES($id,$name,$utc) ON CONFLICT(DeviceId) DO UPDATE SET DisplayName=excluded.DisplayName;";
            peer.Parameters.AddWithValue("$id", envelope.DeviceId); peer.Parameters.AddWithValue("$name", "Synchronisiertes Gerät"); peer.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O")); peer.ExecuteNonQuery();
        }
        int openConflicts;
        using (var pending = connection.CreateCommand())
        {
            pending.Transaction = transaction;
            pending.CommandText = "SELECT COUNT(*) FROM SyncConflict WHERE ResolvedUtc IS NULL;";
            openConflicts = Convert.ToInt32(pending.ExecuteScalar());
        }
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return new SyncApplyResult(applied, conflicts, openConflicts);
    }

    private static string? ApplyMeetingDuty(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, SyncWireChange change)
    {
        MeetingDutyService.ApplySync(connection, transaction, payload, change);
        return null;
    }

    private static string? ApplyInvitation(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, SyncWireChange change)
    {
        var week = payload.GetProperty("Week").GetInt32(); var speaker = payload.GetProperty("SpeakerId").GetInt32();
        var talk = payload.GetProperty("TalkId").GetInt32(); var congregation = payload.GetProperty("CongregationId").GetInt32();
        if (payload.TryGetProperty("Deleted", out var deleted) && deleted.GetBoolean())
        {
            var current = QueryOne(connection, transaction, "SELECT IdAltester,IdVortrag,IdConregation,Status FROM Invitation WHERE Datum=$week LIMIT 1;", week);
            if (current is null) return null;
            if (current.Value.Speaker != speaker || current.Value.Talk != talk || current.Value.Congregation != congregation || current.Value.Status != 1)
                return JsonSerializer.Serialize(new { ExistingInvitation = current.Value });
            using (var remove = connection.CreateCommand())
            {
                remove.Transaction = transaction; remove.CommandText = "DELETE FROM Invitation WHERE Datum=$week AND IdAltester=$speaker AND IdVortrag=$talk AND Status=1;";
                remove.Parameters.AddWithValue("$week", week); remove.Parameters.AddWithValue("$speaker", speaker); remove.Parameters.AddWithValue("$talk", talk); remove.ExecuteNonQuery();
            }
            using (var cancel = connection.CreateCommand())
            {
                cancel.Transaction = transaction; cancel.CommandText = "INSERT INTO Cancelation(Datum,IdSpeaker,IdLastStatus) VALUES($week,$speaker,1);";
                cancel.Parameters.AddWithValue("$week", week); cancel.Parameters.AddWithValue("$speaker", speaker); cancel.ExecuteNonQuery();
            }
            ApplyActivity(connection, transaction, payload, week, congregation, speaker, talk, ReadActivityType(payload, 11), change.CreatedUtc);
            return null;
        }
        var planConflict = QueryOne(connection, transaction, "SELECT IdAltester,IdVortrag,IdConregation,Status FROM Invitation WHERE Datum=$week LIMIT 1;", week);
        if (planConflict is not null)
        {
            if (planConflict.Value.Speaker == speaker && planConflict.Value.Talk == talk && planConflict.Value.Congregation == congregation && planConflict.Value.Status == 1)
            {
                if (payload.TryGetProperty("ReminderSent", out var reminderSent) && reminderSent.ValueKind == JsonValueKind.True)
                {
                    using var reminder = connection.CreateCommand(); reminder.Transaction = transaction;
                    reminder.CommandText = "UPDATE Invitation SET ErinnerungsmailGesendet=1 WHERE Datum=$week AND IdAltester=$speaker AND IdVortrag=$talk AND Status=1;";
                    reminder.Parameters.AddWithValue("$week", week); reminder.Parameters.AddWithValue("$speaker", speaker); reminder.Parameters.AddWithValue("$talk", talk); reminder.ExecuteNonQuery();
                    ApplyActivity(connection, transaction, payload, week, congregation, speaker, talk, 9, change.CreatedUtc);
                }
                return null;
            }
            return JsonSerializer.Serialize(new { ExistingInvitation = planConflict.Value });
        }
        if (Scalar(connection, transaction, "SELECT 1 FROM Events WHERE Datum=$week LIMIT 1;", week) is not null)
            return JsonSerializer.Serialize(new { ExistingEvent = week });
        if (Scalar(connection, transaction, "SELECT 1 FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker LIMIT 1;", week, speaker) is not null)
            return JsonSerializer.Serialize(new { ExistingOutsideBooking = speaker });
        if (Scalar(connection, transaction, "SELECT 1 FROM Abwesenheiten WHERE Datum=$week AND PersonId=$speaker LIMIT 1;", week, speaker) is not null)
            return JsonSerializer.Serialize(new { SpeakerAbsent = speaker });

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Invitation(IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet) VALUES($speaker,$talk,$congregation,$week,1,$created,'',0);";
            insert.Parameters.AddWithValue("$speaker", speaker); insert.Parameters.AddWithValue("$talk", talk); insert.Parameters.AddWithValue("$congregation", congregation); insert.Parameters.AddWithValue("$week", week); insert.Parameters.AddWithValue("$created", change.CreatedUtc); insert.ExecuteNonQuery();
        }
        ApplyActivity(connection, transaction, payload, week, congregation, speaker, talk, ReadActivityType(payload, 8), change.CreatedUtc);
        return null;
    }

    private static int ReadActivityType(JsonElement payload, int fallback)
    {
        return payload.TryGetProperty("Activity", out var activity)
            && activity.TryGetProperty("Type", out var type)
            && type.TryGetInt32(out var value) ? value : fallback;
    }

    private static string? ApplyScheduleWeek(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload)
    {
        var localState = SyncConflictService.CaptureCurrentState(connection, transaction, "ScheduleWeek", payload, payload);
        var local = System.Text.Json.Nodes.JsonNode.Parse(localState);
        var remote = System.Text.Json.Nodes.JsonNode.Parse(payload.GetRawText());
        if (System.Text.Json.Nodes.JsonNode.DeepEquals(local, remote)) return null;
        using var localDocument = JsonDocument.Parse(localState);
        var localRoot = localDocument.RootElement;
        var sameOtherEntries = System.Text.Json.Nodes.JsonNode.DeepEquals(local?["Invitations"], remote?["Invitations"])
            && System.Text.Json.Nodes.JsonNode.DeepEquals(local?["Outsides"], remote?["Outsides"])
            && System.Text.Json.Nodes.JsonNode.DeepEquals(local?["Absences"], remote?["Absences"]);
        var localHasEvents = localRoot.GetProperty("Events").GetArrayLength() > 0;
        if (sameOtherEntries && !localHasEvents)
        {
            SyncConflictService.ApplyState(connection, transaction, "ScheduleWeek", payload.GetRawText());
            return null;
        }
        return localState;
    }

    private static string? ApplyOutside(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, SyncWireChange change)
    {
        var week = payload.GetProperty("Week").GetInt32(); var speaker = payload.GetProperty("SpeakerId").GetInt32();
        var congregation = payload.GetProperty("CongregationId").GetInt32(); var talk = payload.GetProperty("TalkId").GetInt32();
        if (change.Operation == "Delete")
        {
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker AND IdConregation=$congregation AND COALESCE(IdTalk,-1)=$talk;";
            delete.Parameters.AddWithValue("$week", week); delete.Parameters.AddWithValue("$speaker", speaker); delete.Parameters.AddWithValue("$congregation", congregation); delete.Parameters.AddWithValue("$talk", talk);
            delete.ExecuteNonQuery();
            return null;
        }
        using (var existing = connection.CreateCommand())
        {
            existing.Transaction = transaction; existing.CommandText = "SELECT IdConregation,IdTalk,Reason FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker LIMIT 1;";
            existing.Parameters.AddWithValue("$week", week); existing.Parameters.AddWithValue("$speaker", speaker);
            using var reader = existing.ExecuteReader();
            if (reader.Read())
                return reader.GetInt32(0) == congregation && reader.GetInt32(1) == talk && reader.GetInt32(2) == 0 ? null : JsonSerializer.Serialize(new { ExistingOutside = new { Congregation = reader.GetInt32(0), Talk = reader.GetInt32(1), Reason = reader.GetInt32(2) } });
        }
        if (Scalar(connection, transaction, "SELECT 1 FROM Invitation WHERE Datum=$week AND IdAltester=$speaker AND Status=1 LIMIT 1;", week, speaker) is not null)
            return JsonSerializer.Serialize(new { ExistingInvitation = speaker });
        if (Scalar(connection, transaction, "SELECT 1 FROM Abwesenheiten WHERE Datum=$week AND PersonId=$speaker LIMIT 1;", week, speaker) is not null)
            return JsonSerializer.Serialize(new { SpeakerAbsent = speaker });
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction; insert.CommandText = "INSERT INTO Outside(IdSpeaker,IdConregation,Datum,Reason,IdTalk) VALUES($speaker,$congregation,$week,0,$talk);";
            insert.Parameters.AddWithValue("$speaker", speaker); insert.Parameters.AddWithValue("$congregation", congregation); insert.Parameters.AddWithValue("$week", week); insert.Parameters.AddWithValue("$talk", talk); insert.ExecuteNonQuery();
        }
        var activityType = payload.TryGetProperty("Activity", out var activity) && activity.TryGetProperty("Type", out var type) ? type.GetInt32() : 3;
        ApplyActivity(connection, transaction, payload, week, congregation, speaker, talk, activityType, change.CreatedUtc);
        return null;
    }

    private static string? ApplyAbsence(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, SyncWireChange change)
    {
        var speaker = payload.GetProperty("SpeakerId").GetInt32();
        var week = payload.GetProperty("Week").GetInt32();
        var exists = Scalar(connection, transaction, "SELECT 1 FROM Abwesenheiten WHERE PersonId=$speaker AND Datum=$week LIMIT 1;", week, speaker) is not null;
        if (change.Operation == "Delete")
        {
            if (!exists) return null;
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction; delete.CommandText = "DELETE FROM Abwesenheiten WHERE PersonId=$speaker AND Datum=$week;";
            delete.Parameters.AddWithValue("$speaker", speaker); delete.Parameters.AddWithValue("$week", week); delete.ExecuteNonQuery();
            var congregation = NullableInt(Scalar(connection, transaction, "SELECT IdConregation FROM Speaker WHERE Id=$speaker LIMIT 1;", week, speaker));
            ApplyActivity(connection, transaction, payload, week, congregation, speaker, null, 10, change.CreatedUtc);
            return null;
        }
        if (!payload.GetProperty("Absent").GetBoolean()) throw new InvalidDataException("Der Abwesenheitsdatensatz widerspricht der Änderungsart.");
        if (exists) return null;
        if (Scalar(connection, transaction, "SELECT 1 FROM Invitation WHERE IdAltester=$speaker AND Datum=$week AND Status=1 UNION ALL SELECT 1 FROM Outside WHERE IdSpeaker=$speaker AND Datum=$week LIMIT 1;", week, speaker) is not null)
            return JsonSerializer.Serialize(new { ExistingBooking = new { Speaker = speaker, Week = week } });
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction; insert.CommandText = "INSERT INTO Abwesenheiten(PersonId,Datum) VALUES($speaker,$week);";
            insert.Parameters.AddWithValue("$speaker", speaker); insert.Parameters.AddWithValue("$week", week); insert.ExecuteNonQuery();
        }
        var congregationId = NullableInt(Scalar(connection, transaction, "SELECT IdConregation FROM Speaker WHERE Id=$speaker LIMIT 1;", week, speaker));
        ApplyActivity(connection, transaction, payload, week, congregationId, speaker, null, 10, change.CreatedUtc);
        return null;
    }

    private static string? ApplySpeaker(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, SyncWireChange change)
    {
        var speakerId = payload.GetProperty("SpeakerId").GetInt32();
        if (ManagementService.IsLegacySpeakerChangeSuperseded(connection, transaction, speakerId, change.CreatedUtc)) return null;
        var existsById = false;
        using (var identityCheck = connection.CreateCommand())
        {
            identityCheck.Transaction = transaction; identityCheck.CommandText = "SELECT Name,IdConregation FROM Speaker WHERE Id=$id;"; identityCheck.Parameters.AddWithValue("$id", speakerId);
            using var identityReader = identityCheck.ExecuteReader();
            if (identityReader.Read())
            {
                existsById = true;
                if (payload.TryGetProperty("SpeakerName", out var speakerName) && payload.TryGetProperty("CongregationId", out var congregationIdentity)
                    && (!string.Equals(identityReader.IsDBNull(0) ? "" : identityReader.GetString(0), speakerName.GetString(), StringComparison.OrdinalIgnoreCase)
                        || (identityReader.IsDBNull(1) ? 0 : identityReader.GetInt32(1)) != congregationIdentity.GetInt32()))
                    throw new InvalidDataException("Die neue Rednerkennung kollidiert mit einem anderen lokalen Redner. Der Abgleich wurde abgebrochen.");
            }
        }
        if (!existsById)
        {
            if (!payload.TryGetProperty("SpeakerName", out var newName) || !payload.TryGetProperty("CongregationId", out var newCongregationId) || !payload.TryGetProperty("CongregationName", out var newCongregationName))
                return JsonSerializer.Serialize(new { MissingSpeaker = speakerId });
            var congregationIdForInsert = newCongregationId.GetInt32();
            using (var matchCongregation = connection.CreateCommand())
            {
                matchCongregation.Transaction = transaction; matchCongregation.CommandText = "SELECT 1 FROM Conregation WHERE Id=$id AND Name=$name COLLATE NOCASE;";
                matchCongregation.Parameters.AddWithValue("$id", congregationIdForInsert); matchCongregation.Parameters.AddWithValue("$name", newCongregationName.GetString() ?? "");
                if (matchCongregation.ExecuteScalar() is null) throw new InvalidDataException("Die Versammlung des neuen Redners stimmt auf den Geräten nicht überein.");
            }
            var mailIn = JsonString(payload, "Mail", ""); var phoneIn = JsonString(payload, "Phone", ""); var mobileIn = JsonString(payload, "Mobile", ""); var jwMailIn = JsonString(payload, "JwMail", "");
            var elderIn = JsonBoolean(payload, "IsElder", false); var activeIn = JsonBoolean(payload, "IsActive", true); var inviteIn = JsonBoolean(payload, "CanInvite", true);
            var spacingIn = Math.Clamp(JsonInteger(payload, "SpacingWeeks", 4), 0, 52); var privateIn = JsonString(payload, "PrivateInfo", ""); var publicIn = JsonString(payload, "PublicInfo", "");
            var talksIn = payload.TryGetProperty("TalkNumbers", out var newTalkNumbers) && newTalkNumbers.ValueKind == JsonValueKind.Array ? newTalkNumbers.EnumerateArray().Select(x => x.GetInt32()).Distinct().Order().ToArray() : [];
            foreach (var talk in talksIn)
            {
                using var checkTalk = connection.CreateCommand(); checkTalk.Transaction = transaction; checkTalk.CommandText = "SELECT 1 FROM Talks WHERE Nummer=$talk;"; checkTalk.Parameters.AddWithValue("$talk", talk);
                if (checkTalk.ExecuteScalar() is null) throw new InvalidDataException($"Der neue Redner enthält Vortrag {talk}, der auf diesem Gerät nicht vorhanden ist.");
            }
            using (var insertSpeaker = connection.CreateCommand())
            {
                insertSpeaker.Transaction = transaction; insertSpeaker.CommandText = "INSERT INTO Speaker(Id,Name,IdConregation,Mail,Telefon,Mobil,Altester,Aktiv,InfoPrivate,InfoPublic,Einladen,JwMail,Abstand) VALUES($id,$name,$congregation,$mail,$phone,$mobile,$elder,$active,$private,$public,$invite,$jwmail,$spacing);";
                insertSpeaker.Parameters.AddWithValue("$id", speakerId); insertSpeaker.Parameters.AddWithValue("$name", newName.GetString() ?? ""); insertSpeaker.Parameters.AddWithValue("$congregation", congregationIdForInsert);
                insertSpeaker.Parameters.AddWithValue("$mail", mailIn); insertSpeaker.Parameters.AddWithValue("$phone", phoneIn); insertSpeaker.Parameters.AddWithValue("$mobile", mobileIn); insertSpeaker.Parameters.AddWithValue("$jwmail", jwMailIn);
                insertSpeaker.Parameters.AddWithValue("$elder", elderIn ? 1 : 0); insertSpeaker.Parameters.AddWithValue("$active", activeIn ? 1 : 0); insertSpeaker.Parameters.AddWithValue("$invite", inviteIn ? 1 : 0);
                insertSpeaker.Parameters.AddWithValue("$private", privateIn); insertSpeaker.Parameters.AddWithValue("$public", publicIn); insertSpeaker.Parameters.AddWithValue("$spacing", spacingIn); insertSpeaker.ExecuteNonQuery();
            }
            foreach (var talk in talksIn)
            {
                using var insertTalk = connection.CreateCommand(); insertTalk.Transaction = transaction; insertTalk.CommandText = "INSERT INTO Speaker_Vortrag(IdSpeaker,IdTalk) VALUES($speaker,$talk);";
                insertTalk.Parameters.AddWithValue("$speaker", speakerId); insertTalk.Parameters.AddWithValue("$talk", talk); insertTalk.ExecuteNonQuery();
            }
            ApplyActivity(connection, transaction, payload, null, congregationIdForInsert, speakerId, null, 10, change.CreatedUtc);
            return null;
        }
        string mail, phone, mobile, jwMail, privateInfo, publicInfo;
        bool isElder, isActive, canInvite;
        int spacing;
        int congregationId;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT IdConregation,COALESCE(Mail,''),COALESCE(Telefon,''),COALESCE(Mobil,''),COALESCE(JwMail,''),COALESCE(Altester,0),COALESCE(Aktiv,1),COALESCE(Einladen,1),COALESCE(Abstand,4),COALESCE(InfoPrivate,''),COALESCE(InfoPublic,'') FROM Speaker WHERE Id=$speaker;";
            read.Parameters.AddWithValue("$speaker", speakerId);
            using var reader = read.ExecuteReader();
            if (!reader.Read()) return JsonSerializer.Serialize(new { MissingSpeaker = speakerId });
            congregationId = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
            mail = reader.GetString(1); phone = reader.GetString(2); mobile = reader.GetString(3); jwMail = reader.GetString(4);
            isElder = reader.GetInt32(5) != 0; isActive = reader.GetInt32(6) != 0; canInvite = reader.GetInt32(7) != 0;
            spacing = reader.GetInt32(8); privateInfo = reader.GetString(9); publicInfo = reader.GetString(10);
        }
        var talks = ReadSpeakerTalks(connection, transaction, speakerId);
        var localState = SerializeSpeakerState(speakerId, mail, phone, mobile, jwMail, isElder, isActive, canInvite, spacing, privateInfo, publicInfo, talks);
        mail = JsonString(payload, "Mail", mail); phone = JsonString(payload, "Phone", phone); mobile = JsonString(payload, "Mobile", mobile); jwMail = JsonString(payload, "JwMail", jwMail);
        isElder = JsonBoolean(payload, "IsElder", isElder); isActive = JsonBoolean(payload, "IsActive", isActive); canInvite = JsonBoolean(payload, "CanInvite", canInvite);
        spacing = Math.Clamp(JsonInteger(payload, "SpacingWeeks", spacing), 0, 52);
        privateInfo = JsonString(payload, "PrivateInfo", privateInfo); publicInfo = JsonString(payload, "PublicInfo", publicInfo);
        if (payload.TryGetProperty("TalkNumbers", out var talkNumbers) && talkNumbers.ValueKind == JsonValueKind.Array)
            talks = talkNumbers.EnumerateArray().Select(x => x.GetInt32()).Distinct().Order().ToArray();

        using var stateDocument = JsonDocument.Parse(localState);
        var local = stateDocument.RootElement;
        if (mail == JsonString(local, "Mail", "") && phone == JsonString(local, "Phone", "") && mobile == JsonString(local, "Mobile", "") && jwMail == JsonString(local, "JwMail", "")
            && isElder == JsonBoolean(local, "IsElder", false) && isActive == JsonBoolean(local, "IsActive", false) && canInvite == JsonBoolean(local, "CanInvite", false)
            && spacing == JsonInteger(local, "SpacingWeeks", 0) && privateInfo == JsonString(local, "PrivateInfo", "") && publicInfo == JsonString(local, "PublicInfo", "")
            && talks.SequenceEqual(local.GetProperty("TalkNumbers").EnumerateArray().Select(x => x.GetInt32()))) return null;
        if (HasNewerLocalSpeakerChange(connection, transaction, change))
        {
            return localState;
        }

        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE Speaker SET Mail=$mail,Telefon=$phone,Mobil=$mobile,JwMail=$jwmail,Altester=$elder,Aktiv=$active,Einladen=$invite,Abstand=$spacing,InfoPrivate=$private,InfoPublic=$public WHERE Id=$speaker;";
            update.Parameters.AddWithValue("$mail", mail); update.Parameters.AddWithValue("$phone", phone); update.Parameters.AddWithValue("$mobile", mobile); update.Parameters.AddWithValue("$jwmail", jwMail);
            update.Parameters.AddWithValue("$elder", isElder ? 1 : 0); update.Parameters.AddWithValue("$active", isActive ? 1 : 0); update.Parameters.AddWithValue("$invite", canInvite ? 1 : 0); update.Parameters.AddWithValue("$spacing", spacing);
            update.Parameters.AddWithValue("$private", privateInfo); update.Parameters.AddWithValue("$public", publicInfo); update.Parameters.AddWithValue("$speaker", speakerId); update.ExecuteNonQuery();
        }
        if (payload.TryGetProperty("TalkNumbers", out talkNumbers) && talkNumbers.ValueKind == JsonValueKind.Array)
        {
            using var delete = connection.CreateCommand(); delete.Transaction = transaction; delete.CommandText = "DELETE FROM Speaker_Vortrag WHERE IdSpeaker=$speaker;"; delete.Parameters.AddWithValue("$speaker", speakerId); delete.ExecuteNonQuery();
            foreach (var talk in talks)
            {
                using var insert = connection.CreateCommand(); insert.Transaction = transaction; insert.CommandText = "INSERT INTO Speaker_Vortrag(IdSpeaker,IdTalk) VALUES($speaker,$talk);";
                insert.Parameters.AddWithValue("$speaker", speakerId); insert.Parameters.AddWithValue("$talk", talk); insert.ExecuteNonQuery();
            }
        }
        ApplyActivity(connection, transaction, payload, null, congregationId, speakerId, null, 10, change.CreatedUtc);
        return null;
    }

    private static int[] ReadSpeakerTalks(SqliteConnection connection, SqliteTransaction transaction, int speakerId)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT IdTalk FROM Speaker_Vortrag WHERE IdSpeaker=$speaker ORDER BY IdTalk;"; command.Parameters.AddWithValue("$speaker", speakerId);
        using var reader = command.ExecuteReader(); var talks = new List<int>(); while (reader.Read()) if (!reader.IsDBNull(0)) talks.Add(reader.GetInt32(0)); return talks.Distinct().ToArray();
    }

    private static string SerializeSpeakerState(int speakerId, string mail, string phone, string mobile, string jwMail, bool isElder, bool active, bool invite, int spacing, string privateInfo, string publicInfo, int[] talks)
        => JsonSerializer.Serialize(new { SpeakerId = speakerId, Mail = mail, Phone = phone, Mobile = mobile, JwMail = jwMail, IsElder = isElder, IsActive = active, CanInvite = invite, SpacingWeeks = spacing, PrivateInfo = privateInfo, PublicInfo = publicInfo, TalkNumbers = talks });

    private static string JsonString(JsonElement payload, string property, string fallback) => payload.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
    private static bool JsonBoolean(JsonElement payload, string property, bool fallback) => payload.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
    private static int JsonInteger(JsonElement payload, string property, int fallback) => payload.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : fallback;

    private static bool HasNewerLocalSpeakerChange(SqliteConnection connection, SqliteTransaction transaction, SyncWireChange incoming)
    {
        var localDevice = ReadMetadata(connection, "DeviceId");
        if (string.IsNullOrWhiteSpace(localDevice) || !DateTimeOffset.TryParse(incoming.CreatedUtc, out var incomingDate)) return true;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT CreatedUtc FROM SyncChange WHERE EntityType='Speaker' AND EntityId=$entity AND OriginDeviceId=$local ORDER BY OriginSequence DESC LIMIT 1;";
        command.Parameters.AddWithValue("$entity", incoming.EntityId); command.Parameters.AddWithValue("$local", localDevice);
        var localDateText = command.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(localDateText)) return false;
        if (!DateTimeOffset.TryParse(localDateText, out var localDate)) return true;
        return localDate >= incomingDate;
    }

    private static string? ApplyActivityEvent(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, SyncWireChange change)
    {
        if (ReadActivityType(payload, 2) == 4)
        {
            var own = payload.GetProperty("CongregationId").GetInt32();
            var recipient = payload.GetProperty("SpeakerId").GetInt32();
            ApplyActivity(connection, transaction, payload, null, own >= 0 ? own : null, recipient >= 0 ? recipient : null, null, 4, change.CreatedUtc);
            return null;
        }
        var week = payload.GetProperty("Week").GetInt32();
        var speaker = payload.GetProperty("SpeakerId").GetInt32();
        var congregation = payload.GetProperty("CongregationId").GetInt32();
        var talk = payload.GetProperty("TalkId").GetInt32();
        ApplyActivity(connection, transaction, payload, week, congregation, speaker, talk, 2, change.CreatedUtc);
        return null;
    }

    private static string? ApplyInquiry(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, SyncWireChange change)
    {
        var congregation = payload.GetProperty("CongregationId").GetInt32();
        var requestId = 1;
        using (var next = connection.CreateCommand())
        {
            next.Transaction = transaction; next.CommandText = InquiryOptions.NextIdSql;
            requestId = Convert.ToInt32(next.ExecuteScalar() ?? 1);
        }
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Inquiry(Id,IdConregation,Status,AnfrageDatum,Kommentar,Mailtext) VALUES($id,$congregation,$status,$date,$comment,$mail);";
            insert.Parameters.AddWithValue("$id", requestId); insert.Parameters.AddWithValue("$congregation", congregation); insert.Parameters.AddWithValue("$status", payload.GetProperty("Status").GetInt32());
            insert.Parameters.AddWithValue("$date", payload.GetProperty("RequestDate").GetString() ?? change.CreatedUtc); insert.Parameters.AddWithValue("$comment", payload.GetProperty("Comment").GetString() ?? ""); insert.Parameters.AddWithValue("$mail", payload.GetProperty("MailText").GetString() ?? ""); insert.ExecuteNonQuery();
        }
        using (var map = connection.CreateCommand())
        {
            map.Transaction = transaction; map.CommandText = "INSERT INTO SyncInquiryMap(EntityId,InquiryId) VALUES($entity,$id);";
            map.Parameters.AddWithValue("$entity", change.EntityId); map.Parameters.AddWithValue("$id", requestId); map.ExecuteNonQuery();
        }
        foreach (var week in payload.GetProperty("Weeks").EnumerateArray())
        {
            using var date = connection.CreateCommand(); date.Transaction = transaction; date.CommandText = "INSERT INTO Inquiry_Dates(IdInquiry,Datum) VALUES($id,$week);"; date.Parameters.AddWithValue("$id", requestId); date.Parameters.AddWithValue("$week", week.GetInt32()); date.ExecuteNonQuery();
        }
        foreach (var speaker in payload.GetProperty("Speakers").EnumerateArray())
        {
            using var candidate = connection.CreateCommand(); candidate.Transaction = transaction; candidate.CommandText = "INSERT INTO Inquiry_SpeakerTalk(IdInquiry,IdSpeaker,IdTalk) VALUES($id,$speaker,$talk);"; candidate.Parameters.AddWithValue("$id", requestId); candidate.Parameters.AddWithValue("$speaker", speaker.GetProperty("SpeakerId").GetInt32()); candidate.Parameters.AddWithValue("$talk", speaker.GetProperty("TalkId").GetInt32()); candidate.ExecuteNonQuery();
        }
        if (change.EntityType == "InquiryWithOptions")
        {
            var dates = payload.GetProperty("Weeks").EnumerateArray().Select(week => week.GetInt32()).ToHashSet();
            foreach (var speaker in payload.GetProperty("Speakers").EnumerateArray())
            {
                var proposed = speaker.GetProperty("Weeks").EnumerateArray().Select(week => week.GetInt32()).ToArray();
                if (proposed.Length == 0 || proposed.Except(dates).Any())
                    throw new InvalidDataException("Die Anfrage enthält ungültige Terminvorschläge.");
                foreach (var week in proposed)
                    InquiryOptions.Add(connection, transaction, requestId, speaker.GetProperty("SpeakerId").GetInt32(),
                        speaker.GetProperty("TalkId").GetInt32(), week);
            }
        }
        if (payload.TryGetProperty("Activity", out _)) ApplyActivity(connection, transaction, payload, null, congregation, null, null, 7, change.CreatedUtc);
        return null;
    }

    private static string? ApplyInquiryResponse(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, SyncWireChange change)
    {
        int? requestId;
        using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction; lookup.CommandText = "SELECT InquiryId FROM SyncInquiryMap WHERE EntityId=$entity;"; lookup.Parameters.AddWithValue("$entity", change.EntityId);
            requestId = NullableInt(lookup.ExecuteScalar());
        }
        if (!requestId.HasValue)
        {
            var sourceId = payload.GetProperty("RequestId").GetInt32();
            var dataset = ReadMetadata(connection, "DatasetId", transaction) ?? "";
            if (change.EntityType == "InquiryOptionResponse" && change.EntityId != SpeakerRequestService.LegacyInquiryEntityId(dataset, sourceId)) return null;
            using var exists = connection.CreateCommand(); exists.Transaction = transaction; exists.CommandText = "SELECT 1 FROM Inquiry WHERE Id=$id;"; exists.Parameters.AddWithValue("$id", sourceId);
            if (exists.ExecuteScalar() is null) return null;
            requestId = sourceId;
            using var map = connection.CreateCommand(); map.Transaction = transaction; map.CommandText = "INSERT INTO SyncInquiryMap(EntityId,InquiryId) VALUES($entity,$id);"; map.Parameters.AddWithValue("$entity", change.EntityId); map.Parameters.AddWithValue("$id", requestId.Value); map.ExecuteNonQuery();
        }
        var speaker = payload.GetProperty("SpeakerId").GetInt32();
        var talk = payload.GetProperty("TalkId").GetInt32();
        var accepted = payload.GetProperty("Accepted").GetBoolean();
        var week = payload.TryGetProperty("Week", out var selected) && selected.ValueKind == JsonValueKind.Number
            ? selected.GetInt32() : (int?)null;
        var legacy = change.EntityType == "InquiryResponse";
        if (accepted && !week.HasValue) throw new InvalidDataException("In der Zusage fehlt der Termin.");
        var openDates = InquiryOptions.ReadWeeks(connection, transaction, requestId.Value, speaker, talk);
        if (openDates.Length == 0) return null;
        if (!accepted)
        {
            foreach (var cancelledWeek in payload.GetProperty("Weeks").EnumerateArray().Select(item => item.GetInt32()).Intersect(openDates))
            {
                using var cancel = connection.CreateCommand();
                cancel.Transaction = transaction;
                cancel.CommandText = "INSERT INTO Cancelation(Datum,IdSpeaker,IdLastStatus) VALUES($week,$speaker,0);";
                cancel.Parameters.AddWithValue("$week", cancelledWeek);
                cancel.Parameters.AddWithValue("$speaker", speaker);
                cancel.ExecuteNonQuery();
            }
            int? congregation;
            using (var request = connection.CreateCommand())
            {
                request.Transaction = transaction;
                request.CommandText = "SELECT IdConregation FROM Inquiry WHERE Id=$id;";
                request.Parameters.AddWithValue("$id", requestId.Value);
                congregation = NullableInt(request.ExecuteScalar());
            }
            ApplyActivity(connection, transaction, payload, week, congregation, speaker, talk, 6, change.CreatedUtc);
        }
        InquiryOptions.Resolve(connection, transaction, requestId.Value, speaker, talk, accepted, week, entireSpeaker: legacy);
        return null;
    }

    private static string? ApplyIncomingResolution(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload)
    {
        SyncConflictService.ApplyIncomingResolution(connection, transaction, payload);
        return null;
    }

    private static void ApplyActivity(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, int? week, int? congregation, int? speaker, int? talk, int defaultType, string created)
    {
        var activity = payload.TryGetProperty("Activity", out var activityElement) ? activityElement : default;
        var type = activity.ValueKind == JsonValueKind.Object && activity.TryGetProperty("Type", out var typeElement) ? typeElement.GetInt32() : defaultType;
        var mail = activity.ValueKind == JsonValueKind.Object && activity.TryGetProperty("Mails", out var mailElement) ? mailElement.GetString() ?? "" : "";
        var objectText = activity.ValueKind == JsonValueKind.Object && activity.TryGetProperty("Object", out var objectElement) ? objectElement.GetString() ?? "" : "";
        var comment = activity.ValueKind == JsonValueKind.Object && activity.TryGetProperty("Comment", out var commentElement) ? commentElement.GetString() ?? "" : "";
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO Activity(Id,Datum,VersammlungId,RednerId,VortragId,KalenderDatum,Type,Objekt,Kommentar,Mails) SELECT COALESCE(MAX(Id),0)+1,$date,$congregation,$speaker,$talk,$week,$type,$object,$comment,$mails FROM Activity;";
        command.Parameters.AddWithValue("$date", DateTimeOffset.TryParse(created, out var parsed) ? parsed.LocalDateTime.ToString("O") : DateTime.Now.ToString("O")); command.Parameters.AddWithValue("$congregation", congregation.HasValue ? congregation.Value : DBNull.Value);
        command.Parameters.AddWithValue("$speaker", speaker.HasValue ? speaker.Value : DBNull.Value); command.Parameters.AddWithValue("$talk", talk.HasValue ? talk.Value : DBNull.Value); command.Parameters.AddWithValue("$week", week.HasValue ? week.Value : DBNull.Value); command.Parameters.AddWithValue("$type", type); command.Parameters.AddWithValue("$mails", mail); command.Parameters.AddWithValue("$object", objectText); command.Parameters.AddWithValue("$comment", comment);
        command.ExecuteNonQuery();
    }

    private static (int Speaker, int Talk, int Congregation, int Status)? QueryOne(SqliteConnection connection, SqliteTransaction transaction, string sql, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql; command.Parameters.AddWithValue("$week", week);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)) : null;
    }
    private static object? Scalar(SqliteConnection connection, SqliteTransaction transaction, string sql, int week, int? speaker = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        command.Parameters.AddWithValue("$week", week); if (speaker.HasValue) command.Parameters.AddWithValue("$speaker", speaker.Value);
        return command.ExecuteScalar();
    }
    private static int? NullableInt(object? value) => value is null || value is DBNull ? null : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    private static string? ReadMetadata(SqliteConnection connection, string key, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT Value FROM AppMetadata WHERE [Key]=$key;"; command.Parameters.AddWithValue("$key", key); return command.ExecuteScalar() as string;
    }
    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); connection.Open(); return connection;
    }

    public async ValueTask DisposeAsync() => await StopListeningAsync();

    private sealed record SyncApplyResult(int Applied, int Conflicts, int OpenConflicts);
}

public sealed record SyncEnvelope(int Version, string DeviceId, string DatasetId, List<SyncWireChange> Changes,
    int? OpenConflicts = null, string? Error = null, bool ConfirmsReceipt = false, bool SupportsDatabaseTransfer = false,
    bool WantsDatabase = false, bool ChangesDeferred = false, long? DatabaseSize = null, string? DatabaseHash = null);
public sealed record SyncWireChange(string ChangeId, string OriginDeviceId, long OriginSequence, string EntityType, string EntityId, string Operation, string? PayloadJson, string CreatedUtc);
public sealed record LanSyncResult(int Received, int Applied, int Conflicts, string OtherDeviceId,
    int OpenConflicts, int? RemoteOpenConflicts = null, DatabaseTransfer Transfer = DatabaseTransfer.None);
public enum DatabaseTransfer { None, Sent, Received }

public sealed record LocalSyncProgress(bool HasDatabase, DateTimeOffset? LastSuccessfulSync, long PendingLocalChanges);
