#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
export DOTNET_CLI_HOME="$PWD/.tools/dotnet-home"
export NUGET_PACKAGES="$PWD/.tools/nuget"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
billing_dir="$PWD/billing-server/Library.Billing/data"
export BillingDatabase="${BillingDatabase:-$billing_dir/billing.db}"
if [ -z "${BillingServiceToken:-}" ]; then
  if [ ! -s "$billing_dir/.billing-service-token" ]; then
    echo 'Set BillingServiceToken to the credential configured on the library server.' >&2
    exit 1
  fi
  BillingServiceToken=$(cat "$billing_dir/.billing-service-token")
fi
export BillingServiceToken
exec .tools/dotnet/dotnet run --project billing-server/Library.Billing -- --urls http://127.0.0.1:5051
