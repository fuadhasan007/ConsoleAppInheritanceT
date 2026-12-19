using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-19
    /// Topic: Distributed Consistent-Hash Cluster, Virtual-Node Partition Router &amp; Quorum Replication Engine
    ///        (Modular RingToken &amp; VectorClock Value Types with Operator Overloading, Polymorphic Node &amp;
    ///         Placement Hierarchies, Strict vs Sloppy Quorum with Hinted Handoff, Read Repair,
    ///         Generic Variance, Custom Indexers, yield return Rebalance Diff Iterators &amp; LINQ Diagnostics)
    ///
    /// Problem Statement:
    /// Design and implement an in-memory Distributed Consistent-Hash Storage Cluster &amp; Quorum Engine:
    /// 1. Define domain enums ('ClusterNodeState', 'NodeRoleTier', 'ClockComparison',
    ///    'QuorumConsistencyLevel', 'ClusterErrorCode'), immutable value objects ('RingToken' with
    ///    64-bit modular clockwise distance and comparison/arithmetic operators; 'VectorClock' with
    ///    causal increment, merge '+' operator, and partial-order comparisons), immutable records
    ///    ('VirtualNodeSlot', 'VersionedReplicaValue', 'ReplicaReadOutcome', 'ClusterReadResult',
    ///    'ClusterWriteResult', 'TokenRangeMigration', 'ClusterTopologyEvent', 'NodeLoadSummary',
    ///    'ClusterDiagnosticsReport'), 'ClusterTelemetryEventArgs', and 'ClusterTopologyException'.
    /// 2. Define focused interfaces demonstrating SRP, Strategy, and generic variance:
    ///    - 'IRingHasher': Deterministic 64-bit token hashing ('Fnv1a64RingHasher', 'XorShiftRingHasher').
    ///    - 'IConflictResolver&lt;TValue&gt;': Sibling reconciliation ('LastWriteWinsStringResolver',
    ///      'MultiValueSiblingResolver').
    ///    - 'IReplicationObserver&lt;in TEvent&gt;': Contravariant topology/replication event sink.
    ///    - 'IClusterDiagnosticsProvider&lt;out TReport&gt;': Covariant cluster health diagnostics provider.
    ///    - 'IHintedHandoffStore': Durable/in-memory hint buffer for temporarily unreachable replicas.
    /// 3. Build OOP inheritance hierarchies:
    ///    - 'ClusterNode' (abstract) -&gt; 'StorageNode', 'ReadReplicaNode', 'WitnessArbiterNode' (sealed),
    ///      each governing primary/replica eligibility, virtual-node scaling, and state transitions.
    ///    - 'ReplicaPlacementStrategy' (abstract) -&gt; 'SimpleRingPlacementStrategy',
    ///      'RackAwarePlacementStrategy' (fault-zone isolation across availability zones).
    ///    - 'QuorumPolicy' (abstract) -&gt; 'StrictQuorumPolicy', 'SloppyQuorumWithHintedHandoffPolicy'.
    /// 4. Implement 'ConsistentHashCluster' (IEnumerable&lt;ClusterNode&gt;,
    ///    IClusterDiagnosticsProvider&lt;ClusterDiagnosticsReport&gt;):
    ///    - Expose custom indexers ('this[string nodeId]', 'this[RingToken token]').
    ///    - Route keys via binary search on sorted virtual-node slots, execute quorum writes/reads,
    ///      detect concurrent VectorClock siblings, perform Read Repair on stale replicas, buffer and
    ///      replay Hinted Handoffs on node recovery, emit domain events, plan rebalance diffs with
    ///      'yield return', and compute LINQ-powered skew &amp; health diagnostics.
    /// </summary>

    #region Supporting Enums, Value Objects, Records, EventArgs & Exceptions

    /// <summary>
    /// Lifecycle and gossip health state of a physical node inside the cluster.
    /// </summary>
    public enum ClusterNodeState
    {
        Joining,
        Healthy,
        Suspect,
        Down,
        Draining,
        Decommissioned
    }

    /// <summary>
    /// Functional tier of a cluster node determining partition placement eligibility.
    /// </summary>
    public enum NodeRoleTier
    {
        PrimaryStorage,
        ReadReplica,
        WitnessArbiter
    }

    /// <summary>
    /// Partial-order causal relationship between two vector clocks.
    /// </summary>
    public enum ClockComparison
    {
        Equal,
        Before,
        After,
        Concurrent
    }

    /// <summary>
    /// Tunable consistency level requested for quorum operations.
    /// </summary>
    public enum QuorumConsistencyLevel
    {
        One,
        LocalQuorum,
        MajorityQuorum,
        All
    }

    /// <summary>
    /// Categorized error codes thrown by cluster topology and quorum operations.
    /// </summary>
    public enum ClusterErrorCode
    {
        InvalidNodeId,
        DuplicateNodeId,
        NodeNotFound,
        InvalidZone,
        InvalidReplicationFactor,
        InsufficientHealthyNodes,
        QuorumNotMet,
        InvalidRingToken,
        InvalidNodeTransition,
        InvalidWeight
    }

    /// <summary>
    /// Immutable 64-bit position on the consistent-hash ring supporting modular clockwise arithmetic.
    /// </summary>
    public readonly struct RingToken : IEquatable<RingToken>, IComparable<RingToken>
    {
        public const double RingSpaceSize = 18446744073709551616.0; // 2^64

        public RingToken(ulong value)
        {
            Value = value;
        }

        public ulong Value { get; }

        /// <summary>
        /// Computes the clockwise modular distance from this token to <paramref name="target"/>.
        /// </summary>
        public ulong ClockwiseDistanceTo(RingToken target) => unchecked(target.Value - Value);

        /// <summary>
        /// Converts a modular clockwise distance into a percentage of the full 64-bit ring.
        /// </summary>
        public static double ToRingPercentage(ulong span) => (span / RingSpaceSize) * 100.0;

        public int CompareTo(RingToken other) => Value.CompareTo(other.Value);

        public bool Equals(RingToken other) => Value == other.Value;

        public override bool Equals(object obj) => obj is RingToken other && Equals(other);

        public override int GetHashCode() => Value.GetHashCode();

        public override string ToString() => $"0x{Value:X16}";

        public static RingToken operator +(RingToken token, ulong offset) =>
            new RingToken(unchecked(token.Value + offset));

        public static RingToken operator -(RingToken token, ulong offset) =>
            new RingToken(unchecked(token.Value - offset));

        public static ulong operator -(RingToken target, RingToken origin) =>
            unchecked(target.Value - origin.Value);

        public static bool operator ==(RingToken left, RingToken right) => left.Equals(right);

        public static bool operator !=(RingToken left, RingToken right) => !left.Equals(right);

        public static bool operator <(RingToken left, RingToken right) => left.Value < right.Value;

        public static bool operator >(RingToken left, RingToken right) => left.Value > right.Value;

        public static bool operator <=(RingToken left, RingToken right) => left.Value <= right.Value;

        public static bool operator >=(RingToken left, RingToken right) => left.Value >= right.Value;
    }

    /// <summary>
    /// Immutable causal version vector mapping node identifiers to monotonic logical counters.
    /// </summary>
    public sealed class VectorClock : IEquatable<VectorClock>
    {
        private readonly Dictionary<string, long> _counters;

        public static VectorClock Empty { get; } = new VectorClock(new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase));

        public VectorClock(IEnumerable<KeyValuePair<string, long>> entries)
        {
            _counters = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (entries != null)
            {
                foreach (KeyValuePair<string, long> kv in entries)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value < 0)
                    {
                        throw new ClusterTopologyException(
                            ClusterErrorCode.InvalidNodeId,
                            "VectorClock entries require non-empty node IDs and non-negative counters.");
                    }

                    if (kv.Value > 0)
                    {
                        _counters[kv.Key.Trim()] = kv.Value;
                    }
                }
            }
        }

        public IReadOnlyDictionary<string, long> Counters => _counters;

        public long this[string nodeId] =>
            nodeId != null && _counters.TryGetValue(nodeId, out long value) ? value : 0L;

        /// <summary>
        /// Returns a new VectorClock with <paramref name="nodeId"/>'s counter incremented by one.
        /// </summary>
        public VectorClock Increment(string nodeId)
        {
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidNodeId, "Actor node ID cannot be empty.");
            }

            var next = new Dictionary<string, long>(_counters, StringComparer.OrdinalIgnoreCase);
            string normalized = nodeId.Trim();
            next[normalized] = (next.TryGetValue(normalized, out long current) ? current : 0L) + 1L;
            return new VectorClock(next);
        }

        /// <summary>
        /// Returns the elementwise maximum merge of this clock and <paramref name="other"/>.
        /// </summary>
        public VectorClock Merge(VectorClock other)
        {
            if (other == null)
            {
                return this;
            }

            var merged = new Dictionary<string, long>(_counters, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, long> kv in other._counters)
            {
                if (!merged.TryGetValue(kv.Key, out long existing) || kv.Value > existing)
                {
                    merged[kv.Key] = kv.Value;
                }
            }

            return new VectorClock(merged);
        }

        /// <summary>
        /// Determines the causal partial-order relationship between this clock and <paramref name="other"/>.
        /// </summary>
        public ClockComparison CompareCausal(VectorClock other)
        {
            if (other == null)
            {
                return _counters.Count == 0 ? ClockComparison.Equal : ClockComparison.After;
            }

            bool thisHasGreater = false;
            bool otherHasGreater = false;

            var allKeys = new HashSet<string>(_counters.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (string key in other._counters.Keys)
            {
                allKeys.Add(key);
            }

            foreach (string key in allKeys)
            {
                long a = this[key];
                long b = other[key];
                if (a > b)
                {
                    thisHasGreater = true;
                }
                else if (b > a)
                {
                    otherHasGreater = true;
                }

                if (thisHasGreater && otherHasGreater)
                {
                    return ClockComparison.Concurrent;
                }
            }

            if (!thisHasGreater && !otherHasGreater)
            {
                return ClockComparison.Equal;
            }

            return thisHasGreater ? ClockComparison.After : ClockComparison.Before;
        }

        public bool Equals(VectorClock other) => CompareCausal(other) == ClockComparison.Equal;

        public override bool Equals(object obj) => obj is VectorClock other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                foreach (KeyValuePair<string, long> kv in _counters.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    hash = (hash * 31) + StringComparer.OrdinalIgnoreCase.GetHashCode(kv.Key);
                    hash = (hash * 31) + kv.Value.GetHashCode();
                }

                return hash;
            }
        }

        public override string ToString()
        {
            if (_counters.Count == 0)
            {
                return "{}";
            }

            return "{" + string.Join(", ",
                _counters.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                         .Select(k => $"{k.Key}:{k.Value}")) + "}";
        }

        public static VectorClock operator +(VectorClock left, VectorClock right) =>
            (left ?? Empty).Merge(right ?? Empty);

        public static bool operator <(VectorClock left, VectorClock right) =>
            (left ?? Empty).CompareCausal(right ?? Empty) == ClockComparison.Before;

        public static bool operator >(VectorClock left, VectorClock right) =>
            (left ?? Empty).CompareCausal(right ?? Empty) == ClockComparison.After;

        public static bool operator ==(VectorClock left, VectorClock right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null) return false;
            return left.Equals(right);
        }

        public static bool operator !=(VectorClock left, VectorClock right) => !(left == right);
    }

    /// <summary>
    /// Represents one virtual-node slot placed on the consistent-hash ring.
    /// </summary>
    public sealed record VirtualNodeSlot(
        RingToken Token,
        string NodeId,
        int VNodeIndex,
        string FaultZone,
        NodeRoleTier Tier) : IComparable<VirtualNodeSlot>
    {
        public int CompareTo(VirtualNodeSlot other)
        {
            if (other is null) return 1;
            int tokenCmp = Token.CompareTo(other.Token);
            if (tokenCmp != 0) return tokenCmp;
            int idCmp = string.Compare(NodeId, other.NodeId, StringComparison.OrdinalIgnoreCase);
            return idCmp != 0 ? idCmp : VNodeIndex.CompareTo(other.VNodeIndex);
        }
    }

    /// <summary>
    /// Versioned replica payload stored on a physical node.
    /// </summary>
    public sealed record VersionedReplicaValue(
        string Key,
        string Value,
        VectorClock Clock,
        DateTime TimestampUtc,
        string OriginNodeId,
        bool IsTombstone = false);

    /// <summary>
    /// Per-replica diagnostic outcome captured during a quorum read.
    /// </summary>
    public sealed record ReplicaReadOutcome(
        string NodeId,
        string FaultZone,
        bool Reachable,
        VersionedReplicaValue StoredValue,
        string Note);

    /// <summary>
    /// Outcome of a quorum read including resolved values, conflict flags, and read-repair telemetry.
    /// </summary>
    public sealed record ClusterReadResult(
        string Key,
        bool Found,
        IReadOnlyList<string> ResolvedValues,
        VectorClock MergedClock,
        bool HadConflicts,
        bool ReadRepairPerformed,
        int RespondedReplicas,
        int RequiredReplicas,
        IReadOnlyList<ReplicaReadOutcome> ReplicaTrace);

    /// <summary>
    /// Outcome of a quorum write including target replicas and hinted-handoff fallbacks.
    /// </summary>
    public sealed record ClusterWriteResult(
        string Key,
        VectorClock ResultingClock,
        IReadOnlyList<string> WrittenNodes,
        IReadOnlyList<string> HintedNodes,
        int RequiredReplicas,
        bool QuorumSatisfied);

    /// <summary>
    /// Represents a token-range ownership transfer emitted during rebalance planning.
    /// </summary>
    public sealed record TokenRangeMigration(
        RingToken RangeStart,
        RingToken RangeEnd,
        string FromNodeId,
        string ToNodeId,
        double RingFractionPercent);

    /// <summary>
    /// Immutable audit event streamed to contravariant <see cref="IReplicationObserver{TEvent}"/> sinks.
    /// </summary>
    public sealed record ClusterTopologyEvent(
        DateTime TimestampUtc,
        string Category,
        string NodeId,
        string Details);

    /// <summary>
    /// Event arguments raised by <see cref="ConsistentHashCluster"/> domain events.
    /// </summary>
    public sealed class ClusterTelemetryEventArgs : EventArgs
    {
        public ClusterTelemetryEventArgs(
            string category,
            string nodeId,
            string key,
            string details,
            DateTime timestampUtc)
        {
            Category = category;
            NodeId = nodeId;
            Key = key;
            Details = details;
            TimestampUtc = timestampUtc;
        }

        public string Category { get; }
        public string NodeId { get; }
        public string Key { get; }
        public string Details { get; }
        public DateTime TimestampUtc { get; }
    }

    /// <summary>
    /// Per-node ownership and storage summary included in diagnostics reports.
    /// </summary>
    public sealed record NodeLoadSummary(
        string NodeId,
        string FaultZone,
        NodeRoleTier Tier,
        ClusterNodeState State,
        int VirtualNodeCount,
        double RingSharePercent,
        int StoredKeyCount,
        int PendingHints);

    /// <summary>
    /// Aggregated LINQ diagnostics snapshot summarizing cluster health and ring skew.
    /// </summary>
    public sealed record ClusterDiagnosticsReport(
        DateTime GeneratedAtUtc,
        int TotalNodes,
        int HealthyNodes,
        int SuspectOrDownNodes,
        int TotalVirtualNodes,
        int DistinctKeys,
        double RingShareStdDevPercent,
        string HealthClassification,
        IReadOnlyList<NodeLoadSummary> NodeSummaries);

    /// <summary>
    /// Domain exception thrown when cluster invariants or quorum constraints are violated.
    /// </summary>
    public sealed class ClusterTopologyException : Exception
    {
        public ClusterTopologyException(ClusterErrorCode errorCode, string message)
            : base(message)
        {
            ErrorCode = errorCode;
        }

        public ClusterErrorCode ErrorCode { get; }
    }

    #endregion

    #region Interfaces & Generic Variance Contracts

    /// <summary>
    /// Strategy for deterministically mapping keys and virtual nodes onto the 64-bit token ring.
    /// </summary>
    public interface IRingHasher
    {
        string Name { get; }
        RingToken HashKey(string key);
        RingToken HashVirtualNode(string nodeId, int vnodeIndex);
    }

    /// <summary>
    /// Strategy for reconciling concurrent vector-clock sibling values discovered during reads.
    /// </summary>
    public interface IConflictResolver<TValue>
    {
        string StrategyName { get; }
        IReadOnlyList<TValue> Resolve(IReadOnlyList<VersionedReplicaValue> siblings, out bool hadConflict);
    }

    /// <summary>
    /// Contravariant observer receiving cluster topology and replication telemetry events.
    /// </summary>
    public interface IReplicationObserver<in TEvent>
    {
        void OnClusterEvent(TEvent clusterEvent);
    }

    /// <summary>
    /// Covariant diagnostics provider exposing cluster health reports.
    /// </summary>
    public interface IClusterDiagnosticsProvider<out TReport>
    {
        TReport BuildDiagnosticsReport(DateTime utcNow);
    }

    /// <summary>
    /// Buffer storing undelivered replica writes destined for temporarily unreachable nodes.
    /// </summary>
    public interface IHintedHandoffStore
    {
        void EnqueueHint(string targetNodeId, VersionedReplicaValue value);
        IReadOnlyList<VersionedReplicaValue> DrainHints(string targetNodeId);
        int GetPendingCount(string targetNodeId);
    }

    /// <summary>
    /// FNV-1a 64-bit hash paired with a SplitMix64 avalanche finalizer for uniform ring dispersion.
    /// </summary>
    public sealed class Fnv1a64RingHasher : IRingHasher
    {
        public string Name => "FNV1a-64+SplitMix64";

        public RingToken HashKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidRingToken, "Partition key cannot be empty.");
            }

            return new RingToken(ComputeMixedFnv1a64(key));
        }

        public RingToken HashVirtualNode(string nodeId, int vnodeIndex)
        {
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidNodeId, "Node ID cannot be empty.");
            }

            return new RingToken(ComputeMixedFnv1a64($"{nodeId.Trim()}#vnode:{vnodeIndex}"));
        }

        private static ulong ComputeMixedFnv1a64(string text)
        {
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;

            byte[] bytes = Encoding.UTF8.GetBytes(text);
            ulong hash = fnvOffset;

            unchecked
            {
                for (int i = 0; i < bytes.Length; i++)
                {
                    hash ^= bytes[i];
                    hash *= fnvPrime;
                }

                // SplitMix64 finalizer guarantees high avalanche even for sequential vnode indices.
                hash += 0x9E3779B97F4A7C15UL;
                hash = (hash ^ (hash >> 30)) * 0xBF58476D1CE4E5B9UL;
                hash = (hash ^ (hash >> 27)) * 0x94D049BB133111EBUL;
                hash ^= hash >> 31;
            }

            return hash;
        }
    }

    /// <summary>
    /// Alternative deterministic 64-bit hasher useful for strategy swapping and distribution comparison.
    /// </summary>
    public sealed class XorShiftRingHasher : IRingHasher
    {
        public string Name => "XorShift64";

        public RingToken HashKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidRingToken, "Partition key cannot be empty.");
            }

            return new RingToken(MixString(key));
        }

        public RingToken HashVirtualNode(string nodeId, int vnodeIndex)
        {
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidNodeId, "Node ID cannot be empty.");
            }

            return new RingToken(MixString($"{nodeId.Trim()}::{vnodeIndex}"));
        }

        private static ulong MixString(string text)
        {
            ulong state = 0x243F6A8885A308D3UL;
            unchecked
            {
                foreach (char ch in text)
                {
                    state ^= ch;
                    state ^= state << 13;
                    state ^= state >> 7;
                    state ^= state << 17;
                    state *= 0x9E3779B97F4A7C15UL;
                }
            }

            return state;
        }
    }

    /// <summary>
    /// Resolves concurrent sibling versions by choosing the latest UTC timestamp (with OriginNodeId tie-break).
    /// </summary>
    public sealed class LastWriteWinsStringResolver : IConflictResolver<string>
    {
        public string StrategyName => "LastWriteWins";

        public IReadOnlyList<string> Resolve(IReadOnlyList<VersionedReplicaValue> siblings, out bool hadConflict)
        {
            if (siblings == null || siblings.Count == 0)
            {
                hadConflict = false;
                return Array.Empty<string>();
            }

            hadConflict = siblings.Count > 1;
            VersionedReplicaValue winner = siblings
                .OrderByDescending(s => s.TimestampUtc)
                .ThenByDescending(s => s.OriginNodeId, StringComparer.OrdinalIgnoreCase)
                .First();

            return winner.IsTombstone ? Array.Empty<string>() : new[] { winner.Value };
        }
    }

    /// <summary>
    /// Preserves all concurrent sibling values (Dynamo-style) so client applications can perform semantic merges.
    /// </summary>
    public sealed class MultiValueSiblingResolver : IConflictResolver<string>
    {
        public string StrategyName => "MultiValueSiblings";

        public IReadOnlyList<string> Resolve(IReadOnlyList<VersionedReplicaValue> siblings, out bool hadConflict)
        {
            if (siblings == null || siblings.Count == 0)
            {
                hadConflict = false;
                return Array.Empty<string>();
            }

            hadConflict = siblings.Count > 1;
            return siblings
                .Where(s => !s.IsTombstone)
                .OrderBy(s => s.OriginNodeId, StringComparer.OrdinalIgnoreCase)
                .Select(s => s.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
    }

    /// <summary>
    /// In-memory audit sink capturing cluster topology events via contravariant observer binding.
    /// </summary>
    public sealed class InMemoryReplicationAuditSink : IReplicationObserver<ClusterTopologyEvent>
    {
        private readonly List<ClusterTopologyEvent> _events = new List<ClusterTopologyEvent>();

        public IReadOnlyList<ClusterTopologyEvent> Events => _events;

        public void OnClusterEvent(ClusterTopologyEvent clusterEvent)
        {
            if (clusterEvent != null)
            {
                _events.Add(clusterEvent);
            }
        }
    }

    /// <summary>
    /// Thread-safe-ready in-memory queue storing pending hinted handoffs keyed by destination node ID.
    /// </summary>
    public sealed class InMemoryHintedHandoffStore : IHintedHandoffStore
    {
        private readonly Dictionary<string, List<VersionedReplicaValue>> _hintsByNode =
            new Dictionary<string, List<VersionedReplicaValue>>(StringComparer.OrdinalIgnoreCase);

        public void EnqueueHint(string targetNodeId, VersionedReplicaValue value)
        {
            if (string.IsNullOrWhiteSpace(targetNodeId) || value == null)
            {
                return;
            }

            string normalized = targetNodeId.Trim();
            if (!_hintsByNode.TryGetValue(normalized, out List<VersionedReplicaValue> list))
            {
                list = new List<VersionedReplicaValue>();
                _hintsByNode[normalized] = list;
            }

            list.Add(value);
        }

        public IReadOnlyList<VersionedReplicaValue> DrainHints(string targetNodeId)
        {
            if (string.IsNullOrWhiteSpace(targetNodeId))
            {
                return Array.Empty<VersionedReplicaValue>();
            }

            string normalized = targetNodeId.Trim();
            if (!_hintsByNode.TryGetValue(normalized, out List<VersionedReplicaValue> list))
            {
                return Array.Empty<VersionedReplicaValue>();
            }

            _hintsByNode.Remove(normalized);
            return list;
        }

        public int GetPendingCount(string targetNodeId)
        {
            if (string.IsNullOrWhiteSpace(targetNodeId))
            {
                return 0;
            }

            return _hintsByNode.TryGetValue(targetNodeId.Trim(), out List<VersionedReplicaValue> list)
                ? list.Count
                : 0;
        }
    }

    #endregion

    #region ClusterNode, ReplicaPlacementStrategy & QuorumPolicy Hierarchies

    /// <summary>
    /// Abstract base class representing a physical node participating in the consistent-hash cluster.
    /// </summary>
    public abstract class ClusterNode : IComparable<ClusterNode>
    {
        private readonly Dictionary<string, VersionedReplicaValue> _localStore =
            new Dictionary<string, VersionedReplicaValue>(StringComparer.Ordinal);

        protected ClusterNode(string nodeId, string faultZone, double baseWeight)
        {
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidNodeId, "Node ID cannot be empty.");
            }

            if (string.IsNullOrWhiteSpace(faultZone))
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidZone, "Fault zone cannot be empty.");
            }

            if (baseWeight < 0.0 || double.IsNaN(baseWeight) || double.IsInfinity(baseWeight))
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidWeight, "Node weight must be finite and non-negative.");
            }

            NodeId = nodeId.Trim();
            FaultZone = faultZone.Trim();
            BaseWeight = baseWeight;
            State = ClusterNodeState.Healthy;
        }

        public string NodeId { get; }
        public string FaultZone { get; }
        public double BaseWeight { get; }
        public ClusterNodeState State { get; private set; }

        public abstract NodeRoleTier Tier { get; }
        public abstract bool CanHostPrimary { get; }
        public abstract bool CanHostReplica { get; }

        public bool IsReachableForTraffic => State == ClusterNodeState.Healthy || State == ClusterNodeState.Joining;

        public int StoredKeyCount => _localStore.Count;

        public IReadOnlyDictionary<string, VersionedReplicaValue> LocalStore => _localStore;

        /// <summary>
        /// Computes how many virtual-node slots this node projects onto the token ring.
        /// </summary>
        public abstract int ComputeVirtualNodeCount(int baseVNodesPerUnitWeight);

        public abstract string DescribeCapabilities();

        /// <summary>
        /// Transitions the node state using an explicit state-machine guard.
        /// </summary>
        internal void TransitionTo(ClusterNodeState nextState)
        {
            if (State == nextState)
            {
                return;
            }

            bool allowed = (State, nextState) switch
            {
                (ClusterNodeState.Joining, ClusterNodeState.Healthy) => true,
                (ClusterNodeState.Joining, ClusterNodeState.Suspect) => true,
                (ClusterNodeState.Joining, ClusterNodeState.Down) => true,
                (ClusterNodeState.Healthy, ClusterNodeState.Suspect) => true,
                (ClusterNodeState.Healthy, ClusterNodeState.Down) => true,
                (ClusterNodeState.Healthy, ClusterNodeState.Draining) => true,
                (ClusterNodeState.Suspect, ClusterNodeState.Healthy) => true,
                (ClusterNodeState.Suspect, ClusterNodeState.Down) => true,
                (ClusterNodeState.Down, ClusterNodeState.Healthy) => true,
                (ClusterNodeState.Down, ClusterNodeState.Decommissioned) => true,
                (ClusterNodeState.Draining, ClusterNodeState.Decommissioned) => true,
                (ClusterNodeState.Draining, ClusterNodeState.Healthy) => true,
                _ => false
            };

            if (!allowed)
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.InvalidNodeTransition,
                    $"Illegal state transition for node '{NodeId}': {State} -> {nextState}.");
            }

            State = nextState;
        }

        /// <summary>
        /// Applies a versioned replica write locally, preserving causal dominance (never overwrites newer clock).
        /// </summary>
        internal bool ApplyLocalReplicaWrite(VersionedReplicaValue incoming)
        {
            if (!CanHostReplica && !CanHostPrimary)
            {
                return false;
            }

            if (!_localStore.TryGetValue(incoming.Key, out VersionedReplicaValue existing))
            {
                _localStore[incoming.Key] = incoming;
                return true;
            }

            ClockComparison cmp = incoming.Clock.CompareCausal(existing.Clock);
            switch (cmp)
            {
                case ClockComparison.After:
                    _localStore[incoming.Key] = incoming;
                    return true;

                case ClockComparison.Before:
                case ClockComparison.Equal:
                    return false;

                case ClockComparison.Concurrent:
                    // Deterministic LWW tie-break for single-slot storage while preserving merged clock.
                    VersionedReplicaValue winner =
                        incoming.TimestampUtc > existing.TimestampUtc ||
                        (incoming.TimestampUtc == existing.TimestampUtc &&
                         string.Compare(incoming.OriginNodeId, existing.OriginNodeId, StringComparison.OrdinalIgnoreCase) > 0)
                            ? incoming
                            : existing;

                    _localStore[incoming.Key] = winner with
                    {
                        Clock = existing.Clock.Merge(incoming.Clock)
                    };
                    return true;

                default:
                    return false;
            }
        }

        internal bool TryGetLocalValue(string key, out VersionedReplicaValue value) =>
            _localStore.TryGetValue(key, out value);

        public int CompareTo(ClusterNode other)
        {
            if (other is null) return 1;
            int zoneCmp = string.Compare(FaultZone, other.FaultZone, StringComparison.OrdinalIgnoreCase);
            return zoneCmp != 0 ? zoneCmp : string.Compare(NodeId, other.NodeId, StringComparison.OrdinalIgnoreCase);
        }

        public override string ToString() => $"{NodeId} [{Tier}, Zone={FaultZone}, State={State}]";
    }

    /// <summary>
    /// Full read/write primary storage node backed by local NVMe capacity.
    /// </summary>
    public class StorageNode : ClusterNode
    {
        public StorageNode(string nodeId, string faultZone, double baseWeight = 1.0, int capacityGb = 1000)
            : base(nodeId, faultZone, baseWeight)
        {
            if (baseWeight <= 0.0)
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidWeight, "StorageNode weight must be positive.");
            }

            if (capacityGb <= 0)
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidWeight, "CapacityGb must be positive.");
            }

            CapacityGb = capacityGb;
        }

        public int CapacityGb { get; }

        public override NodeRoleTier Tier => NodeRoleTier.PrimaryStorage;
        public override bool CanHostPrimary => true;
        public override bool CanHostReplica => true;

        public override int ComputeVirtualNodeCount(int baseVNodesPerUnitWeight) =>
            Math.Max(1, (int)Math.Round(baseVNodesPerUnitWeight * BaseWeight));

        public override string DescribeCapabilities() =>
            $"PrimaryStorage ({CapacityGb} GB NVMe, Weight={BaseWeight:F2})";
    }

    /// <summary>
    /// Read-optimized replica node that hosts secondary replicas without taking primary ownership.
    /// </summary>
    public class ReadReplicaNode : ClusterNode
    {
        public ReadReplicaNode(string nodeId, string faultZone, double baseWeight = 0.75, int readIopsBudget = 25000)
            : base(nodeId, faultZone, baseWeight)
        {
            if (baseWeight <= 0.0)
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidWeight, "ReadReplicaNode weight must be positive.");
            }

            ReadIopsBudget = readIopsBudget;
        }

        public int ReadIopsBudget { get; }

        public override NodeRoleTier Tier => NodeRoleTier.ReadReplica;
        public override bool CanHostPrimary => false;
        public override bool CanHostReplica => true;

        public override int ComputeVirtualNodeCount(int baseVNodesPerUnitWeight) =>
            Math.Max(1, (int)Math.Round(baseVNodesPerUnitWeight * BaseWeight * 0.5));

        public override string DescribeCapabilities() =>
            $"ReadReplica (ReadBudget={ReadIopsBudget} IOPS, Secondary-Only)";
    }

    /// <summary>
    /// Lightweight witness/arbiter node holding zero data partitions for quorum tie-breaking.
    /// </summary>
    public sealed class WitnessArbiterNode : ClusterNode
    {
        public WitnessArbiterNode(string nodeId, string faultZone)
            : base(nodeId, faultZone, baseWeight: 0.0)
        {
        }

        public override NodeRoleTier Tier => NodeRoleTier.WitnessArbiter;
        public override bool CanHostPrimary => false;
        public override bool CanHostReplica => false;

        public override int ComputeVirtualNodeCount(int baseVNodesPerUnitWeight) => 0;

        public override string DescribeCapabilities() =>
            "WitnessArbiter (0 VNodes, Quorum Tie-Breaker Only)";
    }

    /// <summary>
    /// Abstract strategy selecting ordered replica nodes clockwise from a key's token on the ring.
    /// </summary>
    public abstract class ReplicaPlacementStrategy
    {
        public abstract string StrategyName { get; }

        public IReadOnlyList<ClusterNode> SelectReplicas(
            RingToken keyToken,
            IReadOnlyList<VirtualNodeSlot> sortedRing,
            IReadOnlyDictionary<string, ClusterNode> nodesById,
            int replicationFactor)
        {
            if (replicationFactor <= 0)
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.InvalidReplicationFactor,
                    "Replication factor must be greater than zero.");
            }

            if (sortedRing == null || sortedRing.Count == 0)
            {
                return Array.Empty<ClusterNode>();
            }

            int startIndex = FindFirstSlotAtOrAfter(sortedRing, keyToken);
            return SelectClockwise(startIndex, sortedRing, nodesById, replicationFactor);
        }

        protected abstract IReadOnlyList<ClusterNode> SelectClockwise(
            int startIndex,
            IReadOnlyList<VirtualNodeSlot> sortedRing,
            IReadOnlyDictionary<string, ClusterNode> nodesById,
            int replicationFactor);

        /// <summary>
        /// Binary search locating the first ring slot with Token &gt;= <paramref name="token"/>, wrapping to 0.
        /// </summary>
        public static int FindFirstSlotAtOrAfter(IReadOnlyList<VirtualNodeSlot> sortedRing, RingToken token)
        {
            int low = 0;
            int high = sortedRing.Count - 1;
            int answer = 0;

            while (low <= high)
            {
                int mid = low + ((high - low) / 2);
                if (sortedRing[mid].Token >= token)
                {
                    answer = mid;
                    high = mid - 1;
                }
                else
                {
                    low = mid + 1;
                }
            }

            return answer;
        }
    }

    /// <summary>
    /// Selects the first N distinct physical nodes encountered clockwise regardless of fault zone.
    /// </summary>
    public sealed class SimpleRingPlacementStrategy : ReplicaPlacementStrategy
    {
        public override string StrategyName => "SimpleClockwiseRing";

        protected override IReadOnlyList<ClusterNode> SelectClockwise(
            int startIndex,
            IReadOnlyList<VirtualNodeSlot> sortedRing,
            IReadOnlyDictionary<string, ClusterNode> nodesById,
            int replicationFactor)
        {
            var selected = new List<ClusterNode>(replicationFactor);
            var seenNodeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int offset = 0; offset < sortedRing.Count && selected.Count < replicationFactor; offset++)
            {
                VirtualNodeSlot slot = sortedRing[(startIndex + offset) % sortedRing.Count];
                if (seenNodeIds.Contains(slot.NodeId)) continue;
                if (!nodesById.TryGetValue(slot.NodeId, out ClusterNode node)) continue;
                if (node.State == ClusterNodeState.Decommissioned) continue;

                if (selected.Count == 0 && !node.CanHostPrimary) continue;
                if (!node.CanHostReplica) continue;

                seenNodeIds.Add(node.NodeId);
                selected.Add(node);
            }

            return selected;
        }
    }

    /// <summary>
    /// Fault-domain-aware placement strategy preferring distinct availability zones before co-locating replicas.
    /// </summary>
    public sealed class RackAwarePlacementStrategy : ReplicaPlacementStrategy
    {
        public override string StrategyName => "RackAwareDistinctZones";

        protected override IReadOnlyList<ClusterNode> SelectClockwise(
            int startIndex,
            IReadOnlyList<VirtualNodeSlot> sortedRing,
            IReadOnlyDictionary<string, ClusterNode> nodesById,
            int replicationFactor)
        {
            var selected = new List<ClusterNode>(replicationFactor);
            var seenNodeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenZones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Pass 1: maximize fault-zone diversity across replicas.
            for (int offset = 0; offset < sortedRing.Count && selected.Count < replicationFactor; offset++)
            {
                VirtualNodeSlot slot = sortedRing[(startIndex + offset) % sortedRing.Count];
                if (seenNodeIds.Contains(slot.NodeId)) continue;
                if (!nodesById.TryGetValue(slot.NodeId, out ClusterNode node)) continue;
                if (node.State == ClusterNodeState.Decommissioned) continue;

                if (selected.Count == 0 && !node.CanHostPrimary) continue;
                if (!node.CanHostReplica) continue;
                if (seenZones.Contains(node.FaultZone)) continue;

                seenNodeIds.Add(node.NodeId);
                seenZones.Add(node.FaultZone);
                selected.Add(node);
            }

            // Pass 2: if cluster has fewer zones than replicationFactor, fill remaining slots with distinct nodes.
            if (selected.Count < replicationFactor)
            {
                for (int offset = 0; offset < sortedRing.Count && selected.Count < replicationFactor; offset++)
                {
                    VirtualNodeSlot slot = sortedRing[(startIndex + offset) % sortedRing.Count];
                    if (seenNodeIds.Contains(slot.NodeId)) continue;
                    if (!nodesById.TryGetValue(slot.NodeId, out ClusterNode node)) continue;
                    if (node.State == ClusterNodeState.Decommissioned) continue;
                    if (selected.Count == 0 && !node.CanHostPrimary) continue;
                    if (!node.CanHostReplica) continue;

                    seenNodeIds.Add(node.NodeId);
                    selected.Add(node);
                }
            }

            return selected;
        }
    }

    /// <summary>
    /// Abstract quorum policy governing required read/write acknowledgments and sloppy handoff behavior.
    /// </summary>
    public abstract class QuorumPolicy
    {
        public abstract string PolicyName { get; }
        public abstract bool AllowsHintedHandoff { get; }

        public abstract int RequiredWriteAcks(int replicationFactor, QuorumConsistencyLevel level);
        public abstract int RequiredReadAcks(int replicationFactor, QuorumConsistencyLevel level);

        protected static int ResolveByLevel(int replicationFactor, QuorumConsistencyLevel level) =>
            level switch
            {
                QuorumConsistencyLevel.One => 1,
                QuorumConsistencyLevel.LocalQuorum => Math.Max(1, (replicationFactor / 2) + 1),
                QuorumConsistencyLevel.MajorityQuorum => (replicationFactor / 2) + 1,
                QuorumConsistencyLevel.All => replicationFactor,
                _ => (replicationFactor / 2) + 1
            };
    }

    /// <summary>
    /// Enforces strict W + R &gt; N quorum overlap on majority/all levels with no sloppy handoff fallbacks.
    /// </summary>
    public sealed class StrictQuorumPolicy : QuorumPolicy
    {
        public override string PolicyName => "StrictQuorum";
        public override bool AllowsHintedHandoff => false;

        public override int RequiredWriteAcks(int replicationFactor, QuorumConsistencyLevel level) =>
            ResolveByLevel(replicationFactor, level);

        public override int RequiredReadAcks(int replicationFactor, QuorumConsistencyLevel level) =>
            ResolveByLevel(replicationFactor, level);
    }

    /// <summary>
    /// Dynamo-style sloppy quorum permitting healthy fallback nodes to accept hinted writes during outages.
    /// </summary>
    public sealed class SloppyQuorumWithHintedHandoffPolicy : QuorumPolicy
    {
        public override string PolicyName => "SloppyQuorum+HintedHandoff";
        public override bool AllowsHintedHandoff => true;

        public override int RequiredWriteAcks(int replicationFactor, QuorumConsistencyLevel level) =>
            ResolveByLevel(replicationFactor, level);

        public override int RequiredReadAcks(int replicationFactor, QuorumConsistencyLevel level) =>
            ResolveByLevel(replicationFactor, level);
    }

    #endregion

    #region ConsistentHashCluster Engine

    /// <summary>
    /// Consistent-hash partition router, replication coordinator, and diagnostics engine.
    /// </summary>
    public sealed class ConsistentHashCluster :
        IEnumerable<ClusterNode>,
        IClusterDiagnosticsProvider<ClusterDiagnosticsReport>
    {
        private readonly Dictionary<string, ClusterNode> _nodesById =
            new Dictionary<string, ClusterNode>(StringComparer.OrdinalIgnoreCase);

        private readonly List<VirtualNodeSlot> _ring = new List<VirtualNodeSlot>();
        private readonly HashSet<string> _knownKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly IReplicationObserver<ClusterTopologyEvent> _observer;

        public ConsistentHashCluster(
            int replicationFactor = 3,
            int baseVNodesPerNode = 64,
            IRingHasher hasher = null,
            ReplicaPlacementStrategy placementStrategy = null,
            QuorumPolicy quorumPolicy = null,
            IConflictResolver<string> conflictResolver = null,
            IHintedHandoffStore hintedHandoffStore = null,
            IReplicationObserver<ClusterTopologyEvent> observer = null)
        {
            if (replicationFactor <= 0)
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.InvalidReplicationFactor,
                    "Replication factor must be >= 1.");
            }

            if (baseVNodesPerNode <= 0)
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.InvalidWeight,
                    "Base virtual nodes per node must be >= 1.");
            }

            ReplicationFactor = replicationFactor;
            BaseVNodesPerNode = baseVNodesPerNode;
            Hasher = hasher ?? new Fnv1a64RingHasher();
            PlacementStrategy = placementStrategy ?? new RackAwarePlacementStrategy();
            QuorumPolicy = quorumPolicy ?? new SloppyQuorumWithHintedHandoffPolicy();
            ConflictResolver = conflictResolver ?? new LastWriteWinsStringResolver();
            HintedHandoffStore = hintedHandoffStore ?? new InMemoryHintedHandoffStore();
            _observer = observer;
        }

        public int ReplicationFactor { get; }
        public int BaseVNodesPerNode { get; }
        public IRingHasher Hasher { get; }
        public ReplicaPlacementStrategy PlacementStrategy { get; }
        public QuorumPolicy QuorumPolicy { get; }
        public IConflictResolver<string> ConflictResolver { get; set; }
        public IHintedHandoffStore HintedHandoffStore { get; }

        public int NodeCount => _nodesById.Count;
        public int VirtualNodeCount => _ring.Count;
        public IReadOnlyList<VirtualNodeSlot> RingSlots => _ring;

        public event EventHandler<ClusterTelemetryEventArgs> NodeStateChanged;
        public event EventHandler<ClusterTelemetryEventArgs> ReadRepairTriggered;
        public event EventHandler<ClusterTelemetryEventArgs> ConflictDetected;
        public event EventHandler<ClusterTelemetryEventArgs> HintedHandoffQueued;
        public event EventHandler<ClusterTelemetryEventArgs> HintedHandoffReplayed;

        /// <summary>
        /// Indexer looking up a registered physical node by its unique identifier.
        /// </summary>
        public ClusterNode this[string nodeId]
        {
            get
            {
                if (string.IsNullOrWhiteSpace(nodeId) || !_nodesById.TryGetValue(nodeId.Trim(), out ClusterNode node))
                {
                    throw new ClusterTopologyException(
                        ClusterErrorCode.NodeNotFound,
                        $"Cluster node '{nodeId}' was not found.");
                }

                return node;
            }
        }

        /// <summary>
        /// Indexer locating the primary physical owner clockwise from <paramref name="token"/> on the ring.
        /// </summary>
        public ClusterNode this[RingToken token]
        {
            get
            {
                if (_ring.Count == 0)
                {
                    throw new ClusterTopologyException(
                        ClusterErrorCode.InsufficientHealthyNodes,
                        "No virtual-node slots exist on the ring.");
                }

                int slotIndex = ReplicaPlacementStrategy.FindFirstSlotAtOrAfter(_ring, token);
                for (int offset = 0; offset < _ring.Count; offset++)
                {
                    VirtualNodeSlot slot = _ring[(slotIndex + offset) % _ring.Count];
                    ClusterNode node = _nodesById[slot.NodeId];
                    if (node.CanHostPrimary && node.State != ClusterNodeState.Decommissioned)
                    {
                        return node;
                    }
                }

                throw new ClusterTopologyException(
                    ClusterErrorCode.InsufficientHealthyNodes,
                    $"No primary-eligible node found for token {token}.");
            }
        }

        /// <summary>
        /// Registers a node and rebuilds the sorted virtual-node ring.
        /// </summary>
        public void AddNode(ClusterNode node, DateTime? utcNow = null)
        {
            if (node == null)
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidNodeId, "ClusterNode cannot be null.");
            }

            if (_nodesById.ContainsKey(node.NodeId))
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.DuplicateNodeId,
                    $"Node '{node.NodeId}' is already registered.");
            }

            _nodesById[node.NodeId] = node;
            RebuildRing();

            DateTime ts = utcNow ?? DateTime.UtcNow;
            PublishTelemetry("NodeAdded", node.NodeId, null, $"Registered {node.DescribeCapabilities()}", ts, NodeStateChanged);
        }

        /// <summary>
        /// Transitions a node's gossip health state and replays pending hinted handoffs if it becomes Healthy.
        /// </summary>
        public int MarkNodeState(string nodeId, ClusterNodeState nextState, DateTime? utcNow = null)
        {
            ClusterNode node = this[nodeId];
            ClusterNodeState previous = node.State;
            node.TransitionTo(nextState);
            RebuildRing();

            DateTime ts = utcNow ?? DateTime.UtcNow;
            PublishTelemetry(
                "NodeStateChanged",
                node.NodeId,
                null,
                $"{previous} -> {nextState}",
                ts,
                NodeStateChanged);

            int replayed = 0;
            if (nextState == ClusterNodeState.Healthy && node.CanHostReplica)
            {
                IReadOnlyList<VersionedReplicaValue> hints = HintedHandoffStore.DrainHints(node.NodeId);
                foreach (VersionedReplicaValue hint in hints)
                {
                    node.ApplyLocalReplicaWrite(hint);
                    replayed++;
                }

                if (replayed > 0)
                {
                    PublishTelemetry(
                        "HintedHandoffReplayed",
                        node.NodeId,
                        null,
                        $"Replayed {replayed} queued hint(s) to recovered node '{node.NodeId}'.",
                        ts,
                        HintedHandoffReplayed);
                }
            }

            return replayed;
        }

        /// <summary>
        /// Routes a key to its ring token and ordered preference list of replica nodes.
        /// </summary>
        public (RingToken Token, IReadOnlyList<ClusterNode> Replicas) RouteKey(string key)
        {
            RingToken token = Hasher.HashKey(key);
            IReadOnlyList<ClusterNode> replicas = PlacementStrategy.SelectReplicas(
                token,
                _ring,
                _nodesById,
                ReplicationFactor);
            return (token, replicas);
        }

        /// <summary>
        /// Executes a quorum write with VectorClock causal increment and optional sloppy hinted handoffs.
        /// </summary>
        public ClusterWriteResult Put(
            string key,
            string value,
            VectorClock clientContext = null,
            QuorumConsistencyLevel consistency = QuorumConsistencyLevel.MajorityQuorum,
            DateTime? utcNow = null)
        {
            DateTime ts = utcNow ?? DateTime.UtcNow;
            (RingToken _, IReadOnlyList<ClusterNode> preferredReplicas) = RouteKey(key);

            if (preferredReplicas.Count == 0)
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.InsufficientHealthyNodes,
                    $"No eligible replica nodes exist to route key '{key}'.");
            }

            int requiredAcks = QuorumPolicy.RequiredWriteAcks(preferredReplicas.Count, consistency);
            ClusterNode coordinator = preferredReplicas.FirstOrDefault(n => n.IsReachableForTraffic)
                ?? preferredReplicas[0];

            // Advance causal vector clock anchored by existing replica state + client context.
            VectorClock baseClock = clientContext ?? VectorClock.Empty;
            foreach (ClusterNode replica in preferredReplicas.Where(r => r.IsReachableForTraffic))
            {
                if (replica.TryGetLocalValue(key, out VersionedReplicaValue existing))
                {
                    baseClock = baseClock.Merge(existing.Clock);
                }
            }

            VectorClock nextClock = baseClock.Increment(coordinator.NodeId);
            var payload = new VersionedReplicaValue(key, value, nextClock, ts, coordinator.NodeId);

            var writtenNodes = new List<string>();
            var hintedNodes = new List<string>();
            var unreachableOwners = new List<ClusterNode>();

            foreach (ClusterNode replica in preferredReplicas)
            {
                if (replica.IsReachableForTraffic)
                {
                    replica.ApplyLocalReplicaWrite(payload);
                    writtenNodes.Add(replica.NodeId);
                }
                else
                {
                    unreachableOwners.Add(replica);
                }
            }

            // Under sloppy quorum, route hints onto healthy fallback nodes when preferred owners are down.
            if (QuorumPolicy.AllowsHintedHandoff && unreachableOwners.Count > 0)
            {
                List<ClusterNode> fallbackCandidates = _nodesById.Values
                    .Where(n => n.IsReachableForTraffic &&
                                n.CanHostReplica &&
                                !preferredReplicas.Any(p => p.NodeId.Equals(n.NodeId, StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(n => n.NodeId, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                int fallbackCursor = 0;
                foreach (ClusterNode downOwner in unreachableOwners)
                {
                    HintedHandoffStore.EnqueueHint(downOwner.NodeId, payload);
                    hintedNodes.Add(downOwner.NodeId);

                    if (writtenNodes.Count < requiredAcks && fallbackCursor < fallbackCandidates.Count)
                    {
                        ClusterNode fallback = fallbackCandidates[fallbackCursor++];
                        fallback.ApplyLocalReplicaWrite(payload);
                        writtenNodes.Add(fallback.NodeId + " (sloppy-fallback)");
                    }

                    PublishTelemetry(
                        "HintedHandoffQueued",
                        downOwner.NodeId,
                        key,
                        $"Buffered write hint for unreachable replica '{downOwner.NodeId}' (pending={HintedHandoffStore.GetPendingCount(downOwner.NodeId)}).",
                        ts,
                        HintedHandoffQueued);
                }
            }

            bool satisfied = writtenNodes.Count >= requiredAcks;
            if (!satisfied)
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.QuorumNotMet,
                    $"Write quorum failed for '{key}': acked={writtenNodes.Count}, required={requiredAcks} ({QuorumPolicy.PolicyName}).");
            }

            _knownKeys.Add(key);
            return new ClusterWriteResult(key, nextClock, writtenNodes, hintedNodes, requiredAcks, true);
        }

        /// <summary>
        /// Simulates an isolated/partitioned write directly against a specific replica node with a forked clock,
        /// allowing deterministic testing of concurrent VectorClock sibling conflicts and Read Repair.
        /// </summary>
        public VersionedReplicaValue PutIsolatedReplica(
            string key,
            string value,
            string targetNodeId,
            VectorClock forkedContext,
            DateTime? utcNow = null)
        {
            ClusterNode target = this[targetNodeId];
            if (!target.CanHostReplica)
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.InvalidNodeTransition,
                    $"Node '{targetNodeId}' cannot host replica data.");
            }

            DateTime ts = utcNow ?? DateTime.UtcNow;
            VectorClock nextClock = (forkedContext ?? VectorClock.Empty).Increment(target.NodeId);
            var payload = new VersionedReplicaValue(key, value, nextClock, ts, target.NodeId);
            target.ApplyLocalReplicaWrite(payload);
            _knownKeys.Add(key);
            return payload;
        }

        /// <summary>
        /// Executes a quorum read, resolves causal/concurrent versions, and performs Read Repair on stale replicas.
        /// </summary>
        public ClusterReadResult Get(
            string key,
            QuorumConsistencyLevel consistency = QuorumConsistencyLevel.MajorityQuorum,
            bool enableReadRepair = true,
            DateTime? utcNow = null)
        {
            DateTime ts = utcNow ?? DateTime.UtcNow;
            (RingToken _, IReadOnlyList<ClusterNode> preferredReplicas) = RouteKey(key);

            if (preferredReplicas.Count == 0)
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.InsufficientHealthyNodes,
                    $"No eligible replica nodes exist to read key '{key}'.");
            }

            int requiredReads = QuorumPolicy.RequiredReadAcks(preferredReplicas.Count, consistency);
            var trace = new List<ReplicaReadOutcome>();
            var observedValues = new List<VersionedReplicaValue>();
            var reachableReplicas = new List<ClusterNode>();

            foreach (ClusterNode replica in preferredReplicas)
            {
                if (!replica.IsReachableForTraffic)
                {
                    trace.Add(new ReplicaReadOutcome(replica.NodeId, replica.FaultZone, false, null, $"Unreachable ({replica.State})"));
                    continue;
                }

                reachableReplicas.Add(replica);
                if (replica.TryGetLocalValue(key, out VersionedReplicaValue stored))
                {
                    observedValues.Add(stored);
                    trace.Add(new ReplicaReadOutcome(replica.NodeId, replica.FaultZone, true, stored, $"Found clock={stored.Clock}"));
                }
                else
                {
                    trace.Add(new ReplicaReadOutcome(replica.NodeId, replica.FaultZone, true, null, "Missing"));
                }
            }

            if (reachableReplicas.Count < requiredReads)
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.QuorumNotMet,
                    $"Read quorum failed for '{key}': reachable={reachableReplicas.Count}, required={requiredReads}.");
            }

            if (observedValues.Count == 0)
            {
                return new ClusterReadResult(
                    key,
                    Found: false,
                    ResolvedValues: Array.Empty<string>(),
                    MergedClock: VectorClock.Empty,
                    HadConflicts: false,
                    ReadRepairPerformed: false,
                    RespondedReplicas: reachableReplicas.Count,
                    RequiredReplicas: requiredReads,
                    ReplicaTrace: trace);
            }

            // Compute maximal non-dominated versions (causal frontier).
            List<VersionedReplicaValue> frontier = ExtractCausalFrontier(observedValues);
            VectorClock mergedClock = frontier.Aggregate(VectorClock.Empty, (acc, v) => acc.Merge(v.Clock));

            IReadOnlyList<string> resolved = ConflictResolver.Resolve(frontier, out bool hadConflict);
            if (hadConflict)
            {
                PublishTelemetry(
                    "ConflictDetected",
                    frontier[0].OriginNodeId,
                    key,
                    $"Detected {frontier.Count} concurrent sibling(s) for '{key}'; resolved via {ConflictResolver.StrategyName}.",
                    ts,
                    ConflictDetected);
            }

            bool repairedAny = false;
            if (enableReadRepair && resolved.Count > 0)
            {
                VersionedReplicaValue repairPayload = frontier
                    .OrderByDescending(f => f.TimestampUtc)
                    .ThenByDescending(f => f.OriginNodeId, StringComparer.OrdinalIgnoreCase)
                    .First() with
                {
                    Value = resolved[0],
                    Clock = mergedClock
                };

                foreach (ClusterNode replica in reachableReplicas)
                {
                    bool missing = !replica.TryGetLocalValue(key, out VersionedReplicaValue current);
                    bool stale = !missing && current.Clock.CompareCausal(mergedClock) != ClockComparison.Equal;
                    if (missing || stale)
                    {
                        replica.ApplyLocalReplicaWrite(repairPayload);
                        repairedAny = true;
                        PublishTelemetry(
                            "ReadRepairTriggered",
                            replica.NodeId,
                            key,
                            $"Repaired {(missing ? "missing" : "stale")} replica on '{replica.NodeId}' to clock {mergedClock}.",
                            ts,
                            ReadRepairTriggered);
                    }
                }
            }

            return new ClusterReadResult(
                key,
                Found: resolved.Count > 0,
                ResolvedValues: resolved,
                MergedClock: mergedClock,
                HadConflicts: hadConflict,
                ReadRepairPerformed: repairedAny,
                RespondedReplicas: reachableReplicas.Count,
                RequiredReplicas: requiredReads,
                ReplicaTrace: trace);
        }

        /// <summary>
        /// Lazy <c>yield return</c> iterator simulating token-range migrations if <paramref name="candidateNode"/> joined.
        /// </summary>
        public IEnumerable<TokenRangeMigration> PlanRebalanceForCandidateNode(ClusterNode candidateNode)
        {
            if (candidateNode == null)
            {
                throw new ClusterTopologyException(ClusterErrorCode.InvalidNodeId, "Candidate node cannot be null.");
            }

            if (_nodesById.ContainsKey(candidateNode.NodeId))
            {
                throw new ClusterTopologyException(
                    ClusterErrorCode.DuplicateNodeId,
                    $"Candidate '{candidateNode.NodeId}' is already in the cluster.");
            }

            if (_ring.Count == 0 || candidateNode.ComputeVirtualNodeCount(BaseVNodesPerNode) == 0)
            {
                yield break;
            }

            var candidateRing = new List<VirtualNodeSlot>(_ring);
            int candidateVNodes = candidateNode.ComputeVirtualNodeCount(BaseVNodesPerNode);
            for (int i = 0; i < candidateVNodes; i++)
            {
                RingToken token = Hasher.HashVirtualNode(candidateNode.NodeId, i);
                candidateRing.Add(new VirtualNodeSlot(token, candidateNode.NodeId, i, candidateNode.FaultZone, candidateNode.Tier));
            }

            candidateRing.Sort();

            // Each new slot placed on the ring takes ownership of (prevSlot.Token, newSlot.Token] from its clockwise successor.
            for (int i = 0; i < candidateRing.Count; i++)
            {
                VirtualNodeSlot current = candidateRing[i];
                if (!current.NodeId.Equals(candidateNode.NodeId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                VirtualNodeSlot prev = candidateRing[(i - 1 + candidateRing.Count) % candidateRing.Count];
                if (prev.NodeId.Equals(candidateNode.NodeId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Walk clockwise in the simulated ring to find the previous owner (first non-candidate slot).
                string previousOwner = null;
                for (int step = 1; step < candidateRing.Count; step++)
                {
                    VirtualNodeSlot next = candidateRing[(i + step) % candidateRing.Count];
                    if (!next.NodeId.Equals(candidateNode.NodeId, StringComparison.OrdinalIgnoreCase))
                    {
                        previousOwner = next.NodeId;
                        break;
                    }
                }

                if (previousOwner == null)
                {
                    continue;
                }

                ulong span = prev.Token.ClockwiseDistanceTo(current.Token);
                double percent = RingToken.ToRingPercentage(span);
                yield return new TokenRangeMigration(prev.Token, current.Token, previousOwner, candidateNode.NodeId, percent);
            }
        }

        /// <summary>
        /// Lazy <c>yield return</c> iterator mapping keys to their hashed ring tokens.
        /// </summary>
        public IEnumerable<KeyValuePair<string, RingToken>> EnumerateKeyTokens(IEnumerable<string> keys)
        {
            if (keys == null)
            {
                yield break;
            }

            foreach (string key in keys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    yield return new KeyValuePair<string, RingToken>(key, Hasher.HashKey(key));
                }
            }
        }

        /// <summary>
        /// Builds a LINQ-aggregated diagnostics report including ring share balance and pattern-matched health status.
        /// </summary>
        public ClusterDiagnosticsReport BuildDiagnosticsReport(DateTime utcNow)
        {
            Dictionary<string, double> ringShareByNode = ComputeRingSharesByNode();
            Dictionary<string, int> vnodeCounts = _ring
                .GroupBy(s => s.NodeId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            List<NodeLoadSummary> summaries = _nodesById.Values
                .OrderBy(n => n)
                .Select(n => new NodeLoadSummary(
                    n.NodeId,
                    n.FaultZone,
                    n.Tier,
                    n.State,
                    vnodeCounts.TryGetValue(n.NodeId, out int vc) ? vc : 0,
                    ringShareByNode.TryGetValue(n.NodeId, out double share) ? share : 0.0,
                    n.StoredKeyCount,
                    HintedHandoffStore.GetPendingCount(n.NodeId)))
                .ToList();

            int totalNodes = summaries.Count;
            int healthyNodes = summaries.Count(s => s.State == ClusterNodeState.Healthy);
            int downOrSuspect = summaries.Count(s => s.State == ClusterNodeState.Suspect || s.State == ClusterNodeState.Down);

            List<double> primaryShares = summaries
                .Where(s => s.Tier == NodeRoleTier.PrimaryStorage && s.VirtualNodeCount > 0)
                .Select(s => s.RingSharePercent)
                .ToList();

            double stdDev = 0.0;
            if (primaryShares.Count > 1)
            {
                double mean = primaryShares.Average();
                double variance = primaryShares.Average(v => Math.Pow(v - mean, 2));
                stdDev = Math.Sqrt(variance);
            }

            int healthyStorageNodes = summaries.Count(s =>
                s.State == ClusterNodeState.Healthy && s.Tier != NodeRoleTier.WitnessArbiter);

            string healthClassification = (healthyStorageNodes, downOrSuspect, stdDev) switch
            {
                (var h, _, _) when h < Math.Max(1, (ReplicationFactor / 2) + 1) => "Critical-QuorumLost",
                (_, > 0, _) => "Degraded-PartialOutage",
                (_, 0, > 12.0) => "Skewed-RebalanceRecommended",
                _ => "Healthy-Balanced"
            };

            return new ClusterDiagnosticsReport(
                utcNow,
                totalNodes,
                healthyNodes,
                downOrSuspect,
                _ring.Count,
                _knownKeys.Count,
                stdDev,
                healthClassification,
                summaries);
        }

        public IEnumerator<ClusterNode> GetEnumerator() =>
            _nodesById.Values.OrderBy(n => n).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private void RebuildRing()
        {
            _ring.Clear();

            foreach (ClusterNode node in _nodesById.Values)
            {
                if (node.State == ClusterNodeState.Decommissioned)
                {
                    continue;
                }

                int vnodeCount = node.ComputeVirtualNodeCount(BaseVNodesPerNode);
                for (int i = 0; i < vnodeCount; i++)
                {
                    RingToken token = Hasher.HashVirtualNode(node.NodeId, i);
                    _ring.Add(new VirtualNodeSlot(token, node.NodeId, i, node.FaultZone, node.Tier));
                }
            }

            _ring.Sort();
        }

        private Dictionary<string, double> ComputeRingSharesByNode()
        {
            var shares = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (_ring.Count == 0)
            {
                return shares;
            }

            if (_ring.Count == 1)
            {
                shares[_ring[0].NodeId] = 100.0;
                return shares;
            }

            for (int i = 0; i < _ring.Count; i++)
            {
                VirtualNodeSlot current = _ring[i];
                VirtualNodeSlot prev = _ring[(i - 1 + _ring.Count) % _ring.Count];
                ulong span = prev.Token.ClockwiseDistanceTo(current.Token);
                double pct = RingToken.ToRingPercentage(span);

                shares[current.NodeId] = (shares.TryGetValue(current.NodeId, out double acc) ? acc : 0.0) + pct;
            }

            return shares;
        }

        private static List<VersionedReplicaValue> ExtractCausalFrontier(List<VersionedReplicaValue> candidates)
        {
            var frontier = new List<VersionedReplicaValue>();

            foreach (VersionedReplicaValue candidate in candidates)
            {
                bool dominated = false;
                for (int i = 0; i < candidates.Count; i++)
                {
                    VersionedReplicaValue other = candidates[i];
                    if (ReferenceEquals(candidate, other)) continue;

                    if (candidate.Clock.CompareCausal(other.Clock) == ClockComparison.Before)
                    {
                        dominated = true;
                        break;
                    }
                }

                if (!dominated)
                {
                    // Avoid exact duplicate identical clocks in frontier
                    bool alreadyIncluded = frontier.Any(f =>
                        f.Clock == candidate.Clock &&
                        string.Equals(f.Value, candidate.Value, StringComparison.Ordinal));

                    if (!alreadyIncluded)
                    {
                        frontier.Add(candidate);
                    }
                }
            }

            return frontier;
        }

        private void PublishTelemetry(
            string category,
            string nodeId,
            string key,
            string details,
            DateTime timestampUtc,
            EventHandler<ClusterTelemetryEventArgs> handler)
        {
            _observer?.OnClusterEvent(new ClusterTopologyEvent(timestampUtc, category, nodeId, details));
            handler?.Invoke(this, new ClusterTelemetryEventArgs(category, nodeId, key, details, timestampUtc));
        }
    }

    #endregion

    #region Solution Runner & Verification Suite

    public static class Day20261219Solution
    {
        public static void Run()
        {
            Console.WriteLine("======================================================================");
            Console.WriteLine(" Daily Practice Problem: 2026-12-19 - Consistent-Hash Cluster Engine");
            Console.WriteLine("======================================================================");

            DateTime now = new DateTime(2026, 12, 19, 18, 0, 0, DateTimeKind.Utc);

            // 1. Modular RingToken Arithmetic & VectorClock Partial-Order Semantics
            Console.WriteLine("\n--- 1. RingToken Wrap-Around Arithmetic & VectorClock Causality ---");
            var tHigh = new RingToken(ulong.MaxValue - 99UL);
            var tLow = new RingToken(100UL);
            ulong wrapDistance = tHigh.ClockwiseDistanceTo(tLow);
            Console.WriteLine($"  Clockwise wrap distance {tHigh} -> {tLow} = {wrapDistance}");
            Assert(wrapDistance == 200UL, "Modular wrap-around distance should equal 200.");
            Assert(tLow - tHigh == 200UL, "RingToken subtraction operator should return clockwise distance.");

            VectorClock c1 = VectorClock.Empty.Increment("node-a").Increment("node-a");
            VectorClock c2 = c1.Increment("node-b");
            VectorClock c3 = c1.Increment("node-c");
            Assert(c1 < c2, "c1 must causally precede c2.");
            Assert(c2.CompareCausal(c3) == ClockComparison.Concurrent, "c2 and c3 must be concurrent.");
            VectorClock merged = c2 + c3;
            Assert(merged["node-a"] == 2 && merged["node-b"] == 1 && merged["node-c"] == 1, "VectorClock merge operator '+' failed.");
            Console.WriteLine($"  c2={c2} || c3={c3} => merged={merged}");

            // 2. Cluster Setup, Contravariant Observer, Polymorphic Nodes & Rack-Aware Placement
            Console.WriteLine("\n--- 2. Topology Setup, Custom Indexers & Rack-Aware Placement ---");
            var auditSink = new InMemoryReplicationAuditSink();
            IReplicationObserver<ClusterTopologyEvent> contravariantSink = auditSink;

            var cluster = new ConsistentHashCluster(
                replicationFactor: 3,
                baseVNodesPerNode: 64,
                hasher: new Fnv1a64RingHasher(),
                placementStrategy: new RackAwarePlacementStrategy(),
                quorumPolicy: new SloppyQuorumWithHintedHandoffPolicy(),
                conflictResolver: new LastWriteWinsStringResolver(),
                observer: contravariantSink);

            int readRepairCount = 0;
            int conflictCount = 0;
            int hintQueuedCount = 0;
            int hintReplayedCount = 0;

            cluster.ReadRepairTriggered += (_, e) =>
            {
                readRepairCount++;
                Console.WriteLine($"  [Event:ReadRepair] {e.Details}");
            };
            cluster.ConflictDetected += (_, e) =>
            {
                conflictCount++;
                Console.WriteLine($"  [Event:Conflict] {e.Details}");
            };
            cluster.HintedHandoffQueued += (_, e) =>
            {
                hintQueuedCount++;
                Console.WriteLine($"  [Event:HintQueued] {e.Details}");
            };
            cluster.HintedHandoffReplayed += (_, e) =>
            {
                hintReplayedCount++;
                Console.WriteLine($"  [Event:HintReplayed] {e.Details}");
            };

            cluster.AddNode(new StorageNode("node-az1-a", "az-1", baseWeight: 1.0, capacityGb: 2000), now);
            cluster.AddNode(new StorageNode("node-az2-a", "az-2", baseWeight: 1.0, capacityGb: 2000), now);
            cluster.AddNode(new StorageNode("node-az3-a", "az-3", baseWeight: 1.0, capacityGb: 2000), now);
            cluster.AddNode(new ReadReplicaNode("read-az2-b", "az-2", baseWeight: 0.8), now);
            cluster.AddNode(new WitnessArbiterNode("witness-az1", "az-1"), now);

            var (orderToken, orderReplicas) = cluster.RouteKey("tenant:acme/order:90421");
            Console.WriteLine($"  Key token={orderToken} -> Replicas: {string.Join(" -> ", orderReplicas.Select(r => $"{r.NodeId}({r.FaultZone})"))}");
            Assert(orderReplicas.Count == 3, "Expected 3 replicas for RF=3.");
            Assert(orderReplicas.Select(r => r.FaultZone).Distinct().Count() == 3, "Rack-aware placement must span 3 distinct zones.");
            Assert(orderReplicas[0].CanHostPrimary, "Primary replica must be primary-eligible.");
            Assert(cluster["witness-az1"].Tier == NodeRoleTier.WitnessArbiter, "String indexer lookup failed.");
            Assert(cluster[orderToken].CanHostPrimary, "RingToken indexer must resolve a primary-eligible owner.");

            // 3. Quorum Write + Simulated Stale Replica Read Repair
            Console.WriteLine("\n--- 3. Quorum Write & Read Repair Verification ---");
            ClusterWriteResult writeRes = cluster.Put("cart:user-77", "items=[sku-10]", utcNow: now);
            Console.WriteLine($"  Put cart:user-77 => clock={writeRes.ResultingClock}, acks={writeRes.WrittenNodes.Count}/{writeRes.RequiredReplicas}");
            Assert(writeRes.QuorumSatisfied && writeRes.WrittenNodes.Count == 3, "Initial write should hit all 3 replicas.");

            // Advance one replica behind others? Let's write while one replica is Suspect, then bring it back without hint replay
            // by demonstrating strict read repair on a key written during partial partition:
            var (_, cartReplicas) = cluster.RouteKey("cart:user-77");
            string staleNodeId = cartReplicas[2].NodeId;
            cluster.MarkNodeState(staleNodeId, ClusterNodeState.Suspect, now.AddSeconds(5));
            ClusterWriteResult writeDuringSuspect = cluster.Put("cart:user-77", "items=[sku-10,sku-22]", utcNow: now.AddSeconds(10));
            Assert(writeDuringSuspect.HintedNodes.Contains(staleNodeId), "Suspect replica should receive a hinted handoff.");

            // Simulate node coming back online before clearing hint manually or let's drain hint to test Read Repair directly:
            cluster.HintedHandoffStore.DrainHints(staleNodeId);
            cluster.MarkNodeState(staleNodeId, ClusterNodeState.Healthy, now.AddSeconds(15));

            ClusterReadResult repairedRead = cluster.Get("cart:user-77", enableReadRepair: true, utcNow: now.AddSeconds(20));
            Console.WriteLine($"  Read cart:user-77 => value={repairedRead.ResolvedValues[0]}, repaired={repairedRead.ReadRepairPerformed}");
            Assert(repairedRead.Found && repairedRead.ResolvedValues[0] == "items=[sku-10,sku-22]", "Latest value expected.");
            Assert(repairedRead.ReadRepairPerformed && readRepairCount >= 1, "Read repair should heal stale replica.");

            // 4. Concurrent Sibling Conflict Detection & Strategy Swapping
            Console.WriteLine("\n--- 4. Concurrent VectorClock Siblings & Pluggable Conflict Resolution ---");
            var (_, profileReplicas) = cluster.RouteKey("profile:42");
            VectorClock commonBase = VectorClock.Empty.Increment(profileReplicas[0].NodeId);
            cluster.PutIsolatedReplica("profile:42", "{\"tier\":\"silver\"}", profileReplicas[0].NodeId, commonBase, now.AddMinutes(1));
            cluster.PutIsolatedReplica("profile:42", "{\"tier\":\"gold\"}", profileReplicas[1].NodeId, commonBase, now.AddMinutes(2));

            cluster.ConflictResolver = new MultiValueSiblingResolver();
            ClusterReadResult siblingRead = cluster.Get("profile:42", enableReadRepair: false, utcNow: now.AddMinutes(3));
            Console.WriteLine($"  MultiValueSiblings => conflict={siblingRead.HadConflicts}, values={string.Join(" | ", siblingRead.ResolvedValues)}");
            Assert(siblingRead.HadConflicts && siblingRead.ResolvedValues.Count == 2 && conflictCount >= 1,
                "MultiValueSiblingResolver should surface both concurrent siblings.");

            cluster.ConflictResolver = new LastWriteWinsStringResolver();
            ClusterReadResult lwwRead = cluster.Get("profile:42", enableReadRepair: true, utcNow: now.AddMinutes(4));
            Console.WriteLine($"  LastWriteWins => resolved={lwwRead.ResolvedValues[0]}");
            Assert(lwwRead.ResolvedValues.Single() == "{\"tier\":\"gold\"}", "LWW should pick later timestamp.");

            // 5. Sloppy Quorum Hinted Handoff + Automatic Replay on Recovery
            Console.WriteLine("\n--- 5. Sloppy Quorum Hinted Handoff & Automatic Recovery Replay ---");
            var (_, sessionReplicas) = cluster.RouteKey("session:abc");
            string downTarget = sessionReplicas[1].NodeId;
            cluster.MarkNodeState(downTarget, ClusterNodeState.Down, now.AddMinutes(5));
            ClusterWriteResult sloppyWrite = cluster.Put("session:abc", "token=xyz999", utcNow: now.AddMinutes(6));
            Console.WriteLine($"  Sloppy write while {downTarget} DOWN => written=[{string.Join(", ", sloppyWrite.WrittenNodes)}], hinted=[{string.Join(", ", sloppyWrite.HintedNodes)}]");
            Assert(sloppyWrite.QuorumSatisfied && sloppyWrite.HintedNodes.Contains(downTarget) && hintQueuedCount >= 1,
                "Sloppy quorum should buffer hint for down replica.");

            int replayed = cluster.MarkNodeState(downTarget, ClusterNodeState.Healthy, now.AddMinutes(7));
            Assert(replayed == 1 && hintReplayedCount >= 1, "Recovering node should replay queued hint.");
            Assert(cluster[downTarget].LocalStore.ContainsKey("session:abc"), "Recovered node must now hold replayed key.");

            // 6. Rebalance Diff Planner (yield return)
            Console.WriteLine("\n--- 6. Lazy Rebalance Migration Diff Planner (yield return) ---");
            var newNode = new StorageNode("node-az3-b", "az-3", baseWeight: 1.0, capacityGb: 2000);
            List<TokenRangeMigration> migrations = cluster.PlanRebalanceForCandidateNode(newNode).ToList();
            double totalMovedPct = migrations.Sum(m => m.RingFractionPercent);
            Console.WriteLine($"  Adding '{newNode.NodeId}' requires {migrations.Count} token-range transfers totaling {totalMovedPct:F2}% of ring.");
            Assert(migrations.Count > 0 && totalMovedPct > 5.0 && totalMovedPct < 45.0,
                "Expected balanced partial ring migration when adding a 4th primary storage node.");

            // 7. Covariant Diagnostics Provider & LINQ Skew Summary
            Console.WriteLine("\n--- 7. Covariant Diagnostics Report & Skew Analysis ---");
            IClusterDiagnosticsProvider<object> covariantDiagnostics = cluster;
            var report = (ClusterDiagnosticsReport)covariantDiagnostics.BuildDiagnosticsReport(now.AddMinutes(10));
            Console.WriteLine(
                $"  Health={report.HealthClassification}, Nodes={report.HealthyNodes}/{report.TotalNodes}, " +
                $"VNodes={report.TotalVirtualNodes}, DistinctKeys={report.DistinctKeys}, PrimaryShareStdDev={report.RingShareStdDevPercent:F2}%");

            foreach (NodeLoadSummary summary in report.NodeSummaries)
            {
                Console.WriteLine(
                    $"    {summary.NodeId,-14} | {summary.Tier,-14} | Zone={summary.FaultZone} | " +
                    $"VNodes={summary.VirtualNodeCount,-3} | Share={summary.RingSharePercent,6:F2}% | Keys={summary.StoredKeyCount}");
            }

            Assert(report.HealthClassification == "Healthy-Balanced", $"Unexpected health classification: {report.HealthClassification}");
            Assert(auditSink.Events.Count >= 6, "Contravariant audit sink should have captured cluster events.");

            Console.WriteLine($"\n  AuditEvents={auditSink.Events.Count}, ReadRepairs={readRepairCount}, Conflicts={conflictCount}, HintsQueued={hintQueuedCount}, HintsReplayed={hintReplayedCount}");
            Console.WriteLine("======================================================================");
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
