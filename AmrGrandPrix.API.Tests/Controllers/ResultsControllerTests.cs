using AmrGrandPrix.API.Controllers;
using AmrGrandPrix.API.Common;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Tests.Infrastructure;
using AmrGrandPrix.API.Models.DTOs;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services.GrandPrix;
using AmrGrandPrix.API.Services.LlmExtraction;
using AmrGrandPrix.API.Services.ResultsProcessing;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Moq;
using System.Security.Claims;

namespace AmrGrandPrix.API.Tests.Controllers;

public class ResultsControllerTests : IDisposable
{
    private readonly ApplicationDbContext _context;
    private readonly ResultsController _controller;
    private readonly IGrandPrixCalculationService _grandPrixService;
    private readonly ExtractionJobs _extractionJobs = new();

    public ResultsControllerTests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: $"TestDb_{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        _context = new ApplicationDbContext(options);

        var userStore = new Mock<IUserStore<ApplicationUser>>();
        var userManager = new Mock<UserManager<ApplicationUser>>(
            userStore.Object, null!, null!, null!, null!, null!, null!, null!, null!);
        userManager.Setup(m => m.GetUserAsync(It.IsAny<ClaimsPrincipal>()))
            .ReturnsAsync((ApplicationUser?)null);

        _grandPrixService = new GrandPrixCalculationService(
            _context, Mock.Of<ILogger<GrandPrixCalculationService>>());

