using System.Globalization;
using System.Text.RegularExpressions;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services.LlmExtraction;

namespace AmrGrandPrix.API.Services.ResultsProcessing;

public class ResultsProcessingService : IResultsProcessingService
{
    private readonly ILogger<ResultsProcessingService> _logger;

    public ResultsProcessingService(ILogger<ResultsProcessingService> logger)
    {
        _logger = logger;
    }

    public async Task<List<ResultRow>> ProcessResultsAsync(List<ExtractedSection> sections)
    {
        _logger.LogInformation("Processing {SectionCount} extracted section(s)", sections.Count);

        var resultRows = new List<ResultRow>();
        int rowNumber  = 0;

        foreach (var section in sections)
        {
            // Resolve section-level gender fallback
            var sectionGender = ParseGender(section.Gender)
                ?? DetectGenderFromSection(section.Name);
            var courseVariant = string.IsNullOrWhiteSpace(section.Course) ? null : section.Course.Trim();

            // Detect batch-wide "Last, First" format as safety net (LLM should convert,
            // but some edge cases may slip through)
            var commaCount = section.Rows.Count(r => r.Name?.Contains(',') == true);
            var useLastFirst = section.Rows.Count > 0 && commaCount * 2 > section.Rows.Count;
            if (useLastFirst)
                _logger.LogInformation("Section '{Section}': detected residual Last,First format", section.Name);

            var splitColumns = SplitColumnsOf(section);
            var sectionStart = resultRows.Count;

            foreach (var row in section.Rows)
            {
                rowNumber++;
                try
                {
                    var resultRow = ProcessSingleRow(row, sectionGender, courseVariant, useLastFirst, rowNumber);
                    AddSplits(resultRow, row, splitColumns);
                    resultRows.Add(resultRow);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error processing row {RowNumber}, skipping", rowNumber);
                    resultRows.Add(new ResultRow
                    {
                        RowNumber = rowNumber,
                        ValidationIssues = new List<ValidationIssue>
                        {
                            new() { Field = "Row", Severity = ValidationSeverity.Error,
                                    Message = $"Failed to process row: {ex.Message}" }
                        }
                    });
                }
            }

            SplitRules.FlagInconsistentSplits(resultRows.GetRange(sectionStart, resultRows.Count - sectionStart));
        }

        FlagMissingPlaces(resultRows);

        _logger.LogInformation("Processed {Count} result rows", resultRows.Count);
        return await Task.FromResult(resultRows);
    }

    /// <summary>
    /// Warn where the places skip numbers (240 then 281), since the LLM may have left those results
    /// out. Can't tell when the end of a list is missing.
    /// </summary>
    private static void FlagMissingPlaces(List<ResultRow> rows)
    {
        foreach (var course in rows.Where(r => r.Place > 0).GroupBy(r => r.CourseVariant?.ToUpperInvariant()))
        {
            // Places are per gender if two genders share one, otherwise across the whole course
            var perGender = course.GroupBy(r => r.Place).Any(p => p.Select(r => r.Gender).Distinct().Count() > 1);
            foreach (var list in course.GroupBy(r => perGender ? r.Gender : null))
            {
                var places = list.GroupBy(r => r.Place!.Value).OrderBy(p => p.Key).ToList();
                var gaps = new List<(ResultRow After, int First, int Last)>();
                var (previous, tied) = (0, 1);
                foreach (var place in places)
                {
                    // After a two-way tie for 5th, the next place is 7th
                    if (place.Key > previous + tied)
                        gaps.Add((place.First(), previous + tied, place.Key - 1));
                    (previous, tied) = (place.Key, place.Count());
                }

                // Mostly gaps: the places aren't a running count of this list
                if (gaps.Sum(g => g.Last - g.First + 1) > places.Count)
                    continue;
                foreach (var (after, first, last) in gaps)
                    after.ValidationIssues.Add(new() { Field = "Place", Severity = ValidationSeverity.Warning,
                        Message = first == last
                            ? $"Place {first} is missing before this result. Check whether the AI left out a row."
                            : $"Places {first}-{last} are missing before this result. Check whether the AI left out rows." });
            }
        }
    }

