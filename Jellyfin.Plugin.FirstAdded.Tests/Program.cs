using Jellyfin.Data.Enums;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.FirstAdded;
using Jellyfin.Plugin.FirstAdded.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging.Abstractions;

BaseItem.ConfigurationManager = Stub<IServerConfigurationManager>.Create((m, a) =>
    m.Name == "get_Configuration" ? new ServerConfiguration() : null);
var tests = new List<(string, Func<Task>)>();
var checks = 0;
void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { checks++; return; }
    throw new Exception("Expected " + typeof(T).Name);
}
var old = new DateTime(2024, 2, 3, 12, 34, 56, DateTimeKind.Utc);
var recent = new DateTime(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc);

tests.Add(("Initialization, preview and disabled mode never write metadata", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("101", old);
    var preview = await f.Service.PreviewAsync(default);
    Check(preview.Single().Action == "Initialize first", "Uninitialized scopes must be visible");
    Check(!File.Exists(f.LedgerPath), "Preview must not create a ledger");
    Check((await f.Service.ReconcileAsync(default)).Restored == 0, "Uninitialized reconcile must do nothing");
    await f.Service.InitializeAsync(default);
    Check(movie.Writes == 0 && movie.DateCreated == old, "Initialization must be metadata read only");
    movie.DateCreated = recent; f.Config.Enabled = false;
    await f.Service.ReconcileAsync(default);
    Check(movie.Writes == 0 && movie.DateCreated == recent, "Disabled mode must not change dates");
}
));
tests.Add(("A replacement movie inherits its date; a new movie remains new", async () =>
{
    using var f = new Fixture(); var original = f.Movie("102", old);
    await f.Service.InitializeAsync(default); f.Items.Remove(original);
    var replacement = f.Movie("102", recent); replacement.Path = "/media/renamed-upgrade.mkv";
    var fresh = f.Movie("103", recent); replacement.Overview = "Keep overview"; replacement.ForcedSortName = "Keep sort";
    await f.Service.ReconcileAsync(default);
    Check(replacement.DateCreated == old && replacement.Writes == 1, "Replacement must retain first date");
    Check(fresh.DateCreated == recent && fresh.Writes == 0, "New title must stay recent");
    Check(replacement.Overview == "Keep overview" && replacement.ForcedSortName == "Keep sort", "Other metadata must stay intact");
    var saves = f.Store.Saves; await f.Service.ReconcileAsync(default);
    Check(replacement.Writes == 1 && f.Store.Saves == saves, "Repeated runs must avoid redundant writes");
    var backup = f.Store.Load().Writes[replacement.Id.ToString("N")];
    Check(backup.OriginalDateUtc == recent && backup.AppliedDateUtc == old && !backup.PendingWrite, "Backup must contain both dates");
}
));
tests.Add(("Same-ID refreshes restore dates and learn compatible aliases", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("104", old); await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; movie.SetProviderId(MetadataProvider.Imdb, "tt0000104");
    Check(await f.Event(movie, ItemUpdateType.MetadataImport) == "Restored", "Metadata import must repair same-ID date");
    f.Restart(); Check(f.Store.Load().Records.Single().Value.Keys.Contains("movie:imdb=tt0000104"), "New aliases must survive restart");
    var newFile = f.Movie(null, recent); newFile.SetProviderId(MetadataProvider.Imdb, "tt0000104");
    await f.Service.ReconcileAsync(default);
    Check(newFile.DateCreated == old, "A learned alias alone must match later replacements");
}
));
tests.Add(("Episodes match series and numbering, including specials", async () =>
{
    using var f = new Fixture(); var series = f.Series("201");
    var first = f.Episode(series, 1, 1, old); var special = f.Episode(series, 0, 1, old);
    await f.Service.InitializeAsync(default); f.Items.Remove(first); f.Items.Remove(special);
    var upgrade = f.Episode(series, 1, 1, recent); var upgradedSpecial = f.Episode(series, 0, 1, recent);
    var next = f.Episode(series, 1, 2, recent); var anotherSeries = f.Series("202");
    series.IsLocked = true; // Jellyfin still derives the last media date for locked series.
    var unrelated = f.Episode(anotherSeries, 1, 1, recent);
    await f.Service.ReconcileAsync(default);
    Check(upgrade.DateCreated == old && upgradedSpecial.DateCreated == old, "Episode and special upgrades must retain dates");
    Check(next.DateCreated == recent && unrelated.DateCreated == recent, "New episodes and other series must stay new");
    Check(series.DateLastMediaAdded == recent, "A new episode must keep the series recent");
    f.Items.Remove(next); upgrade.DateCreated = recent; series.FailNextWrite = true;
    await Throws<IOException>(() => f.Event(upgrade));
    Check(series.DateLastMediaAdded == recent,
        "A failed parent write must revert the cached date");
    f.Restart(); await f.Service.ReconcileAsync(default);
    Check(series.DateLastMediaAdded == old, "An upgrade alone must not promote a series");
    series.DateLastMediaAdded = recent; // A late series refresh overwrote the correction.
    await f.Service.ReconcileAsync(default);
    Check(series.DateLastMediaAdded == old, "Repair a stale series even when its episodes already have the right dates");
    var saves = f.Store.Saves;
    await f.Service.ReconcileAsync(default);
    Check(f.Store.Saves == saves, "An unchanged series must not cause a ledger write");
    upgrade.DateCreated = old.AddDays(1); await f.Event(upgrade, ItemUpdateType.MetadataEdit);
    Check(series.SavedDates.SequenceEqual(new DateTime?[] { recent, old, old, old.AddDays(1) }),
        "Persist each changed series date once and skip unchanged dates");
    series.FailNextWrite = true;
    await Throws<IOException>(() => f.Service.RollbackAsync(default));
    f.Restart(); await f.Service.RollbackAsync(default);
    Check(series.DateLastMediaAdded == recent, "Interrupted rollback must still refresh the series");
}
));
tests.Add(("Combined episodes match only the same series, season and range", async () =>
{
    using var f = new Fixture(); var series = f.Series("310");
    var original = f.Episode(series, 1, 1, old); original.IndexNumberEnd = 3;
    original.SetProviderId(MetadataProvider.Tmdb, "9910");
    await f.Service.InitializeAsync(default);
    f.Restart();
    Check(f.Store.Load().Records.Count == 1 && original.Writes == 0, "A stable combined range must survive restart");
    f.Items.Remove(original);
    var replacement = f.Episode(series, 1, 1, recent); replacement.IndexNumberEnd = 3;
    replacement.Path = "/media/renamed-combined.mkv"; replacement.SetProviderId(MetadataProvider.Tmdb, "9911");
    var otherRange = f.Episode(series, 1, 1, recent); otherRange.IndexNumberEnd = 2;
    var otherSeason = f.Episode(series, 2, 1, recent); otherSeason.IndexNumberEnd = 3;
    var otherSeries = f.Series("311");
    var otherSeriesRange = f.Episode(otherSeries, 1, 1, recent); otherSeriesRange.IndexNumberEnd = 3;
    await f.Service.ReconcileAsync(default);
    Check(replacement.DateCreated == old && replacement.Writes == 1,
        "An identical range must survive path, item ID and first-episode provider changes");
    Check(otherRange.DateCreated == recent && otherSeason.DateCreated == recent && otherSeriesRange.DateCreated == recent,
        "A changed range, season or series must stay new");
    Check(f.Store.Load().Records.Count == 4, "Distinct ranges must not share a record");
}
));
tests.Add(("Splitting or merging combined ranges never transfers dates", async () =>
{
    using var split = new Fixture(); var splitSeries = split.Series("320");
    var combined = split.Episode(splitSeries, 1, 1, old); combined.IndexNumberEnd = 2;
    combined.SetProviderId(MetadataProvider.Tmdb, "9920");
    await split.Service.InitializeAsync(default); split.Items.Remove(combined);
    var first = split.Episode(splitSeries, 1, 1, recent); first.SetProviderId(MetadataProvider.Tmdb, "9920");
    var second = split.Episode(splitSeries, 1, 2, recent);
    await split.Service.ReconcileAsync(default);
    Check(first.DateCreated == recent && first.Writes == 0,
        "The first episode's provider ID must not alias the combined range");
    Check(second.DateCreated == recent && second.Writes == 0, "Split episodes must stay new");

    using var merge = new Fixture(); var mergeSeries = merge.Series("321");
    var one = merge.Episode(mergeSeries, 1, 1, old); var two = merge.Episode(mergeSeries, 1, 2, old);
    await merge.Service.InitializeAsync(default); merge.Items.Remove(one); merge.Items.Remove(two);
    var merged = merge.Episode(mergeSeries, 1, 1, recent); merged.IndexNumberEnd = 2;
    await merge.Service.ReconcileAsync(default);
    Check(merged.DateCreated == recent && merged.Writes == 0, "Merging must not inherit either single episode's date");
}
));
tests.Add(("Changing a combined range in place fails closed and can recover", async () =>
{
    using var f = new Fixture(); var series = f.Series("350");
    var item = f.Episode(series, 1, 1, old); item.IndexNumberEnd = 2;
    await f.Service.InitializeAsync(default);
    item.IndexNumberEnd = 3; item.DateCreated = recent;
    Check(await f.Event(item) == "Identity conflict" && item.Writes == 0,
        "A changed range on the same item ID must not alias the recorded range");
    Check(f.Store.Load().Records.Single().Value.Keys.SequenceEqual(new[] { "episode:series:tvdb=350:s1:e1-e2" }),
        "The original range must remain the only identity");
    item.IndexNumberEnd = 2;
    Check(await f.Event(item) == "Restored" && item.DateCreated == old,
        "Returning to the recorded range must restore its baseline");
}
));
tests.Add(("Combined episodes without a series provider identity are skipped", async () =>
{
    using var f = new Fixture(); var series = f.Series("330"); series.ProviderIds.Clear();
    var combined = f.Episode(series, 1, 1, old); combined.IndexNumberEnd = 2;
    combined.SetProviderId(MetadataProvider.Tmdb, "9930");
    await f.Service.InitializeAsync(default); combined.DateCreated = recent;
    await f.Service.ReconcileAsync(default);
    Check(f.Store.Load().Records.Count == 0 && combined.Writes == 0,
        "Episode-level IDs alone must not identify a combined range");
}
));
tests.Add(("Combined range baselines support manual edits and rollback", async () =>
{
    using var f = new Fixture(); var series = f.Series("340");
    var original = f.Episode(series, 2, 5, old); original.IndexNumberEnd = 6;
    await f.Service.InitializeAsync(default);
    var manual = old.AddDays(4); original.DateCreated = manual;
    Check(await f.Event(original, ItemUpdateType.MetadataEdit) == "Manual date retained",
        "A manual edit to a combined range must become the baseline");
    f.Items.Remove(original);
    var replacement = f.Episode(series, 2, 5, recent); replacement.IndexNumberEnd = 6;
    await f.Service.ReconcileAsync(default);
    Check(replacement.DateCreated == manual && replacement.Writes == 1,
        "An identical range must restore the combined manual baseline");
    var result = await f.Service.RollbackAsync(default);
    Check(result.Restored == 1 && replacement.DateCreated == recent,
        "Rollback must restore the replaced combined file's date");
}
));
tests.Add(("Unidentified, virtual and invalid items are skipped", async () =>
{
    using var f = new Fixture(); var noId = f.Movie(null, old); var virtualMovie = f.Movie("301", old); virtualMovie.IsVirtualItem = true;
    var noPath = f.Movie("302", old); noPath.Path = "";
    var invalidDate = f.Movie("303", DateTime.MinValue); var series = f.Series("304");
    var invalidRange = f.Episode(series, 1, 3, old); invalidRange.IndexNumberEnd = 2;
    var unknownNumber = f.Episode(series, 1, 2, old); unknownNumber.ParentIndexNumber = null;
    await f.Service.InitializeAsync(default); await f.Service.ReconcileAsync(default);
    Check(f.Store.Load().Records.Count == 0, "Unreliable identities must not enter the ledger");
    Check(new[] { noId, virtualMovie, noPath, invalidDate }.All(m => m.Writes == 0) && invalidRange.Writes == 0 && unknownNumber.Writes == 0,
        "Skipped items must never be written");
}
));
tests.Add(("Preview explains selected-scope skips without writing", async () =>
{
    using var f = new Fixture(); var valid = f.Movie("111", old); var noId = f.Movie(null, old);
    var noPath = f.Movie("112", old); noPath.Path = "";
    var virtualMovie = f.Movie("113", old); virtualMovie.IsVirtualItem = true;
    var series = f.Series("114"); var noNumber = f.Episode(series, 1, 1, old); noNumber.ParentIndexNumber = null;
    var combined = f.Episode(series, 1, 2, old); combined.IndexNumberEnd = 3;
    var noSeriesId = f.Series("115"); noSeriesId.ProviderIds.Clear();
    var unidentifiedRange = f.Episode(noSeriesId, 1, 2, old); unidentifiedRange.IndexNumberEnd = 3;
    unidentifiedRange.SetProviderId(MetadataProvider.Tmdb, "116");
    var invalidRange = f.Episode(series, 1, 5, old); invalidRange.IndexNumberEnd = 3;
    var unselected = f.Movie(null, old); f.MoveTo(unselected, f.OtherFolder);
    var preview = await f.Service.PreviewAsync(default);
    var validRow = preview.Single(r => r.ItemId == valid.Id.ToString("N"));
    Check(validRow.Action == "Initialize first" && validRow.Reason is null, "Valid preview action must remain unchanged");
    Check(preview.Single(r => r.ItemId == noId.Id.ToString("N")).Reason == "No valid provider identity", "Missing provider identity must be explained");
    Check(preview.Single(r => r.ItemId == noPath.Id.ToString("N")).Reason == "Missing file path", "Missing path must be explained");
    Check(preview.All(r => r.ItemId != virtualMovie.Id.ToString("N")), "Virtual placeholders must be excluded by the item query");
    Check(IdentityBuilder.Build(virtualMovie, f.Library, out var virtualReason) is null && virtualReason == "Virtual item", "Virtual items must remain ineligible");
    Check(preview.Single(r => r.ItemId == noNumber.Id.ToString("N")).Reason == "Missing or invalid episode numbering", "Invalid numbering must be explained");
    var rangeRow = preview.Single(r => r.ItemId == combined.Id.ToString("N"));
    Check(rangeRow.Action == "Initialize first" && rangeRow.Reason is null, "An identified range must be eligible");
    Check(preview.Single(r => r.ItemId == unidentifiedRange.Id.ToString("N")).Reason == "Combined range requires a series provider identity", "Unidentified range must be explained");
    Check(preview.Single(r => r.ItemId == invalidRange.Id.ToString("N")).Reason == "Invalid episode range", "Invalid range must be distinguished from a combined range");
    Check(new BaseItem[] { noId, noPath, noNumber, unidentifiedRange, invalidRange }
        .All(i => preview.Single(r => r.ItemId == i.Id.ToString("N")).Action == "Skipped"), "Skipped rows must use the skipped action");
    Check(preview.All(r => r.ItemId != unselected.Id.ToString("N")), "Unselected libraries must stay excluded");
    Check(f.Store.Saves == 0 && !File.Exists(f.LedgerPath), "Preview must not create or save a ledger");
    Check(new[] { valid, noId, noPath, virtualMovie, unselected }.All(m => m.Writes == 0)
        && new[] { noNumber, combined, unidentifiedRange, invalidRange }.All(e => e.Writes == 0), "Preview must not write metadata");
}
));
tests.Add(("Preview reports conflicts and respects scope without ledger changes", async () =>
{
    using var f = new Fixture(); var a = f.Movie(null, old); a.SetProviderId(MetadataProvider.Imdb, "tt0000401");
    var b = f.Movie(null, recent); b.SetProviderId(MetadataProvider.Imdb, "tt0000402");
    await f.Service.InitializeAsync(default);
    a.DateCreated = recent; a.SetProviderId(MetadataProvider.Imdb, "tt0000402");
    var otherLibrary = f.Movie(null, old); f.MoveTo(otherLibrary, f.OtherFolder);
    f.Config.IncludeEpisodes = false; var otherType = f.Episode(f.Series("405"), 1, 1, old);
    var saves = f.Store.Saves; var ledger = File.ReadAllBytes(f.LedgerPath);
    var preview = await f.Service.PreviewAsync(default);
    var conflict = preview.Single(r => r.ItemId == a.Id.ToString("N"));
    Check(conflict.Action == "Identity conflict" && conflict.Reason == "Item identity changed since it was recorded",
        "Conflict must retain its action and explain the identity change");
    Check(preview.Single(r => r.ItemId == b.Id.ToString("N")).Action == "Keep", "Valid actions must remain unchanged");
    Check(preview.All(r => r.ItemId != otherLibrary.Id.ToString("N") && r.ItemId != otherType.Id.ToString("N")),
        "Unselected library and item type must stay excluded");
    Check(f.Store.Saves == saves && File.ReadAllBytes(f.LedgerPath).SequenceEqual(ledger), "Preview must not change the ledger");
    Check(a.Writes == 0 && b.Writes == 0 && otherLibrary.Writes == 0 && otherType.Writes == 0, "Preview must not write metadata");
}
));
tests.Add(("Preview distinguishes ambiguous and conflicting identities", async () =>
{
    using var f = new Fixture();
    var a = f.Movie(null, old); a.SetProviderId(MetadataProvider.Tmdb, "411"); a.SetProviderId(MetadataProvider.Imdb, "tt0000411");
    var b = f.Movie(null, old); b.SetProviderId(MetadataProvider.Imdb, "tt0000412");
    await f.Service.InitializeAsync(default);
    var ambiguous = f.Movie(null, recent); ambiguous.SetProviderId(MetadataProvider.Tmdb, "411"); ambiguous.SetProviderId(MetadataProvider.Imdb, "tt0000412");
    var conflicting = f.Movie(null, recent); conflicting.SetProviderId(MetadataProvider.Imdb, "tt0000411"); conflicting.SetProviderId(MetadataProvider.Tmdb, "999");
    var preview = await f.Service.PreviewAsync(default);
    Check(preview.Single(r => r.ItemId == ambiguous.Id.ToString("N")).Reason == "Multiple saved records match this identity",
        "Ambiguous identity must name the multiple-record cause");
    Check(preview.Single(r => r.ItemId == conflicting.Id.ToString("N")).Reason == "Provider IDs conflict with the saved record",
        "Provider conflict must name the provider-ID cause");
}
));
tests.Add(("Preview JSON keeps existing fields and omits absent reasons", () =>
{
    var keep = JsonSerializer.Serialize(new DatePreview("id", "Name", old, old, "Keep"));
    Check(keep.Contains("\"Action\":\"Keep\"", StringComparison.Ordinal), "Existing preview fields must remain");
    Check(!keep.Contains("Reason", StringComparison.Ordinal), "Absent reasons must not change the existing JSON shape");
    var skipped = JsonSerializer.Serialize(new DatePreview("id", "Name", old, null, "Skipped", "No valid provider identity"));
    Check(skipped.Contains("No valid provider identity", StringComparison.Ordinal), "Skip reasons must be serialized");
    return Task.CompletedTask;
}
));
tests.Add(("Preview configuration page uses text output only", () =>
{
    using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.FirstAdded.Configuration.configPage.html");
    Check(stream is not null, "Configuration page must be embedded");
    using var reader = new StreamReader(stream!);
    var page = reader.ReadToEnd();
    Check(!page.Contains("innerHTML", StringComparison.Ordinal), "Preview output must not use innerHTML");
    Check(page.Contains("row.Reason", StringComparison.Ordinal) && page.Contains("textContent", StringComparison.Ordinal),
        "Preview reasons must be written as text");
    return Task.CompletedTask;
}
));
tests.Add(("Provider conflicts cannot combine records", async () =>
{
    using var f = new Fixture(); var a = f.Movie("401", old); a.SetProviderId(MetadataProvider.Imdb, "tt0000401");
    var b = f.Movie("402", recent); b.SetProviderId(MetadataProvider.Imdb, "tt0000402");
    await f.Service.InitializeAsync(default);
    a.DateCreated = recent; a.SetProviderId(MetadataProvider.Imdb, "tt0000402");
    Check(await f.Event(a) == "Identity conflict" && a.Writes == 0, "Cross-record aliases must fail closed");
    a.SetProviderId(MetadataProvider.Imdb, "tt0000999");
    Check(await f.Event(a) == "Identity conflict", "Conflicting new ID must also fail closed");
    a.ProviderIds.Clear(); a.SetProviderId(MetadataProvider.Tmdb, "999");
    Check(await f.Event(a) == "Identity conflict", "Reidentified same-ID item must not inherit unrelated history");
    var series = f.Series("403"); var ep = f.Episode(series, 1, 1, old); ep.SetProviderId(MetadataProvider.Tmdb, "404");
    await f.Service.InitializeAsync(default); ep.IndexNumber = 2; ep.DateCreated = recent;
    Check(await f.Event(ep) == "Identity conflict", "Changed episode numbering must not alias via a stale direct ID");
}
));
tests.Add(("Duplicate versions seed the earliest current date only once", async () =>
{
    using var f = new Fixture(); var later = f.Movie("501", recent); f.Movie("501", old);
    await f.Service.InitializeAsync(default);
    Check(f.Store.Load().Records.Single().Value.FirstAddedUtc == old && later.Writes == 0, "Initialization must choose earliest existing version without writes");
    later.DateCreated = old.AddYears(-1); await f.Service.InitializeAsync(default);
    Check(f.Store.Load().Records.Single().Value.FirstAddedUtc == old, "Repeated initialization must not rewrite stored history");
}
));
tests.Add(("Explicit library and item-type scopes gate all writes", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("601", old); var ep = f.Episode(f.Series("602"), 1, 1, old);
    f.Config.IncludeEpisodes = false; await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; ep.DateCreated = recent; f.Config.LibraryIds.Clear();
    await f.Service.ReconcileAsync(default); Check(movie.Writes == 0 && ep.Writes == 0, "Deselected libraries must be ignored");
    f.Config.LibraryIds.Add(f.Folder.Id.ToString("N")); f.Config.IncludeEpisodes = true;
    await f.Service.ReconcileAsync(default);
    Check(movie.DateCreated == old && ep.Writes == 0, "A newly selected item type must require initialization");
}
));
tests.Add(("Manual date edits become the baseline; unrelated metadata edits do not", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("701", old); await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; await f.Event(movie); Check(movie.DateCreated == old, "Upgrade should restore first");
    var manual = old.AddDays(5); movie.DateCreated = manual;
    Check(await f.Event(movie, ItemUpdateType.MetadataEdit) == "Manual date retained", "Manual date must be preserved");
    Check(f.Store.Load().Records.Single().Value.FirstAddedUtc == manual, "Manual date must become future baseline");
    movie.DateCreated = old; await f.Event(movie, ItemUpdateType.MetadataEdit);
    Check(f.Store.Load().Records.Single().Value.FirstAddedUtc == old, "Editing back to the applied date must update the baseline");
    movie.DateCreated = manual; await f.Event(movie, ItemUpdateType.MetadataEdit);
    Check(f.Store.Load().Records.Single().Value.FirstAddedUtc == manual, "Further edits must still update the baseline");
    await f.Event(movie, ItemUpdateType.MetadataEdit); Check(movie.DateCreated == manual, "Unchanged date with metadata edit must remain stable");
    movie.DateCreated = recent; await f.Event(movie); Check(movie.DateCreated == manual, "Next upgrade must use manual baseline");
    await f.Service.RollbackAsync(default);
    Check(movie.DateCreated == recent, "Rollback after a subsequent upgrade must not resurrect a pre-manual backup");
}
));
tests.Add(("Captured manual edits survive a sweep racing the event worker", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("702", old); await f.Service.InitializeAsync(default);
    var manual = old.AddDays(7); movie.DateCreated = manual;
    f.Service.CaptureEdit(movie.Id, manual, ItemUpdateType.MetadataEdit);
    await f.Service.ReconcileAsync(default);
    Check(movie.DateCreated == manual && movie.Writes == 0, "Sweep must honor a queued manual edit");
    Check(await f.Service.ProcessEventAsync(movie.Id, recent, ItemUpdateType.MetadataImport, default) == "Stale event", "Stale event must not rewrite current state");
}
));
tests.Add(("Manual protection can be disabled; full metadata locks are always respected", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("703", old); await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; movie.IsLocked = true; await f.Service.ReconcileAsync(default);
    Check(movie.Writes == 0 && movie.DateCreated == recent, "Locked item must be skipped");
    movie.IsLocked = false; f.Config.RespectManualDateEdits = false;
    await f.Event(movie, ItemUpdateType.MetadataEdit); Check(movie.DateCreated == old, "Explicit enforcement must override manual changes");
}
));
tests.Add(("Ledger save failures occur before metadata writes and can be retried", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("801", old); await f.Service.InitializeAsync(default); movie.DateCreated = recent;
    f.Store.FailNextSave = true; await Throws<IOException>(() => f.Event(movie));
    Check(movie.DateCreated == recent && movie.Writes == 0, "Failed journal persistence must prevent repository writes");
    await f.Event(movie); Check(movie.DateCreated == old && movie.Writes == 1, "Failed save must not poison in-memory retry state");
    var fresh = f.Movie("802", recent); f.Store.FailNextSave = true;
    await Throws<IOException>(() => f.Event(fresh)); await f.Event(fresh); f.Restart();
    Check(f.Store.Load().Records.Count == 2, "New-record save retry must persist history");
}
));
tests.Add(("Repository failure and restart keep a durable retryable journal", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("803", old); await f.Service.InitializeAsync(default); movie.DateCreated = recent;
    movie.FailNextWrite = true; await Throws<IOException>(() => f.Event(movie));
    Check(f.Store.Load().Writes.Single().Value.PendingWrite, "Failed write must retain journal");
    Check(movie.DateCreated == recent, "A failed write must revert the cached date");
    var other = f.Movie("804", old);
    await f.Event(other);
    other.DateCreated = recent; other.FailNextWrite = true;
    await Throws<IOException>(() => f.Event(other));
    await f.Event(other, ItemUpdateType.MetadataEdit);
    Check(other.DateCreated == old && other.Writes == 1, "A metadata edit at the reverted date must retry the pending write");
    var committed = f.Movie("807", old); await f.Event(committed);
    committed.DateCreated = recent;
    f.Store.AfterSave = () => { f.Store.AfterSave = null; f.Store.FailNextSave = true; };
    await Throws<IOException>(() => f.Event(committed));
    await f.Event(committed);
    Check(!f.Store.Load().Writes[committed.Id.ToString("N")].PendingWrite, "Retry must clear a committed write after journal save failure");
    f.Restart();
    using var host = new LibraryEvents(f.Library, f.Service, NullLogger<LibraryEvents>.Instance);
    await host.StartAsync(default);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (movie.Writes == 0) await Task.Delay(10, timeout.Token);
    await host.StopAsync(timeout.Token);
    Check(movie.Writes == 1 && movie.DateCreated == old && !f.Store.Load().Writes.Values.Any(w => w.PendingWrite), "Startup must complete the interrupted write without a library event");
}
));
tests.Add(("Manual edits supersede an interrupted write", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("805", old); await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; movie.FailNextWrite = true;
    await Throws<IOException>(() => f.Event(movie));
    var manual = old.AddDays(15); movie.DateCreated = manual;
    await f.Event(movie, ItemUpdateType.MetadataEdit);
    var backup = f.Store.Load().Writes.Single().Value;
    Check(backup.ManualOverride && !backup.PendingWrite, "A manual edit must cancel pending preservation");
    await f.Service.ReconcileAsync(default);
    Check(movie.DateCreated == manual && movie.Writes == 0, "Cancelled preservation must not retry over a manual baseline");
}
));
tests.Add(("An invalid rollback date cannot reach the repository", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("806", old); await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; await f.Event(movie);
    var state = f.Store.Load(); state.Writes.Single().Value.OriginalDateUtc = DateTime.MinValue;
    f.Store.Save(state); f.Restart();
    await Throws<InvalidDataException>(() => f.Service.RollbackAsync(default));
    Check(movie.DateCreated == old && movie.Writes == 1, "Malformed recovery data must fail before touching metadata");
}
));
tests.Add(("A concurrent lock or date change after journal save cancels the write", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("804", old); await f.Service.InitializeAsync(default); movie.DateCreated = recent;
    f.Store.AfterSave = () => { f.Store.AfterSave = null; movie.IsLocked = true; };
    Check(await f.Event(movie) == "Changed during write" && movie.Writes == 0, "Lock added while journaling must be respected");
    movie.IsLocked = false; var manual = old.AddDays(10);
    f.Store.AfterSave = () => { f.Store.AfterSave = null; movie.DateCreated = manual; };
    Check(await f.Event(movie) == "Changed during write" && movie.Writes == 0 && movie.DateCreated == manual, "Concurrent date change must not be overwritten");
}
));
tests.Add(("Rollback revokes scopes and skips manual edits and locks", async () =>
{
    using var f = new Fixture(); var a = f.Movie("901", old); var b = f.Movie("902", old); var c = f.Movie("903", old);
    await f.Service.InitializeAsync(default); a.DateCreated = b.DateCreated = c.DateCreated = recent; await f.Service.ReconcileAsync(default);
    b.IsLocked = true; c.DateCreated = old.AddDays(20); await f.Event(c, ItemUpdateType.MetadataEdit);
    var result = await f.Service.RollbackAsync(default);
    Check(result.Restored == 1 && a.DateCreated == recent && b.DateCreated == old && c.DateCreated == old.AddDays(20), "Rollback must restore only owned unlocked dates");
    Check(f.Store.Load().InitializedScopes.Count == 0, "Rollback must revoke all scopes durably");
    await f.Service.ReconcileAsync(default); Check(a.DateCreated == recent, "Task must not immediately reapply rolled-back dates");
    b.IsLocked = false; await f.Service.RollbackAsync(default); Check(b.DateCreated == recent, "Skipped lock must be retryable");
}
));
tests.Add(("Interrupted rollback remains retryable after restart", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("904", old); await f.Service.InitializeAsync(default); movie.DateCreated = recent; await f.Event(movie);
    movie.FailNextWrite = true; await Throws<IOException>(() => f.Service.RollbackAsync(default));
    Check(movie.DateCreated == old, "Failed rollback must restore the cached date");
    Check(f.Store.Load().Writes.Single().Value.PendingRollback && f.Store.Load().InitializedScopes.Count == 0, "Interrupted rollback must retain journal and revoked scopes");
    f.Restart(); await f.Service.RollbackAsync(default);
    Check(movie.DateCreated == recent && f.Store.Load().Writes.Count == 0, "Restart must finish interrupted rollback");
}
));
tests.Add(("Corrupt and conflicting ledgers fail closed", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("1001", old); await f.Service.InitializeAsync(default); movie.DateCreated = recent;
    File.WriteAllText(f.LedgerPath, "{broken"); f.Restart();
    await Throws<JsonException>(() => f.Service.ReconcileAsync(default)); Check(movie.Writes == 0, "Corrupt state must not write metadata");
    var state = new LedgerState(); var a = new AddedRecord { Keys = new() { "movie:tmdb=1" }, FirstAddedUtc = old };
    var b = new AddedRecord { Keys = new() { "movie:tmdb=1" }, FirstAddedUtc = recent };
    state.Records.Add(a.Id, a); state.Records.Add(b.Id, b); f.Store.Save(state); f.Restart();
    await Throws<InvalidDataException>(() => f.Service.ReconcileAsync(default));
}
));
tests.Add(("Real store uses private permissions, atomic saves and a previous backup", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("1002", old); await f.Service.InitializeAsync(default); movie.DateCreated = recent; await f.Event(movie);
    Check(File.Exists(Path.Combine(f.Root, "first-added", "ledger.previous.json")), "Previous ledger backup must exist");
    Check(!Directory.EnumerateFiles(Path.Combine(f.Root, "first-added"), "*.tmp").Any(), "Temporary files must be cleaned up");
    if (!OperatingSystem.IsWindows()) Check((File.GetUnixFileMode(f.LedgerPath) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0, "Ledger must be private to service account");
}
));
tests.Add(("Hosted events retry failed writes and unsubscribe at shutdown", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("1101", old); await f.Service.InitializeAsync(default);
    using var host = new LibraryEvents(f.Library, f.Service, NullLogger<LibraryEvents>.Instance);
    await host.StartAsync(default); Check(f.Updated is not null && f.Added is not null, "Host must subscribe to both events");
    var blocked = f.Movie("1102", old); await f.Event(blocked);
    blocked.DateCreated = recent; f.Store.FailNextSave = true;
    f.Updated!(f.Library, new() { Item = blocked, UpdateReason = ItemUpdateType.MetadataImport });
    movie.NextWriteError = new TimeoutException();
    movie.DateCreated = recent; f.Updated!(f.Library, new() { Item = movie, UpdateReason = ItemUpdateType.MetadataImport });
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (movie.Writes == 0) await Task.Delay(10, timeout.Token);
    Check(movie.DateCreated == old, "Hosted event must retry a timeout");
    Check(blocked.Writes == 0, "A ledger error must not trigger a repository retry");
    await host.StopAsync(default); Check(f.Updated is null && f.Added is null && f.Removed is null, "Shutdown must unsubscribe handlers");
}
));
tests.Add(("Admin API and release DLL privacy", () =>
{
    var attribute = typeof(FirstAddedController).GetCustomAttribute<AuthorizeAttribute>();
    Check(attribute?.Policy == "RequiresElevation"
        && typeof(FirstAddedController).GetMethods().All(m => m.GetCustomAttribute<AllowAnonymousAttribute>() is null),
        "Administrative endpoints must require administrator elevation");
    Check(typeof(ArrDeletionController).GetMethod("Notify")!.GetCustomAttribute<AllowAnonymousAttribute>() is not null,
        "Only the dedicated callback uses scoped authentication");
    var dll = File.ReadAllBytes(typeof(Plugin).Assembly.Location);
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    Check(!Encoding.UTF8.GetString(dll).Contains(home, StringComparison.OrdinalIgnoreCase)
        && !Encoding.Unicode.GetString(dll).Contains(home, StringComparison.OrdinalIgnoreCase), "Release DLL must not embed local home path");
    return Task.CompletedTask;
}
));
tests.Add(("Shared episode IMDb IDs stay separate during initialization and rollback", async () =>
{
    using var f = new Fixture(); var series = f.Series("1201");
    var first = f.Episode(series, 1, 1, old); first.SetProviderId(MetadataProvider.Imdb, "tt0012001");
    var second = f.Episode(series, 1, 2, recent); second.SetProviderId(MetadataProvider.Imdb, "tt0012001");
    await f.Service.InitializeAsync(default);
    var state = f.Store.Load();
    Check(state.Records.Count == 2, "Shared IMDb must not collapse different episode coordinates");
    Check(state.Records.Values.Any(r => r.FirstAddedUtc == old) && state.Records.Values.Any(r => r.FirstAddedUtc == recent),
        "Each episode must keep its own baseline");
    Check(state.Records.Values.All(r => r.Keys.Contains("episode:imdb=tt0012001")), "The shared weak alias must be retained");
    Check(first.Writes == 0 && second.Writes == 0, "Initialization must never write dates");
    f.Restart(); first.DateCreated = recent; second.DateCreated = recent.AddDays(1);
    await f.Service.ReconcileAsync(default);
    Check(first.DateCreated == old && second.DateCreated == recent, "Replacements must keep their own dates after restart");
    Check(first.Writes == 1 && second.Writes == 1, "Each episode must get its own journaled write");
    await f.Service.RollbackAsync(default);
    Check(first.DateCreated == recent && second.DateCreated == recent.AddDays(1), "Rollback must restore both original dates");
    Check(f.Store.Load().Records.Count == 2 && f.Store.Load().InitializedScopes.Count == 0,
        "Rollback must preserve records and revoke scopes");
}
));
tests.Add(("Incremental shared IMDb events are order independent", async () =>
{
    foreach (var reverse in new[] { false, true })
    {
        using var f = new Fixture(); await f.Service.InitializeAsync(default);
        var series = f.Series("1301");
        var first = f.Episode(series, 1, 1, old); first.SetProviderId(MetadataProvider.Imdb, "tt0013001");
        first.SetProviderId(MetadataProvider.Tmdb, "13001");
        var second = f.Episode(series, 1, 2, recent); second.SetProviderId(MetadataProvider.Imdb, "tt0013001");
        second.SetProviderId(MetadataProvider.Tmdb, "13002");
        foreach (var episode in reverse ? new[] { second, first } : new[] { first, second })
            Check(await f.Event(episode) == "Recorded", "Each distinct episode must be recorded");
        Check(f.Store.Load().Records.Count == 2, "Incremental events must not merge shared IMDb episodes");
        f.Items.Remove(first); f.Items.Remove(second);
        var firstUpgrade = f.Episode(series, 1, 1, recent.AddDays(2));
        firstUpgrade.SetProviderId(MetadataProvider.Imdb, "tt0013001"); firstUpgrade.SetProviderId(MetadataProvider.Tmdb, "13001");
        var secondUpgrade = f.Episode(series, 1, 2, recent.AddDays(3));
        secondUpgrade.SetProviderId(MetadataProvider.Imdb, "tt0013001"); secondUpgrade.SetProviderId(MetadataProvider.Tmdb, "13002");
        await f.Service.ReconcileAsync(default);
        Check(firstUpgrade.DateCreated == old && secondUpgrade.DateCreated == recent,
            "Event order must not affect either replacement date");
    }
}
));
tests.Add(("Unobserved mixed weak-only and strong-keyed episodes are order independent", async () =>
{
    foreach (var (strongFirst, incremental) in new[] { (true, false), (false, false), (true, true), (false, true) })
    {
        using var f = new Fixture(); var series = f.Series("1801"); series.ProviderIds.Clear();
        if (incremental) await f.Service.InitializeAsync(default);
        TestEpisode strong, weak;
        if (strongFirst) { strong = f.Episode(series, 1, 1, old); weak = f.Episode(series, 1, 2, recent); }
        else { weak = f.Episode(series, 1, 2, recent); strong = f.Episode(series, 1, 1, old); }
        strong.SetProviderId(MetadataProvider.Imdb, "tt0018001"); strong.SetProviderId(MetadataProvider.Tmdb, "18001");
        weak.SetProviderId(MetadataProvider.Imdb, "tt0018001");
        if (incremental)
            foreach (var item in strongFirst ? new[] { strong, weak } : new[] { weak, strong })
                Check(await f.Event(item) == (item == strong ? "Recorded" : "Identity conflict"),
                    "Only the strong-keyed mixed episode may be recorded");
        else await f.Service.InitializeAsync(default);
        var state = f.Store.Load();
        Check(state.Records.Count == 1, "Only the strong-keyed item may create a record");
        Check(state.Records.Values.Single().Keys.Contains("episode:tmdb=18001"), "The strong record must keep its strong key");
        Check(state.Records.Values.Single().FirstAddedUtc == old, "The strong record must keep its baseline");
        Check(strong.Writes == 0 && weak.Writes == 0, "Initialization and first events must not write dates");
        Check(!state.Observations.ContainsKey(weak.Id.ToString("N")), "The weak-only item must stay unobserved");
        f.Restart(); f.Items.Remove(strong); f.Items.Remove(weak);
        var strongUpgrade = f.Episode(series, 1, 1, recent.AddDays(2));
        strongUpgrade.SetProviderId(MetadataProvider.Imdb, "tt0018001"); strongUpgrade.SetProviderId(MetadataProvider.Tmdb, "18001");
        var weakUpgrade = f.Episode(series, 1, 2, recent.AddDays(3));
        weakUpgrade.SetProviderId(MetadataProvider.Imdb, "tt0018001");
        await f.Service.ReconcileAsync(default);
        Check(strongUpgrade.DateCreated == old, "The strong-keyed episode must restore its own date");
        Check(weakUpgrade.DateCreated == recent.AddDays(3) && weakUpgrade.Writes == 0,
            "An unobserved weak-only replacement must not inherit either baseline");
        Check(strongUpgrade.Writes == 1, "Only the unambiguously identified replacement should get a write");
        var lostStrongId = f.Episode(series, 1, 1, recent.AddDays(4));
        lostStrongId.SetProviderId(MetadataProvider.Imdb, "tt0018001");
        Check(await f.Event(lostStrongId) == "Identity conflict" && lostStrongId.Writes == 0
            && lostStrongId.DateCreated == recent.AddDays(4), "Losing a strong ID must not inherit the raw baseline");
        Check(f.Store.Load().Records.Count == 1, "Skipped raw items must not split the strong record");
        Check(!f.Store.Load().Observations.ContainsKey(lostStrongId.Id.ToString("N")), "Skipped raw items must not be pinned");
    }
}
));
tests.Add(("An unobserved shared episode IMDb alone is skipped", async () =>
{
    using var f = new Fixture(); var series = f.Series("1401"); series.ProviderIds.Clear();
    var first = f.Episode(series, 1, 1, old); first.SetProviderId(MetadataProvider.Imdb, "tt0014001");
    first.SetProviderId(MetadataProvider.Tmdb, "14001");
    var second = f.Episode(series, 1, 2, recent); second.SetProviderId(MetadataProvider.Imdb, "tt0014001");
    second.SetProviderId(MetadataProvider.Tmdb, "14002");
    await f.Service.InitializeAsync(default);
    Check(f.Store.Load().Records.Count == 2, "Strong IDs must keep shared IMDb episodes separate");
    var onlyImdb = f.Episode(series, 1, 3, recent.AddDays(2)); onlyImdb.SetProviderId(MetadataProvider.Imdb, "tt0014001");
    Check(await f.Event(onlyImdb) == "Identity conflict", "A shared IMDb alone must not choose either strong record");
    Check(onlyImdb.DateCreated == recent.AddDays(2) && onlyImdb.Writes == 0, "A skipped shared IMDb item must keep its own date");
    var state = f.Store.Load();
    Check(state.Records.Count == 2, "The shared IMDb must not create a raw record");
    Check(!state.Observations.ContainsKey(onlyImdb.Id.ToString("N")), "The shared IMDb must not pin a record");
    var row = (await f.Service.PreviewAsync(default)).Single(r => r.ItemId == onlyImdb.Id.ToString("N"));
    Check(row.Action == "Identity conflict" && row.Reason == "Episode IMDb ID alone is not sufficient to identify this item",
        "Preview must explain an insufficient episode IMDb identity");
    var swept = f.Episode(series, 1, 4, recent.AddDays(3)); swept.SetProviderId(MetadataProvider.Imdb, "tt0014001");
    await f.Service.ReconcileAsync(default);
    Check(swept.DateCreated == recent.AddDays(3) && swept.Writes == 0,
        "An unobserved item with a known shared alias must not inherit any baseline");
    Check(f.Store.Load().Records.Count == 2, "Skipped sweeps must not create raw records");
}
));
tests.Add(("An observed legacy IMDb-only record keeps its date and learns a strong alias", async () =>
{
    using var f = new Fixture(); var series = f.Series("1501"); series.ProviderIds.Clear();
    var replacement = f.Episode(series, 1, 1, old);
    var state = new LedgerState();
    var legacy = new AddedRecord { Keys = new() { "episode:imdb=tt0015001" }, FirstAddedUtc = old };
    state.Records.Add(legacy.Id, legacy); state.InitializedScopes.Add(f.Folder.Id.ToString("N") + ":Episode");
    state.Observations[replacement.Id.ToString("N")] = new() { RecordId = legacy.Id, LastDateUtc = old };
    f.Store.Save(state); f.Restart();
    replacement.DateCreated = recent; replacement.SetProviderId(MetadataProvider.Imdb, "tt0015001");
    Check(await f.Event(replacement) == "Restored" && replacement.DateCreated == old && replacement.Writes == 1,
        "An observed legacy IMDb-only replacement must keep its recorded date");
    var saved = f.Store.Load();
    Check(saved.Records.ContainsKey(legacy.Id) && saved.Records[legacy.Id].FirstAddedUtc == old,
        "Legacy record ID and date must survive");
    Check(saved.Records[legacy.Id].Keys.Contains("episode:imdb=tt0015001"), "The legacy raw IMDb key must be retained");
    replacement.DateCreated = recent.AddDays(1); replacement.SetProviderId(MetadataProvider.Tmdb, "15001");
    Check(await f.Event(replacement) == "Restored", "Later strong alias enrichment must stay on the same record");
    saved = f.Store.Load();
    Check(saved.Records[legacy.Id].Keys.Contains("episode:tmdb=15001"), "A later strong alias must be learned");
    Check(saved.Records.Count == 1, "Observed legacy enrichment must not add a record");
}
));
tests.Add(("A legacy raw baseline is never transferred to an unobserved IMDb-only item", async () =>
{
    foreach (var (strongFirst, incremental) in new[] { (true, false), (false, false), (true, true), (false, true) })
    {
        using var f = new Fixture(); var series = f.Series("1901"); series.ProviderIds.Clear();
        var state = new LedgerState();
        var legacy = new AddedRecord { Keys = new() { "episode:imdb=tt0019001" }, FirstAddedUtc = old };
        state.Records.Add(legacy.Id, legacy); state.InitializedScopes.Add(f.Folder.Id.ToString("N") + ":Episode");
        f.Store.Save(state); f.Restart();
        var bare = f.Episode(series, 1, 1, recent); bare.SetProviderId(MetadataProvider.Imdb, "tt0019001");
        var strong = f.Episode(series, 1, 2, recent.AddDays(1));
        strong.SetProviderId(MetadataProvider.Imdb, "tt0019001"); strong.SetProviderId(MetadataProvider.Tmdb, "19001");
        if (incremental)
            foreach (var item in strongFirst ? new[] { strong, bare } : new[] { bare, strong })
                Check(await f.Event(item) == (item == strong ? "Recorded" : "Identity conflict"),
                    "Only the strong-keyed item may be recorded next to a legacy raw baseline");
        else await f.Service.ReconcileAsync(default);
        var saved = f.Store.Load();
        Check(bare.DateCreated == recent && bare.Writes == 0, "The bare item must keep its date and receive no write");
        Check(strong.DateCreated == recent.AddDays(1) && strong.Writes == 0, "The strong item must keep its date and receive no write");
        Check(saved.Records[legacy.Id].FirstAddedUtc == old
            && saved.Records[legacy.Id].Keys.SequenceEqual(new[] { "episode:imdb=tt0019001" }),
            "The legacy record must not gain keys or change date");
        Check(saved.Records.Count == 2, "Only the strong item may add a record");
        Check(!saved.Observations.ContainsKey(bare.Id.ToString("N")), "The bare item must stay unobserved");
        Check(saved.Observations.TryGetValue(strong.Id.ToString("N"), out var observed)
            && observed.RecordId != legacy.Id, "The strong item must be observed on its own record");
    }
}
));
tests.Add(("Initializing unobserved raw IMDb dates is order independent", async () =>
{
    var orders = new[] { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } };
    foreach (var order in orders)
    {
        using var f = new Fixture(); var series = f.Series("1902"); series.ProviderIds.Clear();
        var dates = new[] { recent, old, recent.AddDays(1) }; var items = new TestEpisode[3];
        foreach (var index in order)
        {
            var item = f.Episode(series, 1, index + 1, dates[index]);
            item.SetProviderId(MetadataProvider.Imdb, "tt0019002");
            if (index == 2) item.SetProviderId(MetadataProvider.Tmdb, "19002");
            items[index] = item;
        }
        await f.Service.InitializeAsync(default);
        var state = f.Store.Load();
        Check(state.Records.Count == 1, "Unobserved raw-only episodes must not seed records");
        Check(state.Records.Values.Single().FirstAddedUtc == recent.AddDays(1)
            && state.Records.Values.Single().Keys.Contains("episode:tmdb=19002"),
            "Only the confirmed strong identity may seed a baseline");
        Check(items.All(i => i.Writes == 0), "Initialization must not write dates");
        Check(items[0].DateCreated == recent && items[1].DateCreated == old && items[2].DateCreated == recent.AddDays(1),
            "Initialization must not rewrite dates");
        Check(!state.Observations.ContainsKey(items[0].Id.ToString("N"))
            && !state.Observations.ContainsKey(items[1].Id.ToString("N")), "Raw-only items must not be pinned");
        Check(state.Observations.ContainsKey(items[2].Id.ToString("N")), "The strong item must be observed");
    }
}
));
tests.Add(("An unobserved strong-keyed replacement can regain its strong ID", async () =>
{
    using var f = new Fixture(); var series = f.Series("1903"); series.ProviderIds.Clear();
    var original = f.Episode(series, 1, 1, old);
    original.SetProviderId(MetadataProvider.Imdb, "tt0019003"); original.SetProviderId(MetadataProvider.Tmdb, "19003");
    await f.Service.InitializeAsync(default);
    f.Items.Remove(original);
    var bare = f.Episode(series, 1, 1, recent); bare.SetProviderId(MetadataProvider.Imdb, "tt0019003");
    Check(await f.Event(bare) == "Identity conflict", "A replacement losing strong IDs must not seed a raw baseline");
    var saved = f.Store.Load();
    Check(saved.Records.Count == 1 && !saved.Observations.ContainsKey(bare.Id.ToString("N")),
        "A skipped raw replacement must not create or pin a record");
    Check(bare.DateCreated == recent && bare.Writes == 0, "A skipped raw replacement must keep its date");
    bare.SetProviderId(MetadataProvider.Tmdb, "19003");
    Check(await f.Event(bare) == "Restored" && bare.DateCreated == old && bare.Writes == 1,
        "Regained strong IDs must match the original record");
    saved = f.Store.Load();
    Check(saved.Records.Count == 1 && saved.Observations[bare.Id.ToString("N")].RecordId == saved.Records.Keys.Single(),
        "The regained strong identity must pin the original record");
}
));
tests.Add(("Pending writes without observations remain recoverable", async () =>
{
    {
        using var f = new Fixture(); var series = f.Series("1904"); series.ProviderIds.Clear();
        var item = f.Episode(series, 1, 1, recent); item.SetProviderId(MetadataProvider.Imdb, "tt0019004");
        var state = new LedgerState();
        var record = new AddedRecord { Keys = new() { "episode:imdb=tt0019004" }, FirstAddedUtc = old };
        state.Records.Add(record.Id, record); state.InitializedScopes.Add(f.Folder.Id.ToString("N") + ":Episode");
        state.Writes[item.Id.ToString("N")] = new()
        {
            ItemId = item.Id.ToString("N"), RecordId = record.Id, OriginalDateUtc = recent,
            AppliedDateUtc = old, PreviousDateUtc = recent, PendingWrite = true
        };
        f.Store.Save(state); f.Restart();
        var saves = f.Store.Saves;
        var preview = await f.Service.PreviewAsync(default);
        Check(preview.Single().Action == "Write pending" && f.Store.Saves == saves && item.Writes == 0,
            "Preview must agree with pending recovery without writing");
        var result = await f.Service.ReconcileAsync(default);
        Check(result.Restored == 1 && item.DateCreated == old && item.Writes == 1,
            "Reconcile must finish a pending write through journal ownership");
        Check(f.Store.Load().Observations[item.Id.ToString("N")].RecordId == record.Id,
            "A completed retry must restore the observation");
    }
    {
        using var f = new Fixture(); var series = f.Series("1905"); series.ProviderIds.Clear();
        var item = f.Episode(series, 1, 1, old); item.SetProviderId(MetadataProvider.Imdb, "tt0019005");
        var state = new LedgerState();
        var record = new AddedRecord { Keys = new() { "episode:imdb=tt0019005" }, FirstAddedUtc = old };
        state.Records.Add(record.Id, record); state.InitializedScopes.Add(f.Folder.Id.ToString("N") + ":Episode");
        state.Writes[item.Id.ToString("N")] = new()
        {
            ItemId = item.Id.ToString("N"), RecordId = record.Id, OriginalDateUtc = recent,
            AppliedDateUtc = old, PreviousDateUtc = recent, PendingWrite = true
        };
        f.Store.Save(state); f.Restart();
        Check((await f.Service.RollbackAsync(default)).Restored == 1 && item.DateCreated == recent,
            "Rollback must restore a pending write through journal ownership");
        Check(f.Store.Load().Writes.Count == 0 && f.Store.Load().Observations[item.Id.ToString("N")].RecordId == record.Id,
            "Rollback must remove the journal and record its observation");
    }
}
));
tests.Add(("Shared IMDb records keep manual dates and reject same-item reidentification", async () =>
{
    using var f = new Fixture(); var series = f.Series("1601");
    var first = f.Episode(series, 1, 1, old); first.SetProviderId(MetadataProvider.Imdb, "tt0016001");
    first.SetProviderId(MetadataProvider.Tmdb, "16001");
    var second = f.Episode(series, 1, 2, recent); second.SetProviderId(MetadataProvider.Imdb, "tt0016001");
    second.SetProviderId(MetadataProvider.Tmdb, "16002");
    await f.Service.InitializeAsync(default);
    Check(f.Store.Load().Records.Count == 2, "Shared IMDb episodes must remain separate");
    var manual = old.AddDays(6); first.DateCreated = manual;
    Check(await f.Event(first, ItemUpdateType.MetadataEdit) == "Manual date retained", "A manual date must stay local to its record");
    var saved = f.Store.Load();
    Check(saved.Records.Values.Any(r => r.FirstAddedUtc == manual) && saved.Records.Values.Any(r => r.FirstAddedUtc == recent),
        "A manual date must not change the other episode");
    first.DateCreated = recent.AddDays(4); first.SetProviderId(MetadataProvider.Tmdb, "16999"); first.IndexNumber = 9;
    Check(await f.Event(first) == "Identity conflict", "Same-item reidentification must fail closed even with shared IMDb");
    Check(first.Writes == 0 && f.Store.Load().Records.Count == 2, "Reidentification must not add or reassign records");
    saved = f.Store.Load();
    Check(saved.Records.Values.Any(r => r.FirstAddedUtc == manual) && saved.Records.Values.Any(r => r.FirstAddedUtc == recent),
        "Manual and second baselines must survive reidentification");
    var colliding = f.Episode(series, 1, 8, recent.AddDays(6));
    colliding.SetProviderId(MetadataProvider.Imdb, "tt0016001"); colliding.SetProviderId(MetadataProvider.Tmdb, "16001");
    Check(await f.Event(colliding) == "Identity conflict" && f.Store.Load().Records.Count == 2,
        "Disagreeing strong keys must fail closed without a new record");
    second.DateCreated = recent.AddDays(5); await f.Service.ReconcileAsync(default);
    Check(second.DateCreated == recent && second.Writes == 1, "The unrelated shared-IMDb episode must still restore");
}
));
tests.Add(("Disjoint strong episode IDs sharing only IMDb stay separate", async () =>
{
    using var f = new Fixture(); var series = f.Series("1701"); series.ProviderIds.Clear();
    var original = f.Episode(series, 1, 1, old);
    original.SetProviderId(MetadataProvider.Imdb, "tt0017001");
    original.SetProviderId(MetadataProvider.Tmdb, "17001");
    await f.Service.InitializeAsync(default);
    Check(f.Store.Load().Records.Count == 1, "The original episode must be recorded once");
    var other = f.Episode(series, 1, 2, recent);
    other.SetProviderId(MetadataProvider.Imdb, "tt0017001");
    other.SetProviderId(MetadataProvider.Tvdb, "17002");
    await f.Service.ReconcileAsync(default);
    Check(other.DateCreated == recent && other.Writes == 0,
        "A disjoint strong namespace alone must not inherit the original date");
    var saved = f.Store.Load();
    Check(saved.Records.Count == 2, "A different strong namespace must create a separate record");
    Check(saved.Records.Values.Any(r => r.FirstAddedUtc == old) && saved.Records.Values.Any(r => r.FirstAddedUtc == recent),
        "Both baselines must be preserved");
    Check(saved.Records.Values.All(r => r.Keys.Contains("episode:imdb=tt0017001")),
        "The shared weak alias may be retained on both records");
}
));
tests.Add(("A raw IMDb-only legacy record is not enriched by a different episode", async () =>
{
    using var f = new Fixture(); var state = new LedgerState();
    var legacy = new AddedRecord { Keys = new() { "episode:imdb=tt0017101" }, FirstAddedUtc = old };
    state.Records.Add(legacy.Id, legacy); state.InitializedScopes.Add(f.Folder.Id.ToString("N") + ":Episode");
    f.Store.Save(state); f.Restart();
    var series = f.Series("1711"); series.ProviderIds.Clear();
    var distinct = f.Episode(series, 1, 2, recent);
    distinct.SetProviderId(MetadataProvider.Imdb, "tt0017101");
    distinct.SetProviderId(MetadataProvider.Tmdb, "17102");
    await f.Service.ReconcileAsync(default);
    Check(distinct.DateCreated == recent && distinct.Writes == 0,
        "A different item must not restore the legacy date");
    var saved = f.Store.Load();
    Check(saved.Records.Count == 2 && saved.Records[legacy.Id].FirstAddedUtc == old,
        "The legacy record must keep its history");
    Check(saved.Records[legacy.Id].Keys.SequenceEqual(new[] { "episode:imdb=tt0017101" }),
        "The legacy record must not learn strong keys from a different item");
}
));
tests.Add(("A same-ID item cannot switch records through a shared weak alias", async () =>
{
    using var f = new Fixture(); var series = f.Series("1721"); series.ProviderIds.Clear();
    var first = f.Episode(series, 1, 1, old);
    first.SetProviderId(MetadataProvider.Imdb, "tt0017201"); first.SetProviderId(MetadataProvider.Tmdb, "17201");
    var second = f.Episode(series, 1, 2, recent);
    second.SetProviderId(MetadataProvider.Imdb, "tt0017201"); second.SetProviderId(MetadataProvider.Tmdb, "17202");
    await f.Service.InitializeAsync(default);
    Check(f.Store.Load().Records.Count == 2, "Different strong IDs must stay separate");
    first.DateCreated = recent.AddDays(2); first.SetProviderId(MetadataProvider.Tmdb, "17202");
    Check(await f.Event(first) == "Identity conflict", "Reidentification must not move the item to another record");
    Check(first.Writes == 0 && f.Store.Load().Records.Count == 2, "Conflict must not write or add records");
    var saved = f.Store.Load();
    Check(saved.Records.Values.Any(r => r.FirstAddedUtc == old) && saved.Records.Values.Any(r => r.FirstAddedUtc == recent),
        "Both stored baselines must survive");
}
));
tests.Add(("A same-ID item cannot replace its strong namespace through a shared weak alias", async () =>
{
    using var f = new Fixture(); var series = f.Series("1741"); series.ProviderIds.Clear();
    var item = f.Episode(series, 1, 1, old);
    item.SetProviderId(MetadataProvider.Imdb, "tt0017401");
    item.SetProviderId(MetadataProvider.Tmdb, "17401");
    await f.Service.InitializeAsync(default);
    item.DateCreated = recent; item.ProviderIds.Clear();
    item.SetProviderId(MetadataProvider.Imdb, "tt0017401");
    item.SetProviderId(MetadataProvider.Tvdb, "17402");
    Check(await f.Event(item) == "Identity conflict",
        "Replacing a record's strong namespace must fail closed even for a known item");
    var saved = f.Store.Load();
    Check(item.Writes == 0 && saved.Records.Count == 1 && saved.Records.Values.Single().FirstAddedUtc == old,
        "Reidentification must not rewrite the date or split the record");
}
));
tests.Add(("A known item resolves an ambiguous weak alias by its observation", async () =>
{
    using var f = new Fixture(); var series = f.Series("1751"); series.ProviderIds.Clear();
    var first = f.Episode(series, 1, 1, old);
    first.SetProviderId(MetadataProvider.Imdb, "tt0017501"); first.SetProviderId(MetadataProvider.Tmdb, "17501");
    var second = f.Episode(series, 1, 2, recent);
    second.SetProviderId(MetadataProvider.Imdb, "tt0017501"); second.SetProviderId(MetadataProvider.Tmdb, "17502");
    await f.Service.InitializeAsync(default);
    Check(f.Store.Load().Records.Count == 2, "Different strong IDs must stay separate");
    first.ProviderIds.Clear(); first.SetProviderId(MetadataProvider.Imdb, "tt0017501");
    first.DateCreated = recent.AddDays(2);
    Check(await f.Event(first) == "Restored", "The observed item must keep its own record");
    Check(first.DateCreated == old && first.Writes == 1, "The observed item must restore its own date");
    Check(f.Store.Load().Records.Count == 2, "Observation disambiguation must not add a record");
}
));
tests.Add(("Ledger accepts shared weak aliases but rejects duplicate strong keys", async () =>
{
    using var f = new Fixture(); var state = new LedgerState();
    var a = new AddedRecord { Keys = new() { "episode:imdb=tt0017301", "episode:tmdb=17301" }, FirstAddedUtc = old };
    var b = new AddedRecord { Keys = new() { "episode:imdb=tt0017301", "episode:tvdb=17302" }, FirstAddedUtc = recent };
    state.Records.Add(a.Id, a); state.Records.Add(b.Id, b); f.Store.Save(state); f.Restart();
    Check(f.Store.Load().Records.Count == 2, "Shared weak aliases must be readable");
    b.Keys.Add("episode:tmdb=17301"); f.Store.Save(state);
    await Throws<InvalidDataException>(() => { _ = f.Store.Load(); return Task.CompletedTask; });
    b.Keys.Remove("episode:tmdb=17301"); b.Keys.Add("episode:imdb=tt0017301"); f.Store.Save(state);
    await Throws<InvalidDataException>(() => { _ = f.Store.Load(); return Task.CompletedTask; });
}
));

