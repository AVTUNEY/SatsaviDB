#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

usage() {
  echo "usage: scripts/check-comments.sh [--all | --base <ref>]"
  echo "  default: check lines added in .cs files relative to the merge base with main"
  echo "  --all:   report every comment in tracked .cs files (migration audit)"
}

mode="diff"
base="main"
while [ $# -gt 0 ]; do
  case "$1" in
    --all) mode="all"; shift ;;
    --base) base="$2"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) usage; exit 2 ;;
  esac
done

comment_pattern='//|/\*|^\s*#\s*(region|endregion)\b'

strip_strings() {
  perl -pe 's/\$?@?"(?:[^"\\]|\\.)*"/""/g; s/'"'"'(?:[^'"'"'\\]|\\.)'"'"'/'"''"'/g'
}

if [ "$mode" = "all" ]; then
  matches=$(git ls-files -- '*.cs' | while read -r f; do
      strip_strings < "$f" | grep -nE "$comment_pattern" | sed "s|^|$f:|"
    done || true)
  if [ -n "$matches" ]; then
    echo "$matches"
    echo "Comments found: $(printf '%s\n' "$matches" | wc -l | tr -d ' ') lines."
    exit 1
  fi
  echo "No comments found."
  exit 0
fi

merge_base=$(git merge-base HEAD "$base")
added=$( { git diff -U0 "$merge_base" -- '*.cs'; git diff -U0 -- '*.cs'; } \
  | awk '/^\+\+\+ /{file=substr($0,7); next} /^@@/{next} /^\+/{print file": "substr($0,2)}' \
  | strip_strings | grep -E "$comment_pattern" | sort -u || true)

if [ -n "$added" ]; then
  echo "$added"
  echo "Comment check failed: remove the comments above and move their content to docs."
  exit 1
fi
echo "Comment check passed (no comments added since $base)."
