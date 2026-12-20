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
    private sealed class CapturedEdit(DateTime date) { public DateTime Date { get; } = date; }
    private readonly ConcurrentDictionary<Guid, CapturedEdit> _edits = new();
    public void CaptureEdit(Guid id, DateTime date, ItemUpdateType reason)
    {
        if (reason.HasFlag(ItemUpdateType.MetadataEdit)) _edits[id] = new(date);
    }
    private Dictionary<string, List<AddedRecord>> _index = new(StringComparer.Ordinal);

    public FirstAddedService(ILibraryManager library, ILedgerStore store)
        : this(library, store, () => Plugin.Instance!.Configuration) { }
    public FirstAddedService(ILibraryManager library, ILedgerStore store, Func<PluginConfiguration> configuration)
    { _library = library; _store = store; _configuration = configuration; }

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

    // Existing versions can have distinct dates. Only a changed or new copy needs restoration.
    private bool Kept(BaseItem item, AddedRecord record) =>
        Date(item) == record.FirstAddedUtc ||
        (State.Observations.TryGetValue(Id(item), out var prior) &&
         !prior.FollowBaseline && prior.RecordId == record.Id && prior.LastDateUtc == Date(item));

    private void MarkSeries(BaseItem item)
    {
        if (item is Episode episode && episode.SeriesId != Guid.Empty)
            State.PendingSeries.Add(episode.SeriesId);
    }

    internal Task<Guid[]> PendingWritesAsync(CancellationToken ct) => Exclusive(() =>
        Task.FromResult(State.Writes.Values.Where(w => w.PendingWrite && !w.PendingRollback)
            .Select(w => Guid.Parse(w.ItemId)).ToArray()), ct);

    internal Task FlushSeriesAsync(CancellationToken ct) => Exclusive(async () =>
    {
        if (_configuration().Enabled && _configuration().IncludeEpisodes)
            await UpdateSeriesAsync(ct).ConfigureAwait(false);
        return true;
    }, ct);

    private async Task UpdateSeriesAsync(CancellationToken ct)
    {
        if (State.PendingSeries.Count == 0) return;
        foreach (var id in State.PendingSeries.ToArray())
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
            State.PendingSeries.Remove(id);
        }
        _store.Save(State);
    }

    public Task<object> StatusAsync(CancellationToken ct) => Exclusive<object>(() => Task.FromResult<object>(new
    {
        Libraries = _library.GetVirtualFolders().Select(f => new { Id = f.ItemId, f.Name }).ToList(),
        Records = State.Records.Count,
        Backups = State.Writes.Count,
        InitializedScopes = State.InitializedScopes.Order(StringComparer.Ordinal).ToList(),
        PendingWrites = State.Writes.Values.Count(w => w.PendingWrite || w.PendingRollback),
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
                : record is null ? "Record new title" : Kept(item, record) ? "Keep" : "Restore";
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
            State.Observations.TryAdd(Id(item), new() { RecordId = record.Id, LastDateUtc = Date(item) });
        }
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
        // Seed new identities from their oldest eligible copy in this sweep.
        foreach (var item in Items().OrderBy(Date))
        {
            ct.ThrowIfCancellationRequested();
            var result = await Process(item, ItemUpdateType.None, null, ct).ConfigureAwait(false);
            if (result == "Recorded") recorded++; else if (result == "Restored") restored++; else skipped++;
        }
        await UpdateSeriesAsync(ct).ConfigureAwait(false);
        return new RunResult(recorded, restored, skipped);
    }, ct);

    public Task<string> ProcessEventAsync(Guid itemId, DateTime capturedDate, ItemUpdateType reason, CancellationToken ct)
        => Exclusive(async () => _library.GetItemById(itemId) is { } item
            ? await Process(item, reason, capturedDate, ct).ConfigureAwait(false) : "Missing", ct);

    private async Task<string> Process(BaseItem item, ItemUpdateType reason, DateTime? capturedDate, CancellationToken ct)
    {
        if (!_configuration().Enabled || item.IsLocked) return "Disabled or locked";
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
        if (_configuration().RespectManualDateEdits && reason.HasFlag(ItemUpdateType.MetadataEdit)
            && State.Observations.TryGetValue(id, out var observed) && observed.LastDateUtc != date
            && (backup?.PendingWrite != true || (date != backup.AppliedDateUtc && date != backup.PreviousDateUtc)))
        {
            record.FirstAddedUtc = date;
            if (backup is not null)
            {
                backup.ManualOverride = true;
                backup.PendingWrite = false;
            }
            State.Observations[id] = new() { RecordId = record.Id, LastDateUtc = date, FollowBaseline = true };
            AddKeys(record, identity);
            MarkSeries(item);
            _store.Save(State);
            return Complete("Manual date retained");
        }
        var changed = identity.Keys.Any(k => !record.Keys.Contains(k, StringComparer.Ordinal));
        AddKeys(record, identity);
        if (Kept(item, record) && backup?.PendingWrite != true)
        {
            // Persist newly learned provider aliases, even when no date needs changing.
            if (!State.Observations.TryGetValue(id, out var existing)
                || existing.RecordId != record.Id || existing.LastDateUtc != date)
            {
                State.Observations[id] = new() { RecordId = record.Id, LastDateUtc = date, FollowBaseline = true };
                changed = true;
            }
            if (changed) _store.Save(State);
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
        item.DateCreated = record.FirstAddedUtc;
        try { await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, ct).ConfigureAwait(false); }
        catch
        {
            if (Date(item) == backup.AppliedDateUtc) item.DateCreated = date;
            throw;
        }
        MarkSeries(item);
        backup.PendingWrite = false;
        State.Observations[id] = new() { RecordId = record.Id, LastDateUtc = backup.AppliedDateUtc, FollowBaseline = true };
        _store.Save(State);
        return Complete("Restored");
    }

    /// <summary>Revokes all scopes before restoring dates. Failed or locked entries remain retryable.</summary>
    public Task<RunResult> RollbackAsync(CancellationToken ct) => Exclusive(async () =>
    {
        State.InitializedScopes.Clear();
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
            item.DateCreated = backup.OriginalDateUtc;
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, ct).ConfigureAwait(false);
            MarkSeries(item);
            State.Writes.Remove(id);
            State.Observations[id] = new() { RecordId = backup.RecordId, LastDateUtc = backup.OriginalDateUtc };
            _store.Save(State);
            restored++;
        }
        await UpdateSeriesAsync(ct).ConfigureAwait(false);
        return new RunResult(0, restored, skipped);
    }, ct);
}
