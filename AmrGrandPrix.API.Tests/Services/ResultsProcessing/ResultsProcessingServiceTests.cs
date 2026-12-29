using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services.LlmExtraction;
using AmrGrandPrix.API.Services.ResultsProcessing;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;

namespace AmrGrandPrix.API.Tests.Services.ResultsProcessing;

public class ResultsProcessingServiceTests
{
    private readonly Mock<ILogger<ResultsProcessingService>> _loggerMock;
    private readonly ResultsProcessingService _service;

    public ResultsProcessingServiceTests()
    {
        _loggerMock = new Mock<ILogger<ResultsProcessingService>>();
        _service    = new ResultsProcessingService(_loggerMock.Object);
    }

    // ── Time Parsing ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("1:23:45",  1, 23, 45, 0)]
    [InlineData("01:23:45", 1, 23, 45, 0)]
    [InlineData("2:15:30",  2, 15, 30, 0)]
    [InlineData("0:45:20",  0, 45, 20, 0)]
    public void ParseTime_HoursMinutesSeconds_ParsesCorrectly(
        string input, int hours, int minutes, int seconds, int milliseconds)
    {
        var result = _service.ParseTime(input);

        result.Should().NotBeNull();
        result!.Value.Hours.Should().Be(hours);
        result.Value.Minutes.Should().Be(minutes);
        result.Value.Seconds.Should().Be(seconds);
        result.Value.Milliseconds.Should().Be(milliseconds);
    }

    [Theory]
    [InlineData("23:45", 23, 45, 0)]
    [InlineData("05:30",  5, 30, 0)]
    [InlineData("2:15",   2, 15, 0)]
    public void ParseTime_TwoComponents_ParsesAsHoursMinutes(
        string input, int expectedHours, int expectedMinutes, int expectedSeconds)
    {
        var result = _service.ParseTime(input);

        result.Should().NotBeNull();
        result!.Value.Hours.Should().Be(expectedHours);
        result.Value.Minutes.Should().Be(expectedMinutes);
        result.Value.Seconds.Should().Be(expectedSeconds);
    }

    [Theory]
    [InlineData("1:23:45.123", 123)]
    [InlineData("1:23:45.5",   500)]
    [InlineData("23:45.999",   999)]
    public void ParseTime_WithMilliseconds_ParsesCorrectly(string input, int expectedMs)
    {
        var result = _service.ParseTime(input);

        result.Should().NotBeNull();
        result!.Value.Milliseconds.Should().Be(expectedMs);
    }

    [Theory]
    [InlineData("DNF")]
    [InlineData("DNS")]
    [InlineData("DQ")]
    [InlineData("N/A")]
    [InlineData("")]
    [InlineData(null)]
    public void ParseTime_InvalidOrDNF_ReturnsNull(string? input)
    {
        _service.ParseTime(input).Should().BeNull();
    }

    [Fact]
    public void ParseTime_StandardFormat_ParsesCorrectly()
    {
        _service.ParseTime("1:23:45").Should().Be(new TimeSpan(1, 23, 45));
    }

    // ── Gender Detection ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("MALE RESULTS",  Gender.Male)]
    [InlineData("Male",          Gender.Male)]
    [InlineData("MEN RESULTS",   Gender.Male)]
    [InlineData("Men",           Gender.Male)]
    [InlineData("BOYS DIVISION", Gender.Male)]
    public void DetectGenderFromSection_MalePatterns_ReturnsMale(string header, Gender expected)
    {
        _service.DetectGenderFromSection(header).Should().Be(expected);
    }

    [Theory]
    [InlineData("FEMALE RESULTS",  Gender.Female)]
    [InlineData("Female",          Gender.Female)]
    [InlineData("WOMEN RESULTS",   Gender.Female)]
    [InlineData("Women",           Gender.Female)]
    [InlineData("GIRLS DIVISION",  Gender.Female)]
    public void DetectGenderFromSection_FemalePatterns_ReturnsFemale(string header, Gender expected)
    {
        _service.DetectGenderFromSection(header).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("OVERALL RESULTS")]
    [InlineData("OPEN DIVISION")]
    public void DetectGenderFromSection_NoGenderPattern_ReturnsNull(string? header)
    {
        _service.DetectGenderFromSection(header).Should().BeNull();
    }

    // ── Validation ────────────────────────────────────────────────────────────

    [Fact]
    public void ValidateRow_ValidRow_ReturnsNoIssues()
    {
        var row = new ResultRow
        {
            Name   = "John Doe",
            Age    = 35,
            Place  = 1,
            Time   = TimeSpan.FromHours(1.5),
            Gender = Gender.Male,
            Status = ResultStatus.Finished
        };

        _service.ValidateRow(row).Should().BeEmpty();
    }

