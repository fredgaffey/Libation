#!/bin/bash
# Fast iPhone-only build and publish, for development: the same as `publish-update.sh "notes" ios` but without LLVM
# (still fully AOT, no interpreter). About 2 minutes instead of 5 to 10. Release builds for keeps: publish-update.sh.
#
#   Scripts/quick-update.sh "what changed"
#   LIBATION_NO_UPLOAD=1 Scripts/quick-update.sh    build and check signatures only
set -euo pipefail
LIBATION_QUICK=1 exec "$(dirname "$0")/publish-update.sh" "${1:-quick build}" ios
