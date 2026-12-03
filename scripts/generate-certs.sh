#!/bin/sh
# Generează autoritatea de certificare internă și certificatele pentru TLS reciproc (mTLS):
#   - ca.crt / ca.key                         autoritatea internă (CA)
#   - inventory-service.crt / .key            certificatul de server al Inventory Service
#   - order-service.crt / .key                certificatul de client al Order Service
# Folosire: sh scripts/generate-certs.sh [director]   (implicit ./certs)
set -eu

OUT="${1:-./certs}"
DAYS=365
mkdir -p "$OUT"

if [ -f "$OUT/ca.crt" ] && [ -f "$OUT/inventory-service.crt" ] && [ -f "$OUT/order-service.crt" ]; then
  echo "Certificatele există deja în $OUT; nu se regenerează."
  exit 0
fi

if ! command -v openssl >/dev/null 2>&1; then
  # În containerul alpine folosit de docker compose, openssl se instalează la nevoie.
  apk add --no-cache openssl >/dev/null
fi

cd "$OUT"

echo "1/3 Autoritatea de certificare internă"
openssl req -x509 -newkey rsa:2048 -sha256 -days "$DAYS" -nodes \
  -keyout ca.key -out ca.crt -subj "/CN=Shop Internal CA" \
  -addext "basicConstraints=critical,CA:TRUE" \
  -addext "keyUsage=critical,keyCertSign,cRLSign" 2>/dev/null

sign() {
  name="$1"; usage="$2"
  cat > "$name.ext" <<EOF
basicConstraints=CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=$usage
subjectAltName=DNS:$name,DNS:localhost
EOF
  openssl req -newkey rsa:2048 -nodes -keyout "$name.key" -out "$name.csr" -subj "/CN=$name" 2>/dev/null
  openssl x509 -req -in "$name.csr" -CA ca.crt -CAkey ca.key -CAcreateserial \
    -out "$name.crt" -days "$DAYS" -sha256 -extfile "$name.ext" 2>/dev/null
  rm -f "$name.csr" "$name.ext"
}

echo "2/3 Certificatul de server pentru inventory-service"
sign inventory-service serverAuth

echo "3/3 Certificatul de client pentru order-service"
sign order-service clientAuth

rm -f ca.srl
# Doar pentru demonstrație: containerele .NET rulează cu un utilizator obișnuit și trebuie să poată citi cheile.
# Cheia autorității interne rămâne accesibilă doar proprietarului.
chmod 644 ./*.crt inventory-service.key order-service.key
chmod 600 ca.key

openssl verify -CAfile ca.crt inventory-service.crt order-service.crt
echo "Certificate generate în $OUT"
