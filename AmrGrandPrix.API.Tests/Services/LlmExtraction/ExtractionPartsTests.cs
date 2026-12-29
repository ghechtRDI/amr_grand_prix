using System.Text.Json;
using System.Text.Json.Nodes;
using AmrGrandPrix.API.Services.LlmExtraction;
using FluentAssertions;

namespace AmrGrandPrix.API.Tests.Services.LlmExtraction;

public class ExtractionPartsTests
{
    private static string Page(int number, int rows) =>
        $"--- Page {number} ---\n" + string.Concat(Enumerable.Range(1, rows).Select(i => $"{i} Runner {number}-{i} 42:30\n"));

    [Fact]
    public void SmallFile_IsReadInOneCall_Unchanged()
    {
        var text = Page(1, 200) + Page(2, 200);

        var (result, parts) = ExtractionParts.Split(text);

        result.Should().Be(text);
        parts.Should().BeEmpty();
    }

    [Fact]
    public void LargeFile_IsSplitIntoPageRangesCoveringEveryPage()
    {
        var (_, parts) = ExtractionParts.Split(string.Concat(Enumerable.Range(1, 9).Select(n => Page(n, 100))));

        parts.Should().Equal((1, 3), (4, 6), (7, 9));
    }

    [Fact]
    public void LargeFileWithoutPages_GetsMarkers_KeepingEveryLine()
    {
        var csv = string.Concat(Enumerable.Range(1, 500).Select(i => $"{i},Runner {i},42:30\n"));

        var (text, parts) = ExtractionParts.Split(csv);

        parts.Should().HaveCountGreaterThan(1);
        parts[0].First.Should().Be(1);
        parts.Zip(parts.Skip(1)).Should().OnlyContain(p => p.Second.First == p.First.Last + 1);
        text.Should().Contain($"--- Page {parts[^1].Last} ---").And.NotContain($"--- Page {parts[^1].Last + 1} ---");
        text.Split('\n').Where(l => l.Contains("Runner")).Should().HaveCount(500);
    }

    private static string Section(string gender, string[] names, string[]? splits = null, string course = "Adult") =>
        JsonSerializer.Serialize(new
        {
            sections = new[]
            {
                new
                {
                    name = $"{gender} results with {names[0]}", gender, course,
                    splits = (splits ?? []).Select(s => new { label = s, kind = "elapsed" }),
                    rows = names.Select(n => new { name = n, time_string = "42:30", status = "Finished" })
                }
            }
        });

    private static List<(string Gender, string Labels, string Names)> Merge(params string[] parts) =>
        ((JsonArray)JsonNode.Parse(ExtractionParts.Merge(parts))!["sections"]!)
            .Select(s => ((string)s!["gender"]!,
                          string.Join(",", ((JsonArray)s["splits"]!).Select(x => (string)x!["label"]!)),
                          string.Join(",", ((JsonArray)s["rows"]!).Select(x => (string)x!["name"]!))))
            .ToList();

    [Fact]
    public void Merge_RejoinsSectionsAcrossParts_AndUsesOneSetOfHeadings() =>
        Merge(Section("Male", ["A", "B"], ["Road Up", "Up"]),
              Section("Male", ["C"], ["Road", "Up"]),
              """{"sections":[]}""",
              Section("Female", ["D"], ["Road", "Up"]))
            .Should().Equal(("Male", "Road Up,Up", "A,B,C"), ("Female", "Road Up,Up", "D"));

    [Fact]
    public void Merge_KeepsARunnerTwoPartsBothOutputOnce_ButNotRepeatsWithinAPart() =>
        Merge(Section("Male", ["A", "A"]), Section("Male", ["a", "B"]))
            .Should().Equal(("Male", "", "A,A,B"));

    private static string Listing(int page, params string[] names) =>
        $"--- Page {page} ---\n" + string.Concat(names.Select((n, i) => $"{i + 1}  {n}   Seward AK   42:30\n"));

    [Fact]
    public void SkippedPages_FindsPagesWhoseRunnersArentInTheResults()
    {
        string[] first = ["Ann Ash", "Bea Birch", "Cy Cedar", "Di Dogwood", "Ed Elm"];
        string[] second = ["Flo Fir", "Gus Gum", "Hal Holly", "Ida Ivy", "Jo Juniper"];
        // Page 3 repeats page 1 as "Last, First"; page 4 has no results
        var text = Listing(1, first) + Listing(2, second)
            + Listing(3, first.Select(n => $"{n.Split(' ')[1]}, {n.Split(' ')[0]}").ToArray()) + "--- Page 4 ---\nStart 10:00\n";

        ExtractionParts.SkippedPages(text, Section("Male", first)).Should().Equal((2, 2));
        ExtractionParts.SkippedPages(text, Section("Male", [.. first, .. second])).Should().BeEmpty();
    }

    [Fact]
    public void Merge_KeepsTheSameNameAndTimeOnAnotherCourse() =>
        Merge(Section("Male", ["A"]), Section("Male", ["A"], course: "Junior")).Should().HaveCount(2);
}