    /// <summary>
    /// The section's split columns. A trailing "Time" is dropped, since files are inconsistent about
    /// it ("Top" / "Top Time"), and repeated headings are made distinct ("Lap", "Lap (2)").
    /// </summary>
    private static List<(string Label, SplitKind Kind)> SplitColumnsOf(ExtractedSection section)
    {
        var columns = new List<(string Label, SplitKind Kind)>();
        foreach (var split in section.Splits ?? [])
        {
            var heading = Regex.Replace(split.Label?.Trim() ?? "", @"\s+time$", "", RegexOptions.IgnoreCase);
            if (heading.Length == 0)
                heading = $"Split {columns.Count + 1}";
            var label = heading;
            for (var n = 2; columns.Any(c => string.Equals(c.Label, label, StringComparison.OrdinalIgnoreCase)); n++)
                label = $"{heading} ({n})";
            columns.Add((label, string.Equals(split.Kind, "segment", StringComparison.OrdinalIgnoreCase)
                ? SplitKind.Segment
                : SplitKind.Elapsed));
        }
        return columns;
    }

    private static void AddSplits(ResultRow resultRow, ExtractedRow row, List<(string Label, SplitKind Kind)> columns)
    {
        var times = row.Splits ?? [];
        resultRow.Splits = columns
            .Select((c, i) => new ResultRowSplit
            {
                Label = c.Label,
                Kind = c.Kind,
                TimeString = string.IsNullOrWhiteSpace(times.ElementAtOrDefault(i)) ? null : times[i]!.Trim()
            })
            .ToList();

        // Values are matched to columns by position, so a wrong count means some may be misplaced
        if (times.Count > 0 && times.Count != columns.Count)
            resultRow.ValidationIssues.Add(new() { Field = "Splits", Severity = ValidationSeverity.Warning,
                Message = $"The AI read {times.Count} split time(s) for {columns.Count} column(s), so some may be missing or in the wrong column. Check the source." });
    }

    public void AssignVariants(List<ResultRow> rows, IReadOnlyCollection<RaceVariant> seriesVariants)
    {
        foreach (var row in rows)
        {
            var variant = seriesVariants.FirstOrDefault(v => v.Matches(row.CourseVariant));
            if (variant == null)
                continue;
            row.RaceVariantId = variant.RaceVariantId;
            row.CourseVariant = variant.Name;
        }
    }

    public void FlagTimesNotInSource(List<ResultRow> rows, string? sourceText)
    {
        if (string.IsNullOrEmpty(sourceText))
            return;

        // Without leading zero fields, so "0:42:30" and "42:30" are the same time
        static string Number(Match m) => Regex.Replace(m.Value.TrimEnd('.', ','), @"^(?:0+:)*0*(?=\d)", "");
        var sourceTimes = Regex.Matches(sourceText, @"\d[\d:.,]*").Select(Number).ToHashSet();
        // How many clock times ("42:30") the file prints
        var clockTimes = Regex.Count(sourceText, @"(?<![\d:])\d{1,2}:\d{2}(?![\d])");

        FlagMissing(rows.Select(r => (r, r.TimeString)), "Time");
        FlagMissing(rows.SelectMany(r => r.Splits.Select(s => (r, s.TimeString))), "Splits");

        void FlagMissing(IEnumerable<(ResultRow Row, string? TimeString)> times, string field)
        {
            var timed = times
                .Select(t => (t.Row, t.TimeString, Time: Regex.Match(t.TimeString ?? "", @"\d[\d:.,]*")))
                .Where(t => t.Time.Success)
                .ToList();
            var missing = timed.Where(t => !sourceTimes.Contains(Number(t.Time))
                                      // Excel exports of MM:SS can read "45:17:00", which the LLM may tidy up
                                      && !sourceTimes.Contains(Number(t.Time) + ":00")).ToList();

            // If most are missing and the file has too few clock times to have listed them, it writes
            // times in a form the LLM had to convert, so a difference says nothing about any one row.
            // Otherwise the LLM changed them all (e.g. added an hour to every finish).
            if (missing.Count * 2 > timed.Count && clockTimes < timed.Count)
                return;

            foreach (var (row, timeString, _) in missing)
                row.ValidationIssues.Add(new() { Field = field, Severity = ValidationSeverity.Warning,
                                                 Message = $"\"{timeString}\" isn't in the uploaded file, so the AI may have misread it. Check the source." });
        }
    }

