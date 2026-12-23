using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using AmrGrandPrix.API.Services;
using AmrGrandPrix.API.Tests.Infrastructure;

namespace AmrGrandPrix.API.Tests.Controllers;

public class AskControllerTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public AskControllerTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task Ask_RequiresSignIn()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/ask", new { question = "Who won?" });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Invalid questions never reach the model but still show the limit counting per user.</summary>
    [Fact]
    public async Task DailyLimit_IsPerUser()
    {
        using var factory = _factory.WithWebHostBuilder(b => b.UseSetting("Ask:QuestionsPerDay", "2"));
        var client = factory.CreateClient();

        async Task<HttpStatusCode> AskAs(string userId)
        {
            var token = factory.Services.CreateScope().ServiceProvider.GetRequiredService<ITokenService>()
                .GenerateAccessToken([new Claim(ClaimTypes.NameIdentifier, userId)]);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ask") { Content = JsonContent.Create(new { question = new string('x', 301) }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return (await client.SendAsync(request)).StatusCode;
        }

        (await AskAs("one")).Should().Be(HttpStatusCode.BadRequest);
        (await AskAs("one")).Should().Be(HttpStatusCode.BadRequest);
        (await AskAs("one")).Should().Be(HttpStatusCode.TooManyRequests);
        (await AskAs("two")).Should().Be(HttpStatusCode.BadRequest);
    }
}
