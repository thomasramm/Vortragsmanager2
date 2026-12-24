using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class ExternalBookingService
{
    private const int ListMailActivityType = 4;

    internal async Task<string> CreateListMailAsync(IReadOnlyList<ExternalBookingCalendarEntry> bookings)
    {
        var status = await database.GetStatusAsync();
        if (status.DatabasePath is null || bookings.Count == 0)
            throw new InvalidOperationException("Es sind keine Auswärtstermine für die Liste vorhanden.");

        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var german = CultureInfo.GetCultureInfo("de-DE");
            var recipients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var missingAddresses = new List<string>();
            var sections = new List<string>();
            foreach (var group in bookings.GroupBy(booking => booking.SpeakerId)
                .OrderBy(group => group.First().SpeakerName, StringComparer.CurrentCultureIgnoreCase))
            {
                var name = group.First().SpeakerName;
                var address = ReadSpeakerMail(connection, group.Key).Trim();
                if (address.Length == 0 || address.Equals("unbekannt", StringComparison.OrdinalIgnoreCase))
                    missingAddresses.Add(name);
                else recipients.Add(address);

                var section = new StringBuilder(name);
                foreach (var booking in group.OrderBy(item => item.Date))
                {
                    var meetingTime = ReadBookingMeetingTime(connection, booking);
                    var congregation = ReadCongregation(connection, booking.CongregationId);
                    var location = JoinDetails(", ", congregation.Name, congregation.Address1, congregation.Address2);
                    section.AppendLine().AppendLine().Append(booking.Date.ToString("dddd, dd.MM.yyyy", german));
                    if (meetingTime.Length > 0) section.Append(" · ").Append(meetingTime);
                    if (booking.Talk.Length > 0) section.AppendLine().Append(booking.Talk);
                    section.AppendLine().Append(location);
                    var congregationDetails = JoinDetails(" · ", congregation.Phone, congregation.Travel, congregation.Zoom);
                    if (congregationDetails.Length > 0) section.AppendLine().Append(congregationDetails);
                    var coordinator = JoinDetails(" · ", congregation.Coordinator, congregation.CoordinatorJwMail,
                        congregation.CoordinatorMail, congregation.CoordinatorPhone, congregation.CoordinatorMobile);
                    if (coordinator.Length > 0) section.AppendLine().Append("Koordinator: ").Append(coordinator);
                }
                sections.Add(section.ToString());
            }

            var recipientText = string.Join("; ", recipients);
            if (missingAddresses.Count > 0)
                recipientText += Environment.NewLine + "Redner ohne Mailadresse: " + string.Join(", ", missingAddresses);
            return Apply(MailTemplates.Resolve(2, ReadTemplate(connection, 2)), new Dictionary<string, string>
            {
                ["{Redner Mail}"] = recipientText,
                ["{Redner Termine}"] = string.Join(Environment.NewLine + Environment.NewLine, sections),
                ["{Signatur}"] = ReadTemplate(connection, 100)
            });
        });
    }

    internal async Task LogListMailAsync(IReadOnlyList<ExternalBookingCalendarEntry> bookings, string mail)
    {
        var status = await database.GetStatusAsync();
        if (status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var own = int.TryParse(GetParameter(connection, "MeineVersammlung"), out var congregation) ? congregation : -1;
            var speakers = bookings.Select(booking => booking.SpeakerId).Distinct().ToArray();
            var speaker = speakers.Length == 1 ? speakers[0] : -1;
            var details = $"{bookings.Count} Auswärtstermine für {speakers.Length} Redner";
            using var transaction = connection.BeginTransaction();
            AddActivity(connection, transaction, own >= 0 ? own : null, speaker >= 0 ? speaker : null, null, null, ListMailActivityType, details, mail);
            AppendSyncChange(connection, transaction, "Activity", Guid.NewGuid().ToString("D"),
                JsonSerializer.Serialize(new
                {
                    Week = -1, SpeakerId = speaker, CongregationId = own, TalkId = -1,
                    Activity = new { Type = ListMailActivityType, Object = details, Mails = mail }
                }));
            transaction.Commit();
        });
    }

    private static string ReadBookingMeetingTime(SqliteConnection connection, ExternalBookingCalendarEntry booking)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {MeetingValueSql("Zeit", "''")} FROM Outside o
            WHERE o.Datum=$week AND o.IdSpeaker=$speaker AND o.IdConregation=$congregation
                AND COALESCE(o.IdTalk,-1)=$talk AND COALESCE(o.Reason,0)=0
            LIMIT 1;
            """;
        AddBookingParameters(command, booking.WeekKey, booking.SpeakerId, booking.CongregationId, booking.TalkId);
        return command.ExecuteScalar() as string
            ?? throw new InvalidOperationException("Ein Auswärtstermin wurde geändert. Öffne den Kalender erneut und erstelle die Liste neu.");
    }

    private static string JoinDetails(string separator, params string[] values) =>
        string.Join(separator, values.Where(value => !string.IsNullOrWhiteSpace(value)));
}
