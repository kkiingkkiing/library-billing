#!/bin/sh
set -eu
exec sh "$(dirname "$0")/library-server/run.sh" "$@"
