# OrderOutbox

A layered ASP.NET Core 8 backend for products and orders. MySQL 8 stores the data, Redis caches product reads, and a transactional outbox publishes order events to RabbitMQ. A separate worker drains the outbox. OpenTelemetry traces and Prometheus metrics cover request handling and delivery.

## Stack

- .NET 8 and ASP.NET Core Web API
- MySQL 8 with EF Core and Pomelo
- Redis with StackExchange.Redis
- RabbitMQ with RabbitMQ.Client
- OpenTelemetry tracing with optional OTLP export
- prometheus-net for Prometheus metrics
- xUnit tests with EF Core InMemory and WebApplicationFactory
- Docker, Docker Compose and Kubernetes manifests

## Repository layout

| Path | Purpose |
| --- | --- |
| `src/OrderOutbox.Core` | Entities, DTOs, interfaces, domain exceptions, `ProductService` and `OrderService` |
| `src/OrderOutbox.Infrastructure` | EF Core context and migrations, repositories, unit of work, Redis cache, RabbitMQ publisher, outbox processor, database initializer |
| `src/OrderOutbox.Api` | Controllers, error middleware, health checks, Swagger, metrics and tracing |
| `src/OrderOutbox.Worker` | Background worker that polls the outbox and publishes pending events |
| `tests/OrderOutbox.Tests` | Unit tests and API tests |
| `database/schema.sql` | Reference schema that matches the EF migration |
| `k8s/` | Kubernetes manifests for the full stack |
| `docker-compose.yml` | Local stack with MySQL, Redis, RabbitMQ, API and worker |

## How the order flow works

1. `POST /api/orders` loads the requested products and checks stock.
2. The service decrements stock, builds the order and totals, and saves the order. These steps share one database transaction.
3. In the same transaction, it inserts an `OutboxMessages` row with the `OrderPlaced` event and a JSON payload.
4. The worker polls pending rows, publishes each event to the durable topic exchange `orders.events` with routing key `OrderPlaced`, then marks the row processed.
5. A publish failure increments `RetryCount` and stores the error. After 5 attempts the row is marked dead-lettered and skipped.
6. Product cache keys (`products:{id}` and `products:list:{page}:{size}`) are removed after product writes and after an order changes stock.

Delivery is at least once. A process-wide gate stops two polls in one process from picking the same batch, and a worker that crashes after publishing but before saving can publish again, so consumers should handle repeated events.

Redis failures do not fail requests. The Redis cache service logs the error and lets the request read from MySQL.

Publishing is at least once. If the worker stops after publishing and before saving the processed row, the event is sent again on the next poll. Consumers should use `OrderNumber` or the order id as the idempotency key.

## API endpoints

| Method | Route | Notes |
| --- | --- | --- |
| GET | `/api/products?page=1&pageSize=20` | Paged product list. `pageSize` is capped at 100. |
| GET | `/api/products/{id}` | Returns 200 or 404. Reads from Redis when cached. |
| POST | `/api/products` | Creates a product. Returns 201 with a `Location` header. |
| PUT | `/api/products/{id}` | Updates a product. Returns 200 or 404. |
| DELETE | `/api/products/{id}` | Deletes a product. Returns 204 or 404. |
| GET | `/api/orders?page=1&pageSize=20` | Paged order list with items. |
| GET | `/api/orders/{id}` | Returns one order with items, or 404. |
| POST | `/api/orders` | Creates an order and an outbox event. Returns 201, 400, 404 or 409. |
| GET | `/health/live` | Liveness probe. |
| GET | `/health/ready` | Readiness probe. Checks database connectivity. |
| GET | `/metrics` | Prometheus metrics. |
| GET | `/swagger` | Swagger UI. |

Errors use `application/problem+json`. Insufficient stock returns 409 with a detail message. A duplicate SKU returns 409. Bad input returns 400.

Example order request:

```json
{
  "customerName": "Ada Lovelace",
  "items": [
    { "productId": 1, "quantity": 2 },
    { "productId": 2, "quantity": 1 }
  ]
}
```

Duplicate product ids in one order are merged into a single line before the stock check.

## Configuration

| Key | Default | Notes |
| --- | --- | --- |
| `ConnectionStrings:Default` | local MySQL dev string | MySQL connection string. Override with `ConnectionStrings__Default`. |
| `Redis:Connection` | `localhost:6379` | StackExchange.Redis connection string. |
| `Redis:DefaultTtlSeconds` | `300` | Fallback cache expiry. |
| `RabbitMq:Host` | `localhost` | RabbitMQ host. |
| `RabbitMq:Port` | `5672` | RabbitMQ port. |
| `RabbitMq:UserName` | `guest` | RabbitMQ user. |
| `RabbitMq:Password` | `guest` | RabbitMQ password. |
| `RabbitMq:Exchange` | `orders.events` | Durable topic exchange. |
| `RabbitMq:VirtualHost` | `/` | RabbitMQ virtual host. |
| `Outbox:BatchSize` | `20` | Messages fetched per poll. |
| `Outbox:MaxAttempts` | `5` | Attempts before a message is dead-lettered. |
| `Outbox:PollIntervalSeconds` | `2` | Worker poll interval. |
| `Otlp:Endpoint` | empty | When set, traces are exported over OTLP gRPC. |
| `Database:MaxInitAttempts` | `10` | Startup database retry count. |
| `Database:InitRetryDelaySeconds` | `3` | Delay between startup retries. |

