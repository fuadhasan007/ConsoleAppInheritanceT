using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-12 (Part 2)
    /// Topic: Transactional In-Memory MVCC Storage Engine (Snapshot &amp; Serializable Isolation,
    ///        Optimistic Concurrency Control, Write-Ahead Logging with Checksum Recovery,
    ///        Secondary Indexing, Polymorphic Payloads, Operator Overloading, Generic Variance,
    ///        Custom Indexers, Iterators with yield return, Pattern Matching, and LINQ Analytics)
    ///
    /// Problem Statement:
    /// Design a Transactional In-Memory MVCC (Multi-Version Concurrency Control) Storage Engine:
    /// 1. Define domain enums ('IsolationLevelMode', 'TransactionStatus', 'WalOperationKind',
    ///    'StorageErrorCode', 'PayloadKind'), value objects ('StorageKey' with namespace/id
    ///    validation, prefix matching, and comparison operators; 'VersionStamp' with ordering
    ///    operators), immutable records ('VersionedRecordEntry', 'WalLogEntry',
    ///    'StorageTelemetryEvent', 'NamespaceSummary', 'EngineDiagnosticsReport'),
    ///    'StorageConflictEventArgs', and a custom 'StorageEngineException'.
    /// 2. Define focused interfaces demonstrating SRP, Strategy, and generic variance:
    ///    - 'IWalStore': Write-Ahead Log append, integrity verification, checkpoint truncation, and replay.
    ///    - 'ISecondaryIndex&lt;TIndexKey&gt;': Secondary index lifecycle hooks and exact lookup.
    ///    - 'IConflictDetector': OCC validation strategies ('SnapshotConflictDetector',
    ///      'SerializableConflictDetector').
    ///    - 'ICompactionPolicy': Version retention strategies ('WatermarkRetentionPolicy',
    ///      'KeepLatestVersionsPolicy').
    ///    - 'IStorageObserver&lt;in TEvent&gt;': Contravariant telemetry/audit sink.
    ///    - 'IStorageMetricsProvider&lt;out TReport&gt;': Covariant read-only diagnostics provider.
    /// 3. Build an abstract 'StoredPayload' hierarchy with polymorphic serialization and cloning:
    ///    - 'DocumentPayload': Schema-checked key-value attribute document.
    ///    - 'CounterPayload': Bounded numeric counter supporting delta checks.
    ///    - 'BlobPayload' (sealed): Immutable binary/text payload with content-type and FNV-1a checksum.
    /// 4. Implement 'MvccTransaction' (IDisposable) and 'MvccStorageEngine':
    ///    - Support non-blocking MVCC snapshot reads, read-your-own-writes buffering, and automatic
    ///      rollback on Dispose() if uncommitted.
    ///    - Detect write-write conflicts under Snapshot Isolation and write-skew (read-write) conflicts
    ///      under Serializable isolation during optimistic commit validation.
    ///    - Maintain secondary indexes, emit 'TransactionCommitted' / 'ConflictDetected' events,
    ///      verify WAL checksums and recover committed state into a fresh engine via 'RecoverFromWal()',
    ///      prune obsolete versions safely via 'RunCompaction()', expose string and key indexers,
    ///      'yield return' prefix/history iterators, pattern-matched classification, and LINQ analytics.
    /// </summary>

    #region Supporting Enums, Value Objects, Records, EventArgs & Exceptions

    /// <summary>
    /// Concurrency isolation level requested by a transaction.
    /// </summary>
    public enum IsolationLevelMode
    {
        ReadCommitted,
        SnapshotIsolation,
        Serializable
    }

    /// <summary>
    /// Lifecycle state of an MVCC transaction.
    /// </summary>
    public enum TransactionStatus
    {
        Active,
        Committed,
        Aborted,
        RolledBack
    }

    /// <summary>
    /// Operation recorded in the Write-Ahead Log.
    /// </summary>
    public enum WalOperationKind
    {
        BeginTx,
        Put,
        Delete,
        CommitTx,
        AbortTx,
        Checkpoint
    }

    /// <summary>
    /// Categorized storage engine errors.
    /// </summary>
    public enum StorageErrorCode
    {
        KeyNotFound,
        WriteWriteConflict,
        SerializationConflict,
        TransactionNotActive,
        InvalidStorageKey,
        WalCorruption,
        PayloadValidationFailed
    }

    /// <summary>
    /// Discriminator for polymorphic stored payloads.
    /// </summary>
    public enum PayloadKind
    {
        Document,
        Counter,
        Blob
    }

    /// <summary>
    /// Immutable, comparable value object representing a namespaced storage key ("namespace/id").
    /// </summary>
    public readonly struct StorageKey : IEquatable<StorageKey>, IComparable<StorageKey>
    {
        public string Namespace { get; }
        public string Id { get; }

        public StorageKey(string @namespace, string id)
        {
            if (string.IsNullOrWhiteSpace(@namespace) || @namespace.Contains('/'))
            {
                throw new StorageEngineException(
                    StorageErrorCode.InvalidStorageKey,
                    $"Namespace '{@namespace}' must be non-empty and cannot contain '/'.");
            }

            if (string.IsNullOrWhiteSpace(id) || id.Contains('/'))
            {
                throw new StorageEngineException(
                    StorageErrorCode.InvalidStorageKey,
                    $"Key id '{id}' must be non-empty and cannot contain '/'.");
            }

            Namespace = @namespace.Trim();
            Id = id.Trim();
        }

        public string FullKey => $"{Namespace}/{Id}";

        /// <summary>
        /// Parses a canonical "namespace/id" key string.
        /// </summary>
        public static StorageKey Parse(string rawKey)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                throw new StorageEngineException(
                    StorageErrorCode.InvalidStorageKey,
                    "Storage key string cannot be null or empty.");
            }

            int slashIndex = rawKey.IndexOf('/');
            if (slashIndex <= 0 || slashIndex >= rawKey.Length - 1 || rawKey.IndexOf('/', slashIndex + 1) >= 0)
            {
                throw new StorageEngineException(
                    StorageErrorCode.InvalidStorageKey,
                    $"Storage key '{rawKey}' must follow the 'namespace/id' format.");
            }

            return new StorageKey(rawKey.Substring(0, slashIndex), rawKey.Substring(slashIndex + 1));
        }

        public bool MatchesPrefix(string namespaceName, string idPrefix = "")
        {
            if (!string.Equals(Namespace, namespaceName, StringComparison.Ordinal))
            {
                return false;
            }

            return string.IsNullOrEmpty(idPrefix) || Id.StartsWith(idPrefix, StringComparison.Ordinal);
        }

        public bool Equals(StorageKey other) =>
            string.Equals(Namespace, other.Namespace, StringComparison.Ordinal) &&
            string.Equals(Id, other.Id, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is StorageKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(
            Namespace != null ? StringComparer.Ordinal.GetHashCode(Namespace) : 0,
            Id != null ? StringComparer.Ordinal.GetHashCode(Id) : 0);

        public int CompareTo(StorageKey other)
        {
            int nsCmp = string.Compare(Namespace, other.Namespace, StringComparison.Ordinal);
            return nsCmp != 0 ? nsCmp : string.Compare(Id, other.Id, StringComparison.Ordinal);
        }

        public override string ToString() => FullKey;

        public static bool operator ==(StorageKey left, StorageKey right) => left.Equals(right);
        public static bool operator !=(StorageKey left, StorageKey right) => !left.Equals(right);
        public static bool operator <(StorageKey left, StorageKey right) => left.CompareTo(right) < 0;
        public static bool operator >(StorageKey left, StorageKey right) => left.CompareTo(right) > 0;
        public static bool operator <=(StorageKey left, StorageKey right) => left.CompareTo(right) <= 0;
        public static bool operator >=(StorageKey left, StorageKey right) => left.CompareTo(right) >= 0;
    }

    /// <summary>
    /// Monotonic MVCC commit version stamp with comparison and increment operators.
    /// </summary>
    public readonly struct VersionStamp : IEquatable<VersionStamp>, IComparable<VersionStamp>
    {
        public static readonly VersionStamp Zero = new VersionStamp(0);
        public static readonly VersionStamp Infinity = new VersionStamp(long.MaxValue);

        public long Value { get; }

        public VersionStamp(long value)
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Version stamp cannot be negative.");
            }

            Value = value;
        }

        public VersionStamp Next() => Value == long.MaxValue
            ? throw new OverflowException("VersionStamp reached maximum value.")
            : new VersionStamp(Value + 1);

        public bool Equals(VersionStamp other) => Value == other.Value;
        public override bool Equals(object obj) => obj is VersionStamp other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(VersionStamp other) => Value.CompareTo(other.Value);
        public override string ToString() => Value == long.MaxValue ? "vINF" : $"v{Value}";

        public static bool operator ==(VersionStamp left, VersionStamp right) => left.Value == right.Value;
        public static bool operator !=(VersionStamp left, VersionStamp right) => left.Value != right.Value;
        public static bool operator <(VersionStamp left, VersionStamp right) => left.Value < right.Value;
        public static bool operator >(VersionStamp left, VersionStamp right) => left.Value > right.Value;
        public static bool operator <=(VersionStamp left, VersionStamp right) => left.Value <= right.Value;
        public static bool operator >=(VersionStamp left, VersionStamp right) => left.Value >= right.Value;
        public static VersionStamp operator +(VersionStamp stamp, long delta) => new VersionStamp(checked(stamp.Value + delta));
    }

    /// <summary>
    /// Immutable MVCC version chain node binding a payload to its visibility interval [CreatedVersion, DeletedVersion).
    /// </summary>
    public sealed record VersionedRecordEntry(
        StorageKey Key,
        StoredPayload Payload,
        VersionStamp CreatedVersion,
        VersionStamp DeletedVersion,
        long WrittenByTxId)
    {
        public bool IsTombstone => Payload == null;

        public bool IsLive => DeletedVersion == VersionStamp.Infinity;

        public bool IsVisibleAt(VersionStamp readVersion) =>
            CreatedVersion <= readVersion && DeletedVersion > readVersion;
    }

    /// <summary>
    /// Immutable Write-Ahead Log record protected by an FNV-1a integrity checksum.
    /// </summary>
    public sealed record WalLogEntry(
        long SequenceNumber,
        long TransactionId,
        WalOperationKind Operation,
        string KeyText,
        string SerializedPayload,
        long CommitVersion,
        DateTime TimestampUtc,
        uint Checksum)
    {
        public static uint ComputeChecksum(
            long sequenceNumber,
            long transactionId,
            WalOperationKind operation,
            string keyText,
            string serializedPayload,
            long commitVersion)
        {
            const uint fnvOffsetBasis = 2166136261u;
            const uint fnvPrime = 16777619u;

            string canonical = string.Join(
                "|",
                sequenceNumber,
                transactionId,
                (int)operation,
                keyText ?? string.Empty,
                serializedPayload ?? string.Empty,
                commitVersion);

            uint hash = fnvOffsetBasis;
            foreach (byte b in Encoding.UTF8.GetBytes(canonical))
            {
                hash ^= b;
                hash *= fnvPrime;
            }

            return hash;
        }

        public bool HasValidChecksum() =>
            Checksum == ComputeChecksum(SequenceNumber, TransactionId, Operation, KeyText, SerializedPayload, CommitVersion);
    }

    /// <summary>
    /// Telemetry event emitted by the MVCC storage engine.
    /// </summary>
    public sealed record StorageTelemetryEvent(
        DateTime TimestampUtc,
        string Category,
        long TransactionId,
        string Details);

    /// <summary>
    /// Per-namespace storage consumption and version density metrics.
    /// </summary>
    public sealed record NamespaceSummary(
        string Namespace,
        int LiveKeyCount,
        int TotalVersionCount,
        long TotalLiveBytes);

    /// <summary>
    /// Engine-wide diagnostics snapshot produced by <see cref="MvccStorageEngine"/>.
    /// </summary>
    public sealed record EngineDiagnosticsReport(
        VersionStamp CurrentVersion,
        int ActiveTransactionCount,
        int DistinctKeyCount,
        int LiveKeyCount,
        int TotalVersionNodes,
        int CommittedTransactionCount,
        int ConflictAbortCount,
        int WalEntryCount,
        IReadOnlyList<NamespaceSummary> NamespaceBreakdown);

    /// <summary>
    /// Event payload published when an optimistic concurrency conflict is detected.
    /// </summary>
    public sealed class StorageConflictEventArgs : EventArgs
    {
        public long TransactionId { get; }
        public StorageKey ConflictingKey { get; }
        public StorageErrorCode ErrorCode { get; }
        public string Reason { get; }

        public StorageConflictEventArgs(
            long transactionId,
            StorageKey conflictingKey,
            StorageErrorCode errorCode,
            string reason)
        {
            TransactionId = transactionId;
            ConflictingKey = conflictingKey;
            ErrorCode = errorCode;
            Reason = reason;
        }
    }

    /// <summary>
    /// Event payload published when a transaction successfully commits.
    /// </summary>
    public sealed class TransactionCommittedEventArgs : EventArgs
    {
        public long TransactionId { get; }
        public VersionStamp CommitVersion { get; }
        public int MutationCount { get; }

        public TransactionCommittedEventArgs(long transactionId, VersionStamp commitVersion, int mutationCount)
        {
            TransactionId = transactionId;
            CommitVersion = commitVersion;
            MutationCount = mutationCount;
        }
    }

    /// <summary>
    /// Domain-specific exception raised for storage, validation, WAL, or concurrency failures.
    /// </summary>
    public sealed class StorageEngineException : Exception
    {
        public StorageErrorCode ErrorCode { get; }
        public long? TransactionId { get; }
        public StorageKey? Key { get; }

        public StorageEngineException(
            StorageErrorCode errorCode,
            string message,
            long? transactionId = null,
            StorageKey? key = null)
            : base(message)
        {
            ErrorCode = errorCode;
            TransactionId = transactionId;
            Key = key;
        }
    }

    #endregion

    #region Interfaces (WAL, Secondary Index, Strategies, Generic Variance)

    /// <summary>
    /// Write-Ahead Log persistence and replay abstraction.
    /// </summary>
    public interface IWalStore
    {
        int Count { get; }
        WalLogEntry Append(long transactionId, WalOperationKind operation, string keyText, string serializedPayload, long commitVersion);
        IReadOnlyList<WalLogEntry> ReadAll();
        bool VerifyIntegrity(out long corruptedSequenceNumber);
        int TruncateBeforeCommitVersion(long minCommitVersion);
    }

    /// <summary>
    /// Secondary index maintained automatically across committed MVCC writes and deletes.
    /// </summary>
    public interface ISecondaryIndex<TIndexKey>
    {
        string IndexName { get; }
        void OnPut(StorageKey storageKey, StoredPayload payload);
        void OnDelete(StorageKey storageKey);
        IReadOnlyCollection<StorageKey> LookupExact(TIndexKey indexKey);
        void Clear();
    }

    /// <summary>
    /// Optimistic concurrency conflict detection strategy invoked during commit validation.
    /// </summary>
    public interface IConflictDetector
    {
        string StrategyName { get; }
        void ValidateCommit(
            long transactionId,
            VersionStamp readVersion,
            IReadOnlyCollection<StorageKey> readSet,
            IReadOnlyCollection<StorageKey> writeSet,
            Func<StorageKey, IReadOnlyList<VersionedRecordEntry>> versionChainLookup);
    }

    /// <summary>
    /// MVCC garbage collection policy deciding which superseded version nodes can be pruned.
    /// </summary>
    public interface ICompactionPolicy
    {
        string PolicyName { get; }
        IReadOnlyList<VersionedRecordEntry> PruneChain(
            IReadOnlyList<VersionedRecordEntry> versionChain,
            VersionStamp activeReaderWatermark);
    }

    /// <summary>
    /// Contravariant telemetry observer receiving engine events.
    /// </summary>
    public interface IStorageObserver<in TEvent>
    {
        void OnEvent(TEvent telemetryEvent);
    }

    /// <summary>
    /// Covariant read-only diagnostics provider.
    /// </summary>
    public interface IStorageMetricsProvider<out TReport>
    {
        TReport BuildDiagnosticsReport();
    }

    #endregion

    #region Polymorphic Payloads

    /// <summary>
    /// Abstract base class for versioned payloads stored inside the MVCC engine.
    /// </summary>
    public abstract class StoredPayload
    {
        public abstract PayloadKind Kind { get; }
        public abstract long EstimatedBytes { get; }

        public abstract void Validate();
        public abstract StoredPayload CloneSnapshot();
        public abstract string Serialize();
        public abstract string Summarize();

        /// <summary>
        /// Reconstructs a concrete <see cref="StoredPayload"/> from a serialized WAL string.
        /// </summary>
        public static StoredPayload Deserialize(string encoded)
        {
            if (string.IsNullOrEmpty(encoded))
            {
                return null;
            }

            string[] parts = encoded.Split(':', 2);
            if (parts.Length != 2)
            {
                throw new StorageEngineException(
                    StorageErrorCode.WalCorruption,
                    "Malformed serialized payload envelope.");
            }

            string tag = parts[0];
            string body = parts[1];

            return tag switch
            {
                "DOC" => DocumentPayload.DeserializeBody(body),
                "CNT" => CounterPayload.DeserializeBody(body),
                "BLB" => BlobPayload.DeserializeBody(body),
                _ => throw new StorageEngineException(
                    StorageErrorCode.WalCorruption,
                    $"Unknown payload tag '{tag}' in WAL record.")
            };
        }

        protected static string EncodeBase64(string text) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? string.Empty));

        protected static string DecodeBase64(string base64) =>
            Encoding.UTF8.GetString(Convert.FromBase64String(base64));
    }

    /// <summary>
    /// Structured attribute document payload supporting secondary index extraction.
    /// </summary>
    public class DocumentPayload : StoredPayload
    {
        private readonly Dictionary<string, string> _attributes;

        public string SchemaType { get; }
        public IReadOnlyDictionary<string, string> Attributes => _attributes;

        public override PayloadKind Kind => PayloadKind.Document;

        public override long EstimatedBytes =>
            32 + (SchemaType?.Length ?? 0) * 2L +
            _attributes.Sum(kv => (kv.Key.Length + kv.Value.Length) * 2L + 16);

        public DocumentPayload(string schemaType, IDictionary<string, string> attributes)
        {
            SchemaType = schemaType?.Trim() ?? string.Empty;
            _attributes = attributes != null
                ? new Dictionary<string, string>(attributes, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            Validate();
        }

        public string GetAttribute(string name) =>
            _attributes.TryGetValue(name, out string value) ? value : null;

        public DocumentPayload WithAttribute(string name, string value)
        {
            var copy = new Dictionary<string, string>(_attributes, StringComparer.OrdinalIgnoreCase)
            {
                [name] = value ?? string.Empty
            };
            return new DocumentPayload(SchemaType, copy);
        }

        public sealed override void Validate()
        {
            if (string.IsNullOrWhiteSpace(SchemaType))
            {
                throw new StorageEngineException(
                    StorageErrorCode.PayloadValidationFailed,
                    "DocumentPayload requires a non-empty SchemaType.");
            }

            foreach (string key in _attributes.Keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new StorageEngineException(
                        StorageErrorCode.PayloadValidationFailed,
                        "DocumentPayload attribute keys cannot be blank.");
                }
            }
        }

        public override StoredPayload CloneSnapshot() =>
            new DocumentPayload(SchemaType, new Dictionary<string, string>(_attributes, StringComparer.OrdinalIgnoreCase));

        public override string Serialize()
        {
            IEnumerable<string> pairs = _attributes
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{EncodeBase64(kv.Key)}:{EncodeBase64(kv.Value)}");
            return $"DOC:{EncodeBase64(SchemaType)};{string.Join(",", pairs)}";
        }

        internal static DocumentPayload DeserializeBody(string body)
        {
            int semi = body.IndexOf(';');
            if (semi < 0)
            {
                throw new StorageEngineException(StorageErrorCode.WalCorruption, "Invalid DOC payload format.");
            }

            string schema = DecodeBase64(body.Substring(0, semi));
            string rest = body.Substring(semi + 1);
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(rest))
            {
                foreach (string pair in rest.Split(','))
                {
                    string[] kv = pair.Split(':', 2);
                    if (kv.Length != 2)
                    {
                        throw new StorageEngineException(StorageErrorCode.WalCorruption, "Invalid DOC attribute entry.");
                    }

                    attrs[DecodeBase64(kv[0])] = DecodeBase64(kv[1]);
                }
            }

            return new DocumentPayload(schema, attrs);
        }

        public override string Summarize()
        {
            string preview = string.Join(", ", _attributes.OrderBy(k => k.Key).Take(3).Select(kv => $"{kv.Key}={kv.Value}"));
            return $"Doc[{SchemaType}]({preview})";
        }
    }

    /// <summary>
    /// Bounded numeric counter payload supporting invariant range validation.
    /// </summary>
    public class CounterPayload : StoredPayload
    {
        public long Value { get; }
        public long MinBound { get; }
        public long MaxBound { get; }

        public override PayloadKind Kind => PayloadKind.Counter;
        public override long EstimatedBytes => 24;

        public CounterPayload(long value, long minBound = long.MinValue, long maxBound = long.MaxValue)
        {
            Value = value;
            MinBound = minBound;
            MaxBound = maxBound;
            Validate();
        }

        public CounterPayload AddDelta(long delta) =>
            new CounterPayload(checked(Value + delta), MinBound, MaxBound);

        public sealed override void Validate()
        {
            if (MinBound > MaxBound)
            {
                throw new StorageEngineException(
                    StorageErrorCode.PayloadValidationFailed,
                    $"Counter MinBound ({MinBound}) cannot exceed MaxBound ({MaxBound}).");
            }

            if (Value < MinBound || Value > MaxBound)
            {
                throw new StorageEngineException(
                    StorageErrorCode.PayloadValidationFailed,
                    $"Counter value {Value} violates bounds [{MinBound}, {MaxBound}].");
            }
        }

        public override StoredPayload CloneSnapshot() => new CounterPayload(Value, MinBound, MaxBound);

        public override string Serialize() => $"CNT:{Value};{MinBound};{MaxBound}";

        internal static CounterPayload DeserializeBody(string body)
        {
            string[] parts = body.Split(';');
            if (parts.Length != 3 ||
                !long.TryParse(parts[0], out long value) ||
                !long.TryParse(parts[1], out long min) ||
                !long.TryParse(parts[2], out long max))
            {
                throw new StorageEngineException(StorageErrorCode.WalCorruption, "Invalid CNT payload format.");
            }

            return new CounterPayload(value, min, max);
        }

        public override string Summarize() => $"Counter({Value}, range=[{MinBound}..{MaxBound}])";
    }

    /// <summary>
    /// Sealed immutable binary blob payload with content-type metadata and defensive array copying.
    /// </summary>
    public sealed class BlobPayload : StoredPayload
    {
        private readonly byte[] _data;

        public string ContentType { get; }
        public int ByteLength => _data.Length;

        public override PayloadKind Kind => PayloadKind.Blob;
        public override long EstimatedBytes => 24 + _data.Length + (ContentType?.Length ?? 0) * 2L;

        public BlobPayload(string contentType, byte[] data)
        {
            ContentType = contentType?.Trim() ?? string.Empty;
            _data = data != null ? (byte[])data.Clone() : Array.Empty<byte>();
            Validate();
        }

        public byte[] ReadBytes() => (byte[])_data.Clone();

        public override void Validate()
        {
            if (string.IsNullOrWhiteSpace(ContentType))
            {
                throw new StorageEngineException(
                    StorageErrorCode.PayloadValidationFailed,
                    "BlobPayload requires a non-empty ContentType.");
            }
        }

        public override StoredPayload CloneSnapshot() => new BlobPayload(ContentType, _data);

        public override string Serialize() =>
            $"BLB:{EncodeBase64(ContentType)};{Convert.ToBase64String(_data)}";

        internal static BlobPayload DeserializeBody(string body)
        {
            string[] parts = body.Split(';', 2);
            if (parts.Length != 2)
            {
                throw new StorageEngineException(StorageErrorCode.WalCorruption, "Invalid BLB payload format.");
            }

            return new BlobPayload(DecodeBase64(parts[0]), Convert.FromBase64String(parts[1]));
        }

        public override string Summarize() => $"Blob[{ContentType}, {_data.Length}B]";
    }

    #endregion

    #region Strategy Implementations (WAL, Secondary Index, Conflict Detection, Compaction, Telemetry)

    /// <summary>
    /// In-memory append-only Write-Ahead Log with FNV-1a checksum validation and tampering simulation support.
    /// </summary>
    public sealed class InMemoryWalStore : IWalStore
    {
        private readonly List<WalLogEntry> _entries = new List<WalLogEntry>();
        private long _nextSequence = 1;

        public int Count => _entries.Count;

        public WalLogEntry Append(
            long transactionId,
            WalOperationKind operation,
            string keyText,
            string serializedPayload,
            long commitVersion)
        {
            long seq = _nextSequence++;
            uint checksum = WalLogEntry.ComputeChecksum(
                seq,
                transactionId,
                operation,
                keyText,
                serializedPayload,
                commitVersion);

            var entry = new WalLogEntry(
                seq,
                transactionId,
                operation,
                keyText ?? string.Empty,
                serializedPayload ?? string.Empty,
                commitVersion,
                DateTime.UtcNow,
                checksum);

            _entries.Add(entry);
            return entry;
        }

        public IReadOnlyList<WalLogEntry> ReadAll() => _entries.AsReadOnly();

        public bool VerifyIntegrity(out long corruptedSequenceNumber)
        {
            foreach (WalLogEntry entry in _entries)
            {
                if (!entry.HasValidChecksum())
                {
                    corruptedSequenceNumber = entry.SequenceNumber;
                    return false;
                }
            }

            corruptedSequenceNumber = 0;
            return true;
        }

        public int TruncateBeforeCommitVersion(long minCommitVersion)
        {
            int before = _entries.Count;
            _entries.RemoveAll(e =>
                e.Operation != WalOperationKind.Checkpoint &&
                e.CommitVersion > 0 &&
                e.CommitVersion < minCommitVersion);
            return before - _entries.Count;
        }

        /// <summary>
        /// Simulates disk bit-rot on a specific WAL entry index for integrity-check testing.
        /// </summary>
        public void SimulateCorruptionAt(int index, string tamperedPayload)
        {
            if (index < 0 || index >= _entries.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            _entries[index] = _entries[index] with { SerializedPayload = tamperedPayload };
        }
    }

    /// <summary>
    /// Secondary hash index mapping a specific <see cref="DocumentPayload"/> attribute value to storage keys.
    /// </summary>
    public sealed class AttributeSecondaryIndex : ISecondaryIndex<string>
    {
        private readonly string _attributeName;
        private readonly Dictionary<string, HashSet<StorageKey>> _forward =
            new Dictionary<string, HashSet<StorageKey>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<StorageKey, string> _reverse =
            new Dictionary<StorageKey, string>();

        public string IndexName { get; }

        public AttributeSecondaryIndex(string indexName, string attributeName)
        {
            IndexName = indexName;
            _attributeName = attributeName;
        }

        public void OnPut(StorageKey storageKey, StoredPayload payload)
        {
            OnDelete(storageKey);

            if (payload is DocumentPayload doc)
            {
                string attrVal = doc.GetAttribute(_attributeName);
                if (!string.IsNullOrEmpty(attrVal))
                {
                    if (!_forward.TryGetValue(attrVal, out HashSet<StorageKey> keys))
                    {
                        keys = new HashSet<StorageKey>();
                        _forward[attrVal] = keys;
                    }

                    keys.Add(storageKey);
                    _reverse[storageKey] = attrVal;
                }
            }
        }

        public void OnDelete(StorageKey storageKey)
        {
            if (_reverse.TryGetValue(storageKey, out string existingAttr))
            {
                _reverse.Remove(storageKey);
                if (_forward.TryGetValue(existingAttr, out HashSet<StorageKey> keys))
                {
                    keys.Remove(storageKey);
                    if (keys.Count == 0)
                    {
                        _forward.Remove(existingAttr);
                    }
                }
            }
        }

        public IReadOnlyCollection<StorageKey> LookupExact(string indexKey)
        {
            if (string.IsNullOrEmpty(indexKey) || !_forward.TryGetValue(indexKey, out HashSet<StorageKey> keys))
            {
                return Array.Empty<StorageKey>();
            }

            return keys.OrderBy(k => k).ToArray();
        }

        public void Clear()
        {
            _forward.Clear();
            _reverse.Clear();
        }
    }

    /// <summary>
    /// Detects write-write conflicts where a key written by the committing transaction
    /// was modified after the transaction's snapshot read version.
    /// </summary>
    public sealed class SnapshotConflictDetector : IConflictDetector
    {
        public string StrategyName => "SnapshotIsolation (First-Committer-Wins)";

        public void ValidateCommit(
            long transactionId,
            VersionStamp readVersion,
            IReadOnlyCollection<StorageKey> readSet,
            IReadOnlyCollection<StorageKey> writeSet,
            Func<StorageKey, IReadOnlyList<VersionedRecordEntry>> versionChainLookup)
        {
            foreach (StorageKey key in writeSet)
            {
                IReadOnlyList<VersionedRecordEntry> chain = versionChainLookup(key);
                if (HasNewerMutation(chain, readVersion))
                {
                    throw new StorageEngineException(
                        StorageErrorCode.WriteWriteConflict,
                        $"Write-write conflict on '{key}' for tx#{transactionId} (snapshot {readVersion}).",
                        transactionId,
                        key);
                }
            }
        }

        internal static bool HasNewerMutation(IReadOnlyList<VersionedRecordEntry> chain, VersionStamp readVersion)
        {
            if (chain == null || chain.Count == 0)
            {
                return false;
            }

            foreach (VersionedRecordEntry entry in chain)
            {
                if (entry.CreatedVersion > readVersion ||
                    (entry.DeletedVersion != VersionStamp.Infinity && entry.DeletedVersion > readVersion))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Enforces Serializable isolation by rejecting both write-write conflicts and
    /// read-write skew conflicts (any key read by the transaction modified after its snapshot).
    /// </summary>
    public sealed class SerializableConflictDetector : IConflictDetector
    {
        public string StrategyName => "Serializable OCC (Read-Set + Write-Set Validation)";

        public void ValidateCommit(
            long transactionId,
            VersionStamp readVersion,
            IReadOnlyCollection<StorageKey> readSet,
            IReadOnlyCollection<StorageKey> writeSet,
            Func<StorageKey, IReadOnlyList<VersionedRecordEntry>> versionChainLookup)
        {
            foreach (StorageKey key in writeSet)
            {
                IReadOnlyList<VersionedRecordEntry> chain = versionChainLookup(key);
                if (SnapshotConflictDetector.HasNewerMutation(chain, readVersion))
                {
                    throw new StorageEngineException(
                        StorageErrorCode.WriteWriteConflict,
                        $"Write-write conflict on '{key}' for serializable tx#{transactionId} (snapshot {readVersion}).",
                        transactionId,
                        key);
                }
            }

            foreach (StorageKey key in readSet)
            {
                IReadOnlyList<VersionedRecordEntry> chain = versionChainLookup(key);
                if (SnapshotConflictDetector.HasNewerMutation(chain, readVersion))
                {
                    throw new StorageEngineException(
                        StorageErrorCode.SerializationConflict,
                        $"Read-write serialization conflict on '{key}' for tx#{transactionId} (snapshot {readVersion}).",
                        transactionId,
                        key);
                }
            }
        }
    }

    /// <summary>
    /// Retains all live versions and any historical version still visible to the oldest active reader.
    /// </summary>
    public sealed class WatermarkRetentionPolicy : ICompactionPolicy
    {
        public string PolicyName => "Active-Reader Watermark Retention";

        public IReadOnlyList<VersionedRecordEntry> PruneChain(
            IReadOnlyList<VersionedRecordEntry> versionChain,
            VersionStamp activeReaderWatermark)
        {
            var retained = new List<VersionedRecordEntry>(versionChain.Count);
            foreach (VersionedRecordEntry entry in versionChain)
            {
                // Keep live head or any version whose visibility window reaches the watermark.
                if (entry.IsLive || entry.DeletedVersion > activeReaderWatermark)
                {
                    retained.Add(entry);
                }
            }

            return retained;
        }
    }

    /// <summary>
    /// Retains up to N historical superseded versions below the active watermark for time-travel inspection.
    /// </summary>
    public sealed class KeepLatestVersionsPolicy : ICompactionPolicy
    {
        public int MaxHistoricalVersions { get; }
        public string PolicyName => $"Keep Latest {MaxHistoricalVersions} Historical Versions";

        public KeepLatestVersionsPolicy(int maxHistoricalVersions)
        {
            if (maxHistoricalVersions < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxHistoricalVersions));
            }

            MaxHistoricalVersions = maxHistoricalVersions;
        }

        public IReadOnlyList<VersionedRecordEntry> PruneChain(
            IReadOnlyList<VersionedRecordEntry> versionChain,
            VersionStamp activeReaderWatermark)
        {
            var required = new List<VersionedRecordEntry>();
            var supersededBelowWatermark = new List<VersionedRecordEntry>();

            foreach (VersionedRecordEntry entry in versionChain)
            {
                if (entry.IsLive || entry.DeletedVersion > activeReaderWatermark)
                {
                    required.Add(entry);
                }
                else
                {
                    supersededBelowWatermark.Add(entry);
                }
            }

            int skipCount = Math.Max(0, supersededBelowWatermark.Count - MaxHistoricalVersions);
            var result = new List<VersionedRecordEntry>(supersededBelowWatermark.Skip(skipCount));
            result.AddRange(required);
            return result;
        }
    }

    /// <summary>
    /// Contravariant observer capturing engine telemetry events into an inspectable log.
    /// </summary>
    public sealed class InMemoryStorageTelemetrySink : IStorageObserver<object>
    {
        private readonly List<string> _logs = new List<string>();
        public IReadOnlyList<string> Logs => _logs.AsReadOnly();

        public void OnEvent(object telemetryEvent)
        {
            if (telemetryEvent is StorageTelemetryEvent evt)
            {
                _logs.Add($"[{evt.Category}] tx#{evt.TransactionId}: {evt.Details}");
            }
            else if (telemetryEvent != null)
            {
                _logs.Add(telemetryEvent.ToString());
            }
        }
    }

    #endregion

    #region MVCC Transaction & Storage Engine

    /// <summary>
    /// Represents a buffered MVCC transaction supporting snapshot reads, read-your-own-writes,
    /// optimistic commit, and automatic rollback when disposed uncommitted.
    /// </summary>
    public sealed class MvccTransaction : IDisposable
    {
        private readonly MvccStorageEngine _engine;
        private readonly HashSet<StorageKey> _readSet = new HashSet<StorageKey>();
        private readonly Dictionary<StorageKey, StoredPayload> _writeBuffer = new Dictionary<StorageKey, StoredPayload>();
        private readonly HashSet<StorageKey> _deleteBuffer = new HashSet<StorageKey>();

        public long TransactionId { get; }
        public IsolationLevelMode IsolationLevel { get; }
        public VersionStamp ReadVersion { get; }
        public TransactionStatus Status { get; private set; }
        public VersionStamp? CommitVersion { get; private set; }

        internal MvccTransaction(
            MvccStorageEngine engine,
            long transactionId,
            IsolationLevelMode isolationLevel,
            VersionStamp readVersion)
        {
            _engine = engine;
            TransactionId = transactionId;
            IsolationLevel = isolationLevel;
            ReadVersion = readVersion;
            Status = TransactionStatus.Active;
        }

        internal IReadOnlyCollection<StorageKey> ReadSet => _readSet;
        internal IReadOnlyDictionary<StorageKey, StoredPayload> WriteBuffer => _writeBuffer;
        internal IReadOnlyCollection<StorageKey> DeleteBuffer => _deleteBuffer;

        public IReadOnlyCollection<StorageKey> GetAllMutatedKeys()
        {
            var keys = new HashSet<StorageKey>(_writeBuffer.Keys);
            keys.UnionWith(_deleteBuffer);
            return keys;
        }

        /// <summary>
        /// Reads a key using read-your-own-writes first, then MVCC snapshot visibility.
        /// </summary>
        public bool TryGet(StorageKey key, out StoredPayload payload)
        {
            EnsureActive();

            if (_deleteBuffer.Contains(key))
            {
                _readSet.Add(key);
                payload = null;
                return false;
            }

            if (_writeBuffer.TryGetValue(key, out StoredPayload buffered))
            {
                _readSet.Add(key);
                payload = buffered.CloneSnapshot();
                return true;
            }

            _readSet.Add(key);
            VersionStamp effectiveVersion = IsolationLevel == IsolationLevelMode.ReadCommitted
                ? _engine.CurrentVersion
                : ReadVersion;

            return _engine.TryReadCommittedAt(key, effectiveVersion, out payload);
        }

        public bool TryGet(string rawKey, out StoredPayload payload) =>
            TryGet(StorageKey.Parse(rawKey), out payload);

        public StoredPayload GetRequired(StorageKey key)
        {
            if (!TryGet(key, out StoredPayload payload))
            {
                throw new StorageEngineException(
                    StorageErrorCode.KeyNotFound,
                    $"Key '{key}' not found in snapshot {ReadVersion}.",
                    TransactionId,
                    key);
            }

            return payload;
        }

        /// <summary>
        /// Buffers a payload write inside the transaction workspace.
        /// </summary>
        public void Put(StorageKey key, StoredPayload payload)
        {
            EnsureActive();
            if (payload == null)
            {
                throw new ArgumentNullException(nameof(payload));
            }

            payload.Validate();
            _deleteBuffer.Remove(key);
            _writeBuffer[key] = payload.CloneSnapshot();
        }

        public void Put(string rawKey, StoredPayload payload) =>
            Put(StorageKey.Parse(rawKey), payload);

        /// <summary>
        /// Buffers a logical delete tombstone inside the transaction workspace.
        /// </summary>
        public void Delete(StorageKey key)
        {
            EnsureActive();
            _writeBuffer.Remove(key);
            _deleteBuffer.Add(key);
        }

        public void Delete(string rawKey) => Delete(StorageKey.Parse(rawKey));

        /// <summary>
        /// Validates concurrency invariants and commits all buffered writes atomically.
        /// </summary>
        public VersionStamp Commit()
        {
            EnsureActive();

            try
            {
                VersionStamp committedAt = _engine.CommitTransaction(this);
                Status = TransactionStatus.Committed;
                CommitVersion = committedAt;
                return committedAt;
            }
            catch (StorageEngineException)
            {
                Status = TransactionStatus.Aborted;
                throw;
            }
        }

        /// <summary>
        /// Explicitly rolls back all buffered mutations and releases the transaction snapshot.
        /// </summary>
        public void Rollback()
        {
            if (Status != TransactionStatus.Active)
            {
                return;
            }

            _writeBuffer.Clear();
            _deleteBuffer.Clear();
            Status = TransactionStatus.RolledBack;
            _engine.RollbackTransaction(this);
        }

        public void Dispose()
        {
            if (Status == TransactionStatus.Active)
            {
                Rollback();
            }
        }

        private void EnsureActive()
        {
            if (Status != TransactionStatus.Active)
            {
                throw new StorageEngineException(
                    StorageErrorCode.TransactionNotActive,
                    $"Transaction #{TransactionId} is in state '{Status}' and cannot execute operations.",
                    TransactionId);
            }
        }
    }

    /// <summary>
    /// Transactional in-memory MVCC storage engine supporting Write-Ahead Logging,
    /// secondary indexes, conflict detection strategies, compaction, and diagnostics.
    /// </summary>
    public sealed class MvccStorageEngine :
        IEnumerable<KeyValuePair<StorageKey, StoredPayload>>,
        IStorageMetricsProvider<EngineDiagnosticsReport>
    {
        private readonly Dictionary<StorageKey, List<VersionedRecordEntry>> _versions =
            new Dictionary<StorageKey, List<VersionedRecordEntry>>();
        private readonly Dictionary<long, MvccTransaction> _activeTransactions =
            new Dictionary<long, MvccTransaction>();
        private readonly Dictionary<string, ISecondaryIndex<string>> _secondaryIndexes =
            new Dictionary<string, ISecondaryIndex<string>>(StringComparer.OrdinalIgnoreCase);

        private readonly IWalStore _walStore;
        private readonly IStorageObserver<StorageTelemetryEvent> _observer;

        private long _nextTxId = 1;
        private VersionStamp _currentVersion = VersionStamp.Zero;
        private int _committedTransactionCount;
        private int _conflictAbortCount;

        public VersionStamp CurrentVersion => _currentVersion;
        public IWalStore WalStore => _walStore;

        public event EventHandler<TransactionCommittedEventArgs> TransactionCommitted;
        public event EventHandler<StorageConflictEventArgs> ConflictDetected;

        public MvccStorageEngine(
            IWalStore walStore = null,
            IStorageObserver<StorageTelemetryEvent> observer = null)
        {
            _walStore = walStore ?? new InMemoryWalStore();
            _observer = observer;
        }

        /// <summary>
        /// Custom string indexer returning the latest committed payload for "namespace/id".
        /// </summary>
        public StoredPayload this[string rawKey] => this[StorageKey.Parse(rawKey)];

        /// <summary>
        /// Custom key indexer returning the latest committed payload for <see cref="StorageKey"/>.
        /// </summary>
        public StoredPayload this[StorageKey key]
        {
            get
            {
                if (!TryReadCommittedAt(key, _currentVersion, out StoredPayload payload))
                {
                    throw new StorageEngineException(
                        StorageErrorCode.KeyNotFound,
                        $"Key '{key}' does not exist in the latest committed version {_currentVersion}.",
                        key: key);
                }

                return payload;
            }
        }

        public void RegisterSecondaryIndex(ISecondaryIndex<string> index)
        {
            if (index == null)
            {
                throw new ArgumentNullException(nameof(index));
            }

            _secondaryIndexes[index.IndexName] = index;

            // Backfill index from current live committed keys.
            foreach (KeyValuePair<StorageKey, StoredPayload> kv in this)
            {
                index.OnPut(kv.Key, kv.Value);
            }
        }

        public IReadOnlyCollection<StorageKey> QuerySecondaryIndex(string indexName, string indexValue)
        {
            if (!_secondaryIndexes.TryGetValue(indexName, out ISecondaryIndex<string> index))
            {
                throw new KeyNotFoundException($"Secondary index '{indexName}' is not registered.");
            }

            return index.LookupExact(indexValue);
        }

        public MvccTransaction BeginTransaction(IsolationLevelMode isolationLevel = IsolationLevelMode.SnapshotIsolation)
        {
            long txId = _nextTxId++;
            var tx = new MvccTransaction(this, txId, isolationLevel, _currentVersion);
            _activeTransactions[txId] = tx;

            _walStore.Append(txId, WalOperationKind.BeginTx, string.Empty, string.Empty, 0);
            EmitTelemetry("TX_BEGIN", txId, $"Isolation={isolationLevel}, Snapshot={tx.ReadVersion}");
            return tx;
        }

        internal bool TryReadCommittedAt(StorageKey key, VersionStamp readVersion, out StoredPayload payload)
        {
            if (_versions.TryGetValue(key, out List<VersionedRecordEntry> chain))
            {
                for (int i = chain.Count - 1; i >= 0; i--)
                {
                    VersionedRecordEntry entry = chain[i];
                    if (entry.IsVisibleAt(readVersion))
                    {
                        payload = entry.Payload.CloneSnapshot();
                        return true;
                    }
                }
            }

            payload = null;
            return false;
        }

        internal VersionStamp CommitTransaction(MvccTransaction tx)
        {
            IReadOnlyCollection<StorageKey> mutatedKeys = tx.GetAllMutatedKeys();
            IConflictDetector detector = ResolveConflictDetector(tx.IsolationLevel);

            try
            {
                detector.ValidateCommit(
                    tx.TransactionId,
                    tx.ReadVersion,
                    tx.ReadSet,
                    mutatedKeys,
                    key => _versions.TryGetValue(key, out List<VersionedRecordEntry> list) ? list : null);
            }
            catch (StorageEngineException ex)
            {
                _activeTransactions.Remove(tx.TransactionId);
                _conflictAbortCount++;
                _walStore.Append(tx.TransactionId, WalOperationKind.AbortTx, ex.Key?.FullKey ?? string.Empty, ex.Message, 0);
                EmitTelemetry("TX_CONFLICT", tx.TransactionId, ex.Message);

                ConflictDetected?.Invoke(
                    this,
                    new StorageConflictEventArgs(
                        tx.TransactionId,
                        ex.Key ?? default,
                        ex.ErrorCode,
                        ex.Message));
                throw;
            }

            VersionStamp commitVersion = mutatedKeys.Count > 0
                ? _currentVersion.Next()
                : _currentVersion;

            // Append mutations to WAL before applying to in-memory state.
            foreach (KeyValuePair<StorageKey, StoredPayload> kv in tx.WriteBuffer.OrderBy(k => k.Key))
            {
                _walStore.Append(
                    tx.TransactionId,
                    WalOperationKind.Put,
                    kv.Key.FullKey,
                    kv.Value.Serialize(),
                    commitVersion.Value);
            }

            foreach (StorageKey delKey in tx.DeleteBuffer.OrderBy(k => k))
            {
                _walStore.Append(
                    tx.TransactionId,
                    WalOperationKind.Delete,
                    delKey.FullKey,
                    string.Empty,
                    commitVersion.Value);
            }

            _walStore.Append(
                tx.TransactionId,
                WalOperationKind.CommitTx,
                string.Empty,
                string.Empty,
                commitVersion.Value);

            // Apply version chain updates and maintain secondary indexes.
            foreach (KeyValuePair<StorageKey, StoredPayload> kv in tx.WriteBuffer)
            {
                ApplyPut(kv.Key, kv.Value, commitVersion, tx.TransactionId);
            }

            foreach (StorageKey delKey in tx.DeleteBuffer)
            {
                ApplyDelete(delKey, commitVersion);
            }

            _currentVersion = commitVersion;
            _activeTransactions.Remove(tx.TransactionId);
            _committedTransactionCount++;

            EmitTelemetry("TX_COMMIT", tx.TransactionId, $"Commit={commitVersion}, Mutations={mutatedKeys.Count}");
            TransactionCommitted?.Invoke(
                this,
                new TransactionCommittedEventArgs(tx.TransactionId, commitVersion, mutatedKeys.Count));

            return commitVersion;
        }

        internal void RollbackTransaction(MvccTransaction tx)
        {
            _activeTransactions.Remove(tx.TransactionId);
            _walStore.Append(tx.TransactionId, WalOperationKind.AbortTx, string.Empty, "Rolled back", 0);
            EmitTelemetry("TX_ROLLBACK", tx.TransactionId, "Transaction rolled back cleanly");
        }

        private void ApplyPut(StorageKey key, StoredPayload payload, VersionStamp commitVersion, long txId)
        {
            if (!_versions.TryGetValue(key, out List<VersionedRecordEntry> chain))
            {
                chain = new List<VersionedRecordEntry>();
                _versions[key] = chain;
            }

            CloseLiveVersionIfAny(chain, commitVersion);
            StoredPayload snapshot = payload.CloneSnapshot();
            chain.Add(new VersionedRecordEntry(key, snapshot, commitVersion, VersionStamp.Infinity, txId));

            foreach (ISecondaryIndex<string> index in _secondaryIndexes.Values)
            {
                index.OnPut(key, snapshot);
            }
        }

        private void ApplyDelete(StorageKey key, VersionStamp commitVersion)
        {
            if (_versions.TryGetValue(key, out List<VersionedRecordEntry> chain))
            {
                CloseLiveVersionIfAny(chain, commitVersion);
            }

            foreach (ISecondaryIndex<string> index in _secondaryIndexes.Values)
            {
                index.OnDelete(key);
            }
        }

        private static void CloseLiveVersionIfAny(List<VersionedRecordEntry> chain, VersionStamp deletedVersion)
        {
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                if (chain[i].IsLive)
                {
                    chain[i] = chain[i] with { DeletedVersion = deletedVersion };
                    break;
                }
            }
        }

        private static IConflictDetector ResolveConflictDetector(IsolationLevelMode mode) => mode switch
        {
            IsolationLevelMode.ReadCommitted => new SnapshotConflictDetector(),
            IsolationLevelMode.SnapshotIsolation => new SnapshotConflictDetector(),
            IsolationLevelMode.Serializable => new SerializableConflictDetector(),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        /// <summary>
        /// Reconstructs a clean engine instance solely by replaying committed records from a WAL store
        /// after verifying every record's checksum.
        /// </summary>
        public static MvccStorageEngine RecoverFromWal(
            IWalStore walStore,
            IEnumerable<ISecondaryIndex<string>> secondaryIndexes = null,
            IStorageObserver<StorageTelemetryEvent> observer = null)
        {
            if (walStore == null)
            {
                throw new ArgumentNullException(nameof(walStore));
            }

            if (!walStore.VerifyIntegrity(out long corruptedSeq))
            {
                throw new StorageEngineException(
                    StorageErrorCode.WalCorruption,
                    $"WAL integrity verification failed at sequence #{corruptedSeq}.");
            }

            var recovered = new MvccStorageEngine(new InMemoryWalStore(), observer);
            if (secondaryIndexes != null)
            {
                foreach (ISecondaryIndex<string> idx in secondaryIndexes)
                {
                    recovered.RegisterSecondaryIndex(idx);
                }
            }

            var stagedMutations = new Dictionary<long, List<WalLogEntry>>();
            long maxTxId = 0;

            foreach (WalLogEntry entry in walStore.ReadAll())
            {
                maxTxId = Math.Max(maxTxId, entry.TransactionId);

                switch (entry.Operation)
                {
                    case WalOperationKind.BeginTx:
                        stagedMutations[entry.TransactionId] = new List<WalLogEntry>();
                        break;

                    case WalOperationKind.Put:
                    case WalOperationKind.Delete:
                        if (!stagedMutations.TryGetValue(entry.TransactionId, out List<WalLogEntry> ops))
                        {
                            ops = new List<WalLogEntry>();
                            stagedMutations[entry.TransactionId] = ops;
                        }

                        ops.Add(entry);
                        break;

                    case WalOperationKind.CommitTx:
                        if (stagedMutations.TryGetValue(entry.TransactionId, out List<WalLogEntry> committedOps))
                        {
                            var commitStamp = new VersionStamp(entry.CommitVersion);
                            foreach (WalLogEntry op in committedOps)
                            {
                                var key = StorageKey.Parse(op.KeyText);
                                if (op.Operation == WalOperationKind.Put)
                                {
                                    StoredPayload payload = StoredPayload.Deserialize(op.SerializedPayload);
                                    recovered.ApplyPut(key, payload, commitStamp, op.TransactionId);
                                }
                                else if (op.Operation == WalOperationKind.Delete)
                                {
                                    recovered.ApplyDelete(key, commitStamp);
                                }
                            }

                            if (commitStamp > recovered._currentVersion)
                            {
                                recovered._currentVersion = commitStamp;
                            }

                            recovered._committedTransactionCount++;
                            stagedMutations.Remove(entry.TransactionId);
                        }

                        break;

                    case WalOperationKind.AbortTx:
                        stagedMutations.Remove(entry.TransactionId);
                        break;
                }
            }

            recovered._nextTxId = maxTxId + 1;
            recovered.EmitTelemetry(
                "WAL_RECOVERY",
                0,
                $"Recovered {recovered._committedTransactionCount} committed txns up to {recovered._currentVersion}");
            return recovered;
        }

        /// <summary>
        /// Prunes obsolete superseded MVCC versions safely below the oldest active reader watermark.
        /// </summary>
        public int RunCompaction(ICompactionPolicy policy)
        {
            if (policy == null)
            {
                throw new ArgumentNullException(nameof(policy));
            }

            VersionStamp watermark = _activeTransactions.Count > 0
                ? _activeTransactions.Values.Min(t => t.ReadVersion)
                : _currentVersion;

            int removedCount = 0;
            var emptyKeys = new List<StorageKey>();

            foreach (KeyValuePair<StorageKey, List<VersionedRecordEntry>> kv in _versions)
            {
                int before = kv.Value.Count;
                IReadOnlyList<VersionedRecordEntry> pruned = policy.PruneChain(kv.Value, watermark);
                removedCount += before - pruned.Count;

                if (pruned.Count == 0)
                {
                    emptyKeys.Add(kv.Key);
                }
                else
                {
                    kv.Value.Clear();
                    kv.Value.AddRange(pruned);
                }
            }

            foreach (StorageKey empty in emptyKeys)
            {
                _versions.Remove(empty);
            }

            EmitTelemetry("COMPACTION", 0, $"Policy='{policy.PolicyName}', Watermark={watermark}, PrunedNodes={removedCount}");
            return removedCount;
        }

        /// <summary>
        /// Streams matching keys and payloads in sorted order using an iterator block (yield return).
        /// </summary>
        public IEnumerable<KeyValuePair<StorageKey, StoredPayload>> ScanPrefix(
            string namespaceName,
            string idPrefix = "",
            VersionStamp? asOfVersion = null)
        {
            VersionStamp targetVersion = asOfVersion ?? _currentVersion;

            foreach (StorageKey key in _versions.Keys.Where(k => k.MatchesPrefix(namespaceName, idPrefix)).OrderBy(k => k))
            {
                if (TryReadCommittedAt(key, targetVersion, out StoredPayload payload))
                {
                    yield return new KeyValuePair<StorageKey, StoredPayload>(key, payload);
                }
            }
        }

        /// <summary>
        /// Streams the retained MVCC version history for a specific key in chronological order.
        /// </summary>
        public IEnumerable<VersionedRecordEntry> StreamVersionHistory(StorageKey key)
        {
            if (!_versions.TryGetValue(key, out List<VersionedRecordEntry> chain))
            {
                yield break;
            }

            foreach (VersionedRecordEntry entry in chain)
            {
                yield return entry;
            }
        }

        /// <summary>
        /// Demonstrates pattern matching over polymorphic payloads and version states.
        /// </summary>
        public static string ClassifyRecordHealth(VersionedRecordEntry entry) => entry switch
        {
            null => "Missing Entry",
            { IsLive: false } => $"Historical (superseded at {entry.DeletedVersion})",
            { Payload: CounterPayload c } when c.Value == c.MinBound || c.Value == c.MaxBound =>
                $"Live Counter at Boundary ({c.Value})",
            { Payload: CounterPayload c } => $"Live Counter ({c.Value})",
            { Payload: DocumentPayload d } when d.Attributes.Count == 0 =>
                $"Live Empty Document [{d.SchemaType}]",
            { Payload: DocumentPayload d } => $"Live Document [{d.SchemaType}, {d.Attributes.Count} attrs]",
            { Payload: BlobPayload b } when b.ByteLength > 1024 => $"Live Large Blob ({b.ByteLength}B)",
            { Payload: BlobPayload b } => $"Live Small Blob ({b.ByteLength}B)",
            _ => "Unknown Record"
        };

        public EngineDiagnosticsReport BuildDiagnosticsReport()
        {
            var liveEntries = this.ToList();

            List<NamespaceSummary> namespaces = _versions
                .GroupBy(kv => kv.Key.Namespace, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g =>
                {
                    int totalNodes = g.Sum(kv => kv.Value.Count);
                    List<VersionedRecordEntry> liveInNs = g
                        .SelectMany(kv => kv.Value)
                        .Where(v => v.IsLive)
                        .ToList();

                    return new NamespaceSummary(
                        g.Key,
                        liveInNs.Count,
                        totalNodes,
                        liveInNs.Sum(v => v.Payload.EstimatedBytes));
                })
                .ToList();

            return new EngineDiagnosticsReport(
                _currentVersion,
                _activeTransactions.Count,
                _versions.Count,
                liveEntries.Count,
                _versions.Values.Sum(c => c.Count),
                _committedTransactionCount,
                _conflictAbortCount,
                _walStore.Count,
                namespaces);
        }

        public IEnumerator<KeyValuePair<StorageKey, StoredPayload>> GetEnumerator()
        {
            foreach (StorageKey key in _versions.Keys.OrderBy(k => k))
            {
                if (TryReadCommittedAt(key, _currentVersion, out StoredPayload payload))
                {
                    yield return new KeyValuePair<StorageKey, StoredPayload>(key, payload);
                }
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private void EmitTelemetry(string category, long txId, string details)
        {
            _observer?.OnEvent(new StorageTelemetryEvent(DateTime.UtcNow, category, txId, details));
        }
    }

    #endregion

    #region Solution Runner & Verification Suite

    public static class Day20261212Part2Solution
    {
        public static void Run()
        {
            Console.WriteLine("======================================================================");
            Console.WriteLine(" Daily Practice Problem: 2026-12-12 (Part 2) - MVCC Storage Engine");
            Console.WriteLine("======================================================================");

            // Contravariant observer: IStorageObserver<object> assigned to IStorageObserver<StorageTelemetryEvent>.
            var telemetrySink = new InMemoryStorageTelemetrySink();
            IStorageObserver<StorageTelemetryEvent> observer = telemetrySink;

            var wal = new InMemoryWalStore();
            var engine = new MvccStorageEngine(wal, observer);

            var tierIndex = new AttributeSecondaryIndex("idx_tier", "tier");
            engine.RegisterSecondaryIndex(tierIndex);

            int commitEvents = 0;
            int conflictEvents = 0;
            engine.TransactionCommitted += (_, e) =>
            {
                commitEvents++;
                Console.WriteLine($"  [Event] Tx#{e.TransactionId} committed at {e.CommitVersion} ({e.MutationCount} keys)");
            };
            engine.ConflictDetected += (_, e) =>
            {
                conflictEvents++;
                Console.WriteLine($"  [Event] Conflict [{e.ErrorCode}] Tx#{e.TransactionId} on {e.ConflictingKey}: {e.Reason}");
            };

            // 1. Seed initial polymorphic payloads (Document, Counter, Blob)
            Console.WriteLine("\n--- 1. Polymorphic Payloads, Indexers & Secondary Index ---");
            using (MvccTransaction seedTx = engine.BeginTransaction())
            {
                seedTx.Put("accounts/alice", new DocumentPayload("Account", new Dictionary<string, string>
                {
                    ["owner"] = "Alice Rahman",
                    ["tier"] = "gold",
                    ["region"] = "ap-south"
                }));
                seedTx.Put("accounts/bob", new DocumentPayload("Account", new Dictionary<string, string>
                {
                    ["owner"] = "Bob Karim",
                    ["tier"] = "silver",
                    ["region"] = "eu-west"
                }));
                seedTx.Put("accounts/carol", new DocumentPayload("Account", new Dictionary<string, string>
                {
                    ["owner"] = "Carol Sen",
                    ["tier"] = "gold",
                    ["region"] = "us-east"
                }));
                seedTx.Put("balances/alice", new CounterPayload(1000, minBound: 0, maxBound: 1_000_000));
                seedTx.Put("balances/bob", new CounterPayload(500, minBound: 0, maxBound: 1_000_000));
                seedTx.Put("avatars/alice", new BlobPayload("image/png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x01, 0x02 }));
                seedTx.Commit();
            }

            Console.WriteLine($"  Indexer engine[\"accounts/alice\"]: {engine["accounts/alice"].Summarize()}");
            Console.WriteLine("  Secondary index lookup idx_tier='gold': " +
                              string.Join(", ", engine.QuerySecondaryIndex("idx_tier", "gold")));

            // 2. Snapshot Isolation & Read-Your-Own-Writes & Automatic Rollback
            Console.WriteLine("\n--- 2. MVCC Snapshot Isolation & Automatic Dispose Rollback ---");
            using (MvccTransaction readerSnap = engine.BeginTransaction(IsolationLevelMode.SnapshotIsolation))
            {
                var snapBalBefore = (CounterPayload)readerSnap.GetRequired(StorageKey.Parse("balances/alice"));
                Console.WriteLine($"  readerSnap opened at {readerSnap.ReadVersion}: balances/alice = {snapBalBefore.Value}");

                using (MvccTransaction writerTx = engine.BeginTransaction(IsolationLevelMode.SnapshotIsolation))
                {
                    writerTx.Put("balances/alice", snapBalBefore.AddDelta(250));
                    // Read-your-own-writes inside writerTx before commit:
                    var uncommittedView = (CounterPayload)writerTx.GetRequired(StorageKey.Parse("balances/alice"));
                    Console.WriteLine($"  writerTx read-your-own-write (uncommitted): {uncommittedView.Value}");
                    writerTx.Commit();
                }

                // readerSnap MUST still see 1000 due to MVCC snapshot isolation!
                var snapBalAfter = (CounterPayload)readerSnap.GetRequired(StorageKey.Parse("balances/alice"));
                Console.WriteLine($"  readerSnap after writerTx commit still reads: {snapBalAfter.Value} (latest={((CounterPayload)engine["balances/alice"]).Value})");

                // Uncommitted transaction rolls back on Dispose().
                using (MvccTransaction abortedTx = engine.BeginTransaction())
                {
                    abortedTx.Put("balances/bob", new CounterPayload(9999));
                }
                Console.WriteLine($"  After uncommitted Dispose(), balances/bob remains: {((CounterPayload)engine["balances/bob"]).Value}");
            }

            // 3. Optimistic Concurrency Control: Write-Write & Serializable Read-Write Skew Conflicts
            Console.WriteLine("\n--- 3. OCC Conflict Detection (Write-Write & Serializable Skew) ---");
            using (MvccTransaction txA = engine.BeginTransaction(IsolationLevelMode.SnapshotIsolation))
            using (MvccTransaction txB = engine.BeginTransaction(IsolationLevelMode.SnapshotIsolation))
            {
                txA.Put("balances/bob", new CounterPayload(600, 0, 1_000_000));
                txB.Put("balances/bob", new CounterPayload(750, 0, 1_000_000));

                txA.Commit();
                try
                {
                    txB.Commit();
                }
                catch (StorageEngineException ex)
                {
                    Console.WriteLine($"  Caught expected WW conflict [{ex.ErrorCode}]: {ex.Message}");
                }
            }

            // Write-skew prevention under Serializable isolation:
            // txS1 reads alice, writes bob; txS2 reads bob, writes alice.
            using (MvccTransaction txS1 = engine.BeginTransaction(IsolationLevelMode.Serializable))
            using (MvccTransaction txS2 = engine.BeginTransaction(IsolationLevelMode.Serializable))
            {
                _ = txS1.GetRequired(StorageKey.Parse("balances/alice"));
                _ = txS2.GetRequired(StorageKey.Parse("balances/bob"));

                txS1.Put("balances/bob", new CounterPayload(650, 0, 1_000_000));
                txS2.Put("balances/alice", new CounterPayload(1300, 0, 1_000_000));

                txS1.Commit();
                try
                {
                    txS2.Commit();
                }
                catch (StorageEngineException ex)
                {
                    Console.WriteLine($"  Caught expected Serializable skew [{ex.ErrorCode}]: {ex.Message}");
                }
            }

            // 4. Delete, Prefix Iterator (yield return), Version History & Pattern Matching
            Console.WriteLine("\n--- 4. Delete, Prefix Scan, Version History & Pattern Matching ---");
            using (MvccTransaction delTx = engine.BeginTransaction())
            {
                delTx.Delete("accounts/carol");
                delTx.Commit();
            }

            Console.WriteLine("  Live 'accounts/' keys via yield return ScanPrefix:");
            foreach (KeyValuePair<StorageKey, StoredPayload> kv in engine.ScanPrefix("accounts"))
            {
                Console.WriteLine($"    {kv.Key} -> {kv.Value.Summarize()}");
            }

            Console.WriteLine("  Updated idx_tier='gold' (carol removed): " +
                              string.Join(", ", engine.QuerySecondaryIndex("idx_tier", "gold")));

            Console.WriteLine("  Version history for balances/alice:");
            foreach (VersionedRecordEntry node in engine.StreamVersionHistory(StorageKey.Parse("balances/alice")))
            {
                Console.WriteLine($"    [{node.CreatedVersion}, {node.DeletedVersion}) -> {MvccStorageEngine.ClassifyRecordHealth(node)}");
            }

            // 5. WAL Crash Recovery & Tamper Detection
            Console.WriteLine("\n--- 5. WAL Crash Recovery & Checksum Verification ---");
            var recoveredTierIndex = new AttributeSecondaryIndex("idx_tier", "tier");
            MvccStorageEngine recoveredEngine = MvccStorageEngine.RecoverFromWal(
                wal,
                new[] { recoveredTierIndex });

            Console.WriteLine($"  Recovered version={recoveredEngine.CurrentVersion}, live keys={recoveredEngine.Count()}");
            Console.WriteLine($"  Recovered balances/alice = {recoveredEngine["balances/alice"].Summarize()}");
            Console.WriteLine("  Recovered idx_tier='gold': " +
                              string.Join(", ", recoveredEngine.QuerySecondaryIndex("idx_tier", "gold")));

            // Verify tamper detection on a cloned/corrupted WAL.
            var corruptedWal = new InMemoryWalStore();
            corruptedWal.Append(1, WalOperationKind.BeginTx, string.Empty, string.Empty, 0);
            corruptedWal.Append(1, WalOperationKind.Put, "balances/alice", "CNT:999;0;1000", 1);
            corruptedWal.SimulateCorruptionAt(1, "CNT:999999;0;1000");
            try
            {
                MvccStorageEngine.RecoverFromWal(corruptedWal);
            }
            catch (StorageEngineException ex)
            {
                Console.WriteLine($"  Tampered WAL rejected [{ex.ErrorCode}]: {ex.Message}");
            }

            // 6. Compaction & Covariant Diagnostics Report
            Console.WriteLine("\n--- 6. MVCC Compaction & Covariant Diagnostics Report ---");
            int pruned = engine.RunCompaction(new WatermarkRetentionPolicy());
            Console.WriteLine($"  Watermark compaction pruned {pruned} superseded version node(s).");

            IStorageMetricsProvider<object> covariantMetrics = engine;
            var report = (EngineDiagnosticsReport)covariantMetrics.BuildDiagnosticsReport();
            Console.WriteLine(
                $"  Diagnostics: Version={report.CurrentVersion}, LiveKeys={report.LiveKeyCount}, " +
                $"TotalVersionNodes={report.TotalVersionNodes}, CommittedTx={report.CommittedTransactionCount}, " +
                $"ConflictAborts={report.ConflictAbortCount}, WalEntries={report.WalEntryCount}");

            foreach (NamespaceSummary ns in report.NamespaceBreakdown)
            {
                Console.WriteLine($"    ns={ns.Namespace,-10} live={ns.LiveKeyCount}, versions={ns.TotalVersionCount}, bytes={ns.TotalLiveBytes}");
            }

            Console.WriteLine($"  Events observed: commits={commitEvents}, conflicts={conflictEvents}, telemetry={telemetrySink.Logs.Count}");
            Console.WriteLine("\n======================================================================");
        }
    }

    #endregion
}
