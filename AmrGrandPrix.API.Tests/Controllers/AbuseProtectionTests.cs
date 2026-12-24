using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Services;
using AmrGrandPrix.API.Tests.Infrastructure;

namespace AmrGrandPrix.API.Tests.Controllers;

/// <summary>
/// Rate limits, email encoding, and response headers. Each test gets its own app, because the
/// rate limits count per app and every test request comes from the same address.
/// </summary>
public class AbuseProtectionTests : IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _factory.InitializeDatabaseAsync();
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task ReportEmail_EncodesWhatTheReporterTyped()
    {
        const string link = "<a href='https://evil.example'>Sign in</a>";

        var response = await _client.PostAsJsonAsync("/api/reports", new
        {
            runnerName = link, raceName = link, description = $"First line\n{link}",
            reporterEmail = "reporter@example.com", captchaToken = "x"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = _factory.FakeEmailService.SentEmails.Should().ContainSingle().Subject.Body;
        body.Should().NotContain("<a ").And.Contain("&lt;a href=").And.Contain("reporter@example.com");
    }

    [Fact]
    public async Task Login_IsRateLimited_WithAMessage()
    {
        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage last = null!;
        for (var i = 0; i < 61; i++)
        {
            last = await _client.PostAsJsonAsync("/api/auth/login", new { email = $"user{i}@example.com", password = "Wrong@123" });
            statuses.Add(last.StatusCode);
        }

        statuses.Take(60).Should().OnlyContain(s => s == HttpStatusCode.Unauthorized);
        last.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await last.Content.ReadAsStringAsync()).Should().Contain("Too many attempts");
    }

    [Fact]
    public async Task ResendConfirmation_IsLimitedPerInbox_ThenPerAddress()
    {
        var email = await AddUserAsync(confirmed: false);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++) statuses.Add(await ResendAsync(email));

        statuses.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests);
        SentTo(email).Should().Be(AccountEmailLimiter.EmailsPerWindow);

        // Another inbox still gets its email, until this IP address has asked too often
        var other = await AddUserAsync(confirmed: false);
        (await ResendAsync(other)).Should().Be(HttpStatusCode.OK);
        (await ResendAsync(other)).Should().Be(HttpStatusCode.TooManyRequests);
        SentTo(other).Should().Be(1);
    }

    [Fact]
    public async Task ForgotPassword_StopsEmailingOneInbox_WithoutSayingSo()
    {
        var email = await AddUserAsync(confirmed: true);
        var bodies = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var response = await _client.PostAsJsonAsync("/api/auth/forgot-password", new { email });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            bodies.Add(await response.Content.ReadAsStringAsync());
        }

        bodies.Distinct().Should().ContainSingle();
        SentTo(email).Should().Be(AccountEmailLimiter.EmailsPerWindow);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/api/stats/none")]
    [InlineData("/health")]
    public async Task EveryResponse_HasSecurityHeaders(string path)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://results.example") });

        var headers = (await client.GetAsync(path)).Headers;

        headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        headers.GetValues("X-Frame-Options").Should().Equal("DENY");
        headers.GetValues("Content-Security-Policy").Should().Equal("frame-ancestors 'none'");
        headers.GetValues("Referrer-Policy").Should().Equal("strict-origin-when-cross-origin");
        headers.GetValues("Strict-Transport-Security").Should().Equal("max-age=15552000");
    }

    private async Task<HttpStatusCode> ResendAsync(string email) =>
        (await _client.PostAsJsonAsync("/api/auth/resend-confirmation", new { email })).StatusCode;

    private int SentTo(string email) => _factory.FakeEmailService.SentEmails.Count(e => e.To == email);

    private async Task<string> AddUserAsync(bool confirmed)
    {
        var email = $"{Guid.NewGuid()}@example.com";
        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        (await userManager.CreateAsync(new ApplicationUser { UserName = email, Email = email, EmailConfirmed = confirmed }, "Test@1234"))
            .Succeeded.Should().BeTrue();
        return email;
    }
}
