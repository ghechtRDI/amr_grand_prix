using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.Search;
using AmrGrandPrix.API.Services.Ask;

namespace AmrGrandPrix.API.Tests.Services.Ask;

public class ResultSearchServiceTests
{
    private const string Marathon = "Mount Marathon Race";

    private static readonly List<SearchCourse> Courses =
    [
        new() { RaceVariantId = Guid.NewGuid(), Series = Marathon, Course = "Adult" },
        new() { RaceVariantId = Guid.NewGuid(), Series = Marathon, Course = "Junior", Aliases = ["Juniors"] },
        new() { RaceVariantId = Guid.NewGuid(), Series = "Crow Pass Crossing", Course = RaceVariant.StandardName }
    ];

    private readonly SearchDbContext _db = new(new DbContextOptionsBuilder<SearchDbContext>()
        .UseInMemoryDatabase($"Search_{Guid.NewGuid()}").Options);
    private readonly Dictionary<string, Guid> _runners = [];

    private readonly Dictionary<string, Guid> _races = [];

    private Guid RaceId(string key) => _races.TryGetValue(key, out var id) ? id : _races[key] = Guid.NewGuid();

    private void Add(string runner, int minutes, Gender gender = Gender.Male, string? age = "30-39", int year = 2024,
        string series = Marathon, string course = "Adult", ResultStatus status = ResultStatus.Finished, int? placeGender = null)
    {
        if (!_runners.TryGetValue(runner, out var id))
            _runners[runner] = id = Guid.NewGuid();
        _db.Results.Add(new SearchResultRow
        {
            ResultId = Guid.NewGuid(), RaceId = RaceId($"{series}|{course}|{year}"), RunnerId = id, RunnerName = runner,
            Series = series, Course = course, Year = year, RaceDate = new DateOnly(year, 7, 4), Gender = gender,
            AgeCategory = age, Status = status, PlaceGender = placeGender,
            Time = status == ResultStatus.Finished ? TimeSpan.FromMinutes(minutes) : null
        });
    }

    private async Task<ResultSearchResult> SearchAsync(ResultSearchArgs args, Asker? asker = null)
    {
        await _db.SaveChangesAsync();
        return await new ResultSearchService(_db).SearchAsync(args, Courses, asker);
    }

    private static IEnumerable<string> Names(ResultSearchGroup group) => group.Rows.Select(r => r.RunnerName);

    [Fact]
    public async Task Fastest_SplitsByGender_AndCountsEachRunnerOnce()
    {
        Add("Ann Able", 50, Gender.Female);
        Add("Bob Baker", 45, year: 2023);
        Add("Bob Baker", 44, year: 2024);
        Add("Cal Cole", 47);

        var result = await SearchAsync(new() { Series = "mount marathon race", Course = "adult", Limit = 2 });

        result.Groups.Select(g => g.Label).Should().Equal("Male", "Female");
        Names(result.Groups[0]).Should().Equal("Bob Baker", "Cal Cole");
        result.Groups[0].Rows[0].Time.Should().Be(TimeSpan.FromMinutes(44));
        result.Groups[0].TotalResults.Should().Be(3);
        result.Groups[0].TotalRunners.Should().Be(2);
    }

    [Fact]
    public async Task CombineGenders_RanksEveryoneTogether()
    {
        Add("Ann Able", 40, Gender.Female);
        Add("Bob Baker", 45);

        var result = await SearchAsync(new() { Series = Marathon, Course = "Adult", CombineGenders = true });

        Names(result.Groups.Should().ContainSingle().Subject).Should().Equal("Ann Able", "Bob Baker");
    }

    [Fact]
    public async Task GroupedByAge_LimitsEachGroup_InAgeOrder_AndFlagsMissingAges()
    {
        Add("Old One", 60, age: "50-59");
        Add("Young One", 50, age: "18-29");
        Add("Young Two", 51, age: "18-29");
        Add("Ageless", 49, age: null);

        var result = await SearchAsync(new()
        {
            Series = Marathon, Course = "Adult", Gender = Gender.Male, GroupBy = [ResultGrouping.AgeCategory], Limit = 1
        });

        result.Groups.Select(g => g.Label).Should().Equal("18-29", "50-59", "Unknown age");
        Names(result.Groups[0]).Should().Equal("Young One");
        result.AgeGroupsMayBeIncomplete.Should().BeTrue();
    }

