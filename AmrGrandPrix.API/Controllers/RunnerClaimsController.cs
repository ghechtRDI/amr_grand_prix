using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using AmrGrandPrix.API.Common;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services;
using AmrGrandPrix.API.Services.ResultsProcessing;
using AmrGrandPrix.API.Services.Runners;
using AmrGrandPrix.API.Services.Seo;

namespace AmrGrandPrix.API.Controllers;

/// <summary>
/// Lets a runner request that their user account be linked to a historical Runner record
/// ("claim their results"). Every claim waits for an admin: the name and date of birth it is
/// matched on are typed in by the user, and results publish names and ages, so a good match
/// doesn't prove who is asking. Below 80% confidence a claim is rejected up front and the caller
/// is pointed at the public report form instead. An account links to at most one runner.
/// </summary>
[ApiController]
[Route("api/runner-claims")]
public class RunnerClaimsController : ControllerBase
{
    /// <summary>Rate limit policy, per user, for looking up suggestions and submitting claims.</summary>
    public const string RateLimitPolicy = "RunnerClaims";

    private const int AgeMismatchToleranceYears = 1;
    private const double ReviewQueueConfidenceThreshold = 0.80;

    private readonly ApplicationDbContext _context;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IRunnerMatchingService _matchingService;
    private readonly IEmailService _emailService;
    private readonly EmailSettings _emailSettings;
    private readonly IConfiguration _configuration;
    private readonly ILogger<RunnerClaimsController> _logger;

