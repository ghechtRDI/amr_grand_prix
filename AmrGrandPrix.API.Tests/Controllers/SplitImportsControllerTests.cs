using System.Security.Claims;
using AmrGrandPrix.API.Controllers;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services.LlmExtraction;
using AmrGrandPrix.API.Services.ResultsProcessing;
using AmrGrandPrix.API.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace AmrGrandPrix.API.Tests.Controllers;

public class SplitImportsControllerTests : IDisposable
{
    private readonly ApplicationDbContext _context;
    private readonly Mock<ILlmExtractionService> _llm = new();
    private readonly ExtractionJobs _jobs = new();
    private readonly SplitImportsController _controller;
    private readonly Race _adult;
    private readonly Race _junior;

    public SplitImportsControllerTests()
    {
        _context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"TestDb_{Guid.NewGuid()}").Options);
        var users = new Mock<UserManager<ApplicationUser>>(
            Mock.Of<IUserStore<ApplicationUser>>(), null!, null!, null!, null!, null!, null!, null!, null!);
        _controller = new SplitImportsController(_context, _llm.Object,
            new ResultsProcessingService(Mock.Of<ILogger<ResultsProcessingService>>()),
            new RunnerMatchingService(_context, Mock.Of<ILogger<RunnerMatchingService>>()),
            _jobs, users.Object, Mock.Of<ILogger<SplitImportsController>>())
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) } }
        };

        var adult = TestData.Variant("Mount Marathon", "Adult", isGrandPrixByDefault: true);
        var junior = TestData.AddVariant(adult.RaceSeries, "Junior");
        junior.DisplayOrder = 1;
        _adult = NewRace(adult, 2024);
        _junior = NewRace(junior, 2024);
        // The year is finalized: adding splits must work anyway
        _context.GrandPrixSeasons.Add(new GrandPrixSeason { Year = 2024, IsFinalized = true });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    private Race NewRace(RaceVariant variant, int year)
    {
        var race = new Race { RaceId = Guid.NewGuid(), RaceVariant = variant, Year = year, Date = new DateOnly(year, 7, 4), IsGrandPrixRace = variant.Name == "Adult" };
        _context.Races.Add(race);
        return race;
    }

    private UploadBatch AddBatch(Race race, string? text = null, UploadStatus status = UploadStatus.Saved, bool splitsOnly = false)
    {
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId, FileName = "2024.pdf", FileType = FileType.PDF,
            Status = status, ExtractedText = text, SplitsOnly = splitsOnly, RawLlmJson = "{}"
        };
        _context.UploadBatches.Add(batch);
        _context.SaveChanges();
        return batch;
    }

    private RaceResult AddResult(Race race, string first, string last, TimeSpan time, int place)
    {
        var result = new RaceResult
        {
            ResultId = Guid.NewGuid(), RaceId = race.RaceId, Time = time, Place = place, Gender = Gender.Female,
            Runner = new Runner { RunnerId = Guid.NewGuid(), FirstName = first, LastName = last, Gender = Gender.Female },
            UploadBatchId = Guid.NewGuid()
        };
        _context.RaceResults.Add(result);
        _context.SaveChanges();
        return result;
    }

    private static string? MessageOf(ActionResult? result)
    {
        var body = result.Should().BeOfType<BadRequestObjectResult>().Subject.Value!;
        return body.GetType().GetProperty("message")!.GetValue(body) as string;
    }

    [Fact]
    public async Task Start_WithoutFile_UsesTheTextKeptOnAnotherRacesBatch()
    {
        AddBatch(_adult, "old text");
        AddBatch(_adult, "text   with   columns");
        var junior = AddBatch(_junior);

        var response = await _controller.Start(junior.UploadBatchId, null, CancellationToken.None);

        var id = response.Result.Should().BeOfType<AcceptedResult>().Subject.Value.Should().BeOfType<UploadAcceptedResponse>().Subject.UploadBatchId;
        var batch = await _context.UploadBatches.SingleAsync(b => b.UploadBatchId == id);
        batch.Should().BeEquivalentTo(new
        {
            SplitsOnly = true, RaceId = (Guid?)_junior.RaceId, Status = UploadStatus.Extracting,
            ExtractedText = "text   with   columns", KnownVariants = new[] { "Adult", "Junior" }
        });
        _jobs.GetProgress(id).Should().NotBeNull();
    }

    [Fact]
    public async Task Start_WithNoStoredText_AsksForTheFileAndAcceptsIt()
    {
        var source = AddBatch(_adult);
        MessageOf((await _controller.Start(source.UploadBatchId, null, CancellationToken.None)).Result)
            .Should().Contain("Choose the original file");

        _llm.Setup(l => l.ExtractTextAsync(It.IsAny<Stream>(), "original.pdf")).ReturnsAsync("from the file");
        var file = new FormFile(new MemoryStream([1]), 0, 1, "file", "original.pdf");
        (await _controller.Start(source.UploadBatchId, file, CancellationToken.None)).Result.Should().BeOfType<AcceptedResult>();
        (await _context.UploadBatches.SingleAsync(b => b.SplitsOnly)).Should()
            .BeEquivalentTo(new { FileName = "original.pdf", ExtractedText = "from the file" });
    }

    [Fact]
    public async Task Start_ForAnUnsavedUpload_IsRejected()
    {
        var pending = AddBatch(_adult, "text", UploadStatus.Pending);
        (await _controller.Start(pending.UploadBatchId, null, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Preview_PairsRowsWithEachRacesResults_AndListsTheRest()
    {
        var ann = AddResult(_adult, "Ann", "Up", new(1, 3, 8), 1);
        AddResult(_adult, "Bea", "Blank", new(1, 7, 21), 2);
        var kid = AddResult(_junior, "Kid", "Quick", new(0, 30, 0), 1);
        var batch = AddBatch(_adult, status: UploadStatus.Pending, splitsOnly: true);
        ExtractedRow File(int place, string name, string time, params string?[] splits) =>
            new(place, name, 30, null, "F", time, "Finished", null, [.. splits]);
        List<ExtractedSplitColumn> columns = [new("Up", "elapsed")];
        _llm.Setup(l => l.RehydrateSections("{}", "2024.pdf")).Returns(
        [
            new("Women", "F", "Adult", [File(1, "Ann Up", "1:03:08", "45:00"), File(2, "Bea Blank", "1:07:21", (string?)null), File(3, "New Person", "1:09:00", "50:00")], columns),
            new("Girls", "F", "Junior", [File(1, "Kid Quick", "30:00", "20:00")], columns)
        ]);

        var result = await _controller.Preview(batch.UploadBatchId);

        var preview = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<SplitImportPreview>().Subject;
        preview.Races.Select(r => r.RaceId).Should().Equal(_adult.RaceId, _junior.RaceId);
        preview.Races[0].Rows.Should().ContainSingle("a row without splits has nothing to add").Which.ResultId.Should().Be(ann.ResultId);
        preview.Races[1].Rows.Should().ContainSingle().Which.ResultId.Should().Be(kid.ResultId);
        preview.Unmatched.Select(u => u.Name).Should().Equal("New Person");
    }

    [Fact]
    public async Task Save_AddsAndReplacesSplits_WithoutTouchingTheResult()
    {
        var ann = AddResult(_adult, "Ann", "Up", new(1, 3, 8), 1);
        var up = new RaceVariantSplit { RaceVariantSplitId = Guid.NewGuid(), RaceVariantId = _adult.RaceVariantId, Name = "Up" };
        _context.RaceVariantSplits.Add(up);
        _context.RaceResultSplits.Add(new RaceResultSplit { RaceResultSplitId = Guid.NewGuid(), ResultId = ann.ResultId, RaceVariantSplitId = up.RaceVariantSplitId, Time = new(0, 40, 0) });
        var batch = AddBatch(_adult, status: UploadStatus.Pending, splitsOnly: true);

        var result = await _controller.Save(batch.UploadBatchId, Request(_adult, ann, ("Top", "45:00"), ("Down", "18:08")));

        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeEquivalentTo(new { ResultsUpdated = 1 });
        (await _context.RaceResultSplits.Include(s => s.Split).ToListAsync()).Select(s => (s.Split.Name, s.Time))
            .Should().BeEquivalentTo([("Up", new TimeSpan(0, 45, 0)), ("Down", new TimeSpan(0, 18, 8))]);
        batch.Status.Should().Be(UploadStatus.Saved);
        (await _context.RaceResults.SingleAsync()).Should().BeEquivalentTo(new { Time = new TimeSpan(1, 3, 8), Place = 1 });

        MessageOf((await _controller.Save(batch.UploadBatchId, Request(_adult, ann, ("Top", "45:00")))).Result).Should().Contain("already");
    }

    [Fact]
    public async Task Save_ForAnotherYearsRaceOrResult_IsRejected()
    {
        var otherYear = NewRace(_adult.RaceVariant, 2023);
        var other = AddResult(otherYear, "Ann", "Up", new(1, 3, 8), 1);
        var batch = AddBatch(_adult, status: UploadStatus.Pending, splitsOnly: true);

        MessageOf((await _controller.Save(batch.UploadBatchId, Request(otherYear, other, ("Up", "45:00")))).Result).Should().Contain("isn't for that race");
        MessageOf((await _controller.Save(batch.UploadBatchId, Request(_adult, other, ("Up", "45:00")))).Result).Should().Contain("deleted");
        (await _context.RaceResultSplits.AnyAsync()).Should().BeFalse();
    }

    private static SaveSplitImportRequest Request(Race race, RaceResult result, params (string Label, string Time)[] splits) => new()
    {
        Races =
        [
            new()
            {
                RaceId = race.RaceId,
                SplitColumns = splits.Select(s => new SplitColumn
                {
                    Label = s.Label, Name = s.Label == "Top" ? "Up" : s.Label,
                    Kind = s.Label == "Down" ? SplitKind.Segment : SplitKind.Elapsed
                }).ToList(),
                Rows = [new() { ResultId = result.ResultId, Splits = splits.Select(s => new ResultRowSplit { Label = s.Label, TimeString = s.Time }).ToList() }]
            }
        ]
    };
}
