namespace OrderOutbox.Core.Models;

public sealed record ProductDto(
    int Id,
    string Name,
    string Sku,
    string? Description,
    decimal Price,
    int Stock,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public sealed record CreateProductRequest(
    string? Name,
    string? Sku,
    string? Description,
    decimal Price,
    int Stock);

public sealed record UpdateProductRequest(
    string? Name,
    string? Sku,
    string? Description,
    decimal Price,
    int Stock);

public sealed record OrderItemRequest(int ProductId, int Quantity);

public sealed record CreateOrderRequest(string? CustomerName, IReadOnlyList<OrderItemRequest>? Items);

public sealed record OrderItemDto(
    int ProductId,
    string ProductName,
    decimal UnitPrice,
    int Quantity,
    decimal LineTotal);

public sealed record OrderDto(
    int Id,
    string OrderNumber,
    string CustomerName,
    string Status,
    decimal TotalAmount,
    DateTime CreatedAtUtc,
    IReadOnlyList<OrderItemDto> Items);

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages)
{
    public static PagedResult<T> Create(IReadOnlyList<T> items, int page, int pageSize, int totalCount)
    {
        var totalPages = totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)pageSize);
        return new PagedResult<T>(items, page, pageSize, totalCount, totalPages);
    }
}
