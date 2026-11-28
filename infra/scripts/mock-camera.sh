#!/bin/sh
set -eu

SCRIPT_DIR="$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)"
INFRA_DIR="$(CDPATH='' cd -- "$SCRIPT_DIR/.." && pwd)"
ENV_FILE="$INFRA_DIR/.env"
MOCK_PY="$INFRA_DIR/mock-camera/mock_camera.py"

# Load non-secret defaults from infra/.env when present (without executing arbitrary code)
read_env_value() {
  key="$1"
  default_val="$2"
  if [ -f "$ENV_FILE" ]; then
    val="$(awk -F= -v k="$key" '$1 == k { sub(/^[^=]*=/, ""); print; exit }' "$ENV_FILE" | tr -d '\r')"
    if [ -n "$val" ]; then
      printf '%s' "$val"
      return
    fi
  fi
  printf '%s' "$default_val"
}

STAND_ID_DEFAULT="$(read_env_value "STAND_ID" "stand-a")"
PUBLIC_HOST_DEFAULT="$(read_env_value "PUBLIC_HOST" "localhost")"
HTTP_PORT_DEFAULT="$(read_env_value "HTTP_PORT" "80")"

if [ "$HTTP_PORT_DEFAULT" = "80" ] || printf '%s' "$PUBLIC_HOST_DEFAULT" | grep -q ':'; then
  API_URL_DEFAULT="http://${PUBLIC_HOST_DEFAULT}/api"
else
  API_URL_DEFAULT="http://${PUBLIC_HOST_DEFAULT}:${HTTP_PORT_DEFAULT}/api"
fi

CAPTURE_DIR_DEFAULT="$INFRA_DIR/volumes/capture/${STAND_ID_DEFAULT}"

if command -v python3 >/dev/null 2>&1; then
  exec env \
    STAND_ID="${STAND_ID:-$STAND_ID_DEFAULT}" \
    MOCK_CAPTURE_DIR="${MOCK_CAPTURE_DIR:-$CAPTURE_DIR_DEFAULT}" \
    MOCK_CAMERA_API_URL="${MOCK_CAMERA_API_URL:-$API_URL_DEFAULT}" \
    python3 "$MOCK_PY" "$@"
fi

if command -v docker >/dev/null 2>&1; then
  exec docker compose -f "$INFRA_DIR/docker-compose.yml" \
    --profile mock-camera run --rm mock-camera "$@"
fi

echo "ERROR: Neither python3 nor docker was found in PATH." >&2
exit 1
