using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.Extensions.Options;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.Search;

namespace AmrGrandPrix.API.Services.Ask;

public record AskResponse(string Answer, IReadOnlyList<ResultSearchResult> Searches);

/// <summary>The model couldn't produce an answer (refusal, truncation, or it ran out of calls).</summary>
public class AskFailedException(string message) : Exception(message);

/// <summary>
/// Answers a natural-language question about race results. The model only chooses search filters and
/// writes a sentence or two; the tables come straight from the database, so it can't misquote them.
/// </summary>
public class AskService
{
    private const string ToolName = "search_results";

    private static readonly JsonSerializerOptions ToolJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };

    private readonly AnthropicClient _client;
    private readonly ResultSearchService _search;
    private readonly AskSettings _settings;
    private readonly ILogger<AskService> _logger;

    public AskService(AnthropicClient client, ResultSearchService search, IOptions<AskSettings> settings, ILogger<AskService> logger)
    {
        _client = client;
        _search = search;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<AskResponse> AskAsync(string question, CancellationToken ct = default)
    {
        var timer = Stopwatch.StartNew();
        var courses = await _search.GetCoursesAsync(ct);
        var system = BuildSystemPrompt(courses);
        var searches = new List<ResultSearchResult>();
        // The date goes here, not in the system prompt, so the cached prefix doesn't change daily
        List<MessageParam> messages =
        [
            new UserMessageParam { Content = $"Today is {DateTime.UtcNow:yyyy-MM-dd}.\n\nQuestion: {question}" }
        ];
        long input = 0, cacheWrite = 0, cacheRead = 0, output = 0;
        var calls = 0;
        var outcome = "error";

        try
        {
            while (calls < _settings.MaxModelCalls)
            {
                calls++;
                var response = await _client.Messages.Create(new MessageCreateParams
                {
                    Model = _settings.Model,
                    MaxTokens = 4000,
                    System = new List<TextBlockParam> { new() { Text = system, CacheControl = new CacheControlEphemeral() } },
                    OutputConfig = new OutputConfig { Effort = _settings.Effort },
                    Tools = [SearchTool],
                    ToolChoice = calls == _settings.MaxModelCalls ? new ToolChoiceNone() : new ToolChoiceAuto(),
                    Messages = messages
                }, ct);

                input += response.Usage.InputTokens;
                cacheWrite += response.Usage.CacheCreationInputTokens ?? 0;
                cacheRead += response.Usage.CacheReadInputTokens ?? 0;
                output += response.Usage.OutputTokens;

                var stop = response.StopReason?.Value();
                if (stop == StopReason.Refusal)
                {
                    outcome = "refused";
                    throw new AskFailedException("Sorry, that question can't be answered here. Try asking about race results.");
                }
                if (stop == StopReason.MaxTokens)
                {
                    outcome = "truncated";
                    throw new AskFailedException("Sorry, that question was too much to answer at once. Try a narrower one.");
                }

                var toolUses = response.Content.Select(b => b.Value).OfType<ToolUseBlock>().ToList();
                if (stop != StopReason.ToolUse || toolUses.Count == 0)
                {
                    var answer = string.Join("\n", response.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text)).Trim();
                    if (answer.Length == 0)
                    {
                        outcome = "empty";
                        throw new AskFailedException("Sorry, no answer came back. Try rewording the question.");
                    }
                    outcome = searches.Any(s => s.Groups.Count > 0) ? "answered" : "answered without results";
                    // Searches that found nothing are dead ends the model already worked around
                    return new AskResponse(answer, searches.Where(s => s.Groups.Count > 0).ToList());
                }

                // Sent back unchanged: thinking blocks must be returned exactly as they came
                messages.Add(new AssistantMessageParam
                {
                    Content = response.Content.Select(b => new ContentBlockParam(b.Json)).ToList()
                });
                var results = new List<ContentBlockParam>();
                foreach (var use in toolUses)
                    results.Add(await RunToolAsync(use, courses, searches, ct));
                if (calls == _settings.MaxModelCalls - 1)
                    results.Add(new TextBlockParam { Text = "No more searches are available. Answer now from what you have." });
                messages.Add(new UserMessageParam { Content = results });
            }

            outcome = "out of calls";
            throw new AskFailedException("Sorry, that took too many searches. Try a simpler question.");
        }
        finally
        {
            // For judging the spike: what people ask, whether it worked, and what it cost
            _logger.LogInformation(
                "Ask {Outcome}: {Question} | {Model}, {Calls} calls, {Searches} searches, {ElapsedMs} ms, tokens {Input} in / {CacheWrite} cache write / {CacheRead} cache read / {Output} out",
                outcome, question.ReplaceLineEndings(" "), _settings.Model, calls, searches.Count, timer.ElapsedMilliseconds,
                input, cacheWrite, cacheRead, output);
        }
    }

    private async Task<ContentBlockParam> RunToolAsync(
        ToolUseBlock use, IReadOnlyList<SearchCourse> courses, List<ResultSearchResult> searches, CancellationToken ct)
    {
        try
        {
            if (use.Name != ToolName)
                throw new ResultSearchException($"There is no tool named {use.Name}.");
            var args = JsonSerializer.SerializeToElement(use.Input).Deserialize<ResultSearchArgs>(ToolJson)
                       ?? throw new ResultSearchException("The arguments are empty.");
            var result = await _search.SearchAsync(args, courses, ct);
            searches.Add(result);
            return new ToolResultBlockParam { ToolUseID = use.ID, Content = FormatForModel(result) };
        }
        catch (Exception ex) when (ex is ResultSearchException or JsonException)
        {
            _logger.LogInformation("Ask search rejected: {Reason}", ex.Message);
            return new ToolResultBlockParam { ToolUseID = use.ID, Content = ex.Message, IsError = true };
        }
    }

    internal static string FormatForModel(ResultSearchResult result)
    {
        if (result.Groups.Count == 0)
            return "No results match.";

        var text = new StringBuilder();
        if (result.MatchedRunners.Count > 1)
            text.AppendLine($"{result.MatchedRunners.Count} different runners match: {string.Join(", ", result.MatchedRunners.Take(10))}");
        if (result.AgeGroupsMayBeIncomplete)
            text.AppendLine("Some ages are missing or inferred, so age groups may be incomplete (the page already tells the reader).");
        text.AppendLine("runner | race | year | gender | age group | time | place | gender place");
        foreach (var group in result.Groups)
        {
            text.AppendLine($"# {group.Label ?? "Results"} ({group.TotalResults} results by {group.TotalRunners} runners match)");
            foreach (var r in group.Rows)
                text.AppendLine(
                    $"{r.RunnerName} | {r.RaceName} | {r.Year} | {r.Gender} | {r.AgeCategory ?? "-"} | " +
                    $"{(r.Time is { } t ? t.ToString(t.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss") : r.Status.ToString())}{(r.IsCourseRecord ? " (course record)" : "")} | " +
                    $"{r.Place?.ToString() ?? "-"} | {r.PlaceGender?.ToString() ?? "-"}");
        }
        return text.ToString();
    }

    internal static string BuildSystemPrompt(IReadOnlyList<SearchCourse> courses)
    {
        var catalog = new StringBuilder();
        foreach (var series in courses.GroupBy(c => c.Series))
        {
            catalog.AppendLine($"- {series.Key}");
            foreach (var c in series)
            {
                var aliases = c.Aliases.Count > 0 ? $" (also called {string.Join(", ", c.Aliases)})" : "";
                catalog.AppendLine($"  - {c.Course}{aliases}: {c.FirstYear}-{c.LastYear}");
            }
        }

        return $"""
            You answer questions about Alaska Mountain Runners race results, using the {ToolName} tool.
            The page shows the reader every row your searches return, in tables below your answer. So
            answer in one to three plain sentences: give the direct answer and any assumption you made.
            Never list the rows again, however many there are: when the answer is a list, say what the
            tables show and stop there, or quote one row that stands out. Don't compare or rank
            across tables unless the question asks for it. Plain text only, no markdown.

            Only state facts found in the search results. The archive holds only the years listed
            below, so call something the best "on record here", not of all time. If the tool can't
            answer the question (for example season standings, points, training advice, or counts and
            averages across many runners), say so briefly and suggest a question it can answer. Don't
            answer questions that aren't about these races.

            Choosing filters:
            - When a race has several courses and the question doesn't say which, use the main adult
              course (for Mount Marathon, "Adult") and say so.
            - For "each age group", add age_category to group_by.
            - "Fastest five" means five different runners, which is the default.
            - For who won, use sort "place" with limit 1, and group by year if several years.
            - Every group comes with counts of all matching results and runners, so "how many" questions
              (one runner's races or wins, finishers or DNFs in a race) need only limit 1.
            - If a name finds nobody, try just the last name once.
            - Put everything into one search when you can.

            Races, their courses, and the years with results ("Standard" means the race has one course):
            {catalog}
            """;
    }

    private static readonly Tool SearchTool = new()
    {
        Name = ToolName,
        Description =
            "Searches individual race results. Filters combine with AND. Results are sorted, then the first `limit` " +
            "of each group are returned with the group's total number of matches. Sorting by time needs one course, " +
            "or course in group_by, because times on different courses can't be compared.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["series"] = Schema(new { type = "string", description = "Race name exactly as listed in the system prompt. Omit for all races." }),
                ["course"] = Schema(new { type = "string", description = "Course name within the series. Omit for all of its courses." }),
                ["runner"] = Schema(new { type = "string", description = "Runner's name; every word must appear in it." }),
                ["gender"] = Schema(new { type = "string", @enum = new[] { "male", "female", "nonbinary" } }),
                ["age_categories"] = Schema(new
                {
                    type = "array",
                    items = new { type = "string", @enum = GrandPrixConstants.AgeCategories.Select(c => c.Name) },
                    description = "Only these age groups; \"over 60\" is 60-69 and every older one."
                }),
                ["year_from"] = Schema(new { type = "integer" }),
                ["year_to"] = Schema(new { type = "integer" }),
                ["status"] = Schema(new { type = "string", @enum = new[] { "finished", "dnf", "dns", "dq" }, description = "Default finished." }),
                ["grand_prix_only"] = Schema(new { type = "boolean", description = "Only races that counted toward the Grand Prix." }),
                ["gender_winners_only"] = Schema(new { type = "boolean", description = "Only results that placed first in their gender." }),
                ["course_records_only"] = Schema(new { type = "boolean", description = "Only results that set a course record." }),
                ["group_by"] = Schema(new
                {
                    type = "array",
                    items = new { type = "string", @enum = new[] { "gender", "age_category", "year", "course" } }
                }),
                ["combine_genders"] = Schema(new
                {
                    type = "boolean",
                    description = "Rankings are split by gender automatically. Set true only when the question asks for overall results regardless of gender."
                }),
                ["sort"] = Schema(new
                {
                    type = "string",
                    @enum = new[] { "fastest", "slowest", "place", "newest", "oldest" },
                    description = "Default fastest for one course, otherwise newest."
                }),
                ["limit"] = Schema(new { type = "integer", description = $"Rows per group, 1 to {ResultSearchService.MaxRowsPerGroup}. Default 10." }),
                ["best_per_runner"] = Schema(new
                {
                    type = "boolean",
                    description = "Keep only each runner's best result in a group. Default true when sorting by time without a runner; set false for the fastest individual performances."
                })
            },
            Required = []
        }
    };

    private static JsonElement Schema(object value) => JsonSerializer.SerializeToElement(value);
}
