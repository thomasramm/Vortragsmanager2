using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

internal static class InquiryOptions
{
    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS InquiryOption (
            IdInquiry INTEGER NOT NULL, IdSpeaker INTEGER NOT NULL, IdTalk INTEGER NOT NULL, Datum INTEGER NOT NULL,
            PRIMARY KEY(IdInquiry,IdSpeaker,IdTalk,Datum)
        );
        CREATE TRIGGER IF NOT EXISTS RemoveFinishedInquiryOptions AFTER DELETE ON Inquiry
        BEGIN
            DELETE FROM InquiryOption WHERE IdInquiry=OLD.Id;
        END;
        CREATE VIEW IF NOT EXISTS OpenInquiryOptions AS
        SELECT DISTINCT q.Id AS IdInquiry,st.IdSpeaker,COALESCE(st.IdTalk,-1) AS IdTalk,d.Datum
        FROM Inquiry q JOIN Inquiry_SpeakerTalk st ON st.IdInquiry=q.Id JOIN Inquiry_Dates d ON d.IdInquiry=q.Id
        WHERE COALESCE(q.Status,0)=0
            AND (EXISTS(SELECT 1 FROM InquiryOption o WHERE o.IdInquiry=q.Id AND o.IdSpeaker=st.IdSpeaker AND o.IdTalk=COALESCE(st.IdTalk,-1) AND o.Datum=d.Datum)
                 OR NOT EXISTS(SELECT 1 FROM InquiryOption o WHERE o.IdInquiry=q.Id));
        """;

    internal const string NextIdSql = """
        SELECT MAX(COALESCE((SELECT MAX(Id) FROM Inquiry),0),
                   COALESCE((SELECT MAX(InquiryId) FROM SyncInquiryMap),0)) + 1;
        """;

    internal static void Add(SqliteConnection db, SqliteTransaction tx, int request, int speaker, int talk, int week) =>
        Run(db, tx, "INSERT OR IGNORE INTO InquiryOption(IdInquiry,IdSpeaker,IdTalk,Datum) VALUES($id,$speaker,$talk,$week);",
            request, speaker, talk, week);

    internal static int[] ReadWeeks(SqliteConnection db, SqliteTransaction tx, int request, int speaker, int talk)
    {
        using var select = Command(db, tx, """
            SELECT Datum FROM OpenInquiryOptions WHERE IdInquiry=$id AND IdSpeaker=$speaker AND IdTalk=$talk ORDER BY Datum;
            """, request, speaker, talk, 0);
        using var reader = select.ExecuteReader();
        var weeks = new List<int>();
        while (reader.Read()) weeks.Add(reader.GetInt32(0));
        return weeks.ToArray();
    }

    internal static bool Resolve(SqliteConnection db, SqliteTransaction tx, int request, int speaker, int talk,
        bool accepted, int? week, bool entireSpeaker = false)
    {
        Run(db, tx, """
            INSERT OR IGNORE INTO InquiryOption(IdInquiry,IdSpeaker,IdTalk,Datum)
            SELECT IdInquiry,IdSpeaker,IdTalk,Datum FROM OpenInquiryOptions WHERE IdInquiry=$id;
            """, request, speaker, talk, 0);

        var filter = entireSpeaker ? "IdSpeaker=$speaker" : "IdSpeaker=$speaker AND IdTalk=$talk";
        if (accepted)
            Run(db, tx, $"DELETE FROM InquiryOption WHERE IdInquiry=$id AND (({filter}) OR Datum=$week);",
                request, speaker, talk, week!.Value);
        else if (week.HasValue)
            Run(db, tx, $"DELETE FROM InquiryOption WHERE IdInquiry=$id AND {filter} AND Datum=$week;",
                request, speaker, talk, week.Value);
        else
            Run(db, tx, $"DELETE FROM InquiryOption WHERE IdInquiry=$id AND {filter};", request, speaker, talk, 0);

        Run(db, tx, """
            DELETE FROM InquiryOption WHERE IdInquiry=$id
                AND NOT EXISTS(SELECT 1 FROM Inquiry_SpeakerTalk st WHERE st.IdInquiry=$id
                    AND st.IdSpeaker=InquiryOption.IdSpeaker AND COALESCE(st.IdTalk,-1)=InquiryOption.IdTalk);
            DELETE FROM Inquiry_SpeakerTalk WHERE IdInquiry=$id
                AND NOT EXISTS(SELECT 1 FROM InquiryOption o WHERE o.IdInquiry=$id
                    AND o.IdSpeaker=Inquiry_SpeakerTalk.IdSpeaker AND o.IdTalk=COALESCE(Inquiry_SpeakerTalk.IdTalk,-1));
            DELETE FROM Inquiry_Dates WHERE IdInquiry=$id
                AND NOT EXISTS(SELECT 1 FROM InquiryOption o WHERE o.IdInquiry=$id AND o.Datum=Inquiry_Dates.Datum);
            """, request, speaker, talk, 0);
        return Run(db, tx, "DELETE FROM Inquiry WHERE Id=$id AND NOT EXISTS(SELECT 1 FROM InquiryOption WHERE IdInquiry=$id);",
            request, speaker, talk, 0) > 0;
    }

    private static int Run(SqliteConnection db, SqliteTransaction tx, string sql, int request, int speaker, int talk, int week)
    {
        using var command = Command(db, tx, sql, request, speaker, talk, week);
        return command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql, int request, int speaker, int talk, int week)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", request);
        command.Parameters.AddWithValue("$speaker", speaker);
        command.Parameters.AddWithValue("$talk", talk);
        command.Parameters.AddWithValue("$week", week);
        return command;
    }
}
