using System.Threading.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace Jellyfin.Plugin.FirstAdded;

public sealed class LibraryEvents : BackgroundService
{
    private sealed record Change(DateTime Date, ItemUpdateType Reason);
    private readonly Dictionary<Guid, Change> _pending = new();
    private readonly Channel<Guid> _changes = Channel.CreateUnbounded<Guid>(new() { SingleReader = true });
    private readonly ILibraryManager _library;
    private readonly FirstAddedService _service;
    private readonly ILogger<LibraryEvents> _logger;
    public LibraryEvents(ILibraryManager library, FirstAddedService service, ILogger<LibraryEvents> logger)
    { _library = library; _service = service; _logger = logger; }
    public override Task StartAsync(CancellationToken ct)
    {
        _library.ItemAdded += Added;
        _library.ItemUpdated += Updated;
        return base.StartAsync(ct);
    }
    private void Added(object? sender, ItemChangeEventArgs args)
    {
        // A first metadata import can still supply a different date from an NFO.
        if (args.Item.DateLastRefreshed != DateTime.MinValue) Enqueue(args, ItemUpdateType.None);
    }
    private void Updated(object? sender, ItemChangeEventArgs args) => Enqueue(args, args.UpdateReason);
    private void Enqueue(ItemChangeEventArgs args, ItemUpdateType reason)
    {
        if (args.Item is not MediaBrowser.Controller.Entities.Movies.Movie
            && args.Item is not MediaBrowser.Controller.Entities.TV.Episode) return;
        var date = IdentityBuilder.Utc(args.Item.DateCreated);
        _service.CaptureEdit(args.Item.Id, date, reason);
        lock (_pending)
        {
            var id = args.Item.Id;
            if (!_pending.ContainsKey(id)) _changes.Writer.TryWrite(id);
            _pending[id] = new(date, reason);
        }
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RetryAsync(async () =>
            {
                foreach (var id in await _service.PendingWritesAsync(stoppingToken))
                    if (_library.GetItemById(id) is { } item)
                        Enqueue(new ItemChangeEventArgs { Item = item }, ItemUpdateType.None);
                await _service.FlushSeriesAsync(stoppingToken);
            }, stoppingToken);
            while (await _changes.Reader.WaitToReadAsync(stoppingToken))
            {
                // Drain a burst together so a season upgrade only needs one parent lookup.
                for (var i = 0; i < 256 && _changes.Reader.TryRead(out var id); i++)
                {
                    Change change;
                    lock (_pending)
                    {
                        change = _pending[id];
                        _pending.Remove(id);
                    }
                    await RetryAsync(() => _service.ProcessEventAsync(id, change.Date, change.Reason, stoppingToken), stoppingToken);
                }
                await RetryAsync(() => _service.FlushSeriesAsync(stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RetryAsync(Func<Task> action, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await action(); return; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                if (attempt == 4)
                {
                    _logger.LogError(ex, "First Added retries exhausted. Run manual reconciliation after resolving the error.");
                    return;
                }
                _logger.LogWarning(ex, "Retrying First Added operation");
                await Task.Delay(250 << (2 * attempt), ct);
            }
        }
    }
    public override async Task StopAsync(CancellationToken ct)
    {
        _library.ItemAdded -= Added;
        _library.ItemUpdated -= Updated;
        _changes.Writer.TryComplete();
        await base.StopAsync(ct).ConfigureAwait(false);
    }
    public override void Dispose()
    {
        _library.ItemAdded -= Added;
        _library.ItemUpdated -= Updated;
        base.Dispose();
    }
}
