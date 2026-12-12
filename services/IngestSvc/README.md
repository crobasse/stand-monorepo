# ingest-svc

Cross-platform .NET 8 service that watches a local capture folder for `.jpg`/`.jpeg` files, applies EXIF auto-orientation and optional cached PNG watermarks, generates a low-resolution preview, uploads `full/{key}` then `low/{key}` to S3 (RustFS / MinIO), and moves processed files safely without overwriting archives.

## Diagnostic Endpoints (internal port `8081`)

- `GET /health` — liveness probe (`200 OK`)
- `GET /ready` — readiness probe verifying watcher status, watch directory and S3 bucket reachability (`200 OK` / `503 Service Unavailable`)

## Configuration

Create `appsettings.local.json` (gitignored, loaded before environment variables) or pass environment variables using `__` as section separator:

```json
{
  "Watcher": {
    "Path": "/data/watch",
    "StandId": "stand-a",
    "ProcessedPath": "/data/processed",
    "FailedPath": "/data/failed",
    "MaxConcurrency": 4,
    "MaxFileSizeBytes": 52428800,
    "SweepIntervalMs": 1500
  },
  "Resize": {
    "MaxWidth": 800,
    "MaxHeight": 800,
    "JpegQuality": 82
  },
  "Watermark": {
    "BottomLeftPath": "/watermarks/IONIS.png",
    "BottomRightPath": "/watermarks/Ephemere_Logo_Blanc.png",
    "ScaleRatio": 0.09,
    "MarginRatioX": 0.02,
    "MarginRatioY": 0.02,
    "FullJpegQuality": 92
  },
  "Storage": {
    "Endpoint": "localhost:9000",
    "AccessKey": "photostand",
    "SecretKey": "<S3_SECRET_KEY>",
    "UseSSL": false,
    "Bucket": "photostand",
    "FullPrefix": "full",
    "LowPrefix": "low",
    "RetryInitialDelayMs": 1000,
    "RetryMaxDelayMs": 60000,
    "MaxUploadRetries": 5,
    "RequestTimeoutSeconds": 30
  }
}
```

## Run & Test

```bash
dotnet run --project src/IngestSvc
dotnet test
```
