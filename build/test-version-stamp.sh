#!/usr/bin/env bash
# Checks build/version-stamp.sh without compiling or publishing anything.
# Run: ./build/test-version-stamp.sh
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=version-stamp.sh
. "$HERE/version-stamp.sh"

FAILED=0
check() { # check NAME EXPECTED ACTUAL
  local name="$1" want="$2" got="$3"
  if [ "$want" = "$got" ]; then
    printf 'ok   %s\n' "$name"
  else
    printf 'FAIL %s: want <%s>, got <%s>\n' "$name" "$want" "$got" >&2
    FAILED=1
  fi
}

SHA=2c9fc64ed2db64cefe515de6d1037edae01db3b3

check 'clean tree: no suffix' '' "$(version_dirty_suffix '')"
check 'modified file: -dirty' '-dirty' "$(version_dirty_suffix ' M src/JockeyBox/JockeyBox.csproj')"
check 'untracked file: -dirty' '-dirty' "$(version_dirty_suffix '?? src/JockeyBox/New.cs')"
check 'clean stamp' "2.2.0-m1+$SHA" "$(version_stamp 2.2.0-m1 "$SHA" '')"
check 'dirty stamp' "2.2.0-m1+$SHA-dirty" "$(version_stamp 2.2.0-m1 "$SHA" '-dirty')"
check 'no git: bare version' '2.2.0-m1' "$(version_stamp 2.2.0-m1 '' '')"
check 'no git: no dangling +' '2.2.0-m1' "$(version_stamp 2.2.0-m1 '' '-dirty')"

if [ "$FAILED" -ne 0 ]; then
  echo 'version-stamp: FAILED' >&2
  exit 1
fi
echo 'version-stamp: all checks passed'
