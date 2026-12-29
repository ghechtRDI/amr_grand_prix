using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services.LlmExtraction;
using AmrGrandPrix.API.Services.ResultsProcessing;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmrGrandPrix.API.Tests.Services.ResultsProcessing;

public class SplitRulesTests
{
    [Theory]
    [InlineData("17:22", "00:17:22")] // never 17 hours
    [InlineData("2:34", "00:02:34")]
    [InlineData("0:18:52", "00:18:52")]
    [InlineData("1:02:04", "01:02:04")]
    [InlineData("75:10", "01:15:10")]
    [InlineData("36:48:00", "00:36:48")] // Excel's way of writing MM:SS
    [InlineData("1:05:00", "01:05:00")]
    [InlineData(" 45:42.5 ", "00:45:42.5")]
    public void ParseTime_ReadsTwoFieldsAsMinutesAndSeconds(string value, string expected) =>
        SplitRules.ParseTime(value).Should().Be(TimeSpan.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("19:82")] // printed in the 2009 Mount Marathon results
    [InlineData("1:75:00")]
    [InlineData("DNF")]
    [InlineData("")]
    [InlineData(null)]
    public void ParseTime_NotATime_ReturnsNull(string? value) => SplitRules.ParseTime(value).Should().BeNull();

    private static readonly List<ExtractedSplitColumn> MidUpDown =
        [new("Mid Mnt", "elapsed"), new("Top Time", "elapsed"), new("Down Time", "segment")];

    // The first rows of the 2010 Mount Marathon men's results
    private static List<ExtractedRow> Rows2010(params ExtractedRow[] more) =>
    [
        Extracted("Trond Flagstad", "0:44:40", "0:18:52", "0:34:06", "0:10:34"),
        Extracted("Eric Strabel", "0:45:42", "0:19:36", "0:34:55", "0:10:47"),
        Extracted("Matias Saari", "0:46:10", "0:18:54", "0:35:07", "0:11:03"),
        Extracted("Brenton Knight", "0:46:24", "0:18:52", "0:34:37", "0:11:47"),
        .. more
    ];

    private static ExtractedRow Extracted(string name, string? time, params string?[] splits) =>
        new(null, name, null, null, null, time, time == null ? "DNF" : "Finished", null, [.. splits]);

    private static Task<List<ResultRow>> ProcessAsync(List<ExtractedSplitColumn>? columns, List<ExtractedRow> rows) =>
        new ResultsProcessingService(NullLogger<ResultsProcessingService>.Instance)
            .ProcessResultsAsync([new ExtractedSection("Men", "Male", null, rows, columns)]);

    private static IEnumerable<string> SplitIssues(ResultRow row) =>
        row.ValidationIssues.Where(i => i.Field == "Splits").Select(i => i.Message);

    [Fact]
    public async Task SplitsAreMatchedToColumns_AndConsistentOnesRaiseNothing()
    {
        var rows = await ProcessAsync(MidUpDown, Rows2010(
            Extracted("Darin Markwardt", "0:47:21", null, "0:35:32", "0:11:49"),
            Extracted("Reached The Top", null, "0:20:00", "0:36:00", null)));

        rows[0].Splits.Select(s => (s.Label, s.Kind, s.TimeString)).Should().Equal(
            ("Mid Mnt", SplitKind.Elapsed, "0:18:52"), ("Top", SplitKind.Elapsed, "0:34:06"), ("Down", SplitKind.Segment, "0:10:34"));
        rows[4].Splits[0].TimeString.Should().BeNull();
        rows.SelectMany(SplitIssues).Should().BeEmpty();
    }

    [Fact]
    public async Task TimeSlidIntoABlankColumn_IsFlagged()
    {
        var rows = await ProcessAsync(MidUpDown, Rows2010(Extracted("Darin Markwardt", "0:47:21", "0:35:32", null, "0:11:49")));

        SplitIssues(rows[4]).Should().ContainSingle().Which.Should().Contain("looks like the Top time");
        rows.Take(4).SelectMany(SplitIssues).Should().BeEmpty();
    }

    [Fact]
    public async Task MisreadAndOutOfOrderSplits_AreFlagged()
    {
        var rows = await ProcessAsync(MidUpDown, Rows2010(
            Extracted("Bad Leg", "0:47:21", "0:19:00", "0:35:32", "0:17:49"),
            Extracted("Bad Order", "0:47:21", "0:39:00", "0:35:32", "0:11:49")));

        SplitIssues(rows[4]).Should().ContainSingle().Which.Should().Contain("doesn't match the time from Top to the finish");
        SplitIssues(rows[5]).Should().ContainSingle().Which.Should().Contain("earlier than Mid Mnt");
    }

    [Fact]
    public async Task ColumnsNotInCourseOrder_AreNotFlagged()
    {
        var rows = await ProcessAsync([new("Top", "elapsed"), new("Mid", "elapsed")],
            [Extracted("A", "0:44:40", "0:34:06", "0:18:52"), Extracted("B", "0:45:42", "0:34:55", "0:19:36")]);

        rows.SelectMany(SplitIssues).Should().BeEmpty();
    }

    [Fact]
    public async Task WrongNumberOfTimes_IsFlagged_AndRepeatedHeadingsAreMadeDistinct()
    {
        var rows = await ProcessAsync([new("Lap", "segment"), new("Lap", "segment")], [Extracted("A", "0:44:40", "0:20:00")]);

        rows[0].Splits.Select(s => s.Label).Should().Equal("Lap", "Lap (2)");
        SplitIssues(rows[0]).Should().ContainSingle().Which.Should().Contain("1 split time(s) for 2 column(s)");
    }

    [Fact]
    public async Task FileWithoutSplits_HasNone()
    {
        var rows = await ProcessAsync(null, [new(1, "A", 30, null, null, "42:30", "Finished", null)]);

        rows[0].Splits.Should().BeEmpty();
        rows[0].ValidationIssues.Should().BeEmpty();
    }

    [Fact]
    public void StoredExtraction_WithAndWithoutSplits_IsRead()
    {
        var service = new LlmExtractionService(null!, NullLogger<LlmExtractionService>.Instance);

        var sections = service.RehydrateSections("""
            {"sections":[
              {"name":"Men","splits":[{"label":"Up","kind":"elapsed"}],"rows":[{"name":"A","status":"DNF","splits":[null]}]},
              {"name":"Old","rows":[{"name":"B","status":"Finished"}]}]}
            """, "f.pdf");

        sections[0].Splits.Should().Equal(new ExtractedSplitColumn("Up", "elapsed"));
        sections[0].Rows[0].Splits.Should().Equal((string?)null);
        sections[1].Splits.Should().BeNull();
    }
}
