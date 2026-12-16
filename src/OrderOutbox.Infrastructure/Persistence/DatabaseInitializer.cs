using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace OrderOutbox.Infrastructure.Persistence;

public sealed class DatabaseInitializer : IHostedService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DatabaseInitializer> _logger;

    public DatabaseInitializer(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<DatabaseInitializer> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var maxAttempts = Math.Max(1, _configuration.GetValue("Database:MaxInitAttempts", 10));
        var delaySeconds = Math.Max(1, _configuration.GetValue("Database:InitRetryDelaySeconds", 3));

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                if (!dbContext.Database.IsRelational())
                {
                    await dbContext.Database.EnsureCreatedAsync(cancellationToken);
                    _logger.LogInformation("In-memory database is ready.");
                    return;
                }

                _logger.LogInformation(
                    "Applying database migrations. Attempt {Attempt} of {MaxAttempts}.",
                    attempt,
                    maxAttempts);
                await dbContext.Database.MigrateAsync(cancellationToken);
                _logger.LogInformation("Database migrations are up to date.");
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (attempt == maxAttempts)
                {
                    _logger.LogError(ex, "Database initialization failed after {MaxAttempts} attempts.", maxAttempts);
                    throw;
                }

                _logger.LogWarning(ex, "Database is not ready. Retrying in {DelaySeconds} seconds.", delaySeconds);
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
