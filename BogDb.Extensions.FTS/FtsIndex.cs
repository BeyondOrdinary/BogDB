using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BogDb.Extensions.FTS;

/// <summary>
/// In-memory inverted index with BM25 scoring.
/// C++ parity: extension/fts/src/index/fts_index.cpp
/// </summary>
public sealed class FtsIndex
{
    /// <summary>Name of this index (used in CALL/DROP).</summary>
    public string Name { get; }

    /// <summary>Table name this index covers.</summary>
    public string TableName { get; }

    /// <summary>Property names indexed.</summary>
    public IReadOnlyList<string> Properties { get; }

    // BM25 parameters (configurable per index; standard BM25 defaults are k1=1.2, b=0.75).
    private readonly double _k1;
    private readonly double _b;

    /// <summary>BM25 term-frequency saturation parameter (k1). Higher values reward repeated terms more. Default 1.2.</summary>
    public double K1 => _k1;

    /// <summary>BM25 document-length normalization parameter (b), in [0, 1]. Default 0.75.</summary>
    public double B => _b;

    private sealed record Document(int Length, Dictionary<string, List<int>> Positions);
    private sealed record Revision(ulong Commit, int Count, long TotalLength)
    {
        internal Dictionary<long, Document?> Before { get; } = new();
    }

    private readonly Dictionary<long, Document> _documents = new();
    private readonly Dictionary<string, Dictionary<long, Document>> _postings = new();
    private readonly LinkedList<Revision> _revisions = new();
    private long _totalLength;
    internal ulong BuiltAt { get; set; }
    internal int RetainedRevisions => _revisions.Count;

    private readonly FtsTokenizer _tokenizer;

    public FtsIndex(
        string name,
        string tableName,
        IReadOnlyList<string> properties,
        FtsTokenizer? tokenizer = null,
        double k1 = 1.2,
        double b = 0.75)
    {
        if (double.IsNaN(k1) || k1 < 0)
            throw new ArgumentOutOfRangeException(nameof(k1), "BM25 k1 must be a number >= 0.");
        if (double.IsNaN(b) || b < 0 || b > 1)
            throw new ArgumentOutOfRangeException(nameof(b), "BM25 b must be a number between 0 and 1.");

        Name = name;
        TableName = tableName;
        Properties = properties;
        _tokenizer = tokenizer ?? new FtsTokenizer();
        _k1 = k1;
        _b = b;
    }

    /// <summary>
    /// Serializes the inverted index (postings, phrase positions, document lengths) so it can be restored
    /// on open without re-scanning the table and re-tokenizing. Configuration (name, table, properties,
    /// k1, b, tokenizer) is not written — it is supplied from the index definition on read.
    /// </summary>
    internal void WriteTo(BinaryWriter writer)
    {
        writer.Write(_postings.Count);
        foreach (var (term, postings) in _postings)
        {
            writer.Write(term);
            writer.Write(postings.Count);
            foreach (var (id, doc) in postings)
            {
                writer.Write(id);
                writer.Write(doc.Positions[term].Count);
            }
        }

        writer.Write(_documents.Values.Sum(d => d.Positions.Count));
        foreach (var (id, doc) in _documents)
        foreach (var (term, positions) in doc.Positions)
        {
            writer.Write(id);
            writer.Write(term);
            writer.Write(positions.Count);
            foreach (var position in positions) writer.Write(position);
        }

        writer.Write(_documents.Count);
        foreach (var (id, doc) in _documents)
        {
            writer.Write(id);
            writer.Write(doc.Length);
        }
    }

    internal static FtsIndex ReadFrom(BinaryReader reader, string name, string tableName,
        IReadOnlyList<string> properties, FtsTokenizer tokenizer, double k1, double b)
    {
        var index = new FtsIndex(name, tableName, properties, tokenizer, k1, b);
        // Existing checkpoints store the term frequencies as well as the positions.
        // Positions contain all the information needed to reconstruct the postings.
        int terms = reader.ReadInt32();
        for (int i = 0; i < terms; i++)
        {
            reader.ReadString();
            int count = reader.ReadInt32();
            for (int j = 0; j < count; j++)
            {
                reader.ReadInt64();
                reader.ReadInt32();
            }
        }

        var docs = new Dictionary<long, Dictionary<string, List<int>>>();
        int pairs = reader.ReadInt32();
        for (int i = 0; i < pairs; i++)
        {
            long id = reader.ReadInt64();
            string term = reader.ReadString();
            int count = reader.ReadInt32();
            var positions = new List<int>(count);
            for (int j = 0; j < count; j++) positions.Add(reader.ReadInt32());
            if (!docs.TryGetValue(id, out var termsByDoc)) docs[id] = termsByDoc = new();
            termsByDoc.Add(term, positions);
        }
        int documents = reader.ReadInt32();
        for (int i = 0; i < documents; i++)
        {
            long id = reader.ReadInt64();
            index.Add(id, new Document(reader.ReadInt32(), docs.GetValueOrDefault(id) ?? new()));
        }
        return index;
    }

