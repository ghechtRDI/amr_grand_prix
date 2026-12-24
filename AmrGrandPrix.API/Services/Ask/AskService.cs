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

public record AskResponse(
    string Answer, IReadOnlyList<ResultSearchResult> Searches, IReadOnlyList<StandingsSearchResult> Standings);

/// <summary>The model couldn't produce an answer (refusal, truncation, or it ran out of calls).</summary>
public class AskFailedException(string message) : Exception(message);

/// <summary>
/// Answers a natural-language question about race results or standings. The model only chooses search filters and
/// writes a sentence or two; the tables come straight from the database, so it can't misquote them.
/// </summary>
public class AskService
{
    private const string ResultsTool = "search_results";
    private const string StandingsTool = "search_standings";

    private static readonly JsonSerializerOptions ToolJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };

    private readonly AnthropicClient _client;
    private readonly ResultSearchService _search;
    private readonly StandingsSearchService _standings;
    private readonly AskSettings _settings;
    private readonly ILogger<AskService> _logger;

    public AskService(
        AnthropicClient client, ResultSearchService search, StandingsSearchService standings,
        IOptions<AskSettings> settings, ILogger<AskService> logger)
    {
        _client = client;
        _search = search;
        _standings = standings;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <param name="asker">The runner the signed-in user is linked to, if any.</param>
    public async Task<AskResponse> AskAsync(string question, Asker? asker = null, CancellationToken ct = default)
    {
        var timer = Stopwatch.StartNew();
        var courses = await _search.GetCoursesAsync(ct);
        var system = BuildSystemPrompt(courses, await _standings.GetYearsAsync(ct));
        var run = new SearchRun(courses, asker, [], []);
        // The date and the asker go here, not in the system prompt, so everyone shares its cached prefix
        List<MessageParam> messages =
        [
            new UserMessageParam { Content = $"Today is {DateTime.UtcNow:yyyy-MM-dd}. {DescribeAsker(asker)}\n\nQuestion: {question}" }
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
                    Tools = [ResultsToolDefinition, StandingsToolDefinition],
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
                    // Searches that found nothing are dead ends the model already worked around
                    var found = new AskResponse(answer,
                        run.Results.Where(s => s.Groups.Count > 0).ToList(),
                        run.Standings.Where(s => s.Groups.Count > 0).ToList());
                    outcome = found.Searches.Count + found.Standings.Count > 0 ? "answered" : "answered without results";
                    return found;
                }

                // Sent back unchanged: thinking blocks must be returned exactly as they came
                messages.Add(new AssistantMessageParam
                {
                    Content = response.Content.Select(b => new ContentBlockParam(b.Json)).ToList()
                });
                var results = new List<ContentBlockParam>();
                foreach (var use in toolUses)
                    results.Add(await RunToolAsync(use, run, ct));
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
                outcome, question.ReplaceLineEndings(" "), _settings.Model, calls, run.Results.Count + run.Standings.Count, timer.ElapsedMilliseconds,
                input, cacheWrite, cacheRead, output);
        }
    }

    /// <summary>What one question's tool calls share, and what they found.</summary>
    private sealed record SearchRun(
        IReadOnlyList<SearchCourse> Courses, Asker? Asker, List<ResultSearchResult> Results, List<StandingsSearchResult> Standings);

    private static string DescribeAsker(Asker? asker) => asker is null
        ? "The person asking has no linked runner profile. If they ask about themselves without giving their name, " +
          "say they can claim their results on their Profile page; don't guess who they are."
        : $"The person asking is the runner {asker.Name}: \"{RunnerFilter.Me}\" in a tool's runners, and \"you\" in your answer.";

    private async Task<ContentBlockParam> RunToolAsync(ToolUseBlock use, SearchRun run, CancellationToken ct)
    {
        try
        {
            string content;
            switch (use.Name)
            {
                case ResultsTool:
                    var results = await _search.SearchAsync(ReadArgs<ResultSearchArgs>(use), run.Courses, run.Asker, ct);
                    run.Results.Add(results);
                    content = FormatForModel(results);
                    break;
                case StandingsTool:
                    var standings = await _standings.SearchAsync(ReadArgs<StandingsSearchArgs>(use), run.Asker, ct);
                    run.Standings.Add(standings);
                    content = FormatForModel(standings);
                    break;
                default:
                    throw new ResultSearchException($"There is no tool named {use.Name}.");
            }
            return new ToolResultBlockParam { ToolUseID = use.ID, Content = content };
        }
        catch (Exception ex) when (ex is ResultSearchException or JsonException)
        {
            _logger.LogInformation("Ask search rejected: {Reason}", ex.Message);
            return new ToolResultBlockParam { ToolUseID = use.ID, Content = ex.Message, IsError = true };
        }
    }

    private static T ReadArgs<T>(ToolUseBlock use) =>
        JsonSerializer.SerializeToElement(use.Input).Deserialize<T>(ToolJson)
        ?? throw new ResultSearchException("The arguments are empty.");

    internal static string FormatForModel(StandingsSearchResult result)
    {
        var text = new StringBuilder();
        foreach (var note in result.Notes) text.AppendLine(note);
        if (result.Groups.Count == 0)
            return text.AppendLine("No standings match.").ToString();

        if (result.TentativeYears.Count > 0)
            text.AppendLine("Seasons marked \"not final\" can still change, so say so for those. The rest are over.");
        text.AppendLine("rank | runner | year | division | season points | races scored (* = counted in the total)");
        foreach (var group in result.Groups)
        {
            text.AppendLine($"# {group.Label ?? "Standings"} ({group.TotalStandings} standings match)");
            foreach (var r in group.Rows)
                text.AppendLine(
                    $"{r.Rank} | {r.RunnerName} | {r.Year} ({(result.TentativeYears.Contains(r.Year) ? "not final" : "final")}) | {r.AgeCategory ?? "Overall"} {r.Gender} | {r.TotalPoints} | " +
                    string.Join("; ", r.Races.Select(p =>
                        $"{p.RaceName} {p.Points}{(p.Counted ? "*" : "")}{(p.IsRecordBonus ? " (includes record bonus)" : "")}")));
        }
        return text.ToString();
    }

    internal static string FormatForModel(ResultSearchResult result)
    {
        var text = new StringBuilder();
        foreach (var note in result.Notes) text.AppendLine(note);
        if (result.Groups.Count == 0)
            return text.AppendLine("No results match.").ToString();

        if (result.HeadToHead != null)
            text.AppendLine(result.HeadToHead);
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

    internal static string BuildSystemPrompt(IReadOnlyList<SearchCourse> courses, IReadOnlyList<int> standingsYears)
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
            You answer questions about Alaska Mountain Runners race results, using the {ResultsTool}
            tool, and its Grand Prix season standings, using the {StandingsTool} tool.
            The page shows the reader every row your searches return, in tables below your answer. So
            answer in one to three plain sentences: give the direct answer and any assumption you made.
            Never list the rows again, however many there are: when the answer is a list, say what the
            tables show and stop there, or quote one row that stands out. Don't compare or rank
            across tables unless the question asks for it. Plain text only, no markdown.

            Only state facts found in the search results. The archive holds only the years listed
            below, so call something the best "on record here", not of all time. If the tools can't
            answer the question (for example training advice, or counts and averages across many
            runners), say so briefly and suggest a question they can answer. Don't answer questions
            that aren't about these races or the Grand Prix.

            Choosing filters:
            - When a race has several courses and the question doesn't say which, use the main adult
              course (for Mount Marathon, "Adult") and say so.
            - For "each age group", add age_category to group_by.
            - To compare people, list them all in runners in one search. Set in_common to "course" for
              each person's best time on every course they've all finished, which is the usual meaning of
              "how do my times compare", or to "race" for races they finished together (who beat whom).
              Say who is faster overall and give one telling example. If the search finds nothing in
              common, say so.
            - "Fastest five" means five different runners, which is the default.
            - For who won, use sort "place" with limit 1, and group by year if several years.
            - Every group comes with counts of all matching results and runners, so "how many" questions
              (one runner's races or wins, finishers or DNFs in a race) need only limit 1.
            - If a name finds nobody, try just the last name once.
            - Put everything into one search when you can.

            Races, their courses, and the years with results ("Standard" means the race has one course):
            {catalog}
            The Grand Prix is a season-long series; standings exist for: {(standingsYears.Count > 0 ? string.Join(", ", standingsYears) : "no years yet")}.
            In each Grand Prix race the top 20 of each gender score overall points (100, 90, 85, 80, 75, then 5
            fewer per place, and 1 for 20th; +10 for a course record), and the top 5 of each age group score
            5, 4, 3, 2, 1 age-group points. A season total is a runner's best {GrandPrixConstants.BestRacesCounted} races.
            Standings hold only runners who scored. You may explain this scoring without a search. "Run the
            Gamut" (finishing {GrandPrixConstants.RunTheGamutMinRaces} or more of a season's events) isn't searchable; it's on the Grand Prix Standings page.

            - Use {StandingsTool} for season ranks, titles, and points; {ResultsTool} for times and places in a race.
            - "Who won the Grand Prix" is max_rank 1, overall, with every gender, unless the question says otherwise.
            - "This season" is this year if it has standings, otherwise the latest year that does.
            """;
    }

    private static readonly JsonElement RunnersSchema = Schema(new
    {
        type = "array",
        items = new { type = "string" },
        description = $"Up to {RunnerFilter.MaxRunners} people, each a name (every word must appear in it) or \"{RunnerFilter.Me}\" for the person asking. Matches any of them."
    });

    private static readonly Tool ResultsToolDefinition = new()
    {
        Name = ResultsTool,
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
                ["runners"] = RunnersSchema,
                ["in_common"] = Schema(new
                {
                    type = "string",
                    @enum = new[] { "race", "course" },
                    description = "With two or more runners: keep only races they all finished on the same day, or courses they've all finished in any year."
                }),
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
                ["limit"] = Schema(new { type = "integer", description = $"Rows per group, 1 to {ResultSearchService.MaxRowsPerGroup}. Default 10, or all with in_common." }),
                ["best_per_runner"] = Schema(new
                {
                    type = "boolean",
                    description = "Keep only each runner's best result in a group. Default true when sorting by time, except for a single runner; set false for the fastest individual performances."
                })
            },
            Required = []
        }
    };

    private static readonly Tool StandingsToolDefinition = new()
    {
        Name = StandingsTool,
        Description =
            "Searches Grand Prix season standings, with the points from each race behind them. Filters combine with AND. " +
            "Lists each matching year, division, and gender separately, in rank order. With runners, lists all their " +
            "standings together, newest first.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["runners"] = RunnersSchema,
                ["gender"] = Schema(new { type = "string", @enum = new[] { "male", "female", "nonbinary" } }),
                ["division"] = Schema(new
                {
                    type = "string",
                    @enum = new[] { "overall", "age_group" },
                    description = "Default overall, or both with runners."
                }),
                ["age_categories"] = Schema(new
                {
                    type = "array",
                    items = new { type = "string", @enum = GrandPrixConstants.AgeCategories.Select(c => c.Name) },
                    description = "Only these age-group standings."
                }),
                ["year_from"] = Schema(new { type = "integer" }),
                ["year_to"] = Schema(new { type = "integer", description = "Set both years the same for one season. Omit both for every season." }),
                ["max_rank"] = Schema(new { type = "integer", description = "Only this rank or better; 1 for season winners." }),
                ["sort"] = Schema(new
                {
                    type = "string",
                    @enum = new[] { "rank", "points" },
                    description = "Default rank. Use points for the highest season totals across years."
                }),
                ["limit"] = Schema(new { type = "integer", description = $"Rows per list, 1 to {StandingsSearchService.MaxRowsPerGroup}. Default 10." })
            },
            Required = []
        }
    };

    private static JsonElement Schema(object value) => JsonSerializer.SerializeToElement(value);
}