tests.Add(("Consumed manual edits do not override later automatic imports", async () =>
{
    using var f = new Fixture();
    var a = f.Movie("29001", old); var b = f.Movie("29001", old);
    await f.Service.InitializeAsync(default);
    var manualA = old.AddDays(1); var manualB = old.AddDays(2);
    a.DateCreated = manualA; f.Service.CaptureEdit(a.Id, manualA, ItemUpdateType.MetadataEdit);
    await f.Event(a, ItemUpdateType.MetadataEdit);
    b.DateCreated = manualB; f.Service.CaptureEdit(b.Id, manualB, ItemUpdateType.MetadataEdit);
    await f.Event(b, ItemUpdateType.MetadataEdit);
    await f.Service.ReconcileAsync(default);
    Check(a.DateCreated == manualB && b.DateCreated == manualB, "Latest deliberate date must apply to both copies");
    a.DateCreated = manualA;
    Check(await f.Event(a, ItemUpdateType.MetadataImport) == "Restored", "A consumed edit must not turn an import into a manual edit");
    Check(a.DateCreated == manualB && f.Store.Load().Records.Single().Value.FirstAddedUtc == manualB,
        "Automatic import must retain the latest baseline");
}));
tests.Add(("Manual capture survives failed saves and newer captures", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("29002", old);
    await f.Service.InitializeAsync(default);
    var first = old.AddDays(1); var second = old.AddDays(2);
    movie.DateCreated = first; f.Service.CaptureEdit(movie.Id, first, ItemUpdateType.MetadataEdit);
    f.Store.FailNextSave = true;
    await Throws<IOException>(() => f.Service.ReconcileAsync(default));
    f.Store.AfterSave = () =>
    {
        f.Store.AfterSave = null;
        movie.DateCreated = second; f.Service.CaptureEdit(movie.Id, second, ItemUpdateType.MetadataEdit);
    };
    await f.Service.ReconcileAsync(default);
    await f.Service.ReconcileAsync(default);
    Check(movie.DateCreated == second && f.Store.Load().Records.Single().Value.FirstAddedUtc == second,
        "Failed save and concurrent new capture must not lose the manual baseline");
}));
tests.Add(("A missing primary ledger with a previous backup fails closed", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("29003", old);
    Check(f.Store.Load().Records.Count == 0, "A genuine first run starts empty");
    await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; await f.Event(movie);
    var previous = Path.Combine(Path.GetDirectoryName(f.LedgerPath)!, "ledger.previous.json");
    var bytes = File.ReadAllBytes(previous);
    File.Move(f.LedgerPath, f.LedgerPath + ".audit-missing");
    f.Restart();
    await Throws<InvalidDataException>(() => f.Service.InitializeAsync(default));
    Check(!File.Exists(f.LedgerPath) && File.ReadAllBytes(previous).SequenceEqual(bytes),
        "Missing ledger must not create a new history or overwrite its backup");
    Check(movie.Writes == 1 && movie.DateCreated == old, "Recovery error must not write metadata");
}));
tests.Add(("Preview identifies a pending repository write", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("29004", old);
    await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; movie.FailNextWrite = true;
    await Throws<IOException>(() => f.Event(movie));
    var saves = f.Store.Saves;
    Check((await f.Service.PreviewAsync(default)).Single().Action == "Write pending",
        "A failed repository write must not appear as Keep");
    Check(f.Store.Saves == saves && movie.Writes == 0, "Preview must remain read-only");
    await f.Service.ReconcileAsync(default);
    Check(movie.Writes == 1 && (await f.Service.PreviewAsync(default)).Single().Action == "Keep",
        "Successful recovery must clear the pending action");
}));
tests.Add(("Rollback restores the first pre-preservation date across repeated writes", async () =>
{
    using var f = new Fixture(); var movie = f.Movie("29005", old);
    await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; await f.Event(movie);
    movie.DateCreated = recent.AddDays(2); await f.Event(movie);
    Check(movie.DateCreated == old && movie.Writes == 2, "Both writes must preserve the baseline");
    var result = await f.Service.RollbackAsync(default);
    Check(result.Restored == 1 && movie.DateCreated == recent && f.Store.Load().Writes.Count == 0,
        "Global rollback restores the first pre-preservation date, not the last intermediate date");
}));
tests.Add(("A sweep records the earliest eligible copy of a new identity", async () =>
{
    foreach (var reverse in new[] { false, true })
    {
        using var f = new Fixture();
        await f.Service.InitializeAsync(default);
        var series = f.Series("29101");
        var first = f.Episode(series, 7, 8, reverse ? old : recent);
        var second = f.Episode(series, 7, 8, reverse ? recent : old);
        var locked = f.Episode(series, 7, 8, old.AddDays(-2)); locked.IsLocked = true;
        var outside = f.Episode(series, 7, 8, old.AddDays(-3)); f.MoveTo(outside, f.OtherFolder);
        var result = await f.Service.ReconcileAsync(default);
        Check(result.Recorded == 1 && result.Restored == 1, "Only eligible copies must establish one baseline");
        Check(f.Store.Load().Records.Single().Value.FirstAddedUtc == old, "Sweep must record earliest eligible date, regardless of item order");
        Check(first.DateCreated == old && second.DateCreated == old, "Both copies must retain the earliest date");
        Check(locked.Writes == 0 && outside.Writes == 0, "Locked and deselected copies must remain untouched");
        var older = f.Episode(series, 7, 8, old.AddDays(-1));
        await f.Service.ReconcileAsync(default);
        Check(older.DateCreated == old && f.Store.Load().Records.Single().Value.FirstAddedUtc == old,
            "A later older copy must not revise an existing baseline");
    }
}));
tests.Add(("Whole movie deletion resets only after confirmed absence and two hours", async () =>
{
    foreach (var hours in new[] { 1.99, 2.0, 48.0 })
    {
        using var f = new Fixture();
        var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
        var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
        var movie = f.Movie("29801", old); movie.Path = path;
        await f.Service.InitializeAsync(default);
        Check(await f.Service.RequestDeletionAsync(new("MovieDelete", false, new(29801, folder, Id: 1)), default) == 0,
            "Removing Arr monitoring alone must not arm a deletion");
        Check(await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29801, folder, Id: 1)), default) == 1,
            "A whole deletion request can be recorded before files are deleted");
        await f.Service.ReconcileAsync(default);
        Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc is null, "Present copies cannot start grace");
        f.Items.Remove(movie); Directory.Delete(folder, true);
        f.Clock.Advance(TimeSpan.FromMinutes(5)); await f.Service.ReconcileAsync(default);
        var absent = f.Clock.GetUtcNow().UtcDateTime;
        Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc == absent, "Grace starts only on confirmed disappearance");
        f.Restart();
        Check(await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29801, folder, Id: 1)), default) == 0,
            "Repeated notifications must not restart grace");
        f.Clock.Advance(TimeSpan.FromHours(hours)); Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
        var returned = f.Movie("29801", f.Clock.GetUtcNow().UtcDateTime); returned.Path = path;
        var acquired = returned.DateCreated;
        var preview = (await f.Service.PreviewAsync(default)).Single();
        Check(preview.Action == (hours >= 2 ? "Record new acquisition" : "Restore"), "Preview predicts reacquisition");
        await f.Event(returned);
        Check(returned.DateCreated == (hours >= 2 ? acquired : old), "Boundary is inclusive after two hours");
        Check(f.Store.Load().Records.Single().Value.Deletion is null, "Returning title consumes deletion intent");
    }
}));
tests.Add(("Unknown removal, retained versions and unavailable roots cannot arm grace", async () =>
{
    using var f = new Fixture();
    var firstFolder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var secondFolder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "4k")).FullName;
    var first = f.Movie("29802", old); first.Path = Path.Combine(firstFolder, "movie.mkv"); File.WriteAllText(first.Path, "test");
    var other = f.Movie("29802", old); other.Path = Path.Combine(secondFolder, "movie.mkv"); File.WriteAllText(other.Path, "test");
    await f.Service.InitializeAsync(default);
    f.Items.Remove(first); Directory.Delete(firstFolder, true);
    Check(await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29802, firstFolder, Id: 1)), default) == 1
        && f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc is null,
        "A remaining version in another folder prevents grace");
    f.Items.Remove(other); Directory.Delete(secondFolder, true);
    f.Clock.Advance(TimeSpan.FromMinutes(5)); await f.Service.ReconcileAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc is null, "Unknown disappearance never confirms deletion history");
    f.Clock.Advance(TimeSpan.FromDays(2)); await f.Service.ReconcileAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion is null, "Unconfirmed request expires");
    Directory.Move(f.MediaRoot, f.MediaRoot + "-offline");
    Check(await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29802, secondFolder, Id: 1)), default) == 0,
        "Unavailable storage cannot establish absence");
    Directory.Move(f.MediaRoot + "-offline", f.MediaRoot);
    Directory.CreateDirectory(secondFolder);
    var returned = f.Movie("29802", f.Clock.GetUtcNow().UtcDateTime); returned.Path = Path.Combine(secondFolder, "movie.mkv"); File.WriteAllText(returned.Path, "test");
    await f.Event(returned); Check(returned.DateCreated == old, "Unknown removal preserves history");
}));
tests.Add(("Series deletion applies to exact recorded episodes and ranges only", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "series")).FullName;
    var series = f.Series("29803"); var unrelated = f.Series("29804");
    var first = f.Episode(series, 1, 1, old); var pack = f.Episode(series, 1, 2, old); pack.IndexNumberEnd = 3;
    var other = f.Episode(unrelated, 1, 1, old);
    first.Path = Path.Combine(folder, "first.mkv"); pack.Path = Path.Combine(folder, "pack.mkv");
    File.WriteAllText(first.Path, "test"); File.WriteAllText(pack.Path, "test");
    await f.Service.InitializeAsync(default);
    f.Items.Remove(first); f.Items.Remove(pack); Directory.Delete(folder, true);
    Check(await f.Service.RequestDeletionAsync(new("SeriesDelete", true, Series: new(29803, folder, Id: 1)), default) == 2,
        "Only exact series identities are armed");
    f.Restart(); f.Clock.Advance(TimeSpan.FromHours(3)); Directory.CreateDirectory(folder);
    var returned = f.Episode(series, 1, 1, f.Clock.GetUtcNow().UtcDateTime);
    returned.Path = Path.Combine(folder, "first.mkv"); File.WriteAllText(returned.Path, "new");
    await f.Event(returned);
    Check(returned.DateCreated == f.Clock.GetUtcNow().UtcDateTime && other.DateCreated == old, "Reset the returning episode only");
    Check(f.Store.Load().Records.Values.Count(r => r.Deletion?.AbsentSinceUtc is not null) == 1,
        "Absent combined range retains its independent marker");
}));
tests.Add(("Consecutive explicit deletions of both versions start one grace period", async () =>
{
    using var f = new Fixture();
    var hd = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "hd")).FullName;
    var uhd = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "uhd")).FullName;
    var first = f.Movie("29805", old); first.Path = Path.Combine(hd, "movie.mkv"); File.WriteAllText(first.Path, "test");
    var second = f.Movie("29805", old); second.Path = Path.Combine(uhd, "movie.mkv"); File.WriteAllText(second.Path, "test");
    await f.Service.InitializeAsync(default);
    await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29805, hd, Id: 1)), default);
    // Both Arr notifications can arrive before Jellyfin removes the old rows.
    await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29805, uhd, Id: 1)), default);
    f.Items.Remove(first); Directory.Delete(hd, true);
    await f.Service.ConfirmRemovalAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc is null, "Last copy still exists");
    f.Items.Remove(second); Directory.Delete(uhd, true); f.Clock.Advance(TimeSpan.FromMinutes(10));
    await f.Service.ConfirmRemovalAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc == f.Clock.GetUtcNow().UtcDateTime,
        "Both explicitly deleted versions confirm absence");
}));
tests.Add(("A new acquisition cannot be rolled back by a previous acquisition journal", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29806", old); movie.Path = path;
    await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; await f.Event(movie);
    Check(f.Store.Load().Writes.Count == 1, "Previous acquisition has a durable journal");
    f.Items.Remove(movie); Directory.Delete(folder, true);
    await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29806, folder, Id: 1)), default);
    f.Clock.Advance(TimeSpan.FromHours(3));
    Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
    movie.DateCreated = f.Clock.GetUtcNow().UtcDateTime; f.Items.Add(movie);
    var acquired = movie.DateCreated;
    await f.Event(movie);
    Check(f.Store.Load().Writes.Single().Value.ManualOverride, "Old journal is retired without erasing it");
    Check((await f.Service.RollbackAsync(default)).Restored == 0 && movie.DateCreated == acquired,
        "Old acquisition cannot roll back the returning same item ID");
}));
tests.Add(("An early reacquisition processed late still preserves its old date", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29807", old); movie.Path = path; await f.Service.InitializeAsync(default);
    f.Items.Remove(movie); Directory.Delete(folder, true);
    await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29807, folder, Id: 1)), default);
    f.Clock.Advance(TimeSpan.FromMinutes(30)); Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
    var returned = f.Movie("29807", f.Clock.GetUtcNow().UtcDateTime); returned.Path = path;
    f.Clock.Advance(TimeSpan.FromHours(3)); await f.Service.ReconcileAsync(default);
    Check(returned.DateCreated == old, "Use actual native date as well as the observation time");
}));
tests.Add(("Pending deletion cannot confirm during missing storage or a stale library row", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29808", old); movie.Path = path; await f.Service.InitializeAsync(default);
    await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29808, folder, Id: 1)), default);
    Directory.Delete(folder, true);
    await f.Service.ConfirmRemovalAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc is null, "Stale indexed copy blocks confirmation");
    f.Items.Remove(movie);
    Directory.Move(f.MediaRoot, f.MediaRoot + "-offline");
    await f.Service.ConfirmRemovalAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc is null, "Unavailable root blocks confirmation");
    Directory.Move(f.MediaRoot + "-offline", f.MediaRoot);
    await f.Service.ConfirmRemovalAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc is not null, "Healthy root and no indexed copy confirm");
}));
tests.Add(("Late duplicate deletion notifications cannot rearm a new acquisition", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29809", old); movie.Path = path; await f.Service.InitializeAsync(default);
    f.Items.Remove(movie); Directory.Delete(folder, true);
    var deletion = new ArrDeletion("MovieDelete", true, new(29809, folder, Id: 11));
    await f.Service.RequestDeletionAsync(deletion, default);
    f.Clock.Advance(TimeSpan.FromHours(3));
    Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
    var returned = f.Movie("29809", f.Clock.GetUtcNow().UtcDateTime); returned.Path = path;
    await f.Event(returned); var acquired = returned.DateCreated;
    f.Restart();
    Check(await f.Service.RequestDeletionAsync(deletion, default) == 0, "Same deleted Arr entry cannot arm again");
    f.Items.Remove(returned); Directory.Delete(folder, true);
    await f.Service.ConfirmRemovalAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion is null, "Unknown later disappearance cannot inherit an old notification");
    f.Clock.Advance(TimeSpan.FromHours(3)); Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
    var again = f.Movie("29809", f.Clock.GetUtcNow().UtcDateTime); again.Path = path; await f.Event(again);
    Check(again.DateCreated == acquired, "Unconfirmed loss preserves current acquisition");
    f.Items.Remove(again); Directory.Delete(folder, true);
    Check(await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29809, folder, Id: 12)), default) == 1,
        "A newly created Arr entry has a new ID and can be deleted intentionally");
}));
tests.Add(("Invalid, mismatched and unrelated Arr notifications do nothing", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var movie = f.Movie("29810", old); movie.Path = Path.Combine(folder, "movie.mkv");
    File.WriteAllText(movie.Path, "test"); movie.SetProviderId(MetadataProvider.Imdb, "tt0123456");
    await f.Service.InitializeAsync(default);
    var saves = f.Store.Saves;
    foreach (var request in new ArrDeletion[] {
        new("Test", false), new("MovieFileDelete", true, new(29810, folder, Id: 1)),
        new("MovieDelete", true, new(29810, folder)), new("MovieDelete", true, new(29811, folder, Id: 1)),
        new("MovieDelete", true, new(29810, folder, "tt9999999", 1)),
        new("MovieDelete", true, new(29810, f.MediaRoot, Id: 1)),
        new("MovieDelete", true, new(29810, Path.Combine(folder, "nested"), Id: 1))
    }) Check(await f.Service.RequestDeletionAsync(request, default) == 0, "Only a scoped compatible whole deletion can arm");
    Check(f.Store.Saves == saves, "Rejected notification must not write the ledger");
    var json = JsonSerializer.Serialize(new { eventType = "MovieDelete", deletedFiles = true,
        movie = new { id = 3, tmdbId = 29810, imdbId = "tt0123456", folderPath = folder }, instanceName = "Radarr" });
    var payload = JsonSerializer.Deserialize<ArrDeletion>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    Check(await f.Service.RequestDeletionAsync(payload, default) == 1, "Native camel case payload is accepted");
}));
tests.Add(("Reacquisition cannot supersede a pending repository journal", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var movie = f.Movie("29812", old); movie.Path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(movie.Path, "test");
    await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; movie.FailNextWrite = true;
    await Throws<IOException>(() => f.Event(movie));
    f.Items.Remove(movie); Directory.Delete(folder, true);
    Check(await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29812, folder, Id: 1)), default) == 0,
        "Never reset a record with pending journal recovery");
    Check(f.Store.Load().Writes.Single().Value.PendingWrite, "Pending write survives deletion signal");
}));
tests.Add(("A locked copy returning during grace cancels the new acquisition", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29901", old); movie.Path = path;
    await f.Service.InitializeAsync(default);
    f.Items.Remove(movie); Directory.Delete(folder, true);
    await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29901, folder, Id: 1)), default);
    f.Clock.Advance(TimeSpan.FromMinutes(30)); Directory.CreateDirectory(folder); File.WriteAllText(path, "returned");
    var locked = f.Movie("29901", f.Clock.GetUtcNow().UtcDateTime); locked.Path = path; locked.IsLocked = true;
    await f.Event(locked);
    Check(f.Store.Load().Records.Single().Value.Deletion is null, "Locked return cancels the marker durably");
    f.Items.Remove(locked); Directory.Delete(folder, true);
    f.Restart();
    f.Clock.Advance(TimeSpan.FromHours(3));
    var newerFolder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "uhd")).FullName;
    var newer = f.Movie("29901", f.Clock.GetUtcNow().UtcDateTime); newer.Path = Path.Combine(newerFolder, "movie.mkv"); File.WriteAllText(newer.Path, "newer");
    await f.Event(newer);
    Check(f.Store.Load().Records.Single().Value.FirstAddedUtc == old && newer.DateCreated == old && locked.Writes == 0,
        "An early locked returning copy must prevent a later baseline reset");
}));
tests.Add(("An earlier indexed copy blocks reacquisition before its event is processed", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29902", old); movie.Path = path;
    await f.Service.InitializeAsync(default);
    f.Items.Remove(movie); Directory.Delete(folder, true);
    await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29902, folder, Id: 1)), default);
    f.Clock.Advance(TimeSpan.FromMinutes(30)); Directory.CreateDirectory(folder); File.WriteAllText(path, "returned");
    var earlier = f.Movie("29902", f.Clock.GetUtcNow().UtcDateTime); earlier.Path = path;
    f.Clock.Advance(TimeSpan.FromHours(3));
    var later = f.Movie("29902", f.Clock.GetUtcNow().UtcDateTime);
    var uhd = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "uhd")).FullName;
    later.Path = Path.Combine(uhd, "movie.mkv"); File.WriteAllText(later.Path, "newer");
    var preview = (await f.Service.PreviewAsync(default)).Single(r => r.ItemId == later.Id.ToString("N"));
    Check(preview.Action == "Restore", "Preview must not propose a reset when an earlier copy exists");
    await f.Event(later); await f.Event(earlier);
    Check(f.Store.Load().Records.Single().Value.FirstAddedUtc == old && later.DateCreated == old && earlier.DateCreated == old,
        "Event ordering cannot reset the date when another copy returned during grace");
}));
tests.Add(("Failed saves do not consume deletion intent or commit a new acquisition", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29903", old); movie.Path = path;
    await f.Service.InitializeAsync(default);
    movie.DateCreated = recent; await f.Event(movie);
    var original = File.ReadAllBytes(f.LedgerPath);
    f.Items.Remove(movie); Directory.Delete(folder, true);
    var deletion = new ArrDeletion("MovieDelete", true, new(29903, folder, Id: 1));
    f.Store.FailNextSave = true;
    await Throws<IOException>(() => f.Service.RequestDeletionAsync(deletion, default));
    Check(File.ReadAllBytes(f.LedgerPath).SequenceEqual(original), "Failed request save must leave previous ledger unchanged");
    Check(await f.Service.RequestDeletionAsync(deletion, default) == 1, "Same notification is retryable after failed save");
    Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc is not null, "Confirmed absence survives retry");
    f.Clock.Advance(TimeSpan.FromHours(3)); Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
    movie.DateCreated = f.Clock.GetUtcNow().UtcDateTime; f.Items.Add(movie);
    var acquired = movie.DateCreated;
    var before = File.ReadAllBytes(f.LedgerPath);
    f.Store.FailNextSave = true;
    await Throws<IOException>(() => f.Event(movie));
    Check(File.ReadAllBytes(f.LedgerPath).SequenceEqual(before) && movie.DateCreated == acquired && movie.Writes == 1,
        "Failed new acquisition save neither alters metadata nor loses pending absence or old journal");
    f.Restart();
    await f.Event(movie);
    var state = f.Store.Load();
    Check(state.Records.Single().Value.FirstAddedUtc == acquired && state.Records.Single().Value.Deletion is null
        && state.Writes.Single().Value.ManualOverride && movie.Writes == 1,
        "Retry after restart commits the new date and retires the previous journal");
}));
tests.Add(("An ambiguous late disappearance cannot reuse an expired whole-entry deletion", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29904", old); movie.Path = path;
    await f.Service.InitializeAsync(default);
    var request = new ArrDeletion("MovieDelete", true, new(29904, folder, Id: 7));
    Check(await f.Service.RequestDeletionAsync(request, default) == 1, "Initial whole-entry deletion is recorded");
    f.Clock.Advance(TimeSpan.FromHours(3));
    // No reliable confirmation occurred during the request window. The directory could
    // have survived a failed deletion and subsequently disappeared for an unrelated reason.
    await f.Service.ReconcileAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion is null, "Unconfirmed stale intent expires");
    Check(await f.Service.RequestDeletionAsync(request, default) == 0, "A deleted Arr database entry cannot be treated as a fresh request");
    f.Items.Remove(movie); Directory.Delete(folder, true);
    await f.Service.ConfirmRemovalAsync(default);
    f.Clock.Advance(TimeSpan.FromHours(3)); Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
    var returned = f.Movie("29904", f.Clock.GetUtcNow().UtcDateTime); returned.Path = path;
    await f.Event(returned);
    Check(returned.DateCreated == old, "Unverified late disappearance preserves history");
}));
tests.Add(("A confirmed absence does not reset dates while another protected root is unavailable", async () =>
{
    using var f = new Fixture();
    var secondRoot = Directory.CreateDirectory(Path.Combine(f.Root, "second-library")).FullName;
    Directory.CreateDirectory(Path.Combine(secondRoot, "sentinel"));
    f.LibraryRoots.Add(secondRoot);
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29905", old); movie.Path = path;
    await f.Service.InitializeAsync(default);
    f.Items.Remove(movie); Directory.Delete(folder, true);
    await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29905, folder, Id: 1)), default);
    Check(f.Store.Load().Records.Single().Value.Deletion?.AbsentSinceUtc is not null, "Absence confirmed with all roots healthy");
    f.Clock.Advance(TimeSpan.FromHours(3));
    Directory.Move(secondRoot, secondRoot + "-offline");
    Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
    var returned = f.Movie("29905", f.Clock.GetUtcNow().UtcDateTime); returned.Path = path;
    await f.Event(returned);
    Check(returned.DateCreated == old && f.Store.Load().Records.Single().Value.Deletion is null,
        "A return during uncertain storage conservatively preserves history and consumes the marker");
    Directory.Move(secondRoot + "-offline", secondRoot);
    await f.Service.ReconcileAsync(default);
    Check(returned.DateCreated == old, "Recovery does not retroactively reset dates");
}));
tests.Add(("Secondary-only metadata does not imply a matching whole-entry Arr identity", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie(null, old); movie.Path = path;
    movie.SetProviderId(MetadataProvider.Imdb, "tt0123456");
    await f.Service.InitializeAsync(default);
    Check(await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29906, folder, "tt0123456", 1)), default) == 0,
        "Optional Arr reset requires the primary provider ID; normal preservation supports IMDb alone");
    f.Items.Remove(movie); Directory.Delete(folder, true);
    f.Clock.Advance(TimeSpan.FromHours(3)); Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
    var returned = f.Movie(null, f.Clock.GetUtcNow().UtcDateTime); returned.Path = path;
    returned.SetProviderId(MetadataProvider.Imdb, "tt0123456");
    await f.Event(returned);
    Check(returned.DateCreated == old, "Secondary-only records preserve dates without an unambiguous primary Arr match");
}));
tests.Add(("A first absence observation after request expiry is not proof of timely deletion", async () =>
{
    using var f = new Fixture();
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var path = Path.Combine(folder, "movie.mkv"); File.WriteAllText(path, "test");
    var movie = f.Movie("29907", old); movie.Path = path; await f.Service.InitializeAsync(default);
    await f.Service.RequestDeletionAsync(new("MovieDelete", true, new(29907, folder, Id: 1)), default);
    f.Clock.Advance(TimeSpan.FromHours(3));
    f.Items.Remove(movie); Directory.Delete(folder, true);
    await f.Service.ConfirmRemovalAsync(default);
    Check(f.Store.Load().Records.Single().Value.Deletion is null,
        "An expired request must not confirm a later ambiguous disappearance");
    f.Clock.Advance(TimeSpan.FromHours(3)); Directory.CreateDirectory(folder); File.WriteAllText(path, "new");
    var returned = f.Movie("29907", f.Clock.GetUtcNow().UtcDateTime); returned.Path = path;
    await f.Event(returned);
    Check(returned.DateCreated == old, "Late unverified removal conservatively preserves dates");
}));
tests.Add(("Scoped webhook credential is disabled by default, checked before ledger writes, and revocable", async () =>
{
    using var f = new Fixture();
    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    var auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("first-added:" + token));
    var folder = Directory.CreateDirectory(Path.Combine(f.MediaRoot, "movie")).FullName;
    var movie = f.Movie("29908", old); movie.Path = Path.Combine(folder, "movie.mkv");
    File.WriteAllText(movie.Path, "test");
    await f.Service.InitializeAsync(default);
    var request = new ArrDeletion("MovieDelete", true, new(29908, folder, Id: 1));
    var before = File.ReadAllBytes(f.LedgerPath);
    var controller = new ArrDeletionController(f.Service) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
    controller.Request.Headers.Authorization = auth;
    Check((await controller.Notify(request, default)).Result is UnauthorizedResult, "Default configuration rejects callback");
    f.Config.ArrWebhookTokenHash = hash;
    foreach (var invalid in new[] { "", "Basic invalid", "Bearer " + token,
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + token)),
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("first-added:" + new string('0', 64))) })
    {
        controller.Request.Headers.Authorization = invalid;
        Check((await controller.Notify(request, default)).Result is UnauthorizedResult, "Invalid credential rejected");
    }
    controller.Request.Headers.Authorization = new Microsoft.Extensions.Primitives.StringValues(new[] {auth, auth});
    Check((await controller.Notify(request, default)).Result is UnauthorizedResult, "Duplicate authorization header rejected");
    Check(File.ReadAllBytes(f.LedgerPath).SequenceEqual(before), "Unauthorized callbacks cannot mutate ledger");
    controller.Request.Headers.Authorization = auth;
    Check((await controller.Notify(new("Test", false), default)).Result is OkObjectResult { Value: 0 }, "Native Test is a no-op");
    Check((await controller.Notify(request, default)).Result is OkObjectResult { Value: 1 }, "Scoped token authorizes only notification");
    f.Config.ArrWebhookTokenHash = "";
    Check((await controller.Notify(request, default)).Result is UnauthorizedResult, "Clearing hash revokes credential");
}));
foreach (var (name, test) in tests) { await test(); Console.WriteLine("PASS " + name); }
Console.WriteLine($"Passed {tests.Count} scenarios, {checks} assertions.");

