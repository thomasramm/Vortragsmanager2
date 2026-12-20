using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed class SyncConflictService(LegacyDatabaseImporter database)
{
    public async Task<IReadOnlyList<SyncConflictItem>> GetPendingAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var rows = new List<(string Id, string Type, string EntityId, string Local, string Remote, string Detected)>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT ConflictId,EntityType,EntityId,LocalPayloadJson,RemotePayloadJson,DetectedUtc FROM SyncConflict WHERE ResolvedUtc IS NULL ORDER BY DetectedUtc DESC;";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? "" : reader.GetString(3), reader.IsDBNull(4) ? "" : reader.GetString(4), reader.GetString(5)));
            }
            var items = rows.Select(row => new SyncConflictItem(row.Id, row.Type, row.EntityId, Title(row.Type), Describe(connection, row.Type, row.Local, isRemote: false), Describe(connection, row.Type, row.Remote, isRemote: true),
                DateTime.TryParse(row.Detected, out var date) ? date.ToString("dd.MM.yyyy HH:mm", CultureInfo.GetCultureInfo("de-DE")) : "")).ToList();
            return (IReadOnlyList<SyncConflictItem>)items;
        }, cancellationToken);
    }

    public async Task ResolveAsync(string conflictId, bool useIncoming, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = Open(status.DatabasePath);
            using var transaction = connection.BeginTransaction();
            string entityType; string entityId; string local; string remote;
            using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT EntityType,EntityId,LocalPayloadJson,RemotePayloadJson FROM SyncConflict WHERE ConflictId=$id AND ResolvedUtc IS NULL;";
                read.Parameters.AddWithValue("$id", conflictId);
                using var reader = read.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException("Dieser Konflikt wurde bereits aufgelöst oder ist nicht mehr vorhanden.");
                entityType = reader.GetString(0); entityId = reader.GetString(1); local = reader.IsDBNull(2) ? "{}" : reader.GetString(2); remote = reader.IsDBNull(3) ? "{}" : reader.GetString(3);
            }

            if (entityType == PlanningHistory.EntityType)
            {
                if (useIncoming) RetryPlanningChange(connection, transaction, entityId, remote);
                using var acknowledge = connection.CreateCommand();
                acknowledge.Transaction = transaction;
                acknowledge.CommandText = "UPDATE SyncConflict SET ResolvedUtc=$utc WHERE ConflictId=$id;";
                acknowledge.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
                acknowledge.Parameters.AddWithValue("$id", conflictId);
                acknowledge.ExecuteNonQuery();
                transaction.Commit();
                return;
            }

            using var remoteDocument = JsonDocument.Parse(remote);
            using var localDocument = JsonDocument.Parse(local);
            var targetType = TargetType(entityType);
            var stateJson = useIncoming
                ? CreateIncomingState(connection, transaction, entityType, remoteDocument.RootElement)
                : CaptureCurrentState(connection, transaction, entityType, remoteDocument.RootElement, localDocument.RootElement);
            ApplyState(connection, transaction, targetType, stateJson);

            var resolutionPayload = JsonSerializer.Serialize(new { TargetType = targetType, TargetEntityId = entityId, StateJson = stateJson });
            AppendResolutionChange(connection, transaction, Guid.NewGuid().ToString("D"), resolutionPayload);
            using (var mark = connection.CreateCommand())
            {
                mark.Transaction = transaction;
                mark.CommandText = "UPDATE SyncConflict SET ResolvedUtc=$utc WHERE EntityId=$entityId AND ResolvedUtc IS NULL;";
                mark.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O")); mark.Parameters.AddWithValue("$entityId", entityId); mark.ExecuteNonQuery();
            }
            transaction.Commit();
        }, cancellationToken);
    }

    private static void RetryPlanningChange(SqliteConnection connection, SqliteTransaction transaction, string entityId, string remote)
    {
        using var lookup = connection.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = "SELECT ChangeId,OriginDeviceId,OriginSequence,Operation,CreatedUtc FROM SyncChange WHERE EntityType=$type AND EntityId=$id;";
        lookup.Parameters.AddWithValue("$type", PlanningHistory.EntityType);
        lookup.Parameters.AddWithValue("$id", entityId);
        using var reader = lookup.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Die eingehende Planungsänderung ist nicht mehr vorhanden.");
        var change = new SyncWireChange(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), PlanningHistory.EntityType,
            entityId, reader.GetString(3), remote, reader.GetString(4));
        reader.Close();
        using var document = JsonDocument.Parse(remote);
        if (PlanningHistory.ApplyIncoming(connection, transaction, document.RootElement, change) is { } conflict)
        {
            using var details = JsonDocument.Parse(conflict);
            throw new InvalidOperationException(details.RootElement.GetProperty("Reason").GetString());
        }
    }

    internal static void ApplyIncomingResolution(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload)
    {
        var targetType = payload.GetProperty("TargetType").GetString() ?? throw new InvalidDataException("Der Konflikttyp fehlt.");
        var targetEntityId = payload.GetProperty("TargetEntityId").GetString() ?? throw new InvalidDataException("Die Konfliktkennung fehlt.");
        var stateJson = payload.GetProperty("StateJson").GetString() ?? throw new InvalidDataException("Der ausgewählte Datenstand fehlt.");
        ApplyState(connection, transaction, targetType, stateJson);
        using var mark = connection.CreateCommand();
        mark.Transaction = transaction;
        mark.CommandText = "UPDATE SyncConflict SET ResolvedUtc=$utc WHERE EntityId=$entityId AND ResolvedUtc IS NULL;";
        mark.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O")); mark.Parameters.AddWithValue("$entityId", targetEntityId); mark.ExecuteNonQuery();
    }

    internal static string CaptureCurrentState(SqliteConnection connection, SqliteTransaction transaction, string sourceType, JsonElement remote, JsonElement localConflict)
    {
        if (sourceType == "Speaker")
        {
            var editedSpeakerId = remote.GetProperty("SpeakerId").GetInt32();
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "SELECT Id,COALESCE(Mail,''),COALESCE(Telefon,''),COALESCE(Mobil,''),COALESCE(JwMail,''),COALESCE(Altester,0),COALESCE(Aktiv,1),COALESCE(Einladen,1),COALESCE(Abstand,4),COALESCE(InfoPrivate,''),COALESCE(InfoPublic,'') FROM Speaker WHERE Id=$id;";
            command.Parameters.AddWithValue("$id", editedSpeakerId);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return localConflict.GetRawText();
            var localFields = new SpeakerFields(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5) != 0, reader.GetInt32(6) != 0, reader.GetInt32(7) != 0, reader.GetInt32(8), reader.GetString(9), reader.GetString(10));
            reader.Close();
            return JsonSerializer.Serialize(localFields with { TalkNumbers = ReadSpeakerTalks(connection, transaction, editedSpeakerId) });
        }

        var week = remote.GetProperty("Week").GetInt32();
        if (sourceType is "Invitation" or "ScheduleWeek")
        {
            var invitations = new List<object>();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction; command.CommandText = "SELECT IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet FROM Invitation WHERE Datum=$week;"; command.Parameters.AddWithValue("$week", week);
                using var reader = command.ExecuteReader();
                while (reader.Read()) invitations.Add(new { SpeakerId = IntOrNull(reader, 0), TalkId = IntOrNull(reader, 1), CongregationId = IntOrNull(reader, 2), Week = week, Status = IntOrNull(reader, 4) ?? 1, LastAction = TextOrNull(reader, 5), Comment = TextOrNull(reader, 6) ?? "", ReminderSent = IntOrNull(reader, 7) ?? 0 });
            }
            var events = new List<object>();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction; command.CommandText = "SELECT Typ,Name,Thema,VORTRAGENDER,Datum,IdVortrag FROM Events WHERE Datum=$week;"; command.Parameters.AddWithValue("$week", week);
                using var reader = command.ExecuteReader();
                while (reader.Read()) events.Add(new { Type = IntOrNull(reader, 0), Name = TextOrNull(reader, 1), Topic = TextOrNull(reader, 2), SpeakerName = TextOrNull(reader, 3), Week = week, TalkId = IntOrNull(reader, 5) });
            }
            var weekOutsides = ReadOutsideRows(connection, transaction, week);
            var weekAbsences = ReadAbsenceRows(connection, transaction, week);
            return JsonSerializer.Serialize(new { Week = week, Invitations = invitations, Events = events, Outsides = weekOutsides, Absences = weekAbsences });
        }

        var speakerId = remote.GetProperty("SpeakerId").GetInt32();
        var personInvitations = new List<object>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction; command.CommandText = "SELECT IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet FROM Invitation WHERE Datum=$week AND IdAltester=$speaker;";
            command.Parameters.AddWithValue("$week", week); command.Parameters.AddWithValue("$speaker", speakerId);
            using var reader = command.ExecuteReader();
            while (reader.Read()) personInvitations.Add(new { SpeakerId = speakerId, TalkId = IntOrNull(reader, 1), CongregationId = IntOrNull(reader, 2), Week = week, Status = IntOrNull(reader, 4) ?? 1, LastAction = TextOrNull(reader, 5), Comment = TextOrNull(reader, 6) ?? "", ReminderSent = IntOrNull(reader, 7) ?? 0 });
        }
        var outsides = new List<object>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction; command.CommandText = "SELECT IdSpeaker,IdConregation,Datum,Reason,IdTalk FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker;";
            command.Parameters.AddWithValue("$week", week); command.Parameters.AddWithValue("$speaker", speakerId);
            using var reader = command.ExecuteReader();
            while (reader.Read()) outsides.Add(new { SpeakerId = speakerId, CongregationId = IntOrNull(reader, 1), Week = week, Reason = IntOrNull(reader, 3) ?? 0, TalkId = IntOrNull(reader, 4) });
        }
        var absent = Exists(connection, transaction, "SELECT 1 FROM Abwesenheiten WHERE PersonId=$speaker AND Datum=$week;", speakerId, week);
        return JsonSerializer.Serialize(new { Week = week, SpeakerId = speakerId, Invitations = personInvitations, Outsides = outsides, Absent = absent });
    }

    private static string CreateIncomingState(SqliteConnection connection, SqliteTransaction transaction, string entityType, JsonElement remote)
    {
        if (entityType == "Speaker") return remote.GetRawText();
        if (entityType == "ScheduleWeek") return remote.GetRawText();
        var week = remote.GetProperty("Week").GetInt32();
        if (entityType == "Invitation")
        {
            if (remote.TryGetProperty("Deleted", out var deleted) && deleted.GetBoolean())
            {
                var deletedSpeakerId = remote.GetProperty("SpeakerId").GetInt32();
                var remainingOutside = ReadOutsideRows(connection, transaction, week).Where(item => item.SpeakerId != deletedSpeakerId).ToArray();
                var remainingAbsences = ReadAbsenceRows(connection, transaction, week).Where(item => item.SpeakerId != deletedSpeakerId).ToArray();
                return JsonSerializer.Serialize(new { Week = week, Invitations = Array.Empty<object>(), Events = Array.Empty<object>(), Outsides = remainingOutside, Absences = remainingAbsences });
            }
            var invitation = new { SpeakerId = remote.GetProperty("SpeakerId").GetInt32(), TalkId = remote.GetProperty("TalkId").GetInt32(), CongregationId = remote.GetProperty("CongregationId").GetInt32(), Week = week, Status = remote.TryGetProperty("Status", out var status) ? status.GetInt32() : 1, LastAction = "", Comment = "", ReminderSent = 0 };
            var outside = ReadOutsideRows(connection, transaction, week).Where(item => item.SpeakerId != invitation.SpeakerId).ToArray();
            var absences = ReadAbsenceRows(connection, transaction, week).Where(item => item.SpeakerId != invitation.SpeakerId).ToArray();
            return JsonSerializer.Serialize(new { Week = week, Invitations = new[] { invitation }, Events = Array.Empty<object>(), Outsides = outside, Absences = absences });
        }
        var speakerId = remote.GetProperty("SpeakerId").GetInt32();
        if (entityType == "Outside")
        {
            var outside = new { SpeakerId = speakerId, CongregationId = remote.GetProperty("CongregationId").GetInt32(), Week = week, Reason = 0, TalkId = remote.GetProperty("TalkId").GetInt32() };
            return JsonSerializer.Serialize(new { Week = week, SpeakerId = speakerId, Invitations = Array.Empty<object>(), Outsides = new[] { outside }, Absent = false });
        }
        var absent = remote.TryGetProperty("Absent", out var absentElement) && absentElement.GetBoolean();
        return JsonSerializer.Serialize(new { Week = week, SpeakerId = speakerId, Invitations = Array.Empty<object>(), Outsides = Array.Empty<object>(), Absent = absent });
    }

    private static string TargetType(string entityType) => entityType switch
    {
        "Speaker" => "Speaker",
        "Invitation" or "ScheduleWeek" => "ScheduleWeek",
        _ => "SpeakerWeek"
    };

    internal static void ApplyState(SqliteConnection connection, SqliteTransaction transaction, string targetType, string stateJson)
    {
        using var state = JsonDocument.Parse(stateJson);
        var root = state.RootElement;
        if (targetType == "Speaker")
        {
            var id = root.GetProperty("SpeakerId").GetInt32();
            var current = ReadSpeakerState(connection, transaction, id);
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "UPDATE Speaker SET Mail=$mail,Telefon=$phone,Mobil=$mobile,JwMail=$jwmail,Altester=$elder,Aktiv=$active,Einladen=$invite,Abstand=$spacing,InfoPrivate=$private,InfoPublic=$public WHERE Id=$speaker;";
            command.Parameters.AddWithValue("$mail", GetString(root, "Mail", current.Mail)); command.Parameters.AddWithValue("$phone", GetString(root, "Phone", current.Phone));
            command.Parameters.AddWithValue("$mobile", GetString(root, "Mobile", current.Mobile)); command.Parameters.AddWithValue("$jwmail", GetString(root, "JwMail", current.JwMail));
            command.Parameters.AddWithValue("$elder", GetBool(root, "IsElder", current.IsElder) ? 1 : 0); command.Parameters.AddWithValue("$active", GetBool(root, "IsActive", current.IsActive) ? 1 : 0); command.Parameters.AddWithValue("$invite", GetBool(root, "CanInvite", current.CanInvite) ? 1 : 0);
            command.Parameters.AddWithValue("$spacing", Math.Clamp(GetInt(root, "SpacingWeeks", current.SpacingWeeks), 0, 52)); command.Parameters.AddWithValue("$private", GetString(root, "PrivateInfo", current.PrivateInfo)); command.Parameters.AddWithValue("$public", GetString(root, "PublicInfo", current.PublicInfo));
            command.Parameters.AddWithValue("$speaker", id); command.ExecuteNonQuery();
            if (root.TryGetProperty("TalkNumbers", out var talkNumbers) && talkNumbers.ValueKind == JsonValueKind.Array)
            {
                using (var deleteTalks = connection.CreateCommand()) { deleteTalks.Transaction = transaction; deleteTalks.CommandText = "DELETE FROM Speaker_Vortrag WHERE IdSpeaker=$speaker;"; deleteTalks.Parameters.AddWithValue("$speaker", id); deleteTalks.ExecuteNonQuery(); }
                foreach (var talk in talkNumbers.EnumerateArray())
                {
                    using var insertTalk = connection.CreateCommand(); insertTalk.Transaction = transaction; insertTalk.CommandText = "INSERT INTO Speaker_Vortrag(IdSpeaker,IdTalk) VALUES($speaker,$talk);";
                    insertTalk.Parameters.AddWithValue("$speaker", id); insertTalk.Parameters.AddWithValue("$talk", talk.GetInt32()); insertTalk.ExecuteNonQuery();
                }
            }
            return;
        }

        var week = root.GetProperty("Week").GetInt32();
        if (targetType == "ScheduleWeek")
        {
            Execute(connection, transaction, "DELETE FROM Invitation WHERE Datum=$week; DELETE FROM Events WHERE Datum=$week; DELETE FROM Outside WHERE Datum=$week; DELETE FROM Abwesenheiten WHERE Datum=$week;", week);
            foreach (var invitation in root.GetProperty("Invitations").EnumerateArray()) InsertInvitation(connection, transaction, invitation, week);
            foreach (var eventRow in root.GetProperty("Events").EnumerateArray()) InsertEvent(connection, transaction, eventRow, week);
            foreach (var outside in root.GetProperty("Outsides").EnumerateArray()) InsertOutside(connection, transaction, outside, week);
            foreach (var absence in root.GetProperty("Absences").EnumerateArray())
                Execute(connection, transaction, "INSERT INTO Abwesenheiten(PersonId,Datum) VALUES($speaker,$week);", week, absence.GetProperty("SpeakerId").GetInt32());
            return;
        }

        var speakerId = root.GetProperty("SpeakerId").GetInt32();
        Execute(connection, transaction, "DELETE FROM Invitation WHERE Datum=$week AND IdAltester=$speaker; DELETE FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker; DELETE FROM Abwesenheiten WHERE Datum=$week AND PersonId=$speaker;", week, speakerId);
        foreach (var invitation in root.GetProperty("Invitations").EnumerateArray()) InsertInvitation(connection, transaction, invitation, week);
        foreach (var outside in root.GetProperty("Outsides").EnumerateArray()) InsertOutside(connection, transaction, outside, week);
        if (root.GetProperty("Absent").GetBoolean()) Execute(connection, transaction, "INSERT INTO Abwesenheiten(PersonId,Datum) VALUES($speaker,$week);", week, speakerId);
    }

    private static void InsertInvitation(SqliteConnection connection, SqliteTransaction transaction, JsonElement row, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Invitation(IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet) VALUES($speaker,$talk,$congregation,$week,$status,$action,$comment,$reminder);";
        AddNullableInt(command, "$speaker", JsonInt(row, "SpeakerId")); AddNullableInt(command, "$talk", JsonInt(row, "TalkId")); AddNullableInt(command, "$congregation", JsonInt(row, "CongregationId"));
        command.Parameters.AddWithValue("$week", week); command.Parameters.AddWithValue("$status", JsonInt(row, "Status") ?? 1); command.Parameters.AddWithValue("$action", JsonText(row, "LastAction") ?? "");
        command.Parameters.AddWithValue("$comment", JsonText(row, "Comment") ?? ""); command.Parameters.AddWithValue("$reminder", JsonInt(row, "ReminderSent") ?? 0); command.ExecuteNonQuery();
    }

    private static void InsertOutside(SqliteConnection connection, SqliteTransaction transaction, JsonElement row, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Outside(IdSpeaker,IdConregation,Datum,Reason,IdTalk) VALUES($speaker,$congregation,$week,$reason,$talk);";
        AddNullableInt(command, "$speaker", JsonInt(row, "SpeakerId")); AddNullableInt(command, "$congregation", JsonInt(row, "CongregationId")); command.Parameters.AddWithValue("$week", week);
        command.Parameters.AddWithValue("$reason", JsonInt(row, "Reason") ?? 0); AddNullableInt(command, "$talk", JsonInt(row, "TalkId")); command.ExecuteNonQuery();
    }

    private static void InsertEvent(SqliteConnection connection, SqliteTransaction transaction, JsonElement row, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Events(Typ,Name,Thema,VORTRAGENDER,Datum,IdVortrag) VALUES($type,$name,$topic,$speaker,$week,$talk);";
        AddNullableInt(command, "$type", JsonInt(row, "Type")); command.Parameters.AddWithValue("$name", JsonText(row, "Name") ?? ""); command.Parameters.AddWithValue("$topic", JsonText(row, "Topic") ?? "");
        command.Parameters.AddWithValue("$speaker", JsonText(row, "SpeakerName") ?? ""); command.Parameters.AddWithValue("$week", week); AddNullableInt(command, "$talk", JsonInt(row, "TalkId")); command.ExecuteNonQuery();
    }

    private static OutsideSnapshot[] ReadOutsideRows(SqliteConnection connection, SqliteTransaction transaction, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT IdSpeaker,IdConregation,Reason,IdTalk FROM Outside WHERE Datum=$week;"; command.Parameters.AddWithValue("$week", week);
        using var reader = command.ExecuteReader();
        var rows = new List<OutsideSnapshot>();
        while (reader.Read()) rows.Add(new OutsideSnapshot(IntOrNull(reader, 0), IntOrNull(reader, 1), week, IntOrNull(reader, 2) ?? 0, IntOrNull(reader, 3)));
        return rows.ToArray();
    }

    private static AbsenceSnapshot[] ReadAbsenceRows(SqliteConnection connection, SqliteTransaction transaction, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT PersonId FROM Abwesenheiten WHERE Datum=$week;"; command.Parameters.AddWithValue("$week", week);
        using var reader = command.ExecuteReader();
        var rows = new List<AbsenceSnapshot>();
        while (reader.Read()) rows.Add(new AbsenceSnapshot(reader.GetInt32(0)));
        return rows.ToArray();
    }

    private static void AppendResolutionChange(SqliteConnection connection, SqliteTransaction transaction, string entityId, string payload)
    {
        var sequence = long.Parse(Metadata(connection, transaction, "NextSyncSequence") ?? "1", CultureInfo.InvariantCulture);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO SyncChange(ChangeId,OriginDeviceId,OriginSequence,EntityType,EntityId,Operation,PayloadJson,CreatedUtc) VALUES($id,$device,$sequence,'Resolution',$entity,'Upsert',$payload,$created); UPDATE AppMetadata SET Value=$next WHERE [Key]='NextSyncSequence';";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D")); command.Parameters.AddWithValue("$device", Metadata(connection, transaction, "DeviceId") ?? ""); command.Parameters.AddWithValue("$sequence", sequence);
        command.Parameters.AddWithValue("$entity", entityId); command.Parameters.AddWithValue("$payload", payload); command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O")); command.Parameters.AddWithValue("$next", (sequence + 1).ToString(CultureInfo.InvariantCulture)); command.ExecuteNonQuery();
    }

    private static string Title(string entityType) => entityType switch
    {
        "Invitation" => "Eigener Termin",
        "ScheduleWeek" => "Wochenplan",
        PlanningHistory.EntityType => "Planungsänderung",
        "Outside" => "Auswärtige Buchung",
        "Abwesenheit" => "Abwesenheit",
        "Speaker" => "Rednerdaten",
        _ => "Synchronisationskonflikt"
    };

    private static string Describe(SqliteConnection connection, string type, string json, bool isRemote)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (type == PlanningHistory.EntityType)
            {
                if (root.TryGetProperty("Reason", out var reason))
                    return string.Join(Environment.NewLine, new[] { reason.GetString(), JsonText(root, "Current") }.Where(value => !string.IsNullOrWhiteSpace(value)));
                if (root.TryGetProperty("Activity", out var activity))
                    return JsonText(activity, "Label") ?? "Eingehende Planungsänderung";
            }
            var week = FindInt(root, "Week");
            var speaker = FindInt(root, "SpeakerId");
            var talk = FindInt(root, "TalkId");
            var speakerName = speaker.HasValue ? SpeakerName(connection, speaker.Value) : null;
            if (type == "Speaker")
                return $"{speakerName ?? "Redner"}: " + (root.TryGetProperty("CanInvite", out var invite) ? (invite.GetBoolean() ? "Einladbar" : "Nicht einladbar") : "Daten geändert");
            if (type == "ScheduleWeek")
            {
                var invitations = root.TryGetProperty("Invitations", out var invitationRows) ? invitationRows.GetArrayLength() : 0;
                var events = root.TryGetProperty("Events", out var eventRows) ? eventRows.GetArrayLength() : 0;
                return $"{WeekLabel(week)} · {invitations} Buchung(en), {events} Ereignis(se)";
            }
            if (root.TryGetProperty("ExistingEvent", out _)) return $"{WeekLabel(week)}: Hier ist bereits ein Ereignis eingetragen.";
            if (root.TryGetProperty("ExistingInvitation", out var invitation))
            {
                var id = invitation.ValueKind == JsonValueKind.Object && invitation.TryGetProperty("Speaker", out var s) ? s.GetInt32() : speaker;
                return $"{WeekLabel(week)}: Bestehende eigene Planung{(id.HasValue ? " mit " + (SpeakerName(connection, id.Value) ?? "Redner") : "")}";
            }
            if (root.TryGetProperty("ExistingBooking", out _)) return $"{WeekLabel(week)}: Für diesen Redner besteht bereits eine Buchung.";
            if (root.TryGetProperty("SpeakerAbsent", out _)) return $"{WeekLabel(week)}: Der Redner ist als abwesend markiert.";
            if (root.TryGetProperty("ExistingOutsideBooking", out _)) return $"{WeekLabel(week)}: Für diesen Redner besteht bereits eine auswärtige Buchung.";
            if (type == "Invitation") return $"{WeekLabel(week)} · {speakerName ?? "Redner"} · Vortrag {talk?.ToString(CultureInfo.InvariantCulture) ?? "?"}";
            if (type == "Outside") return $"{WeekLabel(week)} · {speakerName ?? "Redner"} · Vortrag {talk?.ToString(CultureInfo.InvariantCulture) ?? "?"}";
            if (type == "Abwesenheit") return $"{WeekLabel(week)} · {speakerName ?? "Redner"}";
            return isRemote ? "Eingehender Änderungsstand" : "Derzeit gespeicherter Stand";
        }
        catch (JsonException) { return "Änderungsdetails können nicht angezeigt werden."; }
    }

    private static int? FindInt(JsonElement root, string property) => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
    private static string GetString(JsonElement root, string property, string fallback) => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
    private static bool GetBool(JsonElement root, string property, bool fallback) => root.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
    private static int GetInt(JsonElement root, string property, int fallback) => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : fallback;
    private static SpeakerFields ReadSpeakerState(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        SpeakerFields fields;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction; command.CommandText = "SELECT Id,COALESCE(Mail,''),COALESCE(Telefon,''),COALESCE(Mobil,''),COALESCE(JwMail,''),COALESCE(Altester,0),COALESCE(Aktiv,1),COALESCE(Einladen,1),COALESCE(Abstand,4),COALESCE(InfoPrivate,''),COALESCE(InfoPublic,'') FROM Speaker WHERE Id=$id;"; command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new InvalidDataException("Der Redner aus dem Synchronisationskonflikt ist nicht mehr vorhanden.");
            fields = new SpeakerFields(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5) != 0, reader.GetInt32(6) != 0, reader.GetInt32(7) != 0, reader.GetInt32(8), reader.GetString(9), reader.GetString(10));
        }
        return fields with { TalkNumbers = ReadSpeakerTalks(connection, transaction, id) };
    }
    private static int[] ReadSpeakerTalks(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT IdTalk FROM Speaker_Vortrag WHERE IdSpeaker=$id ORDER BY IdTalk;"; command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader(); var talks = new List<int>(); while (reader.Read()) if (!reader.IsDBNull(0)) talks.Add(reader.GetInt32(0)); return talks.Distinct().ToArray();
    }
    private static string WeekLabel(int? week) => week.HasValue ? $"KW {week.Value % 100:00}/{week.Value / 100}" : "Termin";
    private static string? SpeakerName(SqliteConnection connection, int speakerId)
    {
        using var command = connection.CreateCommand(); command.CommandText = "SELECT Name FROM Speaker WHERE Id=$id;"; command.Parameters.AddWithValue("$id", speakerId); return command.ExecuteScalar()?.ToString();
    }
    private static int? JsonInt(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
    private static string? JsonText(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static void AddNullableInt(SqliteCommand command, string name, int? value) => command.Parameters.AddWithValue(name, value.HasValue ? value.Value : DBNull.Value);
    private static int? IntOrNull(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);
    private static string? TextOrNull(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static bool Exists(SqliteConnection connection, SqliteTransaction transaction, string sql, int speaker, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql; command.Parameters.AddWithValue("$speaker", speaker); command.Parameters.AddWithValue("$week", week); return command.ExecuteScalar() is not null;
    }
    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, int week, int? speaker = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql; command.Parameters.AddWithValue("$week", week); if (speaker.HasValue) command.Parameters.AddWithValue("$speaker", speaker.Value); command.ExecuteNonQuery();
    }
    private static string? Metadata(SqliteConnection connection, SqliteTransaction transaction, string key)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT Value FROM AppMetadata WHERE [Key]=$key;"; command.Parameters.AddWithValue("$key", key); return command.ExecuteScalar() as string;
    }
    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); connection.Open(); return connection;
    }
}

public sealed record SyncConflictItem(string ConflictId, string EntityType, string EntityId, string Title, string LocalDescription, string IncomingDescription, string DetectedAt)
{
    internal bool IsPlanningEdit => EntityType == PlanningHistory.EntityType;
    public string IncomingActionLabel => IsPlanningEdit ? "Erneut prüfen" : "Eingehenden übernehmen";
}
internal sealed record OutsideSnapshot(int? SpeakerId, int? CongregationId, int Week, int Reason, int? TalkId);
internal sealed record AbsenceSnapshot(int SpeakerId);
internal sealed record SpeakerFields(int SpeakerId, string Mail, string Phone, string Mobile, string JwMail, bool IsElder, bool IsActive, bool CanInvite, int SpacingWeeks, string PrivateInfo, string PublicInfo, int[]? TalkNumbers = null);
