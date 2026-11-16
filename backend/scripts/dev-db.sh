#!/usr/bin/env bash
# Start, stop or check the local PostgreSQL 16 used for development on macOS.
# It was installed from conda-forge into ~/.echowave/postgresql, with its data in ~/.echowave/pgdata16;
# set ECHOWAVE_PG_BIN and ECHOWAVE_PG_DATA to use another installation. It does not start by itself after a reboot.
#
#   backend/scripts/dev-db.sh start | stop | status
set -euo pipefail
PG="${ECHOWAVE_PG_BIN:-$HOME/.echowave/postgresql/bin}"
DATA="${ECHOWAVE_PG_DATA:-$HOME/.echowave/pgdata16}"

case "${1:-status}" in
  start)
    if "$PG/pg_ctl" -D "$DATA" status >/dev/null 2>&1; then
      echo "PostgreSQL is already running."
      exit 0
    fi
    "$PG/pg_ctl" -D "$DATA" -l "$HOME/.echowave/postgres16.log" \
      -o "-c listen_addresses=localhost -p 5432 -k $HOME/.echowave" -w start
    ;;
  stop)
    "$PG/pg_ctl" -D "$DATA" -w stop
    ;;
  status)
    "$PG/pg_ctl" -D "$DATA" status
    ;;
  *)
    echo "usage: $0 start|stop|status" >&2
    exit 2
    ;;
esac
