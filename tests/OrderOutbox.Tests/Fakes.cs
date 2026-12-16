using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using OrderOutbox.Core.Interfaces;
using OrderOutbox.Infrastructure.Persistence;

namespace OrderOutbox.Tests;

public sealed class FakeCacheService : ICacheService
{
    private readonly ConcurrentDictionary<string, object> _store = new();
    private readonly ConcurrentQueue<string> _removedKeys = new();
    private readonly ConcurrentQueue<string> _removedPrefixes = new();

    public IReadOnlyCollection<string> RemovedKeys => _removedKeys.ToArray();
    public IReadOnlyCollection<string> RemovedPrefixes => _removedPrefixes.ToArray();

    public bool ContainsKey(string key) => _store.ContainsKey(key);

    public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
    {
        return Task.FromResult(_store.TryGetValue(key, out var value) ? value as T : null);
    }

    public Task SetAsync<T>(
        string key,
        T value,
        TimeSpan? absoluteExpirationRelativeToNow = null,
        CancellationToken cancellationToken = default) where T : class
    {
        _store[key] = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        _store.TryRemove(key, out _);
        _removedKeys.Enqueue(key);
        return Task.CompletedTask;
    }

    public Task RemoveByPrefixAsync(string keyPrefix, CancellationToken cancellationToken = default)
    {
        foreach (var key in _store.Keys.Where(existing => existing.StartsWith(keyPrefix, StringComparison.Ordinal)).ToList())
        {
            _store.TryRemove(key, out _);
        }

        _removedPrefixes.Enqueue(keyPrefix);
        return Task.CompletedTask;
    }
}

public sealed class FakeEventPublisher : IEventPublisher
{
    private readonly List<(string EventType, string Payload)> _published = new();

    public IReadOnlyList<(string EventType, string Payload)> Published => _published;
    public Func<string, string, Exception?>? FailureFactory { get; set; }
    public int Calls { get; private set; }

    public Task PublishAsync(string eventType, string payload, CancellationToken cancellationToken = default)
    {
        Calls++;
        var failure = FailureFactory?.Invoke(eventType, payload);
        if (failure is not null)
        {
            throw failure;
        }

        _published.Add((eventType, payload));
        return Task.CompletedTask;
    }
}

internal static class TestDb
{
    public static AppDbContext Create()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"orderoutbox-tests-{Guid.NewGuid():N}")
            .Options;
        return new AppDbContext(options);
    }
}
