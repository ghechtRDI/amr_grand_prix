using AmrGrandPrix.API.Controllers;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Services.RaceStatistics;
using AmrGrandPrix.API.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace AmrGrandPrix.API.Tests.Controllers;

public class RaceSeriesControllerTests : IDisposable
{
    private readonly ApplicationDbContext _context;
    private readonly RaceSeriesController _controller;

    public RaceSeriesControllerTests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: $"TestDb_{Guid.NewGuid()}")
            .Options;
        _context = new ApplicationDbContext(options);
        _controller = new RaceSeriesController(
            _context, Mock.Of<IRaceStatisticsService>(), Mock.Of<ILogger<RaceSeriesController>>());
    }

    public void Dispose() => _context.Database.EnsureDeleted();

    private Race AddRace(RaceVariant variant, int year)
    {
        var race = new Race { RaceId = Guid.NewGuid(), RaceVariant = variant, Year = year, Date = new DateOnly(year, 5, 22) };
        _context.Races.Add(race);
        return race;
    }

    [Fact]
    public async Task Create_WithNoVariants_CreatesSingleStandardVariant()
    {
        var result = await _controller.Create(new CreateRaceSeriesRequest { Name = "Crazy Lazy", IsGrandPrix = true });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        var variant = await _context.RaceVariants.Include(v => v.RaceSeries).SingleAsync();
        variant.Name.Should().Be(RaceVariant.StandardName);
        variant.IsGrandPrixByDefault.Should().BeTrue();
        variant.RaceSeries.Name.Should().Be("Crazy Lazy");
    }

    [Fact]
    public async Task Create_DuplicateName_ReturnsBadRequest()
    {
        await _controller.Create(new CreateRaceSeriesRequest { Name = "Crazy Lazy" });

        var result = await _controller.Create(new CreateRaceSeriesRequest { Name = "Crazy Lazy" });

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task CreateVariant_NameMatchingExistingAlias_ReturnsBadRequest()
    {
        var dome = TestData.Variant("Knoya", "Dome");
        dome.Aliases = ["Original"];
        _context.RaceVariants.Add(dome);
        await _context.SaveChangesAsync();

        var result = await _controller.CreateVariant(dome.RaceSeriesId, new RaceVariantRequest { Name = "original" });

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task MergeVariant_MovesRacesAndKeepsSourceNameAsAlias()
    {
        var happyTrails = TestData.Variant("Knoya", "Happy Trails");
        var happyTrail = TestData.AddVariant(happyTrails.RaceSeries, "Happy Trail");
        AddRace(happyTrails, 2026);
        var race2025 = AddRace(happyTrail, 2025);
        await _context.SaveChangesAsync();

        var result = await _controller.MergeVariant(happyTrail.RaceVariantId, happyTrails.RaceVariantId);

        result.Should().BeOfType<OkObjectResult>();
        (await _context.Races.FindAsync(race2025.RaceId))!.RaceVariantId.Should().Be(happyTrails.RaceVariantId);
        (await _context.RaceVariants.AnyAsync(v => v.RaceVariantId == happyTrail.RaceVariantId)).Should().BeFalse();
        happyTrails.Aliases.Should().Contain("Happy Trail");
    }

    [Fact]
    public async Task MergeVariant_KeepsSplitTimes_FoldingSplitsBothCoursesHave()
    {
        var target = TestData.Variant("Mount Marathon", "Adult");
        var source = TestData.AddVariant(target.RaceSeries, "Adults");
        AddRace(target, 2025);
        var race = AddRace(source, 2026);
        static RaceVariantSplit Split(RaceVariant variant, string name, SplitKind kind)
        {
            var split = new RaceVariantSplit { RaceVariantSplitId = Guid.NewGuid(), Name = name, Kind = kind };
            variant.Splits.Add(split);
            return split;
        }
        var up = Split(target, "Up", SplitKind.Elapsed);
        up.Aliases = ["Top Time"];
        Split(target, "Down", SplitKind.Elapsed);
        var top = Split(source, "Top Time", SplitKind.Elapsed);
        var down = Split(source, "Down", SplitKind.Segment); // same name, but a different kind of time
        _context.RaceResults.Add(new RaceResult
        {
            ResultId = Guid.NewGuid(), Race = race, Gender = Gender.Male,
            Runner = new Runner { RunnerId = Guid.NewGuid(), FirstName = "A", LastName = "B" },
            UploadBatch = new UploadBatch { UploadBatchId = Guid.NewGuid(), Race = race, FileName = "f.pdf" },
            Splits =
            [
                new() { RaceResultSplitId = Guid.NewGuid(), Split = top, Time = TimeSpan.FromMinutes(31) },
                new() { RaceResultSplitId = Guid.NewGuid(), Split = down, Time = TimeSpan.FromMinutes(11) }
            ]
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await _controller.MergeVariant(source.RaceVariantId, target.RaceVariantId);

        result.Should().BeOfType<OkObjectResult>();
        _context.ChangeTracker.Clear();
        (await _context.RaceVariantSplits.ToListAsync()).Should().HaveCount(3)
            .And.OnlyContain(s => s.RaceVariantId == target.RaceVariantId);
        (await _context.RaceResultSplits.Select(s => new { s.RaceVariantSplitId, s.Time.TotalMinutes }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new { up.RaceVariantSplitId, TotalMinutes = 31.0 }, new { down.RaceVariantSplitId, TotalMinutes = 11.0 }
            });
    }

    [Fact]
    public async Task MergeVariant_BothHaveRaceInSameYear_ReturnsBadRequestAndChangesNothing()
    {
        var dome = TestData.Variant("Knoya", "Dome");
        var original = TestData.AddVariant(dome.RaceSeries, "Original");
        AddRace(dome, 2025);
        var originalRace = AddRace(original, 2025);
        await _context.SaveChangesAsync();

        var result = await _controller.MergeVariant(original.RaceVariantId, dome.RaceVariantId);

        result.Should().BeOfType<BadRequestObjectResult>();
        (await _context.Races.FindAsync(originalRace.RaceId))!.RaceVariantId.Should().Be(original.RaceVariantId);
    }

    [Fact]
    public async Task Merge_FoldsSameNamedVariantsAndMovesTheRest()
    {
        var target = TestData.Variant("Blueberry Rampage", "Full Mountain");
        var source = TestData.Variant("Blueberry Rampage - Junior", "Junior Blueberry Knoll");
        var sourceFullMountain = TestData.AddVariant(source.RaceSeries, "Full Mountain");
        AddRace(target, 2026);
        var juniorRace = AddRace(source, 2026);
        var oldFullMountainRace = AddRace(sourceFullMountain, 2025);
        await _context.SaveChangesAsync();

        var result = await _controller.Merge(target.RaceSeriesId,
            new MergeRaceSeriesRequest { SourceSeriesIds = [source.RaceSeriesId] });

        result.Should().BeOfType<OkObjectResult>();
        (await _context.RaceSeries.CountAsync()).Should().Be(1);
        var variants = await _context.RaceVariants.ToListAsync();
        variants.Select(v => v.Name).Should().BeEquivalentTo("Full Mountain", "Junior Blueberry Knoll");
        variants.Should().OnlyContain(v => v.RaceSeriesId == target.RaceSeriesId);
        (await _context.Races.FindAsync(oldFullMountainRace.RaceId))!.RaceVariantId.Should().Be(target.RaceVariantId);
        (await _context.Races.FindAsync(juniorRace.RaceId))!.RaceVariantId.Should().Be(source.RaceVariantId);
    }
}
