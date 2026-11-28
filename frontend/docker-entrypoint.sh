#!/bin/sh
set -eu

API_URL="${VITE_JOB_SERVICE_URL:-}"
REFRESH_RAW="${VITE_PHOTO_REFRESH_INTERVAL:-10000}"

case "$REFRESH_RAW" in
  ''|*[!0-9]*)
    REFRESH_INTERVAL="10000"
    ;;
  *)
    REFRESH_INTERVAL="$REFRESH_RAW"
    ;;
esac

jq -n -r \
  --arg apiUrl "$API_URL" \
  --arg refreshInterval "$REFRESH_INTERVAL" \
  '"window.__env__ = " + ({VITE_JOB_SERVICE_URL: $apiUrl, VITE_PHOTO_REFRESH_INTERVAL: $refreshInterval} | tojson) + ";"' \
  > /tmp/env-config.js

exec nginx -g "daemon off;"
