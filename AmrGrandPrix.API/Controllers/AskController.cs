using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Anthropic.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Services.Ask;

namespace AmrGrandPrix.API.Controllers;

public record AskRequest([Required, StringLength(300, MinimumLength = 3)] string Question);

/// <summary>Natural-language search over race results and Grand Prix standings, for signed-in users.</summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AskController : ControllerBase
{
    /// <summary>Rate limit policy: a daily number of questions per user.</summary>
    public const string RateLimitPolicy = "Ask";

    private readonly AskService _ask;
    private readonly ApplicationDbContext _context;
    private readonly ILogger<AskController> _logger;

    public AskController(AskService ask, ApplicationDbContext context, ILogger<AskController> logger)
    {
        _ask = ask;
        _context = context;
        _logger = logger;
    }

    [HttpPost]
    [EnableRateLimiting(RateLimitPolicy)]
    [ProducesResponseType(typeof(AskResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AskResponse>> Ask([FromBody] AskRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _ask.AskAsync(request.Question.Trim(), await GetAskerAsync(ct), ct));
        }
        catch (AskFailedException ex)
        {
            return UnprocessableEntity(new { message = ex.Message });
        }
        catch (AnthropicException ex)
        {
            _logger.LogError(ex, "Ask: the Anthropic API call failed");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Search is unavailable right now. Please try again later." });
        }
    }

    /// <summary>
    /// The user's linked runner, and nothing else about the account: this is sent to the model
    /// provider. Without a link nobody is assumed, since the account's own name is unverified.
    /// </summary>
    private async Task<Asker?> GetAskerAsync(CancellationToken ct)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return await _context.Users
            .Where(u => u.Id == userId && u.Runner != null)
            .Select(u => new Asker(u.Runner!.RunnerId, u.Runner.FirstName + " " + u.Runner.LastName))
            .FirstOrDefaultAsync(ct);
    }
}
