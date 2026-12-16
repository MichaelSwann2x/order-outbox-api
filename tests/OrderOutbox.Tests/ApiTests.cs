using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderOutbox.Core.Models;
using OrderOutbox.Infrastructure.Persistence;
using Xunit;

namespace OrderOutbox.Tests;

public sealed class ApiTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public ApiTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static string NewSku(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..16].ToUpperInvariant();

    private async Task<ProductDto> CreateProductAsync(string name, decimal price, int stock)
    {
        var response = await _client.PostAsJsonAsync("/api/products", new
        {
            name,
            sku = NewSku("SKU"),
            description = "Test product",
            price,
            stock
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var product = await response.Content.ReadFromJsonAsync<ProductDto>();
        Assert.NotNull(product);
        return product!;
    }

    [Fact]
    public async Task HealthEndpoints_ReturnHealthy()
    {
        var live = await _client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Contains("Healthy", await live.Content.ReadAsStringAsync());

        var ready = await _client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Contains("Healthy", await ready.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Products_CrudFlow_WorksEndToEnd()
    {
        var sku = NewSku("CRUD");
        var createResponse = await _client.PostAsJsonAsync("/api/products", new
        {
            name = "Keyboard",
            sku,
            description = "Mechanical keyboard",
            price = 79.50m,
            stock = 8
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<ProductDto>();
        Assert.NotNull(created);
        Assert.Equal(sku, created!.Sku);
        Assert.True(created.Id > 0);
        Assert.NotNull(createResponse.Headers.Location);
        Assert.EndsWith($"/{created.Id}", createResponse.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);

        var getResponse = await _client.GetAsync($"/api/products/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var fetched = await getResponse.Content.ReadFromJsonAsync<ProductDto>();
        Assert.Equal("Keyboard", fetched!.Name);

        var list = await _client.GetFromJsonAsync<PagedResult<ProductDto>>("/api/products?page=1&pageSize=100");
        Assert.NotNull(list);
        Assert.Contains(list!.Items, product => product.Id == created.Id);

        var updateResponse = await _client.PutAsJsonAsync($"/api/products/{created.Id}", new
        {
            name = "Keyboard Pro",
            sku,
            description = "Mechanical keyboard",
            price = 89.00m,
            stock = 6
        });
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await updateResponse.Content.ReadFromJsonAsync<ProductDto>();
        Assert.Equal("Keyboard Pro", updated!.Name);
        Assert.Equal(89.00m, updated.Price);

        var deleteResponse = await _client.DeleteAsync($"/api/products/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var missing = await _client.GetAsync($"/api/products/{created.Id}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var deleteMissing = await _client.DeleteAsync($"/api/products/{created.Id}");
        Assert.Equal(HttpStatusCode.NotFound, deleteMissing.StatusCode);
    }

    [Fact]
    public async Task Products_InvalidRequest_ReturnsProblemDetails400()
    {
        var response = await _client.PostAsJsonAsync("/api/products", new
        {
            name = "",
            sku = NewSku("BAD"),
            price = 10m,
            stock = 1
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.NotNull(problem);
        Assert.Equal(400, problem!.Status);
        Assert.Contains("name", problem.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Products_DuplicateSku_Returns409()
    {
        var sku = NewSku("DUP");
        var first = await _client.PostAsJsonAsync("/api/products", new
        {
            name = "Lamp A",
            sku,
            price = 20m,
            stock = 2
        });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await _client.PostAsJsonAsync("/api/products", new
        {
            name = "Lamp B",
            sku,
            price = 25m,
            stock = 2
        });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Orders_Create_ReturnsCreatedPersistsOutboxAndReducesStock()
    {
        var product = await CreateProductAsync("Headphones", 25m, 10);

        var response = await _client.PostAsJsonAsync("/api/orders", new
        {
            customerName = "Grace Hopper",
            items = new[] { new { productId = product.Id, quantity = 4 } }
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<OrderDto>();
        Assert.NotNull(created);
        Assert.Equal("Grace Hopper", created!.CustomerName);
        Assert.Equal("Pending", created.Status);
        Assert.Equal(100m, created.TotalAmount);
        var item = Assert.Single(created.Items);
        Assert.Equal(4, item.Quantity);
        Assert.Equal(100m, item.LineTotal);

        var fetchedResponse = await _client.GetAsync($"/api/orders/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, fetchedResponse.StatusCode);
        var fetched = await fetchedResponse.Content.ReadFromJsonAsync<OrderDto>();
        Assert.Equal(created.OrderNumber, fetched!.OrderNumber);

        var productAfter = await _client.GetFromJsonAsync<ProductDto>($"/api/products/{product.Id}");
        Assert.Equal(6, productAfter!.Stock);

        var orders = await _client.GetFromJsonAsync<PagedResult<OrderDto>>("/api/orders?page=1&pageSize=100");
        Assert.Contains(orders!.Items, order => order.Id == created.Id);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var outboxMessage = await db.OutboxMessages
            .AsNoTracking()
            .SingleOrDefaultAsync(message =>
                message.EventType == "OrderPlaced" && message.Payload.Contains(created.OrderNumber));
        Assert.NotNull(outboxMessage);
        Assert.Null(outboxMessage!.ProcessedAtUtc);
        Assert.False(outboxMessage.IsDeadLettered);
    }

    [Fact]
    public async Task Orders_InsufficientStock_Returns409AndKeepsStock()
    {
        var product = await CreateProductAsync("Webcam", 40m, 2);

        var response = await _client.PostAsJsonAsync("/api/orders", new
        {
            customerName = "Ada Lovelace",
            items = new[] { new { productId = product.Id, quantity = 5 } }
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Equal(409, problem!.Status);
        Assert.Equal("Insufficient stock", problem.Title);

        var productAfter = await _client.GetFromJsonAsync<ProductDto>($"/api/products/{product.Id}");
        Assert.Equal(2, productAfter!.Stock);
    }

    [Fact]
    public async Task Orders_UnknownProduct_Returns404()
    {
        var response = await _client.PostAsJsonAsync("/api/orders", new
        {
            customerName = "Alan Turing",
            items = new[] { new { productId = 987654321, quantity = 1 } }
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Equal(404, problem!.Status);
    }

    [Fact]
    public async Task Orders_EmptyItems_Returns400()
    {
        var response = await _client.PostAsJsonAsync("/api/orders", new
        {
            customerName = "Linus Torvalds",
            items = Array.Empty<object>()
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Equal(400, problem!.Status);
    }

    [Fact]
    public async Task Orders_MissingId_Returns404()
    {
        var response = await _client.GetAsync("/api/orders/987654321");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
