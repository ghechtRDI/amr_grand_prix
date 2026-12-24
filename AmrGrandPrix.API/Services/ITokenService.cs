using System.Security.Claims;

namespace AmrGrandPrix.API.Services;

public interface ITokenService
{
    /// <summary>
    /// Generates a JWT access token for the specified user with their claims and roles
    /// </summary>
    string GenerateAccessToken(IEnumerable<Claim> claims);

    /// <summary>
    /// Generates a cryptographically secure random refresh token
    /// </summary>
    string GenerateRefreshToken();

    /// <summary>
    /// The form a refresh token is stored and looked up in, so reading the database doesn't
    /// yield usable sessions. Unsalted on purpose: the token is already 64 random bytes.
    /// </summary>
    string HashRefreshToken(string refreshToken);

    /// <summary>
    /// Validates a token and returns the claims principal if valid
    /// </summary>
    ClaimsPrincipal? ValidateToken(string token);
}
