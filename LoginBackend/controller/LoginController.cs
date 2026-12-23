using System.Security.Claims;
using LoginBackend.model;
using LoginBackend.service;
using LoginBackend.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LoginBackend.controller;


[ApiController]
[Route("api/[controller]")]
public class LoginController(UserService userService) : ControllerBase
{
    [Authorize]
    [HttpPost("hello")]
    public IActionResult Hello() => Ok();

    [HttpPost("user")]
    [EnableRateLimiting("login")]
    public async Task<ActionResult<AuthTokens>> Login(LoginRequest user, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var tokens = await userService.Login(user, cancellationToken);
        if (tokens is null)
            return Unauthorized("Wrong username or password");

        return Ok(tokens);
    }

    [HttpPost("refresh")]
    public async Task<ActionResult<AuthTokens>> Refresh(RefreshRequest request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var tokens = await userService.Refresh(request.RefreshToken, cancellationToken);
        if (tokens is null)
            return Unauthorized("Invalid or expired refresh token.");

        return Ok(tokens);
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        var sessionId = Guid.Parse(User.FindFirstValue(SessionAuthenticationHandler.SessionIdClaim)!);
        await userService.Logout(sessionId, cancellationToken);
        return NoContent();
    }
}
