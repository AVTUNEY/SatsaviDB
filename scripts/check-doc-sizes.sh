#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

fail=0

check() {
  local limit="$1"; shift
  while IFS= read -r -d '' f; do
    local n
    n=$(wc -l < "$f" | tr -d ' ')
    if [ "$n" -gt "$limit" ]; then
      echo "TOO LARGE: $f has $n lines (limit $limit)"
      fail=1
    fi
  done < <(find "$@" -print0 2>/dev/null)
}

check 300 docs -name '*.md' -type f
check 100 . -maxdepth 1 \( -name 'CLAUDE.md' -o -name 'AGENTS.md' \) -type f

if [ "$fail" -ne 0 ]; then
  echo "Doc size check failed."
  exit 1
fi
echo "Doc size check passed."
