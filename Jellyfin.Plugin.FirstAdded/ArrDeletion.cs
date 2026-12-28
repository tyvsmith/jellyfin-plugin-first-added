namespace Jellyfin.Plugin.FirstAdded;

// The native Arr whole-entry webhook payload. DeletedFiles is intent, not completion.
public sealed record ArrDeletion(string EventType, bool DeletedFiles, ArrMovie? Movie = null, ArrSeries? Series = null);
public sealed record ArrMovie(int TmdbId, string? FolderPath, string? ImdbId = null, int Id = 0);
public sealed record ArrSeries(int TvdbId, string? Path, int TmdbId = 0, string? ImdbId = null, int Id = 0);
