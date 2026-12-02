using OmpSimple.Models;

namespace OmpSimple;

public sealed record QuotaBatch(IReadOnlyList<InputRow> Ready, IReadOnlyList<InputRow> Deferred, int RequiredCalls);

public static class QuotaBatchPlanner
{
    public static QuotaBatch Select(
        IReadOnlyList<InputRow> rows,
        IReadOnlyDictionary<string, int> remainingCalls)
    {
        var capacity = remainingCalls.Count == 0 ? 0 : Math.Max(0, remainingCalls.Values.Min());
        var ready = new List<InputRow>();
        var deferred = new List<InputRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiredCalls = 0;

        foreach (var row in rows)
        {
            var (mpn, _) = MpnCleaner.Clean(row.Mpn);
            if (string.IsNullOrWhiteSpace(mpn) ||
                mpn.StartsWith("SMT;", StringComparison.OrdinalIgnoreCase) ||
                row.Mfg.Equals("Common", StringComparison.OrdinalIgnoreCase) ||
                row.Mfg.Equals("UnDefined", StringComparison.OrdinalIgnoreCase))
            {
                ready.Add(row);
                continue;
            }

            var key = $"{row.Mfg.Trim()}\u001f{mpn.Trim()}";
            var newLookup = !seen.Contains(key);

            if (requiredCalls + (newLookup ? 1 : 0) <= capacity)
            {
                ready.Add(row);
                if (newLookup)
                {
                    seen.Add(key);
                    requiredCalls++;
                }
            }
            else
            {
                deferred.Add(row);
            }
        }

        return new QuotaBatch(ready, deferred, requiredCalls);
    }
}
