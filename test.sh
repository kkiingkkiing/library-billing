#!/bin/sh
set -eu
exec sh "$(dirname "$0")/scripts/test.sh" "$@"
