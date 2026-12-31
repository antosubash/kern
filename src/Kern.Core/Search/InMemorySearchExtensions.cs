using Kern.Core.Pagination;

namespace Kern.Core.Search;

/// <summary>
/// Lightweight in-memory full-text search helper for unit tests and in-memory repository fakes (Rule 19).
/// Supports basic websearch syntax (quoted phrases, <c>OR</c>, <c>-negation</c>), term-frequency ranking,
/// deterministic tie-breaking, and safe <see cref="SearchHeadlineSegment"/> generation.
/// For production workloads use PostgreSQL full-text search extensions in <c>Kern.Data.Search</c>.
/// </summary>
public static class InMemorySearchExtensions
{
    public static Paginated<SearchHit<TItem>> SearchInMemory<TItem, TKey>(
        this IEnumerable<TItem> source,
        Func<TItem, string> textSelector,
        Func<TItem, TKey> tieBreakerSelector,
        SearchQuery searchQuery,
        PageQuery pageQuery)
        where TKey : IComparable<TKey>
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(textSelector);
        ArgumentNullException.ThrowIfNull(tieBreakerSelector);
        ArgumentNullException.ThrowIfNull(searchQuery);
        ArgumentNullException.ThrowIfNull(pageQuery);

        if (string.IsNullOrWhiteSpace(searchQuery.Query))
        {
            return Paginated.Create<SearchHit<TItem>>([], pageQuery.Page, pageQuery.PerPage, 0);
        }

        ParsedWebSearch parsed = ParseWebSearch(searchQuery.Query);
        if (parsed.Branches.Count == 0 && parsed.Excluded.Count == 0)
        {
            return Paginated.Create<SearchHit<TItem>>([], pageQuery.Page, pageQuery.PerPage, 0);
        }

        List<(SearchHit<TItem> Hit, TKey Key)> matches = [];
        foreach (TItem item in source)
        {
            string text = textSelector(item) ?? string.Empty;
            if (!Matches(text, parsed, out double rank, out List<string> highlightTerms))
            {
                continue;
            }

            IReadOnlyList<SearchHeadlineSegment> headline = BuildHeadline(text, highlightTerms);
            matches.Add((SearchHit.Create(item, rank, headline), tieBreakerSelector(item)));
        }

        IOrderedEnumerable<(SearchHit<TItem> Hit, TKey Key)> ordered = pageQuery.Direction == SortDirection.Ascending
            ? matches.OrderBy(static entry => entry.Hit.Rank).ThenBy(static entry => entry.Key)
            : matches.OrderByDescending(static entry => entry.Hit.Rank).ThenBy(static entry => entry.Key);

