namespace Verre.Core.Spotlight;

public readonly record struct FuzzyMatchResult(bool IsMatch, int Score, int[] MatchedIndices)
{
    public static FuzzyMatchResult NoMatch { get; } = new(false, int.MinValue, Array.Empty<int>());
}

/// <summary>
/// High-speed subsequence fuzzy scorer tuned for launchers (prefix, word-boundary,
/// camelCase, acronym, and consecutive run boosts with exact highlight indices).
/// </summary>
public static class FuzzyMatcher
{
    public static FuzzyMatchResult Match(string? query, string? target)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new FuzzyMatchResult(true, 0, Array.Empty<int>());

        if (string.IsNullOrWhiteSpace(target))
            return FuzzyMatchResult.NoMatch;

        string q = query.Trim();
        int qLen = q.Length;
        int tLen = target.Length;
        if (qLen > tLen)
            return FuzzyMatchResult.NoMatch;

        // Fast exact match check
        if (string.Equals(q, target, StringComparison.OrdinalIgnoreCase))
        {
            int[] all = new int[tLen];
            for (int i = 0; i < tLen; i++) all[i] = i;
            return new FuzzyMatchResult(true, 1200 - tLen, all);
        }

        // Fast prefix match check
        if (target.StartsWith(q, StringComparison.OrdinalIgnoreCase))
        {
            int[] prefix = new int[qLen];
            for (int i = 0; i < qLen; i++) prefix[i] = i;
            return new FuzzyMatchResult(true, 820 + (qLen * 12) - Math.Min(120, tLen), prefix);
        }

        // Subsequence match preferring word boundaries and consecutive runs
        int[] indices = new int[qLen];
        int qi = 0;
        int score = 0;
        int consecutive = 0;
        int prevMatchIdx = -2;

        for (int ti = 0; ti < tLen && qi < qLen; ti++)
        {
            if (char.ToLowerInvariant(target[ti]) != char.ToLowerInvariant(q[qi]))
                continue;

            // Look ahead slightly to prefer a word-boundary match over mid-word if available soon
            if (ti > 0 && !IsWordBoundary(target, ti) && prevMatchIdx != ti - 1)
            {
                int boundaryPos = FindNextWordBoundaryMatch(target, ti + 1, q[qi]);
                if (boundaryPos >= 0 && RemainingCharsFit(q, qi + 1, target, boundaryPos + 1))
                    ti = boundaryPos;
            }

            indices[qi] = ti;
            score += 18;

            if (ti == 0)
                score += 65;

            if (ti == prevMatchIdx + 1)
            {
                consecutive++;
                score += 24 + (consecutive * 6);
            }
            else
            {
                consecutive = 0;
                if (prevMatchIdx >= 0)
                    score -= Math.Min(18, ti - prevMatchIdx - 1);
            }

            if (IsWordBoundary(target, ti))
                score += 48;

            prevMatchIdx = ti;
            qi++;
        }

        if (qi < qLen)
            return FuzzyMatchResult.NoMatch;

        // Bonus for compact match span and concise target
        int span = indices[qLen - 1] - indices[0] + 1;
        score += Math.Max(0, 60 - ((span - qLen) * 3));
        score -= Math.Min(80, tLen / 2);

        return new FuzzyMatchResult(true, Math.Max(1, score), indices);
    }

    private static bool IsWordBoundary(string s, int index)
    {
        if (index == 0) return true;
        char prev = s[index - 1];
        char cur = s[index];
        if (prev is ' ' or '-' or '_' or '.' or '\\' or '/' or '(' or '[')
            return true;
        return char.IsLower(prev) && char.IsUpper(cur);
    }

    private static int FindNextWordBoundaryMatch(string target, int start, char queryChar)
    {
        char lower = char.ToLowerInvariant(queryChar);
        int limit = Math.Min(target.Length, start + 24);
        for (int i = start; i < limit; i++)
        {
            if (IsWordBoundary(target, i) && char.ToLowerInvariant(target[i]) == lower)
                return i;
        }
        return -1;
    }

    private static bool RemainingCharsFit(string q, int qi, string target, int ti)
    {
        while (qi < q.Length && ti < target.Length)
        {
            if (char.ToLowerInvariant(target[ti]) == char.ToLowerInvariant(q[qi]))
                qi++;
            ti++;
        }
        return qi == q.Length;
    }
}
