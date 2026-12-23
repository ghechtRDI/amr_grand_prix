namespace AmrGrandPrix.API.Services.Ask;

/// <summary>Natural-language search settings (<c>Ask</c> config section).</summary>
public class AskSettings
{
    /// <summary>
    /// A key of its own lets the Anthropic Console cap search spending separately from results
    /// uploads. Falls back to <c>Llm:Anthropic:ApiKey</c> when unset.
    /// </summary>
    public string? ApiKey { get; set; }

    public string Model { get; set; } = "claude-haiku-5-5";

    /// <summary>low, medium, or high: how much the model thinks (and spends) before answering.</summary>
    public string Effort { get; set; } = "low";

    /// <summary>Most model calls one question can make; the last one must answer.</summary>
    public int MaxModelCalls { get; set; } = 4;

    /// <summary>Questions per user per day. Counted in memory, so a restart resets it.</summary>
    public int QuestionsPerDay { get; set; } = 20;
}
