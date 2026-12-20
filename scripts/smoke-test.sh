#!/usr/bin/env bash
# Starts an image the way the installation guide describes and checks that it really works.
set -euo pipefail
image="${1:?usage: smoke-test.sh IMAGE}"
name="emailcp-smoke-$$"
trap 'docker logs "$name" || true; docker rm -f -v "$name" >/dev/null' EXIT

docker run -d --name "$name" -p 127.0.0.1::8080 --read-only --tmpfs /tmp --cap-drop ALL \
    --security-opt no-new-privileges:true "$image" >/dev/null
url="http://$(docker port "$name" 8080/tcp | head -n1)"

for _ in $(seq 30); do
    curl -fs "$url/health" >/dev/null && break
    sleep 1
done
curl -fs "$url/health" | grep -q Healthy

docker exec "$name" emailcp healthcheck
# Hosting consoles start a shell.
docker exec "$name" sh -c "emailcp healthcheck"
docker exec "$name" emailcp user add smoke --generate | grep -q "Password:"
docker exec "$name" emailcp user list | grep -q "smoke"
curl -fs "$url/Login" | grep -q "Sign in to E-MailCP"
curl -fs "$url/site.css" | grep -q "color-scheme"
curl -fs "$url/.well-known/oauth-protected-resource/mcp" | grep -q "mail.read.*calendar.read"
test "$(curl -s -o /dev/null -w '%{http_code}' -X POST "$url/mcp")" = 401

# Users and keys must survive a restart.
docker restart "$name" >/dev/null
for _ in $(seq 30); do docker exec "$name" emailcp healthcheck 2>/dev/null && break; sleep 1; done
docker exec "$name" emailcp user list | grep -q "smoke"
echo "Smoke test passed."
