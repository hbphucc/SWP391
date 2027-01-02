#!/usr/bin/env bash
# Runs uptime.sh against a server that misbehaves, with a pretend GitHub. Needs python3.
set -euo pipefail
cd "$(dirname "$0")"

python3 - <<'PYTHON' &
import collections, socket, threading, time

HEAD = "HTTP/1.1 "
ANSWERS = {
    "/works": HEAD + "200 OK\r\nContent-Length: 2\r\n\r\nok",
    "/early-hints": HEAD + "103 Early Hints\r\n\r\n" + HEAD + "200 OK\r\nContent-Length: 2\r\n\r\nok",
    "/broken": HEAD + "500 Error\r\nContent-Length: 0\r\n\r\n",
    "/asleep": HEAD + "429 Too Many Requests\r\nCf-Mitigated: challenge\r\nContent-Length: 0\r\n\r\n",
    "/limited": HEAD + "429 Too Many Requests\r\nContent-Length: 0\r\n\r\n",
    "/hangs": HEAD + "200 OK\r\nContent-Length: 9\r\n\r\nhalf",
    "/cut-short": HEAD + "200 OK\r\nContent-Length: 9\r\n\r\nhalf",
}
# What /health can say with a 200. Only the first two mean that it works.
REPORTS = {
    "/health": '{"status":"Healthy","database":"Healthy"}',
    "/spaced/health": '{ "database": "Healthy",\r\n\r\n  "status": "Healthy" }',
    "/no-database/health": '{"status":"Healthy","database":"Unhealthy"}',
    "/half-report/health": '{"status":"Healthy"}',
    "/cut/health": '{"status":"Healthy","database":"Healthy"',
    "/nested/health": '{"status":"Unhealthy","database":"Healthy","checks":[{"status":"Healthy","database":"Healthy"}]}',
    "/two-reports/health": '{"status":"Unhealthy"} {"status":"Healthy","database":"Healthy"}',
    "/list/health": '["Healthy"]',
    "/starting/health": "Starting",
    "/empty/health": "",
}
for path, body in REPORTS.items():
    ANSWERS[path] = HEAD + f"200 OK\r\nContent-Length: {len(body)}\r\n\r\n{body}"
asked = collections.Counter()

def answer(client):
    path = client.recv(4096).decode().split()[1]
    asked[path] += 1
    if path.startswith("/recovers"):
        path = "/broken" if asked[path] == 1 else "/works"
    elif path == "/breaks":
        path = "/works" if asked[path] == 1 else "/broken"
    client.sendall(ANSWERS[path].encode())
    if path == "/hangs":
        time.sleep(5)
    client.close()

server = socket.create_server(("127.0.0.1", 5199))
while True:
    threading.Thread(target=answer, args=(server.accept()[0],), daemon=True).start()
PYTHON
trap 'kill %1' EXIT
site=http://127.0.0.1:5199
for _ in $(seq 50); do curl --silent --output /dev/null "$site/works" && break; sleep 0.1; done

# Stands in for GitHub. OPEN is the number of the issue that is already open.
# shellcheck disable=SC2329 # uptime.sh calls it
gh() { if [ "$2" = list ]; then echo "$OPEN"; else echo "[$2 issue]"; fi; }
export -f gh

failed=0
# expect <paths> <open issue> <what the script must print>
expect() {
  local addresses=() path actual
  for path in $1; do addresses+=("$site$path"); done
  actual=$(OPEN=$2 TRIES=2 PAUSE=0 TIMEOUT=1 ./uptime.sh "${addresses[@]}" 2> /dev/null | sed "s|$site||")
  if [ "$actual" = "$3" ]; then echo "ok    $1"; return; fi
  printf 'WRONG %s\n  expected: %s\n  actual:   %s\n' "$1" "$3" "$actual"
  failed=1
}

expect /works "" "Everything answers."
expect /works 7 $'Everything answers.\n[close issue]'
expect /early-hints "" "Everything answers."
expect /recovers "" "Everything answers."
expect "/recovers-too /breaks" "" "Everything answers."
expect /broken "" $'/broken answered 500.\n[create issue]'
expect "/works /broken" 7 "/broken answered 500."
expect "/broken /hangs" 7 $'/broken answered 500.\n/hangs did not answer in full (curl error 28).'
# Turned away by the host: nobody knows, so no issue is opened and none is closed.
warning="::warning title=Not verified::"
asleep="$warning/asleep was not reached, because the host asks for a browser first."
limited="$warning/limited answered 429, so the host may have turned the check away."
for open in "" 7; do
  expect /asleep "$open" "$asleep"
  expect "/works /limited" "$open" "$limited"
  for report in no-database half-report cut nested two-reports list starting empty; do
    expect "/$report/health" "$open" "$warning/$report/health answered 200, but did not report that it and its database are healthy."
  done
done
expect "/limited /broken" "" "$limited"$'\n/broken answered 500.\n[create issue]'
expect /health 7 $'Everything answers.\n[close issue]'
expect /spaced/health 7 $'Everything answers.\n[close issue]'
expect /hangs 7 "/hangs did not answer in full (curl error 28)."
expect /cut-short 7 "/cut-short did not answer in full (curl error 18)."
exit $failed
