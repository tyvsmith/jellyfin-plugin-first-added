using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.FirstAdded;

// Separate from administrative endpoints: this credential authorizes only deletion notifications.
[ApiController]
[Route("FirstAdded/ArrDelete")]
public sealed class ArrDeletionController(FirstAddedService service) : ControllerBase
{
    [HttpPost]
    [AllowAnonymous]
    [RequestSizeLimit(16384)]
    public async Task<ActionResult<int>> Notify(ArrDeletion request, CancellationToken ct)
    {
        var headers = Request.Headers.Authorization;
        var result = await service.RequestAuthenticatedDeletionAsync(
            headers.Count == 1 ? headers[0] : null, request, ct).ConfigureAwait(false);
        if (result is { } count) return Ok(count);
        Response.Headers.WWWAuthenticate = "Basic realm=\"First Added\"";
        return Unauthorized();
    }
}
