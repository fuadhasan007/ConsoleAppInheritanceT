using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-18
    /// Topic: Policy-Driven Hierarchical Authorization Engine (RBAC + ABAC Specification AST,
    ///        Resource Path Trie &amp; Glob Matching, Explicit-Deny Precedence, Transitive Role
    ///        Hierarchy with Cycle Detection, JIT Privilege Leases, Generic Variance, Custom
    ///        Indexers, yield return Effective-Permission Iterators, Pattern Matching &amp; LINQ)
    ///
    /// Problem Statement:
    /// Design a deterministic, auditable Hierarchical Authorization Engine supporting both Role-Based
    /// Access Control (RBAC) and Attribute-Based Access Control (ABAC):
    /// 1. Define domain enums ('PolicyEffect', 'DecisionOutcome', 'ResourceAction', 'SubjectKind',
    ///    'PolicyErrorCode'), immutable value objects ('ResourcePath' with hierarchical segment
    ///    parsing, ancestor checks, glob matching for '*' and '**', and comparison operators;
    ///    'PolicyPrecedence' with ordering/addition operators), immutable records ('AccessContext',
    ///    'DecisionTraceStep', 'AuthorizationDecision', 'PolicyAuditEvent', 'RuleUsageSummary',
    ///    'PolicyDiagnosticsReport'), 'PolicyAlertEventArgs', and 'AuthorizationPolicyException'.
    /// 2. Define focused interfaces demonstrating SRP, Composite/Specification, Strategy, and
    ///    generic variance:
    ///    - 'IPolicyCondition': Composable ABAC predicate AST with extension combinators
    ///      ('And', 'Or', 'Not') and concrete nodes ('AllOfCondition', 'AnyOfCondition',
    ///      'NotCondition', 'AttributeEqualsCondition', 'AttributeInSetCondition',
    ///      'TimeWindowCondition', 'NumericThresholdCondition').
    ///    - 'IRoleHierarchyResolver': Transitive role expansion with cycle detection.
    ///    - 'IAuthorizationCache': Pluggable decision cache ('NoOpAuthorizationCache',
    ///      'TtlDecisionCache').
    ///    - 'IAccessAuditObserver&lt;in TEvent&gt;': Contravariant audit event sink.
    ///    - 'IPolicyDiagnosticsProvider&lt;out TReport&gt;': Covariant diagnostics provider.
    /// 3. Build an abstract 'AuthorizationRule' hierarchy with polymorphic matching &amp; explanation:
    ///    - 'RoleBasedRule': Matches expanded subject roles, resource globs, actions, and conditions.
    ///    - 'AttributePolicyRule': Pure ABAC rule constrained by subject kind and condition AST.
    ///    - 'TemporaryElevationLeaseRule' (sealed): Time-bounded JIT elevation lease with
    ///      justification, expiry checks, and automatic expiration telemetry.
    /// 4. Implement 'AuthorizationPolicyEngine' (IEnumerable&lt;AuthorizationRule&gt;,
    ///    IPolicyDiagnosticsProvider&lt;PolicyDiagnosticsReport&gt;):
    ///    - Index rules in a hierarchical 'ResourcePatternTrie' for fast prefix candidate retrieval.
    ///    - Enforce deterministic evaluation precedence: Explicit Deny &gt; Explicit Allow &gt; Implicit Deny,
    ///      with full per-rule 'DecisionTraceStep' provenance.
    ///    - Expose custom indexers ('this[string ruleId]', 'this[ResourcePath path]'),
    ///      'yield return' effective-permission matrix and shadowed-rule iterators, domain events
    ///      ('AccessEvaluated', 'ExplicitDenyTriggered', 'LeaseExpired'), pattern-matched
    ///      risk/health classification, and LINQ-powered 'BuildDiagnosticsReport()'.
    /// </summary>

    #region Supporting Enums, Value Objects, Records, EventArgs & Exceptions

    /// <summary>
    /// Effect applied when an authorization rule matches a request.
    /// </summary>
    public enum PolicyEffect
    {
        Allow,
        Deny
    }

    /// <summary>
    /// Final authorization decision outcome after precedence resolution.
    /// </summary>
    public enum DecisionOutcome
    {
        Granted,
        DeniedByExplicitDeny,
        DeniedByImplicitDefault,
        DeniedByExpiredLease
    }

    /// <summary>
    /// Action requested against a hierarchical resource.
    /// </summary>
    public enum ResourceAction
    {
        Read,
        Write,
        Execute,
        Delete,
        Admin
    }

    /// <summary>
    /// Category of principal requesting access.
    /// </summary>
    public enum SubjectKind
    {
        User,
        ServiceAccount,
        WorkloadIdentity,
        RoleGroup
    }

    /// <summary>
    /// Categorized errors raised by the authorization policy engine.
    /// </summary>
    public enum PolicyErrorCode
    {
        InvalidResourcePath,
        InvalidPattern,
        DuplicateRuleId,
        RuleNotFound,
        RoleCycleDetected,
        InvalidLeaseWindow,
        InvalidCondition
    }

    /// <summary>
    /// Immutable, comparable value object representing a canonical slash-delimited resource path
    /// such as "/org/prod/payments/ledger".
    /// </summary>
    public readonly struct ResourcePath : IEquatable<ResourcePath>, IComparable<ResourcePath>
    {
        private readonly string[] _segments;

        private ResourcePath(string canonicalPath, string[] segments)
        {
            CanonicalPath = canonicalPath;
            _segments = segments;
        }

        public string CanonicalPath { get; }

        public IReadOnlyList<string> Segments => _segments ?? Array.Empty<string>();

        public int Depth => _segments?.Length ?? 0;

        public bool IsRoot => Depth == 0;

        public ResourcePath Parent
        {
            get
            {
                if (IsRoot)
                {
                    return this;
                }

                if (Depth == 1)
                {
                    return Parse("/");
                }

                string[] parentSegments = _segments.Take(Depth - 1).ToArray();
                return new ResourcePath("/" + string.Join("/", parentSegments), parentSegments);
            }
        }

        /// <summary>
        /// Parses and normalizes a hierarchical resource path.
        /// </summary>
        public static ResourcePath Parse(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidResourcePath,
                    "Resource path cannot be null or whitespace.");
            }

            string trimmed = rawPath.Trim();
            if (!trimmed.StartsWith('/'))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidResourcePath,
                    $"Resource path '{rawPath}' must start with '/'.");
            }

            if (trimmed == "/")
            {
                return new ResourcePath("/", Array.Empty<string>());
            }

            string withoutEdgeSlashes = trimmed.TrimEnd('/');
            string[] parts = withoutEdgeSlashes.Substring(1).Split('/');

            foreach (string part in parts)
            {
                if (string.IsNullOrWhiteSpace(part) || part.Contains('*') || part.Contains('?'))
                {
                    throw new AuthorizationPolicyException(
                        PolicyErrorCode.InvalidResourcePath,
                        $"Invalid segment '{part}' in resource path '{rawPath}'.");
                }
            }

            string[] normalized = parts.Select(p => p.Trim()).ToArray();
            return new ResourcePath("/" + string.Join("/", normalized), normalized);
        }

        /// <summary>
        /// Returns true when this path is a strict ancestor of <paramref name="other"/>.
        /// </summary>
        public bool IsAncestorOf(ResourcePath other)
        {
            if (Depth >= other.Depth)
            {
                return false;
            }

            for (int i = 0; i < Depth; i++)
            {
                if (!string.Equals(_segments[i], other._segments[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Appends a child segment and returns the resulting resource path.
        /// </summary>
        public ResourcePath Append(string childSegment)
        {
            if (string.IsNullOrWhiteSpace(childSegment) || childSegment.Contains('/'))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidResourcePath,
                    $"Child segment '{childSegment}' must be non-empty and cannot contain '/'.");
            }

            return Parse(IsRoot ? $"/{childSegment.Trim()}" : $"{CanonicalPath}/{childSegment.Trim()}");
        }

        /// <summary>
        /// Matches this concrete resource path against a glob pattern supporting '*' (one segment)
        /// and '**' (zero or more segments).
        /// </summary>
        public bool MatchesPattern(string globPattern)
        {
            string[] patternSegments = ParsePatternSegments(globPattern);
            string[] targetSegments = _segments ?? Array.Empty<string>();
            return PatternSubsumesRecursive(patternSegments, 0, targetSegments, 0);
        }

        internal static string[] ParsePatternSegments(string globPattern)
        {
            if (string.IsNullOrWhiteSpace(globPattern) || !globPattern.Trim().StartsWith('/'))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidPattern,
                    $"Resource glob pattern '{globPattern}' must start with '/'.");
            }

            string trimmed = globPattern.Trim();
            if (trimmed == "/")
            {
                return Array.Empty<string>();
            }

            string[] segments = trimmed.TrimEnd('/').Substring(1).Split('/');
            foreach (string segment in segments)
            {
                if (string.IsNullOrWhiteSpace(segment))
                {
                    throw new AuthorizationPolicyException(
                        PolicyErrorCode.InvalidPattern,
                        $"Resource glob pattern '{globPattern}' contains an empty segment.");
                }
            }

            return segments;
        }

        internal static bool PatternCovers(string broaderPattern, string narrowerPattern)
        {
            string[] broader = ParsePatternSegments(broaderPattern);
            string[] narrower = ParsePatternSegments(narrowerPattern);
            return PatternSubsumesRecursive(broader, 0, narrower, 0);
        }

        private static bool PatternSubsumesRecursive(string[] broader, int bIdx, string[] narrower, int nIdx)
        {
            while (bIdx < broader.Length)
            {
                string pat = broader[bIdx];
                if (pat == "**")
                {
                    // Collapse consecutive '**' wildcards so backtracking stays linear-friendly.
                    while (bIdx + 1 < broader.Length && broader[bIdx + 1] == "**")
                    {
                        bIdx++;
                    }

                    if (bIdx == broader.Length - 1)
                    {
                        return true;
                    }

                    for (int advance = nIdx; advance <= narrower.Length; advance++)
                    {
                        if (PatternSubsumesRecursive(broader, bIdx + 1, narrower, advance))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                if (nIdx >= narrower.Length || narrower[nIdx] == "**")
                {
                    return false;
                }

                bool segmentCovered =
                    string.Equals(pat, narrower[nIdx], StringComparison.OrdinalIgnoreCase) ||
                    pat == "*" ||
                    (!narrower[nIdx].Contains('*') && SegmentWildcardMatch(pat, narrower[nIdx]));

                if (!segmentCovered)
                {
                    return false;
                }

                bIdx++;
                nIdx++;
            }

            return nIdx == narrower.Length;
        }

        private static bool SegmentWildcardMatch(string pattern, string segment)
        {
            if (pattern == "*")
            {
                return true;
            }

            if (!pattern.Contains('*'))
            {
                return string.Equals(pattern, segment, StringComparison.OrdinalIgnoreCase);
            }

            // Single-segment wildcard DP for patterns like "svc-*" or "*-prod".
            int m = pattern.Length;
            int n = segment.Length;
            bool[,] dp = new bool[m + 1, n + 1];
            dp[0, 0] = true;

            for (int i = 1; i <= m; i++)
            {
                if (pattern[i - 1] == '*')
                {
                    dp[i, 0] = dp[i - 1, 0];
                }
            }

            for (int i = 1; i <= m; i++)
            {
                for (int j = 1; j <= n; j++)
                {
                    if (pattern[i - 1] == '*')
                    {
                        dp[i, j] = dp[i - 1, j] || dp[i, j - 1];
                    }
                    else if (char.ToUpperInvariant(pattern[i - 1]) == char.ToUpperInvariant(segment[j - 1]))
                    {
                        dp[i, j] = dp[i - 1, j - 1];
                    }
                }
            }

            return dp[m, n];
        }

        public bool Equals(ResourcePath other)
        {
            return string.Equals(CanonicalPath, other.CanonicalPath, StringComparison.OrdinalIgnoreCase);
        }

        public override bool Equals(object obj) => obj is ResourcePath other && Equals(other);

        public override int GetHashCode()
        {
            return StringComparer.OrdinalIgnoreCase.GetHashCode(CanonicalPath ?? "/");
        }

        public int CompareTo(ResourcePath other)
        {
            return StringComparer.OrdinalIgnoreCase.Compare(CanonicalPath ?? "/", other.CanonicalPath ?? "/");
        }

        public override string ToString() => CanonicalPath ?? "/";

        public static bool operator ==(ResourcePath left, ResourcePath right) => left.Equals(right);
        public static bool operator !=(ResourcePath left, ResourcePath right) => !left.Equals(right);
        public static bool operator <(ResourcePath left, ResourcePath right) => left.CompareTo(right) < 0;
        public static bool operator >(ResourcePath left, ResourcePath right) => left.CompareTo(right) > 0;
        public static ResourcePath operator /(ResourcePath parent, string child) => parent.Append(child);
    }

    /// <summary>
    /// Comparable precedence score used to order rule evaluation and diagnostics.
    /// Higher score indicates higher specificity/priority.
    /// </summary>
    public readonly record struct PolicyPrecedence(int Weight) : IComparable<PolicyPrecedence>
    {
        public int CompareTo(PolicyPrecedence other) => Weight.CompareTo(other.Weight);

        public static PolicyPrecedence operator +(PolicyPrecedence left, int boost) => new(left.Weight + boost);
        public static bool operator <(PolicyPrecedence left, PolicyPrecedence right) => left.Weight < right.Weight;
        public static bool operator >(PolicyPrecedence left, PolicyPrecedence right) => left.Weight > right.Weight;
    }

    /// <summary>
    /// Immutable evaluation context describing who is attempting which action on what resource.
    /// </summary>
    public sealed record AccessContext(
        string SubjectId,
        SubjectKind SubjectKind,
        IReadOnlyCollection<string> DirectRoles,
        ResourcePath Resource,
        ResourceAction Action,
        IReadOnlyDictionary<string, string> Attributes,
        DateTime RequestTimeUtc);

    /// <summary>
    /// Provenance record describing how a single rule evaluated against an <see cref="AccessContext"/>.
    /// </summary>
    public sealed record DecisionTraceStep(
        string RuleId,
        string RuleKind,
        PolicyEffect Effect,
        bool Matched,
        string Reason);

    /// <summary>
    /// Complete authorization evaluation result including trace steps and effective roles.
    /// </summary>
    public sealed record AuthorizationDecision(
        DecisionOutcome Outcome,
        bool IsAllowed,
        string DecidingRuleId,
        IReadOnlyCollection<string> EffectiveRoles,
        IReadOnlyList<DecisionTraceStep> TraceSteps,
        bool ServedFromCache,
        DateTime EvaluatedAtUtc);

    /// <summary>
    /// Structured audit event emitted for every authorization evaluation or lifecycle alert.
    /// </summary>
    public sealed record PolicyAuditEvent(
        DateTime TimestampUtc,
        string SubjectId,
        ResourcePath Resource,
        ResourceAction Action,
        DecisionOutcome Outcome,
        string DecidingRuleId,
        string RiskClassification);

    /// <summary>
    /// Per-rule utilization summary computed during diagnostics analysis.
    /// </summary>
    public sealed record RuleUsageSummary(
        string RuleId,
        PolicyEffect Effect,
        string ResourcePattern,
        long MatchCount,
        bool IsPotentiallyShadowed);

    /// <summary>
    /// Aggregated policy engine diagnostics report exposed via covariant diagnostics interface.
    /// </summary>
    public sealed record PolicyDiagnosticsReport(
        int TotalRuleCount,
        int AllowRuleCount,
        int DenyRuleCount,
        int ActiveLeaseCount,
        int ExpiredLeaseCount,
        long TotalEvaluations,
        long CacheHits,
        long ExplicitDenyCount,
        IReadOnlyList<RuleUsageSummary> RuleSummaries);

    /// <summary>
    /// Event arguments raised when an explicit deny triggers or a JIT lease expires.
    /// </summary>
    public sealed class PolicyAlertEventArgs : EventArgs
    {
        public PolicyAlertEventArgs(
            string ruleId,
            string subjectId,
            ResourcePath resource,
            ResourceAction action,
            string details)
        {
            RuleId = ruleId;
            SubjectId = subjectId;
            Resource = resource;
            Action = action;
            Details = details;
        }

        public string RuleId { get; }
        public string SubjectId { get; }
        public ResourcePath Resource { get; }
        public ResourceAction Action { get; }
        public string Details { get; }
    }

    /// <summary>
    /// Domain-specific exception thrown for invalid paths, cyclic role graphs, or rule registration errors.
    /// </summary>
    public sealed class AuthorizationPolicyException : Exception
    {
        public AuthorizationPolicyException(PolicyErrorCode errorCode, string message)
            : base(message)
        {
            ErrorCode = errorCode;
        }

        public PolicyErrorCode ErrorCode { get; }
    }

    #endregion

    #region Interfaces, Generic Variance & ABAC Condition AST

    /// <summary>
    /// Specification AST node for attribute-based authorization conditions.
    /// </summary>
    public interface IPolicyCondition
    {
        bool Evaluate(AccessContext context, out string explanation);
        string Describe();
    }

    /// <summary>
    /// Resolves transitive role memberships and enforces acyclic role graphs.
    /// </summary>
    public interface IRoleHierarchyResolver
    {
        void AddRoleInheritance(string childRole, string parentRole);
        IReadOnlyCollection<string> ExpandRoles(IEnumerable<string> directRoles);
    }

    /// <summary>
    /// Caching strategy for repeated authorization checks.
    /// </summary>
    public interface IAuthorizationCache
    {
        bool TryGet(string cacheKey, DateTime nowUtc, out AuthorizationDecision decision);
        void Set(string cacheKey, AuthorizationDecision decision, DateTime nowUtc);
        void InvalidateAll();
    }

    /// <summary>
    /// Contravariant audit observer capable of consuming <typeparamref name="TEvent"/> or a base type.
    /// </summary>
    public interface IAccessAuditObserver<in TEvent>
    {
        void OnAudit(TEvent auditEvent);
    }

    /// <summary>
    /// Covariant diagnostics provider returning read-only policy reports.
    /// </summary>
    public interface IPolicyDiagnosticsProvider<out TReport>
    {
        TReport BuildDiagnosticsReport();
    }

    /// <summary>
    /// Fluent combinators for composing ABAC condition trees.
    /// </summary>
    public static class PolicyConditionExtensions
    {
        public static IPolicyCondition And(this IPolicyCondition left, IPolicyCondition right)
        {
            return new AllOfCondition(left, right);
        }

        public static IPolicyCondition Or(this IPolicyCondition left, IPolicyCondition right)
        {
            return new AnyOfCondition(left, right);
        }

        public static IPolicyCondition Not(this IPolicyCondition inner)
        {
            return new NotCondition(inner);
        }
    }

    public sealed class AlwaysTrueCondition : IPolicyCondition
    {
        public static readonly AlwaysTrueCondition Instance = new();

        private AlwaysTrueCondition() { }

        public bool Evaluate(AccessContext context, out string explanation)
        {
            explanation = "unconditional";
            return true;
        }

        public string Describe() => "TRUE";
    }

    public sealed class AllOfCondition : IPolicyCondition
    {
        private readonly IReadOnlyList<IPolicyCondition> _children;

        public AllOfCondition(params IPolicyCondition[] children)
        {
            if (children == null || children.Length == 0 || children.Any(c => c == null))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidCondition,
                    "AllOfCondition requires at least one non-null child condition.");
            }

            _children = children.ToArray();
        }

        public bool Evaluate(AccessContext context, out string explanation)
        {
            var reasons = new List<string>(_children.Count);
            foreach (IPolicyCondition child in _children)
            {
                if (!child.Evaluate(context, out string childReason))
                {
                    explanation = $"AND failed at ({childReason})";
                    return false;
                }

                reasons.Add(childReason);
            }

            explanation = string.Join(" AND ", reasons);
            return true;
        }

        public string Describe() => "(" + string.Join(" && ", _children.Select(c => c.Describe())) + ")";
    }

    public sealed class AnyOfCondition : IPolicyCondition
    {
        private readonly IReadOnlyList<IPolicyCondition> _children;

        public AnyOfCondition(params IPolicyCondition[] children)
        {
            if (children == null || children.Length == 0 || children.Any(c => c == null))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidCondition,
                    "AnyOfCondition requires at least one non-null child condition.");
            }

            _children = children.ToArray();
        }

        public bool Evaluate(AccessContext context, out string explanation)
        {
            var failures = new List<string>(_children.Count);
            foreach (IPolicyCondition child in _children)
            {
                if (child.Evaluate(context, out string childReason))
                {
                    explanation = $"OR satisfied by ({childReason})";
                    return true;
                }

                failures.Add(childReason);
            }

            explanation = "OR failed: [" + string.Join("; ", failures) + "]";
            return false;
        }

        public string Describe() => "(" + string.Join(" || ", _children.Select(c => c.Describe())) + ")";
    }

    public sealed class NotCondition : IPolicyCondition
    {
        private readonly IPolicyCondition _inner;

        public NotCondition(IPolicyCondition inner)
        {
            _inner = inner ?? throw new AuthorizationPolicyException(
                PolicyErrorCode.InvalidCondition,
                "NotCondition requires a non-null inner condition.");
        }

        public bool Evaluate(AccessContext context, out string explanation)
        {
            bool innerResult = _inner.Evaluate(context, out string innerReason);
            explanation = $"NOT({innerReason}) => {!innerResult}";
            return !innerResult;
        }

        public string Describe() => $"!({_inner.Describe()})";
    }

    public sealed class AttributeEqualsCondition : IPolicyCondition
    {
        private readonly string _attributeKey;
        private readonly string _expectedValue;

        public AttributeEqualsCondition(string attributeKey, string expectedValue)
        {
            if (string.IsNullOrWhiteSpace(attributeKey))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidCondition,
                    "Attribute key cannot be empty.");
            }

            _attributeKey = attributeKey.Trim();
            _expectedValue = expectedValue ?? string.Empty;
        }

        public bool Evaluate(AccessContext context, out string explanation)
        {
            if (context.Attributes != null &&
                context.Attributes.TryGetValue(_attributeKey, out string actual) &&
                string.Equals(actual, _expectedValue, StringComparison.OrdinalIgnoreCase))
            {
                explanation = $"{_attributeKey}=={_expectedValue}";
                return true;
            }

            string observed = context.Attributes != null && context.Attributes.TryGetValue(_attributeKey, out string val)
                ? val
                : "<missing>";
            explanation = $"{_attributeKey} expected '{_expectedValue}', got '{observed}'";
            return false;
        }

        public string Describe() => $"{_attributeKey} == '{_expectedValue}'";
    }

    public sealed class AttributeInSetCondition : IPolicyCondition
    {
        private readonly string _attributeKey;
        private readonly HashSet<string> _allowedValues;

        public AttributeInSetCondition(string attributeKey, IEnumerable<string> allowedValues)
        {
            if (string.IsNullOrWhiteSpace(attributeKey))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidCondition,
                    "Attribute key cannot be empty.");
            }

            _attributeKey = attributeKey.Trim();
            _allowedValues = new HashSet<string>(
                allowedValues ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);

            if (_allowedValues.Count == 0)
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidCondition,
                    "AttributeInSetCondition requires at least one allowed value.");
            }
        }

        public bool Evaluate(AccessContext context, out string explanation)
        {
            if (context.Attributes != null &&
                context.Attributes.TryGetValue(_attributeKey, out string actual) &&
                _allowedValues.Contains(actual))
            {
                explanation = $"{_attributeKey}='{actual}' in allowed set";
                return true;
            }

            explanation = $"{_attributeKey} not in [{string.Join(", ", _allowedValues)}]";
            return false;
        }

        public string Describe() => $"{_attributeKey} IN {{{string.Join(",", _allowedValues)}}}";
    }

    public sealed class TimeWindowCondition : IPolicyCondition
    {
        private readonly TimeSpan _startUtc;
        private readonly TimeSpan _endUtc;

        public TimeWindowCondition(TimeSpan startUtc, TimeSpan endUtc)
        {
            _startUtc = startUtc;
            _endUtc = endUtc;
        }

        public bool Evaluate(AccessContext context, out string explanation)
        {
            TimeSpan tod = context.RequestTimeUtc.TimeOfDay;
            bool inWindow = _startUtc <= _endUtc
                ? tod >= _startUtc && tod <= _endUtc
                : tod >= _startUtc || tod <= _endUtc;

            explanation = inWindow
                ? $"time {tod:hh\\:mm} within [{_startUtc:hh\\:mm}-{_endUtc:hh\\:mm}]"
                : $"time {tod:hh\\:mm} outside [{_startUtc:hh\\:mm}-{_endUtc:hh\\:mm}]";
            return inWindow;
        }

        public string Describe() => $"UTC_TIME in [{_startUtc:hh\\:mm}..{_endUtc:hh\\:mm}]";
    }

    public sealed class NumericThresholdCondition : IPolicyCondition
    {
        private readonly string _attributeKey;
        private readonly double _maxInclusive;

        public NumericThresholdCondition(string attributeKey, double maxInclusive)
        {
            if (string.IsNullOrWhiteSpace(attributeKey))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidCondition,
                    "Attribute key cannot be empty.");
            }

            _attributeKey = attributeKey.Trim();
            _maxInclusive = maxInclusive;
        }

        public bool Evaluate(AccessContext context, out string explanation)
        {
            if (context.Attributes != null &&
                context.Attributes.TryGetValue(_attributeKey, out string raw) &&
                double.TryParse(raw, out double parsed) &&
                parsed <= _maxInclusive)
            {
                explanation = $"{_attributeKey}={parsed:0.##} <= {_maxInclusive:0.##}";
                return true;
            }

            explanation = $"{_attributeKey} failed threshold <= {_maxInclusive:0.##}";
            return false;
        }

        public string Describe() => $"{_attributeKey} <= {_maxInclusive:0.##}";
    }

    #endregion

    #region Role Graph, Decision Cache & Telemetry Sink Implementations

    /// <summary>
    /// Directed acyclic role hierarchy resolver supporting transitive role inheritance
    /// and proactive cycle detection via DFS coloring.
    /// </summary>
    public sealed class DirectedRoleHierarchyResolver : IRoleHierarchyResolver
    {
        private readonly Dictionary<string, HashSet<string>> _parentsByRole =
            new(StringComparer.OrdinalIgnoreCase);

        public void AddRoleInheritance(string childRole, string parentRole)
        {
            if (string.IsNullOrWhiteSpace(childRole) || string.IsNullOrWhiteSpace(parentRole))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.RoleCycleDetected,
                    "Role names in inheritance edges cannot be empty.");
            }

            string child = childRole.Trim();
            string parent = parentRole.Trim();

            if (string.Equals(child, parent, StringComparison.OrdinalIgnoreCase))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.RoleCycleDetected,
                    $"Self-inheritance detected for role '{child}'.");
            }

            if (!_parentsByRole.TryGetValue(child, out HashSet<string> parents))
            {
                parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _parentsByRole[child] = parents;
            }

            if (parents.Add(parent) && HasPath(parent, child))
            {
                parents.Remove(parent);
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.RoleCycleDetected,
                    $"Adding '{child} -> {parent}' would create a cycle in the role hierarchy.");
            }
        }

        public IReadOnlyCollection<string> ExpandRoles(IEnumerable<string> directRoles)
        {
            var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();

            if (directRoles != null)
            {
                foreach (string role in directRoles)
                {
                    if (!string.IsNullOrWhiteSpace(role) && expanded.Add(role.Trim()))
                    {
                        queue.Enqueue(role.Trim());
                    }
                }
            }

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                if (_parentsByRole.TryGetValue(current, out HashSet<string> parents))
                {
                    foreach (string parent in parents)
                    {
                        if (expanded.Add(parent))
                        {
                            queue.Enqueue(parent);
                        }
                    }
                }
            }

            return expanded.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private bool HasPath(string start, string target)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>();
            stack.Push(start);

            while (stack.Count > 0)
            {
                string current = stack.Pop();
                if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!visited.Add(current))
                {
                    continue;
                }

                if (_parentsByRole.TryGetValue(current, out HashSet<string> next))
                {
                    foreach (string parent in next)
                    {
                        stack.Push(parent);
                    }
                }
            }

            return false;
        }
    }

    public sealed class NoOpAuthorizationCache : IAuthorizationCache
    {
        public bool TryGet(string cacheKey, DateTime nowUtc, out AuthorizationDecision decision)
        {
            decision = null;
            return false;
        }

        public void Set(string cacheKey, AuthorizationDecision decision, DateTime nowUtc) { }

        public void InvalidateAll() { }
    }

    public sealed class TtlDecisionCache : IAuthorizationCache
    {
        private readonly TimeSpan _ttl;
        private readonly Dictionary<string, (AuthorizationDecision Decision, DateTime ExpiresAtUtc)> _entries = new();

        public TtlDecisionCache(TimeSpan ttl)
        {
            _ttl = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromSeconds(30);
        }

        public bool TryGet(string cacheKey, DateTime nowUtc, out AuthorizationDecision decision)
        {
            if (_entries.TryGetValue(cacheKey, out var entry))
            {
                if (nowUtc <= entry.ExpiresAtUtc)
                {
                    decision = entry.Decision with { ServedFromCache = true };
                    return true;
                }

                _entries.Remove(cacheKey);
            }

            decision = null;
            return false;
        }

        public void Set(string cacheKey, AuthorizationDecision decision, DateTime nowUtc)
        {
            _entries[cacheKey] = (decision, nowUtc + _ttl);
        }

        public void InvalidateAll() => _entries.Clear();
    }

    /// <summary>
    /// Audit sink implementing contravariant <see cref="IAccessAuditObserver{TEvent}"/> at <see cref="object"/>,
    /// allowing assignment to <see cref="IAccessAuditObserver{PolicyAuditEvent}"/>.
    /// </summary>
    public sealed class InMemoryAuditTrailSink : IAccessAuditObserver<object>
    {
        private readonly List<object> _events = new();

        public IReadOnlyList<object> Events => _events;

        public void OnAudit(object auditEvent)
        {
            if (auditEvent != null)
            {
                _events.Add(auditEvent);
            }
        }
    }

    #endregion

    #region Polymorphic AuthorizationRule Hierarchy

    /// <summary>
    /// Abstract base class for all authorization rules evaluated by the engine.
    /// Implements template evaluation flow and deterministic specificity ordering.
    /// </summary>
    public abstract class AuthorizationRule : IComparable<AuthorizationRule>
    {
        private readonly HashSet<ResourceAction> _actions;

        protected AuthorizationRule(
            string ruleId,
            PolicyEffect effect,
            string resourcePattern,
            IEnumerable<ResourceAction> actions,
            IPolicyCondition condition = null,
            PolicyPrecedence? customPrecedence = null)
        {
            if (string.IsNullOrWhiteSpace(ruleId))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.DuplicateRuleId,
                    "RuleId cannot be null or empty.");
            }

            ResourcePath.ParsePatternSegments(resourcePattern);

            RuleId = ruleId.Trim();
            Effect = effect;
            ResourcePattern = resourcePattern.Trim();
            _actions = new HashSet<ResourceAction>(actions ?? Array.Empty<ResourceAction>());
            Condition = condition ?? AlwaysTrueCondition.Instance;

            int baseWeight = ComputePatternSpecificity(ResourcePattern) + (effect == PolicyEffect.Deny ? 1000 : 0);
            Precedence = customPrecedence ?? new PolicyPrecedence(baseWeight);
        }

        public string RuleId { get; }
        public PolicyEffect Effect { get; }
        public string ResourcePattern { get; }
        public IReadOnlyCollection<ResourceAction> Actions => _actions;
        public IPolicyCondition Condition { get; }
        public PolicyPrecedence Precedence { get; }

        public abstract string RuleKind { get; }

        public DecisionTraceStep Evaluate(
            AccessContext context,
            IReadOnlyCollection<string> effectiveRoles,
            out bool leaseExpired)
        {
            leaseExpired = false;

            if (!_actions.Contains(context.Action))
            {
                return new DecisionTraceStep(RuleId, RuleKind, Effect, false, $"Action {context.Action} not covered");
            }

            if (!context.Resource.MatchesPattern(ResourcePattern))
            {
                return new DecisionTraceStep(RuleId, RuleKind, Effect, false, $"Resource {context.Resource} does not match '{ResourcePattern}'");
            }

            if (!MatchesPrincipalAndLease(context, effectiveRoles, out string principalReason, out leaseExpired))
            {
                return new DecisionTraceStep(RuleId, RuleKind, Effect, false, principalReason);
            }

            if (!Condition.Evaluate(context, out string conditionReason))
            {
                return new DecisionTraceStep(RuleId, RuleKind, Effect, false, $"Condition failed: {conditionReason}");
            }

            return new DecisionTraceStep(RuleId, RuleKind, Effect, true, $"{principalReason}; {conditionReason}");
        }

        protected abstract bool MatchesPrincipalAndLease(
            AccessContext context,
            IReadOnlyCollection<string> effectiveRoles,
            out string reason,
            out bool leaseExpired);

        public abstract string Summarize();

        public int CompareTo(AuthorizationRule other)
        {
            if (other == null) return -1;
            int precedenceCmp = other.Precedence.CompareTo(Precedence);
            return precedenceCmp != 0
                ? precedenceCmp
                : string.Compare(RuleId, other.RuleId, StringComparison.OrdinalIgnoreCase);
        }

        private static int ComputePatternSpecificity(string pattern)
        {
            string[] segments = ResourcePath.ParsePatternSegments(pattern);
            int score = 0;
            foreach (string seg in segments)
            {
                if (seg == "**") score += 1;
                else if (seg.Contains('*')) score += 5;
                else score += 10;
            }

            return score;
        }
    }

    /// <summary>
    /// RBAC rule matching subjects carrying at least one required role (including inherited roles).
    /// </summary>
    public class RoleBasedRule : AuthorizationRule
    {
        private readonly HashSet<string> _requiredRoles;

        public RoleBasedRule(
            string ruleId,
            PolicyEffect effect,
            string resourcePattern,
            IEnumerable<ResourceAction> actions,
            IEnumerable<string> requiredRoles,
            IPolicyCondition condition = null)
            : base(ruleId, effect, resourcePattern, actions, condition)
        {
            _requiredRoles = new HashSet<string>(
                requiredRoles ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
        }

        public IReadOnlyCollection<string> RequiredRoles => _requiredRoles;

        public override string RuleKind => "RBAC";

        protected override bool MatchesPrincipalAndLease(
            AccessContext context,
            IReadOnlyCollection<string> effectiveRoles,
            out string reason,
            out bool leaseExpired)
        {
            leaseExpired = false;
            string matchedRole = effectiveRoles.FirstOrDefault(r => _requiredRoles.Contains(r));
            if (matchedRole == null)
            {
                reason = $"Subject lacks required role [{string.Join(", ", _requiredRoles)}]";
                return false;
            }

            reason = $"Matched role '{matchedRole}'";
            return true;
        }

        public override string Summarize()
        {
            return $"[{RuleId}] {Effect} RBAC roles=({string.Join("|", _requiredRoles)}) on '{ResourcePattern}'";
        }
    }

    /// <summary>
    /// Pure ABAC rule targeting specific principal kinds (e.g. WorkloadIdentity, ServiceAccount)
    /// driven by an ABAC condition AST.
    /// </summary>
    public class AttributePolicyRule : AuthorizationRule
    {
        private readonly HashSet<SubjectKind> _allowedSubjectKinds;

        public AttributePolicyRule(
            string ruleId,
            PolicyEffect effect,
            string resourcePattern,
            IEnumerable<ResourceAction> actions,
            IEnumerable<SubjectKind> allowedSubjectKinds,
            IPolicyCondition condition)
            : base(ruleId, effect, resourcePattern, actions, condition)
        {
            _allowedSubjectKinds = new HashSet<SubjectKind>(
                allowedSubjectKinds ?? Enum.GetValues<SubjectKind>());
        }

        public IReadOnlyCollection<SubjectKind> AllowedSubjectKinds => _allowedSubjectKinds;

        public override string RuleKind => "ABAC";

        protected override bool MatchesPrincipalAndLease(
            AccessContext context,
            IReadOnlyCollection<string> effectiveRoles,
            out string reason,
            out bool leaseExpired)
        {
            leaseExpired = false;
            if (!_allowedSubjectKinds.Contains(context.SubjectKind))
            {
                reason = $"SubjectKind {context.SubjectKind} excluded";
                return false;
            }

            reason = $"ABAC matched {context.SubjectKind}";
            return true;
        }

        public override string Summarize()
        {
            return $"[{RuleId}] {Effect} ABAC kinds=({string.Join("|", _allowedSubjectKinds)}) when {Condition.Describe()}";
        }
    }

    /// <summary>
    /// Sealed Just-In-Time (JIT) elevation lease granting temporary access to a specific subject
    /// until <see cref="ExpiresAtUtc"/>, with audit justification.
    /// </summary>
    public sealed class TemporaryElevationLeaseRule : AuthorizationRule
    {
        public TemporaryElevationLeaseRule(
            string ruleId,
            string granteeSubjectId,
            string resourcePattern,
            IEnumerable<ResourceAction> actions,
            DateTime issuedAtUtc,
            DateTime expiresAtUtc,
            string ticketReference,
            IPolicyCondition condition = null)
            : base(
                ruleId,
                PolicyEffect.Allow,
                resourcePattern,
                actions,
                condition,
                new PolicyPrecedence(500))
        {
            if (string.IsNullOrWhiteSpace(granteeSubjectId))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidLeaseWindow,
                    "GranteeSubjectId cannot be empty.");
            }

            if (expiresAtUtc <= issuedAtUtc)
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.InvalidLeaseWindow,
                    $"Lease '{ruleId}' expiry ({expiresAtUtc:O}) must be after issued time ({issuedAtUtc:O}).");
            }

            GranteeSubjectId = granteeSubjectId.Trim();
            IssuedAtUtc = issuedAtUtc;
            ExpiresAtUtc = expiresAtUtc;
            TicketReference = string.IsNullOrWhiteSpace(ticketReference) ? "JIT-UNSPECIFIED" : ticketReference.Trim();
        }

        public string GranteeSubjectId { get; }
        public DateTime IssuedAtUtc { get; }
        public DateTime ExpiresAtUtc { get; }
        public string TicketReference { get; }

        public override string RuleKind => "JIT-Lease";

        public bool IsExpiredAt(DateTime timestampUtc) => timestampUtc > ExpiresAtUtc;

        protected override bool MatchesPrincipalAndLease(
            AccessContext context,
            IReadOnlyCollection<string> effectiveRoles,
            out string reason,
            out bool leaseExpired)
        {
            if (!string.Equals(context.SubjectId, GranteeSubjectId, StringComparison.OrdinalIgnoreCase))
            {
                leaseExpired = false;
                reason = $"Lease belongs to '{GranteeSubjectId}', not '{context.SubjectId}'";
                return false;
            }

            if (context.RequestTimeUtc < IssuedAtUtc || IsExpiredAt(context.RequestTimeUtc))
            {
                leaseExpired = true;
                reason = $"JIT lease '{TicketReference}' expired at {ExpiresAtUtc:yyyy-MM-dd HH:mm:ss}Z";
                return false;
            }

            leaseExpired = false;
            reason = $"Active JIT lease '{TicketReference}' (until {ExpiresAtUtc:HH:mm:ss}Z)";
            return true;
        }

        public override string Summarize()
        {
            return $"[{RuleId}] JIT-Allow subject={GranteeSubjectId} ticket={TicketReference} expires={ExpiresAtUtc:yyyy-MM-dd HH:mm}Z";
        }
    }

    #endregion

    #region Resource Pattern Trie & Authorization Policy Engine

    /// <summary>
    /// Prefix trie indexing authorization rules by their leading concrete resource path segments.
    /// Rules containing wildcards branch early into wildcard buckets, keeping candidate lookup fast.
    /// </summary>
    internal sealed class ResourcePatternTrie
    {
        private sealed class TrieNode
        {
            public Dictionary<string, TrieNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<AuthorizationRule> WildcardRules { get; } = new();
            public List<AuthorizationRule> ExactOrSubtreeRules { get; } = new();
        }

        private readonly TrieNode _root = new();

        public void Insert(AuthorizationRule rule)
        {
            string[] segments = ResourcePath.ParsePatternSegments(rule.ResourcePattern);
            TrieNode current = _root;

            foreach (string seg in segments)
            {
                if (seg.Contains('*'))
                {
                    current.WildcardRules.Add(rule);
                    return;
                }

                if (!current.Children.TryGetValue(seg, out TrieNode next))
                {
                    next = new TrieNode();
                    current.Children[seg] = next;
                }

                current = next;
            }

            current.ExactOrSubtreeRules.Add(rule);
        }

        public void Remove(AuthorizationRule rule)
        {
            RemoveFromNode(_root, rule);
        }

        public IReadOnlyList<AuthorizationRule> FindCandidates(ResourcePath resource)
        {
            var results = new List<AuthorizationRule>();
            TrieNode current = _root;

            results.AddRange(current.WildcardRules);
            foreach (string segment in resource.Segments)
            {
                if (!current.Children.TryGetValue(segment, out TrieNode next))
                {
                    return results;
                }

                current = next;
                results.AddRange(current.WildcardRules);
            }

            results.AddRange(current.ExactOrSubtreeRules);
            return results;
        }

        private static void RemoveFromNode(TrieNode node, AuthorizationRule rule)
        {
            node.WildcardRules.Remove(rule);
            node.ExactOrSubtreeRules.Remove(rule);
            foreach (TrieNode child in node.Children.Values)
            {
                RemoveFromNode(child, rule);
            }
        }
    }

    /// <summary>
    /// Core Policy Engine combining hierarchical trie candidate indexing, RBAC role graph expansion,
    /// ABAC condition AST evaluation, explicit-deny precedence, caching, custom indexers,
    /// effective-permission iterators, and LINQ diagnostics.
    /// </summary>
    public sealed class AuthorizationPolicyEngine :
        IEnumerable<AuthorizationRule>,
        IPolicyDiagnosticsProvider<PolicyDiagnosticsReport>
    {
        private readonly Dictionary<string, AuthorizationRule> _rulesById =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly ResourcePatternTrie _patternTrie = new();
        private readonly Dictionary<string, long> _matchCounts =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly IRoleHierarchyResolver _roleResolver;
        private readonly IAuthorizationCache _cache;
        private readonly IAccessAuditObserver<PolicyAuditEvent> _auditObserver;

        private long _totalEvaluations;
        private long _cacheHits;
        private long _explicitDenyCount;

        public AuthorizationPolicyEngine(
            IRoleHierarchyResolver roleResolver = null,
            IAuthorizationCache cache = null,
            IAccessAuditObserver<PolicyAuditEvent> auditObserver = null)
        {
            _roleResolver = roleResolver ?? new DirectedRoleHierarchyResolver();
            _cache = cache ?? new NoOpAuthorizationCache();
            _auditObserver = auditObserver;
        }

        public event EventHandler<PolicyAlertEventArgs> AccessEvaluated;
        public event EventHandler<PolicyAlertEventArgs> ExplicitDenyTriggered;
        public event EventHandler<PolicyAlertEventArgs> LeaseExpired;

        public int RuleCount => _rulesById.Count;

        /// <summary>
        /// Custom indexer retrieving a registered rule by its unique ID.
        /// </summary>
        public AuthorizationRule this[string ruleId]
        {
            get
            {
                if (string.IsNullOrWhiteSpace(ruleId) || !_rulesById.TryGetValue(ruleId.Trim(), out AuthorizationRule rule))
                {
                    throw new AuthorizationPolicyException(
                        PolicyErrorCode.RuleNotFound,
                        $"Authorization rule '{ruleId}' was not found.");
                }

                return rule;
            }
        }

        /// <summary>
        /// Custom indexer returning all rules whose resource glob matches <paramref name="resourcePath"/>,
        /// sorted by deterministic evaluation precedence.
        /// </summary>
        public IReadOnlyList<AuthorizationRule> this[ResourcePath resourcePath]
        {
            get
            {
                return _patternTrie
                    .FindCandidates(resourcePath)
                    .Where(rule => resourcePath.MatchesPattern(rule.ResourcePattern))
                    .OrderBy(r => r)
                    .ToArray();
            }
        }

        public void AddRule(AuthorizationRule rule)
        {
            if (rule == null)
            {
                throw new ArgumentNullException(nameof(rule));
            }

            if (_rulesById.ContainsKey(rule.RuleId))
            {
                throw new AuthorizationPolicyException(
                    PolicyErrorCode.DuplicateRuleId,
                    $"A rule with ID '{rule.RuleId}' is already registered.");
            }

            _rulesById[rule.RuleId] = rule;
            _matchCounts[rule.RuleId] = 0;
            _patternTrie.Insert(rule);
            _cache.InvalidateAll();
        }

        public bool RemoveRule(string ruleId)
        {
            if (string.IsNullOrWhiteSpace(ruleId) || !_rulesById.TryGetValue(ruleId.Trim(), out AuthorizationRule rule))
            {
                return false;
            }

            _rulesById.Remove(rule.RuleId);
            _patternTrie.Remove(rule);
            _cache.InvalidateAll();
            return true;
        }

        /// <summary>
        /// Evaluates an access request using deterministic Explicit Deny &gt; Explicit Allow &gt; Implicit Deny
        /// semantics and records a complete per-rule trace.
        /// </summary>
        public AuthorizationDecision Evaluate(AccessContext context)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            _totalEvaluations++;
            IReadOnlyCollection<string> effectiveRoles = _roleResolver.ExpandRoles(context.DirectRoles);
            string cacheKey = BuildCacheKey(context, effectiveRoles);

            if (_cache.TryGet(cacheKey, context.RequestTimeUtc, out AuthorizationDecision cached))
            {
                _cacheHits++;
                return cached;
            }

            List<AuthorizationRule> candidates = _patternTrie
                .FindCandidates(context.Resource)
                .OrderBy(r => r)
                .ToList();

            var traceSteps = new List<DecisionTraceStep>(candidates.Count);
            AuthorizationRule winningDeny = null;
            AuthorizationRule winningAllow = null;
            TemporaryElevationLeaseRule expiredLeaseHit = null;

            foreach (AuthorizationRule rule in candidates)
            {
                DecisionTraceStep step = rule.Evaluate(context, effectiveRoles, out bool leaseExpired);
                traceSteps.Add(step);

                if (leaseExpired && rule is TemporaryElevationLeaseRule expiredLease)
                {
                    expiredLeaseHit ??= expiredLease;
                    LeaseExpired?.Invoke(
                        this,
                        new PolicyAlertEventArgs(
                            rule.RuleId,
                            context.SubjectId,
                            context.Resource,
                            context.Action,
                            step.Reason));
                }

                if (!step.Matched)
                {
                    continue;
                }

                _matchCounts[rule.RuleId] = _matchCounts.GetValueOrDefault(rule.RuleId) + 1;

                if (rule.Effect == PolicyEffect.Deny && winningDeny == null)
                {
                    winningDeny = rule;
                }
                else if (rule.Effect == PolicyEffect.Allow && winningAllow == null)
                {
                    winningAllow = rule;
                }
            }

            DecisionOutcome outcome;
            string decidingRuleId;
            bool allowed;

            if (winningDeny != null)
            {
                outcome = DecisionOutcome.DeniedByExplicitDeny;
                decidingRuleId = winningDeny.RuleId;
                allowed = false;
                _explicitDenyCount++;

                ExplicitDenyTriggered?.Invoke(
                    this,
                    new PolicyAlertEventArgs(
                        decidingRuleId,
                        context.SubjectId,
                        context.Resource,
                        context.Action,
                        "Blocked by explicit deny rule."));
            }
            else if (winningAllow != null)
            {
                outcome = DecisionOutcome.Granted;
                decidingRuleId = winningAllow.RuleId;
                allowed = true;
            }
            else if (expiredLeaseHit != null)
            {
                outcome = DecisionOutcome.DeniedByExpiredLease;
                decidingRuleId = expiredLeaseHit.RuleId;
                allowed = false;
            }
            else
            {
                outcome = DecisionOutcome.DeniedByImplicitDefault;
                decidingRuleId = "IMPLICIT_DENY";
                allowed = false;
            }

            var decision = new AuthorizationDecision(
                outcome,
                allowed,
                decidingRuleId,
                effectiveRoles,
                traceSteps,
                ServedFromCache: false,
                context.RequestTimeUtc);

            _cache.Set(cacheKey, decision, context.RequestTimeUtc);

            AccessEvaluated?.Invoke(
                this,
                new PolicyAlertEventArgs(
                    decidingRuleId,
                    context.SubjectId,
                    context.Resource,
                    context.Action,
                    $"Outcome={outcome}"));

            _auditObserver?.OnAudit(new PolicyAuditEvent(
                context.RequestTimeUtc,
                context.SubjectId,
                context.Resource,
                context.Action,
                outcome,
                decidingRuleId,
                ClassifyDecisionRisk(context, decision)));

            return decision;
        }

        /// <summary>
        /// Lazy iterator computing the effective permission matrix for a subject across
        /// a collection of resources and actions using <c>yield return</c>.
        /// </summary>
        public IEnumerable<(ResourcePath Resource, ResourceAction Action, AuthorizationDecision Decision)>
            EnumerateEffectivePermissions(
                string subjectId,
                SubjectKind subjectKind,
                IReadOnlyCollection<string> directRoles,
                IEnumerable<ResourcePath> resources,
                IEnumerable<ResourceAction> actions,
                IReadOnlyDictionary<string, string> attributes,
                DateTime evaluationTimeUtc)
        {
            foreach (ResourcePath resource in resources)
            {
                foreach (ResourceAction action in actions)
                {
                    var ctx = new AccessContext(
                        subjectId,
                        subjectKind,
                        directRoles,
                        resource,
                        action,
                        attributes,
                        evaluationTimeUtc);

                    yield return (resource, action, Evaluate(ctx));
                }
            }
        }

        /// <summary>
        /// Lazy iterator identifying Allow rules whose exact pattern and actions are completely
        /// dominated by an unconditional or broader Deny rule (a common policy misconfiguration).
        /// </summary>
        public IEnumerable<AuthorizationRule> FindPotentiallyShadowedAllowRules()
        {
            var denyRules = _rulesById.Values.Where(r => r.Effect == PolicyEffect.Deny).ToList();

            foreach (AuthorizationRule allowRule in _rulesById.Values.Where(r => r.Effect == PolicyEffect.Allow))
            {
                bool shadowed = denyRules.Any(deny =>
                    deny.Condition is AlwaysTrueCondition &&
                    allowRule.Actions.All(a => deny.Actions.Contains(a)) &&
                    ResourcePath.PatternCovers(deny.ResourcePattern, allowRule.ResourcePattern));

                if (shadowed)
                {
                    yield return allowRule;
                }
            }
        }

        /// <summary>
        /// Pattern-matching classifier assessing operational risk of an authorization decision.
        /// </summary>
        public static string ClassifyDecisionRisk(AccessContext context, AuthorizationDecision decision)
        {
            return (decision.Outcome, context.Action, context.SubjectKind) switch
            {
                (DecisionOutcome.DeniedByExplicitDeny, _, _) => "HIGH: Explicit security deny triggered",
                (DecisionOutcome.DeniedByExpiredLease, _, _) => "MEDIUM: Attempted access with expired JIT lease",
                (DecisionOutcome.Granted, ResourceAction.Admin or ResourceAction.Delete, SubjectKind.ServiceAccount)
                    => "ELEVATED: Privileged machine identity mutation",
                (DecisionOutcome.Granted, ResourceAction.Admin or ResourceAction.Delete, _)
                    => "ELEVATED: Privileged human/workload mutation",
                (DecisionOutcome.Granted, _, _) => "NORMAL: Standard authorized access",
                _ => "LOW: Implicit default deny"
            };
        }

        /// <summary>
        /// Builds a LINQ-aggregated diagnostics report including active/expired leases and shadowed rules.
        /// </summary>
        public PolicyDiagnosticsReport BuildDiagnosticsReport()
        {
            return BuildDiagnosticsReport(DateTime.UtcNow);
        }

        public PolicyDiagnosticsReport BuildDiagnosticsReport(DateTime asOfUtc)
        {
            var shadowedIds = new HashSet<string>(
                FindPotentiallyShadowedAllowRules().Select(r => r.RuleId),
                StringComparer.OrdinalIgnoreCase);

            List<RuleUsageSummary> summaries = _rulesById.Values
                .OrderBy(r => r)
                .Select(r => new RuleUsageSummary(
                    r.RuleId,
                    r.Effect,
                    r.ResourcePattern,
                    _matchCounts.GetValueOrDefault(r.RuleId),
                    shadowedIds.Contains(r.RuleId)))
                .ToList();

            var leases = _rulesById.Values.OfType<TemporaryElevationLeaseRule>().ToList();

            return new PolicyDiagnosticsReport(
                TotalRuleCount: _rulesById.Count,
                AllowRuleCount: _rulesById.Values.Count(r => r.Effect == PolicyEffect.Allow),
                DenyRuleCount: _rulesById.Values.Count(r => r.Effect == PolicyEffect.Deny),
                ActiveLeaseCount: leases.Count(l => !l.IsExpiredAt(asOfUtc)),
                ExpiredLeaseCount: leases.Count(l => l.IsExpiredAt(asOfUtc)),
                TotalEvaluations: _totalEvaluations,
                CacheHits: _cacheHits,
                ExplicitDenyCount: _explicitDenyCount,
                RuleSummaries: summaries);
        }

        public IEnumerator<AuthorizationRule> GetEnumerator()
        {
            return _rulesById.Values.OrderBy(r => r).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private static string BuildCacheKey(AccessContext context, IReadOnlyCollection<string> effectiveRoles)
        {
            var sb = new StringBuilder();
            sb.Append(context.SubjectId).Append('|')
              .Append(context.SubjectKind).Append('|')
              .Append(context.Resource.CanonicalPath).Append('|')
              .Append(context.Action).Append('|')
              .Append(string.Join(",", effectiveRoles));

            if (context.Attributes != null && context.Attributes.Count > 0)
            {
                foreach (KeyValuePair<string, string> kv in context.Attributes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value);
                }
            }

            return sb.ToString();
        }
    }

    #endregion

    #region Solution Runner & Verification Suite

    public static class Day20261218Solution
    {
        public static void Run()
        {
            Console.WriteLine("======================================================================");
            Console.WriteLine(" Daily Practice Problem: 2026-12-18 - Hierarchical Authorization Engine");
            Console.WriteLine("======================================================================");

            DateTime now = new(2026, 12, 18, 14, 30, 0, DateTimeKind.Utc);

            // 1. Role Hierarchy & Cycle Detection
            Console.WriteLine("\n--- 1. Transitive Role Graph & Cycle Detection ---");
            var roleResolver = new DirectedRoleHierarchyResolver();
            roleResolver.AddRoleInheritance("junior-sre", "viewer");
            roleResolver.AddRoleInheritance("senior-sre", "junior-sre");
            roleResolver.AddRoleInheritance("payments-oncall", "senior-sre");

            IReadOnlyCollection<string> expanded = roleResolver.ExpandRoles(new[] { "payments-oncall" });
            Console.WriteLine("  Expanded roles for 'payments-oncall': " + string.Join(", ", expanded));
            Assert(expanded.Contains("viewer") && expanded.Contains("senior-sre"), "Transitive role expansion failed.");

            try
            {
                roleResolver.AddRoleInheritance("viewer", "payments-oncall");
                Assert(false, "Expected cycle detection exception.");
            }
            catch (AuthorizationPolicyException ex)
            {
                Console.WriteLine($"  Caught expected role cycle [{ex.ErrorCode}]: {ex.Message}");
            }

            // 2. Contravariant Audit Sink, Caching & Engine Setup
            Console.WriteLine("\n--- 2. Policy Registration, ResourcePath Operators & Trie Indexing ---");
            var auditSink = new InMemoryAuditTrailSink();
            IAccessAuditObserver<PolicyAuditEvent> contravariantObserver = auditSink;
            var cache = new TtlDecisionCache(TimeSpan.FromMinutes(5));
            var engine = new AuthorizationPolicyEngine(roleResolver, cache, contravariantObserver);

            int explicitDenies = 0;
            int expiredLeaseAlerts = 0;
            engine.ExplicitDenyTriggered += (_, e) =>
            {
                explicitDenies++;
                Console.WriteLine($"  [Alert:ExplicitDeny] Rule={e.RuleId} Subject={e.SubjectId} Resource={e.Resource} Action={e.Action}");
            };
            engine.LeaseExpired += (_, e) =>
            {
                expiredLeaseAlerts++;
                Console.WriteLine($"  [Alert:LeaseExpired] Rule={e.RuleId} Subject={e.SubjectId}: {e.Details}");
            };

            ResourcePath prodPayments = ResourcePath.Parse("/org/prod") / "payments" / "ledger";
            ResourcePath prodSecrets = ResourcePath.Parse("/org/prod/payments/secrets");
            ResourcePath stagingLedger = ResourcePath.Parse("/org/staging/payments/ledger");
            Assert(ResourcePath.Parse("/org/prod").IsAncestorOf(prodPayments), "IsAncestorOf check failed.");

            // Allow viewers to Read under /org/*/payments/**
            engine.AddRule(new RoleBasedRule(
                "allow-viewer-payments-read",
                PolicyEffect.Allow,
                "/org/*/payments/**",
                new[] { ResourceAction.Read },
                new[] { "viewer" }));

            // Allow senior-sre to Write/Execute in prod when MFA=true and region in {ap-south, eu-west}
            IPolicyCondition prodWriteCondition = new AttributeEqualsCondition("mfa", "true")
                .And(new AttributeInSetCondition("region", new[] { "ap-south", "eu-west" }))
                .And(new NumericThresholdCondition("risk_score", 40));

            engine.AddRule(new RoleBasedRule(
                "allow-sre-prod-write",
                PolicyEffect.Allow,
                "/org/prod/**",
                new[] { ResourceAction.Write, ResourceAction.Execute },
                new[] { "senior-sre" },
                prodWriteCondition));

            // ABAC rule allowing WorkloadIdentity services to execute jobs during UTC maintenance window
            engine.AddRule(new AttributePolicyRule(
                "allow-ci-workload-staging",
                PolicyEffect.Allow,
                "/org/staging/**",
                new[] { ResourceAction.Execute, ResourceAction.Write },
                new[] { SubjectKind.WorkloadIdentity },
                new AttributeEqualsCondition("pipeline", "verified")
                    .And(new TimeWindowCondition(TimeSpan.FromHours(8), TimeSpan.FromHours(20)))));

            // Explicit deny on secrets for everyone except break-glass (still blocks all here!)
            engine.AddRule(new RoleBasedRule(
                "deny-secrets-all-sre",
                PolicyEffect.Deny,
                "/org/prod/**/secrets",
                new[] { ResourceAction.Read, ResourceAction.Write, ResourceAction.Delete, ResourceAction.Admin },
                new[] { "viewer" }));

            // Potentially shadowed rule (Admin on secrets, shadowed by unconditional deny above)
            engine.AddRule(new RoleBasedRule(
                "shadowed-secrets-admin",
                PolicyEffect.Allow,
                "/org/prod/payments/secrets",
                new[] { ResourceAction.Admin },
                new[] { "senior-sre" }));

            // Temporary JIT lease for Alice on Delete in /org/prod/payments/ledger
            engine.AddRule(new TemporaryElevationLeaseRule(
                "jit-alice-delete-ledger",
                "alice",
                "/org/prod/payments/ledger",
                new[] { ResourceAction.Delete },
                issuedAtUtc: now.AddMinutes(-30),
                expiresAtUtc: now.AddMinutes(30),
                ticketReference: "INC-4821"));

            Console.WriteLine($"  Registered {engine.RuleCount} rules. Indexer engine[\"allow-sre-prod-write\"]: {engine["allow-sre-prod-write"].Summarize()}");
            Console.WriteLine($"  Matching rules for {prodSecrets}: {engine[prodSecrets].Count}");

            // 3. Evaluate ABAC + RBAC + Explicit Deny + Cache Hit
            Console.WriteLine("\n--- 3. Evaluation Trace, Explicit Deny Override & TTL Cache ---");
            var aliceAttrs = new Dictionary<string, string>
            {
                ["mfa"] = "true",
                ["region"] = "ap-south",
                ["risk_score"] = "25"
            };

            AuthorizationDecision readDecision = engine.Evaluate(new AccessContext(
                "alice", SubjectKind.User, new[] { "payments-oncall" }, prodPayments, ResourceAction.Read, aliceAttrs, now));
            Console.WriteLine($"  Alice READ {prodPayments} => {readDecision.Outcome} via {readDecision.DecidingRuleId} (cached={readDecision.ServedFromCache})");
            Assert(readDecision.IsAllowed && !readDecision.ServedFromCache, "Alice read should be allowed.");

            // Repeat identical request to verify TTL cache hit
            AuthorizationDecision cachedRead = engine.Evaluate(new AccessContext(
                "alice", SubjectKind.User, new[] { "payments-oncall" }, prodPayments, ResourceAction.Read, aliceAttrs, now.AddSeconds(10)));
            Console.WriteLine($"  Alice READ (repeat +10s) => {cachedRead.Outcome} (cached={cachedRead.ServedFromCache})");
            Assert(cachedRead.ServedFromCache, "Expected cache hit on repeat query.");

            // Explicit deny overrides allow on secrets
            AuthorizationDecision secretRead = engine.Evaluate(new AccessContext(
                "alice", SubjectKind.User, new[] { "payments-oncall" }, prodSecrets, ResourceAction.Read, aliceAttrs, now));
            Console.WriteLine($"  Alice READ {prodSecrets} => {secretRead.Outcome} via {secretRead.DecidingRuleId}");
            Assert(secretRead.Outcome == DecisionOutcome.DeniedByExplicitDeny, "Explicit deny must override allow.");

            // ABAC failure when risk_score exceeds threshold
            var highRiskAttrs = new Dictionary<string, string>(aliceAttrs) { ["risk_score"] = "85" };
            AuthorizationDecision highRiskWrite = engine.Evaluate(new AccessContext(
                "alice", SubjectKind.User, new[] { "payments-oncall" }, prodPayments, ResourceAction.Write, highRiskAttrs, now));
            Console.WriteLine($"  Alice WRITE (risk_score=85) => {highRiskWrite.Outcome} via {highRiskWrite.DecidingRuleId}");
            Assert(!highRiskWrite.IsAllowed, "High risk write should be denied.");

            // 4. JIT Lease Active vs Expired
            Console.WriteLine("\n--- 4. JIT Elevation Lease Active vs Expired ---");
            AuthorizationDecision activeLeaseDelete = engine.Evaluate(new AccessContext(
                "alice", SubjectKind.User, Array.Empty<string>(), prodPayments, ResourceAction.Delete, aliceAttrs, now));
            Console.WriteLine($"  Alice DELETE at {now:HH:mm}Z => {activeLeaseDelete.Outcome} via {activeLeaseDelete.DecidingRuleId}");
            Assert(activeLeaseDelete.IsAllowed, "Active JIT lease should grant DELETE.");

            AuthorizationDecision expiredLeaseDelete = engine.Evaluate(new AccessContext(
                "alice", SubjectKind.User, Array.Empty<string>(), prodPayments, ResourceAction.Delete, aliceAttrs, now.AddHours(2)));
            Console.WriteLine($"  Alice DELETE at {now.AddHours(2):HH:mm}Z => {expiredLeaseDelete.Outcome} via {expiredLeaseDelete.DecidingRuleId}");
            Assert(expiredLeaseDelete.Outcome == DecisionOutcome.DeniedByExpiredLease, "Expired lease should report DeniedByExpiredLease.");

            // 5. Effective Permission Matrix (yield return) & Shadowed Rule Detection
            Console.WriteLine("\n--- 5. Effective Permission Matrix (yield return) & Shadowed Rules ---");
            var sampleResources = new[] { prodPayments, prodSecrets, stagingLedger };
            var sampleActions = new[] { ResourceAction.Read, ResourceAction.Write, ResourceAction.Execute };

            foreach (var item in engine.EnumerateEffectivePermissions(
                         "ci-runner",
                         SubjectKind.WorkloadIdentity,
                         Array.Empty<string>(),
                         sampleResources,
                         sampleActions,
                         new Dictionary<string, string> { ["pipeline"] = "verified" },
                         now))
            {
                Console.WriteLine($"  ci-runner | {item.Action,-7} | {item.Resource,-28} => {item.Decision.Outcome}");
            }

            List<AuthorizationRule> shadowed = engine.FindPotentiallyShadowedAllowRules().ToList();
            Console.WriteLine("  Potentially shadowed Allow rules: " + string.Join(", ", shadowed.Select(r => r.RuleId)));
            Assert(shadowed.Any(r => r.RuleId == "shadowed-secrets-admin"), "Expected shadowed-secrets-admin to be flagged.");

            // 6. Covariant Diagnostics Report
            Console.WriteLine("\n--- 6. Covariant Policy Diagnostics Report ---");
            IPolicyDiagnosticsProvider<object> covariantProvider = engine;
            var report = (PolicyDiagnosticsReport)covariantProvider.BuildDiagnosticsReport();
            Console.WriteLine(
                $"  Rules={report.TotalRuleCount} (Allow={report.AllowRuleCount}, Deny={report.DenyRuleCount}), " +
                $"Evals={report.TotalEvaluations}, CacheHits={report.CacheHits}, ExplicitDenies={report.ExplicitDenyCount}");

            foreach (RuleUsageSummary summary in report.RuleSummaries)
            {
                Console.WriteLine(
                    $"    {summary.RuleId,-28} | {summary.Effect,-5} | matches={summary.MatchCount,-2} | shadowed={summary.IsPotentiallyShadowed}");
            }

            Console.WriteLine($"  AuditSink events={auditSink.Events.Count}, explicitDenies={explicitDenies}, expiredLeaseAlerts={expiredLeaseAlerts}");
            Console.WriteLine("\n======================================================================");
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
