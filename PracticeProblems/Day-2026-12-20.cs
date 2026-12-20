using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-20
    /// Topic: Time-Series Telemetry, Streaming Window Aggregation &amp; Anomaly Detection Engine
    ///        (Immutable MetricSeriesKey &amp; SampleTimestamp Value Objects with Operator Overloading,
    ///         Polymorphic MetricSeries, WindowSpec &amp; AlertRule Hierarchies, Counter-Reset Rate
    ///         &amp; Histogram Quantile Interpolation, Out-of-Order Watermark Gating, Multi-Tier
    ///         Retention Compaction, Z-Score &amp; EWMA Anomaly Detectors, Generic Variance, Custom
    ///         Indexers, yield return Streaming Iterators, Pattern Matching &amp; LINQ Diagnostics)
    ///
    /// Problem Statement:
    /// Design and implement an in-memory Time-Series Telemetry &amp; Streaming Window Engine:
    /// 1. Define domain enums ('MetricKind', 'WindowSemantics', 'RetentionTier', 'AlertSeverity',
    ///    'AnomalyMethod', 'TelemetryErrorCode'), immutable value objects ('SampleTimestamp' with
    ///    bucket alignment and TimeSpan arithmetic/comparison operators; 'WindowBounds' with
    ///    containment, overlap checks, and intersection '&amp;' operator; 'MetricSeriesKey' with
    ///    canonical sorted label normalization and selector matching; 'MetricSample'), immutable
    ///    records ('RollupBucket', 'WindowAggregationResult', 'AnomalyAlertRecord',
    ///    'SeriesCompactionPlan', 'TelemetryAuditEvent', 'SeriesHealthSummary',
    ///    'TelemetryEngineReport'), 'TelemetryAlertEventArgs', and 'TelemetryEngineException'.
    /// 2. Define focused interfaces demonstrating SRP, Strategy, and generic variance:
    ///    - 'IWindowAggregator': Deterministic window aggregations ('SumAggregator',
    ///      'AverageAggregator', 'PercentileAggregator').
    ///    - 'IAnomalyDetector': Pluggable anomaly evaluation ('StaticThresholdDetector',
    ///      'ZScoreAnomalyDetector', 'EwmaDriftDetector').
    ///    - 'IRetentionCompactor': Multi-tier downsampling strategies ('AverageDownsamplingCompactor',
    ///      'MinMaxEnvelopeCompactor').
    ///    - 'ITelemetryObserver&lt;in TEvent&gt;': Contravariant telemetry audit event sink.
    ///    - 'ITelemetryDiagnosticsProvider&lt;out TReport&gt;': Covariant engine diagnostics provider.
    /// 3. Build OOP inheritance hierarchies:
    ///    - 'MetricSeries' (abstract) -&gt; 'CounterSeries' (reset-aware monotonic counter &amp; rate/sec),
    ///      'GaugeSeries' (instantaneous measurements &amp; delta tracking), 'HistogramSeries' (sealed,
    ///      bounded latency buckets &amp; interpolated quantiles P50/P95/P99).
    ///    - 'WindowSpec' (abstract) -&gt; 'TumblingWindowSpec', 'SlidingWindowSpec',
    ///      'SessionWindowSpec' (sealed, dynamic inactivity-gap sessionization).
    ///    - 'AlertRule' (abstract) -&gt; 'ThresholdAlertRule', 'StatisticalAnomalyAlertRule' (sealed)
    ///      with cooldown suppression.
    /// 4. Implement 'TimeSeriesTelemetryEngine' (IEnumerable&lt;MetricSeries&gt;,
    ///    ITelemetryDiagnosticsProvider&lt;TelemetryEngineReport&gt;):
    ///    - Expose custom indexers ('this[string seriesId]', 'this[MetricSeriesKey key]',
    ///      'this[string metricName, IReadOnlyDictionary&lt;string, string&gt; selector]').
    ///    - Ingest samples with out-of-order watermark gating, execute lazy 'yield return' window
    ///      aggregations, run retention compaction from HotRaw to WarmRollup/ColdArchive tiers,
    ///      evaluate alert rules with cooldowns, emit domain events, and generate LINQ-powered
    ///      diagnostics with pattern-matched engine health classification.
    /// </summary>

    #region Supporting Enums, Value Objects, Records, EventArgs & Exceptions

    /// <summary>
    /// Semantic kind of a time-series metric determining valid ingestion and aggregation rules.
    /// </summary>
    public enum MetricKind
    {
        Counter,
        Gauge,
        Histogram
    }

    /// <summary>
    /// Partitioning semantics used when slicing a time series into evaluation windows.
    /// </summary>
    public enum WindowSemantics
    {
        Tumbling,
        Sliding,
        Session
    }

    /// <summary>
    /// Storage lifecycle tier controlling resolution and retention of time-series points.
    /// </summary>
    public enum RetentionTier
    {
        HotRaw,
        WarmRollup,
        ColdArchive
    }

    /// <summary>
    /// Operational severity level assigned to fired anomaly alerts.
    /// </summary>
    public enum AlertSeverity
    {
        Info,
        Warning,
        Critical
    }

    /// <summary>
    /// Detection algorithm used to classify an observed window value as anomalous.
    /// </summary>
    public enum AnomalyMethod
    {
        StaticThreshold,
        ZScore,
        EwmaDrift
    }

    /// <summary>
    /// Categorized error codes thrown by the time-series telemetry engine.
    /// </summary>
    public enum TelemetryErrorCode
    {
        InvalidSeriesId,
        DuplicateSeries,
        SeriesNotFound,
        InvalidMetricName,
        InvalidLabel,
        InvalidSampleValue,
        InvalidWindowSpec,
        InvalidRetentionTier,
        InvalidQuantile,
        InvalidDetectorConfig
    }

    /// <summary>
    /// Immutable UTC epoch-millisecond timestamp supporting bucket alignment and TimeSpan arithmetic.
    /// </summary>
    public readonly struct SampleTimestamp : IEquatable<SampleTimestamp>, IComparable<SampleTimestamp>
    {
        public SampleTimestamp(long epochMilliseconds)
        {
            EpochMilliseconds = epochMilliseconds;
        }

        public long EpochMilliseconds { get; }

        public static SampleTimestamp FromUtc(DateTime utcDateTime)
        {
            DateTime normalized = utcDateTime.Kind == DateTimeKind.Utc
                ? utcDateTime
                : utcDateTime.ToUniversalTime();

            return new SampleTimestamp(new DateTimeOffset(normalized).ToUnixTimeMilliseconds());
        }

        public DateTime ToUtcDateTime() =>
            DateTimeOffset.FromUnixTimeMilliseconds(EpochMilliseconds).UtcDateTime;

        /// <summary>
        /// Floors this timestamp to the nearest aligned boundary of <paramref name="bucketSize"/>.
        /// </summary>
        public SampleTimestamp AlignToBucket(TimeSpan bucketSize)
        {
            long bucketMs = (long)bucketSize.TotalMilliseconds;
            if (bucketMs <= 0)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidWindowSpec,
                    "Bucket alignment duration must be strictly positive.");
            }

            long remainder = EpochMilliseconds % bucketMs;
            if (remainder < 0)
            {
                remainder += bucketMs;
            }

            return new SampleTimestamp(EpochMilliseconds - remainder);
        }

        public int CompareTo(SampleTimestamp other) => EpochMilliseconds.CompareTo(other.EpochMilliseconds);

        public bool Equals(SampleTimestamp other) => EpochMilliseconds == other.EpochMilliseconds;

        public override bool Equals(object obj) => obj is SampleTimestamp other && Equals(other);

        public override int GetHashCode() => EpochMilliseconds.GetHashCode();

        public override string ToString() => ToUtcDateTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        public static SampleTimestamp operator +(SampleTimestamp timestamp, TimeSpan delta) =>
            new SampleTimestamp(checked(timestamp.EpochMilliseconds + (long)delta.TotalMilliseconds));

        public static SampleTimestamp operator -(SampleTimestamp timestamp, TimeSpan delta) =>
            new SampleTimestamp(checked(timestamp.EpochMilliseconds - (long)delta.TotalMilliseconds));

        public static TimeSpan operator -(SampleTimestamp end, SampleTimestamp start) =>
            TimeSpan.FromMilliseconds(checked(end.EpochMilliseconds - start.EpochMilliseconds));

        public static bool operator ==(SampleTimestamp left, SampleTimestamp right) => left.Equals(right);

        public static bool operator !=(SampleTimestamp left, SampleTimestamp right) => !left.Equals(right);

        public static bool operator <(SampleTimestamp left, SampleTimestamp right) => left.EpochMilliseconds < right.EpochMilliseconds;

        public static bool operator >(SampleTimestamp left, SampleTimestamp right) => left.EpochMilliseconds > right.EpochMilliseconds;

        public static bool operator <=(SampleTimestamp left, SampleTimestamp right) => left.EpochMilliseconds <= right.EpochMilliseconds;

        public static bool operator >=(SampleTimestamp left, SampleTimestamp right) => left.EpochMilliseconds >= right.EpochMilliseconds;
    }

    /// <summary>
    /// Immutable half-open time interval [Start, End) supporting containment, overlap, and intersection.
    /// </summary>
    public readonly struct WindowBounds : IEquatable<WindowBounds>
    {
        public WindowBounds(SampleTimestamp start, SampleTimestamp end)
        {
            if (end <= start)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidWindowSpec,
                    $"Window end ({end}) must be strictly greater than start ({start}).");
            }

            Start = start;
            End = end;
        }

        public SampleTimestamp Start { get; }
        public SampleTimestamp End { get; }
        public TimeSpan Duration => End - Start;

        public bool Contains(SampleTimestamp timestamp) => timestamp >= Start && timestamp < End;

        public bool Overlaps(WindowBounds other) => Start < other.End && other.Start < End;

        /// <summary>
        /// Computes the overlapping intersection of two intervals, or null when disjoint.
        /// </summary>
        public static WindowBounds? operator &(WindowBounds left, WindowBounds right)
        {
            SampleTimestamp maxStart = left.Start >= right.Start ? left.Start : right.Start;
            SampleTimestamp minEnd = left.End <= right.End ? left.End : right.End;

            return minEnd > maxStart ? new WindowBounds(maxStart, minEnd) : null;
        }

        public bool Equals(WindowBounds other) => Start == other.Start && End == other.End;

        public override bool Equals(object obj) => obj is WindowBounds other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Start, End);

        public override string ToString() => $"[{Start} .. {End})";

        public static bool operator ==(WindowBounds left, WindowBounds right) => left.Equals(right);

        public static bool operator !=(WindowBounds left, WindowBounds right) => !left.Equals(right);
    }

    /// <summary>
    /// Immutable canonical metric identifier combining metric name and sorted key-value labels.
    /// </summary>
    public sealed class MetricSeriesKey : IEquatable<MetricSeriesKey>, IComparable<MetricSeriesKey>
    {
        private readonly SortedDictionary<string, string> _labels;

        public MetricSeriesKey(string metricName, IEnumerable<KeyValuePair<string, string>> labels = null)
        {
            if (string.IsNullOrWhiteSpace(metricName))
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidMetricName,
                    "Metric name cannot be null or whitespace.");
            }

            MetricName = metricName.Trim();
            _labels = new SortedDictionary<string, string>(StringComparer.Ordinal);

            if (labels != null)
            {
                foreach (KeyValuePair<string, string> kv in labels)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                    {
                        throw new TelemetryEngineException(
                            TelemetryErrorCode.InvalidLabel,
                            "Metric label keys and values must be non-empty.");
                    }

                    _labels[kv.Key.Trim()] = kv.Value.Trim();
                }
            }

            CanonicalKey = BuildCanonicalString(MetricName, _labels);
        }

        public string MetricName { get; }
        public IReadOnlyDictionary<string, string> Labels => _labels;
        public string CanonicalKey { get; }

        /// <summary>
        /// Checks whether this series matches a metric name (optional if wildcard "*") and all selector tags.
        /// </summary>
        public bool MatchesSelector(string metricNameFilter, IReadOnlyDictionary<string, string> labelSelector)
        {
            if (!string.IsNullOrWhiteSpace(metricNameFilter) &&
                !string.Equals(metricNameFilter.Trim(), "*", StringComparison.Ordinal) &&
                !string.Equals(MetricName, metricNameFilter.Trim(), StringComparison.Ordinal))
            {
                return false;
            }

            if (labelSelector == null || labelSelector.Count == 0)
            {
                return true;
            }

            foreach (KeyValuePair<string, string> required in labelSelector)
            {
                if (!_labels.TryGetValue(required.Key, out string actual) ||
                    !string.Equals(actual, required.Value, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        public int CompareTo(MetricSeriesKey other) =>
            other is null ? 1 : string.CompareOrdinal(CanonicalKey, other.CanonicalKey);

        public bool Equals(MetricSeriesKey other) =>
            other is not null && string.Equals(CanonicalKey, other.CanonicalKey, StringComparison.Ordinal);

        public override bool Equals(object obj) => Equals(obj as MetricSeriesKey);

        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(CanonicalKey);

        public override string ToString() => CanonicalKey;

        public static bool operator ==(MetricSeriesKey left, MetricSeriesKey right) =>
            ReferenceEquals(left, right) || (left is not null && left.Equals(right));

        public static bool operator !=(MetricSeriesKey left, MetricSeriesKey right) => !(left == right);

        private static string BuildCanonicalString(string metricName, SortedDictionary<string, string> labels)
        {
            if (labels.Count == 0)
            {
                return metricName;
            }

            var sb = new StringBuilder(metricName).Append('{');
            bool first = true;
            foreach (KeyValuePair<string, string> kv in labels)
            {
                if (!first)
                {
                    sb.Append(',');
                }

                sb.Append(kv.Key).Append('=').Append(kv.Value);
                first = false;
            }

            return sb.Append('}').ToString();
        }
    }

    /// <summary>
    /// Immutable telemetry observation pairing a timestamp with a finite double measurement.
    /// </summary>
    public readonly record struct MetricSample(SampleTimestamp Timestamp, double Value);

    /// <summary>
    /// Downsampled rollup bucket stored in WarmRollup or ColdArchive tiers.
    /// </summary>
    public sealed record RollupBucket(
        WindowBounds Bounds,
        RetentionTier Tier,
        int SampleCount,
        double MinValue,
        double MaxValue,
        double AverageValue,
        double SumValue);

    /// <summary>
    /// Deterministic result of evaluating an aggregator over a single time window.
    /// </summary>
    public sealed record WindowAggregationResult(
        string SeriesId,
        MetricSeriesKey Key,
        WindowSemantics Semantics,
        WindowBounds Bounds,
        string AggregatorName,
        int SampleCount,
        double Value,
        bool IsEmpty);

    /// <summary>
    /// Record capturing a triggered anomaly alert with detector reasoning and severity.
    /// </summary>
    public sealed record AnomalyAlertRecord(
        string RuleId,
        string SeriesId,
        MetricSeriesKey Key,
        AlertSeverity Severity,
        AnomalyMethod Method,
        SampleTimestamp EvaluatedAt,
        double ObservedValue,
        double BaselineReference,
        string Explanation);

    /// <summary>
    /// Summary of a retention compaction pass moving raw samples into coarser rollup buckets.
    /// </summary>
    public sealed record SeriesCompactionPlan(
        string SeriesId,
        RetentionTier TargetTier,
        SampleTimestamp CutoffTimestamp,
        int RawSamplesCompacted,
        int RollupBucketsCreated,
        double CompressionRatio,
        DateTime ExecutedAtUtc);

    /// <summary>
    /// Base audit event emitted by the telemetry engine and consumed by contravariant observers.
    /// </summary>
    public record TelemetryAuditEvent(
        DateTime TimestampUtc,
        string Category,
        string SeriesId,
        string Details);

    /// <summary>
    /// Specialized audit event emitted whenever an anomaly rule fires or cools down.
    /// </summary>
    public sealed record AnomalyAuditEvent(
        DateTime TimestampUtc,
        string SeriesId,
        string RuleId,
        AlertSeverity Severity,
        string Details) : TelemetryAuditEvent(TimestampUtc, "AnomalyTriggered", SeriesId, Details);

    /// <summary>
    /// Per-series diagnostic summary built via LINQ across active series in the engine.
    /// </summary>
    public sealed record SeriesHealthSummary(
        string SeriesId,
        string CanonicalKey,
        MetricKind Kind,
        int HotSampleCount,
        int RollupBucketCount,
        int LateSamplesDropped,
        double LatestValue,
        int FiredAlertCount);

    /// <summary>
    /// Engine-wide diagnostics report exposing cardinality, compaction, alert, and health posture.
    /// </summary>
    public sealed record TelemetryEngineReport(
        DateTime GeneratedAtUtc,
        string HealthClassification,
        int TotalSeriesCount,
        long TotalHotSamples,
        long TotalRollupBuckets,
        long TotalLateSamplesDropped,
        int ActiveAlertRuleCount,
        int TotalAlertsFired,
        IReadOnlyList<SeriesHealthSummary> SeriesSummaries);

    /// <summary>
    /// Event arguments published for telemetry ingestion, compaction, and anomaly events.
    /// </summary>
    public sealed class TelemetryAlertEventArgs : EventArgs
    {
        public TelemetryAlertEventArgs(
            string category,
            string seriesId,
            string details,
            DateTime timestampUtc,
            AlertSeverity severity = AlertSeverity.Info)
        {
            Category = category;
            SeriesId = seriesId;
            Details = details;
            TimestampUtc = timestampUtc;
            Severity = severity;
        }

        public string Category { get; }
        public string SeriesId { get; }
        public string Details { get; }
        public DateTime TimestampUtc { get; }
        public AlertSeverity Severity { get; }
    }

    /// <summary>
    /// Typed exception raised on invalid telemetry engine configurations or domain violations.
    /// </summary>
    public sealed class TelemetryEngineException : Exception
    {
        public TelemetryEngineException(TelemetryErrorCode errorCode, string message)
            : base($"[{errorCode}] {message}")
        {
            ErrorCode = errorCode;
        }

        public TelemetryErrorCode ErrorCode { get; }
    }

    #endregion

    #region Focused Interfaces & Generic Variance

    /// <summary>
    /// Computes an aggregate statistic over an ordered slice of samples within a window.
    /// </summary>
    public interface IWindowAggregator
    {
        string Name { get; }
        double Aggregate(IReadOnlyList<MetricSample> samples, MetricSeries series);
    }

    /// <summary>
    /// Evaluates whether an observed window value deviates anomalously from historical baseline values.
    /// </summary>
    public interface IAnomalyDetector
    {
        AnomalyMethod Method { get; }
        bool IsAnomalous(
            double observedValue,
            IReadOnlyList<double> baselineValues,
            out double referenceValue,
            out string explanation);
    }

    /// <summary>
    /// Compacts raw samples inside a time bucket into a downsampled rollup bucket.
    /// </summary>
    public interface IRetentionCompactor
    {
        string StrategyName { get; }
        RollupBucket CompactBucket(
            WindowBounds bounds,
            RetentionTier targetTier,
            IReadOnlyList<MetricSample> bucketSamples);
    }

    /// <summary>
    /// Contravariant audit event sink observing telemetry engine lifecycle events.
    /// </summary>
    public interface ITelemetryObserver<in TEvent>
    {
        void OnTelemetryEvent(TEvent telemetryEvent);
    }

    /// <summary>
    /// Covariant diagnostics provider producing telemetry health reports.
    /// </summary>
    public interface ITelemetryDiagnosticsProvider<out TReport>
    {
        TReport BuildDiagnosticsReport(DateTime utcNow);
    }

    #endregion

    #region Strategy Implementations (Aggregators, Detectors, Compactors & Audit Sink)

    /// <summary>
    /// Aggregates sample values by summation (or counter-reset-aware delta sum for counters).
    /// </summary>
    public sealed class SumAggregator : IWindowAggregator
    {
        public string Name => "Sum";

        public double Aggregate(IReadOnlyList<MetricSample> samples, MetricSeries series)
        {
            if (samples == null || samples.Count == 0)
            {
                return 0.0;
            }

            if (series is CounterSeries counter)
            {
                return counter.ComputeWindowIncrease(samples);
            }

            double sum = 0.0;
            for (int i = 0; i < samples.Count; i++)
            {
                sum += samples[i].Value;
            }

            return sum;
        }
    }

    /// <summary>
    /// Aggregates sample values using arithmetic mean.
    /// </summary>
    public sealed class AverageAggregator : IWindowAggregator
    {
        public string Name => "Avg";

        public double Aggregate(IReadOnlyList<MetricSample> samples, MetricSeries series)
        {
            if (samples == null || samples.Count == 0)
            {
                return 0.0;
            }

            double sum = 0.0;
            for (int i = 0; i < samples.Count; i++)
            {
                sum += samples[i].Value;
            }

            return sum / samples.Count;
        }
    }

    /// <summary>
    /// Aggregates sample values using linear-interpolated empirical percentile (or histogram buckets).
    /// </summary>
    public sealed class PercentileAggregator : IWindowAggregator
    {
        public PercentileAggregator(double quantile)
        {
            if (double.IsNaN(quantile) || quantile <= 0.0 || quantile >= 1.0)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidQuantile,
                    "Quantile must fall strictly inside (0.0, 1.0).");
            }

            Quantile = quantile;
            Name = $"P{(int)Math.Round(quantile * 100)}";
        }

        public double Quantile { get; }
        public string Name { get; }

        public double Aggregate(IReadOnlyList<MetricSample> samples, MetricSeries series)
        {
            if (samples == null || samples.Count == 0)
            {
                return 0.0;
            }

            if (series is HistogramSeries histogram)
            {
                return histogram.InterpolateQuantileFromSamples(samples, Quantile);
            }

            double[] sorted = samples.Select(s => s.Value).OrderBy(v => v).ToArray();
            if (sorted.Length == 1)
            {
                return sorted[0];
            }

            double position = Quantile * (sorted.Length - 1);
            int lowerIndex = (int)Math.Floor(position);
            int upperIndex = (int)Math.Ceiling(position);
            double fraction = position - lowerIndex;

            return sorted[lowerIndex] + fraction * (sorted[upperIndex] - sorted[lowerIndex]);
        }
    }

    /// <summary>
    /// Flags observations falling outside configured static lower/upper thresholds.
    /// </summary>
    public sealed class StaticThresholdDetector : IAnomalyDetector
    {
        public StaticThresholdDetector(double? minInclusive, double? maxInclusive)
        {
            if (!minInclusive.HasValue && !maxInclusive.HasValue)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidDetectorConfig,
                    "StaticThresholdDetector requires at least one bound.");
            }

            if (minInclusive.HasValue && maxInclusive.HasValue && minInclusive.Value > maxInclusive.Value)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidDetectorConfig,
                    "Minimum threshold cannot exceed maximum threshold.");
            }

            MinInclusive = minInclusive;
            MaxInclusive = maxInclusive;
        }

        public double? MinInclusive { get; }
        public double? MaxInclusive { get; }
        public AnomalyMethod Method => AnomalyMethod.StaticThreshold;

        public bool IsAnomalous(
            double observedValue,
            IReadOnlyList<double> baselineValues,
            out double referenceValue,
            out string explanation)
        {
            if (MaxInclusive.HasValue && observedValue > MaxInclusive.Value)
            {
                referenceValue = MaxInclusive.Value;
                explanation = $"Observed {observedValue:F2} exceeded upper limit {MaxInclusive.Value:F2}.";
                return true;
            }

            if (MinInclusive.HasValue && observedValue < MinInclusive.Value)
            {
                referenceValue = MinInclusive.Value;
                explanation = $"Observed {observedValue:F2} fell below lower limit {MinInclusive.Value:F2}.";
                return true;
            }

            referenceValue = MaxInclusive ?? MinInclusive ?? 0.0;
            explanation = "Within static threshold bounds.";
            return false;
        }
    }

    /// <summary>
    /// Flags observations whose standard score |x - mean| / stdDev reaches the Z-score threshold.
    /// </summary>
    public sealed class ZScoreAnomalyDetector : IAnomalyDetector
    {
        public ZScoreAnomalyDetector(double zThreshold = 2.5, int minBaselineSamples = 4)
        {
            if (zThreshold <= 0.0 || minBaselineSamples < 2)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidDetectorConfig,
                    "ZScore threshold must be positive and require at least 2 baseline samples.");
            }

            ZThreshold = zThreshold;
            MinBaselineSamples = minBaselineSamples;
        }

        public double ZThreshold { get; }
        public int MinBaselineSamples { get; }
        public AnomalyMethod Method => AnomalyMethod.ZScore;

        public bool IsAnomalous(
            double observedValue,
            IReadOnlyList<double> baselineValues,
            out double referenceValue,
            out string explanation)
        {
            if (baselineValues == null || baselineValues.Count < MinBaselineSamples)
            {
                referenceValue = observedValue;
                explanation = $"Insufficient baseline samples ({baselineValues?.Count ?? 0} < {MinBaselineSamples}).";
                return false;
            }

            double mean = baselineValues.Average();
            double variance = baselineValues.Sum(v => (v - mean) * (v - mean)) / baselineValues.Count;
            double stdDev = Math.Sqrt(variance);
            referenceValue = mean;

            if (stdDev < 1e-9)
            {
                bool shifted = Math.Abs(observedValue - mean) > 1e-6;
                explanation = shifted
                    ? $"Constant baseline ({mean:F2}) broken by observed {observedValue:F2}."
                    : "Matches constant baseline.";
                return shifted;
            }

            double zScore = Math.Abs(observedValue - mean) / stdDev;
            if (zScore >= ZThreshold)
            {
                explanation = $"Z-score {zScore:F2} >= {ZThreshold:F2} (mean={mean:F2}, stdDev={stdDev:F2}).";
                return true;
            }

            explanation = $"Normal Z-score {zScore:F2} < {ZThreshold:F2}.";
            return false;
        }
    }

    /// <summary>
    /// Flags relative drift from an exponentially weighted moving average (EWMA) baseline.
    /// </summary>
    public sealed class EwmaDriftDetector : IAnomalyDetector
    {
        public EwmaDriftDetector(double alpha = 0.35, double maxRelativeDrift = 0.40, int minBaselineSamples = 3)
        {
            if (alpha <= 0.0 || alpha > 1.0 || maxRelativeDrift <= 0.0 || minBaselineSamples < 2)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidDetectorConfig,
                    "EWMA alpha must be in (0, 1], drift > 0, and minBaselineSamples >= 2.");
            }

            Alpha = alpha;
            MaxRelativeDrift = maxRelativeDrift;
            MinBaselineSamples = minBaselineSamples;
        }

        public double Alpha { get; }
        public double MaxRelativeDrift { get; }
        public int MinBaselineSamples { get; }
        public AnomalyMethod Method => AnomalyMethod.EwmaDrift;

        public bool IsAnomalous(
            double observedValue,
            IReadOnlyList<double> baselineValues,
            out double referenceValue,
            out string explanation)
        {
            if (baselineValues == null || baselineValues.Count < MinBaselineSamples)
            {
                referenceValue = observedValue;
                explanation = $"Insufficient baseline samples ({baselineValues?.Count ?? 0} < {MinBaselineSamples}).";
                return false;
            }

            double ewma = baselineValues[0];
            for (int i = 1; i < baselineValues.Count; i++)
            {
                ewma = Alpha * baselineValues[i] + (1.0 - Alpha) * ewma;
            }

            referenceValue = ewma;
            double denominator = Math.Max(Math.Abs(ewma), 1e-6);
            double relativeDrift = Math.Abs(observedValue - ewma) / denominator;

            if (relativeDrift >= MaxRelativeDrift)
            {
                explanation = $"EWMA drift {relativeDrift:P1} >= {MaxRelativeDrift:P1} (ewma={ewma:F2}, observed={observedValue:F2}).";
                return true;
            }

            explanation = $"EWMA drift {relativeDrift:P1} within tolerance.";
            return false;
        }
    }

    /// <summary>
    /// Downsamples a raw time bucket into an arithmetic-mean rollup summary.
    /// </summary>
    public sealed class AverageDownsamplingCompactor : IRetentionCompactor
    {
        public string StrategyName => "AverageDownsample";

        public RollupBucket CompactBucket(
            WindowBounds bounds,
            RetentionTier targetTier,
            IReadOnlyList<MetricSample> bucketSamples)
        {
            if (bucketSamples == null || bucketSamples.Count == 0)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidSampleValue,
                    "Cannot compact an empty sample bucket.");
            }

            double sum = 0.0;
            double min = double.MaxValue;
            double max = double.MinValue;

            for (int i = 0; i < bucketSamples.Count; i++)
            {
                double val = bucketSamples[i].Value;
                sum += val;
                if (val < min) min = val;
                if (val > max) max = val;
            }

            double avg = sum / bucketSamples.Count;
            return new RollupBucket(bounds, targetTier, bucketSamples.Count, min, max, avg, sum);
        }
    }

    /// <summary>
    /// Downsamples a bucket while emphasizing peak envelope bounds for spike-sensitive series.
    /// </summary>
    public sealed class MinMaxEnvelopeCompactor : IRetentionCompactor
    {
        public string StrategyName => "MinMaxEnvelope";

        public RollupBucket CompactBucket(
            WindowBounds bounds,
            RetentionTier targetTier,
            IReadOnlyList<MetricSample> bucketSamples)
        {
            if (bucketSamples == null || bucketSamples.Count == 0)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidSampleValue,
                    "Cannot compact an empty sample bucket.");
            }

            double min = bucketSamples.Min(s => s.Value);
            double max = bucketSamples.Max(s => s.Value);
            double sum = bucketSamples.Sum(s => s.Value);
            double midpointEnvelope = 0.5 * (min + max);

            return new RollupBucket(bounds, targetTier, bucketSamples.Count, min, max, midpointEnvelope, sum);
        }
    }

    /// <summary>
    /// In-memory audit observer demonstrating contravariance over TelemetryAuditEvent subtypes.
    /// </summary>
    public sealed class InMemoryTelemetryAuditSink : ITelemetryObserver<TelemetryAuditEvent>
    {
        private readonly List<TelemetryAuditEvent> _events = new List<TelemetryAuditEvent>();

        public IReadOnlyList<TelemetryAuditEvent> Events => _events;

        public void OnTelemetryEvent(TelemetryAuditEvent telemetryEvent)
        {
            if (telemetryEvent != null)
            {
                _events.Add(telemetryEvent);
            }
        }
    }

    #endregion

    #region Polymorphic OOP Hierarchies (MetricSeries, WindowSpec & AlertRule)

    /// <summary>
    /// Abstract base class representing a single labeled time series with hot raw storage and rollup tiers.
    /// </summary>
    public abstract class MetricSeries
    {
        private readonly List<MetricSample> _hotSamples = new List<MetricSample>();
        private readonly List<RollupBucket> _rollups = new List<RollupBucket>();

        protected MetricSeries(string seriesId, MetricSeriesKey key)
        {
            if (string.IsNullOrWhiteSpace(seriesId))
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidSeriesId,
                    "Series ID cannot be null or whitespace.");
            }

            SeriesId = seriesId.Trim();
            Key = key ?? throw new TelemetryEngineException(
                TelemetryErrorCode.InvalidMetricName,
                "MetricSeriesKey cannot be null.");
        }

        public string SeriesId { get; }
        public MetricSeriesKey Key { get; }
        public abstract MetricKind Kind { get; }
        public IReadOnlyList<MetricSample> HotSamples => _hotSamples;
        public IReadOnlyList<RollupBucket> RollupBuckets => _rollups;
        public SampleTimestamp? HighWatermark { get; private set; }
        public int LateSamplesDropped { get; internal set; }

        /// <summary>
        /// Validates and inserts a sample in chronological order, maintaining the series high watermark.
        /// </summary>
        public virtual void RecordSample(SampleTimestamp timestamp, double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidSampleValue,
                    $"Sample value for '{SeriesId}' must be finite.");
            }

            ValidateSampleValue(timestamp, value);

            var sample = new MetricSample(timestamp, value);
            InsertChronologically(sample);

            if (!HighWatermark.HasValue || timestamp > HighWatermark.Value)
            {
                HighWatermark = timestamp;
            }
        }

        /// <summary>
        /// Hook for subclasses to enforce metric-specific invariants (e.g., non-negativity).
        /// </summary>
        protected virtual void ValidateSampleValue(SampleTimestamp timestamp, double value)
        {
        }

        /// <summary>
        /// Returns all hot raw samples falling inside [bounds.Start, bounds.End).
        /// </summary>
        public IReadOnlyList<MetricSample> GetSamplesInBounds(WindowBounds bounds)
        {
            var slice = new List<MetricSample>();
            int idx = LowerBoundIndex(bounds.Start);
            while (idx < _hotSamples.Count && _hotSamples[idx].Timestamp < bounds.End)
            {
                slice.Add(_hotSamples[idx]);
                idx++;
            }

            return slice;
        }

        /// <summary>
        /// Compacts raw samples strictly older than <paramref name="cutoff"/> into aligned rollup buckets.
        /// </summary>
        internal SeriesCompactionPlan CompactOlderThan(
            SampleTimestamp cutoff,
            RetentionTier targetTier,
            TimeSpan bucketSize,
            IRetentionCompactor compactor,
            DateTime utcNow)
        {
            if (targetTier == RetentionTier.HotRaw)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidRetentionTier,
                    "Compaction target tier must be WarmRollup or ColdArchive.");
            }

            int eligibleCount = 0;
            while (eligibleCount < _hotSamples.Count && _hotSamples[eligibleCount].Timestamp < cutoff)
            {
                eligibleCount++;
            }

            if (eligibleCount == 0)
            {
                return new SeriesCompactionPlan(SeriesId, targetTier, cutoff, 0, 0, 1.0, utcNow);
            }

            var grouped = new SortedDictionary<SampleTimestamp, List<MetricSample>>();
            for (int i = 0; i < eligibleCount; i++)
            {
                MetricSample sample = _hotSamples[i];
                SampleTimestamp bucketStart = sample.Timestamp.AlignToBucket(bucketSize);
                if (!grouped.TryGetValue(bucketStart, out List<MetricSample> bucket))
                {
                    bucket = new List<MetricSample>();
                    grouped[bucketStart] = bucket;
                }

                bucket.Add(sample);
            }

            int created = 0;
            foreach (KeyValuePair<SampleTimestamp, List<MetricSample>> kv in grouped)
            {
                var bounds = new WindowBounds(kv.Key, kv.Key + bucketSize);
                RollupBucket rollup = compactor.CompactBucket(bounds, targetTier, kv.Value);
                _rollups.Add(rollup);
                created++;
            }

            _hotSamples.RemoveRange(0, eligibleCount);
            double ratio = created > 0 ? (double)eligibleCount / created : 1.0;

            return new SeriesCompactionPlan(
                SeriesId,
                targetTier,
                cutoff,
                eligibleCount,
                created,
                ratio,
                utcNow);
        }

        private void InsertChronologically(MetricSample sample)
        {
            if (_hotSamples.Count == 0 || sample.Timestamp >= _hotSamples[_hotSamples.Count - 1].Timestamp)
            {
                _hotSamples.Add(sample);
                return;
            }

            int insertAt = UpperBoundIndex(sample.Timestamp);
            _hotSamples.Insert(insertAt, sample);
        }

        private int LowerBoundIndex(SampleTimestamp target)
        {
            int lo = 0;
            int hi = _hotSamples.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) / 2);
                if (_hotSamples[mid].Timestamp < target)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }

        private int UpperBoundIndex(SampleTimestamp target)
        {
            int lo = 0;
            int hi = _hotSamples.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) / 2);
                if (_hotSamples[mid].Timestamp <= target)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }
    }

    /// <summary>
    /// Cumulative non-negative counter supporting automatic counter-reset detection and rate/sec queries.
    /// </summary>
    public sealed class CounterSeries : MetricSeries
    {
        public CounterSeries(string seriesId, MetricSeriesKey key) : base(seriesId, key)
        {
        }

        public override MetricKind Kind => MetricKind.Counter;
        public int ResetCount { get; private set; }

        protected override void ValidateSampleValue(SampleTimestamp timestamp, double value)
        {
            if (value < 0.0)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidSampleValue,
                    $"Counter '{SeriesId}' cannot record negative value {value}.");
            }

            if (HotSamples.Count > 0)
            {
                MetricSample last = HotSamples[HotSamples.Count - 1];
                if (timestamp >= last.Timestamp && value < last.Value)
                {
                    ResetCount++;
                }
            }
        }

        /// <summary>
        /// Computes total counter increase across a sample slice while accounting for process restarts/resets.
        /// </summary>
        public double ComputeWindowIncrease(IReadOnlyList<MetricSample> samples)
        {
            if (samples == null || samples.Count < 2)
            {
                return samples != null && samples.Count == 1 ? samples[0].Value : 0.0;
            }

            double totalIncrease = 0.0;
            for (int i = 1; i < samples.Count; i++)
            {
                double prev = samples[i - 1].Value;
                double curr = samples[i].Value;
                totalIncrease += curr >= prev ? (curr - prev) : curr;
            }

            return totalIncrease;
        }

        /// <summary>
        /// Computes per-second counter throughput inside the requested window bounds.
        /// </summary>
        public double ComputeRatePerSecond(WindowBounds bounds)
        {
            IReadOnlyList<MetricSample> slice = GetSamplesInBounds(bounds);
            if (slice.Count < 2)
            {
                return 0.0;
            }

            double elapsedSeconds = (slice[slice.Count - 1].Timestamp - slice[0].Timestamp).TotalSeconds;
            if (elapsedSeconds <= 0.0)
            {
                return 0.0;
            }

            return ComputeWindowIncrease(slice) / elapsedSeconds;
        }
    }

    /// <summary>
    /// Instantaneous numeric gauge supporting positive or negative measurements and net delta calculation.
    /// </summary>
    public sealed class GaugeSeries : MetricSeries
    {
        public GaugeSeries(string seriesId, MetricSeriesKey key) : base(seriesId, key)
        {
        }

        public override MetricKind Kind => MetricKind.Gauge;

        public double ComputeNetDelta(WindowBounds bounds)
        {
            IReadOnlyList<MetricSample> slice = GetSamplesInBounds(bounds);
            if (slice.Count < 2)
            {
                return 0.0;
            }

            return slice[slice.Count - 1].Value - slice[0].Value;
        }
    }

    /// <summary>
    /// Bucketed distribution series tracking latency/size observations and interpolated quantiles.
    /// </summary>
    public sealed class HistogramSeries : MetricSeries
    {
        private readonly double[] _upperBounds;

        public HistogramSeries(string seriesId, MetricSeriesKey key, IEnumerable<double> bucketUpperBounds)
            : base(seriesId, key)
        {
            if (bucketUpperBounds == null)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidDetectorConfig,
                    "HistogramSeries requires bucket upper bounds.");
            }

            _upperBounds = bucketUpperBounds
                .Where(b => !double.IsNaN(b) && !double.IsInfinity(b) && b > 0.0)
                .Distinct()
                .OrderBy(b => b)
                .ToArray();

            if (_upperBounds.Length == 0)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidDetectorConfig,
                    "HistogramSeries requires at least one positive finite upper bound.");
            }
        }

        public override MetricKind Kind => MetricKind.Histogram;
        public IReadOnlyList<double> BucketUpperBounds => _upperBounds;

        protected override void ValidateSampleValue(SampleTimestamp timestamp, double value)
        {
            if (value < 0.0)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidSampleValue,
                    $"Histogram '{SeriesId}' cannot observe negative value {value}.");
            }
        }

        /// <summary>
        /// Estimates the requested quantile via linear interpolation over configured histogram buckets.
        /// </summary>
        public double InterpolateQuantile(WindowBounds bounds, double quantile)
        {
            if (double.IsNaN(quantile) || quantile <= 0.0 || quantile >= 1.0)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidQuantile,
                    "Quantile must be strictly between 0 and 1.");
            }

            IReadOnlyList<MetricSample> slice = GetSamplesInBounds(bounds);
            return InterpolateQuantileFromSamples(slice, quantile);
        }

        internal double InterpolateQuantileFromSamples(IReadOnlyList<MetricSample> samples, double quantile)
        {
            if (samples == null || samples.Count == 0)
            {
                return 0.0;
            }

            int bucketCount = _upperBounds.Length + 1; // +1 for +Inf overflow bucket
            int[] counts = new int[bucketCount];
            double maxObserved = 0.0;

            for (int i = 0; i < samples.Count; i++)
            {
                double v = samples[i].Value;
                if (v > maxObserved) maxObserved = v;

                int targetBucket = _upperBounds.Length;
                for (int b = 0; b < _upperBounds.Length; b++)
                {
                    if (v <= _upperBounds[b])
                    {
                        targetBucket = b;
                        break;
                    }
                }

                counts[targetBucket]++;
            }

            double rank = quantile * samples.Count;
            int cumulative = 0;

            for (int b = 0; b < bucketCount; b++)
            {
                int prevCumulative = cumulative;
                cumulative += counts[b];

                if (cumulative >= rank && counts[b] > 0)
                {
                    double lower = b == 0 ? 0.0 : _upperBounds[b - 1];
                    double upper = b < _upperBounds.Length
                        ? _upperBounds[b]
                        : Math.Max(lower, maxObserved);

                    double fraction = (rank - prevCumulative) / counts[b];
                    return lower + fraction * (upper - lower);
                }
            }

            return maxObserved;
        }
    }

    /// <summary>
    /// Abstract windowing specification generating evaluation intervals over a series range.
    /// </summary>
    public abstract class WindowSpec
    {
        public abstract WindowSemantics Semantics { get; }
        public abstract IEnumerable<WindowBounds> GenerateWindows(MetricSeries series, WindowBounds queryRange);
    }

    /// <summary>
    /// Fixed-size, aligned, non-overlapping tumbling windows.
    /// </summary>
    public sealed class TumblingWindowSpec : WindowSpec
    {
        public TumblingWindowSpec(TimeSpan size)
        {
            if (size <= TimeSpan.Zero)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidWindowSpec,
                    "Tumbling window size must be positive.");
            }

            Size = size;
        }

        public TimeSpan Size { get; }
        public override WindowSemantics Semantics => WindowSemantics.Tumbling;

        public override IEnumerable<WindowBounds> GenerateWindows(MetricSeries series, WindowBounds queryRange)
        {
            SampleTimestamp cursor = queryRange.Start.AlignToBucket(Size);
            while (cursor < queryRange.End)
            {
                SampleTimestamp next = cursor + Size;
                var candidate = new WindowBounds(cursor, next);
                WindowBounds? clipped = candidate & queryRange;
                if (clipped.HasValue)
                {
                    yield return clipped.Value;
                }

                cursor = next;
            }
        }
    }

    /// <summary>
    /// Overlapping fixed-size windows advancing by a configured slide step.
    /// </summary>
    public sealed class SlidingWindowSpec : WindowSpec
    {
        public SlidingWindowSpec(TimeSpan size, TimeSpan slide)
        {
            if (size <= TimeSpan.Zero || slide <= TimeSpan.Zero || slide > size)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidWindowSpec,
                    "Sliding window requires 0 < slide <= size.");
            }

            Size = size;
            Slide = slide;
        }

        public TimeSpan Size { get; }
        public TimeSpan Slide { get; }
        public override WindowSemantics Semantics => WindowSemantics.Sliding;

        public override IEnumerable<WindowBounds> GenerateWindows(MetricSeries series, WindowBounds queryRange)
        {
            SampleTimestamp cursor = queryRange.Start.AlignToBucket(Slide);
            while (cursor < queryRange.End)
            {
                SampleTimestamp end = cursor + Size;
                if (end > queryRange.Start)
                {
                    SampleTimestamp clippedStart = cursor < queryRange.Start ? queryRange.Start : cursor;
                    SampleTimestamp clippedEnd = end > queryRange.End ? queryRange.End : end;
                    if (clippedEnd > clippedStart)
                    {
                        yield return new WindowBounds(clippedStart, clippedEnd);
                    }
                }

                cursor = cursor + Slide;
            }
        }
    }

    /// <summary>
    /// Dynamic session windows grouping bursts of samples separated by an inactivity gap.
    /// </summary>
    public sealed class SessionWindowSpec : WindowSpec
    {
        public SessionWindowSpec(TimeSpan inactivityGap)
        {
            if (inactivityGap <= TimeSpan.Zero)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidWindowSpec,
                    "Session inactivity gap must be positive.");
            }

            InactivityGap = inactivityGap;
        }

        public TimeSpan InactivityGap { get; }
        public override WindowSemantics Semantics => WindowSemantics.Session;

        public override IEnumerable<WindowBounds> GenerateWindows(MetricSeries series, WindowBounds queryRange)
        {
            IReadOnlyList<MetricSample> samples = series.GetSamplesInBounds(queryRange);
            if (samples.Count == 0)
            {
                yield break;
            }

            SampleTimestamp sessionStart = samples[0].Timestamp;
            SampleTimestamp sessionLast = samples[0].Timestamp;

            for (int i = 1; i < samples.Count; i++)
            {
                SampleTimestamp current = samples[i].Timestamp;
                if (current - sessionLast > InactivityGap)
                {
                    yield return new WindowBounds(sessionStart, sessionLast + TimeSpan.FromMilliseconds(1));
                    sessionStart = current;
                }

                sessionLast = current;
            }

            yield return new WindowBounds(sessionStart, sessionLast + TimeSpan.FromMilliseconds(1));
        }
    }

    /// <summary>
    /// Abstract alert rule matching series by selector, aggregating a lookback window, and managing cooldowns.
    /// </summary>
    public abstract class AlertRule
    {
        private readonly Dictionary<string, SampleTimestamp> _lastFiredBySeries =
            new Dictionary<string, SampleTimestamp>(StringComparer.OrdinalIgnoreCase);

        protected AlertRule(
            string ruleId,
            string metricNameFilter,
            IReadOnlyDictionary<string, string> labelSelector,
            IWindowAggregator aggregator,
            TimeSpan evaluationWindow,
            TimeSpan cooldown,
            AlertSeverity severity)
        {
            if (string.IsNullOrWhiteSpace(ruleId))
            {
                throw new TelemetryEngineException(TelemetryErrorCode.InvalidSeriesId, "Rule ID cannot be empty.");
            }

            if (evaluationWindow <= TimeSpan.Zero || cooldown < TimeSpan.Zero)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidWindowSpec,
                    "Evaluation window must be positive and cooldown non-negative.");
            }

            RuleId = ruleId.Trim();
            MetricNameFilter = string.IsNullOrWhiteSpace(metricNameFilter) ? "*" : metricNameFilter.Trim();
            LabelSelector = labelSelector ?? new Dictionary<string, string>();
            Aggregator = aggregator ?? throw new TelemetryEngineException(
                TelemetryErrorCode.InvalidDetectorConfig,
                "Alert rule requires an IWindowAggregator.");
            EvaluationWindow = evaluationWindow;
            Cooldown = cooldown;
            Severity = severity;
        }

        public string RuleId { get; }
        public string MetricNameFilter { get; }
        public IReadOnlyDictionary<string, string> LabelSelector { get; }
        public IWindowAggregator Aggregator { get; }
        public TimeSpan EvaluationWindow { get; }
        public TimeSpan Cooldown { get; }
        public AlertSeverity Severity { get; }
        public int FiredCount { get; private set; }

        public bool Matches(MetricSeries series) =>
            series.Key.MatchesSelector(MetricNameFilter, LabelSelector);

        public AnomalyAlertRecord TryEvaluate(MetricSeries series, SampleTimestamp evalTime)
        {
            if (!Matches(series))
            {
                return null;
            }

            if (_lastFiredBySeries.TryGetValue(series.SeriesId, out SampleTimestamp lastFired) &&
                evalTime - lastFired < Cooldown)
            {
                return null;
            }

            var currentBounds = new WindowBounds(evalTime - EvaluationWindow, evalTime);
            IReadOnlyList<MetricSample> currentSlice = series.GetSamplesInBounds(currentBounds);
            if (currentSlice.Count == 0)
            {
                return null;
            }

            double observed = Aggregator.Aggregate(currentSlice, series);
            IAnomalyDetector detector = ResolveDetector();
            IReadOnlyList<double> baseline = ExtractBaselineValues(series, currentBounds);

            if (!detector.IsAnomalous(observed, baseline, out double reference, out string explanation))
            {
                return null;
            }

            _lastFiredBySeries[series.SeriesId] = evalTime;
            FiredCount++;

            return new AnomalyAlertRecord(
                RuleId,
                series.SeriesId,
                series.Key,
                Severity,
                detector.Method,
                evalTime,
                observed,
                reference,
                explanation);
        }

        protected abstract IAnomalyDetector ResolveDetector();

        protected virtual IReadOnlyList<double> ExtractBaselineValues(MetricSeries series, WindowBounds currentBounds)
        {
            // Collect up to 8 preceding non-overlapping windows of equal duration as historical baseline
            var baseline = new List<double>();
            SampleTimestamp cursorEnd = currentBounds.Start;

            for (int step = 0; step < 8; step++)
            {
                SampleTimestamp cursorStart = cursorEnd - EvaluationWindow;
                var historicalBounds = new WindowBounds(cursorStart, cursorEnd);
                IReadOnlyList<MetricSample> slice = series.GetSamplesInBounds(historicalBounds);
                if (slice.Count > 0)
                {
                    baseline.Add(Aggregator.Aggregate(slice, series));
                }

                cursorEnd = cursorStart;
            }

            baseline.Reverse();
            return baseline;
        }
    }

    /// <summary>
    /// Rule enforcing deterministic static upper/lower bounds over an aggregated window.
    /// </summary>
    public sealed class ThresholdAlertRule : AlertRule
    {
        private readonly StaticThresholdDetector _detector;

        public ThresholdAlertRule(
            string ruleId,
            string metricNameFilter,
            IReadOnlyDictionary<string, string> labelSelector,
            IWindowAggregator aggregator,
            TimeSpan evaluationWindow,
            TimeSpan cooldown,
            AlertSeverity severity,
            double? minInclusive,
            double? maxInclusive)
            : base(ruleId, metricNameFilter, labelSelector, aggregator, evaluationWindow, cooldown, severity)
        {
            _detector = new StaticThresholdDetector(minInclusive, maxInclusive);
        }

        protected override IAnomalyDetector ResolveDetector() => _detector;
    }

    /// <summary>
    /// Rule applying statistical detectors (Z-Score or EWMA drift) over trailing window baselines.
    /// </summary>
    public sealed class StatisticalAnomalyAlertRule : AlertRule
    {
        private readonly IAnomalyDetector _detector;

        public StatisticalAnomalyAlertRule(
            string ruleId,
            string metricNameFilter,
            IReadOnlyDictionary<string, string> labelSelector,
            IWindowAggregator aggregator,
            TimeSpan evaluationWindow,
            TimeSpan cooldown,
            AlertSeverity severity,
            IAnomalyDetector statisticalDetector)
            : base(ruleId, metricNameFilter, labelSelector, aggregator, evaluationWindow, cooldown, severity)
        {
            _detector = statisticalDetector ?? throw new TelemetryEngineException(
                TelemetryErrorCode.InvalidDetectorConfig,
                "StatisticalAnomalyAlertRule requires a non-null IAnomalyDetector.");
        }

        protected override IAnomalyDetector ResolveDetector() => _detector;
    }

    #endregion

    #region Core TimeSeriesTelemetryEngine

    /// <summary>
    /// Central in-memory telemetry engine managing labeled metric series, out-of-order watermark
    /// gating, lazy streaming window queries, multi-tier retention compaction, and anomaly alerting.
    /// </summary>
    public sealed class TimeSeriesTelemetryEngine :
        IEnumerable<MetricSeries>,
        ITelemetryDiagnosticsProvider<TelemetryEngineReport>
    {
        private readonly Dictionary<string, MetricSeries> _seriesById =
            new Dictionary<string, MetricSeries>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<MetricSeriesKey, MetricSeries> _seriesByKey =
            new Dictionary<MetricSeriesKey, MetricSeries>();

        private readonly List<AlertRule> _alertRules = new List<AlertRule>();
        private readonly List<AnomalyAlertRecord> _firedAlerts = new List<AnomalyAlertRecord>();
        private readonly ITelemetryObserver<TelemetryAuditEvent> _observer;

        public TimeSeriesTelemetryEngine(
            TimeSpan? allowedLateness = null,
            ITelemetryObserver<TelemetryAuditEvent> observer = null)
        {
            AllowedLateness = allowedLateness ?? TimeSpan.FromSeconds(15);
            if (AllowedLateness < TimeSpan.Zero)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidWindowSpec,
                    "Allowed lateness cannot be negative.");
            }

            _observer = observer;
        }

        public TimeSpan AllowedLateness { get; }
        public int SeriesCount => _seriesById.Count;
        public IReadOnlyList<AnomalyAlertRecord> FiredAlerts => _firedAlerts;

        public event EventHandler<TelemetryAlertEventArgs> SampleIngested;
        public event EventHandler<TelemetryAlertEventArgs> LateSampleDropped;
        public event EventHandler<TelemetryAlertEventArgs> CompactionExecuted;
        public event EventHandler<TelemetryAlertEventArgs> AnomalyTriggered;

        /// <summary>
        /// Custom indexer retrieving a metric series by unique series identifier.
        /// </summary>
        public MetricSeries this[string seriesId]
        {
            get
            {
                if (string.IsNullOrWhiteSpace(seriesId) || !_seriesById.TryGetValue(seriesId.Trim(), out MetricSeries series))
                {
                    throw new TelemetryEngineException(
                        TelemetryErrorCode.SeriesNotFound,
                        $"Series '{seriesId}' is not registered.");
                }

                return series;
            }
        }

        /// <summary>
        /// Custom indexer retrieving a metric series by its canonical MetricSeriesKey.
        /// </summary>
        public MetricSeries this[MetricSeriesKey key]
        {
            get
            {
                if (key == null || !_seriesByKey.TryGetValue(key, out MetricSeries series))
                {
                    throw new TelemetryEngineException(
                        TelemetryErrorCode.SeriesNotFound,
                        $"Series key '{key}' is not registered.");
                }

                return series;
            }
        }

        /// <summary>
        /// Custom label-selector indexer returning all series matching metric name and tag constraints.
        /// </summary>
        public IReadOnlyList<MetricSeries> this[string metricName, IReadOnlyDictionary<string, string> labelSelector] =>
            SelectSeriesBySelector(metricName, labelSelector).ToList();

        public TSeries RegisterSeries<TSeries>(TSeries series, DateTime? utcNow = null) where TSeries : MetricSeries
        {
            if (series == null)
            {
                throw new TelemetryEngineException(TelemetryErrorCode.InvalidSeriesId, "Series cannot be null.");
            }

            if (_seriesById.ContainsKey(series.SeriesId) || _seriesByKey.ContainsKey(series.Key))
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.DuplicateSeries,
                    $"Series '{series.SeriesId}' or key '{series.Key}' already exists.");
            }

            _seriesById[series.SeriesId] = series;
            _seriesByKey[series.Key] = series;

            DateTime now = utcNow ?? DateTime.UtcNow;
            _observer?.OnTelemetryEvent(new TelemetryAuditEvent(
                now,
                "SeriesRegistered",
                series.SeriesId,
                $"Registered {series.Kind} series '{series.Key}'."));

            return series;
        }

        public void AddAlertRule(AlertRule rule)
        {
            if (rule == null)
            {
                throw new TelemetryEngineException(TelemetryErrorCode.InvalidDetectorConfig, "Alert rule cannot be null.");
            }

            if (_alertRules.Any(r => string.Equals(r.RuleId, rule.RuleId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.DuplicateSeries,
                    $"Alert rule '{rule.RuleId}' already exists.");
            }

            _alertRules.Add(rule);
        }

        /// <summary>
        /// Ingests a sample into a registered series, dropping samples older than (HighWatermark - AllowedLateness).
        /// </summary>
        public bool IngestSample(string seriesId, SampleTimestamp timestamp, double value, DateTime? utcNow = null)
        {
            MetricSeries series = this[seriesId];
            DateTime now = utcNow ?? timestamp.ToUtcDateTime();

            if (series.HighWatermark.HasValue && timestamp < series.HighWatermark.Value - AllowedLateness)
            {
                series.LateSamplesDropped++;
                string dropDetails =
                    $"Dropped late sample at {timestamp} (watermark={series.HighWatermark.Value}, allowedLateness={AllowedLateness.TotalSeconds:F0}s).";
                PublishEvent("LateSampleDropped", series.SeriesId, dropDetails, now, AlertSeverity.Warning, LateSampleDropped);
                return false;
            }

            series.RecordSample(timestamp, value);
            PublishEvent(
                "SampleIngested",
                series.SeriesId,
                $"Ingested {series.Kind} sample value={value:F2} at {timestamp}.",
                now,
                AlertSeverity.Info,
                SampleIngested);

            return true;
        }

        /// <summary>
        /// Lazily matches series by metric name and label selector using yield return.
        /// </summary>
        public IEnumerable<MetricSeries> SelectSeriesBySelector(
            string metricNameFilter,
            IReadOnlyDictionary<string, string> labelSelector)
        {
            foreach (MetricSeries series in _seriesById.Values.OrderBy(s => s.SeriesId, StringComparer.OrdinalIgnoreCase))
            {
                if (series.Key.MatchesSelector(metricNameFilter, labelSelector))
                {
                    yield return series;
                }
            }
        }

        /// <summary>
        /// Lazily streams windowed aggregations across a series using any WindowSpec and IWindowAggregator.
        /// </summary>
        public IEnumerable<WindowAggregationResult> StreamWindows(
            string seriesId,
            WindowBounds queryRange,
            WindowSpec windowSpec,
            IWindowAggregator aggregator,
            bool skipEmptyWindows = false)
        {
            if (windowSpec == null || aggregator == null)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidWindowSpec,
                    "WindowSpec and IWindowAggregator must not be null.");
            }

            MetricSeries series = this[seriesId];

            foreach (WindowBounds bounds in windowSpec.GenerateWindows(series, queryRange))
            {
                IReadOnlyList<MetricSample> slice = series.GetSamplesInBounds(bounds);
                bool isEmpty = slice.Count == 0;
                if (isEmpty && skipEmptyWindows)
                {
                    continue;
                }

                double aggregatedValue = isEmpty ? 0.0 : aggregator.Aggregate(slice, series);
                yield return new WindowAggregationResult(
                    series.SeriesId,
                    series.Key,
                    windowSpec.Semantics,
                    bounds,
                    aggregator.Name,
                    slice.Count,
                    aggregatedValue,
                    isEmpty);
            }
        }

        /// <summary>
        /// Compacts raw samples older than <paramref name="cutoff"/> into a coarser retention tier.
        /// </summary>
        public SeriesCompactionPlan CompactSeries(
            string seriesId,
            SampleTimestamp cutoff,
            RetentionTier targetTier,
            TimeSpan rollupBucketSize,
            IRetentionCompactor compactor,
            DateTime? utcNow = null)
        {
            if (compactor == null)
            {
                throw new TelemetryEngineException(
                    TelemetryErrorCode.InvalidDetectorConfig,
                    "Compaction requires a non-null IRetentionCompactor.");
            }

            MetricSeries series = this[seriesId];
            DateTime now = utcNow ?? DateTime.UtcNow;
            SeriesCompactionPlan plan = series.CompactOlderThan(cutoff, targetTier, rollupBucketSize, compactor, now);

            if (plan.RawSamplesCompacted > 0)
            {
                string details =
                    $"Compacted {plan.RawSamplesCompacted} raw points into {plan.RollupBucketsCreated} {targetTier} buckets " +
                    $"using {compactor.StrategyName} (ratio={plan.CompressionRatio:F2}x).";
                PublishEvent("CompactionExecuted", series.SeriesId, details, now, AlertSeverity.Info, CompactionExecuted);
            }

            return plan;
        }

        /// <summary>
        /// Evaluates all registered AlertRules across matching series at <paramref name="evalTime"/>.
        /// </summary>
        public IReadOnlyList<AnomalyAlertRecord> EvaluateAlerts(SampleTimestamp evalTime, DateTime? utcNow = null)
        {
            var newlyFired = new List<AnomalyAlertRecord>();
            DateTime now = utcNow ?? evalTime.ToUtcDateTime();

            foreach (AlertRule rule in _alertRules)
            {
                foreach (MetricSeries series in _seriesById.Values)
                {
                    AnomalyAlertRecord alert = rule.TryEvaluate(series, evalTime);
                    if (alert != null)
                    {
                        _firedAlerts.Add(alert);
                        newlyFired.Add(alert);

                        _observer?.OnTelemetryEvent(new AnomalyAuditEvent(
                            now,
                            alert.SeriesId,
                            alert.RuleId,
                            alert.Severity,
                            alert.Explanation));

                        AnomalyTriggered?.Invoke(
                            this,
                            new TelemetryAlertEventArgs(
                                "AnomalyTriggered",
                                alert.SeriesId,
                                $"[{alert.RuleId}] {alert.Explanation}",
                                now,
                                alert.Severity));
                    }
                }
            }

            return newlyFired;
        }

        /// <summary>
        /// Builds a LINQ-powered diagnostics report with pattern-matched engine health classification.
        /// </summary>
        public TelemetryEngineReport BuildDiagnosticsReport(DateTime utcNow)
        {
            List<SeriesHealthSummary> summaries = _seriesById.Values
                .OrderBy(s => s.SeriesId, StringComparer.OrdinalIgnoreCase)
                .Select(s => new SeriesHealthSummary(
                    s.SeriesId,
                    s.Key.CanonicalKey,
                    s.Kind,
                    s.HotSamples.Count,
                    s.RollupBuckets.Count,
                    s.LateSamplesDropped,
                    s.HotSamples.Count > 0 ? s.HotSamples[s.HotSamples.Count - 1].Value : 0.0,
                    _firedAlerts.Count(a => string.Equals(a.SeriesId, s.SeriesId, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            long totalHot = summaries.Sum(s => (long)s.HotSampleCount);
            long totalRollups = summaries.Sum(s => (long)s.RollupBucketCount);
            long totalDropped = summaries.Sum(s => (long)s.LateSamplesDropped);
            int criticalAlerts = _firedAlerts.Count(a => a.Severity == AlertSeverity.Critical);

            string healthClassification = (summaries.Count, criticalAlerts, totalDropped, totalHot) switch
            {
                (0, _, _, _) => "Empty-Idle",
                (_, > 0, _, _) => "Critical-AnomaliesActive",
                (_, 0, > 0, _) when _firedAlerts.Count > 0 => "Degraded-AlertsAndLateDrops",
                (_, 0, > 0, _) => "Warning-LateSamplesDropped",
                (_, 0, 0, > 0) when _firedAlerts.Count > 0 => "Warning-NonCriticalAlerts",
                _ => "Healthy-Nominal"
            };

            return new TelemetryEngineReport(
                utcNow,
                healthClassification,
                summaries.Count,
                totalHot,
                totalRollups,
                totalDropped,
                _alertRules.Count,
                _firedAlerts.Count,
                summaries);
        }

        public IEnumerator<MetricSeries> GetEnumerator() =>
            _seriesById.Values.OrderBy(s => s.SeriesId, StringComparer.OrdinalIgnoreCase).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private void PublishEvent(
            string category,
            string seriesId,
            string details,
            DateTime timestampUtc,
            AlertSeverity severity,
            EventHandler<TelemetryAlertEventArgs> handler)
        {
            _observer?.OnTelemetryEvent(new TelemetryAuditEvent(timestampUtc, category, seriesId, details));
            handler?.Invoke(this, new TelemetryAlertEventArgs(category, seriesId, details, timestampUtc, severity));
        }
    }

    #endregion

    #region Solution Runner & Verification Suite

    public static class Day20261220Solution
    {
        public static void Run()
        {
            Console.WriteLine("==========================================================================");
            Console.WriteLine(" Daily Practice Problem: 2026-12-20 - Time-Series Telemetry Engine");
            Console.WriteLine("==========================================================================");

            DateTime baseUtc = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
            SampleTimestamp t0 = SampleTimestamp.FromUtc(baseUtc);

            // 1. Value Objects, Operator Overloading & Canonical MetricSeriesKey
            Console.WriteLine("\n--- 1. SampleTimestamp, WindowBounds & MetricSeriesKey ---");
            SampleTimestamp unaligned = t0 + TimeSpan.FromSeconds(47);
            SampleTimestamp aligned = unaligned.AlignToBucket(TimeSpan.FromMinutes(1));
            Assert(aligned == t0, "AlignToBucket(1m) should floor +47s back to minute boundary.");

            var w1 = new WindowBounds(t0, t0 + TimeSpan.FromMinutes(5));
            var w2 = new WindowBounds(t0 + TimeSpan.FromMinutes(3), t0 + TimeSpan.FromMinutes(8));
            WindowBounds? overlap = w1 & w2;
            Assert(overlap.HasValue && overlap.Value.Duration == TimeSpan.FromMinutes(2),
                "WindowBounds intersection operator '&' should yield 2-minute overlap.");
            Console.WriteLine($"  w1 & w2 = {overlap.Value} (duration={overlap.Value.Duration.TotalSeconds}s)");

            var keyA = new MetricSeriesKey("http.requests", new Dictionary<string, string>
            {
                ["region"] = "us-east",
                ["env"] = "prod"
            });
            var keyB = new MetricSeriesKey("http.requests", new Dictionary<string, string>
            {
                ["env"] = "prod",
                ["region"] = "us-east"
            });
            Assert(keyA == keyB && keyA.CanonicalKey == "http.requests{env=prod,region=us-east}",
                "MetricSeriesKey must normalize label order canonically.");
            Console.WriteLine($"  Canonical key = {keyA}");

            // 2. Engine Setup, Contravariant Observer, Polymorphic Series & Custom Indexers
            Console.WriteLine("\n--- 2. Engine Registration, Label Selectors & Counter Reset Rate ---");
            var auditSink = new InMemoryTelemetryAuditSink();
            ITelemetryObserver<AnomalyAuditEvent> contravariantObserver = auditSink;

            var engine = new TimeSeriesTelemetryEngine(
                allowedLateness: TimeSpan.FromSeconds(10),
                observer: auditSink);

            // Demonstrate contravariance assignment compatibility explicitly
            ITelemetryObserver<TelemetryAuditEvent> baseObserver = auditSink;
            contravariantObserver.OnTelemetryEvent(new AnomalyAuditEvent(
                baseUtc, "bootstrap", "startup-check", AlertSeverity.Info, "Contravariant sink initialized."));
            Assert(baseObserver != null && auditSink.Events.Count == 1, "Contravariant observer setup failed.");

            int lateDrops = 0;
            int compactions = 0;
            int alertsTriggered = 0;
            engine.LateSampleDropped += (_, e) =>
            {
                lateDrops++;
                Console.WriteLine($"  [Event:LateDrop] {e.SeriesId}: {e.Details}");
            };
            engine.CompactionExecuted += (_, e) =>
            {
                compactions++;
                Console.WriteLine($"  [Event:Compaction] {e.SeriesId}: {e.Details}");
            };
            engine.AnomalyTriggered += (_, e) =>
            {
                alertsTriggered++;
                Console.WriteLine($"  [Event:Anomaly:{e.Severity}] {e.SeriesId}: {e.Details}");
            };

            var reqCounter = engine.RegisterSeries(new CounterSeries("api-req-prod", keyA), baseUtc);
            var cpuGauge = engine.RegisterSeries(new GaugeSeries(
                "api-cpu-prod",
                new MetricSeriesKey("system.cpu.pct", new Dictionary<string, string>
                {
                    ["env"] = "prod",
                    ["service"] = "checkout"
                })), baseUtc);
            var latencyHist = engine.RegisterSeries(new HistogramSeries(
                "api-lat-prod",
                new MetricSeriesKey("http.latency.ms", new Dictionary<string, string>
                {
                    ["env"] = "prod",
                    ["service"] = "checkout"
                }),
                new[] { 10.0, 25.0, 50.0, 100.0, 250.0, 500.0 }), baseUtc);

            // Verify custom indexers
            Assert(ReferenceEquals(engine["api-req-prod"], reqCounter), "String indexer failed.");
            Assert(ReferenceEquals(engine[keyA], reqCounter), "MetricSeriesKey indexer failed.");
            IReadOnlyList<MetricSeries> prodSeries = engine["*", new Dictionary<string, string> { ["env"] = "prod" }];
            Assert(prodSeries.Count == 3, "Selector indexer should match all 3 prod series.");

            // Counter ingestion with a simulated process restart (reset from 300 -> 40 -> 140)
            engine.IngestSample("api-req-prod", t0 + TimeSpan.FromSeconds(0), 100);
            engine.IngestSample("api-req-prod", t0 + TimeSpan.FromSeconds(10), 300);
            engine.IngestSample("api-req-prod", t0 + TimeSpan.FromSeconds(20), 40);  // counter reset! (+40)
            engine.IngestSample("api-req-prod", t0 + TimeSpan.FromSeconds(30), 140); // +100

            // Out-of-order within allowedLateness (10s): watermark=30s, sample at 25s is accepted
            bool acceptedOutOfOrder = engine.IngestSample("api-req-prod", t0 + TimeSpan.FromSeconds(25), 90);
            Assert(acceptedOutOfOrder, "Sample within allowed lateness should be accepted.");

            // Late sample beyond allowedLateness (10s): watermark=30s, sample at 5s is dropped
            bool lateAccepted = engine.IngestSample("api-req-prod", t0 + TimeSpan.FromSeconds(5), 999);
            Assert(!lateAccepted && lateDrops == 1 && reqCounter.LateSamplesDropped == 1,
                "Sample older than watermark - allowedLateness must be dropped.");

            double reqRate = reqCounter.ComputeRatePerSecond(new WindowBounds(t0, t0 + TimeSpan.FromSeconds(40)));
            Console.WriteLine($"  Counter resets={reqCounter.ResetCount}, rate={reqRate:F2} req/s");
            Assert(reqCounter.ResetCount == 1, "Counter reset should be detected once.");
            Assert(reqRate > 10.0, "Reset-aware rate should reflect cumulative progress across restart.");

            // 3. Tumbling, Sliding & Session Window Streaming (yield return) + Histogram Quantiles
            Console.WriteLine("\n--- 3. Streaming Tumbling, Sliding & Session Windows + Histogram P95 ---");
            double[] latencies = { 8, 12, 18, 22, 30, 35, 42, 48, 80, 210 };
            for (int i = 0; i < latencies.Length; i++)
            {
                engine.IngestSample("api-lat-prod", t0 + TimeSpan.FromSeconds(i * 15), latencies[i]);
            }

            // Add a separate burst after a 90s gap to test SessionWindowSpec
            engine.IngestSample("api-lat-prod", t0 + TimeSpan.FromSeconds(240), 15);
            engine.IngestSample("api-lat-prod", t0 + TimeSpan.FromSeconds(250), 20);

            var queryRange = new WindowBounds(t0, t0 + TimeSpan.FromMinutes(5));
            List<WindowAggregationResult> tumblingP95 = engine
                .StreamWindows("api-lat-prod", queryRange, new TumblingWindowSpec(TimeSpan.FromMinutes(1)), new PercentileAggregator(0.95), skipEmptyWindows: true)
                .ToList();

            foreach (WindowAggregationResult win in tumblingP95)
            {
                Console.WriteLine($"  Tumbling P95 {win.Bounds} => count={win.SampleCount}, P95={win.Value:F2}ms");
            }
            Assert(tumblingP95.Count == 4, "Expected 4 non-empty 1-minute tumbling windows.");
            Assert(tumblingP95[2].Value > 100.0, "Third minute window containing 210ms spike should have P95 > 100ms.");

            List<WindowAggregationResult> slidingAvg = engine
                .StreamWindows("api-lat-prod", new WindowBounds(t0, t0 + TimeSpan.FromMinutes(3)),
                    new SlidingWindowSpec(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)),
                    new AverageAggregator(),
                    skipEmptyWindows: true)
                .ToList();
            Assert(slidingAvg.Count >= 4, "Expected overlapping sliding windows every 30s.");

            List<WindowAggregationResult> sessions = engine
                .StreamWindows("api-lat-prod", queryRange,
                    new SessionWindowSpec(TimeSpan.FromSeconds(45)),
                    new AverageAggregator())
                .ToList();
            Console.WriteLine($"  Session windows detected = {sessions.Count} (counts: {string.Join(", ", sessions.Select(s => s.SampleCount))})");
            Assert(sessions.Count == 2 && sessions[0].SampleCount == 10 && sessions[1].SampleCount == 2,
                "SessionWindowSpec should group activity into 2 distinct sessions (10 and 2 samples).");

            // 4. Multi-Tier Retention Compaction
            Console.WriteLine("\n--- 4. Multi-Tier Retention Compaction (HotRaw -> WarmRollup) ---");
            SeriesCompactionPlan compactionPlan = engine.CompactSeries(
                "api-lat-prod",
                cutoff: t0 + TimeSpan.FromMinutes(3),
                targetTier: RetentionTier.WarmRollup,
                rollupBucketSize: TimeSpan.FromMinutes(1),
                compactor: new AverageDownsamplingCompactor(),
                utcNow: baseUtc.AddMinutes(5));

            Console.WriteLine($"  Compacted {compactionPlan.RawSamplesCompacted} samples -> {compactionPlan.RollupBucketsCreated} rollup buckets (ratio={compactionPlan.CompressionRatio:F2}x)");
            Assert(compactionPlan.RawSamplesCompacted == 10 && compactionPlan.RollupBucketsCreated == 3 && compactions == 1,
                "First 10 samples (< 3m) should compact into 3 1-minute WarmRollup buckets.");
            Assert(latencyHist.HotSamples.Count == 2 && latencyHist.RollupBuckets.Count == 3,
                "Only remaining 2 hot samples should remain in HotRaw.");

            // 5. Z-Score & EWMA Anomaly Detection with Cooldown Suppression
            Console.WriteLine("\n--- 5. Statistical Anomaly Detection (Z-Score, EWMA & Cooldown) ---");
            // Populate 6 baseline 1-minute buckets of normal CPU ~30-34%, then spike to 92%
            double[] cpuBaseline = { 30.0, 32.0, 31.0, 33.0, 31.5, 32.5 };
            for (int m = 0; m < cpuBaseline.Length; m++)
            {
                engine.IngestSample("api-cpu-prod", t0 + TimeSpan.FromMinutes(m) + TimeSpan.FromSeconds(20), cpuBaseline[m]);
            }
            // Spike at minute 6
            engine.IngestSample("api-cpu-prod", t0 + TimeSpan.FromMinutes(6) + TimeSpan.FromSeconds(20), 92.0);

            engine.AddAlertRule(new StatisticalAnomalyAlertRule(
                ruleId: "cpu-zscore-spike",
                metricNameFilter: "system.cpu.pct",
                labelSelector: new Dictionary<string, string> { ["env"] = "prod" },
                aggregator: new AverageAggregator(),
                evaluationWindow: TimeSpan.FromMinutes(1),
                cooldown: TimeSpan.FromMinutes(3),
                severity: AlertSeverity.Critical,
                statisticalDetector: new ZScoreAnomalyDetector(zThreshold: 3.0, minBaselineSamples: 4)));

            engine.AddAlertRule(new StatisticalAnomalyAlertRule(
                ruleId: "cpu-ewma-drift",
                metricNameFilter: "system.cpu.pct",
                labelSelector: new Dictionary<string, string> { ["env"] = "prod" },
                aggregator: new AverageAggregator(),
                evaluationWindow: TimeSpan.FromMinutes(1),
                cooldown: TimeSpan.FromMinutes(3),
                severity: AlertSeverity.Warning,
                statisticalDetector: new EwmaDriftDetector(alpha: 0.4, maxRelativeDrift: 0.50, minBaselineSamples: 3)));

            IReadOnlyList<AnomalyAlertRecord> firedFirst = engine.EvaluateAlerts(t0 + TimeSpan.FromMinutes(7), baseUtc.AddMinutes(7));
            Assert(firedFirst.Count == 2 && alertsTriggered == 2, "Both Z-Score and EWMA rules should fire on 92% CPU spike.");

            // Re-evaluate 1 minute later (still inside 3m cooldown) -> suppressed
            engine.IngestSample("api-cpu-prod", t0 + TimeSpan.FromMinutes(7) + TimeSpan.FromSeconds(20), 94.0);
            IReadOnlyList<AnomalyAlertRecord> suppressed = engine.EvaluateAlerts(t0 + TimeSpan.FromMinutes(8), baseUtc.AddMinutes(8));
            Assert(suppressed.Count == 0, "Alerts inside cooldown window must be suppressed.");

            // 6. Covariant Diagnostics Report & LINQ Health Summary
            Console.WriteLine("\n--- 6. Covariant Diagnostics Report & Engine Summary ---");
            ITelemetryDiagnosticsProvider<object> covariantDiagnostics = engine;
            var report = (TelemetryEngineReport)covariantDiagnostics.BuildDiagnosticsReport(baseUtc.AddMinutes(10));

            Console.WriteLine(
                $"  Health={report.HealthClassification}, Series={report.TotalSeriesCount}, " +
                $"HotSamples={report.TotalHotSamples}, Rollups={report.TotalRollupBuckets}, " +
                $"LateDrops={report.TotalLateSamplesDropped}, AlertsFired={report.TotalAlertsFired}");

            foreach (SeriesHealthSummary s in report.SeriesSummaries)
            {
                Console.WriteLine(
                    $"    {s.SeriesId,-14} | {s.Kind,-9} | Hot={s.HotSampleCount,-3} | Rollups={s.RollupBucketCount,-2} | " +
                    $"Drops={s.LateSamplesDropped} | Latest={s.LatestValue,6:F1} | Alerts={s.FiredAlertCount}");
            }

            Assert(report.HealthClassification == "Critical-AnomaliesActive",
                $"Unexpected health classification: {report.HealthClassification}");
            Assert(report.TotalSeriesCount == 3 && report.TotalAlertsFired == 2 && report.TotalLateSamplesDropped == 1,
                "Report totals do not match verified scenario counts.");

            Console.WriteLine($"\n  AuditEvents={auditSink.Events.Count}, LateDrops={lateDrops}, Compactions={compactions}, Alerts={alertsTriggered}");
            Console.WriteLine("==========================================================================");
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException("Verification failed: " + message);
            }
        }
    }

    #endregion
}