The values in `appsettings.json` are local development defaults. Use environment variables or a secret store for any shared environment.

## Run with Docker Compose

```bash
docker compose up --build
```

This starts MySQL on port 3306, Redis on 6379, RabbitMQ on 5672 with its management UI on 15672, the API on 8080, and the worker. The API applies EF Core migrations at startup. The RabbitMQ management login is `orderuser` / `devpass`.

Useful URLs:

- Swagger UI: http://localhost:8080/swagger
- Health: http://localhost:8080/health/live and http://localhost:8080/health/ready
- Metrics: http://localhost:8080/metrics
- RabbitMQ management: http://localhost:15672

Send a sample request on a fresh database:

```bash
curl -X POST http://localhost:8080/api/products \
  -H "Content-Type: application/json" \
  -d '{"name":"Mechanical keyboard","sku":"KB-001","price":79.5,"stock":25}'

curl -X POST http://localhost:8080/api/orders \
  -H "Content-Type: application/json" \
  -d '{"customerName":"Ada Lovelace","items":[{"productId":1,"quantity":2}]}'
```

## Run locally without Docker

Start MySQL 8, Redis and RabbitMQ, then create the database and user that match the connection string:

```sql
CREATE DATABASE orderoutbox CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;
CREATE USER 'orderuser'@'%' IDENTIFIED BY 'devpass';
GRANT ALL PRIVILEGES ON orderoutbox.* TO 'orderuser'@'%';
```

Run the API and the worker in two terminals:

```bash
dotnet run --project src/OrderOutbox.Api
dotnet run --project src/OrderOutbox.Worker
```

The API listens on http://localhost:5080 with the included launch profile. The request file `order-outbox-api.http` uses that port.

Migrations run at startup. You can also apply them by hand:

```bash
dotnet tool restore
dotnet tool run dotnet-ef database update --project src/OrderOutbox.Infrastructure --startup-project src/OrderOutbox.Api
```

Add a new migration:

```bash
dotnet tool run dotnet-ef migrations add <Name> --project src/OrderOutbox.Infrastructure --startup-project src/OrderOutbox.Api --output-dir Migrations
```

## Tests

```bash
dotnet test -c Release
```

The tests run without MySQL, Redis or RabbitMQ. They cover:

- Product cache reads, list caching, cache invalidation and duplicate SKU handling.
- Order totals, stock decrements, outbox writes, duplicate line merging and failure cases.
- Outbox publishing, retries, dead-lettering, batch limits and partial failures.
- API flows through `WebApplicationFactory`: product CRUD, order creation, stock reduction, 400, 404 and 409 responses, and health checks.

## Observability

- Prometheus scrapes `/metrics`. HTTP request metrics come from prometheus-net.
- OpenTelemetry collects ASP.NET Core traces and HTTP client traces. Set `Otlp:Endpoint` to export them over OTLP gRPC.
- Logs record outbox publish results and retry warnings.

## Kubernetes

The `k8s/` folder holds the namespace, ConfigMap, secret example, MySQL StatefulSet, Redis, RabbitMQ, API Deployment and Service, and the worker Deployment.

1. Replace the placeholder values in `k8s/secret.example.yaml`. Keep it as `secret.example.yaml` or copy it to `secret.yaml` with real values. Do not commit real secrets.
2. Set the container images in `k8s/api.yaml` and `k8s/worker.yaml` to the registry paths you use.
3. Apply the folder:

```bash
kubectl apply -f k8s/
```

The worker runs as one replica. The outbox poll uses an in-process lock. If you scale the worker beyond one replica, consumers should deduplicate events by order number.

## Build images by hand

```bash
docker build -f Dockerfile -t order-outbox-api:latest .
docker build -f Dockerfile.worker -t order-outbox-worker:latest .
```

## Design notes

- The API and worker share `OrderOutbox.Infrastructure`. Only the worker runs the polling loop. The API writes outbox rows inside the order transaction.
- `OrderService` calls `IUnitOfWork.ExecuteInTransactionAsync`. On MySQL it opens a transaction, saves the order, adds the outbox row, saves again and commits. On the EF Core InMemory provider used by tests, it runs the same steps without a transaction.
- The database initializer retries migrations at startup so container orchestration has time to bring MySQL online. It uses `EnsureCreated` for the InMemory provider in tests.
- The Redis cache service catches connection and serialization errors. Reads fall back to MySQL and writes are skipped.
- The RabbitMQ publisher opens the connection and channel on first use, declares the durable topic exchange, sets persistent delivery mode and resets the connection after a failure.
- Stock is decremented through tracked entities inside the order transaction. Two concurrent orders can still overdraw stock if both read the same value under the default isolation level. Add a concurrency token to `Product` and handle `DbUpdateConcurrencyException` if you need stricter control under write contention.
