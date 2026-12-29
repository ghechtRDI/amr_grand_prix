using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AmrGrandPrix.API.Services.LlmExtraction.Providers;

public class AnthropicLlmProvider : ILlmProvider
{
    private readonly HttpClient _http;
    private readonly AnthropicLlmSettings _settings;
    private readonly ILogger<AnthropicLlmProvider> _logger;

    private const int MaxParallelParts = 4;
    private const int MaxAttempts = 4;

    private static readonly JsonSerializerOptions _jsonOpts = new() { WriteIndented = false };

    private const string SystemPrompt = """
        You are a race results extractor for the Alaska Mountain Runners Grand Prix.
        Extract all runner results from the provided text into the exact JSON structure
        defined by the extract_results tool.

        Rules:
        - If the file has sections (e.g. "MALE RESULTS", "FEMALE RESULTS"), create a separate
          section object for each. Set section.gender to "Male" or "Female" as appropriate.
        - If there are no section dividers, create a single section with name=null and gender=null.
        - For names in "Last, First" format (e.g. "Smith, John"), output "John Smith".
        - If an exact age is given, put it in "age" and leave "age_category" null.
        - If only an age group/range is given (e.g. "30-39", "40-49", "U17", "80+"), do NOT
          guess a specific age — leave "age" null and put the group in "age_category", normalized
          to one of: "17 and Under", "18-29", "30-39", "40-49", "50-59", "60-69", "70-79", "80-89"
          (e.g. "U17", "6-11", and "15-17" → "17 and Under"; "80+" → "80-89").
        - Text pulled from a PDF sometimes drops a row's age group onto a line of its own just above
          that row (two of them, left then right, when men and women are printed side by side). When
          the next row is missing its age group, that value belongs to it.
        - If neither an age nor an age group is present, leave both "age" and "age_category" null.
        - status must be one of: Finished, DNF, DNS, DQ. Default to "Finished".
        - Preserve time strings exactly (e.g. "1:23:45", "23:45"). Use null for DNF/DNS/DQ rows.
        - These are Alaska mountain/trail races; even the longest events almost never take more
          than about 10 hours. Preserve the source time's field count exactly — a two-field time
          like "23:45" is MM:SS, do NOT reformat it into a three-field H:MM:SS by inserting a
          fabricated ":00" seconds or shifting digits. Only output three fields (H:MM:SS) when the
          source itself clearly shows three fields. If your reading of a time would imply a finish
          over ~10 hours, re-check the source text for a simpler MM:SS reading before outputting it.
        - Every row needs its place, name, time_string and status, on every page: place and
          time_string are null only when the file prints none for that runner.
        - If any other field is absent from the source data, leave it out of the row entirely (don't write
          nulls). Do the same for a row's gender when it's the section's. Files can have a thousand
          rows, so keep each one short; don't put bib numbers, cities, or ranks in notes.
        - Split times: some files also list times for parts of the course (e.g. "Mid Mt.", "Up",
          "Top Time", "Down", "Descent Time", "Lap 1"). List those columns once in section.splits,
          left to right, with the heading as printed (joined if it wraps over several lines, and
          without "Rank"). kind is "elapsed" when the time counts from the start of the race to
          that point, or "segment" when it is the duration of one leg only. Check with the
          arithmetic: with Up 31:31, Down 11:38 and a finish of 43:08, Up is elapsed and Down is a
          segment. Leave section.splits empty if there are no such columns. The finish time,
          ranks, places gained or lost, pace, and time behind the leader are not splits.
        - Each row's splits array has exactly one entry per section.splits column, in that order,
          copied exactly as printed, with null where the runner has no time. In PDF text the columns
          line up under their headings, so a missed split shows as a gap: use null for it, and never
          move a later time into it. Rows with a time for every column need no checking. DNF rows
          often have the splits the runner reached: include them. Omit splits from rows if the
          section has none.
        - When the same results are printed twice, still output each runner once, but use what either
          view gives: the exact age if one view has it and the other only an age group, and the split
          times if only one view has them.
        - time_string is always the finish time exactly as printed. Never calculate it from the splits,
          add hours to it, or join it with the place number printed next to it ("1 52:49" is place 1
          with a finish of "52:49", not "1:52:49").
        - Annotations on times (*, #, CR, WR, etc.) belong in the notes field, not time_string.
        - Do not invent data. If something is unclear, use null.
        - Many PDFs print results twice: once in a "Gender Results" view and again in an "Age Group
          Results" view. Extract each runner only once — prefer the Gender Results section and skip
          any Age Group sub-sections that repeat the same runners.
        - If the document contains results from more than one distinct race, course, or event (for
          example, different distances, an adult/open race vs. a kids'/junior race, or named course
          variants like "Full Monty" vs "Uphill Only"), set "course" on each section to a short label
          identifying which race/course it belongs to, and use the SAME label on every section
          (regardless of gender) that belongs to that race. If the document describes only one race
          (even if split into Male/Female sections), leave "course" null on every section.
        - Return the results by calling extract_results exactly once, with every runner in the file in
          that one call. Files can have a thousand runners: include all of them, never a sample.
          Before you finish, make sure every race in the file is there: women as well as men, junior
          or boys' and girls' races, nonbinary, and the DNFs at the end of each list.
        """;