        _controller = new ResultsController(
            _context,
            Mock.Of<ILlmExtractionService>(),
            new ResultsProcessingService(Mock.Of<ILogger<ResultsProcessingService>>()),
            Mock.Of<IRunnerMatchingService>(),
            _grandPrixService,
            _extractionJobs,
            userManager.Object,
            Mock.Of<ILogger<ResultsController>>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) }
            }
        };
    }

    public void Dispose()
    {
        _context.Database.EnsureDeleted();
        _context.Dispose();
    }

    [Fact]
    public async Task SaveResults_ForGrandPrixRace_ShouldAutomaticallyCalculatePointsAndStandings()
    {
        // Arrange
        var race = new Race
        {
            RaceId = Guid.NewGuid(),
            RaceVariant = TestData.Variant("Test GP Race"),
            IsGrandPrixRace = true,
            Date = new DateOnly(2026, 6, 1),
            Year = 2026
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceId = race.RaceId,
            FileName = "test.csv",
            FileType = FileType.CSV,
            Status = UploadStatus.Pending
        };
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var request = new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "Alice Runner", Age = 30, Gender = Gender.Female, Place = 1,
                        TimeString = "20:00", Status = ResultStatus.Finished },
                new() { Name = "Bob Runner", Age = 35, Gender = Gender.Male, Place = 2,
                        TimeString = "22:00", Status = ResultStatus.Finished }
            }
        };

        // Act
        var result = await _controller.SaveResults(request);

        // Assert
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<SaveResultsResponse>().Subject;
        response.Success.Should().BeTrue();
        response.ResultsSaved.Should().Be(2);

        var points = await _context.GrandPrixPoints.Where(p => p.RaceId == race.RaceId).ToListAsync();
        points.Should().NotBeEmpty("saving results for a Grand Prix race should automatically compute GP points");

        var standings = await _context.GrandPrixStandings.Where(s => s.Year == race.Year).ToListAsync();
        standings.Should().NotBeEmpty("saving results for a Grand Prix race should automatically update standings");
    }

    [Fact]
    public async Task SaveResults_ForNonGrandPrixRace_ShouldNotCalculatePointsOrStandings()
    {
        // Arrange
        var race = new Race
        {
            RaceId = Guid.NewGuid(),
            RaceVariant = TestData.Variant("Fun Run"),
            IsGrandPrixRace = false,
            Date = new DateOnly(2026, 6, 1),
            Year = 2026
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceId = race.RaceId,
            FileName = "test.csv",
            FileType = FileType.CSV,
            Status = UploadStatus.Pending
        };
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var request = new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "Alice Runner", Age = 30, Gender = Gender.Female, Place = 1,
                        TimeString = "20:00", Status = ResultStatus.Finished }
            }
        };

        // Act
        var result = await _controller.SaveResults(request);

        // Assert
        result.Result.Should().BeOfType<OkObjectResult>();

        var points = await _context.GrandPrixPoints.Where(p => p.RaceId == race.RaceId).ToListAsync();
        points.Should().BeEmpty();

        var standings = await _context.GrandPrixStandings.Where(s => s.Year == race.Year).ToListAsync();
        standings.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveResults_NewRunner_EstimatesBirthYearFromRaceDate_NotUploadTime()
    {
        // Arrange — a race that happened years ago; the estimate should be anchored to the race
        // date, not to whatever day the file happens to get uploaded.
        var race = new Race
        {
            RaceId = Guid.NewGuid(),
            RaceVariant = TestData.Variant("Old Race"),
            IsGrandPrixRace = false,
            Date = new DateOnly(2020, 6, 1),
            Year = 2020
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceId = race.RaceId,
            FileName = "test.csv",
            FileType = FileType.CSV,
            Status = UploadStatus.Pending
        };
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var request = new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "New Runner", Age = 30, Gender = Gender.Female, Place = 1,
                        TimeString = "20:00", Status = ResultStatus.Finished }
            }
        };

        // Act
        await _controller.SaveResults(request);

        // Assert
        var runner = await _context.Runners.SingleAsync(r => r.FirstName == "New" && r.LastName == "Runner");
        // 30 on 2020-06-01 (the race date, not DateTime.UtcNow): born 1989-06-02 .. 1990-06-01
        runner.EstimatedBirthRange.Should().Be(new BirthDateRange(new DateOnly(1989, 6, 2), new DateOnly(1990, 6, 1)));
        runner.EstimatedBirthYear.Should().Be(1989); // middle of the range
        runner.DateOfBirth.Should().BeNull();
    }

    [Fact]
    public async Task SaveResults_UpdateRunnerAge_SetsEstimatedBirthYearFromRaceDate()
    {
        // Arrange
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Existing",
            LastName = "Runner",
            Gender = Gender.Male,
            EstimatedBirthRange = TestData.BornIn(1980)
        };
        var race = new Race
        {
            RaceId = Guid.NewGuid(),
            RaceVariant = TestData.Variant("Race"),
            IsGrandPrixRace = false,
            Date = new DateOnly(2020, 6, 1),
            Year = 2020
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceId = race.RaceId,
            FileName = "test.csv",
            FileType = FileType.CSV,
            Status = UploadStatus.Pending
        };
        _context.Runners.Add(runner);
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var request = new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "Existing Runner", Age = 45, Gender = Gender.Male, Place = 1,
                        TimeString = "20:00", Status = ResultStatus.Finished,
                        MatchedRunnerId = runner.RunnerId, UpdateRunnerAge = true }
            }
        };

        // Act
        await _controller.SaveResults(request);

        // Assert
        var updated = await _context.Runners.SingleAsync(r => r.RunnerId == runner.RunnerId);
        // Replaced (not intersected - 1980 contradicts it) with 45 on 2020-06-01
        updated.EstimatedBirthRange.Should().Be(new BirthDateRange(new DateOnly(1974, 6, 2), new DateOnly(1975, 6, 1)));
        updated.DateOfBirth.Should().BeNull();
    }

    // Every case saves a result on 2020-06-01 for a runner whose range starts as
    // [existingEarliest, existingLatest]. An age of 45 there means born 1974-06-02 .. 1975-06-01.
    [Theory]
    // no age on file - the result's window is recorded even without the flag
    [InlineData(null, null, 45, null, false, "1974-06-02", "1975-06-01")]
    // overlapping estimate - intersected (narrowed)
    [InlineData("1975-01-01", "1975-12-31", 45, null, false, "1975-01-01", "1975-06-01")]
    // contradicting estimate, admin didn't opt to update - left alone
    [InlineData("1980-01-01", "1980-12-31", 45, null, false, "1980-01-01", "1980-12-31")]
    // contradicting estimate, admin ticked "Update estimated age" - replaced
    [InlineData("1980-01-01", "1980-12-31", 45, null, true, "1974-06-02", "1975-06-01")]
    // category-only row (40-49) narrows an unknown runner to a decade
    [InlineData(null, null, null, "40-49", false, "1970-06-02", "1980-06-01")]
    // category-only row narrows an existing estimate it overlaps
    [InlineData("1979-07-01", "1980-08-31", null, "40-49", false, "1979-07-01", "1980-06-01")]
    public async Task SaveResults_MatchedRunner_FoldsResultIntoEstimatedBirthRange(
        string? existingEarliest, string? existingLatest, int? age, string? ageCategory, bool updateRunnerAge,
        string expectedEarliest, string expectedLatest)
    {
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(), FirstName = "Existing", LastName = "Runner",
            Gender = Gender.Male,
            EstimatedDobEarliest = existingEarliest is null ? null : DateOnly.Parse(existingEarliest),
            EstimatedDobLatest = existingLatest is null ? null : DateOnly.Parse(existingLatest)
        };
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("Race"),
            Date = new DateOnly(2020, 6, 1), Year = 2020
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId,
            FileName = "test.csv", FileType = FileType.CSV, Status = UploadStatus.Pending
        };
        _context.Runners.Add(runner);
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "Existing Runner", Age = age, AgeCategory = ageCategory, Gender = Gender.Male, Place = 1,
                        TimeString = "20:00", Status = ResultStatus.Finished,
                        MatchedRunnerId = runner.RunnerId, UpdateRunnerAge = updateRunnerAge }
            }
        });

        var updated = await _context.Runners.SingleAsync(r => r.RunnerId == runner.RunnerId);
        updated.EstimatedBirthRange.Should().Be(
            new BirthDateRange(DateOnly.Parse(expectedEarliest), DateOnly.Parse(expectedLatest)));
    }

    // A row listing no age or category, saved on 2020-06-01, takes the matched runner's age.
    [Theory]
    // verified DOB - exact age
    [InlineData("1975-03-01", null, null, 45, "40-49")]
    // narrow estimate (one reported age of 45) - its age
    [InlineData(null, "1974-06-02", "1975-06-01", 45, "40-49")]
    // category-only estimate inside one category - just the category
    [InlineData(null, "1970-06-02", "1980-06-01", null, "40-49")]
    // wide estimate spanning two categories (40-54) - nothing
    [InlineData(null, "1965-06-02", "1980-06-01", null, null)]
    // only the oldest they could be is known (17 or younger, no lower bound) - nothing
    [InlineData(null, "2002-06-02", null, null, null)]
    // open-ended oldest category ("90+": at least 90) - that category
    [InlineData(null, null, "1930-06-01", null, "90+")]
    // age unknown - nothing
    [InlineData(null, null, null, null, null)]
    public async Task SaveResults_RowWithoutAge_UsesMatchedRunnersAge(
        string? dateOfBirth, string? earliest, string? latest, int? expectedAge, string? expectedCategory)
    {
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(), FirstName = "Existing", LastName = "Runner", Gender = Gender.Male,
            DateOfBirth = dateOfBirth is null ? null : DateOnly.Parse(dateOfBirth),
            EstimatedDobEarliest = earliest is null ? null : DateOnly.Parse(earliest),
            EstimatedDobLatest = latest is null ? null : DateOnly.Parse(latest)
        };
        var rangeBefore = runner.EstimatedBirthRange;
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("Race"),
            Date = new DateOnly(2020, 6, 1), Year = 2020
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId,
            FileName = "test.csv", FileType = FileType.CSV, Status = UploadStatus.Pending
        };
        _context.Runners.Add(runner);
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "Existing Runner", Gender = Gender.Male, Place = 1, TimeString = "20:00",
                        Status = ResultStatus.Finished, MatchedRunnerId = runner.RunnerId }
            }
        });

        var result = await _context.RaceResults.SingleAsync();
        result.Age.Should().Be(expectedAge);
        result.AgeCategory.Should().Be(expectedCategory);
        result.IsAgeInferred.Should().Be(expectedCategory != null);
        // The inferred age is never fed back into the runner's estimate
        (await _context.Runners.SingleAsync()).EstimatedBirthRange.Should().Be(rangeBefore);
    }

    [Fact]
    public async Task SaveResults_RowWithoutAge_NewRunner_SavedWithoutAgeAndNoAgeDivisionPoints()
    {
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("GP Race"), IsGrandPrixRace = true,
            Date = new DateOnly(2020, 6, 1), Year = 2020
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId,
            FileName = "test.csv", FileType = FileType.CSV, Status = UploadStatus.Pending
        };
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var response = await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "New Runner", Gender = Gender.Female, Place = 1, TimeString = "20:00",
                        Status = ResultStatus.Finished }
            }
        });

        response.Result.Should().BeOfType<OkObjectResult>();
        var result = await _context.RaceResults.SingleAsync();
        result.Age.Should().BeNull();
        result.AgeCategory.Should().BeNull();
        result.IsAgeInferred.Should().BeFalse();
        (await _context.Runners.SingleAsync()).EstimatedBirthRange.IsUnknown.Should().BeTrue();
        var points = await _context.GrandPrixPoints.ToListAsync();
        points.Should().ContainSingle().Which.AgeCategory.Should().BeNull(); // Open points only
    }

    [Theory]
    [InlineData("Bob  Smith", new[] { "Bob Smith" })]          // new spelling - saved, whitespace cleaned
    [InlineData("ROBERT SMITH", new string[0])]                 // legal name, different case - nothing added
    [InlineData("rob smith", new string[0])]                    // already an alternate name - not duplicated
    [InlineData("Bobby Smith", new string[0])]                  // preferred name + last name - already known
    public async Task SaveResults_MatchedRunner_SavesUnknownUploadedNameAsAlternate(string uploadedName, string[] expectedAdded)
    {
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(), FirstName = "Robert", LastName = "Smith",
            PreferredName = "Bobby", AlternateNames = new List<string> { "Rob Smith" },
            Gender = Gender.Male, EstimatedBirthRange = TestData.BornIn(1975)
        };
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("Race"),
            Date = new DateOnly(2020, 6, 1), Year = 2020
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId,
            FileName = "test.csv", FileType = FileType.CSV, Status = UploadStatus.Pending
        };
        _context.Runners.Add(runner);
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = uploadedName, Age = 45, Gender = Gender.Male, Place = 1,
                        TimeString = "20:00", Status = ResultStatus.Finished,
                        MatchedRunnerId = runner.RunnerId }
            }
        });

        var updated = await _context.Runners.SingleAsync(r => r.RunnerId == runner.RunnerId);
        updated.AlternateNames.Should().Equal(new[] { "Rob Smith" }.Concat(expectedAdded));
        updated.FirstName.Should().Be("Robert");
        updated.LastName.Should().Be("Smith");
    }

    [Fact]
    public async Task SaveReviewDraft_PendingBatch_IsReturnedOnResumeAndClearedOnSave()
    {
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("Race"),
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId, FileName = "r.pdf",
            Status = UploadStatus.Pending, RawLlmJson = "{\"sections\":[]}"
        };
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var llm = new Mock<ILlmExtractionService>();
        llm.Setup(l => l.RehydrateSections(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<ExtractedSection>());
        var controller = ControllerWithLlm(llm);

        var draft = System.Text.Json.JsonDocument.Parse("{\"version\":1,\"rows\":[{\"name\":\"Edited Name\"}]}").RootElement;
        var saved = await controller.SaveReviewDraft(batch.UploadBatchId, draft);
        saved.Result.Should().BeOfType<OkObjectResult>();

        var resumed = (await controller.ResumeBatch(batch.UploadBatchId)).Result
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ResumeBatchResponse>().Subject;
        resumed.ReviewDraft.Should().NotBeNull();
        resumed.ReviewDraft!.Value.GetProperty("rows")[0].GetProperty("name").GetString().Should().Be("Edited Name");
        resumed.ReviewDraftSavedAt.Should().NotBeNull();

        await controller.SaveResults(new SaveResultsRequest { UploadBatchId = batch.UploadBatchId, RaceId = race.RaceId });
        var after = await _context.UploadBatches.SingleAsync(b => b.UploadBatchId == batch.UploadBatchId);
        after.Status.Should().Be(UploadStatus.Saved);
        after.ReviewDraftJson.Should().BeNull();
    }

    [Fact]
    public async Task SaveReviewDraft_BatchNotPending_ReturnsBadRequest()
    {
        var batch = new UploadBatch { UploadBatchId = Guid.NewGuid(), FileName = "r.pdf", Status = UploadStatus.Saved };
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var draft = System.Text.Json.JsonDocument.Parse("{}").RootElement;
        var result = await _controller.SaveReviewDraft(batch.UploadBatchId, draft);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        (await _context.UploadBatches.SingleAsync()).ReviewDraftJson.Should().BeNull();
    }

    [Fact]
    public async Task SaveResults_UpdateRunnerAge_NeverOverwritesVerifiedDateOfBirth()
    {
        // Arrange — a runner with a verified profile DOB; the admin's "update stored age"
        // correction during results review must never silently overwrite it.
        var verifiedDob = new DateOnly(1975, 1, 1);
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Verified",
            LastName = "Runner",
            Gender = Gender.Male,
            DateOfBirth = verifiedDob
        };
        var race = new Race
        {
            RaceId = Guid.NewGuid(),
            RaceVariant = TestData.Variant("Race"),
            IsGrandPrixRace = false,
            Date = new DateOnly(2020, 6, 1),
            Year = 2020
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceId = race.RaceId,
            FileName = "test.csv",
            FileType = FileType.CSV,
            Status = UploadStatus.Pending
        };
        _context.Runners.Add(runner);
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var request = new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "Verified Runner", Age = 45, Gender = Gender.Male, Place = 1,
                        TimeString = "20:00", Status = ResultStatus.Finished,
                        MatchedRunnerId = runner.RunnerId, UpdateRunnerAge = true }
            }
        };

        // Act
        await _controller.SaveResults(request);

        // Assert
        var updated = await _context.Runners.SingleAsync(r => r.RunnerId == runner.RunnerId);
        updated.DateOfBirth.Should().Be(verifiedDob);
        // The estimated range still records what results say, but the verified DOB wins.
        AgeCalculator.GetRunnerAge(updated, race.Date).Should().Be(45);
        AgeCalculator.IsAgeEstimated(updated).Should().BeFalse();
    }

    [Fact]
    public async Task SaveResults_MissingGender_IsSurfacedInSkippedResults()
    {
        // Arrange
        var race = new Race
        {
            RaceId = Guid.NewGuid(),
            RaceVariant = TestData.Variant("Race"),
            IsGrandPrixRace = false,
            Date = new DateOnly(2026, 6, 1),
            Year = 2026
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceId = race.RaceId,
            FileName = "test.csv",
            FileType = FileType.CSV,
            Status = UploadStatus.Pending
        };
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var request = new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { RowNumber = 1, Name = "No Gender Runner", Age = 30, Gender = null, Place = 1,
                        TimeString = "20:00", Status = ResultStatus.Finished },
                new() { RowNumber = 2, Name = "Alice Runner", Age = 30, Gender = Gender.Female, Place = 2,
                        TimeString = "21:00", Status = ResultStatus.Finished }
            }
        };

        // Act
        var result = await _controller.SaveResults(request);

        // Assert
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<SaveResultsResponse>().Subject;
        response.ResultsSaved.Should().Be(1);
        response.SkippedResults.Should().ContainSingle();
        response.SkippedResults[0].RowNumber.Should().Be(1);
        response.SkippedResults[0].Name.Should().Be("No Gender Runner");
        response.SkippedResults[0].Reason.Should().Be("Missing gender");
    }

    [Fact]
    public async Task SaveResults_WithSourceUploadBatchId_ClonesNewBatchForDifferentRace()
    {
        // Arrange: a course-variant group split out of the original upload, routed to a
        // different (non-GP) race, saved without a pre-existing UploadBatchId.
        var primaryRace = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("Knoya Open"), IsGrandPrixRace = true,
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        var juniorRace = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("Knoya Junior"), IsGrandPrixRace = false,
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        var sourceBatch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceId = primaryRace.RaceId,
            FileName = "knoya.pdf",
            FileType = FileType.PDF,
            Status = UploadStatus.Saved,
            RawLlmJson = "{\"sections\":[]}",
            LlmModel = "claude-test",
            LlmInputTokens = 100,
            LlmOutputTokens = 50
        };
        _context.Races.AddRange(primaryRace, juniorRace);
        _context.UploadBatches.Add(sourceBatch);
        await _context.SaveChangesAsync();

        var request = new SaveResultsRequest
        {
            UploadBatchId = null,
            SourceUploadBatchId = sourceBatch.UploadBatchId,
            RaceId = juniorRace.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "Junior Runner", Age = 12, Gender = Gender.Male, Place = 1,
                        TimeString = "10:00", Status = ResultStatus.Finished }
            }
        };

        // Act
        var result = await _controller.SaveResults(request);

        // Assert
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<SaveResultsResponse>().Subject;
        response.Success.Should().BeTrue();
        response.ResultsSaved.Should().Be(1);

        var savedResult = await _context.RaceResults.SingleAsync(r => r.RaceId == juniorRace.RaceId);
        var clonedBatch = await _context.UploadBatches.SingleAsync(b => b.UploadBatchId == savedResult.UploadBatchId);

        clonedBatch.UploadBatchId.Should().NotBe(sourceBatch.UploadBatchId);
        clonedBatch.RaceId.Should().Be(juniorRace.RaceId);
        clonedBatch.Status.Should().Be(UploadStatus.Saved);
        clonedBatch.FileName.Should().Be(sourceBatch.FileName);
        clonedBatch.RawLlmJson.Should().Be(sourceBatch.RawLlmJson);
        clonedBatch.LlmModel.Should().Be(sourceBatch.LlmModel);
        clonedBatch.LlmInputTokens.Should().Be(sourceBatch.LlmInputTokens);
        clonedBatch.LlmOutputTokens.Should().Be(sourceBatch.LlmOutputTokens);

        // The junior race isn't GP-eligible, so no points should be created for it
        var points = await _context.GrandPrixPoints.Where(p => p.RaceId == juniorRace.RaceId).ToListAsync();
        points.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveResults_PrimaryBatchSavedToDifferentRace_RepointsBatch()
    {
        // The batch was uploaded against the Step 1 race, but review routed its rows to
        // another variant's race (e.g. Bird Ridge's Jack's Run).
        var hillClimb = TestData.Variant("Bird Ridge", "Hill Climb");
        var jacksRun = TestData.AddVariant(hillClimb.RaceSeries, "Jack's Run");
        var step1Race = new Race { RaceId = Guid.NewGuid(), RaceVariant = hillClimb, Date = new DateOnly(2025, 6, 15), Year = 2025 };
        var otherRace = new Race { RaceId = Guid.NewGuid(), RaceVariant = jacksRun, Date = new DateOnly(2025, 6, 15), Year = 2025 };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = step1Race.RaceId, FileName = "bird.pdf",
            FileType = FileType.PDF, Status = UploadStatus.Pending
        };
        _context.Races.AddRange(step1Race, otherRace);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var result = await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = otherRace.RaceId,
            Results = [new() { Name = "Kid Runner", Age = 10, Gender = Gender.Female, Place = 1, TimeString = "25:00", Status = ResultStatus.Finished }]
        });

        result.Result.Should().BeOfType<OkObjectResult>();
        (await _context.UploadBatches.FindAsync(batch.UploadBatchId))!.RaceId.Should().Be(otherRace.RaceId);
    }

    [Fact]
    public async Task SaveResults_WithNeitherBatchId_ReturnsBadRequest()
    {
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("Race"), IsGrandPrixRace = false,
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        _context.Races.Add(race);
        await _context.SaveChangesAsync();

        var request = new SaveResultsRequest
        {
            UploadBatchId = null,
            SourceUploadBatchId = null,
            RaceId = race.RaceId,
            Results = new List<ResultRow>()
        };

        var result = await _controller.SaveResults(request);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task UpdateRaceResult_ShouldUpdateFieldsAndRecalculatePoints()
    {
        // Arrange
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("GP Race"), IsGrandPrixRace = true,
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        var runner = new Runner { RunnerId = Guid.NewGuid(), FirstName = "Alice", LastName = "Runner", Gender = Gender.Female };
        var raceResult = new RaceResult
        {
            ResultId = Guid.NewGuid(), RaceId = race.RaceId, RunnerId = runner.RunnerId,
            Place = 1, Time = TimeSpan.FromMinutes(30), Age = 30, Gender = Gender.Female,
            Status = ResultStatus.Finished, UploadBatchId = Guid.NewGuid(), UploadedBy = "system"
        };
        _context.Races.Add(race);
        _context.Runners.Add(runner);
        _context.RaceResults.Add(raceResult);
        await _context.SaveChangesAsync();

        var request = new UpdateRaceResultRequest
        {
            Place = 2,
            TimeString = "31:00",
            Age = 31,
            Gender = Gender.Female,
            Status = ResultStatus.Finished,
            Notes = "Corrected time"
        };

        // Act
        var result = await _controller.UpdateRaceResult(raceResult.ResultId, request);

        // Assert
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var dto = ok.Value.Should().BeOfType<RaceResultDto>().Subject;
        dto.Place.Should().Be(2);
        dto.Age.Should().Be(31);
        dto.Notes.Should().Be("Corrected time");
        dto.Time.Should().Be(new TimeSpan(0, 31, 0));

        var points = await _context.GrandPrixPoints.Where(p => p.RaceId == race.RaceId).ToListAsync();
        points.Should().NotBeEmpty("editing a result on a Grand Prix race should recalculate GP points");
    }

    [Theory]
    [InlineData(45, true)]   // age resaved unchanged (e.g. only the time was fixed) - still inferred
    [InlineData(46, false)]  // admin entered a different age - no longer inferred
    [InlineData(null, false)] // admin cleared it
    public async Task UpdateRaceResult_ClearsInferredAgeFlagOnlyWhenAgeChanges(int? newAge, bool expectedInferred)
    {
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("Race"),
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        var runner = new Runner { RunnerId = Guid.NewGuid(), FirstName = "Alice", LastName = "Runner", Gender = Gender.Female };
        var raceResult = new RaceResult
        {
            ResultId = Guid.NewGuid(), RaceId = race.RaceId, RunnerId = runner.RunnerId,
            Place = 1, Time = TimeSpan.FromMinutes(30), Age = 45, AgeCategory = "40-49", IsAgeInferred = true,
            Gender = Gender.Female, Status = ResultStatus.Finished, UploadBatchId = Guid.NewGuid(), UploadedBy = "system"
        };
        _context.Races.Add(race);
        _context.Runners.Add(runner);
        _context.RaceResults.Add(raceResult);
        await _context.SaveChangesAsync();

        var response = await _controller.UpdateRaceResult(raceResult.ResultId, new UpdateRaceResultRequest
        {
            Place = 1, TimeString = "29:00", Age = newAge, Gender = Gender.Female, Status = ResultStatus.Finished
        });

        var dto = response.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<RaceResultDto>().Subject;
        dto.IsAgeInferred.Should().Be(expectedInferred);
        (await _context.RaceResults.SingleAsync()).IsAgeInferred.Should().Be(expectedInferred);
    }

    private async Task<(Race Race, UploadBatch Batch)> SeedGrandPrixRaceWithPendingBatchAsync()
    {
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("GP Race"), IsGrandPrixRace = true,
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId, FileName = "test.csv",
            FileType = FileType.CSV, Status = UploadStatus.Pending
        };
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();
        return (race, batch);
    }

    private static ResultRow Row(string name, Gender gender, int place, string time, bool courseRecord = false) =>
        new() { Name = name, Age = 30, Gender = gender, Place = place, TimeString = time,
                Status = ResultStatus.Finished, IsCourseRecord = courseRecord };

    private static ResultRow WithSplits(ResultRow row, params (string Label, string? Time)[] splits)
    {
        row.Splits = splits.Select(s => new ResultRowSplit { Label = s.Label, TimeString = s.Time }).ToList();
        return row;
    }

    private Task<List<RaceVariantSplit>> CourseSplitsAsync(Race race) =>
        _context.RaceVariantSplits.Where(s => s.RaceVariantId == race.RaceVariantId).OrderBy(s => s.DisplayOrder).ToListAsync();

    [Fact]
    public async Task SaveResults_WithSplits_SavesTimesAndReusesTheCoursesSplits()
    {
        var (race, batch) = await SeedGrandPrixRaceWithPendingBatchAsync();
        _context.RaceVariantSplits.AddRange(
            new RaceVariantSplit { RaceVariantSplitId = Guid.NewGuid(), RaceVariantId = race.RaceVariantId, Name = "Up", Kind = SplitKind.Elapsed, DisplayOrder = 0 },
            new RaceVariantSplit { RaceVariantSplitId = Guid.NewGuid(), RaceVariantId = race.RaceVariantId, Name = "Down", Kind = SplitKind.Segment, DisplayOrder = 1 });
        await _context.SaveChangesAsync();
        var dnf = Row("Dee Enneff", Gender.Female, 0, "");
        dnf.Status = ResultStatus.DNF;

        var result = await _controller.SaveResults(new SaveResultsRequest
        {
            RaceId = race.RaceId,
            UploadBatchId = batch.UploadBatchId,
            Results =
            [
                WithSplits(Row("Ann Up", Gender.Female, 1, "0:43:08"), ("Mid Mt.", "17:22"), ("Top Time", "31:31"), ("Down", "11:38"), ("Ignored", "1:00")),
                WithSplits(Row("Bea Blank", Gender.Female, 2, "0:47:21"), ("Mid Mt.", null), ("Top Time", "35:32"), ("Down", "11:49")),
                WithSplits(dnf, ("Mid Mt.", "20:00"), ("Top Time", null), ("Down", null)),
                Row("No Splits", Gender.Male, 3, "0:50:00")
            ],
            SplitColumns =
            [
                new() { Label = "Mid Mt.", Name = "Mid-mountain", Kind = SplitKind.Elapsed },
                new() { Label = "Top Time", Name = "Up", Kind = SplitKind.Elapsed },
                new() { Label = "Down", Name = "Down", Kind = SplitKind.Segment },
                new() { Label = "Nobody Timed", Name = "Nobody Timed", Kind = SplitKind.Elapsed }
            ]
        });

        var response = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<SaveResultsResponse>().Subject;
        response.ResultsWithSplits.Should().Be(3);

        var courseSplits = await CourseSplitsAsync(race);
        courseSplits.Select(s => s.Name).Should().Equal("Mid-mountain", "Up", "Down");
        courseSplits.Select(s => string.Join(",", s.Aliases)).Should().Equal("Mid Mt.", "Top Time", "");

        var saved = (await _context.RaceResultSplits.Include(s => s.Split).Include(s => s.Result.Runner).ToListAsync())
            .Select(s => (s.Result.Runner.FirstName, s.Split.Name, s.Time));
        saved.Should().BeEquivalentTo(new[]
        {
            ("Ann", "Mid-mountain", new TimeSpan(0, 17, 22)), ("Ann", "Up", new TimeSpan(0, 31, 31)), ("Ann", "Down", new TimeSpan(0, 11, 38)),
            ("Bea", "Up", new TimeSpan(0, 35, 32)), ("Bea", "Down", new TimeSpan(0, 11, 49)),
            ("Dee", "Mid-mountain", new TimeSpan(0, 20, 0))
        });

        var listed = (await _controller.GetRaceResults(race.RaceId)).Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<List<RaceResultDto>>().Subject;
        listed.Single(r => r.RunnerName == "Ann Up").Splits.Select(x => (x.Name, x.Kind)).Should().Equal(
            ("Mid-mountain", SplitKind.Elapsed), ("Up", SplitKind.Elapsed), ("Down", SplitKind.Segment));
        listed.Single(r => r.RunnerName == "No Splits").Splits.Should().BeEmpty();
    }

    [Theory]
    [InlineData("19:82", "Up", "*isn't a valid Up time for Ann Up*")]
    [InlineData("31:31", "", "*needs a name*")]
    [InlineData("31:31", "Mid", "*Give them different names*")]
    public async Task SaveResults_BadSplits_ReturnsBadRequestAndSavesNothing(string upTime, string upName, string message)
    {
        var (race, batch) = await SeedGrandPrixRaceWithPendingBatchAsync();

        var result = await _controller.SaveResults(new SaveResultsRequest
        {
            RaceId = race.RaceId,
            UploadBatchId = batch.UploadBatchId,
            Results = [WithSplits(Row("Ann Up", Gender.Female, 1, "0:43:08"), ("Mid", "17:22"), ("Up", upTime))],
            SplitColumns = [new() { Label = "Mid", Name = "Mid" }, new() { Label = "Up", Name = upName }]
        });

        var body = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value!;
        body.GetType().GetProperty("message")!.GetValue(body).Should().BeOfType<string>().Which.Should().Match(message);
        (await _context.RaceResults.AnyAsync()).Should().BeFalse();
        (await _context.RaceVariantSplits.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task SaveResults_RunnerAlreadyInRace_IsSkippedAndPointsNotDoubled()
    {
        var (race, batch) = await SeedGrandPrixRaceWithPendingBatchAsync();
        var first = await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = [Row("Alice Fast", Gender.Female, 1, "0:21:00"), Row("Carol Slow", Gender.Female, 2, "0:25:00")]
        });
        first.Result.Should().BeOfType<OkObjectResult>();
        var saved = await _context.RaceResults.Include(r => r.Runner).ToListAsync();
        var aliceId = saved.Single(r => r.Runner.FirstName == "Alice").RunnerId;
        var carolId = saved.Single(r => r.Runner.FirstName == "Carol").RunnerId;

        // The same file uploaded again: both rows match the runners the first upload created,
        // plus one genuinely new finisher.
        var secondBatch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId, FileName = "test.csv",
            FileType = FileType.CSV, Status = UploadStatus.Pending
        };
        _context.UploadBatches.Add(secondBatch);
        await _context.SaveChangesAsync();
        var alice = Row("Alice Fast", Gender.Female, 1, "0:21:00");
        alice.RowNumber = 1;
        alice.MatchedRunnerId = aliceId;
        var carol = Row("Carol Slow", Gender.Female, 2, "0:25:00");
        carol.RowNumber = 2;
        carol.MatchedRunnerId = carolId;
        var dana = Row("Dana Late", Gender.Female, 3, "0:30:00");
        dana.RowNumber = 3;

        var result = await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = secondBatch.UploadBatchId,
            RaceId = race.RaceId,
            Results = [alice, carol, dana]
        });

        var response = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<SaveResultsResponse>().Subject;
        response.ResultsSaved.Should().Be(1);
        response.SkippedResults.Select(s => (s.RowNumber, s.Name, s.Reason)).Should().BeEquivalentTo([
            (1, "Alice Fast", "Runner already has a result in this race"),
            (2, "Carol Slow", "Runner already has a result in this race"),
        ]);

        (await _context.RaceResults.CountAsync(r => r.RaceId == race.RaceId)).Should().Be(3);
        (await _context.RaceResults.CountAsync(r => r.RunnerId == aliceId)).Should().Be(1);
        var aliceOpen = await _context.GrandPrixPoints
            .Where(p => p.RunnerId == aliceId && p.Division == Division.OpenFemale).ToListAsync();
        aliceOpen.Should().ContainSingle().Which.Points.Should().Be(100);
    }

    [Fact]
    public async Task SaveResults_SameRunnerTwiceInOneUpload_SkipsTheRepeat()
    {
        var (race, batch) = await SeedGrandPrixRaceWithPendingBatchAsync();
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(), FirstName = "Alice", LastName = "Fast", Gender = Gender.Female,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        _context.Runners.Add(runner);
        await _context.SaveChangesAsync();
        var first = Row("Alice Fast", Gender.Female, 1, "0:21:00");
        first.RowNumber = 1;
        first.MatchedRunnerId = runner.RunnerId;
        var repeat = Row("A. Fast", Gender.Female, 4, "0:28:00");
        repeat.RowNumber = 4;
        repeat.MatchedRunnerId = runner.RunnerId;

        var result = await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = [first, repeat]
        });

        var response = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<SaveResultsResponse>().Subject;
        response.ResultsSaved.Should().Be(1);
        var skip = response.SkippedResults.Should().ContainSingle().Subject;
        skip.RowNumber.Should().Be(4);
        skip.Reason.Should().Be("Matched to the same runner as row 1 (Alice Fast)");
        (await _context.RaceResults.SingleAsync(r => r.RunnerId == runner.RunnerId)).Place.Should().Be(1);
    }

    [Fact]
    public async Task SaveResults_CourseRecordOnGenderWinner_SavesFlagAndAwardsBonus()
    {
        var (race, batch) = await SeedGrandPrixRaceWithPendingBatchAsync();

        var result = await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = [
                Row("Bob Fast", Gender.Male, 1, "0:20:00"),
                Row("Alice Fast", Gender.Female, 2, "0:21:00", courseRecord: true),
                Row("Carol Slow", Gender.Female, 3, "0:25:00"),
            ]
        });

        result.Result.Should().BeOfType<OkObjectResult>();
        var record = await _context.RaceResults.Include(r => r.Runner).SingleAsync(r => r.IsNewRecord);
        record.Runner.FirstName.Should().Be("Alice");
        var openPoints = await _context.GrandPrixPoints
            .SingleAsync(p => p.ResultId == record.ResultId && p.Division == Division.OpenFemale);
        openPoints.IsRecordBonus.Should().BeTrue();
        openPoints.Points.Should().Be(110);
    }

    [Fact]
    public async Task SaveResults_CourseRecordOnNonWinner_ReturnsBadRequest()
    {
        var (race, batch) = await SeedGrandPrixRaceWithPendingBatchAsync();

        var result = await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = [
                Row("Alice Fast", Gender.Female, 1, "0:21:00"),
                Row("Carol Slow", Gender.Female, 2, "0:25:00", courseRecord: true),
            ]
        });

        var bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        bad.Value.Should().BeOfType<string>().Which.Should().Contain("Carol Slow");
    }

    [Fact]
    public async Task UpdateRaceResult_CourseRecord_AllowedOnlyForGenderWinner()
    {
        var (race, batch) = await SeedGrandPrixRaceWithPendingBatchAsync();
        await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = [Row("Alice Fast", Gender.Female, 1, "0:21:00"), Row("Carol Slow", Gender.Female, 2, "0:25:00")]
        });
        var results = await _context.RaceResults.Include(r => r.Runner).ToListAsync();
        var alice = results.Single(r => r.Runner.FirstName == "Alice");
        var carol = results.Single(r => r.Runner.FirstName == "Carol");
        UpdateRaceResultRequest Edit(RaceResult r, string time, bool courseRecord) => new()
        {
            Place = r.Place, TimeString = time, Age = r.Age, Gender = r.Gender,
            Status = r.Status, IsCourseRecord = courseRecord
        };

        (await _controller.UpdateRaceResult(carol.ResultId, Edit(carol, "0:25:00", true)))
            .Result.Should().BeOfType<BadRequestObjectResult>();

        var ok = (await _controller.UpdateRaceResult(alice.ResultId, Edit(alice, "0:21:00", true)))
            .Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<RaceResultDto>().Which.IsNewRecord.Should().BeTrue();

        // Carol's time corrected to beat Alice: Alice is no longer the winner, so her record is cleared.
        (await _controller.UpdateRaceResult(carol.ResultId, Edit(carol, "0:20:00", false)))
            .Result.Should().BeOfType<OkObjectResult>();
        (await _context.RaceResults.FindAsync(alice.ResultId))!.IsNewRecord.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateRaceResult_ShouldReturnNotFound_ForNonExistentResult()
    {
        var request = new UpdateRaceResultRequest { Gender = Gender.Male, Status = ResultStatus.Finished };

        var result = await _controller.UpdateRaceResult(Guid.NewGuid(), request);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task DeleteRaceResult_ShouldRemoveResultAndRecalculatePoints()
    {
        // Arrange
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("GP Race"), IsGrandPrixRace = true,
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        var runner = new Runner { RunnerId = Guid.NewGuid(), FirstName = "Bob", LastName = "Runner", Gender = Gender.Male };
        var raceResult = new RaceResult
        {
            ResultId = Guid.NewGuid(), RaceId = race.RaceId, RunnerId = runner.RunnerId,
            Place = 1, Time = TimeSpan.FromMinutes(30), Age = 30, Gender = Gender.Male,
            Status = ResultStatus.Finished, UploadBatchId = Guid.NewGuid(), UploadedBy = "system"
        };
        _context.Races.Add(race);
        _context.Runners.Add(runner);
        _context.RaceResults.Add(raceResult);
        await _context.SaveChangesAsync();

        // Act
        var result = await _controller.DeleteRaceResult(raceResult.ResultId);

        // Assert
        result.Should().BeOfType<NoContentResult>();
        (await _context.RaceResults.FindAsync(raceResult.ResultId)).Should().BeNull();
    }

    [Fact]
    public async Task DeleteRaceResult_ShouldReturnNotFound_ForNonExistentResult()
    {
        var result = await _controller.DeleteRaceResult(Guid.NewGuid());

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task DeleteUploadBatch_ShouldRemoveResultsAndRecalculateStandings()
    {
        // Arrange
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("GP Race"), IsGrandPrixRace = true,
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId,
            FileName = "test.csv", FileType = FileType.CSV, Status = UploadStatus.Saved
        };
        var runner = new Runner { RunnerId = Guid.NewGuid(), FirstName = "Alice", LastName = "Runner", Gender = Gender.Female };
        var raceResult = new RaceResult
        {
            ResultId = Guid.NewGuid(), RaceId = race.RaceId, RunnerId = runner.RunnerId,
            Place = 1, Time = TimeSpan.FromMinutes(20), Age = 30, Gender = Gender.Female,
            Status = ResultStatus.Finished, UploadBatchId = batch.UploadBatchId, UploadedBy = "system"
        };
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        _context.Runners.Add(runner);
        _context.RaceResults.Add(raceResult);
        await _context.SaveChangesAsync();

        await _grandPrixService.RecalculateAfterResultsChangeAsync(race.RaceId);

        // Sanity check: points/standings exist before delete
        (await _context.GrandPrixPoints.Where(p => p.RaceId == race.RaceId).ToListAsync()).Should().NotBeEmpty();
        (await _context.GrandPrixStandings.Where(s => s.Year == race.Year).ToListAsync()).Should().NotBeEmpty();

        // Act
        var result = await _controller.DeleteUploadBatch(batch.UploadBatchId);

        // Assert
        result.Should().BeOfType<NoContentResult>();
        (await _context.RaceResults.FindAsync(raceResult.ResultId)).Should().BeNull();
        (await _context.UploadBatches.FindAsync(batch.UploadBatchId)).Should().BeNull();
        (await _context.GrandPrixPoints.Where(p => p.RaceId == race.RaceId).ToListAsync())
            .Should().BeEmpty("the runner's result was deleted so they should earn no GP points for this race");
        (await _context.GrandPrixStandings.Where(s => s.Year == race.Year).ToListAsync())
            .Should().BeEmpty("no runner has any points left for the year once the only result is deleted");
    }

    [Fact]
    public async Task DeleteUploadBatch_ShouldRecalculatePointsForResultsRemainingInSameRace()
    {
        // Arrange: two batches feeding the same GP race (e.g. a corrected re-upload)
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("GP Race"), IsGrandPrixRace = true,
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        var batchToDelete = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId,
            FileName = "batch1.csv", FileType = FileType.CSV, Status = UploadStatus.Saved
        };
        var batchToKeep = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId,
            FileName = "batch2.csv", FileType = FileType.CSV, Status = UploadStatus.Saved
        };

        // Fill the top-20 male open division with faster runners from the batch being deleted,
        // so the surviving runner (currently placed outside the scoring top 20) should move into
        // the money once those faster results are gone.
        var deletedBatchResults = Enumerable.Range(1, 20).Select(i =>
        {
            var runner = new Runner { RunnerId = Guid.NewGuid(), FirstName = $"Fast{i}", LastName = "Runner", Gender = Gender.Male };
            _context.Runners.Add(runner);
            return new RaceResult
            {
                ResultId = Guid.NewGuid(), RaceId = race.RaceId, RunnerId = runner.RunnerId,
                Place = i, Time = TimeSpan.FromMinutes(20 + i), Age = 30, Gender = Gender.Male,
                Status = ResultStatus.Finished, UploadBatchId = batchToDelete.UploadBatchId, UploadedBy = "system"
            };
        }).ToList();

        var survivingRunner = new Runner { RunnerId = Guid.NewGuid(), FirstName = "Steady", LastName = "Runner", Gender = Gender.Male };
        var survivingResult = new RaceResult
        {
            ResultId = Guid.NewGuid(), RaceId = race.RaceId, RunnerId = survivingRunner.RunnerId,
            Place = 21, Time = TimeSpan.FromMinutes(45), Age = 30, Gender = Gender.Male,
            Status = ResultStatus.Finished, UploadBatchId = batchToKeep.UploadBatchId, UploadedBy = "system"
        };

        _context.Races.Add(race);
        _context.UploadBatches.AddRange(batchToDelete, batchToKeep);
        _context.Runners.Add(survivingRunner);
        _context.RaceResults.AddRange(deletedBatchResults);
        _context.RaceResults.Add(survivingResult);
        await _context.SaveChangesAsync();

        await _grandPrixService.RecalculateAfterResultsChangeAsync(race.RaceId);

        // Sanity check: surviving runner earns no points while 20 faster runners are ahead
        var pointsBefore = await _context.GrandPrixPoints
            .Where(p => p.RaceId == race.RaceId && p.RunnerId == survivingRunner.RunnerId)
            .ToListAsync();
        pointsBefore.Should().BeEmpty();

        // Act: delete the batch containing the 20 faster runners
        var result = await _controller.DeleteUploadBatch(batchToDelete.UploadBatchId);

        // Assert
        result.Should().BeOfType<NoContentResult>();

        var survivingResultAfter = await _context.RaceResults.FindAsync(survivingResult.ResultId);
        survivingResultAfter!.PlaceGender.Should().Be(1, "gender places should be recomputed for results left in the race");

        var pointsAfter = await _context.GrandPrixPoints
            .Where(p => p.RaceId == race.RaceId && p.RunnerId == survivingRunner.RunnerId)
            .ToListAsync();
        pointsAfter.Should().NotBeEmpty("the surviving runner now places within the scoring top 20 and should earn GP points");

        var standing = await _context.GrandPrixStandings
            .FirstOrDefaultAsync(s => s.Year == race.Year && s.RunnerId == survivingRunner.RunnerId && s.Division == Division.OpenMale);
        standing.Should().NotBeNull("standings should be rebuilt from the recalculated points");
    }

    [Fact]
    public async Task SplitsOnlyBatch_CannotSaveResults_AndCanBeDeletedInAFinalizedYear()
    {
        var (race, batch) = await SeedGrandPrixRaceWithPendingBatchAsync();
        batch.SplitsOnly = true;
        batch.RawLlmJson = "{}";
        _context.GrandPrixSeasons.Add(new GrandPrixSeason { Year = race.Year, IsFinalized = true });
        await _context.SaveChangesAsync();

        (await _controller.ResumeBatch(batch.UploadBatchId)).Result.Should().BeOfType<BadRequestObjectResult>();
        (await StatusOf(_controller, batch.UploadBatchId)).Should().BeEquivalentTo(new { State = ExtractionState.Ready, Result = (object?)null });
        (await _controller.GetBatches(2026)).Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<List<UploadBatchDto>>().Which.Single().SplitsOnly.Should().BeTrue();
        (await _controller.DeleteUploadBatch(batch.UploadBatchId)).Should().BeOfType<NoContentResult>();

        race.IsGrandPrixRace = false;
        var other = new UploadBatch { UploadBatchId = Guid.NewGuid(), RaceId = race.RaceId, FileName = "x", Status = UploadStatus.Pending, SplitsOnly = true };
        _context.UploadBatches.Add(other);
        await _context.SaveChangesAsync();
        (await _controller.SaveResults(new SaveResultsRequest { RaceId = race.RaceId, UploadBatchId = other.UploadBatchId, Results = [Row("A B", Gender.Male, 1, "1:00:00")] }))
            .Result.Should().BeOfType<BadRequestObjectResult>();
        (await _context.RaceResults.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteUploadBatch_ShouldReturnNotFound_ForNonExistentBatch()
    {
        var result = await _controller.DeleteUploadBatch(Guid.NewGuid());

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    // ── Multi-variant uploads (batch held against the series until save) ──────

    private ResultsController ControllerWithLlm(Mock<ILlmExtractionService> llm)
    {
        var userStore = new Mock<IUserStore<ApplicationUser>>();
        var userManager = new Mock<UserManager<ApplicationUser>>(
            userStore.Object, null!, null!, null!, null!, null!, null!, null!, null!);
        var matching = new Mock<IRunnerMatchingService>();
        matching.Setup(m => m.FindMatchesForResultsAsync(It.IsAny<List<ResultRow>>(), It.IsAny<DateOnly>()))
            .ReturnsAsync((List<ResultRow> rows, DateOnly _) => rows);

        return new ResultsController(
            _context,
            llm.Object,
            new ResultsProcessingService(Mock.Of<ILogger<ResultsProcessingService>>()),
            matching.Object,
            _grandPrixService,
            _extractionJobs,
            userManager.Object,
            Mock.Of<ILogger<ResultsController>>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) }
            }
        };
    }

    private static IFormFile FakeFile(string name = "results.pdf")
    {
        var stream = new MemoryStream(new byte[] { 1, 2, 3 });
        return new FormFile(stream, 0, stream.Length, "file", name);
    }

    [Fact]
    public async Task UploadResults_SelectedVariants_StoresTextAndQueuesExtractionWithOnlyThoseHinted()
    {
        var fullMonty = TestData.Variant("Knoya Ridge", "Full Monty", isGrandPrixByDefault: true);
        fullMonty.DisplayOrder = 0;
        var dome = TestData.AddVariant(fullMonty.RaceSeries, "Dome");
        dome.DisplayOrder = 1;
        var happyTrails = TestData.AddVariant(fullMonty.RaceSeries, "Happy Trails");
        happyTrails.DisplayOrder = 2;
        _context.RaceSeries.Add(fullMonty.RaceSeries);
        await _context.SaveChangesAsync();

        var llm = new Mock<ILlmExtractionService>();
        llm.Setup(l => l.ExtractTextAsync(It.IsAny<Stream>(), "results.pdf"))
            .ReturnsAsync("1 Alice Runner 30 F 1:00:00\n2 Bob Runner 41 M 1:05:00\n");

        var result = await ControllerWithLlm(llm).UploadResults(new UploadResultsRequest
        {
            File = FakeFile(),
            IncludedVariantIds = new List<Guid> { happyTrails.RaceVariantId, dome.RaceVariantId },
            RaceSeriesId = fullMonty.RaceSeriesId,
            RaceDate = new DateOnly(2026, 7, 4),
        }, CancellationToken.None);

        var accepted = result.Result.Should().BeOfType<AcceptedAtActionResult>().Subject.Value
            .Should().BeOfType<UploadAcceptedResponse>().Subject;
        accepted.ExpectedRows.Should().Be(2);
        llm.Verify(l => l.ExtractFromTextAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<string>?>(), It.IsAny<bool>(), It.IsAny<Action<int>?>(), It.IsAny<CancellationToken>()),
            Times.Never, "the LLM runs in the background worker, not in the request");

        (await _context.Races.CountAsync()).Should().Be(0, "races are only created when results are saved");
        var batch = await _context.UploadBatches.SingleAsync();
        batch.UploadBatchId.Should().Be(accepted.UploadBatchId);
        batch.Status.Should().Be(UploadStatus.Extracting);
        batch.ExtractedText.Should().Contain("Alice Runner");
        batch.KnownVariants.Should().Equal("Dome", "Happy Trails");
        batch.OnlyTheseVariants.Should().BeTrue();
        batch.RaceId.Should().BeNull();
        batch.RaceSeriesId.Should().Be(fullMonty.RaceSeriesId);
        batch.RaceDate.Should().Be(new DateOnly(2026, 7, 4));
        batch.IncludedVariantIds.Should().BeEquivalentTo(new[] { dome.RaceVariantId, happyTrails.RaceVariantId });
        _extractionJobs.GetProgress(batch.UploadBatchId).Should().Be(new ExtractionProgress(false, 0), "it's queued");
    }

    [Fact]
    public async Task UploadResults_NoReadableText_ReturnsBadRequestWithoutQueuing()
    {
        var race = new Race
        {
            RaceId = Guid.NewGuid(), RaceVariant = TestData.Variant("Crow Pass"),
            Date = new DateOnly(2026, 6, 1), Year = 2026
        };
        _context.Races.Add(race);
        await _context.SaveChangesAsync();
        var llm = new Mock<ILlmExtractionService>();
        llm.Setup(l => l.ExtractTextAsync(It.IsAny<Stream>(), It.IsAny<string>())).ReturnsAsync("  \n ");

        var result = await ControllerWithLlm(llm).UploadResults(
            new UploadResultsRequest { File = FakeFile(), RaceId = race.RaceId }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        (await _context.UploadBatches.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task GetUploadStatus_WhileExtracting_ReportsQueuedThenLiveRowCount()
    {
        var batch = new UploadBatch { UploadBatchId = Guid.NewGuid(), FileName = "r.pdf", Status = UploadStatus.Extracting, ExpectedRows = 120 };
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();
        _extractionJobs.Enqueue(batch.UploadBatchId);

        var queued = await StatusOf(_controller, batch.UploadBatchId);
        queued.State.Should().Be(ExtractionState.Queued);
        queued.ExpectedRows.Should().Be(120);

        var job = _extractionJobs.Start(batch.UploadBatchId)!;
        job.ReportRows(42);
        var running = await StatusOf(_controller, batch.UploadBatchId);
        running.State.Should().Be(ExtractionState.Extracting);
        running.RowsExtracted.Should().Be(42);
    }

    [Fact]
    public async Task GetUploadStatus_Failed_ReturnsError()
    {
        var batch = new UploadBatch { UploadBatchId = Guid.NewGuid(), FileName = "r.pdf", Status = UploadStatus.Failed, ExtractionError = "LLM returned invalid JSON" };
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var status = await StatusOf(_controller, batch.UploadBatchId);

        status.State.Should().Be(ExtractionState.Failed);
        status.Error.Should().Be("LLM returned invalid JSON");
    }

    [Fact]
    public async Task GetUploadStatus_Extracted_ReturnsResultsRoutedOnlyToSelectedVariants()
    {
        var fullMonty = TestData.Variant("Knoya Ridge", "Full Monty", isGrandPrixByDefault: true);
        var dome = TestData.AddVariant(fullMonty.RaceSeries, "Dome");
        var happyTrails = TestData.AddVariant(fullMonty.RaceSeries, "Happy Trails");
        _context.RaceSeries.Add(fullMonty.RaceSeries);
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(), FileName = "results.pdf", Status = UploadStatus.Pending,
            RaceSeriesId = fullMonty.RaceSeriesId, RaceDate = new DateOnly(2026, 7, 4),
            IncludedVariantIds = new List<Guid> { dome.RaceVariantId, happyTrails.RaceVariantId },
            RawLlmJson = "{\"sections\":[]}",
        };
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        // The LLM still invented a Full Monty section - it must not be routed to that variant.
        var row = new ExtractedRow(1, "Alice Runner", 30, null, "F", "1:00:00", "Finished", null);
        var llm = new Mock<ILlmExtractionService>();
        llm.Setup(l => l.RehydrateSections(batch.RawLlmJson, "results.pdf")).Returns(new List<ExtractedSection>
        {
            new("Dome", "F", "Dome", new List<ExtractedRow> { row }),
            new("Full Monty", "F", "Full Monty", new List<ExtractedRow> { row }),
        });

        var status = await StatusOf(ControllerWithLlm(llm), batch.UploadBatchId);

        status.State.Should().Be(ExtractionState.Ready);
        var response = status.Result!;
        response.UploadBatchId.Should().Be(batch.UploadBatchId);
        response.ParsedResults.Single(r => r.CourseVariant == "Dome").RaceVariantId.Should().Be(dome.RaceVariantId);
        response.ParsedResults.Single(r => r.CourseVariant == "Full Monty").RaceVariantId.Should().BeNull();
    }

    [Fact]
    public async Task DeleteUploadBatch_WhileExtracting_CancelsTheJob()
    {
        var batch = new UploadBatch { UploadBatchId = Guid.NewGuid(), FileName = "r.pdf", Status = UploadStatus.Extracting };
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();
        _extractionJobs.Enqueue(batch.UploadBatchId);
        var job = _extractionJobs.Start(batch.UploadBatchId)!;

        (await _controller.DeleteUploadBatch(batch.UploadBatchId)).Should().BeOfType<NoContentResult>();

        job.Cancellation.IsCancellationRequested.Should().BeTrue();
        _extractionJobs.GetProgress(batch.UploadBatchId).Should().BeNull();
    }

    private static async Task<UploadStatusResponse> StatusOf(ResultsController controller, Guid batchId)
    {
        var result = await controller.GetUploadStatus(batchId);
        return result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<UploadStatusResponse>().Subject;
    }

    [Fact]
    public async Task UploadResults_IncludedVariantFromAnotherSeries_ReturnsBadRequest()
    {
        var variant = TestData.Variant("Knoya Ridge", "Dome");
        var other = TestData.Variant("Crow Pass");
        _context.RaceSeries.AddRange(variant.RaceSeries, other.RaceSeries);
        await _context.SaveChangesAsync();

        var result = await ControllerWithLlm(new Mock<ILlmExtractionService>()).UploadResults(new UploadResultsRequest
        {
            File = FakeFile(),
            IncludedVariantIds = new List<Guid> { variant.RaceVariantId, other.RaceVariantId },
            RaceSeriesId = variant.RaceSeriesId,
            RaceDate = new DateOnly(2026, 7, 4),
        }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task UploadResults_WithoutRaceOrAllVariantsSeries_ReturnsBadRequest()
    {
        var result = await ControllerWithLlm(new Mock<ILlmExtractionService>()).UploadResults(
            new UploadResultsRequest { File = FakeFile() }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task ResumeBatch_PendingMultiVariantBatch_ReturnsSeriesDateAndIncludedVariants()
    {
        var variant = TestData.Variant("Knoya Ridge", "Full Monty");
        var dome = TestData.AddVariant(variant.RaceSeries, "Dome");
        _context.RaceSeries.Add(variant.RaceSeries);
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceSeriesId = variant.RaceSeriesId,
            RaceDate = new DateOnly(2026, 8, 1),
            IncludedVariantIds = new List<Guid> { dome.RaceVariantId },
            FileName = "knoya.pdf",
            Status = UploadStatus.Pending,
            RawLlmJson = "{\"sections\":[]}"
        };
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var llm = new Mock<ILlmExtractionService>();
        llm.Setup(l => l.RehydrateSections(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<ExtractedSection>());

        var result = await ControllerWithLlm(llm).ResumeBatch(batch.UploadBatchId);

        var response = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<ResumeBatchResponse>().Subject;
        response.IncludedVariantIds.Should().Equal(dome.RaceVariantId);
        response.IncludedVariantNames.Should().Equal("Dome");
        response.RaceId.Should().BeNull();
        response.RaceVariantId.Should().BeNull();
        response.RaceSeriesId.Should().Be(variant.RaceSeriesId);
        response.RaceDate.Should().Be(new DateOnly(2026, 8, 1));
        response.RaceName.Should().Be("Knoya Ridge");
    }

    [Fact]
    public async Task SaveResults_PendingMultiVariantBatch_AssignsBatchToSavedRace()
    {
        var race = new Race
        {
            RaceId = Guid.NewGuid(),
            RaceVariant = TestData.Variant("Crow Pass"),
            Date = new DateOnly(2026, 7, 18),
            Year = 2026
        };
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceSeriesId = race.RaceVariant.RaceSeriesId,
            RaceDate = race.Date,
            FileName = "crow.pdf",
            Status = UploadStatus.Pending
        };
        _context.Races.Add(race);
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var result = await _controller.SaveResults(new SaveResultsRequest
        {
            UploadBatchId = batch.UploadBatchId,
            RaceId = race.RaceId,
            Results = new List<ResultRow>
            {
                new() { Name = "Alice Runner", Age = 30, Gender = Gender.Female, Place = 1,
                        TimeString = "3:00:00", Status = ResultStatus.Finished }
            }
        });

        result.Result.Should().BeOfType<OkObjectResult>();
        var saved = await _context.UploadBatches.SingleAsync();
        saved.RaceId.Should().Be(race.RaceId);
        saved.RaceSeriesId.Should().BeNull();
        saved.RaceDate.Should().BeNull();
    }

    [Fact]
    public async Task DeleteUploadBatch_PendingMultiVariantBatch_DeletesWithoutRace()
    {
        var variant = TestData.Variant("Lost Lake");
        _context.RaceSeries.Add(variant.RaceSeries);
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceSeriesId = variant.RaceSeriesId,
            RaceDate = new DateOnly(2026, 8, 15),
            FileName = "lost-lake.pdf",
            Status = UploadStatus.Pending
        };
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync();

        var result = await _controller.DeleteUploadBatch(batch.UploadBatchId);

        result.Should().BeOfType<NoContentResult>();
        (await _context.UploadBatches.AnyAsync()).Should().BeFalse();
    }
}
