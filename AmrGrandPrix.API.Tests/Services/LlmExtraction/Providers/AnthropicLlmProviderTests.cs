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
    public async Task OutOfRoom_FailsWithHowFarItGot_InsteadOfSavingPartOfTheFile()
    {
        var extract = () => ExtractAsync(
            new { type = "content_block_start", index = 0, content_block = new { type = "tool_use" } },
            new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = "{\"sections\":[{\"rows\":[{\"name\":\"A\",\"status\":\"Finished\"},{\"na" } },
            Stop("max_tokens"));

        await extract.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ran out of room after 1 results*");
        // Without this the API holds the rows back, so the count above and the progress bar stay at 0
        JsonDocument.Parse(_request).RootElement.GetProperty("tools")[0].GetProperty("eager_input_streaming").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task LargeFile_IsReadInParts_ReReadingASkippedPage()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var http = new HttpClient(new Handler(async request =>
        {
            var pages = System.Text.RegularExpressions.Regex.Match(await request.Content!.ReadAsStringAsync(), @"Your pages are:\D*([\d, ]+)").Groups[1].Value;
            requests.Enqueue(pages);
            // The first call leaves out page 2
            var names = pages.Split(", ").Where(p => pages != "1, 2, 3" || p != "2").Select(p => $"{{\"name\":\"Runner {"ABCDEF"[int.Parse(p) - 1]}\",\"status\":\"Finished\"}}");
            object[] events =
            [
                new { type = "content_block_start", index = 0, content_block = new { type = "tool_use" } },
                new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = $"{{\"sections\":[{{\"rows\":[{string.Join(",", names)}]}}]}}" } },
                Stop("tool_use")
            ];
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Concat(events.Select(e => $"data: {JsonSerializer.Serialize(e)}\n\n"))) };
        }));
        var text = string.Concat(Enumerable.Range(1, 6).Select(n => $"--- Page {n} ---\n" + string.Concat(Enumerable.Repeat($"1 Runner {"ABCDEF"[n - 1]} 42:30\n", 100))));
        var counts = new List<int>();

        var result = await new AnthropicLlmProvider(http, Options.Create(new LlmSettings { Anthropic = { ApiKey = "test" } }),
            NullLogger<AnthropicLlmProvider>.Instance).ExtractAsync(text, "file.pdf", onRowsExtracted: counts.Add);

        requests.Should().HaveCount(3).And.BeEquivalentTo("1, 2, 3", "4, 5, 6", "2");
        requests.Last().Should().Be("2");
        System.Text.RegularExpressions.Regex.Matches(result.Json, "Runner (.)").Select(m => m.Groups[1].Value)
            .Should().Equal("A", "C", "D", "E", "F", "B");
        result.OutputTokens.Should().Be(21);
        counts.Last().Should().Be(6);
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
