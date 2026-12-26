#!/bin/sh
set -efu
fail() { printf '%s\n' "FlexGet web startup: $1" >&2; exit 1; }
FLEXGET_TLS_ENABLED=${FLEXGET_TLS_ENABLED:-false}
FLEXGET_HSTS_ENABLED=${FLEXGET_HSTS_ENABLED:-false}
case "$FLEXGET_TLS_ENABLED" in true|false) ;; *) fail 'FLEXGET_TLS_ENABLED must be true or false.' ;; esac
case "$FLEXGET_HSTS_ENABLED" in true|false) ;; *) fail 'FLEXGET_HSTS_ENABLED must be true or false.' ;; esac

# This file is generated from IP/CIDR tokens only, never arbitrary Nginx directives.
: > /etc/nginx/flexget-trusted-proxies.conf
for peer in ${FLEXGET_TRUSTED_PROXIES:-}; do
    case "$peer" in *[!0-9a-fA-F:./]*|0.0.0.0/0|::/0) fail 'FLEXGET_TRUSTED_PROXIES must contain explicit IP addresses or restricted CIDRs.' ;; esac
    case "$peer" in */*)
        prefix=${peer##*/}
        case "$prefix" in ''|*[!0-9]*) fail 'Invalid trusted proxy CIDR prefix.' ;; esac
        [ "$prefix" -gt 0 ] || fail 'Trusting every proxy address is not allowed.'
    ;; esac
    printf '%s 1;\n' "$peer" >> /etc/nginx/flexget-trusted-proxies.conf
done
FLEXGET_MAIN_LISTEN=80
FLEXGET_CERT_SETTINGS=
FLEXGET_REDIRECT_SERVER=
if [ "$FLEXGET_TLS_ENABLED" = true ]; then
    cert=${FLEXGET_TLS_CERT_PATH:-/etc/nginx/certs/tls.crt}
    key=${FLEXGET_TLS_KEY_PATH:-/etc/nginx/certs/tls.key}
    for path in "$cert" "$key"; do
        case "$path" in /*) ;; *) fail 'TLS certificate and key paths must be absolute container paths.' ;; esac
        case "$path" in *[!a-zA-Z0-9_./-]*) fail 'TLS container paths contain unsupported characters.' ;; esac
        [ -f "$path" ] && [ -r "$path" ] || fail 'TLS is enabled but the certificate or private key is missing or unreadable.'
    done
    openssl x509 -in "$cert" -noout -checkend 0 >/dev/null 2>&1 || fail 'TLS certificate is invalid or expired.'
    openssl verify -CAfile "$cert" -partial_chain -purpose sslserver "$cert" >/dev/null 2>&1 || fail 'TLS certificate is not currently valid for server use.'
    openssl pkey -in "$key" -passin pass: -noout -check >/dev/null 2>&1 || fail 'TLS private key is invalid or encrypted; an unencrypted PEM key is required.'
    cert_public=$(openssl x509 -in "$cert" -pubkey -noout 2>/dev/null)
    key_public=$(openssl pkey -in "$key" -passin pass: -pubout 2>/dev/null)
    [ "$cert_public" = "$key_public" ] || fail 'TLS certificate and private key do not match.'
    port=${FLEXGET_HTTPS_PORT:-8443}
    case "$port" in ''|*[!0-9]*) fail 'FLEXGET_HTTPS_PORT must be a port number.' ;; esac
    [ "$port" -ge 1 ] && [ "$port" -le 65535 ] || fail 'FLEXGET_HTTPS_PORT must be between 1 and 65535.'
    FLEXGET_MAIN_LISTEN='443 ssl'
    FLEXGET_CERT_SETTINGS="ssl_certificate $cert; ssl_certificate_key $key; ssl_protocols TLSv1.2 TLSv1.3;"
    FLEXGET_REDIRECT_SERVER=$(cat <<EOF
server {
    listen 80;
    server_name _;
    access_log /var/log/nginx/access.log flexget_safe if=\$flexget_log_request;
    resolver 127.0.0.11 valid=10s ipv6=off;
    set \$api_upstream flexget-api:8080;
    location = /healthz { access_log off; proxy_pass http://\$api_upstream/healthz; }
    location / { return 308 https://\$host:$port\$request_uri; }
}
EOF
)
fi
export FLEXGET_MAIN_LISTEN FLEXGET_CERT_SETTINGS FLEXGET_REDIRECT_SERVER FLEXGET_HSTS_ENABLED
envsubst '${FLEXGET_MAIN_LISTEN} ${FLEXGET_CERT_SETTINGS} ${FLEXGET_REDIRECT_SERVER} ${FLEXGET_HSTS_ENABLED}' \
    < /etc/flexget/nginx.conf.template > /etc/nginx/conf.d/default.conf
nginx -t >/dev/null 2>&1 || fail 'Generated Nginx configuration is invalid; check trusted proxy IP/CIDR entries and TLS settings.'
printf '%s\n' 'FlexGet web startup: configuration validated.'
