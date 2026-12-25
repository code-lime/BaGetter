#!/usr/bin/env bash
set -euo pipefail

root="$RUNNER_TEMP/bagetter-smoke"
mkdir -p "$root/server" "$root/seed" "$root/cache"
tar -xzf "$RUNNER_TEMP/ci-release/bagetter-linux-x64.tar.gz" -C "$root/server"
test -x "$root/server/BaGetter"
git init --bare --initial-branch=master "$root/remote.git"
git init --initial-branch=master "$root/seed"
git -C "$root/seed" -c user.name=Smoke -c user.email=smoke@example.invalid commit --allow-empty -m seed
git -C "$root/seed" remote add origin "$root/remote.git"
git -C "$root/seed" push origin master

export ASPNETCORE_URLS=http://127.0.0.1:0
export Storage__Type=GitHub Storage__Owner=smoke Storage__Repository=local Storage__Token=dummy
export Storage__Branch=master Storage__RootPath='' Storage__RepositoryUrl="$root/remote.git"
export Database__Type=Sqlite Search__Type=Database Mirror__Enabled=false
export BaGetter__FeedCacheDirectory="$root/cache"
pid=''
cleanup() {
  if [ -n "$pid" ]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
  for log in "$root"/startup-*.log; do [ ! -f "$log" ] || cat "$log"; done
}
trap cleanup EXIT

for run in 1 2; do
  export BaGetter__JobDirectory="$root/job-$run" BaGetter__EndpointFile="$root/job-$run/endpoint.json"
  mkdir -p "$BaGetter__JobDirectory"
  (cd "$root/server" && exec ./BaGetter) > "$root/startup-$run.log" 2>&1 &
  pid=$!
  for attempt in $(seq 1 90); do
    kill -0 "$pid"
    if [ -f "$BaGetter__EndpointFile" ]; then break; fi
    test "$attempt" -lt 90
    sleep 1
  done
  base=$(node -e 'const fs=require("node:fs");const e=JSON.parse(fs.readFileSync(process.argv[1]));const u=new URL(e.url);if(e.pid!==Number(process.argv[2])||u.protocol!=="http:"||u.hostname!=="127.0.0.1"||!u.port||u.pathname!=="/")process.exit(1);process.stdout.write(u.origin)' "$BaGetter__EndpointFile" "$pid")
  curl --fail --silent --show-error --max-time 30 "$base/health" > /dev/null
  curl --fail --silent --show-error --max-time 30 "$base/v3/index.json" > /dev/null
  test -f "$root/cache/slot-0/bagetter.db"
  test -d "$root/cache/slot-0/repository"
  test ! -d "$root/cache/slot-1/repository"
  test ! -d "$BaGetter__JobDirectory/repository"
  if [ "$run" -eq 1 ]; then touch "$root/cache/slot-0/smoke-marker"; else test -f "$root/cache/slot-0/smoke-marker"; fi
  kill -TERM "$pid"
  for attempt in $(seq 1 30); do
    if ! kill -0 "$pid" 2>/dev/null; then break; fi
    test "$attempt" -lt 30
    sleep 1
  done
  wait "$pid"
  pid=''
done
