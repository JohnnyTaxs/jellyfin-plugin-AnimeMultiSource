#!/usr/bin/env bash
# Prints the body of the "## <version>" section of CHANGELOG.md, without its heading and
# without leading or trailing blank lines. Fails when the section is missing or empty.
# Used for the GitHub release notes, the catalog changelog in manifest.json, and meta.json.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
version="${1:?usage: changelog-section.sh <version>}"
version="${version#v}"

section="$(awk -v version="$version" '
  BEGIN { target = "## " version }
  !capture && (index($0, target " ") == 1 || $0 == target) { capture = 1; next }
  capture && /^## / { exit }
  capture { print }
' "$root/CHANGELOG.md" | sed -e '/./,$!d' | awk '
  /^[[:space:]]*$/ { blank++; next }
  { while (blank > 0) { print ""; blank-- } print }
')"

if [[ -z "$section" ]]; then
  echo "::error::CHANGELOG.md has no section for $version" >&2
  exit 1
fi

printf '%s\n' "$section"
