#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$SCRIPT_DIR"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "[ERROR] dotnet command not found. Please install .NET 10 SDK." >&2
  exit 1
fi

DECISION_URL="${DECISION_URL:-http://localhost:5000}"

echo "=================================================="
echo "  Decision Studio Web GUI"
echo "  URL: $DECISION_URL"
echo "=================================================="
echo ""

exec dotnet run --project ./src/Decision.Web -- --urls "$DECISION_URL" "$@"
