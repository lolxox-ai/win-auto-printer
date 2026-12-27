#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"

WATCH_DIR=""
WORKER_URL=""
API_TOKEN=""
RUN_USER="${SUDO_USER:-$(whoami)}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --watch-dir)
      WATCH_DIR="$2"
      shift 2
      ;;
    --worker-url)
      WORKER_URL="$2"
      shift 2
      ;;
    --api-token)
      API_TOKEN="$2"
      shift 2
      ;;
    --user)
      RUN_USER="$2"
      shift 2
      ;;
    *)
      echo "Unknown option: $1"
      echo "Usage: sudo ./install_usarm.sh [--watch-dir PATH] [--worker-url URL] [--api-token TOKEN] [--user LINUX_USER]"
      exit 1
      ;;
  esac
done

if [[ "${EUID}" -ne 0 ]]; then
  echo "Please run with sudo so systemd service can be installed:"
  echo "  sudo $0 $*"
  exit 1
fi

if ! command -v python3 >/dev/null 2>&1; then
  echo "ERROR: python3 is not installed. Run: sudo apt-get update && sudo apt-get install -y python3"
  exit 1
fi

USER_HOME="$(eval echo "~${RUN_USER}")"
DEFAULT_WATCH_DIR="${USER_HOME}/syncthing/to-print"

echo "========================================================"
echo "  USARM Syncthing -> Cloudflare R2 Print Sync Installer"
echo "========================================================"
echo "Service will run as Linux user: ${RUN_USER} (home: ${USER_HOME})"
echo ""

if [[ -z "${WATCH_DIR}" ]]; then
  read -r -p "Syncthing folder path to watch [${DEFAULT_WATCH_DIR}]: " INPUT_DIR
  WATCH_DIR="${INPUT_DIR:-${DEFAULT_WATCH_DIR}}"
fi

if [[ -z "${WORKER_URL}" ]]; then
  read -r -p "Cloudflare Worker URL (e.g. https://win-auto-printer-sync.xxx.workers.dev): " WORKER_URL
fi
WORKER_URL="${WORKER_URL%/}"

if [[ -z "${API_TOKEN}" ]]; then
  read -r -s -p "Cloudflare API Token: " API_TOKEN
  echo ""
fi

if [[ -z "${WORKER_URL}" || -z "${API_TOKEN}" ]]; then
  echo "ERROR: Both --worker-url and --api-token are required."
  exit 1
fi

echo ""
echo "[1/4] Testing connection to Cloudflare Worker (${WORKER_URL}/api/health)..."
python3 - "${WORKER_URL}" "${API_TOKEN}" <<'PYEOF'
import json, sys, urllib.request
url, token = sys.argv[1], sys.argv[2]
req = urllib.request.Request(
    f"{url}/api/health",
    headers={"Authorization": f"Bearer {token}", "User-Agent": "USARM-Installer/1.0"},
)
with urllib.request.urlopen(req, timeout=15) as resp:
    data = json.loads(resp.read().decode("utf-8"))
    if not data.get("ok"):
        raise SystemExit(f"Unexpected response: {data}")
    print(f"  -> Connection OK! Queue counts: {data.get('counts')}")
PYEOF

echo "[2/4] Preparing Syncthing watch folder & state directory..."
mkdir -p "${WATCH_DIR}"
STATE_DIR="${USER_HOME}/.local/share/usarm-print-sync"
mkdir -p "${STATE_DIR}"
chown -R "${RUN_USER}:${RUN_USER}" "${WATCH_DIR}" "${STATE_DIR}"

echo "[3/4] Installing daemon & /etc/usarm-print-sync/config.json..."
INSTALL_DIR="/opt/win-auto-printer/usarm-sync"
mkdir -p "${INSTALL_DIR}" /etc/usarm-print-sync
cp "${SCRIPT_DIR}/usarm_print_sync.py" "${INSTALL_DIR}/usarm_print_sync.py"
chmod 755 "${INSTALL_DIR}/usarm_print_sync.py"

CONFIG_PATH="/etc/usarm-print-sync/config.json"
python3 - "${CONFIG_PATH}" "${WATCH_DIR}" "${WORKER_URL}" "${API_TOKEN}" "${STATE_DIR}/state.json" <<'PYEOF'
import json, sys
cfg_path, watch_dir, worker_url, api_token, state_file = sys.argv[1:6]
cfg = {
    "watch_dir": watch_dir,
    "worker_url": worker_url,
    "api_token": api_token,
    "state_file": state_file,
    "extensions": ["pdf", "docx", "pptx", "xlsx", "png", "jpg", "jpeg", "txt"],
    "scan_interval": 2.0,
    "stable_seconds": 1.5,
    "recursive": False,
    "on_print_failed": "move",
}
with open(cfg_path, "w", encoding="utf-8") as f:
    json.dump(cfg, f, indent=2)
PYEOF

chown "${RUN_USER}:${RUN_USER}" "${CONFIG_PATH}"
chmod 600 "${CONFIG_PATH}"

echo "[4/4] Configuring & starting systemd service (usarm-print-sync.service)..."
cat >/etc/systemd/system/usarm-print-sync.service <<EOF
[Unit]
Description=USARM Syncthing to Cloudflare R2 Auto-Print Sync
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=${RUN_USER}
ExecStart=/usr/bin/python3 ${INSTALL_DIR}/usarm_print_sync.py --config ${CONFIG_PATH}
Restart=always
RestartSec=5

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now usarm-print-sync

echo ""
echo "========================================================"
echo "  USARM PRINT SYNC SERVICE ACTIVE!"
echo "========================================================"
echo "  Watching Syncthing folder : ${WATCH_DIR}"
echo "  Config file               : ${CONFIG_PATH}"
echo "  Live logs                 : sudo journalctl -u usarm-print-sync -f"
echo "========================================================"
systemctl --no-pager --full status usarm-print-sync | head -n 15 || true
