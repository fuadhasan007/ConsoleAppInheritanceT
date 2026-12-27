using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-27
    /// Topic: Relational Query Planner, B+Tree/Hash Indexing &amp; Volcano Iterator Execution Engine
    ///        (Immutable SqlValue &amp; CostEstimate Value Objects with Operator Overloading,
    ///         Composable Predicate AST with &amp;, |, ! Operators, Generic Variance Interfaces,
    ///         Custom Order-M B+Tree with Linked Leaf Range Scans &amp; Rehashing Bucket Index,
    ///         Predicate Pushdown &amp; Cost-Based Plan Optimizer, Polymorphic LogicalPlanNode &amp;
    ///         Pull-Based yield return PhysicalOperator Volcano Hierarchy, Custom Indexers,
    ///         Events &amp; LINQ Diagnostics)
    ///
    /// Problem Statement:
    /// Design and implement an in-memory Relational Query Planner &amp; Execution Engine:
    /// 1. Define domain enums ('SqlColumnType', 'ComparisonOp', 'LogicalBoolOp', 'JoinStrategy',
    ///    'AggregateKind', 'RelationalIndexKind', 'QueryErrorCode'), immutable value objects
    ///    ('SqlValue' with full comparison/equality operator overloading; 'CostEstimate' with
    ///    '+', '*', '&lt;', '&gt;', '&lt;=', '&gt;=' operators; 'ColumnDefinition', 'TableSchema',
    ///    'RowTuple' with ordinal/column indexers), immutable records ('QueryAuditEvent' hierarchy,
    ///    'OperatorExecutionStat', 'ExplainPlanStep', 'TableStatisticsSnapshot',
    ///    'QueryDiagnosticsReport'), 'QueryExecutionEventArgs', and 'QueryEngineException'.
    /// 2. Define focused interfaces demonstrating SRP, Strategy, and generic variance:
    ///    - 'IRelationalIndex': Equality/range lookups, selectivity estimation, and maintenance
    ///      implemented by a genuine order-M 'BPlusTreeIndex' (linked leaves + node splits)
    ///      and a dynamic rehashing 'HashBucketIndex'.
    ///    - 'ICostModel': Pluggable CPU/IO/cardinality cost estimation ('DefaultRelationalCostModel').
    ///    - 'IQueryEventSink&lt;in TEvent&gt;': Contravariant audit event sink.
    ///    - 'IQueryDiagnosticsProvider&lt;out TReport&gt;': Covariant diagnostics provider.
    /// 3. Build OOP inheritance hierarchies:
    ///    - 'PredicateNode' (abstract with '&amp;', '|', '!' operator overloading) -&gt;
    ///      'ComparisonPredicate', 'BetweenPredicate', 'CompositePredicate', 'NotPredicate'.
    ///    - 'LogicalPlanNode' (abstract) -&gt; 'LogicalScanNode', 'LogicalFilterNode',
    ///      'LogicalProjectNode', 'LogicalJoinNode', 'LogicalAggregateNode', 'LogicalSortNode'.
    ///    - 'PhysicalOperator' (abstract pull-based 'yield return' Volcano iterator) -&gt;
    ///      'SeqScanOperator', 'IndexScanOperator', 'FilterOperator', 'ProjectOperator',
    ///      'HashJoinOperator', 'NestedLoopJoinOperator', 'HashAggregateOperator', 'TopNSortOperator'.
    /// 4. Implement 'CostBasedQueryPlanner' and 'RelationalQueryEngine'
    ///    ('IEnumerable&lt;RelationalTable&gt;', 'IQueryDiagnosticsProvider&lt;QueryDiagnosticsReport&gt;'):
    ///    - Expose custom indexers ('this[string tableName]', 'this[string tableName, int rowId]').
    ///    - Perform predicate pushdown across filters/joins, cost-compare SeqScan vs B+Tree vs
    ///      Hash index scans and HashJoin vs NestedLoopJoin, execute streaming Volcano trees,
    ///      emit domain events, and produce LINQ-powered diagnostics reports.
    /// </summary>

    #region Supporting Enums, Value Objects, Records, EventArgs & Exceptions

    /// <summary>
    /// Supported column data types in the relational query engine.
    /// </summary>
    public enum SqlColumnType
    {
        Int64,
        Decimal,
        Text,
        Boolean,
        Timestamp
    }

    /// <summary>
    /// Binary comparison operator used in filter predicates.
    /// </summary>
    public enum ComparisonOp
    {
        Equal,
        NotEqual,
        LessThan,
        LessOrEqual,
        GreaterThan,
        GreaterOrEqual
    }

    /// <summary>
    /// Boolean connective used to combine two child predicate expressions.
    /// </summary>
    public enum LogicalBoolOp
    {
        And,
        Or
    }

    /// <summary>
    /// Physical join execution strategy hint or automatic cost-based choice.
    /// </summary>
    public enum JoinStrategy
    {
        Auto,
        HashJoin,
        NestedLoopJoin
    }

    /// <summary>
    /// Aggregation function supported by the hash aggregate operator.
    /// </summary>
    public enum AggregateKind
    {
        Count,
        Sum,
        Avg,
        Min,
        Max
    }

    /// <summary>
    /// Physical indexing structure backing a relational column index.
    /// </summary>
    public enum RelationalIndexKind
    {
        BPlusTree,
        HashBucket
    }

    /// <summary>
    /// Categorized error codes raised by the relational query engine.
    /// </summary>
    public enum QueryErrorCode
    {
        TableNotFound,
        DuplicateTable,
        ColumnNotFound,
        DuplicateColumn,
        TypeMismatch,
        InvalidSchema,
        DuplicateKey,
        IndexNotFound,
        DuplicateIndex,
        InvalidPlan,
        ExecutionFailure
    }

    /// <summary>
    /// Domain exception carrying a structured <see cref="QueryErrorCode"/>.
    /// </summary>
    public sealed class QueryEngineException : Exception
    {
        public QueryErrorCode ErrorCode { get; }

        public QueryEngineException(QueryErrorCode errorCode, string message)
            : base(message)
        {
            ErrorCode = errorCode;
        }
    }

    /// <summary>
    /// Event arguments emitted when indexes are selected, plans compiled, or queries executed.
    /// </summary>
    public sealed class QueryExecutionEventArgs : EventArgs
    {
        public DateTime TimestampUtc { get; }
        public string SubjectName { get; }
        public string Details { get; }
        public CostEstimate Cost { get; }

        public QueryExecutionEventArgs(DateTime timestampUtc, string subjectName, string details, CostEstimate cost)
        {
            TimestampUtc = timestampUtc;
            SubjectName = subjectName;
            Details = details;
            Cost = cost;
        }
    }

    /// <summary>
    /// Strongly-typed, immutable relational scalar value supporting structural equality,
    /// deterministic ordering, and comparison operator overloading.
    /// </summary>
    public readonly struct SqlValue : IComparable<SqlValue>, IEquatable<SqlValue>
    {
        private readonly long _intOrTicks;
        private readonly decimal _decimalValue;
        private readonly string _textValue;
        private readonly bool _boolValue;

        public SqlColumnType Type { get; }
        public bool IsNull { get; }

        private SqlValue(
            SqlColumnType type,
            bool isNull,
            long intOrTicks = 0,
            decimal decimalValue = 0m,
            string textValue = null,
            bool boolValue = false)
        {
            Type = type;
            IsNull = isNull;
            _intOrTicks = intOrTicks;
            _decimalValue = decimalValue;
            _textValue = textValue;
            _boolValue = boolValue;
        }

        public static SqlValue Null(SqlColumnType type) => new SqlValue(type, true);
        public static SqlValue FromInt64(long value) => new SqlValue(SqlColumnType.Int64, false, intOrTicks: value);
        public static SqlValue FromDecimal(decimal value) => new SqlValue(SqlColumnType.Decimal, false, decimalValue: value);
        public static SqlValue FromText(string value) =>
            value == null ? Null(SqlColumnType.Text) : new SqlValue(SqlColumnType.Text, false, textValue: value);
        public static SqlValue FromBoolean(bool value) => new SqlValue(SqlColumnType.Boolean, false, boolValue: value);
        public static SqlValue FromTimestamp(DateTime utcTimestamp) =>
            new SqlValue(SqlColumnType.Timestamp, false, intOrTicks: utcTimestamp.ToUniversalTime().Ticks);

        public long AsInt64()
        {
            EnsureNotNull(SqlColumnType.Int64);
            return _intOrTicks;
        }

        public decimal AsDecimal()
        {
            if (IsNull)
            {
                throw new QueryEngineException(QueryErrorCode.TypeMismatch, "Cannot convert NULL SqlValue to Decimal.");
            }

            if (Type == SqlColumnType.Decimal) return _decimalValue;
            if (Type == SqlColumnType.Int64) return _intOrTicks;
            throw new QueryEngineException(QueryErrorCode.TypeMismatch, $"Cannot read {Type} as Decimal.");
        }

        public string AsText()
        {
            EnsureNotNull(SqlColumnType.Text);
            return _textValue;
        }

        public bool AsBoolean()
        {
            EnsureNotNull(SqlColumnType.Boolean);
            return _boolValue;
        }

        public DateTime AsTimestamp()
        {
            EnsureNotNull(SqlColumnType.Timestamp);
            return new DateTime(_intOrTicks, DateTimeKind.Utc);
        }

        private void EnsureNotNull(SqlColumnType expected)
        {
            if (IsNull || Type != expected)
            {
                throw new QueryEngineException(
                    QueryErrorCode.TypeMismatch,
                    $"Expected non-null {expected}, got {(IsNull ? "NULL" : Type.ToString())}.");
            }
        }

        public int CompareTo(SqlValue other)
        {
            if (IsNull && other.IsNull) return 0;
            if (IsNull) return -1;
            if (other.IsNull) return 1;

            if ((Type == SqlColumnType.Int64 || Type == SqlColumnType.Decimal) &&
                (other.Type == SqlColumnType.Int64 || other.Type == SqlColumnType.Decimal))
            {
                if (Type == SqlColumnType.Int64 && other.Type == SqlColumnType.Int64)
                {
                    return _intOrTicks.CompareTo(other._intOrTicks);
                }
                return AsDecimal().CompareTo(other.AsDecimal());
            }

            if (Type != other.Type)
            {
                throw new QueryEngineException(
                    QueryErrorCode.TypeMismatch,
                    $"Cannot compare incompatible SqlValue types {Type} and {other.Type}.");
            }

            return Type switch
            {
                SqlColumnType.Text => string.CompareOrdinal(_textValue, other._textValue),
                SqlColumnType.Boolean => _boolValue.CompareTo(other._boolValue),
                SqlColumnType.Timestamp => _intOrTicks.CompareTo(other._intOrTicks),
                _ => throw new QueryEngineException(QueryErrorCode.TypeMismatch, $"Unsupported type {Type}.")
            };
        }

        public bool Equals(SqlValue other)
        {
            if (IsNull && other.IsNull) return Type == other.Type;
            if (IsNull || other.IsNull) return false;

            if ((Type == SqlColumnType.Int64 || Type == SqlColumnType.Decimal) &&
                (other.Type == SqlColumnType.Int64 || other.Type == SqlColumnType.Decimal))
            {
                if (Type == SqlColumnType.Int64 && other.Type == SqlColumnType.Int64)
                {
                    return _intOrTicks == other._intOrTicks;
                }
                return AsDecimal() == other.AsDecimal();
            }

            if (Type != other.Type) return false;

            return Type switch
            {
                SqlColumnType.Text => string.Equals(_textValue, other._textValue, StringComparison.Ordinal),
                SqlColumnType.Boolean => _boolValue == other._boolValue,
                SqlColumnType.Timestamp => _intOrTicks == other._intOrTicks,
                _ => false
            };
        }

        public override bool Equals(object obj) => obj is SqlValue other && Equals(other);

        public override int GetHashCode()
        {
            if (IsNull) return HashCode.Combine(Type, true);
            return Type switch
            {
                SqlColumnType.Int64 => HashCode.Combine(1, (decimal)_intOrTicks),
                SqlColumnType.Decimal => HashCode.Combine(1, _decimalValue),
                SqlColumnType.Text => HashCode.Combine(Type, _textValue),
                SqlColumnType.Boolean => HashCode.Combine(Type, _boolValue),
                SqlColumnType.Timestamp => HashCode.Combine(Type, _intOrTicks),
                _ => base.GetHashCode()
            };
        }

        public override string ToString()
        {
            if (IsNull) return "NULL";
            return Type switch
            {
                SqlColumnType.Int64 => _intOrTicks.ToString(),
                SqlColumnType.Decimal => _decimalValue.ToString("0.##"),
                SqlColumnType.Text => $"'{_textValue}'",
                SqlColumnType.Boolean => _boolValue ? "TRUE" : "FALSE",
                SqlColumnType.Timestamp => new DateTime(_intOrTicks, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                _ => "?"
            };
        }

        public static bool operator ==(SqlValue left, SqlValue right) => left.Equals(right);
        public static bool operator !=(SqlValue left, SqlValue right) => !left.Equals(right);
        public static bool operator <(SqlValue left, SqlValue right) => left.CompareTo(right) < 0;
        public static bool operator <=(SqlValue left, SqlValue right) => left.CompareTo(right) <= 0;
        public static bool operator >(SqlValue left, SqlValue right) => left.CompareTo(right) > 0;
        public static bool operator >=(SqlValue left, SqlValue right) => left.CompareTo(right) >= 0;
    }

    /// <summary>
    /// Immutable query execution cost estimate combining CPU, I/O, and cardinality estimates.
    /// Supports arithmetic composition ('+', '*') and ordering comparisons.
    /// </summary>
    public readonly struct CostEstimate : IComparable<CostEstimate>, IEquatable<CostEstimate>
    {
        public double CpuCost { get; }
        public double IoCost { get; }
        public long EstimatedRows { get; }

        /// <summary>
        /// Weighted scalar cost used to rank competing physical execution plans.
        /// </summary>
        public double TotalCost => CpuCost + (IoCost * 2.5);

        public CostEstimate(double cpuCost, double ioCost, long estimatedRows)
        {
            if (cpuCost < 0 || ioCost < 0 || estimatedRows < 0)
            {
                throw new QueryEngineException(
                    QueryErrorCode.InvalidPlan,
                    "CostEstimate components and row estimates must be non-negative.");
            }
            CpuCost = cpuCost;
            IoCost = ioCost;
            EstimatedRows = estimatedRows;
        }

        public CostEstimate WithEstimatedRows(long rows) => new CostEstimate(CpuCost, IoCost, Math.Max(0, rows));

        public int CompareTo(CostEstimate other) => TotalCost.CompareTo(other.TotalCost);
        public bool Equals(CostEstimate other) =>
            Math.Abs(CpuCost - other.CpuCost) < 1e-9 &&
            Math.Abs(IoCost - other.IoCost) < 1e-9 &&
            EstimatedRows == other.EstimatedRows;

        public override bool Equals(object obj) => obj is CostEstimate other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(CpuCost, IoCost, EstimatedRows);
        public override string ToString() => $"Cost={TotalCost:F2} (CPU={CpuCost:F2}, IO={IoCost:F2}, Rows={EstimatedRows})";

        public static CostEstimate operator +(CostEstimate a, CostEstimate b) =>
            new CostEstimate(a.CpuCost + b.CpuCost, a.IoCost + b.IoCost, b.EstimatedRows);

        public static CostEstimate operator *(CostEstimate cost, double multiplier)
        {
            double m = Math.Max(0.0, multiplier);
            return new CostEstimate(cost.CpuCost * m, cost.IoCost * m, (long)Math.Ceiling(cost.EstimatedRows * m));
        }

        public static bool operator <(CostEstimate a, CostEstimate b) => a.TotalCost < b.TotalCost;
        public static bool operator >(CostEstimate a, CostEstimate b) => a.TotalCost > b.TotalCost;
        public static bool operator <=(CostEstimate a, CostEstimate b) => a.TotalCost <= b.TotalCost;
        public static bool operator >=(CostEstimate a, CostEstimate b) => a.TotalCost >= b.TotalCost;
        public static bool operator ==(CostEstimate a, CostEstimate b) => a.Equals(b);
        public static bool operator !=(CostEstimate a, CostEstimate b) => !a.Equals(b);
    }

    /// <summary>
    /// Column metadata descriptor within a <see cref="TableSchema"/>.
    /// </summary>
    public sealed record ColumnDefinition(
        string Name,
        SqlColumnType Type,
        bool Nullable = false,
        bool IsPrimaryKey = false);

    /// <summary>
    /// Immutable relational schema defining ordered columns and O(1) ordinal lookup.
    /// </summary>
    public sealed class TableSchema
    {
        private readonly Dictionary<string, int> _ordinalByName;

        public string SchemaName { get; }
        public IReadOnlyList<ColumnDefinition> Columns { get; }
        public string PrimaryKeyColumn { get; }

        public TableSchema(string schemaName, IEnumerable<ColumnDefinition> columns)
        {
            if (string.IsNullOrWhiteSpace(schemaName))
            {
                throw new QueryEngineException(QueryErrorCode.InvalidSchema, "Schema name cannot be empty.");
            }

            List<ColumnDefinition> list = columns?.ToList() ?? new List<ColumnDefinition>();
            if (list.Count == 0)
            {
                throw new QueryEngineException(QueryErrorCode.InvalidSchema, $"Schema '{schemaName}' must define at least one column.");
            }

            SchemaName = schemaName;
            _ordinalByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string pk = null;

            for (int i = 0; i < list.Count; i++)
            {
                ColumnDefinition col = list[i];
                if (string.IsNullOrWhiteSpace(col.Name))
                {
                    throw new QueryEngineException(QueryErrorCode.InvalidSchema, "Column name cannot be blank.");
                }
                if (!_ordinalByName.TryAdd(col.Name, i))
                {
                    throw new QueryEngineException(QueryErrorCode.DuplicateColumn, $"Duplicate column '{col.Name}' in schema '{schemaName}'.");
                }
                if (col.IsPrimaryKey)
                {
                    if (pk != null)
                    {
                        throw new QueryEngineException(QueryErrorCode.InvalidSchema, $"Multiple primary key columns in schema '{schemaName}'.");
                    }
                    if (col.Nullable)
                    {
                        throw new QueryEngineException(QueryErrorCode.InvalidSchema, $"Primary key column '{col.Name}' cannot be nullable.");
                    }
                    pk = col.Name;
                }
            }

            Columns = list.AsReadOnly();
            PrimaryKeyColumn = pk;
        }

        /// <summary>
        /// Custom indexer resolving column metadata by column name.
        /// </summary>
        public ColumnDefinition this[string columnName] => Columns[GetOrdinal(columnName)];

        public bool TryGetOrdinal(string columnName, out int ordinal)
        {
            if (string.IsNullOrWhiteSpace(columnName))
            {
                ordinal = -1;
                return false;
            }
            return _ordinalByName.TryGetValue(columnName, out ordinal);
        }

        public int GetOrdinal(string columnName)
        {
            if (!TryGetOrdinal(columnName, out int ordinal))
            {
                throw new QueryEngineException(
                    QueryErrorCode.ColumnNotFound,
                    $"Column '{columnName}' does not exist in schema '{SchemaName}'.");
            }
            return ordinal;
        }

        public TableSchema Project(string newSchemaName, IReadOnlyList<string> columnNames)
        {
            List<ColumnDefinition> projected = new List<ColumnDefinition>(columnNames.Count);
            foreach (string name in columnNames)
            {
                ColumnDefinition col = this[name];
                projected.Add(col with { IsPrimaryKey = false });
            }
            return new TableSchema(newSchemaName, projected);
        }

        public static TableSchema CombineForJoin(TableSchema left, TableSchema right, string joinedName)
        {
            List<ColumnDefinition> combined = new List<ColumnDefinition>(left.Columns.Count + right.Columns.Count);
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (ColumnDefinition col in left.Columns)
            {
                seen.Add(col.Name);
                combined.Add(col with { IsPrimaryKey = false });
            }

            foreach (ColumnDefinition col in right.Columns)
            {
                string finalName = seen.Contains(col.Name) ? $"{right.SchemaName}.{col.Name}" : col.Name;
                seen.Add(finalName);
                combined.Add(new ColumnDefinition(finalName, col.Type, col.Nullable, false));
            }

            return new TableSchema(joinedName, combined);
        }
    }

    /// <summary>
    /// Immutable tuple flowing through Volcano physical operators, supporting positional and
    /// column-name custom indexers.
    /// </summary>
    public sealed class RowTuple : IEnumerable<KeyValuePair<string, SqlValue>>
    {
        private readonly SqlValue[] _values;

        public TableSchema Schema { get; }
        public int FieldCount => _values.Length;

        public RowTuple(TableSchema schema, params SqlValue[] values)
        {
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            if (values == null || values.Length != schema.Columns.Count)
            {
                throw new QueryEngineException(
                    QueryErrorCode.InvalidSchema,
                    $"Row value count ({values?.Length ?? 0}) does not match schema '{schema.SchemaName}' ({schema.Columns.Count}).");
            }

            _values = new SqlValue[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                ColumnDefinition col = schema.Columns[i];
                SqlValue val = values[i];
                if (val.IsNull)
                {
                    if (!col.Nullable)
                    {
                        throw new QueryEngineException(
                            QueryErrorCode.TypeMismatch,
                            $"Column '{col.Name}' in '{schema.SchemaName}' is non-nullable.");
                    }
                    _values[i] = SqlValue.Null(col.Type);
                }
                else if (val.Type != col.Type)
                {
                    throw new QueryEngineException(
                        QueryErrorCode.TypeMismatch,
                        $"Column '{col.Name}' expects {col.Type} but received {val.Type}.");
                }
                else
                {
                    _values[i] = val;
                }
            }
        }

        public SqlValue this[int ordinal] => _values[ordinal];
        public SqlValue this[string columnName] => _values[Schema.GetOrdinal(columnName)];

        public RowTuple Project(TableSchema projectedSchema, IReadOnlyList<string> sourceColumns)
        {
            SqlValue[] projectedValues = new SqlValue[sourceColumns.Count];
            for (int i = 0; i < sourceColumns.Count; i++)
            {
                projectedValues[i] = this[sourceColumns[i]];
            }
            return new RowTuple(projectedSchema, projectedValues);
        }

        public static RowTuple Combine(RowTuple left, RowTuple right, TableSchema joinedSchema)
        {
            SqlValue[] merged = new SqlValue[left.FieldCount + right.FieldCount];
            for (int i = 0; i < left.FieldCount; i++)
            {
                merged[i] = left[i];
            }
            for (int j = 0; j < right.FieldCount; j++)
            {
                merged[left.FieldCount + j] = right[j];
            }
            return new RowTuple(joinedSchema, merged);
        }

        public IEnumerator<KeyValuePair<string, SqlValue>> GetEnumerator()
        {
            for (int i = 0; i < _values.Length; i++)
            {
                yield return new KeyValuePair<string, SqlValue>(Schema.Columns[i].Name, _values[i]);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() =>
            string.Join(", ", Schema.Columns.Select((c, i) => $"{c.Name}={_values[i]}"));
    }

    public abstract record QueryAuditEvent(DateTime TimestampUtc, string Subject, string Summary);

    public sealed record IndexLookupAuditEvent(
        DateTime TimestampUtc,
        string TableName,
        string IndexName,
        RelationalIndexKind IndexKind,
        string Summary)
        : QueryAuditEvent(TimestampUtc, $"{TableName}.{IndexName}", Summary);

    public sealed record PlanCompiledAuditEvent(
        DateTime TimestampUtc,
        string QueryLabel,
        CostEstimate EstimatedCost,
        string Summary)
        : QueryAuditEvent(TimestampUtc, QueryLabel, Summary);

    public sealed record OperatorExecutedAuditEvent(
        DateTime TimestampUtc,
        string OperatorName,
        long ActualRows,
        long RowsScanned,
        string Summary)
        : QueryAuditEvent(TimestampUtc, OperatorName, Summary);

    public sealed record OperatorExecutionStat(
        string OperatorName,
        string OperatorKind,
        long EstimatedRows,
        long ActualRows,
        long RowsScanned,
        double EstimatedCost);

    public sealed record ExplainPlanStep(
        int Depth,
        string OperatorKind,
        string Description,
        string AccessPath,
        CostEstimate EstimatedCost);

    public sealed record TableStatisticsSnapshot(
        string TableName,
        long LiveRowCount,
        int IndexCount,
        int MaxBPlusTreeHeight,
        IReadOnlyDictionary<string, int> DistinctCountsByColumn);

    public sealed record QueryDiagnosticsReport(
        DateTime GeneratedAtUtc,
        int TableCount,
        long TotalLiveRows,
        int TotalIndexCount,
        int TotalPlansCompiled,
        int TotalQueriesExecuted,
        long TotalIndexScans,
        long TotalSeqScans,
        double IndexScanRatio,
        string HealthClassification,
        IReadOnlyList<TableStatisticsSnapshot> Tables,
        IReadOnlyList<OperatorExecutionStat> RecentOperatorStats);

    #endregion

    #region Interfaces (Strategy, Indexing, Cost Model & Generic Variance)

    /// <summary>
    /// Abstraction over physical secondary/primary indexes supporting point lookups and optional range scans.
    /// </summary>
    public interface IRelationalIndex
    {
        string IndexName { get; }
        string TableName { get; }
        string ColumnName { get; }
        RelationalIndexKind Kind { get; }
        bool SupportsRangeScan { get; }
        int EntryCount { get; }
        int DistinctKeyCount { get; }

        void Insert(SqlValue key, int rowId);
        bool Delete(SqlValue key, int rowId);
        IEnumerable<int> LookupEquals(SqlValue key);
        IEnumerable<int> LookupRange(SqlValue? minInclusive, SqlValue? maxInclusive);
    }

    /// <summary>
    /// Pluggable relational cost model used by <see cref="CostBasedQueryPlanner"/> to rank candidate plans.
    /// </summary>
    public interface ICostModel
    {
        CostEstimate EstimateSeqScan(long totalRows, double selectivity);
        CostEstimate EstimateIndexScan(IRelationalIndex index, long estimatedMatches, long totalRows);
        CostEstimate EstimateHashJoin(CostEstimate left, CostEstimate right, long estimatedOutputRows);
        CostEstimate EstimateNestedLoopJoin(CostEstimate left, CostEstimate right, long estimatedOutputRows);
        CostEstimate EstimateAggregate(CostEstimate child, long estimatedGroups);
        CostEstimate EstimateSort(CostEstimate child, long estimatedRows, int? limit);
    }

    /// <summary>
    /// Contravariant query audit event sink.
    /// </summary>
    public interface IQueryEventSink<in TEvent>
    {
        void RecordEvent(TEvent auditEvent);
    }

    /// <summary>
    /// Covariant query diagnostics snapshot provider.
    /// </summary>
    public interface IQueryDiagnosticsProvider<out TReport>
    {
        TReport BuildDiagnosticsReport(DateTime utcNow);
    }

    #endregion

    #region Physical Index Implementations (Order-M B+Tree & Dynamic Rehashing Bucket Index)

    /// <summary>
    /// Order-M B+Tree index storing all key/rowId postings in sorted doubly-linked leaf nodes
    /// for O(log n) equality lookups and sequential leaf-chain range scans.
    /// </summary>
    public sealed class BPlusTreeIndex : IRelationalIndex
    {
        private abstract class Node
        {
            public readonly List<SqlValue> Keys = new List<SqlValue>();
            public abstract bool IsLeaf { get; }
        }

        private sealed class InternalNode : Node
        {
            public readonly List<Node> Children = new List<Node>();
            public override bool IsLeaf => false;
        }

        private sealed class LeafNode : Node
        {
            public readonly List<List<int>> RowIdBuckets = new List<List<int>>();
            public LeafNode NextLeaf;
            public override bool IsLeaf => true;
        }

        private readonly int _order;
        private readonly int _maxKeys;
        private Node _root;
        private int _entryCount;
        private int _distinctKeyCount;

        public string IndexName { get; }
        public string TableName { get; }
        public string ColumnName { get; }
        public RelationalIndexKind Kind => RelationalIndexKind.BPlusTree;
        public bool SupportsRangeScan => true;
        public int EntryCount => _entryCount;
        public int DistinctKeyCount => _distinctKeyCount;

        public int Height
        {
            get
            {
                int h = 1;
                Node current = _root;
                while (current is InternalNode internalNode)
                {
                    h++;
                    current = internalNode.Children[0];
                }
                return h;
            }
        }

        public BPlusTreeIndex(string indexName, string tableName, string columnName, int order = 4)
        {
            if (order < 4)
            {
                throw new QueryEngineException(QueryErrorCode.InvalidSchema, "B+Tree order must be at least 4.");
            }
            IndexName = indexName;
            TableName = tableName;
            ColumnName = columnName;
            _order = order;
            _maxKeys = order - 1;
            _root = new LeafNode();
        }

        public void Insert(SqlValue key, int rowId)
        {
            if (key.IsNull) return;

            var splitResult = InsertRecursive(_root, key, rowId);
            if (splitResult.HasValue)
            {
                InternalNode newRoot = new InternalNode();
                newRoot.Keys.Add(splitResult.Value.PromotedKey);
                newRoot.Children.Add(_root);
                newRoot.Children.Add(splitResult.Value.RightChild);
                _root = newRoot;
            }
        }

        private (SqlValue PromotedKey, Node RightChild)? InsertRecursive(Node node, SqlValue key, int rowId)
        {
            if (node is LeafNode leaf)
            {
                int idx = BinarySearchKeys(leaf.Keys, key);
                if (idx >= 0)
                {
                    List<int> bucket = leaf.RowIdBuckets[idx];
                    if (!bucket.Contains(rowId))
                    {
                        bucket.Add(rowId);
                        _entryCount++;
                    }
                    return null;
                }

                int insertAt = ~idx;
                leaf.Keys.Insert(insertAt, key);
                leaf.RowIdBuckets.Insert(insertAt, new List<int> { rowId });
                _entryCount++;
                _distinctKeyCount++;

                if (leaf.Keys.Count <= _maxKeys)
                {
                    return null;
                }

                // Split leaf at midpoint and preserve right-leaf separator key in parent
                int mid = leaf.Keys.Count / 2;
                LeafNode rightLeaf = new LeafNode();
                rightLeaf.Keys.AddRange(leaf.Keys.GetRange(mid, leaf.Keys.Count - mid));
                rightLeaf.RowIdBuckets.AddRange(leaf.RowIdBuckets.GetRange(mid, leaf.RowIdBuckets.Count - mid));

                leaf.Keys.RemoveRange(mid, leaf.Keys.Count - mid);
                leaf.RowIdBuckets.RemoveRange(mid, leaf.RowIdBuckets.Count - mid);

                rightLeaf.NextLeaf = leaf.NextLeaf;
                leaf.NextLeaf = rightLeaf;

                return (rightLeaf.Keys[0], rightLeaf);
            }

            InternalNode internalNode = (InternalNode)node;
            int childIdx = FindChildIndex(internalNode.Keys, key);
            var childSplit = InsertRecursive(internalNode.Children[childIdx], key, rowId);
            if (!childSplit.HasValue)
            {
                return null;
            }

            internalNode.Keys.Insert(childIdx, childSplit.Value.PromotedKey);
            internalNode.Children.Insert(childIdx + 1, childSplit.Value.RightChild);

            if (internalNode.Keys.Count <= _maxKeys)
            {
                return null;
            }

            // Split internal node by promoting middle separator key
            int midIdx = internalNode.Keys.Count / 2;
            SqlValue promotedKey = internalNode.Keys[midIdx];

            InternalNode rightInternal = new InternalNode();
            rightInternal.Keys.AddRange(internalNode.Keys.GetRange(midIdx + 1, internalNode.Keys.Count - midIdx - 1));
            rightInternal.Children.AddRange(internalNode.Children.GetRange(midIdx + 1, internalNode.Children.Count - midIdx - 1));

            internalNode.Keys.RemoveRange(midIdx, internalNode.Keys.Count - midIdx);
            internalNode.Children.RemoveRange(midIdx + 1, internalNode.Children.Count - midIdx - 1);

            return (promotedKey, rightInternal);
        }

        public bool Delete(SqlValue key, int rowId)
        {
            if (key.IsNull) return false;
            LeafNode leaf = FindLeaf(key);
            int idx = BinarySearchKeys(leaf.Keys, key);
            if (idx < 0) return false;

            List<int> bucket = leaf.RowIdBuckets[idx];
            if (!bucket.Remove(rowId)) return false;

            _entryCount--;
            if (bucket.Count == 0)
            {
                leaf.Keys.RemoveAt(idx);
                leaf.RowIdBuckets.RemoveAt(idx);
                _distinctKeyCount--;
            }
            return true;
        }

        public IEnumerable<int> LookupEquals(SqlValue key)
        {
            if (key.IsNull) yield break;
            LeafNode leaf = FindLeaf(key);
            int idx = BinarySearchKeys(leaf.Keys, key);
            if (idx >= 0)
            {
                foreach (int rowId in leaf.RowIdBuckets[idx])
                {
                    yield return rowId;
                }
            }
        }

        public IEnumerable<int> LookupRange(SqlValue? minInclusive, SqlValue? maxInclusive)
        {
            LeafNode current = minInclusive.HasValue ? FindLeaf(minInclusive.Value) : FindLeftmostLeaf();
            while (current != null)
            {
                for (int i = 0; i < current.Keys.Count; i++)
                {
                    SqlValue k = current.Keys[i];
                    if (minInclusive.HasValue && k < minInclusive.Value)
                    {
                        continue;
                    }
                    if (maxInclusive.HasValue && k > maxInclusive.Value)
                    {
                        yield break;
                    }

                    foreach (int rowId in current.RowIdBuckets[i])
                    {
                        yield return rowId;
                    }
                }
                current = current.NextLeaf;
            }
        }

        /// <summary>
        /// Verifies B+Tree ordering, internal separator invariants, and sorted leaf-chain linkage.
        /// </summary>
        public bool VerifyInvariants()
        {
            LeafNode prev = null;
            LeafNode cursor = FindLeftmostLeaf();
            while (cursor != null)
            {
                for (int i = 1; i < cursor.Keys.Count; i++)
                {
                    if (cursor.Keys[i - 1] >= cursor.Keys[i]) return false;
                }
                if (prev != null && prev.Keys.Count > 0 && cursor.Keys.Count > 0 &&
                    prev.Keys[^1] >= cursor.Keys[0])
                {
                    return false;
                }
                prev = cursor;
                cursor = cursor.NextLeaf;
            }
            return VerifyNodeBounds(_root, null, null);
        }

        private bool VerifyNodeBounds(Node node, SqlValue? minBound, SqlValue? maxBound)
        {
            foreach (SqlValue k in node.Keys)
            {
                if (minBound.HasValue && k < minBound.Value) return false;
                if (maxBound.HasValue && k >= maxBound.Value) return false;
            }

            if (node is InternalNode internalNode)
            {
                for (int i = 0; i < internalNode.Children.Count; i++)
                {
                    SqlValue? childMin = i == 0 ? minBound : internalNode.Keys[i - 1];
                    SqlValue? childMax = i == internalNode.Keys.Count ? maxBound : internalNode.Keys[i];
                    if (!VerifyNodeBounds(internalNode.Children[i], childMin, childMax))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private LeafNode FindLeftmostLeaf()
        {
            Node current = _root;
            while (current is InternalNode internalNode)
            {
                current = internalNode.Children[0];
            }
            return (LeafNode)current;
        }

        private LeafNode FindLeaf(SqlValue key)
        {
            Node current = _root;
            while (current is InternalNode internalNode)
            {
                int idx = FindChildIndex(internalNode.Keys, key);
                current = internalNode.Children[idx];
            }
            return (LeafNode)current;
        }

        private static int FindChildIndex(List<SqlValue> keys, SqlValue searchKey)
        {
            int lo = 0;
            int hi = keys.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (searchKey >= keys[mid]) lo = mid + 1;
                else hi = mid - 1;
            }
            return lo;
        }

        private static int BinarySearchKeys(List<SqlValue> keys, SqlValue target)
        {
            int lo = 0;
            int hi = keys.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                int cmp = keys[mid].CompareTo(target);
                if (cmp == 0) return mid;
                if (cmp < 0) lo = mid + 1;
                else hi = mid - 1;
            }
            return ~lo;
        }
    }

    /// <summary>
    /// Dynamic chained hash-bucket index supporting O(1) average equality lookups with automatic
    /// power-of-two rehashing above load factor 0.75.
    /// </summary>
    public sealed class HashBucketIndex : IRelationalIndex
    {
        private sealed class BucketEntry
        {
            public readonly SqlValue Key;
            public readonly List<int> RowIds = new List<int>();
            public BucketEntry(SqlValue key) => Key = key;
        }

        private List<BucketEntry>[] _buckets;
        private int _entryCount;
        private int _distinctKeyCount;

        public string IndexName { get; }
        public string TableName { get; }
        public string ColumnName { get; }
        public RelationalIndexKind Kind => RelationalIndexKind.HashBucket;
        public bool SupportsRangeScan => false;
        public int EntryCount => _entryCount;
        public int DistinctKeyCount => _distinctKeyCount;
        public int BucketCount => _buckets.Length;

        public HashBucketIndex(string indexName, string tableName, string columnName, int initialCapacity = 16)
        {
            IndexName = indexName;
            TableName = tableName;
            ColumnName = columnName;
            int cap = 16;
            while (cap < initialCapacity) cap <<= 1;
            _buckets = new List<BucketEntry>[cap];
        }

        public void Insert(SqlValue key, int rowId)
        {
            if (key.IsNull) return;
            if ((double)(_distinctKeyCount + 1) / _buckets.Length > 0.75)
            {
                Rehash(_buckets.Length * 2);
            }

            int idx = GetBucketIndex(key, _buckets.Length);
            List<BucketEntry> chain = _buckets[idx] ?? (_buckets[idx] = new List<BucketEntry>(2));
            BucketEntry existing = chain.FirstOrDefault(e => e.Key == key);
            if (existing == null)
            {
                existing = new BucketEntry(key);
                chain.Add(existing);
                _distinctKeyCount++;
            }

            if (!existing.RowIds.Contains(rowId))
            {
                existing.RowIds.Add(rowId);
                _entryCount++;
            }
        }

        public bool Delete(SqlValue key, int rowId)
        {
            if (key.IsNull) return false;
            int idx = GetBucketIndex(key, _buckets.Length);
            List<BucketEntry> chain = _buckets[idx];
            if (chain == null) return false;

            for (int i = 0; i < chain.Count; i++)
            {
                if (chain[i].Key == key)
                {
                    if (!chain[i].RowIds.Remove(rowId)) return false;
                    _entryCount--;
                    if (chain[i].RowIds.Count == 0)
                    {
                        chain.RemoveAt(i);
                        _distinctKeyCount--;
                    }
                    return true;
                }
            }
            return false;
        }

        public IEnumerable<int> LookupEquals(SqlValue key)
        {
            if (key.IsNull) yield break;
            int idx = GetBucketIndex(key, _buckets.Length);
            List<BucketEntry> chain = _buckets[idx];
            if (chain == null) yield break;

            foreach (BucketEntry entry in chain)
            {
                if (entry.Key == key)
                {
                    foreach (int rowId in entry.RowIds)
                    {
                        yield return rowId;
                    }
                    yield break;
                }
            }
        }

        public IEnumerable<int> LookupRange(SqlValue? minInclusive, SqlValue? maxInclusive)
        {
            throw new QueryEngineException(
                QueryErrorCode.InvalidPlan,
                $"HashBucketIndex '{IndexName}' does not support ordered range scans.");
        }

        private void Rehash(int newCapacity)
        {
            List<BucketEntry>[] next = new List<BucketEntry>[newCapacity];
            foreach (List<BucketEntry> chain in _buckets)
            {
                if (chain == null) continue;
                foreach (BucketEntry entry in chain)
                {
                    int idx = GetBucketIndex(entry.Key, newCapacity);
                    (next[idx] ?? (next[idx] = new List<BucketEntry>(2))).Add(entry);
                }
            }
            _buckets = next;
        }

        private static int GetBucketIndex(SqlValue key, int bucketCount) =>
            (key.GetHashCode() & 0x7FFFFFFF) & (bucketCount - 1);
    }

    #endregion

    #region Composable Predicate AST (Operator Overloading &, |, !)

    /// <summary>
    /// Abstract filter predicate AST supporting '&amp;', '|', and '!' operator overloading,
    /// column dependency tracking, and conjunctive normal form decomposition.
    /// </summary>
    public abstract class PredicateNode
    {
        public abstract bool Evaluate(RowTuple row);
        public abstract IReadOnlySet<string> ReferencedColumns { get; }
        public abstract string Format();

        public virtual IReadOnlyList<PredicateNode> SplitConjuncts() => new[] { this };

        public static PredicateNode operator &(PredicateNode left, PredicateNode right)
        {
            if (left == null) return right;
            if (right == null) return left;
            return new CompositePredicate(LogicalBoolOp.And, left, right);
        }

        public static PredicateNode operator |(PredicateNode left, PredicateNode right)
        {
            if (left == null || right == null)
            {
                throw new QueryEngineException(QueryErrorCode.InvalidPlan, "Cannot OR a null predicate.");
            }
            return new CompositePredicate(LogicalBoolOp.Or, left, right);
        }

        public static PredicateNode operator !(PredicateNode inner)
        {
            if (inner == null)
            {
                throw new QueryEngineException(QueryErrorCode.InvalidPlan, "Cannot negate a null predicate.");
            }
            return new NotPredicate(inner);
        }
    }

    /// <summary>
    /// Single-column relational comparison predicate (e.g., <c>age &gt;= 21</c>).
    /// </summary>
    public sealed class ComparisonPredicate : PredicateNode
    {
        private readonly HashSet<string> _columns;

        public string ColumnName { get; }
        public ComparisonOp Op { get; }
        public SqlValue Literal { get; }
        public override IReadOnlySet<string> ReferencedColumns => _columns;

        public ComparisonPredicate(string columnName, ComparisonOp op, SqlValue literal)
        {
            ColumnName = columnName;
            Op = op;
            Literal = literal;
            _columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { columnName };
        }

        public override bool Evaluate(RowTuple row)
        {
            SqlValue cell = row[ColumnName];
            if (cell.IsNull || Literal.IsNull) return false;

            return Op switch
            {
                ComparisonOp.Equal => cell == Literal,
                ComparisonOp.NotEqual => cell != Literal,
                ComparisonOp.LessThan => cell < Literal,
                ComparisonOp.LessOrEqual => cell <= Literal,
                ComparisonOp.GreaterThan => cell > Literal,
                ComparisonOp.GreaterOrEqual => cell >= Literal,
                _ => false
            };
        }

        public override string Format()
        {
            string sym = Op switch
            {
                ComparisonOp.Equal => "=",
                ComparisonOp.NotEqual => "!=",
                ComparisonOp.LessThan => "<",
                ComparisonOp.LessOrEqual => "<=",
                ComparisonOp.GreaterThan => ">",
                ComparisonOp.GreaterOrEqual => ">=",
                _ => "?"
            };
            return $"{ColumnName} {sym} {Literal}";
        }
    }

    /// <summary>
    /// Inclusive closed-interval range predicate (e.g., <c>price BETWEEN 10 AND 50</c>).
    /// </summary>
    public sealed class BetweenPredicate : PredicateNode
    {
        private readonly HashSet<string> _columns;

        public string ColumnName { get; }
        public SqlValue MinInclusive { get; }
        public SqlValue MaxInclusive { get; }
        public override IReadOnlySet<string> ReferencedColumns => _columns;

        public BetweenPredicate(string columnName, SqlValue minInclusive, SqlValue maxInclusive)
        {
            if (minInclusive > maxInclusive)
            {
                throw new QueryEngineException(
                    QueryErrorCode.InvalidPlan,
                    $"BetweenPredicate bounds inverted for '{columnName}': {minInclusive} > {maxInclusive}.");
            }
            ColumnName = columnName;
            MinInclusive = minInclusive;
            MaxInclusive = maxInclusive;
            _columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { columnName };
        }

        public override bool Evaluate(RowTuple row)
        {
            SqlValue cell = row[ColumnName];
            return !cell.IsNull && cell >= MinInclusive && cell <= MaxInclusive;
        }

        public override string Format() => $"{ColumnName} BETWEEN {MinInclusive} AND {MaxInclusive}";
    }

    /// <summary>
    /// Binary logical conjunction or disjunction over two <see cref="PredicateNode"/> children.
    /// </summary>
    public sealed class CompositePredicate : PredicateNode
    {
        private readonly HashSet<string> _columns;

        public LogicalBoolOp Op { get; }
        public PredicateNode Left { get; }
        public PredicateNode Right { get; }
        public override IReadOnlySet<string> ReferencedColumns => _columns;

        public CompositePredicate(LogicalBoolOp op, PredicateNode left, PredicateNode right)
        {
            Op = op;
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Right = right ?? throw new ArgumentNullException(nameof(right));
            _columns = new HashSet<string>(left.ReferencedColumns, StringComparer.OrdinalIgnoreCase);
            _columns.UnionWith(right.ReferencedColumns);
        }

        public override bool Evaluate(RowTuple row) => Op switch
        {
            LogicalBoolOp.And => Left.Evaluate(row) && Right.Evaluate(row),
            LogicalBoolOp.Or => Left.Evaluate(row) || Right.Evaluate(row),
            _ => false
        };

        public override IReadOnlyList<PredicateNode> SplitConjuncts()
        {
            if (Op != LogicalBoolOp.And) return new[] { this };
            List<PredicateNode> list = new List<PredicateNode>();
            list.AddRange(Left.SplitConjuncts());
            list.AddRange(Right.SplitConjuncts());
            return list;
        }

        public override string Format() => $"({Left.Format()} {(Op == LogicalBoolOp.And ? "AND" : "OR")} {Right.Format()})";
    }

    /// <summary>
    /// Logical negation wrapping a child predicate expression.
    /// </summary>
    public sealed class NotPredicate : PredicateNode
    {
        public PredicateNode Inner { get; }
        public override IReadOnlySet<string> ReferencedColumns => Inner.ReferencedColumns;

        public NotPredicate(PredicateNode inner)
        {
            Inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        public override bool Evaluate(RowTuple row) => !Inner.Evaluate(row);
        public override string Format() => $"NOT ({Inner.Format()})";
    }

    #endregion

    #region Relational Table & Cost Model

    /// <summary>
    /// Mutable relational table storing live rows alongside maintained B+Tree and Hash indexes
    /// and per-column distinct-value statistics for cost estimation.
    /// </summary>
    public sealed class RelationalTable : IEnumerable<RowTuple>
    {
        private readonly Dictionary<int, RowTuple> _rows = new Dictionary<int, RowTuple>();
        private readonly Dictionary<string, IRelationalIndex> _indexesByName =
            new Dictionary<string, IRelationalIndex>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<IRelationalIndex>> _indexesByColumn =
            new Dictionary<string, List<IRelationalIndex>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<SqlValue, int>> _columnValueCounts =
            new Dictionary<string, Dictionary<SqlValue, int>>(StringComparer.OrdinalIgnoreCase);

        private int _nextRowId = 1;

        public string TableName => Schema.SchemaName;
        public TableSchema Schema { get; }
        public int LiveRowCount => _rows.Count;
        public IReadOnlyCollection<IRelationalIndex> Indexes => _indexesByName.Values;

        public RelationalTable(TableSchema schema)
        {
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            foreach (ColumnDefinition col in schema.Columns)
            {
                _columnValueCounts[col.Name] = new Dictionary<SqlValue, int>();
            }
        }

        /// <summary>
        /// Custom indexer retrieving a stored row by internal rowId.
        /// </summary>
        public RowTuple this[int rowId]
        {
            get
            {
                if (!_rows.TryGetValue(rowId, out RowTuple row))
                {
                    throw new QueryEngineException(
                        QueryErrorCode.ExecutionFailure,
                        $"RowId {rowId} not found in table '{TableName}'.");
                }
                return row;
            }
        }

        public int InsertRow(params SqlValue[] values)
        {
            RowTuple row = new RowTuple(Schema, values);

            if (Schema.PrimaryKeyColumn != null)
            {
                SqlValue pkVal = row[Schema.PrimaryKeyColumn];
                if (_columnValueCounts[Schema.PrimaryKeyColumn].ContainsKey(pkVal))
                {
                    throw new QueryEngineException(
                        QueryErrorCode.DuplicateKey,
                        $"Primary key violation on '{TableName}.{Schema.PrimaryKeyColumn}' for value {pkVal}.");
                }
            }

            int rowId = _nextRowId++;
            _rows[rowId] = row;

            for (int i = 0; i < Schema.Columns.Count; i++)
            {
                string colName = Schema.Columns[i].Name;
                SqlValue val = row[i];
                if (!val.IsNull)
                {
                    Dictionary<SqlValue, int> freq = _columnValueCounts[colName];
                    freq[val] = freq.TryGetValue(val, out int c) ? c + 1 : 1;
                }
            }

            foreach (IRelationalIndex index in _indexesByName.Values)
            {
                index.Insert(row[index.ColumnName], rowId);
            }

            return rowId;
        }

        public bool DeleteRow(int rowId)
        {
            if (!_rows.TryGetValue(rowId, out RowTuple row))
            {
                return false;
            }

            _rows.Remove(rowId);

            for (int i = 0; i < Schema.Columns.Count; i++)
            {
                string colName = Schema.Columns[i].Name;
                SqlValue val = row[i];
                if (!val.IsNull)
                {
                    Dictionary<SqlValue, int> freq = _columnValueCounts[colName];
                    if (freq.TryGetValue(val, out int c))
                    {
                        if (c <= 1) freq.Remove(val);
                        else freq[val] = c - 1;
                    }
                }
            }

            foreach (IRelationalIndex index in _indexesByName.Values)
            {
                index.Delete(row[index.ColumnName], rowId);
            }

            return true;
        }

        public IRelationalIndex CreateIndex(string indexName, string columnName, RelationalIndexKind kind, int btreeOrder = 4)
        {
            if (string.IsNullOrWhiteSpace(indexName))
            {
                throw new QueryEngineException(QueryErrorCode.InvalidSchema, "Index name cannot be blank.");
            }
            if (_indexesByName.ContainsKey(indexName))
            {
                throw new QueryEngineException(QueryErrorCode.DuplicateIndex, $"Index '{indexName}' already exists on '{TableName}'.");
            }
            Schema.GetOrdinal(columnName);

            IRelationalIndex index = kind switch
            {
                RelationalIndexKind.BPlusTree => new BPlusTreeIndex(indexName, TableName, columnName, btreeOrder),
                RelationalIndexKind.HashBucket => new HashBucketIndex(indexName, TableName, columnName),
                _ => throw new QueryEngineException(QueryErrorCode.InvalidSchema, $"Unsupported index kind {kind}.")
            };

            foreach ((int rowId, RowTuple row) in _rows)
            {
                index.Insert(row[columnName], rowId);
            }

            _indexesByName[indexName] = index;
            if (!_indexesByColumn.TryGetValue(columnName, out List<IRelationalIndex> list))
            {
                list = new List<IRelationalIndex>();
                _indexesByColumn[columnName] = list;
            }
            list.Add(index);
            return index;
        }

        public IReadOnlyList<IRelationalIndex> GetIndexesForColumn(string columnName) =>
            _indexesByColumn.TryGetValue(columnName, out List<IRelationalIndex> list)
                ? list.AsReadOnly()
                : Array.Empty<IRelationalIndex>();

        public int GetDistinctCount(string columnName)
        {
            Schema.GetOrdinal(columnName);
            return _columnValueCounts[columnName].Count;
        }

        public int GetEqualityFrequencyEstimate(string columnName, SqlValue value)
        {
            Schema.GetOrdinal(columnName);
            if (_columnValueCounts[columnName].TryGetValue(value, out int count))
            {
                return count;
            }
            return 0;
        }

        public IEnumerable<(int RowId, RowTuple Row)> EnumerateWithRowIds()
        {
            foreach (KeyValuePair<int, RowTuple> kvp in _rows)
            {
                yield return (kvp.Key, kvp.Value);
            }
        }

        public TableStatisticsSnapshot BuildSnapshot()
        {
            int maxHeight = _indexesByName.Values
                .OfType<BPlusTreeIndex>()
                .Select(b => b.Height)
                .DefaultIfEmpty(0)
                .Max();

            Dictionary<string, int> distinctMap = Schema.Columns.ToDictionary(
                c => c.Name,
                c => _columnValueCounts[c.Name].Count,
                StringComparer.OrdinalIgnoreCase);

            return new TableStatisticsSnapshot(
                TableName,
                _rows.Count,
                _indexesByName.Count,
                maxHeight,
                distinctMap);
        }

        public IEnumerator<RowTuple> GetEnumerator() => _rows.Values.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// Standard relational cost model penalizing sequential page scans relative to O(1)/O(log n)
    /// index lookups and modeling hash vs nested-loop join tradeoffs.
    /// </summary>
    public sealed class DefaultRelationalCostModel : ICostModel
    {
        public CostEstimate EstimateSeqScan(long totalRows, double selectivity)
        {
            long outRows = Math.Max(1, (long)Math.Ceiling(totalRows * Math.Clamp(selectivity, 0.01, 1.0)));
            double cpu = totalRows * 0.15;
            double io = totalRows * 0.40;
            return new CostEstimate(cpu, io, outRows);
        }

        public CostEstimate EstimateIndexScan(IRelationalIndex index, long estimatedMatches, long totalRows)
        {
            long bounded = Math.Max(0, Math.Min(estimatedMatches, totalRows));
            double traversalIo = index.Kind == RelationalIndexKind.HashBucket
                ? 1.5
                : Math.Max(1.0, Math.Log2(Math.Max(2, index.DistinctKeyCount)));
            double fetchIo = bounded * 0.35;
            double cpu = traversalIo * 0.25 + bounded * 0.20;
            return new CostEstimate(cpu, traversalIo + fetchIo, Math.Max(1, bounded));
        }

        public CostEstimate EstimateHashJoin(CostEstimate left, CostEstimate right, long estimatedOutputRows)
        {
            long smaller = Math.Min(left.EstimatedRows, right.EstimatedRows);
            long larger = Math.Max(left.EstimatedRows, right.EstimatedRows);
            double buildAndProbeCpu = (smaller * 0.65) + (larger * 0.35);
            return new CostEstimate(
                left.CpuCost + right.CpuCost + buildAndProbeCpu,
                left.IoCost + right.IoCost,
                Math.Max(1, estimatedOutputRows));
        }

        public CostEstimate EstimateNestedLoopJoin(CostEstimate left, CostEstimate right, long estimatedOutputRows)
        {
            double loopCpu = left.EstimatedRows * right.EstimatedRows * 0.25;
            double loopIo = left.EstimatedRows * right.IoCost * 0.10;
            return new CostEstimate(
                left.CpuCost + right.CpuCost + loopCpu,
                left.IoCost + loopIo,
                Math.Max(1, estimatedOutputRows));
        }

        public CostEstimate EstimateAggregate(CostEstimate child, long estimatedGroups)
        {
            double aggCpu = child.EstimatedRows * 0.30;
            return new CostEstimate(
                child.CpuCost + aggCpu,
                child.IoCost,
                Math.Max(1, estimatedGroups));
        }

        public CostEstimate EstimateSort(CostEstimate child, long estimatedRows, int? limit)
        {
            double n = Math.Max(1, estimatedRows);
            double sortCpu = limit.HasValue && limit.Value < n
                ? n * Math.Log2(Math.Max(2, limit.Value)) * 0.20
                : n * Math.Log2(Math.Max(2, n)) * 0.35;
            return new CostEstimate(
                child.CpuCost + sortCpu,
                child.IoCost,
                limit.HasValue ? Math.Min(estimatedRows, limit.Value) : estimatedRows);
        }
    }

    #endregion

    #region Logical Plan Hierarchy

    /// <summary>
    /// Declarative logical relational algebra node transformed by <see cref="CostBasedQueryPlanner"/>.
    /// </summary>
    public abstract class LogicalPlanNode
    {
        public abstract string Describe();
    }

    public sealed class LogicalScanNode : LogicalPlanNode
    {
        public string TableName { get; }
        public PredicateNode PushedPredicate { get; }

        public LogicalScanNode(string tableName, PredicateNode pushedPredicate = null)
        {
            TableName = tableName;
            PushedPredicate = pushedPredicate;
        }

        public override string Describe() =>
            PushedPredicate == null ? $"Scan({TableName})" : $"Scan({TableName} [{PushedPredicate.Format()}])";
    }

    public sealed class LogicalFilterNode : LogicalPlanNode
    {
        public LogicalPlanNode Child { get; }
        public PredicateNode Predicate { get; }

        public LogicalFilterNode(LogicalPlanNode child, PredicateNode predicate)
        {
            Child = child ?? throw new ArgumentNullException(nameof(child));
            Predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        }

        public override string Describe() => $"Filter({Predicate.Format()})";
    }

    public sealed class LogicalProjectNode : LogicalPlanNode
    {
        public LogicalPlanNode Child { get; }
        public IReadOnlyList<string> Columns { get; }

        public LogicalProjectNode(LogicalPlanNode child, params string[] columns)
        {
            Child = child ?? throw new ArgumentNullException(nameof(child));
            Columns = columns ?? Array.Empty<string>();
        }

        public override string Describe() => $"Project({string.Join(", ", Columns)})";
    }

    public sealed class LogicalJoinNode : LogicalPlanNode
    {
        public LogicalPlanNode Left { get; }
        public LogicalPlanNode Right { get; }
        public string LeftKeyColumn { get; }
        public string RightKeyColumn { get; }
        public JoinStrategy Strategy { get; }

        public LogicalJoinNode(
            LogicalPlanNode left,
            LogicalPlanNode right,
            string leftKeyColumn,
            string rightKeyColumn,
            JoinStrategy strategy = JoinStrategy.Auto)
        {
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Right = right ?? throw new ArgumentNullException(nameof(right));
            LeftKeyColumn = leftKeyColumn;
            RightKeyColumn = rightKeyColumn;
            Strategy = strategy;
        }

        public override string Describe() => $"Join({LeftKeyColumn} = {RightKeyColumn}, {Strategy})";
    }

    public sealed class LogicalAggregateNode : LogicalPlanNode
    {
        public LogicalPlanNode Child { get; }
        public string GroupByColumn { get; }
        public AggregateKind Function { get; }
        public string AggregateColumn { get; }
        public string OutputColumn { get; }

        public LogicalAggregateNode(
            LogicalPlanNode child,
            string groupByColumn,
            AggregateKind function,
            string aggregateColumn,
            string outputColumn)
        {
            Child = child ?? throw new ArgumentNullException(nameof(child));
            GroupByColumn = groupByColumn;
            Function = function;
            AggregateColumn = aggregateColumn;
            OutputColumn = outputColumn;
        }

        public override string Describe() =>
            $"Aggregate(GROUP BY {GroupByColumn}, {Function}({AggregateColumn}) AS {OutputColumn})";
    }

    public sealed class LogicalSortNode : LogicalPlanNode
    {
        public LogicalPlanNode Child { get; }
        public string SortColumn { get; }
        public bool Descending { get; }
        public int? Limit { get; }

        public LogicalSortNode(LogicalPlanNode child, string sortColumn, bool descending = false, int? limit = null)
        {
            Child = child ?? throw new ArgumentNullException(nameof(child));
            SortColumn = sortColumn;
            Descending = descending;
            Limit = limit;
        }

        public override string Describe() =>
            $"Sort({SortColumn} {(Descending ? "DESC" : "ASC")}{(Limit.HasValue ? $" LIMIT {Limit.Value}" : "")})";
    }

    #endregion

    #region Physical Volcano Operator Hierarchy (yield return Streaming Iterators)

    /// <summary>
    /// Pull-based Volcano physical execution operator streaming <see cref="RowTuple"/> instances
    /// lazily via <c>yield return</c> while tracking runtime row and scan telemetry.
    /// </summary>
    public abstract class PhysicalOperator
    {
        private readonly List<PhysicalOperator> _children = new List<PhysicalOperator>();

        public string OperatorName { get; }
        public abstract string OperatorKind { get; }
        public abstract string AccessPath { get; }
        public TableSchema OutputSchema { get; }
        public CostEstimate EstimatedCost { get; }
        public IReadOnlyList<PhysicalOperator> Children => _children;

        public long RowsProduced { get; protected set; }
        public long RowsScanned { get; protected set; }

        protected PhysicalOperator(string operatorName, TableSchema outputSchema, CostEstimate estimatedCost, params PhysicalOperator[] children)
        {
            OperatorName = operatorName;
            OutputSchema = outputSchema;
            EstimatedCost = estimatedCost;
            if (children != null)
            {
                _children.AddRange(children);
            }
        }

        public abstract IEnumerable<RowTuple> Execute();

        public IEnumerable<PhysicalOperator> WalkPreOrder()
        {
            yield return this;
            foreach (PhysicalOperator child in _children)
            {
                foreach (PhysicalOperator nested in child.WalkPreOrder())
                {
                    yield return nested;
                }
            }
        }
    }

    public sealed class SeqScanOperator : PhysicalOperator
    {
        private readonly RelationalTable _table;
        private readonly PredicateNode _residualPredicate;

        public override string OperatorKind => "SeqScan";
        public override string AccessPath => _residualPredicate == null
            ? $"FullTable({_table.TableName})"
            : $"FullTable({_table.TableName}) + Filter({_residualPredicate.Format()})";

        public SeqScanOperator(RelationalTable table, CostEstimate cost, PredicateNode residualPredicate = null)
            : base($"SeqScan:{table.TableName}", table.Schema, cost)
        {
            _table = table;
            _residualPredicate = residualPredicate;
        }

        public override IEnumerable<RowTuple> Execute()
        {
            RowsProduced = 0;
            RowsScanned = 0;

            foreach (RowTuple row in _table)
            {
                RowsScanned++;
                if (_residualPredicate == null || _residualPredicate.Evaluate(row))
                {
                    RowsProduced++;
                    yield return row;
                }
            }
        }
    }

    public sealed class IndexScanOperator : PhysicalOperator
    {
        private readonly RelationalTable _table;
        private readonly IRelationalIndex _index;
        private readonly SqlValue? _exactKey;
        private readonly SqlValue? _rangeMin;
        private readonly SqlValue? _rangeMax;
        private readonly PredicateNode _residualPredicate;

        public override string OperatorKind => $"IndexScan({_index.Kind})";
        public override string AccessPath => _exactKey.HasValue
            ? $"Index({_index.IndexName}: {_index.ColumnName} = {_exactKey.Value})"
            : $"Index({_index.IndexName}: {_index.ColumnName} IN [{_rangeMin}..{_rangeMax}])";

        public IRelationalIndex Index => _index;

        public IndexScanOperator(
            RelationalTable table,
            IRelationalIndex index,
            CostEstimate cost,
            SqlValue? exactKey,
            SqlValue? rangeMin,
            SqlValue? rangeMax,
            PredicateNode residualPredicate)
            : base($"IndexScan:{table.TableName}.{index.IndexName}", table.Schema, cost)
        {
            _table = table;
            _index = index;
            _exactKey = exactKey;
            _rangeMin = rangeMin;
            _rangeMax = rangeMax;
            _residualPredicate = residualPredicate;
        }

        public override IEnumerable<RowTuple> Execute()
        {
            RowsProduced = 0;
            RowsScanned = 0;

            IEnumerable<int> rowIds = _exactKey.HasValue
                ? _index.LookupEquals(_exactKey.Value)
                : _index.LookupRange(_rangeMin, _rangeMax);

            HashSet<int> deduplicated = new HashSet<int>();
            foreach (int rowId in rowIds)
            {
                if (!deduplicated.Add(rowId)) continue;
                RowsScanned++;
                RowTuple row = _table[rowId];
                if (_residualPredicate == null || _residualPredicate.Evaluate(row))
                {
                    RowsProduced++;
                    yield return row;
                }
            }
        }
    }

    public sealed class FilterOperator : PhysicalOperator
    {
        private readonly PhysicalOperator _child;
        private readonly PredicateNode _predicate;

        public override string OperatorKind => "Filter";
        public override string AccessPath => _predicate.Format();

        public FilterOperator(PhysicalOperator child, PredicateNode predicate, CostEstimate cost)
            : base("Filter", child.OutputSchema, cost, child)
        {
            _child = child;
            _predicate = predicate;
        }

        public override IEnumerable<RowTuple> Execute()
        {
            RowsProduced = 0;
            RowsScanned = 0;

            foreach (RowTuple row in _child.Execute())
            {
                RowsScanned++;
                if (_predicate.Evaluate(row))
                {
                    RowsProduced++;
                    yield return row;
                }
            }
        }
    }

    public sealed class ProjectOperator : PhysicalOperator
    {
        private readonly PhysicalOperator _child;
        private readonly IReadOnlyList<string> _columns;

        public override string OperatorKind => "Project";
        public override string AccessPath => string.Join(", ", _columns);

        public ProjectOperator(PhysicalOperator child, TableSchema projectedSchema, IReadOnlyList<string> columns, CostEstimate cost)
            : base("Project", projectedSchema, cost, child)
        {
            _child = child;
            _columns = columns;
        }

        public override IEnumerable<RowTuple> Execute()
        {
            RowsProduced = 0;
            RowsScanned = 0;

            foreach (RowTuple row in _child.Execute())
            {
                RowsScanned++;
                RowsProduced++;
                yield return row.Project(OutputSchema, _columns);
            }
        }
    }

    public sealed class HashJoinOperator : PhysicalOperator
    {
        private readonly PhysicalOperator _left;
        private readonly PhysicalOperator _right;
        private readonly string _leftKey;
        private readonly string _rightKey;

        public override string OperatorKind => "HashJoin";
        public override string AccessPath => $"{_leftKey} = {_rightKey}";

        public HashJoinOperator(
            PhysicalOperator left,
            PhysicalOperator right,
            string leftKey,
            string rightKey,
            TableSchema joinedSchema,
            CostEstimate cost)
            : base("HashJoin", joinedSchema, cost, left, right)
        {
            _left = left;
            _right = right;
            _leftKey = leftKey;
            _rightKey = rightKey;
        }

        public override IEnumerable<RowTuple> Execute()
        {
            RowsProduced = 0;
            RowsScanned = 0;

            Dictionary<SqlValue, List<RowTuple>> buildTable = new Dictionary<SqlValue, List<RowTuple>>();
            foreach (RowTuple leftRow in _left.Execute())
            {
                RowsScanned++;
                SqlValue key = leftRow[_leftKey];
                if (key.IsNull) continue;
                if (!buildTable.TryGetValue(key, out List<RowTuple> bucket))
                {
                    bucket = new List<RowTuple>(2);
                    buildTable[key] = bucket;
                }
                bucket.Add(leftRow);
            }

            foreach (RowTuple rightRow in _right.Execute())
            {
                RowsScanned++;
                SqlValue key = rightRow[_rightKey];
                if (key.IsNull || !buildTable.TryGetValue(key, out List<RowTuple> matches)) continue;

                foreach (RowTuple leftMatch in matches)
                {
                    RowsProduced++;
                    yield return RowTuple.Combine(leftMatch, rightRow, OutputSchema);
                }
            }
        }
    }

    public sealed class NestedLoopJoinOperator : PhysicalOperator
    {
        private readonly PhysicalOperator _left;
        private readonly PhysicalOperator _right;
        private readonly string _leftKey;
        private readonly string _rightKey;

        public override string OperatorKind => "NestedLoopJoin";
        public override string AccessPath => $"{_leftKey} = {_rightKey}";

        public NestedLoopJoinOperator(
            PhysicalOperator left,
            PhysicalOperator right,
            string leftKey,
            string rightKey,
            TableSchema joinedSchema,
            CostEstimate cost)
            : base("NestedLoopJoin", joinedSchema, cost, left, right)
        {
            _left = left;
            _right = right;
            _leftKey = leftKey;
            _rightKey = rightKey;
        }

        public override IEnumerable<RowTuple> Execute()
        {
            RowsProduced = 0;
            RowsScanned = 0;

            List<RowTuple> innerMaterialized = _right.Execute().ToList();
            foreach (RowTuple leftRow in _left.Execute())
            {
                RowsScanned++;
                SqlValue lk = leftRow[_leftKey];
                if (lk.IsNull) continue;

                foreach (RowTuple rightRow in innerMaterialized)
                {
                    RowsScanned++;
                    SqlValue rk = rightRow[_rightKey];
                    if (!rk.IsNull && lk == rk)
                    {
                        RowsProduced++;
                        yield return RowTuple.Combine(leftRow, rightRow, OutputSchema);
                    }
                }
            }
        }
    }

    public sealed class HashAggregateOperator : PhysicalOperator
    {
        private readonly PhysicalOperator _child;
        private readonly string _groupByColumn;
        private readonly AggregateKind _function;
        private readonly string _aggregateColumn;

        public override string OperatorKind => "HashAggregate";
        public override string AccessPath => $"GROUP BY {_groupByColumn}, {_function}({_aggregateColumn})";

        public HashAggregateOperator(
            PhysicalOperator child,
            string groupByColumn,
            AggregateKind function,
            string aggregateColumn,
            TableSchema outputSchema,
            CostEstimate cost)
            : base("HashAggregate", outputSchema, cost, child)
        {
            _child = child;
            _groupByColumn = groupByColumn;
            _function = function;
            _aggregateColumn = aggregateColumn;
        }

        public override IEnumerable<RowTuple> Execute()
        {
            RowsProduced = 0;
            RowsScanned = 0;

            Dictionary<SqlValue, List<SqlValue>> groups = new Dictionary<SqlValue, List<SqlValue>>();
            foreach (RowTuple row in _child.Execute())
            {
                RowsScanned++;
                SqlValue groupKey = row[_groupByColumn];
                if (!groups.TryGetValue(groupKey, out List<SqlValue> list))
                {
                    list = new List<SqlValue>();
                    groups[groupKey] = list;
                }
                list.Add(row[_aggregateColumn]);
            }

            SqlColumnType aggOutType = OutputSchema.Columns[1].Type;
            foreach ((SqlValue groupKey, List<SqlValue> vals) in groups)
            {
                List<SqlValue> nonNull = vals.Where(v => !v.IsNull).ToList();
                SqlValue computed = _function switch
                {
                    AggregateKind.Count => SqlValue.FromInt64(vals.Count),
                    AggregateKind.Sum when aggOutType == SqlColumnType.Int64 =>
                        SqlValue.FromInt64(nonNull.Sum(v => v.AsInt64())),
                    AggregateKind.Sum =>
                        SqlValue.FromDecimal(nonNull.Sum(v => v.AsDecimal())),
                    AggregateKind.Avg =>
                        nonNull.Count == 0
                            ? SqlValue.Null(SqlColumnType.Decimal)
                            : SqlValue.FromDecimal(nonNull.Average(v => v.AsDecimal())),
                    AggregateKind.Min =>
                        nonNull.Count == 0 ? SqlValue.Null(aggOutType) : nonNull.Min(),
                    AggregateKind.Max =>
                        nonNull.Count == 0 ? SqlValue.Null(aggOutType) : nonNull.Max(),
                    _ => throw new QueryEngineException(QueryErrorCode.ExecutionFailure, $"Unsupported aggregate {_function}.")
                };

                RowsProduced++;
                yield return new RowTuple(OutputSchema, groupKey, computed);
            }
        }
    }

    public sealed class TopNSortOperator : PhysicalOperator
    {
        private readonly PhysicalOperator _child;
        private readonly string _sortColumn;
        private readonly bool _descending;
        private readonly int? _limit;

        public override string OperatorKind => _limit.HasValue ? $"TopNSort({_limit.Value})" : "Sort";
        public override string AccessPath => $"{_sortColumn} {(_descending ? "DESC" : "ASC")}";

        public TopNSortOperator(
            PhysicalOperator child,
            string sortColumn,
            bool descending,
            int? limit,
            CostEstimate cost)
            : base("TopNSort", child.OutputSchema, cost, child)
        {
            _child = child;
            _sortColumn = sortColumn;
            _descending = descending;
            _limit = limit;
        }

        public override IEnumerable<RowTuple> Execute()
        {
            RowsProduced = 0;
            RowsScanned = 0;

            List<RowTuple> buffer = new List<RowTuple>();
            foreach (RowTuple row in _child.Execute())
            {
                RowsScanned++;
                buffer.Add(row);
            }

            buffer.Sort((a, b) =>
            {
                int cmp = a[_sortColumn].CompareTo(b[_sortColumn]);
                return _descending ? -cmp : cmp;
            });

            int takeCount = _limit.HasValue ? Math.Min(_limit.Value, buffer.Count) : buffer.Count;
            for (int i = 0; i < takeCount; i++)
            {
                RowsProduced++;
                yield return buffer[i];
            }
        }
    }

    #endregion

    #region Cost-Based Query Planner & Relational Query Engine

    /// <summary>
    /// Compiles logical algebra trees into cost-optimized Volcano physical operator pipelines
    /// using predicate pushdown and B+Tree/Hash index selection.
    /// </summary>
    public sealed class CostBasedQueryPlanner
    {
        private readonly ICostModel _costModel;

        public CostBasedQueryPlanner(ICostModel costModel = null)
        {
            _costModel = costModel ?? new DefaultRelationalCostModel();
        }

        /// <summary>
        /// Applies rule-based predicate pushdown before physical operator selection.
        /// </summary>
        public LogicalPlanNode OptimizeLogicalPlan(LogicalPlanNode node, IReadOnlyDictionary<string, RelationalTable> catalog)
        {
            return node switch
            {
                LogicalScanNode scan => scan,
                LogicalFilterNode filter => PushFilterDown(
                    OptimizeLogicalPlan(filter.Child, catalog),
                    filter.Predicate,
                    catalog),
                LogicalProjectNode proj => new LogicalProjectNode(
                    OptimizeLogicalPlan(proj.Child, catalog),
                    proj.Columns.ToArray()),
                LogicalJoinNode join => new LogicalJoinNode(
                    OptimizeLogicalPlan(join.Left, catalog),
                    OptimizeLogicalPlan(join.Right, catalog),
                    join.LeftKeyColumn,
                    join.RightKeyColumn,
                    join.Strategy),
                LogicalAggregateNode agg => new LogicalAggregateNode(
                    OptimizeLogicalPlan(agg.Child, catalog),
                    agg.GroupByColumn,
                    agg.Function,
                    agg.AggregateColumn,
                    agg.OutputColumn),
                LogicalSortNode sort => new LogicalSortNode(
                    OptimizeLogicalPlan(sort.Child, catalog),
                    sort.SortColumn,
                    sort.Descending,
                    sort.Limit),
                _ => throw new QueryEngineException(QueryErrorCode.InvalidPlan, $"Unsupported logical node {node?.GetType().Name}.")
            };
        }

        private LogicalPlanNode PushFilterDown(
            LogicalPlanNode child,
            PredicateNode predicate,
            IReadOnlyDictionary<string, RelationalTable> catalog)
        {
            if (child is LogicalScanNode scan)
            {
                PredicateNode merged = scan.PushedPredicate == null
                    ? predicate
                    : scan.PushedPredicate & predicate;
                return new LogicalScanNode(scan.TableName, merged);
            }

            if (child is LogicalJoinNode join)
            {
                HashSet<string> leftCols = InferOutputColumns(join.Left, catalog);
                HashSet<string> rightCols = InferOutputColumns(join.Right, catalog);

                LogicalPlanNode nextLeft = join.Left;
                LogicalPlanNode nextRight = join.Right;
                PredicateNode remaining = null;

                foreach (PredicateNode conjunct in predicate.SplitConjuncts())
                {
                    bool fitsLeft = conjunct.ReferencedColumns.IsSubsetOf(leftCols);
                    bool fitsRight = conjunct.ReferencedColumns.IsSubsetOf(rightCols);

                    if (fitsLeft && !fitsRight)
                    {
                        nextLeft = PushFilterDown(nextLeft, conjunct, catalog);
                    }
                    else if (fitsRight && !fitsLeft)
                    {
                        nextRight = PushFilterDown(nextRight, conjunct, catalog);
                    }
                    else
                    {
                        remaining = remaining == null ? conjunct : remaining & conjunct;
                    }
                }

                LogicalJoinNode updatedJoin = new LogicalJoinNode(
                    nextLeft,
                    nextRight,
                    join.LeftKeyColumn,
                    join.RightKeyColumn,
                    join.Strategy);

                return remaining == null ? updatedJoin : new LogicalFilterNode(updatedJoin, remaining);
            }

            if (child is LogicalProjectNode proj)
            {
                return new LogicalProjectNode(
                    PushFilterDown(proj.Child, predicate, catalog),
                    proj.Columns.ToArray());
            }

            return new LogicalFilterNode(child, predicate);
        }

        private HashSet<string> InferOutputColumns(LogicalPlanNode node, IReadOnlyDictionary<string, RelationalTable> catalog)
        {
            switch (node)
            {
                case LogicalScanNode scan:
                    if (!catalog.TryGetValue(scan.TableName, out RelationalTable table))
                    {
                        throw new QueryEngineException(QueryErrorCode.TableNotFound, $"Table '{scan.TableName}' not found.");
                    }
                    return new HashSet<string>(table.Schema.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

                case LogicalFilterNode filter:
                    return InferOutputColumns(filter.Child, catalog);

                case LogicalSortNode sort:
                    return InferOutputColumns(sort.Child, catalog);

                case LogicalProjectNode proj:
                    return new HashSet<string>(proj.Columns, StringComparer.OrdinalIgnoreCase);

                case LogicalAggregateNode agg:
                    return new HashSet<string>(StringComparer.OrdinalIgnoreCase) { agg.GroupByColumn, agg.OutputColumn };

                case LogicalJoinNode join:
                    HashSet<string> cols = InferOutputColumns(join.Left, catalog);
                    cols.UnionWith(InferOutputColumns(join.Right, catalog));
                    return cols;

                default:
                    return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// Translates an optimized logical plan into the lowest-cost physical operator tree.
        /// </summary>
        public PhysicalOperator BuildPhysicalPlan(
            LogicalPlanNode logicalRoot,
            IReadOnlyDictionary<string, RelationalTable> catalog)
        {
            LogicalPlanNode optimized = OptimizeLogicalPlan(logicalRoot, catalog);
            return CompileNode(optimized, catalog);
        }

        private PhysicalOperator CompileNode(
            LogicalPlanNode node,
            IReadOnlyDictionary<string, RelationalTable> catalog)
        {
            switch (node)
            {
                case LogicalScanNode scan:
                    return SelectBestScan(scan, catalog);

                case LogicalFilterNode filter:
                {
                    PhysicalOperator child = CompileNode(filter.Child, catalog);
                    foreach (string col in filter.Predicate.ReferencedColumns)
                    {
                        child.OutputSchema.GetOrdinal(col);
                    }
                    CostEstimate cost = child.EstimatedCost.WithEstimatedRows(
                        Math.Max(1, (long)(child.EstimatedCost.EstimatedRows * 0.4)));
                    return new FilterOperator(child, filter.Predicate, cost);
                }

                case LogicalProjectNode proj:
                {
                    PhysicalOperator child = CompileNode(proj.Child, catalog);
                    TableSchema outSchema = child.OutputSchema.Project($"{child.OutputSchema.SchemaName}_proj", proj.Columns);
                    return new ProjectOperator(child, outSchema, proj.Columns, child.EstimatedCost);
                }

                case LogicalJoinNode join:
                {
                    PhysicalOperator left = CompileNode(join.Left, catalog);
                    PhysicalOperator right = CompileNode(join.Right, catalog);
                    left.OutputSchema.GetOrdinal(join.LeftKeyColumn);
                    right.OutputSchema.GetOrdinal(join.RightKeyColumn);

                    TableSchema joinedSchema = TableSchema.CombineForJoin(
                        left.OutputSchema,
                        right.OutputSchema,
                        $"{left.OutputSchema.SchemaName}_x_{right.OutputSchema.SchemaName}");

                    long estOut = Math.Max(1, Math.Min(left.EstimatedCost.EstimatedRows, right.EstimatedCost.EstimatedRows));
                    CostEstimate hashCost = _costModel.EstimateHashJoin(left.EstimatedCost, right.EstimatedCost, estOut);
                    CostEstimate nlCost = _costModel.EstimateNestedLoopJoin(left.EstimatedCost, right.EstimatedCost, estOut);

                    bool useHash = join.Strategy switch
                    {
                        JoinStrategy.HashJoin => true,
                        JoinStrategy.NestedLoopJoin => false,
                        _ => hashCost <= nlCost
                    };

                    return useHash
                        ? new HashJoinOperator(left, right, join.LeftKeyColumn, join.RightKeyColumn, joinedSchema, hashCost)
                        : new NestedLoopJoinOperator(left, right, join.LeftKeyColumn, join.RightKeyColumn, joinedSchema, nlCost);
                }

                case LogicalAggregateNode agg:
                {
                    PhysicalOperator child = CompileNode(agg.Child, catalog);
                    ColumnDefinition groupCol = child.OutputSchema[agg.GroupByColumn];
                    ColumnDefinition aggInputCol = child.OutputSchema[agg.AggregateColumn];

                    SqlColumnType outType = agg.Function switch
                    {
                        AggregateKind.Count => SqlColumnType.Int64,
                        AggregateKind.Avg => SqlColumnType.Decimal,
                        _ => aggInputCol.Type
                    };

                    TableSchema outSchema = new TableSchema(
                        $"{child.OutputSchema.SchemaName}_agg",
                        new[]
                        {
                            new ColumnDefinition(groupCol.Name, groupCol.Type, groupCol.Nullable),
                            new ColumnDefinition(agg.OutputColumn, outType, Nullable: true)
                        });

                    long estGroups = Math.Max(1, child.EstimatedCost.EstimatedRows / 4);
                    CostEstimate cost = _costModel.EstimateAggregate(child.EstimatedCost, estGroups);
                    return new HashAggregateOperator(child, agg.GroupByColumn, agg.Function, agg.AggregateColumn, outSchema, cost);
                }

                case LogicalSortNode sort:
                {
                    PhysicalOperator child = CompileNode(sort.Child, catalog);
                    child.OutputSchema.GetOrdinal(sort.SortColumn);
                    CostEstimate cost = _costModel.EstimateSort(child.EstimatedCost, child.EstimatedCost.EstimatedRows, sort.Limit);
                    return new TopNSortOperator(child, sort.SortColumn, sort.Descending, sort.Limit, cost);
                }

                default:
                    throw new QueryEngineException(QueryErrorCode.InvalidPlan, $"Cannot compile logical node {node.GetType().Name}.");
            }
        }

        private PhysicalOperator SelectBestScan(
            LogicalScanNode scan,
            IReadOnlyDictionary<string, RelationalTable> catalog)
        {
            if (!catalog.TryGetValue(scan.TableName, out RelationalTable table))
            {
                throw new QueryEngineException(QueryErrorCode.TableNotFound, $"Table '{scan.TableName}' does not exist.");
            }

            if (scan.PushedPredicate != null)
            {
                foreach (string col in scan.PushedPredicate.ReferencedColumns)
                {
                    table.Schema.GetOrdinal(col);
                }
            }

            long totalRows = Math.Max(1, table.LiveRowCount);
            double seqSelectivity = scan.PushedPredicate == null ? 1.0 : 0.35;
            CostEstimate bestCost = _costModel.EstimateSeqScan(totalRows, seqSelectivity);
            PhysicalOperator bestOp = new SeqScanOperator(table, bestCost, scan.PushedPredicate);

            if (scan.PushedPredicate == null)
            {
                return bestOp;
            }

            IReadOnlyList<PredicateNode> conjuncts = scan.PushedPredicate.SplitConjuncts();
            for (int i = 0; i < conjuncts.Count; i++)
            {
                PredicateNode candidate = conjuncts[i];
                PredicateNode residual = BuildResidualExcluding(conjuncts, i);

                switch (candidate)
                {
                    case ComparisonPredicate eq when eq.Op == ComparisonOp.Equal:
                    {
                        foreach (IRelationalIndex idx in table.GetIndexesForColumn(eq.ColumnName))
                        {
                            long estMatches = table.GetEqualityFrequencyEstimate(eq.ColumnName, eq.Literal);
                            CostEstimate idxCost = _costModel.EstimateIndexScan(idx, estMatches, totalRows);
                            if (idxCost < bestCost)
                            {
                                bestCost = idxCost;
                                bestOp = new IndexScanOperator(table, idx, idxCost, eq.Literal, null, null, residual);
                            }
                        }
                        break;
                    }

                    case BetweenPredicate between:
                    {
                        foreach (IRelationalIndex idx in table.GetIndexesForColumn(between.ColumnName))
                        {
                            if (!idx.SupportsRangeScan) continue;
                            long estMatches = Math.Max(1, totalRows / 5);
                            CostEstimate idxCost = _costModel.EstimateIndexScan(idx, estMatches, totalRows);
                            if (idxCost < bestCost)
                            {
                                bestCost = idxCost;
                                bestOp = new IndexScanOperator(
                                    table, idx, idxCost, null, between.MinInclusive, between.MaxInclusive, residual);
                            }
                        }
                        break;
                    }

                    case ComparisonPredicate range when range.Op is ComparisonOp.GreaterThan or ComparisonOp.GreaterOrEqual
                                                                or ComparisonOp.LessThan or ComparisonOp.LessOrEqual:
                    {
                        foreach (IRelationalIndex idx in table.GetIndexesForColumn(range.ColumnName))
                        {
                            if (!idx.SupportsRangeScan) continue;
                            long estMatches = Math.Max(1, totalRows / 3);
                            CostEstimate idxCost = _costModel.EstimateIndexScan(idx, estMatches, totalRows);

                            SqlValue? min = range.Op is ComparisonOp.GreaterThan or ComparisonOp.GreaterOrEqual ? range.Literal : null;
                            SqlValue? max = range.Op is ComparisonOp.LessThan or ComparisonOp.LessOrEqual ? range.Literal : null;

                            // Preserve strict inequality (< or >) in residual filter because B+Tree leaf scan is inclusive
                            PredicateNode fullResidual = range.Op is ComparisonOp.GreaterThan or ComparisonOp.LessThan
                                ? (residual == null ? range : range & residual)
                                : residual;

                            if (idxCost < bestCost)
                            {
                                bestCost = idxCost;
                                bestOp = new IndexScanOperator(table, idx, idxCost, null, min, max, fullResidual);
                            }
                        }
                        break;
                    }
                }
            }

            return bestOp;
        }

        private static PredicateNode BuildResidualExcluding(IReadOnlyList<PredicateNode> conjuncts, int excludedIndex)
        {
            PredicateNode residual = null;
            for (int i = 0; i < conjuncts.Count; i++)
            {
                if (i == excludedIndex) continue;
                residual = residual == null ? conjuncts[i] : residual & conjuncts[i];
            }
            return residual;
        }
    }

    /// <summary>
    /// Top-level relational catalog, query compiler, streaming Volcano executor, and telemetry hub.
    /// </summary>
    public sealed class RelationalQueryEngine : IEnumerable<RelationalTable>, IQueryDiagnosticsProvider<QueryDiagnosticsReport>
    {
        private readonly Dictionary<string, RelationalTable> _tables =
            new Dictionary<string, RelationalTable>(StringComparer.OrdinalIgnoreCase);
        private readonly CostBasedQueryPlanner _planner;
        private readonly IQueryEventSink<QueryAuditEvent> _auditSink;
        private readonly List<OperatorExecutionStat> _recentOperatorStats = new List<OperatorExecutionStat>();

        private int _totalPlansCompiled;
        private int _totalQueriesExecuted;
        private long _totalIndexScans;
        private long _totalSeqScans;

        public event EventHandler<QueryExecutionEventArgs> IndexSelected;
        public event EventHandler<QueryExecutionEventArgs> PlanCompiled;
        public event EventHandler<QueryExecutionEventArgs> QueryExecuted;

        public RelationalQueryEngine(ICostModel costModel = null, IQueryEventSink<QueryAuditEvent> auditSink = null)
        {
            _planner = new CostBasedQueryPlanner(costModel);
            _auditSink = auditSink;
        }

        /// <summary>
        /// Custom indexer resolving a table by name.
        /// </summary>
        public RelationalTable this[string tableName]
        {
            get
            {
                if (string.IsNullOrWhiteSpace(tableName) || !_tables.TryGetValue(tableName, out RelationalTable table))
                {
                    throw new QueryEngineException(QueryErrorCode.TableNotFound, $"Table '{tableName}' not found.");
                }
                return table;
            }
        }

        /// <summary>
        /// Custom two-argument indexer resolving a row directly by table name and rowId.
        /// </summary>
        public RowTuple this[string tableName, int rowId] => this[tableName][rowId];

        public RelationalTable CreateTable(TableSchema schema)
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            if (_tables.ContainsKey(schema.SchemaName))
            {
                throw new QueryEngineException(QueryErrorCode.DuplicateTable, $"Table '{schema.SchemaName}' already exists.");
            }
            RelationalTable table = new RelationalTable(schema);
            _tables[schema.SchemaName] = table;
            return table;
        }

        public int InsertRow(string tableName, params SqlValue[] values) => this[tableName].InsertRow(values);
        public bool DeleteRow(string tableName, int rowId) => this[tableName].DeleteRow(rowId);

        public IRelationalIndex CreateIndex(
            string tableName,
            string indexName,
            string columnName,
            RelationalIndexKind kind,
            int btreeOrder = 4) =>
            this[tableName].CreateIndex(indexName, columnName, kind, btreeOrder);

        public PhysicalOperator Compile(LogicalPlanNode plan, string queryLabel = "ad-hoc", DateTime? utcNow = null)
        {
            DateTime now = utcNow ?? DateTime.UtcNow;
            PhysicalOperator root = _planner.BuildPhysicalPlan(plan, _tables);
            _totalPlansCompiled++;

            foreach (PhysicalOperator op in root.WalkPreOrder())
            {
                if (op is IndexScanOperator idxOp)
                {
                    IndexSelected?.Invoke(this, new QueryExecutionEventArgs(
                        now,
                        idxOp.Index.IndexName,
                        $"Selected {idxOp.Index.Kind} index on {idxOp.Index.TableName}.{idxOp.Index.ColumnName}",
                        idxOp.EstimatedCost));

                    _auditSink?.RecordEvent(new IndexLookupAuditEvent(
                        now,
                        idxOp.Index.TableName,
                        idxOp.Index.IndexName,
                        idxOp.Index.Kind,
                        idxOp.AccessPath));
                }
            }

            PlanCompiled?.Invoke(this, new QueryExecutionEventArgs(
                now,
                queryLabel,
                $"Compiled {root.OperatorKind} plan",
                root.EstimatedCost));

            _auditSink?.RecordEvent(new PlanCompiledAuditEvent(
                now,
                queryLabel,
                root.EstimatedCost,
                $"Root={root.OperatorKind}, EstRows={root.EstimatedCost.EstimatedRows}"));

            return root;
        }

        public IReadOnlyList<ExplainPlanStep> Explain(LogicalPlanNode plan)
        {
            PhysicalOperator root = _planner.BuildPhysicalPlan(plan, _tables);
            List<ExplainPlanStep> steps = new List<ExplainPlanStep>();
            CollectExplain(root, 0, steps);
            return steps;
        }

        private static void CollectExplain(PhysicalOperator op, int depth, List<ExplainPlanStep> steps)
        {
            steps.Add(new ExplainPlanStep(depth, op.OperatorKind, op.OperatorName, op.AccessPath, op.EstimatedCost));
            foreach (PhysicalOperator child in op.Children)
            {
                CollectExplain(child, depth + 1, steps);
            }
        }

        /// <summary>
        /// Executes a compiled physical plan lazily via <c>yield return</c> and records telemetry
        /// once the stream completes.
        /// </summary>
        public IEnumerable<RowTuple> ExecuteStreaming(
            LogicalPlanNode plan,
            string queryLabel = "ad-hoc",
            DateTime? utcNow = null)
        {
            DateTime now = utcNow ?? DateTime.UtcNow;
            PhysicalOperator root = Compile(plan, queryLabel, now);

            foreach (RowTuple tuple in root.Execute())
            {
                yield return tuple;
            }

            _totalQueriesExecuted++;
            foreach (PhysicalOperator op in root.WalkPreOrder())
            {
                if (op is IndexScanOperator) _totalIndexScans++;
                else if (op is SeqScanOperator) _totalSeqScans++;

                _recentOperatorStats.Add(new OperatorExecutionStat(
                    op.OperatorName,
                    op.OperatorKind,
                    op.EstimatedCost.EstimatedRows,
                    op.RowsProduced,
                    op.RowsScanned,
                    op.EstimatedCost.TotalCost));

                _auditSink?.RecordEvent(new OperatorExecutedAuditEvent(
                    now,
                    op.OperatorName,
                    op.RowsProduced,
                    op.RowsScanned,
                    op.AccessPath));
            }

            QueryExecuted?.Invoke(this, new QueryExecutionEventArgs(
                now,
                queryLabel,
                $"Executed {root.OperatorKind} yielding {root.RowsProduced} rows",
                root.EstimatedCost));
        }

        public IReadOnlyList<RowTuple> Execute(LogicalPlanNode plan, string queryLabel = "ad-hoc", DateTime? utcNow = null) =>
            ExecuteStreaming(plan, queryLabel, utcNow).ToList();

        public QueryDiagnosticsReport BuildDiagnosticsReport(DateTime utcNow)
        {
            long totalRows = _tables.Values.Sum(t => (long)t.LiveRowCount);
            int totalIndexes = _tables.Values.Sum(t => t.Indexes.Count);
            long totalScans = _totalIndexScans + _totalSeqScans;
            double indexHitRatio = totalScans == 0 ? 1.0 : (double)_totalIndexScans / totalScans;

            string health = (_tables.Count, _totalQueriesExecuted, indexHitRatio) switch
            {
                (0, _, _) => "Idle-EmptyCatalog",
                (_, 0, _) => "Idle-NoQueriesExecuted",
                (_, > 0, >= 0.50) => "Healthy-IndexAccelerated",
                _ => "Degraded-SeqScanHeavy"
            };

            List<TableStatisticsSnapshot> tableSnaps = _tables.Values
                .OrderBy(t => t.TableName, StringComparer.OrdinalIgnoreCase)
                .Select(t => t.BuildSnapshot())
                .ToList();

            return new QueryDiagnosticsReport(
                utcNow,
                _tables.Count,
                totalRows,
                totalIndexes,
                _totalPlansCompiled,
                _totalQueriesExecuted,
                _totalIndexScans,
                _totalSeqScans,
                indexHitRatio,
                health,
                tableSnaps,
                _recentOperatorStats.TakeLast(12).ToList());
        }

        public IEnumerator<RelationalTable> GetEnumerator() => _tables.Values.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// In-memory audit sink used to verify contravariant <see cref="IQueryEventSink{in TEvent}"/> behavior.
    /// </summary>
    public sealed class InMemoryQueryAuditSink : IQueryEventSink<QueryAuditEvent>
    {
        private readonly List<QueryAuditEvent> _events = new List<QueryAuditEvent>();
        public IReadOnlyList<QueryAuditEvent> Events => _events;

        public void RecordEvent(QueryAuditEvent auditEvent)
        {
            if (auditEvent != null)
            {
                _events.Add(auditEvent);
            }
        }
    }

    #endregion

    #region Solution & End-to-End Verification Runner

    public static class Day20261227Solution
    {
        public static void Run()
        {
            Console.WriteLine("==========================================================================");
            Console.WriteLine("  Daily C# Practice - 2026-12-27: Relational Query Planner & B+Tree Engine");
            Console.WriteLine("==========================================================================");

            DateTime baseUtc = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

            // 1. Value Objects, Operator Overloading & B+Tree Structural Invariants
            Console.WriteLine("\n--- 1. Value Objects, Predicate Operators & B+Tree Invariants ---");
            SqlValue v10 = SqlValue.FromInt64(10);
            SqlValue v10Dec = SqlValue.FromDecimal(10.00m);
            SqlValue v25 = SqlValue.FromInt64(25);
            Assert(v10 == v10Dec && v10 < v25 && v25 >= v10Dec, "SqlValue comparison/equality operators failed.");

            CostEstimate c1 = new CostEstimate(4.0, 2.0, 10);
            CostEstimate c2 = new CostEstimate(2.0, 1.0, 5);
            CostEstimate combinedCost = c1 + c2;
            Assert(Math.Abs(combinedCost.TotalCost - (6.0 + 3.0 * 2.5)) < 1e-9 && combinedCost.EstimatedRows == 5,
                "CostEstimate '+' operator failed.");
            Assert(c2 < c1 && (c2 * 3.0) > c1, "CostEstimate ordering/'*' operators failed.");

            // Stress-test B+Tree splits & linked leaf range scan across 60 keys
            var btree = new BPlusTreeIndex("ix_test_id", "test", "id", order: 4);
            for (int k = 60; k >= 1; k--)
            {
                btree.Insert(SqlValue.FromInt64(k), k * 10);
            }
            Assert(btree.EntryCount == 60 && btree.Height >= 3 && btree.VerifyInvariants(),
                "B+Tree split invariants failed.");
            List<int> rangeHits = btree.LookupRange(SqlValue.FromInt64(18), SqlValue.FromInt64(24)).ToList();
            Assert(rangeHits.Count == 7 && rangeHits[0] == 180 && rangeHits[^1] == 240,
                "B+Tree linked leaf range scan returned unexpected results.");

            // Stress-test HashBucketIndex rehashing
            var hashIdx = new HashBucketIndex("ix_test_hash", "test", "code", initialCapacity: 16);
            for (int i = 0; i < 40; i++)
            {
                hashIdx.Insert(SqlValue.FromText($"K-{i:D3}"), i + 1);
            }
            Assert(hashIdx.BucketCount >= 64 && hashIdx.LookupEquals(SqlValue.FromText("K-027")).Single() == 28,
                "HashBucketIndex dynamic rehashing or lookup failed.");

            // 2. Contravariant Audit Sink, Catalog Setup & Custom Indexers
            Console.WriteLine("\n--- 2. Catalog Setup, Custom Indexers & Contravariance ---");
            var auditSink = new InMemoryQueryAuditSink();
            IQueryEventSink<IndexLookupAuditEvent> contravariantSink = auditSink;
            contravariantSink.RecordEvent(new IndexLookupAuditEvent(
                baseUtc, "bootstrap", "ix_init", RelationalIndexKind.BPlusTree, "Contravariant sink verified."));
            Assert(auditSink.Events.Count == 1, "Contravariant audit sink failed.");

            var engine = new RelationalQueryEngine(auditSink: auditSink);
            int indexEvents = 0;
            int compiledEvents = 0;
            int executedEvents = 0;
            engine.IndexSelected += (_, e) =>
            {
                indexEvents++;
                Console.WriteLine($"  [Event:IndexSelected] {e.SubjectName}: {e.Details}");
            };
            engine.PlanCompiled += (_, e) =>
            {
                compiledEvents++;
                Console.WriteLine($"  [Event:PlanCompiled] {e.SubjectName}: {e.Details} ({e.Cost})");
            };
            engine.QueryExecuted += (_, e) =>
            {
                executedEvents++;
                Console.WriteLine($"  [Event:QueryExecuted] {e.SubjectName}: {e.Details}");
            };

            var customers = engine.CreateTable(new TableSchema("customers", new[]
            {
                new ColumnDefinition("customer_id", SqlColumnType.Int64, IsPrimaryKey: true),
                new ColumnDefinition("name", SqlColumnType.Text),
                new ColumnDefinition("tier", SqlColumnType.Text),
                new ColumnDefinition("region", SqlColumnType.Text)
            }));

            var orders = engine.CreateTable(new TableSchema("orders", new[]
            {
                new ColumnDefinition("order_id", SqlColumnType.Int64, IsPrimaryKey: true),
                new ColumnDefinition("cust_id", SqlColumnType.Int64),
                new ColumnDefinition("category", SqlColumnType.Text),
                new ColumnDefinition("amount", SqlColumnType.Decimal),
                new ColumnDefinition("is_paid", SqlColumnType.Boolean)
            }));

            // Populate customers
            string[] tiers = { "Free", "Pro", "Enterprise" };
            string[] regions = { "NA", "EU", "APAC" };
            for (int c = 1; c <= 30; c++)
            {
                engine.InsertRow("customers",
                    SqlValue.FromInt64(c),
                    SqlValue.FromText($"Customer-{c:D2}"),
                    SqlValue.FromText(tiers[c % tiers.Length]),
                    SqlValue.FromText(regions[c % regions.Length]));
            }

            // Populate 180 orders across customers & categories
            string[] categories = { "Compute", "Storage", "Networking", "Analytics" };
            for (int o = 1; o <= 180; o++)
            {
                int custId = ((o - 1) % 30) + 1;
                string cat = categories[o % categories.Length];
                decimal amt = 25m + (o * 7.5m % 500m);
                bool paid = o % 5 != 0;

                engine.InsertRow("orders",
                    SqlValue.FromInt64(o),
                    SqlValue.FromInt64(custId),
                    SqlValue.FromText(cat),
                    SqlValue.FromDecimal(amt),
                    SqlValue.FromBoolean(paid));
            }

            // Build secondary indexes
            engine.CreateIndex("customers", "ix_cust_tier_hash", "tier", RelationalIndexKind.HashBucket);
            engine.CreateIndex("orders", "ix_orders_amount_btree", "amount", RelationalIndexKind.BPlusTree, btreeOrder: 6);
            engine.CreateIndex("orders", "ix_orders_cust_hash", "cust_id", RelationalIndexKind.HashBucket);

            // Verify custom indexers on engine & table
            Assert(ReferenceEquals(engine["customers"], customers), "Engine table indexer failed.");
            Assert(engine["customers", 1]["name"] == SqlValue.FromText("Customer-01"), "Engine[table, rowId] indexer failed.");

            // 3. Predicate Pushdown, B+Tree Range Scan & Hash Join Execution
            Console.WriteLine("\n--- 3. Predicate Pushdown, B+Tree Range Scan & HashJoin ---");
            PredicateNode orderFilter =
                new BetweenPredicate("amount", SqlValue.FromDecimal(350m), SqlValue.FromDecimal(480m)) &
                new ComparisonPredicate("is_paid", ComparisonOp.Equal, SqlValue.FromBoolean(true)) &
                !new ComparisonPredicate("category", ComparisonOp.Equal, SqlValue.FromText("Storage"));

            PredicateNode customerFilter =
                new ComparisonPredicate("tier", ComparisonOp.Equal, SqlValue.FromText("Enterprise"));

            LogicalPlanNode joinQuery = new LogicalSortNode(
                new LogicalProjectNode(
                    new LogicalFilterNode(
                        new LogicalJoinNode(
                            new LogicalScanNode("customers"),
                            new LogicalScanNode("orders"),
                            leftKeyColumn: "customer_id",
                            rightKeyColumn: "cust_id",
                            strategy: JoinStrategy.Auto),
                        customerFilter & orderFilter),
                    "order_id", "name", "tier", "category", "amount"),
                sortColumn: "amount",
                descending: true,
                limit: 5);

            IReadOnlyList<ExplainPlanStep> explainSteps = engine.Explain(joinQuery);
            foreach (ExplainPlanStep step in explainSteps)
            {
                Console.WriteLine($"  {new string(' ', step.Depth * 2)}{step.OperatorKind,-22} | {step.AccessPath} | {step.EstimatedCost}");
            }

            // Verify predicate pushdown selected both B+Tree on orders.amount and HashBucket on customers.tier
            Assert(explainSteps.Any(s => s.OperatorKind.Contains("BPlusTree") && s.AccessPath.Contains("ix_orders_amount_btree")),
                "Planner should select B+Tree index scan for orders.amount BETWEEN predicate.");
            Assert(explainSteps.Any(s => s.OperatorKind.Contains("HashBucket") && s.AccessPath.Contains("ix_cust_tier_hash")),
                "Planner should push customer tier equality into HashBucket index scan.");
            Assert(explainSteps.Any(s => s.OperatorKind == "HashJoin"),
                "Planner should pick HashJoin for Auto join.");

            IReadOnlyList<RowTuple> topOrders = engine.Execute(joinQuery, "TopEnterpriseOrders", baseUtc.AddMinutes(1));
            Console.WriteLine($"  Returned {topOrders.Count} top enterprise orders:");
            foreach (RowTuple row in topOrders)
            {
                Console.WriteLine($"    {row}");
            }
            Assert(topOrders.Count == 5, "Top-5 sort limit should return exactly 5 rows.");
            for (int i = 0; i < topOrders.Count; i++)
            {
                Assert(topOrders[i]["tier"] == SqlValue.FromText("Enterprise"), "Tier filter mismatch.");
                Assert(topOrders[i]["category"] != SqlValue.FromText("Storage"), "NOT category filter mismatch.");
                decimal amt = topOrders[i]["amount"].AsDecimal();
                Assert(amt >= 350m && amt <= 480m, "Amount BETWEEN filter mismatch.");
                if (i > 0)
                {
                    Assert(topOrders[i - 1]["amount"] >= topOrders[i]["amount"], "Sort descending order violated.");
                }
            }

            // 4. HashAggregate Grouping & Deletion Consistency
            Console.WriteLine("\n--- 4. HashAggregate Grouping & Index Delete Consistency ---");
            // Delete one row from orders and verify indexes update cleanly
            bool deleted = engine.DeleteRow("orders", 10);
            Assert(deleted, "Expected row 10 deletion to succeed.");

            LogicalPlanNode aggPlan = new LogicalSortNode(
                new LogicalAggregateNode(
                    new LogicalFilterNode(
                        new LogicalScanNode("orders"),
                        new ComparisonPredicate("is_paid", ComparisonOp.Equal, SqlValue.FromBoolean(true))),
                    groupByColumn: "category",
                    function: AggregateKind.Sum,
                    aggregateColumn: "amount",
                    outputColumn: "total_paid"),
                sortColumn: "total_paid",
                descending: true);

            IReadOnlyList<RowTuple> categoryTotals = engine.Execute(aggPlan, "PaidRevenueByCategory", baseUtc.AddMinutes(2));
            foreach (RowTuple row in categoryTotals)
            {
                Console.WriteLine($"    {row}");
            }
            Assert(categoryTotals.Count == 4, "Expected 4 category groups.");
            Assert(categoryTotals[0]["total_paid"].AsDecimal() >= categoryTotals[^1]["total_paid"].AsDecimal(),
                "Category revenue descending sort violated.");

            // 5. Covariant Diagnostics Report & Pattern-Matched Health
            Console.WriteLine("\n--- 5. Covariant Diagnostics Report & Engine Summary ---");
            IQueryDiagnosticsProvider<object> covariantDiag = engine;
            var report = (QueryDiagnosticsReport)covariantDiag.BuildDiagnosticsReport(baseUtc.AddMinutes(5));

            Console.WriteLine(
                $"  Health={report.HealthClassification}, Tables={report.TableCount}, " +
                $"LiveRows={report.TotalLiveRows}, Indexes={report.TotalIndexCount}, " +
                $"IndexScans={report.TotalIndexScans}, SeqScans={report.TotalSeqScans}, " +
                $"HitRatio={report.IndexScanRatio:P1}");

            foreach (TableStatisticsSnapshot snap in report.Tables)
            {
                Console.WriteLine(
                    $"    {snap.TableName,-12} | Rows={snap.LiveRowCount,-4} | Indexes={snap.IndexCount} | BTreeMaxH={snap.MaxBPlusTreeHeight}");
            }

            Assert(report.HealthClassification == "Healthy-IndexAccelerated",
                $"Unexpected health classification: {report.HealthClassification}");
            Assert(report.TableCount == 2 && report.TotalLiveRows == 209 && report.TotalQueriesExecuted == 2,
                "Diagnostics totals mismatch.");
            Assert(indexEvents >= 2 && compiledEvents == 2 && executedEvents == 2,
                "Expected domain events were not raised as expected.");

            Console.WriteLine($"\n  AuditEvents={auditSink.Events.Count}, IndexSelections={indexEvents}, Compiled={compiledEvents}, Executed={executedEvents}");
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
