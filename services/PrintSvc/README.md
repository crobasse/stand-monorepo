# print-svc

Windows service that consumes print jobs from the broker, sends them to the printer and reports status back.

## Role in the architecture

```mermaid
flowchart LR
    broker["Message broker\nqueue: print.jobs"]
    printsvc["print-svc.exe\nWindows Service"]
    storage["Object storage\nMinIO"]
    printer["Printer"]
    results["Message broker\nqueue: print.status"]
    jobsvc["job-svc"]
    db["PostgreSQL"]
    frontend["Frontend"]
 
    broker -->|consume| printsvc
    printsvc -->|download photo| storage
    printsvc -->|send to printer| printer
    printsvc -->|publish status| results
    results --> jobsvc
    jobsvc --> db
    jobsvc -->|SSE| frontend
```

## Requirements

- .NET 8 SDK
- Windows 10/11
- RabbitMQ accessible on `localhost:5672` (via Docker)
- MinIO accessible on `localhost:9000` (via Docker)
- A printer installed on the machine

> RabbitMQ and S3 (RustFS) are managed by `../../infra/docker-compose.yml`. Run `docker compose up` there first.

## Configuration

Create an `appsettings.local.json` file at the root (not committed, or override via environment variables such as `Broker__Password` / `Storage__SecretKey` — environment variables always take precedence over `appsettings.local.json`):

```json
{
  "Broker": {
    "Host": "localhost",
    "Port": 5672,
    "Username": "photostand",
    "Password": "<RABBITMQ_PASS>",
    "Exchange": "photostand",
    "JobsQueue": "print.jobs",
    "ResultsQueue": "print.status",
    "PrefetchCount": 1
  },
  "Storage": {
    "Endpoint": "localhost:9000",
    "AccessKey": "photostand",
    "SecretKey": "<S3_SECRET_KEY>",
    "Bucket": "photostand",
    "TempDirectory": "./tmp/",
    "UseSSL": false,
    "RequestTimeoutSeconds": 30
  },
  "Printing": {
    "PrinterName": "",
    "PaperWidthInches": 6.0,
    "PaperHeightInches": 4.0,
    "JobTimeoutSeconds": 180
  }
}
```

`PrinterName` empty = system default printer.

## Run in development

```bash
dotnet run --project src/PrintSvc
```

## Run tests

```bash
dotnet test
```

## Install as Windows Service

Run PowerShell as Administrator:

```powershell
.\scripts\install-windows.ps1 -BrokerHost localhost -StorageEndpoint localhost:9000
```

*(The script prompts securely for `RABBITMQ_PASS` and `S3_SECRET_KEY`, publishes a self-contained `win-x64` build and configures automatic Windows Service recovery.)*

## Message contracts

### Consumed — `print.jobs`

```json
{
  "jobId": "uuid",
  "photos": [
    {
      "photoStorageKey": "string",
      "copies": 1
    }
  ],
  "startFromIndex": 0
}
```

### Published — `print.status`

```json
{
  "jobId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
  "status": "printing|done|error",
  "printed": 1,
  "total": 3,
  "error": "string|null"
}
```

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md)
