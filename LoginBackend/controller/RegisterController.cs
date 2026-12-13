using LoginBackend.model;
using LoginBackend.service;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LoginBackend.controller;


[ApiController]
[Route("api/[controller]")]
[EnableRateLimiting("login")]
public class RegisterController(UserService userService) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Register(UserRequest request, CancellationToken cancellationToken)
    {
        var user = await userService.Register(request, cancellationToken);
        return user is null
            ? Conflict("User already exists.")
            : StatusCode(StatusCodes.Status201Created, new { id = user.Uuid, name = user.Name });
    }
    
    
}