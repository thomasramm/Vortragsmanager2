using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class ManagementService
{
    internal const int MaximumPhotoSize = 512 * 1024;
    private const int UnknownId = 2_000_000_000;
    private const string UnknownName = "Unbekannt";

    public Task<IReadOnlyList<RosterCongregation>> GetRosterCongregationsAsync() =>
        UseRosterDatabaseAsync<IReadOnlyList<RosterCongregation>>(connection =>
        {
            using var command = RosterCommand(connection, null, """
                SELECT Id,COALESCE(Name,'') FROM Conregation
                WHERE COALESCE(Name,'') <> 'Unbekannt' COLLATE NOCASE ORDER BY Name COLLATE NOCASE,Id;
                """);
            using var reader = command.ExecuteReader();
            var items = new List<RosterCongregation>();
            while (reader.Read()) items.Add(new(reader.GetInt32(0), ReadRosterText(reader, 1)));
            return items;
        }, () => []);

    public Task<RosterDetails?> GetRosterDetailsAsync(int congregationId) =>
        UseRosterDatabaseAsync<RosterDetails?>(connection =>
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            var congregation = ReadCongregation(connection, transaction, congregationId);
            if (congregation is null) return null;
            var catalog = ReadTalkCatalog(connection, transaction);
            var speakers = ReadRosterSpeakers(connection, transaction, catalog, congregationId);
            var ownId = int.TryParse(Parameter(connection, "MeineVersammlung", transaction), out var configuredId) ? configuredId : (int?)null;
            var isOwn = congregationId == ownId;
            var history = ReadRosterHistory(connection, transaction, congregationId, ownId);
            return new(congregation, speakers, catalog, isOwn, history);
        }, () => null);

    internal Task SelectOwnCongregationAsync(int congregationId) => UseRosterDatabaseAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        SetOwnCongregation(connection, transaction, congregationId);
        RecordRosterChange(connection, transaction, "OwnCongregation", 0, "Upsert", congregationId);
        transaction.Commit();
        return true;
    });

    public Task<int> SaveCongregationAsync(CongregationDetails? previous, CongregationDetails updated, bool setOwn) =>
        UseRosterDatabaseAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            if (previous is null)
            {
                int id;
                do { id = Random.Shared.Next(1_000_000_000, UnknownId); }
                while (ReadCongregation(connection, transaction, id) is not null || IsRemovedCongregation(connection, transaction, id));
                updated = updated with { Id = id };
            }
            else
            {
                var current = ReadCongregation(connection, transaction, previous.Id);
                if (current is null || current with { Updated = previous.Updated, Meetings = previous.Meetings } != previous
                    || !current.Meetings.SequenceEqual(previous.Meetings))
                    throw new InvalidOperationException("Die Versammlungsdaten wurden zwischenzeitlich geändert. Öffne die Bearbeitung erneut.");
                updated = updated with { Id = previous.Id };
            }

            updated = updated with { Updated = DateTime.Now.ToString("O"), Meetings = updated.Meetings.OrderBy(item => item.Year).ToArray() };
            WriteCongregation(connection, transaction, updated);
            RecordRosterChange(connection, transaction, "Congregation", updated.Id, "Upsert", updated);
            if (setOwn)
            {
                SetOwnCongregation(connection, transaction, updated.Id);
                RecordRosterChange(connection, transaction, "OwnCongregation", 0, "Upsert", updated.Id);
            }
            AddRosterActivity(connection, transaction, updated.Updated, updated.Id, null,
                previous is null ? "Versammlung angelegt" : "Versammlungsdaten geändert");
            transaction.Commit();
            return updated.Id;
        });

    public Task SaveRosterSpeakerAsync(RosterSpeaker? previous, RosterSpeaker updated) =>
        UseRosterDatabaseAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            if (previous is null)
            {
                updated = updated with { Id = NewSpeakerId(connection, transaction) };
            }
            else
            {
                var current = ReadRosterSpeaker(connection, transaction, updated.Id);
                if (current is null || current with { Photo = previous.Photo, Talks = previous.Talks } != previous
                    || !current.Talks.SequenceEqual(previous.Talks) || !(current.Photo ?? []).SequenceEqual(previous.Photo ?? []))
                    throw new InvalidOperationException("Die Rednerdaten wurden zwischenzeitlich geändert. Öffne die Bearbeitung erneut.");
            }

            SaveRosterSpeakerChange(connection, transaction, previous, updated);
            transaction.Commit();
            return true;
        });

    public Task<int> RemoveRosterTalksAsync(RosterSpeaker speaker, IReadOnlySet<int> selectedNumbers) =>
        UseRosterDatabaseAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var current = ReadRosterSpeaker(connection, transaction, speaker.Id);
            if (current is null || current.CongregationId != speaker.CongregationId)
                throw new InvalidOperationException("Der Redner wurde zwischenzeitlich geändert. Öffne die Versammlung erneut.");

            var removed = current.Talks.Where(talk => selectedNumbers.Contains(talk.Number)).Select(talk => talk.Number).ToArray();
            if (removed.Length == 0) return 0;
            var updated = current with { Talks = current.Talks.Where(talk => !selectedNumbers.Contains(talk.Number)).ToArray() };
            SaveRosterSpeakerChange(connection, transaction, current, updated, $"Vortragszuordnungen entfernt · {string.Join(", ", removed)}");
            transaction.Commit();
            return removed.Length;
        });

    public Task RemoveRosterSpeakerAsync(RosterSpeaker speaker) =>
        UseRosterDatabaseAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var current = ReadRosterSpeaker(connection, transaction, speaker.Id);
            if (current is null || current.CongregationId != speaker.CongregationId || current.Name != speaker.Name)
                throw new InvalidOperationException("Der Redner wurde zwischenzeitlich geändert. Öffne die Versammlung erneut.");

            var removal = new RosterSpeakerRemoval(speaker.Id, speaker.CongregationId, speaker.Name, DateTime.Now.ToString("O"));
            DeleteRosterSpeaker(connection, transaction, removal);
            RecordRosterChange(connection, transaction, "RosterSpeaker", speaker.Id, "Delete", removal);
            transaction.Commit();
            return true;
        });

    private static void SaveRosterSpeakerChange(SqliteConnection connection, SqliteTransaction transaction,
        RosterSpeaker? previous, RosterSpeaker updated, string? activity = null)
    {
        if (updated.Photo != previous?.Photo && updated.Photo?.Length > MaximumPhotoSize)
            throw new InvalidOperationException("Das Foto darf höchstens 512 KB groß sein.");

        var changed = DateTime.Now.ToString("O");
        var snapshot = new RosterSpeakerChange(updated with { Photo = null }, previous?.CongregationId, changed, activity);
        WriteRosterSpeaker(connection, transaction, snapshot);
        RecordRosterChange(connection, transaction, "RosterSpeaker", updated.Id, "Upsert", snapshot);
        if (updated.Photo != previous?.Photo)
        {
            WriteRosterPhoto(connection, transaction, new(updated.Id, updated.Photo));
            RecordRosterChange(connection, transaction, "RosterPhoto", updated.Id, "Upsert", new RosterPhotoChange(updated.Id, updated.Photo));
        }
        AddRosterActivity(connection, transaction, changed, updated.CongregationId, updated.Id,
            activity ?? (previous is null ? "Redner hinzugefügt" : "Rednerdaten geändert"));
    }

    private static void WriteRosterPhoto(SqliteConnection connection, SqliteTransaction transaction, RosterPhotoChange photo)
    {
        if (photo.Photo?.Length > MaximumPhotoSize) throw new InvalidOperationException("Das Foto darf höchstens 512 KB groß sein.");
        ExecuteRoster(connection, transaction, "UPDATE Speaker SET Foto=$photo WHERE Id=$id;", ("$photo", photo.Photo), ("$id", photo.Id));
    }

    private async Task<T> UseRosterDatabaseAsync<T>(Func<SqliteConnection, T> action, Func<T>? whenMissing = null)
    {
        var status = await database.GetStatusAsync();
        if (!status.HasDatabase || status.DatabasePath is null)
        {
            return whenMissing is null
                ? throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.")
                : whenMissing();
        }
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            return action(connection);
        });
    }

    private static CongregationDetails? ReadCongregation(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        CongregationDetails item;
        using (var command = RosterCommand(connection, transaction, """
            SELECT Id,Name,Kreis,Anschrift1,Anschrift2,Anreise,Entfernung,Telefon,Zoom,Koordinator,KoordinatorTelefon,
                   KoordinatorMobil,KoordinatorMail,KoordinatorJw,Aktualisierung FROM Conregation WHERE Id=$id;
            """, ("$id", id)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return null;
            item = new(reader.GetInt32(0), ReadRosterText(reader, 1), ReadRosterInt(reader, 2), ReadRosterText(reader, 3),
                ReadRosterText(reader, 4), ReadRosterText(reader, 5), ReadRosterInt(reader, 6), ReadRosterText(reader, 7),
                ReadRosterText(reader, 8), ReadRosterText(reader, 9), ReadRosterText(reader, 10), ReadRosterText(reader, 11),
                ReadRosterText(reader, 12), ReadRosterText(reader, 13), ReadRosterText(reader, 14), []);
        }

        using var timesCommand = RosterCommand(connection, transaction, """
            SELECT Jahr,Tag,Zeit FROM Conregation_Zusammenkunftszeiten WHERE IdConregation=$id ORDER BY Jahr,rowid;
            """, ("$id", id));
        using var times = timesCommand.ExecuteReader();
        var meetings = new List<RosterMeeting>();
        while (times.Read()) meetings.Add(new(ReadRosterInt(times, 0) ?? DateTime.Today.Year,
            ReadRosterInt(times, 1) ?? 0, ReadRosterText(times, 2)));
        return item with { Meetings = meetings.DistinctBy(meeting => meeting.Year).ToArray() };
    }

    private static RosterHistory ReadRosterHistory(SqliteConnection connection, SqliteTransaction transaction, int congregationId, int? ownId)
    {
        var today = DateTime.Today;
        var week = GetWeekKey(today);
        var isOwn = congregationId == ownId;
        var ownDay = int.TryParse(Parameter(connection, "Wochentag", transaction), out var configuredDay) ? configuredDay : 0;
        using var incoming = RosterCommand(connection, transaction, """
            SELECT i.Datum,COALESCE(s.Name,'Unbekannt'),i.IdVortrag,t.Thema,
                COALESCE((SELECT z.Tag FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=$own
                          AND z.Jahr<=i.Datum/100 ORDER BY z.Jahr DESC LIMIT 1),
                         (SELECT z.Tag FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=$own ORDER BY z.Jahr LIMIT 1),$day),
                NULL
            FROM Invitation i LEFT JOIN Speaker s ON s.Id=i.IdAltester LEFT JOIN Talks t ON t.Nummer=i.IdVortrag
            WHERE i.Status=1 AND i.Datum<=$week AND COALESCE(i.IdConregation,s.IdConregation)=$id
            ORDER BY i.Datum DESC,s.Name,i.rowid DESC;
            """, ("$day", ownDay), ("$week", week), ("$id", congregationId), ("$own", ownId));
        using var outgoing = RosterCommand(connection, transaction, """
            SELECT o.Datum,COALESCE(s.Name,'Unbekannt'),o.IdTalk,t.Thema,
                COALESCE((SELECT z.Tag FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=o.IdConregation
                          AND z.Jahr<=o.Datum/100 ORDER BY z.Jahr DESC LIMIT 1),
                         (SELECT z.Tag FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=o.IdConregation ORDER BY z.Jahr LIMIT 1),0),
                CASE WHEN $isOwn THEN c.Name END
            FROM Outside o JOIN Speaker s ON s.Id=o.IdSpeaker LEFT JOIN Talks t ON t.Nummer=o.IdTalk
            LEFT JOIN Conregation c ON c.Id=o.IdConregation
            WHERE COALESCE(o.Reason,0)=0 AND o.Datum<=$week
                AND (s.IdConregation=$own OR (s.Name='Unbekannt' COLLATE NOCASE
                    AND EXISTS(SELECT 1 FROM Conregation u WHERE u.Id=s.IdConregation AND u.Name='Unbekannt' COLLATE NOCASE)))
                AND (o.IdConregation=$id OR ($isOwn AND o.IdConregation<>$own))
            ORDER BY o.Datum DESC,s.Name,o.rowid DESC;
            """, ("$week", week), ("$own", ownId), ("$id", congregationId), ("$isOwn", isOwn));
        return new(ReadRosterVisits(incoming, today), ReadRosterVisits(outgoing, today),
            ReadRecentActivities(connection, transaction, congregationId, isOwn));
    }

    private static IReadOnlyList<RosterVisit> ReadRosterVisits(SqliteCommand command, DateTime today)
    {
        using var reader = command.ExecuteReader();
        var rows = new List<RosterVisit>();
        while (rows.Count < 8 && reader.Read())
        {
            var week = reader.GetInt32(0);
            if (week / 100 is < 1 or > 9998 || week % 100 is < 1 or > 53) continue;
            var day = reader.GetInt32(4);
            var date = MeetingDate(week, day is >= 0 and <= 6 ? day : 0);
            if (date > today) continue;

            var title = ReadRosterText(reader, 3);
            var talk = ReadRosterInt(reader, 2) is int number
                ? (title.Length == 0 ? $"Vortrag {number}" : $"{number} · {title}") : title;
            var destination = ReadRosterText(reader, 5);
            var details = string.Join(" · ", new[] { destination, talk }.Where(value => value.Length > 0));
            rows.Add(new(ReadRosterText(reader, 1), date.ToString("dd.MM.yyyy", German), details));
        }
        return rows;
    }

    private static IReadOnlyList<RosterTalkOption> ReadTalkCatalog(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = RosterCommand(connection, transaction, $"""
            SELECT t.Nummer,t.Thema,CASE WHEN {TalkCatalogService.ActiveSql} THEN 1 ELSE 0 END FROM Talks t WHERE t.Nummer IS NOT NULL ORDER BY t.Nummer;
            """);
        using var reader = command.ExecuteReader();
        var talks = new List<RosterTalkOption>();
        while (reader.Read()) talks.Add(new(reader.GetInt32(0), ReadRosterText(reader, 1), reader.GetInt32(2) != 0));
        return talks.DistinctBy(talk => talk.Number).ToArray();
    }

    private const string RosterSpeakerQuery = """
        SELECT Id,IdConregation,Name,Mail,Telefon,Mobil,JwMail,COALESCE(Altester,0),COALESCE(Aktiv,1),
               COALESCE(Einladen,1),COALESCE(Abstand,4),InfoPrivate,InfoPublic,Foto FROM Speaker
        """;

    private static RosterSpeaker? ReadRosterSpeaker(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        var catalog = ReadTalkCatalog(connection, transaction);
        using var command = RosterCommand(connection, transaction, RosterSpeakerQuery + " WHERE Id=$id;", ("$id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRosterSpeakerRow(reader, ReadRosterTalks(connection, transaction, catalog, id)) : null;
    }

    private static IReadOnlyList<RosterSpeaker> ReadRosterSpeakers(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<RosterTalkOption> catalog, int congregationId)
    {
        var talks = ReadRosterTalks(connection, transaction, catalog, congregationId, byCongregation: true).ToLookup(row => row.Speaker);
        using var command = RosterCommand(connection, transaction, RosterSpeakerQuery + " WHERE IdConregation=$id ORDER BY Name COLLATE NOCASE,Id;",
            ("$id", congregationId));
        using var reader = command.ExecuteReader();
        var speakers = new List<RosterSpeaker>();
        while (reader.Read()) speakers.Add(ReadRosterSpeakerRow(reader, talks[reader.GetInt32(0)]));
        return speakers;
    }

    private static RosterSpeaker ReadRosterSpeakerRow(SqliteDataReader reader, IEnumerable<(int Speaker, RosterTalk Talk)> talks) =>
        new(reader.GetInt32(0), ReadRosterInt(reader, 1) ?? 0, ReadRosterText(reader, 2), ReadRosterText(reader, 3),
            ReadRosterText(reader, 4), ReadRosterText(reader, 5), ReadRosterText(reader, 6), reader.GetBoolean(7),
            reader.GetBoolean(8), reader.GetBoolean(9), reader.GetInt32(10), ReadRosterText(reader, 11), ReadRosterText(reader, 12),
            reader.IsDBNull(13) ? null : reader.GetFieldValue<byte[]>(13), talks.Select(row => row.Talk).ToArray());

    private static List<(int Speaker, RosterTalk Talk)> ReadRosterTalks(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<RosterTalkOption> catalog, int id, bool byCongregation = false)
    {
        const string select = "SELECT v.IdSpeaker,v.IdTalk,v.IdSong1,v.IdSong2 FROM Speaker_Vortrag v";
        using var command = RosterCommand(connection, transaction, select + (byCongregation
            ? " JOIN Speaker s ON s.Id=v.IdSpeaker WHERE s.IdConregation=$id"
            : " WHERE v.IdSpeaker=$id") + " AND v.IdTalk IS NOT NULL ORDER BY v.IdTalk,v.rowid;", ("$id", id));
        using var reader = command.ExecuteReader();
        var titles = catalog.ToDictionary(talk => talk.Number, talk => talk.Title);
        var talks = new List<(int Speaker, RosterTalk Talk)>();
        while (reader.Read())
        {
            var number = reader.GetInt32(1);
            talks.Add((reader.GetInt32(0), new(number, titles.GetValueOrDefault(number, ""), ReadRosterInt(reader, 2), ReadRosterInt(reader, 3))));
        }
        return talks.DistinctBy(row => (row.Speaker, row.Talk.Number)).ToList();
    }

    private static void WriteCongregation(SqliteConnection connection, SqliteTransaction transaction, CongregationDetails item)
    {
        if (string.IsNullOrWhiteSpace(item.Name) || item.Name.Equals(UnknownName, StringComparison.OrdinalIgnoreCase)
            || item.Circuit is < -1 || item.Distance is < 0 || item.Meetings.Any(meeting => meeting.Day is < 0 or > 6
                || meeting.Year is < 1 or > 9999 || string.IsNullOrWhiteSpace(meeting.Time))
            || item.Meetings.Select(meeting => meeting.Year).Distinct().Count() != item.Meetings.Length)
            throw new InvalidOperationException("Prüfe den Namen der Versammlung und die Zusammenkunftszeiten. Jedes Jahr darf einmal vorkommen.");

        var saved = ExecuteRoster(connection, transaction, """
            UPDATE Conregation SET Name=$name,Kreis=$circuit,Anschrift1=$address1,Anschrift2=$address2,Anreise=$directions,
                Entfernung=$distance,Telefon=$phone,Zoom=$zoom,Koordinator=$coordinator,KoordinatorTelefon=$coordinatorPhone,
                KoordinatorMobil=$coordinatorMobile,KoordinatorMail=$coordinatorMail,KoordinatorJw=$coordinatorJw,
                Aktualisierung=CASE WHEN julianday(Aktualisierung)>julianday($updated) THEN Aktualisierung ELSE $updated END
            WHERE Id=$id AND COALESCE(Name,'')<>'Unbekannt' COLLATE NOCASE;
            INSERT INTO Conregation(Id,Name,Kreis,Anschrift1,Anschrift2,Anreise,Entfernung,Telefon,Zoom,Koordinator,
                KoordinatorTelefon,KoordinatorMobil,KoordinatorMail,KoordinatorJw,Aktualisierung)
            SELECT $id,$name,$circuit,$address1,$address2,$directions,$distance,$phone,$zoom,$coordinator,
                $coordinatorPhone,$coordinatorMobile,$coordinatorMail,$coordinatorJw,$updated
            WHERE NOT EXISTS(SELECT 1 FROM Conregation WHERE Id=$id);
            """, ("$id", item.Id), ("$name", item.Name), ("$circuit", item.Circuit ?? -1), ("$address1", item.Address1),
            ("$address2", item.Address2), ("$directions", item.Directions), ("$distance", item.Distance), ("$phone", item.Phone),
            ("$zoom", item.Zoom), ("$coordinator", item.Coordinator), ("$coordinatorPhone", item.CoordinatorPhone),
            ("$coordinatorMobile", item.CoordinatorMobile), ("$coordinatorMail", item.CoordinatorMail),
            ("$coordinatorJw", item.CoordinatorJw), ("$updated", item.Updated));
        if (saved != 1) throw new InvalidOperationException("Die Versammlung wurde nicht gefunden.");
        ExecuteRoster(connection, transaction, "DELETE FROM Conregation_Zusammenkunftszeiten WHERE IdConregation=$id;", ("$id", item.Id));
        foreach (var meeting in item.Meetings)
            ExecuteRoster(connection, transaction, "INSERT INTO Conregation_Zusammenkunftszeiten VALUES($id,$year,$day,$time);",
                ("$id", item.Id), ("$year", meeting.Year), ("$day", meeting.Day), ("$time", meeting.Time));
        if (IsOwnCongregation(connection, transaction, item.Id)) UpdateOwnMeetingDay(connection, transaction, item.Id);
    }

    private static bool IsOwnCongregation(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        using var command = RosterCommand(connection, transaction, "SELECT 1 FROM Parameter WHERE Name='MeineVersammlung' AND Wert=$id;",
            ("$id", id.ToString(CultureInfo.InvariantCulture)));
        return command.ExecuteScalar() is not null;
    }

    private static void SetOwnCongregation(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        using var check = RosterCommand(connection, transaction, "SELECT 1 FROM Conregation WHERE Id=$id AND COALESCE(Name,'')<>'Unbekannt' COLLATE NOCASE;", ("$id", id));
        if (check.ExecuteScalar() is null) throw new InvalidOperationException("Die eigene Versammlung wurde nicht gefunden.");
        WriteRosterParameter(connection, transaction, "MeineVersammlung", id);
        UpdateOwnMeetingDay(connection, transaction, id);
    }

    private static void UpdateOwnMeetingDay(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        using var command = RosterCommand(connection, transaction, """
            SELECT Tag FROM Conregation_Zusammenkunftszeiten WHERE IdConregation=$id
            ORDER BY Jahr>$year, CASE WHEN Jahr<=$year THEN -Jahr ELSE Jahr END LIMIT 1;
            """, ("$id", id), ("$year", DateTime.Today.Year));
        if (command.ExecuteScalar() is long day) WriteRosterParameter(connection, transaction, "Wochentag", (int)day);
    }

    private static void WriteRosterParameter(SqliteConnection connection, SqliteTransaction transaction, string name, int value) =>
        ExecuteRoster(connection, transaction, """
            UPDATE Parameter SET Wert=$value WHERE Name=$name;
            INSERT INTO Parameter(Name,Wert) SELECT $name,$value WHERE NOT EXISTS(SELECT 1 FROM Parameter WHERE Name=$name);
            """, ("$name", name), ("$value", value.ToString(CultureInfo.InvariantCulture)));

    private static int NewSpeakerId(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var check = RosterCommand(connection, transaction, """
            SELECT 1 FROM Speaker WHERE Id=$id UNION ALL SELECT 1 FROM SyncEntityIdentity WHERE EntityType='RosterSpeaker' AND EntityKey=$key;
            """, ("$id", 0), ("$key", ""));
        while (true)
        {
            var id = Random.Shared.Next(1_000_000_000, UnknownId);
            check.Parameters["$id"].Value = id;
            check.Parameters["$key"].Value = id.ToString(CultureInfo.InvariantCulture);
            if (check.ExecuteScalar() is null) return id;
        }
    }

    private static void WriteRosterSpeaker(SqliteConnection connection, SqliteTransaction transaction, RosterSpeakerChange change)
    {
        var item = change.Speaker;
        if (string.IsNullOrWhiteSpace(item.Name) || item.SpacingWeeks < 0
            || item.Talks.Select(talk => talk.Number).Distinct().Count() != item.Talks.Length)
            throw new InvalidOperationException("Prüfe den Namen, den Terminabstand, das Foto und die Vortragsliste.");

        using var congregation = RosterCommand(connection, transaction, """
            SELECT 1 FROM Conregation WHERE Id=$id AND COALESCE(Name,'')<>'Unbekannt' COLLATE NOCASE;
            """, ("$id", item.CongregationId));
        if (congregation.ExecuteScalar() is null) throw new InvalidOperationException("Die Versammlung des Redners wurde nicht gefunden.");
        using var placeholder = RosterCommand(connection, transaction, """
            SELECT 1 FROM Speaker s JOIN Conregation c ON c.Id=s.IdConregation
            WHERE s.Id=$id AND s.Name='Unbekannt' COLLATE NOCASE AND c.Name='Unbekannt' COLLATE NOCASE;
            """, ("$id", item.Id));
        if (placeholder.ExecuteScalar() is not null) throw new InvalidOperationException("Der Platzhalter „Unbekannt“ ist geschützt.");

        ExecuteRoster(connection, transaction, """
            UPDATE Speaker SET Name=$name,IdConregation=$congregation,Mail=$mail,Telefon=$phone,Mobil=$mobile,JwMail=$jw,
                Altester=$elder,Aktiv=$active,Einladen=$invite,Abstand=$spacing,InfoPrivate=$private,InfoPublic=$public WHERE Id=$id;
            INSERT INTO Speaker(Id,Name,IdConregation,Mail,Telefon,Mobil,JwMail,Altester,Aktiv,Einladen,Abstand,InfoPrivate,InfoPublic)
            SELECT $id,$name,$congregation,$mail,$phone,$mobile,$jw,$elder,$active,$invite,$spacing,$private,$public
            WHERE NOT EXISTS(SELECT 1 FROM Speaker WHERE Id=$id);
            """, ("$id", item.Id), ("$name", item.Name), ("$congregation", item.CongregationId), ("$mail", item.Mail),
            ("$phone", item.Phone), ("$mobile", item.Mobile), ("$jw", item.JwMail), ("$elder", item.IsElder), ("$active", item.IsActive),
            ("$invite", item.CanInvite), ("$spacing", item.SpacingWeeks), ("$private", item.PrivateInfo),
            ("$public", item.PublicInfo));
        ExecuteRoster(connection, transaction, "DELETE FROM Speaker_Vortrag WHERE IdSpeaker=$id;", ("$id", item.Id));
        foreach (var talk in item.Talks)
            ExecuteRoster(connection, transaction, "INSERT INTO Speaker_Vortrag(IdSpeaker,IdTalk,IdSong1,IdSong2) VALUES($id,$talk,$song1,$song2);",
                ("$id", item.Id), ("$talk", talk.Number), ("$song1", talk.Song), ("$song2", talk.AlternateSong));
        TouchCongregations(connection, transaction, change.Updated, item.CongregationId, change.PreviousCongregationId);
    }

    private static void DeleteRosterSpeaker(SqliteConnection connection, SqliteTransaction transaction, RosterSpeakerRemoval item)
    {
        var unknownCongregation = FindOrCreateUnknown(connection, transaction, "Conregation", null);
        var unknownSpeaker = FindOrCreateUnknown(connection, transaction, "Speaker", unknownCongregation);
        if (unknownSpeaker == item.Id) throw new InvalidOperationException("Der Platzhalter „Unbekannt“ kann nicht entfernt werden.");

        ReplaceRemovedSpeakerReferences(connection, transaction, item.Id, unknownSpeaker, unknownCongregation);
        ExecuteRoster(connection, transaction, "DELETE FROM Speaker_Vortrag WHERE IdSpeaker=$id; DELETE FROM Speaker WHERE Id=$id;", ("$id", item.Id));
        TouchCongregations(connection, transaction, item.Updated, item.CongregationId, null);
        AddRosterActivity(connection, transaction, item.Updated, item.CongregationId, null, $"Redner entfernt: {item.Name}");
    }

    private static void ReplaceRemovedSpeakerReferences(SqliteConnection connection, SqliteTransaction transaction, int id,
        int unknownSpeaker, int unknownCongregation) =>
        ExecuteRoster(connection, transaction, """
            UPDATE Invitation SET IdAltester=$unknownSpeaker,IdConregation=$unknownCongregation WHERE IdAltester=$id;
            UPDATE Outside SET IdSpeaker=$unknownSpeaker WHERE IdSpeaker=$id;
            UPDATE Activity SET RednerId=$unknownSpeaker WHERE RednerId=$id;
            UPDATE Aufgaben SET SpeakerId=NULL WHERE SpeakerId=$id;
            DELETE FROM SyncInquiryMap WHERE InquiryId IN (
                SELECT IdInquiry FROM Inquiry_SpeakerTalk GROUP BY IdInquiry HAVING SUM(CASE WHEN IdSpeaker=$id THEN 0 ELSE 1 END)=0);
            DELETE FROM Inquiry_Dates WHERE IdInquiry IN (
                SELECT IdInquiry FROM Inquiry_SpeakerTalk GROUP BY IdInquiry HAVING SUM(CASE WHEN IdSpeaker=$id THEN 0 ELSE 1 END)=0);
            DELETE FROM Inquiry WHERE Id IN (
                SELECT IdInquiry FROM Inquiry_SpeakerTalk GROUP BY IdInquiry HAVING SUM(CASE WHEN IdSpeaker=$id THEN 0 ELSE 1 END)=0);
            DELETE FROM Inquiry_SpeakerTalk WHERE IdSpeaker=$id;
            DELETE FROM Cancelation WHERE IdSpeaker=$id;
            DELETE FROM Abwesenheiten WHERE PersonId=$id;
            """, ("$id", id), ("$unknownSpeaker", unknownSpeaker), ("$unknownCongregation", unknownCongregation));

    internal static void ReconcileRemovedSpeakers(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = RosterCommand(connection, transaction, """
            SELECT DISTINCT CAST(json_extract(PayloadJson,'$.Id') AS INTEGER)
            FROM SyncChange WHERE EntityType='RosterSpeaker' AND Operation='Delete';
            """);
        var removed = new List<int>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) removed.Add(reader.GetInt32(0));
        if (removed.Count == 0) return;

        var unknownCongregation = FindOrCreateUnknown(connection, transaction, "Conregation", null);
        var unknownSpeaker = FindOrCreateUnknown(connection, transaction, "Speaker", unknownCongregation);
        foreach (var id in removed)
        {
            ReplaceRemovedSpeakerReferences(connection, transaction, id, unknownSpeaker, unknownCongregation);
            ExecuteRoster(connection, transaction, "DELETE FROM Speaker_Vortrag WHERE IdSpeaker=$id; DELETE FROM Speaker WHERE Id=$id;", ("$id", id));
        }
    }

    private static int FindOrCreateUnknown(SqliteConnection connection, SqliteTransaction transaction, string table, int? congregation)
    {
        var sql = congregation.HasValue
            ? "SELECT Id FROM Speaker WHERE Name='Unbekannt' COLLATE NOCASE AND IdConregation=$congregation ORDER BY Id LIMIT 1;"
            : "SELECT Id FROM Conregation WHERE Name='Unbekannt' COLLATE NOCASE ORDER BY Id LIMIT 1;";
        using var find = RosterCommand(connection, transaction, sql, ("$congregation", congregation));
        if (find.ExecuteScalar() is long existing) return (int)existing;

        using var check = RosterCommand(connection, transaction, $"SELECT 1 FROM {table} WHERE Id=$id;", ("$id", UnknownId));
        var id = UnknownId;
        while (check.ExecuteScalar() is not null) check.Parameters["$id"].Value = --id;
        var insert = congregation.HasValue
            ? "INSERT INTO Speaker(Id,Name,IdConregation,Altester,Aktiv,Einladen,Abstand) VALUES($id,'Unbekannt',$congregation,0,0,0,4);"
            : "INSERT INTO Conregation(Id,Kreis,Name) VALUES($id,-1,'Unbekannt');";
        ExecuteRoster(connection, transaction, insert, ("$id", id), ("$congregation", congregation));
        return id;
    }

    private static void TouchCongregations(SqliteConnection connection, SqliteTransaction transaction, string updated, int id, int? previousId) =>
        ExecuteRoster(connection, transaction, """
            UPDATE Conregation SET Aktualisierung=$updated WHERE Id IN ($id,$previous) AND
                (julianday(Aktualisierung) IS NULL OR julianday(Aktualisierung)<julianday($updated));
            """, ("$id", id), ("$previous", previousId), ("$updated", updated));

    private static void AddRosterActivity(SqliteConnection connection, SqliteTransaction transaction, string date, int congregationId, int? speakerId, string text) =>
        ExecuteRoster(connection, transaction, """
            INSERT INTO Activity(Id,Datum,VersammlungId,RednerId,Type,Objekt,Kommentar,Mails)
            SELECT COALESCE(MAX(Id),0)+1,$date,$congregation,$speaker,10,$text,'','' FROM Activity;
            """, ("$date", date), ("$congregation", congregationId), ("$speaker", speakerId), ("$text", text));

    private static void RecordRosterChange<T>(SqliteConnection connection, SqliteTransaction transaction, string kind, int id, string operation, T data) =>
        AppendChange(connection, transaction, kind, StableEntityId(connection, transaction, kind, id.ToString(CultureInfo.InvariantCulture)),
            operation, JsonSerializer.Serialize(data));

    internal static bool IsLegacySpeakerChangeSuperseded(SqliteConnection connection, SqliteTransaction transaction, int speakerId, string createdUtc)
    {
        if (WasSpeakerInRemovedCongregation(connection, transaction, speakerId)) return true;
        var entity = StableEntityId(connection, transaction, "RosterSpeaker", speakerId.ToString(CultureInfo.InvariantCulture));
        using var command = RosterCommand(connection, transaction, """
            SELECT 1 FROM SyncChange WHERE EntityType='RosterSpeaker' AND EntityId=$entity
                AND (Operation='Delete' OR CreatedUtc>=$created) LIMIT 1;
            """, ("$entity", entity), ("$created", createdUtc));
        return command.ExecuteScalar() is not null;
    }

    internal static string? ApplyRosterChange(SqliteConnection connection, SqliteTransaction transaction, JsonElement payload, SyncWireChange change)
    {
        using var newer = RosterCommand(connection, transaction, """
            SELECT 1 FROM SyncChange WHERE EntityType=$type AND EntityId=$entity AND
                (Operation='Delete' OR ($operation<>'Delete' AND (CreatedUtc>$date OR (CreatedUtc=$date AND ChangeId>$change)))) LIMIT 1;
            """, ("$type", change.EntityType), ("$entity", change.EntityId), ("$date", change.CreatedUtc), ("$change", change.ChangeId), ("$operation", change.Operation));
        if (newer.ExecuteScalar() is not null) return null;

        switch (change.EntityType)
        {
            case "Congregation" when change.Operation == "Delete":
                RemoveCongregationRecords(connection, transaction, payload.Deserialize<CongregationRemoval>() ?? throw new JsonException(), log: true);
                break;
            case "Congregation":
                var congregation = payload.Deserialize<CongregationDetails>() ?? throw new JsonException();
                var isNew = ReadCongregation(connection, transaction, congregation.Id) is null;
                WriteCongregation(connection, transaction, congregation);
                AddRosterActivity(connection, transaction, congregation.Updated, congregation.Id, null, isNew ? "Versammlung angelegt" : "Versammlungsdaten geändert");
                break;
            case "OwnCongregation":
                var ownId = payload.GetInt32();
                if (!IsRemovedCongregation(connection, transaction, ownId)) SetOwnCongregation(connection, transaction, ownId);
                break;
            case "RosterSpeaker" when change.Operation == "Delete":
                DeleteRosterSpeaker(connection, transaction, payload.Deserialize<RosterSpeakerRemoval>() ?? throw new JsonException());
                break;
            case "RosterPhoto":
                WriteRosterPhoto(connection, transaction, payload.Deserialize<RosterPhotoChange>() ?? throw new JsonException());
                break;
            case "RosterSpeaker":
                var speaker = payload.Deserialize<RosterSpeakerChange>() ?? throw new JsonException();
                if (IsRemovedCongregation(connection, transaction, speaker.Speaker.CongregationId)
                    || WasSpeakerInRemovedCongregation(connection, transaction, speaker.Speaker.Id)) return null;
                WriteRosterSpeaker(connection, transaction, speaker);
                var photoEntity = StableEntityId(connection, transaction, "RosterPhoto", speaker.Speaker.Id.ToString(CultureInfo.InvariantCulture));
                using (var photo = RosterCommand(connection, transaction, """
                    SELECT PayloadJson FROM SyncChange WHERE EntityType='RosterPhoto' AND EntityId=$entity
                    ORDER BY CreatedUtc DESC,ChangeId DESC LIMIT 1;
                    """, ("$entity", photoEntity)))
                {
                    if (photo.ExecuteScalar() is string previousPhoto)
                        WriteRosterPhoto(connection, transaction, JsonSerializer.Deserialize<RosterPhotoChange>(previousPhoto) ?? throw new JsonException());
                }
                AddRosterActivity(connection, transaction, speaker.Updated, speaker.Speaker.CongregationId, speaker.Speaker.Id,
                    speaker.Activity ?? (speaker.PreviousCongregationId.HasValue ? "Rednerdaten geändert" : "Redner hinzugefügt"));
                break;
        }
        return null;
    }

    private static SqliteCommand RosterCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int ExecuteRoster(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = RosterCommand(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static string ReadRosterText(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? "" : reader.GetString(index);
    private static int? ReadRosterInt(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);
}

public sealed record CongregationDetails(int Id, string Name, int? Circuit, string Address1, string Address2, string Directions,
    int? Distance, string Phone, string Zoom, string Coordinator, string CoordinatorPhone, string CoordinatorMobile,
    string CoordinatorMail, string CoordinatorJw, string Updated, RosterMeeting[] Meetings);

public sealed record RosterMeeting(int Year, int Day, string Time);
public sealed record RosterTalkOption(int Number, string Title, bool IsCurrent)
{
    [JsonIgnore]
    public string Label => string.IsNullOrEmpty(Title) ? $"Vortrag {Number}" : $"{Number} · {Title}";
}

public sealed record RosterTalk(int Number, string Title, int? Song = null, int? AlternateSong = null)
{
    [JsonIgnore]
    public string Label => string.IsNullOrEmpty(Title) ? $"Vortrag {Number}" : $"{Number} · {Title}";
}

public sealed record RosterSpeaker(int Id, int CongregationId, string Name, string Mail, string Phone, string Mobile, string JwMail,
    bool IsElder, bool IsActive, bool CanInvite, int SpacingWeeks, string PrivateInfo, string PublicInfo, byte[]? Photo, RosterTalk[] Talks);

public sealed record RosterDetails(CongregationDetails Congregation, IReadOnlyList<RosterSpeaker> Speakers,
    IReadOnlyList<RosterTalkOption> Catalog, bool IsOwnCongregation, RosterHistory History);

public sealed record RosterHistory(IReadOnlyList<RosterVisit> Incoming, IReadOnlyList<RosterVisit> Outgoing,
    IReadOnlyList<ActivityHistoryItem> Activities);

public sealed record RosterVisit(string Speaker, string Date, string Details);

internal sealed record RosterSpeakerChange(RosterSpeaker Speaker, int? PreviousCongregationId, string Updated, string? Activity = null);
internal sealed record RosterPhotoChange(int Id, byte[]? Photo);
internal sealed record RosterSpeakerRemoval(int Id, int CongregationId, string Name, string Updated);
