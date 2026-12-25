namespace PromoCodeBot.Catalog;

internal static class CatalogMerge
{
    // Учитываем и архивы сайтов, даже если код ранее не встречался в активном списке.
    internal static PromoCodeSnapshot Combine(IEnumerable<(string Site, PromoCodeSnapshot Snapshot)> results,
        DateTimeOffset now, Action? conflict = null)
    {
        var pages = results.OrderBy(item => item.Site, StringComparer.Ordinal).ToArray();
        var rows = pages.SelectMany(page => page.Snapshot.Codes.Concat(page.Snapshot.ArchivedKeys.Select(key =>
            new PromoCode(key, key.ToUpperInvariant(), null, [], PromoCodeSection.Active, null, null, true)))
            .Select(code => code with { Sources = [page.Site] }));
        var codes = new List<PromoCode>();
        foreach (var group in rows.GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group.OrderByDescending(item => item.IsActiveAt(now))
                .ThenByDescending(item => item.Rewards.Count).ToArray();
            var best = ordered[0];
            if (best.IsActiveAt(now) && ordered.Any(item => !item.IsActiveAt(now)))
            {
                conflict?.Invoke();
            }

            codes.Add(best with
            {
                Sources = Sites(group.SelectMany(item => item.Sources)),
                ExpiresAt = group.Min(item => item.ExpiresAt),
                Region = ordered.Select(item => item.Region).FirstOrDefault(value => value != null),
                SourceDateAdded = ordered.Select(item => item.SourceDateAdded).FirstOrDefault(value => value != null),
                Note = ordered.FirstOrDefault(item => item.Note is not null &&
                    item.IsActiveAt(now) == best.IsActiveAt(now))?.Note,
                Sections = ordered.Where(item => !item.DeclaredExpired)
                    .Aggregate(best.Sections, (sections, item) => sections | item.Sections)
            });
        }

        var game8 = pages.FirstOrDefault(page => page.Site == "game8").Snapshot;
        return new(codes, game8?.AlternativeCodesNote) { PreserveAlternativeCodesNote = game8 is null };
    }

    internal static string[] Sites(IEnumerable<string> sites) =>
        sites.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    internal static PromoCode Update(PromoCode old, PromoCode fresh) => fresh with
    {
        Code = old.Code,
        // Сайты могут перечислять только часть наград. Не складываем количества из разных списков.
        Rewards = fresh.Rewards.Count < old.Rewards.Count ? old.Rewards : fresh.Rewards,
        Sections = old.Sections | fresh.Sections,
        Region = fresh.Region ?? old.Region,
        Note = fresh.Note ?? old.Note,
        SourceDateAdded = fresh.SourceDateAdded ?? old.SourceDateAdded,
        ExpiresAt = old.ExpiresAt < fresh.ExpiresAt ? old.ExpiresAt : fresh.ExpiresAt ?? old.ExpiresAt,
        Sources = Sites(old.Sources.Concat(fresh.Sources))
    };
}
