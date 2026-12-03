using System;
using System.Collections.Generic;
using System.Linq;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-02
    /// Topic: Middleware Pipelines, Circuit Breaker State Machine, Token-Bucket Rate Limiting,
    ///        Generic Variance (in/out), Composition + Inheritance, and Pattern Matching
    ///
    /// Problem Statement:
    /// Design a Resilient API Gateway &amp; Traffic Governance Engine:
    /// 1. Define domain enums ('HttpVerb', 'CircuitState', 'RejectionReason'), an immutable value type
    ///    'RateLimitPolicy' (readonly record struct), immutable 'GatewayRequest' and 'GatewayResponse' records,
    ///    'CircuitTransitionEventArgs', and a custom 'GatewayRejectionException'.
    /// 2. Define a composable middleware delegate 'GatewayMiddleware(GatewayRequest, Func&lt;GatewayRequest, GatewayResponse&gt;)'
    ///    and focused interfaces:
    ///    - 'IClock' (with a deterministic 'SimulatedClock' for time-based tests without sleeping).
    ///    - 'IRateLimiter' (token-bucket per client).
    ///    - 'ICircuitBreaker' (Closed -&gt; Open -&gt; HalfOpen -&gt; Closed state machine + StateChanged event).
    ///    - 'ITelemetrySink&lt;in TEntry&gt;' (contravariant sink interface).
    ///    - 'IEndpointDescriptor' (route metadata &amp; payload limits).
    /// 3. Implement 'TokenBucketRateLimiter' and 'CircuitBreaker' using clean validation and deterministic time.
    /// 4. Build an abstract 'ServiceEndpoint' base class implementing 'IEndpointDescriptor' and
    ///    'IComparable&lt;ServiceEndpoint&gt;' (longest route prefix first):
    ///    - Compose an IRateLimiter and an ICircuitBreaker per endpoint.
    ///    - Provide template processing ('ProcessRequest') with abstract 'ComputeCostUnits' and 'ExecuteCore'.
    /// 5. Create derived endpoints:
    ///    - 'RestApiEndpoint': optional response caching for GET requests (lower latency &amp; reduced cost).
    ///    - 'GraphQlEndpoint': query depth tracking &amp; complexity-weighted cost calculation.
    ///    - 'WebhookEndpoint' (sealed): enforces POST-only delivery and returns 202 Accepted on valid signature.
    /// 6. Build 'ApiGateway':
    ///    - Supports registering middleware via 'Use(GatewayMiddleware)' into a Chain-of-Responsibility pipeline.
    ///    - Supports endpoint indexing ('this[string endpointId]'), longest-prefix routing,
    ///      'RouteAndHandle', 'RouteOrThrow', contravariant telemetry logging, pattern-matched health inspection,
    ///      and LINQ traffic &amp; rejection analytics.
    /// </summary>

    #region Supporting Types, Value Objects, Records, Delegates & Exceptions

    /// <summary>
    /// Supported HTTP verbs routed by the API gateway.
    /// </summary>
    public enum HttpVerb
    {
        Get,
        Post,
        Put,
        Delete
    }

    /// <summary>
    /// Operational state of a downstream circuit breaker.
    /// </summary>
    public enum CircuitState
    {
        Closed,
        Open,
        HalfOpen
    }

    /// <summary>
    /// Standardized reason why a gateway request was rejected.
    /// </summary>
    public enum RejectionReason
    {
        None,
        Unauthorized,
        MethodNotAllowed,
        RateLimited,
        CircuitOpen,
        PayloadTooLarge,
        RouteNotFound,
        DownstreamFailure
    }

    /// <summary>
    /// Immutable token-bucket rate limit policy value object.
    /// </summary>
    public readonly record struct RateLimitPolicy
    {
        public int MaxTokens { get; }
        public double RefillTokensPerSecond { get; }

        public RateLimitPolicy(int maxTokens, double refillTokensPerSecond)
        {
            if (maxTokens < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTokens), "MaxTokens must be at least 1.");
            }
            if (refillTokensPerSecond <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(refillTokensPerSecond), "Refill rate must be positive.");
            }

            MaxTokens = maxTokens;
            RefillTokensPerSecond = refillTokensPerSecond;
        }

        public string BurstTier => MaxTokens switch
        {
            >= 50 => "High-Burst",
            >= 10 => "Standard-Burst",
            _ => "Strict-Throttle"
        };

        public override string ToString() => $"{MaxTokens} burst, {RefillTokensPerSecond:0.##}/sec ({BurstTier})";
    }

    /// <summary>
    /// Immutable inbound request entering the API gateway.
    /// </summary>
    public sealed record GatewayRequest(
        string RequestId,
        string ClientId,
        string RoutePath,
        HttpVerb Verb,
        int PayloadBytes,
        bool IsAuthenticated,
        DateTime Timestamp,
        int QueryDepth = 1);

    /// <summary>
    /// Immutable response produced by middleware or a matched service endpoint.
    /// </summary>
    public sealed record GatewayResponse(
        string RequestId,
        int StatusCode,
        bool IsSuccess,
        double LatencyMs,
        string HandledBy,
        decimal CostUnits = 0m,
        RejectionReason Rejection = RejectionReason.None,
        string Message = "");

    /// <summary>
    /// Event payload raised whenever a circuit breaker changes state.
    /// </summary>
    public sealed class CircuitTransitionEventArgs : EventArgs
    {
        public string EndpointId { get; }
        public CircuitState PreviousState { get; }
        public CircuitState NewState { get; }
        public string Reason { get; }
        public DateTime Timestamp { get; }

        public CircuitTransitionEventArgs(
            string endpointId,
            CircuitState previousState,
            CircuitState newState,
            string reason,
            DateTime timestamp)
        {
            EndpointId = endpointId;
            PreviousState = previousState;
            NewState = newState;
            Reason = reason;
            Timestamp = timestamp;
        }
    }

    /// <summary>
    /// Exception thrown by strict gateway callers when a request cannot be fulfilled.
    /// </summary>
    public sealed class GatewayRejectionException : Exception
    {
        public string RequestId { get; }
        public string RoutePath { get; }
        public RejectionReason Reason { get; }
        public int StatusCode { get; }

        public GatewayRejectionException(
            string requestId,
            string routePath,
            RejectionReason reason,
            int statusCode,
            string message)
            : base(message)
        {
            RequestId = requestId;
            RoutePath = routePath;
            Reason = reason;
            StatusCode = statusCode;
        }
    }

    /// <summary>
    /// Composable middleware delegate wrapping downstream gateway execution.
    /// </summary>
    public delegate GatewayResponse GatewayMiddleware(
        GatewayRequest request,
        Func<GatewayRequest, GatewayResponse> next);

    #endregion

    #region Focused Interfaces & Deterministic Clock

    /// <summary>
    /// Time source abstraction enabling deterministic rate-limit and cooldown simulation.
    /// </summary>
    public interface IClock
    {
        DateTime UtcNow { get; }
    }

    /// <summary>
    /// Manually advanceable UTC clock for deterministic tests and simulations.
    /// </summary>
    public sealed class SimulatedClock : IClock
    {
        public DateTime UtcNow { get; private set; }

        public SimulatedClock(DateTime initialUtc)
        {
            UtcNow = DateTime.SpecifyKind(initialUtc, DateTimeKind.Utc);
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(delta), "Cannot move simulated clock backwards.");
            }
            UtcNow = UtcNow.Add(delta);
        }
    }

    /// <summary>
    /// Contract for per-client request rate limiting.
    /// </summary>
    public interface IRateLimiter
    {
        RateLimitPolicy Policy { get; }
        bool TryConsume(string clientId, DateTime now, out int remainingTokens);
    }

    /// <summary>
    /// Contract for a downstream fault-isolation circuit breaker.
    /// </summary>
    public interface ICircuitBreaker
    {
        CircuitState State { get; }
        int ConsecutiveFailures { get; }
        event EventHandler<CircuitTransitionEventArgs> StateChanged;

        bool AllowRequest(DateTime now);
        void RecordSuccess(DateTime now);
        void RecordFailure(DateTime now, string reason);
    }

    /// <summary>
    /// Contravariant telemetry sink so general sinks (e.g., ITelemetrySink&lt;object&gt;)
    /// can receive specific records such as GatewayResponse.
    /// </summary>
    public interface ITelemetrySink<in TEntry>
    {
        void Record(TEntry entry);
    }

    /// <summary>
    /// Read-only route metadata descriptor for registered backend endpoints.
    /// </summary>
    public interface IEndpointDescriptor
    {
        string EndpointId { get; }
        string RoutePrefix { get; }
        bool RequiresAuth { get; }
        int MaxPayloadBytes { get; }
    }

    #endregion

    #region Resilience Components (Rate Limiter, Circuit Breaker & Telemetry)

    /// <summary>
    /// Per-client token-bucket rate limiter with continuous time-based token replenishment.
    /// </summary>
    public sealed class TokenBucketRateLimiter : IRateLimiter
    {
        private sealed class ClientBucket
        {
            public double Tokens;
            public DateTime LastRefillUtc;

            public ClientBucket(double tokens, DateTime lastRefillUtc)
            {
                Tokens = tokens;
                LastRefillUtc = lastRefillUtc;
            }
        }

        private readonly Dictionary<string, ClientBucket> _buckets = new Dictionary<string, ClientBucket>(StringComparer.OrdinalIgnoreCase);

        public RateLimitPolicy Policy { get; }

        public TokenBucketRateLimiter(RateLimitPolicy policy)
        {
            Policy = policy;
        }

        public bool TryConsume(string clientId, DateTime now, out int remainingTokens)
        {
            if (string.IsNullOrWhiteSpace(clientId))
            {
                throw new ArgumentException("ClientId cannot be null or whitespace.", nameof(clientId));
            }

            if (!_buckets.TryGetValue(clientId, out ClientBucket bucket))
            {
                bucket = new ClientBucket(Policy.MaxTokens, now);
                _buckets[clientId] = bucket;
            }
            else
            {
                double elapsedSeconds = Math.Max(0d, (now - bucket.LastRefillUtc).TotalSeconds);
                if (elapsedSeconds > 0d)
                {
                    bucket.Tokens = Math.Min(
                        Policy.MaxTokens,
                        bucket.Tokens + elapsedSeconds * Policy.RefillTokensPerSecond);
                    bucket.LastRefillUtc = now;
                }
            }

            if (bucket.Tokens >= 1.0)
            {
                bucket.Tokens -= 1.0;
                remainingTokens = (int)Math.Floor(bucket.Tokens);
                return true;
            }

            remainingTokens = 0;
            return false;
        }
    }

    /// <summary>
    /// Three-state circuit breaker (Closed -&gt; Open -&gt; HalfOpen -&gt; Closed).
    /// </summary>
    public sealed class CircuitBreaker : ICircuitBreaker
    {
        private readonly string _endpointId;
        private readonly int _failureThreshold;
        private readonly TimeSpan _openCooldown;
        private readonly int _halfOpenSuccessTarget;

        private DateTime _openedAtUtc;
        private int _halfOpenSuccessCount;

        public CircuitState State { get; private set; } = CircuitState.Closed;
        public int ConsecutiveFailures { get; private set; }

        public event EventHandler<CircuitTransitionEventArgs> StateChanged;

        public CircuitBreaker(
            string endpointId,
            int failureThreshold = 3,
            TimeSpan? openCooldown = null,
            int halfOpenSuccessTarget = 2)
        {
            if (string.IsNullOrWhiteSpace(endpointId))
            {
                throw new ArgumentException("EndpointId is required.", nameof(endpointId));
            }
            if (failureThreshold < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(failureThreshold), "Failure threshold must be at least 1.");
            }
            if (halfOpenSuccessTarget < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(halfOpenSuccessTarget), "Half-open success target must be at least 1.");
            }

            TimeSpan cooldown = openCooldown ?? TimeSpan.FromSeconds(30);
            if (cooldown <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(openCooldown), "Cooldown duration must be positive.");
            }

            _endpointId = endpointId;
            _failureThreshold = failureThreshold;
            _openCooldown = cooldown;
            _halfOpenSuccessTarget = halfOpenSuccessTarget;
        }

        public bool AllowRequest(DateTime now)
        {
            if (State == CircuitState.Open)
            {
                if (now - _openedAtUtc >= _openCooldown)
                {
                    TransitionTo(CircuitState.HalfOpen, "Cooldown elapsed; entering probe mode", now);
                    _halfOpenSuccessCount = 0;
                    return true;
                }
                return false;
            }

            return true;
        }

        public void RecordSuccess(DateTime now)
        {
            ConsecutiveFailures = 0;

            if (State == CircuitState.HalfOpen)
            {
                _halfOpenSuccessCount++;
                if (_halfOpenSuccessCount >= _halfOpenSuccessTarget)
                {
                    _halfOpenSuccessCount = 0;
                    TransitionTo(CircuitState.Closed, "Half-open probes succeeded", now);
                }
            }
        }

        public void RecordFailure(DateTime now, string reason)
        {
            ConsecutiveFailures++;

            if (State == CircuitState.HalfOpen)
            {
                _halfOpenSuccessCount = 0;
                _openedAtUtc = now;
                TransitionTo(CircuitState.Open, $"Half-open probe failed: {reason}", now);
                return;
            }

            if (State == CircuitState.Closed && ConsecutiveFailures >= _failureThreshold)
            {
                _openedAtUtc = now;
                TransitionTo(CircuitState.Open, $"Reached {ConsecutiveFailures} consecutive failures ({reason})", now);
            }
        }

        private void TransitionTo(CircuitState nextState, string reason, DateTime now)
        {
            if (State == nextState)
            {
                return;
            }

            CircuitState previous = State;
            State = nextState;
            StateChanged?.Invoke(this, new CircuitTransitionEventArgs(_endpointId, previous, nextState, reason, now));
        }
    }

    /// <summary>
    /// General in-memory audit sink storing any logged object for inspection.
    /// Demonstrates contravariance when assigned to ITelemetrySink&lt;GatewayResponse&gt;.
    /// </summary>
    public sealed class InMemoryAuditSink : ITelemetrySink<object>
    {
        private readonly List<string> _entries = new List<string>();

        public IReadOnlyList<string> Entries => _entries.AsReadOnly();

        public void Record(object entry)
        {
            if (entry == null)
            {
                return;
            }

            string formatted = entry is GatewayResponse resp
                ? $"[AUDIT] {resp.RequestId} -> HTTP {resp.StatusCode} ({resp.LatencyMs:0.0}ms) via {resp.HandledBy}"
                : $"[AUDIT] {entry}";

            _entries.Add(formatted);
        }
    }

    #endregion

    #region Polymorphic Service Endpoint Hierarchy

    /// <summary>
    /// Abstract base class for backend endpoints managed by the gateway.
    /// Combines template-method request processing with composed rate limiting and circuit breaking.
    /// </summary>
    public abstract class ServiceEndpoint : IEndpointDescriptor, IComparable<ServiceEndpoint>
    {
        private readonly Func<GatewayRequest, bool> _shouldFailPredicate;

        public string EndpointId { get; }
        public string RoutePrefix { get; }
        public bool RequiresAuth { get; }
        public int MaxPayloadBytes { get; }
        public double BaseLatencyMs { get; }
        public IRateLimiter RateLimiter { get; }
        public ICircuitBreaker Breaker { get; }

        protected ServiceEndpoint(
            string endpointId,
            string routePrefix,
            bool requiresAuth,
            int maxPayloadBytes,
            double baseLatencyMs,
            IRateLimiter rateLimiter,
            ICircuitBreaker breaker,
            Func<GatewayRequest, bool> shouldFailPredicate = null)
        {
            if (string.IsNullOrWhiteSpace(endpointId))
            {
                throw new ArgumentException("EndpointId cannot be empty.", nameof(endpointId));
            }
            if (string.IsNullOrWhiteSpace(routePrefix) || !routePrefix.StartsWith("/", StringComparison.Ordinal))
            {
                throw new ArgumentException("RoutePrefix must start with '/'.", nameof(routePrefix));
            }
            if (maxPayloadBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPayloadBytes), "MaxPayloadBytes must be positive.");
            }
            if (baseLatencyMs <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(baseLatencyMs), "BaseLatencyMs must be positive.");
            }

            EndpointId = endpointId.Trim();
            RoutePrefix = routePrefix.TrimEnd('/').Length == 0 ? "/" : routePrefix.TrimEnd('/');
            RequiresAuth = requiresAuth;
            MaxPayloadBytes = maxPayloadBytes;
            BaseLatencyMs = baseLatencyMs;
            RateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
            Breaker = breaker ?? throw new ArgumentNullException(nameof(breaker));
            _shouldFailPredicate = shouldFailPredicate;
        }

        public bool MatchesPath(string routePath)
        {
            if (string.IsNullOrWhiteSpace(routePath))
            {
                return false;
            }

            if (RoutePrefix == "/")
            {
                return routePath.StartsWith("/", StringComparison.Ordinal);
            }

            return routePath.Equals(RoutePrefix, StringComparison.OrdinalIgnoreCase)
                || routePath.StartsWith(RoutePrefix + "/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Template method enforcing auth, payload limits, rate limiting, circuit breaker state,
        /// and simulated downstream fault handling before invoking subclass execution.
        /// </summary>
        public GatewayResponse ProcessRequest(GatewayRequest request, DateTime now)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (RequiresAuth && !request.IsAuthenticated)
            {
                return BuildRejection(request, 401, 2.0, RejectionReason.Unauthorized, "Authentication token missing or invalid.");
            }

            if (request.PayloadBytes > MaxPayloadBytes)
            {
                return BuildRejection(
                    request,
                    413,
                    3.0,
                    RejectionReason.PayloadTooLarge,
                    $"Payload {request.PayloadBytes}B exceeds limit {MaxPayloadBytes}B.");
            }

            if (!RateLimiter.TryConsume(request.ClientId, now, out _))
            {
                return BuildRejection(request, 429, 1.5, RejectionReason.RateLimited, $"Rate limit exceeded for client '{request.ClientId}'.");
            }

            if (!Breaker.AllowRequest(now))
            {
                return BuildRejection(request, 503, 1.0, RejectionReason.CircuitOpen, $"Circuit breaker '{EndpointId}' is OPEN.");
            }

            if (_shouldFailPredicate != null && _shouldFailPredicate(request))
            {
                Breaker.RecordFailure(now, "Downstream 502 error");
                return BuildRejection(
                    request,
                    502,
                    BaseLatencyMs * 1.8,
                    RejectionReason.DownstreamFailure,
                    "Downstream upstream failure detected.");
            }

            GatewayResponse response = ExecuteCore(request);
            if (response.IsSuccess)
            {
                Breaker.RecordSuccess(now);
            }
            else
            {
                Breaker.RecordFailure(now, response.Message);
            }

            return response;
        }

        public abstract decimal ComputeCostUnits(GatewayRequest request);

        protected abstract GatewayResponse ExecuteCore(GatewayRequest request);

        public virtual string DescribeEndpoint()
        {
            return $"[{EndpointId}] {GetType().Name,-17} | Prefix: {RoutePrefix,-16} | Circuit: {Breaker.State,-8} | Policy: {RateLimiter.Policy}";
        }

        /// <summary>
        /// Orders endpoints by longest route prefix first so most-specific routes match before wildcards.
        /// </summary>
        public int CompareTo(ServiceEndpoint other)
        {
            if (other == null)
            {
                return -1;
            }

            int prefixComparison = other.RoutePrefix.Length.CompareTo(RoutePrefix.Length);
            return prefixComparison != 0
                ? prefixComparison
                : string.Compare(EndpointId, other.EndpointId, StringComparison.OrdinalIgnoreCase);
        }

        protected GatewayResponse BuildRejection(
            GatewayRequest request,
            int statusCode,
            double latencyMs,
            RejectionReason reason,
            string message)
        {
            return new GatewayResponse(
                request.RequestId,
                statusCode,
                IsSuccess: false,
                LatencyMs: latencyMs,
                HandledBy: EndpointId,
                CostUnits: 0m,
                Rejection: reason,
                Message: message);
        }
    }

    /// <summary>
    /// RESTful API endpoint with optional edge-cache acceleration on GET requests.
    /// </summary>
    public class RestApiEndpoint : ServiceEndpoint
    {
        public bool SupportsCaching { get; }
        public double CacheHitLatencyMs { get; }

        public RestApiEndpoint(
            string endpointId,
            string routePrefix,
            bool requiresAuth,
            int maxPayloadBytes,
            double baseLatencyMs,
            IRateLimiter rateLimiter,
            ICircuitBreaker breaker,
            bool supportsCaching = true,
            double cacheHitLatencyMs = 6.0,
            Func<GatewayRequest, bool> shouldFailPredicate = null)
            : base(endpointId, routePrefix, requiresAuth, maxPayloadBytes, baseLatencyMs, rateLimiter, breaker, shouldFailPredicate)
        {
            if (cacheHitLatencyMs <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(cacheHitLatencyMs), "Cache hit latency must be positive.");
            }

            SupportsCaching = supportsCaching;
            CacheHitLatencyMs = cacheHitLatencyMs;
        }

        public override decimal ComputeCostUnits(GatewayRequest request)
        {
            bool cachedGet = SupportsCaching && request.Verb == HttpVerb.Get;
            return cachedGet ? 0.25m : 1.00m + (request.PayloadBytes / 4096m);
        }

        protected override GatewayResponse ExecuteCore(GatewayRequest request)
        {
            bool isCacheHit = SupportsCaching && request.Verb == HttpVerb.Get;
            double latency = isCacheHit ? CacheHitLatencyMs : BaseLatencyMs;
            int statusCode = request.Verb == HttpVerb.Post ? 201 : 200;
            string note = isCacheHit ? "Served from edge cache" : $"REST {request.Verb} completed";

            return new GatewayResponse(
                request.RequestId,
                statusCode,
                IsSuccess: true,
                LatencyMs: latency,
                HandledBy: EndpointId,
                CostUnits: ComputeCostUnits(request),
                Rejection: RejectionReason.None,
                Message: note);
        }
    }

    /// <summary>
    /// GraphQL gateway endpoint enforcing maximum query AST depth and complexity pricing.
    /// </summary>
    public class GraphQlEndpoint : ServiceEndpoint
    {
        public int MaxQueryDepth { get; }

        public GraphQlEndpoint(
            string endpointId,
            string routePrefix,
            int maxQueryDepth,
            int maxPayloadBytes,
            double baseLatencyMs,
            IRateLimiter rateLimiter,
            ICircuitBreaker breaker,
            Func<GatewayRequest, bool> shouldFailPredicate = null)
            : base(endpointId, routePrefix, requiresAuth: true, maxPayloadBytes, baseLatencyMs, rateLimiter, breaker, shouldFailPredicate)
        {
            if (maxQueryDepth < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxQueryDepth), "MaxQueryDepth must be at least 1.");
            }

            MaxQueryDepth = maxQueryDepth;
        }

        public override decimal ComputeCostUnits(GatewayRequest request)
        {
            int effectiveDepth = Math.Max(1, request.QueryDepth);
            return 1.50m * effectiveDepth;
        }

        protected override GatewayResponse ExecuteCore(GatewayRequest request)
        {
            if (request.QueryDepth > MaxQueryDepth)
            {
                return BuildRejection(
                    request,
                    400,
                    4.0,
                    RejectionReason.PayloadTooLarge,
                    $"GraphQL query depth {request.QueryDepth} exceeds limit {MaxQueryDepth}.");
            }

            double latency = BaseLatencyMs + (request.QueryDepth * 8.5);
            return new GatewayResponse(
                request.RequestId,
                200,
                IsSuccess: true,
                LatencyMs: latency,
                HandledBy: EndpointId,
                CostUnits: ComputeCostUnits(request),
                Rejection: RejectionReason.None,
                Message: $"Resolved GraphQL query (depth {request.QueryDepth})");
        }
    }

    /// <summary>
    /// Sealed asynchronous webhook ingestion endpoint accepting only authenticated POST deliveries.
    /// </summary>
    public sealed class WebhookEndpoint : ServiceEndpoint
    {
        public string QueueTopic { get; }

        public WebhookEndpoint(
            string endpointId,
            string routePrefix,
            string queueTopic,
            int maxPayloadBytes,
            double baseLatencyMs,
            IRateLimiter rateLimiter,
            ICircuitBreaker breaker,
            Func<GatewayRequest, bool> shouldFailPredicate = null)
            : base(endpointId, routePrefix, requiresAuth: true, maxPayloadBytes, baseLatencyMs, rateLimiter, breaker, shouldFailPredicate)
        {
            if (string.IsNullOrWhiteSpace(queueTopic))
            {
                throw new ArgumentException("QueueTopic is required.", nameof(queueTopic));
            }

            QueueTopic = queueTopic.Trim();
        }

        public override decimal ComputeCostUnits(GatewayRequest request) => 0.75m;

        protected override GatewayResponse ExecuteCore(GatewayRequest request)
        {
            if (request.Verb != HttpVerb.Post)
            {
                return BuildRejection(
                    request,
                    405,
                    2.0,
                    RejectionReason.MethodNotAllowed,
                    $"Webhook endpoint '{EndpointId}' accepts POST only (received {request.Verb}).");
            }

            return new GatewayResponse(
                request.RequestId,
                202,
                IsSuccess: true,
                LatencyMs: BaseLatencyMs,
                HandledBy: EndpointId,
                CostUnits: ComputeCostUnits(request),
                Rejection: RejectionReason.None,
                Message: $"Enqueued webhook to '{QueueTopic}'");
        }
    }

    #endregion

    #region API Gateway Orchestrator

    /// <summary>
    /// Central API gateway composing middleware pipelines, longest-prefix routing,
    /// contravariant telemetry emission, and LINQ traffic analytics.
    /// </summary>
    public sealed class ApiGateway
    {
        private readonly List<ServiceEndpoint> _endpoints = new List<ServiceEndpoint>();
        private readonly List<GatewayMiddleware> _middlewares = new List<GatewayMiddleware>();
        private readonly List<GatewayResponse> _responses = new List<GatewayResponse>();
        private readonly IClock _clock;
        private readonly ITelemetrySink<GatewayResponse> _telemetrySink;

        public string GatewayName { get; }

        public ApiGateway(
            string gatewayName,
            IClock clock,
            ITelemetrySink<GatewayResponse> telemetrySink = null)
        {
            if (string.IsNullOrWhiteSpace(gatewayName))
            {
                throw new ArgumentException("GatewayName cannot be empty.", nameof(gatewayName));
            }

            GatewayName = gatewayName.Trim();
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _telemetrySink = telemetrySink;
        }

        /// <summary>
        /// Direct lookup indexer for registered service endpoints by ID.
        /// </summary>
        public ServiceEndpoint this[string endpointId]
        {
            get
            {
                ServiceEndpoint match = _endpoints.FirstOrDefault(
                    e => e.EndpointId.Equals(endpointId, StringComparison.OrdinalIgnoreCase));

                if (match == null)
                {
                    throw new KeyNotFoundException($"Endpoint '{endpointId}' is not registered on '{GatewayName}'.");
                }

                return match;
            }
        }

        public IReadOnlyList<ServiceEndpoint> Endpoints => _endpoints.OrderBy(e => e).ToList().AsReadOnly();

        public void RegisterEndpoint(ServiceEndpoint endpoint)
        {
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            if (_endpoints.Any(e => e.EndpointId.Equals(endpoint.EndpointId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Duplicate endpoint ID '{endpoint.EndpointId}'.");
            }

            _endpoints.Add(endpoint);
        }

        public ApiGateway Use(GatewayMiddleware middleware)
        {
            if (middleware == null)
            {
                throw new ArgumentNullException(nameof(middleware));
            }

            _middlewares.Add(middleware);
            return this;
        }

        public GatewayResponse RouteAndHandle(GatewayRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            Func<GatewayRequest, GatewayResponse> pipeline = ExecuteMatchedEndpoint;

            // Compose middleware chain in reverse so first-registered executes outermost.
            for (int i = _middlewares.Count - 1; i >= 0; i--)
            {
                GatewayMiddleware current = _middlewares[i];
                Func<GatewayRequest, GatewayResponse> next = pipeline;
                pipeline = req => current(req, next);
            }

            GatewayResponse response = pipeline(request);
            _responses.Add(response);
            _telemetrySink?.Record(response);
            return response;
        }

        public GatewayResponse RouteOrThrow(GatewayRequest request)
        {
            GatewayResponse response = RouteAndHandle(request);
            if (!response.IsSuccess)
            {
                throw new GatewayRejectionException(
                    request.RequestId,
                    request.RoutePath,
                    response.Rejection,
                    response.StatusCode,
                    response.Message);
            }

            return response;
        }

        /// <summary>
        /// Uses C# pattern matching across endpoint subtype and circuit state to recommend operational actions.
        /// </summary>
        public static string InspectEndpointHealth(ServiceEndpoint endpoint)
        {
            return endpoint switch
            {
                null => "Unknown endpoint",
                { Breaker.State: CircuitState.Open } =>
                    $"CRITICAL: {endpoint.EndpointId} circuit is OPEN; traffic fast-failing.",
                { Breaker.State: CircuitState.HalfOpen } =>
                    $"RECOVERING: {endpoint.EndpointId} is probing downstream in HALF-OPEN mode.",
                RestApiEndpoint { SupportsCaching: true } rest =>
                    $"HEALTHY: {rest.EndpointId} edge cache active ({rest.CacheHitLatencyMs:0.#}ms target).",
                GraphQlEndpoint gql when gql.MaxQueryDepth >= 6 =>
                    $"HEALTHY: {gql.EndpointId} GraphQL depth cap={gql.MaxQueryDepth} (watch expensive queries).",
                WebhookEndpoint hook =>
                    $"HEALTHY: {hook.EndpointId} async ingest -> topic '{hook.QueueTopic}'.",
                _ => $"HEALTHY: {endpoint.EndpointId} operating normally."
            };
        }

        public IEnumerable<(string EndpointId, int TotalRequests, int Succeeded, double AvgLatencyMs, decimal TotalCostUnits)>
            GetEndpointMetricsSummary()
        {
            return _responses
                .GroupBy(r => r.HandledBy)
                .OrderByDescending(g => g.Count())
                .Select(g => (
                    EndpointId: g.Key,
                    TotalRequests: g.Count(),
                    Succeeded: g.Count(r => r.IsSuccess),
                    AvgLatencyMs: g.Average(r => r.LatencyMs),
                    TotalCostUnits: g.Sum(r => r.CostUnits)));
        }

        public IEnumerable<(RejectionReason Reason, int Count)> GetRejectionBreakdown()
        {
            return _responses
                .Where(r => !r.IsSuccess && r.Rejection != RejectionReason.None)
                .GroupBy(r => r.Rejection)
                .OrderByDescending(g => g.Count())
                .Select(g => (Reason: g.Key, Count: g.Count()));
        }

        private GatewayResponse ExecuteMatchedEndpoint(GatewayRequest request)
        {
            // Longest-prefix match via IComparable<ServiceEndpoint>.
            ServiceEndpoint matched = _endpoints
                .OrderBy(e => e)
                .FirstOrDefault(e => e.MatchesPath(request.RoutePath));

            if (matched == null)
            {
                return new GatewayResponse(
                    request.RequestId,
                    404,
                    IsSuccess: false,
                    LatencyMs: 1.0,
                    HandledBy: GatewayName,
                    CostUnits: 0m,
                    Rejection: RejectionReason.RouteNotFound,
                    Message: $"No endpoint matched route '{request.RoutePath}'.");
            }

            return matched.ProcessRequest(request, _clock.UtcNow);
        }
    }

    #endregion

    #region Solution Runner

    /// <summary>
    /// Demonstrates middleware chaining, rate limiting, circuit breaker state transitions,
    /// contravariant telemetry sinks, pattern matching, and LINQ traffic analytics.
    /// </summary>
    public static class Day20261202Solution
    {
        public static void Run()
        {
            Console.WriteLine("================================================================================");
            Console.WriteLine("  Daily C# Practice (2026-12-02) - Resilient API Gateway & Traffic Governance");
            Console.WriteLine("================================================================================\n");

            SimulatedClock clock = new SimulatedClock(new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc));

            // Contravariance: InMemoryAuditSink implements ITelemetrySink<object>,
            // and is passed directly as ITelemetrySink<GatewayResponse>.
            InMemoryAuditSink auditSink = new InMemoryAuditSink();
            ApiGateway gateway = new ApiGateway("edge-gw-01", clock, auditSink);

            // Track simulated downstream outage toggle for /api/orders
            bool ordersOutageActive = false;

            RestApiEndpoint catalogApi = new RestApiEndpoint(
                endpointId: "EP-CATALOG",
                routePrefix: "/api/catalog",
                requiresAuth: false,
                maxPayloadBytes: 32_768,
                baseLatencyMs: 28.0,
                rateLimiter: new TokenBucketRateLimiter(new RateLimitPolicy(maxTokens: 3, refillTokensPerSecond: 1.0)),
                breaker: new CircuitBreaker("EP-CATALOG", failureThreshold: 3, openCooldown: TimeSpan.FromSeconds(20)),
                supportsCaching: true,
                cacheHitLatencyMs: 5.5);

            RestApiEndpoint ordersApi = new RestApiEndpoint(
                endpointId: "EP-ORDERS",
                routePrefix: "/api/orders",
                requiresAuth: true,
                maxPayloadBytes: 65_536,
                baseLatencyMs: 42.0,
                rateLimiter: new TokenBucketRateLimiter(new RateLimitPolicy(maxTokens: 15, refillTokensPerSecond: 5.0)),
                breaker: new CircuitBreaker("EP-ORDERS", failureThreshold: 2, openCooldown: TimeSpan.FromSeconds(15), halfOpenSuccessTarget: 2),
                supportsCaching: false,
                shouldFailPredicate: _ => ordersOutageActive);

            GraphQlEndpoint graphQlApi = new GraphQlEndpoint(
                endpointId: "EP-GRAPHQL",
                routePrefix: "/graphql",
                maxQueryDepth: 6,
                maxPayloadBytes: 16_384,
                baseLatencyMs: 25.0,
                rateLimiter: new TokenBucketRateLimiter(new RateLimitPolicy(maxTokens: 12, refillTokensPerSecond: 4.0)),
                breaker: new CircuitBreaker("EP-GRAPHQL"));

            WebhookEndpoint stripeWebhook = new WebhookEndpoint(
                endpointId: "EP-WEBHOOK-PAY",
                routePrefix: "/webhooks/payments",
                queueTopic: "payments.events.v1",
                maxPayloadBytes: 128_000,
                baseLatencyMs: 9.0,
                rateLimiter: new TokenBucketRateLimiter(new RateLimitPolicy(maxTokens: 50, refillTokensPerSecond: 10.0)),
                breaker: new CircuitBreaker("EP-WEBHOOK-PAY"));

            // Subscribe to circuit breaker state transitions
            foreach (ServiceEndpoint ep in new ServiceEndpoint[] { catalogApi, ordersApi, graphQlApi, stripeWebhook })
            {
                ep.Breaker.StateChanged += (_, e) =>
                {
                    Console.WriteLine($"  [CIRCUIT] {e.EndpointId}: {e.PreviousState} -> {e.NewState} ({e.Reason})");
                };
                gateway.RegisterEndpoint(ep);
            }

            // Compose middleware pipeline: (1) Correlation tagging, (2) Synthetic header latency overhead
            gateway
                .Use((req, next) =>
                {
                    GatewayResponse res = next(req);
                    return res with { Message = $"[{req.ClientId}] {res.Message}" };
                })
                .Use((req, next) =>
                {
                    GatewayResponse res = next(req);
                    return res with { LatencyMs = Math.Round(res.LatencyMs + 1.2, 2) };
                });

            // 1. Token-bucket burst exhaustion & refill
            Console.WriteLine("--- 1. Rate Limiting Burst & Refill (/api/catalog, maxTokens=3) ---");
            for (int i = 1; i <= 4; i++)
            {
                GatewayResponse r = gateway.RouteAndHandle(new GatewayRequest(
                    $"REQ-CAT-{i}", "client-alpha", "/api/catalog/items", HttpVerb.Get, 256, IsAuthenticated: false, clock.UtcNow));
                Console.WriteLine($"  Attempt {i}: HTTP {r.StatusCode} | {r.Message}");
            }

            clock.Advance(TimeSpan.FromSeconds(2));
            GatewayResponse refilled = gateway.RouteAndHandle(new GatewayRequest(
                "REQ-CAT-5", "client-alpha", "/api/catalog/items", HttpVerb.Get, 256, IsAuthenticated: false, clock.UtcNow));
            Console.WriteLine($"  After +2s refill: HTTP {refilled.StatusCode} | {refilled.Message}\n");

            // 2. Circuit breaker trip, open fast-fail, cooldown -> half-open -> closed recovery
            Console.WriteLine("--- 2. Circuit Breaker State Machine (/api/orders, threshold=2, cooldown=15s) ---");
            ordersOutageActive = true;
            for (int i = 1; i <= 3; i++)
            {
                GatewayResponse r = gateway.RouteAndHandle(new GatewayRequest(
                    $"REQ-ORD-FAIL-{i}", "client-beta", "/api/orders/101", HttpVerb.Post, 1024, IsAuthenticated: true, clock.UtcNow));
                Console.WriteLine($"  Outage call {i}: HTTP {r.StatusCode} ({r.Rejection}) | {r.Message}");
            }

            // Advance clock past 15s cooldown and restore backend
            clock.Advance(TimeSpan.FromSeconds(16));
            ordersOutageActive = false;
            for (int i = 1; i <= 2; i++)
            {
                GatewayResponse r = gateway.RouteAndHandle(new GatewayRequest(
                    $"REQ-ORD-PROBE-{i}", "client-beta", "/api/orders/101", HttpVerb.Post, 1024, IsAuthenticated: true, clock.UtcNow));
                Console.WriteLine($"  Recovery probe {i}: HTTP {r.StatusCode} | {r.Message}");
            }
            Console.WriteLine();

            // 3. GraphQL, Webhook & Strict RouteOrThrow exception handling
            Console.WriteLine("--- 3. GraphQL, Webhook & Strict Exception Guard ---");
            GatewayResponse gqlOk = gateway.RouteAndHandle(new GatewayRequest(
                "REQ-GQL-1", "client-gamma", "/graphql", HttpVerb.Post, 900, IsAuthenticated: true, clock.UtcNow, QueryDepth: 4));
            Console.WriteLine($"  GraphQL depth=4 : HTTP {gqlOk.StatusCode} | Cost: {gqlOk.CostUnits:0.00} units | {gqlOk.Message}");

            GatewayResponse hookOk = gateway.RouteAndHandle(new GatewayRequest(
                "REQ-WH-1", "stripe-relay", "/webhooks/payments", HttpVerb.Post, 2048, IsAuthenticated: true, clock.UtcNow));
            Console.WriteLine($"  Webhook POST    : HTTP {hookOk.StatusCode} | {hookOk.Message}");

            try
            {
                gateway.RouteOrThrow(new GatewayRequest(
                    "REQ-WH-BAD", "stripe-relay", "/webhooks/payments", HttpVerb.Get, 128, IsAuthenticated: true, clock.UtcNow));
            }
            catch (GatewayRejectionException ex)
            {
                Console.WriteLine($"  RouteOrThrow caught {ex.Reason} (HTTP {ex.StatusCode}): {ex.Message}\n");
            }

            // 4. Pattern-matched health inspection via gateway indexer & enumeration
            Console.WriteLine("--- 4. Endpoint Health & Route Table (Longest-Prefix Order) ---");
            foreach (ServiceEndpoint ep in gateway.Endpoints)
            {
                Console.WriteLine($"  {ep.DescribeEndpoint()}");
                Console.WriteLine($"    -> {ApiGateway.InspectEndpointHealth(gateway[ep.EndpointId])}");
            }

            // 5. LINQ Traffic Metrics & Rejection Breakdown
            Console.WriteLine("\n--- 5. Endpoint Traffic Metrics Summary ---");
            foreach (var row in gateway.GetEndpointMetricsSummary())
            {
                Console.WriteLine(
                    $"  {row.EndpointId,-16} | Total: {row.TotalRequests,2} | OK: {row.Succeeded,2} | Avg Latency: {row.AvgLatencyMs,5:0.0}ms | Cost: {row.TotalCostUnits,5:0.00} units");
            }

            Console.WriteLine("\n--- Rejection Breakdown ---");
            foreach (var rej in gateway.GetRejectionBreakdown())
            {
                Console.WriteLine($"  {rej.Reason,-18}: {rej.Count}");
            }

            Console.WriteLine($"\nContravariant Audit Log Count: {auditSink.Entries.Count} entries recorded.");
            Console.WriteLine("================================================================================");
        }
    }

    #endregion
}
