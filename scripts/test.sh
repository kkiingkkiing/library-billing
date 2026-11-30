#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
if [ -d .tools/browsers ]; then
  export PLAYWRIGHT_BROWSERS_PATH="$PWD/.tools/browsers"
fi
test_python=${PROJECT_LIB_TEST_PYTHON:-.venv/bin/python}
exec "$test_python" -m pytest "$@"