    private ResultRow ProcessSingleRow(
        ExtractedRow row, Gender? sectionGender, string? courseVariant, bool useLastFirst, int rowNumber)
    {
        var name = row.Name?.Trim() ?? string.Empty;

        // Safety-net "Last, First" → "First Last" conversion
        if (useLastFirst && name.Contains(','))
        {
            var parts = name.Split(',', 2);
            name = $"{parts[1].Trim()} {parts[0].Trim()}";
        }

        var status = ParseStatus(row.Status);

        var resultRow = new ResultRow
        {
            RowNumber   = rowNumber,
            Name        = name,
            Age         = row.Age,
            AgeCategory = row.Age.HasValue ? null : NormalizeAgeCategory(row.AgeCategory),
            Place       = row.Place,
            TimeString  = row.TimeString,
            Time        = ParseTime(row.TimeString),
            Gender      = ParseGender(row.Gender) ?? sectionGender,
            Status      = status,
            Notes       = row.Notes,
            CourseVariant = courseVariant
        };

        resultRow.ValidationIssues = ValidateRow(resultRow);
        return resultRow;
    }

    public TimeSpan? ParseTime(string? timeString)
    {
        if (string.IsNullOrWhiteSpace(timeString))
            return null;

        var trimmed = timeString.Trim().ToUpperInvariant();

        if (trimmed is "DNF" or "DNS" or "DQ" or "N/A" or "NA")
            return null;

        // Strip annotation characters (*, #, †, CR, WR, PR, AR)
        trimmed = Regex.Replace(trimmed, @"[*#†‡]|CR$|WR$|PR$|AR$", "").Trim();
        trimmed = Regex.Replace(trimmed, @"\s+", "");

        // Replace comma-decimal separator ("1:27:12,8" → "1:27:12.8")
        trimmed = Regex.Replace(trimmed, @"(\d+:\d{2}:\d{2}),(\d+)$", "$1.$2");
        trimmed = Regex.Replace(trimmed, @"(\d+:\d{2}),(\d+)$",        "$1.$2");

        if (TimeSpan.TryParse(trimmed, out var ts))
            return ts;

        // H:MM:SS[.fff]
        var m1 = Regex.Match(trimmed, @"^(\d{1,2}):(\d{2}):(\d{2})(?:\.(\d+))?$");
        if (m1.Success)
        {
            var ms = m1.Groups[4].Success
                ? int.Parse(m1.Groups[4].Value.PadRight(3, '0')[..3], CultureInfo.InvariantCulture)
                : 0;
            return new TimeSpan(0, int.Parse(m1.Groups[1].Value, CultureInfo.InvariantCulture),
                                   int.Parse(m1.Groups[2].Value, CultureInfo.InvariantCulture),
                                   int.Parse(m1.Groups[3].Value, CultureInfo.InvariantCulture), ms);
        }

        // MM:SS[.fff]
        var m2 = Regex.Match(trimmed, @"^(\d{1,3}):(\d{2})(?:\.(\d+))?$");
        if (m2.Success)
        {
            var ms = m2.Groups[3].Success
                ? int.Parse(m2.Groups[3].Value.PadRight(3, '0')[..3], CultureInfo.InvariantCulture)
                : 0;
            return new TimeSpan(0, 0, int.Parse(m2.Groups[1].Value, CultureInfo.InvariantCulture),
                                         int.Parse(m2.Groups[2].Value, CultureInfo.InvariantCulture), ms);
        }

        // Bare seconds
        if (int.TryParse(trimmed, out var secs))
            return TimeSpan.FromSeconds(secs);

        _logger.LogWarning("Unable to parse time string: '{TimeString}'", timeString);
        return null;
    }

