using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using AmrGrandPrix.API.Services.LlmExtraction;
using AmrGrandPrix.API.Services.LlmExtraction.Providers;

namespace AmrGrandPrix.API.Tests.Services.LlmExtraction.Providers;

public class AnthropicLlmProviderTests
{
    private string _request = "";

    private Task<LlmProviderResult> ExtractAsync(params object[] events)
    {
        var body = string.Concat(events.Select(e => $"data: {JsonSerializer.Serialize(e)}\n\n"));
        var http = new HttpClient(new Handler(async request =>
        {
            _request = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
        }));
        return new AnthropicLlmProvider(http, Options.Create(new LlmSettings { Anthropic = { ApiKey = "test" } }),
            NullLogger<AnthropicLlmProvider>.Instance).ExtractAsync("text", "file.csv");
    }

    private static object Stop(string reason) => new { type = "message_delta", delta = new { stop_reason = reason }, usage = new { output_tokens = 7 } };

    [Fact]
    public async Task ReadsTheToolInput_WhateverBlocksComeFirst()
    {
        var result = await ExtractAsync(
            new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "" } },
            new { type = "content_block_start", index = 1, content_block = new { type = "tool_use" } },
            new { type = "content_block_delta", index = 1, delta = new { type = "input_json_delta", partial_json = "{\"sections\":" } },
            new { type = "content_block_delta", index = 1, delta = new { type = "input_json_delta", partial_json = "[]}" } },
            Stop("tool_use"));

        result.Json.Should().Be("{\"sections\":[]}");
        result.OutputTokens.Should().Be(7);
        // Claude Haiku 5.5 rejects sampling parameters with a 400
        var request = JsonDocument.Parse(_request).RootElement;
        request.TryGetProperty("temperature", out _).Should().BeFalse();
        // Forcing the tool skips thinking, and the model then drops most of the rows
        request.GetProperty("tool_choice").GetProperty("type").GetString().Should().Be("auto");
    }

    [Fact]
    public async Task Refusal_SaysSo()
    {
        var extract = () => ExtractAsync(Stop("refusal"));

        await extract.Should().ThrowAsync<InvalidOperationException>().WithMessage("*declined*");
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request);
    }
}
