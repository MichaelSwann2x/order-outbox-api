namespace OrderOutbox.Infrastructure.Caching;

public sealed class RedisOptions
{
    public string Connection { get; set; } = "localhost:6379";
    public int DefaultTtlSeconds { get; set; } = 300;
}
