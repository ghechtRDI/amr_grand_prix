using AmrGrandPrix.API.Common;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Tests.Infrastructure;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services.ResultsProcessing;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace AmrGrandPrix.API.Tests.Services.ResultsProcessing;

public class RunnerMatchingServiceTests : IDisposable
{
    private readonly ApplicationDbContext _context;
    private readonly Mock<ILogger<RunnerMatchingService>> _loggerMock;
    private readonly RunnerMatchingService _service;

    public RunnerMatchingServiceTests()
    {
        // Setup in-memory database
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        _context = new ApplicationDbContext(options);
        _loggerMock = new Mock<ILogger<RunnerMatchingService>>();
        _service = new RunnerMatchingService(_context, _loggerMock.Object);

        // Seed test data
        SeedTestData();
    }

    /// <summary>
    /// A birth date that makes the runner exactly <paramref name="age"/> today (birthday two months
    /// ago), so the seeded ages don't drift as the calendar moves on.
    /// </summary>
    private static DateOnly BornYearsAgo(int age) =>
        DateOnly.FromDateTime(DateTime.Today).AddMonths(-2).AddYears(-age);

    private void SeedTestData()
    {
        var runners = new List<Runner>
        {
            new Runner
            {
                RunnerId = Guid.NewGuid(),
                FirstName = "John",
                LastName = "Doe",
                DateOfBirth = BornYearsAgo(35), // Age 35
                Gender = Gender.Male
            },
            new Runner
            {
                RunnerId = Guid.NewGuid(),
                FirstName = "Jane",
                LastName = "Smith",
                DateOfBirth = BornYearsAgo(28), // Age 28
                Gender = Gender.Female
            },
            new Runner
            {
                RunnerId = Guid.NewGuid(),
                FirstName = "Michael",
                LastName = "Johnson",
                DateOfBirth = BornYearsAgo(42), // Age 42
                Gender = Gender.Male
            },
            new Runner
            {
                RunnerId = Guid.NewGuid(),
                FirstName = "Sarah",
                LastName = "Lee",
                Gender = Gender.Female
                // No date of birth
            }
        };

        _context.Runners.AddRange(runners);
        _context.SaveChanges();
    }

    #region Name Similarity Tests

    [Theory]
    [InlineData("John Doe", "John Doe", 1.0)]
    [InlineData("john doe", "John Doe", 1.0)]
    [InlineData("JOHN DOE", "John Doe", 1.0)]
    [InlineData("John  Doe", "John Doe", 1.0)] // Extra whitespace
    public void CalculateNameSimilarity_ExactMatches_Returns100Percent(string name1, string name2, double expected)
    {
        // Act
        var similarity = _service.CalculateNameSimilarity(name1, name2);

        // Assert
        similarity.Should().BeApproximately(expected, 0.01);
    }

    [Theory]
    [InlineData("John Doe", "Jon Doe", 0.85)] // One character difference
    [InlineData("John Doe", "John Do", 0.85)] // One character missing
    [InlineData("John Doe", "John Smith", 0.40)] // Different last name
    public void CalculateNameSimilarity_SimilarNames_ReturnsHighSimilarity(string name1, string name2, double expectedMin)
    {
        // Act
        var similarity = _service.CalculateNameSimilarity(name1, name2);

        // Assert
        similarity.Should().BeGreaterThanOrEqualTo(expectedMin);
    }

    [Theory]
    [InlineData("John Doe", "Jane Smith")]
    [InlineData("Michael Johnson", "Sarah Lee")]
    public void CalculateNameSimilarity_DifferentNames_ReturnsLowSimilarity(string name1, string name2)
    {
        // Act
        var similarity = _service.CalculateNameSimilarity(name1, name2);

        // Assert
        similarity.Should().BeLessThan(0.5);
    }

    [Fact]
    public void CalculateNameSimilarity_EmptyStrings_ReturnsZero()
    {
        // Act
        var similarity = _service.CalculateNameSimilarity("", "");

        // Assert
        similarity.Should().Be(0.0);
    }