public class Stub<T> : DispatchProxy where T : class
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
    public static T Create(Func<MethodInfo, object?[]?, object?> handler)
    {
        var result = DispatchProxy.Create<T, Stub<T>>(); ((Stub<T>)(object)result).Handler = handler; return result;
    }
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
}
public sealed class Fixture : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("first-added-test-").FullName;
    public string LedgerPath => Path.Combine(Root, "first-added", "ledger.json");
    public PluginConfiguration Config { get; } = new() { Enabled = true };
    public CollectionFolder Folder { get; } = new() { Id = Guid.NewGuid() };
    public CollectionFolder OtherFolder { get; } = new() { Id = Guid.NewGuid() };
    private readonly Dictionary<Guid, Folder> _folders = new();
    public List<BaseItem> Items { get; } = new();
    public ILibraryManager Library { get; }
    public TestStore Store { get; }
    public FirstAddedService Service { get; private set; }
    public EventHandler<ItemChangeEventArgs>? Added;
    public EventHandler<ItemChangeEventArgs>? Updated;
    public EventHandler<ItemChangeEventArgs>? Removed;
    public string MediaRoot => Path.Combine(Root, "media");
    public TestClock Clock { get; } = new();
    public List<string> LibraryRoots { get; } = new();
    public Fixture()
    {
        Directory.CreateDirectory(Path.Combine(MediaRoot, "other-title"));
        LibraryRoots.Add(MediaRoot);
        Config.LibraryIds.Add(Folder.Id.ToString("N"));
        Library = Stub<ILibraryManager>.Create((m, a) =>
        {
            switch (m.Name)
            {
                case "GetItemList":
                    var query = (InternalItemsQuery)a![0]!;
                    if (query.AncestorIds is { Length: > 0 })
                        return Items.OfType<Episode>().Where(e => query.AncestorIds.Contains(e.SeriesId) && e.IsVirtualItem == query.IsVirtualItem)
                            .OrderBy(e => query.OrderBy.FirstOrDefault() == (ItemSortBy.DateCreated, Jellyfin.Database.Implementations.Enums.SortOrder.Descending)
                                ? -e.DateCreated.Ticks : e.DateCreated.Ticks).Cast<BaseItem>().ToList();
                    return Items.Where(i => i is MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode)
                        .Where(i => query.IsVirtualItem is not { } virtualItem || i.IsVirtualItem == virtualItem).ToList();
                case "GetItemById": return Items.FirstOrDefault(i => i.Id == (Guid)a![0]!);
                case "GetVirtualFolders": return new List<VirtualFolderInfo> {
                    new() { ItemId = Folder.Id.ToString("N"), Locations = LibraryRoots.ToArray() }
                };
                case "GetCollectionFolders":
                    var item = (BaseItem)a![0]!;
                    return new List<Folder> { _folders.TryGetValue(item.Id, out var folder) ? folder : Folder };
                case "add_ItemAdded": Added += (EventHandler<ItemChangeEventArgs>)a![0]!; return null;
                case "remove_ItemAdded": Added -= (EventHandler<ItemChangeEventArgs>)a![0]!; return null;
                case "add_ItemUpdated": Updated += (EventHandler<ItemChangeEventArgs>)a![0]!; return null;
                case "remove_ItemUpdated": Updated -= (EventHandler<ItemChangeEventArgs>)a![0]!; return null;
                case "add_ItemRemoved": Removed += (EventHandler<ItemChangeEventArgs>)a![0]!; return null;
                case "remove_ItemRemoved": Removed -= (EventHandler<ItemChangeEventArgs>)a![0]!; return null;
                default: return null;
            }
        });
        var paths = Stub<IApplicationPaths>.Create((m, a) => m.Name.StartsWith("get_") ? Root : null);
        Store = new(new LedgerStore(paths)); Service = new(Library, Store, () => Config, Clock);
    }
    public void Restart() => Service = new(Library, Store, () => Config, Clock);
    public void MoveTo(BaseItem item, Folder folder) => _folders[item.Id] = folder;
    public TestMovie Movie(string? provider, DateTime date)
    {
        var item = new TestMovie { Id = Guid.NewGuid(), Name = "Example movie", Path = "/media/movie.mkv", DateCreated = date };
        if (provider is not null) item.SetProviderId(MetadataProvider.Tmdb, provider); Items.Add(item); return item;
    }
    public TestSeries Series(string provider)
    {
        var item = new TestSeries { Id = Guid.NewGuid(), Name = "Example series" };
        item.SetProviderId(MetadataProvider.Tvdb, provider); Items.Add(item); return item;
    }
    public TestEpisode Episode(Series series, int season, int number, DateTime date)
    {
        var item = new TestEpisode
        {
            Id = Guid.NewGuid(),
            SeriesId = series.Id,
            ParentIndexNumber = season,
            IndexNumber = number,
            DateCreated = date,
            Name = "Example episode",
            Path = "/media/episode.mkv"
        };
        Items.Add(item); return item;
    }
    public Task<string> Event(BaseItem item, ItemUpdateType reason = ItemUpdateType.MetadataImport)
        => Service.ProcessEventAsync(item.Id, IdentityBuilder.Utc(item.DateCreated), reason, default);
    public void Dispose() => Directory.Delete(Root, recursive: true);
}
public sealed class TestStore(ILedgerStore inner) : ILedgerStore
{
    public int Saves { get; private set; }
    public bool FailNextSave { get; set; }
    public Action? AfterSave { get; set; }
    public LedgerState Load() => inner.Load();
    public void Save(LedgerState state)
    {
        if (FailNextSave) { FailNextSave = false; throw new IOException("Simulated ledger failure"); }
        inner.Save(state); Saves++; AfterSave?.Invoke();
    }
}
public sealed class TestMovie : Movie
{
    public int Writes { get; private set; }
    public Exception? NextWriteError { get; set; }
    public bool FailNextWrite { set => NextWriteError = value ? new IOException("Simulated repository failure") : null; }
    public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (NextWriteError is { } error) { NextWriteError = null; throw error; }
        Writes++; return Task.CompletedTask;
    }
}
public sealed class TestEpisode : Episode
{
    public int Writes { get; private set; }
    public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); Writes++; return Task.CompletedTask; }
}

public sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 10, 2, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan duration) => _now += duration;
}
public sealed class TestSeries : Series
{
    public bool FailNextWrite { get; set; }
    public List<DateTime?> SavedDates { get; } = new();
    public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken ct)
    {
        if (FailNextWrite) { FailNextWrite = false; throw new IOException("Simulated series write failure"); }
        SavedDates.Add(DateLastMediaAdded);
        return Task.CompletedTask;
    }
}
