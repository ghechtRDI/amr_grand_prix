using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.Search;
using AmrGrandPrix.API.Services.Ask;

namespace AmrGrandPrix.API.Tests.Services.Ask;

public class StandingsSearchServiceTests
{
    private readonly SearchDbContext _db = new(new DbContextOptionsBuilder<SearchDbContext>()
        .UseInMemoryDatabase($"Standings_{Guid.NewGuid()}").Options);
    private readonly Dictionary<string, Guid> _runners = [];

    private void Add(string runner, int rank, int points, int year = 2024, Division division = Division.OpenMale,
        string? age = null, bool final = true, params int[] racePoints)
    {
        if (!_runners.TryGetValue(runner, out var id))
        {
            _runners[runner] = id = Guid.NewGuid();
            // Names are looked up among race results
            _db.Results.Add(new SearchResultRow { ResultId = Guid.NewGuid(), RunnerId = id, RunnerName = runner });
        }
        _db.Standings.Add(new SearchStandingRow
        {
            StandingId = Guid.NewGuid(), RunnerId = id, RunnerName = runner, Year = year, Division = division,
            AgeCategory = age, Rank = rank, TotalPoints = points, IsFinal = final
        });
        for (var i = 0; i < racePoints.Length; i++)
            _db.Points.Add(new SearchPointsRow
            {
                PointsId = Guid.NewGuid(), RunnerId = id, RaceId = Guid.NewGuid(), Series = $"Race {i + 1}",
                Course = RaceVariant.StandardName, Year = year, RaceDate = new DateOnly(year, i + 1, 1),
                Division = division, AgeCategory = age, Points = racePoints[i]
            });
    }

    private async Task<StandingsSearchResult> SearchAsync(StandingsSearchArgs args, Asker? asker = null)
    {
        await _db.SaveChangesAsync();
        return await new StandingsSearchService(_db).SearchAsync(args, asker);
    }

    [Fact]
    public async Task ListsOverallByYearAndGender_InRankOrder()
    {
        Add("Cal Cole", 2, 90);
        Add("Bob Baker", 1, 100);
        Add("Ann Able", 1, 95, division: Division.OpenFemale);
        Add("Bob Baker", 1, 80, year: 2025, final: false);
        Add("Bob Baker", 1, 5, division: Division.AgeMale, age: "30-39");

        var result = await SearchAsync(new());

        result.Groups.Select(g => g.Label).Should().Equal("2025 · Overall · Male", "2024 · Overall · Male", "2024 · Overall · Female");
        result.Groups[1].Rows.Select(r => r.RunnerName).Should().Equal("Bob Baker", "Cal Cole");
        result.TentativeYears.Should().Equal(2025);
    }

    [Fact]
    public async Task Races_MarkTheBestFourAsCounted()
    {
        Add("Bob Baker", 1, 340, racePoints: [60, 100, 70, 80, 90]);

        var row = (await SearchAsync(new())).Groups.Single().Rows.Single();

        row.Races.Select(r => r.Points).Should().Equal(100, 90, 80, 70, 60);
        row.Races.Where(r => r.Counted).Sum(r => r.Points).Should().Be(row.TotalPoints);
    }

    [Fact]
    public async Task Runners_ListsBothDivisionsTogether_WithTheirOwnPoints()
    {
        Add("Bob Baker", 1, 100, racePoints: 100);
        Add("Bob Baker", 2, 4, division: Division.AgeMale, age: "30-39", racePoints: 4);
        Add("Cal Cole", 2, 90, racePoints: 90);
        Add("Dan Dale", 3, 85);

        var result = await SearchAsync(new() { Runners = ["me", "cole"] }, new Asker(_runners["Bob Baker"], "Bob Baker"));

        var rows = result.Groups.Should().ContainSingle().Subject.Rows;
        rows.Select(r => (r.RunnerName, r.AgeCategory, r.Races.Single().Points)).Should().Equal(
            ("Bob Baker", null, 100), ("Cal Cole", null, 90), ("Bob Baker", "30-39", 4));
    }

    [Fact]
    public async Task SortByPoints_RanksSeasonsAcrossYears()
    {
        Add("Bob Baker", 1, 300, year: 2023);
        Add("Bob Baker", 1, 380, year: 2024);
        Add("Cal Cole", 2, 350, year: 2024);

        var result = await SearchAsync(new() { Sort = StandingsSort.Points });

        result.Groups.Single().Rows.Select(r => r.TotalPoints).Should().Equal(380, 350, 300);
    }

    [Fact]
    public async Task MaxRank_KeepsWinners()
    {
        Add("Bob Baker", 1, 100);
        Add("Cal Cole", 2, 90);

        (await SearchAsync(new() { MaxRank = 1 })).Groups.Single().Rows.Should().ContainSingle();
    }

    public static TheoryData<StandingsSearchArgs, string> InvalidSearches => new()
    {
        { new() { Limit = 1000 }, "*limit*" },
        { new() { MaxRank = 0 }, "*max_rank*" },
        { new() { YearFrom = 2025, YearTo = 2024 }, "*year_from*" },
        { new() { AgeCategories = ["35-39"] }, "*age category*" },
        { new() { AgeCategories = ["30-39"], Division = StandingsDivision.Overall }, "*age_group*" }
    };

    [Theory]
    [MemberData(nameof(InvalidSearches))]
    public async Task InvalidSearch_ExplainsWhatToFix(StandingsSearchArgs args, string message)
    {
        var search = () => SearchAsync(args);

        await search.Should().ThrowAsync<ResultSearchException>().WithMessage(message);
    }
}
