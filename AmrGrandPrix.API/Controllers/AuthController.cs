using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs;
using AmrGrandPrix.API.Services;
using AmrGrandPrix.API.Services.Captcha;

namespace AmrGrandPrix.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly ITokenService _tokenService;
    private readonly IEmailService _emailService;
    private readonly ICaptchaService _captchaService;
    private readonly AccountEmailLimiter _emailLimiter;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        ITokenService tokenService,
        IEmailService emailService,
        ICaptchaService captchaService,
        AccountEmailLimiter emailLimiter,
        ILogger<AuthController> logger)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _tokenService = tokenService;
        _emailService = emailService;
        _captchaService = captchaService;
        _emailLimiter = emailLimiter;
        _logger = logger;
    }

    /// <summary>
    /// Register a new user account
    /// </summary>
    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting("PublicFormSubmission")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var captchaValid = await _captchaService.VerifyAsync(request.CaptchaToken, HttpContext.Connection.RemoteIpAddress?.ToString());
        if (!captchaValid)
            return BadRequest(new { message = "Captcha verification failed. Please try again." });

        // Check if user already exists
        var existingUser = await _userManager.FindByEmailAsync(request.Email);
        if (existingUser != null)
            return BadRequest(new { message = "User with this email already exists" });

        // Create new user
        var user = new ApplicationUser
        {
            UserName = request.Email,
            Email = request.Email,
            FirstName = request.FirstName,
            LastName = request.LastName,
            PreferredName = request.PreferredName,
            Hometown = request.Hometown,
            AlternateNames = request.AlternateNames,
            DateOfBirth = request.DateOfBirth,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var result = await _userManager.CreateAsync(user, request.Password);
        if (!result.Succeeded)
            return BadRequest(new { errors = result.Errors.Select(e => e.Description) });

        // Assign default ReadOnly role
        await _userManager.AddToRoleAsync(user, "ReadOnly");

        // Generate email confirmation token
        var token = await _userManager.GenerateEmailConfirmationTokenAsync(user);
        var confirmationLink = EmailConfirmationLink(user.Id, token);

        // Send confirmation email
        await _emailService.SendEmailConfirmationAsync(user.Email!, confirmationLink);

        _logger.LogInformation("User {UserId} registered successfully", user.Id);

        return Ok(new
        {
            message = "Registration successful. Please check your email to confirm your account.",
            userId = user.Id
        });
    }

    /// <summary>
    /// Login with email and password
    /// </summary>
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("Login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var user = await _userManager.FindByEmailAsync(request.Email);
        if (user == null)
            return Unauthorized(new { message = "Invalid email or password" });

        // Check if email is confirmed
        if (!user.EmailConfirmed)
            return Unauthorized(new { message = "Email not confirmed. Please check your email." });

        // Check password
        var result = await _signInManager.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
        if (!result.Succeeded)
        {
            if (result.IsLockedOut)
                return Unauthorized(new { message = "Account locked due to multiple failed login attempts. Please try again later." });

            return Unauthorized(new { message = "Invalid email or password" });
        }

        // Generate tokens
        var userRoles = await _userManager.GetRolesAsync(user);
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Email, user.Email!),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        // Add role claims
        foreach (var role in userRoles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var accessToken = _tokenService.GenerateAccessToken(claims);
        var refreshToken = _tokenService.GenerateRefreshToken();

        // Save refresh token
        user.RefreshToken = _tokenService.HashRefreshToken(refreshToken);
        user.RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(7);
        user.UpdatedAt = DateTime.UtcNow;
        await _userManager.UpdateAsync(user);

        _logger.LogInformation("User {UserId} logged in successfully", user.Id);

        return Ok(new LoginResponse
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            TokenExpiration = DateTime.UtcNow.AddMinutes(15),
            User = new UserResponse
            {
                Id = user.Id,
                Email = user.Email!,
                FirstName = user.FirstName,
                LastName = user.LastName,
                PreferredName = user.PreferredName,
                Hometown = user.Hometown,
                AlternateNames = user.AlternateNames,
                DateOfBirth = user.DateOfBirth,
                Gender = user.Gender,
                EmailConfirmed = user.EmailConfirmed,
                Roles = userRoles.ToList(),
                CreatedAt = user.CreatedAt,
                RunnerId = user.RunnerId
            }
        });
    }

    /// <summary>
    /// Logout current user
    /// </summary>
    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null)
            return Unauthorized();

        var user = await _userManager.FindByIdAsync(userId);
        if (user != null)
        {
            // Invalidate refresh token
            user.RevokeRefreshToken();
            user.UpdatedAt = DateTime.UtcNow;
            await _userManager.UpdateAsync(user);

            _logger.LogInformation("User {UserId} logged out", userId);
        }

        return Ok(new { message = "Logged out successfully" });
    }

    /// <summary>
    /// Refresh access token using refresh token
    /// </summary>
    [HttpPost("refresh-token")]
    [AllowAnonymous]
    public async Task<IActionResult> RefreshToken([FromBody] RefreshTokenRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // RefreshToken is an opaque random value (see TokenService.GenerateRefreshToken), not a JWT,
        // so the user is looked up by its stored hash rather than decoded as a token.
        var tokenHash = _tokenService.HashRefreshToken(request.RefreshToken);
        var user = await _userManager.Users.FirstOrDefaultAsync(u => u.RefreshToken == tokenHash);
        if (user == null)
            return Unauthorized(new { message = "Invalid refresh token" });

        if (user.RefreshTokenExpiryTime == null || user.RefreshTokenExpiryTime <= DateTime.UtcNow)
            return Unauthorized(new { message = "Refresh token expired" });

        if (user.IsLockedByAdmin)
            return Unauthorized(new { message = "Account locked" });

        // Generate new tokens
        var userRoles = await _userManager.GetRolesAsync(user);
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Email, user.Email!),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        foreach (var role in userRoles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var newAccessToken = _tokenService.GenerateAccessToken(claims);
        var newRefreshToken = _tokenService.GenerateRefreshToken();

        // Update refresh token
        user.RefreshToken = _tokenService.HashRefreshToken(newRefreshToken);
        user.RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(7);
        user.UpdatedAt = DateTime.UtcNow;
        await _userManager.UpdateAsync(user);

        _logger.LogInformation("User {UserId} refreshed token", user.Id);

        return Ok(new
        {
            accessToken = newAccessToken,
            refreshToken = newRefreshToken,
            tokenExpiration = DateTime.UtcNow.AddMinutes(15)
        });
    }

    /// <summary>
    /// Confirm email address
    /// </summary>
    [HttpGet("confirm-email")]
    [AllowAnonymous]
    public async Task<IActionResult> ConfirmEmail([FromQuery] string userId, [FromQuery] string token)
    {
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(token))
            return BadRequest(new { message = "Invalid confirmation link" });

        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
            return BadRequest(new { message = "User not found" });

        if (user.EmailConfirmed)
            return Ok(new { message = "Email already confirmed" });

        var result = await _userManager.ConfirmEmailAsync(user, token);
        if (!result.Succeeded)
            return BadRequest(new { message = "Failed to confirm email", errors = result.Errors.Select(e => e.Description) });

        _logger.LogInformation("User {UserId} confirmed email", userId);

        return Ok(new { message = "Email confirmed successfully. You can now login." });
    }

    /// <summary>
    /// Resend email confirmation
    /// </summary>
    [HttpPost("resend-confirmation")]
    [AllowAnonymous]
    [EnableRateLimiting("ResendConfirmation")]
    public async Task<IActionResult> ResendConfirmation([FromBody] ResendConfirmationRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var user = await _userManager.FindByEmailAsync(request.Email);
        if (user == null)
            return Ok(new { message = "If the email exists, a confirmation link has been sent." });

        if (user.EmailConfirmed)
            return BadRequest(new { message = "Email already confirmed" });

        if (!_emailLimiter.TryAcquire(user.Id))
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { message = "We've already sent several emails. Please check your spam folder, or try again in 15 minutes." });

        // Generate new confirmation token
        var token = await _userManager.GenerateEmailConfirmationTokenAsync(user);
        var confirmationLink = EmailConfirmationLink(user.Id, token);

        // Send confirmation email
        await _emailService.SendEmailConfirmationAsync(user.Email!, confirmationLink);

        _logger.LogInformation("Resent confirmation email to user {UserId}", user.Id);

        return Ok(new { message = "Confirmation email sent. Please check your inbox." });
    }

    /// <summary>
    /// Request password reset
    /// </summary>
    [HttpPost("forgot-password")]
    [AllowAnonymous]
    [EnableRateLimiting("PasswordResetRequest")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var user = await _userManager.FindByEmailAsync(request.Email);

        // Always return success to prevent email enumeration
        if (user == null || !user.EmailConfirmed)
            return Ok(new { message = "If the email exists, a password reset link has been sent." });

        // Same response as when it's sent, so this doesn't reveal which emails have accounts either
        if (!_emailLimiter.TryAcquire(user.Id))
        {
            _logger.LogWarning("Not sending user {UserId} another password reset email yet", user.Id);
            return Ok(new { message = "If the email exists, a password reset link has been sent." });
        }

        var token = await _userManager.GeneratePasswordResetTokenAsync(user);
        var resetLink = PasswordResetLink(user.Email!, token);

        try
        {
            await _emailService.SendPasswordResetAsync(user.Email!, resetLink);
        }
        catch (Exception ex)
        {
            // Same response either way, so a mail outage doesn't reveal which emails have accounts.
            _logger.LogError(ex, "Failed to send password reset email to user {UserId}", user.Id);
            return Ok(new { message = "If the email exists, a password reset link has been sent." });
        }

        _logger.LogInformation("Password reset requested for user {UserId}", user.Id);

        return Ok(new { message = "If the email exists, a password reset link has been sent." });
    }

    /// <summary>
    /// Reset password with token
    /// </summary>
    [HttpPost("reset-password")]
    [AllowAnonymous]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var user = await _userManager.FindByEmailAsync(request.Email);
        if (user == null)
            return BadRequest(new { message = "Invalid request" });

        var result = await _userManager.ResetPasswordAsync(user, request.Token, request.NewPassword);
        if (!result.Succeeded)
            return BadRequest(new { message = "Failed to reset password", errors = result.Errors.Select(e => e.Description) });

        await EndSessionAsync(user);

        _logger.LogInformation("Password reset successfully for user {UserId}", user.Id);

        return Ok(new { message = "Password reset successfully. You can now login with your new password." });
    }

    /// <summary>
    /// Get current user information
    /// </summary>
    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> GetCurrentUser()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null)
            return Unauthorized();

        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
            return NotFound(new { message = "User not found" });

        var roles = await _userManager.GetRolesAsync(user);

        return Ok(new UserResponse
        {
            Id = user.Id,
            Email = user.Email!,
            FirstName = user.FirstName,
            LastName = user.LastName,
            PreferredName = user.PreferredName,
            Hometown = user.Hometown,
            AlternateNames = user.AlternateNames,
            DateOfBirth = user.DateOfBirth,
            Gender = user.Gender,
            EmailConfirmed = user.EmailConfirmed,
            Roles = roles.ToList(),
            CreatedAt = user.CreatedAt,
            RunnerId = user.RunnerId
        });
    }

    /// <summary>
    /// Update the authenticated user's own profile (first/last name, date of birth).
    /// Setting a verified date of birth here is a prerequisite for claiming a Runner record.
    /// </summary>
    [HttpPut("profile")]
    [Authorize]
    public async Task<IActionResult> UpdateProfile([FromBody] UpdateUserRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null)
            return Unauthorized();

        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
            return NotFound(new { message = "User not found" });

        if (request.FirstName != null)
            user.FirstName = request.FirstName;

        if (request.LastName != null)
            user.LastName = request.LastName;

        if (request.PreferredName != null)
            user.PreferredName = request.PreferredName;

        if (request.Hometown != null)
            user.Hometown = request.Hometown;

        if (request.AlternateNames != null)
            user.AlternateNames = request.AlternateNames;

        if (request.DateOfBirth != null)
            user.DateOfBirth = request.DateOfBirth;

        if (request.Gender != null)
            user.Gender = request.Gender;

        user.UpdatedAt = DateTime.UtcNow;

        var result = await _userManager.UpdateAsync(user);
        if (!result.Succeeded)
            return BadRequest(new { message = "Failed to update profile", errors = result.Errors.Select(e => e.Description) });

        _logger.LogInformation("User {UserId} updated their own profile", userId);

        var roles = await _userManager.GetRolesAsync(user);

        return Ok(new UserResponse
        {
            Id = user.Id,
            Email = user.Email!,
            FirstName = user.FirstName,
            LastName = user.LastName,
            PreferredName = user.PreferredName,
            Hometown = user.Hometown,
            AlternateNames = user.AlternateNames,
            DateOfBirth = user.DateOfBirth,
            Gender = user.Gender,
            EmailConfirmed = user.EmailConfirmed,
            Roles = roles.ToList(),
            CreatedAt = user.CreatedAt,
            RunnerId = user.RunnerId
        });
    }

    /// <summary>
    /// Change password for authenticated user
    /// </summary>
    [HttpPost("change-password")]
    [Authorize]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null)
            return Unauthorized();

        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
            return NotFound(new { message = "User not found" });

        var result = await _userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
            return BadRequest(new { message = "Failed to change password", errors = result.Errors.Select(e => e.Description) });

        await EndSessionAsync(user);

        _logger.LogInformation("User {UserId} changed password", userId);

        return Ok(new { message = "Password changed successfully" });
    }

    /// <summary>
    /// Signs the user out after a password change, so whoever held the old session can't renew it.
    /// </summary>
    private async Task EndSessionAsync(ApplicationUser user)
    {
        user.RevokeRefreshToken();
        user.UpdatedAt = DateTime.UtcNow;
        var result = await _userManager.UpdateAsync(user);
        if (!result.Succeeded)
            throw new InvalidOperationException(
                $"Couldn't end user {user.Id}'s session: {string.Join(", ", result.Errors.Select(e => e.Code))}");
    }

    /// <summary>
    /// Link to the SPA's /confirm-email page, which calls the confirm-email endpoint and
    /// then offers a login button (linking the API directly would show raw JSON)
    /// </summary>
    // Built from the request's host: in dev the Vite proxy keeps the browser's Host (see
    // vite.config.js), and in prod the API serves the SPA itself, so both open the SPA route.
    private string PasswordResetLink(string email, string token) =>
        $"{Request.Scheme}://{Request.Host}/reset-password?email={Uri.EscapeDataString(email)}&token={Uri.EscapeDataString(token)}";

    private string EmailConfirmationLink(string userId, string token) =>
        $"{Request.Scheme}://{Request.Host}/confirm-email?userId={Uri.EscapeDataString(userId)}&token={Uri.EscapeDataString(token)}";
}
