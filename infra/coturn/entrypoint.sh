#!/bin/sh
set -eu

CONF_FILE="/tmp/turnserver.conf"
TURN_LISTENING_PORT="${TURN_LISTENING_PORT:-3478}"
TURN_TLS_LISTENING_PORT="${TURN_TLS_LISTENING_PORT:-5349}"
TURN_MIN_PORT="${TURN_MIN_PORT:-49160}"
TURN_MAX_PORT="${TURN_MAX_PORT:-49200}"
TURN_REALM="${TURN_REALM:-remotex.local}"
TURN_SHARED_SECRET="${TURN_SHARED_SECRET:-dev-only-turn-shared-secret-replace-before-prod-32b}"
TURN_EXTERNAL_IP="${TURN_EXTERNAL_IP:-}"
TURN_TLS_CERT_FILE="${TURN_TLS_CERT_FILE:-}"
TURN_TLS_KEY_FILE="${TURN_TLS_KEY_FILE:-}"
TURN_DENY_PRIVATE_PEERS="${TURN_DENY_PRIVATE_PEERS:-false}"
TURN_VERBOSE="${TURN_VERBOSE:-false}"

if [ -n "${TURN_SHARED_SECRET}" ] && [ "${#TURN_SHARED_SECRET}" -lt 24 ]; then
  echo "[RemoteX Coturn] ERROR: TURN_SHARED_SECRET must be at least 24 characters." >&2
  exit 1
fi

cat > "${CONF_FILE}" <<EOF
listening-ip=0.0.0.0
listening-port=${TURN_LISTENING_PORT}
min-port=${TURN_MIN_PORT}
max-port=${TURN_MAX_PORT}
use-auth-secret
static-auth-secret=${TURN_SHARED_SECRET}
realm=${TURN_REALM}
fingerprint
no-cli
no-multicast-peers
stale-nonce=600
simple-log
log-file=stdout
denied-peer-ip=169.254.0.0-169.254.255.255
EOF

if [ -n "${TURN_EXTERNAL_IP}" ]; then
  echo "external-ip=${TURN_EXTERNAL_IP}" >> "${CONF_FILE}"
fi

if [ "${TURN_DENY_PRIVATE_PEERS}" = "true" ]; then
  cat >> "${CONF_FILE}" <<'EOF'
denied-peer-ip=0.0.0.0-0.255.255.255
denied-peer-ip=10.0.0.0-10.255.255.255
denied-peer-ip=100.64.0.0-100.127.255.255
denied-peer-ip=127.0.0.0-127.255.255.255
denied-peer-ip=172.16.0.0-172.31.255.255
denied-peer-ip=192.168.0.0-192.168.255.255
denied-peer-ip=::1
denied-peer-ip=fc00::-fdff:ffff:ffff:ffff:ffff:ffff:ffff:ffff
denied-peer-ip=fe80::-febf:ffff:ffff:ffff:ffff:ffff:ffff:ffff
EOF
else
  # Allow loopback/bridge relay for local Docker & LAN integration validation
  echo "allow-loopback-peers" >> "${CONF_FILE}"
fi

if [ -n "${TURN_TLS_CERT_FILE}" ] && [ -n "${TURN_TLS_KEY_FILE}" ] && [ -f "${TURN_TLS_CERT_FILE}" ] && [ -f "${TURN_TLS_KEY_FILE}" ]; then
  cat >> "${CONF_FILE}" <<EOF
tls-listening-port=${TURN_TLS_LISTENING_PORT}
cert=${TURN_TLS_CERT_FILE}
pkey=${TURN_TLS_KEY_FILE}
EOF
else
  echo "no-tls" >> "${CONF_FILE}"
  echo "no-dtls" >> "${CONF_FILE}"
fi

if [ "${TURN_VERBOSE}" = "true" ]; then
  echo "Verbose" >> "${CONF_FILE}"
fi

echo "[RemoteX Coturn] Starting coturn on port ${TURN_LISTENING_PORT} (relay ${TURN_MIN_PORT}-${TURN_MAX_PORT}, realm=${TURN_REALM}, deny_private=${TURN_DENY_PRIVATE_PEERS})"
exec turnserver -c "${CONF_FILE}"
