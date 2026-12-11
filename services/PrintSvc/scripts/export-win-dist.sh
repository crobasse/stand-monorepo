#!/bin/sh
set -eu

OUT_DIR="${OUT_DIR:-/out}"
mkdir -p "$OUT_DIR"

BROKER_HOST="${PRINT_BROKER_HOST:-rabbitmq.stand.local}"
BROKER_PORT="${PRINT_BROKER_PORT:-5672}"
BROKER_USER="${PRINT_BROKER_USER:-photostand}"
BROKER_PASS="${PRINT_BROKER_PASS:-}"
BROKER_EXCHANGE="${PRINT_BROKER_EXCHANGE:-photostand}"
STORAGE_ENDPOINT="${PRINT_STORAGE_ENDPOINT:-minio.stand.local:9000}"
STORAGE_ACCESS_KEY="${PRINT_STORAGE_ACCESS_KEY:-photostand}"
STORAGE_SECRET_KEY="${PRINT_STORAGE_SECRET_KEY:-}"
STORAGE_BUCKET="${PRINT_STORAGE_BUCKET:-photostand}"
STORAGE_USE_SSL="${PRINT_STORAGE_USE_SSL:-false}"
PRINTER_NAME="${PRINTER_NAME:-}"
PAPER_WIDTH="${PAPER_WIDTH_INCHES:-6.0}"
PAPER_HEIGHT="${PAPER_HEIGHT_INCHES:-4.0}"
MIN_PRINT_SECONDS="${PRINT_MIN_SECONDS_PER_COPY:-12}"

# Fail fast if credentials are missing — never fall back to insecure defaults
if [ -z "$BROKER_PASS" ]; then
  echo "ERROR: PRINT_BROKER_PASS must be set." >&2
  exit 1
fi

if [ -z "$STORAGE_SECRET_KEY" ]; then
  echo "ERROR: PRINT_STORAGE_SECRET_KEY must be set." >&2
  exit 1
fi

# Validate typed fields before passing to jq --argjson
case "$BROKER_PORT" in
  ''|*[!0-9]*)
    echo "ERROR: PRINT_BROKER_PORT must be an integer (got '$BROKER_PORT')." >&2
    exit 1
    ;;
esac

case "$STORAGE_USE_SSL" in
  true|false) ;;
  *)
    echo "ERROR: PRINT_STORAGE_USE_SSL must be 'true' or 'false' (got '$STORAGE_USE_SSL')." >&2
    exit 1
    ;;
esac

is_number() {
  printf '%s\n' "$1" | grep -Eq '^[0-9]+(\.[0-9]+)?$'
}

if ! is_number "$PAPER_WIDTH" || ! is_number "$PAPER_HEIGHT"; then
  echo "ERROR: PAPER_WIDTH_INCHES and PAPER_HEIGHT_INCHES must be positive numbers." >&2
  exit 1
fi

case "$MIN_PRINT_SECONDS" in
  ''|*[!0-9]*)
    echo "ERROR: PRINT_MIN_SECONDS_PER_COPY must be a non-negative integer (got '$MIN_PRINT_SECONDS')." >&2
    exit 1
    ;;
esac

# Clean destination directory (including dotfiles) and copy freshly built Windows binaries
find "$OUT_DIR" -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +
cp -a /dist/. "$OUT_DIR/"

# Generate injection-safe appsettings.local.json via jq
jq -n \
  --arg brokerHost "$BROKER_HOST" \
  --argjson brokerPort "$BROKER_PORT" \
  --arg brokerUser "$BROKER_USER" \
  --arg brokerPass "$BROKER_PASS" \
  --arg brokerExchange "$BROKER_EXCHANGE" \
  --arg storageEndpoint "$STORAGE_ENDPOINT" \
  --arg storageAccessKey "$STORAGE_ACCESS_KEY" \
  --arg storageSecretKey "$STORAGE_SECRET_KEY" \
  --arg storageBucket "$STORAGE_BUCKET" \
  --argjson storageUseSsl "$STORAGE_USE_SSL" \
  --arg printerName "$PRINTER_NAME" \
  --argjson paperWidth "$PAPER_WIDTH" \
  --argjson paperHeight "$PAPER_HEIGHT" \
  --argjson minPrintSeconds "$MIN_PRINT_SECONDS" \
  '{
    Broker: {
      Host: $brokerHost,
      Port: $brokerPort,
      Username: $brokerUser,
      Password: $brokerPass,
      Exchange: $brokerExchange,
      JobsQueue: "print.jobs",
      ResultsQueue: "print.status",
      PrefetchCount: 1
    },
    Storage: {
      Endpoint: $storageEndpoint,
      AccessKey: $storageAccessKey,
      SecretKey: $storageSecretKey,
      Bucket: $storageBucket,
      TempDirectory: "./tmp/",
      UseSSL: $storageUseSsl,
      RequestTimeoutSeconds: 30
    },
    Printing: {
      PrinterName: $printerName,
      PaperWidthInches: $paperWidth,
      PaperHeightInches: $paperHeight,
      JobTimeoutSeconds: 180,
      MinPrintSecondsPerCopy: $minPrintSeconds
    }
  }' > "$OUT_DIR/appsettings.local.json"

echo "PrintSvc Windows bundle exported to $OUT_DIR (Broker=${BROKER_HOST}:${BROKER_PORT}, Storage=${STORAGE_ENDPOINT})"
