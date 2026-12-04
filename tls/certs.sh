#!/bin/sh
set -eu
cd /certs
if [ ! -f ca.pem ]; then
  openssl ecparam -name secp384r1 -genkey -noout -out ca.key
  openssl req -x509 -new -key ca.key -sha384 -days 825 -subj "/CN=dotwire local CA" -out ca.pem
  chmod 600 ca.key
  chmod 644 ca.pem
fi
for spec in "$@"; do
  name=$(echo "$spec" | cut -d: -f1)
  owner=$(echo "$spec" | cut -d: -f2)
  sans=$(echo "$spec" | cut -d: -f3-)
  [ -f "$name.pem" ] && continue
  openssl ecparam -name secp384r1 -genkey -noout -out "$name.key"
  openssl req -new -key "$name.key" -subj "/CN=$name" -out "$name.csr"
  printf 'subjectAltName=%s\n' "$sans" > "$name.ext"
  openssl x509 -req -in "$name.csr" -CA ca.pem -CAkey ca.key -CAcreateserial -sha384 -days 825 \
    -extfile "$name.ext" -out "$name.pem"
  rm "$name.csr" "$name.ext"
  chown "$owner:$owner" "$name.key" "$name.pem"
  chmod 600 "$name.key"
  chmod 644 "$name.pem"
done