        return ordered
            .Select(static entry => entry.Hit)
            .Paginate(pageQuery);
    }

    private sealed record SearchClause(string Term, bool IsPhrase);

    private sealed record ParsedWebSearch(
        IReadOnlyList<IReadOnlyList<SearchClause>> Branches,
        IReadOnlyList<SearchClause> Excluded);

    private static ParsedWebSearch ParseWebSearch(string query)
    {
        List<List<SearchClause>> branches = [];
        List<SearchClause> currentBranch = [];
        List<SearchClause> excluded = [];

        int index = 0;
        while (index < query.Length)
        {
            while (index < query.Length && char.IsWhiteSpace(query[index]))
            {
                index++;
            }

            if (index >= query.Length)
            {
                break;
            }

            bool negate = false;
            if (query[index] == '-' && index + 1 < query.Length && !char.IsWhiteSpace(query[index + 1]))
            {
                negate = true;
                index++;
            }

            bool isPhrase = false;
            string token;
            if (index < query.Length && query[index] == '"')
            {
                isPhrase = true;
                index++;
                int endQuote = query.IndexOf('"', index, StringComparison.Ordinal);
                if (endQuote < 0)
                {
                    token = query[index..].Trim();
                    index = query.Length;
                }
                else
                {
                    token = query[index..endQuote].Trim();
                    index = endQuote + 1;
                }
            }
            else
            {
                int start = index;
                while (index < query.Length && !char.IsWhiteSpace(query[index]))
                {
                    index++;
                }

                token = query[start..index].Trim();
            }

            if (token.Length == 0)
            {
                continue;
            }

            if (!isPhrase && !negate && string.Equals(token, "or", StringComparison.OrdinalIgnoreCase))
            {
                if (currentBranch.Count > 0)
                {
                    branches.Add(currentBranch);
                    currentBranch = [];
                }

                continue;
            }

            SearchClause clause = new(token, isPhrase);
            if (negate)
            {
                excluded.Add(clause);
            }
            else
            {
                currentBranch.Add(clause);
            }
        }

        if (currentBranch.Count > 0)
        {
            branches.Add(currentBranch);
        }

        return new ParsedWebSearch(branches, excluded);
    }

    private static bool Matches(
        string text,
        ParsedWebSearch parsed,
        out double rank,
        out List<string> highlightTerms)
    {
        rank = 0;
        highlightTerms = [];

        for (int i = 0; i < parsed.Excluded.Count; i++)
        {
            if (CountOccurrences(text, parsed.Excluded[i].Term) > 0)
            {
                return false;
            }
        }

        if (parsed.Branches.Count == 0)
        {
            // Negation-only query matches documents without the excluded terms.
            rank = 0.0;
            return true;
        }

        double bestScore = 0;
        bool matchedAnyBranch = false;
        HashSet<string> matchedTerms = new(StringComparer.OrdinalIgnoreCase);

        for (int b = 0; b < parsed.Branches.Count; b++)
        {
            IReadOnlyList<SearchClause> branch = parsed.Branches[b];
            bool branchMatches = true;
            double branchScore = 0;
            List<string> branchTerms = [];

            for (int c = 0; c < branch.Count; c++)
            {
                SearchClause clause = branch[c];
                int hits = CountOccurrences(text, clause.Term);
                if (hits == 0)
                {
                    branchMatches = false;
                    break;
                }

                branchScore += clause.IsPhrase ? hits * 2.0 : hits * 1.0;
                branchTerms.Add(clause.Term);
            }

            if (branchMatches)
            {
                matchedAnyBranch = true;
                if (branchScore > bestScore)
                {
                    bestScore = branchScore;
                }

                for (int t = 0; t < branchTerms.Count; t++)
                {
                    matchedTerms.Add(branchTerms[t]);
                }
            }
        }

        if (!matchedAnyBranch)
        {
            return false;
        }

        int wordDenominator = Math.Max(1, text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        rank = bestScore / (wordDenominator + bestScore);
        highlightTerms.AddRange(matchedTerms);
        return true;
    }

    private static int CountOccurrences(string text, string term)
    {
        if (term.Length == 0 || text.Length == 0)
        {
            return 0;
        }

        int count = 0;
        int offset = 0;
        while (offset <= text.Length - term.Length)
        {
            int found = text.IndexOf(term, offset, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                break;
            }

            count++;
            offset = found + term.Length;
        }

        return count;
    }

    private static List<SearchHeadlineSegment> BuildHeadline(string text, List<string> terms)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        if (terms.Count == 0)
        {
            return [new SearchHeadlineSegment(text, false)];
        }

        // Longest terms first so overlapping matches prefer full phrases over sub-tokens.
        terms.Sort(static (left, right) => right.Length.CompareTo(left.Length));

        List<(int Start, int End)> ranges = [];
        for (int t = 0; t < terms.Count; t++)
        {
            string term = terms[t];
            int offset = 0;
            while (offset <= text.Length - term.Length)
            {
                int found = text.IndexOf(term, offset, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                {
                    break;
                }

                ranges.Add((found, found + term.Length));
                offset = found + term.Length;
            }
        }

        if (ranges.Count == 0)
        {
            return [new SearchHeadlineSegment(text, false)];
        }

        ranges.Sort(static (left, right) => left.Start != right.Start ? left.Start.CompareTo(right.Start) : right.End.CompareTo(left.End));

        List<(int Start, int End)> merged = [ranges[0]];
        for (int i = 1; i < ranges.Count; i++)
        {
            (int Start, int End) last = merged[^1];
            (int Start, int End) current = ranges[i];
            if (current.Start <= last.End)
            {
                merged[^1] = (last.Start, Math.Max(last.End, current.End));
            }
            else
            {
                merged.Add(current);
            }
        }

        List<SearchHeadlineSegment> segments = [];
        int cursor = 0;
        for (int i = 0; i < merged.Count; i++)
        {
            (int start, int end) = merged[i];
            if (start > cursor)
            {
                segments.Add(new SearchHeadlineSegment(text[cursor..start], false));
            }

            segments.Add(new SearchHeadlineSegment(text[start..end], true));
            cursor = end;
        }

        if (cursor < text.Length)
        {
            segments.Add(new SearchHeadlineSegment(text[cursor..], false));
        }

        return segments;
    }
}
