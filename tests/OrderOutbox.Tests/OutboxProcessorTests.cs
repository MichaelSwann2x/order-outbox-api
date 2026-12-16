using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderOutbox.Core.Entities;
using OrderOutbox.Infrastructure.Outbox;
using OrderOutbox.Infrastructure.Persistence;
using OrderOutbox.Infrastructure.Persistence.Repositories;
using Xunit;

namespace OrderOutbox.Tests;

public sealed class OutboxProcessorTests
{
    private static OutboxMessage NewMessage(string eventType, string payload, DateTime createdAtUtc) =>
        new()
        {
            EventType = eventType,
            Payload = payload,
            CreatedAtUtc = createdAtUtc
        };

    private static OutboxProcessor CreateProcessor(
        AppDbContext db,
        FakeEventPublisher publisher,
        int batchSize = 20,
        int maxAttempts = 5)
    {
        var options = Options.Create(new OutboxOptions
        {
            BatchSize = batchSize,
            MaxAttempts = maxAttempts,
            PollIntervalSeconds = 1
        });

        return new OutboxProcessor(
            new OutboxRepository(db),
            new UnitOfWork(db),
            publisher,
            options,
            NullLogger<OutboxProcessor>.Instance);
    }

    [Fact]
    public async Task ProcessBatchAsync_PublishesPendingMessagesAndMarksProcessed()
    {
        await using var db = TestDb.Create();
        var first = NewMessage("OrderPlaced", "{\"orderId\":1}", DateTime.UtcNow.AddMinutes(-2));
        var second = NewMessage("OrderPlaced", "{\"orderId\":2}", DateTime.UtcNow.AddMinutes(-1));
        db.OutboxMessages.AddRange(first, second);
        await db.SaveChangesAsync();

        var publisher = new FakeEventPublisher();
        var processor = CreateProcessor(db, publisher);

        var published = await processor.ProcessBatchAsync();

        Assert.Equal(2, published);
        Assert.Equal(2, publisher.Calls);
        Assert.Equal("{\"orderId\":1}", publisher.Published[0].Payload);
        Assert.Equal("{\"orderId\":2}", publisher.Published[1].Payload);
        Assert.All(publisher.Published, item => Assert.Equal("OrderPlaced", item.EventType));

        var stored = await db.OutboxMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
        Assert.All(stored, message =>
        {
            Assert.NotNull(message.ProcessedAtUtc);
            Assert.Null(message.Error);
            Assert.Equal(0, message.RetryCount);
            Assert.False(message.IsDeadLettered);
        });
    }

