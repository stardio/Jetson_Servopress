#!/usr/bin/env bash
set -euo pipefail

APP_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$APP_DIR"

export BACKEND_ONLY=true
export ASPNETCORE_URLS="http://0.0.0.0:5000"
export PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/snap/bin:${PATH:-}"
export LD_LIBRARY_PATH="${APP_DIR}:/usr/local/lib:/usr/lib:/usr/lib/aarch64-linux-gnu:${LD_LIBRARY_PATH:-}"

if ! ldconfig -p 2>/dev/null | grep -qE 'libsoem\.so' && [[ ! -f "${APP_DIR}/libsoem.so" && ! -f "${APP_DIR}/soem.so" ]]; then
	echo "ERROR: libsoem.so not found. Run: sudo ${APP_DIR}/setup_soem_jetson.sh" >&2
	exit 127
fi

if [[ -x "${APP_DIR}/LS_Ethercat" ]]; then
	exec "${APP_DIR}/LS_Ethercat"
fi

DOTNET_BIN="${DOTNET_BIN:-}"
if [[ -z "$DOTNET_BIN" ]]; then
	if command -v dotnet >/dev/null 2>&1; then
		DOTNET_BIN="$(command -v dotnet)"
	elif [[ -x "/usr/bin/dotnet" ]]; then
		DOTNET_BIN="/usr/bin/dotnet"
	elif [[ -x "/usr/local/bin/dotnet" ]]; then
		DOTNET_BIN="/usr/local/bin/dotnet"
	elif [[ -x "/snap/bin/dotnet" ]]; then
		DOTNET_BIN="/snap/bin/dotnet"
	else
		echo "ERROR: dotnet not found in PATH or common locations." >&2
		exit 127
	fi
fi

if [[ ! -f "${APP_DIR}/LS_Ethercat.dll" ]]; then
	echo "ERROR: neither LS_Ethercat executable nor LS_Ethercat.dll found in ${APP_DIR}" >&2
	exit 1
fi

exec "$DOTNET_BIN" LS_Ethercat.dll
