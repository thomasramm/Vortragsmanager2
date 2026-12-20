using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class LegacyDatabaseImporter
{
    private const string DemoKey = "DemoDatabase";

    internal async Task CreateAsync(string congregationName, DayOfWeek meetingDay, TimeSpan meetingTime,
        string deviceName, bool demo = false)
    {
        congregationName = congregationName.Trim();
        if (!demo && (congregationName.Length == 0 || congregationName.Equals("Unbekannt", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Gib den Namen deiner Versammlung ein.");

        await _importLock.WaitAsync();
        var staging = Path.Combine(appDataDirectory, $"setup-{Guid.NewGuid():N}.sqlite3");
        try
        {
            if (HasDatabase) throw new InvalidOperationException("Auf diesem Gerät ist bereits eine Datenbank eingerichtet.");
            Directory.CreateDirectory(appDataDirectory);
            await Task.Run(() =>
            {
                using (var connection = OpenDatabase(staging, SqliteOpenMode.ReadWriteCreate))
                using (var transaction = connection.BeginTransaction())
                {
                    Execute(connection, transaction, ReadBundledText("PlanningDatabaseSchema.sql"));
                    Execute(connection, transaction, """
                        INSERT INTO Parameter(Name,Wert) VALUES ('Version',$version),('MeineVersammlung','1'),('Wochentag',$day);
                        """, ("$version", CurrentLegacyFormatVersion), ("$day", (int)meetingDay));
                    transaction.Commit();
                }

                InitializeLocalDatabase(staging, deviceName, null, CurrentLegacyFormatVersion, Guid.NewGuid().ToString("N"));
                using var database = OpenDatabase(staging, SqliteOpenMode.ReadWrite);
                using var setup = database.BeginTransaction();
                var today = DateTime.Today;
                var catalog = TalkCatalogService.InitializeCatalog(database, setup, ReadBundledText("BundledTalkCatalog.md"));
                if (demo)
                {
                    SetMetadata(database, setup, DemoKey, "1");
                    PopulateDemo(database, setup, catalog, today, meetingDay, meetingTime);
                }
                else
                {
                    AddSetupCongregation(database, setup, 1, congregationName, today.Year, meetingDay, meetingTime);
                }
                setup.Commit();
            });
            File.Move(staging, DatabasePath);
        }
        finally
        {
            try { DeleteIfExists(staging); }
            finally { _importLock.Release(); }
        }
    }

    internal Task<SetupOverview> ReadSetupOverviewAsync() => Task.Run(() =>
    {
        using var connection = OpenDatabase(DatabasePath, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.Id,c.Name,
                (SELECT COUNT(*) FROM Speaker s WHERE TRIM(COALESCE(s.Name,''))<>'' AND s.Name<>'Unbekannt' COLLATE NOCASE),
                COALESCE((SELECT CAST(Wert AS INTEGER) FROM Parameter WHERE Name='Wochentag' LIMIT 1),0)
            FROM (SELECT 1) LEFT JOIN Conregation c
                ON c.Id=(SELECT CAST(Wert AS INTEGER) FROM Parameter WHERE Name='MeineVersammlung' LIMIT 1)
                AND TRIM(COALESCE(c.Name,''))<>'' AND c.Name<>'Unbekannt' COLLATE NOCASE;
            """;
        int? ownId;
        string? name;
        int count, day;
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            ownId = reader.IsDBNull(0) ? null : reader.GetInt32(0);
            name = reader.IsDBNull(1) ? null : reader.GetString(1);
            count = reader.GetInt32(2);
            day = reader.GetInt32(3);
        }

        var today = DateTime.Today;
        command.CommandText = """
            SELECT Datum FROM (
                SELECT Datum FROM Invitation WHERE Status=1
                UNION SELECT Datum FROM Events
            ) WHERE Datum BETWEEN $week AND $lastWeek AND Datum%100 BETWEEN 1 AND 53 ORDER BY Datum LIMIT 2;
            """;
        command.Parameters.AddWithValue("$week", DashboardService.GetWeekKey(today));
        command.Parameters.AddWithValue("$lastWeek", 999853);
        DateTime? nextPlanned = null;
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var date = DashboardService.GetMeetingDate(reader.GetInt32(0), Math.Clamp(day, 0, 6));
                if (date < today) continue;
                nextPlanned = date;
                break;
            }
        return new SetupOverview(ownId, name, count, nextPlanned);
    });

    private static string ReadBundledText(string name)
    {
        using var stream = typeof(LegacyDatabaseImporter).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Die mitgelieferte Datei {name} fehlt.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void AddSetupCongregation(SqliteConnection database, SqliteTransaction setup, int id,
        string name, int year, DayOfWeek day, TimeSpan time, int? circuit = null)
    {
        Execute(database, setup, """
            INSERT INTO Conregation(Id,Name,Kreis) VALUES($id,$name,$circuit);
            INSERT INTO Conregation_Zusammenkunftszeiten(IdConregation,Jahr,Tag,Zeit) VALUES($id,$year,$day,$time);
            """, ("$id", id), ("$name", name), ("$circuit", (object?)circuit ?? DBNull.Value), ("$year", year),
            ("$day", (int)day), ("$time", time.ToString(@"hh\:mm", CultureInfo.InvariantCulture)));
    }

    private static void PopulateDemo(SqliteConnection database, SqliteTransaction setup, IReadOnlyList<CatalogTalk> catalog,
        DateTime today, DayOfWeek meetingDay, TimeSpan meetingTime)
    {
        var random = Random.Shared;
        var towns = new[] { "Auenbrück", "Buchenhain", "Eichenfeld", "Falkenried", "Feldwiesen", "Lindenwerder", "Quellenrode", "Wiesenhorst" };
        var districts = new[] { "Nord", "Süd", "Mitte", "West", "Ost" };
        var firstNames = new[] { "Daniel", "Elias", "Felix", "Jan", "Jonas", "Lukas", "Martin", "Tobias" };
        var lastNames = new[] { "Adler", "Berg", "Fischer", "Hein", "Keller", "Mertens", "Seidel", "Weber" };
        var names = firstNames.SelectMany(first => lastNames.Select(last => $"{first} {last}")).ToArray();
        random.Shuffle(towns);
        random.Shuffle(names);
        var activeTalks = catalog.Where(talk => talk.Number > 0 &&
            CatalogTalk.IsActive(talk.ValidThrough, DateOnly.FromDateTime(today.AddDays(84)))).Select(talk => talk.Number).ToArray();
        var speakerTalks = new Dictionary<int, int[]>();
        var circuit = random.Next(1, 21);
        for (var congregation = 1; congregation <= 5; congregation++)
        {
            var name = $"{towns[congregation - 1]} {districts[random.Next(districts.Length)]}";
            AddSetupCongregation(database, setup, congregation, name, today.Year, meetingDay,
                congregation == 1 ? meetingTime : TimeSpan.FromHours(random.Next(9, 17)), circuit);
            for (var slot = 1; slot <= 4; slot++)
            {
                var speaker = (congregation - 1) * 4 + slot;
                Execute(database, setup, """
                    INSERT INTO Speaker(Id,Name,IdConregation,Altester,Aktiv,Einladen,Abstand)
                    VALUES($id,$name,$congregation,1,1,1,4);
                    """, ("$id", speaker), ("$name", names[speaker - 1]), ("$congregation", congregation));
                random.Shuffle(activeTalks);
                var talks = activeTalks.Take(5).ToArray();
                speakerTalks.Add(speaker, talks);
                foreach (var talk in talks)
                    Execute(database, setup, "INSERT INTO Speaker_Vortrag(IdSpeaker,IdTalk) VALUES($id,$talk);",
                        ("$id", speaker), ("$talk", talk));
            }
        }

        for (var person = 1; person <= 4; person++)
            Execute(database, setup, """
                INSERT INTO Aufgaben(Id,PersonName,IsVorsitz,IsLeser,SpeakerId,Rating) VALUES($id,$name,1,1,$id,1);
                """, ("$id", person), ("$name", names[person - 1]));

        var nextMeeting = today.AddDays(((int)meetingDay - (int)today.DayOfWeek + 7) % 7);
        int Week(int offset) => DashboardService.GetWeekKey(nextMeeting.AddDays(offset * 7));
        int Talk(int speaker)
        {
            var talks = speakerTalks[speaker];
            return talks[random.Next(talks.Length)];
        }

        foreach (var offset in new[] { -12, -10, -8, -6, -4, -2, 0, 1, 3, 5, 9 })
        {
            // These upcoming bookings demonstrate a chair conflict and an absence conflict.
            var speaker = offset switch { 0 => 1, 1 => 2, _ => random.Next(5, 21) };
            Execute(database, setup, """
                INSERT INTO Invitation(IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,ErinnerungsmailGesendet)
                VALUES($speaker,$talk,$congregation,$week,1,$date,0);
                """, ("$speaker", speaker), ("$talk", Talk(speaker)), ("$congregation", (speaker - 1) / 4 + 1),
                ("$week", Week(offset)), ("$date", today.ToString("O")));
        }

        foreach (var (offset, type, name) in new[] { (2, 1, "Dienstwoche"), (6, 3, "Kreiskongress"), (10, 4, "Streaming") })
            Execute(database, setup, "INSERT INTO Events(Typ,Name,Datum) VALUES($type,$name,$week);",
                ("$type", type), ("$name", name), ("$week", Week(offset)));

        foreach (var (offset, speaker, congregation) in new[] { (-5, 1, 2), (0, 4, 3), (3, 3, 2), (7, 2, 5) })
            Execute(database, setup, "INSERT INTO Outside(IdSpeaker,IdConregation,Datum,Reason,IdTalk) VALUES($speaker,$congregation,$week,0,$talk);",
                ("$speaker", speaker), ("$congregation", congregation), ("$week", Week(offset)), ("$talk", Talk(speaker)));

        foreach (var (offset, speaker) in new[] { (1, 2), (1, 3), (3, 4), (4, 4), (8, 1) })
            Execute(database, setup, "INSERT INTO Abwesenheiten(PersonId,Datum) VALUES($speaker,$week);",
                ("$speaker", speaker), ("$week", Week(offset)));

        foreach (var (offset, chair, reader) in new[] { (0, 1, 2), (1, 3, 4), (3, 1, 2), (5, 4, 3) })
            Execute(database, setup, "INSERT INTO Aufgaben_Kalender(Datum,VorsitzId,LeserId) VALUES($week,$chair,$reader);",
                ("$week", Week(offset)), ("$chair", chair), ("$reader", reader));

        var candidate = random.Next(5, 9);
        Execute(database, setup, """
            INSERT INTO Inquiry(Id,IdConregation,Status,AnfrageDatum,Mailtext) VALUES(1,2,0,$date,'Beispiel für eine offene Redneranfrage.');
            INSERT INTO Inquiry_Dates(IdInquiry,Datum) VALUES(1,$week);
            INSERT INTO Inquiry_SpeakerTalk(IdInquiry,IdSpeaker,IdTalk) VALUES(1,$speaker,$talk);
            """, ("$date", today.ToString("O")), ("$week", Week(4)), ("$speaker", candidate), ("$talk", Talk(candidate)));
    }
}

internal sealed record SetupOverview(int? CongregationId, string? CongregationName, int SpeakerCount, DateTime? NextPlannedMeeting);
