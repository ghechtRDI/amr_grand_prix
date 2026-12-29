using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AmrGrandPrix.API.Services.LlmExtraction.Providers;

public class OllamaLlmProvider : ILlmProvider
{
    private readonly HttpClient _http;
    private readonly OllamaLlmSettings _settings;
    private readonly ILogger<OllamaLlmProvider> _logger;

    private static readonly JsonSerializerOptions _jsonOpts = new() { WriteIndented = false };

    private const string SystemPrompt = """
        You are a race results extractor for the Alaska Mountain Runners Grand Prix.
        Extract all runner results from the provided text and output ONLY valid JSON
        matching this exact schema (no other text):

        {
          "sections": [
            {
              "name": <string or null>,
              "gender": <"Male" | "Female" | null>,
              "course": <string or null>,
              "splits": [{ "label": <string>, "kind": <"elapsed" | "segment"> }],
              "rows": [
                {
                  "place": <integer or null>,
                  "name": <string>,
                  "age": <integer or null>,
                  "age_category": <string or null>,
                  "gender": <"Male" | "Female" | "Nonbinary" | null>,
                  "time_string": <string or null>,
                  "status": <"Finished" | "DNF" | "DNS" | "DQ">,
                  "notes": <string or null>,
                  "splits": [<string or null>, ...]
                }
              ]
            }
          ]
        }

        Rules:
        - If the file has sections (e.g. "MALE RESULTS", "FEMALE RESULTS"), create a separate
          section object for each. Set section.gender to "Male" or "Female" as appropriate.
        - If there are no section dividers, create a single section with name=null and gender=null.
        - For names in "Last, First" format (e.g. "Smith, John"), output "John Smith".
        - If an exact age is given, put it in "age" and leave "age_category" null.
        - If only an age group/range is given (e.g. "30-39", "40-49", "U17", "80+"), do NOT
          guess a specific age — leave "age" null and put the group in "age_category", normalized
          to one of: "17 and Under", "18-29", "30-39", "40-49", "50-59", "60-69", "70-79", "80-89"
          (e.g. "U17" and "17 and Under" → "17 and Under"; "80+" → "80-89").
        - If neither an age nor an age group is present, leave both "age" and "age_category" null.
        - status must be one of: Finished, DNF, DNS, DQ. Default to "Finished".
        - Preserve time strings exactly (e.g. "1:23:45", "23:45"). Use null for DNF/DNS/DQ rows.
        - These are Alaska mountain/trail races; even the longest events almost never take more
          than about 10 hours. Preserve the source time's field count exactly — a two-field time
          like "23:45" is MM:SS, do NOT reformat it into a three-field H:MM:SS by inserting a
          fabricated ":00" seconds or shifting digits. Only output three fields (H:MM:SS) when the
          source itself clearly shows three fields. If your reading of a time would imply a finish
          over ~10 hours, re-check the source text for a simpler MM:SS reading before outputting it.
        - Split times: some files also list times for parts of the course (e.g. "Mid Mt.", "Up",
          "Top Time", "Down", "Descent Time", "Lap 1"). List those columns once in section.splits,
          left to right, with the heading as printed (joined if it wraps over several lines, and
          without "Rank"). kind is "elapsed" when the time counts from the start of the race to
          that point, or "segment" when it is the duration of one leg only. Check with the
          arithmetic: with Up 31:31, Down 11:38 and a finish of 43:08, Up is elapsed and Down is a
          segment. Leave section.splits empty if there are no such columns. The finish time,
          ranks, places gained or lost, pace, and time behind the leader are not splits.
        - Each row's splits array has exactly one entry per section.splits column, in that order,
          copied exactly as printed, with null where the runner has no time. A blank cell leaves no
          gap in the text, so when a row has fewer times than there are columns, use the arithmetic
          (and the rank next to each time) to decide which column each time belongs to. DNF rows
          often have the splits the runner reached: include them. Omit splits from rows if the
          section has none.
        - When the same results are printed twice, still output each runner once, but use what either
          view gives: the exact age if one view has it and the other only an age group, and the split
          times if only one view has them.
        - time_string is always the finish time exactly as printed. Never calculate it from the splits,
          add hours to it, or join it with the place number printed next to it ("1 52:49" is place 1
          with a finish of "52:49", not "1:52:49").
        - Annotations on times (*, #, CR, WR, etc.) belong in notes, not time_string.
        - If the document contains results from more than one distinct race, course, or event (for
          example, different distances, an adult/open race vs. a kids'/junior race, or named course
          variants like "Full Monty" vs "Uphill Only"), set "course" on each section to a short label
          identifying which race/course it belongs to, and use the SAME label on every section
          (regardless of gender) that belongs to that race. If the document describes only one race
          (even if split into Male/Female sections), leave "course" null on every section.
        - Output ONLY the JSON object. No markdown, no explanation.
        """;

    public OllamaLlmProvider(
        HttpClient http,
        IOptions<LlmSettings> options,
        ILogger<OllamaLlmProvider> logger)
    {
        _http = http;
        _settings = options.Value.Ollama;
        _logger = logger;
    }

    public async Task<LlmProviderResult> ExtractAsync(string text, string fileName, IReadOnlyList<string>? knownVariants = null, bool onlyTheseVariants = false, Action<int>? onRowsExtracted = null, CancellationToken ct = default)
    {
        var userContent = $"{KnownVariantsHint.BuildPrefix(knownVariants, onlyTheseVariants)}filename: {fileName}\n---\n{text}";

        var body = new
        {
            model = _settings.Model,
            messages = new[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user",   content = userContent }
            },
            format = "json",
            stream = false,
            options = new { temperature = 0, num_predict = 4096, num_ctx = 8192 }
        };

        var json = JsonSerializer.Serialize(body, _jsonOpts);
        var url  = $"{_settings.BaseUrl.TrimEnd('/')}/api/chat";

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        _logger.LogInformation("Calling Ollama {Model} at {Url} for {FileName}", _settings.Model, url, fileName);

        var res = await _http.SendAsync(req, ct);
        var responseBody = await res.Content.ReadAsStringAsync(ct);

        if (!res.IsSuccessStatusCode)
        {
            _logger.LogError("Ollama API error {Status}: {Body}", res.StatusCode, responseBody);
            throw new InvalidOperationException($"Ollama API error {res.StatusCode}: {responseBody}");
        }

        var doc = JsonNode.Parse(responseBody)!;
        var inputTokens  = doc["prompt_eval_count"]?.GetValue<int>() ?? 0;
        var outputTokens = doc["eval_count"]?.GetValue<int>()        ?? 0;
        var model        = doc["model"]?.GetValue<string>()          ?? _settings.Model;
        var content      = doc["message"]?["content"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Ollama response had no message content");

        _logger.LogInformation("Ollama extraction complete. Tokens: {In}in / {Out}out", inputTokens, outputTokens);

        return new LlmProviderResult(content, model, inputTokens, outputTokens);
    }
}
