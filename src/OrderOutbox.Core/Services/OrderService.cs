using System.Text.Json;
using OrderOutbox.Core.Entities;
using OrderOutbox.Core.Enums;
using OrderOutbox.Core.Events;
using OrderOutbox.Core.Exceptions;
using OrderOutbox.Core.Interfaces;
using OrderOutbox.Core.Models;

namespace OrderOutbox.Core.Services;

public sealed class OrderService
{
    public const string OrderPlacedEventType = "OrderPlaced";
    private const string ListCachePrefix = "products:list:";
    private static readonly JsonSerializerOptions EventJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IProductRepository _products;
    private readonly IOrderRepository _orders;
    private readonly IOutboxRepository _outbox;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICacheService _cache;

    public OrderService(
        IProductRepository products,
        IOrderRepository orders,
        IOutboxRepository outbox,
        IUnitOfWork unitOfWork,
        ICacheService cache)
    {
        _products = products;
        _orders = orders;
        _outbox = outbox;
        _unitOfWork = unitOfWork;
        _cache = cache;
    }

    public async Task<PagedResult<OrderDto>> GetPagedAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        if (page < 1)
        {
            throw new DomainValidationException("Page must be 1 or greater.");
        }

        if (pageSize is < 1 or > 100)
        {
            throw new DomainValidationException("Page size must be between 1 and 100.");
        }

        var orders = await _orders.GetPagedAsync(page, pageSize, cancellationToken);
        var totalCount = await _orders.CountAsync(cancellationToken);
        return PagedResult<OrderDto>.Create(orders.Select(ToDto).ToList(), page, pageSize, totalCount);
    }

    public async Task<OrderDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var order = await _orders.GetByIdAsync(id, cancellationToken);
        return order is null ? null : ToDto(order);
    }

    public async Task<OrderDto> CreateAsync(CreateOrderRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.CustomerName))
        {
            throw new DomainValidationException("Customer name is required.");
        }

        var customerName = request.CustomerName.Trim();
        if (customerName.Length > 200)
        {
            throw new DomainValidationException("Customer name must be 200 characters or fewer.");
        }

        if (request.Items is null || request.Items.Count == 0)
        {
            throw new DomainValidationException("An order needs at least one item.");
        }

        var quantitiesByProduct = new SortedDictionary<int, int>();
        foreach (var item in request.Items)
        {
            if (item is null)
            {
                throw new DomainValidationException("Order items cannot contain null entries.");
            }

            if (item.ProductId <= 0)
            {
                throw new DomainValidationException("Product id must be greater than zero.");
            }

            if (item.Quantity <= 0)
            {
                throw new DomainValidationException("Item quantity must be greater than zero.");
            }

            var current = quantitiesByProduct.TryGetValue(item.ProductId, out var existing) ? existing : 0;
            quantitiesByProduct[item.ProductId] = checked(current + item.Quantity);
        }

        Order? order = null;
        var now = DateTime.UtcNow;

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            var orderItems = new List<OrderItem>();
            decimal total = 0m;

            foreach (var (productId, quantity) in quantitiesByProduct)
            {
                var product = await _products.GetByIdAsync(productId, token)
                    ?? throw new EntityNotFoundException("Product", productId);

                if (product.Stock < quantity)
                {
                    throw new InsufficientStockException(product.Id, product.Name, product.Stock, quantity);
                }

                product.Stock -= quantity;
                product.UpdatedAtUtc = now;
                _products.Update(product);

                total += product.Price * quantity;
                orderItems.Add(new OrderItem
                {
                    ProductId = product.Id,
                    ProductName = product.Name,
                    UnitPrice = product.Price,
                    Quantity = quantity
                });
            }

            order = new Order
            {
                OrderNumber = GenerateOrderNumber(now),
                CustomerName = customerName,
                Status = OrderStatus.Pending,
                TotalAmount = total,
                CreatedAtUtc = now,
                Items = orderItems
            };

            await _orders.AddAsync(order, token);
            await _unitOfWork.SaveChangesAsync(token);

            var placedEvent = new OrderPlacedEvent(
                order.Id,
                order.OrderNumber,
                order.CustomerName,
                order.TotalAmount,
                order.Items.Count,
                now);

            var message = new OutboxMessage
            {
                EventType = OrderPlacedEventType,
                Payload = JsonSerializer.Serialize(placedEvent, EventJsonOptions),
                CreatedAtUtc = now
            };
            await _outbox.AddAsync(message, token);
        }, cancellationToken);

        await _cache.RemoveByPrefixAsync(ListCachePrefix, cancellationToken);
        foreach (var productId in quantitiesByProduct.Keys)
        {
            await _cache.RemoveAsync($"products:{productId}", cancellationToken);
        }

        return ToDto(order!);
    }

    private static string GenerateOrderNumber(DateTime now) =>
        $"ORD-{now:yyyyMMdd}-{Guid.NewGuid():N}"[..21].ToUpperInvariant();

    private static OrderDto ToDto(Order order) =>
        new(
            order.Id,
            order.OrderNumber,
            order.CustomerName,
            order.Status.ToString(),
            order.TotalAmount,
            order.CreatedAtUtc,
            order.Items.Select(item => new OrderItemDto(
                item.ProductId,
                item.ProductName,
                item.UnitPrice,
                item.Quantity,
                item.LineTotal)).ToList());
}
