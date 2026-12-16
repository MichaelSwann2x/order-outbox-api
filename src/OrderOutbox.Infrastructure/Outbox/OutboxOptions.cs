namespace OrderOutbox.Infrastructure.Outbox;

public sealed class OutboxOptions
{
    public int BatchSize { get; set; } = 20;
    public int MaxAttempts { get; set; } = 5;
    public int PollIntervalSeconds { get; set; } = 2;
}
