using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Tests.Infrastructure;

namespace AmrGrandPrix.API.Tests.Controllers;

public class RunnerClaimsControllerTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private const string Password = "Test@1234";
    private readonly CustomWebApplicationFactory _factory;

    public RunnerClaimsControllerTests(CustomWebApplicationFactory factory) => _factory = factory;

    public Task InitializeAsync() => _factory.InitializeDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task PerfectMatch_WaitsForAnAdmin_AndLeavesTheRunnerAlone()
    {
        var runnerId = await AddRunnerAsync("Perfect");
        var (client, email) = await SignInAsync("ReadOnly");
        await SetProfileAsync(client, "Perfect");

        var response = await client.PostAsJsonAsync("/api/runner-claims", new { runnerId });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Pending").And.NotContainEquivalentOf("dateOfBirth");
        (await client.GetFromJsonAsync<JsonElement>("/api/runner-claims/pending")).GetProperty("runnerId").GetGuid().Should().Be(runnerId);
        await WithDbAsync(async db =>
        {
            var runner = await db.Runners.FindAsync(runnerId);
            runner!.DateOfBirth.Should().BeNull();
            runner.AlternateNames.Should().BeEmpty();
            db.Users.Single(u => u.Email == email).RunnerId.Should().BeNull();
        });
    }

    [Fact]
    public async Task SubmittingAClaim_EmailsTheClub_WithUserTextEncoded()
    {
        var runnerId = await AddRunnerAsync("Notified");
        var (client, email) = await SignInAsync("ReadOnly");
        // The alternate name matches the runner, so the first name is free text
        (await client.PutAsJsonAsync("/api/auth/profile", new
        {
            firstName = "<a href='https://evil.example'>", lastName = "x", dateOfBirth = "1985-03-01",
            alternateNames = new[] { "Notified Claimant" }
        })).EnsureSuccessStatusCode();

        (await client.PostAsJsonAsync("/api/runner-claims", new { runnerId })).StatusCode.Should().Be(HttpStatusCode.Created);

        var sent = _factory.FakeEmailService.SentEmails.Single(e => e.Body.Contains(email));
        sent.To.Should().Be("akmtnrunners@gmail.com"); // appsettings.json's Email:ClubNotificationEmail
        sent.Body.Should().Contain("Notified Claimant").And.Contain("/admin/runners")
            .And.NotContain("<a href='https://evil.example'>").And.NotContain("1985");
    }

    [Fact]
    public async Task SecondClaim_IsRefused_WhilePending_AndOnceLinked()
    {
        var first = await AddRunnerAsync("First");
        var second = await AddRunnerAsync("Second");
        var (client, _) = await SignInAsync("ReadOnly");
        var (admin, _) = await SignInAsync("Admin");
        await SetProfileAsync(client, "First");
        (await client.PostAsJsonAsync("/api/runner-claims", new { runnerId = first })).EnsureSuccessStatusCode();
        await SetProfileAsync(client, "Second");

        (await client.PostAsJsonAsync("/api/runner-claims", new { runnerId = second })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ApproveAsync(admin, await GetClaimAsync(admin, first))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/runner-claims", new { runnerId = second })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.GetFromJsonAsync<JsonElement>("/api/runner-claims/suggested-matches")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Approve_AppliesOnlyTheProfileTheAdminReviewed()
    {
        var runnerId = await AddRunnerAsync("Reviewed");
        var (client, email) = await SignInAsync("ReadOnly");
        var (admin, _) = await SignInAsync("Admin");
        await SetProfileAsync(client, "Reviewed");
        (await client.PostAsJsonAsync("/api/runner-claims", new { runnerId })).EnsureSuccessStatusCode();
        var reviewed = await GetClaimAsync(admin, runnerId);

        await SetProfileAsync(client, "Reviewed", "Somebody Else");
        (await ApproveAsync(admin, reviewed)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await ApproveAsync(admin, await GetClaimAsync(admin, runnerId))).StatusCode.Should().Be(HttpStatusCode.OK);
        await WithDbAsync(async db =>
        {
            (await db.Runners.FindAsync(runnerId))!.DateOfBirth.Should().Be(new DateOnly(1985, 3, 1));
            db.Users.Single(u => u.Email == email).RunnerId.Should().Be(runnerId);
        });
    }

    [Fact]
    public async Task Approve_IsRefused_WhenTheRunnerIsLinkedToAnotherAccount()
    {
        var runnerId = await AddRunnerAsync("Contested");
        var (one, _) = await SignInAsync("ReadOnly");
        var (two, _) = await SignInAsync("ReadOnly");
        var (admin, _) = await SignInAsync("Admin");
        foreach (var client in new[] { one, two })
        {
            await SetProfileAsync(client, "Contested");
            (await client.PostAsJsonAsync("/api/runner-claims", new { runnerId })).EnsureSuccessStatusCode();
        }

        (await ApproveAsync(admin, await GetClaimAsync(admin, runnerId))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApproveAsync(admin, await GetClaimAsync(admin, runnerId))).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("ReadOnly")]
    [InlineData("Manager")]
    public async Task ReviewingClaims_IsAdminOnly(string role)
    {
        var (client, _) = await SignInAsync(role);

        (await client.GetAsync("/api/runner-claims")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync($"/api/runner-claims/{Guid.NewGuid()}/approve", new { profileVersion = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SuggestedMatches_AreRateLimitedPerUser()
    {
        var (client, _) = await SignInAsync("ReadOnly");
        var (other, _) = await SignInAsync("ReadOnly");
        HttpStatusCode last = default;
        for (var i = 0; i < 31; i++)
            last = (await client.GetAsync("/api/runner-claims/suggested-matches")).StatusCode;

        last.Should().Be(HttpStatusCode.TooManyRequests);
        (await other.GetAsync("/api/runner-claims/suggested-matches")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<(HttpClient Client, string Email)> SignInAsync(string role)
    {
        var email = $"{role}{Guid.NewGuid()}@example.com".ToLowerInvariant();
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
            (await userManager.CreateAsync(user, Password)).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(user, role);
        }
        var client = _factory.CreateClient();
        var login = await (await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password }))
            .Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", login.GetProperty("accessToken").GetString());
        return (client, email);
    }

    /// <summary>A runner named "{first} Claimant" whose results put their birth year at 1985.</summary>
    private async Task<Guid> AddRunnerAsync(string first)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Runners.Add(new Runner
            {
                RunnerId = id, FirstName = first, LastName = "Claimant", Gender = Gender.Female,
                EstimatedBirthRange = TestData.BornIn(1985)
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private static async Task SetProfileAsync(HttpClient client, string first, params string[] alternateNames) =>
        (await client.PutAsJsonAsync("/api/auth/profile",
            new { firstName = first, lastName = "Claimant", dateOfBirth = "1985-03-01", alternateNames })).EnsureSuccessStatusCode();

    private static async Task<JsonElement> GetClaimAsync(HttpClient admin, Guid runnerId) =>
        (await admin.GetFromJsonAsync<JsonElement>("/api/runner-claims?status=Pending"))
            .EnumerateArray().First(c => c.GetProperty("runnerId").GetGuid() == runnerId);

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient admin, JsonElement claim) =>
        admin.PostAsJsonAsync($"/api/runner-claims/{claim.GetProperty("claimId").GetGuid()}/approve",
            new { profileVersion = claim.GetProperty("profileVersion").GetString() });

    private async Task WithDbAsync(Func<ApplicationDbContext, Task> action)
    {
        using var scope = _factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
}
