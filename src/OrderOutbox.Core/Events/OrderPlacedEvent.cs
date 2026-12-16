namespace OrderOutbox.Core.Events;

public sealed record OrderPlacedEvent(
    int OrderId,
    string OrderNumber,
    string CustomerName,
    decimal TotalAmount,
    int ItemCount,
    DateTime OccurredAtUtc);
