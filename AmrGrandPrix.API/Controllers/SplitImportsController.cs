using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services.LlmExtraction;
using AmrGrandPrix.API.Services.ResultsProcessing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AmrGrandPrix.API.Controllers;

/// <summary>
/// Adds split times to results that are already saved, by reading their file again. Only split
/// times are written: places, finish times and points can't change, so it works for finalized
/// Grand Prix years too. Extraction runs as for any upload (poll GET api/results/upload/{id}).
/// </summary>
[ApiController]
[Route("api/results")]
[Authorize(Roles = "Admin,Manager")]
public class SplitImportsController : ControllerBase
{
    private const long MaxFileBytes = 10 * 1024 * 1024;

    private readonly ApplicationDbContext _context;
    private readonly ILlmExtractionService _llmExtractionService;
    private readonly IResultsProcessingService _resultsProcessingService;
    private readonly IRunnerMatchingService _runnerMatchingService;
    private readonly ExtractionJobs _extractionJobs;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SplitImportsController> _logger;

    public SplitImportsController(
        ApplicationDbContext context,
        ILlmExtractionService llmExtractionService,
        IResultsProcessingService resultsProcessingService,
        IRunnerMatchingService runnerMatchingService,
        ExtractionJobs extractionJobs,
        UserManager<ApplicationUser> userManager,
        ILogger<SplitImportsController> logger)
    {
        _context = context;
        _llmExtractionService = llmExtractionService;
        _resultsProcessingService = resultsProcessingService;
        _runnerMatchingService = runnerMatchingService;
        _extractionJobs = extractionJobs;
        _userManager = userManager;
        _logger = logger;
    }

