using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-09
    /// Topic: In-Memory Full-Text Search &amp; Boolean Query AST Engine (Composite AST Pattern,
    ///        Operator Overloading, Positional Inverted Index, Text Analysis Pipeline,
    ///        Generic Variance, Custom Indexers/Iterators, Pattern Matching, and LINQ)
    ///
    /// Problem Statement:
    /// Design an In-Memory Full-Text Search &amp; Boolean Query Evaluation Engine:
    /// 1. Define domain enums ('DocumentCategory', 'QueryComplexityTier', 'SearchEventKind'),
    ///    immutable value objects ('ScoreWeight' with arithmetic/comparison operator overloading,
    ///    'TokenOccurrence'), immutable records ('SearchDocument', 'SearchHit', 'IndexTelemetryEvent',
    ///    'IndexHealthSnapshot'), 'SearchIndexEventArgs', and a custom 'SearchIndexException'.
    /// 2. Define focused interfaces demonstrating SRP and generic variance:
    ///    - 'ITokenizer': splits raw text into candidate lexical tokens.
    ///    - 'ITokenFilter': transforms/filters a stream of tokens (Pipeline pattern).
    ///    - 'ISearchTelemetrySink&lt;in TEvent&gt;': contravariant telemetry event sink.
    ///    - 'IIndexStatsProvider&lt;out TSnapshot&gt;': covariant read-only index stats provider.
    /// 3. Build a composable 'TextAnalysisPipeline' combining 'RegexWordTokenizer' with
    ///    'LowercaseTokenFilter', 'StopWordTokenFilter', and 'MinLengthTokenFilter'.
    /// 4. Build an abstract 'QueryExpression' AST base class with overloaded '&amp;', '|', and '!'
    ///    operators and abstract 'Evaluate', 'CollectHighlightTerms', 'DescribeTree', and 'ToQueryString':
    ///    - 'TermQuery': TF-IDF lookup with title-match boost.
    ///    - 'PrefixQuery': vocabulary prefix scan aggregating TF-IDF scores.
    ///    - 'PhraseQuery': positional intersection verifying exact adjacent word order.
    ///    - 'AndQuery', 'OrQuery', and 'NotQuery' (sealed): Boolean set operations over scored hits.
    /// 5. Implement 'InvertedSearchIndex' implementing 'IEnumerable&lt;SearchDocument&gt;' and
    ///    'IIndexStatsProvider&lt;IndexHealthSnapshot&gt;':
    ///    - Maintain positional postings across document titles and bodies, supporting safe addition,
    ///      upsert, and clean removal (pruning empty vocabulary entries).
    ///    - Expose a string indexer ('this[string documentId]'), 'IndexUpdated' event notifications,
    ///      highlighted snippet generation, a 'yield return' category iterator, pattern-matched
    ///      'ClassifyQuery' / 'ClassifyHitStrength', and LINQ corpus analytics.
    /// </summary>

    #region Supporting Types, Enums, Value Objects, Records & Exceptions

    /// <summary>
    /// High-level technical category of an indexed document.
    /// </summary>
    public enum DocumentCategory
    {
        Engineering,
        Architecture,
        Operations,
        Security,
        Product
    }

    /// <summary>
    /// Structural complexity classification of a parsed or composed query AST.
    /// </summary>
    public enum QueryComplexityTier
    {
        Simple,
        Positional,
        Compound,
        Negated
    }

    /// <summary>
    /// Kind of lifecycle or search operation emitted as index telemetry.
    /// </summary>
    public enum SearchEventKind
    {
        DocumentIndexed,
        DocumentRemoved,
        QueryExecuted
    }

    /// <summary>
    /// Validated positive boost weight used to scale term and branch relevance scores.
    /// </summary>
    public readonly record struct ScoreWeight : IComparable<ScoreWeight>
    {
        public static readonly ScoreWeight Unit = new(1.0);

        public double Value { get; }

        public ScoreWeight(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0.0 || value > 100.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    "ScoreWeight must be a finite number in the range (0, 100].");
            }

            Value = Math.Round(value, 4, MidpointRounding.AwayFromZero);
        }

        public int CompareTo(ScoreWeight other) => Value.CompareTo(other.Value);

        public static ScoreWeight operator +(ScoreWeight left, ScoreWeight right) =>
            new(Math.Min(100.0, left.Value + right.Value));

        public static ScoreWeight operator *(ScoreWeight left, double factor) =>
            new(left.Value * factor);

        public static bool operator <(ScoreWeight left, ScoreWeight right) => left.Value < right.Value;
        public static bool operator >(ScoreWeight left, ScoreWeight right) => left.Value > right.Value;
        public static bool operator <=(ScoreWeight left, ScoreWeight right) => left.Value <= right.Value;
        public static bool operator >=(ScoreWeight left, ScoreWeight right) => left.Value >= right.Value;

        public override string ToString() => $"{Value:0.##}x";
    }

    /// <summary>
    /// Positional posting recording a single normalized token occurrence in a document.
    /// </summary>
    public readonly record struct TokenOccurrence(string DocumentId, int Position, bool InTitle);

    /// <summary>
    /// Immutable document stored inside the search index.
    /// </summary>
    public sealed record SearchDocument
    {
        public string DocumentId { get; }
        public string Title { get; }
        public string Author { get; }
        public DocumentCategory Category { get; }
        public string Body { get; }
        public DateTimeOffset PublishedAt { get; }

        public SearchDocument(
            string documentId,
            string title,
            string author,
            DocumentCategory category,
            string body,
            DateTimeOffset publishedAt)
        {
            if (string.IsNullOrWhiteSpace(documentId))
            {
                throw new ArgumentException("DocumentId cannot be empty.", nameof(documentId));
            }
            if (string.IsNullOrWhiteSpace(title))
            {
                throw new ArgumentException("Title cannot be empty.", nameof(title));
            }
            if (string.IsNullOrWhiteSpace(author))
            {
                throw new ArgumentException("Author cannot be empty.", nameof(author));
            }
            if (string.IsNullOrWhiteSpace(body))
            {
                throw new ArgumentException("Body cannot be empty.", nameof(body));
            }

            DocumentId = documentId.Trim();
            Title = title.Trim();
            Author = author.Trim();
            Category = category;
            Body = body.Trim();
            PublishedAt = publishedAt;
        }
    }

    /// <summary>
    /// Ranked search match containing relevance score, matched terms, and a highlighted excerpt.
    /// </summary>
    public sealed record SearchHit(
        SearchDocument Document,
        double RelevanceScore,
        IReadOnlyList<string> MatchedTerms,
        string Snippet);

    /// <summary>
    /// Telemetry event emitted whenever documents change or queries run.
    /// </summary>
    public sealed record IndexTelemetryEvent(
        SearchEventKind Kind,
        DateTimeOffset Timestamp,
        string Detail,
        int DocumentCount,
        double ElapsedMilliseconds);

    /// <summary>
    /// Point-in-time health and vocabulary snapshot of the inverted index.
    /// </summary>
    public sealed record IndexHealthSnapshot(
        int TotalDocuments,
        int UniqueVocabularyTerms,
        int TotalIndexedTokens,
        double AverageDocumentLength,
        IReadOnlyDictionary<DocumentCategory, int> CategoryBreakdown);

    /// <summary>
    /// Vocabulary frequency statistic used in corpus analytics.
    /// </summary>
    public sealed record TermFrequencyStat(
        string Term,
        int DocumentFrequency,
        int TotalOccurrences);

    /// <summary>
    /// Event payload published on index mutations and query evaluations.
    /// </summary>
    public sealed class SearchIndexEventArgs : EventArgs
    {
        public IndexTelemetryEvent Telemetry { get; }

        public SearchIndexEventArgs(IndexTelemetryEvent telemetry)
        {
            Telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        }
    }

    /// <summary>
    /// Domain exception raised for invalid index lookups, duplicate documents, or malformed queries.
    /// </summary>
    public sealed class SearchIndexException : Exception
    {
        public string ErrorCode { get; }
        public string SubjectId { get; }

        public SearchIndexException(string errorCode, string subjectId, string message)
            : base(message)
        {
            ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? "INDEX_ERROR" : errorCode;
            SubjectId = subjectId ?? string.Empty;
        }
    }

    #endregion

    #region Focused Interfaces & Generic Variance

    /// <summary>
    /// Splits raw input text into raw lexical tokens.
    /// </summary>
    public interface ITokenizer
    {
        IReadOnlyList<string> Tokenize(string text);
    }

    /// <summary>
    /// Transforms or filters a sequence of tokens in an analysis pipeline.
    /// </summary>
    public interface ITokenFilter
    {
        IEnumerable<string> Apply(IEnumerable<string> tokens);
    }

    /// <summary>
    /// Contravariant telemetry consumer accepting index events of type <typeparamref name="TEvent"/>.
    /// </summary>
    public interface ISearchTelemetrySink<in TEvent>
    {
        void Record(TEvent telemetryEvent);
    }

    /// <summary>
    /// Covariant read-only snapshot provider exposing index health metrics.
    /// </summary>
    public interface IIndexStatsProvider<out TSnapshot>
    {
        TSnapshot GetSnapshot();
    }

    #endregion

    #region Text Analysis Pipeline & Telemetry Sink

    /// <summary>
    /// Extracts alphanumeric and hyphenated tokens using a compiled regular expression.
    /// </summary>
    public sealed class RegexWordTokenizer : ITokenizer
    {
        private static readonly Regex TokenPattern = new(
            @"[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*",
            RegexOptions.Compiled);

        public IReadOnlyList<string> Tokenize(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return Array.Empty<string>();
            }

            MatchCollection matches = TokenPattern.Matches(text);
            var tokens = new List<string>(matches.Count);
            foreach (Match match in matches)
            {
                tokens.Add(match.Value);
            }

            return tokens;
        }
    }

    /// <summary>
    /// Normalizes tokens to invariant lowercase.
    /// </summary>
    public sealed class LowercaseTokenFilter : ITokenFilter
    {
        public IEnumerable<string> Apply(IEnumerable<string> tokens)
        {
            foreach (string token in tokens)
            {
                yield return token.ToLowerInvariant();
            }
        }
    }

    /// <summary>
    /// Filters out common high-frequency English stop words that add little search specificity.
    /// </summary>
    public sealed class StopWordTokenFilter : ITokenFilter
    {
        private static readonly HashSet<string> DefaultStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "a", "an", "and", "are", "as", "at", "be", "by", "for", "from",
            "in", "into", "is", "it", "of", "on", "or", "that", "the", "this",
            "to", "was", "were", "with", "via"
        };

        private readonly HashSet<string> _stopWords;

        public StopWordTokenFilter(IEnumerable<string> customStopWords = null)
        {
            _stopWords = customStopWords == null
                ? DefaultStopWords
                : new HashSet<string>(customStopWords, StringComparer.OrdinalIgnoreCase);
        }

        public IEnumerable<string> Apply(IEnumerable<string> tokens)
        {
            foreach (string token in tokens)
            {
                if (!_stopWords.Contains(token))
                {
                    yield return token;
                }
            }
        }
    }

    /// <summary>
    /// Drops tokens shorter than the configured minimum character threshold.
    /// </summary>
    public sealed class MinLengthTokenFilter : ITokenFilter
    {
        private readonly int _minLength;

        public MinLengthTokenFilter(int minLength = 2)
        {
            if (minLength < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minLength), "Minimum length must be at least 1.");
            }

            _minLength = minLength;
        }

        public IEnumerable<string> Apply(IEnumerable<string> tokens)
        {
            foreach (string token in tokens)
            {
                if (token.Length >= _minLength)
                {
                    yield return token;
                }
            }
        }
    }

    /// <summary>
    /// Composes a tokenizer and an ordered chain of filters into a repeatable text analyzer.
    /// </summary>
    public sealed class TextAnalysisPipeline
    {
        private readonly ITokenizer _tokenizer;
        private readonly IReadOnlyList<ITokenFilter> _filters;

        public TextAnalysisPipeline(ITokenizer tokenizer, params ITokenFilter[] filters)
        {
            _tokenizer = tokenizer ?? throw new ArgumentNullException(nameof(tokenizer));
            _filters = filters ?? Array.Empty<ITokenFilter>();
        }

        public static TextAnalysisPipeline CreateDefault() =>
            new(
                new RegexWordTokenizer(),
                new LowercaseTokenFilter(),
                new StopWordTokenFilter(),
                new MinLengthTokenFilter(2));

        public IReadOnlyList<string> Analyze(string text)
        {
            IEnumerable<string> stream = _tokenizer.Tokenize(text);
            foreach (ITokenFilter filter in _filters)
            {
                stream = filter.Apply(stream);
            }

            return stream.ToList().AsReadOnly();
        }
    }

    /// <summary>
    /// Contravariant console sink implementing <see cref="ISearchTelemetrySink{TEvent}"/> for object.
    /// </summary>
    public sealed class ConsoleTelemetrySink : ISearchTelemetrySink<object>
    {
        private readonly List<object> _recorded = new();
        private readonly bool _echoToConsole;

        public IReadOnlyList<object> RecordedEvents => _recorded.AsReadOnly();

        public ConsoleTelemetrySink(bool echoToConsole = true)
        {
            _echoToConsole = echoToConsole;
        }

        public void Record(object telemetryEvent)
        {
            if (telemetryEvent == null)
            {
                return;
            }

            _recorded.Add(telemetryEvent);
            if (_echoToConsole && telemetryEvent is IndexTelemetryEvent ev)
            {
                Console.WriteLine(
                    $"  [TELEMETRY:{ev.Kind}] docs={ev.DocumentCount} time={ev.ElapsedMilliseconds:0.00}ms | {ev.Detail}");
            }
        }
    }

    #endregion

    #region Polymorphic Query AST (Composite Pattern & Operator Overloading)

    /// <summary>
    /// Abstract base class for composable search query AST nodes.
    /// Supports natural C# Boolean composition via &amp;, |, and ! operators.
    /// </summary>
    public abstract class QueryExpression
    {
        public ScoreWeight Boost { get; }

        protected QueryExpression(ScoreWeight? boost = null)
        {
            Boost = boost ?? ScoreWeight.Unit;
        }

        /// <summary>
        /// Evaluates this query node against the index and returns document scores keyed by DocumentId.
        /// </summary>
        public abstract IReadOnlyDictionary<string, double> Evaluate(InvertedSearchIndex index);

        /// <summary>
        /// Collects positive normalized terms used to highlight matched snippets.
        /// </summary>
        public abstract IReadOnlyCollection<string> CollectHighlightTerms(InvertedSearchIndex index);

        /// <summary>
        /// Renders an indented hierarchical representation of the query AST.
        /// </summary>
        public abstract string DescribeTree(int indent = 0);

        /// <summary>
        /// Formats the query as a human-readable search expression.
        /// </summary>
        public abstract string ToQueryString();

        public static QueryExpression operator &(QueryExpression left, QueryExpression right) =>
            new AndQuery(left, right);

        public static QueryExpression operator |(QueryExpression left, QueryExpression right) =>
            new OrQuery(left, right);

        public static QueryExpression operator !(QueryExpression inner) =>
            new NotQuery(inner);

        public override string ToString() => ToQueryString();
    }

    /// <summary>
    /// Leaf query matching a single analyzed term using TF-IDF scoring with title weighting.
    /// </summary>
    public sealed class TermQuery : QueryExpression
    {
        public string RawTerm { get; }

        public TermQuery(string rawTerm, ScoreWeight? boost = null)
            : base(boost)
        {
            if (string.IsNullOrWhiteSpace(rawTerm))
            {
                throw new SearchIndexException("INVALID_QUERY", rawTerm, "TermQuery requires a non-empty term.");
            }

            RawTerm = rawTerm.Trim();
        }

        public string ResolveNormalizedTerm(InvertedSearchIndex index)
        {
            IReadOnlyList<string> analyzed = index.Analyzer.Analyze(RawTerm);
            if (analyzed.Count != 1)
            {
                throw new SearchIndexException(
                    "INVALID_TERM_QUERY",
                    RawTerm,
                    $"Term '{RawTerm}' must analyze to a single searchable token (got {analyzed.Count}).");
            }

            return analyzed[0];
        }

        public override IReadOnlyDictionary<string, double> Evaluate(InvertedSearchIndex index)
        {
            string term = ResolveNormalizedTerm(index);
            return index.ComputeTermTfIdfScores(term, Boost.Value);
        }

        public override IReadOnlyCollection<string> CollectHighlightTerms(InvertedSearchIndex index)
        {
            return new[] { ResolveNormalizedTerm(index) };
        }

        public override string DescribeTree(int indent = 0) =>
            $"{new string(' ', indent * 2)}Term('{RawTerm}', boost={Boost})";

        public override string ToQueryString() =>
            Math.Abs(Boost.Value - 1.0) < 0.0001 ? RawTerm : $"{RawTerm}^{Boost.Value:0.##}";
    }

    /// <summary>
    /// Leaf wildcard query matching all vocabulary terms beginning with a normalized prefix.
    /// </summary>
    public sealed class PrefixQuery : QueryExpression
    {
        public string RawPrefix { get; }

        public PrefixQuery(string rawPrefix, ScoreWeight? boost = null)
            : base(boost)
        {
            if (string.IsNullOrWhiteSpace(rawPrefix))
            {
                throw new SearchIndexException("INVALID_QUERY", rawPrefix, "PrefixQuery requires a non-empty prefix.");
            }

            RawPrefix = rawPrefix.Trim().TrimEnd('*');
            if (RawPrefix.Length < 2)
            {
                throw new SearchIndexException(
                    "PREFIX_TOO_SHORT",
                    rawPrefix,
                    "PrefixQuery requires at least 2 characters before '*'.");
            }
        }

        public string ResolveNormalizedPrefix(InvertedSearchIndex index)
        {
            IReadOnlyList<string> analyzed = index.Analyzer.Analyze(RawPrefix);
            if (analyzed.Count != 1)
            {
                throw new SearchIndexException(
                    "INVALID_PREFIX_QUERY",
                    RawPrefix,
                    $"Prefix '{RawPrefix}' could not be normalized to a single token.");
            }

            return analyzed[0];
        }

        public override IReadOnlyDictionary<string, double> Evaluate(InvertedSearchIndex index)
        {
            string prefix = ResolveNormalizedPrefix(index);
            var combined = new Dictionary<string, double>(StringComparer.Ordinal);

            foreach (string term in index.GetMatchingPrefixTerms(prefix))
            {
                IReadOnlyDictionary<string, double> termScores = index.ComputeTermTfIdfScores(term, Boost.Value);
                foreach (KeyValuePair<string, double> kvp in termScores)
                {
                    combined[kvp.Key] = combined.TryGetValue(kvp.Key, out double existing)
                        ? existing + kvp.Value
                        : kvp.Value;
                }
            }

            return combined;
        }

        public override IReadOnlyCollection<string> CollectHighlightTerms(InvertedSearchIndex index)
        {
            string prefix = ResolveNormalizedPrefix(index);
            return index.GetMatchingPrefixTerms(prefix).ToList().AsReadOnly();
        }

        public override string DescribeTree(int indent = 0) =>
            $"{new string(' ', indent * 2)}Prefix('{RawPrefix}*', boost={Boost})";

        public override string ToQueryString() => $"{RawPrefix}*";
    }

    /// <summary>
    /// Positional leaf query requiring an exact ordered sequence of adjacent analyzed tokens.
    /// </summary>
    public sealed class PhraseQuery : QueryExpression
    {
        public string RawPhrase { get; }

        public PhraseQuery(string rawPhrase, ScoreWeight? boost = null)
            : base(boost)
        {
            if (string.IsNullOrWhiteSpace(rawPhrase))
            {
                throw new SearchIndexException("INVALID_QUERY", rawPhrase, "PhraseQuery requires a non-empty phrase.");
            }

            RawPhrase = rawPhrase.Trim();
        }

        public IReadOnlyList<string> ResolvePhraseTokens(InvertedSearchIndex index)
        {
            IReadOnlyList<string> analyzed = index.Analyzer.Analyze(RawPhrase);
            if (analyzed.Count < 2)
            {
                throw new SearchIndexException(
                    "INVALID_PHRASE_QUERY",
                    RawPhrase,
                    "PhraseQuery requires at least 2 searchable tokens after analysis.");
            }

            return analyzed;
        }

        public override IReadOnlyDictionary<string, double> Evaluate(InvertedSearchIndex index)
        {
            IReadOnlyList<string> phraseTokens = ResolvePhraseTokens(index);
            return index.EvaluateExactPhrase(phraseTokens, Boost.Value);
        }

        public override IReadOnlyCollection<string> CollectHighlightTerms(InvertedSearchIndex index) =>
            ResolvePhraseTokens(index);

        public override string DescribeTree(int indent = 0) =>
            $"{new string(' ', indent * 2)}Phrase(\"{RawPhrase}\", boost={Boost})";

        public override string ToQueryString() => $"\"{RawPhrase}\"";
    }

    /// <summary>
    /// Boolean conjunction node returning documents matched by BOTH child queries.
    /// </summary>
    public sealed class AndQuery : QueryExpression
    {
        public QueryExpression Left { get; }
        public QueryExpression Right { get; }

        public AndQuery(QueryExpression left, QueryExpression right, ScoreWeight? boost = null)
            : base(boost)
        {
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Right = right ?? throw new ArgumentNullException(nameof(right));
        }

        public override IReadOnlyDictionary<string, double> Evaluate(InvertedSearchIndex index)
        {
            IReadOnlyDictionary<string, double> leftScores = Left.Evaluate(index);
            IReadOnlyDictionary<string, double> rightScores = Right.Evaluate(index);

            var intersected = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, double> leftEntry in leftScores)
            {
                if (rightScores.TryGetValue(leftEntry.Key, out double rightScore))
                {
                    intersected[leftEntry.Key] = Math.Round(
                        (leftEntry.Value + rightScore) * Boost.Value,
                        4,
                        MidpointRounding.AwayFromZero);
                }
            }

            return intersected;
        }

        public override IReadOnlyCollection<string> CollectHighlightTerms(InvertedSearchIndex index)
        {
            var terms = new HashSet<string>(Left.CollectHighlightTerms(index), StringComparer.Ordinal);
            terms.UnionWith(Right.CollectHighlightTerms(index));
            return terms;
        }

        public override string DescribeTree(int indent = 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{new string(' ', indent * 2)}AND (boost={Boost})");
            sb.AppendLine(Left.DescribeTree(indent + 1));
            sb.Append(Right.DescribeTree(indent + 1));
            return sb.ToString();
        }

        public override string ToQueryString() => $"({Left.ToQueryString()} AND {Right.ToQueryString()})";
    }

    /// <summary>
    /// Boolean disjunction node returning documents matched by EITHER child query,
    /// applying a 1.20x coordination bonus when both branches match.
    /// </summary>
    public sealed class OrQuery : QueryExpression
    {
        private const double DualMatchBonus = 1.20;

        public QueryExpression Left { get; }
        public QueryExpression Right { get; }

        public OrQuery(QueryExpression left, QueryExpression right, ScoreWeight? boost = null)
            : base(boost)
        {
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Right = right ?? throw new ArgumentNullException(nameof(right));
        }

        public override IReadOnlyDictionary<string, double> Evaluate(InvertedSearchIndex index)
        {
            IReadOnlyDictionary<string, double> leftScores = Left.Evaluate(index);
            IReadOnlyDictionary<string, double> rightScores = Right.Evaluate(index);

            var union = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, double> entry in leftScores)
            {
                union[entry.Key] = entry.Value;
            }

            foreach (KeyValuePair<string, double> entry in rightScores)
            {
                if (union.TryGetValue(entry.Key, out double existing))
                {
                    union[entry.Key] = (existing + entry.Value) * DualMatchBonus;
                }
                else
                {
                    union[entry.Key] = entry.Value;
                }
            }

            foreach (string docId in union.Keys.ToList())
            {
                union[docId] = Math.Round(union[docId] * Boost.Value, 4, MidpointRounding.AwayFromZero);
            }

            return union;
        }

        public override IReadOnlyCollection<string> CollectHighlightTerms(InvertedSearchIndex index)
        {
            var terms = new HashSet<string>(Left.CollectHighlightTerms(index), StringComparer.Ordinal);
            terms.UnionWith(Right.CollectHighlightTerms(index));
            return terms;
        }

        public override string DescribeTree(int indent = 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{new string(' ', indent * 2)}OR (boost={Boost})");
            sb.AppendLine(Left.DescribeTree(indent + 1));
            sb.Append(Right.DescribeTree(indent + 1));
            return sb.ToString();
        }

        public override string ToQueryString() => $"({Left.ToQueryString()} OR {Right.ToQueryString()})";
    }

    /// <summary>
    /// Sealed Boolean negation node subtracting excluded documents from the full indexed corpus.
    /// </summary>
    public sealed class NotQuery : QueryExpression
    {
        public QueryExpression Excluded { get; }

        public NotQuery(QueryExpression excluded, ScoreWeight? boost = null)
            : base(boost)
        {
            Excluded = excluded ?? throw new ArgumentNullException(nameof(excluded));
        }

        public override IReadOnlyDictionary<string, double> Evaluate(InvertedSearchIndex index)
        {
            IReadOnlyDictionary<string, double> excludedDocs = Excluded.Evaluate(index);
            var included = new Dictionary<string, double>(StringComparer.Ordinal);

            foreach (string docId in index.GetDocumentIds())
            {
                if (!excludedDocs.ContainsKey(docId))
                {
                    included[docId] = Math.Round(Boost.Value, 4, MidpointRounding.AwayFromZero);
                }
            }

            return included;
        }

        public override IReadOnlyCollection<string> CollectHighlightTerms(InvertedSearchIndex index) =>
            Array.Empty<string>();

        public override string DescribeTree(int indent = 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{new string(' ', indent * 2)}NOT (boost={Boost})");
            sb.Append(Excluded.DescribeTree(indent + 1));
            return sb.ToString();
        }

        public override string ToQueryString() => $"NOT {Excluded.ToQueryString()}";
    }

    #endregion

    #region Positional Inverted Index Engine

    /// <summary>
    /// Positional in-memory inverted search index supporting TF-IDF ranking,
    /// exact phrase matching, wildcard prefix scans, safe document removal, and analytics.
    /// </summary>
    public sealed class InvertedSearchIndex :
        IEnumerable<SearchDocument>,
        IIndexStatsProvider<IndexHealthSnapshot>
    {
        private const double TitleTermWeight = 1.65;
        private const double PhraseBonusFactor = 1.85;

        private readonly Dictionary<string, SearchDocument> _documentsById = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, List<TokenOccurrence>>> _postings = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _documentTokenCounts = new(StringComparer.Ordinal);
        private int _totalIndexedTokens;

        public TextAnalysisPipeline Analyzer { get; }
        public int DocumentCount => _documentsById.Count;
        public int VocabularySize => _postings.Count;

        public event EventHandler<SearchIndexEventArgs> IndexUpdated;

        public InvertedSearchIndex(TextAnalysisPipeline analyzer = null)
        {
            Analyzer = analyzer ?? TextAnalysisPipeline.CreateDefault();
        }

        /// <summary>
        /// Looks up an indexed document by its unique ID.
        /// </summary>
        public SearchDocument this[string documentId]
        {
            get
            {
                if (string.IsNullOrWhiteSpace(documentId) || !_documentsById.TryGetValue(documentId, out SearchDocument doc))
                {
                    throw new SearchIndexException(
                        "DOC_NOT_FOUND",
                        documentId,
                        $"Document '{documentId}' is not present in the search index.");
                }

                return doc;
            }
        }

        /// <summary>
        /// Indexes a new document, throwing <see cref="SearchIndexException"/> on duplicate ID.
        /// </summary>
        public void IndexDocument(SearchDocument document, ISearchTelemetrySink<IndexTelemetryEvent> sink = null)
        {
            if (document == null)
            {
                throw new ArgumentNullException(nameof(document));
            }

            if (_documentsById.ContainsKey(document.DocumentId))
            {
                throw new SearchIndexException(
                    "DUPLICATE_DOC",
                    document.DocumentId,
                    $"Document '{document.DocumentId}' is already indexed. Use UpsertDocument to replace it.");
            }

            Stopwatch sw = Stopwatch.StartNew();
            AddDocumentInternal(document);
            sw.Stop();

            EmitTelemetry(
                SearchEventKind.DocumentIndexed,
                $"Indexed '{document.DocumentId}' ({document.Title}) [{_documentTokenCounts[document.DocumentId]} tokens]",
                sw.Elapsed.TotalMilliseconds,
                sink);
        }

        /// <summary>
        /// Inserts or replaces an existing document while keeping postings consistent.
        /// </summary>
        public void UpsertDocument(SearchDocument document, ISearchTelemetrySink<IndexTelemetryEvent> sink = null)
        {
            if (document == null)
            {
                throw new ArgumentNullException(nameof(document));
            }

            Stopwatch sw = Stopwatch.StartNew();
            if (_documentsById.ContainsKey(document.DocumentId))
            {
                RemoveDocumentInternal(document.DocumentId);
            }

            AddDocumentInternal(document);
            sw.Stop();

            EmitTelemetry(
                SearchEventKind.DocumentIndexed,
                $"Upserted '{document.DocumentId}' ({document.Title})",
                sw.Elapsed.TotalMilliseconds,
                sink);
        }

        /// <summary>
        /// Removes a document and prunes any vocabulary terms whose postings become empty.
        /// </summary>
        public bool RemoveDocument(string documentId, ISearchTelemetrySink<IndexTelemetryEvent> sink = null)
        {
            if (string.IsNullOrWhiteSpace(documentId) || !_documentsById.ContainsKey(documentId))
            {
                return false;
            }

            Stopwatch sw = Stopwatch.StartNew();
            RemoveDocumentInternal(documentId);
            sw.Stop();

            EmitTelemetry(
                SearchEventKind.DocumentRemoved,
                $"Removed '{documentId}' (vocab={_postings.Count})",
                sw.Elapsed.TotalMilliseconds,
                sink);

            return true;
        }

        private void AddDocumentInternal(SearchDocument document)
        {
            _documentsById[document.DocumentId] = document;

            IReadOnlyList<string> titleTokens = Analyzer.Analyze(document.Title);
            IReadOnlyList<string> bodyTokens = Analyzer.Analyze(document.Body);

            int position = 0;
            foreach (string token in titleTokens)
            {
                AddPosting(token, document.DocumentId, position++, inTitle: true);
            }

            foreach (string token in bodyTokens)
            {
                AddPosting(token, document.DocumentId, position++, inTitle: false);
            }

            _documentTokenCounts[document.DocumentId] = position;
            _totalIndexedTokens += position;
        }

        private void AddPosting(string term, string documentId, int position, bool inTitle)
        {
            if (!_postings.TryGetValue(term, out Dictionary<string, List<TokenOccurrence>> docMap))
            {
                docMap = new Dictionary<string, List<TokenOccurrence>>(StringComparer.Ordinal);
                _postings[term] = docMap;
            }

            if (!docMap.TryGetValue(documentId, out List<TokenOccurrence> occurrences))
            {
                occurrences = new List<TokenOccurrence>();
                docMap[documentId] = occurrences;
            }

            occurrences.Add(new TokenOccurrence(documentId, position, inTitle));
        }

        private void RemoveDocumentInternal(string documentId)
        {
            _documentsById.Remove(documentId);
            if (_documentTokenCounts.TryGetValue(documentId, out int tokenCount))
            {
                _totalIndexedTokens -= tokenCount;
                _documentTokenCounts.Remove(documentId);
            }

            var emptyTerms = new List<string>();
            foreach (KeyValuePair<string, Dictionary<string, List<TokenOccurrence>>> entry in _postings)
            {
                if (entry.Value.Remove(documentId) && entry.Value.Count == 0)
                {
                    emptyTerms.Add(entry.Key);
                }
            }

            foreach (string term in emptyTerms)
            {
                _postings.Remove(term);
            }
        }

        /// <summary>
        /// Evaluates a polymorphic <see cref="QueryExpression"/> and returns ranked search hits with snippets.
        /// </summary>
        public IReadOnlyList<SearchHit> Search(
            QueryExpression query,
            int topK = 10,
            ISearchTelemetrySink<IndexTelemetryEvent> sink = null)
        {
            if (query == null)
            {
                throw new ArgumentNullException(nameof(query));
            }
            if (topK < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(topK), "topK must be at least 1.");
            }

            Stopwatch sw = Stopwatch.StartNew();
            IReadOnlyDictionary<string, double> scores = query.Evaluate(this);
            var highlightTerms = new HashSet<string>(query.CollectHighlightTerms(this), StringComparer.Ordinal);

            List<SearchHit> hits = scores
                .OrderByDescending(kvp => kvp.Value)
                .ThenBy(kvp => kvp.Key, StringComparer.Ordinal)
                .Take(topK)
                .Select(kvp =>
                {
                    SearchDocument doc = _documentsById[kvp.Key];
                    IReadOnlyList<string> matchedInDoc = highlightTerms
                        .Where(t => _postings.TryGetValue(t, out var docMap) && docMap.ContainsKey(doc.DocumentId))
                        .OrderBy(t => t, StringComparer.Ordinal)
                        .ToList()
                        .AsReadOnly();

                    string snippet = BuildHighlightedSnippet(doc.Body, matchedInDoc);
                    return new SearchHit(doc, kvp.Value, matchedInDoc, snippet);
                })
                .ToList();

            sw.Stop();

            EmitTelemetry(
                SearchEventKind.QueryExecuted,
                $"Query={query.ToQueryString()} -> {scores.Count} matches (returned {hits.Count})",
                sw.Elapsed.TotalMilliseconds,
                sink);

            return hits.AsReadOnly();
        }

        internal IReadOnlyCollection<string> GetDocumentIds() => _documentsById.Keys;

        internal IEnumerable<string> GetMatchingPrefixTerms(string normalizedPrefix) =>
            _postings.Keys
                .Where(term => term.StartsWith(normalizedPrefix, StringComparison.Ordinal))
                .OrderBy(term => term, StringComparer.Ordinal);

        internal IReadOnlyDictionary<string, double> ComputeTermTfIdfScores(string normalizedTerm, double boost)
        {
            if (_documentsById.Count == 0 ||
                !_postings.TryGetValue(normalizedTerm, out Dictionary<string, List<TokenOccurrence>> docMap))
            {
                return new Dictionary<string, double>();
            }

            int docFreq = docMap.Count;
            double idf = Math.Log(1.0 + (_documentsById.Count / (double)docFreq));
            var scores = new Dictionary<string, double>(docMap.Count, StringComparer.Ordinal);

            foreach (KeyValuePair<string, List<TokenOccurrence>> entry in docMap)
            {
                string docId = entry.Key;
                List<TokenOccurrence> occurrences = entry.Value;

                double weightedCount = occurrences.Sum(o => o.InTitle ? TitleTermWeight : 1.0);
                int docLength = Math.Max(1, _documentTokenCounts[docId]);
                double tf = weightedCount / Math.Sqrt(docLength);

                scores[docId] = Math.Round(tf * idf * boost, 4, MidpointRounding.AwayFromZero);
            }

            return scores;
        }

        internal IReadOnlyDictionary<string, double> EvaluateExactPhrase(
            IReadOnlyList<string> phraseTokens,
            double boost)
        {
            var matches = new Dictionary<string, double>(StringComparer.Ordinal);
            if (_documentsById.Count == 0 || phraseTokens.Count == 0)
            {
                return matches;
            }

            // Intersect candidate documents containing every token in the phrase.
            List<Dictionary<string, List<TokenOccurrence>>> termPostingMaps = new(phraseTokens.Count);
            foreach (string token in phraseTokens)
            {
                if (!_postings.TryGetValue(token, out Dictionary<string, List<TokenOccurrence>> map))
                {
                    return matches;
                }
                termPostingMaps.Add(map);
            }

            IEnumerable<string> candidateDocs = termPostingMaps[0].Keys;
            for (int i = 1; i < termPostingMaps.Count; i++)
            {
                candidateDocs = candidateDocs.Intersect(termPostingMaps[i].Keys, StringComparer.Ordinal);
            }

            foreach (string docId in candidateDocs)
            {
                int phraseMatchCount = CountAdjacentPhraseMatches(docId, termPostingMaps);
                if (phraseMatchCount > 0)
                {
                    double avgIdf = phraseTokens.Average(t =>
                        Math.Log(1.0 + (_documentsById.Count / (double)_postings[t].Count)));
                    int docLength = Math.Max(1, _documentTokenCounts[docId]);
                    double score = (phraseMatchCount / Math.Sqrt(docLength)) * avgIdf * PhraseBonusFactor * boost;
                    matches[docId] = Math.Round(score, 4, MidpointRounding.AwayFromZero);
                }
            }

            return matches;
        }

        private static int CountAdjacentPhraseMatches(
            string docId,
            IReadOnlyList<Dictionary<string, List<TokenOccurrence>>> termPostingMaps)
        {
            List<TokenOccurrence> anchorOccurrences = termPostingMaps[0][docId];
            var subsequentPositionSets = new HashSet<int>[termPostingMaps.Count - 1];

            for (int i = 1; i < termPostingMaps.Count; i++)
            {
                subsequentPositionSets[i - 1] = new HashSet<int>(
                    termPostingMaps[i][docId].Select(o => o.Position));
            }

            int matchCount = 0;
            foreach (TokenOccurrence anchor in anchorOccurrences)
            {
                bool allAdjacentFound = true;
                for (int offset = 1; offset < termPostingMaps.Count; offset++)
                {
                    if (!subsequentPositionSets[offset - 1].Contains(anchor.Position + offset))
                    {
                        allAdjacentFound = false;
                        break;
                    }
                }

                if (allAdjacentFound)
                {
                    matchCount++;
                }
            }

            return matchCount;
        }

        private static string BuildHighlightedSnippet(string body, IReadOnlyList<string> matchedTerms)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return string.Empty;
            }

            if (matchedTerms.Count == 0)
            {
                return body.Length <= 110 ? body : body.Substring(0, 107) + "...";
            }

            string pattern = $@"\b({string.Join("|", matchedTerms.Select(Regex.Escape))})\b";
            Match firstMatch = Regex.Match(body, pattern, RegexOptions.IgnoreCase);

            string excerpt;
            if (!firstMatch.Success || body.Length <= 120)
            {
                excerpt = body.Length <= 120 ? body : body.Substring(0, 117) + "...";
            }
            else
            {
                int start = Math.Max(0, firstMatch.Index - 35);
                int length = Math.Min(115, body.Length - start);
                string prefix = start > 0 ? "..." : string.Empty;
                string suffix = start + length < body.Length ? "..." : string.Empty;
                excerpt = prefix + body.Substring(start, length).Trim() + suffix;
            }

            return Regex.Replace(
                excerpt,
                pattern,
                m => $"**{m.Value}**",
                RegexOptions.IgnoreCase);
        }

        private void EmitTelemetry(
            SearchEventKind kind,
            string detail,
            double elapsedMs,
            ISearchTelemetrySink<IndexTelemetryEvent> sink)
        {
            var telemetry = new IndexTelemetryEvent(
                kind,
                DateTimeOffset.UtcNow,
                detail,
                _documentsById.Count,
                Math.Round(elapsedMs, 3));

            sink?.Record(telemetry);
            IndexUpdated?.Invoke(this, new SearchIndexEventArgs(telemetry));
        }

        /// <summary>
        /// Streams documents belonging to a category ordered newest-first using yield return.
        /// </summary>
        public IEnumerable<SearchDocument> StreamDocumentsByCategory(DocumentCategory category)
        {
            foreach (SearchDocument doc in _documentsById.Values
                         .Where(d => d.Category == category)
                         .OrderByDescending(d => d.PublishedAt))
            {
                yield return doc;
            }
        }

        /// <summary>
        /// Classifies a query AST using C# recursive pattern matching.
        /// </summary>
        public static (QueryComplexityTier Tier, string Description) ClassifyQuery(QueryExpression query) =>
            query switch
            {
                null => (QueryComplexityTier.Simple, "Null query"),
                NotQuery => (QueryComplexityTier.Negated, "Corpus-wide negation filter"),
                AndQuery { Right: NotQuery } or AndQuery { Left: NotQuery } =>
                    (QueryComplexityTier.Negated, "Conjunction with exclusion filter"),
                PhraseQuery phrase =>
                    (QueryComplexityTier.Positional, $"Exact adjacent phrase match (\"{phrase.RawPhrase}\")"),
                AndQuery or OrQuery =>
                    (QueryComplexityTier.Compound, "Multi-branch Boolean AST"),
                PrefixQuery prefix =>
                    (QueryComplexityTier.Simple, $"Vocabulary prefix scan ({prefix.RawPrefix}*)"),
                TermQuery term when term.Boost > ScoreWeight.Unit =>
                    (QueryComplexityTier.Simple, $"Boosted single-term query ({term.RawTerm}^{term.Boost.Value:0.##})"),
                TermQuery =>
                    (QueryComplexityTier.Simple, "Single-term TF-IDF lookup"),
                _ => (QueryComplexityTier.Compound, "Custom query expression")
            };

        /// <summary>
        /// Classifies the strength of a hit using relational and property pattern matching.
        /// </summary>
        public static string ClassifyHitStrength(SearchHit hit) => hit switch
        {
            null => "No Match",
            { RelevanceScore: >= 1.5, MatchedTerms.Count: >= 2 } => "High-Confidence Multi-Term Hit",
            { RelevanceScore: >= 0.8 } => "Strong Relevance Hit",
            { RelevanceScore: >= 0.3 } => "Moderate Relevance Hit",
            _ => "Baseline / Filter Hit"
        };

        /// <summary>
        /// Returns top vocabulary terms ordered by document frequency, then total corpus occurrences.
        /// </summary>
        public IReadOnlyList<TermFrequencyStat> GetTopVocabularyTerms(int count = 5)
        {
            if (count < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(count), "Count must be positive.");
            }

            return _postings
                .Select(kvp => new TermFrequencyStat(
                    Term: kvp.Key,
                    DocumentFrequency: kvp.Value.Count,
                    TotalOccurrences: kvp.Value.Values.Sum(list => list.Count)))
                .OrderByDescending(stat => stat.DocumentFrequency)
                .ThenByDescending(stat => stat.TotalOccurrences)
                .ThenBy(stat => stat.Term, StringComparer.Ordinal)
                .Take(count)
                .ToList()
                .AsReadOnly();
        }

        /// <summary>
        /// Returns a covariant health snapshot summarizing corpus size, vocabulary, and category mix.
        /// </summary>
        public IndexHealthSnapshot GetSnapshot()
        {
            double avgLength = _documentsById.Count == 0
                ? 0.0
                : Math.Round(_totalIndexedTokens / (double)_documentsById.Count, 2);

            IReadOnlyDictionary<DocumentCategory, int> breakdown = _documentsById.Values
                .GroupBy(d => d.Category)
                .OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.Count());

            return new IndexHealthSnapshot(
                TotalDocuments: _documentsById.Count,
                UniqueVocabularyTerms: _postings.Count,
                TotalIndexedTokens: _totalIndexedTokens,
                AverageDocumentLength: avgLength,
                CategoryBreakdown: breakdown);
        }

        public IEnumerator<SearchDocument> GetEnumerator() => _documentsById.Values.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    #endregion

    #region Demonstration Entry Point

    /// <summary>
    /// Runnable demonstration for the 2026-12-09 In-Memory Full-Text Search &amp; Boolean Query AST Engine.
    /// </summary>
    public static class Day20261209Solution
    {
        public static void Run()
        {
            Console.WriteLine("=== Day 2026-12-09: In-Memory Full-Text Search & Boolean Query AST Engine ===\n");

            var telemetrySink = new ConsoleTelemetrySink(echoToConsole: true);
            var index = new InvertedSearchIndex(TextAnalysisPipeline.CreateDefault());

            int eventNotifications = 0;
            index.IndexUpdated += (_, _) => eventNotifications++;

            // 1. Index a technical knowledge base corpus
            Console.WriteLine("--- 1. Indexing Technical Knowledge Base ---");
            var seedDocuments = new[]
            {
                new SearchDocument(
                    "DOC-101",
                    "Distributed Consensus with Raft",
                    "Alice",
                    DocumentCategory.Architecture,
                    "Raft achieves distributed consensus through leader election and replicated log entries across cluster nodes.",
                    new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero)),
                new SearchDocument(
                    "DOC-102",
                    "Event Streaming Pipeline Observability",
                    "Bob",
                    DocumentCategory.Operations,
                    "OpenTelemetry traces and structured metrics provide real-time observability for distributed event streaming pipelines.",
                    new DateTimeOffset(2026, 11, 18, 14, 30, 0, TimeSpan.Zero)),
                new SearchDocument(
                    "DOC-103",
                    "Zero-Trust Service Mesh Security",
                    "Clara",
                    DocumentCategory.Security,
                    "Mutual TLS certificates rotate automatically to enforce zero-trust identity across microservice boundaries.",
                    new DateTimeOffset(2026, 11, 24, 11, 15, 0, TimeSpan.Zero)),
                new SearchDocument(
                    "DOC-104",
                    "Legacy Monolith Consensus Bottlenecks",
                    "Alice",
                    DocumentCategory.Architecture,
                    "Before migrating away from legacy polling, consensus latency spiked whenever distributed locks contended.",
                    new DateTimeOffset(2026, 10, 05, 8, 45, 0, TimeSpan.Zero)),
                new SearchDocument(
                    "DOC-105",
                    "High-Throughput Search Index Compaction",
                    "Devon",
                    DocumentCategory.Engineering,
                    "Immutable inverted index segments merge asynchronously to keep full-text search latency predictable under heavy writes.",
                    new DateTimeOffset(2026, 12, 01, 16, 0, 0, TimeSpan.Zero)),
                new SearchDocument(
                    "DOC-106",
                    "Observable Incident Runbooks for On-Call",
                    "Bob",
                    DocumentCategory.Operations,
                    "Actionable incident runbooks link alert thresholds directly to observable dashboards and rollback scripts.",
                    new DateTimeOffset(2026, 12, 03, 10, 20, 0, TimeSpan.Zero))
            };

            // Contravariance: ConsoleTelemetrySink (ISearchTelemetrySink<object>) passed as ISearchTelemetrySink<IndexTelemetryEvent>
            foreach (SearchDocument doc in seedDocuments)
            {
                index.IndexDocument(doc, telemetrySink);
            }

            // 2. Indexer & Guard Validation
            Console.WriteLine("\n--- 2. Indexer Lookup & Exception Guards ---");
            SearchDocument fetched = index["DOC-101"];
            Console.WriteLine($"  Indexer['DOC-101']: {fetched.Title} by {fetched.Author} [{fetched.Category}]");

            try
            {
                _ = index["DOC-999"];
            }
            catch (SearchIndexException ex)
            {
                Console.WriteLine($"  Caught [{ex.ErrorCode}] ({ex.SubjectId}): {ex.Message}");
            }

            try
            {
                QueryExpression invalidStopwordOnly = new TermQuery("the");
                index.Search(invalidStopwordOnly);
            }
            catch (SearchIndexException ex)
            {
                Console.WriteLine($"  Caught [{ex.ErrorCode}] ({ex.SubjectId}): {ex.Message}");
            }

            // 3. Exact Positional Phrase Query vs Separated Terms
            Console.WriteLine("\n--- 3. Exact Positional Phrase Query (\"distributed consensus\") ---");
            QueryExpression phraseQuery = new PhraseQuery("distributed consensus", new ScoreWeight(1.5));
            PrintSearchResults(index, phraseQuery, telemetrySink);

            // 4. Prefix Wildcard Query
            Console.WriteLine("\n--- 4. Wildcard Prefix Query (observ*) ---");
            QueryExpression prefixQuery = new PrefixQuery("observ*");
            PrintSearchResults(index, prefixQuery, telemetrySink);

            // 5. Compound Boolean AST via Overloaded Operators (&, |, !)
            Console.WriteLine("\n--- 5. Compound Boolean AST: (consensus | observability) & !legacy ---");
            QueryExpression booleanAst =
                (new TermQuery("consensus", new ScoreWeight(1.4)) | new PrefixQuery("observ*"))
                & !new TermQuery("legacy");

            Console.WriteLine("  AST Tree:");
            Console.WriteLine(booleanAst.DescribeTree(2));
            PrintSearchResults(index, booleanAst, telemetrySink);

            // 6. Document Removal & Vocabulary Cleanup Verification
            Console.WriteLine("\n--- 6. Document Removal & Upsert Consistency ---");
            index.RemoveDocument("DOC-104", telemetrySink);
            IReadOnlyList<SearchHit> afterRemoval = index.Search(new TermQuery("legacy"));
            Console.WriteLine($"  Hits for 'legacy' after removing DOC-104: {afterRemoval.Count}");

            // 7. Iterator (yield return), Covariant Snapshot & LINQ Analytics
            Console.WriteLine("\n--- 7. Category Stream, Covariant Snapshot & LINQ Corpus Analytics ---");
            foreach (SearchDocument opsDoc in index.StreamDocumentsByCategory(DocumentCategory.Operations))
            {
                Console.WriteLine($"  Operations Stream -> {opsDoc.DocumentId}: {opsDoc.Title} ({opsDoc.PublishedAt:yyyy-MM-dd})");
            }

            IIndexStatsProvider<object> covariantStats = index;
            var snapshot = (IndexHealthSnapshot)covariantStats.GetSnapshot();
            Console.WriteLine(
                $"\n  Health Snapshot: Docs={snapshot.TotalDocuments}, Vocab={snapshot.UniqueVocabularyTerms}, " +
                $"Tokens={snapshot.TotalIndexedTokens}, AvgLen={snapshot.AverageDocumentLength:0.00}");
            Console.WriteLine($"  Total IndexUpdated Events Observed: {eventNotifications}");

            Console.WriteLine("  Top 5 Vocabulary Terms:");
            foreach (TermFrequencyStat stat in index.GetTopVocabularyTerms(5))
            {
                Console.WriteLine($"    {stat.Term,-16} -> docFreq={stat.DocumentFrequency}, occurrences={stat.TotalOccurrences}");
            }

            Console.WriteLine("\n  Category Breakdown:");
            foreach (KeyValuePair<DocumentCategory, int> cat in snapshot.CategoryBreakdown)
            {
                Console.WriteLine($"    {cat.Key,-14}: {cat.Value} doc(s)");
            }

            Console.WriteLine("\n======================================================================");
        }

        private static void PrintSearchResults(
            InvertedSearchIndex index,
            QueryExpression query,
            ISearchTelemetrySink<IndexTelemetryEvent> sink)
        {
            (QueryComplexityTier tier, string summary) = InvertedSearchIndex.ClassifyQuery(query);
            Console.WriteLine($"  Query: {query.ToQueryString()} | Complexity={tier} ({summary})");

            IReadOnlyList<SearchHit> hits = index.Search(query, topK: 5, sink: sink);
            if (hits.Count == 0)
            {
                Console.WriteLine("  (No matching documents)");
                return;
            }

            foreach (SearchHit hit in hits)
            {
                string strength = InvertedSearchIndex.ClassifyHitStrength(hit);
                Console.WriteLine(
                    $"  - {hit.Document.DocumentId} [{hit.RelevanceScore:0.0000}] ({strength}) | {hit.Document.Title}");
                Console.WriteLine($"    Snippet: {hit.Snippet}");
            }
        }
    }

    #endregion
}
