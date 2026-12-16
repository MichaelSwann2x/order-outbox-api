using Microsoft.EntityFrameworkCore;
using OrderOutbox.Core.Entities;
using OrderOutbox.Core.Interfaces;

namespace OrderOutbox.Infrastructure.Persistence.Repositories;

public sealed class OutboxRepository : IOutboxRepository
{
    private readonly AppDbContext _dbContext;

    public OutboxRepository(AppDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task AddAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        await _dbContext.OutboxMessages.AddAsync(message, cancellationToken);
    }

    public async Task<IReadOnlyList<OutboxMessage>> GetPendingAsync(int batchSize, CancellationToken cancellationToken = default)
    {
        return await _dbContext.OutboxMessages
            .Where(message => message.ProcessedAtUtc == null && !message.IsDeadLettered)
            .OrderBy(message => message.CreatedAtUtc)
            .ThenBy(message => message.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    public void Update(OutboxMessage message) => _dbContext.OutboxMessages.Update(message);
}
