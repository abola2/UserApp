using System.Security.Claims;
using LoginBackend.model;
using LoginBackend.service;
using LoginBackend.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LoginBackend.controller;

[ApiController]
[Authorize]
[Route("api/sessions")]
public sealed class SessionsController(UserService userService) : ControllerBase
{
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    private Guid CurrentSessionId => Guid.Parse(User.FindFirstValue(SessionAuthenticationHandler.SessionIdClaim)!);

    [HttpGet]
    public async Task<ActionResult<SessionSummary[]>> List(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        return await userService.ListActiveSessions(UserId, CurrentSessionId, cancellationToken);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken) =>
        await userService.RevokeSession(UserId, id, cancellationToken)
            ? NoContent()
            : NotFound();
}
