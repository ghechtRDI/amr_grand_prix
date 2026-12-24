using Microsoft.EntityFrameworkCore;
using AmrGrandPrix.API.Data;

namespace AmrGrandPrix.API.Services.Ask;

/// <summary>The runner the signed-in user's account is linked to (through an approved claim).</summary>
public record Asker(Guid RunnerId, string Name);

/// <summary>One entry of a tool's <c>runners</c> list and everyone it matches.</summary>
public record RunnerMatch(string Label, IReadOnlyDictionary<Guid, string> Runners);

/// <summary>Resolves the model's <c>runners</c> lists, where "me" is the person asking.</summary>
public static class RunnerFilter
{
    public const string Me = "me";
    public const int MaxRunners = 5;

    /// <summary>One match per entry, or an empty list when there is no runner filter.</summary>
    public static async Task<List<RunnerMatch>> ResolveAsync(
        SearchDbContext db, IReadOnlyList<string>? runners, Asker? asker, CancellationToken ct = default)
    {
        var matches = new List<RunnerMatch>();
        if ((runners?.Count ?? 0) > MaxRunners)
            throw new ResultSearchException($"runners can list at most {MaxRunners} people.");

        foreach (var entry in runners ?? [])
        {
            var words = (entry ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
                throw new ResultSearchException("A name in runners is empty.");
            if (words is [Me])
            {
                if (asker is null)
                    throw new ResultSearchException(
                        "The person asking has no linked runner profile, so \"me\" can't be searched. " +
                        "Tell them they can claim their results on their Profile page.");
                matches.Add(new RunnerMatch(asker.Name, new Dictionary<Guid, string> { [asker.RunnerId] = asker.Name }));
                continue;
            }

            var query = db.Results.AsNoTracking();
            foreach (var word in words)
                query = query.Where(r => r.RunnerName.ToLower().Contains(word));
            var found = await query.Select(r => new { r.RunnerId, r.RunnerName }).Distinct().ToListAsync(ct);
            if (found.Count == 0)
                throw new ResultSearchException($"Nobody named \"{entry!.Trim()}\" has results.");
            matches.Add(new RunnerMatch(entry!.Trim(), found.DistinctBy(r => r.RunnerId).ToDictionary(r => r.RunnerId, r => r.RunnerName)));
        }
        return matches;
    }

    public static List<Guid> Ids(IEnumerable<RunnerMatch> matches) =>
        matches.SelectMany(m => m.Runners.Keys).Distinct().ToList();

    /// <summary>
    /// Warnings for the model about names that matched several runners, or nobody, among the
    /// results that passed the other filters.
    /// </summary>
    public static List<string> Notes(IEnumerable<RunnerMatch> matches, IReadOnlySet<Guid> found)
    {
        var notes = new List<string>();
        foreach (var match in matches)
        {
            var names = match.Runners.Where(r => found.Contains(r.Key)).Select(r => r.Value).Order().ToList();
            if (names.Count == 0)
                notes.Add($"Nothing matches these filters for {match.Label}.");
            else if (names.Count > 1)
                notes.Add($"{names.Count} different runners match \"{match.Label}\": {string.Join(", ", names.Take(10))}");
        }
        return notes;
    }

    public static string Describe(IReadOnlyList<RunnerMatch> matches) =>
        $"{(matches.Count == 1 ? "Runner" : "Runners")}: {string.Join(", ", matches.Select(m => m.Label))}";
}