    [Fact]
    public async Task AgeCategories_CanNameSeveral()
    {
        Add("Sixty", 60, age: "60-69");
        Add("Seventy", 70, age: "70-79");
        Add("Thirty", 50);

        var result = await SearchAsync(new() { Series = Marathon, Course = "Adult", Gender = Gender.Male, AgeCategories = ["60-69", "70-79"] });

        Names(result.Groups.Single()).Should().Equal("Sixty", "Seventy");
    }

    [Fact]
    public async Task Runner_MatchesEveryWord_AcrossRaces_NewestFirst()
    {
        Add("Bob Baker", 45, year: 2022);
        Add("Bob Baker", 200, year: 2025, series: "Crow Pass Crossing", course: RaceVariant.StandardName);
        Add("Bob Cole", 46);

        var result = await SearchAsync(new() { Runners = ["BAKER bob"] });

        result.Groups.Single().Rows.Select(r => r.RaceName).Should().Equal("Crow Pass Crossing", "Mount Marathon Race – Adult");
        result.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task Me_IsTheLinkedRunner_EvenWhenOthersShareTheName()
    {
        Add("Bob Baker", 45);
        var me = _runners["Bob Baker"];
        _runners.Remove("Bob Baker");
        Add("Bob Baker", 50, year: 2023);

        var result = await SearchAsync(new() { Runners = ["Me"] }, new Asker(me, "Bob Baker"));
        result.Groups.Single().Rows.Should().ContainSingle().Which.RunnerId.Should().Be(me);
        result.Filters.Should().Contain("Runner: Bob Baker");

        var byName = await SearchAsync(new() { Runners = ["Bob Baker"] });
        byName.Notes.Should().ContainSingle().Which.Should().Contain("2 different runners");
    }

    [Fact]
    public async Task CoursesInCommon_ShowsEachRunnersBestOnSharedCourses()
    {
        const string crowPass = "Crow Pass Crossing";
        Add("Bob Baker", 45, year: 2022);
        Add("Bob Baker", 44, year: 2023);
        Add("Cal Cole", 47, year: 2024);
        Add("Bob Baker", 200, series: crowPass, course: RaceVariant.StandardName);

        var result = await SearchAsync(new() { Runners = ["Bob Baker", "Cal Cole"], InCommon = ResultInCommon.Course });

        var group = result.Groups.Should().ContainSingle().Subject;
        group.Label.Should().Be("Mount Marathon Race – Adult");
        group.Rows.Select(r => r.Time!.Value.TotalMinutes).Should().Equal(44, 47);
        result.HeadToHead.Should().BeNull();
    }

    [Fact]
    public async Task RacesInCommon_CountsWhoWasFaster()
    {
        foreach (var (year, bob, cal) in new[] { (2021, 45, 50), (2022, 46, 45), (2023, 44, 48), (2024, 47, 47) })
        {
            Add("Bob Baker", bob, year: year);
            Add("Cal Cole", cal, year: year);
        }
        Add("Bob Baker", 40, year: 2025);

        var result = await SearchAsync(new() { Runners = ["Bob Baker", "Cal Cole"], InCommon = ResultInCommon.Race });

        result.Groups.Single().TotalResults.Should().Be(8);
        result.HeadToHead.Should().Be("Races both finished: 4. Bob Baker was faster in 2, Cal Cole in 1, tied in 1.");
    }

    [Fact]
    public async Task NothingInCommon_FindsNothing()
    {
        Add("Bob Baker", 45, year: 2022);
        Add("Cal Cole", 47, year: 2023);

        var result = await SearchAsync(new() { Runners = ["Bob Baker", "Cal Cole"], InCommon = ResultInCommon.Race });

        result.Groups.Should().BeEmpty();
        result.HeadToHead.Should().BeNull();
    }

    [Fact]
    public async Task UnfinishedResults_AreCounted_EvenWhenAskedToSortByTime()
    {
        Add("Bob Baker", 0, status: ResultStatus.DNF);
        Add("Cal Cole", 45);

        var result = await SearchAsync(new() { Series = Marathon, Status = ResultStatus.DNF, Sort = ResultSort.Fastest });

        result.Groups.Single().TotalResults.Should().Be(1);
    }

    [Fact]
    public async Task SortByPlace_UsesGenderPlace()
    {
        Add("Bob Baker", 45, placeGender: 1);
        Add("Ann Able", 50, Gender.Female, placeGender: 1);
        Add("Eve Early", 51, Gender.Female, placeGender: 2);

        var result = await SearchAsync(new() { Series = Marathon, Course = "Adult", Sort = ResultSort.Place, Limit = 1 });

        result.Groups.SelectMany(Names).Should().Equal("Bob Baker", "Ann Able");
    }

    public static TheoryData<ResultSearchArgs, string> InvalidSearches => new()
    {
        { new() { Series = "Boston Marathon" }, "*No race named*Mount Marathon Race*" },
        { new() { Series = Marathon, Course = "Ultra" }, "*no course*Adult; Junior*" },
        { new() { Series = Marathon, Sort = ResultSort.Fastest }, "*several courses*" },
        { new() { Sort = ResultSort.Fastest }, "*different races*" },
        { new() { Course = "Adult" }, "*needs a series*" },
        { new() { Limit = 0 }, "*limit*" },
        { new() { Limit = 1000 }, "*limit*" },
        { new() { AgeCategories = ["35-39"] }, "*age category*" },
        { new() { YearFrom = 2025, YearTo = 2024 }, "*year_from*" },
        { new() { Runners = [" "] }, "*is empty*" },
        { new() { Runners = ["Nobody Known"] }, "*Nobody named*" },
        { new() { Runners = ["me"] }, "*no linked runner profile*" },
        { new() { Runners = ["me"], InCommon = ResultInCommon.Race }, "*two or more*" },
        { new() { Runners = ["a", "b", "c", "d", "e", "f"] }, "*at most 5*" }
    };

    [Theory]
    [MemberData(nameof(InvalidSearches))]
    public async Task InvalidSearch_ExplainsWhatToFix(ResultSearchArgs args, string message)
    {
        var search = () => SearchAsync(args);

        await search.Should().ThrowAsync<ResultSearchException>().WithMessage(message);
    }

    [Fact]
    public async Task CourseAlias_ResolvesToCourse()
    {
        Add("Kid Quick", 30, course: "Junior", age: "17 and Under");

        var result = await SearchAsync(new() { Series = Marathon, Course = "juniors" });

        result.Filters[0].Should().Be("Mount Marathon Race – Junior");
        result.Groups.Should().ContainSingle();
    }

    /// <summary>
    /// Everything on these types can reach the model provider and the browser. Adding a property
    /// should be a deliberate decision that the field is public.
    /// </summary>
    [Fact]
    public void SearchRows_HaveOnlyPublicFields()
    {
        typeof(SearchResultRow).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            "ResultId", "RaceId", "RunnerId", "RunnerName", "Series", "Course", "Year", "RaceDate", "IsGrandPrixRace",
            "Gender", "AgeCategory", "IsAgeInferred", "Status", "Time", "Place", "PlaceGender", "IsCourseRecord");
        typeof(SearchStandingRow).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            "StandingId", "RunnerId", "RunnerName", "Year", "Division", "AgeCategory", "Rank", "TotalPoints", "IsFinal");
        typeof(SearchPointsRow).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            "PointsId", "RunnerId", "RaceId", "Series", "Course", "Year", "RaceDate", "Division", "AgeCategory", "Points", "IsRecordBonus");
        _db.Model.GetEntityTypes().Select(e => e.ClrType).Should().BeEquivalentTo(
            [typeof(SearchResultRow), typeof(SearchCourse), typeof(SearchStandingRow), typeof(SearchPointsRow)]);
    }
}
