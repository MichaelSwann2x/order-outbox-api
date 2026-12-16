using OrderOutbox.Core.Entities;
using OrderOutbox.Core.Exceptions;
using OrderOutbox.Core.Interfaces;
using OrderOutbox.Core.Models;

namespace OrderOutbox.Core.Services;

public sealed class ProductService
{
    private const string ListCachePrefix = "products:list:";
    private static readonly TimeSpan ProductCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ListCacheTtl = TimeSpan.FromMinutes(2);

    private readonly IProductRepository _products;
    private readonly ICacheService _cache;
    private readonly IUnitOfWork _unitOfWork;

    public ProductService(IProductRepository products, ICacheService cache, IUnitOfWork unitOfWork)
    {
        _products = products;
        _cache = cache;
        _unitOfWork = unitOfWork;
    }

    public async Task<PagedResult<ProductDto>> GetPagedAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        if (page < 1)
        {
            throw new DomainValidationException("Page must be 1 or greater.");
        }

        if (pageSize is < 1 or > 100)
        {
            throw new DomainValidationException("Page size must be between 1 and 100.");
        }

        var cacheKey = $"{ListCachePrefix}{page}:{pageSize}";
        var cached = await _cache.GetAsync<PagedResult<ProductDto>>(cacheKey, cancellationToken);
        if (cached is not null)
        {
            return cached;
        }

        var products = await _products.GetPagedAsync(page, pageSize, cancellationToken);
        var totalCount = await _products.CountAsync(cancellationToken);
        var result = PagedResult<ProductDto>.Create(products.Select(ToDto).ToList(), page, pageSize, totalCount);
        await _cache.SetAsync(cacheKey, result, ListCacheTtl, cancellationToken);
        return result;
    }

    public async Task<ProductDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var cacheKey = ProductCacheKey(id);
        var cached = await _cache.GetAsync<ProductDto>(cacheKey, cancellationToken);
        if (cached is not null)
        {
            return cached;
        }

        var product = await _products.GetByIdAsync(id, cancellationToken);
        if (product is null)
        {
            return null;
        }

        var dto = ToDto(product);
        await _cache.SetAsync(cacheKey, dto, ProductCacheTtl, cancellationToken);
        return dto;
    }

    public async Task<ProductDto> CreateAsync(CreateProductRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = ValidateName(request.Name);
        var sku = ValidateSku(request.Sku);
        ValidatePriceAndStock(request.Price, request.Stock);
        var description = NormalizeDescription(request.Description);

        var existing = await _products.GetBySkuAsync(sku, cancellationToken);
        if (existing is not null)
        {
            throw new DuplicateSkuException(sku);
        }

        var now = DateTime.UtcNow;
        var product = new Product
        {
            Name = name,
            Sku = sku,
            Description = description,
            Price = request.Price,
            Stock = request.Stock,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        await _products.AddAsync(product, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        await _cache.RemoveByPrefixAsync(ListCachePrefix, cancellationToken);
        return ToDto(product);
    }

    public async Task<ProductDto> UpdateAsync(int id, UpdateProductRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var product = await _products.GetByIdAsync(id, cancellationToken)
            ?? throw new EntityNotFoundException("Product", id);

        var name = ValidateName(request.Name);
        var sku = ValidateSku(request.Sku);
        ValidatePriceAndStock(request.Price, request.Stock);
        var description = NormalizeDescription(request.Description);

        var existing = await _products.GetBySkuAsync(sku, cancellationToken);
        if (existing is not null && existing.Id != id)
        {
            throw new DuplicateSkuException(sku);
        }

        product.Name = name;
        product.Sku = sku;
        product.Description = description;
        product.Price = request.Price;
        product.Stock = request.Stock;
        product.UpdatedAtUtc = DateTime.UtcNow;

        _products.Update(product);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        await _cache.RemoveAsync(ProductCacheKey(id), cancellationToken);
        await _cache.RemoveByPrefixAsync(ListCachePrefix, cancellationToken);
        return ToDto(product);
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var product = await _products.GetByIdAsync(id, cancellationToken)
            ?? throw new EntityNotFoundException("Product", id);

        _products.Remove(product);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        await _cache.RemoveAsync(ProductCacheKey(id), cancellationToken);
        await _cache.RemoveByPrefixAsync(ListCachePrefix, cancellationToken);
    }

    private static string ProductCacheKey(int id) => $"products:{id}";

    private static string ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new DomainValidationException("Product name is required.");
        }

        var trimmed = name.Trim();
        if (trimmed.Length > 200)
        {
            throw new DomainValidationException("Product name must be 200 characters or fewer.");
        }

        return trimmed;
    }

    private static string ValidateSku(string? sku)
    {
        if (string.IsNullOrWhiteSpace(sku))
        {
            throw new DomainValidationException("Product SKU is required.");
        }

        var trimmed = sku.Trim();
        if (trimmed.Length > 64)
        {
            throw new DomainValidationException("Product SKU must be 64 characters or fewer.");
        }

        return trimmed;
    }

    private static void ValidatePriceAndStock(decimal price, int stock)
    {
        if (price < 0)
        {
            throw new DomainValidationException("Product price cannot be negative.");
        }

        if (stock < 0)
        {
            throw new DomainValidationException("Product stock cannot be negative.");
        }
    }

    private static string? NormalizeDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var trimmed = description.Trim();
        if (trimmed.Length > 2000)
        {
            throw new DomainValidationException("Product description must be 2000 characters or fewer.");
        }

        return trimmed;
    }

    private static ProductDto ToDto(Product product) =>
        new(
            product.Id,
            product.Name,
            product.Sku,
            product.Description,
            product.Price,
            product.Stock,
            product.CreatedAtUtc,
            product.UpdatedAtUtc);
}