    [Fact]
    public void CalculateNameSimilarity_OneEmptyString_ReturnsZero()
    {
        // Act
        var similarity = _service.CalculateNameSimilarity("John Doe", "");

        // Assert
        similarity.Should().Be(0.0);
    }

    #endregion

    #region FindMatches Tests

    [Fact]
    public async Task FindMatchesAsync_ExactNameMatch_ReturnsHighConfidence()
    {
        // Act
        var matches = await _service.FindMatchesAsync("John Doe", 35, Gender.Male);

        // Assert
        matches.Should().HaveCountGreaterThan(0);
        var topMatch = matches.First();
        topMatch.FirstName.Should().Be("John");
        topMatch.LastName.Should().Be("Doe");
        topMatch.Confidence.Should().BeGreaterThan(0.95);
        topMatch.NameMatch.Should().BeTrue();
        topMatch.AgeMatch.Should().BeTrue();
        topMatch.GenderMatch.Should().BeTrue();
    }

    [Fact]
    public async Task FindMatchesAsync_CloseNameMatch_ReturnsReasonableConfidence()
    {
        // Act
        var matches = await _service.FindMatchesAsync("Jon Doe", 35, Gender.Male);

        // Assert
        matches.Should().HaveCountGreaterThan(0);
        var topMatch = matches.First();
        topMatch.FirstName.Should().Be("John");
        topMatch.LastName.Should().Be("Doe");
        topMatch.Confidence.Should().BeGreaterThan(0.70);
    }

    [Fact]
    public async Task FindMatchesAsync_WithMatchingAge_SetsAgeMatchFlag()
    {
        // Act
        var matches = await _service.FindMatchesAsync("John Doe", 35, null);

        // Assert
        var match = matches.FirstOrDefault(m => m.FirstName == "John" && m.LastName == "Doe");
        match.Should().NotBeNull();
        match!.AgeMatch.Should().BeTrue();
        match.Confidence.Should().BeGreaterThan(0.85); // Name + Age should give high confidence
    }

    [Fact]
    public async Task FindMatchesAsync_WithMatchingGender_SetsGenderMatchFlag()
    {
        // Act
        var matches = await _service.FindMatchesAsync("John Doe", null, Gender.Male);

        // Assert
        var match = matches.FirstOrDefault(m => m.FirstName == "John" && m.LastName == "Doe");
        match.Should().NotBeNull();
        match!.GenderMatch.Should().BeTrue();
        match.Confidence.Should().BeGreaterThan(0.85); // Name + Gender should give high confidence
    }

    [Fact]
    public async Task FindMatchesAsync_AgeTooFarOff_ExcludesFromMatches()
    {
        // Act
        var matches = await _service.FindMatchesAsync("John Doe", 50, Gender.Male); // 15 years off

        // Assert
        // Should not match due to age being too different (>2 years)
        var johnMatch = matches.FirstOrDefault(m => m.FirstName == "John" && m.LastName == "Doe");
        if (johnMatch != null)
        {
            johnMatch.AgeMatch.Should().BeFalse();
        }
    }

    [Fact]
    public async Task FindMatchesAsync_WrongGender_ExcludesFromMatches()
    {
        // Act
        var matches = await _service.FindMatchesAsync("John Doe", 35, Gender.Female);

        // Assert
        var johnMatch = matches.FirstOrDefault(m => m.FirstName == "John" && m.LastName == "Doe");
        if (johnMatch != null)
        {
            johnMatch.GenderMatch.Should().BeFalse();
        }
    }

    [Fact]
    public async Task FindMatchesAsync_NoSimilarNames_ReturnsEmptyList()
    {
        // Act
        var matches = await _service.FindMatchesAsync("Completely Different Person", 25, Gender.Male);

        // Assert
        matches.Should().BeEmpty();
    }

    [Fact]
    public async Task FindMatchesAsync_EmptyName_ReturnsEmptyList()
    {
        // Act
        var matches = await _service.FindMatchesAsync("", 25, Gender.Male);

        // Assert
        matches.Should().BeEmpty();
    }

