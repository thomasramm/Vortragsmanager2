namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class ManagementService
{
    internal static RosterImportPlan PlanRosterImport(RosterDetails roster, IReadOnlyDictionary<string, HashSet<int>> rows)
    {
        var existing = new Dictionary<string, RosterSpeaker>(RosterImport.NameComparer);
        foreach (var speaker in roster.Speakers)
            if (!existing.TryAdd(speaker.Name.Trim(), speaker))
                throw new InvalidOperationException($"Der Name „{speaker.Name}“ ist in dieser Versammlung mehrfach vorhanden. Bitte unterscheide die Namen vor dem Import.");

        var catalog = roster.Catalog.ToDictionary(talk => talk.Number, talk => talk.Title);
        var unknown = rows.Values.SelectMany(numbers => numbers).Where(number => !catalog.ContainsKey(number)).Distinct().Order().ToArray();
        if (unknown.Length > 0)
            throw new InvalidOperationException($"Diese Vortragsnummern fehlen im Vortragskatalog: {string.Join(", ", unknown)}.");

        var changes = new List<RosterImportChange>();
        foreach (var (name, numbers) in rows)
        {
            existing.Remove(name, out var previous);
            var oldTalks = previous?.Talks ?? [];
            var added = numbers.Except(oldTalks.Select(talk => talk.Number)).Order()
                .Select(number => new RosterTalk(number, catalog[number])).ToArray();
            var removed = oldTalks.Count(talk => !numbers.Contains(talk.Number));
            if (previous is null || added.Length > 0 || removed > 0)
                changes.Add(new(name, previous, oldTalks.Where(talk => numbers.Contains(talk.Number)).Concat(added).ToArray(),
                    added.Length, removed));
        }
        return new(changes, existing.Values.ToArray());
    }

    internal Task ApplyRosterImportAsync(RosterDetails preview, IReadOnlyDictionary<string, HashSet<int>> rows, bool deleteMissing) =>
        UseRosterDatabaseAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var id = preview.Congregation.Id;
            var congregation = ReadCongregation(connection, transaction, id);
            var catalog = ReadTalkCatalog(connection, transaction);
            var speakers = ReadRosterSpeakers(connection, transaction, catalog, id);
            if (congregation is null || congregation.Name != preview.Congregation.Name ||
                !speakers.OrderBy(item => item.Id).Select(item => (item.Id, item.Name, Talks: string.Join(",", item.Talks.Select(talk => talk.Number).Order())))
                    .SequenceEqual(preview.Speakers.OrderBy(item => item.Id).Select(item => (item.Id, item.Name, Talks: string.Join(",", item.Talks.Select(talk => talk.Number).Order())))))
                throw new InvalidOperationException("Die Rednerliste wurde seit der Vorschau geändert. Starte den Import erneut.");

            var plan = PlanRosterImport(preview with { Congregation = congregation, Catalog = catalog, Speakers = speakers }, rows);
            foreach (var change in plan.Changes)
            {
                var speaker = change.Previous is { } current
                    ? current with { Talks = change.Talks }
                    : new RosterSpeaker(NewSpeakerId(connection, transaction), id, change.Name, "", "", "", "",
                        false, true, true, 4, "", "", null, change.Talks);
                SaveRosterSpeakerChange(connection, transaction, change.Previous, speaker, "Rednerliste importiert");
            }
            if (deleteMissing)
            {
                foreach (var speaker in plan.Missing)
                {
                    var removal = new RosterSpeakerRemoval(speaker.Id, id, speaker.Name, DateTime.Now.ToString("O"));
                    DeleteRosterSpeaker(connection, transaction, removal);
                    RecordRosterChange(connection, transaction, "RosterSpeaker", speaker.Id, "Delete", removal);
                }
            }
            transaction.Commit();
            return true;
        });
}

internal sealed record RosterImportChange(string Name, RosterSpeaker? Previous, RosterTalk[] Talks, int Added, int Removed);
internal sealed record RosterImportPlan(IReadOnlyList<RosterImportChange> Changes, IReadOnlyList<RosterSpeaker> Missing);
