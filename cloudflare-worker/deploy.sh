#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")"

echo "========================================================"
echo "  Cloudflare Worker + R2 Free Tier Auto-Deployer"
echo "========================================================"

if ! command -v node >/dev/null 2>&1 || ! command -v npm >/dev/null 2>&1; then
  echo "ERROR: Node.js and npm are required. Install Node.js 18+ first (https://nodejs.org)."
  exit 1
fi

echo "[1/5] Installing Wrangler CLI dependencies..."
npm install --no-fund --no-audit

echo "[2/5] Checking Cloudflare login..."
if ! npx wrangler whoami >/dev/null 2>&1; then
  echo "Opening browser to sign in to Cloudflare (or export CLOUDFLARE_API_TOKEN on headless servers)..."
  npx wrangler login
fi

BUCKET_NAME="win-auto-printer"
echo "[3/5] Ensuring Cloudflare R2 bucket '${BUCKET_NAME}' exists..."
if npx wrangler r2 bucket list 2>/dev/null | grep -q "${BUCKET_NAME}"; then
  echo "  -> R2 bucket '${BUCKET_NAME}' already exists."
else
  if ! npx wrangler r2 bucket create "${BUCKET_NAME}"; then
    echo ""
    echo "NOTE: If this is your first time using R2, enable R2 Free Tier once in the"
    echo "Cloudflare Dashboard (Storage & Databases -> R2 Object Storage), then re-run ./deploy.sh"
    exit 1
  fi
fi

# Use existing PRINT_SYNC_TOKEN if supplied, otherwise generate a fresh 64-char hex secret
if [[ -n "${PRINT_SYNC_TOKEN:-}" ]]; then
  API_TOKEN="${PRINT_SYNC_TOKEN}"
  echo "[4/5] Using provided PRINT_SYNC_TOKEN..."
else
  if command -v openssl >/dev/null 2>&1; then
    API_TOKEN="$(openssl rand -hex 32)"
  else
    API_TOKEN="$(python3 -c 'import secrets; print(secrets.token_hex(32))')"
  fi
  echo "[4/5] Generated new 64-character secret API_TOKEN."
fi

echo "[5/5] Deploying Cloudflare Worker & configuring API_TOKEN secret..."
DEPLOY_OUT="$(npx wrangler deploy 2>&1 | tee /dev/stderr)"
printf "%s" "${API_TOKEN}" | npx wrangler secret put API_TOKEN

WORKER_URL="$(printf "%s\n" "${DEPLOY_OUT}" | grep -Eo 'https://[a-zA-Z0-9._-]+\.workers\.dev' | head -n 1 || true)"

echo ""
echo "========================================================"
echo "  CLOUDFLARE DEPLOYMENT COMPLETE"
echo "========================================================"
if [[ -n "${WORKER_URL}" ]]; then
  echo "  Worker URL : ${WORKER_URL}"
else
  echo "  Worker URL : (Check output above for your https://...workers.dev URL)"
  WORKER_URL="https://win-auto-printer-sync.<your-subdomain>.workers.dev"
fi
echo "  API Token  : ${API_TOKEN}"
echo "========================================================"

if command -v curl >/dev/null 2>&1 && [[ "${WORKER_URL}" != *"<your-subdomain>"* ]]; then
  echo ""
  echo "Verifying /api/health..."
  curl -fsSL -H "Authorization: Bearer ${API_TOKEN}" "${WORKER_URL}/api/health" && echo ""
fi

echo ""
echo "NEXT STEP 1 — Run this on your USARM server:"
echo "  git clone https://github.com/lolxox-ai/win-auto-printer.git && cd win-auto-printer"
echo "  sudo ./usarm-sync/install_usarm.sh \\"
echo "    --worker-url \"${WORKER_URL}\" \\"
echo "    --api-token \"${API_TOKEN}\""
echo ""
echo "NEXT STEP 2 — Paste into Windows PrintWatcher.exe:"
echo "  [x] Enable Cloudflare R2 auto-download & post-print cloud delete"
echo "  Worker URL : ${WORKER_URL}"
echo "  API Token  : ${API_TOKEN}"
echo ""
