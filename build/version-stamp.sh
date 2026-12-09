#!/usr/bin/env bash
# Version-stamp helpers for build/build.sh.
#
# The SDK stamps ProductVersion as <Version>+<SourceRevisionId>, and
# SourceRevisionId defaults to HEAD - which is a lie when the tree has
# uncommitted changes, because the exe then contains code that is not that
# commit. build.sh passes HEAD itself, with "-dirty" appended when src/ has
# modified or untracked files. These functions hold the string logic so
# build/test-version-stamp.sh can check it without compiling or publishing.

# version_dirty_suffix STATUS_PORCELAIN
#   "-dirty" when `git status --porcelain -- src` printed anything, "" when it
#   printed nothing. An unavailable git checkout produces the same empty input
#   and therefore no suffix: provenance degrades, the build still runs.
version_dirty_suffix() {
  if [ -n "${1:-}" ]; then
    printf '%s' '-dirty'
  fi
}

# version_stamp BASE REVISION SUFFIX
#   "2.2.0-m1" (no git), "2.2.0-m1+<sha>" (clean tree), or
#   "2.2.0-m1+<sha>-dirty" (uncommitted code in the exe). With no REVISION
#   there is nothing to append: a bare "2.2.0-m1+" is not a usable stamp.
version_stamp() {
  local base="${1:-}" revision="${2:-}" suffix="${3:-}"
  if [ -z "$revision" ]; then
    printf '%s' "$base"
  else
    printf '%s+%s%s' "$base" "$revision" "$suffix"
  fi
}
