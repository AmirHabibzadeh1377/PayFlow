#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
if [[ ! -e .env ]]; then
  while IFS= read -r line; do
    case "$line" in JWT=*|HOOK_*=*|*PASSWORD=*) line="$line$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')" ;; esac
    echo "$line"
  done < .env.example > .env
fi
if [[ ${1:-} == distributed ]]; then sed -i.bak 's/^BROKER=.*/BROKER=kafka:9092/' .env; fi
