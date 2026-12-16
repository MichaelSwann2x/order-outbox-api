using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderOutbox.Core.Entities;
using OrderOutbox.Core.Exceptions;
using OrderOutbox.Core.Models;
using OrderOutbox.Core.Services;
using OrderOutbox.Infrastructure.Persistence;
using OrderOutbox.Infrastructure.Persistence.Repositories;
using Xunit;

namespace OrderOutbox.Tests;

public sealed class OrderServiceTests
{
    private static Product NewProduct(string name, string sku, decimal price, int stock) =>
        new()
        {
            Name = name,
            Sku = sku,
            Price = price,
            Stock = stock,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

    private static OrderService CreateService(AppDbContext db, FakeCacheService cache) =>
        new(
            new ProductRepository(db),
            new OrderRepository(db),
            new OutboxRepository(db),
            new UnitOfWork(db),
            cache);

    [Fact]
    public async Task CreateAsync_DecrementsStockComputesTotalAndWritesOutboxMessage()
    {
        await using var db = TestDb.Create();
        var keyboard = NewProduct("Keyboard", "KB-1", 19.99m, 10);
        var cable = NewProduct("USB cable", "CBL-1", 5.50m, 4);
        db.Products.AddRange(keyboard, cable);
        await db.SaveChangesAsync();

        var cache = new FakeCacheService();
        var service = CreateService(db, cache);

        var order = await service.CreateAsync(new CreateOrderRequest(
            "Ada Lovelace",
            new[] { new OrderItemRequest(keyboard.Id, 2), new OrderItemRequest(cable.Id, 3) }));

        Assert.Equal("Ada Lovelace", order.CustomerName);
        Assert.Equal("Pending", order.Status);
        Assert.Equal(56.48m, order.TotalAmount);
        Assert.Equal(2, order.Items.Count);
        Assert.Equal(39.98m, order.Items.Single(i => i.ProductId == keyboard.Id).LineTotal);
        Assert.Equal(16.50m, order.Items.Single(i => i.ProductId == cable.Id).LineTotal);
        Assert.StartsWith("ORD-", order.OrderNumber);

        var storedKeyboard = await db.Products.AsNoTracking().SingleAsync(p => p.Id == keyboard.Id);
        var storedCable = await db.Products.AsNoTracking().SingleAsync(p => p.Id == cable.Id);
        Assert.Equal(8, storedKeyboard.Stock);
        Assert.Equal(1, storedCable.Stock);

        var message = await db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal(OrderService.OrderPlacedEventType, message.EventType);
        Assert.Null(message.ProcessedAtUtc);
        Assert.False(message.IsDeadLettered);
        Assert.Equal(0, message.RetryCount);

        using var payload = JsonDocument.Parse(message.Payload);
        Assert.Equal(order.Id, payload.RootElement.GetProperty("orderId").GetInt32());
        Assert.Equal(order.OrderNumber, payload.RootElement.GetProperty("orderNumber").GetString());
        Assert.Equal(56.48m, payload.RootElement.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(2, payload.RootElement.GetProperty("itemCount").GetInt32());

        Assert.Contains($"products:{keyboard.Id}", cache.RemovedKeys);
        Assert.Contains($"products:{cable.Id}", cache.RemovedKeys);
        Assert.Contains("products:list:", cache.RemovedPrefixes);
    }

    [Fact]
    public async Task CreateAsync_InsufficientStock_ThrowsAndLeavesStockAndOrdersUntouched()
    {
        await using var db = TestDb.Create();
        var product = NewProduct("Lamp", "LMP-1", 30m, 2);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeCacheService());

        var exception = await Assert.ThrowsAsync<InsufficientStockException>(() =>
            service.CreateAsync(new CreateOrderRequest("Alan Turing", new[] { new OrderItemRequest(product.Id, 5) })));

        Assert.Equal(product.Id, exception.ProductId);
        Assert.Equal(2, exception.Available);
        Assert.Equal(5, exception.Requested);
        Assert.Equal(0, await db.Orders.CountAsync());
        Assert.Equal(0, await db.OutboxMessages.CountAsync());
        var stored = await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(2, stored.Stock);
    }

    [Fact]
    public async Task CreateAsync_UnknownProduct_ThrowsEntityNotFound()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeCacheService());

        await Assert.ThrowsAsync<EntityNotFoundException>(() =>
            service.CreateAsync(new CreateOrderRequest("Grace Hopper", new[] { new OrderItemRequest(404, 1) })));

        Assert.Equal(0, await db.OutboxMessages.CountAsync());
    }

    [Fact]
    public async Task CreateAsync_MergesDuplicateProductLines()
    {
        await using var db = TestDb.Create();
        var product = NewProduct("Mouse pad", "MP-1", 8m, 3);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeCacheService());
        var order = await service.CreateAsync(new CreateOrderRequest(
            "Linus Torvalds",
            new[] { new OrderItemRequest(product.Id, 1), new OrderItemRequest(product.Id, 2) }));

        var item = Assert.Single(order.Items);
        Assert.Equal(3, item.Quantity);
        Assert.Equal(24m, order.TotalAmount);
        var stored = await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(0, stored.Stock);
        var message = await db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal(1, JsonDocument.Parse(message.Payload).RootElement.GetProperty("itemCount").GetInt32());
    }

    [Theory]
    [InlineData("", 1, 1)]
    [InlineData("   ", 1, 1)]
    [InlineData("Buyer", 0, 1)]
    [InlineData("Buyer", 1, 0)]
    [InlineData("Buyer", 1, -2)]
    public async Task CreateAsync_InvalidInput_ThrowsDomainValidation(string customerName, int productId, int quantity)
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeCacheService());

        await Assert.ThrowsAsync<DomainValidationException>(() =>
            service.CreateAsync(new CreateOrderRequest(customerName, new[] { new OrderItemRequest(productId, quantity) })));
        Assert.Equal(0, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task CreateAsync_EmptyItems_ThrowsDomainValidation()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeCacheService());

        await Assert.ThrowsAsync<DomainValidationException>(() =>
            service.CreateAsync(new CreateOrderRequest("Buyer", Array.Empty<OrderItemRequest>())));
    }

    [Fact]
    public async Task GetByIdAndPaged_ReturnStoredOrdersWithItems()
    {
        await using var db = TestDb.Create();
        var first = NewProduct("Pen", "PEN-1", 2m, 20);
        var second = NewProduct("Notebook", "NB-1", 9m, 20);
        db.Products.AddRange(first, second);
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeCacheService());
        var created = await service.CreateAsync(new CreateOrderRequest(
            "Margaret Hamilton",
            new[] { new OrderItemRequest(first.Id, 3), new OrderItemRequest(second.Id, 1) }));

        var byId = await service.GetByIdAsync(created.Id);
        Assert.NotNull(byId);
        Assert.Equal(2, byId!.Items.Count);
        Assert.Equal(15m, byId.TotalAmount);

        var page = await service.GetPagedAsync(1, 10);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(1, page.TotalPages);
        Assert.Single(page.Items);
        Assert.Equal(created.OrderNumber, page.Items[0].OrderNumber);

        Assert.Null(await service.GetByIdAsync(9999));
    }
}
