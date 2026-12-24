using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class ExternalBookingService(LegacyDatabaseImporter database)
{
    internal static readonly string MeetingDaySql = MeetingValueSql("Tag", "0");

    private static string MeetingValueSql(string column, string fallback) => $"""
        COALESCE((SELECT z.{column} FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=o.IdConregation AND z.Jahr=o.Datum/100 LIMIT 1),
                 (SELECT z.{column} FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=o.IdConregation AND z.Jahr<=o.Datum/100 ORDER BY z.Jahr DESC LIMIT 1),
                 (SELECT z.{column} FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=o.IdConregation ORDER BY z.Jahr LIMIT 1),{fallback})
        """;

    public async Task<IReadOnlyList<ExternalBookingMonth>> GetBookedMonthsAsync(int year, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT o.Datum,o.IdSpeaker,o.IdConregation,COALESCE(s.Name,'Redner unbekannt'),COALESCE(c.Name,'Versammlung unbekannt'),
                       o.IdTalk,COALESCE(t.Thema,''),{MeetingDaySql}
                FROM Outside o LEFT JOIN Speaker s ON s.Id=o.IdSpeaker
                LEFT JOIN Conregation c ON c.Id=o.IdConregation LEFT JOIN Talks t ON t.Nummer=o.IdTalk
                WHERE COALESCE(o.Reason,0)=0 ORDER BY o.Datum,o.IdSpeaker,c.Name;
                """;
            using var reader = command.ExecuteReader();
            var bookings = new List<ExternalBookingCalendarEntry>();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var weekKey = reader.GetInt32(0);
                var date = GetCongregationMeetingDate(weekKey, reader.IsDBNull(7) ? 0 : reader.GetInt32(7));
                if (date.Year != year) continue;
                var speakerId = reader.GetInt32(1);
                var congregationId = reader.GetInt32(2);
                var talkId = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5);
                var talkTitle = reader.IsDBNull(6) ? "" : reader.GetString(6);
                var talk = talkId is null ? "" : $"Vortrag {talkId}{(string.IsNullOrWhiteSpace(talkTitle) ? "" : $" · {talkTitle}")}";
                bookings.Add(new ExternalBookingCalendarEntry(date, weekKey, speakerId, congregationId, talkId, reader.GetString(3), reader.GetString(4), talk));
            }

            var culture = CultureInfo.GetCultureInfo("de-DE");
            return Enumerable.Range(1, 12)
                .Select(month => new ExternalBookingMonth(month, culture.DateTimeFormat.GetMonthName(month), bookings
                    .Where(item => item.Date.Month == month)
                    .GroupBy(item => item.Date.Date)
                    .OrderBy(group => group.Key)
                    .Select(group => new ExternalBookingDay(group.Key, group.OrderBy(item => item.SpeakerName, StringComparer.CurrentCultureIgnoreCase).ToArray()))
                    .ToArray()))
                .ToArray();
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<ExternalSpeakerOption>> GetAvailableSpeakersAsync(int week, CancellationToken cancellationToken = default)
        => await GetAvailableSpeakersAsync(new[] { week }, cancellationToken);

    public async Task<IReadOnlyList<ExternalSpeakerOption>> GetOwnSpeakersAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var ownId = int.TryParse(GetParameter(connection, "MeineVersammlung"), out var id) ? id : -1;
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id,Name FROM Speaker WHERE IdConregation=$own AND COALESCE(Aktiv,1)<>0 ORDER BY Name;";
            command.Parameters.AddWithValue("$own", ownId);
            using var reader = command.ExecuteReader();
            var speakers = new List<ExternalSpeakerOption>();
            while (reader.Read()) speakers.Add(new ExternalSpeakerOption(reader.GetInt32(0), reader.IsDBNull(1) ? "Redner" : reader.GetString(1), "Eigene Versammlung"));
            return (IReadOnlyList<ExternalSpeakerOption>)speakers;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<CongregationOption>> GetAllCongregationsAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id,Name FROM Conregation ORDER BY Name;";
            using var reader = command.ExecuteReader();
            var list = new List<CongregationOption>();
            while (reader.Read()) list.Add(new CongregationOption(reader.GetInt32(0), reader.IsDBNull(1) ? "Versammlung" : reader.GetString(1)));
            return (IReadOnlyList<CongregationOption>)list;
        }, cancellationToken);
    }

    public async Task CancelBookingAsync(ExternalBookingCalendarEntry booking, string reason, string mailText, bool speakerCanceled, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath); using var transaction = connection.BeginTransaction();
            var key = OutsideKey(booking.WeekKey, booking.SpeakerId, booking.CongregationId, booking.TalkId);
            using var delete = connection.CreateCommand(); delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker AND IdConregation=$congregation AND COALESCE(IdTalk,-1)=$talk AND COALESCE(Reason,0)=0;";
            AddBookingParameters(delete, booking.WeekKey, booking.SpeakerId, booking.CongregationId, booking.TalkId);
            if (delete.ExecuteNonQuery() != 1) throw new InvalidOperationException("Die Buchung wurde zwischenzeitlich geändert.");
            AppendSyncChange(connection, transaction, "Outside", StableEntityId(connection, transaction, "Outside", key), JsonSerializer.Serialize(new { Week = booking.WeekKey, SpeakerId = booking.SpeakerId, CongregationId = booking.CongregationId, TalkId = booking.TalkId ?? -1 }), "Delete");
            var details = speakerCanceled ? "Absage durch Redner" : "Absage durch Zielversammlung" + (string.IsNullOrWhiteSpace(reason) ? "" : $": {reason.Trim()}");
            AddBookingActivity(connection, transaction, booking, 11, details, speakerCanceled ? mailText : "");
            AppendSyncChange(connection, transaction, "Activity", Guid.NewGuid().ToString("D"), JsonSerializer.Serialize(new { Week = booking.WeekKey, SpeakerId = booking.SpeakerId, CongregationId = booking.CongregationId, TalkId = booking.TalkId, Activity = new { Type = 11, Object = details, Mails = speakerCanceled ? mailText : "" } }));
            transaction.Commit();
        }, cancellationToken);
    }

    public async Task UpdateBookingAsync(ExternalBookingCalendarEntry previous, int newWeek, int speakerId, int congregationId, int talkId, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath); using var transaction = connection.BeginTransaction();
            using (var collision = connection.CreateCommand())
            {
                collision.Transaction = transaction;
                collision.CommandText = "SELECT 1 FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker AND NOT (Datum=$oldWeek AND IdSpeaker=$oldSpeaker AND IdConregation=$oldCongregation AND COALESCE(IdTalk,-1)=$oldTalk) UNION ALL SELECT 1 FROM Invitation WHERE Datum=$week AND IdAltester=$speaker AND Status=1 UNION ALL SELECT 1 FROM Abwesenheiten WHERE Datum=$week AND PersonId=$speaker LIMIT 1;";
                collision.Parameters.AddWithValue("$week", newWeek); collision.Parameters.AddWithValue("$speaker", speakerId);
                collision.Parameters.AddWithValue("$oldWeek", previous.WeekKey); collision.Parameters.AddWithValue("$oldSpeaker", previous.SpeakerId); collision.Parameters.AddWithValue("$oldCongregation", previous.CongregationId); collision.Parameters.AddWithValue("$oldTalk", previous.TalkId ?? -1);
                if (collision.ExecuteScalar() is not null) throw new InvalidOperationException("Der Redner ist am neuen Termin bereits verplant.");
            }
            var oldKey = OutsideKey(previous.WeekKey, previous.SpeakerId, previous.CongregationId, previous.TalkId);
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction; delete.CommandText = "DELETE FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker AND IdConregation=$congregation AND COALESCE(IdTalk,-1)=$talk AND COALESCE(Reason,0)=0;";
                AddBookingParameters(delete, previous.WeekKey, previous.SpeakerId, previous.CongregationId, previous.TalkId);
                if (delete.ExecuteNonQuery() != 1) throw new InvalidOperationException("Die Buchung wurde zwischenzeitlich geändert.");
            }
            AppendSyncChange(connection, transaction, "Outside", StableEntityId(connection, transaction, "Outside", oldKey), JsonSerializer.Serialize(new { Week = previous.WeekKey, SpeakerId = previous.SpeakerId, CongregationId = previous.CongregationId, TalkId = previous.TalkId ?? -1 }), "Delete");
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction; insert.CommandText = "INSERT INTO Outside(IdSpeaker,IdConregation,Datum,Reason,IdTalk) VALUES($speaker,$congregation,$week,0,$talk);";
                insert.Parameters.AddWithValue("$speaker", speakerId); insert.Parameters.AddWithValue("$congregation", congregationId); insert.Parameters.AddWithValue("$week", newWeek); insert.Parameters.AddWithValue("$talk", talkId); insert.ExecuteNonQuery();
            }
            var key = OutsideKey(newWeek, speakerId, congregationId, talkId);
            var payload = JsonSerializer.Serialize(new { Week = newWeek, SpeakerId = speakerId, CongregationId = congregationId, TalkId = talkId, Reason = 0, Activity = new { Type = 10, Mails = "", Object = "Auswärtige Buchung bearbeitet" } });
            AppendSyncChange(connection, transaction, "Outside", StableEntityId(connection, transaction, "Outside", key), payload);
            var activityBooking = new ExternalBookingCalendarEntry(GetCongregationMeetingDate(newWeek, 0), newWeek, speakerId, congregationId, talkId, "", "", "");
            AddBookingActivity(connection, transaction, activityBooking, 10, "Auswärtige Buchung bearbeitet", "");
            transaction.Commit();
        }, cancellationToken);
    }

    public async Task<string> CreateReminderMailAsync(ExternalBookingCalendarEntry booking, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath); using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(s.Name,''),COALESCE(NULLIF(s.JwMail,''),s.Mail,''),COALESCE(c.Name,''),COALESCE(c.Kreis,0),COALESCE(c.Koordinator,''),COALESCE(c.KoordinatorMail,''),COALESCE(c.KoordinatorJw,''),COALESCE(c.Telefon,''),COALESCE(c.Anreise,''),COALESCE(c.Zoom,''),COALESCE(t.Nummer,0),COALESCE(t.Thema,''),COALESCE((SELECT Inhalt FROM Templates WHERE Id=8 LIMIT 1),''),COALESCE((SELECT Inhalt FROM Templates WHERE Id=100 LIMIT 1),'') FROM Outside o JOIN Speaker s ON s.Id=o.IdSpeaker LEFT JOIN Conregation c ON c.Id=o.IdConregation LEFT JOIN Talks t ON t.Nummer=o.IdTalk WHERE o.Datum=$week AND o.IdSpeaker=$speaker AND o.IdConregation=$congregation AND COALESCE(o.IdTalk,-1)=$talk AND COALESCE(o.Reason,0)=0 LIMIT 1;";
            command.Parameters.AddWithValue("$week", booking.WeekKey); command.Parameters.AddWithValue("$speaker", booking.SpeakerId); command.Parameters.AddWithValue("$congregation", booking.CongregationId); command.Parameters.AddWithValue("$talk", booking.TalkId ?? -1);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("Die Buchung wurde nicht gefunden.");
            var speaker = reader.GetString(0); var mail = reader.GetString(1); var congregation = reader.GetString(2); var coordinator = reader.GetString(4);
            if (string.IsNullOrWhiteSpace(mail)) mail = reader.GetString(6).Length > 0 ? reader.GetString(6) : reader.GetString(5);
            var template = reader.GetString(12);
            template = MailTemplates.Resolve(8, template);
            var date = booking.Date.ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE"));
            var substitutions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["{MailEmpfänger}"] = string.IsNullOrWhiteSpace(mail) ? "unbekannt" : mail, ["{MailName}"] = speaker, ["{Datum}"] = date,
                ["{Redner}"] = speaker, ["{Vortrag}"] = $"{reader.GetInt32(10)} {reader.GetString(11)}", ["{Versammlung}"] = congregation,
                ["{Kreis}"] = reader.GetInt32(3).ToString(CultureInfo.GetCultureInfo("de-DE")), ["{Koordinator Name}"] = coordinator,
                ["{Koordinator Mail}"] = reader.GetString(6).Length > 0 ? reader.GetString(6) : reader.GetString(5), ["{Versammlung Telefon}"] = reader.GetString(7),
                ["{Versammlung Anreise}"] = reader.GetString(8), ["{Versammlung Zoom}"] = reader.GetString(9), ["{Signatur}"] = reader.GetString(13)
            };
            var result = template;
            foreach (var item in substitutions) result = result.Replace(item.Key, item.Value, StringComparison.Ordinal);
            return result;
        }, cancellationToken);
    }

    public async Task<string> CreateCancellationMailAsync(ExternalBookingCalendarEntry booking, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath); using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(s.Name,''),COALESCE(c.Name,''),COALESCE(c.Kreis,0),COALESCE(c.Koordinator,''),COALESCE(c.KoordinatorMail,''),COALESCE(c.KoordinatorJw,''),COALESCE(c.Telefon,''),COALESCE(c.Anreise,''),COALESCE(c.Zoom,''),COALESCE(c.Anschrift1,''),COALESCE(c.Anschrift2,''),COALESCE(t.Nummer,0),COALESCE(t.Thema,''),COALESCE((SELECT Inhalt FROM Templates WHERE Id=100 LIMIT 1),'') FROM Outside o JOIN Speaker s ON s.Id=o.IdSpeaker LEFT JOIN Conregation c ON c.Id=o.IdConregation LEFT JOIN Talks t ON t.Nummer=o.IdTalk WHERE o.Datum=$week AND o.IdSpeaker=$speaker AND o.IdConregation=$congregation AND COALESCE(o.IdTalk,-1)=$talk AND COALESCE(o.Reason,0)=0 LIMIT 1;";
            command.Parameters.AddWithValue("$week", booking.WeekKey); command.Parameters.AddWithValue("$speaker", booking.SpeakerId); command.Parameters.AddWithValue("$congregation", booking.CongregationId); command.Parameters.AddWithValue("$talk", booking.TalkId ?? -1);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("Die Buchung wurde nicht gefunden.");
            var coordinatorMail = string.IsNullOrWhiteSpace(reader.GetString(5)) ? reader.GetString(4) : reader.GetString(5);
            var template = MailTemplates.Resolve(9, ReadTemplate(connection, 9));
            var values = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["{Koordinator Mail}"] = ValueOr(coordinatorMail, "unbekannt"), ["{Koordinator Name}"] = reader.GetString(3),
                ["{Versammlung}"] = reader.GetString(1), ["{Kreis}"] = reader.GetInt32(2).ToString(CultureInfo.GetCultureInfo("de-DE")),
                ["{Versammlung Telefon}"] = reader.GetString(6), ["{Versammlung Anreise}"] = reader.GetString(7), ["{Versammlung Zoom}"] = reader.GetString(8),
                ["{Versammlung Anschrift1}"] = reader.GetString(9), ["{Versammlung Anschrift2}"] = reader.GetString(10),
                ["{Datum}"] = booking.Date.ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE")), ["{Redner}"] = reader.GetString(0),
                ["{Vortrag}"] = $"{reader.GetInt32(11)} {reader.GetString(12)}", ["{Signatur}"] = reader.GetString(13)
            };
            var result = template;
            foreach (var item in values) result = result.Replace(item.Key, item.Value, StringComparison.Ordinal);
            return result;
        }, cancellationToken);
    }

    public async Task LogReminderAsync(ExternalBookingCalendarEntry booking, string mailText, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() => { using var connection = Open(status.DatabasePath); using var transaction = connection.BeginTransaction(); AddBookingActivity(connection, transaction, booking, 9, "Erinnerungsmail erstellt", mailText); AppendSyncChange(connection, transaction, "Activity", Guid.NewGuid().ToString("D"), JsonSerializer.Serialize(new { Week = booking.WeekKey, SpeakerId = booking.SpeakerId, CongregationId = booking.CongregationId, TalkId = booking.TalkId, Activity = new { Type = 9, Object = "Erinnerungsmail erstellt", Mails = mailText } })); transaction.Commit(); }, cancellationToken);
    }

    public async Task<IReadOnlyList<ExternalSpeakerOption>> GetAvailableSpeakersAsync(IReadOnlyCollection<int> weeks, CancellationToken cancellationToken = default)
    {
        if (weeks.Count == 0) return [];
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var ownCongregationId = int.TryParse(GetParameter(connection, "MeineVersammlung"), out var id) ? id : -1;
            if (ownCongregationId < 0)
                throw new InvalidOperationException("Lege zuerst in der Verwaltung eine Versammlung als „Meine Versammlung“ fest.");
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT s.Id,s.Name,c.Name FROM Speaker s LEFT JOIN Conregation c ON c.Id=s.IdConregation WHERE s.IdConregation=$own AND COALESCE(s.Aktiv,1)<>0 AND COALESCE(s.Einladen,1)<>0 ORDER BY s.Name;";
            command.Parameters.AddWithValue("$own", ownCongregationId);
            using var reader = command.ExecuteReader();
            var candidates = new List<(int Id, string Name, string Congregation)>();
            while (reader.Read())
                candidates.Add((reader.GetInt32(0), reader.IsDBNull(1) ? "Redner" : reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2)));
            reader.Close();
            var list = new List<ExternalSpeakerOption>();
            foreach (var candidate in candidates)
            {
                var available = new List<int>();
                foreach (var week in weeks.Distinct())
                {
                    using var busy = connection.CreateCommand();
                    busy.CommandText = "SELECT 1 FROM Invitation WHERE Datum=$week AND IdAltester=$speaker AND Status=1 UNION ALL SELECT 1 FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker UNION ALL SELECT 1 FROM Abwesenheiten WHERE Datum=$week AND PersonId=$speaker UNION ALL SELECT 1 FROM Aufgaben_Kalender ak JOIN Aufgaben a ON a.Id=ak.VorsitzId OR a.Id=ak.LeserId WHERE ak.Datum=$week AND a.SpeakerId=$speaker LIMIT 1;";
                    busy.Parameters.AddWithValue("$week", week); busy.Parameters.AddWithValue("$speaker", candidate.Id);
                    if (busy.ExecuteScalar() is null) available.Add(week);
                }
                if (available.Count > 0) list.Add(new ExternalSpeakerOption(candidate.Id, candidate.Name, candidate.Congregation, available)
                {
                    AvailabilitySummary = string.Join(", ", available.Select(key => $"KW {key % 100:00}"))
                });
            }
            return (IReadOnlyList<ExternalSpeakerOption>)list;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<MeetingDateOption>> GetMeetingDatesForMonthAsync(DateTime month, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var meetingDay = int.TryParse(GetParameter(connection, "Wochentag"), out var ownDay) ? ownDay : 0;
            var result = new List<MeetingDateOption>();
            var first = new DateTime(month.Year, month.Month, 1);
            for (var date = first; date.Month == month.Month; date = date.AddDays(1))
                if ((int)date.DayOfWeek == meetingDay && date.Date >= DateTime.Today)
                    result.Add(new MeetingDateOption(WeekKey(date), date));
            return (IReadOnlyList<MeetingDateOption>)result;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<CongregationOption>> GetCongregationsAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var ownId = int.TryParse(GetParameter(connection, "MeineVersammlung"), out var id) ? id : -1;
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id,Name FROM Conregation WHERE Id<>$own ORDER BY Name;";
            command.Parameters.AddWithValue("$own", ownId);
            using var reader = command.ExecuteReader();
            var list = new List<CongregationOption>();
            while (reader.Read()) list.Add(new CongregationOption(reader.GetInt32(0), reader.IsDBNull(1) ? "Versammlung" : reader.GetString(1)));
            return (IReadOnlyList<CongregationOption>)list;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<TalkChoice>> GetTalksAsync(int speakerId, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT t.Nummer,t.Thema FROM Talks t JOIN Speaker_Vortrag sv ON sv.IdTalk=t.Nummer WHERE sv.IdSpeaker=$speaker AND {TalkCatalogService.ActiveSql} ORDER BY t.Nummer;";
            command.Parameters.AddWithValue("$speaker", speakerId);
            using var reader = command.ExecuteReader();
            var list = new List<TalkChoice>();
            while (reader.Read()) list.Add(new TalkChoice(reader.GetInt32(0), reader.IsDBNull(1) ? "" : reader.GetString(1)));
            return (IReadOnlyList<TalkChoice>)list;
        }, cancellationToken);
    }

    public async Task<ExternalBookingDraft> CreateDraftAsync(int week, DateTime requestedDate, ExternalSpeakerOption speaker, CongregationOption congregation, TalkChoice talk, bool accept, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var values = ReadCongregation(connection, congregation.Id);
            var signature = ReadTemplate(connection, 100);
            var coordinatorTemplate = MailTemplates.Resolve(accept ? 5 : 3, ReadTemplate(connection, accept ? 5 : 3));
            var speakerTemplate = accept ? MailTemplates.Resolve(6, ReadTemplate(connection, 6)) : "";
            var substitutions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["{Versammlung}"] = values.Name,
                ["{Koordinator Mail}"] = string.IsNullOrWhiteSpace(values.CoordinatorJwMail) ? ValueOr(values.CoordinatorMail, "unbekannt") : values.CoordinatorJwMail,
                ["{Koordinator Name}"] = ValueOr(values.Coordinator, "unbekannt"),
                ["{Kreis}"] = values.District,
                ["{Versammlung Telefon}"] = ValueOr(values.Phone, ""),
                ["{Versammlung Anreise}"] = ValueOr(values.Travel, ""),
                ["{Versammlung Zoom}"] = ValueOr(values.Zoom, ""),
                ["{Versammlung Anschrift1}"] = ValueOr(values.Address1, ""),
                ["{Versammlung Anschrift2}"] = ValueOr(values.Address2, ""),
                ["{Datum}"] = requestedDate.ToString("dddd, dd.MM.yyyy", System.Globalization.CultureInfo.GetCultureInfo("de-DE")),
                ["{Redner}"] = speaker.Name,
                ["{Redner Name}"] = speaker.Name,
                ["{Redner Mail}"] = ValueOr(ReadSpeakerMail(connection, speaker.Id), "unbekannt"),
                ["{Redner Versammlung}"] = speaker.Congregation,
                ["{Vortrag}"] = $"({talk.Id}) {talk.Title}",
                ["{Signatur}"] = signature,
                ["{Versammlung Zusammenkunftszeit}"] = ReadMeetingTime(connection, congregation.Id, requestedDate)
            };
            return new ExternalBookingDraft(week, requestedDate, speaker, congregation, talk, accept,
                Apply(coordinatorTemplate, substitutions), Apply(speakerTemplate, substitutions));
        }, cancellationToken);
    }

    public async Task SaveDeclinedRequestAsync(ExternalBookingDraft draft, string coordinatorMail, CancellationToken cancellationToken = default)
    {
        if (draft.IsAcceptance) throw new InvalidOperationException("Der Entwurf enthält eine Zusage.");
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = Open(status.DatabasePath);
            using var transaction = connection.BeginTransaction();
            var mail = coordinatorMail ?? "";
            using (var activity = connection.CreateCommand())
            {
                activity.Transaction = transaction;
                activity.CommandText = "INSERT INTO Activity(Id,Datum,VersammlungId,RednerId,VortragId,KalenderDatum,Type,Objekt,Kommentar,Mails) SELECT COALESCE(MAX(Id),0)+1,$date,$congregation,$speaker,$talk,$week,2,'','',$mails FROM Activity;";
                activity.Parameters.AddWithValue("$date", DateTime.Now.ToString("O")); activity.Parameters.AddWithValue("$congregation", draft.Congregation.Id); activity.Parameters.AddWithValue("$speaker", draft.Speaker.Id);
                activity.Parameters.AddWithValue("$talk", draft.Talk.Id); activity.Parameters.AddWithValue("$week", draft.WeekKey); activity.Parameters.AddWithValue("$mails", mail); activity.ExecuteNonQuery();
            }
            var activityPayload = JsonSerializer.Serialize(new { Week = draft.WeekKey, SpeakerId = draft.Speaker.Id, CongregationId = draft.Congregation.Id, TalkId = draft.Talk.Id, Activity = new { Type = 2, Object = "", Comment = "", Mails = mail } });
            AppendSyncChange(connection, transaction, "Activity", Guid.NewGuid().ToString("D"), activityPayload);
            transaction.Commit();
        }, cancellationToken);
    }

    public async Task SaveAcceptedBookingAsync(ExternalBookingDraft draft, string coordinatorMail, string speakerMail, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = Open(status.DatabasePath);
            using var transaction = connection.BeginTransaction();
            using (var check = connection.CreateCommand())
            {
                check.Transaction = transaction;
                check.CommandText = "SELECT 1 FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker UNION ALL SELECT 1 FROM Invitation WHERE Datum=$week AND IdAltester=$speaker AND Status=1 UNION ALL SELECT 1 FROM Abwesenheiten WHERE Datum=$week AND PersonId=$speaker LIMIT 1;";
                check.Parameters.AddWithValue("$week", draft.WeekKey);
                check.Parameters.AddWithValue("$speaker", draft.Speaker.Id);
                if (check.ExecuteScalar() is not null) throw new InvalidOperationException("Der Redner ist in der Zwischenzeit für diesen Termin bereits verplant oder abwesend.");
            }
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO Outside(IdSpeaker,IdConregation,Datum,Reason,IdTalk) VALUES($speaker,$congregation,$week,0,$talk);";
                insert.Parameters.AddWithValue("$speaker", draft.Speaker.Id);
                insert.Parameters.AddWithValue("$congregation", draft.Congregation.Id);
                insert.Parameters.AddWithValue("$week", draft.WeekKey);
                insert.Parameters.AddWithValue("$talk", draft.Talk.Id);
                insert.ExecuteNonQuery();
            }

            var combinedMail = coordinatorMail + "\r\n=========================" + "\r\n" + speakerMail;
            using (var activity = connection.CreateCommand())
            {
                activity.Transaction = transaction;
                activity.CommandText = "INSERT INTO Activity(Id,Datum,VersammlungId,RednerId,VortragId,KalenderDatum,Type,Objekt,Kommentar,Mails) SELECT COALESCE(MAX(Id),0)+1,$date,$congregation,$speaker,$talk,$week,3,'','',$mails FROM Activity;";
                activity.Parameters.AddWithValue("$date", DateTime.Now.ToString("O"));
                activity.Parameters.AddWithValue("$congregation", draft.Congregation.Id);
                activity.Parameters.AddWithValue("$speaker", draft.Speaker.Id);
                activity.Parameters.AddWithValue("$talk", draft.Talk.Id);
                activity.Parameters.AddWithValue("$week", draft.WeekKey);
                activity.Parameters.AddWithValue("$mails", combinedMail);
                activity.ExecuteNonQuery();
            }

            var key = $"{draft.WeekKey}:{draft.Speaker.Id}:{draft.Congregation.Id}:{draft.Talk.Id}";
            var entityId = StableEntityId(connection, transaction, "Outside", key);
            var payload = JsonSerializer.Serialize(new
            {
                Week = draft.WeekKey, SpeakerId = draft.Speaker.Id, CongregationId = draft.Congregation.Id, TalkId = draft.Talk.Id, Reason = 0,
                Activity = new { Type = 3, Mails = combinedMail }
            });
            AppendSyncChange(connection, transaction, "Outside", entityId, payload);
            transaction.Commit();
        }, cancellationToken);
    }

    private static string StableEntityId(SqliteConnection connection, SqliteTransaction transaction, string type, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EntityId FROM SyncEntityIdentity WHERE EntityType=$type AND EntityKey=$key;";
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$key", key);
        if (command.ExecuteScalar() is string existing) return existing;
        var dataSetId = Metadata(connection, transaction, "DatasetId") ?? "unknown";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{dataSetId}|{type}|{key}"));
        var entityId = new Guid(hash.AsSpan(0, 16)).ToString("D");
        command.CommandText = "INSERT INTO SyncEntityIdentity(EntityType,EntityKey,EntityId) VALUES($type,$key,$id);";
        command.Parameters.AddWithValue("$id", entityId);
        command.ExecuteNonQuery();
        return entityId;
    }

    private static void AppendSyncChange(SqliteConnection connection, SqliteTransaction transaction, string type, string entityId, string payload, string operation = "Upsert")
    {
        var sequence = long.Parse(Metadata(connection, transaction, "NextSyncSequence") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO SyncChange(ChangeId,OriginDeviceId,OriginSequence,EntityType,EntityId,Operation,PayloadJson,CreatedUtc) VALUES($change,$device,$sequence,$type,$entityId,$operation,$payload,$created); UPDATE AppMetadata SET Value=$next WHERE [Key]='NextSyncSequence';";
        command.Parameters.AddWithValue("$change", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$device", Metadata(connection, transaction, "DeviceId") ?? "");
        command.Parameters.AddWithValue("$sequence", sequence);
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$entityId", entityId);
        command.Parameters.AddWithValue("$payload", payload);
        command.Parameters.AddWithValue("$operation", operation);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$next", (sequence + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static string? Metadata(SqliteConnection connection, SqliteTransaction transaction, string key)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT Value FROM AppMetadata WHERE [Key]=$key;"; command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }
    private static string OutsideKey(int week, int speakerId, int congregationId, int? talkId) => $"{week}:{speakerId}:{congregationId}:{talkId ?? -1}";
    private static void AddBookingParameters(SqliteCommand command, int week, int speakerId, int congregationId, int? talkId)
    {
        command.Parameters.AddWithValue("$week", week); command.Parameters.AddWithValue("$speaker", speakerId); command.Parameters.AddWithValue("$congregation", congregationId); command.Parameters.AddWithValue("$talk", talkId ?? -1);
    }
    private static void AddBookingActivity(SqliteConnection connection, SqliteTransaction transaction, ExternalBookingCalendarEntry booking, int type, string details, string mail) =>
        AddActivity(connection, transaction, booking.CongregationId, booking.SpeakerId, booking.TalkId, booking.WeekKey, type, details, mail);

    private static void AddActivity(SqliteConnection connection, SqliteTransaction transaction,
        int? congregation, int? speaker, int? talk, int? week, int type, string details, string mail)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Activity(Id,Datum,VersammlungId,RednerId,VortragId,KalenderDatum,Type,Objekt,Kommentar,Mails) SELECT COALESCE(MAX(Id),0)+1,$date,$congregation,$speaker,$talk,$week,$type,$object,'',$mail FROM Activity;";
        command.Parameters.AddWithValue("$date", DateTime.Now.ToString("O")); command.Parameters.AddWithValue("$congregation", (object?)congregation ?? DBNull.Value); command.Parameters.AddWithValue("$speaker", (object?)speaker ?? DBNull.Value); command.Parameters.AddWithValue("$talk", (object?)talk ?? DBNull.Value); command.Parameters.AddWithValue("$week", (object?)week ?? DBNull.Value); command.Parameters.AddWithValue("$type", type); command.Parameters.AddWithValue("$object", details); command.Parameters.AddWithValue("$mail", mail); command.ExecuteNonQuery();
    }
    private static string GetParameter(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand(); command.CommandText = "SELECT Wert FROM Parameter WHERE Name=$name;"; command.Parameters.AddWithValue("$name", name);
        return command.ExecuteScalar()?.ToString() ?? "";
    }
    private static string ReadTemplate(SqliteConnection connection, int id)
    {
        using var command = connection.CreateCommand(); command.CommandText = "SELECT Inhalt FROM Templates WHERE Id=$id;"; command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar()?.ToString() ?? "";
    }
    private static string ReadSpeakerMail(SqliteConnection connection, int speakerId)
    {
        using var command = connection.CreateCommand(); command.CommandText = "SELECT COALESCE(NULLIF(JwMail,''),Mail,'') FROM Speaker WHERE Id=$id;"; command.Parameters.AddWithValue("$id", speakerId);
        return command.ExecuteScalar()?.ToString() ?? "";
    }
    private static CongregationMailInfo ReadCongregation(SqliteConnection connection, int id)
    {
        using var command = connection.CreateCommand(); command.CommandText = "SELECT Name,Kreis,Anschrift1,Anschrift2,Anreise,Telefon,Koordinator,KoordinatorMail,KoordinatorJw,Zoom,KoordinatorTelefon,KoordinatorMobil FROM Conregation WHERE Id=$id;"; command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Die ausgewählte Versammlung wurde nicht gefunden.");
        return new CongregationMailInfo(Text(reader,0), reader.IsDBNull(1) ? "" : reader.GetInt32(1).ToString(), Text(reader,2), Text(reader,3), Text(reader,4), Text(reader,5), Text(reader,6), Text(reader,7), Text(reader,8), Text(reader,9), Text(reader,10), Text(reader,11));
    }
    private static string ReadMeetingTime(SqliteConnection connection, int congregationId, DateTime date)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Zeit FROM Conregation_Zusammenkunftszeiten WHERE IdConregation=$id AND Jahr=$year AND Tag=$day LIMIT 1;";
        command.Parameters.AddWithValue("$id", congregationId); command.Parameters.AddWithValue("$year", date.Year); command.Parameters.AddWithValue("$day", (int)date.DayOfWeek);
        return command.ExecuteScalar()?.ToString() ?? "";
    }
    private static string Apply(string template, Dictionary<string,string> values)
    {
        foreach (var pair in values) template = template.Replace(pair.Key, pair.Value, StringComparison.Ordinal);
        return template;
    }
    private static int WeekKey(DateTime date)
    {
        var monday = date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7)); var year = monday.Year;
        var firstMonday = new DateTime(year, 1, 1); firstMonday = firstMonday.AddDays((8 - (int)firstMonday.DayOfWeek) % 7);
        var week = (int)((monday - firstMonday).TotalDays / 7) + 1;
        if (monday.Month == 1 && week > 51) year--; else if (monday.Month == 12 && week == 1) year++;
        return year * 100 + week;
    }

    private static DateTime GetCongregationMeetingDate(int weekKey, int meetingDay)
    {
        var year = weekKey / 100;
        var week = weekKey % 100;
        var firstMonday = new DateTime(year, 1, 1);
        firstMonday = firstMonday.AddDays((8 - (int)firstMonday.DayOfWeek) % 7);
        var date = firstMonday.AddDays((week - 1) * 7 + meetingDay - 1);
        return meetingDay == 0 ? date.AddDays(7) : date;
    }
    private static string Text(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? "" : reader.GetString(index);
    private static string ValueOr(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); connection.Open(); return connection;
    }
    private sealed record CongregationMailInfo(string Name, string District, string Address1, string Address2, string Travel,
        string Phone, string Coordinator, string CoordinatorMail, string CoordinatorJwMail, string Zoom, string CoordinatorPhone, string CoordinatorMobile);
}

public sealed record ExternalSpeakerOption(int Id, string Name, string Congregation, IReadOnlyList<int>? AvailableWeekKeys = null)
{
    public string AvailabilitySummary { get; init; } = "";
}
public sealed record MeetingDateOption(int WeekKey, DateTime Date);
public sealed record CongregationOption(int Id, string Name);
public sealed record ExternalBookingDraft(int WeekKey, DateTime RequestedDate, ExternalSpeakerOption Speaker, CongregationOption Congregation, TalkChoice Talk, bool IsAcceptance, string CoordinatorMail, string SpeakerMail);
public sealed record ExternalBookingMonth(int Number, string Name, IReadOnlyList<ExternalBookingDay> Days);
public sealed record ExternalBookingDay(DateTime Date, IReadOnlyList<ExternalBookingCalendarEntry> Bookings);
public sealed record ExternalBookingCalendarEntry(DateTime Date, int WeekKey, int SpeakerId, int CongregationId, int? TalkId, string SpeakerName, string CongregationName, string Talk);