    /// <summary>
    /// Start reading split times for a saved upload's race: from <paramref name="file"/>, or
    /// without one, from the text kept when it was uploaded. Either way the request must be a
    /// (non-empty) multipart form, since taking a file makes that the only accepted content type.
    /// </summary>
    [HttpPost("batch/{batchId:guid}/splits")]
    [ProducesResponseType(typeof(UploadAcceptedResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UploadAcceptedResponse>> Start(Guid batchId, IFormFile? file, CancellationToken ct)
    {
        var source = await _context.UploadBatches
            .Include(b => b.Race!).ThenInclude(r => r.RaceVariant).ThenInclude(v => v.RaceSeries).ThenInclude(s => s.Variants)
            .FirstOrDefaultAsync(b => b.UploadBatchId == batchId, ct);
        if (source == null)
            return NotFound(new { message = $"Upload batch {batchId} not found" });
        if (source.Race == null || source.Status != UploadStatus.Saved)
            return BadRequest(new { message = "Splits can only be added to results that have been saved" });

        var variants = source.Race.RaceVariant.RaceSeries.Variants;
        var batch = new UploadBatch
        {
            UploadBatchId = Guid.NewGuid(),
            RaceId        = source.RaceId,
            SplitsOnly    = true,
            FileName      = source.FileName,
            FileType      = source.FileType,
            UploadedAt    = DateTime.UtcNow,
            Status        = UploadStatus.Extracting,
            KnownVariants = variants.Count > 1
                ? variants.OrderBy(v => v.DisplayOrder).Select(v => v.Name).ToList()
                : []
        };

        if (file != null)
        {
            if (file.Length == 0)
                return BadRequest(new { message = "The file is empty" });
            if (file.Length > MaxFileBytes)
                return BadRequest(new { message = "File size exceeds 10MB limit" });
            batch.FileName = file.FileName;
            batch.FileType = Path.GetExtension(file.FileName).ToLowerInvariant() switch
            {
                ".pdf" => FileType.PDF,
                ".xlsx" or ".xls" => FileType.Excel,
                _ => FileType.CSV
            };
            try
            {
                using var stream = file.OpenReadStream();
                batch.ExtractedText = await _llmExtractionService.ExtractTextAsync(stream, file.FileName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Couldn't read the text of {FileName}", file.FileName);
                return BadRequest(new { message = $"Couldn't read this file: {ex.Message}" });
            }
            if (string.IsNullOrWhiteSpace(batch.ExtractedText))
                return BadRequest(new { message = "No text could be read from this file. If it's a scanned PDF, use a CSV or Excel version instead." });
        }
        else
        {
            // An upload covering several races keeps its text on one race's batch. Of those with
            // text, one that kept its column spacing is best.
            batch.ExtractedText = await _context.UploadBatches
                .Where(b => b.FileName == source.FileName && b.ExtractedText != null && b.Race != null &&
                            b.Race.Year == source.Race.Year &&
                            b.Race.RaceVariant.RaceSeriesId == source.Race.RaceVariant.RaceSeriesId)
                .OrderByDescending(b => b.ExtractedText!.Contains(StoredText.ColumnGap))
                .ThenByDescending(b => b.UploadedAt)
                .Select(b => b.ExtractedText)
                .FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(batch.ExtractedText))
                return BadRequest(new { message = "This upload's text wasn't kept. Choose the original file instead." });
        }

        batch.ExpectedRows = ResultRowEstimator.Estimate(batch.ExtractedText);
        batch.UploadedBy = (await _userManager.GetUserAsync(User))?.Id ?? "system";
        _context.UploadBatches.Add(batch);
        await _context.SaveChangesAsync(ct);
        _extractionJobs.Enqueue(batch.UploadBatchId);

        _logger.LogInformation("Reading splits for race {RaceId} from {Source}; queued as batch {BatchId}",
            batch.RaceId, file != null ? "an uploaded file" : "stored text", batch.UploadBatchId);
        return Accepted(new UploadAcceptedResponse { UploadBatchId = batch.UploadBatchId, ExpectedRows = batch.ExpectedRows });
    }

    /// <summary>The split times read, paired with the saved results they belong to.</summary>
    [HttpGet("splits/{batchId:guid}")]
    [ProducesResponseType(typeof(SplitImportPreview), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SplitImportPreview>> Preview(Guid batchId)
    {
        var (batch, error) = await LoadPendingAsync(batchId);
        if (batch == null)
            return error!;

        var races = await RacesCoveredBy(batch.Race!)
            .Include(r => r.RaceVariant).ThenInclude(v => v.RaceSeries).ThenInclude(s => s.Variants)
            .Include(r => r.RaceVariant).ThenInclude(v => v.Splits)
            .Include(r => r.Results).ThenInclude(r => r.Runner)
            .AsSplitQuery().AsNoTrackingWithIdentityResolution()
            .ToListAsync();
        var raceIds = races.Select(r => r.RaceId).ToList();
        var withSplits = (await _context.RaceResultSplits
                .Where(s => raceIds.Contains(s.Result.RaceId))
                .Select(s => new { s.Result.RaceId, s.ResultId }).Distinct()
                .ToListAsync())
            .CountBy(s => s.RaceId).ToDictionary();

        var rows = await _resultsProcessingService.ProcessResultsAsync(
            _llmExtractionService.RehydrateSections(batch.RawLlmJson ?? "{}", batch.FileName));
        _resultsProcessingService.FlagTimesNotInSource(rows, batch.ExtractedText);

        var pairs = SplitImportMatcher.Match(rows, races.SelectMany(r => r.Results).ToList(),
            _runnerMatchingService.CalculateNameSimilarity, _resultsProcessingService.ParseTime);
        var pairsByRace = pairs.Where(p => HasSplitTime(p.Row.Splits)).ToLookup(p => p.Result.RaceId);
        var pairedRows = pairs.Select(p => p.Row).ToHashSet();

        return Ok(new SplitImportPreview
        {
            UploadBatchId = batchId,
            FileName = batch.FileName,
            RaceName = batch.Race!.RaceVariant.RaceSeries.Name,
            Year = batch.Race.Year,
            Races = races
                .OrderBy(r => r.RaceVariant.DisplayOrder)
                .Where(r => pairsByRace.Contains(r.RaceId))
                .Select(r => new SplitImportRace
                {
                    RaceId = r.RaceId,
                    RaceName = RaceProjections.DisplayName(r),
                    ResultCount = r.Results.Count,
                    ResultsWithSplits = withSplits.GetValueOrDefault(r.RaceId),
                    CourseSplits = r.RaceVariant.Splits.OrderBy(s => s.DisplayOrder)
                        .Select(s => new SplitImportCourseSplit { Name = s.Name, Aliases = s.Aliases, Kind = s.Kind })
                        .ToList(),
                    // In the file's order
                    Rows = pairsByRace[r.RaceId].OrderBy(p => p.Row.RowNumber).Select(ToDto).ToList()
                })
                .ToList(),
            Unmatched = rows.Where(r => !pairedRows.Contains(r) && !string.IsNullOrWhiteSpace(r.Name))
                .Select(r => new SplitImportUnmatchedRow
                {
                    Name = r.Name, Place = r.Place, Time = r.TimeString, Status = r.Status, Course = r.CourseVariant
                })
                .ToList()
        });
    }

    /// <summary>
    /// Save the reviewed split times. A time already saved for the same split is replaced; a split
    /// the request has no time for is left as it is.
    /// </summary>
    [HttpPost("splits/{batchId:guid}")]
    [ProducesResponseType(typeof(SaveSplitImportResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SaveSplitImportResponse>> Save(Guid batchId, [FromBody] SaveSplitImportRequest request)
    {
        var (batch, error) = await LoadPendingAsync(batchId);
        if (batch == null)
            return error!;
        if (request.Races.Select(r => r.RaceId).Distinct().Count() != request.Races.Count)
            return BadRequest(new { message = "Each race can only be listed once" });

        var updated = 0;
        // Everything is written by the one SaveChanges at the end, so an error saves nothing
        foreach (var requested in request.Races)
        {
            var race = await RacesCoveredBy(batch.Race!)
                .Include(r => r.Results).ThenInclude(r => r.Runner)
                .Include(r => r.Results).ThenInclude(r => r.Splits)
                .AsSplitQuery()
                .FirstOrDefaultAsync(r => r.RaceId == requested.RaceId);
            if (race == null)
                return BadRequest(new { message = "This file isn't for that race" });

            var results = race.Results.ToDictionary(r => r.ResultId);
            var rows = new List<ResultRow>();
            var seen = new HashSet<Guid>();
            foreach (var row in requested.Rows)
            {
                if (!results.TryGetValue(row.ResultId, out var result))
                    return BadRequest(new { message = "Some of these results have been deleted since. Reload the page and try again." });
                if (!seen.Add(row.ResultId))
                    return BadRequest(new { message = $"{result.Runner.FirstName} {result.Runner.LastName} is listed twice" });
                rows.Add(new ResultRow { Name = $"{result.Runner.FirstName} {result.Runner.LastName}", Splits = row.Splits });
            }

            var (splitsByLabel, splitError) = await SplitColumnResolver.ResolveAsync(
                _context, race.RaceVariantId, rows, requested.SplitColumns);
            if (splitError != null)
                return BadRequest(new { message = splitError });

            foreach (var row in requested.Rows)
            {
                var result = results[row.ResultId];
                var any = false;
                foreach (var split in row.Splits)
                {
                    if (!splitsByLabel.TryGetValue(split.Label, out var courseSplit) ||
                        SplitRules.ParseTime(split.TimeString) is not { } time)
                        continue;
                    any = true;
                    if (result.Splits.FirstOrDefault(s => s.RaceVariantSplitId == courseSplit.RaceVariantSplitId) is { } existing)
                        existing.Time = time;
                    else
                        _context.RaceResultSplits.Add(new RaceResultSplit
                        {
                            RaceResultSplitId  = Guid.NewGuid(),
                            ResultId           = result.ResultId,
                            RaceVariantSplitId = courseSplit.RaceVariantSplitId,
                            Time               = time
                        });
                }
                if (any)
                    updated++;
            }
        }

        if (updated == 0)
            return BadRequest(new { message = "There are no split times to save" });

        batch.Status = UploadStatus.Saved;
        await _context.SaveChangesAsync();
        _logger.LogInformation("Added splits to {Count} results from batch {BatchId}", updated, batchId);
        return Ok(new SaveSplitImportResponse { ResultsUpdated = updated });
    }

    private async Task<(UploadBatch? Batch, ActionResult? Error)> LoadPendingAsync(Guid batchId)
    {
        var batch = await _context.UploadBatches
            .Include(b => b.Race!).ThenInclude(r => r.RaceVariant).ThenInclude(v => v.RaceSeries)
            .FirstOrDefaultAsync(b => b.UploadBatchId == batchId);
        if (batch is not { SplitsOnly: true, Race: not null })
            return (null, NotFound(new { message = "These split times weren't found" }));
        return batch.Status switch
        {
            UploadStatus.Pending => (batch, null),
            UploadStatus.Saved => (null, BadRequest(new { message = "These split times have already been saved" })),
            _ => (null, BadRequest(new { message = "The file hasn't been read yet" }))
        };
    }

    /// <summary>One file often holds the whole event (e.g. adults and juniors), so splits go to every race of that year.</summary>
    private IQueryable<Race> RacesCoveredBy(Race race) =>
        _context.Races.Where(r => r.Year == race.Year && r.RaceVariant.RaceSeriesId == race.RaceVariant.RaceSeriesId);

    private static bool HasSplitTime(IEnumerable<ResultRowSplit> splits) =>
        splits.Any(s => !string.IsNullOrWhiteSpace(s.TimeString));

    private static SplitImportRow ToDto(SplitImportMatcher.Pair pair) => new()
    {
        ResultId = pair.Result.ResultId,
        RunnerName = $"{pair.Result.Runner.FirstName} {pair.Result.Runner.LastName}",
        Place = pair.Result.Place,
        Gender = pair.Result.Gender,
        Time = pair.Result.Time,
        Status = pair.Result.Status,
        FileName = pair.Row.Name,
        FileTime = pair.Row.TimeString,
        CheckReason = pair.CheckReason,
        Warnings = pair.Row.ValidationIssues.Where(i => i.Field == "Splits").Select(i => i.Message).ToList(),
        Splits = pair.Row.Splits
    };
}