    [Fact]
    public void ValidateRow_MissingName_ReturnsError()
    {
        var row = new ResultRow { Name = "", Age = 35, Place = 1, Time = TimeSpan.FromHours(1.5), Gender = Gender.Male };
        _service.ValidateRow(row)
            .Should().Contain(i => i.Field == "Name" && i.Severity == ValidationSeverity.Error);
    }

    [Fact]
    public void ValidateRow_MissingAgeAndCategory_IsNotAnIssue()
    {
        var row = new ResultRow { Name = "John Doe", Age = null, AgeCategory = null, Place = 1, Time = TimeSpan.FromHours(1.5), Gender = Gender.Male };
        _service.ValidateRow(row).Should().BeEmpty();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(101)]
    public void ValidateRow_AgeOutOfRange_ReturnsWarning(int age)
    {
        var row = new ResultRow { Name = "John Doe", Age = age, Place = 1, Time = TimeSpan.FromHours(1.5), Gender = Gender.Male };
        _service.ValidateRow(row)
            .Should().Contain(i => i.Field == "Age" && i.Severity == ValidationSeverity.Warning);
    }

    [Fact]
    public void ValidateRow_MissingGender_ReturnsWarning()
    {
        var row = new ResultRow { Name = "John Doe", Age = 35, Place = 1, Time = TimeSpan.FromHours(1.5), Gender = null };
        _service.ValidateRow(row)
            .Should().Contain(i => i.Field == "Gender" && i.Severity == ValidationSeverity.Warning);
    }

    [Fact]
    public void ValidateRow_FinishedWithoutTime_ReturnsError()
    {
        var row = new ResultRow { Name = "John Doe", Age = 35, Place = 1, Time = null, Gender = Gender.Male, Status = ResultStatus.Finished };
        _service.ValidateRow(row)
            .Should().Contain(i => i.Field == "Time" && i.Severity == ValidationSeverity.Error);
    }

    [Fact]
    public void ValidateRow_DNFWithoutTime_NoError()
    {
        var row = new ResultRow { Name = "John Doe", Age = 35, Time = null, Gender = Gender.Male, Status = ResultStatus.DNF };
        _service.ValidateRow(row)
            .Should().NotContain(i => i.Field == "Time" && i.Severity == ValidationSeverity.Error);
    }

    private async Task<List<string>> PlaceWarnings(params (string Gender, int[] Places)[] lists)
    {
        var sections = lists.Select(l => new ExtractedSection(null, l.Gender, null,
            l.Places.Select(p => new ExtractedRow(p, $"Runner {p}", 30, null, null, "42:30", "Finished", null)).ToList())).ToList();
        return (await _service.ProcessResultsAsync(sections)).SelectMany(r => r.ValidationIssues
            .Where(i => i.Field == "Place" && i.Severity == ValidationSeverity.Warning)
            .Select(i => $"{r.Gender} {r.Place}: {i.Message}")).ToList();
    }

    [Fact]
    public async Task MissingPlaces_AreFlagged_PerGender() =>
        // The women's list has the places the men's is missing
        (await PlaceWarnings(("Male", [1, 2, 3, 4, 7]), ("Female", [1, 2, 3, 4, 5, 6, 7])))
            .Should().ContainSingle().Which.Should().StartWith("Male 7: Places 5-6 are missing");

    [Fact]
    public async Task MissingPlaces_IgnoresTies_AndPlacesSharedAcrossGenders()
    {
        (await PlaceWarnings(("Male", [1, 2, 2, 4, 5]))).Should().BeEmpty();
        (await PlaceWarnings(("Male", [1, 3, 4]), ("Female", [2, 5]))).Should().BeEmpty();
    }

    [Fact]
    public void FlagTimesNotInSource_WarnsOnlyOnTheMisreadTime()
    {
        var rows = new[] { "1:51:11,8", "0:52:52,6*", "42:30", null }
            .Select(t => new ResultRow { TimeString = t, ValidationIssues = [] }).ToList();

        _service.FlagTimesNotInSource(rows, "1 Ann 0:51:11,8\n2 Bea 0:52:52,6\n3 Cy 42:30.");

        rows.Select(r => r.ValidationIssues.Count).Should().Equal(1, 0, 0, 0);
    }

