# job-svc

ASP.NET Core .NET 8 minimal API that manages print jobs: creation, status tracking via PostgreSQL `LISTEN/NOTIFY` + SSE, RabbitMQ messaging, stuck-job recovery watchdog, and photo listing/presigning from S3 (RustFS / MinIO).

## Endpoints

| Method | Route | Description |
|---|---|---|
| `GET` | `/health` | Liveness probe (`200 OK`) |
| `GET` | `/ready` | Readiness probe checking PostgreSQL, RabbitMQ, S3 bucket and `LISTEN` listener (`200` / `503`) |
| `POST` | `/jobs` | Create a print job (validates `full/*.jpg`, copy count `1..100`, `ticketNumber >= 1`) |
| `GET` | `/jobs` | Paginated list of non-archived jobs (`status`, `limit` 1..100, `offset`, `sort=status`) |
| `GET` | `/jobs/{jobId}` | Job details with ordered photos, presigned `url` and `thumbnailUrl` (`low/`) |
| `PATCH` | `/jobs/{jobId}/archive` | Archive a job and broadcast status update via `pg_notify` |
| `GET` | `/jobs/{jobId}/stream` | Real-time SSE status stream with 15s keepalive heartbeats |
| `GET` | `/photos` | Paginated `low/` photos ordered by `LastModified` DESC with presigned URLs |

Swagger UI is enabled **in `Development` only** (`/`).

## Configuration

Create `appsettings.local.json` (gitignored, loaded before environment variables) or set environment variables using `__` as section separator:

```json
{
  "ConnectionStrings": {
    "Postgres": "Host=localhost;Port=5432;Database=photostand;Username=photostand;Password=<POSTGRES_PASSWORD>"
  },
  "RabbitMq": {
    "Uri": "amqp://photostand:<RABBITMQ_PASS>@localhost:5672"
  },
  "MinIO": {
    "Endpoint": "localhost:9000",
    "PublicEndpoint": "localhost",
    "AccessKey": "photostand",
    "SecretKey": "<S3_SECRET_KEY>",
    "UseSSL": false,
    "Bucket": "photostand",
    "RequestTimeoutSeconds": 15,
    "PresignedUrlExpirySeconds": 3600
  }
}
```

## Run & Test

```bash
dotnet run --project src/JobSvc
dotnet test
```
