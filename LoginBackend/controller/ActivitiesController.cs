using System.Security.Claims;
using LoginBackend.model;
using LoginBackend.service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LoginBackend.controller;

[ApiController]
[Authorize]
[Route("api/activities")]
public sealed class ActivitiesController(ActivityService activityService) : ControllerBase
{
    private string OwnerId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpPost]
    [ActivityUpload]
    public async Task<ActionResult<ActivitySummary>> Save(SaveActivity request, CancellationToken cancellationToken)
    {
        var result = await activityService.Save(OwnerId, request, cancellationToken);
        if (result.ValidationError is not null)
            return BadRequest(result.ValidationError);

        return result.Created
            ? CreatedAtAction(nameof(Get), new { id = result.Summary!.Id }, result.Summary)
            : Ok(result.Summary);
    }

    [HttpGet]
    public async Task<ActionResult<List<ActivitySummary>>> List(
        CancellationToken cancellationToken, int offset = 0, int limit = 50, bool? archived = null)
    {
        if (offset < 0 || limit is < 1 or > 100)
            return BadRequest("Offset must be nonnegative and limit must be between 1 and 100.");

        return await activityService.List(OwnerId, offset, limit, archived, cancellationToken);
    }

    [HttpGet("changes")]
    public async Task<ActionResult<ActivityChanges>> Changes(
        CancellationToken cancellationToken, long cursor = 0, int limit = 50)
    {
        if (cursor < 0 || limit is < 1 or > 100)
            return BadRequest("Cursor must be nonnegative and limit must be between 1 and 100.");

        return await activityService.Changes(OwnerId, cursor, limit, cancellationToken);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ActivityDetail>> Get(Guid id, CancellationToken cancellationToken)
    {
        var activity = await activityService.Get(OwnerId, id, cancellationToken);
        return activity is null ? NotFound() : activity;
    }

    [HttpPatch("{id:guid}")]
    public async Task<ActionResult<ActivitySummary>> Update(
        Guid id, UpdateActivity request, CancellationToken cancellationToken)
    {
        var updated = await activityService.Update(OwnerId, id, request.Archived, cancellationToken);
        return updated is null ? NotFound() : updated;
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await activityService.Delete(OwnerId, id, cancellationToken);
        return NoContent();
    }
}
