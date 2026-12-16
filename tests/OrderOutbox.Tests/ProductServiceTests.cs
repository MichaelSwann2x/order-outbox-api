using Microsoft.EntityFrameworkCore;
using NSubstitute;
using OrderOutbox.Core.Entities;
using OrderOutbox.Core.Exceptions;
using OrderOutbox.Core.Interfaces;
using OrderOutbox.Core.Models;
using OrderOutbox.Core.Services;
using OrderOutbox.Infrastructure.Persistence;
using OrderOutbox.Infrastructure.Persistence.Repositories;
using Xunit;

namespace OrderOutbox.Tests;

public sealed class ProductServiceTests
{
    [Fact]
    public async Task GetByIdAsync_CacheHit_ReturnsCachedProductWithoutRepositoryCall()
    {
        var repository = Substitute.For<IProductRepository>();
        var cache = Substitute.For<ICacheService>();
        var unitOfWork = Substitute.For<IUnitOfWork>();
        var cached = new ProductDto(7, "Cached mouse", "SKU-7", null, 12.5m, 3, DateTime.UtcNow, DateTime.UtcNow);
        cache.GetAsync<ProductDto>("products:7", Arg.Any<CancellationToken>()).Returns(cached);

        var service = new ProductService(repository, cache, unitOfWork);
        var result = await service.GetByIdAsync(7);

        Assert.NotNull(result);
        Assert.Equal("Cached mouse", result!.Name);
        await repository.DidNotReceive().GetByIdAsync(7, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetByIdAsync_CacheMiss_LoadsFromRepositoryAndStoresInCache()
    {
        await using var db = TestDb.Create();
        var product = new Product
        {
            Name = "Monitor",
            Sku = "MON-1",
            Price = 199m,
            Stock = 4,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var cache = new FakeCacheService();
        var service = new ProductService(
            new ProductRepository(db),
            cache,
            new UnitOfWork(db));

        var result = await service.GetByIdAsync(product.Id);

        Assert.NotNull(result);
        Assert.Equal("Monitor", result!.Name);
        Assert.True(cache.ContainsKey($"products:{product.Id}"));
    }

    [Fact]
    public async Task UpdateAsync_EvictsProductAndListCaches()
    {
        await using var db = TestDb.Create();
        var product = new Product
        {
            Name = "Old name",
            Sku = "SKU-1",
            Price = 10m,
            Stock = 5,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        var cache = new FakeCacheService();
        await cache.SetAsync($"products:{product.Id}", new ProductDto(product.Id, product.Name, product.Sku, null, product.Price, product.Stock, product.CreatedAtUtc, product.UpdatedAtUtc));
        await cache.SetAsync("products:list:1:20", PagedResult<ProductDto>.Create(Array.Empty<ProductDto>(), 1, 20, 0));

        var service = new ProductService(new ProductRepository(db), cache, new UnitOfWork(db));
        var updated = await service.UpdateAsync(
            product.Id,
            new UpdateProductRequest("New name", "SKU-1", "Desk lamp", 15m, 9));

        Assert.Equal("New name", updated.Name);
        Assert.Equal(15m, updated.Price);
        Assert.False(cache.ContainsKey($"products:{product.Id}"));
        Assert.False(cache.ContainsKey("products:list:1:20"));
        Assert.Contains($"products:{product.Id}", cache.RemovedKeys);
        Assert.Contains("products:list:", cache.RemovedPrefixes);

        var stored = await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal("New name", stored.Name);
        Assert.Equal(9, stored.Stock);
    }

    [Fact]
    public async Task CreateAsync_DuplicateSku_ThrowsDuplicateSkuException()
    {
        await using var db = TestDb.Create();
        db.Products.Add(new Product
        {
            Name = "Existing",
            Sku = "DUP-1",
            Price = 1m,
            Stock = 1,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var cache = new FakeCacheService();
        var service = new ProductService(new ProductRepository(db), cache, new UnitOfWork(db));

        var exception = await Assert.ThrowsAsync<DuplicateSkuException>(() =>
            service.CreateAsync(new CreateProductRequest("Other", "DUP-1", null, 2m, 1)));
        Assert.Equal("DUP-1", exception.Sku);
        Assert.Equal(1, await db.Products.CountAsync());
    }

    [Fact]
    public async Task GetPagedAsync_UsesListCacheAndInvalidatesOnCreate()
    {
        await using var db = TestDb.Create();
        db.Products.Add(new Product
        {
            Name = "First",
            Sku = "SKU-A",
            Price = 5m,
            Stock = 2,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var cache = new FakeCacheService();
        var service = new ProductService(new ProductRepository(db), cache, new UnitOfWork(db));

        var firstPage = await service.GetPagedAsync(1, 20);
        Assert.Equal(1, firstPage.TotalCount);
        Assert.True(cache.ContainsKey("products:list:1:20"));

        db.Products.Add(new Product
        {
            Name = "Second",
            Sku = "SKU-B",
            Price = 6m,
            Stock = 1,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var cachedPage = await service.GetPagedAsync(1, 20);
        Assert.Equal(1, cachedPage.TotalCount);

        await service.CreateAsync(new CreateProductRequest("Third", "SKU-C", null, 7m, 3));
        var freshPage = await service.GetPagedAsync(1, 20);
        Assert.Equal(3, freshPage.TotalCount);
    }
}
