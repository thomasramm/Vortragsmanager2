using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class LegacyDatabaseImporter
{
    private const string PlanningIndexVersionKey = "PlanningIndexVersion";
    private const string PlanningIndexVersion = "1";

    private static void UpgradePlanningSchema(SqliteConnection database, SqliteTransaction transaction)
    {
        if (ReadMetadata(database, PlanningIndexVersionKey, transaction) == PlanningIndexVersion) return;

        Execute(database, transaction, """
            CREATE TABLE IF NOT EXISTS SyncInquiryMap (EntityId TEXT PRIMARY KEY NOT NULL, InquiryId INTEGER NOT NULL UNIQUE);
            INSERT INTO Talks(Nummer,Thema,Gultig)
                SELECT -1,'Unbekannt',1 WHERE NOT EXISTS(SELECT 1 FROM Talks WHERE Nummer=-1);
            """ + InquiryOptions.Schema + PlanningHistory.Schema);

        Execute(database, transaction, """
            CREATE INDEX IF NOT EXISTS IX_VM_Parameter_Name ON Parameter(Name);
            CREATE INDEX IF NOT EXISTS IX_VM_Speaker_Id ON Speaker(Id);
            CREATE INDEX IF NOT EXISTS IX_VM_Speaker_Congregation ON Speaker(IdConregation);
            CREATE INDEX IF NOT EXISTS IX_VM_Congregation_Id ON Conregation(Id);
            CREATE INDEX IF NOT EXISTS IX_VM_Talks_Nummer ON Talks(Nummer);
            CREATE INDEX IF NOT EXISTS IX_VM_MeetingTimes_Congregation_Year ON Conregation_Zusammenkunftszeiten(IdConregation,Jahr);
            CREATE INDEX IF NOT EXISTS IX_VM_Invitation_Date ON Invitation(Datum);
            CREATE INDEX IF NOT EXISTS IX_VM_Invitation_Speaker_Date ON Invitation(IdAltester,Datum) WHERE Status=1;
            CREATE INDEX IF NOT EXISTS IX_VM_Invitation_Talk_Date ON Invitation(IdVortrag,Datum) WHERE Status=1;
            CREATE INDEX IF NOT EXISTS IX_VM_Events_Date ON Events(Datum);
            CREATE INDEX IF NOT EXISTS IX_VM_Outside_Date ON Outside(Datum);
            CREATE INDEX IF NOT EXISTS IX_VM_Outside_Speaker_Date ON Outside(IdSpeaker,Datum);
            CREATE INDEX IF NOT EXISTS IX_VM_SpeakerTalk_Speaker_Talk ON Speaker_Vortrag(IdSpeaker,IdTalk);
            CREATE INDEX IF NOT EXISTS IX_VM_Absences_Person_Date ON Abwesenheiten(PersonId,Datum);
            CREATE INDEX IF NOT EXISTS IX_VM_Duties_Date ON Aufgaben_Kalender(Datum);
            CREATE INDEX IF NOT EXISTS IX_VM_InquiryDates_Date_Inquiry ON Inquiry_Dates(Datum,IdInquiry);
            CREATE INDEX IF NOT EXISTS IX_VM_InquirySpeakerTalk_Inquiry ON Inquiry_SpeakerTalk(IdInquiry);
            CREATE INDEX IF NOT EXISTS IX_VM_Activity_Id ON Activity(Id);
            """);

        SetMetadata(database, transaction, "LocalSchemaVersion", "2");
        SetMetadata(database, transaction, PlanningIndexVersionKey, PlanningIndexVersion);
    }
}
