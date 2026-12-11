using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-12
    /// Topic: Reactive Spreadsheet &amp; Incremental Formula DAG Engine (Expression AST,
    ///        Recursive-Descent Parser, Topological Recalculation, Cycle Detection,
    ///        Operator Overloading, Polymorphic Cells, Generic Variance, Indexers,
    ///        Iterators with yield return, Pattern Matching, and LINQ Analytics)
    ///
    /// Problem Statement:
    /// Design a Reactive Spreadsheet &amp; Incremental Formula Evaluation Engine:
    /// 1. Define domain enums ('CellValueKind', 'FormulaErrorCode', 'SheetMutationKind', 'CellRoleTier'),
    ///    immutable value objects ('CellAddress' with A1 parsing and offset operators, 'CellRange' with
    ///    row-major address expansion, and 'CellValue' discriminated value struct), immutable records
    ///    ('CellEvaluationRecord', 'SheetEventRecord', 'CellDependencyStat', 'SheetHealthReport'),
    ///    'SheetMutationEventArgs', and a custom 'SpreadsheetException'.
    /// 2. Define focused interfaces demonstrating SRP, Strategy, and generic variance:
    ///    - 'ICellLookupContext': read-only cell and range lookup abstraction for AST evaluation.
    ///    - 'ICellValueFormatter': presentation strategy ('CompactDisplayFormatter', 'AuditDisplayFormatter').
    ///    - 'IFormulaFunction': extensible formula function strategy ('SUM', 'AVG', 'MIN', 'MAX',
    ///      'COUNT', 'ROUND', and short-circuiting 'IF').
    ///    - 'ISheetEventSink&lt;in TEvent&gt;': contravariant telemetry/audit sink.
    ///    - 'ISheetMetricsProvider&lt;out TReport&gt;': covariant read-only health metrics provider.
    /// 3. Build a recursive-descent 'FormulaParser' and polymorphic 'FormulaNode' AST:
    ///    - Support arithmetic ('+', '-', '*', '/', '^'), comparisons ('=', '&lt;&gt;', '&lt;', '&lt;=', '&gt;', '&gt;='),
    ///      unary negation/logical NOT ('+', '-', '!'), string/boolean/numeric literals, A1 cell
    ///      references (with optional '$' anchors), A1:B2 ranges, parentheses, and function calls.
    /// 4. Build an abstract 'SpreadsheetCell' hierarchy:
    ///    - 'ConstantCell': static literal values.
    ///    - 'ValidatedInputCell': extends 'ConstantCell' with domain boundary/predicate guards.
    ///    - 'FormulaCell' (sealed): compiled 'FormulaNode' AST with extracted dependencies.
    /// 5. Implement 'SpreadsheetEngine' implementing 'IEnumerable&lt;SpreadsheetCell&gt;',
    ///    'ISheetMetricsProvider&lt;SheetHealthReport&gt;', and 'ICellLookupContext':
    ///    - Maintain bidirectional dependency edges ('_forwardDeps' / '_reverseDeps') with pre-commit
    ///      DFS cycle detection that rejects circular references without corrupting sheet state.
    ///    - Perform incremental topological recalculation (Kahn's algorithm over the dirty subgraph)
    ///      so unrelated cells are never needlessly re-evaluated.
    ///    - Expose string ('sheet["B3"]') and coordinate ('sheet[3, 2]') indexers, 'SheetMutated'
    ///      events, 'yield return' range/downstream iterators, pattern-matched classification helpers,
    ///      and LINQ dependency/error analytics.
    /// </summary>

    #region Supporting Enums, Value Objects, Records, EventArgs & Exceptions

    /// <summary>
    /// Discriminator describing the runtime kind stored inside a <see cref="CellValue"/>.
    /// </summary>
    public enum CellValueKind
    {
        Blank,
        Number,
        Text,
        Boolean,
        Error
    }

    /// <summary>
    /// Well-known formula parsing, validation, and evaluation failure codes.
    /// </summary>
    public enum FormulaErrorCode
    {
        None,
        CircularReference,
        InvalidReference,
        DivisionByZero,
        TypeMismatch,
        SyntaxError,
        ValidationFailed,
        EvaluationFailure
    }

    /// <summary>
    /// Lifecycle mutation category recorded in spreadsheet audit events.
    /// </summary>
    public enum SheetMutationKind
    {
        CellUpdated,
        CellCleared,
        Recalculated,
        CycleRejected
    }

    /// <summary>
    /// Structural role classification assigned to a spreadsheet cell.
    /// </summary>
    public enum CellRoleTier
    {
        Empty,
        StaticInput,
        ConstrainedInput,
        DerivedFormula,
        Faulted
    }

    /// <summary>
    /// Immutable 1-based worksheet coordinate supporting A1 notation parsing and offset arithmetic.
    /// </summary>
    public readonly record struct CellAddress : IComparable<CellAddress>
    {
        public const int MaxRow = 1_048_576;
        public const int MaxColumn = 16_384; // Excel XFD limit

        public int Row { get; }
        public int Column { get; }

        public CellAddress(int row, int column)
        {
            if (row < 1 || row > MaxRow)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(row),
                    $"Row must be between 1 and {MaxRow}.");
            }

            if (column < 1 || column > MaxColumn)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(column),
                    $"Column must be between 1 and {MaxColumn}.");
            }

            Row = row;
            Column = column;
        }

        /// <summary>
        /// Converts the 1-based column index into alphabetic A1 column letters (e.g., 1 -&gt; "A", 27 -&gt; "AA").
        /// </summary>
        public string ColumnName
        {
            get
            {
                int current = Column;
                Span<char> buffer = stackalloc char[4];
                int index = buffer.Length;

                while (current > 0)
                {
                    current--;
                    buffer[--index] = (char)('A' + (current % 26));
                    current /= 26;
                }

                return new string(buffer[index..]);
            }
        }

        /// <summary>
        /// Parses an A1-style reference such as "B12" or "$AA$4".
        /// </summary>
        public static CellAddress Parse(string reference)
        {
            if (!TryParse(reference, out CellAddress parsed))
            {
                throw new SpreadsheetException(
                    FormulaErrorCode.InvalidReference,
                    null,
                    $"Invalid cell reference '{reference}'. Expected A1 format such as 'B3'.");
            }

            return parsed;
        }

        /// <summary>
        /// Attempts to parse an A1-style cell reference without throwing on invalid input.
        /// </summary>
        public static bool TryParse(string reference, out CellAddress address)
        {
            address = default;
            if (string.IsNullOrWhiteSpace(reference))
            {
                return false;
            }

            string cleaned = reference.Trim().Replace("$", string.Empty, StringComparison.Ordinal);
            int splitIndex = 0;
            while (splitIndex < cleaned.Length && char.IsLetter(cleaned[splitIndex]))
            {
                splitIndex++;
            }

            if (splitIndex == 0 || splitIndex == cleaned.Length)
            {
                return false;
            }

            string colPart = cleaned[..splitIndex];
            string rowPart = cleaned[splitIndex..];

            int column = 0;
            foreach (char ch in colPart)
            {
                char upper = char.ToUpperInvariant(ch);
                if (upper < 'A' || upper > 'Z')
                {
                    return false;
                }

                column = (column * 26) + (upper - 'A' + 1);
                if (column > MaxColumn)
                {
                    return false;
                }
            }

            if (!int.TryParse(rowPart, NumberStyles.None, CultureInfo.InvariantCulture, out int row) ||
                row < 1 || row > MaxRow)
            {
                return false;
            }

            address = new CellAddress(row, column);
            return true;
        }

        public CellAddress Offset(int rowDelta, int columnDelta) =>
            new(Row + rowDelta, Column + columnDelta);

        public static CellAddress operator +(CellAddress origin, (int RowDelta, int ColumnDelta) delta) =>
            origin.Offset(delta.RowDelta, delta.ColumnDelta);

        public static CellAddress operator -(CellAddress origin, (int RowDelta, int ColumnDelta) delta) =>
            origin.Offset(-delta.RowDelta, -delta.ColumnDelta);

        public int CompareTo(CellAddress other)
        {
            int rowCmp = Row.CompareTo(other.Row);
            return rowCmp != 0 ? rowCmp : Column.CompareTo(other.Column);
        }

        public static bool operator <(CellAddress left, CellAddress right) => left.CompareTo(right) < 0;
        public static bool operator >(CellAddress left, CellAddress right) => left.CompareTo(right) > 0;
        public static bool operator <=(CellAddress left, CellAddress right) => left.CompareTo(right) <= 0;
        public static bool operator >=(CellAddress left, CellAddress right) => left.CompareTo(right) >= 0;

        public override string ToString() => $"{ColumnName}{Row}";
    }

    /// <summary>
    /// Normalized rectangular cell range (Start &lt;= End along both axes).
    /// </summary>
    public readonly record struct CellRange
    {
        public CellAddress Start { get; }
        public CellAddress End { get; }

        public CellRange(CellAddress first, CellAddress second)
        {
            Start = new CellAddress(Math.Min(first.Row, second.Row), Math.Min(first.Column, second.Column));
            End = new CellAddress(Math.Max(first.Row, second.Row), Math.Max(first.Column, second.Column));
        }

        public int RowCount => End.Row - Start.Row + 1;
        public int ColumnCount => End.Column - Start.Column + 1;
        public long CellCount => (long)RowCount * ColumnCount;

        public bool Contains(CellAddress address) =>
            address.Row >= Start.Row && address.Row <= End.Row &&
            address.Column >= Start.Column && address.Column <= End.Column;

        /// <summary>
        /// Expands every address inside the rectangular range in row-major order.
        /// </summary>
        public IEnumerable<CellAddress> ExpandAddresses()
        {
            for (int r = Start.Row; r <= End.Row; r++)
            {
                for (int c = Start.Column; c <= End.Column; c++)
                {
                    yield return new CellAddress(r, c);
                }
            }
        }

        public static CellRange Parse(string rangeText)
        {
            if (!TryParse(rangeText, out CellRange parsed))
            {
                throw new SpreadsheetException(
                    FormulaErrorCode.InvalidReference,
                    null,
                    $"Invalid range reference '{rangeText}'. Expected format like 'A1:C4'.");
            }

            return parsed;
        }

        public static bool TryParse(string rangeText, out CellRange range)
        {
            range = default;
            if (string.IsNullOrWhiteSpace(rangeText))
            {
                return false;
            }

            string[] parts = rangeText.Split(':');
            if (parts.Length != 2)
            {
                return false;
            }

            if (!CellAddress.TryParse(parts[0], out CellAddress start) ||
                !CellAddress.TryParse(parts[1], out CellAddress end))
            {
                return false;
            }

            range = new CellRange(start, end);
            return true;
        }

        public override string ToString() => $"{Start}:{End}";
    }

    /// <summary>
    /// Immutable discriminated value carried by cells and produced by formula expressions.
    /// </summary>
    public readonly record struct CellValue
    {
        public static readonly CellValue Blank = new(CellValueKind.Blank, 0.0, string.Empty, false, FormulaErrorCode.None, string.Empty);

        public CellValueKind Kind { get; }
        public double NumberValue { get; }
        public string TextValue { get; }
        public bool BoolValue { get; }
        public FormulaErrorCode ErrorCode { get; }
        public string ErrorDetail { get; }

        private CellValue(
            CellValueKind kind,
            double numberValue,
            string textValue,
            bool boolValue,
            FormulaErrorCode errorCode,
            string errorDetail)
        {
            Kind = kind;
            NumberValue = numberValue;
            TextValue = textValue;
            BoolValue = boolValue;
            ErrorCode = errorCode;
            ErrorDetail = errorDetail;
        }

        public bool IsError => Kind == CellValueKind.Error;
        public bool IsBlank => Kind == CellValueKind.Blank;

        public static CellValue FromNumber(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return FromError(FormulaErrorCode.EvaluationFailure, "Numeric overflow or NaN result.");
            }

            // Normalize negative zero to positive zero for deterministic formatting and equality.
            double normalized = value == 0.0 ? 0.0 : Math.Round(value, 10, MidpointRounding.AwayFromZero);
            return new CellValue(CellValueKind.Number, normalized, string.Empty, false, FormulaErrorCode.None, string.Empty);
        }

        public static CellValue FromText(string text) =>
            string.IsNullOrEmpty(text)
                ? Blank
                : new CellValue(CellValueKind.Text, 0.0, text, false, FormulaErrorCode.None, string.Empty);

        public static CellValue FromBool(bool flag) =>
            new(CellValueKind.Boolean, flag ? 1.0 : 0.0, string.Empty, flag, FormulaErrorCode.None, string.Empty);

        public static CellValue FromError(FormulaErrorCode code, string detail) =>
            new(
                CellValueKind.Error,
                0.0,
                string.Empty,
                false,
                code == FormulaErrorCode.None ? FormulaErrorCode.EvaluationFailure : code,
                detail ?? string.Empty);

        public bool TryAsNumber(out double number)
        {
            switch (Kind)
            {
                case CellValueKind.Number:
                    number = NumberValue;
                    return true;
                case CellValueKind.Blank:
                    number = 0.0;
                    return true;
                case CellValueKind.Boolean:
                    number = BoolValue ? 1.0 : 0.0;
                    return true;
                default:
                    number = 0.0;
                    return false;
            }
        }

        public bool TryAsBoolean(out bool flag)
        {
            switch (Kind)
            {
                case CellValueKind.Boolean:
                    flag = BoolValue;
                    return true;
                case CellValueKind.Number:
                    flag = Math.Abs(NumberValue) > 1e-12;
                    return true;
                case CellValueKind.Blank:
                    flag = false;
                    return true;
                default:
                    flag = false;
                    return false;
            }
        }

        public string ErrorTag => ErrorCode switch
        {
            FormulaErrorCode.DivisionByZero => "#DIV/0!",
            FormulaErrorCode.CircularReference => "#CYCLE!",
            FormulaErrorCode.InvalidReference => "#REF!",
            FormulaErrorCode.TypeMismatch => "#VALUE!",
            FormulaErrorCode.SyntaxError => "#SYNTAX!",
            FormulaErrorCode.ValidationFailed => "#VALID!",
            _ => "#ERR!"
        };

        public override string ToString() => Kind switch
        {
            CellValueKind.Blank => string.Empty,
            CellValueKind.Number => NumberValue.ToString("0.####", CultureInfo.InvariantCulture),
            CellValueKind.Text => TextValue,
            CellValueKind.Boolean => BoolValue ? "TRUE" : "FALSE",
            CellValueKind.Error => ErrorTag,
            _ => string.Empty
        };
    }

    /// <summary>
    /// Snapshot describing the result of recalculating a single cell during a propagation wave.
    /// </summary>
    public sealed record CellEvaluationRecord(
        CellAddress Address,
        CellValue PreviousValue,
        CellValue NewValue,
        long CellVersion,
        bool ValueChanged);

    /// <summary>
    /// Telemetry/audit record emitted whenever a sheet mutation or recalculation occurs.
    /// </summary>
    public sealed record SheetEventRecord(
        SheetMutationKind Kind,
        DateTimeOffset Timestamp,
        CellAddress TriggerAddress,
        int RecalculatedCount,
        double ElapsedMs,
        string Summary);

    /// <summary>
    /// Summary metric describing how heavily a cell is referenced by downstream formulas.
    /// </summary>
    public sealed record CellDependencyStat(
        CellAddress Address,
        int DirectDependentCount,
        int DirectDependencyCount,
        CellValue CurrentValue);

    /// <summary>
    /// Aggregate health snapshot of the spreadsheet dependency graph and evaluation metrics.
    /// </summary>
    public sealed record SheetHealthReport(
        int TotalPopulatedCells,
        int FormulaCellCount,
        int ConstrainedCellCount,
        int ErrorCellCount,
        int TotalDependencyEdges,
        long CumulativeCellEvaluations);

    /// <summary>
    /// Event payload broadcast when the spreadsheet mutates or completes a recalculation wave.
    /// </summary>
    public sealed class SheetMutationEventArgs : EventArgs
    {
        public SheetEventRecord EventRecord { get; }
        public IReadOnlyList<CellEvaluationRecord> Evaluations { get; }

        public SheetMutationEventArgs(
            SheetEventRecord eventRecord,
            IReadOnlyList<CellEvaluationRecord> evaluations)
        {
            EventRecord = eventRecord ?? throw new ArgumentNullException(nameof(eventRecord));
            Evaluations = evaluations ?? Array.Empty<CellEvaluationRecord>();
        }
    }

    /// <summary>
    /// Domain exception thrown on invalid references, syntax errors, constraint violations, or cycles.
    /// </summary>
    public sealed class SpreadsheetException : Exception
    {
        public FormulaErrorCode ErrorCode { get; }
        public CellAddress? TargetAddress { get; }

        public SpreadsheetException(
            FormulaErrorCode errorCode,
            CellAddress? targetAddress,
            string message)
            : base(message)
        {
            ErrorCode = errorCode;
            TargetAddress = targetAddress;
        }
    }

    #endregion

    #region Interfaces, Generic Variance & Display/Function Strategies

    /// <summary>
    /// Read-only lookup contract supplied to formula AST nodes during evaluation.
    /// </summary>
    public interface ICellLookupContext
    {
        CellValue GetCellValue(CellAddress address);
        IReadOnlyList<CellValue> GetRangeValues(CellRange range);
    }

    /// <summary>
    /// Strategy interface for rendering cell values in tables, logs, or audit views.
    /// </summary>
    public interface ICellValueFormatter
    {
        string Format(CellValue value);
    }

    /// <summary>
    /// Extensible strategy contract for built-in or user-registered spreadsheet functions.
    /// </summary>
    public interface IFormulaFunction
    {
        string Name { get; }
        int MinArgs { get; }
        int? MaxArgs { get; }
        CellValue Invoke(IReadOnlyList<FormulaNode> arguments, ICellLookupContext context);
    }

    /// <summary>
    /// Contravariant audit/telemetry sink allowing general sinks (e.g., object) to accept specific events.
    /// </summary>
    public interface ISheetEventSink<in TEvent>
    {
        void Record(TEvent sheetEvent);
    }

    /// <summary>
    /// Covariant read-only metrics provider exposing typed sheet health reports.
    /// </summary>
    public interface ISheetMetricsProvider<out TReport>
    {
        TReport BuildReport();
    }

    /// <summary>
    /// Renders values cleanly for compact tabular grids.
    /// </summary>
    public sealed class CompactDisplayFormatter : ICellValueFormatter
    {
        public string Format(CellValue value) => value.Kind switch
        {
            CellValueKind.Blank => "-",
            CellValueKind.Number => value.NumberValue.ToString("#,##0.##", CultureInfo.InvariantCulture),
            CellValueKind.Text => value.TextValue,
            CellValueKind.Boolean => value.BoolValue ? "TRUE" : "FALSE",
            CellValueKind.Error => value.ErrorTag,
            _ => "?"
        };
    }

    /// <summary>
    /// Renders values with explicit type tags and error details for diagnostics.
    /// </summary>
    public sealed class AuditDisplayFormatter : ICellValueFormatter
    {
        public string Format(CellValue value) => value.Kind switch
        {
            CellValueKind.Blank => "<blank>",
            CellValueKind.Number => $"num({value.NumberValue.ToString("0.####", CultureInfo.InvariantCulture)})",
            CellValueKind.Text => $"str(\"{value.TextValue}\")",
            CellValueKind.Boolean => $"bool({(value.BoolValue ? "TRUE" : "FALSE")})",
            CellValueKind.Error => $"err({value.ErrorTag}: {value.ErrorDetail})",
            _ => "<unknown>"
        };
    }

    /// <summary>
    /// Contravariant console audit sink accepting any event object.
    /// </summary>
    public sealed class ConsoleSheetAuditSink : ISheetEventSink<object>
    {
        private readonly bool _echoToConsole;
        private readonly List<string> _capturedLogs = new();

        public ConsoleSheetAuditSink(bool echoToConsole = true)
        {
            _echoToConsole = echoToConsole;
        }

        public IReadOnlyList<string> CapturedLogs => _capturedLogs.AsReadOnly();

        public void Record(object sheetEvent)
        {
            string entry = sheetEvent switch
            {
                SheetEventRecord ev =>
                    $"[{ev.Kind,-13}] @{ev.TriggerAddress,-4} recalc={ev.RecalculatedCount} ({ev.ElapsedMs:0.00}ms) | {ev.Summary}",
                null => "[NULL_EVENT]",
                _ => sheetEvent.ToString() ?? string.Empty
            };

            _capturedLogs.Add(entry);
            if (_echoToConsole)
            {
                Console.WriteLine($"  [AUDIT] {entry}");
            }
        }
    }

    #endregion

    #region Formula Expression AST & Built-In Functions

    public enum UnaryOperator
    {
        Plus,
        Negate,
        LogicalNot
    }

    public enum BinaryOperator
    {
        Add,
        Subtract,
        Multiply,
        Divide,
        Power,
        Equal,
        NotEqual,
        LessThan,
        LessOrEqual,
        GreaterThan,
        GreaterOrEqual
    }

    /// <summary>
    /// Abstract base class for immutable compiled spreadsheet formula AST nodes.
    /// </summary>
    public abstract class FormulaNode
    {
        public abstract int ComplexityDepth { get; }
        public abstract CellValue Evaluate(ICellLookupContext context);
        public abstract void CollectDependencies(ISet<CellAddress> dependencies);
        public abstract string FormatExpression();
    }

    /// <summary>
    /// Constant literal AST leaf (number, text, or boolean).
    /// </summary>
    public sealed class LiteralNode : FormulaNode
    {
        public CellValue Value { get; }

        public LiteralNode(CellValue value)
        {
            Value = value;
        }

        public override int ComplexityDepth => 1;

        public override CellValue Evaluate(ICellLookupContext context) => Value;

        public override void CollectDependencies(ISet<CellAddress> dependencies)
        {
            // Literals introduce no cell dependencies.
        }

        public override string FormatExpression() => Value.Kind == CellValueKind.Text
            ? $"\"{Value.TextValue}\""
            : Value.ToString();
    }

    /// <summary>
    /// Single-cell reference AST leaf (e.g., B4).
    /// </summary>
    public sealed class CellRefNode : FormulaNode
    {
        public CellAddress Address { get; }

        public CellRefNode(CellAddress address)
        {
            Address = address;
        }

        public override int ComplexityDepth => 1;

        public override CellValue Evaluate(ICellLookupContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            return context.GetCellValue(Address);
        }

        public override void CollectDependencies(ISet<CellAddress> dependencies)
        {
            dependencies.Add(Address);
        }

        public override string FormatExpression() => Address.ToString();
    }

    /// <summary>
    /// Rectangular range reference AST node (valid inside range-aware functions such as SUM/AVG/MIN/MAX/COUNT).
    /// </summary>
    public sealed class RangeRefNode : FormulaNode
    {
        public CellRange Range { get; }

        public RangeRefNode(CellRange range)
        {
            Range = range;
        }

        public override int ComplexityDepth => 1;

        public override CellValue Evaluate(ICellLookupContext context) =>
            CellValue.FromError(
                FormulaErrorCode.TypeMismatch,
                $"Range '{Range}' cannot be evaluated as a scalar value outside a function.");

        public override void CollectDependencies(ISet<CellAddress> dependencies)
        {
            foreach (CellAddress addr in Range.ExpandAddresses())
            {
                dependencies.Add(addr);
            }
        }

        public override string FormatExpression() => Range.ToString();
    }

    /// <summary>
    /// Unary prefix operator AST node ('+', '-', '!').
    /// </summary>
    public sealed class UnaryOpNode : FormulaNode
    {
        public UnaryOperator Operator { get; }
        public FormulaNode Operand { get; }

        public UnaryOpNode(UnaryOperator op, FormulaNode operand)
        {
            Operator = op;
            Operand = operand ?? throw new ArgumentNullException(nameof(operand));
        }

        public override int ComplexityDepth => 1 + Operand.ComplexityDepth;

        public override CellValue Evaluate(ICellLookupContext context)
        {
            CellValue inner = Operand.Evaluate(context);
            if (inner.IsError)
            {
                return inner;
            }

            if (Operator == UnaryOperator.LogicalNot)
            {
                return inner.TryAsBoolean(out bool flag)
                    ? CellValue.FromBool(!flag)
                    : CellValue.FromError(FormulaErrorCode.TypeMismatch, $"Cannot negate boolean value of kind {inner.Kind}.");
            }

            if (!inner.TryAsNumber(out double num))
            {
                return CellValue.FromError(FormulaErrorCode.TypeMismatch, $"Unary '{Operator}' requires numeric operand.");
            }

            return Operator == UnaryOperator.Negate
                ? CellValue.FromNumber(-num)
                : CellValue.FromNumber(num);
        }

        public override void CollectDependencies(ISet<CellAddress> dependencies) =>
            Operand.CollectDependencies(dependencies);

        public override string FormatExpression()
        {
            string symbol = Operator switch
            {
                UnaryOperator.Plus => "+",
                UnaryOperator.Negate => "-",
                UnaryOperator.LogicalNot => "!",
                _ => "?"
            };
            return $"{symbol}{Operand.FormatExpression()}";
        }
    }

    /// <summary>
    /// Binary arithmetic or comparison operator AST node.
    /// </summary>
    public sealed class BinaryOpNode : FormulaNode
    {
        public BinaryOperator Operator { get; }
        public FormulaNode Left { get; }
        public FormulaNode Right { get; }

        public BinaryOpNode(BinaryOperator op, FormulaNode left, FormulaNode right)
        {
            Operator = op;
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Right = right ?? throw new ArgumentNullException(nameof(right));
        }

        public override int ComplexityDepth => 1 + Math.Max(Left.ComplexityDepth, Right.ComplexityDepth);

        public override CellValue Evaluate(ICellLookupContext context)
        {
            CellValue lhs = Left.Evaluate(context);
            if (lhs.IsError) return lhs;

            CellValue rhs = Right.Evaluate(context);
            if (rhs.IsError) return rhs;

            if (Operator is BinaryOperator.Equal or BinaryOperator.NotEqual)
            {
                bool equal = AreValuesEqual(lhs, rhs);
                return CellValue.FromBool(Operator == BinaryOperator.Equal ? equal : !equal);
            }

            if (!lhs.TryAsNumber(out double leftNum) || !rhs.TryAsNumber(out double rightNum))
            {
                return CellValue.FromError(
                    FormulaErrorCode.TypeMismatch,
                    $"Operator '{GetSymbol(Operator)}' cannot combine {lhs.Kind} and {rhs.Kind}.");
            }

            return Operator switch
            {
                BinaryOperator.Add => CellValue.FromNumber(leftNum + rightNum),
                BinaryOperator.Subtract => CellValue.FromNumber(leftNum - rightNum),
                BinaryOperator.Multiply => CellValue.FromNumber(leftNum * rightNum),
                BinaryOperator.Divide => Math.Abs(rightNum) < 1e-12
                    ? CellValue.FromError(FormulaErrorCode.DivisionByZero, "Division by zero in formula.")
                    : CellValue.FromNumber(leftNum / rightNum),
                BinaryOperator.Power => CellValue.FromNumber(Math.Pow(leftNum, rightNum)),
                BinaryOperator.LessThan => CellValue.FromBool(leftNum < rightNum),
                BinaryOperator.LessOrEqual => CellValue.FromBool(leftNum <= rightNum),
                BinaryOperator.GreaterThan => CellValue.FromBool(leftNum > rightNum),
                BinaryOperator.GreaterOrEqual => CellValue.FromBool(leftNum >= rightNum),
                _ => CellValue.FromError(FormulaErrorCode.EvaluationFailure, $"Unsupported operator {Operator}.")
            };
        }

        private static bool AreValuesEqual(CellValue lhs, CellValue rhs)
        {
            if (lhs.Kind == CellValueKind.Text || rhs.Kind == CellValueKind.Text)
            {
                return string.Equals(lhs.ToString(), rhs.ToString(), StringComparison.OrdinalIgnoreCase);
            }

            if (lhs.TryAsNumber(out double a) && rhs.TryAsNumber(out double b))
            {
                return Math.Abs(a - b) < 1e-9;
            }

            return false;
        }

        public override void CollectDependencies(ISet<CellAddress> dependencies)
        {
            Left.CollectDependencies(dependencies);
            Right.CollectDependencies(dependencies);
        }

        public override string FormatExpression() =>
            $"({Left.FormatExpression()} {GetSymbol(Operator)} {Right.FormatExpression()})";

        private static string GetSymbol(BinaryOperator op) => op switch
        {
            BinaryOperator.Add => "+",
            BinaryOperator.Subtract => "-",
            BinaryOperator.Multiply => "*",
            BinaryOperator.Divide => "/",
            BinaryOperator.Power => "^",
            BinaryOperator.Equal => "=",
            BinaryOperator.NotEqual => "<>",
            BinaryOperator.LessThan => "<",
            BinaryOperator.LessOrEqual => "<=",
            BinaryOperator.GreaterThan => ">",
            BinaryOperator.GreaterOrEqual => ">=",
            _ => "?"
        };
    }

    /// <summary>
    /// Function invocation AST node delegating evaluation to a registered <see cref="IFormulaFunction"/>.
    /// </summary>
    public sealed class FunctionCallNode : FormulaNode
    {
        public string FunctionName { get; }
        public IFormulaFunction Implementation { get; }
        public IReadOnlyList<FormulaNode> Arguments { get; }

        public FunctionCallNode(
            string functionName,
            IFormulaFunction implementation,
            IReadOnlyList<FormulaNode> arguments)
        {
            FunctionName = functionName ?? throw new ArgumentNullException(nameof(functionName));
            Implementation = implementation ?? throw new ArgumentNullException(nameof(implementation));
            Arguments = arguments ?? throw new ArgumentNullException(nameof(arguments));
        }

        public override int ComplexityDepth =>
            1 + (Arguments.Count == 0 ? 0 : Arguments.Max(arg => arg.ComplexityDepth));

        public override CellValue Evaluate(ICellLookupContext context) =>
            Implementation.Invoke(Arguments, context);

        public override void CollectDependencies(ISet<CellAddress> dependencies)
        {
            foreach (FormulaNode arg in Arguments)
            {
                arg.CollectDependencies(dependencies);
            }
        }

        public override string FormatExpression() =>
            $"{FunctionName}({string.Join(", ", Arguments.Select(a => a.FormatExpression()))})";
    }

    /// <summary>
    /// Shared numeric collection helper used by aggregate functions to avoid duplicate flattening logic.
    /// </summary>
    internal static class FormulaAggregationSupport
    {
        public static bool TryCollectNumbers(
            IReadOnlyList<FormulaNode> arguments,
            ICellLookupContext context,
            out List<double> numbers,
            out CellValue errorValue)
        {
            numbers = new List<double>();
            errorValue = CellValue.Blank;

            foreach (FormulaNode arg in arguments)
            {
                if (arg is RangeRefNode rangeNode)
                {
                    foreach (CellValue item in context.GetRangeValues(rangeNode.Range))
                    {
                        if (item.IsError)
                        {
                            errorValue = item;
                            return false;
                        }

                        if (item.Kind == CellValueKind.Number)
                        {
                            numbers.Add(item.NumberValue);
                        }
                    }
                }
                else
                {
                    CellValue val = arg.Evaluate(context);
                    if (val.IsError)
                    {
                        errorValue = val;
                        return false;
                    }

                    if (val.Kind == CellValueKind.Number)
                    {
                        numbers.Add(val.NumberValue);
                    }
                    else if (val.Kind == CellValueKind.Boolean)
                    {
                        numbers.Add(val.BoolValue ? 1.0 : 0.0);
                    }
                    else if (val.Kind == CellValueKind.Text)
                    {
                        errorValue = CellValue.FromError(
                            FormulaErrorCode.TypeMismatch,
                            $"Scalar text argument '{val.TextValue}' cannot be coerced to number.");
                        return false;
                    }
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Template base class for numeric aggregate functions (SUM, AVG, MIN, MAX, COUNT).
    /// </summary>
    public abstract class NumericAggregateFunction : IFormulaFunction
    {
        public abstract string Name { get; }
        public virtual int MinArgs => 1;
        public virtual int? MaxArgs => null;

        public CellValue Invoke(IReadOnlyList<FormulaNode> arguments, ICellLookupContext context)
        {
            if (!FormulaAggregationSupport.TryCollectNumbers(arguments, context, out List<double> numbers, out CellValue err))
            {
                return err;
            }

            return Aggregate(numbers);
        }

        protected abstract CellValue Aggregate(IReadOnlyList<double> numbers);
    }

    public sealed class SumFunction : NumericAggregateFunction
    {
        public override string Name => "SUM";
        protected override CellValue Aggregate(IReadOnlyList<double> numbers) =>
            CellValue.FromNumber(numbers.Sum());
    }

    public sealed class AverageFunction : NumericAggregateFunction
    {
        public override string Name => "AVG";
        protected override CellValue Aggregate(IReadOnlyList<double> numbers) =>
            numbers.Count == 0
                ? CellValue.FromError(FormulaErrorCode.DivisionByZero, "AVG requires at least one numeric value.")
                : CellValue.FromNumber(numbers.Average());
    }

    public sealed class MinFunction : NumericAggregateFunction
    {
        public override string Name => "MIN";
        protected override CellValue Aggregate(IReadOnlyList<double> numbers) =>
            numbers.Count == 0
                ? CellValue.FromNumber(0.0)
                : CellValue.FromNumber(numbers.Min());
    }

    public sealed class MaxFunction : NumericAggregateFunction
    {
        public override string Name => "MAX";
        protected override CellValue Aggregate(IReadOnlyList<double> numbers) =>
            numbers.Count == 0
                ? CellValue.FromNumber(0.0)
                : CellValue.FromNumber(numbers.Max());
    }

    public sealed class CountFunction : NumericAggregateFunction
    {
        public override string Name => "COUNT";
        protected override CellValue Aggregate(IReadOnlyList<double> numbers) =>
            CellValue.FromNumber(numbers.Count);
    }

    public sealed class RoundFunction : IFormulaFunction
    {
        public string Name => "ROUND";
        public int MinArgs => 1;
        public int? MaxArgs => 2;

        public CellValue Invoke(IReadOnlyList<FormulaNode> arguments, ICellLookupContext context)
        {
            CellValue target = arguments[0].Evaluate(context);
            if (target.IsError) return target;
            if (!target.TryAsNumber(out double num))
            {
                return CellValue.FromError(FormulaErrorCode.TypeMismatch, "ROUND requires a numeric first argument.");
            }

            int digits = 0;
            if (arguments.Count == 2)
            {
                CellValue precision = arguments[1].Evaluate(context);
                if (precision.IsError) return precision;
                if (!precision.TryAsNumber(out double d))
                {
                    return CellValue.FromError(FormulaErrorCode.TypeMismatch, "ROUND precision must be numeric.");
                }

                digits = Math.Clamp((int)Math.Truncate(d), 0, 10);
            }

            return CellValue.FromNumber(Math.Round(num, digits, MidpointRounding.AwayFromZero));
        }
    }

    /// <summary>
    /// Short-circuiting conditional function: IF(condition, trueBranch, falseBranch).
    /// Only evaluates the selected branch so guarded division like IF(B1=0, 0, A1/B1) stays safe.
    /// </summary>
    public sealed class IfFunction : IFormulaFunction
    {
        public string Name => "IF";
        public int MinArgs => 3;
        public int? MaxArgs => 3;

        public CellValue Invoke(IReadOnlyList<FormulaNode> arguments, ICellLookupContext context)
        {
            CellValue conditionVal = arguments[0].Evaluate(context);
            if (conditionVal.IsError) return conditionVal;

            if (!conditionVal.TryAsBoolean(out bool condition))
            {
                return CellValue.FromError(FormulaErrorCode.TypeMismatch, "IF condition must evaluate to boolean or number.");
            }

            return condition
                ? arguments[1].Evaluate(context)
                : arguments[2].Evaluate(context);
        }
    }

    #endregion

    #region Recursive-Descent Formula Parser

    /// <summary>
    /// Tokenizes and parses spreadsheet formula strings (e.g., "=IF(B2>0, SUM(B2:B5)/B2, 0)") into a <see cref="FormulaNode"/> AST.
    /// </summary>
    public sealed class FormulaParser
    {
        private enum TokenKind
        {
            Number,
            String,
            Identifier,
            Plus,
            Minus,
            Star,
            Slash,
            Caret,
            Bang,
            Equal,
            NotEqual,
            Less,
            LessEqual,
            Greater,
            GreaterEqual,
            Colon,
            Comma,
            LParen,
            RParen,
            End
        }

        private readonly record struct Token(TokenKind Kind, string Lexeme, int Position);

        private readonly IReadOnlyDictionary<string, IFormulaFunction> _functions;

        public FormulaParser(IReadOnlyDictionary<string, IFormulaFunction> functions)
        {
            _functions = functions ?? throw new ArgumentNullException(nameof(functions));
        }

        public FormulaNode Parse(string formulaText, CellAddress? ownerAddress = null)
        {
            if (string.IsNullOrWhiteSpace(formulaText))
            {
                throw new SpreadsheetException(
                    FormulaErrorCode.SyntaxError,
                    ownerAddress,
                    "Formula text cannot be empty.");
            }

            string trimmed = formulaText.Trim();
            string expressionText = trimmed.StartsWith('=') ? trimmed[1..] : trimmed;
            if (string.IsNullOrWhiteSpace(expressionText))
            {
                throw new SpreadsheetException(
                    FormulaErrorCode.SyntaxError,
                    ownerAddress,
                    "Formula contains '=' with no expression.");
            }

            List<Token> tokens = Tokenize(expressionText, ownerAddress);
            var cursor = new ParserCursor(tokens, _functions, ownerAddress);
            FormulaNode root = cursor.ParseComparison();
            cursor.ExpectEnd();
            return root;
        }

        private static List<Token> Tokenize(string input, CellAddress? ownerAddress)
        {
            var tokens = new List<Token>();
            int i = 0;

            while (i < input.Length)
            {
                char ch = input[i];
                if (char.IsWhiteSpace(ch))
                {
                    i++;
                    continue;
                }

                if (char.IsDigit(ch) || (ch == '.' && i + 1 < input.Length && char.IsDigit(input[i + 1])))
                {
                    int start = i;
                    bool seenDot = false;
                    while (i < input.Length && (char.IsDigit(input[i]) || (input[i] == '.' && !seenDot)))
                    {
                        if (input[i] == '.') seenDot = true;
                        i++;
                    }

                    tokens.Add(new Token(TokenKind.Number, input[start..i], start));
                    continue;
                }

                if (ch == '"')
                {
                    int start = i++;
                    var sb = new StringBuilder();
                    bool closed = false;
                    while (i < input.Length)
                    {
                        if (input[i] == '"')
                        {
                            if (i + 1 < input.Length && input[i + 1] == '"')
                            {
                                sb.Append('"');
                                i += 2;
                                continue;
                            }

                            closed = true;
                            i++;
                            break;
                        }

                        sb.Append(input[i++]);
                    }

                    if (!closed)
                    {
                        throw new SpreadsheetException(
                            FormulaErrorCode.SyntaxError,
                            ownerAddress,
                            $"Unterminated string literal starting at position {start}.");
                    }

                    tokens.Add(new Token(TokenKind.String, sb.ToString(), start));
                    continue;
                }

                if (char.IsLetter(ch) || ch == '$' || ch == '_')
                {
                    int start = i;
                    while (i < input.Length && (char.IsLetterOrDigit(input[i]) || input[i] == '$' || input[i] == '_'))
                    {
                        i++;
                    }

                    tokens.Add(new Token(TokenKind.Identifier, input[start..i], start));
                    continue;
                }

                switch (ch)
                {
                    case '+': tokens.Add(new Token(TokenKind.Plus, "+", i++)); break;
                    case '-': tokens.Add(new Token(TokenKind.Minus, "-", i++)); break;
                    case '*': tokens.Add(new Token(TokenKind.Star, "*", i++)); break;
                    case '/': tokens.Add(new Token(TokenKind.Slash, "/", i++)); break;
                    case '^': tokens.Add(new Token(TokenKind.Caret, "^", i++)); break;
                    case ':': tokens.Add(new Token(TokenKind.Colon, ":", i++)); break;
                    case ',': tokens.Add(new Token(TokenKind.Comma, ",", i++)); break;
                    case '(': tokens.Add(new Token(TokenKind.LParen, "(", i++)); break;
                    case ')': tokens.Add(new Token(TokenKind.RParen, ")", i++)); break;
                    case '=': tokens.Add(new Token(TokenKind.Equal, "=", i++)); break;
                    case '!':
                        if (i + 1 < input.Length && input[i + 1] == '=')
                        {
                            tokens.Add(new Token(TokenKind.NotEqual, "!=", i));
                            i += 2;
                        }
                        else
                        {
                            tokens.Add(new Token(TokenKind.Bang, "!", i++));
                        }
                        break;
                    case '<':
                        if (i + 1 < input.Length && input[i + 1] == '=')
                        {
                            tokens.Add(new Token(TokenKind.LessEqual, "<=", i));
                            i += 2;
                        }
                        else if (i + 1 < input.Length && input[i + 1] == '>')
                        {
                            tokens.Add(new Token(TokenKind.NotEqual, "<>", i));
                            i += 2;
                        }
                        else
                        {
                            tokens.Add(new Token(TokenKind.Less, "<", i++));
                        }
                        break;
                    case '>':
                        if (i + 1 < input.Length && input[i + 1] == '=')
                        {
                            tokens.Add(new Token(TokenKind.GreaterEqual, ">=", i));
                            i += 2;
                        }
                        else
                        {
                            tokens.Add(new Token(TokenKind.Greater, ">", i++));
                        }
                        break;
                    default:
                        throw new SpreadsheetException(
                            FormulaErrorCode.SyntaxError,
                            ownerAddress,
                            $"Unexpected character '{ch}' at position {i}.");
                }
            }

            tokens.Add(new Token(TokenKind.End, string.Empty, input.Length));
            return tokens;
        }

        private sealed class ParserCursor
        {
            private readonly List<Token> _tokens;
            private readonly IReadOnlyDictionary<string, IFormulaFunction> _functions;
            private readonly CellAddress? _ownerAddress;
            private int _pos;

            public ParserCursor(
                List<Token> tokens,
                IReadOnlyDictionary<string, IFormulaFunction> functions,
                CellAddress? ownerAddress)
            {
                _tokens = tokens;
                _functions = functions;
                _ownerAddress = ownerAddress;
            }

            private Token Current => _tokens[_pos];

            private Token Peek(int offset) =>
                _pos + offset < _tokens.Count ? _tokens[_pos + offset] : _tokens[^1];

            private Token Advance() => _tokens[_pos++];

            public void ExpectEnd()
            {
                if (Current.Kind != TokenKind.End)
                {
                    throw new SpreadsheetException(
                        FormulaErrorCode.SyntaxError,
                        _ownerAddress,
                        $"Unexpected token '{Current.Lexeme}' at position {Current.Position}.");
                }
            }

            public FormulaNode ParseComparison()
            {
                FormulaNode left = ParseAdditive();

                while (Current.Kind is TokenKind.Equal or TokenKind.NotEqual or TokenKind.Less
                       or TokenKind.LessEqual or TokenKind.Greater or TokenKind.GreaterEqual)
                {
                    Token op = Advance();
                    FormulaNode right = ParseAdditive();
                    BinaryOperator binOp = op.Kind switch
                    {
                        TokenKind.Equal => BinaryOperator.Equal,
                        TokenKind.NotEqual => BinaryOperator.NotEqual,
                        TokenKind.Less => BinaryOperator.LessThan,
                        TokenKind.LessEqual => BinaryOperator.LessOrEqual,
                        TokenKind.Greater => BinaryOperator.GreaterThan,
                        TokenKind.GreaterEqual => BinaryOperator.GreaterOrEqual,
                        _ => throw new InvalidOperationException()
                    };

                    left = new BinaryOpNode(binOp, left, right);
                }

                return left;
            }

            private FormulaNode ParseAdditive()
            {
                FormulaNode left = ParseMultiplicative();

                while (Current.Kind is TokenKind.Plus or TokenKind.Minus)
                {
                    Token op = Advance();
                    FormulaNode right = ParseMultiplicative();
                    left = new BinaryOpNode(
                        op.Kind == TokenKind.Plus ? BinaryOperator.Add : BinaryOperator.Subtract,
                        left,
                        right);
                }

                return left;
            }

            private FormulaNode ParseMultiplicative()
            {
                FormulaNode left = ParsePower();

                while (Current.Kind is TokenKind.Star or TokenKind.Slash)
                {
                    Token op = Advance();
                    FormulaNode right = ParsePower();
                    left = new BinaryOpNode(
                        op.Kind == TokenKind.Star ? BinaryOperator.Multiply : BinaryOperator.Divide,
                        left,
                        right);
                }

                return left;
            }

            private FormulaNode ParsePower()
            {
                FormulaNode left = ParseUnary();
                if (Current.Kind == TokenKind.Caret)
                {
                    Advance();
                    // Right-associative exponentiation.
                    FormulaNode right = ParsePower();
                    return new BinaryOpNode(BinaryOperator.Power, left, right);
                }

                return left;
            }

            private FormulaNode ParseUnary()
            {
                if (Current.Kind is TokenKind.Plus or TokenKind.Minus or TokenKind.Bang)
                {
                    Token op = Advance();
                    FormulaNode operand = ParseUnary();
                    UnaryOperator unaryOp = op.Kind switch
                    {
                        TokenKind.Plus => UnaryOperator.Plus,
                        TokenKind.Minus => UnaryOperator.Negate,
                        TokenKind.Bang => UnaryOperator.LogicalNot,
                        _ => throw new InvalidOperationException()
                    };
                    return new UnaryOpNode(unaryOp, operand);
                }

                return ParsePrimary();
            }

            private FormulaNode ParsePrimary()
            {
                Token token = Current;

                if (token.Kind == TokenKind.Number)
                {
                    Advance();
                    if (!double.TryParse(token.Lexeme, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    {
                        throw new SpreadsheetException(
                            FormulaErrorCode.SyntaxError,
                            _ownerAddress,
                            $"Malformed numeric literal '{token.Lexeme}'.");
                    }

                    return new LiteralNode(CellValue.FromNumber(value));
                }

                if (token.Kind == TokenKind.String)
                {
                    Advance();
                    return new LiteralNode(CellValue.FromText(token.Lexeme));
                }

                if (token.Kind == TokenKind.LParen)
                {
                    Advance();
                    FormulaNode inner = ParseComparison();
                    if (Current.Kind != TokenKind.RParen)
                    {
                        throw new SpreadsheetException(
                            FormulaErrorCode.SyntaxError,
                            _ownerAddress,
                            $"Missing closing ')' after position {token.Position}.");
                    }

                    Advance();
                    return inner;
                }

                if (token.Kind == TokenKind.Identifier)
                {
                    Advance();

                    // Function call: IDENTIFIER ( arg1, arg2, ... )
                    if (Current.Kind == TokenKind.LParen)
                    {
                        return ParseFunctionCall(token);
                    }

                    // Boolean keywords
                    if (string.Equals(token.Lexeme, "TRUE", StringComparison.OrdinalIgnoreCase))
                    {
                        return new LiteralNode(CellValue.FromBool(true));
                    }

                    if (string.Equals(token.Lexeme, "FALSE", StringComparison.OrdinalIgnoreCase))
                    {
                        return new LiteralNode(CellValue.FromBool(false));
                    }

                    // Cell or Range reference
                    if (!CellAddress.TryParse(token.Lexeme, out CellAddress startAddress))
                    {
                        throw new SpreadsheetException(
                            FormulaErrorCode.InvalidReference,
                            _ownerAddress,
                            $"Unrecognized identifier or cell reference '{token.Lexeme}'.");
                    }

                    if (Current.Kind == TokenKind.Colon)
                    {
                        Advance();
                        if (Current.Kind != TokenKind.Identifier ||
                            !CellAddress.TryParse(Current.Lexeme, out CellAddress endAddress))
                        {
                            throw new SpreadsheetException(
                                FormulaErrorCode.InvalidReference,
                                _ownerAddress,
                                $"Expected valid end cell reference after ':' near '{token.Lexeme}'.");
                        }

                        Advance();
                        return new RangeRefNode(new CellRange(startAddress, endAddress));
                    }

                    return new CellRefNode(startAddress);
                }

                throw new SpreadsheetException(
                    FormulaErrorCode.SyntaxError,
                    _ownerAddress,
                    $"Unexpected token '{token.Lexeme}' ({token.Kind}) at position {token.Position}.");
            }

            private FormulaNode ParseFunctionCall(Token nameToken)
            {
                string fnName = nameToken.Lexeme.ToUpperInvariant();
                if (!_functions.TryGetValue(fnName, out IFormulaFunction fn))
                {
                    throw new SpreadsheetException(
                        FormulaErrorCode.SyntaxError,
                        _ownerAddress,
                        $"Unknown formula function '{fnName}'.");
                }

                Advance(); // Consume '('
                var args = new List<FormulaNode>();

                if (Current.Kind != TokenKind.RParen)
                {
                    while (true)
                    {
                        args.Add(ParseComparison());
                        if (Current.Kind == TokenKind.Comma)
                        {
                            Advance();
                            continue;
                        }

                        break;
                    }
                }

                if (Current.Kind != TokenKind.RParen)
                {
                    throw new SpreadsheetException(
                        FormulaErrorCode.SyntaxError,
                        _ownerAddress,
                        $"Expected ')' closing function '{fnName}'.");
                }

                Advance(); // Consume ')'

                if (args.Count < fn.MinArgs || (fn.MaxArgs.HasValue && args.Count > fn.MaxArgs.Value))
                {
                    string expected = fn.MaxArgs.HasValue
                        ? $"{fn.MinArgs}..{fn.MaxArgs.Value}"
                        : $">= {fn.MinArgs}";
                    throw new SpreadsheetException(
                        FormulaErrorCode.SyntaxError,
                        _ownerAddress,
                        $"Function '{fnName}' expects {expected} argument(s), got {args.Count}.");
                }

                return new FunctionCallNode(fnName, fn, args.AsReadOnly());
            }
        }
    }

    #endregion

    #region Polymorphic Cell Hierarchy

    /// <summary>
    /// Abstract base class for all cells managed by <see cref="SpreadsheetEngine"/>.
    /// </summary>
    public abstract class SpreadsheetCell
    {
        public CellAddress Address { get; }
        public string RawInput { get; protected set; }
        public CellValue CachedValue { get; protected set; }
        public long Version { get; protected set; }
        public int EvaluationCount { get; protected set; }
        public bool IsDirty { get; internal set; }
        public DateTimeOffset UpdatedAt { get; protected set; }

        protected SpreadsheetCell(CellAddress address, string rawInput)
        {
            Address = address;
            RawInput = rawInput ?? string.Empty;
            CachedValue = CellValue.Blank;
            Version = 0;
            EvaluationCount = 0;
            IsDirty = true;
            UpdatedAt = DateTimeOffset.UtcNow;
        }

        public abstract IReadOnlyCollection<CellAddress> GetDependencies();
        internal abstract CellValue EvaluateCore(ICellLookupContext context);
        public abstract string DescribeCell(ICellValueFormatter formatter);

        /// <summary>
        /// Template method recalculating this cell and recording version/evaluation counters.
        /// </summary>
        internal CellEvaluationRecord Recalculate(ICellLookupContext context)
        {
            CellValue previous = CachedValue;
            CellValue next = EvaluateCore(context);
            CachedValue = next;
            Version++;
            EvaluationCount++;
            IsDirty = false;
            UpdatedAt = DateTimeOffset.UtcNow;

            bool changed = Version == 1 || !previous.Equals(next);
            return new CellEvaluationRecord(Address, previous, next, Version, changed);
        }
    }

    /// <summary>
    /// Cell storing a static literal value (number, text, boolean, or blank).
    /// </summary>
    public class ConstantCell : SpreadsheetCell
    {
        private static readonly IReadOnlyCollection<CellAddress> EmptyDeps = Array.Empty<CellAddress>();

        public ConstantCell(CellAddress address, CellValue value)
            : base(address, value.ToString())
        {
            StaticValue = value;
            CachedValue = value;
        }

        public CellValue StaticValue { get; protected set; }

        public virtual void UpdateValue(CellValue newValue)
        {
            StaticValue = newValue;
            RawInput = newValue.ToString();
            IsDirty = true;
        }

        public override IReadOnlyCollection<CellAddress> GetDependencies() => EmptyDeps;

        internal override CellValue EvaluateCore(ICellLookupContext context) => StaticValue;

        public override string DescribeCell(ICellValueFormatter formatter)
        {
            if (formatter == null) throw new ArgumentNullException(nameof(formatter));
            return $"{Address} [Const v{Version}, evals={EvaluationCount}]: {formatter.Format(CachedValue)}";
        }
    }

    /// <summary>
    /// Constrained input cell that validates writes against a domain predicate before accepting them.
    /// </summary>
    public sealed class ValidatedInputCell : ConstantCell
    {
        private readonly Func<CellValue, bool> _validator;

        public string ConstraintName { get; }

        public ValidatedInputCell(
            CellAddress address,
            CellValue initialValue,
            string constraintName,
            Func<CellValue, bool> validator)
            : base(address, initialValue)
        {
            ConstraintName = string.IsNullOrWhiteSpace(constraintName)
                ? "DomainConstraint"
                : constraintName.Trim();
            _validator = validator ?? throw new ArgumentNullException(nameof(validator));

            ValidateOrThrow(initialValue);
        }

        public override void UpdateValue(CellValue newValue)
        {
            ValidateOrThrow(newValue);
            base.UpdateValue(newValue);
        }

        private void ValidateOrThrow(CellValue candidate)
        {
            if (!_validator(candidate))
            {
                throw new SpreadsheetException(
                    FormulaErrorCode.ValidationFailed,
                    Address,
                    $"Value '{candidate}' at {Address} violated constraint '{ConstraintName}'.");
            }
        }

        public override string DescribeCell(ICellValueFormatter formatter)
        {
            if (formatter == null) throw new ArgumentNullException(nameof(formatter));
            return $"{Address} [Validated({ConstraintName}) v{Version}, evals={EvaluationCount}]: {formatter.Format(CachedValue)}";
        }
    }

    /// <summary>
    /// Formula-driven cell whose value is computed from a compiled <see cref="FormulaNode"/> AST.
    /// </summary>
    public sealed class FormulaCell : SpreadsheetCell
    {
        private readonly IReadOnlyCollection<CellAddress> _dependencies;

        public FormulaNode ExpressionAst { get; }

        public FormulaCell(
            CellAddress address,
            string rawFormula,
            FormulaNode expressionAst,
            IReadOnlyCollection<CellAddress> dependencies)
            : base(address, rawFormula)
        {
            ExpressionAst = expressionAst ?? throw new ArgumentNullException(nameof(expressionAst));
            _dependencies = dependencies ?? Array.Empty<CellAddress>();
        }

        public override IReadOnlyCollection<CellAddress> GetDependencies() => _dependencies;

        internal override CellValue EvaluateCore(ICellLookupContext context) =>
            ExpressionAst.Evaluate(context);

        public override string DescribeCell(ICellValueFormatter formatter)
        {
            if (formatter == null) throw new ArgumentNullException(nameof(formatter));
            return $"{Address} [Formula v{Version}, evals={EvaluationCount}, depth={ExpressionAst.ComplexityDepth}]: " +
                   $"{RawInput} => {formatter.Format(CachedValue)}";
        }
    }

    #endregion

    #region Reactive Dependency Graph & Spreadsheet Engine

    /// <summary>
    /// Reactive spreadsheet engine maintaining a cycle-free formula DAG and performing
    /// incremental topological recalculation across only impacted cells.
    /// </summary>
    public sealed class SpreadsheetEngine :
        IEnumerable<SpreadsheetCell>,
        ISheetMetricsProvider<SheetHealthReport>,
        ICellLookupContext
    {
        private readonly Dictionary<CellAddress, SpreadsheetCell> _cells = new();
        private readonly Dictionary<CellAddress, HashSet<CellAddress>> _forwardDeps = new();
        private readonly Dictionary<CellAddress, HashSet<CellAddress>> _reverseDeps = new();
        private readonly Dictionary<string, IFormulaFunction> _functions = new(StringComparer.OrdinalIgnoreCase);
        private readonly FormulaParser _parser;

        public event EventHandler<SheetMutationEventArgs> SheetMutated;

        public string SheetName { get; }
        public long CumulativeEvaluations { get; private set; }

        public SpreadsheetEngine(string sheetName = "Sheet1")
        {
            SheetName = string.IsNullOrWhiteSpace(sheetName) ? "Sheet1" : sheetName.Trim();
            RegisterBuiltInFunctions();
            _parser = new FormulaParser(_functions);
        }

        private void RegisterBuiltInFunctions()
        {
            RegisterFunction(new SumFunction());
            RegisterFunction(new AverageFunction());
            RegisterFunction(new MinFunction());
            RegisterFunction(new MaxFunction());
            RegisterFunction(new CountFunction());
            RegisterFunction(new RoundFunction());
            RegisterFunction(new IfFunction());
        }

        public void RegisterFunction(IFormulaFunction function)
        {
            if (function == null) throw new ArgumentNullException(nameof(function));
            _functions[function.Name.ToUpperInvariant()] = function;
        }

        /// <summary>
        /// String A1 indexer (e.g., sheet["B4"]) returning the populated cell or throwing if empty.
        /// </summary>
        public SpreadsheetCell this[string a1Address]
        {
            get
            {
                CellAddress addr = CellAddress.Parse(a1Address);
                return GetRequiredCell(addr);
            }
        }

        /// <summary>
        /// 1-based coordinate indexer (e.g., sheet[4, 2] for B4).
        /// </summary>
        public SpreadsheetCell this[int row, int column] =>
            GetRequiredCell(new CellAddress(row, column));

        private SpreadsheetCell GetRequiredCell(CellAddress address)
        {
            if (!_cells.TryGetValue(address, out SpreadsheetCell cell))
            {
                throw new SpreadsheetException(
                    FormulaErrorCode.InvalidReference,
                    address,
                    $"Cell {address} is not populated in '{SheetName}'.");
            }

            return cell;
        }

        public bool TryGetCell(CellAddress address, out SpreadsheetCell cell) =>
            _cells.TryGetValue(address, out cell);

        public CellValue GetCellValue(CellAddress address) =>
            _cells.TryGetValue(address, out SpreadsheetCell cell)
                ? cell.CachedValue
                : CellValue.Blank;

        public IReadOnlyList<CellValue> GetRangeValues(CellRange range)
        {
            var values = new List<CellValue>((int)Math.Min(range.CellCount, 100_000));
            foreach (CellAddress addr in range.ExpandAddresses())
            {
                values.Add(GetCellValue(addr));
            }

            return values.AsReadOnly();
        }

        /// <summary>
        /// Sets a constant numeric, text, or boolean value at the given A1 coordinate.
        /// If the target cell is already a <see cref="ValidatedInputCell"/>, preserves and enforces its constraint.
        /// </summary>
        public IReadOnlyList<CellEvaluationRecord> SetValue(
            string a1Address,
            CellValue value,
            ISheetEventSink<SheetEventRecord> sink = null) =>
            SetValue(CellAddress.Parse(a1Address), value, sink);

        public IReadOnlyList<CellEvaluationRecord> SetValue(
            CellAddress address,
            CellValue value,
            ISheetEventSink<SheetEventRecord> sink = null)
        {
            var sw = Stopwatch.StartNew();

            if (_cells.TryGetValue(address, out SpreadsheetCell existing) &&
                existing is ValidatedInputCell validated)
            {
                validated.UpdateValue(value);
            }
            else
            {
                DetachDependencies(address);
                _cells[address] = new ConstantCell(address, value);
            }

            IReadOnlyList<CellEvaluationRecord> evals = RecalculateDirtySubgraph(address);
            sw.Stop();

            EmitMutation(
                SheetMutationKind.CellUpdated,
                address,
                evals,
                sw.Elapsed.TotalMilliseconds,
                $"Set {address} = {value}",
                sink);

            return evals;
        }

        /// <summary>
        /// Defines a constrained numeric input cell whose future writes must remain within [minValue, maxValue].
        /// </summary>
        public IReadOnlyList<CellEvaluationRecord> SetBoundedNumericInput(
            string a1Address,
            double initialValue,
            double minValue,
            double maxValue,
            string constraintName,
            ISheetEventSink<SheetEventRecord> sink = null)
        {
            CellAddress address = CellAddress.Parse(a1Address);
            var sw = Stopwatch.StartNew();

            var cell = new ValidatedInputCell(
                address,
                CellValue.FromNumber(initialValue),
                constraintName,
                val => val.Kind == CellValueKind.Number &&
                       val.NumberValue >= minValue &&
                       val.NumberValue <= maxValue);

            DetachDependencies(address);
            _cells[address] = cell;

            IReadOnlyList<CellEvaluationRecord> evals = RecalculateDirtySubgraph(address);
            sw.Stop();

            EmitMutation(
                SheetMutationKind.CellUpdated,
                address,
                evals,
                sw.Elapsed.TotalMilliseconds,
                $"Configured {address} with constraint '{constraintName}' [{minValue}..{maxValue}] = {initialValue}",
                sink);

            return evals;
        }

        /// <summary>
        /// Parses, cycle-checks, stores, and incrementally recalculates a formula cell.
        /// Rejects circular dependencies before mutating the dependency graph.
        /// </summary>
        public IReadOnlyList<CellEvaluationRecord> SetFormula(
            string a1Address,
            string formula,
            ISheetEventSink<SheetEventRecord> sink = null) =>
            SetFormula(CellAddress.Parse(a1Address), formula, sink);

        public IReadOnlyList<CellEvaluationRecord> SetFormula(
            CellAddress address,
            string formula,
            ISheetEventSink<SheetEventRecord> sink = null)
        {
            var sw = Stopwatch.StartNew();
            FormulaNode ast = _parser.Parse(formula, address);

            var dependencies = new HashSet<CellAddress>();
            ast.CollectDependencies(dependencies);

            // Pre-commit cycle check: if `address` is already in `dependencies` or can reach
            // any dependency via downstream dependents, adding these edges would form a cycle.
            if (WouldCreateCycle(address, dependencies, out List<CellAddress> cyclePath))
            {
                sw.Stop();
                string cycleTrace = string.Join(" -> ", cyclePath);
                EmitMutation(
                    SheetMutationKind.CycleRejected,
                    address,
                    Array.Empty<CellEvaluationRecord>(),
                    sw.Elapsed.TotalMilliseconds,
                    $"Rejected circular reference at {address}: {cycleTrace}",
                    sink);

                throw new SpreadsheetException(
                    FormulaErrorCode.CircularReference,
                    address,
                    $"Circular reference detected at {address}: {cycleTrace}");
            }

            AttachDependencies(address, dependencies);
            _cells[address] = new FormulaCell(address, formula.Trim(), ast, dependencies.ToArray());

            IReadOnlyList<CellEvaluationRecord> evals = RecalculateDirtySubgraph(address);
            sw.Stop();

            EmitMutation(
                SheetMutationKind.CellUpdated,
                address,
                evals,
                sw.Elapsed.TotalMilliseconds,
                $"Set formula {address} := {formula.Trim()}",
                sink);

            return evals;
        }

        /// <summary>
        /// Clears a populated cell and incrementally recalculates any formulas that referenced it.
        /// </summary>
        public IReadOnlyList<CellEvaluationRecord> ClearCell(
            string a1Address,
            ISheetEventSink<SheetEventRecord> sink = null) =>
            ClearCell(CellAddress.Parse(a1Address), sink);

        public IReadOnlyList<CellEvaluationRecord> ClearCell(
            CellAddress address,
            ISheetEventSink<SheetEventRecord> sink = null)
        {
            var sw = Stopwatch.StartNew();
            DetachDependencies(address);
            _cells.Remove(address);

            // Downstream formulas remain connected via _reverseDeps and now see Blank at `address`.
            IReadOnlyList<CellEvaluationRecord> evals = RecalculateDownstreamOnly(address);
            sw.Stop();

            EmitMutation(
                SheetMutationKind.CellCleared,
                address,
                evals,
                sw.Elapsed.TotalMilliseconds,
                $"Cleared {address}",
                sink);

            return evals;
        }

        private bool WouldCreateCycle(
            CellAddress target,
            IReadOnlyCollection<CellAddress> candidateDeps,
            out List<CellAddress> cyclePath)
        {
            cyclePath = new List<CellAddress>();
            if (candidateDeps.Contains(target))
            {
                cyclePath.Add(target);
                cyclePath.Add(target);
                return true;
            }

            // Walk downstream from `target` through _reverseDeps. If we can reach any node
            // in `candidateDeps`, then candidateDep -> ... -> target -> candidateDep forms a cycle.
            var parentMap = new Dictionary<CellAddress, CellAddress>();
            var visited = new HashSet<CellAddress> { target };
            var queue = new Queue<CellAddress>();
            queue.Enqueue(target);

            while (queue.Count > 0)
            {
                CellAddress current = queue.Dequeue();
                if (!_reverseDeps.TryGetValue(current, out HashSet<CellAddress> dependents))
                {
                    continue;
                }

                foreach (CellAddress dependent in dependents)
                {
                    if (!visited.Add(dependent))
                    {
                        continue;
                    }

                    parentMap[dependent] = current;
                    if (candidateDeps.Contains(dependent))
                    {
                        cyclePath = ReconstructCycle(target, dependent, parentMap);
                        return true;
                    }

                    queue.Enqueue(dependent);
                }
            }

            return false;
        }

        private static List<CellAddress> ReconstructCycle(
            CellAddress target,
            CellAddress reachedDep,
            Dictionary<CellAddress, CellAddress> parentMap)
        {
            var path = new List<CellAddress> { reachedDep };
            CellAddress cursor = reachedDep;
            while (!cursor.Equals(target) && parentMap.TryGetValue(cursor, out CellAddress prev))
            {
                path.Add(prev);
                cursor = prev;
            }

            path.Reverse();
            path.Add(target);
            return path;
        }

        private void AttachDependencies(CellAddress owner, HashSet<CellAddress> newDeps)
        {
            DetachDependencies(owner);
            if (newDeps.Count == 0)
            {
                return;
            }

            _forwardDeps[owner] = new HashSet<CellAddress>(newDeps);
            foreach (CellAddress dep in newDeps)
            {
                if (!_reverseDeps.TryGetValue(dep, out HashSet<CellAddress> rev))
                {
                    rev = new HashSet<CellAddress>();
                    _reverseDeps[dep] = rev;
                }

                rev.Add(owner);
            }
        }

        private void DetachDependencies(CellAddress owner)
        {
            if (!_forwardDeps.TryGetValue(owner, out HashSet<CellAddress> oldDeps))
            {
                return;
            }

            foreach (CellAddress dep in oldDeps)
            {
                if (_reverseDeps.TryGetValue(dep, out HashSet<CellAddress> rev))
                {
                    rev.Remove(owner);
                    if (rev.Count == 0)
                    {
                        _reverseDeps.Remove(dep);
                    }
                }
            }

            _forwardDeps.Remove(owner);
        }

        private IReadOnlyList<CellEvaluationRecord> RecalculateDirtySubgraph(CellAddress root)
        {
            var dirtySet = CollectDirtySubgraph(root, includeRoot: true);
            return EvaluateInTopologicalOrder(dirtySet);
        }

        private IReadOnlyList<CellEvaluationRecord> RecalculateDownstreamOnly(CellAddress root)
        {
            var dirtySet = CollectDirtySubgraph(root, includeRoot: false);
            return EvaluateInTopologicalOrder(dirtySet);
        }

        private HashSet<CellAddress> CollectDirtySubgraph(CellAddress origin, bool includeRoot)
        {
            var dirty = new HashSet<CellAddress>();
            var queue = new Queue<CellAddress>();

            if (includeRoot && _cells.ContainsKey(origin))
            {
                dirty.Add(origin);
            }

            queue.Enqueue(origin);

            while (queue.Count > 0)
            {
                CellAddress current = queue.Dequeue();
                if (!_reverseDeps.TryGetValue(current, out HashSet<CellAddress> dependents))
                {
                    continue;
                }

                foreach (CellAddress dep in dependents)
                {
                    if (_cells.TryGetValue(dep, out SpreadsheetCell depCell))
                    {
                        depCell.IsDirty = true;
                        if (dirty.Add(dep))
                        {
                            queue.Enqueue(dep);
                        }
                    }
                }
            }

            return dirty;
        }

        /// <summary>
        /// Evaluates only the cells inside <paramref name="dirtySet"/> in dependency-first topological order
        /// using Kahn's algorithm so every affected cell is evaluated exactly once.
        /// </summary>
        private IReadOnlyList<CellEvaluationRecord> EvaluateInTopologicalOrder(HashSet<CellAddress> dirtySet)
        {
            if (dirtySet.Count == 0)
            {
                return Array.Empty<CellEvaluationRecord>();
            }

            var inDegree = new Dictionary<CellAddress, int>(dirtySet.Count);
            foreach (CellAddress addr in dirtySet)
            {
                int count = 0;
                if (_forwardDeps.TryGetValue(addr, out HashSet<CellAddress> deps))
                {
                    foreach (CellAddress dep in deps)
                    {
                        if (dirtySet.Contains(dep))
                        {
                            count++;
                        }
                    }
                }

                inDegree[addr] = count;
            }

            // Deterministic priority queue ordered by CellAddress for repeatable recalculation logs.
            var ready = new PriorityQueue<CellAddress, CellAddress>();
            foreach (KeyValuePair<CellAddress, int> kvp in inDegree)
            {
                if (kvp.Value == 0)
                {
                    ready.Enqueue(kvp.Key, kvp.Key);
                }
            }

            var results = new List<CellEvaluationRecord>(dirtySet.Count);
            while (ready.Count > 0)
            {
                CellAddress current = ready.Dequeue();
                if (_cells.TryGetValue(current, out SpreadsheetCell cell))
                {
                    CellEvaluationRecord record = cell.Recalculate(this);
                    CumulativeEvaluations++;
                    results.Add(record);
                }

                if (_reverseDeps.TryGetValue(current, out HashSet<CellAddress> dependents))
                {
                    foreach (CellAddress dep in dependents)
                    {
                        if (inDegree.TryGetValue(dep, out int deg))
                        {
                            int nextDeg = deg - 1;
                            inDegree[dep] = nextDeg;
                            if (nextDeg == 0)
                            {
                                ready.Enqueue(dep, dep);
                            }
                        }
                    }
                }
            }

            return results.AsReadOnly();
        }

        private void EmitMutation(
            SheetMutationKind kind,
            CellAddress trigger,
            IReadOnlyList<CellEvaluationRecord> evals,
            double elapsedMs,
            string summary,
            ISheetEventSink<SheetEventRecord> sink)
        {
            var record = new SheetEventRecord(
                kind,
                DateTimeOffset.UtcNow,
                trigger,
                evals.Count,
                Math.Round(elapsedMs, 3),
                summary);

            sink?.Record(record);
            SheetMutated?.Invoke(this, new SheetMutationEventArgs(record, evals));
        }

        /// <summary>
        /// Streams populated cells inside a rectangular range in row-major order using yield return.
        /// </summary>
        public IEnumerable<SpreadsheetCell> StreamCellsInRange(CellRange range)
        {
            foreach (CellAddress addr in range.ExpandAddresses())
            {
                if (_cells.TryGetValue(addr, out SpreadsheetCell cell))
                {
                    yield return cell;
                }
            }
        }

        /// <summary>
        /// Streams all transitive downstream dependents of an origin cell using breadth-first traversal.
        /// </summary>
        public IEnumerable<CellAddress> StreamDownstreamDependents(CellAddress origin)
        {
            var visited = new HashSet<CellAddress> { origin };
            var queue = new Queue<CellAddress>();
            queue.Enqueue(origin);

            while (queue.Count > 0)
            {
                CellAddress current = queue.Dequeue();
                if (!_reverseDeps.TryGetValue(current, out HashSet<CellAddress> dependents))
                {
                    continue;
                }

                foreach (CellAddress dependent in dependents.OrderBy(a => a))
                {
                    if (visited.Add(dependent))
                    {
                        yield return dependent;
                        queue.Enqueue(dependent);
                    }
                }
            }
        }

        /// <summary>
        /// Classifies a cell's structural role using C# pattern matching.
        /// </summary>
        public static (CellRoleTier Tier, string Summary) ClassifyCell(SpreadsheetCell cell) => cell switch
        {
            null => (CellRoleTier.Empty, "Unpopulated cell"),
            { CachedValue.Kind: CellValueKind.Error } errCell =>
                (CellRoleTier.Faulted, $"Faulted ({errCell.CachedValue.ErrorTag}): {errCell.CachedValue.ErrorDetail}"),
            ValidatedInputCell validated =>
                (CellRoleTier.ConstrainedInput, $"Guarded input ({validated.ConstraintName})"),
            FormulaCell formula when formula.ExpressionAst.ComplexityDepth >= 4 =>
                (CellRoleTier.DerivedFormula, $"Deep formula AST (depth {formula.ExpressionAst.ComplexityDepth})"),
            FormulaCell =>
                (CellRoleTier.DerivedFormula, "Standard reactive formula"),
            ConstantCell { CachedValue.Kind: CellValueKind.Blank } =>
                (CellRoleTier.Empty, "Explicit blank constant"),
            ConstantCell =>
                (CellRoleTier.StaticInput, "Static constant input"),
            _ => (CellRoleTier.StaticInput, "Custom cell")
        };

        /// <summary>
        /// Classifies a runtime <see cref="CellValue"/> using relational and property pattern matching.
        /// </summary>
        public static string ClassifyNumericMagnitude(CellValue value) => value switch
        {
            { Kind: CellValueKind.Error } => $"Error ({value.ErrorTag})",
            { Kind: CellValueKind.Blank } => "Blank",
            { Kind: CellValueKind.Text } => "Text Label",
            { Kind: CellValueKind.Boolean } => "Boolean Flag",
            { Kind: CellValueKind.Number, NumberValue: < 0 } => "Negative / Deficit",
            { Kind: CellValueKind.Number, NumberValue: 0 } => "Zero / Neutral",
            { Kind: CellValueKind.Number, NumberValue: >= 10_000 } => "High-Magnitude Metric",
            { Kind: CellValueKind.Number } => "Standard Positive Value",
            _ => "Unknown"
        };

        /// <summary>
        /// Returns the most heavily referenced upstream cells using LINQ analytics.
        /// </summary>
        public IReadOnlyList<CellDependencyStat> GetMostReferencedCells(int topN = 5)
        {
            if (topN < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(topN), "topN must be positive.");
            }

            return _cells.Values
                .Select(cell => new CellDependencyStat(
                    Address: cell.Address,
                    DirectDependentCount: _reverseDeps.TryGetValue(cell.Address, out HashSet<CellAddress> rev) ? rev.Count : 0,
                    DirectDependencyCount: cell.GetDependencies().Count,
                    CurrentValue: cell.CachedValue))
                .Where(stat => stat.DirectDependentCount > 0)
                .OrderByDescending(stat => stat.DirectDependentCount)
                .ThenBy(stat => stat.Address)
                .Take(topN)
                .ToList()
                .AsReadOnly();
        }

        /// <summary>
        /// Returns all currently faulted cells ordered by worksheet address.
        /// </summary>
        public IReadOnlyList<SpreadsheetCell> GetErrorCells() =>
            _cells.Values
                .Where(c => c.CachedValue.IsError)
                .OrderBy(c => c.Address)
                .ToList()
                .AsReadOnly();

        /// <summary>
        /// Builds a covariant health snapshot summarizing cell counts, dependency density, and evaluations.
        /// </summary>
        public SheetHealthReport BuildReport()
        {
            int formulas = _cells.Values.Count(c => c is FormulaCell);
            int constrained = _cells.Values.Count(c => c is ValidatedInputCell);
            int errors = _cells.Values.Count(c => c.CachedValue.IsError);
            int edges = _forwardDeps.Values.Sum(set => set.Count);

            return new SheetHealthReport(
                TotalPopulatedCells: _cells.Count,
                FormulaCellCount: formulas,
                ConstrainedCellCount: constrained,
                ErrorCellCount: errors,
                TotalDependencyEdges: edges,
                CumulativeCellEvaluations: CumulativeEvaluations);
        }

        public IEnumerator<SpreadsheetCell> GetEnumerator() =>
            _cells.Values.OrderBy(c => c.Address).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    #endregion

    #region Demonstration Entry Point

    /// <summary>
    /// Runnable demonstration for the 2026-12-12 Reactive Spreadsheet &amp; Incremental Formula DAG Engine.
    /// </summary>
    public static class Day20261212Solution
    {
        public static void Run()
        {
            Console.WriteLine("=== Day 2026-12-12: Reactive Spreadsheet & Incremental Formula DAG Engine ===\n");

            var auditSink = new ConsoleSheetAuditSink(echoToConsole: false);
            var sheet = new SpreadsheetEngine("Q4-SaaS-Model");
            var compactFmt = new CompactDisplayFormatter();
            var auditFmt = new AuditDisplayFormatter();

            int mutationEventsObserved = 0;
            sheet.SheetMutated += (_, _) => mutationEventsObserved++;

            // 1. Seed a SaaS unit-economics & quarterly revenue model
            Console.WriteLine("--- 1. Building SaaS Unit-Economics Worksheet ---");
            sheet.SetValue("A1", CellValue.FromText("Metric"), auditSink);
            sheet.SetValue("B1", CellValue.FromText("Q1"), auditSink);
            sheet.SetValue("C1", CellValue.FromText("Q2"), auditSink);
            sheet.SetValue("D1", CellValue.FromText("Q3"), auditSink);
            sheet.SetValue("E1", CellValue.FromText("Annual"), auditSink);

            // Row 2: Active Customers
            sheet.SetValue("A2", CellValue.FromText("Customers"), auditSink);
            sheet.SetValue("B2", CellValue.FromNumber(120), auditSink);
            sheet.SetValue("C2", CellValue.FromNumber(150), auditSink);
            sheet.SetValue("D2", CellValue.FromNumber(200), auditSink);
            sheet.SetFormula("E2", "=SUM(B2:D2)", auditSink);

            // Row 3: ARPU ($)
            sheet.SetValue("A3", CellValue.FromText("ARPU ($)"), auditSink);
            sheet.SetValue("B3", CellValue.FromNumber(85), auditSink);
            sheet.SetValue("C3", CellValue.FromNumber(90), auditSink);
            sheet.SetValue("D3", CellValue.FromNumber(95), auditSink);
            sheet.SetFormula("E3", "=ROUND(AVG(B3:D3), 2)", auditSink);

            // Row 4: Gross Revenue = Customers * ARPU
            sheet.SetValue("A4", CellValue.FromText("Revenue"), auditSink);
            sheet.SetFormula("B4", "=B2*B3", auditSink);
            sheet.SetFormula("C4", "=C2*C3", auditSink);
            sheet.SetFormula("D4", "=D2*D3", auditSink);
            sheet.SetFormula("E4", "=SUM(B4:D4)", auditSink);

            // Row 5: Constrained Gross Margin Rate [0.10 .. 0.95]
            sheet.SetValue("A5", CellValue.FromText("MarginRate"), auditSink);
            sheet.SetBoundedNumericInput("B5", 0.72, 0.10, 0.95, "GrossMarginBounds", auditSink);

            // Row 6: Gross Profit & Margin Health Status
            sheet.SetValue("A6", CellValue.FromText("GrossProfit"), auditSink);
            sheet.SetFormula("B6", "=ROUND(E4 * $B$5, 2)", auditSink);
            sheet.SetFormula("C6", "=IF(B6 >= 30000, \"HEALTHY\", \"WATCH\")", auditSink);

            // Independent unrelated cell (should NOT be recalculated when B2 changes)
            sheet.SetValue("G1", CellValue.FromText("StaticNote"), auditSink);
            sheet.SetValue("G2", CellValue.FromNumber(42), auditSink);

            PrintGrid(sheet, CellRange.Parse("A1:E6"), compactFmt);

            // 2. Verify Incremental Recalculation (Changing C2 only updates C4 -> E4 -> B6 -> C6)
            Console.WriteLine("\n--- 2. Incremental Recalculation Verification (Updating C2: 150 -> 180) ---");
            int b4EvalsBefore = sheet["B4"].EvaluationCount;
            int g2EvalsBefore = sheet["G2"].EvaluationCount;

            IReadOnlyList<CellEvaluationRecord> wave = sheet.SetValue("C2", CellValue.FromNumber(180), auditSink);
            Console.WriteLine($"  Cells recalculated in wave: {wave.Count} -> {string.Join(", ", wave.Select(e => $"{e.Address}={compactFmt.Format(e.NewValue)}"))}");
            Console.WriteLine($"  Unrelated B4 eval count unchanged: {b4EvalsBefore} -> {sheet["B4"].EvaluationCount}");
            Console.WriteLine($"  Unrelated G2 eval count unchanged: {g2EvalsBefore} -> {sheet["G2"].EvaluationCount}");

            // 3. Constraint Guard & Circular Reference Protection
            Console.WriteLine("\n--- 3. Domain Validation & Cycle Detection Guards ---");
            try
            {
                sheet.SetValue("B5", CellValue.FromNumber(1.25), auditSink);
            }
            catch (SpreadsheetException ex)
            {
                Console.WriteLine($"  Caught [{ex.ErrorCode}] at {ex.TargetAddress}: {ex.Message}");
            }

            try
            {
                // E4 depends on C4 which depends on C2; making C2 depend on E4 creates a cycle.
                sheet.SetFormula("C2", "=E4 / 100", auditSink);
            }
            catch (SpreadsheetException ex)
            {
                Console.WriteLine($"  Caught [{ex.ErrorCode}] at {ex.TargetAddress}: {ex.Message}");
                Console.WriteLine($"  Sheet integrity preserved: C2 remains {compactFmt.Format(sheet["C2"].CachedValue)}");
            }

            // 4. Error Propagation & Short-Circuiting IF Guard
            Console.WriteLine("\n--- 4. Division-by-Zero Propagation vs Guarded IF() ---");
            sheet.SetValue("H1", CellValue.FromNumber(0), auditSink);
            sheet.SetFormula("H2", "=100 / H1", auditSink);
            sheet.SetFormula("H3", "=IF(H1 = 0, 0, 100 / H1)", auditSink);
            Console.WriteLine($"  H2 (unguarded): {sheet["H2"].DescribeCell(auditFmt)}");
            Console.WriteLine($"  H3 (guarded IF): {sheet["H3"].DescribeCell(auditFmt)}");

            // 5. Indexers, Offset Arithmetic, Stream Iterators & Pattern Matching
            Console.WriteLine("\n--- 5. Address Offset, Iterators & Pattern Matching ---");
            CellAddress origin = CellAddress.Parse("B2");
            CellAddress shifted = origin + (2, 1); // B2 + (2 rows, 1 col) -> C4
            Console.WriteLine($"  Address offset {origin} + (2, 1) = {shifted} -> {sheet[shifted.Row, shifted.Column].DescribeCell(compactFmt)}");

            Console.WriteLine("  Downstream dependents of C2 (yield return): " +
                              string.Join(" -> ", sheet.StreamDownstreamDependents(CellAddress.Parse("C2"))));

            foreach (SpreadsheetCell cell in sheet.StreamCellsInRange(CellRange.Parse("B6:C6")))
            {
                (CellRoleTier tier, string desc) = SpreadsheetEngine.ClassifyCell(cell);
                string magnitude = SpreadsheetEngine.ClassifyNumericMagnitude(cell.CachedValue);
                Console.WriteLine($"  Classify {cell.Address}: Tier={tier} ({desc}) | Magnitude={magnitude}");
            }

            // 6. Covariant Health Report & LINQ Analytics
            Console.WriteLine("\n--- 6. Covariant Health Report & LINQ Dependency Analytics ---");
            ISheetMetricsProvider<object> covariantProvider = sheet;
            var health = (SheetHealthReport)covariantProvider.BuildReport();
            Console.WriteLine(
                $"  Health Report: Populated={health.TotalPopulatedCells}, Formulas={health.FormulaCellCount}, " +
                $"Constrained={health.ConstrainedCellCount}, Errors={health.ErrorCellCount}, " +
                $"Edges={health.TotalDependencyEdges}, CumulativeEvals={health.CumulativeCellEvaluations}");
            Console.WriteLine($"  Mutation events observed: {mutationEventsObserved} | Audit entries: {auditSink.CapturedLogs.Count}");

            Console.WriteLine("  Top Referenced Cells:");
            foreach (CellDependencyStat stat in sheet.GetMostReferencedCells(5))
            {
                Console.WriteLine($"    {stat.Address,-4} -> dependents={stat.DirectDependentCount}, value={compactFmt.Format(stat.CurrentValue)}");
            }

            Console.WriteLine("  Faulted Cells:");
            foreach (SpreadsheetCell errCell in sheet.GetErrorCells())
            {
                Console.WriteLine($"    {errCell.DescribeCell(auditFmt)}");
            }

            Console.WriteLine("\n======================================================================");
        }

        private static void PrintGrid(SpreadsheetEngine sheet, CellRange range, ICellValueFormatter formatter)
        {
            for (int r = range.Start.Row; r <= range.End.Row; r++)
            {
                var rowCells = new List<string>();
                for (int c = range.Start.Column; c <= range.End.Column; c++)
                {
                    var addr = new CellAddress(r, c);
                    string formatted = formatter.Format(sheet.GetCellValue(addr));
                    rowCells.Add($"{formatted,-12}");
                }

                Console.WriteLine("  " + string.Join(" | ", rowCells));
            }
        }
    }

    #endregion
}
