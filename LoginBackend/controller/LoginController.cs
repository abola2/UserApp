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
    public async Task<IActionResult> Login(UserRequest user, CancellationToken cancellationToken)
    {
        var token = await userService.Login(user, cancellationToken);
        if (token is null)
            return Unauthorized("Wrong username or password");

        Response.Headers.CacheControl = "no-store";
        return Ok(token);
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        await userService.Logout(User.FindFirstValue(SessionAuthenticationHandler.TokenHashClaim)!, cancellationToken);
        return NoContent();
    }
}
