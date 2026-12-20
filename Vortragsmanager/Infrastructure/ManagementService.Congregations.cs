using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class ManagementService
{
    public Task RemoveCongregationAsync(int id, string expectedName) => UseRosterDatabaseAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        var current = ReadCongregation(connection, transaction, id);
        if (current is null || current.Name != expectedName)
            throw new InvalidOperationException("Die Versammlung wurde zwischenzeitlich geändert. Wähle sie erneut aus.");
        var removal = new CongregationRemoval(id, current.Name, DateTime.Now.ToString("O"), CongregationSpeakerIds(connection, transaction, id));
        RemoveCongregationRecords(connection, transaction, removal, log: true);
        RecordRosterChange(connection, transaction, "Congregation", id, "Delete", removal);
        transaction.Commit();
        return true;
    });

    private static int[] CongregationSpeakerIds(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        using var command = RosterCommand(connection, transaction, "SELECT DISTINCT Id FROM Speaker WHERE IdConregation=$id AND Id IS NOT NULL;", ("$id", id));
        using var reader = command.ExecuteReader();
        var speakers = new List<int>();
        while (reader.Read()) speakers.Add(reader.GetInt32(0));
        return speakers.ToArray();
    }

    private static void RemoveCongregationRecords(SqliteConnection connection, SqliteTransaction transaction, CongregationRemoval removal, bool log)
    {
        var unknown = FindOrCreateUnknown(connection, transaction, "Conregation", null);
        if (removal.Id == unknown) throw new InvalidOperationException("Die Versammlung „Unbekannt“ ist ein Platzhalter und kann nicht gelöscht werden.");

        ExecuteRoster(connection, transaction, "DELETE FROM Invitation WHERE IdConregation=$id AND COALESCE(Status,0)=0;", ("$id", removal.Id));
        var ids = removal.SpeakerIds.Union(CongregationSpeakerIds(connection, transaction, removal.Id)).ToArray();
        if (ids.Length > 0)
        {
            var anonymousSpeaker = FindOrCreateUnknown(connection, transaction, "Speaker", unknown);
            foreach (var id in ids.Where(id => id != anonymousSpeaker))
            {
                ReplaceRemovedSpeakerReferences(connection, transaction, id, anonymousSpeaker, unknown);
                ExecuteRoster(connection, transaction,
                    "DELETE FROM Speaker_Vortrag WHERE IdSpeaker=$id; DELETE FROM Speaker WHERE Id=$id;", ("$id", id));
            }
        }

        ExecuteRoster(connection, transaction, """
            UPDATE Invitation SET IdConregation=$unknown WHERE IdConregation=$id;
            UPDATE Outside SET IdConregation=$unknown WHERE IdConregation=$id;
            UPDATE Activity SET VersammlungId=$unknown WHERE VersammlungId=$id;
            DELETE FROM SyncInquiryMap WHERE InquiryId IN (SELECT Id FROM Inquiry WHERE IdConregation=$id);
            DELETE FROM Inquiry_Dates WHERE IdInquiry IN (SELECT Id FROM Inquiry WHERE IdConregation=$id);
            DELETE FROM Inquiry_SpeakerTalk WHERE IdInquiry IN (SELECT Id FROM Inquiry WHERE IdConregation=$id);
            DELETE FROM Inquiry WHERE IdConregation=$id;
            DELETE FROM Conregation_Zusammenkunftszeiten WHERE IdConregation=$id;
            DELETE FROM Conregation WHERE Id=$id AND COALESCE(Name,'')<>'Unbekannt' COLLATE NOCASE;
            """, ("$id", removal.Id), ("$unknown", unknown));
        if (IsOwnCongregation(connection, transaction, removal.Id))
            WriteRosterParameter(connection, transaction, "MeineVersammlung", -1);
        if (log) AddRosterActivity(connection, transaction, removal.Updated, unknown, null, $"Versammlung gelöscht: {removal.Name}");
    }

    internal static void ReconcileRemovedCongregations(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = RosterCommand(connection, transaction, """
            SELECT PayloadJson FROM SyncChange WHERE EntityType='Congregation' AND Operation='Delete';
            """);
        var removals = new List<CongregationRemoval>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                removals.Add(JsonSerializer.Deserialize<CongregationRemoval>(reader.GetString(0)) ?? throw new JsonException());
        foreach (var removal in removals) RemoveCongregationRecords(connection, transaction, removal, log: false);
    }

    private static bool IsRemovedCongregation(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        using var command = RosterCommand(connection, transaction, """
            SELECT 1 FROM SyncChange WHERE EntityType='Congregation' AND Operation='Delete'
                AND json_extract(PayloadJson,'$.Id')=$id LIMIT 1;
            """, ("$id", id));
        return command.ExecuteScalar() is not null;
    }

    private static bool WasSpeakerInRemovedCongregation(SqliteConnection connection, SqliteTransaction transaction, int id)
    {
        using var command = RosterCommand(connection, transaction, """
            SELECT 1 FROM SyncChange, json_each(SyncChange.PayloadJson,'$.SpeakerIds') AS s
            WHERE EntityType='Congregation' AND Operation='Delete' AND s.value=$id LIMIT 1;
            """, ("$id", id));
        return command.ExecuteScalar() is not null;
    }

    private sealed record CongregationRemoval(int Id, string Name, string Updated, int[] SpeakerIds);
}