    [Fact]
    public async Task ProcessBatchAsync_SkipsProcessedAndDeadLetteredMessages()
    {
        await using var db = TestDb.Create();
        db.OutboxMessages.AddRange(
            new OutboxMessage
            {
                EventType = "OrderPlaced",
                Payload = "done",
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-3),
                ProcessedAtUtc = DateTime.UtcNow.AddMinutes(-2)
            },
            new OutboxMessage
            {
                EventType = "OrderPlaced",
                Payload = "dead",
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-3),
                RetryCount = 5,
                IsDeadLettered = true,
                Error = "gave up"
            },
            NewMessage("OrderPlaced", "pending", DateTime.UtcNow.AddMinutes(-1)));
        await db.SaveChangesAsync();

        var publisher = new FakeEventPublisher();
        var processor = CreateProcessor(db, publisher);

        var published = await processor.ProcessBatchAsync();

        Assert.Equal(1, published);
        var delivered = Assert.Single(publisher.Published);
        Assert.Equal("pending", delivered.Payload);
    }

    [Fact]
    public async Task ProcessBatchAsync_FailureIncrementsRetryAndStoresError()
    {
        await using var db = TestDb.Create();
        var message = NewMessage("OrderPlaced", "payload", DateTime.UtcNow);
        db.OutboxMessages.Add(message);
        await db.SaveChangesAsync();

        var publisher = new FakeEventPublisher
        {
            FailureFactory = (_, _) => new InvalidOperationException("broker is down")
        };
        var processor = CreateProcessor(db, publisher);

        var published = await processor.ProcessBatchAsync();

        Assert.Equal(0, published);
        var stored = await db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Null(stored.ProcessedAtUtc);
        Assert.Equal(1, stored.RetryCount);
        Assert.Equal("broker is down", stored.Error);
        Assert.False(stored.IsDeadLettered);

        await processor.ProcessBatchAsync();
        var afterSecond = await db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal(2, afterSecond.RetryCount);
    }

    [Fact]
    public async Task ProcessBatchAsync_DeadLettersAfterMaxAttemptsAndStopsRetrying()
    {
        await using var db = TestDb.Create();
        db.OutboxMessages.Add(new OutboxMessage
        {
            EventType = "OrderPlaced",
            Payload = "payload",
            CreatedAtUtc = DateTime.UtcNow,
            RetryCount = 2
        });
        await db.SaveChangesAsync();

        var publisher = new FakeEventPublisher
        {
            FailureFactory = (_, _) => new InvalidOperationException("still down")
        };
        var processor = CreateProcessor(db, publisher, maxAttempts: 3);

        var firstRun = await processor.ProcessBatchAsync();
        Assert.Equal(0, firstRun);
        var stored = await db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal(3, stored.RetryCount);
        Assert.True(stored.IsDeadLettered);
        Assert.Null(stored.ProcessedAtUtc);
        Assert.Equal(1, publisher.Calls);

        var secondRun = await processor.ProcessBatchAsync();
        Assert.Equal(0, secondRun);
        Assert.Equal(1, publisher.Calls);
    }

    [Fact]
    public async Task ProcessBatchAsync_ContinuesAfterSingleFailure()
    {
        await using var db = TestDb.Create();
        db.OutboxMessages.AddRange(
            NewMessage("OrderPlaced", "broken", DateTime.UtcNow.AddSeconds(-2)),
            NewMessage("OrderPlaced", "healthy", DateTime.UtcNow.AddSeconds(-1)));
        await db.SaveChangesAsync();

        var publisher = new FakeEventPublisher
        {
            FailureFactory = (_, payload) => payload == "broken" ? new InvalidOperationException("bad payload") : null
        };
        var processor = CreateProcessor(db, publisher);

        var published = await processor.ProcessBatchAsync();

        Assert.Equal(1, published);
        Assert.Equal("healthy", Assert.Single(publisher.Published).Payload);
        var stored = await db.OutboxMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(1, stored[0].RetryCount);
        Assert.Null(stored[0].ProcessedAtUtc);
        Assert.NotNull(stored[1].ProcessedAtUtc);
    }

    [Fact]
    public async Task ProcessBatchAsync_RespectsBatchSize()
    {
        await using var db = TestDb.Create();
        for (var index = 0; index < 3; index++)
        {
            db.OutboxMessages.Add(NewMessage("OrderPlaced", $"payload-{index}", DateTime.UtcNow.AddSeconds(index)));
        }
        await db.SaveChangesAsync();

        var publisher = new FakeEventPublisher();
        var processor = CreateProcessor(db, publisher, batchSize: 2);

        var firstRun = await processor.ProcessBatchAsync();
        Assert.Equal(2, firstRun);
        Assert.Equal(1, await db.OutboxMessages.CountAsync(m => m.ProcessedAtUtc == null));

        var secondRun = await processor.ProcessBatchAsync();
        Assert.Equal(1, secondRun);
        Assert.Equal(0, await db.OutboxMessages.CountAsync(m => m.ProcessedAtUtc == null));
        Assert.Equal(3, publisher.Calls);
    }

    [Fact]
    public async Task ProcessBatchAsync_EmptyQueueReturnsZero()
    {
        await using var db = TestDb.Create();
        var publisher = new FakeEventPublisher();
        var processor = CreateProcessor(db, publisher);

        var published = await processor.ProcessBatchAsync();

        Assert.Equal(0, published);
        Assert.Equal(0, publisher.Calls);
    }
}
