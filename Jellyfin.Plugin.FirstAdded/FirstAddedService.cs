using SortOrder = Jellyfin.Database.Implementations.Enums.SortOrder;
using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.FirstAdded.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.FirstAdded;

public sealed record DatePreview(string ItemId, string Name, DateTime CurrentDateUtc,
    DateTime? FirstAddedUtc, string Action,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);
public sealed record RunResult(int Recorded, int Restored, int Skipped);

/// <summary>Serializes settings, ledger changes and repository writes through the plugin gate.</summary>
public sealed class FirstAddedService
{
    private readonly ILibraryManager _library;
    private readonly ILedgerStore _store;
    private readonly Func<PluginConfiguration> _configuration;
    private LedgerState? _state;
    private readonly TimeProvider _clock;
    private static readonly TimeSpan Grace = TimeSpan.FromHours(2);
    private sealed class CapturedEdit(DateTime date) { public DateTime Date { get; } = date; }
    private readonly ConcurrentDictionary<Guid, CapturedEdit> _edits = new();
    public void CaptureEdit(Guid id, DateTime date, ItemUpdateType reason)
    {
        if (reason.HasFlag(ItemUpdateType.MetadataEdit)) _edits[id] = new(date);
    }
    private Dictionary<string, List<AddedRecord>> _index = new(StringComparer.Ordinal);

    public FirstAddedService(ILibraryManager library, ILedgerStore store)
        : this(library, store, () => Plugin.Instance!.Configuration) { }
    public FirstAddedService(ILibraryManager library, ILedgerStore store, Func<PluginConfiguration> configuration, TimeProvider? clock = null)
    { _library = library; _store = store; _configuration = configuration; _clock = clock ?? TimeProvider.System; }