    // Called once per changed document during commit under the extension lock. Keep the first
    // before-image even when a transaction changes one document several times.
    internal Action? Remember(ulong commit, long id)
    {
        var revision = _revisions.Last;
        bool first = revision == null || revision.Value.Commit != commit;
        if (first) revision = _revisions.AddLast(new Revision(commit, DocumentCount, _totalLength));
        revision!.Value.Before.TryAdd(id, _documents.GetValueOrDefault(id));
        return first ? () => _revisions.Remove(revision) : null;
    }

    public void AddDocument(long docId, string text)
    {
        var tokens = _tokenizer.Tokenize(text);
        var terms = new Dictionary<string, List<int>>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (!terms.TryGetValue(tokens[i], out var positions)) terms[tokens[i]] = positions = new();
            positions.Add(i);
        }
        RemoveDocument(docId);
        Add(docId, new Document(tokens.Count, terms));
    }

    private void Add(long id, Document doc)
    {
        _documents.Add(id, doc);
        _totalLength += doc.Length;
        foreach (var term in doc.Positions.Keys)
        {
            if (!_postings.TryGetValue(term, out var list)) _postings[term] = list = new();
            list.Add(id, doc);
        }
    }

    public void RemoveDocument(long id)
    {
        if (!_documents.Remove(id, out var doc)) return;
        _totalLength -= doc.Length;
        foreach (var term in doc.Positions.Keys)
        {
            var postings = _postings[term];
            postings.Remove(id);
            if (postings.Count == 0) _postings.Remove(term);
        }
    }

    /// <summary>
    /// Queries the index using BM25 scoring.
    /// Returns (docId, score) pairs ranked by relevance.
    /// Supports phrase queries: wrap terms in double quotes for exact phrase matching.
    /// Example: 'quick "brown fox" lazy' matches docs with "brown fox" as a phrase.
    /// </summary>
    /// <param name="queryText">The search query text.</param>
    /// <param name="topK">Maximum number of results to return.</param>
    /// <param name="conjunctive">If true, all terms must match (AND); false = any term (OR).</param>
    public List<(long docId, double score)> Query(string queryText, int topK = 10, bool conjunctive = false)
    {
        return QueryAt(ulong.MaxValue, queryText, topK, conjunctive);
    }

    internal List<(long docId, double score)> QueryAt(ulong snapshot, string queryText, int topK, bool conjunctive)
    {
        Dictionary<long, Document?>? before = null;
        int count = DocumentCount;
        long length = _totalLength;
        for (var node = _revisions.Last; node != null && node.Value.Commit > snapshot; node = node.Previous)
        {
            before ??= new();
            foreach (var (id, doc) in node.Value.Before) before[id] = doc;
            count = node.Value.Count;
            length = node.Value.TotalLength;
        }
        if (count == 0 || topK <= 0) return new();
        double average = (double)length / count;

        // Extract phrases (quoted strings) and individual terms
        var (phrases, plainTerms) = ExtractPhrases(queryText);
        var queryTerms = _tokenizer.Tokenize(string.Join(" ", plainTerms)).Distinct().ToArray();
        if (queryTerms.Length == 0 && phrases.Count == 0) return new();
        if (queryTerms.Length == 1 && phrases.Count == 0)
            return BestMatches(ScoreTerm(queryTerms[0], before, count, average), topK);

        var scores = new Dictionary<long, double>();
        var termMatchCounts = new Dictionary<long, int>();

        // Score individual terms with BM25
        foreach (var term in queryTerms)
        {
            foreach (var (docId, termScore) in ScoreTerm(term, before, count, average))
            {
                scores.TryGetValue(docId, out var existing);
                scores[docId] = existing + termScore;

                termMatchCounts.TryGetValue(docId, out var matchCount);
                termMatchCounts[docId] = matchCount + 1;
            }
        }

        // Apply phrase constraints — boost docs that contain exact phrase matches
        if (phrases.Count > 0)
        {
            var phraseMatchedDocs = new HashSet<long>();
            foreach (var phrase in phrases)
            {
                var phraseTokens = _tokenizer.Tokenize(phrase);
                if (phraseTokens.Count == 0) continue;

                foreach (var (docId, doc) in VisiblePostings(phraseTokens[0], _postings.GetValueOrDefault(phraseTokens[0]), before))
                {
                    if (MatchesPhrase(doc, phraseTokens))
                    {
                        phraseMatchedDocs.Add(docId);
                        // Boost phrase matches with a significant score bonus
                        scores.TryGetValue(docId, out var existing);
                        scores[docId] = existing + phraseTokens.Count * 2.0;

                        termMatchCounts.TryGetValue(docId, out var mc);
                        termMatchCounts[docId] = mc + phraseTokens.Count;
                    }
                }
            }

            // In conjunctive mode, require phrase match
            if (conjunctive && phraseMatchedDocs.Count > 0)
            {
                scores = scores
                    .Where(kv => phraseMatchedDocs.Contains(kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
            }
        }

        IEnumerable<KeyValuePair<long, double>> filtered = scores;
        if (conjunctive && phrases.Count == 0)
        {
            var uniqueTermCount = queryTerms.Length;
            filtered = scores.Where(kv =>
                termMatchCounts.TryGetValue(kv.Key, out var mc) && mc >= uniqueTermCount);
        }

        return BestMatches(filtered, topK);
    }

    private IEnumerable<KeyValuePair<long, double>> ScoreTerm(string term,
        Dictionary<long, Document?>? before, int count, double average)
    {
        _postings.TryGetValue(term, out var postings);
        int df = postings?.Count ?? 0;
        if (before != null)
            foreach (var (id, doc) in before)
            {
                if (postings?.ContainsKey(id) == true) df--;
                if (doc?.Positions.ContainsKey(term) == true) df++;
            }
        double idf = Math.Log((count - df + 0.5) / (df + 0.5) + 1.0);
        foreach (var (docId, doc) in VisiblePostings(term, postings, before))
        {
            int tf = doc.Positions[term].Count;
            double tfNorm = (tf * (_k1 + 1)) / (tf + _k1 * (1 - _b + _b * doc.Length / average));
            yield return new(docId, idf * tfNorm);
        }
    }

    private static List<(long docId, double score)> BestMatches(IEnumerable<KeyValuePair<long, double>> matches, int limit)
    {
        // Only the worst retained match must be compared with the next posting. Equal
        // scores prefer the smaller document id, independently of snapshot replay order.
        var best = new PriorityQueue<long, (double Score, long ReversedId)>();
        foreach (var (id, score) in matches)
        {
            var priority = (score, ~id);
            if (best.Count < limit) best.Enqueue(id, priority);
            else best.EnqueueDequeue(id, priority);
        }

        var ranked = new List<(long, double)>(best.Count);
        while (best.TryDequeue(out var id, out var priority)) ranked.Add((id, priority.Score));
        ranked.Reverse();
        return ranked;
    }

    private static IEnumerable<KeyValuePair<long, Document>> VisiblePostings(string term,
        Dictionary<long, Document>? postings, Dictionary<long, Document?>? before)
    {
        if (postings != null)
            foreach (var posting in postings)
                if (before?.ContainsKey(posting.Key) != true) yield return posting;
        if (before != null)
            foreach (var (id, doc) in before)
                if (doc?.Positions.ContainsKey(term) == true) yield return new(id, doc);
    }

    /// <summary>
    /// Checks if a document contains a phrase (consecutive tokens at adjacent positions).
    /// </summary>
    private static bool MatchesPhrase(Document doc, List<string> phraseTokens)
    {
        if (phraseTokens.Count == 0) return true;

        // Get positions for the first token
        if (!doc.Positions.TryGetValue(phraseTokens[0], out var startPositions))
            return false;

        foreach (var startPos in startPositions)
        {
            var matched = true;
            for (var i = 1; i < phraseTokens.Count; i++)
            {
                if (!doc.Positions.TryGetValue(phraseTokens[i], out var nextPositions) ||
                    !nextPositions.Contains(startPos + i))
                {
                    matched = false;
                    break;
                }
            }
            if (matched) return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts quoted phrases and plain terms from a query string.
    /// Example: 'hello "world peace" goodbye' → phrases=["world peace"], plain=["hello", "goodbye"]
    /// </summary>
    private static (List<string> Phrases, List<string> PlainTerms) ExtractPhrases(string queryText)
    {
        var phrases = new List<string>();
        var plain = new List<string>();
        var i = 0;

        while (i < queryText.Length)
        {
            if (queryText[i] == '"')
            {
                var end = queryText.IndexOf('"', i + 1);
                if (end > i + 1)
                {
                    phrases.Add(queryText.Substring(i + 1, end - i - 1));
                    i = end + 1;
                    continue;
                }
            }

            // Collect non-quote characters as plain text
            var start = i;
            while (i < queryText.Length && queryText[i] != '"')
                i++;
            var segment = queryText.Substring(start, i - start).Trim();
            if (segment.Length > 0)
                plain.Add(segment);
        }

        return (phrases, plain);
    }

    /// <summary>Returns the number of indexed documents.</summary>
    public int DocumentCount => _documents.Count;

    /// <summary>Returns the number of unique terms in the index.</summary>
    public int TermCount => _postings.Count;
}
