using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed class SpeakerRequestService(LegacyDatabaseImporter database)
{
    public async Task<IReadOnlyList<PendingSpeakerRequest>> GetPendingRequestsAsync(CancellationToken token = default)
    {
        var status = await database.GetStatusAsync(token);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var db = Open(status.DatabasePath);
            var meetingDay = Parameter(db, "Wochentag", 0);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT q.Id,c.Id,COALESCE(c.Name,'Versammlung unbekannt'),COALESCE(c.Koordinator,''),q.AnfrageDatum,q.Mailtext,
                    s.Id,COALESCE(s.Name,'Redner unbekannt'),o.IdTalk,t.Thema,o.Datum
                FROM OpenInquiryOptions o JOIN Inquiry q ON q.Id=o.IdInquiry
                JOIN Conregation c ON c.Id=q.IdConregation JOIN Speaker s ON s.Id=o.IdSpeaker
                LEFT JOIN Talks t ON t.Nummer=o.IdTalk WHERE o.Datum IS NOT NULL ORDER BY c.Name,q.AnfrageDatum DESC,s.Name,o.IdTalk,o.Datum;
                """;
            using var reader = cmd.ExecuteReader();
            var options = new List<(PendingSpeakerRequest Candidate, int Week)>();
            while (reader.Read())
            {
                options.Add((new(reader.GetInt32(0), reader.GetString(2), reader.IsDBNull(4) ? "" : reader.GetString(4),
                    reader.IsDBNull(5) ? "" : reader.GetString(5), reader.GetInt32(6), reader.GetString(7),
                    reader.GetInt32(8), reader.IsDBNull(9) ? "" : reader.GetString(9), [],
                    reader.GetInt32(1), reader.GetString(3), meetingDay), reader.GetInt32(10)));
            }

            return (IReadOnlyList<PendingSpeakerRequest>)options.GroupBy(row => (row.Candidate.RequestId, row.Candidate.SpeakerId, row.Candidate.TalkId))
                .Select(group => group.First().Candidate with { WeekKeys = group.Select(row => row.Week).Distinct().ToArray() }).ToArray();
        }, token);
    }

    public async Task RespondAsync(PendingSpeakerRequest request, bool accept, int? weekKey = null, CancellationToken token = default)
    {
        var status = await database.GetStatusAsync(token);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() => SaveResponse(status.DatabasePath, request, accept, accept ? weekKey : null, token), token);
    }

    public async Task<IReadOnlyList<CongregationChoice>> GetOtherCongregationsAsync(CancellationToken token = default)
    {
        var status = await database.GetStatusAsync(token);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var db = Open(status.DatabasePath);
            var own = Parameter(db, "MeineVersammlung", -1);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Id,Name,COALESCE(Koordinator,''),COALESCE(KoordinatorMail,''),COALESCE(KoordinatorJw,''),Kreis,Entfernung FROM Conregation WHERE Id<>$own ORDER BY Name;";
            cmd.Parameters.AddWithValue("$own", own);
            using var reader = cmd.ExecuteReader(); var list = new List<CongregationChoice>();
            while (reader.Read()) list.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetInt32(6)));
            return (IReadOnlyList<CongregationChoice>)list;
        }, token);
    }

    internal async Task<IReadOnlyList<SuggestionGroup>> GetSuggestionsAsync(IReadOnlyCollection<CongregationChoice> congregations,
        IReadOnlyCollection<int> weeks, SpeakerSearchFilters filters, CancellationToken token = default)
    {
        var status = await database.GetStatusAsync(token);
        if (!status.HasDatabase || status.DatabasePath is null || weeks.Count == 0) return [];
        return await Task.Run<IReadOnlyList<SuggestionGroup>>(() =>
        {
            using var db = Open(status.DatabasePath);
            var meetingDay = Parameter(db, "Wochentag", 0);
            var current = WeekKey(DateTime.Today);
            if (MeetingDate(current, meetingDay) > DateTime.Today)
                current = WeekKey(DateTime.Today.AddDays(-7));

            using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                SELECT s.IdConregation,s.Id,s.Name,t.Nummer,t.Thema,COALESCE({TalkCatalogService.ExpirySql},''),
                    (SELECT MAX(i.Datum) FROM Invitation i WHERE i.IdAltester=s.Id AND i.Status=1 AND i.Datum<=$current),
                    (SELECT MAX(i.Datum) FROM Invitation i WHERE i.IdAltester=s.Id AND i.IdVortrag=t.Nummer AND i.Status=1 AND i.Datum<=$current),
                    (SELECT MAX(i.Datum) FROM Invitation i WHERE i.IdVortrag=t.Nummer AND i.Status=1 AND i.Datum<=$current)
                FROM Speaker s JOIN Speaker_Vortrag sv ON sv.IdSpeaker=s.Id JOIN Talks t ON t.Nummer=sv.IdTalk
                WHERE COALESCE(s.Aktiv,1)<>0 AND COALESCE(s.Einladen,1)<>0 AND t.Nummer>0
                    AND NOT EXISTS(SELECT 1 FROM Inquiry_SpeakerTalk ist JOIN Inquiry q ON q.Id=ist.IdInquiry
                        WHERE ist.IdSpeaker=s.Id AND COALESCE(q.Status,0)=0)
                    AND ($hideCongregation=0 OR NOT EXISTS(SELECT 1 FROM Inquiry q WHERE q.IdConregation=s.IdConregation AND COALESCE(q.Status,0)=0))
                    AND ($hideCancelled=0 OR NOT EXISTS(SELECT 1 FROM Cancelation ca WHERE ca.IdSpeaker=s.Id AND ca.Datum>$current))
                    AND ($hideBookedSpeaker=0 OR NOT EXISTS(SELECT 1 FROM Invitation i WHERE i.IdAltester=s.Id AND i.Status=1 AND i.Datum>$current))
                    AND ($hideBookedTalk=0 OR NOT EXISTS(SELECT 1 FROM Invitation i WHERE i.IdVortrag=t.Nummer AND i.Status=1 AND i.Datum>$current))
                    AND ($hideRequested=0 OR NOT EXISTS(SELECT 1 FROM Inquiry_SpeakerTalk ist JOIN Inquiry q ON q.Id=ist.IdInquiry
                        WHERE ist.IdTalk=t.Nummer AND COALESCE(q.Status,0)=0))
                ORDER BY s.Name,t.Nummer;
                """;
            cmd.Parameters.AddWithValue("$current", current);
            cmd.Parameters.AddWithValue("$hideCongregation", filters.HideOpenCongregations);
            cmd.Parameters.AddWithValue("$hideCancelled", filters.HideCancelledSpeakers);
            cmd.Parameters.AddWithValue("$hideBookedSpeaker", filters.HideBookedSpeakers);
            cmd.Parameters.AddWithValue("$hideBookedTalk", filters.HideBookedTalks);
            cmd.Parameters.AddWithValue("$hideRequested", filters.HideRequestedTalks);
            var speakerCutoff = WeekKey(DateTime.Today.AddMonths(-filters.SpeakerMonths));
            var talkCutoff = WeekKey(DateTime.Today.AddMonths(-filters.TalkMonths));
            var allowed = congregations.Where(congregation =>
                                (filters.Circuits.Count == 0 || congregation.Circuit is int circuit && filters.Circuits.Contains(circuit))
                && (filters.Congregations.Count == 0 || filters.Congregations.Contains(congregation.Id))
                && (filters.Distance is null || congregation.Distance is int distance && distance <= filters.Distance.Value))
                .ToDictionary(congregation => congregation.Id);
            var groups = allowed.Keys.ToDictionary(id => id, _ => new Dictionary<int, SuggestedSpeaker>());
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.IsDBNull(0) || !groups.TryGetValue(reader.GetInt32(0), out var group)) continue;
                var speakerId = reader.GetInt32(1);
                var number = reader.GetInt32(3);
                var lastVisit = ReadWeek(reader, 6);
                var lastAnyTalk = ReadWeek(reader, 8);
                if (filters.TalkNumbers.Count > 0 && !filters.TalkNumbers.Contains(number)
                    || filters.SpeakerMonths > 0 && lastVisit >= speakerCutoff
                    || filters.TalkMonths > 0 && lastAnyTalk >= talkCutoff) continue;

                if (!group.TryGetValue(speakerId, out var speaker))
                {
                    speaker = new SuggestedSpeaker(speakerId, reader.GetString(2), DateForWeek(lastVisit));
                    foreach (var week in weeks)
                        if (SpeakerIsAvailable(db, null, speakerId, week))
                            speaker.AvailableWeeks.Add(week);
                    group.Add(speakerId, speaker);
                }
                var expiry = TalkCatalogService.ReadIsoDate(reader.GetString(5));
                var available = speaker.AvailableWeeks.Where(week =>
                    expiry is null || DateOnly.FromDateTime(MeetingDate(week, meetingDay)) <= expiry).ToArray();
                if (available.Length > 0 && speaker.Talks.All(talk => talk.Id != number))
                    speaker.Talks.Add(new(number, reader.IsDBNull(4) ? "" : reader.GetString(4),
                        DateForWeek(ReadWeek(reader, 7)), DateForWeek(lastAnyTalk), available));
            }

            return allowed.Values.Select(congregation => new SuggestionGroup(congregation,
                groups[congregation.Id].Values.Where(speaker => speaker.Talks.Count > 0).ToArray()))
                .Where(group => group.Speakers.Count > 0).ToArray();

            DateTime? DateForWeek(int? week) => week is > 10000 && week.Value % 100 is >= 1 and <= 53 ? MeetingDate(week.Value, meetingDay) : null;
        }, token);
    }

    private static int? ReadWeek(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);

    private static bool SpeakerIsAvailable(SqliteConnection db, SqliteTransaction? tx, int speaker, int week)
    {
        using var busy = db.CreateCommand();
        busy.Transaction = tx;
        busy.CommandText = """
            SELECT 1 FROM Invitation WHERE IdAltester=$speaker AND Datum=$week AND Status=1
            UNION ALL SELECT 1 FROM Outside WHERE IdSpeaker=$speaker AND Datum=$week
            UNION ALL SELECT 1 FROM Abwesenheiten WHERE PersonId=$speaker AND Datum=$week
            UNION ALL SELECT 1 FROM Aufgaben_Kalender ak JOIN Aufgaben a ON a.Id=ak.VorsitzId OR a.Id=ak.LeserId
                WHERE ak.Datum=$week AND a.SpeakerId=$speaker LIMIT 1;
            """;
        busy.Parameters.AddWithValue("$speaker", speaker);
        busy.Parameters.AddWithValue("$week", week);
        return busy.ExecuteScalar() is null;
    }

    private static bool OwnWeekIsFree(SqliteConnection db, SqliteTransaction tx, int week)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT 1 FROM Invitation WHERE Datum=$week UNION ALL SELECT 1 FROM Events WHERE Datum=$week LIMIT 1;";
        command.Parameters.AddWithValue("$week", week);
        return command.ExecuteScalar() is null;
    }

    public async Task<string> PreviewRequestMailAsync(CongregationChoice congregation, IReadOnlyCollection<int> weeks, IReadOnlyCollection<SelectedSuggestion> speakers, CancellationToken token = default)
    {
        var status = await database.GetStatusAsync(token);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        if (weeks.Count == 0 || speakers.Count == 0) throw new InvalidOperationException("Wähle mindestens einen Termin und einen Redner mit Vortrag aus.");
        return await Task.Run(() => BuildRequestMail(status.DatabasePath, congregation, weeks, speakers), token);
    }

    public async Task CreateRequestAsync(CongregationChoice congregation, IReadOnlyCollection<int> weeks, IReadOnlyCollection<SelectedSuggestion> speakers, string mailText, CancellationToken token = default)
    {
        var status = await database.GetStatusAsync(token);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        if (weeks.Count == 0 || speakers.Count == 0) throw new InvalidOperationException("Wähle mindestens einen Termin und einen Redner mit Vortrag aus.");
        await Task.Run(() => SaveRequest(status.DatabasePath, congregation, weeks, speakers, mailText, token), token);
    }

    private static void SaveResponse(string path, PendingSpeakerRequest request, bool accept, int? selectedWeek, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); using var db = Open(path); using var tx = db.BeginTransaction();
        var weeks = InquiryOptions.ReadWeeks(db, tx, request.RequestId, request.SpeakerId, request.TalkId);
        if (weeks.Length == 0) throw new InvalidOperationException("Diese Anfrage wurde bereits beantwortet oder geändert.");
        if (selectedWeek.HasValue && !weeks.Contains(selectedWeek.Value) || accept && !selectedWeek.HasValue)
            throw new InvalidOperationException("Wähle einen der für diesen Redner angefragten Termine.");
        var answeredWeeks = selectedWeek.HasValue ? new[] { selectedWeek.Value } : weeks;
        var inquiryEntityId = GetOrCreateInquiryEntityId(db, tx, request.RequestId);
        var mailText = ReadInquiryMail(db, tx, request.RequestId);
        using var requestData = db.CreateCommand();
        requestData.Transaction = tx;
        requestData.CommandText = "SELECT IdConregation FROM Inquiry WHERE Id=$id;";
        requestData.Parameters.AddWithValue("$id", request.RequestId);
        var congregationId = Convert.ToInt32(requestData.ExecuteScalar() ?? -1);
        string? invitationPayload = null;
        string? invitationEntityId = null;
        if (accept)
        {
            var week = selectedWeek!.Value;
            if (!OwnWeekIsFree(db, tx, week))
                throw new InvalidOperationException("Für diese Woche ist inzwischen bereits ein eigener Eintrag oder ein Ereignis gespeichert.");
            if (!SpeakerIsAvailable(db, tx, request.SpeakerId, week))
                throw new InvalidOperationException("Der Redner ist an diesem Termin bereits gebucht, abwesend oder für eine Aufgabe eingeteilt.");
            var now = DateTimeOffset.UtcNow.ToString("O");
            using (var insert = db.CreateCommand())
            {
                insert.Transaction = tx; insert.CommandText = "INSERT INTO Invitation(IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet) VALUES($speaker,$talk,$congregation,$week,1,$date,'',0);";
                insert.Parameters.AddWithValue("$speaker", request.SpeakerId); insert.Parameters.AddWithValue("$talk", request.TalkId); insert.Parameters.AddWithValue("$congregation", congregationId); insert.Parameters.AddWithValue("$week", week); insert.Parameters.AddWithValue("$date", now); insert.ExecuteNonQuery();
            }
            invitationPayload = JsonSerializer.Serialize(new { Week = week, SpeakerId = request.SpeakerId, TalkId = request.TalkId, CongregationId = congregationId, Status = 1, Activity = new { Type = 5, Mails = mailText } });
            invitationEntityId = StableEntityId(db, tx, "Invitation", $"{week}:{request.SpeakerId}:{request.TalkId}");
        }
        else
        {
            foreach (var week in answeredWeeks)
            {
                using var cancel = db.CreateCommand(); cancel.Transaction = tx;
                cancel.CommandText = "INSERT INTO Cancelation(Datum,IdSpeaker,IdLastStatus) VALUES($week,$speaker,0);";
                cancel.Parameters.AddWithValue("$week", week); cancel.Parameters.AddWithValue("$speaker", request.SpeakerId); cancel.ExecuteNonQuery();
            }
        }

        var inquiryClosed = InquiryOptions.Resolve(db, tx, request.RequestId, request.SpeakerId, request.TalkId, accept, selectedWeek);
        var completionComment = inquiryClosed ? "Die Anfrage ist vollständig beantwortet." : "";
        var datesText = string.Join(", ", answeredWeeks.Select(week => request.FormatWeek(week)));
        var responsePayload = JsonSerializer.Serialize(new
        {
            RequestId = request.RequestId, Accepted = accept, SpeakerId = request.SpeakerId, TalkId = request.TalkId,
            Week = selectedWeek, Weeks = answeredWeeks, CongregationId = congregationId,
            Activity = accept ? null : new { Type = 6, Object = $"Datum: {datesText}", Comment = completionComment, Mails = mailText }
        });
        if (accept)
        {
            InsertActivity(db, tx, 5, congregationId, request.SpeakerId, request.TalkId, selectedWeek, "", completionComment, mailText, DateTime.Now.ToString("O"));
            AppendSyncChange(db, tx, "Invitation", invitationEntityId!, invitationPayload!);
        }
        else
            InsertActivity(db, tx, 6, congregationId, request.SpeakerId, request.TalkId, selectedWeek, $"Datum: {datesText}", completionComment, mailText, DateTime.Now.ToString("O"));

        AppendSyncChange(db, tx, "InquiryOptionResponse", inquiryEntityId, responsePayload);
        tx.Commit();
    }

    private static string BuildRequestMail(string path, CongregationChoice congregation, IReadOnlyCollection<int> weeks, IReadOnlyCollection<SelectedSuggestion> speakers)
    {
        using var db = Open(path);
        using var tx = db.BeginTransaction();
        var meetingDay = Parameter(db, "Wochentag", 0);
        var freeDates = string.Join(", ", weeks.Order().Select(x => MeetingDate(x, meetingDay).ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE"))));
        var speakerList = FormatSpeakerList(weeks, speakers, meetingDay);
        var template = MailTemplates.Resolve(1, ReadTemplate(db, tx, 1, ""));
        var signature = ReadTemplate(db, tx, 100, "");
        tx.Rollback();
        return template.Replace("{Freie Termine}", freeDates).Replace("{Liste Redner}", speakerList)
            .Replace("{Koordinator Mail}", $"{congregation.CoordinatorJw}; {congregation.CoordinatorMail}".Trim(' ', ';'))
            .Replace("{Koordinator Name}", congregation.Coordinator).Replace("{Versammlung}", congregation.Name).Replace("{Signatur}", signature);
    }

    private static string FormatSpeakerList(IReadOnlyCollection<int> weeks, IReadOnlyCollection<SelectedSuggestion> speakers, int meetingDay) =>
        string.Join(Environment.NewLine, speakers.Select(speaker =>
        {
            var dates = speaker.WeekKeys is { } available && available.Count != weeks.Count
                ? $" · Termine: {string.Join(", ", available.Order().Select(week => MeetingDate(week, meetingDay).ToString("dd.MM.yyyy")))}" : "";
            return $"{speaker.SpeakerName}, Vortrag Nr. {speaker.TalkId} ({speaker.TalkTitle}){dates}";
        }));

    private static void SaveRequest(string path, CongregationChoice congregation, IReadOnlyCollection<int> weeks, IReadOnlyCollection<SelectedSuggestion> speakers, string mailText, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); using var db = Open(path); using var tx = db.BeginTransaction();
        var requestId = ScalarInt(db, tx, InquiryOptions.NextIdSql);
        var inquiryEntityId = Guid.NewGuid().ToString("D");
        using (var map = db.CreateCommand())
        {
            map.Transaction = tx; map.CommandText = "INSERT INTO SyncInquiryMap(EntityId,InquiryId) VALUES($entity,$id);";
            map.Parameters.AddWithValue("$entity", inquiryEntityId); map.Parameters.AddWithValue("$id", requestId); map.ExecuteNonQuery();
        }
        var selectedDates = weeks.Distinct().Order().ToArray();
        var meetingDay = Parameter(db, "Wochentag", 0);
        var freeDates = string.Join(", ", selectedDates.Select(x => MeetingDate(x, meetingDay).ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE"))));
        var speakerList = FormatSpeakerList(weeks, speakers, meetingDay);
        var mail = mailText ?? "";
        var comment = $"Anfrage an Versammlung {congregation.Name} am {DateTime.Today:dd.MM.yyyy}" + Environment.NewLine + speakerList;
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx; cmd.CommandText = "INSERT INTO Inquiry(Id,IdConregation,Status,AnfrageDatum,Kommentar,Mailtext) VALUES($id,$congregation,0,$date,$comment,$mail);";
            cmd.Parameters.AddWithValue("$id", requestId); cmd.Parameters.AddWithValue("$congregation", congregation.Id); cmd.Parameters.AddWithValue("$date", DateTime.Today.ToString("O")); cmd.Parameters.AddWithValue("$comment", comment); cmd.Parameters.AddWithValue("$mail", mail); cmd.ExecuteNonQuery();
        }
        foreach (var week in selectedDates) Execute(db, tx, "INSERT INTO Inquiry_Dates(IdInquiry,Datum) VALUES($id,$week);", requestId, week);
        foreach (var speaker in speakers)
        {
            Execute(db, tx, "INSERT INTO Inquiry_SpeakerTalk(IdInquiry,IdSpeaker,IdTalk) VALUES($id,$speaker,$talk);", requestId, speaker.SpeakerId, speaker.TalkId);
            var proposed = (speaker.WeekKeys ?? selectedDates).Distinct().ToArray();
            using var eligibility = db.CreateCommand();
            eligibility.Transaction = tx;
            eligibility.CommandText = $"""
                SELECT COALESCE({TalkCatalogService.ExpirySql},'')
                FROM Speaker s JOIN Speaker_Vortrag sv ON sv.IdSpeaker=s.Id JOIN Talks t ON t.Nummer=sv.IdTalk
                WHERE s.Id=$speaker AND s.IdConregation=$congregation AND t.Nummer=$talk
                    AND COALESCE(s.Aktiv,1)<>0 AND COALESCE(s.Einladen,1)<>0
                    AND NOT EXISTS(SELECT 1 FROM OpenInquiryOptions o WHERE o.IdSpeaker=s.Id AND o.IdInquiry<>$id);
                """;
            eligibility.Parameters.AddWithValue("$speaker", speaker.SpeakerId);
            eligibility.Parameters.AddWithValue("$congregation", congregation.Id);
            eligibility.Parameters.AddWithValue("$talk", speaker.TalkId);
            eligibility.Parameters.AddWithValue("$id", requestId);
            var validThrough = eligibility.ExecuteScalar() as string;
            var expiry = TalkCatalogService.ReadIsoDate(validThrough ?? "");
            if (validThrough is null || proposed.Length == 0 || proposed.Except(selectedDates).Any() ||
                proposed.Any(week => !SpeakerIsAvailable(db, tx, speaker.SpeakerId, week) ||
                    !OwnWeekIsFree(db, tx, week) || expiry is not null && DateOnly.FromDateTime(MeetingDate(week, meetingDay)) > expiry))
                throw new InvalidOperationException($"Die Verfügbarkeit von {speaker.SpeakerName} hat sich geändert. Suche erneut nach Vorschlägen.");
            foreach (var week in proposed) InquiryOptions.Add(db, tx, requestId, speaker.SpeakerId, speaker.TalkId, week);
        }
        var activity = new { Type = 7, Object = $"Termine: {freeDates}", Comment = comment, Mails = mail };
        using (var log = db.CreateCommand())
        {
            log.Transaction = tx; log.CommandText = "INSERT INTO Activity(Id,Datum,VersammlungId,RednerId,VortragId,KalenderDatum,Type,Objekt,Kommentar,Mails) SELECT COALESCE(MAX(Id),0)+1,$date,$congregation,NULL,NULL,$week,7,$object,$comment,$mail FROM Activity;";
            log.Parameters.AddWithValue("$date", DateTime.Now.ToString("O")); log.Parameters.AddWithValue("$congregation", congregation.Id); log.Parameters.AddWithValue("$week", selectedDates.Length == 1 ? selectedDates[0] : DBNull.Value); log.Parameters.AddWithValue("$object", activity.Object); log.Parameters.AddWithValue("$comment", comment); log.Parameters.AddWithValue("$mail", mail); log.ExecuteNonQuery();
        }
        var payload = JsonSerializer.Serialize(new { Id = requestId, CongregationId = congregation.Id, Status = 0, RequestDate = DateTime.Today.ToString("O"), Comment = comment, MailText = mail, Weeks = selectedDates, Speakers = speakers.Select(x => new { x.SpeakerId, x.TalkId, Weeks = x.WeekKeys ?? selectedDates }).ToArray(), Activity = activity });
        using (var journal = db.CreateCommand())
        {
            var sequence = ScalarInt(db, tx, "SELECT CAST(Value AS INTEGER) FROM AppMetadata WHERE [Key]='NextSyncSequence';");
            journal.Transaction = tx; journal.CommandText = "INSERT INTO SyncChange(ChangeId,OriginDeviceId,OriginSequence,EntityType,EntityId,Operation,PayloadJson,CreatedUtc) VALUES($id,$device,$sequence,'InquiryWithOptions',$entity,'Upsert',$payload,$created); UPDATE AppMetadata SET Value=CAST($next AS TEXT) WHERE [Key]='NextSyncSequence';";
            journal.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D")); journal.Parameters.AddWithValue("$device", ScalarString(db, tx, "SELECT Value FROM AppMetadata WHERE [Key]='DeviceId';")); journal.Parameters.AddWithValue("$sequence", sequence); journal.Parameters.AddWithValue("$entity", inquiryEntityId); journal.Parameters.AddWithValue("$payload", payload); journal.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O")); journal.Parameters.AddWithValue("$next", sequence + 1); journal.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void Execute(SqliteConnection db, SqliteTransaction tx, string sql, int id, int value, int? other = null)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; cmd.Parameters.AddWithValue("$id", id);
        if (sql.Contains("$week", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("$week", value);
        if (sql.Contains("$speaker", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("$speaker", value);
        if (sql.Contains("$talk", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("$talk", other ?? 0);
        cmd.ExecuteNonQuery();
    }
    private static string ReadInquiryMail(SqliteConnection db, SqliteTransaction tx, int requestId)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "SELECT COALESCE(Mailtext,'') FROM Inquiry WHERE Id=$id;"; cmd.Parameters.AddWithValue("$id", requestId); return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }
    private static string GetOrCreateInquiryEntityId(SqliteConnection db, SqliteTransaction tx, int requestId)
    {
        using var lookup = db.CreateCommand(); lookup.Transaction = tx; lookup.CommandText = "SELECT EntityId FROM SyncInquiryMap WHERE InquiryId=$id;"; lookup.Parameters.AddWithValue("$id", requestId);
        if (lookup.ExecuteScalar() is string existing) return existing;
        var dataset = ScalarString(db, tx, "SELECT Value FROM AppMetadata WHERE [Key]='DatasetId';");
        var entityId = LegacyInquiryEntityId(dataset, requestId);
        using var insert = db.CreateCommand(); insert.Transaction = tx; insert.CommandText = "INSERT INTO SyncInquiryMap(EntityId,InquiryId) VALUES($entity,$id);"; insert.Parameters.AddWithValue("$entity", entityId); insert.Parameters.AddWithValue("$id", requestId); insert.ExecuteNonQuery();
        return entityId;
    }
    internal static string LegacyInquiryEntityId(string dataset, int requestId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{dataset}|Inquiry|{requestId}"));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }

    private static string StableEntityId(SqliteConnection db, SqliteTransaction tx, string type, string key)
    {
        using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = "SELECT EntityId FROM SyncEntityIdentity WHERE EntityType=$type AND EntityKey=$key;"; command.Parameters.AddWithValue("$type", type); command.Parameters.AddWithValue("$key", key);
        if (command.ExecuteScalar() is string existing) return existing;
        var dataset = ScalarString(db, tx, "SELECT Value FROM AppMetadata WHERE [Key]='DatasetId';"); var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{dataset}|{type}|{key}")); var id = new Guid(bytes.AsSpan(0, 16)).ToString("D");
        command.CommandText = "INSERT INTO SyncEntityIdentity(EntityType,EntityKey,EntityId) VALUES($type,$key,$id);"; command.Parameters.AddWithValue("$id", id); command.ExecuteNonQuery(); return id;
    }
    private static void AppendSyncChange(SqliteConnection db, SqliteTransaction tx, string type, string entityId, string payload)
    {
        var sequence = ScalarInt(db, tx, "SELECT CAST(Value AS INTEGER) FROM AppMetadata WHERE [Key]='NextSyncSequence';");
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO SyncChange(ChangeId,OriginDeviceId,OriginSequence,EntityType,EntityId,Operation,PayloadJson,CreatedUtc) VALUES($id,$device,$sequence,$type,$entity,'Upsert',$payload,$created); UPDATE AppMetadata SET Value=CAST($next AS TEXT) WHERE [Key]='NextSyncSequence';";
        cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D")); cmd.Parameters.AddWithValue("$device", ScalarString(db, tx, "SELECT Value FROM AppMetadata WHERE [Key]='DeviceId';")); cmd.Parameters.AddWithValue("$sequence", sequence); cmd.Parameters.AddWithValue("$type", type); cmd.Parameters.AddWithValue("$entity", entityId); cmd.Parameters.AddWithValue("$payload", payload); cmd.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O")); cmd.Parameters.AddWithValue("$next", sequence + 1); cmd.ExecuteNonQuery();
    }
    private static void InsertActivity(SqliteConnection db, SqliteTransaction tx, int type, int congregation, int speaker, int talk, int? week, string objectText, string comment, string mail, string date)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO Activity(Id,Datum,VersammlungId,RednerId,VortragId,KalenderDatum,Type,Objekt,Kommentar,Mails) SELECT COALESCE(MAX(Id),0)+1,$date,$congregation,$speaker,$talk,$week,$type,$object,$comment,$mail FROM Activity;";
        cmd.Parameters.AddWithValue("$date", date); cmd.Parameters.AddWithValue("$congregation", congregation); cmd.Parameters.AddWithValue("$speaker", speaker); cmd.Parameters.AddWithValue("$talk", talk); cmd.Parameters.AddWithValue("$week", week.HasValue ? week.Value : DBNull.Value); cmd.Parameters.AddWithValue("$type", type); cmd.Parameters.AddWithValue("$object", objectText); cmd.Parameters.AddWithValue("$comment", comment); cmd.Parameters.AddWithValue("$mail", mail); cmd.ExecuteNonQuery();
    }
    private static int ScalarInt(SqliteConnection db, SqliteTransaction tx, string sql) { using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; return Convert.ToInt32(cmd.ExecuteScalar() ?? 0); }
    private static string ScalarString(SqliteConnection db, SqliteTransaction tx, string sql) { using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; return Convert.ToString(cmd.ExecuteScalar()) ?? ""; }
    private static int Parameter(SqliteConnection db, string name, int fallback) { using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT Wert FROM Parameter WHERE Name=$name;"; cmd.Parameters.AddWithValue("$name", name); return int.TryParse(Convert.ToString(cmd.ExecuteScalar()), out var value) ? value : fallback; }
    private static string ReadTemplate(SqliteConnection db, SqliteTransaction tx, int id, string fallback) { using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "SELECT Inhalt FROM Templates WHERE Id=$id;"; cmd.Parameters.AddWithValue("$id", id); return Convert.ToString(cmd.ExecuteScalar()) ?? fallback; }
    private static int WeekKey(DateTime date) { var monday = date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7)); var first = new DateTime(monday.Year,1,1); first = first.AddDays((8-(int)first.DayOfWeek)%7); var week = (int)((monday-first).TotalDays/7)+1; var year = monday.Year; if(monday.Month==1&&week>51)year--; else if(monday.Month==12&&week==1)year++; return year*100+week; }
    private static DateTime MeetingDate(int key, int meetingDay) { var year=key/100; var week=key%100; var first=new DateTime(year,1,1); first=first.AddDays((8-(int)first.DayOfWeek)%7); var offset=meetingDay==0?6:meetingDay-1; return first.AddDays((week-1)*7+offset); }
    private static SqliteConnection Open(string path) { var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path,Pooling=false }.ToString()); db.Open(); return db; }
}

