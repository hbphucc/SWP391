#!/usr/bin/env bash
# Opens the site and the backend the way a visitor does. Opens an issue when one of them does
# not answer, and closes it when both do again. Run by .github/workflows/uptime.yml.
set -euo pipefail

title="The site is not working"
tries=${TRIES:-3} pause=${PAUSE:-30}

# Prints why the address does not work, or nothing. A free backend that slept needs a minute.
problem() {
  local headers status
  headers=$(curl --silent --max-time 90 --output /dev/null --dump-header - "$1") || true
  status=$(printf '%s' "$headers" | sed -n '1s/^[^ ]* \([0-9]*\).*/\1/p')
  if [ "$status" = 200 ]; then return; fi
  if grep -qi '^cf-mitigated: challenge' <<< "$headers"; then
    echo "$1 is asleep, and the host asks for a browser before it wakes it. Open the address once."
  else
    echo "$1 answered ${status:-nothing}."
  fi
}

for ((try = 1; ; try++)); do
  report=$(for address in "$@"; do problem "$address"; done)
  if [ -z "$report" ] || [ "$try" -ge "$tries" ]; then break; fi
  sleep "$pause"
done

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
