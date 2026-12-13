#!/bin/sh
# Checks the response headers of the web image. Usage: check-headers.sh http://localhost:8080 <existing /assets/ file>
# The container needs the files /usr/share/nginx/html/club/logo.png, club/config.json and club/help/test.md (a club's mount; the CI step creates them).
set -eu
BASE=${1:?base url}; ASSET=${2:?path of an existing file below /assets/}
bad=0
check() { # path, status, header, expected value (case-insensitive, empty = header must be absent)
  out=$(curl -s -o /dev/null -D - "$BASE$1" | tr -d '\r')
  status=$(printf %s "$out" | sed -n '1s/^HTTP[^ ]* \([0-9]*\).*/\1/p')
  value=$(printf %s "$out" | sed -n "s/^$3: *//Ip" | head -n1)
  if [ "$status" = "$2" ] && [ "$(printf %s "$value" | tr 'A-Z' 'a-z')" = "$4" ]; then echo "PASS  $1  $status  $3: ${value:--}"
  else echo "FAIL  $1  expected $2 / '$4', got $status / '$value'"; bad=1; fi
}
check /                 200 Cross-Origin-Resource-Policy same-origin
check /                 200 Cache-Control no-cache
check /config.json      200 Cross-Origin-Resource-Policy same-origin
check /config.json      200 Cache-Control no-cache
check /club/config.json 200 Cache-Control no-cache
check /club/config.json 200 Cross-Origin-Resource-Policy cross-origin
check "$ASSET"          200 Cross-Origin-Resource-Policy same-origin
check /club/logo.png    200 Cross-Origin-Resource-Policy cross-origin
check /club/help/       200 Content-Type application/json
check /club/help/       200 Cache-Control no-cache
check /club/help/test.md 200 Cache-Control no-cache
check /club/help/missing.md 404 Cross-Origin-Resource-Policy cross-origin
check /club/missing.png 404 Cross-Origin-Resource-Policy cross-origin
check /some/route       200 Cross-Origin-Resource-Policy same-origin
exit $bad
