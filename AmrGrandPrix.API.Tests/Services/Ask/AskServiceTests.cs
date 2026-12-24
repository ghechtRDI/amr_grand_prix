using System.Net;
using System.Text;
using System.Text.Json;
using Anthropic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.Search;
using AmrGrandPrix.API.Services.Ask;

namespace AmrGrandPrix.API.Tests.Services.Ask;

/// <summary>The model loop, against canned API responses.</summary>
public class AskServiceTests
{
    private readonly FakeAnthropic _api = new();

    private Task<AskResponse> AskAsync(params object[] responses) => AskAsAsync(null, responses);

    private async Task<AskResponse> AskAsAsync(Asker? asker, params object[] responses)
    {
        foreach (var r in responses) _api.Responses.Enqueue(r);
        var db = new SearchDbContext(new DbContextOptionsBuilder<SearchDbContext>().UseInMemoryDatabase($"Ask_{Guid.NewGuid()}").Options);
        db.Courses.Add(new SearchCourse { RaceVariantId = Guid.NewGuid(), Series = "Bird Ridge", Course = "Hill Climb", FirstYear = 2018, LastYear = 2026 });
        db.Results.Add(new SearchResultRow
        {
            ResultId = Guid.NewGuid(), RunnerId = Guid.NewGuid(), RunnerName = "Bob Baker", Series = "Bird Ridge", Course = "Hill Climb",
            Year = 2024, Gender = Gender.Male, Status = ResultStatus.Finished, Time = TimeSpan.FromMinutes(42), Place = 1, PlaceGender = 1
        });
        db.Standings.Add(new SearchStandingRow
        {
            StandingId = Guid.NewGuid(), RunnerId = Guid.NewGuid(), RunnerName = "Bob Baker", Year = 2024,
            Division = Division.OpenMale, Rank = 1, TotalPoints = 100
        });
        await db.SaveChangesAsync();
        var client = new AnthropicClient { ApiKey = "test", HttpClient = new HttpClient(_api), MaxRetries = 0 };
        var service = new AskService(client, new ResultSearchService(db), new StandingsSearchService(db),
            Options.Create(new AskSettings { MaxModelCalls = 3 }), NullLogger<AskService>.Instance);
        return await service.AskAsync("Who is fastest at Bird Ridge?", asker);
    }

    private static object Message(string stopReason, params object[] content) => new
    {
        id = "msg_1", type = "message", role = "assistant", model = "claude-haiku-5-5", content, stop_reason = stopReason,
        usage = new { input_tokens = 10, output_tokens = 5 }
    };

    private static object Text(string text) => new { type = "text", text };

    private static object Search(object input) => new { type = "tool_use", id = "toolu_1", name = "search_results", input };

    [Fact]
    public async Task RunsTheSearch_AndReturnsRowsFromTheDatabase()
    {
        var response = await AskAsync(
            Message("tool_use", new { type = "thinking", thinking = "", signature = "sig" }, Search(new { series = "Bird Ridge" })),
            Message("end_turn", Text("Bob Baker.")));

        response.Answer.Should().Be("Bob Baker.");
        response.Searches.Single().Groups.Single().Rows.Single().Time.Should().Be(TimeSpan.FromMinutes(42));
        // The thinking block goes back untouched, followed by the rows
        _api.Requests[1].Should().Contain("\"signature\":\"sig\"").And.Contain("Bob Baker | Bird Ridge");
    }

    [Fact]
    public async Task StandingsSearch_IsReturnedSeparately()
    {
        var response = await AskAsync(
            Message("tool_use", new { type = "tool_use", id = "toolu_1", name = "search_standings", input = new { max_rank = 1 } }),
            Message("end_turn", Text("Bob Baker.")));

        response.Searches.Should().BeEmpty();
        response.Standings.Single().Groups.Single().Rows.Single().TotalPoints.Should().Be(100);
        _api.Requests[1].Should().Contain("1 | Bob Baker | 2024 (not final)");
    }

    [Fact]
    public async Task Asker_IsNamedInTheQuestion_NotTheSharedSystemPrompt()
    {
        await AskAsAsync(new Asker(Guid.NewGuid(), "Galen Hecht"), Message("end_turn", Text("Hi.")));
        await AskAsync(Message("end_turn", Text("Hi.")));

        var linked = JsonDocument.Parse(_api.Requests[0]).RootElement;
        linked.GetProperty("messages").GetRawText().Should().Contain("Galen Hecht");
        _api.Requests[1].Should().Contain("no linked runner profile");
        linked.GetProperty("system").GetRawText().Should().Be(
            JsonDocument.Parse(_api.Requests[1]).RootElement.GetProperty("system").GetRawText());
    }

    [Theory]
    [InlineData("""{"series":"Nowhere"}""", "No race named")]
    [InlineData("""{"date_of_birth":"1985"}""", "date_of_birth")]
    [InlineData("""{"sort":"random"}""", "sort")]
    public async Task BadArguments_GoBackToTheModelAsAnError(string input, string expected)
    {
        var response = await AskAsync(
            Message("tool_use", Search(JsonDocument.Parse(input).RootElement)),
            Message("end_turn", Text("Sorry.")));

        response.Searches.Should().BeEmpty();
        _api.Requests[1].Should().Contain("\"is_error\":true").And.Contain(expected);
    }

    [Fact]
    public async Task LastCall_CannotSearchAgain()
    {
        var search = Message("tool_use", Search(new { series = "Bird Ridge" }));

        await AskAsync(search, search, Message("end_turn", Text("Done.")));

        _api.Requests.Should().HaveCount(3);
        JsonDocument.Parse(_api.Requests[2]).RootElement.GetProperty("tool_choice").GetProperty("type").GetString().Should().Be("none");
    }

    [Theory]
    [InlineData("refusal")]
    [InlineData("max_tokens")]
    [InlineData("end_turn")] // with no text
    public async Task NoUsableAnswer_Throws(string stopReason)
    {
        var ask = () => AskAsync(Message(stopReason));

        await ask.Should().ThrowAsync<AskFailedException>();
    }

    private sealed class FakeAnthropic : HttpMessageHandler
    {
        public Queue<object> Responses { get; } = new();
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(Responses.Dequeue()), Encoding.UTF8, "application/json")
            };
        }
    }
}
