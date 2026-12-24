using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

internal sealed record MailTemplate(int Id, string Name, string DefaultText, string ExtraFields = "")
{
    public IEnumerable<string> Fields => Regex.Matches(DefaultText, @"\{[^{}]+\}")
        .Select(match => match.Value).Concat(ExtraFields.Split(", ", StringSplitOptions.RemoveEmptyEntries)).Distinct();
}

internal static class MailTemplates
{
    internal static readonly MailTemplate[] All =
    [
        new(1, "Redner anfragen", "Empfänger = {Koordinator Mail}\nBetreff = Redneranfrage\n\nAn Versammlung {Versammlung}\n\nHallo {Koordinator Name},\n\nich würde gerne folgende Redner mit den angegebenen Vorträgen einladen:\n{Liste Redner}\n\nFolgende Termine sind noch frei:\n{Freie Termine}\n\n{Signatur}"),
        new(2, "Liste der Auswärtstermine an Redner", "Empfänger = {Redner Mail}\nBetreff = Vortragseinladungen\n\nHallo,\n\nhier ist die Liste der vereinbarten Auswärtstermine:\n\n{Redner Termine}\n\n{Signatur}"),
        new(3, "Auswärtige Anfrage ablehnen", "Empfänger = {Koordinator Mail}\nBetreff = Rückmeldung zur Redneranfrage\n\nHallo {Koordinator Name},\n\nleider können wir für den {Datum} keinen Redner zusagen.\n\n{Signatur}", "{Redner}, {Vortrag}, {Versammlung}"),
        new(5, "Auswärtige Anfrage bestätigen", "Empfänger = {Koordinator Mail}\nBetreff = Rednerzusage\n\nHallo {Koordinator Name},\n\nwir bestätigen den Redner {Redner} für den {Datum}. Vortrag: {Vortrag}.\n\n{Signatur}", "{Versammlung}"),
        new(6, "Auswärtige Einladung an den Redner", "Empfänger = {Redner Mail}\nBetreff = Einladung zum Vortrag\n\nHallo {Redner Name},\n\nwir bestätigen deinen Vortrag am {Datum} in der Versammlung {Versammlung}.\nVortrag: {Vortrag}\nZusammenkunftszeit: {Versammlung Zusammenkunftszeit}\n\n{Signatur}", "{Redner Versammlung}, {Versammlung Anschrift1}, {Versammlung Anschrift2}, {Versammlung Telefon}, {Versammlung Zoom}"),
        new(8, "An einen Vortrag erinnern", "Empfänger = {MailEmpfänger}\nBetreff = Erinnerung an den Vortrag\n\nHallo {MailName},\n\nich möchte hiermit an folgenden Vortrag erinnern:\nDatum: {Datum}\nRedner: {Redner}\nVortrag: {Vortrag}\nVersammlung: {Versammlung}\n\n{Signatur}", "{Kreis}, {Koordinator Name}, {Koordinator Mail}, {Versammlung Telefon}, {Versammlung Anreise}, {Versammlung Zoom}"),
        new(9, "Auswärtigen Vortrag absagen", "Empfänger = {Koordinator Mail}\nBetreff = Absage des zugesagten Vortrags\n\nHallo {Koordinator Name},\n\nleider muss {Redner} den am {Datum} zugesagten Vortrag absagen.\nVortrag: {Vortrag}\nVersammlung: {Versammlung}\n\nBitte entschuldigt die kurzfristige Änderung.\n\n{Signatur}"),
        new(100, "Signatur", "")
    ];

    internal static string Resolve(int id, string? saved) =>
        string.IsNullOrWhiteSpace(saved) ? All.Single(template => template.Id == id).DefaultText : saved;

    internal static async Task<Dictionary<int, string>> LoadAsync(LegacyDatabaseImporter database)
    {
        using var connection = await OpenAsync(database);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Inhalt FROM Templates WHERE Id IS NOT NULL AND Inhalt IS NOT NULL ORDER BY rowid;";
        using var reader = command.ExecuteReader();
        var values = new Dictionary<int, string>();
        while (reader.Read()) values.TryAdd(reader.GetInt32(0), reader.GetString(1));
        return values;
    }

    internal static async Task SaveAsync(LegacyDatabaseImporter database, IReadOnlyDictionary<int, string> values)
    {
        using var connection = await OpenAsync(database);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Templates WHERE Id=$id; INSERT INTO Templates(Id,Inhalt) VALUES($id,$text);";
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        var content = command.Parameters.Add("$text", SqliteType.Text);
        foreach (var (key, value) in values)
        {
            id.Value = key;
            content.Value = value;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static async Task<SqliteConnection> OpenAsync(LegacyDatabaseImporter database)
    {
        var status = await database.GetStatusAsync();
        if (!status.HasDatabase || status.DatabasePath is null)
            throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = status.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        try { await connection.OpenAsync(); return connection; }
        catch { connection.Dispose(); throw; }
    }
}
