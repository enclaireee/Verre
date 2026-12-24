namespace Verre.Core.Spotlight;

public readonly record struct FuzzyMatchResult(bool IsMatch, int Score, int[] MatchedIndices)
{
    public static FuzzyMatchResult NoMatch { get; } = new(false, int.MinValue, Array.Empty<int>());
}

/// <summary>
/// High-precision launcher fuzzy scorer inspired by fzf, Raycast, and PowerToys Command Palette.
/// Ranking hierarchy:
/// 1. Exact match
/// 2. Prefix match
/// 3. Word-boundary prefix match (e.g. "chrome" -> "Google Chrome")
/// 4. Contiguous substring match
/// 5. Multi-word token match (e.g. "power shell" -> "Windows PowerShell")
/// 6. Acronym &amp; tight subsequence match (with noise suppression on scattered matches)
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

        // 1. Exact match
        if (string.Equals(q, target, StringComparison.OrdinalIgnoreCase))
        {
            int[] all = new int[tLen];
            for (int i = 0; i < tLen; i++) all[i] = i;
            return new FuzzyMatchResult(true, 1400 - Math.Min(40, tLen), all);
        }

        // 2. Prefix match
        if (target.StartsWith(q, StringComparison.OrdinalIgnoreCase))
        {
            int[] prefix = new int[qLen];
            for (int i = 0; i < qLen; i++) prefix[i] = i;
            return new FuzzyMatchResult(true, 1050 + (qLen * 12) - Math.Min(120, tLen), prefix);
        }

        // 3. Multi-word query (e.g. "vs code", "power shell", "win term")
        if (q.IndexOf(' ') >= 0)
        {
            var multi = MatchMultiToken(q, target);
            if (multi.IsMatch)
                return multi;
        }

        // 4. Word-boundary substring match (e.g. "chrome" in "Google Chrome")
        int subIdx = FindBestSubstringMatch(q, target, out bool atWordBoundary);
        if (subIdx >= 0)
        {
            int[] sub = new int[qLen];
            for (int i = 0; i < qLen; i++) sub[i] = subIdx + i;

            int baseScore = atWordBoundary ? 920 : 720;
            int score = baseScore + (qLen * 12) - Math.Min(100, subIdx * 3) - Math.Min(80, tLen);
            return new FuzzyMatchResult(true, Math.Max(1, score), sub);
        }

        // Single-character queries should only match prefix or substring (already checked above)
        if (qLen == 1)
            return FuzzyMatchResult.NoMatch;

        // 5. Acronym & tight subsequence match
        return MatchSubsequence(q, target);
    }

    private static int FindBestSubstringMatch(string q, string target, out bool atWordBoundary)
    {
        int firstAny = -1;
        int searchFrom = 0;
        while (searchFrom <= target.Length - q.Length)
        {
            int idx = target.IndexOf(q, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) break;

            if (firstAny < 0) firstAny = idx;
            if (IsWordBoundary(target, idx))
            {
                atWordBoundary = true;
                return idx;
            }
            searchFrom = idx + 1;
        }

        atWordBoundary = false;
        return firstAny;
    }

    private static FuzzyMatchResult MatchMultiToken(string query, string target)
    {
        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 2)
            return FuzzyMatchResult.NoMatch;

        var indexSet = new SortedSet<int>();
        int totalScore = 0;

        foreach (string token in tokens)
        {
            var m = Match(token, target);
            if (!m.IsMatch)
                return FuzzyMatchResult.NoMatch;

            totalScore += m.Score;
            foreach (int idx in m.MatchedIndices)
                indexSet.Add(idx);
        }

        int avgScore = totalScore / tokens.Length;
        return new FuzzyMatchResult(true, Math.Max(1, avgScore - 40), indexSet.ToArray());
    }

    private static FuzzyMatchResult MatchSubsequence(string q, string target)
    {
        int qLen = q.Length;
        int tLen = target.Length;

        // First try pure word-initial acronym match (e.g., "vsc" -> "Visual Studio Code", "wt" -> "Windows Terminal")
        var acronym = TryMatchAcronym(q, target);
        if (acronym.IsMatch)
            return acronym;

        int[] indices = new int[qLen];
        int qi = 0;
        int score = 0;
        int consecutive = 0;
        int maxConsecutive = 0;
        int boundaryHits = 0;
        int totalGap = 0;
        int prevMatchIdx = -2;

        for (int ti = 0; ti < tLen && qi < qLen; ti++)
        {
            if (char.ToLowerInvariant(target[ti]) != char.ToLowerInvariant(q[qi]))
                continue;

            // Prefer word-boundary match if available nearby and remaining characters still fit
            if (ti > 0 && !IsWordBoundary(target, ti) && prevMatchIdx != ti - 1)
            {
                int boundaryPos = FindNextWordBoundaryMatch(target, ti + 1, q[qi]);
                if (boundaryPos >= 0 && RemainingCharsFit(q, qi + 1, target, boundaryPos + 1))
                    ti = boundaryPos;
            }

            indices[qi] = ti;
            score += 18;

            bool isBoundary = IsWordBoundary(target, ti);
            if (isBoundary)
            {
                boundaryHits++;
                score += ti == 0 ? 70 : 48;
            }

            if (ti == prevMatchIdx + 1)
            {
                consecutive++;
                if (consecutive > maxConsecutive) maxConsecutive = consecutive;
                score += 26 + (consecutive * 6);
            }
            else
            {
                consecutive = 0;
                if (prevMatchIdx >= 0)
                {
                    int gap = ti - prevMatchIdx - 1;
                    totalGap += gap;
                    score -= Math.Min(28, gap * 4);
                }
            }

            prevMatchIdx = ti;
            qi++;
        }

        if (qi < qLen)
            return FuzzyMatchResult.NoMatch;

        // Anti-noise suppression: reject scattered single-character matches across distant words
        // (true acronyms like "vsc" -> "Visual Studio Code" are already handled by TryMatchAcronym).
        int span = indices[qLen - 1] - indices[0] + 1;
        bool hasAnyBoundary = boundaryHits > 0;

        if (!hasAnyBoundary && totalGap > 0)
            return FuzzyMatchResult.NoMatch;

        // Require at least one consecutive pair of characters in non-acronym subsequence matches
        if (maxConsecutive < 1)
            return FuzzyMatchResult.NoMatch;

        int maxAllowedSpan = Math.Max(qLen * 2 + 2, qLen + (boundaryHits * 3));
        if (span > maxAllowedSpan)
            return FuzzyMatchResult.NoMatch;

        score += Math.Max(0, 60 - ((span - qLen) * 4));
        score -= Math.Min(80, tLen / 2);

        return new FuzzyMatchResult(true, Math.Max(1, score), indices);
    }

    private static FuzzyMatchResult TryMatchAcronym(string q, string target)
    {
        // Collect word-boundary positions
        var boundaries = new List<int>(8);
        for (int i = 0; i < target.Length; i++)
        {
            if (IsWordBoundary(target, i) && char.IsLetterOrDigit(target[i]))
                boundaries.Add(i);
        }

        if (boundaries.Count < q.Length)
            return FuzzyMatchResult.NoMatch;

        int[] matched = new int[q.Length];
        int qi = 0;
        int skippedWords = 0;
        int firstWordIdx = -1;
        int lastWordIdx = -1;

        for (int bi = 0; bi < boundaries.Count && qi < q.Length; bi++)
        {
            int pos = boundaries[bi];
            if (char.ToLowerInvariant(target[pos]) == char.ToLowerInvariant(q[qi]))
            {
                if (firstWordIdx < 0) firstWordIdx = bi;
                else skippedWords += (bi - lastWordIdx - 1);

                lastWordIdx = bi;
                matched[qi++] = pos;
            }
        }

        if (qi < q.Length)
            return FuzzyMatchResult.NoMatch;

        // Require contiguous word-initials for short acronyms (e.g. "vsc" -> "Visual Studio Code"),
        // and anchor to the first word on long multi-word names so random mid-sentence initials don't match.
        int maxSkips = q.Length >= 4 ? 1 : 0;
        if (skippedWords > maxSkips)
            return FuzzyMatchResult.NoMatch;

        if (firstWordIdx > 0 && boundaries.Count > q.Length + 1)
            return FuzzyMatchResult.NoMatch;

        int score = 680 + (q.Length * 18) - (firstWordIdx * 35) - (skippedWords * 90) - Math.Min(60, target.Length / 2);
        return new FuzzyMatchResult(true, Math.Max(1, score), matched);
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
        int limit = Math.Min(target.Length, start + 20);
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
