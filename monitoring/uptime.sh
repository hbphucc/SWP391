#!/usr/bin/env bash
# Opens the site and the backend the way a visitor does. Opens an issue when one of them is down,
# and closes it when both work again. When the host keeps the check from reaching one, nobody knows
# whether it works: that is a warning in the run, and the issue stays as it is.
# Run by .github/workflows/uptime.yml.
set -euo pipefail

title="The site is not working"
tries=${TRIES:-3} pause=${PAUSE:-30} timeout=${TIMEOUT:-90}

# What tells the host's own answers from the backend's. Nothing here is secret.
origin='^(server|retry-after|cf-ray|cf-mitigated|content-type|rndr-id|x-request-id|x-render-[a-z-]+):'

# Whether this is one complete report, and says that the backend and its database are healthy.
is_healthy() {
  jq --slurp --exit-status 'length == 1 and (.[0] | .status == "Healthy" and .database == "Healthy")' <<< "$1" > /dev/null
}

# Prints nothing when the address works. Otherwise "down" or "unknown", and why.
problem() {
  local answer headers body status
  # A server can say 200 and then never finish the page.
  answer=$(curl --silent --show-error --max-time "$timeout" --include "$1" | tr -d '\r\0') || {
    echo "down $1 did not answer in full (curl error $?)."
    return
  }
  # An early answer may come before the real one, so the body starts after the last headers.
  while [[ $answer =~ ^HTTP[^\ ]*\ 1[0-9][0-9] ]]; do answer=${answer#*$'\n\n'}; done
  headers=${answer%%$'\n\n'*}
  body=${answer#*$'\n\n'}
  status=$(sed -n '1s/^HTTP[^ ]* \([0-9]*\).*/\1/p' <<< "$headers")
  if [ "$status" = 200 ] && { [[ $1 != */health ]] || is_healthy "$body"; }; then return; fi
  { echo "$1 answered $status:"; grep -iE "$origin" <<< "$headers" || true; } >&2
  if grep -qi '^cf-mitigated: challenge' <<< "$headers"; then
    echo "unknown $1 was not reached, because the host asks for a browser first."
  elif [ "$status" = 429 ]; then
    echo "unknown $1 answered 429, so the host may have turned the check away."
  elif [ "$status" = 200 ]; then
    # The backend answers 503 when it is not healthy, so this may be a page of the host.
    echo "unknown $1 answered 200, but did not report that it and its database are healthy."
  else
    echo "down $1 answered $status."
  fi
}

# Prints the last problem of an address that fails every try. Each has its own tries, so two that
# fail in turns are not an outage.
outage() {
  local try found
  for ((try = 1; try <= tries; try++)); do
    if [ "$try" -gt 1 ]; then sleep "$pause"; fi
    found=$(problem "$1")
    if [ -z "$found" ]; then return; fi
  done
  echo "$found"
}

report=$(for address in "$@"; do outage "$address"; done)
down=$(sed -n 's/^down //p' <<< "$report")
unknown=$(sed -n 's/^unknown //p' <<< "$report")

# Anybody can open an issue with this title, so only the workflow's own count.
issue=$(gh issue list --state open --author "app/github-actions" --search "in:title \"$title\"" --json number --jq '.[0].number // empty')

if [ -n "$unknown" ]; then sed 's/^/::warning title=Not verified::/' <<< "$unknown"; fi
if [ -n "$down" ]; then
  echo "$down"
  if [ -z "$issue" ]; then
    gh issue create --title "$title" --body "$down"$'\n\n'"This issue closes by itself once the site works again."
  fi
elif [ -z "$unknown" ]; then
  echo "Everything answers."
  if [ -n "$issue" ]; then gh issue close "$issue" --comment "The site works again."; fi
fi
