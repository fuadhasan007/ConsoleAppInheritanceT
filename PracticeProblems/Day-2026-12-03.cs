using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-03
    /// Topic: DAG Topological Scheduling, Retry Policies (Strategy Pattern), Generic Variance (in/out),
    ///        Polymorphic Inheritance, Custom Exceptions, Pattern Matching, and LINQ Analytics
    ///
    /// Problem Statement:
    /// Design a Distributed Task Scheduler &amp; DAG Workflow Engine:
    /// 1. Define domain enums ('TaskExecutionState', 'RetryBackoffStrategy', 'TaskFailureKind'),
    ///    an immutable value type 'ExecutionBudget' (readonly record struct), immutable records
    ///    ('TaskOutcome', 'TaskResult', 'TaskEventRecord'), 'TaskStateChangedEventArgs', and a
    ///    custom 'WorkflowCycleException' carrying the detected cycle path.
    /// 2. Define focused interfaces demonstrating SRP and generic variance:
    ///    - 'IWorkflowNode': node identity, dependencies, budget, and state.
    ///    - 'IRetryPolicy': backoff delay calculation and transient retry decision.
    ///    - 'IWorkflowObserver&lt;in TEvent&gt;': contravariant observer interface.
    ///    - 'IResultFormatter&lt;out TOutput&gt;': covariant output provider interface.
    /// 3. Implement 'BackoffRetryPolicy' supporting Fixed, Linear, and Exponential backoff with
    ///    a configurable maximum delay cap, plus a 'WorkflowContext' shared state store.
    /// 4. Build an abstract 'WorkflowTask' base class implementing 'IWorkflowNode' and
    ///    'IComparable&lt;WorkflowTask&gt;' (Priority descending, then Id ascending):
    ///    - Encapsulate dependency IDs, retry history, and state transitions with events.
    ///    - Provide template execution 'ExecuteWithRetries' delegating to abstract 'ExecuteAttemptCore'.
    ///    - Provide virtual 'EstimateCostCredits' and 'DescribeTask' methods.
    /// 5. Implement derived task types:
    ///    - 'ShellCommandTask': simulates CLI steps with configurable transient fault injection.
    ///    - 'HttpWebhookTask': validates webhook URLs, supports idempotency keys, and fails permanently on 4xx-style faults.
    ///    - 'DataTransformTask' (sealed): transforms upstream record counts from 'WorkflowContext' and exposes covariant summaries.
    /// 6. Build 'WorkflowDagEngine' implementing 'IEnumerable&lt;WorkflowTask&gt;':
    ///    - Provide a string indexer ('this[string taskId]').
    ///    - Validate the DAG and compute a priority-aware topological order (Kahn's algorithm),
    ///      throwing 'WorkflowCycleException' with the cycle path if cycles exist.
    ///    - Propagate upstream failures to skip dependent downstream tasks unless 'AllowRunOnUpstreamFailure' is set.
    ///    - Provide pattern-matched health inspection ('ClassifyTaskHealth'), a 'yield return' iterator
    ///      'GetTasksByState', and LINQ workflow execution &amp; cost analytics.
    /// </summary>

    #region Supporting Types, Enums, Value Objects, Records & Exceptions

    /// <summary>
    /// Lifecycle state of a workflow task inside the DAG engine.
    /// </summary>
    public enum TaskExecutionState
    {
        Pending,
        Ready,
        Running,
        Succeeded,
        Failed,
        Skipped
    }

    /// <summary>
    /// Backoff strategy used between retry attempts.
    /// </summary>
    public enum RetryBackoffStrategy
    {
        Fixed,
        Linear,
        Exponential
    }

    /// <summary>
    /// Categorizes why a task attempt failed so retry policies can decide whether to retry.
    /// </summary>
    public enum TaskFailureKind
    {
        None,
        Transient,
        Permanent,
        DependencyFailed
    }

    /// <summary>
    /// Immutable resource and retry budget attached to a workflow task.
    /// </summary>
    public readonly record struct ExecutionBudget
    {
        public int MaxRetries { get; }
        public TimeSpan Timeout { get; }
        public int CpuUnits { get; }

        public ExecutionBudget(int maxRetries, TimeSpan timeout, int cpuUnits)
        {
            if (maxRetries < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxRetries), "MaxRetries cannot be negative.");
            }
            if (timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be greater than zero.");
            }
            if (cpuUnits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(cpuUnits), "CpuUnits must be positive.");
            }

            MaxRetries = maxRetries;
            Timeout = timeout;
            CpuUnits = cpuUnits;
        }

        /// <summary>
        /// Returns a copy of this budget with an adjusted retry allowance.
        /// </summary>
        public ExecutionBudget WithMaxRetries(int maxRetries) => new(maxRetries, Timeout, CpuUnits);
    }

    /// <summary>
    /// Outcome of a single execution attempt inside <see cref="WorkflowTask"/>.
    /// </summary>
    public sealed record TaskOutcome(
        bool IsSuccess,
        TaskFailureKind FailureKind,
        int SimulatedDurationMs,
        string Message,
        int? ProducedRecords = null);

    /// <summary>
    /// Final execution summary for a completed, failed, or skipped task.
    /// </summary>
    public sealed record TaskResult(
        string TaskId,
        TaskExecutionState FinalState,
        int Attempts,
        int TotalDurationMs,
        string Summary,
        TaskFailureKind FailureKind);

    /// <summary>
    /// Structured event record emitted during workflow orchestration.
    /// </summary>
    public sealed record TaskEventRecord(
        DateTime TimestampUtc,
        string TaskId,
        TaskExecutionState State,
        int Attempt,
        string Details);

    /// <summary>
    /// Event arguments raised whenever a workflow task transitions between states.
    /// </summary>
    public sealed class TaskStateChangedEventArgs : EventArgs
    {
        public string TaskId { get; }
        public TaskExecutionState PreviousState { get; }
        public TaskExecutionState NewState { get; }
        public string Reason { get; }

        public TaskStateChangedEventArgs(
            string taskId,
            TaskExecutionState previousState,
            TaskExecutionState newState,
            string reason)
        {
            TaskId = taskId;
            PreviousState = previousState;
            NewState = newState;
            Reason = reason;
        }
    }

    /// <summary>
    /// Exception thrown when a cyclic dependency is detected in the workflow DAG.
    /// </summary>
    public sealed class WorkflowCycleException : Exception
    {
        public IReadOnlyList<string> CycleNodes { get; }

        public WorkflowCycleException(IEnumerable<string> cycleNodes)
            : base(FormatMessage(cycleNodes))
        {
            CycleNodes = cycleNodes?.ToList().AsReadOnly() ?? new List<string>().AsReadOnly();
        }

        private static string FormatMessage(IEnumerable<string> cycleNodes)
        {
            var nodes = cycleNodes?.ToList() ?? new List<string>();
            return nodes.Count == 0
                ? "Workflow graph contains a cyclic dependency."
                : $"Workflow graph contains a cycle involving: {string.Join(" -> ", nodes)}.";
        }
    }

    #endregion

    #region Interfaces & Variance

    /// <summary>
    /// Represents a schedulable node in a workflow DAG.
    /// </summary>
    public interface IWorkflowNode
    {
        string Id { get; }
        string DisplayName { get; }
        int Priority { get; }
        TaskExecutionState State { get; }
        ExecutionBudget Budget { get; }
        IReadOnlyCollection<string> Dependencies { get; }
    }

    /// <summary>
    /// Strategy contract for deciding whether and how long to wait before retrying a failed attempt.
    /// </summary>
    public interface IRetryPolicy
    {
        RetryBackoffStrategy Strategy { get; }
        bool ShouldRetry(int attemptNumber, int maxRetries, TaskFailureKind failureKind);
        TimeSpan GetDelay(int attemptNumber);
    }

    /// <summary>
    /// Contravariant observer interface accepting workflow event payloads.
    /// </summary>
    public interface IWorkflowObserver<in TEvent>
    {
        void OnEvent(TEvent eventItem);
    }

    /// <summary>
    /// Covariant summary provider interface exposing typed task output metadata.
    /// </summary>
    public interface IResultProvider<out TOutput>
    {
        TOutput GetOutputSummary();
    }

    #endregion

    #region Retry Policy, Shared Context & Observer Implementations

    /// <summary>
    /// Configurable backoff retry policy supporting Fixed, Linear, and Exponential delays.
    /// </summary>
    public sealed class BackoffRetryPolicy : IRetryPolicy
    {
        public RetryBackoffStrategy Strategy { get; }
        public TimeSpan BaseDelay { get; }
        public TimeSpan MaxDelay { get; }

        public BackoffRetryPolicy(
            RetryBackoffStrategy strategy,
            TimeSpan baseDelay,
            TimeSpan? maxDelay = null)
        {
            if (baseDelay <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(baseDelay), "Base delay must be positive.");
            }

            TimeSpan resolvedMax = maxDelay ?? TimeSpan.FromSeconds(30);
            if (resolvedMax < baseDelay)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay cannot be smaller than base delay.");
            }

            Strategy = strategy;
            BaseDelay = baseDelay;
            MaxDelay = resolvedMax;
        }

        public bool ShouldRetry(int attemptNumber, int maxRetries, TaskFailureKind failureKind)
        {
            if (attemptNumber < 1)
            {
                return false;
            }

            // Only transient faults may be retried, and attemptNumber <= maxRetries allows up to maxRetries retries after attempt 1.
            return failureKind == TaskFailureKind.Transient && attemptNumber <= maxRetries;
        }

        public TimeSpan GetDelay(int attemptNumber)
        {
            if (attemptNumber < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(attemptNumber), "Attempt number must be at least 1.");
            }

            double multiplier = Strategy switch
            {
                RetryBackoffStrategy.Fixed => 1.0,
                RetryBackoffStrategy.Linear => attemptNumber,
                RetryBackoffStrategy.Exponential => Math.Pow(2, attemptNumber - 1),
                _ => 1.0
            };

            double candidateMs = BaseDelay.TotalMilliseconds * multiplier;
            double cappedMs = Math.Min(candidateMs, MaxDelay.TotalMilliseconds);
            return TimeSpan.FromMilliseconds(cappedMs);
        }
    }

    /// <summary>
    /// Shared execution context passed across tasks in a single DAG run.
    /// </summary>
    public sealed class WorkflowContext
    {
        private readonly Dictionary<string, int> _recordCounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _artifacts = new(StringComparer.OrdinalIgnoreCase);

        public DateTime RunTimestampUtc { get; }

        public WorkflowContext(DateTime? runTimestampUtc = null)
        {
            RunTimestampUtc = runTimestampUtc ?? DateTime.UtcNow;
        }

        public void SetProducedRecords(string taskId, int count)
        {
            if (string.IsNullOrWhiteSpace(taskId))
            {
                throw new ArgumentException("TaskId cannot be empty.", nameof(taskId));
            }
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count), "Record count cannot be negative.");
            }

            _recordCounts[taskId] = count;
        }

        public bool TryGetProducedRecords(string taskId, out int count) =>
            _recordCounts.TryGetValue(taskId, out count);

        public void SetArtifact(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new ArgumentException("Artifact key cannot be empty.", nameof(key));
            }

            _artifacts[key] = value ?? string.Empty;
        }

        public string GetArtifactOrDefault(string key, string fallback = "") =>
            _artifacts.TryGetValue(key, out string value) ? value : fallback;
    }

    /// <summary>
    /// General-purpose audit observer that can subscribe as <see cref="IWorkflowObserver{TaskEventRecord}"/>
    /// via contravariance.
    /// </summary>
    public sealed class ConsoleAuditObserver : IWorkflowObserver<object>
    {
        private readonly List<string> _entries = new();

        public IReadOnlyList<string> Entries => _entries.AsReadOnly();

        public void OnEvent(object eventItem)
        {
            if (eventItem is null)
            {
                return;
            }

            string formatted = eventItem switch
            {
                TaskEventRecord ev => $"[{ev.TimestampUtc:HH:mm:ss}] {ev.TaskId,-18} | {ev.State,-9} | Attempt {ev.Attempt} | {ev.Details}",
                _ => eventItem.ToString() ?? string.Empty
            };

            _entries.Add(formatted);
        }
    }

    #endregion

    #region Abstract Base Task & Derived Task Types

    /// <summary>
    /// Abstract base class for all workflow tasks executed by <see cref="WorkflowDagEngine"/>.
    /// Orders tasks by Priority descending, then Id ascending.
    /// </summary>
    public abstract class WorkflowTask : IWorkflowNode, IComparable<WorkflowTask>
    {
        private readonly HashSet<string> _dependencies = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<TaskOutcome> _attemptHistory = new();
        private readonly List<TimeSpan> _retryDelaysApplied = new();

        public string Id { get; }
        public string DisplayName { get; }
        public int Priority { get; }
        public ExecutionBudget Budget { get; }
        public IRetryPolicy RetryPolicy { get; }
        public bool AllowRunOnUpstreamFailure { get; }
        public TaskExecutionState State { get; private set; } = TaskExecutionState.Pending;

        public IReadOnlyCollection<string> Dependencies => _dependencies;
        public IReadOnlyList<TaskOutcome> AttemptHistory => _attemptHistory.AsReadOnly();
        public IReadOnlyList<TimeSpan> RetryDelaysApplied => _retryDelaysApplied.AsReadOnly();
        public TaskResult LastResult { get; private set; }

        public event EventHandler<TaskStateChangedEventArgs> StateChanged;

        protected WorkflowTask(
            string id,
            string displayName,
            int priority,
            ExecutionBudget budget,
            IRetryPolicy retryPolicy = null,
            IEnumerable<string> dependencies = null,
            bool allowRunOnUpstreamFailure = false)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("Task ID cannot be null or whitespace.", nameof(id));
            }
            if (string.IsNullOrWhiteSpace(displayName))
            {
                throw new ArgumentException("DisplayName cannot be null or whitespace.", nameof(displayName));
            }

            Id = id.Trim();
            DisplayName = displayName.Trim();
            Priority = priority;
            Budget = budget;
            RetryPolicy = retryPolicy ?? new BackoffRetryPolicy(RetryBackoffStrategy.Exponential, TimeSpan.FromMilliseconds(100));
            AllowRunOnUpstreamFailure = allowRunOnUpstreamFailure;

            if (dependencies != null)
            {
                foreach (string dep in dependencies)
                {
                    if (string.IsNullOrWhiteSpace(dep))
                    {
                        throw new ArgumentException("Dependency ID cannot be blank.", nameof(dependencies));
                    }

                    string normalizedDep = dep.Trim();
                    if (string.Equals(normalizedDep, Id, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new WorkflowCycleException(new[] { Id, Id });
                    }

                    _dependencies.Add(normalizedDep);
                }
            }
        }

        internal void MarkReady() => TransitionState(TaskExecutionState.Ready, "All dependencies satisfied.");

        internal TaskResult MarkSkipped(string reason)
        {
            TransitionState(TaskExecutionState.Skipped, reason);
            LastResult = new TaskResult(Id, TaskExecutionState.Skipped, 0, 0, reason, TaskFailureKind.DependencyFailed);
            return LastResult;
        }

        /// <summary>
        /// Template method that executes the task and applies the configured <see cref="IRetryPolicy"/>.
        /// </summary>
        internal TaskResult ExecuteWithRetries(WorkflowContext context, IWorkflowObserver<TaskEventRecord> observer)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            _attemptHistory.Clear();
            _retryDelaysApplied.Clear();

            TransitionState(TaskExecutionState.Running, "Execution started.");
            int totalDurationMs = 0;
            int attempt = 0;

            while (true)
            {
                attempt++;
                TaskOutcome outcome = ExecuteAttemptCore(context, attempt);
                _attemptHistory.Add(outcome);
                totalDurationMs += Math.Max(0, outcome.SimulatedDurationMs);

                if (outcome.IsSuccess)
                {
                    if (outcome.ProducedRecords.HasValue)
                    {
                        context.SetProducedRecords(Id, outcome.ProducedRecords.Value);
                    }

                    TransitionState(TaskExecutionState.Succeeded, outcome.Message);
                    observer?.OnEvent(new TaskEventRecord(
                        context.RunTimestampUtc.AddMilliseconds(totalDurationMs),
                        Id,
                        TaskExecutionState.Succeeded,
                        attempt,
                        outcome.Message));

                    LastResult = new TaskResult(Id, TaskExecutionState.Succeeded, attempt, totalDurationMs, outcome.Message, TaskFailureKind.None);
                    return LastResult;
                }

                observer?.OnEvent(new TaskEventRecord(
                    context.RunTimestampUtc.AddMilliseconds(totalDurationMs),
                    Id,
                    TaskExecutionState.Running,
                    attempt,
                    $"Attempt {attempt} failed ({outcome.FailureKind}): {outcome.Message}"));

                if (RetryPolicy.ShouldRetry(attempt, Budget.MaxRetries, outcome.FailureKind))
                {
                    TimeSpan delay = RetryPolicy.GetDelay(attempt);
                    _retryDelaysApplied.Add(delay);
                    totalDurationMs += (int)delay.TotalMilliseconds;
                    continue;
                }

                TransitionState(TaskExecutionState.Failed, outcome.Message);
                observer?.OnEvent(new TaskEventRecord(
                    context.RunTimestampUtc.AddMilliseconds(totalDurationMs),
                    Id,
                    TaskExecutionState.Failed,
                    attempt,
                    outcome.Message));

                LastResult = new TaskResult(Id, TaskExecutionState.Failed, attempt, totalDurationMs, outcome.Message, outcome.FailureKind);
                return LastResult;
            }
        }

        protected abstract TaskOutcome ExecuteAttemptCore(WorkflowContext context, int attempt);

        /// <summary>
        /// Estimates compute cost credits based on CPU budget and attempt count.
        /// </summary>
        public virtual decimal EstimateCostCredits()
        {
            int attempts = Math.Max(1, _attemptHistory.Count);
            return Budget.CpuUnits * attempts * 0.50m;
        }

        public virtual string DescribeTask()
        {
            string deps = _dependencies.Count == 0 ? "none" : string.Join(", ", _dependencies);
            return $"{Id} [{GetType().Name}] | Priority={Priority} | Deps=({deps}) | State={State}";
        }

        public int CompareTo(WorkflowTask other)
        {
            if (other is null)
            {
                return 1;
            }

            int priorityCompare = other.Priority.CompareTo(Priority);
            if (priorityCompare != 0)
            {
                return priorityCompare;
            }

            return string.Compare(Id, other.Id, StringComparison.OrdinalIgnoreCase);
        }

        protected void TransitionState(TaskExecutionState newState, string reason)
        {
            TaskExecutionState previous = State;
            State = newState;
            StateChanged?.Invoke(this, new TaskStateChangedEventArgs(Id, previous, newState, reason));
        }
    }

    /// <summary>
    /// Simulates executing a CLI script/command with optional transient fault injection.
    /// </summary>
    public class ShellCommandTask : WorkflowTask
    {
        public string CommandLine { get; }
        public int TransientFailuresBeforeSuccess { get; }
        public int OutputRecordCount { get; }

        public ShellCommandTask(
            string id,
            string displayName,
            string commandLine,
            int priority,
            ExecutionBudget budget,
            int transientFailuresBeforeSuccess = 0,
            int outputRecordCount = 100,
            IRetryPolicy retryPolicy = null,
            IEnumerable<string> dependencies = null,
            bool allowRunOnUpstreamFailure = false)
            : base(id, displayName, priority, budget, retryPolicy, dependencies, allowRunOnUpstreamFailure)
        {
            if (string.IsNullOrWhiteSpace(commandLine))
            {
                throw new ArgumentException("CommandLine cannot be empty.", nameof(commandLine));
            }
            if (transientFailuresBeforeSuccess < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(transientFailuresBeforeSuccess), "Failure count cannot be negative.");
            }
            if (outputRecordCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(outputRecordCount), "OutputRecordCount cannot be negative.");
            }

            CommandLine = commandLine.Trim();
            TransientFailuresBeforeSuccess = transientFailuresBeforeSuccess;
            OutputRecordCount = outputRecordCount;
        }

        protected override TaskOutcome ExecuteAttemptCore(WorkflowContext context, int attempt)
        {
            if (attempt <= TransientFailuresBeforeSuccess)
            {
                return new TaskOutcome(
                    IsSuccess: false,
                    FailureKind: TaskFailureKind.Transient,
                    SimulatedDurationMs: 120,
                    Message: $"Temporary exit code 75 while executing '{CommandLine}'.");
            }

            context.SetArtifact($"{Id}:command", CommandLine);
            return new TaskOutcome(
                IsSuccess: true,
                FailureKind: TaskFailureKind.None,
                SimulatedDurationMs: 180,
                Message: $"Executed '{CommandLine}' successfully ({OutputRecordCount} records).",
                ProducedRecords: OutputRecordCount);
        }
    }

    /// <summary>
    /// Simulates delivering a signed HTTP webhook notification.
    /// </summary>
    public class HttpWebhookTask : WorkflowTask
    {
        public string EndpointUrl { get; }
        public string IdempotencyKey { get; }
        public bool SimulateClientRejection { get; }

        public HttpWebhookTask(
            string id,
            string displayName,
            string endpointUrl,
            string idempotencyKey,
            int priority,
            ExecutionBudget budget,
            bool simulateClientRejection = false,
            IRetryPolicy retryPolicy = null,
            IEnumerable<string> dependencies = null,
            bool allowRunOnUpstreamFailure = false)
            : base(id, displayName, priority, budget, retryPolicy, dependencies, allowRunOnUpstreamFailure)
        {
            if (string.IsNullOrWhiteSpace(endpointUrl))
            {
                throw new ArgumentException("EndpointUrl cannot be empty.", nameof(endpointUrl));
            }
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                throw new ArgumentException("IdempotencyKey cannot be empty.", nameof(idempotencyKey));
            }

            EndpointUrl = endpointUrl.Trim();
            IdempotencyKey = idempotencyKey.Trim();
            SimulateClientRejection = simulateClientRejection;
        }

        protected override TaskOutcome ExecuteAttemptCore(WorkflowContext context, int attempt)
        {
            if (!Uri.TryCreate(EndpointUrl, UriKind.Absolute, out Uri parsed) ||
                (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                return new TaskOutcome(
                    IsSuccess: false,
                    FailureKind: TaskFailureKind.Permanent,
                    SimulatedDurationMs: 25,
                    Message: $"Invalid webhook URL '{EndpointUrl}' (HTTP 400 permanent error).");
            }

            if (SimulateClientRejection)
            {
                return new TaskOutcome(
                    IsSuccess: false,
                    FailureKind: TaskFailureKind.Permanent,
                    SimulatedDurationMs: 65,
                    Message: $"Target '{EndpointUrl}' returned HTTP 422 Unprocessable Entity (permanent).");
            }

            return new TaskOutcome(
                IsSuccess: true,
                FailureKind: TaskFailureKind.None,
                SimulatedDurationMs: 95,
                Message: $"Delivered webhook to {EndpointUrl} with key '{IdempotencyKey}' (HTTP 202).");
        }

        public override decimal EstimateCostCredits() => base.EstimateCostCredits() + 0.25m;
    }

    /// <summary>
    /// Aggregates upstream record counts, applies a transformation factor, and exposes a covariant summary.
    /// </summary>
    public sealed class DataTransformTask : WorkflowTask, IResultProvider<string>
    {
        public string PipelineStage { get; }
        public double FilterRetentionRate { get; }
        public int LastTransformedCount { get; private set; }

        public DataTransformTask(
            string id,
            string displayName,
            string pipelineStage,
            double filterRetentionRate,
            int priority,
            ExecutionBudget budget,
            IRetryPolicy retryPolicy = null,
            IEnumerable<string> dependencies = null)
            : base(id, displayName, priority, budget, retryPolicy, dependencies, allowRunOnUpstreamFailure: false)
        {
            if (string.IsNullOrWhiteSpace(pipelineStage))
            {
                throw new ArgumentException("PipelineStage cannot be empty.", nameof(pipelineStage));
            }
            if (filterRetentionRate <= 0 || filterRetentionRate > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(filterRetentionRate), "FilterRetentionRate must be in (0, 1].");
            }

            PipelineStage = pipelineStage.Trim();
            FilterRetentionRate = filterRetentionRate;
        }

        protected override TaskOutcome ExecuteAttemptCore(WorkflowContext context, int attempt)
        {
            int inputRecords = 0;
            foreach (string depId in Dependencies)
            {
                if (context.TryGetProducedRecords(depId, out int depRecords))
                {
                    inputRecords += depRecords;
                }
            }

            LastTransformedCount = (int)Math.Round(inputRecords * FilterRetentionRate, MidpointRounding.AwayFromZero);
            return new TaskOutcome(
                IsSuccess: true,
                FailureKind: TaskFailureKind.None,
                SimulatedDurationMs: 140 + (inputRecords / 10),
                Message: $"Stage '{PipelineStage}' transformed {inputRecords} -> {LastTransformedCount} records.",
                ProducedRecords: LastTransformedCount);
        }

        public string GetOutputSummary() =>
            $"{Id} ({PipelineStage}): {LastTransformedCount} records retained ({FilterRetentionRate:P0}).";

        public override decimal EstimateCostCredits() => base.EstimateCostCredits() * 1.20m;
    }

    #endregion

    #region DAG Scheduler Engine

    /// <summary>
    /// Validates, topologically schedules, and executes a DAG of <see cref="WorkflowTask"/> nodes.
    /// </summary>
    public sealed class WorkflowDagEngine : IEnumerable<WorkflowTask>
    {
        private readonly Dictionary<string, WorkflowTask> _tasks = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<TaskResult> _results = new();

        public string WorkflowName { get; }
        public IReadOnlyList<TaskResult> Results => _results.AsReadOnly();

        public WorkflowDagEngine(string workflowName)
        {
            if (string.IsNullOrWhiteSpace(workflowName))
            {
                throw new ArgumentException("WorkflowName cannot be empty.", nameof(workflowName));
            }

            WorkflowName = workflowName.Trim();
        }

        /// <summary>
        /// Direct lookup indexer by task ID.
        /// </summary>
        public WorkflowTask this[string taskId]
        {
            get
            {
                if (string.IsNullOrWhiteSpace(taskId) || !_tasks.TryGetValue(taskId.Trim(), out WorkflowTask task))
                {
                    throw new KeyNotFoundException($"Task '{taskId}' was not found in workflow '{WorkflowName}'.");
                }

                return task;
            }
        }

        public void RegisterTask(WorkflowTask task)
        {
            if (task is null)
            {
                throw new ArgumentNullException(nameof(task));
            }

            if (_tasks.ContainsKey(task.Id))
            {
                throw new InvalidOperationException($"Duplicate task ID '{task.Id}' in workflow '{WorkflowName}'.");
            }

            _tasks[task.Id] = task;
        }

        /// <summary>
        /// Computes a priority-ordered topological execution plan using Kahn's algorithm.
        /// Throws <see cref="KeyNotFoundException"/> for missing dependencies and
        /// <see cref="WorkflowCycleException"/> when a cycle is detected.
        /// </summary>
        public IReadOnlyList<WorkflowTask> BuildExecutionPlan()
        {
            var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (WorkflowTask task in _tasks.Values)
            {
                inDegree[task.Id] = 0;
                dependents[task.Id] = new List<string>();
            }

            foreach (WorkflowTask task in _tasks.Values)
            {
                foreach (string depId in task.Dependencies)
                {
                    if (!_tasks.ContainsKey(depId))
                    {
                        throw new KeyNotFoundException(
                            $"Task '{task.Id}' depends on unknown task '{depId}'.");
                    }

                    inDegree[task.Id]++;
                    dependents[depId].Add(task.Id);
                }
            }

            var readyList = _tasks.Values
                .Where(t => inDegree[t.Id] == 0)
                .ToList();
            readyList.Sort();

            var orderedPlan = new List<WorkflowTask>(_tasks.Count);
            while (readyList.Count > 0)
            {
                WorkflowTask current = readyList[0];
                readyList.RemoveAt(0);
                orderedPlan.Add(current);

                foreach (string dependentId in dependents[current.Id])
                {
                    inDegree[dependentId]--;
                    if (inDegree[dependentId] == 0)
                    {
                        readyList.Add(_tasks[dependentId]);
                    }
                }

                readyList.Sort();
            }

            if (orderedPlan.Count != _tasks.Count)
            {
                List<string> cycleNodes = _tasks.Values
                    .Where(t => inDegree[t.Id] > 0)
                    .Select(t => t.Id)
                    .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                throw new WorkflowCycleException(cycleNodes);
            }

            return orderedPlan.AsReadOnly();
        }

        /// <summary>
        /// Executes all tasks in valid topological order with upstream failure propagation.
        /// </summary>
        public IReadOnlyList<TaskResult> ExecuteAll(
            WorkflowContext context,
            IWorkflowObserver<TaskEventRecord> observer = null)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            _results.Clear();
            IReadOnlyList<WorkflowTask> plan = BuildExecutionPlan();

            foreach (WorkflowTask task in plan)
            {
                bool anyUpstreamFailed = task.Dependencies.Any(depId =>
                {
                    TaskExecutionState depState = _tasks[depId].State;
                    return depState == TaskExecutionState.Failed || depState == TaskExecutionState.Skipped;
                });

                if (anyUpstreamFailed && !task.AllowRunOnUpstreamFailure)
                {
                    string reason = "Skipped because an upstream dependency failed or was skipped.";
                    TaskResult skipped = task.MarkSkipped(reason);
                    _results.Add(skipped);
                    observer?.OnEvent(new TaskEventRecord(
                        context.RunTimestampUtc,
                        task.Id,
                        TaskExecutionState.Skipped,
                        0,
                        reason));
                    continue;
                }

                task.MarkReady();
                TaskResult result = task.ExecuteWithRetries(context, observer);
                _results.Add(result);
            }

            return _results.AsReadOnly();
        }

        /// <summary>
        /// Uses C# pattern matching to classify a task's execution health and retry behavior.
        /// </summary>
        public static string ClassifyTaskHealth(WorkflowTask task) => task switch
        {
            null => "Unknown task",
            { State: TaskExecutionState.Succeeded, AttemptHistory.Count: 1 } =>
                "Clean Pass (succeeded on first attempt)",
            { State: TaskExecutionState.Succeeded, AttemptHistory.Count: > 1 } t =>
                $"Recovered After Retries ({t.AttemptHistory.Count} attempts, {t.RetryDelaysApplied.Count} backoff waits)",
            HttpWebhookTask { State: TaskExecutionState.Failed } hook =>
                $"Permanent Webhook Error (endpoint: {hook.EndpointUrl})",
            { State: TaskExecutionState.Failed } =>
                "Exhausted Retry Budget (terminal failure)",
            { State: TaskExecutionState.Skipped } =>
                "Cascaded Skip (blocked by upstream failure)",
            _ => $"In-Progress / Idle ({task.State})"
        };

        /// <summary>
        /// Iterator returning tasks currently matching the requested <see cref="TaskExecutionState"/>.
        /// </summary>
        public IEnumerable<WorkflowTask> GetTasksByState(TaskExecutionState state)
        {
            foreach (WorkflowTask task in _tasks.Values)
            {
                if (task.State == state)
                {
                    yield return task;
                }
            }
        }

        public IEnumerable<(TaskExecutionState State, int Count)> GetStateBreakdown() =>
            _tasks.Values
                .GroupBy(t => t.State)
                .OrderBy(g => g.Key)
                .Select(g => (g.Key, g.Count()));

        public decimal CalculateTotalEstimatedCostCredits() =>
            _tasks.Values.Sum(t => t.EstimateCostCredits());

        public IEnumerator<WorkflowTask> GetEnumerator() => _tasks.Values.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    #endregion

    #region Demonstration Entry Point

    /// <summary>
    /// Runnable demonstration for the 2026-12-03 Distributed Task Scheduler &amp; DAG Workflow Engine.
    /// </summary>
    public static class Day20261203Solution
    {
        public static void Run()
        {
            Console.WriteLine("=== Day 2026-12-03: Distributed Task Scheduler & DAG Workflow Engine ===\n");

            // 1. Cycle detection demonstration
            Console.WriteLine("--- 1. Cycle Detection Guard ---");
            var cyclicEngine = new WorkflowDagEngine("CyclicDemo");
            var defaultBudget = new ExecutionBudget(maxRetries: 1, timeout: TimeSpan.FromSeconds(10), cpuUnits: 1);
            cyclicEngine.RegisterTask(new ShellCommandTask("step-a", "Step A", "echo A", 5, defaultBudget, dependencies: new[] { "step-b" }));
            cyclicEngine.RegisterTask(new ShellCommandTask("step-b", "Step B", "echo B", 5, defaultBudget, dependencies: new[] { "step-a" }));

            try
            {
                cyclicEngine.BuildExecutionPlan();
            }
            catch (WorkflowCycleException ex)
            {
                Console.WriteLine($"  Caught WorkflowCycleException: {ex.Message}\n");
            }

            // 2. Build a realistic multi-branch DAG workflow
            var engine = new WorkflowDagEngine("Nightly-Orders-Pipeline");
            var auditObserver = new ConsoleAuditObserver();
            var expPolicy = new BackoffRetryPolicy(RetryBackoffStrategy.Exponential, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(5));
            var linearPolicy = new BackoffRetryPolicy(RetryBackoffStrategy.Linear, TimeSpan.FromMilliseconds(100));

            var extractTask = new ShellCommandTask(
                id: "extract-orders",
                displayName: "Extract Raw Orders",
                commandLine: "pg_dump --table=orders_daily",
                priority: 100,
                budget: new ExecutionBudget(maxRetries: 3, timeout: TimeSpan.FromSeconds(30), cpuUnits: 2),
                transientFailuresBeforeSuccess: 2,
                outputRecordCount: 1200,
                retryPolicy: expPolicy);

            var cleanTask = new DataTransformTask(
                id: "transform-clean",
                displayName: "Deduplicate & Filter Orders",
                pipelineStage: "Silver-Clean",
                filterRetentionRate: 0.85,
                priority: 90,
                budget: new ExecutionBudget(maxRetries: 1, timeout: TimeSpan.FromSeconds(20), cpuUnits: 4),
                retryPolicy: linearPolicy,
                dependencies: new[] { "extract-orders" });

            var goodWebhook = new HttpWebhookTask(
                id: "notify-slack",
                displayName: "Notify Analytics Channel",
                endpointUrl: "https://hooks.example.internal/analytics",
                idempotencyKey: "orders-2026-12-03-ok",
                priority: 60,
                budget: new ExecutionBudget(maxRetries: 2, timeout: TimeSpan.FromSeconds(10), cpuUnits: 1),
                dependencies: new[] { "transform-clean" });

            // Branch with a permanent 422 failure that causes its downstream report task to be skipped
            var badPartnerWebhook = new HttpWebhookTask(
                id: "sync-partner-api",
                displayName: "Sync External Partner API",
                endpointUrl: "https://partner.example.com/ingest",
                idempotencyKey: "partner-2026-12-03",
                priority: 50,
                budget: new ExecutionBudget(maxRetries: 2, timeout: TimeSpan.FromSeconds(10), cpuUnits: 1),
                simulateClientRejection: true,
                dependencies: new[] { "transform-clean" });

            var partnerVerifyTask = new ShellCommandTask(
                id: "verify-partner-ack",
                displayName: "Verify Partner Ack",
                commandLine: "verify-ack --partner=acme",
                priority: 40,
                budget: defaultBudget,
                dependencies: new[] { "sync-partner-api" });

            // Cleanup/audit task configured to run even if an upstream branch failed
            var cleanupTask = new ShellCommandTask(
                id: "archive-logs",
                displayName: "Archive Pipeline Logs",
                commandLine: "tar -czf logs-2026-12-03.tar.gz /var/log/etl",
                priority: 10,
                budget: defaultBudget,
                outputRecordCount: 0,
                dependencies: new[] { "notify-slack", "verify-partner-ack" },
                allowRunOnUpstreamFailure: true);

            foreach (WorkflowTask task in new WorkflowTask[]
            {
                extractTask, cleanTask, goodWebhook, badPartnerWebhook, partnerVerifyTask, cleanupTask
            })
            {
                task.StateChanged += (_, args) =>
                {
                    if (args.NewState is TaskExecutionState.Failed or TaskExecutionState.Skipped)
                    {
                        Console.WriteLine($"  [Alert] {args.TaskId}: {args.PreviousState} -> {args.NewState} ({args.Reason})");
                    }
                };
                engine.RegisterTask(task);
            }

            Console.WriteLine("--- 2. Priority-Aware Topological Plan ---");
            IReadOnlyList<WorkflowTask> plan = engine.BuildExecutionPlan();
            Console.WriteLine("  Order: " + string.Join(" -> ", plan.Select(t => t.Id)) + "\n");

            Console.WriteLine("--- 3. Executing DAG Workflow ---");
            var context = new WorkflowContext(new DateTime(2026, 12, 3, 2, 0, 0, DateTimeKind.Utc));
            // Contravariance: ConsoleAuditObserver (IWorkflowObserver<object>) passed as IWorkflowObserver<TaskEventRecord>
            engine.ExecuteAll(context, auditObserver);

            Console.WriteLine("\n--- 4. Task Health Classification & Covariant Output ---");
            foreach (WorkflowTask task in plan)
            {
                Console.WriteLine($"  {engine[task.Id].DescribeTask()}");
                Console.WriteLine($"    Health : {WorkflowDagEngine.ClassifyTaskHealth(task)}");
            }

            IResultProvider<object> covariantSummary = cleanTask;
            Console.WriteLine($"\n  Covariant Transform Output: {covariantSummary.GetOutputSummary()}");

            Console.WriteLine("\n--- 5. Skipped Tasks (yield return iterator) & Cost Analytics ---");
            foreach (WorkflowTask skipped in engine.GetTasksByState(TaskExecutionState.Skipped))
            {
                Console.WriteLine($"  Skipped Task: {skipped.Id} ({skipped.LastResult?.Summary})");
            }

            Console.WriteLine("\n  State Breakdown:");
            foreach (var item in engine.GetStateBreakdown())
            {
                Console.WriteLine($"    {item.State,-10}: {item.Count}");
            }

            Console.WriteLine($"\n  Total Estimated Cost Credits: {engine.CalculateTotalEstimatedCostCredits():0.00}");
            Console.WriteLine($"  Audit Observer Entries     : {auditObserver.Entries.Count}");
            Console.WriteLine("========================================================================");
        }
    }

    #endregion
}
