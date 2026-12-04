#!/bin/sh
set -e

if [ "$#" -gt 0 ]; then
  exec "$@"
fi

echo "[RemoteX Backend] Running database migrations..."
alembic upgrade head

echo "[RemoteX Backend] Starting Uvicorn ASGI server..."
if [ -n "${TLS_CERT_FILE:-}" ] && [ -n "${TLS_KEY_FILE:-}" ]; then
  exec uvicorn app.main:app --host "${HOST:-0.0.0.0}" --port "${PORT:-8000}" \
    --ssl-certfile "${TLS_CERT_FILE}" --ssl-keyfile "${TLS_KEY_FILE}"
else
  exec uvicorn app.main:app --host "${HOST:-0.0.0.0}" --port "${PORT:-8000}"
fi
