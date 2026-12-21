using System.Data.Common;
using System.Threading.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace Jellyfin.Plugin.FirstAdded;

public sealed class LibraryEvents : BackgroundService
{
    private sealed record Change(Guid Id, DateTime Date, ItemUpdateType Reason, bool Removed = false);
    private readonly Channel<Change> _changes = Channel.CreateUnbounded<Change>(new() { SingleReader = true });
    private readonly ILibraryManager _library;
    private readonly FirstAddedService _service;
    private readonly ILogger<LibraryEvents> _logger;
    public LibraryEvents(ILibraryManager library, FirstAddedService service, ILogger<LibraryEvents> logger)
    { _library = library; _service = service; _logger = logger; }
    public override Task StartAsync(CancellationToken ct)
    {
        _library.ItemAdded += Added;
        _library.ItemUpdated += Updated;
        _library.ItemRemoved += Removed;
        return base.StartAsync(ct);
    }
    private void Added(object? sender, ItemChangeEventArgs args) => Enqueue(args, ItemUpdateType.None);
    private void Updated(object? sender, ItemChangeEventArgs args) => Enqueue(args, args.UpdateReason);
    private void Removed(object? sender, ItemChangeEventArgs args)
    {
        // Arr's whole-series removal is handled once, not once per episode.
        if (args.Item is MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Series)
            _changes.Writer.TryWrite(new(args.Item.Id, default, ItemUpdateType.None, Removed: true));
    }
    private void Enqueue(ItemChangeEventArgs args, ItemUpdateType reason)
    {
        if (args.Item is not MediaBrowser.Controller.Entities.Movies.Movie
            && args.Item is not MediaBrowser.Controller.Entities.TV.Episode) return;
        var date = IdentityBuilder.Utc(args.Item.DateCreated);
        _service.CaptureEdit(args.Item.Id, date, reason);
        _changes.Writer.TryWrite(new(args.Item.Id, date, reason));
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RetryAsync(async () =>
            {
                foreach (var id in await _service.PendingWritesAsync(stoppingToken))
                    if (_library.GetItemById(id) is { } item)
                        _changes.Writer.TryWrite(new(id, IdentityBuilder.Utc(item.DateCreated), ItemUpdateType.None));
            }, stoppingToken);
            await foreach (var change in _changes.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await RetryAsync(async () =>
                {
                    if (change.Removed) await _service.ConfirmRemovalAsync(stoppingToken).ConfigureAwait(false);
                    else await _service.ProcessEventAsync(change.Id, change.Date, change.Reason, stoppingToken).ConfigureAwait(false);
                }, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
    private async Task RetryAsync(Func<Task> action, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await action().ConfigureAwait(false); return; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (attempt < 3 && ex.GetBaseException() is TimeoutException or DbException { IsTransient: true })
            {
                _logger.LogWarning(ex, "Retrying transient First Added operation");
                await Task.Delay(250 << (2 * attempt), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "First Added operation failed. Run reconciliation after resolving the error.");
                return;
            }
        }
    }
    public override async Task StopAsync(CancellationToken ct)
    {
        _library.ItemAdded -= Added;
        _library.ItemUpdated -= Updated;
        _library.ItemRemoved -= Removed;
        _changes.Writer.TryComplete();
        await base.StopAsync(ct).ConfigureAwait(false);
    }
    public override void Dispose()
    {
        _library.ItemAdded -= Added;
        _library.ItemUpdated -= Updated;
        _library.ItemRemoved -= Removed;
        base.Dispose();
    }
}
