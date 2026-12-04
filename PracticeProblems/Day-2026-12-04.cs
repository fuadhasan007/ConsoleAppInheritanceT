using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace PracticeProblems
{
    /// <summary>
    /// Daily Practice Problem - 2026-12-04
    /// Topic: Event-Sourced Order Book &amp; Matching Engine (Polymorphic Order Types, Price-Time Priority,
    ///        Specification Pattern, Operator Overloading, Generic Variance, Pattern Matching, and LINQ)
    ///
    /// Problem Statement:
    /// Design an Event-Sourced Financial Order Book &amp; Matching Engine:
    /// 1. Define domain enums ('OrderSide', 'OrderTimeInForce', 'OrderBookStatus', 'MatchLiquidityRole'),
    ///    immutable value objects ('PriceLevel', 'QuantityLot' with overloaded arithmetic/comparison operators),
    ///    immutable event/result records ('TradeFill', 'OrderAcceptedEvent', 'TradeExecutedEvent',
    ///    'OrderCancelledEvent', 'OrderExpiredEvent', 'OrderSnapshot', 'MarketDepthEntry'),
    ///    'OrderBookAlertEventArgs', and a custom 'OrderBookException'.
    /// 2. Define focused interfaces demonstrating SRP, Specification composition, and generic variance:
    ///    - 'IOrderBookEvent': common contract for immutable append-only domain events.
    ///    - 'IOrderSpecification': risk/pre-trade rule evaluation with 'And'/'Or' composition.
    ///    - 'IMarketDataListener&lt;in TEvent&gt;': contravariant market-data event consumer.
    ///    - 'IProjectionReader&lt;out TState&gt;': covariant read-only state projection provider.
    /// 3. Implement pre-trade specifications ('MinNotionalSpecification', 'MaxOrderSizeSpecification',
    ///    'CompositeOrderSpecification') and 'InMemoryOrderEventStore' supporting sequential append,
    ///    stream filtering, and full state replay.
    /// 4. Build an abstract 'ExchangeOrder' base class implementing 'IComparable&lt;ExchangeOrder&gt;':
    ///    - Encapsulate immutable order identity, fill history, fee accounting, and remaining quantity.
    ///    - Provide abstract 'CanMatchAgainst', 'GetBookDisplayQuantity', and 'DescribeOrder' members.
    ///    - Provide virtual 'CanRestOnBook', 'GetFeeRate', and 'OnAfterFill' template hooks.
    /// 5. Implement derived order types:
    ///    - 'LimitOrder': standard price-time priority order supporting GTC, IOC, and FOK time-in-force.
    ///    - 'MarketOrder': aggressive liquidity-sweeping order with optional max-slippage price guard.
    ///    - 'IcebergOrder' (sealed): exposes only a visible peak tranche on the book and replenishes from
    ///      hidden reserves when depleted (losing time priority at its price level upon replenishment).
    /// 6. Build 'MatchingEngine' implementing 'IEnumerable&lt;ExchangeOrder&gt;' and 'IProjectionReader&lt;IReadOnlyDictionary&lt;string, OrderSnapshot&gt;&gt;':
    ///    - Provide a string indexer ('this[string orderId]') and event notifications on alerts/fills.
    ///    - Maintain separate price-time priority books for Bids (descending) and Asks (ascending).
    ///    - Support FOK atomicity checks, IOC/Market auto-expiration, order cancellation, and iceberg replenishment.
    ///    - Provide event-sourced replay verification ('RebuildSnapshotsFromEventLog'), pattern-matched
    ///      'ClassifyOrderOutcome', a 'yield return' iterator 'GetOpenOrdersBySide', and LINQ market analytics
    ///      (spread, VWAP, volume, and fee revenue).
    /// </summary>

    #region Supporting Types, Enums, Value Objects, Records & Exceptions

    /// <summary>
    /// Side of an order in the matching engine.
    /// </summary>
    public enum OrderSide
    {
        Buy,
        Sell
    }

    /// <summary>
    /// Execution lifetime policy for an order.
    /// </summary>
    public enum OrderTimeInForce
    {
        /// <summary>Good-Till-Cancelled: unmatched remainder rests on the order book.</summary>
        Gtc,
        /// <summary>Immediate-or-Cancel: fills what is immediately available and expires the rest.</summary>
        Ioc,
        /// <summary>Fill-or-Kill: fills completely on arrival or expires without partial fills.</summary>
        Fok
    }

    /// <summary>
    /// Lifecycle state of an order inside the matching engine.
    /// </summary>
    public enum OrderBookStatus
    {
        New,
        Resting,
        PartiallyFilled,
        Filled,
        Cancelled,
        Expired
    }

    /// <summary>
    /// Indicates whether a fill provided or removed liquidity on the book.
    /// </summary>
    public enum MatchLiquidityRole
    {
        Maker,
        Taker
    }

    /// <summary>
    /// Immutable price value object supporting tick arithmetic and ordering comparisons.
    /// </summary>
    public readonly record struct PriceLevel : IComparable<PriceLevel>
    {
        public decimal Value { get; }

        public PriceLevel(decimal value)
        {
            if (value <= 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Price must be strictly positive.");
            }

            Value = decimal.Round(value, 4, MidpointRounding.AwayFromZero);
        }

        public int CompareTo(PriceLevel other) => Value.CompareTo(other.Value);

        public static PriceLevel operator +(PriceLevel price, decimal delta) => new(price.Value + delta);
        public static PriceLevel operator -(PriceLevel price, decimal delta) => new(price.Value - delta);
        public static bool operator <(PriceLevel left, PriceLevel right) => left.Value < right.Value;
        public static bool operator >(PriceLevel left, PriceLevel right) => left.Value > right.Value;
        public static bool operator <=(PriceLevel left, PriceLevel right) => left.Value <= right.Value;
        public static bool operator >=(PriceLevel left, PriceLevel right) => left.Value >= right.Value;

        public override string ToString() => $"{Value:0.00}";
    }

    /// <summary>
    /// Immutable integer share/contract quantity value object with safe arithmetic operators.
    /// </summary>
    public readonly record struct QuantityLot : IComparable<QuantityLot>
    {
        public static readonly QuantityLot Zero = new(0);

        public int Units { get; }

        public QuantityLot(int units)
        {
            if (units < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(units), "Quantity cannot be negative.");
            }

            Units = units;
        }

        public bool IsZero => Units == 0;

        public int CompareTo(QuantityLot other) => Units.CompareTo(other.Units);

        public static QuantityLot operator +(QuantityLot left, QuantityLot right) =>
            new(checked(left.Units + right.Units));

        public static QuantityLot operator -(QuantityLot left, QuantityLot right)
        {
            if (right.Units > left.Units)
            {
                throw new InvalidOperationException(
                    $"Cannot subtract {right.Units} units from {left.Units} units.");
            }

            return new QuantityLot(left.Units - right.Units);
        }

        public static bool operator <(QuantityLot left, QuantityLot right) => left.Units < right.Units;
        public static bool operator >(QuantityLot left, QuantityLot right) => left.Units > right.Units;
        public static bool operator <=(QuantityLot left, QuantityLot right) => left.Units <= right.Units;
        public static bool operator >=(QuantityLot left, QuantityLot right) => left.Units >= right.Units;

        public override string ToString() => Units.ToString();
    }

    /// <summary>
    /// Immutable record of a single execution fill attributed to an order.
    /// </summary>
    public sealed record TradeFill(
        string TradeId,
        string CounterpartyOrderId,
        PriceLevel ExecutionPrice,
        QuantityLot Quantity,
        MatchLiquidityRole Role,
        decimal FeePaid,
        DateTime TimestampUtc);

    /// <summary>
    /// Common contract for append-only order book domain events.
    /// </summary>
    public interface IOrderBookEvent
    {
        long SequenceNumber { get; }
        DateTime TimestampUtc { get; }
        string OrderId { get; }
        string Symbol { get; }
    }

    public sealed record OrderAcceptedEvent(
        long SequenceNumber,
        DateTime TimestampUtc,
        string OrderId,
        string Symbol,
        string TraderId,
        OrderSide Side,
        OrderTimeInForce TimeInForce,
        string OrderKind,
        PriceLevel? LimitPrice,
        QuantityLot Quantity) : IOrderBookEvent;

    public sealed record TradeExecutedEvent(
        long SequenceNumber,
        DateTime TimestampUtc,
        string OrderId,
        string Symbol,
        string TradeId,
        string RestingOrderId,
        string AggressiveOrderId,
        PriceLevel ExecutionPrice,
        QuantityLot Quantity,
        decimal MakerFee,
        decimal TakerFee) : IOrderBookEvent;

    public sealed record OrderCancelledEvent(
        long SequenceNumber,
        DateTime TimestampUtc,
        string OrderId,
        string Symbol,
        QuantityLot CancelledQuantity,
        string Reason) : IOrderBookEvent;

    public sealed record OrderExpiredEvent(
        long SequenceNumber,
        DateTime TimestampUtc,
        string OrderId,
        string Symbol,
        QuantityLot UnfilledQuantity,
        string Reason) : IOrderBookEvent;

    /// <summary>
    /// Materialized projection snapshot reconstructed by replaying <see cref="IOrderBookEvent"/> records.
    /// </summary>
    public sealed record OrderSnapshot(
        string OrderId,
        string Symbol,
        string TraderId,
        OrderSide Side,
        int OriginalUnits,
        int FilledUnits,
        int RemainingUnits,
        OrderBookStatus Status);

    /// <summary>
    /// Aggregated visible book depth at a single price level.
    /// </summary>
    public sealed record MarketDepthEntry(
        OrderSide Side,
        PriceLevel Price,
        int VisibleUnits,
        int OrderCount);

    /// <summary>
    /// Event payload raised when risk checks reject an order or notable book activity occurs.
    /// </summary>
    public sealed class OrderBookAlertEventArgs : EventArgs
    {
        public string OrderId { get; }
        public string Category { get; }
        public string Message { get; }
        public DateTime TimestampUtc { get; }

        public OrderBookAlertEventArgs(string orderId, string category, string message, DateTime timestampUtc)
        {
            OrderId = orderId;
            Category = category;
            Message = message;
            TimestampUtc = timestampUtc;
        }
    }

    /// <summary>
    /// Domain exception thrown for invalid order book state, duplicate IDs, or pre-trade rule violations.
    /// </summary>
    public sealed class OrderBookException : Exception
    {
        public string OrderId { get; }
        public string ErrorCode { get; }

        public OrderBookException(string orderId, string errorCode, string message)
            : base(message)
        {
            OrderId = orderId;
            ErrorCode = errorCode;
        }
    }

    #endregion

    #region Interfaces (SRP, Specification & Generic Variance)

    /// <summary>
    /// Pre-trade validation specification evaluated before an order enters the matching engine.
    /// </summary>
    public interface IOrderSpecification
    {
        string Description { get; }
        bool IsSatisfiedBy(ExchangeOrder order, PriceLevel? referencePrice, out string failureReason);
    }

    /// <summary>
    /// Contravariant market-data listener allowing general observers (e.g., object loggers)
    /// to subscribe to specific <see cref="IOrderBookEvent"/> subtypes.
    /// </summary>
    public interface IMarketDataListener<in TEvent>
    {
        void OnEvent(TEvent domainEvent);
    }

    /// <summary>
    /// Covariant projection reader exposing materialized read-only state.
    /// </summary>
    public interface IProjectionReader<out TState>
    {
        TState ReadProjection();
    }

    #endregion

    #region Specifications, Event Store & Market Data Listeners

    /// <summary>
    /// Composite boolean logic for combining <see cref="IOrderSpecification"/> instances.
    /// </summary>
    public static class OrderSpecificationExtensions
    {
        public static IOrderSpecification And(this IOrderSpecification left, IOrderSpecification right) =>
            new CompositeOrderSpecification(left, right, requireBoth: true);

        public static IOrderSpecification Or(this IOrderSpecification left, IOrderSpecification right) =>
            new CompositeOrderSpecification(left, right, requireBoth: false);
    }

    public sealed class CompositeOrderSpecification : IOrderSpecification
    {
        private readonly IOrderSpecification _left;
        private readonly IOrderSpecification _right;
        private readonly bool _requireBoth;

        public string Description =>
            _requireBoth ? $"({_left.Description} AND {_right.Description})" : $"({_left.Description} OR {_right.Description})";

        public CompositeOrderSpecification(IOrderSpecification left, IOrderSpecification right, bool requireBoth)
        {
            _left = left ?? throw new ArgumentNullException(nameof(left));
            _right = right ?? throw new ArgumentNullException(nameof(right));
            _requireBoth = requireBoth;
        }

        public bool IsSatisfiedBy(ExchangeOrder order, PriceLevel? referencePrice, out string failureReason)
        {
            bool leftOk = _left.IsSatisfiedBy(order, referencePrice, out string leftReason);
            if (_requireBoth && !leftOk)
            {
                failureReason = leftReason;
                return false;
            }

            if (!_requireBoth && leftOk)
            {
                failureReason = string.Empty;
                return true;
            }

            bool rightOk = _right.IsSatisfiedBy(order, referencePrice, out string rightReason);
            if (_requireBoth)
            {
                failureReason = rightOk ? string.Empty : rightReason;
                return rightOk;
            }

            failureReason = rightOk ? string.Empty : $"{leftReason}; {rightReason}";
            return rightOk;
        }
    }

    /// <summary>
    /// Ensures orders meet a minimum notional value (estimated price * quantity).
    /// </summary>
    public sealed class MinNotionalSpecification : IOrderSpecification
    {
        public decimal MinimumNotional { get; }
        public string Description => $"MinNotional >= {MinimumNotional:0.00}";

        public MinNotionalSpecification(decimal minimumNotional)
        {
            if (minimumNotional <= 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(minimumNotional), "Minimum notional must be positive.");
            }

            MinimumNotional = minimumNotional;
        }

        public bool IsSatisfiedBy(ExchangeOrder order, PriceLevel? referencePrice, out string failureReason)
        {
            PriceLevel? price = order.LimitPrice ?? referencePrice;
            if (price is null)
            {
                failureReason = "Unable to estimate notional value without a limit or reference price.";
                return false;
            }

            decimal notional = price.Value.Value * order.OriginalQuantity.Units;
            if (notional < MinimumNotional)
            {
                failureReason = $"Order notional {notional:0.00} is below minimum {MinimumNotional:0.00}.";
                return false;
            }

            failureReason = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Caps single-order share quantity to protect the book against fat-finger submissions.
    /// </summary>
    public sealed class MaxOrderSizeSpecification : IOrderSpecification
    {
        public int MaxUnits { get; }
        public string Description => $"MaxUnits <= {MaxUnits}";

        public MaxOrderSizeSpecification(int maxUnits)
        {
            if (maxUnits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxUnits), "MaxUnits must be positive.");
            }

            MaxUnits = maxUnits;
        }

        public bool IsSatisfiedBy(ExchangeOrder order, PriceLevel? referencePrice, out string failureReason)
        {
            if (order.OriginalQuantity.Units > MaxUnits)
            {
                failureReason = $"Order size {order.OriginalQuantity.Units} exceeds max allowed {MaxUnits}.";
                return false;
            }

            failureReason = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Append-only in-memory event log supporting sequential numbering and event-sourced replay.
    /// </summary>
    public sealed class InMemoryOrderEventStore : IEnumerable<IOrderBookEvent>
    {
        private readonly List<IOrderBookEvent> _events = new();
        private long _sequence;

        public int Count => _events.Count;
        public long CurrentSequence => _sequence;

        public long NextSequence() => ++_sequence;

        public void Append(IOrderBookEvent domainEvent)
        {
            if (domainEvent is null)
            {
                throw new ArgumentNullException(nameof(domainEvent));
            }

            if (domainEvent.SequenceNumber <= 0 ||
                (_events.Count > 0 && domainEvent.SequenceNumber <= _events[^1].SequenceNumber))
            {
                throw new OrderBookException(
                    domainEvent.OrderId,
                    "INVALID_SEQUENCE",
                    $"Event sequence {domainEvent.SequenceNumber} is not strictly monotonic.");
            }

            _events.Add(domainEvent);
        }

        public IEnumerable<TEvent> GetEventsOfType<TEvent>() where TEvent : IOrderBookEvent
        {
            foreach (IOrderBookEvent item in _events)
            {
                if (item is TEvent typed)
                {
                    yield return typed;
                }
            }
        }

        public IEnumerator<IOrderBookEvent> GetEnumerator() => _events.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// Contravariant listener (<see cref="IMarketDataListener{TEvent}"/> of <see cref="object"/>)
    /// that records every market event it receives.
    /// </summary>
    public sealed class ConsoleMarketTicker : IMarketDataListener<object>
    {
        private readonly List<string> _feed = new();
        private readonly bool _echoToConsole;

        public IReadOnlyList<string> Feed => _feed.AsReadOnly();

        public ConsoleMarketTicker(bool echoToConsole = true)
        {
            _echoToConsole = echoToConsole;
        }

        public void OnEvent(object domainEvent)
        {
            string line = domainEvent switch
            {
                TradeExecutedEvent trade =>
                    $"[Seq {trade.SequenceNumber:00}] TRADE {trade.TradeId}: {trade.Quantity} @ {trade.ExecutionPrice} (Resting={trade.RestingOrderId}, Aggressor={trade.AggressiveOrderId})",
                OrderAcceptedEvent acc =>
                    $"[Seq {acc.SequenceNumber:00}] ACCEPT {acc.OrderId} ({acc.OrderKind} {acc.Side} {acc.Quantity} {(acc.LimitPrice.HasValue ? $"@ {acc.LimitPrice}" : "MKT")} {acc.TimeInForce})",
                OrderCancelledEvent cancel =>
                    $"[Seq {cancel.SequenceNumber:00}] CANCEL {cancel.OrderId} (Unfilled={cancel.CancelledQuantity}, Reason={cancel.Reason})",
                OrderExpiredEvent exp =>
                    $"[Seq {exp.SequenceNumber:00}] EXPIRE {exp.OrderId} (Unfilled={exp.UnfilledQuantity}, Reason={exp.Reason})",
                _ => $"[Event] {domainEvent}"
            };

            _feed.Add(line);
            if (_echoToConsole)
            {
                Console.WriteLine($"  {line}");
            }
        }
    }

    #endregion

    #region Order Hierarchy (Abstraction, Encapsulation & Polymorphism)

    /// <summary>
    /// Abstract base class for all orders submitted to <see cref="MatchingEngine"/>.
    /// </summary>
    public abstract class ExchangeOrder : IComparable<ExchangeOrder>
    {
        private readonly List<TradeFill> _fills = new();

        public string OrderId { get; }
        public string TraderId { get; }
        public string Symbol { get; }
        public OrderSide Side { get; }
        public OrderTimeInForce TimeInForce { get; }
        public PriceLevel? LimitPrice { get; }
        public QuantityLot OriginalQuantity { get; }
        public QuantityLot RemainingQuantity { get; private set; }
        public QuantityLot FilledQuantity => OriginalQuantity - RemainingQuantity;
        public OrderBookStatus Status { get; private set; }
        public long CreatedSequence { get; internal set; }
        public decimal TotalNotionalFilled { get; private set; }
        public decimal TotalFeesPaid { get; private set; }
        public IReadOnlyList<TradeFill> Fills => _fills.AsReadOnly();

        protected ExchangeOrder(
            string orderId,
            string traderId,
            string symbol,
            OrderSide side,
            OrderTimeInForce timeInForce,
            PriceLevel? limitPrice,
            QuantityLot quantity)
        {
            if (string.IsNullOrWhiteSpace(orderId))
            {
                throw new ArgumentException("OrderId cannot be empty.", nameof(orderId));
            }
            if (string.IsNullOrWhiteSpace(traderId))
            {
                throw new ArgumentException("TraderId cannot be empty.", nameof(traderId));
            }
            if (string.IsNullOrWhiteSpace(symbol))
            {
                throw new ArgumentException("Symbol cannot be empty.", nameof(symbol));
            }
            if (quantity.IsZero)
            {
                throw new ArgumentOutOfRangeException(nameof(quantity), "Order quantity must be positive.");
            }

            OrderId = orderId.Trim();
            TraderId = traderId.Trim();
            Symbol = symbol.Trim().ToUpperInvariant();
            Side = side;
            TimeInForce = timeInForce;
            LimitPrice = limitPrice;
            OriginalQuantity = quantity;
            RemainingQuantity = quantity;
            Status = OrderBookStatus.New;
        }

        public virtual bool CanRestOnBook => TimeInForce == OrderTimeInForce.Gtc;

        public virtual decimal GetFeeRate(MatchLiquidityRole role) =>
            role == MatchLiquidityRole.Maker ? 0.0010m : 0.0020m;

        public abstract bool CanMatchAgainst(PriceLevel restingPrice);

        public abstract int GetBookDisplayQuantity();

        public abstract string DescribeOrder();

        protected virtual void OnAfterFill(int filledUnits)
        {
        }

        internal void MarkResting()
        {
            if (Status is OrderBookStatus.New or OrderBookStatus.PartiallyFilled)
            {
                Status = RemainingQuantity == OriginalQuantity
                    ? OrderBookStatus.Resting
                    : OrderBookStatus.PartiallyFilled;
            }
        }

        internal TradeFill ApplyFill(
            string tradeId,
            string counterpartyOrderId,
            PriceLevel executionPrice,
            QuantityLot fillQuantity,
            MatchLiquidityRole role,
            DateTime timestampUtc)
        {
            if (fillQuantity.IsZero || fillQuantity > RemainingQuantity)
            {
                throw new OrderBookException(
                    OrderId,
                    "INVALID_FILL",
                    $"Invalid fill quantity {fillQuantity} for remaining {RemainingQuantity}.");
            }

            decimal notional = executionPrice.Value * fillQuantity.Units;
            decimal fee = decimal.Round(notional * GetFeeRate(role), 4, MidpointRounding.AwayFromZero);

            RemainingQuantity -= fillQuantity;
            TotalNotionalFilled += notional;
            TotalFeesPaid += fee;

            Status = RemainingQuantity.IsZero
                ? OrderBookStatus.Filled
                : OrderBookStatus.PartiallyFilled;

            var fill = new TradeFill(tradeId, counterpartyOrderId, executionPrice, fillQuantity, role, fee, timestampUtc);
            _fills.Add(fill);
            OnAfterFill(fillQuantity.Units);
            return fill;
        }

        internal void MarkCancelled()
        {
            if (Status is OrderBookStatus.Filled or OrderBookStatus.Cancelled or OrderBookStatus.Expired)
            {
                throw new OrderBookException(OrderId, "INVALID_CANCEL", $"Cannot cancel order in state {Status}.");
            }

            Status = OrderBookStatus.Cancelled;
        }

        internal void MarkExpired()
        {
            if (!RemainingQuantity.IsZero && Status is not OrderBookStatus.Filled and not OrderBookStatus.Cancelled)
            {
                Status = OrderBookStatus.Expired;
            }
        }

        public int CompareTo(ExchangeOrder other)
        {
            if (other is null)
            {
                return 1;
            }

            int sideCmp = Side.CompareTo(other.Side);
            if (sideCmp != 0)
            {
                return sideCmp;
            }

            decimal myPrice = LimitPrice?.Value ?? (Side == OrderSide.Buy ? decimal.MaxValue : 0m);
            decimal otherPrice = other.LimitPrice?.Value ?? (other.Side == OrderSide.Buy ? decimal.MaxValue : 0m);

            int priceCmp = Side == OrderSide.Buy
                ? otherPrice.CompareTo(myPrice)
                : myPrice.CompareTo(otherPrice);

            if (priceCmp != 0)
            {
                return priceCmp;
            }

            int seqCmp = CreatedSequence.CompareTo(other.CreatedSequence);
            return seqCmp != 0
                ? seqCmp
                : string.Compare(OrderId, other.OrderId, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Standard limit order with explicit limit price and configurable time-in-force (GTC, IOC, FOK).
    /// </summary>
    public class LimitOrder : ExchangeOrder
    {
        public LimitOrder(
            string orderId,
            string traderId,
            string symbol,
            OrderSide side,
            PriceLevel limitPrice,
            QuantityLot quantity,
            OrderTimeInForce timeInForce = OrderTimeInForce.Gtc)
            : base(orderId, traderId, symbol, side, timeInForce, limitPrice, quantity)
        {
        }

        public override bool CanMatchAgainst(PriceLevel restingPrice) =>
            Side == OrderSide.Buy
                ? restingPrice <= LimitPrice!.Value
                : restingPrice >= LimitPrice!.Value;

        public override int GetBookDisplayQuantity() =>
            Status is OrderBookStatus.Filled or OrderBookStatus.Cancelled or OrderBookStatus.Expired
                ? 0
                : RemainingQuantity.Units;

        public override string DescribeOrder() =>
            $"LimitOrder [{OrderId}] {TraderId} {Side} {FilledQuantity}/{OriginalQuantity} {Symbol} @ {LimitPrice} ({TimeInForce}) -> {Status}";
    }

    /// <summary>
    /// Aggressive market order that never rests on the book, optionally bounded by a slippage cap.
    /// </summary>
    public class MarketOrder : ExchangeOrder
    {
        public PriceLevel? ProtectionLimitPrice { get; }

        public MarketOrder(
            string orderId,
            string traderId,
            string symbol,
            OrderSide side,
            QuantityLot quantity,
            PriceLevel? protectionLimitPrice = null)
            : base(orderId, traderId, symbol, side, OrderTimeInForce.Ioc, protectionLimitPrice, quantity)
        {
            ProtectionLimitPrice = protectionLimitPrice;
        }

        public override bool CanRestOnBook => false;

        public override decimal GetFeeRate(MatchLiquidityRole role) => 0.0025m;

        public override bool CanMatchAgainst(PriceLevel restingPrice)
        {
            if (ProtectionLimitPrice is null)
            {
                return true;
            }

            return Side == OrderSide.Buy
                ? restingPrice <= ProtectionLimitPrice.Value
                : restingPrice >= ProtectionLimitPrice.Value;
        }

        public override int GetBookDisplayQuantity() => 0;

        public override string DescribeOrder()
        {
            string guard = ProtectionLimitPrice.HasValue ? $"cap={ProtectionLimitPrice}" : "unbounded";
            return $"MarketOrder [{OrderId}] {TraderId} {Side} {FilledQuantity}/{OriginalQuantity} {Symbol} ({guard}) -> {Status}";
        }
    }

    /// <summary>
    /// Resting order that displays only a small visible peak tranche while hiding reserve size.
    /// Whenever the visible tranche is exhausted, it replenishes from hidden reserve and loses queue priority.
    /// </summary>
    public sealed class IcebergOrder : ExchangeOrder
    {
        public int PeakDisplaySize { get; }
        public int VisibleRemaining { get; private set; }
        public int HiddenRemaining => Math.Max(0, RemainingQuantity.Units - VisibleRemaining);
        public int ReplenishCount { get; private set; }

        public IcebergOrder(
            string orderId,
            string traderId,
            string symbol,
            OrderSide side,
            PriceLevel limitPrice,
            QuantityLot totalQuantity,
            int peakDisplaySize)
            : base(orderId, traderId, symbol, side, OrderTimeInForce.Gtc, limitPrice, totalQuantity)
        {
            if (peakDisplaySize <= 0 || peakDisplaySize >= totalQuantity.Units)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(peakDisplaySize),
                    "PeakDisplaySize must be positive and strictly less than totalQuantity.");
            }

            PeakDisplaySize = peakDisplaySize;
            VisibleRemaining = peakDisplaySize;
        }

        public override bool CanMatchAgainst(PriceLevel restingPrice) =>
            Side == OrderSide.Buy
                ? restingPrice <= LimitPrice!.Value
                : restingPrice >= LimitPrice!.Value;

        public override decimal GetFeeRate(MatchLiquidityRole role) =>
            role == MatchLiquidityRole.Maker ? 0.0012m : 0.0020m;

        public override int GetBookDisplayQuantity() =>
            Status is OrderBookStatus.Filled or OrderBookStatus.Cancelled or OrderBookStatus.Expired
                ? 0
                : VisibleRemaining;

        protected override void OnAfterFill(int filledUnits)
        {
            VisibleRemaining = Math.Max(0, VisibleRemaining - filledUnits);
        }

        /// <summary>
        /// Replenishes the visible slice when depleted and there is still hidden quantity left.
        /// Returns true if a replenishment occurred (signaling the engine to rotate queue priority).
        /// </summary>
        internal bool TryReplenishVisibleSlice()
        {
            if (VisibleRemaining > 0 || RemainingQuantity.IsZero)
            {
                return false;
            }

            VisibleRemaining = Math.Min(PeakDisplaySize, RemainingQuantity.Units);
            ReplenishCount++;
            return true;
        }

        public override string DescribeOrder() =>
            $"IcebergOrder [{OrderId}] {TraderId} {Side} {FilledQuantity}/{OriginalQuantity} (Visible={VisibleRemaining}, Hidden={HiddenRemaining}, Replenishes={ReplenishCount}) {Symbol} @ {LimitPrice} -> {Status}";
    }

    #endregion

    #region Matching Engine & Event-Sourced Projections

    /// <summary>
    /// Price-time priority matching engine for a single instrument symbol with event sourcing.
    /// </summary>
    public sealed class MatchingEngine :
        IEnumerable<ExchangeOrder>,
        IProjectionReader<IReadOnlyDictionary<string, OrderSnapshot>>
    {
        private sealed class DescendingDecimalComparer : IComparer<decimal>
        {
            public int Compare(decimal x, decimal y) => y.CompareTo(x);
        }

        private readonly Dictionary<string, ExchangeOrder> _ordersById = new(StringComparer.OrdinalIgnoreCase);
        private readonly SortedDictionary<decimal, LinkedList<ExchangeOrder>> _bids = new(new DescendingDecimalComparer());
        private readonly SortedDictionary<decimal, LinkedList<ExchangeOrder>> _asks = new();
        private readonly List<TradeExecutedEvent> _trades = new();
        private readonly InMemoryOrderEventStore _eventStore;
        private readonly IOrderSpecification _preTradeSpec;
        private int _tradeCounter;
        private DateTime _clockUtc;

        public string Symbol { get; }
        public InMemoryOrderEventStore EventStore => _eventStore;
        public IReadOnlyList<TradeExecutedEvent> Trades => _trades.AsReadOnly();

        public event EventHandler<OrderBookAlertEventArgs> AlertRaised;

        public MatchingEngine(
            string symbol,
            IOrderSpecification preTradeSpec = null,
            InMemoryOrderEventStore eventStore = null,
            DateTime? initialClockUtc = null)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                throw new ArgumentException("Symbol cannot be empty.", nameof(symbol));
            }

            Symbol = symbol.Trim().ToUpperInvariant();
            _preTradeSpec = preTradeSpec ?? new MaxOrderSizeSpecification(100_000);
            _eventStore = eventStore ?? new InMemoryOrderEventStore();
            _clockUtc = initialClockUtc ?? new DateTime(2026, 12, 4, 9, 30, 0, DateTimeKind.Utc);
        }

        public ExchangeOrder this[string orderId]
        {
            get
            {
                if (string.IsNullOrWhiteSpace(orderId) || !_ordersById.TryGetValue(orderId, out ExchangeOrder order))
                {
                    throw new KeyNotFoundException($"Order '{orderId}' was not found in {Symbol} book.");
                }

                return order;
            }
        }

        public PriceLevel? BestBid => _bids.Count > 0 ? new PriceLevel(_bids.Keys.First()) : null;
        public PriceLevel? BestAsk => _asks.Count > 0 ? new PriceLevel(_asks.Keys.First()) : null;

        public decimal? Spread =>
            BestBid.HasValue && BestAsk.HasValue
                ? BestAsk.Value.Value - BestBid.Value.Value
                : null;

        private DateTime AdvanceClock()
        {
            _clockUtc = _clockUtc.AddMilliseconds(250);
            return _clockUtc;
        }

        /// <summary>
        /// Submits an order, runs pre-trade specifications, matches against the opposite book,
        /// rests eligible remainders, and publishes immutable events.
        /// </summary>
        public void SubmitOrder(ExchangeOrder order, IMarketDataListener<IOrderBookEvent> listener = null)
        {
            if (order is null)
            {
                throw new ArgumentNullException(nameof(order));
            }

            if (!string.Equals(order.Symbol, Symbol, StringComparison.OrdinalIgnoreCase))
            {
                throw new OrderBookException(
                    order.OrderId,
                    "SYMBOL_MISMATCH",
                    $"Order symbol '{order.Symbol}' does not match engine symbol '{Symbol}'.");
            }

            if (_ordersById.ContainsKey(order.OrderId))
            {
                throw new OrderBookException(
                    order.OrderId,
                    "DUPLICATE_ORDER_ID",
                    $"Order '{order.OrderId}' has already been submitted.");
            }

            PriceLevel? referencePrice = order.Side == OrderSide.Buy ? BestAsk : BestBid;
            if (!_preTradeSpec.IsSatisfiedBy(order, referencePrice, out string specFailure))
            {
                DateTime alertTime = AdvanceClock();
                AlertRaised?.Invoke(this, new OrderBookAlertEventArgs(order.OrderId, "PRE_TRADE_REJECT", specFailure, alertTime));
                throw new OrderBookException(order.OrderId, "SPECIFICATION_FAILED", specFailure);
            }

            long acceptedSeq = _eventStore.NextSequence();
            order.CreatedSequence = acceptedSeq;
            _ordersById[order.OrderId] = order;

            var acceptedEvent = new OrderAcceptedEvent(
                SequenceNumber: acceptedSeq,
                TimestampUtc: AdvanceClock(),
                OrderId: order.OrderId,
                Symbol: Symbol,
                TraderId: order.TraderId,
                Side: order.Side,
                TimeInForce: order.TimeInForce,
                OrderKind: order.GetType().Name,
                LimitPrice: order.LimitPrice,
                Quantity: order.OriginalQuantity);

            EmitEvent(acceptedEvent, listener);

            if (order.TimeInForce == OrderTimeInForce.Fok && !HasSufficientOppositeLiquidity(order))
            {
                order.MarkExpired();
                var fokExpired = new OrderExpiredEvent(
                    SequenceNumber: _eventStore.NextSequence(),
                    TimestampUtc: AdvanceClock(),
                    OrderId: order.OrderId,
                    Symbol: Symbol,
                    UnfilledQuantity: order.RemainingQuantity,
                    Reason: "Insufficient resting liquidity to satisfy Fill-or-Kill atomically.");
                EmitEvent(fokExpired, listener);
                return;
            }

            MatchAgainstOppositeBook(order, listener);

            if (!order.RemainingQuantity.IsZero)
            {
                if (order.CanRestOnBook && order.LimitPrice.HasValue)
                {
                    AddToRestingBook(order);
                    order.MarkResting();
                }
                else
                {
                    order.MarkExpired();
                    var expired = new OrderExpiredEvent(
                        SequenceNumber: _eventStore.NextSequence(),
                        TimestampUtc: AdvanceClock(),
                        OrderId: order.OrderId,
                        Symbol: Symbol,
                        UnfilledQuantity: order.RemainingQuantity,
                        Reason: order.TimeInForce == OrderTimeInForce.Ioc
                            ? "Unfilled remainder expired under IOC / Market policy."
                            : "Order cannot rest on book.");
                    EmitEvent(expired, listener);
                }
            }
        }

        /// <summary>
        /// Cancels an active resting or partially filled order and removes it from the price-time book.
        /// </summary>
        public void CancelOrder(string orderId, string reason = "Trader requested cancel", IMarketDataListener<IOrderBookEvent> listener = null)
        {
            ExchangeOrder order = this[orderId];
            QuantityLot cancelledQty = order.RemainingQuantity;
            order.MarkCancelled();
            RemoveFromRestingBook(order);

            var cancelledEvent = new OrderCancelledEvent(
                SequenceNumber: _eventStore.NextSequence(),
                TimestampUtc: AdvanceClock(),
                OrderId: order.OrderId,
                Symbol: Symbol,
                CancelledQuantity: cancelledQty,
                Reason: reason);
            EmitEvent(cancelledEvent, listener);
        }

        private bool HasSufficientOppositeLiquidity(ExchangeOrder incoming)
        {
            SortedDictionary<decimal, LinkedList<ExchangeOrder>> oppositeBook =
                incoming.Side == OrderSide.Buy ? _asks : _bids;

            int availableUnits = 0;
            foreach (KeyValuePair<decimal, LinkedList<ExchangeOrder>> level in oppositeBook)
            {
                var levelPrice = new PriceLevel(level.Key);
                if (!incoming.CanMatchAgainst(levelPrice))
                {
                    break;
                }

                foreach (ExchangeOrder resting in level.Value)
                {
                    availableUnits += resting.RemainingQuantity.Units;
                    if (availableUnits >= incoming.OriginalQuantity.Units)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private void MatchAgainstOppositeBook(ExchangeOrder incoming, IMarketDataListener<IOrderBookEvent> listener)
        {
            SortedDictionary<decimal, LinkedList<ExchangeOrder>> oppositeBook =
                incoming.Side == OrderSide.Buy ? _asks : _bids;

            while (!incoming.RemainingQuantity.IsZero && oppositeBook.Count > 0)
            {
                decimal bestPriceValue = oppositeBook.Keys.First();
                var executionPrice = new PriceLevel(bestPriceValue);

                if (!incoming.CanMatchAgainst(executionPrice))
                {
                    break;
                }

                LinkedList<ExchangeOrder> queue = oppositeBook[bestPriceValue];
                LinkedListNode<ExchangeOrder> currentNode = queue.First;

                while (currentNode is not null && !incoming.RemainingQuantity.IsZero)
                {
                    LinkedListNode<ExchangeOrder> nextNode = currentNode.Next;
                    ExchangeOrder resting = currentNode.Value;

                    int restingAvailable = resting is IcebergOrder iceberg
                        ? iceberg.VisibleRemaining
                        : resting.RemainingQuantity.Units;

                    if (restingAvailable <= 0)
                    {
                        queue.Remove(currentNode);
                        currentNode = nextNode;
                        continue;
                    }

                    int matchUnits = Math.Min(incoming.RemainingQuantity.Units, restingAvailable);
                    var matchQty = new QuantityLot(matchUnits);
                    string tradeId = $"TRD-{++_tradeCounter:0000}";
                    DateTime fillTime = AdvanceClock();

                    TradeFill makerFill = resting.ApplyFill(
                        tradeId, incoming.OrderId, executionPrice, matchQty, MatchLiquidityRole.Maker, fillTime);
                    TradeFill takerFill = incoming.ApplyFill(
                        tradeId, resting.OrderId, executionPrice, matchQty, MatchLiquidityRole.Taker, fillTime);

                    var tradeEvent = new TradeExecutedEvent(
                        SequenceNumber: _eventStore.NextSequence(),
                        TimestampUtc: fillTime,
                        OrderId: incoming.OrderId,
                        Symbol: Symbol,
                        TradeId: tradeId,
                        RestingOrderId: resting.OrderId,
                        AggressiveOrderId: incoming.OrderId,
                        ExecutionPrice: executionPrice,
                        Quantity: matchQty,
                        MakerFee: makerFill.FeePaid,
                        TakerFee: takerFill.FeePaid);

                    _trades.Add(tradeEvent);
                    EmitEvent(tradeEvent, listener);

                    if (resting.RemainingQuantity.IsZero)
                    {
                        queue.Remove(currentNode);
                    }
                    else if (resting is IcebergOrder icebergOrder && icebergOrder.TryReplenishVisibleSlice())
                    {
                        // Iceberg replenishment loses time priority: rotate to back of the price level queue.
                        queue.Remove(currentNode);
                        queue.AddLast(resting);
                        AlertRaised?.Invoke(
                            this,
                            new OrderBookAlertEventArgs(
                                resting.OrderId,
                                "ICEBERG_REPLENISH",
                                $"Visible slice replenished to {icebergOrder.VisibleRemaining} (Hidden={icebergOrder.HiddenRemaining}, moved to tail of {executionPrice}).",
                                fillTime));
                    }

                    currentNode = nextNode;
                }

                if (queue.Count == 0)
                {
                    oppositeBook.Remove(bestPriceValue);
                }
            }
        }

        private void AddToRestingBook(ExchangeOrder order)
        {
            SortedDictionary<decimal, LinkedList<ExchangeOrder>> book =
                order.Side == OrderSide.Buy ? _bids : _asks;

            decimal key = order.LimitPrice!.Value.Value;
            if (!book.TryGetValue(key, out LinkedList<ExchangeOrder> queue))
            {
                queue = new LinkedList<ExchangeOrder>();
                book[key] = queue;
            }

            queue.AddLast(order);
        }

        private void RemoveFromRestingBook(ExchangeOrder order)
        {
            if (order.LimitPrice is null)
            {
                return;
            }

            SortedDictionary<decimal, LinkedList<ExchangeOrder>> book =
                order.Side == OrderSide.Buy ? _bids : _asks;

            decimal key = order.LimitPrice.Value.Value;
            if (book.TryGetValue(key, out LinkedList<ExchangeOrder> queue))
            {
                queue.Remove(order);
                if (queue.Count == 0)
                {
                    book.Remove(key);
                }
            }
        }

        private void EmitEvent(IOrderBookEvent domainEvent, IMarketDataListener<IOrderBookEvent> listener)
        {
            _eventStore.Append(domainEvent);
            listener?.OnEvent(domainEvent);
        }

        /// <summary>
        /// Rebuilds every order's materialized state purely by replaying <see cref="EventStore"/>.
        /// </summary>
        public IReadOnlyDictionary<string, OrderSnapshot> ReadProjection()
        {
            var snapshots = new Dictionary<string, OrderSnapshot>(StringComparer.OrdinalIgnoreCase);

            foreach (IOrderBookEvent ev in _eventStore)
            {
                switch (ev)
                {
                    case OrderAcceptedEvent acc:
                        snapshots[acc.OrderId] = new OrderSnapshot(
                            acc.OrderId,
                            acc.Symbol,
                            acc.TraderId,
                            acc.Side,
                            acc.Quantity.Units,
                            FilledUnits: 0,
                            RemainingUnits: acc.Quantity.Units,
                            OrderBookStatus.Resting);
                        break;

                    case TradeExecutedEvent trade:
                        snapshots[trade.RestingOrderId] = ApplyTradeToSnapshot(snapshots[trade.RestingOrderId], trade.Quantity.Units);
                        snapshots[trade.AggressiveOrderId] = ApplyTradeToSnapshot(snapshots[trade.AggressiveOrderId], trade.Quantity.Units);
                        break;

                    case OrderCancelledEvent cancel:
                        OrderSnapshot beforeCancel = snapshots[cancel.OrderId];
                        snapshots[cancel.OrderId] = beforeCancel with { Status = OrderBookStatus.Cancelled };
                        break;

                    case OrderExpiredEvent exp:
                        OrderSnapshot beforeExp = snapshots[exp.OrderId];
                        snapshots[exp.OrderId] = beforeExp with { Status = OrderBookStatus.Expired };
                        break;
                }
            }

            return snapshots;
        }

        private static OrderSnapshot ApplyTradeToSnapshot(OrderSnapshot current, int fillUnits)
        {
            int newFilled = current.FilledUnits + fillUnits;
            int newRemaining = current.RemainingUnits - fillUnits;
            OrderBookStatus newStatus = newRemaining == 0
                ? OrderBookStatus.Filled
                : OrderBookStatus.PartiallyFilled;

            return current with
            {
                FilledUnits = newFilled,
                RemainingUnits = newRemaining,
                Status = newStatus
            };
        }

        /// <summary>
        /// Returns visible L2 depth grouped by price level for the requested book side.
        /// </summary>
        public IReadOnlyList<MarketDepthEntry> GetVisibleDepth(OrderSide side)
        {
            SortedDictionary<decimal, LinkedList<ExchangeOrder>> book = side == OrderSide.Buy ? _bids : _asks;
            return book
                .Select(kvp => new MarketDepthEntry(
                    side,
                    new PriceLevel(kvp.Key),
                    kvp.Value.Sum(o => o.GetBookDisplayQuantity()),
                    kvp.Value.Count))
                .ToList()
                .AsReadOnly();
        }

        /// <summary>
        /// Uses C# pattern matching to summarize an order's execution outcome.
        /// </summary>
        public static string ClassifyOrderOutcome(ExchangeOrder order) => order switch
        {
            null => "Unknown order",
            IcebergOrder { Status: OrderBookStatus.Filled, ReplenishCount: > 0 } ice =>
                $"Iceberg Completed (replenished {ice.ReplenishCount}x across {ice.Fills.Count} fills)",
            MarketOrder { Status: OrderBookStatus.Filled } mkt =>
                $"Market Sweep Complete ({mkt.Fills.Count} fills, avg={(mkt.TotalNotionalFilled / mkt.FilledQuantity.Units):0.00})",
            { Status: OrderBookStatus.Filled } filled =>
                $"Fully Filled ({filled.Fills.Count} fills, fees={filled.TotalFeesPaid:0.0000})",
            { Status: OrderBookStatus.PartiallyFilled } partial =>
                $"Active Partial Fill ({partial.FilledQuantity}/{partial.OriginalQuantity} filled)",
            { Status: OrderBookStatus.Resting } =>
                "Resting on Book (awaiting counterparty)",
            { Status: OrderBookStatus.Cancelled } cancelled =>
                $"Cancelled ({cancelled.FilledQuantity} filled before cancel)",
            { Status: OrderBookStatus.Expired, TimeInForce: OrderTimeInForce.Fok } =>
                "Killed Atomically (FOK unmet)",
            { Status: OrderBookStatus.Expired } =>
                "Expired Remainder (IOC / protection limit)",
            _ => $"Status: {order.Status}"
        };

        /// <summary>
        /// Iterator returning currently open (resting or partially filled) orders for a given side.
        /// </summary>
        public IEnumerable<ExchangeOrder> GetOpenOrdersBySide(OrderSide side)
        {
            SortedDictionary<decimal, LinkedList<ExchangeOrder>> book = side == OrderSide.Buy ? _bids : _asks;
            foreach (LinkedList<ExchangeOrder> levelQueue in book.Values)
            {
                foreach (ExchangeOrder order in levelQueue)
                {
                    yield return order;
                }
            }
        }

        public decimal CalculateVwap()
        {
            int totalVolume = _trades.Sum(t => t.Quantity.Units);
            if (totalVolume == 0)
            {
                return 0m;
            }

            decimal totalNotional = _trades.Sum(t => t.ExecutionPrice.Value * t.Quantity.Units);
            return decimal.Round(totalNotional / totalVolume, 4, MidpointRounding.AwayFromZero);
        }

        public decimal CalculateTotalFeesCollected() =>
            _trades.Sum(t => t.MakerFee + t.TakerFee);

        public IEnumerator<ExchangeOrder> GetEnumerator() => _ordersById.Values.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    #endregion

    #region Demonstration Entry Point

    /// <summary>
    /// Runnable demonstration for the 2026-12-04 Event-Sourced Order Book &amp; Matching Engine.
    /// </summary>
    public static class Day20261204Solution
    {
        public static void Run()
        {
            Console.WriteLine("=== Day 2026-12-04: Event-Sourced Order Book & Matching Engine ===\n");

            IOrderSpecification riskRule = new MinNotionalSpecification(500m)
                .And(new MaxOrderSizeSpecification(500));

            var engine = new MatchingEngine("ACME", riskRule);
            var ticker = new ConsoleMarketTicker(echoToConsole: true);

            engine.AlertRaised += (_, alert) =>
                Console.WriteLine($"  [ALERT:{alert.Category}] {alert.OrderId}: {alert.Message}");

            // 1. Pre-trade specification guard (fat-finger order rejected cleanly)
            Console.WriteLine("--- 1. Pre-Trade Specification Guard ---");
            try
            {
                var fatFinger = new LimitOrder(
                    "ORD-BAD", "TRD-09", "ACME", OrderSide.Buy, new PriceLevel(100.00m), new QuantityLot(1_000));
                engine.SubmitOrder(fatFinger, ticker);
            }
            catch (OrderBookException ex)
            {
                Console.WriteLine($"  Rejected [{ex.ErrorCode}] {ex.OrderId}: {ex.Message}\n");
            }

            // 2. Seed resting liquidity (including an Iceberg sell order)
            Console.WriteLine("--- 2. Building Resting Liquidity & Iceberg Order ---");
            var askIceberg = new IcebergOrder(
                orderId: "ORD-ASK-ICE",
                traderId: "MM-ALPHA",
                symbol: "ACME",
                side: OrderSide.Sell,
                limitPrice: new PriceLevel(101.00m),
                totalQuantity: new QuantityLot(120),
                peakDisplaySize: 40);

            var askLimitTop = new LimitOrder(
                orderId: "ORD-ASK-1",
                traderId: "TRD-A1",
                symbol: "ACME",
                side: OrderSide.Sell,
                limitPrice: new PriceLevel(100.50m),
                quantity: new QuantityLot(30));

            var askLimitBack = new LimitOrder(
                orderId: "ORD-ASK-2",
                traderId: "TRD-A2",
                symbol: "ACME",
                side: OrderSide.Sell,
                limitPrice: new PriceLevel(101.00m),
                quantity: new QuantityLot(25));

            var bidResting = new LimitOrder(
                orderId: "ORD-BID-1",
                traderId: "TRD-B1",
                symbol: "ACME",
                side: OrderSide.Buy,
                limitPrice: new PriceLevel(99.50m),
                quantity: new QuantityLot(50));

            // Contravariance: ConsoleMarketTicker (IMarketDataListener<object>) passed as IMarketDataListener<IOrderBookEvent>
            engine.SubmitOrder(askLimitTop, ticker);
            engine.SubmitOrder(askIceberg, ticker);
            engine.SubmitOrder(askLimitBack, ticker);
            engine.SubmitOrder(bidResting, ticker);

            Console.WriteLine($"\n  Best Bid={engine.BestBid}, Best Ask={engine.BestAsk}, Spread={engine.Spread:0.00}\n");

            // 3. FOK atomicity rejection (asks for 300 shares @ 101.00, only 175 exist)
            Console.WriteLine("--- 3. Fill-or-Kill (FOK) Atomicity & Aggressive Sweeps ---");
            var fokTooLarge = new LimitOrder(
                "ORD-FOK-FAIL", "TRD-B2", "ACME", OrderSide.Buy, new PriceLevel(101.00m), new QuantityLot(300), OrderTimeInForce.Fok);
            engine.SubmitOrder(fokTooLarge, ticker);

            // Market sweep with slippage protection consumes ORD-ASK-1 (30 @ 100.50),
            // depletes ORD-ASK-ICE visible slice (40 @ 101.00 -> triggers replenish & queue rotation!),
            // then hits ORD-ASK-2 (20 of 25 @ 101.00) because ORD-ASK-ICE rotated behind ORD-ASK-2!
            var marketSweep = new MarketOrder(
                orderId: "ORD-MKT-1",
                traderId: "FUND-Z",
                symbol: "ACME",
                side: OrderSide.Buy,
                quantity: new QuantityLot(90),
                protectionLimitPrice: new PriceLevel(101.50m));
            engine.SubmitOrder(marketSweep, ticker);

            // Cancel the resting bid
            engine.CancelOrder("ORD-BID-1", "Strategy rebalance", ticker);

            // 4. Visible L2 Book Depth & Open Orders Iterator
            Console.WriteLine("\n--- 4. Remaining Visible L2 Ask Depth & Open Orders ---");
            foreach (MarketDepthEntry level in engine.GetVisibleDepth(OrderSide.Sell))
            {
                Console.WriteLine($"  ASK {level.Price} -> VisibleQty={level.VisibleUnits} ({level.OrderCount} orders)");
            }

            foreach (ExchangeOrder openAsk in engine.GetOpenOrdersBySide(OrderSide.Sell))
            {
                Console.WriteLine($"  Open Ask Queue: {openAsk.DescribeOrder()}");
            }

            // 5. Event-Sourced Replay & Covariant Projection Verification
            Console.WriteLine("\n--- 5. Event-Sourced Projection Replay & Analytics ---");
            IProjectionReader<object> covariantReader = engine;
            var replayed = (IReadOnlyDictionary<string, OrderSnapshot>)covariantReader.ReadProjection();

            bool allMatched = engine.All(live =>
            {
                OrderSnapshot snap = replayed[live.OrderId];
                return snap.FilledUnits == live.FilledQuantity.Units &&
                       snap.RemainingUnits == live.RemainingQuantity.Units &&
                       snap.Status == live.Status;
            });

            Console.WriteLine($"  Total Events Logged : {engine.EventStore.Count}");
            Console.WriteLine($"  Replay Parity Check : {(allMatched ? "PASS (100% deterministic match)" : "FAIL")}");
            Console.WriteLine($"  Total Trades        : {engine.Trades.Count}");
            Console.WriteLine($"  Total Volume        : {engine.Trades.Sum(t => t.Quantity.Units)} shares");
            Console.WriteLine($"  Session VWAP        : {engine.CalculateVwap():0.0000}");
            Console.WriteLine($"  Exchange Fee Revenue: {engine.CalculateTotalFeesCollected():0.0000}\n");

            Console.WriteLine("--- 6. Order Outcome Classification (Pattern Matching) ---");
            foreach (ExchangeOrder order in engine.OrderBy(o => o.CreatedSequence))
            {
                Console.WriteLine($"  {order.OrderId,-13}: {MatchingEngine.ClassifyOrderOutcome(order)}");
            }

            Console.WriteLine("\n======================================================================");
        }
    }

    #endregion
}
