namespace OrderOutbox.Core.Exceptions;

public sealed class DomainValidationException : Exception
{
    public DomainValidationException(string message) : base(message)
    {
    }
}

public sealed class EntityNotFoundException : Exception
{
    public EntityNotFoundException(string entityName, object key)
        : base($"{entityName} with id '{key}' was not found.")
    {
    }

    public EntityNotFoundException(string message) : base(message)
    {
    }
}

public sealed class DuplicateSkuException : Exception
{
    public DuplicateSkuException(string sku)
        : base($"A product with SKU '{sku}' already exists.")
    {
        Sku = sku;
    }

    public string Sku { get; }
}

public sealed class InsufficientStockException : Exception
{
    public InsufficientStockException(int productId, string productName, int available, int requested)
        : base($"Product '{productName}' has {available} in stock; {requested} requested.")
    {
        ProductId = productId;
        ProductName = productName;
        Available = available;
        Requested = requested;
    }

    public int ProductId { get; }
    public string ProductName { get; }
    public int Available { get; }
    public int Requested { get; }
}
