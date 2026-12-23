using System.Security.Claims;
using LoginBackend.model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LoginBackend.controller;

[ApiController]
[Authorize]
[Route("api/me")]
public sealed class MeController : ControllerBase
{
    [HttpGet]
    public ActionResult<AccountIdentity> Get()
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var name = User.FindFirstValue(ClaimTypes.Name)!;
        Response.Headers.CacheControl = "no-store";
        return new AccountIdentity(id, name);
    }
}
