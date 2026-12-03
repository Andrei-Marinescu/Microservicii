#!/usr/bin/env bash
# Test end-to-end pe sistemul pornit cu docker compose:
# Keycloak (token) → REST Order Service → gRPC + mTLS Inventory → outbox → RabbitMQ → Payment → RabbitMQ → Order + Notification.
set -euo pipefail

KEYCLOAK=${KEYCLOAK:-http://localhost:8080}
ORDER=${ORDER:-http://localhost:5001}
PAYMENT=${PAYMENT:-http://localhost:5002}
NOTIFICATION=${NOTIFICATION:-http://localhost:5004}
MAILPIT=${MAILPIT:-http://localhost:8025}

step() { printf '\n==> %s\n' "$*"; }
fail() { printf '✗ %s\n' "$*" >&2; exit 1; }

wait_for() {
  local name=$1 url=$2
  for _ in $(seq 1 120); do
    if curl -fsS -o /dev/null "$url"; then
      echo "✓ $name"
      return 0
    fi
    sleep 2
  done
  fail "$name nu a pornit ($url)"
}

step "Aștept pornirea serviciilor"
wait_for "Keycloak" "$KEYCLOAK/realms/shop/.well-known/openid-configuration"
wait_for "Order Service" "$ORDER/health"
wait_for "Payment Service" "$PAYMENT/health"
wait_for "Notification Service" "$NOTIFICATION/health"
wait_for "Mailpit" "$MAILPIT/api/v1/messages"

step "Obțin un token de utilizator de la Keycloak (client de test e2e-tests)"
TOKEN=$(curl -fsS -X POST "$KEYCLOAK/realms/shop/protocol/openid-connect/token" \
  -d grant_type=password -d client_id=e2e-tests -d username=ana -d 'password=Parola123!' | jq -r .access_token)
[ -n "$TOKEN" ] && [ "$TOKEN" != "null" ] || fail "Nu am primit token"
echo "✓ token primit"

step "Flux OAuth 2.0 cu cod de autorizare + PKCE (clientul swagger-ui, ca în Swagger UI)"
REDIRECT="http://localhost:5001/swagger/oauth2-redirect.html"
VERIFIER=$(head -c 32 /dev/urandom | base64 | tr '+/' '-_' | tr -d '=\n')
CHALLENGE=$(printf '%s' "$VERIFIER" | openssl dgst -sha256 -binary | base64 | tr '+/' '-_' | tr -d '=\n')
JAR=$(mktemp)
# Fără code_challenge, Keycloak refuză cererea (PKCE este obligatoriu pentru acest client).
location=$(curl -s -o /dev/null -w '%{redirect_url}' -G "$KEYCLOAK/realms/shop/protocol/openid-connect/auth" \
  --data-urlencode client_id=swagger-ui --data-urlencode response_type=code --data-urlencode "scope=openid email" \
  --data-urlencode "redirect_uri=$REDIRECT")
echo "$location" | grep -q "error=" || fail "Cererea fără PKCE a fost acceptată"
echo "✓ cererea fără PKCE este refuzată"
login_page=$(curl -fsS -c "$JAR" -b "$JAR" -G "$KEYCLOAK/realms/shop/protocol/openid-connect/auth" \
  --data-urlencode client_id=swagger-ui --data-urlencode response_type=code --data-urlencode "scope=openid email" \
  --data-urlencode "redirect_uri=$REDIRECT" --data-urlencode "code_challenge=$CHALLENGE" \
  --data-urlencode code_challenge_method=S256 --data-urlencode state=e2e)
action=$(echo "$login_page" | grep -o 'action="[^"]*"' | head -1 | sed -e 's/^action="//' -e 's/"$//' -e 's/&amp;/\&/g')
[ -n "$action" ] || fail "Nu am găsit formularul de autentificare Keycloak"
location=$(curl -s -o /dev/null -w '%{redirect_url}' -c "$JAR" -b "$JAR" -X POST "$action" \
  --data-urlencode username=ana --data-urlencode 'password=Parola123!' --data-urlencode credentialId=)
code=$(echo "$location" | sed -n 's/.*[?&]code=\([^&]*\).*/\1/p')
[ -n "$code" ] || fail "Keycloak nu a întors codul de autorizare (redirect: $location)"
PKCE_TOKEN=$(curl -fsS -X POST "$KEYCLOAK/realms/shop/protocol/openid-connect/token" \
  -d grant_type=authorization_code -d client_id=swagger-ui --data-urlencode "code=$code" \
  --data-urlencode "redirect_uri=$REDIRECT" --data-urlencode "code_verifier=$VERIFIER" | jq -r .access_token)
[ -n "$PKCE_TOKEN" ] && [ "$PKCE_TOKEN" != "null" ] || fail "Schimbul codului pe token a eșuat"
curl -fsS -o /dev/null "$ORDER/api/orders" -H "Authorization: Bearer $PKCE_TOKEN" || fail "Token-ul obținut prin PKCE nu este acceptat"
echo "✓ autentificare cu cod + PKCE, token acceptat de Order Service"
rm -f "$JAR"

step "Fără token, cererea este respinsă (401)"
code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "$ORDER/api/orders" -H 'Content-Type: application/json' \
  -d '{"items":[{"productId":"P-100","quantity":1}]}')
[ "$code" = "401" ] || fail "Așteptam 401, am primit $code"
echo "✓ 401"

step "Plasez o comandă (REST → gRPC cu mTLS → outbox)"
response=$(curl -fsS -X POST "$ORDER/api/orders" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -H 'X-Correlation-Id: e2e-test-1' \
  -d '{"items":[{"productId":"P-100","quantity":1},{"productId":"P-200","quantity":2}],"customerPhone":"+40712345678"}')
echo "$response" | jq .
ORDER_ID=$(echo "$response" | jq -r .id)
AMOUNT=$(echo "$response" | jq -r .amountCents)
[ "$AMOUNT" = "60700" ] || fail "Totalul calculat din prețurile primite prin gRPC este greșit: $AMOUNT"
echo "✓ comanda $ORDER_ID, total $AMOUNT bani"

step "Aștept PaymentCompleted → comanda devine Paid"
status=""
for _ in $(seq 1 30); do
  status=$(curl -fsS "$ORDER/api/orders/$ORDER_ID" -H "Authorization: Bearer $TOKEN" | jq -r .status)
  [ "$status" = "Paid" ] && break
  sleep 2
done
[ "$status" = "Paid" ] || fail "Comanda nu a fost marcată ca plătită (stare: $status)"
echo "✓ comanda este Paid"

step "Verific plata în Payment Service"
curl -fsS "$PAYMENT/api/payments/$ORDER_ID" -H "Authorization: Bearer $TOKEN" | jq .
curl -fsS "$PAYMENT/api/payments/mode" | jq .

step "Verific email-urile trimise prin SMTP (Mailpit)"
SHORT_ID=$(echo "${ORDER_ID//-/}" | cut -c1-8 | tr '[:lower:]' '[:upper:]')
count=0
for _ in $(seq 1 20); do
  count=$(curl -fsS "$MAILPIT/api/v1/messages" | jq --arg id "$SHORT_ID" '[.messages[] | select(.Subject | contains($id))] | length')
  [ "$count" -ge 2 ] && break
  sleep 2
done
[ "$count" -ge 2 ] || fail "Așteptam 2 email-uri pentru comanda $SHORT_ID, am găsit $count"
echo "✓ $count email-uri (comandă înregistrată + plată confirmată)"

step "Stoc insuficient → 409"
code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "$ORDER/api/orders" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"items":[{"productId":"P-300","quantity":50}]}')
[ "$code" = "409" ] || fail "Așteptam 409, am primit $code"
echo "✓ 409"

step "Date invalide → 400"
code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "$ORDER/api/orders" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' -d '{"items":[]}')
[ "$code" = "400" ] || fail "Așteptam 400, am primit $code"
echo "✓ 400"

step "mTLS: fără certificat de client, Inventory Service refuză conexiunea"
NETWORK=${COMPOSE_NETWORK:-integrare-microservicii_default}
CERTS_VOLUME=${CERTS_VOLUME:-integrare-microservicii_certs}
if docker run --rm --network "$NETWORK" curlimages/curl:latest -sk --max-time 10 -o /dev/null https://inventory-service:8443/; then
  fail "Conexiunea fără certificat de client a fost acceptată"
fi
echo "✓ conexiune refuzată"

GRPCURL=(docker run --rm --network "$NETWORK" -v "$CERTS_VOLUME:/certs:ro" -v "$PWD/protos:/protos:ro"
  fullstorydev/grpcurl:latest -cacert /certs/ca.crt -cert /certs/order-service.crt -key /certs/order-service.key
  -import-path /protos -proto inventory.proto)

step "gRPC cu certificat valid, dar fără token JWT → Unauthenticated"
out=$("${GRPCURL[@]}" -d '{"product_id":"P-100"}' inventory-service:8443 inventory.v1.Inventory/GetProduct 2>&1 || true)
echo "$out"
echo "$out" | grep -q "Unauthenticated" || fail "Așteptam Unauthenticated"
echo "✓ Unauthenticated"

step "gRPC cu certificat valid și token de serviciu (client credentials) → răspuns"
SERVICE_TOKEN=$(curl -fsS -X POST "$KEYCLOAK/realms/shop/protocol/openid-connect/token" \
  -d grant_type=client_credentials -d client_id=order-service -d client_secret=order-service-secret | jq -r .access_token)
"${GRPCURL[@]}" -H "authorization: Bearer $SERVICE_TOKEN" -d '{"product_id":"P-100"}' \
  inventory-service:8443 inventory.v1.Inventory/GetProduct
echo "✓ apel gRPC autorizat"

printf '\nToate verificările end-to-end au trecut.\n'
