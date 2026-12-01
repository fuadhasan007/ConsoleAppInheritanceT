using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-01
    /// Topic: Pattern Matching, Custom Indexers &amp; Iterators (yield return), Events, Custom Exceptions, and Polymorphic Inheritance
    ///
    /// Problem Statement:
    /// Design a Cloud Workload &amp; Resource Quota Orchestrator:
    /// 1. Create an immutable value type 'ResourceSpec' (readonly record struct) representing CpuCores, MemoryGb, and GpuCount:
    ///    - Validate non-negative resource counts and disallow all-zero specs via a factory/constructor guard.
    ///    - Support '+' addition, '-' subtraction (clamped or validated), and '&lt;=' / '&gt;=' capacity comparison helpers.
    /// 2. Define enums ('WorkloadTier', 'WorkloadState', 'GpuPrecision'), an immutable 'ExecutionEvent' record,
    ///    a custom 'QuotaExceededException', and 'WorkloadAlertEventArgs' for cluster notifications.
    /// 3. Define focused interfaces:
    ///    - 'ISchedulable': WorkloadId, Tier, State, RequestedResources, and TransitionState().
    ///    - 'IScalable': MinInstances, MaxInstances, CurrentInstances, and ScaleTo(int targetInstances).
    /// 4. Build an abstract base class 'CloudWorkload' implementing ISchedulable and IComparable&lt;CloudWorkload&gt;:
    ///    - Encapsulate execution history ('IReadOnlyList&lt;ExecutionEvent&gt;') and common validation.
    ///    - Order workloads by Tier descending, then WorkloadId ascending.
    ///    - Declare abstract 'EstimateHourlyCost()' and virtual 'GetDiagnosticSummary()'.
    /// 5. Implement derived workload classes:
    ///    - 'BatchJobWorkload' (CloudWorkload): EstimatedDurationHours and IsSpotInstance (35% spot discount).
    ///    - 'WebServiceWorkload' (CloudWorkload, IScalable): Auto-scalable replica count and traffic-adjusted cost.
    ///    - 'GpuInferenceWorkload' (sealed, CloudWorkload, IScalable): Requires at least 1 GPU, tracks ModelName
    ///      and GpuPrecision (FP32/FP16/INT8), and scales GPU resource requests with instance count.
    /// 6. Build 'ComputeCluster' implementing IEnumerable&lt;CloudWorkload&gt;:
    ///    - Provide a string indexer ('this[string workloadId]') for direct workload lookup.
    ///    - Raise 'WorkloadAlert' events on high cluster utilization (&gt;= 85% CPU) or Critical workload throttling.
    ///    - Use C# pattern matching ('switch' expressions with type, property, and relational patterns) in
    ///      'RecommendPlacementPolicy(CloudWorkload)' to classify placement strategies.
    ///    - Implement 'DispatchPending()' using priority order and quota checks, throwing/recording
    ///      'QuotaExceededException' when capacity is insufficient.
    ///    - Expose a 'yield return' iterator 'GetWorkloadsByState(WorkloadState)' and LINQ cost breakdown reporting.
    /// </summary>

    #region Supporting Types, Enums, Records & Exceptions

    /// <summary>
    /// Scheduling priority tier for cloud workloads.
    /// </summary>
    public enum WorkloadTier
    {
        Batch = 1,
        Interactive = 2,
        Realtime = 3,
        Critical = 4
    }

    /// <summary>
    /// Lifecycle state of a workload inside a compute cluster.
    /// </summary>
    public enum WorkloadState
    {
        Queued,
        Running,
        Completed,
        Failed,
        Throttled
    }

    /// <summary>
    /// Numerical precision mode used by GPU inference workloads.
    /// </summary>
    public enum GpuPrecision
    {
        FP32,
        FP16,
        INT8
    }

    /// <summary>
    /// Immutable value type representing compute resource requirements or cluster capacity.
    /// </summary>
    public readonly record struct ResourceSpec
    {
        public int CpuCores { get; }
        public int MemoryGb { get; }
        public int GpuCount { get; }

        public ResourceSpec(int cpuCores, int memoryGb, int gpuCount = 0)
        {
            if (cpuCores < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(cpuCores), "CPU cores cannot be negative.");
            }
            if (memoryGb < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(memoryGb), "Memory GB cannot be negative.");
            }
            if (gpuCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(gpuCount), "GPU count cannot be negative.");
            }

            CpuCores = cpuCores;
            MemoryGb = memoryGb;
            GpuCount = gpuCount;
        }

        public static ResourceSpec Zero => new ResourceSpec(0, 0, 0);

        public bool IsEmpty => CpuCores == 0 && MemoryGb == 0 && GpuCount == 0;

        public bool FitsWithin(ResourceSpec available)
        {
            return CpuCores <= available.CpuCores
                && MemoryGb <= available.MemoryGb
                && GpuCount <= available.GpuCount;
        }

        public ResourceSpec ScaleBy(int instances)
        {
            if (instances < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(instances), "Instance count must be at least 1.");
            }

            return new ResourceSpec(CpuCores * instances, MemoryGb * instances, GpuCount * instances);
        }

        public static ResourceSpec operator +(ResourceSpec left, ResourceSpec right)
            => new ResourceSpec(left.CpuCores + right.CpuCores, left.MemoryGb + right.MemoryGb, left.GpuCount + right.GpuCount);

        public static ResourceSpec operator -(ResourceSpec left, ResourceSpec right)
        {
            if (!right.FitsWithin(left))
            {
                throw new QuotaExceededException(right, left, "Insufficient capacity to subtract requested resources.");
            }

            return new ResourceSpec(left.CpuCores - right.CpuCores, left.MemoryGb - right.MemoryGb, left.GpuCount - right.GpuCount);
        }

        public override string ToString() => $"{CpuCores} vCPU / {MemoryGb} GB RAM / {GpuCount} GPU";
    }

    /// <summary>
    /// Immutable audit log entry capturing a workload state transition.
    /// </summary>
    public sealed record ExecutionEvent(DateTime Timestamp, string WorkloadId, WorkloadState NewState, string Details);

    /// <summary>
    /// Exception thrown when a cluster does not have enough capacity to admit or scale a workload.
    /// </summary>
    public sealed class QuotaExceededException : Exception
    {
        public ResourceSpec Requested { get; }
        public ResourceSpec Available { get; }

        public QuotaExceededException(ResourceSpec requested, ResourceSpec available, string message = null)
            : base(message ?? $"Quota exceeded: requested ({requested}), available ({available}).")
        {
            Requested = requested;
            Available = available;
        }
    }

    /// <summary>
    /// Event payload raised when a compute cluster detects resource pressure or critical throttling.
    /// </summary>
    public sealed class WorkloadAlertEventArgs : EventArgs
    {
        public string WorkloadId { get; }
        public string AlertType { get; }
        public string Message { get; }
        public DateTime RaisedAt { get; }

        public WorkloadAlertEventArgs(string workloadId, string alertType, string message, DateTime raisedAt)
        {
            WorkloadId = workloadId;
            AlertType = alertType;
            Message = message;
            RaisedAt = raisedAt;
        }
    }

    #endregion

    #region Interfaces

    /// <summary>
    /// Contract for workloads managed by a cluster scheduler.
    /// </summary>
    public interface ISchedulable
    {
        string WorkloadId { get; }
        WorkloadTier Tier { get; }
        WorkloadState State { get; }
        ResourceSpec RequestedResources { get; }

        void TransitionState(WorkloadState newState, string details, DateTime? timestamp = null);
    }

    /// <summary>
    /// Contract for workloads that support horizontal scaling across multiple instances.
    /// </summary>
    public interface IScalable
    {
        int MinInstances { get; }
        int MaxInstances { get; }
        int CurrentInstances { get; }

        bool ScaleTo(int targetInstances);
    }

    #endregion

    #region Workload Hierarchy

    /// <summary>
    /// Abstract base class for all orchestratable cloud workloads.
    /// </summary>
    public abstract class CloudWorkload : ISchedulable, IComparable<CloudWorkload>
    {
        private readonly List<ExecutionEvent> history = new List<ExecutionEvent>();

        public string WorkloadId { get; }
        public string ServiceName { get; }
        public WorkloadTier Tier { get; }
        public WorkloadState State { get; private set; }
        public decimal BaseHourlyRate { get; }

        /// <summary>
        /// Total resources requested by the workload in its current configuration.
        /// Derived scalable workloads may override this to multiply by active instances.
        /// </summary>
        public virtual ResourceSpec RequestedResources => PerInstanceResources;

        protected ResourceSpec PerInstanceResources { get; }

        public IReadOnlyList<ExecutionEvent> History => history.AsReadOnly();

        protected CloudWorkload(
            string workloadId,
            string serviceName,
            WorkloadTier tier,
            ResourceSpec perInstanceResources,
            decimal baseHourlyRate)
        {
            if (string.IsNullOrWhiteSpace(workloadId))
            {
                throw new ArgumentException("Workload ID cannot be empty.", nameof(workloadId));
            }
            if (string.IsNullOrWhiteSpace(serviceName))
            {
                throw new ArgumentException("Service name cannot be empty.", nameof(serviceName));
            }
            if (perInstanceResources.IsEmpty)
            {
                throw new ArgumentException("Workload must request non-zero resources.", nameof(perInstanceResources));
            }
            if (baseHourlyRate <= 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(baseHourlyRate), "Base hourly rate must be positive.");
            }

            WorkloadId = workloadId.Trim().ToUpperInvariant();
            ServiceName = serviceName.Trim();
            Tier = tier;
            PerInstanceResources = perInstanceResources;
            BaseHourlyRate = decimal.Round(baseHourlyRate, 2);
            State = WorkloadState.Queued;

            history.Add(new ExecutionEvent(DateTime.UtcNow, WorkloadId, WorkloadState.Queued, "Registered in cluster queue"));
        }

        public void TransitionState(WorkloadState newState, string details, DateTime? timestamp = null)
        {
            if (State == WorkloadState.Completed && newState == WorkloadState.Running)
            {
                throw new InvalidOperationException($"Completed workload '{WorkloadId}' cannot transition back to Running.");
            }

            State = newState;
            string note = string.IsNullOrWhiteSpace(details) ? $"State changed to {newState}" : details.Trim();
            history.Add(new ExecutionEvent(timestamp ?? DateTime.UtcNow, WorkloadId, newState, note));
        }

        public int CompareTo(CloudWorkload other)
        {
            if (other is null)
            {
                return -1;
            }

            // Higher priority tier sorts first; ties break alphabetically by WorkloadId.
            int tierComparison = other.Tier.CompareTo(Tier);
            return tierComparison != 0
                ? tierComparison
                : string.Compare(WorkloadId, other.WorkloadId, StringComparison.Ordinal);
        }

        public abstract decimal EstimateHourlyCost();

        public virtual string GetDiagnosticSummary()
        {
            return $"[{WorkloadId}] {ServiceName,-22} | Tier: {Tier,-11} | State: {State,-9} | Req: {RequestedResources} | Est: ${EstimateHourlyCost():N2}/hr";
        }
    }

    /// <summary>
    /// Finite-duration batch processing job with optional spot-capacity pricing.
    /// </summary>
    public class BatchJobWorkload : CloudWorkload
    {
        public double EstimatedDurationHours { get; }
        public bool IsSpotInstance { get; }

        public BatchJobWorkload(
            string workloadId,
            string serviceName,
            ResourceSpec resources,
            decimal baseHourlyRate,
            double estimatedDurationHours,
            bool isSpotInstance = false,
            WorkloadTier tier = WorkloadTier.Batch)
            : base(workloadId, serviceName, tier, resources, baseHourlyRate)
        {
            if (estimatedDurationHours <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(estimatedDurationHours), "Duration must be positive.");
            }

            EstimatedDurationHours = estimatedDurationHours;
            IsSpotInstance = isSpotInstance;
        }

        public override decimal EstimateHourlyCost()
        {
            decimal discountMultiplier = IsSpotInstance ? 0.65m : 1.00m;
            return decimal.Round(BaseHourlyRate * discountMultiplier, 2);
        }

        public decimal EstimateTotalRunCost()
            => decimal.Round(EstimateHourlyCost() * (decimal)EstimatedDurationHours, 2);

        public override string GetDiagnosticSummary()
            => base.GetDiagnosticSummary() + $" | Batch ({EstimatedDurationHours:N1}h, {(IsSpotInstance ? "Spot" : "On-Demand")})";
    }

    /// <summary>
    /// Horizontally scalable stateless web service workload.
    /// </summary>
    public class WebServiceWorkload : CloudWorkload, IScalable
    {
        public int MinInstances { get; }
        public int MaxInstances { get; }
        public int CurrentInstances { get; private set; }
        public int TargetRps { get; }

        public override ResourceSpec RequestedResources => PerInstanceResources.ScaleBy(CurrentInstances);

        public WebServiceWorkload(
            string workloadId,
            string serviceName,
            ResourceSpec perInstanceResources,
            decimal baseHourlyRatePerInstance,
            int minInstances,
            int maxInstances,
            int targetRps,
            WorkloadTier tier = WorkloadTier.Realtime)
            : base(workloadId, serviceName, tier, perInstanceResources, baseHourlyRatePerInstance)
        {
            if (minInstances < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minInstances), "Minimum instances must be at least 1.");
            }
            if (maxInstances < minInstances)
            {
                throw new ArgumentOutOfRangeException(nameof(maxInstances), "Max instances cannot be less than min instances.");
            }
            if (targetRps < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(targetRps), "Target RPS cannot be negative.");
            }

            MinInstances = minInstances;
            MaxInstances = maxInstances;
            CurrentInstances = minInstances;
            TargetRps = targetRps;
        }

        public bool ScaleTo(int targetInstances)
        {
            if (targetInstances < MinInstances || targetInstances > MaxInstances)
            {
                return false;
            }

            if (targetInstances == CurrentInstances)
            {
                return true;
            }

            int previous = CurrentInstances;
            CurrentInstances = targetInstances;
            TransitionState(State, $"Scaled instances {previous} -> {CurrentInstances}");
            return true;
        }

        public override decimal EstimateHourlyCost()
        {
            decimal trafficOverhead = TargetRps > 5000 ? 1.15m : 1.00m;
            return decimal.Round(BaseHourlyRate * CurrentInstances * trafficOverhead, 2);
        }

        public override string GetDiagnosticSummary()
            => base.GetDiagnosticSummary() + $" | Replicas: {CurrentInstances}/{MaxInstances} | RPS: {TargetRps}";
    }

    /// <summary>
    /// Sealed GPU-accelerated AI inference workload supporting multi-replica scaling and precision pricing.
    /// </summary>
    public sealed class GpuInferenceWorkload : CloudWorkload, IScalable
    {
        public string ModelName { get; }
        public GpuPrecision Precision { get; }
        public int MinInstances { get; }
        public int MaxInstances { get; }
        public int CurrentInstances { get; private set; }

        public override ResourceSpec RequestedResources => PerInstanceResources.ScaleBy(CurrentInstances);

        public GpuInferenceWorkload(
            string workloadId,
            string serviceName,
            string modelName,
            GpuPrecision precision,
            ResourceSpec perInstanceResources,
            decimal baseHourlyRatePerInstance,
            int minInstances = 1,
            int maxInstances = 4,
            WorkloadTier tier = WorkloadTier.Critical)
            : base(workloadId, serviceName, tier, perInstanceResources, baseHourlyRatePerInstance)
        {
            if (string.IsNullOrWhiteSpace(modelName))
            {
                throw new ArgumentException("Model name cannot be empty.", nameof(modelName));
            }
            if (perInstanceResources.GpuCount < 1)
            {
                throw new ArgumentException("GPU inference workload must request at least 1 GPU per instance.", nameof(perInstanceResources));
            }
            if (minInstances < 1 || maxInstances < minInstances)
            {
                throw new ArgumentOutOfRangeException(nameof(minInstances), "Invalid min/max GPU replica bounds.");
            }

            ModelName = modelName.Trim();
            Precision = precision;
            MinInstances = minInstances;
            MaxInstances = maxInstances;
            CurrentInstances = minInstances;
        }

        public bool ScaleTo(int targetInstances)
        {
            if (targetInstances < MinInstances || targetInstances > MaxInstances)
            {
                return false;
            }

            if (targetInstances != CurrentInstances)
            {
                int previous = CurrentInstances;
                CurrentInstances = targetInstances;
                TransitionState(State, $"Scaled GPU replicas {previous} -> {CurrentInstances}");
            }

            return true;
        }

        public override decimal EstimateHourlyCost()
        {
            decimal precisionFactor = Precision switch
            {
                GpuPrecision.FP32 => 1.35m,
                GpuPrecision.FP16 => 1.00m,
                GpuPrecision.INT8 => 0.80m,
                _ => 1.00m
            };

            return decimal.Round(BaseHourlyRate * CurrentInstances * precisionFactor, 2);
        }

        public override string GetDiagnosticSummary()
            => base.GetDiagnosticSummary() + $" | Model: {ModelName} ({Precision}) | Replicas: {CurrentInstances}/{MaxInstances}";
    }

    #endregion

    #region Cluster Orchestrator (Indexer, Events, Pattern Matching, Iterator)

    /// <summary>
    /// Manages admission, scheduling, scaling, and telemetry for cloud workloads in a compute cluster.
    /// </summary>
    public class ComputeCluster : IEnumerable<CloudWorkload>
    {
        private readonly Dictionary<string, CloudWorkload> workloads = new Dictionary<string, CloudWorkload>(StringComparer.OrdinalIgnoreCase);

        public string ClusterName { get; }
        public ResourceSpec TotalCapacity { get; }

        public event EventHandler<WorkloadAlertEventArgs> WorkloadAlert;

        public ComputeCluster(string clusterName, ResourceSpec totalCapacity)
        {
            if (string.IsNullOrWhiteSpace(clusterName))
            {
                throw new ArgumentException("Cluster name cannot be empty.", nameof(clusterName));
            }
            if (totalCapacity.IsEmpty)
            {
                throw new ArgumentException("Cluster total capacity must be greater than zero.", nameof(totalCapacity));
            }

            ClusterName = clusterName.Trim();
            TotalCapacity = totalCapacity;
        }

        /// <summary>
        /// Custom indexer enabling direct workload lookup by ID.
        /// </summary>
        public CloudWorkload this[string workloadId]
        {
            get
            {
                if (string.IsNullOrWhiteSpace(workloadId) || !workloads.TryGetValue(workloadId.Trim(), out CloudWorkload workload))
                {
                    throw new KeyNotFoundException($"Workload '{workloadId}' was not found in cluster '{ClusterName}'.");
                }

                return workload;
            }
        }

        public ResourceSpec AllocatedCapacity
        {
            get
            {
                ResourceSpec used = ResourceSpec.Zero;
                foreach (CloudWorkload workload in workloads.Values.Where(w => w.State == WorkloadState.Running))
                {
                    used += workload.RequestedResources;
                }
                return used;
            }
        }

        public ResourceSpec AvailableCapacity => TotalCapacity - AllocatedCapacity;

        public double CpuUtilizationPercent
            => TotalCapacity.CpuCores == 0
                ? 0.0
                : Math.Round((double)AllocatedCapacity.CpuCores / TotalCapacity.CpuCores * 100.0, 1);

        public void Submit(CloudWorkload workload)
        {
            if (workload is null)
            {
                throw new ArgumentNullException(nameof(workload));
            }

            if (workloads.ContainsKey(workload.WorkloadId))
            {
                throw new InvalidOperationException($"Duplicate workload ID '{workload.WorkloadId}'.");
            }

            workloads.Add(workload.WorkloadId, workload);
        }

        /// <summary>
        /// Uses C# pattern matching (type, property, and relational patterns) to classify placement policy.
        /// </summary>
        public static string RecommendPlacementPolicy(CloudWorkload workload) => workload switch
        {
            null => throw new ArgumentNullException(nameof(workload)),
            GpuInferenceWorkload { Precision: GpuPrecision.FP32, Tier: WorkloadTier.Critical } => "Dedicated-NVLink-Node (High-VRAM Isolation)",
            GpuInferenceWorkload { RequestedResources.GpuCount: >= 2 } => "Multi-GPU-Affinity-Pool",
            GpuInferenceWorkload => "Shared-GPU-NodePool",
            WebServiceWorkload { TargetRps: >= 5000, CurrentInstances: >= 2 } => "Multi-AZ-Spread-Ingress",
            WebServiceWorkload => "Standard-Rolling-Spread",
            BatchJobWorkload { IsSpotInstance: true, Tier: WorkloadTier.Batch } => "Preemptible-Spot-Pool",
            BatchJobWorkload { EstimatedDurationHours: >= 8.0 } => "Long-Running-Compute-Optimized",
            _ => "General-Purpose-Pool"
        };

        /// <summary>
        /// Dispatches queued workloads in priority order, respecting cluster quota and an optional admission filter.
        /// </summary>
        public IReadOnlyList<string> DispatchPending(Func<CloudWorkload, bool> admissionFilter = null, DateTime? now = null)
        {
            DateTime dispatchTime = now ?? DateTime.UtcNow;
            List<string> throttledIds = new List<string>();

            foreach (CloudWorkload workload in workloads.Values
                .Where(w => w.State == WorkloadState.Queued || w.State == WorkloadState.Throttled)
                .OrderBy(w => w))
            {
                if (admissionFilter != null && !admissionFilter(workload))
                {
                    workload.TransitionState(WorkloadState.Throttled, "Deferred by admission policy", dispatchTime);
                    throttledIds.Add(workload.WorkloadId);
                    continue;
                }

                try
                {
                    ResourceSpec available = AvailableCapacity;
                    if (!workload.RequestedResources.FitsWithin(available))
                    {
                        throw new QuotaExceededException(workload.RequestedResources, available);
                    }

                    string policy = RecommendPlacementPolicy(workload);
                    workload.TransitionState(WorkloadState.Running, $"Scheduled on {policy}", dispatchTime);

                    if (CpuUtilizationPercent >= 85.0)
                    {
                        RaiseAlert(workload.WorkloadId, "HIGH_CPU_UTILIZATION",
                            $"Cluster CPU utilization reached {CpuUtilizationPercent:N1}%.", dispatchTime);
                    }
                }
                catch (QuotaExceededException ex)
                {
                    workload.TransitionState(WorkloadState.Throttled, ex.Message, dispatchTime);
                    throttledIds.Add(workload.WorkloadId);

                    if (workload.Tier >= WorkloadTier.Realtime)
                    {
                        RaiseAlert(workload.WorkloadId, "PRIORITY_THROTTLED", ex.Message, dispatchTime);
                    }
                }
            }

            return throttledIds.AsReadOnly();
        }

        /// <summary>
        /// Attempts to horizontally scale an IScalable workload while enforcing cluster resource quota.
        /// </summary>
        public void ScaleWorkload(string workloadId, int targetInstances, DateTime? now = null)
        {
            CloudWorkload workload = this[workloadId];
            if (workload is not IScalable scalable)
            {
                throw new InvalidOperationException($"Workload '{workload.WorkloadId}' does not support horizontal scaling.");
            }

            int previousInstances = scalable.CurrentInstances;
            ResourceSpec previousResources = workload.RequestedResources;

            if (!scalable.ScaleTo(targetInstances))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(targetInstances),
                    $"Target {targetInstances} is outside [{scalable.MinInstances}, {scalable.MaxInstances}] for '{workload.WorkloadId}'.");
            }

            if (workload.State == WorkloadState.Running)
            {
                ResourceSpec delta = new ResourceSpec(
                    Math.Max(0, workload.RequestedResources.CpuCores - previousResources.CpuCores),
                    Math.Max(0, workload.RequestedResources.MemoryGb - previousResources.MemoryGb),
                    Math.Max(0, workload.RequestedResources.GpuCount - previousResources.GpuCount));

                // AvailableCapacity already reflects the updated RequestedResources, so check if total allocated now exceeds TotalCapacity.
                if (!AllocatedCapacity.FitsWithin(TotalCapacity))
                {
                    scalable.ScaleTo(previousInstances);
                    throw new QuotaExceededException(delta, TotalCapacity - (AllocatedCapacity - delta));
                }

                if (CpuUtilizationPercent >= 85.0)
                {
                    RaiseAlert(workload.WorkloadId, "SCALE_PRESSURE",
                        $"Scaled '{workload.WorkloadId}' to {targetInstances} replicas; cluster CPU now at {CpuUtilizationPercent:N1}%.",
                        now ?? DateTime.UtcNow);
                }
            }
        }

        /// <summary>
        /// Deferred iterator returning workloads matching a given lifecycle state.
        /// </summary>
        public IEnumerable<CloudWorkload> GetWorkloadsByState(WorkloadState state)
        {
            foreach (CloudWorkload workload in workloads.Values.OrderBy(w => w))
            {
                if (workload.State == state)
                {
                    yield return workload;
                }
            }
        }

        public IEnumerable<(WorkloadTier Tier, int Count, decimal HourlyCost)> GetTierCostBreakdown()
        {
            return workloads.Values
                .Where(w => w.State == WorkloadState.Running)
                .GroupBy(w => w.Tier)
                .OrderByDescending(g => g.Key)
                .Select(g => (
                    Tier: g.Key,
                    Count: g.Count(),
                    HourlyCost: g.Sum(w => w.EstimateHourlyCost())
                ));
        }

        public IEnumerator<CloudWorkload> GetEnumerator()
            => workloads.Values.OrderBy(w => w).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private void RaiseAlert(string workloadId, string alertType, string message, DateTime timestamp)
        {
            WorkloadAlert?.Invoke(this, new WorkloadAlertEventArgs(workloadId, alertType, message, timestamp));
        }
    }

    #endregion

    #region Solution Runner

    /// <summary>
    /// Demonstrates pattern matching placement, custom indexers, yield iterators, events, and quota enforcement.
    /// </summary>
    public static class Day20261201Solution
    {
        public static void Run()
        {
            Console.WriteLine("==========================================================================");
            Console.WriteLine("  Daily C# Practice (2026-12-01) - Cloud Workload & Quota Orchestrator");
            Console.WriteLine("==========================================================================\n");

            ComputeCluster cluster = new ComputeCluster(
                "ap-south-prod-01",
                new ResourceSpec(cpuCores: 64, memoryGb: 256, gpuCount: 4));

            List<WorkloadAlertEventArgs> alerts = new List<WorkloadAlertEventArgs>();
            cluster.WorkloadAlert += (_, e) =>
            {
                alerts.Add(e);
                Console.WriteLine($"  [ALERT:{e.AlertType}] ({e.WorkloadId}) {e.Message}");
            };

            // 1. Register diverse workloads
            GpuInferenceWorkload llmInference = new GpuInferenceWorkload(
                "GPU-LLM-01",
                "VisionChat-Inference",
                modelName: "Llama-3-70B-Quant",
                precision: GpuPrecision.FP16,
                perInstanceResources: new ResourceSpec(cpuCores: 12, memoryGb: 64, gpuCount: 2),
                baseHourlyRatePerInstance: 6.40m,
                minInstances: 1,
                maxInstances: 3);

            WebServiceWorkload gatewayApi = new WebServiceWorkload(
                "WEB-GW-01",
                "Public-API-Gateway",
                perInstanceResources: new ResourceSpec(cpuCores: 4, memoryGb: 16),
                baseHourlyRatePerInstance: 0.85m,
                minInstances: 2,
                maxInstances: 6,
                targetRps: 6500);

            BatchJobWorkload etlNightly = new BatchJobWorkload(
                "BAT-ETL-01",
                "Clickstream-Rollup",
                resources: new ResourceSpec(cpuCores: 16, memoryGb: 48),
                baseHourlyRate: 2.20m,
                estimatedDurationHours: 6.5,
                isSpotInstance: true);

            GpuInferenceWorkload heavyTrain = new GpuInferenceWorkload(
                "GPU-BIG-02",
                "Embedding-Reindex",
                modelName: "Embed-XL-FP32",
                precision: GpuPrecision.FP32,
                perInstanceResources: new ResourceSpec(cpuCores: 16, memoryGb: 96, gpuCount: 3),
                baseHourlyRatePerInstance: 8.10m,
                minInstances: 1,
                maxInstances: 2,
                tier: WorkloadTier.Critical);

            BatchJobWorkload archiveCompact = new BatchJobWorkload(
                "BAT-ARC-02",
                "ColdStorage-Compact",
                resources: new ResourceSpec(cpuCores: 8, memoryGb: 32),
                baseHourlyRate: 1.40m,
                estimatedDurationHours: 10.0,
                isSpotInstance: false);

            cluster.Submit(etlNightly);
            cluster.Submit(gatewayApi);
            cluster.Submit(llmInference);
            cluster.Submit(heavyTrain);
            cluster.Submit(archiveCompact);

            // 2. Dispatch in priority order (note heavyTrain requests 3 GPUs after llmInference already takes 2 of 4)
            DateTime now = new DateTime(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);
            Console.WriteLine("--- Dispatching Pending Workloads ---");
            IReadOnlyList<string> throttled = cluster.DispatchPending(now: now);
            Console.WriteLine($"Throttled workloads count: {throttled.Count} ({string.Join(", ", throttled)})\n");

            // 3. Scale a running web service via indexer lookup & test quota guard
            Console.WriteLine("--- Scaling WEB-GW-01 via Cluster Indexer ---");
            cluster.ScaleWorkload("WEB-GW-01", targetInstances: 4, now: now.AddMinutes(10));
            Console.WriteLine("  Updated: " + cluster["WEB-GW-01"].GetDiagnosticSummary());

            try
            {
                cluster.ScaleWorkload("GPU-LLM-01", targetInstances: 3, now: now.AddMinutes(15));
            }
            catch (QuotaExceededException ex)
            {
                Console.WriteLine($"  Expected scale rejection: {ex.Message}\n");
            }

            // 4. Iterate cluster directly via IEnumerable<CloudWorkload> & pattern-matched placement
            Console.WriteLine("--- All Cluster Workloads & Placement Policies ---");
            foreach (CloudWorkload workload in cluster)
            {
                string policy = ComputeCluster.RecommendPlacementPolicy(workload);
                Console.WriteLine($"  {workload.GetDiagnosticSummary()}");
                Console.WriteLine($"      Policy: {policy}");
            }

            // 5. Query state with deferred yield iterator & LINQ cost breakdown
            Console.WriteLine("\n--- Running Workloads (yield iterator) ---");
            foreach (CloudWorkload running in cluster.GetWorkloadsByState(WorkloadState.Running))
            {
                Console.WriteLine($"  * {running.WorkloadId,-10} | {running.RequestedResources}");
            }

            Console.WriteLine("\n--- Active Hourly Cost Breakdown by Tier ---");
            decimal totalHourly = 0m;
            foreach (var row in cluster.GetTierCostBreakdown())
            {
                totalHourly += row.HourlyCost;
                Console.WriteLine($"  {row.Tier,-11} | Running: {row.Count} | Cost: ${row.HourlyCost,6:N2}/hr");
            }

            Console.WriteLine($"\nCluster Capacity : {cluster.TotalCapacity}");
            Console.WriteLine($"Allocated        : {cluster.AllocatedCapacity} ({cluster.CpuUtilizationPercent:N1}% CPU)");
            Console.WriteLine($"Available        : {cluster.AvailableCapacity}");
            Console.WriteLine($"Total Run Rate   : ${totalHourly:N2}/hr | Alerts Raised: {alerts.Count}");
            Console.WriteLine("==========================================================================");
        }
    }

    #endregion
}
