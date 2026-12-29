using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services.ResultsProcessing;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;

namespace AmrGrandPrix.API.Tests.Services.ResultsProcessing;

public class SplitImportMatcherTests
{
    private static ResultRow Row(string name, string? time, int? place = null, ResultStatus status = ResultStatus.Finished) =>
        new() { Name = name, TimeString = time, Place = place, Status = status };

    private static RaceResult Saved(string first, string last, string? time, int? place = null,
        ResultStatus status = ResultStatus.Finished, params string[] alternateNames) => new()
    {
        ResultId = Guid.NewGuid(),
        Runner = new Runner { FirstName = first, LastName = last, AlternateNames = [.. alternateNames] },
        Time = time == null ? null : TimeSpan.Parse(time, System.Globalization.CultureInfo.InvariantCulture),
        Place = place, Status = status
    };

    private static List<SplitImportMatcher.Pair> Match(ResultRow[] rows, params RaceResult[] results)
    {
        var parser = new ResultsProcessingService(Mock.Of<ILogger<ResultsProcessingService>>());
        var names = new RunnerMatchingService(null!, Mock.Of<ILogger<RunnerMatchingService>>());
        return SplitImportMatcher.Match(rows, results, names.CalculateNameSimilarity, parser.ParseTime);
    }

    [Fact]
    public void SameNameAndTime_AreCertain_IncludingAlternateNamesMinuteTimesAndDnfs()
    {
        var bob = Saved("Robert", "Smith", "0:43:08", alternateNames: "Bob Smith");
        var dee = Saved("Dee", "Enneff", null, status: ResultStatus.DNF);

        var pairs = Match([Row("bob  smith", "43:08"), Row("Dee Enneff", null, status: ResultStatus.DNF)], bob, dee);

        pairs.Select(p => (p.Result, p.CheckReason)).Should().Equal((bob, null), (dee, null));
    }

    [Fact]
    public void SimilarNameAndSameTime_IsCertain_AndTiedStrangerIsNotPaired()
    {
        var marta = Saved("Marta", "Testerson", "1:02:03", 7);

        var pairs = Match([Row("Tom Other", "1:02:03", 6), Row("Marta Testersonn", "1:02:03", 7)], marta);

        pairs.Should().ContainSingle().Which.Should().Match<SplitImportMatcher.Pair>(p => p.Row.Name == "Marta Testersonn" && p.CheckReason == null);
    }

    [Fact]
    public void SameNameDifferentTime_NeedsChecking_UnlessAnotherRaceHasTheRightTime()
    {
        var adult = Saved("Ann", "Up", "1:10:00");
        var junior = Saved("Ann", "Up", "0:20:00");

        Match([Row("Ann Up", "0:20:00")], adult, junior).Single().Should().BeEquivalentTo(new { Result = junior, CheckReason = (string?)null },
            o => o.ExcludingMissingMembers());
        Match([Row("Ann Up", "1:10:30")], adult).Single().CheckReason.Should().Contain("1:10:30").And.Contain("1:10:00");
        Match([Row("Ann Up", "1:15:00")], adult, junior).Should().BeEmpty("it could be either");
    }

    [Fact]
    public void DifferentNameSameTimeAndPlace_NeedsChecking_AndResultIsUsedOnce()
    {
        var saved = Saved("Jane", "Married", "1:00:00", 12);

        var pairs = Match([Row("Jane Q. Maiden-Name", "1:00:00", 12), Row("Jane Q. Maiden-Name", "1:00:00", 12)], saved);

        pairs.Should().ContainSingle().Which.CheckReason.Should().Contain("name is different");
        Match([Row("Someone Else", "1:00:00", 13)], saved).Should().BeEmpty();
    }
}
