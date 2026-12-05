#!/bin/sh
# Starts the runtime as a company server. The organization's certificate and key, when mounted at
# /certs/server.crt and /certs/server.key (PEM), make the network listener speak HTTPS.
set -e
set -- --data-root /data --port 8080 --server 8443
if [ -n "$BOHM_SERVER_NAME" ]; then set -- "$@" --server-name "$BOHM_SERVER_NAME"; fi
if [ -f /certs/server.crt ] && [ -f /certs/server.key ]; then set -- "$@" --tls-cert /certs/server.crt --tls-key /certs/server.key; fi
exec /app/Bohm.Runtime.Host "$@"