    private LedgerState State
    {
        get
        {
            if (_state is null)
            {
                _state = _store.Load();
                _index = _state.Records.Values.SelectMany(r => r.Keys.Select(k => (k, r)))
                    .GroupBy(x => x.k, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Select(x => x.r).DistinctBy(r => r.Id).ToList(), StringComparer.Ordinal);
            }
            return _state;
        }
    }
    private async Task<T> Exclusive<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await Plugin.MutationGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        catch { _state = null; throw; } // A failed save is never mistaken for durable state.
        finally { Plugin.MutationGate.Release(); }
    }
    private IReadOnlyList<BaseItem> Items() => _library.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
        Recursive = true,
        // Virtual placeholders, such as missing episodes, are never eligible for preservation.
        IsVirtualItem = false,
    });
    private List<string> Scopes(BaseItem item, string kind)
    {
        var config = _configuration();
        if ((kind == "Movie" && !config.IncludeMovies)
            || (kind == "Episode" && !config.IncludeEpisodes)) return new();
        return _library.GetCollectionFolders(item).Select(f => f.Id.ToString("N"))
            .Where(id => config.LibraryIds.Contains(id, StringComparer.Ordinal))
            .Select(id => id + ":" + kind).Distinct(StringComparer.Ordinal).ToList();
    }
    private List<string> Scopes(BaseItem item, ItemIdentity identity) => Scopes(item, identity.Kind);
    private IEnumerable<AddedRecord> Lookup(string key) =>
        _index.TryGetValue(key, out var records) ? records : Enumerable.Empty<AddedRecord>();
    private (AddedRecord? Record, bool Conflict, string? Reason) Match(BaseItem item, ItemIdentity identity)
    {
        _ = State;
        var strong = identity.Keys.Where(k => !IdentityBuilder.IsWeakKey(k)).ToList();
        var weak = identity.Keys.Where(IdentityBuilder.IsWeakKey).ToList();
        var matches = strong.SelectMany(Lookup).DistinctBy(r => r.Id).ToList();
        if (matches.Count > 1) return (null, true, "Multiple saved records match this identity");
        var record = matches.SingleOrDefault();
        var id = Id(item);
        State.Observations.TryGetValue(id, out var prior);
        var priorId = prior?.RecordId;
        // Recover a pending journal if the write was interrupted before its observation was saved.
        if (priorId is null && weak.Count > 0 && State.Writes.TryGetValue(id, out var write)
            && !write.ManualOverride && (write.PendingWrite || write.PendingRollback))
            priorId = write.RecordId;
        if (record is not null)
        {
            if (!IdentityBuilder.Compatible(record.Keys, strong)) return (null, true, "Provider IDs conflict with the saved record");
        }
        else if (weak.Count > 0)
        {
            if (priorId is not null)
                record = weak.SelectMany(Lookup).FirstOrDefault(r => r.Id == priorId
                    && (strong.Count == 0 || r.Keys.All(IdentityBuilder.IsWeakKey)));
            else if (strong.Count == 0)
                // A raw IMDb alias cannot identify an unobserved item, even when a record owns it.
                return (null, true, "Episode IMDb ID alone is not sufficient to identify this item");
        }
        if (priorId is not null && record?.Id != priorId) return (null, true, "Item identity changed since it was recorded");
        return (record, false, null);
    }
    private void AddKeys(AddedRecord record, ItemIdentity identity)
    {
        foreach (var key in identity.Keys.Where(k => !record.Keys.Contains(k, StringComparer.Ordinal)))
        {
            record.Keys.Add(key);
            if (!_index.TryGetValue(key, out var records)) _index[key] = records = new();
            if (!records.Contains(record)) records.Add(record);
        }
    }
    private AddedRecord Add(ItemIdentity identity, DateTime date)
    {
        var record = new AddedRecord { FirstAddedUtc = date };
        State.Records.Add(record.Id, record);
        AddKeys(record, identity);
        return record;
    }
    private static bool ValidDate(DateTime date) => date > DateTime.UnixEpoch && date <= DateTime.UtcNow.AddDays(1);
    private static string Id(BaseItem item) => item.Id.ToString("N");
    private static DateTime Date(BaseItem item) => IdentityBuilder.Utc(item.DateCreated);
    private bool StillMatches(BaseItem item, ItemIdentity identity, DateTime observed)
    {
        var current = IdentityBuilder.Build(item, _library);
        return !item.IsLocked && Date(item) == observed && current is not null
            && current.Keys.SequenceEqual(identity.Keys, StringComparer.Ordinal);
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    // Only direct children of configured library roots are accepted. A missing or empty
    // root may be an unavailable mount, so never confirm a deletion in that state.
    private (string Scope, string[] Roots)? DeletionScope()
    {
        var config = _configuration();
        var folders = _library.GetVirtualFolders()
            .Where(f => config.LibraryIds.Contains(f.ItemId, StringComparer.Ordinal)).ToList();
        if (config.LibraryIds.Count == 0 || folders.Select(f => f.ItemId).Distinct().Count() != config.LibraryIds.Distinct().Count()
            || folders.Any(f => f.Locations is null || f.Locations.Length == 0)) return null;
        var roots = folders.SelectMany(f => f.Locations).Select(Path.GetFullPath)
            .Select(Path.TrimEndingDirectorySeparator).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var scope = string.Join("|", config.LibraryIds.Order(StringComparer.Ordinal))
            + "|" + config.IncludeMovies + "|" + config.IncludeEpisodes + "|" + string.Join("|", roots);
        return (scope, roots);
    }
    private static bool RootsAvailable(string[] roots)
    {
        try { return roots.All(root => Directory.EnumerateFileSystemEntries(root).Any()); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    private static bool FolderAbsent(string folder)
    {
        try
        {
            return !Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(folder)!)
                .Any(entry => string.Equals(entry, folder, StringComparison.Ordinal));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    private static string? TitleFolder(string? path, string[] roots)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        var full = Path.GetFullPath(path);
        foreach (var root in roots.OrderByDescending(r => r.Length))
        {
            var prefix = root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var separator = full.IndexOf(Path.DirectorySeparatorChar, prefix.Length);
            if (separator > prefix.Length) return full[..separator];
        }
        return null;
    }
    private static bool AddFolder(List<string> folders, string folder)
    {
        if (folders.Contains(folder, StringComparer.Ordinal)) return false;
        folders.Add(folder);
        return true;
    }
    private static bool ProviderAgrees(AddedRecord record, string prefix, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return true;
        return record.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .All(k => k == prefix + id || k.StartsWith(prefix + id + ":", StringComparison.Ordinal));
    }
    private bool HasPendingWrite(AddedRecord record) => State.Writes.Values.Any(w =>
        w.RecordId == record.Id && (w.PendingWrite || w.PendingRollback));

    // Include locked copies and previously observed IDs, even if provider metadata now conflicts.
    // A weak episode IMDb alias by itself is not proof of another copy.
    private Dictionary<string, List<BaseItem>> PresentCopies(IReadOnlyList<BaseItem> items)
    {
        var present = new Dictionary<string, List<BaseItem>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var kind = item is Movie ? "Movie" : item is Episode ? "Episode" : null;
            if (kind is null || Scopes(item, kind).Count == 0) continue;
            var identity = IdentityBuilder.Build(item, _library);
            var ids = identity?.Keys.Where(k => !IdentityBuilder.IsWeakKey(k)).SelectMany(Lookup)
                .Select(r => r.Id).ToHashSet(StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
            if (State.Observations.TryGetValue(Id(item), out var observed)) ids.Add(observed.RecordId);
            foreach (var id in ids)
            {
                if (!present.TryGetValue(id, out var copies)) present[id] = copies = new();
                copies.Add(item);
            }
        }
        return present;
    }
    public Task<int> RequestDeletionAsync(ArrDeletion request, CancellationToken ct) =>
        Exclusive(() => RequestDeletionCoreAsync(request, ct), ct);

    public Task<int?> RequestAuthenticatedDeletionAsync(string? authorization, ArrDeletion request, CancellationToken ct) =>
        Exclusive<int?>(async () => WebhookCredential.Matches(authorization, _configuration().ArrWebhookTokenHash)
            ? await RequestDeletionCoreAsync(request, ct).ConfigureAwait(false) : null, ct);

    private Task<int> RequestDeletionCoreAsync(ArrDeletion request, CancellationToken ct)
    {
        if (!_configuration().Enabled || !request.DeletedFiles) return Task.FromResult(0);
        var movie = string.Equals(request.EventType, "MovieDelete", StringComparison.OrdinalIgnoreCase)
            && request.Movie is { TmdbId: > 0, Id: > 0 } && _configuration().IncludeMovies;
        var series = string.Equals(request.EventType, "SeriesDelete", StringComparison.OrdinalIgnoreCase)
            && request.Series is { TvdbId: > 0, Id: > 0 } && _configuration().IncludeEpisodes;
        if (!movie && !series) return Task.FromResult(0);
        var path = movie ? request.Movie!.FolderPath : request.Series!.Path;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return Task.FromResult(0);
        string folder;
        try { folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (ArgumentException) { return Task.FromResult(0); }
        catch (NotSupportedException) { return Task.FromResult(0); }
        var scope = DeletionScope();
        if (scope is null || !scope.Value.Roots.Contains(Path.GetDirectoryName(folder), StringComparer.Ordinal)
            || !RootsAvailable(scope.Value.Roots)) return Task.FromResult(0);
        var kind = movie ? "Movie" : "Episode";
        if (!_configuration().LibraryIds.Any(id => State.InitializedScopes.Contains(id + ":" + kind)))
            return Task.FromResult(0);

        var key = movie ? "movie:tmdb=" + request.Movie!.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "episode:series:tvdb=" + request.Series!.TvdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";
        var candidates = State.Records.Values.Where(r => movie
            ? r.Keys.Contains(key, StringComparer.Ordinal) && ProviderAgrees(r, "movie:imdb=", request.Movie!.ImdbId)
            : r.Keys.Any(k => k.StartsWith(key, StringComparison.Ordinal))
                && ProviderAgrees(r, "episode:series:tvdb=", request.Series!.TvdbId.ToString(System.Globalization.CultureInfo.InvariantCulture))
                && ProviderAgrees(r, "episode:series:imdb=", request.Series.ImdbId)
                && ProviderAgrees(r, "episode:series:tmdb=", request.Series.TmdbId > 0
                    ? request.Series.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) : null)).ToList();
        var items = Items();
        var present = PresentCopies(items);
        var now = Now;
        var arrId = movie ? request.Movie!.Id : request.Series!.Id;
        var count = 0;
        foreach (var record in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (HasPendingWrite(record) || record.Deletion?.AbsentSinceUtc is not null
                || (record.LastDeletionIds?.GetValueOrDefault(folder) ?? 0) >= arrId) continue;
            var copies = present.GetValueOrDefault(record.Id);
            var known = copies?.Select(item => TitleFolder(item.Path, scope.Value.Roots)).ToList() ?? new();
            if (known.Any(path => path is null)) continue;
            var deletion = record.Deletion;
            if (deletion is null || deletion.Scope != scope.Value.Scope || now - deletion.RequestedUtc >= Grace)
                deletion = record.Deletion = new() { Scope = scope.Value.Scope, RequestedUtc = now };
            AddFolder(deletion.RequestedFolders, folder);
            AddFolder(deletion.KnownFolders, folder);
            foreach (var knownFolder in known) AddFolder(deletion.KnownFolders, knownFolder!);
            (record.LastDeletionIds ??= new(StringComparer.Ordinal))[folder] = arrId;
            count++;
        }
        if (count > 0) _store.Save(State);
        ConfirmDeletions(items, ct);
        return Task.FromResult(count);
    }

    private void ConfirmDeletions(IReadOnlyList<BaseItem> items, CancellationToken ct)
    {
        var pending = State.Records.Values.Where(r => r.Deletion is { AbsentSinceUtc: null }).ToList();
        if (pending.Count == 0) return;
        var scope = DeletionScope();
        var now = Now;
        var available = scope is not null && RootsAvailable(scope.Value.Roots);
        var present = PresentCopies(items);
        var changed = false;
        foreach (var record in pending)
        {
            ct.ThrowIfCancellationRequested();
            var deletion = record.Deletion!;
            var copies = present.GetValueOrDefault(record.Id);
            // Never let an unconfirmed old notification arm a future unrelated disappearance.
            if (now - deletion.RequestedUtc >= Grace || scope?.Scope != deletion.Scope || HasPendingWrite(record)
                || copies?.Any(item => Date(item) > deletion.RequestedUtc) == true)
            {
                record.Deletion = null;
                changed = true;
            }
            else if (scope is { } currentScope)
            {
                var known = copies?.Select(item => TitleFolder(item.Path, currentScope.Roots)).ToList() ?? new();
                if (known.Any(folder => folder is null))
                {
                    record.Deletion = null;
                    changed = true;
                    continue;
                }
                foreach (var folder in known) changed |= AddFolder(deletion.KnownFolders, folder!);
                if (available && (copies is null || copies.Count == 0)
                    && deletion.KnownFolders.All(folder => deletion.RequestedFolders.Contains(folder, StringComparer.Ordinal))
                    && deletion.RequestedFolders.All(FolderAbsent))
                {
                    deletion.AbsentSinceUtc = now;
                    changed = true;
                }
            }
        }
        if (changed) _store.Save(State);
    }

    private bool IsNewAcquisition(AddedRecord record, BaseItem item, DateTime date) =>
        record.Deletion?.AbsentSinceUtc is { } absent && Now - absent >= Grace
        && date - absent >= Grace && date <= Now && File.Exists(item.Path)
        && !HasPendingWrite(record) && DeletionScope() is { } scope
        && scope.Scope == record.Deletion.Scope && RootsAvailable(scope.Roots)
        // A copy can be indexed before its event is processed. An earlier return ends the absence.
        && PresentCopies(Items()).GetValueOrDefault(record.Id)?.All(copy =>
            !copy.IsLocked && File.Exists(copy.Path) && Date(copy) - absent >= Grace && Date(copy) <= Now) != false;

    private void MarkSeries(BaseItem item)
    {
        if (item is Episode episode && episode.SeriesId != Guid.Empty)
            State.PendingSeries.Add(episode.SeriesId);
    }

    private async Task UpdateSeriesAsync(CancellationToken ct, HashSet<Guid>? recheck = null)
    {
        if (State.PendingSeries.Count == 0 && recheck is null) return;
        recheck ??= new();
        recheck.UnionWith(State.PendingSeries);
        foreach (var id in recheck)
        {
            ct.ThrowIfCancellationRequested();
            if (_library.GetItemById(id) is Series series)
            {
                var newest = _library.GetItemList(new InternalItemsQuery
                {
                    AncestorIds = new[] { id }, Recursive = true, IsFolder = false,
                    IsVirtualItem = false, Limit = 1,
                    OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) }
                }).FirstOrDefault();
                if (newest is not null && series.DateLastMediaAdded != newest.DateCreated)
                {
                    var previous = series.DateLastMediaAdded;
                    series.DateLastMediaAdded = newest.DateCreated;
                    try { await series.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, ct).ConfigureAwait(false); }
                    catch { series.DateLastMediaAdded = previous; throw; }
                }
            }
        }
        if (State.PendingSeries.Count == 0) return;
        State.PendingSeries.Clear();
        _store.Save(State);
    }

    public Task<object> StatusAsync(CancellationToken ct) => Exclusive<object>(() => Task.FromResult<object>(new
    {
        Libraries = _library.GetVirtualFolders().Select(f => new { Id = f.ItemId, f.Name }).ToList(),
        Records = State.Records.Count,
        Backups = State.Writes.Count,
        InitializedScopes = State.InitializedScopes.Order(StringComparer.Ordinal).ToList(),
        PendingWrites = State.Writes.Values.Count(w => w.PendingWrite || w.PendingRollback),
        PendingDeletions = State.Records.Values.Count(r => r.Deletion is { AbsentSinceUtc: null }),
        ConfirmedAbsences = State.Records.Values.Count(r => r.Deletion?.AbsentSinceUtc is not null),
    }), ct);

    public Task<List<DatePreview>> PreviewAsync(CancellationToken ct) => Exclusive(() =>
    {
        var rows = new List<DatePreview>();
        foreach (var item in Items())
        {
            ct.ThrowIfCancellationRequested();
            var kind = item is Movie ? "Movie" : item is Episode ? "Episode" : null;
            if (kind is null) continue;
            var scopes = Scopes(item, kind);
            if (scopes.Count == 0) continue;
            var identity = IdentityBuilder.Build(item, _library, out var reason);
            if (identity is null)
            {
                rows.Add(new(Id(item), item.Name, Date(item), null, "Skipped", reason));
                continue;
            }
            var (record, conflict, conflictReason) = Match(item, identity);
            var initialized = scopes.Any(State.InitializedScopes.Contains);
            var action = conflict ? "Identity conflict" : item.IsLocked ? "Locked" : !ValidDate(Date(item)) ? "Invalid date"
                : !initialized ? "Initialize first" : !_configuration().Enabled ? "Disabled"
                : State.Writes.TryGetValue(Id(item), out var write) && write.PendingRollback ? "Rollback pending"
                : write?.PendingWrite == true ? "Write pending"
                : record is null ? "Record new title"
                : record.Deletion?.AbsentSinceUtc is not null && !File.Exists(item.Path) ? "Unavailable"
                : IsNewAcquisition(record, item, Date(item)) ? "Record new acquisition"
                : Date(item) == record.FirstAddedUtc ? "Keep" : "Restore";
            rows.Add(new(Id(item), item.Name, Date(item), record?.FirstAddedUtc, action, conflictReason));
        }
        return Task.FromResult(rows);
    }, ct);

    /// <summary>Seeds current dates; does not write Jellyfin metadata. Existing baselines stay intact.</summary>
    public Task<RunResult> InitializeAsync(CancellationToken ct) => Exclusive(() =>
    {
        var recorded = 0; var skipped = 0;
        var created = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items())
        {
            ct.ThrowIfCancellationRequested();
            var identity = IdentityBuilder.Build(item, _library);
            if (identity is null || Scopes(item, identity).Count == 0 || !ValidDate(Date(item))) { skipped++; continue; }
            var (record, conflict, _) = Match(item, identity);
            if (conflict) { skipped++; continue; }
            if (record is null) { record = Add(identity, Date(item)); created.Add(record.Id); recorded++; }
            else
            {
                AddKeys(record, identity);
                if (created.Contains(record.Id) && Date(item) < record.FirstAddedUtc) record.FirstAddedUtc = Date(item);
            }
            State.Observations[Id(item)] = new() { RecordId = record.Id, LastDateUtc = Date(item) };
        }
        foreach (var record in State.Records.Values) record.Deletion = null;
        foreach (var library in _configuration().LibraryIds)
        {
            if (_configuration().IncludeMovies) State.InitializedScopes.Add(library + ":Movie");
            if (_configuration().IncludeEpisodes) State.InitializedScopes.Add(library + ":Episode");
        }
        _store.Save(State);
        return Task.FromResult(new RunResult(recorded, 0, skipped));
    }, ct);

    public Task<RunResult> ReconcileAsync(CancellationToken ct) => Exclusive(async () =>
    {
        var recorded = 0; var restored = 0; var skipped = 0;
        if (!_configuration().Enabled) return new RunResult(0, 0, 0);
        var items = Items();
        ConfirmDeletions(items, ct);
        var recheck = new HashSet<Guid>();
        // Seed new identities from their oldest eligible copy in this sweep.
        foreach (var item in items.OrderBy(Date))
        {
            ct.ThrowIfCancellationRequested();
            var result = await Process(item, ItemUpdateType.None, null, ct).ConfigureAwait(false);
            // A concurrent series refresh can save a stale date after an episode correction.
            if (result == "Keep" && item is Episode episode && episode.SeriesId != Guid.Empty
                && State.Writes.TryGetValue(Id(item), out var write)
                && !write.ManualOverride && write.RecordId == State.Observations[Id(item)].RecordId)
                recheck.Add(episode.SeriesId);
            if (result == "Recorded") recorded++; else if (result == "Restored") restored++; else skipped++;
        }
        await UpdateSeriesAsync(ct, recheck).ConfigureAwait(false);
        return new RunResult(recorded, restored, skipped);
    }, ct);

    internal Task<Guid[]> PendingWritesAsync(CancellationToken ct) => Exclusive(() =>
        Task.FromResult(State.Writes.Values.Where(w => w.PendingWrite && !w.PendingRollback && !w.ManualOverride)
            .Select(w => Guid.Parse(w.ItemId)).ToArray()), ct);

    private static async Task WriteDateAsync(BaseItem item, DateTime target, CancellationToken ct)
    {
        var previous = item.DateCreated;
        item.DateCreated = target;
        try { await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false); }
        catch
        {
            if (item.DateCreated == target) item.DateCreated = previous;
            throw;
        }
    }

    public Task<int> ConfirmRemovalAsync(CancellationToken ct) => Exclusive(() =>
    {
        if (_configuration().Enabled && State.Records.Values.Any(r => r.Deletion is { AbsentSinceUtc: null }))
            ConfirmDeletions(Items(), ct);
        return Task.FromResult(0);
    }, ct);

    public Task<string> ProcessEventAsync(Guid itemId, DateTime capturedDate, ItemUpdateType reason, CancellationToken ct)
        => Exclusive(async () =>
        {
            if (_library.GetItemById(itemId) is not { } item) return "Missing";
            var result = await Process(item, reason, capturedDate, ct).ConfigureAwait(false);
            if (_configuration().Enabled && _configuration().IncludeEpisodes)
                await UpdateSeriesAsync(ct).ConfigureAwait(false);
            return result;
        }, ct);

    private async Task<string> Process(BaseItem item, ItemUpdateType reason, DateTime? capturedDate, CancellationToken ct)
    {
        if (!_configuration().Enabled) return "Disabled or locked";
        if (item.IsLocked)
        {
            // A locked returning file ends confirmed absence without changing its metadata.
            if (IdentityBuilder.Build(item, _library) is { } lockedIdentity
                && Scopes(item, lockedIdentity).Any(State.InitializedScopes.Contains)
                && Match(item, lockedIdentity) is { Conflict: false, Record: { Deletion.AbsentSinceUtc: not null } lockedRecord }
                && File.Exists(item.Path))
            {
                lockedRecord.Deletion = null;
                _store.Save(State);
            }
            return "Disabled or locked";
        }
        var date = Date(item);
        if (_edits.TryGetValue(item.Id, out var edited) && edited.Date == date) reason |= ItemUpdateType.MetadataEdit;
        string Complete(string result)
        {
            // Consume only the capture we examined, after successful processing.
            if (edited is not null) _edits.TryRemove(new KeyValuePair<Guid, CapturedEdit>(item.Id, edited));
            return result;
        }
        if (capturedDate.HasValue && date != capturedDate.Value) return "Stale event";
        var identity = IdentityBuilder.Build(item, _library);
        if (identity is null || !Scopes(item, identity).Any(State.InitializedScopes.Contains) || !ValidDate(date)) return "Out of scope";
        var (record, conflict, _) = Match(item, identity);
        if (conflict) return "Identity conflict";
        var id = Id(item);
        if (record is null)
        {
            record = Add(identity, date);
            State.Observations[id] = new() { RecordId = record.Id, LastDateUtc = date };
            _store.Save(State);
            return Complete("Recorded");
        }
        State.Writes.TryGetValue(id, out var backup);
        if (backup?.PendingRollback == true) return "Rollback pending";
        if (record.Deletion is { } deletion)
        {
            if (deletion.AbsentSinceUtc is not null && !File.Exists(item.Path))
                return "Unavailable";
            if (IsNewAcquisition(record, item, date))
            {
                record.FirstAddedUtc = date;
                record.Deletion = null;
                // Old journals belong to the previous acquisition, never undo the new baseline.
                foreach (var oldWrite in State.Writes.Values.Where(w => w.RecordId == record.Id))
                    oldWrite.ManualOverride = true;
                State.Observations[id] = new() { RecordId = record.Id, LastDateUtc = date };
                AddKeys(record, identity);
                _store.Save(State);
                return Complete("Recorded");
            }
            if (deletion.AbsentSinceUtc is not null || (date > deletion.RequestedUtc && File.Exists(item.Path)))
            {
                record.Deletion = null;
                _store.Save(State);
            }
        }
        if (_configuration().RespectManualDateEdits && reason.HasFlag(ItemUpdateType.MetadataEdit)
            && !(backup?.PendingWrite == true && date == backup.PreviousDateUtc)
            && State.Observations.TryGetValue(id, out var observed) && observed.LastDateUtc != date
            && (backup is null || backup.ManualOverride || date != backup.AppliedDateUtc))
        {
            MarkSeries(item);
            record.FirstAddedUtc = date;
            if (backup is not null)
            {
                backup.ManualOverride = true;
                backup.PendingWrite = false;
            }
            State.Observations[id] = new() { RecordId = record.Id, LastDateUtc = date };
            AddKeys(record, identity);
            _store.Save(State);
            return Complete("Manual date retained");
        }
        var learnedKeys = identity.Keys.Any(k => !record.Keys.Contains(k, StringComparer.Ordinal));
        AddKeys(record, identity);
        if (date == record.FirstAddedUtc && backup?.PendingWrite != true)
        {
            // Persist newly learned provider aliases, even when no date needs changing.
            if (learnedKeys || !State.Observations.TryGetValue(id, out var existing)
                || existing.RecordId != record.Id || existing.LastDateUtc != date)
            {
                State.Observations[id] = new() { RecordId = record.Id, LastDateUtc = date };
                _store.Save(State);
            }
            return Complete("Keep");
        }
        if (backup is null || backup.ManualOverride)
            backup = new() { ItemId = id, RecordId = record.Id, OriginalDateUtc = date };
        backup.PreviousDateUtc = date;
        backup.AppliedDateUtc = record.FirstAddedUtc;
        backup.PendingWrite = true;
        backup.ManualOverride = false;
        State.Writes[id] = backup;
        _store.Save(State); // Durable recovery journal BEFORE touching Jellyfin.
        if (!StillMatches(item, identity, date)) return "Changed during write";
        await WriteDateAsync(item, record.FirstAddedUtc, ct).ConfigureAwait(false);
        backup.PendingWrite = false;
        MarkSeries(item);
        State.Observations[id] = new() { RecordId = record.Id, LastDateUtc = backup.AppliedDateUtc };
        _store.Save(State);
        return Complete("Restored");
    }

    /// <summary>Revokes all scopes before restoring dates. Failed or locked entries remain retryable.</summary>
    public Task<RunResult> RollbackAsync(CancellationToken ct) => Exclusive(async () =>
    {
        State.InitializedScopes.Clear();
        foreach (var record in State.Records.Values) record.Deletion = null;
        _store.Save(State); // No later event or task can reapply rolled-back dates.
        var restored = 0; var skipped = 0;
        foreach (var (id, backup) in State.Writes.ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (_library.GetItemById(Guid.Parse(id)) is not { } item || item.IsLocked || backup.ManualOverride)
            { skipped++; continue; }
            var identity = IdentityBuilder.Build(item, _library);
            if (identity is null || Match(item, identity) is not { Conflict: false, Record: not null } match
                || match.Record.Id != backup.RecordId) { skipped++; continue; }
            var date = Date(item);
            if (date != backup.AppliedDateUtc
                && !(backup.PendingWrite && date == backup.PreviousDateUtc)
                && !(backup.PendingRollback && date == backup.OriginalDateUtc)) { skipped++; continue; }
            backup.PendingRollback = true;
            _store.Save(State);
            if (!StillMatches(item, identity, date)) { skipped++; continue; }
            await WriteDateAsync(item, backup.OriginalDateUtc, ct).ConfigureAwait(false);
            State.Writes.Remove(id);
            MarkSeries(item);
            State.Observations[id] = new() { RecordId = backup.RecordId, LastDateUtc = backup.OriginalDateUtc };
            _store.Save(State);
            restored++;
        }
        await UpdateSeriesAsync(ct).ConfigureAwait(false);
        return new RunResult(0, restored, skipped);
    }, ct);
}
