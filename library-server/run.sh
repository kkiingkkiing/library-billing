#!/bin/sh
set -eu
cd "$(dirname "$0")"
python_bin="${PYTHON_BIN:-$PWD/../.venv/bin/python}"
if [ ! -x "$python_bin" ]; then
  echo 'Create .venv with python3 -m venv .venv, then install requirements-dev.txt.'
  exit 1
fi
export LIBRARY_DATABASE="${LIBRARY_DATABASE:-$PWD/backend/data/library.db}"
echo 'Open http://127.0.0.1:5050/catalog'
exec "$python_bin" -m flask --app app run --host 127.0.0.1 --port 5050
