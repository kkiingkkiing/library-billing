#!/bin/sh
# Reuse persistent project data across runs.
set -eu
cd "$(dirname "$0")"
export PYTHONPATH="$PWD/library-server${PYTHONPATH:+:$PYTHONPATH}"
export DOTNET_CLI_HOME="$PWD/.tools/dotnet-home"
export NUGET_PACKAGES="$PWD/.tools/nuget"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
.tools/dotnet/dotnet build billing-server/Library.Billing --no-restore --nologo
library_dir=${LIBRARY_DEMO_DIR:-$PWD/library-server/backend/data}
billing_dir=${LIBRARY_DEMO_DIR:-$PWD/billing-server/Library.Billing/data}
mkdir -p "$library_dir" "$billing_dir"
export LIBRARY_DATABASE="${LIBRARY_DATABASE:-$library_dir/library.db}"
export BillingDatabase="${BillingDatabase:-$billing_dir/billing.db}"
export BillingServiceToken=$(.venv/bin/python -c 'from app import create_app; print(create_app().config["BILLING_SERVICE_TOKEN"])')
export LIBRARY_DEMO_CLOCK=1
export LIBRARY_DEMO_CATALOG=1
export LibraryBaseUrl=http://127.0.0.1:5050/
export ASPNETCORE_CONTENTROOT="$PWD/billing-server/Library.Billing"
export ASPNETCORE_URLS=http://127.0.0.1:5051
library_pid=''
cleanup() {
  if [ -n "$library_pid" ]; then kill "$library_pid" 2>/dev/null || true; fi
}
trap cleanup EXIT INT TERM
.venv/bin/python -m flask --app app run --host 127.0.0.1 --port 5050 &
library_pid=$!
echo "Late Fee Calculator: http://127.0.0.1:5051/"
echo "Open http://127.0.0.1:5050/catalog — log in to manage your loans"
.tools/dotnet/dotnet billing-server/Library.Billing/bin/Debug/net10.0/Library.Billing.dll
