#!/bin/sh
set -eu
test "$(id -u)" -ne 0
test -w /app/data
test -s /app/LICENSE
tr -d '\r' < /app/LICENSE | grep -Fxq "Required Notice: Copyright (c) 2026 Maksim (https://github.com/OneCodeUnit/PromoCodeBot)"
export Storage__DatabaseKeyFile=$(mktemp)
head -c 32 /dev/urandom | base64 > "$Storage__DatabaseKeyFile"
run_bot() {
  result=0
  timeout --kill-after=5s 10s dotnet PromoCodeBot.dll > "$1" 2>&1 || result=$?
  cat "$1"
  test "$result" -eq 124
  test -n "$(find /tmp/promocodebot.heartbeat -mmin -2 -print)"
}
run_bot /tmp/first.log
check_pattern='Checking [^,]+, cycle .+, attempt [0-9]+[.]'
grep -Eq "$check_pattern" /tmp/first.log
grep -Eq 'SQLite recorded retry for [^,]+, cycle .+, attempt 1[.]' /tmp/first.log
run_bot /tmp/restart.log
if grep -Eq "$check_pattern" /tmp/restart.log; then
  echo "Restart did not preserve the scheduled retry" >&2
  exit 1
fi
test -s /app/data/promocodebot.db
test "$(head -c 15 /app/data/promocodebot.db | od -An -tx1)" != " 53 51 4c 69 74 65 20 66 6f 72 6d 61 74 20 33"