public sealed record CongregationChoice(int Id, string Name, string Coordinator, string CoordinatorMail, string CoordinatorJw, int? Circuit = null, int? Distance = null);
public sealed class SuggestedSpeaker(int id, string name, DateTime? lastVisit)
{
    public int Id { get; } = id;
    public string Name { get; } = name;
    public DateTime? LastVisit { get; } = lastVisit;
    public List<SuggestedTalk> Talks { get; } = [];
    public HashSet<int> AvailableWeeks { get; } = [];
}
internal sealed record SuggestionGroup(CongregationChoice Congregation, IReadOnlyList<SuggestedSpeaker> Speakers);

internal sealed record SpeakerSearchFilters(HashSet<int> Circuits, int? Distance, bool HideOpenCongregations,
    bool HideCancelledSpeakers, bool HideBookedSpeakers, int SpeakerMonths,
    HashSet<int> TalkNumbers, bool HideBookedTalks, bool HideRequestedTalks, int TalkMonths, HashSet<int> Congregations)
{
    internal static SpeakerSearchFilters Default() => new([], null, false, true, true, 6, [], false, false, 0, []);
}

public sealed record SuggestedTalk(int Id, string Title, DateTime? LastBySpeaker, DateTime? LastByAnySpeaker, IReadOnlyList<int> AvailableWeeks)
{
    public string DisplayLabel => $"{Id} · {Title}";
    public string BySpeaker => $"Von diesem Redner: {DateLabel(LastBySpeaker)}";
    public string ByAnySpeaker => $"Von einem beliebigen Redner: {DateLabel(LastByAnySpeaker)}";
    internal static string DateLabel(DateTime? date) => date?.ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE")) ?? "keine Einträge";
}

public sealed record SelectedSuggestion(int SpeakerId, string SpeakerName, int TalkId, string TalkTitle, IReadOnlyList<int>? WeekKeys = null);
public sealed record PendingSpeakerRequest(int RequestId, string Congregation, string RequestDate, string MailText, int SpeakerId,
    string SpeakerName, int TalkId, string TalkTitle, IReadOnlyList<int> WeekKeys, int CongregationId, string Coordinator, int MeetingDay)
{
    public string RequestDateLabel => DateTime.TryParse(RequestDate, out var date) ? date.ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE")) : RequestDate;
    public string DatesLabel => string.Join(", ", WeekKeys.Select(FormatWeek));
    public string SpeakerSummary => $"{SpeakerName} · Vortrag {TalkId}{(string.IsNullOrWhiteSpace(TalkTitle) ? "" : $" · {TalkTitle}")}";
    public string FormatWeek(int weekKey) =>
        DashboardService.GetMeetingDate(weekKey, MeetingDay).ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE"));
}