    [Fact]
    public async Task FindMatchesAsync_RunnerWithoutDOB_CanStillMatch()
    {
        // Act
        var matches = await _service.FindMatchesAsync("Sarah Lee", null, Gender.Female);

        // Assert
        matches.Should().HaveCountGreaterThan(0);
        var sarahMatch = matches.First(m => m.FirstName == "Sarah" && m.LastName == "Lee");
        sarahMatch.Should().NotBeNull();
        sarahMatch.Age.Should().BeNull();
    }

    [Fact]
    public async Task FindMatchesAsync_SortsByConfidence_DescendingOrder()
    {
        // Arrange
        // Add another runner with similar name but slightly different age (lower match)
        _context.Runners.Add(new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "John",
            LastName = "Doe",
            DateOfBirth = BornYearsAgo(40), // Age 40 (5 years off)
            Gender = Gender.Male
        });
        await _context.SaveChangesAsync();

        // Act
        var matches = await _service.FindMatchesAsync("John Doe", 35, Gender.Male);

        // Assert
        matches.Should().HaveCountGreaterThan(1);
        for (int i = 0; i < matches.Count - 1; i++)
        {
            matches[i].Confidence.Should().BeGreaterThanOrEqualTo(matches[i + 1].Confidence);
        }
    }

    #endregion

    #region FindMatchesForResults Tests

    [Fact]
    public async Task FindMatchesForResultsAsync_PopulatesRunnerMatches()
    {
        // Arrange
        var resultRows = new List<ResultRow>
        {
            new ResultRow
            {
                Name = "John Doe",
                Age = 35,
                Gender = Gender.Male
            }
        };

        // Act
        var results = await _service.FindMatchesForResultsAsync(resultRows, DateOnly.FromDateTime(DateTime.Today));

        // Assert
        results.First().RunnerMatches.Should().NotBeNull();
        results.First().RunnerMatches.Should().HaveCountGreaterThan(0);
    }

    [Fact]
    public async Task FindMatchesForResultsAsync_HighConfidence_AutoMatches()
    {
        // Arrange
        var resultRows = new List<ResultRow>
        {
            new ResultRow
            {
                Name = "John Doe",
                Age = 35,
                Gender = Gender.Male
            }
        };

        // Act
        var results = await _service.FindMatchesForResultsAsync(resultRows, DateOnly.FromDateTime(DateTime.Today));

        // Assert
        results.First().MatchedRunnerId.Should().NotBeNull();
    }

    [Fact]
    public async Task FindMatchesForResultsAsync_LowConfidence_DoesNotAutoMatch()
    {
        // Arrange
        var resultRows = new List<ResultRow>
        {
            new ResultRow
            {
                Name = "Jonathan Doe", // Similar but not exact
                Age = 40, // Different age
                Gender = Gender.Male
            }
        };

        // Act
        var results = await _service.FindMatchesForResultsAsync(resultRows, DateOnly.FromDateTime(DateTime.Today));

        // Assert
        // Should have matches but not auto-matched due to lower confidence
        var topMatch = results.First().RunnerMatches?.FirstOrDefault();
        if (topMatch != null && topMatch.Confidence < 0.95)
        {
            results.First().MatchedRunnerId.Should().BeNull();
        }
    }

    [Fact]
    public async Task FindMatchesForResultsAsync_NewRunner_AddsNoValidationIssue()
    {
        // Arrange
        var resultRows = new List<ResultRow>
        {
            new ResultRow
            {
                Name = "Brand New Person",
                Age = 25,
                Gender = Gender.Male,
                ValidationIssues = new List<ValidationIssue>()
            }
        };

        // Act
        var results = await _service.FindMatchesForResultsAsync(resultRows, DateOnly.FromDateTime(DateTime.Today));

        // Assert
        results.First().RunnerMatches.Should().BeEmpty();
        results.First().ValidationIssues.Should().BeEmpty();
    }

    [Fact]
    public async Task FindMatchesForResultsAsync_OnlyIncludesReasonableMatches()
    {
        // Arrange
        var resultRows = new List<ResultRow>
        {
            new ResultRow
            {
                Name = "John Doe",
                Age = 35,
                Gender = Gender.Male
            }
        };

        // Act
        var results = await _service.FindMatchesForResultsAsync(resultRows, DateOnly.FromDateTime(DateTime.Today));

        // Assert
        var matches = results.First().RunnerMatches;
        matches.Should().NotBeNull();
        // All matches should have confidence >= 0.70
        matches!.Should().OnlyContain(m => m.Confidence >= 0.70);
    }

    [Fact]
    public async Task FindMatchesForResultsAsync_SkipsEmptyNames()
    {
        // Arrange
        var resultRows = new List<ResultRow>
        {
            new ResultRow
            {
                Name = "",
                Age = 35,
                Gender = Gender.Male
            }
        };

        // Act
        var results = await _service.FindMatchesForResultsAsync(resultRows, DateOnly.FromDateTime(DateTime.Today));

        // Assert
        results.First().RunnerMatches.Should().BeNullOrEmpty();
        results.First().MatchedRunnerId.Should().BeNull();
    }

    #endregion

    #region Alias fallback (preferred/alternate names) Tests

    [Fact]
    public async Task FindMatchesAsync_NicknameMatchesPreferredName_UsesPreferredNameSimilarity()
    {
        // Arrange: legal name "Robert Jones" is a poor match for "Bob Jones", but his
        // preferred name is an exact match.
        _context.Runners.Add(new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Robert",
            LastName = "Jones",
            PreferredName = "Bob Jones",
            Gender = Gender.Male
        });
        await _context.SaveChangesAsync();

        // Act
        var matches = await _service.FindMatchesAsync("Bob Jones", null, Gender.Male);

        // Assert
        var match = matches.FirstOrDefault(m => m.LastName == "Jones");
        match.Should().NotBeNull();
        match!.Confidence.Should().BeGreaterThan(0.95);
    }

    [Fact]
    public async Task FindMatchesAsync_NicknameMatchesAlternateName_UsesAlternateNameSimilarity()
    {
        // Arrange: legal name doesn't match well, but a recorded alternate (e.g. maiden name)
        // matches exactly.
        _context.Runners.Add(new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Emily",
            LastName = "Carter",
            AlternateNames = new List<string> { "Emily Walsh" },
            Gender = Gender.Female
        });
        await _context.SaveChangesAsync();

        // Act
        var matches = await _service.FindMatchesAsync("Emily Walsh", null, Gender.Female);

        // Assert
        var match = matches.FirstOrDefault(m => m.LastName == "Carter");
        match.Should().NotBeNull();
        match!.Confidence.Should().BeGreaterThan(0.95);
    }

    [Fact]
    public async Task FindMatchesAsync_ExactLegalNameMatch_DoesNotNeedAliasFallback()
    {
        // "John Doe" already matches the legal name 100% — the alias fallback should never lower
        // that result even though a (deliberately wrong) alternate name is also on file.
        var runner = _context.Runners.First(r => r.FirstName == "John");
        runner.AlternateNames = new List<string> { "Zzz Nomatch" };
        await _context.SaveChangesAsync();

        var matches = await _service.FindMatchesAsync("John Doe", 35, Gender.Male);

        var match = matches.First(m => m.FirstName == "John" && m.LastName == "Doe");
        match.Confidence.Should().BeGreaterThan(0.95);
    }

    [Fact]
    public async Task FindMatchesAsync_SingleWordPreferredName_IsPairedWithLastName()
    {
        // The preferred-name field holds a nickname ("Bob"), not a full name. On its own it scores
        // ~0.33 against "Bob Jones"; paired with the last name it's an exact match.
        _context.Runners.Add(new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Robert",
            LastName = "Jones",
            PreferredName = "Bob",
            Gender = Gender.Male
        });
        await _context.SaveChangesAsync();

        var matches = await _service.FindMatchesAsync("Bob Jones", null, Gender.Male);

        var match = matches.Single(m => m.LastName == "Jones");
        match.Confidence.Should().Be(1.0);
        match.KnownNames.Should().Equal("Robert Jones", "Bob", "Bob Jones");
    }

    #endregion

    #region Unknown age Tests

    [Fact]
    public async Task FindMatchesAsync_RunnerWithNoAgeOnFile_AgeIsNeutral()
    {
        // Sarah Lee has no DOB and no estimated birth year. An uploaded age can't confirm or
        // contradict her, so it neither adds nor removes confidence.
        var matches = await _service.FindMatchesAsync("Sarah Lee", 30, Gender.Female);

        var match = matches.Single(m => m.FirstName == "Sarah");
        match.Confidence.Should().Be(1.0);
        match.AgeMatch.Should().BeFalse(); // reported only when confirmed
    }

    [Fact]
    public async Task FindMatchesAsync_RunnerWithNoAgeOnFile_CategoryRowIsNeutral()
    {
        var matches = await _service.FindMatchesAsync("Sarah Lee", null, Gender.Female, "30-39");

        matches.Single(m => m.FirstName == "Sarah").Confidence.Should().Be(1.0);
    }

    [Fact]
    public async Task FindMatchesAsync_ConfirmedAgeSortsAboveUnknownAgeAtEqualConfidence()
    {
        // Two runners with the same name: one whose age agrees, one with no age on file. Both
        // score 1.0, but the confirmed one must come first (it's the one auto-selected).
        var confirmed = new Runner
        {
            RunnerId = Guid.NewGuid(), FirstName = "Sam", LastName = "Hill",
            EstimatedBirthRange = TestData.BornIn(DateTime.Today.Year - 40), Gender = Gender.Male
        };
        var unknown = new Runner
        {
            RunnerId = Guid.NewGuid(), FirstName = "Sam", LastName = "Hill", Gender = Gender.Male
        };
        _context.Runners.AddRange(unknown, confirmed);
        await _context.SaveChangesAsync();

        var matches = await _service.FindMatchesAsync("Sam Hill", 40, Gender.Male);

        matches.Select(m => m.RunnerId).Should().StartWith(new[] { confirmed.RunnerId, unknown.RunnerId });
        matches[0].AgeMatch.Should().BeTrue();
        matches[1].Confidence.Should().Be(1.0);
    }

    [Fact]
    public async Task FindMatchesAsync_KnownAgeOutsideTolerance_StillCountsAgainst()
    {
        var matches = await _service.FindMatchesAsync("John Doe", 60, Gender.Male);

        var match = matches.Single(m => m.FirstName == "John" && m.LastName == "Doe");
        match.Confidence.Should().BeApproximately(0.85, 0.0001);
        match.AgeMatch.Should().BeFalse();
    }

    #endregion

    #region Birth date range Tests

    private static readonly DateOnly RaceDate = new(2026, 6, 15);

    private async Task<Runner> AddRangeRunnerAsync(BirthDateRange range)
    {
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(), FirstName = "Pat", LastName = "Range",
            Gender = Gender.Female, EstimatedBirthRange = range
        };
        _context.Runners.Add(runner);
        await _context.SaveChangesAsync();
        return runner;
    }

    [Theory]
    [InlineData(39, true)]   // one under the range: within the 1-year tolerance
    [InlineData(40, true)]
    [InlineData(41, true)]   // one over
    [InlineData(38, false)]
    [InlineData(42, false)]
    public async Task FindMatchesAsync_ExactAge_MatchesRangeWithinTolerance(int uploadedAge, bool expectedMatch)
    {
        await AddRangeRunnerAsync(BirthDateRange.FromAge(40, RaceDate));

        var matches = await _service.FindMatchesAsync("Pat Range", uploadedAge, Gender.Female, asOfDate: RaceDate);

        matches.Single().AgeMatch.Should().Be(expectedMatch);
    }

    [Fact]
    public async Task FindMatchesAsync_CategoryRow_ComparesByOverlapNotComputedCategory()
    {
        // Born 1996-01-01 .. 1996-12-31: on the race date they're 29 or 30. The midpoint age (29)
        // falls in 18-29, but a "30-39" row is still consistent with the range.
        await AddRangeRunnerAsync(BirthDateRange.ForYear(1996));

        var matches = await _service.FindMatchesAsync("Pat Range", null, Gender.Female, "30-39", RaceDate);

        matches.Single().AgeMatch.Should().BeTrue();
    }

    [Fact]
    public async Task FindMatchesAsync_CategoryOnlyRunner_IsCheckedAgainstExactAge()
    {
        await AddRangeRunnerAsync(BirthDateRange.FromAgeCategory("40-49", new DateOnly(2024, 6, 15)));

        var inRange = await _service.FindMatchesAsync("Pat Range", 45, Gender.Female, asOfDate: RaceDate);
        var outOfRange = await _service.FindMatchesAsync("Pat Range", 25, Gender.Female, asOfDate: RaceDate);

        inRange.Single().AgeMatch.Should().BeTrue();
        inRange.Single().Age.Should().BeNull("a decade-wide range doesn't give an estimated age");
        inRange.Single().AgeMin.Should().Be(42);
        inRange.Single().AgeMax.Should().Be(51);
        outOfRange.Single().AgeMatch.Should().BeFalse();
    }

    [Fact]
    public async Task FindMatchesAsync_ReportsPossibleAgeSpanOnRaceDate()
    {
        // 40 on 2026-06-15; by 2027-01-01 they could be 40 or 41.
        await AddRangeRunnerAsync(BirthDateRange.FromAge(40, RaceDate));

        var match = (await _service.FindMatchesAsync("Pat Range", 41, Gender.Female, asOfDate: new DateOnly(2027, 1, 1))).Single();

        match.AgeMin.Should().Be(40);
        match.AgeMax.Should().Be(41);
        match.HasVerifiedDateOfBirth.Should().BeFalse();
    }

    [Fact]
    public async Task FindMatchesAsync_VerifiedDob_WinsOverEstimatedRange()
    {
        var runner = await AddRangeRunnerAsync(BirthDateRange.FromAge(60, RaceDate));
        runner.DateOfBirth = new DateOnly(1986, 1, 1);
        await _context.SaveChangesAsync();

        var match = (await _service.FindMatchesAsync("Pat Range", 40, Gender.Female, asOfDate: RaceDate)).Single();

        match.AgeMatch.Should().BeTrue();
        match.Age.Should().Be(40);
        (match.AgeMin, match.AgeMax).Should().Be((40, 40));
    }

    [Fact]
    public async Task FindMatchesForProfileAsync_UserDobInsideNarrowRange_CountsAsBirthMatch()
    {
        var runner = await AddRangeRunnerAsync(BirthDateRange.FromAge(40, RaceDate)); // 1985-06-16 .. 1986-06-15

        var inside = await _service.FindMatchesForProfileAsync(new ApplicationUser
        {
            Id = "u-in", FirstName = "Pat", LastName = "Range", DateOfBirth = new DateOnly(1986, 3, 1)
        });
        var outside = await _service.FindMatchesForProfileAsync(new ApplicationUser
        {
            Id = "u-out", FirstName = "Pat", LastName = "Range", DateOfBirth = new DateOnly(1986, 7, 1)
        });

        inside.Single(m => m.RunnerId == runner.RunnerId).AgeMatch.Should().BeTrue();
        outside.Single(m => m.RunnerId == runner.RunnerId).AgeMatch.Should().BeFalse();
    }

    [Fact]
    public async Task FindMatchesForProfileAsync_CategoryOnlyRange_IsNotABirthMatch()
    {
        var runner = await AddRangeRunnerAsync(BirthDateRange.FromAgeCategory("40-49", RaceDate));

        var matches = await _service.FindMatchesForProfileAsync(new ApplicationUser
        {
            Id = "u-cat", FirstName = "Pat", LastName = "Range", DateOfBirth = new DateOnly(1980, 1, 1)
        });

        matches.Single(m => m.RunnerId == runner.RunnerId).AgeMatch.Should().BeFalse();
    }

    #endregion

    #region FindMatchesForProfileAsync Tests

    [Fact]
    public async Task FindMatchesForProfileAsync_VerifiedDob_NeverAffectsTheResult()
    {
        // Users choose their profile's DOB and see these results, so a difference between a right
        // and a wrong guess would reveal the runner's private date of birth.
        _context.Runners.Add(new Runner
        {
            RunnerId = Guid.NewGuid(), FirstName = "Alex", LastName = "Rivera", Gender = Gender.Male,
            DateOfBirth = new DateOnly(1990, 1, 1)
        });
        await _context.SaveChangesAsync();
        ApplicationUser UserBorn(DateOnly dob) => new()
        {
            Id = "user-1", FirstName = "Alex", LastName = "Rivera", DateOfBirth = dob
        };

        var right = await _service.FindMatchesForProfileAsync(UserBorn(new DateOnly(1990, 1, 1)));
        var wrong = await _service.FindMatchesForProfileAsync(UserBorn(new DateOnly(1970, 6, 6)));

        right.Should().ContainSingle();
        right.Should().BeEquivalentTo(wrong);
    }

    [Fact]
    public async Task FindMatchesForProfileAsync_UserSingleWordPreferredName_IsPairedWithLastName()
    {
        // Results list the runner as "Bob Jones"; the user registered as Robert Jones with
        // preferred name "Bob".
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(), FirstName = "Bob", LastName = "Jones", Gender = Gender.Male
        };
        _context.Runners.Add(runner);
        await _context.SaveChangesAsync();

        var user = new ApplicationUser
        {
            Id = "user-bob", FirstName = "Robert", LastName = "Jones", PreferredName = "Bob"
        };

        var matches = await _service.FindMatchesForProfileAsync(user);

        var match = matches.Single(m => m.RunnerId == runner.RunnerId);
        match.NameMatch.Should().BeTrue();
        match.Confidence.Should().BeApproximately(0.70, 0.0001); // name 0.60 + gender (unset) 0.10
    }

    [Fact]
    public async Task FindMatchesForProfileAsync_NameMatchesButDobDoesNot_ReturnsLowerConfidence()
    {
        // Arrange
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Alex",
            LastName = "Rivera",
            EstimatedBirthRange = TestData.BornIn(1990),
            Gender = Gender.Male
        };
        _context.Runners.Add(runner);
        await _context.SaveChangesAsync();

        var user = new ApplicationUser
        {
            Id = "user-1",
            FirstName = "Alex",
            LastName = "Rivera",
            DateOfBirth = new DateOnly(1985, 6, 12)
        };

        // Act
        var matches = await _service.FindMatchesForProfileAsync(user);

        // Assert
        var match = matches.FirstOrDefault(m => m.RunnerId == runner.RunnerId);
        match.Should().NotBeNull();
        match!.Confidence.Should().BeLessThan(0.90);
    }

    [Fact]
    public async Task FindMatchesForProfileAsync_NameMatchesAndEstimatedBirthYearMatches_ReturnsHighConfidence()
    {
        // Arrange: runner has no verified DOB (the common case for upload-created runners),
        // only an EstimatedBirthYear derived from a reported age.
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Alex",
            LastName = "Rivera",
            EstimatedBirthRange = TestData.BornIn(1990),
            Gender = Gender.Male
        };
        _context.Runners.Add(runner);
        await _context.SaveChangesAsync();

        var user = new ApplicationUser
        {
            Id = "user-1",
            FirstName = "Alex",
            LastName = "Rivera",
            DateOfBirth = new DateOnly(1990, 1, 1)
        };

        // Act
        var matches = await _service.FindMatchesForProfileAsync(user);

        // Assert
        var match = matches.FirstOrDefault(m => m.RunnerId == runner.RunnerId);
        match.Should().NotBeNull();
        match!.Confidence.Should().BeGreaterThanOrEqualTo(0.90);
        match.AgeMatch.Should().BeTrue();
    }

    [Fact]
    public async Task FindMatchesForProfileAsync_GenderMismatch_ReturnsLowerConfidenceAndFalseGenderMatch()
    {
        // Arrange: name and estimated year of birth both match perfectly, but the user's
        // self-reported gender conflicts with the runner's.
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Alex",
            LastName = "Rivera",
            EstimatedBirthRange = TestData.BornIn(1990),
            Gender = Gender.Male
        };
        _context.Runners.Add(runner);
        await _context.SaveChangesAsync();

        var user = new ApplicationUser
        {
            Id = "user-1",
            FirstName = "Alex",
            LastName = "Rivera",
            DateOfBirth = new DateOnly(1990, 1, 1),
            Gender = Gender.Female
        };

        // Act
        var matches = await _service.FindMatchesForProfileAsync(user);

        // Assert: the missing 10% gender bonus is the only thing separating this from a full
        // 100% match.
        var match = matches.FirstOrDefault(m => m.RunnerId == runner.RunnerId);
        match.Should().NotBeNull();
        match!.GenderMatch.Should().BeFalse();
        match.Confidence.Should().BeApproximately(0.90, 0.001);
    }

    [Fact]
    public async Task FindMatchesForProfileAsync_GenderMatch_IncreasesConfidenceOverMismatch()
    {
        // Arrange: exact name match plus an estimated-birth-year match (no verified DOB on the
        // runner).
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Alex",
            LastName = "Rivera",
            EstimatedBirthRange = TestData.BornIn(1990),
            Gender = Gender.Female
        };
        _context.Runners.Add(runner);
        await _context.SaveChangesAsync();

        var user = new ApplicationUser
        {
            Id = "user-1",
            FirstName = "Alex",
            LastName = "Rivera",
            DateOfBirth = new DateOnly(1990, 1, 1),
            Gender = Gender.Male // mismatched
        };

        // Act: once with a mismatched gender, once with a matching gender.
        var matchesWithMismatch = await _service.FindMatchesForProfileAsync(user);
        var withMismatch = matchesWithMismatch.FirstOrDefault(m => m.RunnerId == runner.RunnerId);

        user.Gender = Gender.Female;
        var matchesWithMatch = await _service.FindMatchesForProfileAsync(user);
        var withMatch = matchesWithMatch.FirstOrDefault(m => m.RunnerId == runner.RunnerId);

        // Assert
        withMismatch.Should().NotBeNull();
        withMatch.Should().NotBeNull();
        withMismatch!.GenderMatch.Should().BeFalse();
        withMatch!.GenderMatch.Should().BeTrue();
        withMatch.Confidence.Should().BeApproximately(withMismatch.Confidence + 0.10, 0.001);
    }

    [Fact]
    public async Task FindMatchesForProfileAsync_RunnerAlreadyClaimedByAnotherUser_IsExcluded()
    {
        // Arrange
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "Alex",
            LastName = "Rivera",
            DateOfBirth = new DateOnly(1990, 1, 1),
            Gender = Gender.Male
        };
        _context.Runners.Add(runner);
        _context.Users.Add(new ApplicationUser
        {
            Id = "other-user",
            UserName = "other@example.com",
            RunnerId = runner.RunnerId
        });
        await _context.SaveChangesAsync();

        var user = new ApplicationUser
        {
            Id = "user-1",
            FirstName = "Alex",
            LastName = "Rivera",
            DateOfBirth = new DateOnly(1990, 1, 1)
        };

        // Act
        var matches = await _service.FindMatchesForProfileAsync(user);

        // Assert
        matches.Should().NotContain(m => m.RunnerId == runner.RunnerId);
    }

    [Fact]
    public async Task FindMatchesForProfileAsync_PreferredNameMatchesRunner_FoundViaAliasFallback()
    {
        // Arrange: the user's legal name doesn't match, but their preferred name does.
        var runner = new Runner
        {
            RunnerId = Guid.NewGuid(),
            FirstName = "William",
            LastName = "Turner",
            EstimatedBirthRange = TestData.BornIn(1990),
            Gender = Gender.Male
        };
        _context.Runners.Add(runner);
        await _context.SaveChangesAsync();

        var user = new ApplicationUser
        {
            Id = "user-1",
            FirstName = "Will",
            LastName = "T",
            PreferredName = "William Turner",
            DateOfBirth = new DateOnly(1990, 1, 1)
        };

        // Act
        var matches = await _service.FindMatchesForProfileAsync(user);

        // Assert
        matches.Should().Contain(m => m.RunnerId == runner.RunnerId && m.Confidence >= 0.90);
    }

    #endregion

    public void Dispose()
    {
        _context?.Dispose();
    }
}
