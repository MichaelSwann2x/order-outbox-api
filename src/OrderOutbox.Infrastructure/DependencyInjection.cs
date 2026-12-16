using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderOutbox.Core.Interfaces;
using OrderOutbox.Core.Services;
using OrderOutbox.Infrastructure.Caching;
using OrderOutbox.Infrastructure.Messaging;
using OrderOutbox.Infrastructure.Outbox;
using OrderOutbox.Infrastructure.Persistence;
using OrderOutbox.Infrastructure.Persistence.Repositories;
using StackExchange.Redis;

namespace OrderOutbox.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings:Default is not configured.");
        }

        services.AddDbContext<AppDbContext>(options =>
            options.UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 36))));

        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<IOutboxRepository, OutboxRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<ProductService>();
        services.AddScoped<OrderService>();
        services.AddScoped<OutboxProcessor>();

        services.Configure<OutboxOptions>(configuration.GetSection("Outbox"));

        services.Configure<RedisOptions>(configuration.GetSection("Redis"));
        var redisConnection = configuration["Redis:Connection"];
        if (string.IsNullOrWhiteSpace(redisConnection))
        {
            redisConnection = "localhost:6379";
        }

        services.AddStackExchangeRedisCache(options => options.Configuration = redisConnection);
        services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var options = ConfigurationOptions.Parse(redisConnection);
            options.AbortOnConnectFail = false;
            options.ConnectTimeout = 2000;
            return ConnectionMultiplexer.Connect(options);
        });
        services.AddSingleton<ICacheService, RedisCacheService>();

        services.Configure<RabbitMqOptions>(configuration.GetSection("RabbitMq"));
        services.AddSingleton<IEventPublisher, RabbitMqEventPublisher>();

        services.AddHostedService<DatabaseInitializer>();
        return services;
    }
}