    public RunnerClaimsController(
        ApplicationDbContext context,
        UserManager<ApplicationUser> userManager,
        IRunnerMatchingService matchingService,
        IEmailService emailService,
        IOptions<EmailSettings> emailSettings,
        IConfiguration configuration,
        ILogger<RunnerClaimsController> logger)
    {
        _context = context;
        _userManager = userManager;
        _matchingService = matchingService;
        _emailService = emailService;
        _emailSettings = emailSettings.Value;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Suggested unclaimed Runner records for the current user, for the "Is this you?" self-serve
    /// claim surface. Empty once the account is linked to a runner.
    /// </summary>
    [HttpGet("suggested-matches")]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicy)]
    [ProducesResponseType(typeof(List<RunnerMatchDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<RunnerMatchDto>>> GetSuggestedMatches()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user == null)
            return Unauthorized();

        if (user.RunnerId.HasValue)
            return Ok(new List<RunnerMatchDto>());

        var matches = await _matchingService.FindMatchesForProfileAsync(user);

        return Ok(matches
            .Where(m => m.Confidence >= ReviewQueueConfidenceThreshold)
            .Select(RunnerMatchDto.FromRunnerMatch)
            .ToList());
    }

    /// <summary>The current user's claim that is waiting for review, or 204 if there is none.</summary>
    [HttpGet("pending")]
    [Authorize]
    [ProducesResponseType(typeof(SubmittedClaimDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult<SubmittedClaimDto>> GetPendingClaim()
    {
        var userId = _userManager.GetUserId(User);
        var claim = await _context.RunnerClaims
            .Include(c => c.Runner)
            .Where(c => c.ApplicationUserId == userId && c.Status == ClaimStatus.Pending)
            .OrderByDescending(c => c.RequestedAt)
            .FirstOrDefaultAsync();

        return claim == null ? NoContent() : Ok(SubmittedClaimDto.From(claim, claim.Runner));
    }

    /// <summary>
    /// Submit a request to claim a Runner record, for an admin to review. The caller must have
    /// already set a date of birth on their own profile (see PUT /api/auth/profile). Confidence is
    /// computed server-side — a client-supplied score is never trusted.
    /// </summary>
    [HttpPost]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicy)]
    [ProducesResponseType(typeof(SubmittedClaimDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SubmittedClaimDto>> SubmitClaim([FromBody] SubmitClaimRequest request)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user == null)
            return Unauthorized();

        if (!user.DateOfBirth.HasValue)
            return BadRequest(new { message = "Set your date of birth in your profile before claiming a runner" });

        var runner = await _context.Runners.FindAsync(request.RunnerId);
        if (runner == null)
            return NotFound($"Runner with ID {request.RunnerId} not found");

        if (user.RunnerId.HasValue)
            return Conflict(new { message = "Your account is already linked to a runner" });

        if (await _context.RunnerClaims.AnyAsync(c => c.ApplicationUserId == user.Id && c.Status == ClaimStatus.Pending))
            return Conflict(new { message = "You already have a claim waiting for review" });

        var candidateMatches = await _matchingService.FindMatchesForProfileAsync(user);
        var confidence = candidateMatches.FirstOrDefault(m => m.RunnerId == request.RunnerId)?.Confidence ?? 0.0;

        if (confidence < ReviewQueueConfidenceThreshold)
        {
            return BadRequest(new
            {
                message = "This runner doesn't match your profile closely enough to claim here. " +
                           "Please use the \"Report an issue\" form so our team can review it.",
                confidence
            });
        }

        var claim = new RunnerClaim
        {
            ClaimId = Guid.NewGuid(),
            ApplicationUserId = user.Id,
            RunnerId = request.RunnerId,
            Status = ClaimStatus.Pending,
            RequestedAt = DateTime.UtcNow,
            MatchConfidence = confidence
        };

        _context.RunnerClaims.Add(claim);
        await _context.SaveChangesAsync();

        _logger.LogInformation(
            "User {UserId} submitted a claim {ClaimId} on runner {RunnerId} for review (confidence: {Confidence:P0})",
            user.Id, claim.ClaimId, request.RunnerId, confidence);

        await NotifyAdminsAsync(claim, user, runner);

        // Not RunnerClaimDto: that is for admins, and holds the runner's date of birth
        return CreatedAtAction(nameof(GetPendingClaim), null, SubmittedClaimDto.From(claim, runner));
    }

    /// <summary>
    /// List runner claims, optionally filtered by status. Admin only.
    /// </summary>
    [HttpGet]
    [Authorize(Policy = "Admin")]
    [ProducesResponseType(typeof(List<RunnerClaimDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<RunnerClaimDto>>> GetClaims([FromQuery] ClaimStatus? status = null)
    {
        var query = _context.RunnerClaims
            .Include(c => c.ApplicationUser)
            .Include(c => c.Runner)
            .AsQueryable();

        if (status.HasValue)
            query = query.Where(c => c.Status == status.Value);

        var claims = await query.OrderByDescending(c => c.RequestedAt).ToListAsync();

        var dtos = new List<RunnerClaimDto>();
        foreach (var claim in claims)
            dtos.Add(await BuildClaimDtoAsync(claim, claim.ApplicationUser, claim.Runner));

        return Ok(dtos);
    }

    /// <summary>
    /// Approve a pending claim: links the user's account to the Runner and makes the user's
    /// date of birth the runner's authoritative date of birth. Admin only. Returns 409 if either
    /// side is already linked, or if the user edited their profile after the admin loaded the claim
    /// (<see cref="RunnerClaimDto.ProfileVersion"/>), since approving copies that profile.
    /// </summary>
    [HttpPost("{id}/approve")]
    [Authorize(Policy = "Admin")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ApproveClaim(Guid id, [FromBody] ApproveClaimRequest request)
    {
        var claim = await _context.RunnerClaims
            .Include(c => c.ApplicationUser)
            .Include(c => c.Runner)
            .FirstOrDefaultAsync(c => c.ClaimId == id);

        if (claim == null)
            return NotFound($"Claim {id} not found");

        if (claim.Status != ClaimStatus.Pending)
            return BadRequest(new { message = $"Only pending claims can be approved (claim is {claim.Status})" });

        if (claim.ApplicationUser.RunnerId.HasValue)
            return Conflict(new { message = "This account is already linked to a runner" });

        if (await _context.Users.AnyAsync(u => u.RunnerId == claim.RunnerId))
            return Conflict(new { message = "This runner is already linked to another account" });

        if (request.ProfileVersion != ProfileVersion(claim.ApplicationUser))
            return Conflict(new { message = "The user changed their profile since you opened this claim. Refresh and review it again." });

        var admin = await _userManager.GetUserAsync(User);

        ApplyApproval(claim, claim.ApplicationUser, claim.Runner, admin);

        await _context.SaveChangesAsync();

        _logger.LogInformation("Claim {ClaimId} approved by {AdminId}, linking user {UserId} to runner {RunnerId}",
            claim.ClaimId, admin?.Id, claim.ApplicationUserId, claim.RunnerId);

        return Ok(new { message = "Claim approved" });
    }

    /// <summary>
    /// Reject a pending claim. Admin only.
    /// </summary>
    [HttpPost("{id}/reject")]
    [Authorize(Policy = "Admin")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RejectClaim(Guid id, [FromBody] RejectClaimRequest request)
    {
        var claim = await _context.RunnerClaims.FindAsync(id);
        if (claim == null)
            return NotFound($"Claim {id} not found");

        if (claim.Status != ClaimStatus.Pending)
            return BadRequest(new { message = $"Only pending claims can be rejected (claim is {claim.Status})" });

        var admin = await _userManager.GetUserAsync(User);

        claim.Status = ClaimStatus.Rejected;
        claim.ReviewedAt = DateTime.UtcNow;
        claim.ReviewedByUserId = admin?.Id;
        claim.Notes = request.Notes;

        await _context.SaveChangesAsync();

        _logger.LogInformation("Claim {ClaimId} rejected by {AdminId}", claim.ClaimId, admin?.Id);

        return Ok(new { message = "Claim rejected" });
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Links the user's account to the runner, syncs the user's date of birth and preferred name
    /// onto the runner as its new authoritative values, and adds the user's alternate names to the
    /// runner's.
    /// </summary>
    private static void ApplyApproval(RunnerClaim claim, ApplicationUser user, Runner runner, ApplicationUser? admin)
    {
        claim.Status = ClaimStatus.Approved;
        claim.ReviewedAt = DateTime.UtcNow;
        claim.ReviewedByUserId = admin?.Id;

        user.RunnerId = runner.RunnerId;
        runner.DateOfBirth = user.DateOfBirth;
        runner.PreferredName = user.PreferredName;
        // Keep names the runner already has (e.g. from an admin merge) so uploads under them
        // still match — the user's names are added, not substituted.
        runner.AlternateNames = RunnerNames.Normalize(user.AlternateNames.Concat(runner.AlternateNames));
        runner.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Emails the club that a claim is waiting. The claim is already saved and listed in Racer
    /// Management, so a mail failure is logged rather than failing the request.
    /// </summary>
    private async Task NotifyAdminsAsync(RunnerClaim claim, ApplicationUser user, Runner runner)
    {
        // The email is HTML, and users choose their own names
        static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

        var reviewUrl = $"{SiteMeta.SiteUrl(_configuration, Request)}/admin/runners";
        var body = $"""
            <html>
            <body>
                <p>A user has claimed a runner's results, and the claim is waiting for an admin to review it.</p>
                <p>Runner: {Encode(runner.FullName)}<br/>
                   Claimed by: {Encode($"{user.FirstName} {user.LastName}")} ({Encode(user.Email)})<br/>
                   Match: {claim.MatchConfidence:P0}</p>
                <p><a href="{Encode(reviewUrl)}">Open Racer Management</a> and choose the Claims tab to approve or reject it.</p>
            </body>
            </html>
            """;

        try
        {
            await _emailService.SendEmailAsync(_emailSettings.ClubNotificationEmail, "Runner claim waiting for review", body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't send the notification email for claim {ClaimId}", claim.ClaimId);
        }
    }

    /// <summary>
    /// Fingerprint of the profile fields an admin reviews, so an approval applies to what they saw.
    /// </summary>
    private static string ProfileVersion(ApplicationUser user) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            user.FirstName, user.LastName, user.PreferredName, user.AlternateNames, user.DateOfBirth, user.Gender
        })));

    /// <summary>
    /// Builds an admin's claim DTO with a per-result age-plausibility check: the claimant's date of birth
    /// compared against each of the runner's recorded race results, as of each race's date.
    /// Informational only — never blocks a claim from being submitted or reviewed.
    /// </summary>
    private async Task<RunnerClaimDto> BuildClaimDtoAsync(RunnerClaim claim, ApplicationUser user, Runner runner)
    {
        var results = await _context.RaceResults
            .Include(r => r.Race).ThenInclude(r => r.RaceVariant).ThenInclude(v => v.RaceSeries).ThenInclude(s => s.Variants)
            .Where(r => r.RunnerId == runner.RunnerId && r.Age.HasValue)
            .OrderByDescending(r => r.Race.Date)
            .ToListAsync();

        var ageChecks = results.Select(r =>
        {
            var expectedAge = user.DateOfBirth.HasValue
                ? AgeCalculator.CalculateAge(user.DateOfBirth.Value, r.Race.Date)
                : (int?)null;

            return new ClaimAgeCheckDto
            {
                ResultId = r.ResultId,
                RaceName = RaceProjections.DisplayName(r.Race),
                RaceDate = r.Race.Date,
                RecordedAge = r.Age,
                ExpectedAge = expectedAge,
                IsMismatch = expectedAge.HasValue && r.Age.HasValue &&
                             Math.Abs(expectedAge.Value - r.Age.Value) > AgeMismatchToleranceYears
            };
        }).ToList();

        return new RunnerClaimDto
        {
            ClaimId = claim.ClaimId,
            ApplicationUserId = claim.ApplicationUserId,
            UserEmail = user.Email ?? string.Empty,
            UserName = $"{user.FirstName} {user.LastName}".Trim(),
            UserPreferredName = user.PreferredName,
            UserAlternateNames = user.AlternateNames,
            UserDateOfBirth = user.DateOfBirth,
            UserGender = user.Gender,
            ProfileVersion = ProfileVersion(user),
            RunnerId = claim.RunnerId,
            RunnerName = runner.FullName,
            RunnerDateOfBirth = runner.DateOfBirth,
            RunnerGender = runner.Gender,
            Status = claim.Status,
            RequestedAt = claim.RequestedAt,
            ReviewedAt = claim.ReviewedAt,
            Notes = claim.Notes,
            MatchConfidence = claim.MatchConfidence,
            AgeChecks = ageChecks
        };
    }
}

public class SubmitClaimRequest
{
    public Guid RunnerId { get; set; }
}

public class RejectClaimRequest
{
    public string? Notes { get; set; }
}

public class ApproveClaimRequest
{
    /// <summary>The <see cref="RunnerClaimDto.ProfileVersion"/> of the claim as reviewed.</summary>
    [Required]
    public string ProfileVersion { get; set; } = string.Empty;
}

/// <summary>A claim as shown to the user who made it. Nothing private about the runner.</summary>
public class SubmittedClaimDto
{
    public Guid ClaimId { get; set; }
    public Guid RunnerId { get; set; }
    public string RunnerName { get; set; } = string.Empty;
    public ClaimStatus Status { get; set; }
    public DateTime RequestedAt { get; set; }

    public static SubmittedClaimDto From(RunnerClaim claim, Runner runner) => new()
    {
        ClaimId = claim.ClaimId,
        RunnerId = claim.RunnerId,
        RunnerName = runner.FullName,
        Status = claim.Status,
        RequestedAt = claim.RequestedAt
    };
}

/// <summary>A claim as shown to a reviewing admin. Holds private data: never return it to users.</summary>
public class RunnerClaimDto
{
    public Guid ClaimId { get; set; }
    public string ApplicationUserId { get; set; } = string.Empty;
    public string UserEmail { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string? UserPreferredName { get; set; }
    public List<string> UserAlternateNames { get; set; } = new();
    public DateOnly? UserDateOfBirth { get; set; }
    public Gender? UserGender { get; set; }

    /// <summary>Send back when approving; changes whenever the reviewed profile fields do.</summary>
    public string ProfileVersion { get; set; } = string.Empty;
    public Guid RunnerId { get; set; }
    public string RunnerName { get; set; } = string.Empty;

    /// <summary>The runner's verified date of birth, if any; approving replaces it with the user's.</summary>
    public DateOnly? RunnerDateOfBirth { get; set; }
    public Gender RunnerGender { get; set; }
    public ClaimStatus Status { get; set; }
    public DateTime RequestedAt { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public string? Notes { get; set; }
    public double? MatchConfidence { get; set; }
    public List<ClaimAgeCheckDto> AgeChecks { get; set; } = new();
}

/// <summary>
/// Plausibility check for one of the claimed runner's race results: does the claimant's date of
/// birth imply an age consistent with what was recorded for that race?
/// </summary>
public class ClaimAgeCheckDto
{
    public Guid ResultId { get; set; }
    public string RaceName { get; set; } = string.Empty;
    public DateOnly RaceDate { get; set; }
    public int? RecordedAge { get; set; }
    public int? ExpectedAge { get; set; }
    public bool IsMismatch { get; set; }
}
