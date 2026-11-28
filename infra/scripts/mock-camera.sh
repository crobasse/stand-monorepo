#!/bin/sh
set -eu

SCRIPT_DIR="$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)"
INFRA_DIR="$(CDPATH='' cd -- "$SCRIPT_DIR/.." && pwd)"
ENV_FILE="$INFRA_DIR/.env"
MOCK_PY="$INFRA_DIR/mock-camera/mock_camera.py"
USB_PTP_PY="$INFRA_DIR/mock-camera/usb_ptp_camera.py"
TETHER_SH="$SCRIPT_DIR/tether-linux.sh"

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

# Detect --usb mode (creates a real Linux virtual USB PTP device visible in lsusb)
USB_MODE=0
AUTO_TETHER=0

for arg in "$@"; do
  case "$arg" in
    --usb) USB_MODE=1 ;;
    --tether) AUTO_TETHER=1 ;;
  esac
done

if [ "$USB_MODE" -eq 1 ]; then
  if [ "$(id -u)" -ne 0 ]; then
    echo "ERROR: --usb mode creates a virtual Linux USB device (dummy_hcd + FunctionFS) and requires root." >&2
    echo "Run with: sudo $0 $*" >&2
    exit 1
  fi
  if ! command -v python3 >/dev/null 2>&1; then
    echo "ERROR: python3 is required for --usb mode." >&2
    exit 1
  fi

  # Strip wrapper-only flags (--usb, --tether) before passing arguments to usb_ptp_camera.py
  set -- "$@" --__END__
  while [ "$1" != "--__END__" ]; do
    cur="$1"
    shift
    if [ "$cur" != "--usb" ] && [ "$cur" != "--tether" ]; then
      set -- "$@" "$cur"
    fi
  done
  shift # drop --__END__

  TETHER_PID=""
  # shellcheck disable=SC2329 # Invoked via trap below
  cleanup_tether() {
    if [ -n "$TETHER_PID" ]; then
      kill "$TETHER_PID" 2>/dev/null || true
      wait "$TETHER_PID" 2>/dev/null || true
    fi
  }
  trap cleanup_tether INT TERM EXIT

  if [ "$AUTO_TETHER" -eq 1 ]; then
    if ! command -v gphoto2 >/dev/null 2>&1; then
      echo "ERROR: --tether requires gphoto2 installed in PATH." >&2
      exit 1
    fi
    # Start gphoto2 tether loop shortly after the USB gadget finishes enumerating
    (
      sleep 2
      target_stand="${STAND_ID:-$STAND_ID_DEFAULT}"
      target_capture="${MOCK_CAPTURE_DIR:-$CAPTURE_DIR_DEFAULT}"
      if [ -n "${SUDO_USER:-}" ] && command -v runuser >/dev/null 2>&1; then
        exec runuser -u "$SUDO_USER" -- env PATH="$PATH" STAND_ID="$target_stand" CAPTURE_DIR="$target_capture" "$TETHER_SH"
      else
        exec env PATH="$PATH" STAND_ID="$target_stand" CAPTURE_DIR="$target_capture" "$TETHER_SH"
      fi
    ) &
    TETHER_PID="$!"
    STAND_ID="${STAND_ID:-$STAND_ID_DEFAULT}" python3 -B "$USB_PTP_PY" --initial-delay 4 "$@"
    exit $?
  fi

  STAND_ID="${STAND_ID:-$STAND_ID_DEFAULT}" python3 -B "$USB_PTP_PY" "$@"
  exit $?
fi

if command -v python3 >/dev/null 2>&1; then
  exec env \
    STAND_ID="${STAND_ID:-$STAND_ID_DEFAULT}" \
    MOCK_CAPTURE_DIR="${MOCK_CAPTURE_DIR:-$CAPTURE_DIR_DEFAULT}" \
    MOCK_CAMERA_API_URL="${MOCK_CAMERA_API_URL:-$API_URL_DEFAULT}" \
    python3 -B "$MOCK_PY" "$@"
fi

if command -v docker >/dev/null 2>&1; then
  exec docker compose -f "$INFRA_DIR/docker-compose.yml" \
    --profile mock-camera run --rm mock-camera "$@"
fi

echo "ERROR: Neither python3 nor docker was found in PATH." >&2
exit 1
