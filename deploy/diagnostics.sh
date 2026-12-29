#!/usr/bin/env bash
set -eu
{ set +x; } 2>/dev/null
if ! /usr/bin/python3 -I -B -c 'import sys; sys.exit(sys.version_info < (3,9))' 2>/dev/null; then
  echo "blocked  Install Python 3.9+ at /usr/bin/python3 and retry sudo $0." >&2
  exit 1
fi
exec /usr/bin/python3 -I -B "$(dirname "$0")/installer.py" diagnostics "$@"