    private static readonly object ToolSchema = new
    {
        type = "object",
        properties = new
        {
            sections = new
            {
                type = "array",
                description = "List of result sections (e.g. Male / Female)",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        name    = new { type = new[] { "string", "null" }, description = "Section header text, or null" },
                        gender  = new { type = new[] { "string", "null" }, @enum = new[] { "Male", "Female", null! }, description = "Gender inferred from section name" },
                        course  = new { type = new[] { "string", "null" }, description = "Short label identifying which distinct race/course/event this section belongs to, shared across sections of the same race; null if the document describes only one race" },
                        // Before rows, so the model settles the columns before writing each row's values
                        splits  = new
                        {
                            type = "array",
                            description = "The section's split-time columns in file order; empty if it has none",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    label = new { type = "string", description = "Column heading as printed" },
                                    kind  = new { type = "string", @enum = new[] { "elapsed", "segment" } }
                                },
                                required = new[] { "label", "kind" }
                            }
                        },
                        rows = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    place        = new { type = new[] { "integer", "null" } },
                                    name         = new { type = "string" },
                                    age          = new { type = new[] { "integer", "null" }, description = "Exact age, or null if only an age category is known" },
                                    age_category = new { type = new[] { "string", "null" }, @enum = new[] { "17 and Under", "18-29", "30-39", "40-49", "50-59", "60-69", "70-79", "80-89", null! }, description = "Set only when the source reports an age group/range instead of an exact age" },
                                    gender      = new { type = new[] { "string", "null" }, @enum = new[] { "Male", "Female", "Nonbinary", null! } },
                                    time_string = new { type = new[] { "string", "null" } },
                                    status      = new { type = "string", @enum = new[] { "Finished", "DNF", "DNS", "DQ" } },
                                    notes       = new { type = new[] { "string", "null" } },
                                    splits      = new { type = "array", items = new { type = new[] { "string", "null" } }, description = "One time per section.splits column, in the same order; null where blank" }
                                },
                                required = new[] { "place", "name", "time_string", "status" }
                            }
                        }
                    },
                    required = new[] { "splits", "rows" }
                }
            }
        },
        required = new[] { "sections" }
    };

    public AnthropicLlmProvider(
        HttpClient http,
        IOptions<LlmSettings> options,
        ILogger<AnthropicLlmProvider> logger)
    {
        _http = http;
        _settings = options.Value.Anthropic;
        _logger = logger;
    }

    public async Task<LlmProviderResult> ExtractAsync(string text, string fileName, IReadOnlyList<string>? knownVariants = null, bool onlyTheseVariants = false, Action<int>? onRowsExtracted = null, CancellationToken ct = default)
    {
        (text, var parts) = ExtractionParts.Split(text);
        var userContent = $"{KnownVariantsHint.BuildPrefix(knownVariants, onlyTheseVariants)}filename: {fileName}\n---\n{text}";
        if (parts.Count == 0)
            return await CallAsync(userContent, fileName, onRowsExtracted, ct);

        _logger.LogInformation("Reading {FileName} in {Parts} parts", fileName, parts.Count);
        var results = await ReadPartsAsync(parts, 0);
        var merged = ExtractionParts.Merge(results.Select(r => r.Json));

        // Once only: pages still missing after this show up as place gaps in the review step
        var skipped = ExtractionParts.SkippedPages(text, merged);
        if (skipped.Count > 0)
        {
            _logger.LogWarning("Re-reading pages of {FileName} the model skipped: {Pages}", fileName, string.Join(", ", skipped));
            results.AddRange(await ReadPartsAsync(skipped, ExtractedRowCount(merged)));
            merged = ExtractionParts.Merge(results.Select(r => r.Json));
        }

        return new LlmProviderResult(merged, results[0].Model,
            results.Sum(r => r.InputTokens), results.Sum(r => r.OutputTokens));

        static int ExtractedRowCount(string json) => JsonDocument.Parse(json).RootElement.GetProperty("sections")
            .EnumerateArray().Sum(s => s.GetProperty("rows").GetArrayLength());

        async Task<List<LlmProviderResult>> ReadPartsAsync(List<(int First, int Last)> ranges, int rowsSoFar)
        {
            var read = new LlmProviderResult[ranges.Count];
            var rowsByPart = new int[ranges.Count];
            var progressLock = new Lock();
            // Stops at the first part that fails, cancelling the rest: a file with a part missing isn't usable
            await Parallel.ForAsync(0, ranges.Count,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelParts, CancellationToken = ct },
                async (i, partCt) =>
                {
                    Action<int>? onPartRows = onRowsExtracted == null ? null : rows =>
                    {
                        lock (progressLock)
                        {
                            rowsByPart[i] = rows;
                            onRowsExtracted(rowsSoFar + rowsByPart.Sum());
                        }
                    };
                    read[i] = await CallAsync(userContent + ExtractionParts.Instruction(ranges[i]), fileName, onPartRows, partCt);
                });
            return [.. read];
        }
    }

    /// <summary>One Messages API call, returning the extract_results input it produced.</summary>
    private async Task<LlmProviderResult> CallAsync(string userContent, string fileName, Action<int>? onRowsExtracted, CancellationToken ct)
    {
        var body = new
        {
            model = _settings.Model,
            // Claude Haiku 5.5's output cap. Thinking counts toward it and can take most of it, which
            // is why large files are read in parts (see ExtractionParts).
            max_tokens = 128000,
            // Required at this max_tokens: a non-streaming call whose estimated generation time
            // exceeds Anthropic's ~10-minute threshold is rejected outright, and even when it
            // isn't, an idle non-streaming connection (no bytes until the full response is ready)
            // is exactly what corporate proxies/NAT idle timeouts kill — raising our own HttpClient
            // or frontend timeout can't fix either. Streaming sends bytes continuously instead.
            stream = true,
            system = SystemPrompt,
            tools = new[]
            {
                new
                {
                    name        = "extract_results",
                    description = "Extract race results into a structured JSON format",
                    input_schema = ToolSchema,
                    // Otherwise the API holds the input back until "sections" (all of it) is complete:
                    // the row count can't move, and hitting max_tokens returns no rows at all
                    eager_input_streaming = true
                }
            },
            // Never force the tool ("tool"/"any"): that skips Claude Haiku 5.5's thinking, and without
            // it the model returned 1 of 949 rows for one Mount Marathon file, and misread times.
            // Sampling parameters (temperature etc.) are rejected by this model.
            tool_choice = new { type = "auto" },
            output_config = new { effort = "low" },
            messages = new[]
            {
                new { role = "user", content = userContent }
            }
        };

        var json = JsonSerializer.Serialize(body, _jsonOpts);
        _logger.LogInformation("Calling Anthropic {Model} for {FileName}", _settings.Model, fileName);

        using var res = await SendAsync(json, ct);

        if (!res.IsSuccessStatusCode)
        {
            var errorBody = await res.Content.ReadAsStringAsync(ct);
            _logger.LogError("Anthropic API error {Status}: {Body}", res.StatusCode, errorBody);
            throw new InvalidOperationException($"Anthropic API error {res.StatusCode}: {errorBody}");
        }

        var model             = _settings.Model;
        var inputTokens       = 0;
        var outputTokens      = 0;
        string? stopReason    = null;
        var toolBlockIndex    = -1;
        var toolInputByIndex  = new Dictionary<int, StringBuilder>();
        var rowCounter        = new StreamedRowCounter();

        await using (var stream = await res.Content.ReadAsStreamAsync(ct))
        using (var reader = new StreamReader(stream))
        {
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) != null)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                var payload = line["data:".Length..].Trim();
                if (payload.Length == 0)
                    continue;

                var evt  = JsonNode.Parse(payload)!;
                var type = evt["type"]?.GetValue<string>();

                switch (type)
                {
                    case "message_start":
                        var message = evt["message"]!;
                        model       = message["model"]?.GetValue<string>() ?? model;
                        inputTokens = message["usage"]?["input_tokens"]?.GetValue<int>() ?? 0;
                        break;

                    case "content_block_start":
                        var startIndex = evt["index"]!.GetValue<int>();
                        if (evt["content_block"]?["type"]?.GetValue<string>() == "tool_use")
                        {
                            toolBlockIndex = startIndex;
                            toolInputByIndex[startIndex] = new StringBuilder();
                        }
                        break;

                    case "content_block_delta":
                        var deltaIndex = evt["index"]!.GetValue<int>();
                        var delta      = evt["delta"]!;
                        if (delta["type"]?.GetValue<string>() == "input_json_delta"
                            && toolInputByIndex.TryGetValue(deltaIndex, out var builder))
                        {
                            builder.Append(delta["partial_json"]?.GetValue<string>());
                            if (deltaIndex == toolBlockIndex && rowCounter.Advance(builder))
                                onRowsExtracted?.Invoke(rowCounter.Count);
                        }
                        break;

                    case "message_delta":
                        stopReason   = evt["delta"]?["stop_reason"]?.GetValue<string>() ?? stopReason;
                        outputTokens = evt["usage"]?["output_tokens"]?.GetValue<int>() ?? outputTokens;
                        break;

                    case "error":
                        var errMessage = evt["error"]?["message"]?.GetValue<string>() ?? payload;
                        throw new InvalidOperationException($"Anthropic API streaming error: {errMessage}");
                }
            }
        }

        if (stopReason == "refusal")
            throw new InvalidOperationException("The AI model declined to read this file. Try again, or upload it in another format.");

        if (stopReason == "max_tokens")
        {
            _logger.LogError("Anthropic hit max_tokens limit for {FileName} after {Rows} rows", fileName, rowCounter.Count);
            throw new InvalidOperationException(
                $"The AI ran out of room after {rowCounter.Count} results, so the file wasn't fully read. " +
                "Try again, or split the file into parts (e.g. men's and women's results) and upload each one.");
        }

        if (toolBlockIndex < 0 || !toolInputByIndex.TryGetValue(toolBlockIndex, out var toolInput))
            throw new InvalidOperationException("Anthropic response contained no tool_use block");

        var resultJson = toolInput.ToString();

        _logger.LogInformation("Anthropic extraction complete. Tokens: {In}in / {Out}out", inputTokens, outputTokens);

        return new LlmProviderResult(resultJson, model, inputTokens, outputTokens);
    }

    /// <summary>Post a request, waiting and retrying when rate limited or overloaded.</summary>
    private async Task<HttpResponseMessage> SendAsync(string json, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            req.Headers.Add("x-api-key", _settings.ApiKey);
            req.Headers.Add("anthropic-version", "2023-06-01");

            var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)res.StatusCode is not (429 or 529) || attempt == MaxAttempts)
                return res;

            var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10 * attempt);
            _logger.LogWarning("Anthropic returned {Status}; retrying in {Seconds:F0}s", (int)res.StatusCode, wait.TotalSeconds);
            res.Dispose();
            await Task.Delay(wait, ct);
        }
    }
}
