using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.FirstAdded;

public sealed record ItemIdentity(string Kind, List<string> Keys);

public static class IdentityBuilder
{
    public static ItemIdentity? Build(BaseItem item, ILibraryManager library) => Build(item, library, out _);

    public static ItemIdentity? Build(BaseItem item, ILibraryManager library, out string? reason)
    {
        reason = null;
        if (item.IsVirtualItem) { reason = "Virtual item"; return null; }
        if (string.IsNullOrWhiteSpace(item.Path)) { reason = "Missing file path"; return null; }
        var keys = new List<string>();
        if (item is Movie)
        {
            AddProviderKeys(keys, "movie", item);
            if (keys.Count == 0) reason = "No valid provider identity";
            return keys.Count == 0 ? null : new("Movie", keys.Order(StringComparer.Ordinal).ToList());
        }
        if (item is not Episode episode) return null;
        if (episode.IndexNumber is not >= 0 || episode.ParentIndexNumber is not >= 0)
        {
            reason = "Missing or invalid episode numbering";
            return null;
        }
        var first = episode.IndexNumber.Value;
        var last = episode.IndexNumberEnd ?? first;
        if (last < first) { reason = "Invalid episode range"; return null; }
        var combined = last > first;
        // A combined file's own provider IDs can describe only its first episode, so ranges
        // identify themselves by series, season and range instead of aliasing one episode.
        if (!combined) AddProviderKeys(keys, "episode", item);
        if (episode.SeriesId == Guid.Empty) { reason = "Waiting for parent series"; return null; }
        if (library.GetItemById(episode.SeriesId) is Series series)
        {
            var seriesKeys = new List<string>();
            AddProviderKeys(seriesKeys, "series", series);
            var range = ":s" + episode.ParentIndexNumber.Value.ToString(CultureInfo.InvariantCulture)
                + ":e" + first.ToString(CultureInfo.InvariantCulture)
                + (combined ? "-e" + last.ToString(CultureInfo.InvariantCulture) : string.Empty);
            foreach (var key in seriesKeys)
                keys.Add("episode:" + key + range);
        }
        if (keys.Count == 0) reason = combined ? "Combined range requires a series provider identity" : "No valid provider identity";
        return keys.Count == 0 ? null : new("Episode", keys.Order(StringComparer.Ordinal).ToList());
    }
    private static void AddProviderKeys(List<string> keys, string kind, BaseItem item)
    {
        foreach (var provider in new[] { MetadataProvider.Tmdb, MetadataProvider.Tvdb })
        {
            var value = item.GetProviderId(provider);
            if (ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                keys.Add(kind + ":" + provider.ToString().ToLowerInvariant() + "=" + id.ToString(CultureInfo.InvariantCulture));
        }
        var imdb = item.GetProviderId(MetadataProvider.Imdb)?.Trim().ToLowerInvariant();
        if (imdb is { Length: > 2 } && imdb.StartsWith("tt", StringComparison.Ordinal) && imdb[2..].All(char.IsAsciiDigit))
            keys.Add(kind + ":imdb=" + imdb);
    }
    // Different short segments can share an episode IMDb ID; only that raw key is weak.
    public static bool IsWeakKey(string key) => key.StartsWith("episode:imdb=", StringComparison.Ordinal);
    public static bool Compatible(IEnumerable<string> existing, IEnumerable<string> incoming)
    {
        var byNamespace = existing.Where(k => !IsWeakKey(k))
            .GroupBy(k => k[..k.LastIndexOf('=')], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        return incoming.Where(k => !IsWeakKey(k))
            .All(k => !byNamespace.TryGetValue(k[..k.LastIndexOf('=')], out var known) || known.Contains(k));
    }
    public static DateTime Utc(DateTime date) => date.Kind == DateTimeKind.Local ? date.ToUniversalTime()
        : DateTime.SpecifyKind(date, DateTimeKind.Utc);
}