    [Fact]
    public void FlagTimesNotInSource_WarnsOnEveryRow_WhenTheAiChangedThemAll()
    {
        // Seen with the 2014 Mount Marathon file: an hour added to every finish
        var rows = new[] { "1:52:49", "1:52:51" }
            .Select(t => new ResultRow { TimeString = t, ValidationIssues = [] }).ToList();

        _service.FlagTimesNotInSource(rows, "Holly 1 21:29 1 52:49\nChristy 3 22:12 2 52:51");

        rows.Should().OnlyContain(r => r.ValidationIssues.Count == 1);
    }

    [Theory]
    [InlineData("42:30", "Ann 0:42:30")]
    [InlineData("0:42:30", "Ann 42:30")]
    [InlineData("45:17", "Brian 45:17:00")]
    public void FlagTimesNotInSource_IgnoresPaddingDifferences(string time, string source)
    {
        var rows = new List<ResultRow> { new() { TimeString = time, ValidationIssues = [] } };

        _service.FlagTimesNotInSource(rows, source);

        rows[0].ValidationIssues.Should().BeEmpty();
    }

    [Fact]
    public void FlagTimesNotInSource_ChecksSplitsToo()
    {
        var row = new ResultRow
        {
            TimeString = "43:08", ValidationIssues = [],
            Splits = [new() { Label = "Up", TimeString = "31:31" }, new() { Label = "Down", TimeString = "11:88" }]
        };

        _service.FlagTimesNotInSource([row], "David 1 31:31 8 11:38 43:08");

        row.ValidationIssues.Should().ContainSingle(i => i.Field == "Splits" && i.Message.Contains("11:88"));
    }

    [Fact]
    public void FlagTimesNotInSource_SaysNothing_WhenTheFileUsesAnotherFormat()
    {
        var rows = new List<ResultRow> { new() { TimeString = "42:30", ValidationIssues = [] } };

        _service.FlagTimesNotInSource(rows, "Ann,42m30s");

        rows[0].ValidationIssues.Should().BeEmpty();
    }

    [Fact]
    public void ValidateRow_ExcessiveTime_ReturnsWarning()
    {
        var row = new ResultRow { Name = "John Doe", Age = 35, Place = 1, Time = TimeSpan.FromHours(25), Gender = Gender.Male, Status = ResultStatus.Finished };
        _service.ValidateRow(row)
            .Should().Contain(i => i.Field == "Time" && i.Severity == ValidationSeverity.Warning);
    }

    // ── ProcessResultsAsync ───────────────────────────────────────────────────

    [Fact]
    public async Task ProcessResultsAsync_WithValidData_ProcessesSuccessfully()
    {
        var sections = new List<ExtractedSection>
        {
            new(null, null, null, new List<ExtractedRow>
            {
                new(Place: 1, Name: "John Doe", Age: 35, AgeCategory: null, Gender: "Male",
                    TimeString: "1:23:45", Status: "Finished", Notes: null)
            })
        };

        var result = await _service.ProcessResultsAsync(sections);

        result.Should().HaveCount(1);
        result[0].Name.Should().Be("John Doe");
        result[0].Age.Should().Be(35);
        result[0].Place.Should().Be(1);
        result[0].Gender.Should().Be(Gender.Male);
        result[0].Time.Should().Be(new TimeSpan(1, 23, 45));
    }

    [Fact]
    public async Task ProcessResultsAsync_WithSectionGender_UsesGenderFallback()
    {
        var sections = new List<ExtractedSection>
        {
            new("MALE RESULTS", "Male", null, new List<ExtractedRow>
            {
                new(Place: 1, Name: "John Doe", Age: 35, AgeCategory: null, Gender: null,
                    TimeString: "1:23:45", Status: "Finished", Notes: null)
            })
        };

        var result = await _service.ProcessResultsAsync(sections);

        result[0].Gender.Should().Be(Gender.Male);
    }

    [Fact]
    public async Task ProcessResultsAsync_WithDNFStatus_SetsCorrectStatus()
    {
        var sections = new List<ExtractedSection>
        {
            new(null, null, null, new List<ExtractedRow>
            {
                new(Place: null, Name: "John Doe", Age: 35, AgeCategory: null, Gender: "Male",
                    TimeString: null, Status: "DNF", Notes: null)
            })
        };

        var result = await _service.ProcessResultsAsync(sections);

        result[0].Status.Should().Be(ResultStatus.DNF);
        result[0].Time.Should().BeNull();
    }

    [Fact]
    public async Task ProcessResultsAsync_LastFirstName_ConvertsToFirstLast()
    {
        // If > 50% of names have commas, treat as Last, First
        var rows = Enumerable.Range(1, 5).Select(i =>
            new ExtractedRow(i, $"Doe{i}, John", 30, null, "Male", "1:00:00", "Finished", null)).ToList();

        var sections = new List<ExtractedSection> { new(null, null, null, rows) };
        var result = await _service.ProcessResultsAsync(sections);

        result[0].Name.Should().Be("John Doe1");
    }

