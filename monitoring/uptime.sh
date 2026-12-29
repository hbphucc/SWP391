#!/usr/bin/env bash
# Opens the site and the backend the way a visitor does. Opens an issue when one of them does
# not answer, and closes it when both do again. Run by .github/workflows/uptime.yml.
set -euo pipefail

title="The site is not working"
tries=${TRIES:-3} pause=${PAUSE:-30} timeout=${TIMEOUT:-90}

# Prints why the address does not work, or nothing. A free backend that slept needs a minute.
problem() {
  local headers status
  # A server can say 200 and then never finish the page.
  headers=$(curl --silent --show-error --max-time "$timeout" --output /dev/null --dump-header - "$1") || {
    echo "$1 did not answer in full (curl error $?)."
    return
  }
  # The last one, because a server may announce an early answer before the real one.
  status=$(sed -n 's/^HTTP[^ ]* \([0-9]*\).*/\1/p' <<< "$headers" | tail -n 1)
  if [ "$status" = 200 ]; then return; fi
  if grep -qi '^cf-mitigated: challenge' <<< "$headers"; then
    echo "$1 is asleep, and the host asks for a browser before it wakes it. Open the address once."
  else
    echo "$1 answered $status."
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

# Anybody can open an issue with this title, so only the workflow's own count.
issue=$(gh issue list --state open --author "app/github-actions" --search "in:title \"$title\"" --json number --jq '.[0].number // empty')

if [ -n "$report" ]; then
  echo "$report"
  if [ -z "$issue" ]; then
    gh issue create --title "$title" --body "$report"$'\n\n'"This issue closes by itself once the site works again."
  fi
else
  echo "Everything answers."
  if [ -n "$issue" ]; then gh issue close "$issue" --comment "The site works again."; fi
fi