    public Gender? DetectGenderFromSection(string? sectionHeader)
    {
        if (string.IsNullOrWhiteSpace(sectionHeader))
            return null;

        var upper = sectionHeader.ToUpperInvariant();

        if ((upper.Contains("MALE") && !upper.Contains("FEMALE")) ||
            (upper.Contains("MEN")  && !upper.Contains("WOMEN"))  ||
             upper.Contains("MAN")  ||
             upper.Contains("BOYS"))
            return Gender.Male;

        if (upper.Contains("FEMALE") || upper.Contains("WOMEN") ||
            upper.Contains("WOMAN")  || upper.Contains("GIRLS"))
            return Gender.Female;

        return null;
    }

    public List<ValidationIssue> ValidateRow(ResultRow row)
    {
        var issues = new List<ValidationIssue>();

        if (string.IsNullOrWhiteSpace(row.Name))
            issues.Add(new() { Field = "Name", Severity = ValidationSeverity.Error, Message = "Name is required" });

        // A missing age isn't an issue: many results don't list one. On save the result takes the
        // matched runner's age if known, otherwise it's left out of the age divisions.
        if (row.Age is < 5 or > 100)
            issues.Add(new() { Field = "Age", Severity = ValidationSeverity.Warning,
                               Message = $"Age {row.Age} is outside typical range (5-100)" });

        if (!row.Gender.HasValue)
            issues.Add(new() { Field = "Gender", Severity = ValidationSeverity.Warning, Message = "Gender is missing" });

        if (row.Status == ResultStatus.Finished)
        {
            if (!row.Time.HasValue)
                issues.Add(new() { Field = "Time", Severity = ValidationSeverity.Error,
                                   Message = "Finish time is required for completed results" });
            else if (row.Time.Value.TotalHours > GrandPrixConstants.MaxPlausibleRaceHours)
                issues.Add(new() { Field = "Time", Severity = ValidationSeverity.Warning,
                                   Message = $"Finish time exceeds {GrandPrixConstants.MaxPlausibleRaceHours} hours - AMR races rarely take this long; " +
                                             "this often means the LLM misread a MM:SS time as H:MM:SS. Check the source and use \"Shift Fields\" on the Time cell if needed." });
        }

        if (row.Status == ResultStatus.Finished && !row.Place.HasValue)
            issues.Add(new() { Field = "Place", Severity = ValidationSeverity.Info,
                               Message = "Place is missing for finished result" });

        return issues;
    }

    private static Gender? ParseGender(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.ToUpperInvariant().Trim() switch
        {
            "M" or "MALE" or "MAN" or "BOY"         => Gender.Male,
            "F" or "FEMALE" or "WOMAN" or "GIRL"    => Gender.Female,
            "NB" or "NONBINARY" or "NON-BINARY" or "X" => Gender.Nonbinary,
            _ => null
        };
    }

    private static string? NormalizeAgeCategory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        var match = GrandPrixConstants.AgeCategories
            .FirstOrDefault(c => string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));

        return match?.Name; // null if the LLM produced a category name we don't recognize
    }

    private static ResultStatus ParseStatus(string? value) =>
        value?.ToUpperInvariant().Trim() switch
        {
            "DNF" => ResultStatus.DNF,
            "DNS" => ResultStatus.DNS,
            "DQ"  => ResultStatus.DQ,
            _     => ResultStatus.Finished
        };
}