    [Fact]
    public async Task ProcessResultsAsync_MultipleSections_FlattenedToSingleList()
    {
        var sections = new List<ExtractedSection>
        {
            new("MALE RESULTS", "Male", null, new List<ExtractedRow>
            {
                new(1, "John Doe", 35, null, null, "1:23:45", "Finished", null)
            }),
            new("FEMALE RESULTS", "Female", null, new List<ExtractedRow>
            {
                new(1, "Jane Smith", 28, null, null, "1:30:00", "Finished", null)
            })
        };

        var result = await _service.ProcessResultsAsync(sections);

        result.Should().HaveCount(2);
        result[0].Gender.Should().Be(Gender.Male);
        result[1].Gender.Should().Be(Gender.Female);
    }

    // ── Course Variant Tagging ────────────────────────────────────────────────

    [Fact]
    public async Task ProcessResultsAsync_SectionWithCourse_TagsAllRowsInSection()
    {
        var sections = new List<ExtractedSection>
        {
            new("MALE RESULTS", "Male", "Full Monty", new List<ExtractedRow>
            {
                new(1, "John Doe", 35, null, null, "1:23:45", "Finished", null),
                new(2, "Jim Roe", 40, null, null, "1:25:00", "Finished", null)
            })
        };

        var result = await _service.ProcessResultsAsync(sections);

        result.Should().HaveCount(2);
        result.Should().OnlyContain(r => r.CourseVariant == "Full Monty");
    }

    [Fact]
    public async Task ProcessResultsAsync_SectionWithNullCourse_LeavesRowsUntagged()
    {
        var sections = new List<ExtractedSection>
        {
            new(null, null, null, new List<ExtractedRow>
            {
                new(1, "John Doe", 35, null, null, "1:23:45", "Finished", null)
            })
        };

        var result = await _service.ProcessResultsAsync(sections);

        result[0].CourseVariant.Should().BeNull();
    }

    [Fact]
    public async Task ProcessResultsAsync_MixedSections_OnlyTagsRowsFromTaggedSection()
    {
        var sections = new List<ExtractedSection>
        {
            new("MALE RESULTS", "Male", "Full Monty", new List<ExtractedRow>
            {
                new(1, "John Doe", 35, null, null, "1:23:45", "Finished", null)
            }),
            new("FEMALE RESULTS", "Female", null, new List<ExtractedRow>
            {
                new(1, "Jane Smith", 28, null, null, "1:30:00", "Finished", null)
            })
        };

        var result = await _service.ProcessResultsAsync(sections);

        result[0].CourseVariant.Should().Be("Full Monty");
        result[1].CourseVariant.Should().BeNull();
    }

    // ── Age Category Mapping ──────────────────────────────────────────────────

    [Theory]
    [InlineData(30, "30-39")]
    [InlineData(40, "40-49")]
    [InlineData(17, "17 and Under")]
    [InlineData(80, "80-89")]
    public void AgeCategory_MapsCorrectly(int age, string expectedCategory)
    {
        var calcService = new AmrGrandPrix.API.Services.GrandPrix.GrandPrixCalculationService(null!, null!);
        calcService.DetermineAgeCategory(age).Should().Be(expectedCategory);
    }

    [Fact]
    public void AssignVariants_MatchesNameOrAliasCaseInsensitively_AndCanonicalizesLabel()
    {
        var seriesId = Guid.NewGuid();
        var dome = new RaceVariant { RaceVariantId = Guid.NewGuid(), RaceSeriesId = seriesId, Name = "Dome", Aliases = ["Original"] };
        var happyTrails = new RaceVariant { RaceVariantId = Guid.NewGuid(), RaceSeriesId = seriesId, Name = "Happy Trails", Aliases = ["Happy Trail"] };
        var rows = new List<ResultRow>
        {
            new() { CourseVariant = "original" },
            new() { CourseVariant = "Happy Trail" },
            new() { CourseVariant = "Moonwalk" },
            new() { CourseVariant = null },
        };

        _service.AssignVariants(rows, [dome, happyTrails]);

        rows[0].RaceVariantId.Should().Be(dome.RaceVariantId);
        rows[0].CourseVariant.Should().Be("Dome");
        rows[1].RaceVariantId.Should().Be(happyTrails.RaceVariantId);
        rows[1].CourseVariant.Should().Be("Happy Trails");
        rows[2].RaceVariantId.Should().BeNull();
        rows[2].CourseVariant.Should().Be("Moonwalk");
        rows[3].RaceVariantId.Should().BeNull();
    }
}
