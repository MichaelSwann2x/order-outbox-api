using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderOutbox.Core.Interfaces;

namespace OrderOutbox.Infrastructure.Outbox;

public sealed class OutboxProcessor
{
    private readonly IOutboxRepository _outbox;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IEventPublisher _publisher;
    private readonly OutboxOptions _options;
    private readonly ILogger<OutboxProcessor> _logger;

    // Process-wide gate so concurrent polls in one process do not pick the same batch twice.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public OutboxProcessor(
        IOutboxRepository outbox,
        IUnitOfWork unitOfWork,
        IEventPublisher publisher,
        IOptions<OutboxOptions> options,
        ILogger<OutboxProcessor> logger)
    {
        _outbox = outbox;
        _unitOfWork = unitOfWork;
        _publisher = publisher;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<int> ProcessBatchAsync(CancellationToken cancellationToken = default)
    {
        if (!await Gate.WaitAsync(0, cancellationToken))
        {
            return 0;
        }

        try
        {
            var batchSize = Math.Clamp(_options.BatchSize, 1, 500);
            var maxAttempts = Math.Max(1, _options.MaxAttempts);
            var messages = await _outbox.GetPendingAsync(batchSize, cancellationToken);
            if (messages.Count == 0)
            {
                return 0;
            }

            var publishedCount = 0;
            foreach (var message in messages)
            {
                try
                {
                    await _publisher.PublishAsync(message.EventType, message.Payload, cancellationToken);
                    message.ProcessedAtUtc = DateTime.UtcNow;
                    message.Error = null;
                    publishedCount++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    message.RetryCount++;
                    message.Error = Truncate(ex.Message, 1000);
                    if (message.RetryCount >= maxAttempts)
                    {
                        message.IsDeadLettered = true;
                        _logger.LogError(
                            ex,
                            "Outbox message {MessageId} moved to the dead letter set after {Attempts} attempts.",
                            message.Id,
                            message.RetryCount);
                    }
                    else
                    {
                        _logger.LogWarning(
                            ex,
                            "Outbox message {MessageId} failed on attempt {Attempt}.",
                            message.Id,
                            message.RetryCount);
                    }
                }

                _outbox.Update(message);
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return publishedCount;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
