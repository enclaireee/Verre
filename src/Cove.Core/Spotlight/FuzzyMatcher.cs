namespace Cove.Core.Spotlight;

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

        ReadOnlySpan<char> q = query.AsSpan().Trim();
        ReadOnlySpan<char> t = target.AsSpan();
        int qLen = q.Length;
        int tLen = t.Length;
        if (qLen > tLen)
            return FuzzyMatchResult.NoMatch;

        // 1. Exact match
        if (q.Equals(t, StringComparison.OrdinalIgnoreCase))
        {
            int[] all = new int[tLen];
            for (int i = 0; i < tLen; i++) all[i] = i;
            return new FuzzyMatchResult(true, 1400 - Math.Min(40, tLen), all);
        }

        // 2. Prefix match
        if (t.StartsWith(q, StringComparison.OrdinalIgnoreCase))
        {
            int[] prefix = new int[qLen];
            for (int i = 0; i < qLen; i++) prefix[i] = i;
            return new FuzzyMatchResult(true, 1050 + (qLen * 12) - Math.Min(120, tLen), prefix);
        }

        // 3. Multi-word query (e.g. "vs code", "power shell", "win term")
        if (q.IndexOf(' ') >= 0)
        {
            var multi = MatchMultiToken(q, t);
            if (multi.IsMatch)
                return multi;
        }

        // 4. Word-boundary substring, acronym, & tight subsequence (zero heap allocations on miss)
        Span<int> matchedBuf = qLen <= 64 ? stackalloc int[qLen] : new int[qLen];
        if (!TryMatchSubstringOrFuzzy(q, t, matchedBuf, out int matchCount, out int score))
            return FuzzyMatchResult.NoMatch;

        return new FuzzyMatchResult(true, score, matchedBuf[..matchCount].ToArray());
    }

    private static bool TryMatchSingleToken(
        ReadOnlySpan<char> q,
        ReadOnlySpan<char> target,
        Span<int> outIndices,
        out int matchCount,
        out int score)
    {
        int qLen = q.Length;
        int tLen = target.Length;
        if (qLen == 0)
        {
            matchCount = 0;
            score = 0;
            return true;
        }

        if (qLen > tLen)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        // 1. Exact match
        if (q.Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < tLen; i++) outIndices[i] = i;
            matchCount = tLen;
            score = 1400 - Math.Min(40, tLen);
            return true;
        }

        // 2. Prefix match
        if (target.StartsWith(q, StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < qLen; i++) outIndices[i] = i;
            matchCount = qLen;
            score = 1050 + (qLen * 12) - Math.Min(120, tLen);
            return true;
        }

        return TryMatchSubstringOrFuzzy(q, target, outIndices, out matchCount, out score);
    }

    private static bool TryMatchSubstringOrFuzzy(
        ReadOnlySpan<char> q,
        ReadOnlySpan<char> target,
        Span<int> outIndices,
        out int matchCount,
        out int score)
    {
        int qLen = q.Length;
        int tLen = target.Length;

        // Word-boundary substring match (e.g. "chrome" in "Google Chrome")
        int subIdx = FindBestSubstringMatch(q, target, out bool atWordBoundary);
        if (subIdx >= 0)
        {
            for (int i = 0; i < qLen; i++) outIndices[i] = subIdx + i;
            int baseScore = atWordBoundary ? 920 : 720;
            score = Math.Max(1, baseScore + (qLen * 12) - Math.Min(100, subIdx * 3) - Math.Min(80, tLen));
            matchCount = qLen;
            return true;
        }

        // Single-character queries should only match prefix or substring (already checked above)
        if (qLen == 1)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        // Acronym & tight subsequence match
        return TryMatchSubsequence(q, target, outIndices, out matchCount, out score);
    }

    private static int FindBestSubstringMatch(ReadOnlySpan<char> q, ReadOnlySpan<char> target, out bool atWordBoundary)
    {
        int firstAny = -1;
        int searchFrom = 0;
        int maxStart = target.Length - q.Length;
        while (searchFrom <= maxStart)
        {
            int rel = target[searchFrom..].IndexOf(q, StringComparison.OrdinalIgnoreCase);
            if (rel < 0) break;

            int idx = searchFrom + rel;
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

    private static FuzzyMatchResult MatchMultiToken(ReadOnlySpan<char> query, ReadOnlySpan<char> target)
    {
        // Fast check for at least 2 non-empty tokens without string.Split allocations
        int tokenCount = 0;
        int scan = 0;
        while (scan < query.Length)
        {
            while (scan < query.Length && query[scan] == ' ') scan++;
            if (scan >= query.Length) break;
            tokenCount++;
            while (scan < query.Length && query[scan] != ' ') scan++;
        }

        if (tokenCount < 2)
            return FuzzyMatchResult.NoMatch;

        int tLen = target.Length;
        Span<bool> hitMask = tLen <= 256 ? stackalloc bool[tLen] : new bool[tLen];
        hitMask.Clear();

        Span<int> tokenBuf = query.Length <= 64 ? stackalloc int[query.Length] : new int[query.Length];
        int totalScore = 0;
        int pos = 0;

        while (pos < query.Length)
        {
            while (pos < query.Length && query[pos] == ' ') pos++;
            if (pos >= query.Length) break;

            int start = pos;
            while (pos < query.Length && query[pos] != ' ') pos++;
            ReadOnlySpan<char> token = query[start..pos];

            if (!TryMatchSingleToken(token, target, tokenBuf, out int tokCount, out int tokScore))
                return FuzzyMatchResult.NoMatch;

            totalScore += tokScore;
            for (int k = 0; k < tokCount; k++)
                hitMask[tokenBuf[k]] = true;
        }

        int uniqueCount = 0;
        for (int i = 0; i < tLen; i++)
        {
            if (hitMask[i]) uniqueCount++;
        }

        int[] merged = new int[uniqueCount];
        int writeIdx = 0;
        for (int i = 0; i < tLen; i++)
        {
            if (hitMask[i]) merged[writeIdx++] = i;
        }

        int avgScore = totalScore / tokenCount;
        return new FuzzyMatchResult(true, Math.Max(1, avgScore - 40), merged);
    }

    private static bool TryMatchSubsequence(
        ReadOnlySpan<char> q,
        ReadOnlySpan<char> target,
        Span<int> outIndices,
        out int matchCount,
        out int score)
    {
        int qLen = q.Length;
        int tLen = target.Length;

        // First try pure word-initial acronym match (e.g., "vsc" -> "Visual Studio Code", "wt" -> "Windows Terminal")
        if (TryMatchAcronym(q, target, outIndices, out matchCount, out score))
            return true;

        int qi = 0;
        int curScore = 0;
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

            outIndices[qi] = ti;
            curScore += 18;

            bool isBoundary = IsWordBoundary(target, ti);
            if (isBoundary)
            {
                boundaryHits++;
                curScore += ti == 0 ? 70 : 48;
            }

            if (ti == prevMatchIdx + 1)
            {
                consecutive++;
                if (consecutive > maxConsecutive) maxConsecutive = consecutive;
                curScore += 26 + (consecutive * 6);
            }
            else
            {
                consecutive = 0;
                if (prevMatchIdx >= 0)
                {
                    int gap = ti - prevMatchIdx - 1;
                    totalGap += gap;
                    curScore -= Math.Min(28, gap * 4);
                }
            }

            prevMatchIdx = ti;
            qi++;
        }

        if (qi < qLen)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        // Anti-noise suppression: reject scattered single-character matches across distant words
        // (true acronyms like "vsc" -> "Visual Studio Code" are already handled by TryMatchAcronym).
        int span = outIndices[qLen - 1] - outIndices[0] + 1;
        bool hasAnyBoundary = boundaryHits > 0;

        if (!hasAnyBoundary && totalGap > 0)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        // Require at least one consecutive pair of characters in non-acronym subsequence matches
        if (maxConsecutive < 1)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        int maxAllowedSpan = Math.Max(qLen * 2 + 2, qLen + (boundaryHits * 3));
        if (span > maxAllowedSpan)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        curScore += Math.Max(0, 60 - ((span - qLen) * 4));
        curScore -= Math.Min(80, tLen / 2);

        matchCount = qLen;
        score = Math.Max(1, curScore);
        return true;
    }

    private static bool TryMatchAcronym(
        ReadOnlySpan<char> q,
        ReadOnlySpan<char> target,
        Span<int> outIndices,
        out int matchCount,
        out int score)
    {
        int tLen = target.Length;
        Span<int> boundaries = tLen <= 128 ? stackalloc int[tLen] : new int[tLen];
        int boundaryCount = 0;

        for (int i = 0; i < tLen; i++)
        {
            if (IsWordBoundary(target, i) && char.IsLetterOrDigit(target[i]))
                boundaries[boundaryCount++] = i;
        }

        if (boundaryCount < q.Length)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        int qi = 0;
        int skippedWords = 0;
        int firstWordIdx = -1;
        int lastWordIdx = -1;

        for (int bi = 0; bi < boundaryCount && qi < q.Length; bi++)
        {
            int pos = boundaries[bi];
            if (char.ToLowerInvariant(target[pos]) == char.ToLowerInvariant(q[qi]))
            {
                if (firstWordIdx < 0) firstWordIdx = bi;
                else skippedWords += (bi - lastWordIdx - 1);

                lastWordIdx = bi;
                outIndices[qi++] = pos;
            }
        }

        if (qi < q.Length)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        // Require contiguous word-initials for short acronyms (e.g. "vsc" -> "Visual Studio Code"),
        // and anchor to the first word on long multi-word names so random mid-sentence initials don't match.
        int maxSkips = q.Length >= 4 ? 1 : 0;
        if (skippedWords > maxSkips)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        if (firstWordIdx > 0 && boundaryCount > q.Length + 1)
        {
            matchCount = 0;
            score = int.MinValue;
            return false;
        }

        matchCount = q.Length;
        score = Math.Max(1, 680 + (q.Length * 18) - (firstWordIdx * 35) - (skippedWords * 90) - Math.Min(60, tLen / 2));
        return true;
    }

    private static bool IsWordBoundary(ReadOnlySpan<char> s, int index)
    {
        if (index == 0) return true;
        char prev = s[index - 1];
        char cur = s[index];
        if (prev is ' ' or '-' or '_' or '.' or '\\' or '/' or '(' or '[')
            return true;
        return char.IsLower(prev) && char.IsUpper(cur);
    }

    private static int FindNextWordBoundaryMatch(ReadOnlySpan<char> target, int start, char queryChar)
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

    private static bool RemainingCharsFit(ReadOnlySpan<char> q, int qi, ReadOnlySpan<char> target, int ti)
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
