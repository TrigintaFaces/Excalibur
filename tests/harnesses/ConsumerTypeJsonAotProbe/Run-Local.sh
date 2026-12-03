#!/usr/bin/env bash
# Publish the probe as Native AOT, start a SQL Server and an Elasticsearch of our own, run the native executable.
#
# Two executables are published. The first runs every mode. The second is published with
# -p:ProbeWithoutOutboxRegistration=true and runs the outboxshared mode alone: in the first executable the outbox
# registration is referenced, which keeps the outbox document's members alive for every path, so outboxshared passes
# there whatever the store does. Only the second executable can tell a store that depends on that registration from
# one that does not. Setting PROBE_MODES (and optionally PROBE_PUBLISH_ARGS) runs one publish with those modes only.
SC="$(mktemp -d)"; HERE="$(cd "$(dirname "$0")" && pwd)"
cd "$HERE/../../.." || exit 1
P=tests/harnesses/ConsumerTypeJsonAotProbe/ConsumerTypeJsonAotProbe.csproj
DEFAULT_MODES="deadletter schema migration inspection tracking esdeadletter monitor audit views projerrors rebuild inbox inboxstrict outbox outboxshared"

# publish <name> <output directory> [extra publish arguments]: fails on any trim or AOT diagnostic attributed to a
# framework assembly, and when no native executable is produced.
publish() {
  local name="$1" out="$2"; shift 2
  local log; log="$SC/aot_publish_$(printf %s "$name" | tr -c "A-Za-z0-9" "_").log"
  rm -rf "$out"
  timeout 3000 dotnet publish "$P" -c Release -r win-x64 -p:BuildExamplesAndTests=true "$@" -p:UseSharedCompilation=false -nodeReuse:false -o "$out" > "$log" 2>&1 < /dev/null
  local e=$?
  echo "== publish: $name"
  echo "publish exit=$e"
  echo "errors: $(grep -cE ': error ' "$log" < /dev/null)"
  grep -E ': error ' "$log" < /dev/null | sed -E 's/^.*[\\/]([A-Za-z.]+\.cs)\(([0-9]+),[0-9]+\)/\1:\2/' | cut -c1-230 | sort -u | head -8
  echo "trim/AOT diagnostics, all: $(grep -E 'warning IL[0-9]+|error IL[0-9]+' "$log" < /dev/null | sort -u | wc -l)"
  local fw
  fw=$(grep -E '(warning|error) IL[0-9]+' "$log" < /dev/null | sed -E 's/^.*(warning|error) (IL[0-9]+): /\2 /' | grep -E '^IL[0-9]+ Excalibur\.' | sort -u)
  echo "trim/AOT diagnostics whose subject is a framework type: $(printf '%s' "$fw" | grep -c .)"
  printf '%s\n' "$fw" | cut -c1-220 | head -12
  echo "control, subject is the SQL driver: $(grep -E 'warning IL[0-9]+' "$log" < /dev/null | sed -E 's/^.*warning (IL[0-9]+): /\1 /' | grep -E '^IL[0-9]+ Microsoft\.Data' | sort -u | wc -l)"
  echo "by assembly/vendor:"; grep -E 'warning IL[0-9]+' "$log" < /dev/null | sort -u | sed -E 's/^.*warning (IL[0-9]+): ([A-Za-z]+\.[A-Za-z]+).*/\1 \2/' | sort | uniq -c | sort -rn | head -8
  [ -z "$fw" ] || { echo "FRAMEWORK TRIM DIAGNOSTICS PRESENT"; return 1; }
  [ $e -eq 0 ] && [ -f "$out/ConsumerTypeJsonAotProbe.exe" ] || { echo "NO NATIVE EXECUTABLE"; return 1; }
  ls -la "$out/ConsumerTypeJsonAotProbe.exe" | awk '{print "native exe bytes:", $5}'
}

# run <label> <output directory> <modes...>
run() {
  local label="$1" out="$2"; shift 2
  local mode x tag; tag="$(printf %s "$label" | tr -c "A-Za-z0-9" "_")"
  for mode in "$@"; do
    echo "== native run ($label): $mode"
    timeout 300 "$out/ConsumerTypeJsonAotProbe.exe" "$mode" > "$SC/aot_run_${tag}_$mode.log" 2>&1 < /dev/null
    x=$?
    cut -c1-420 "$SC/aot_run_${tag}_$mode.log" | head -60
    echo "exit=$x"
    [ $x -eq 0 ] || R=1
  done
}

OUT=artifacts/consumer-type-json-aot/publish
ISOLATED=artifacts/consumer-type-json-aot/publish-without-outbox-registration
# shellcheck disable=SC2086 # the extra publish arguments are a word list by design
publish "${PROBE_MODES:+requested modes: }${PROBE_MODES:-every mode}" "$OUT" ${PROBE_PUBLISH_ARGS:-} || exit 1
if [ -z "${PROBE_MODES:-}" ]; then
  publish "outboxshared alone, in an executable that never references the outbox registration" "$ISOLATED" -p:ProbeWithoutOutboxRegistration=true || exit 1
fi

export MSYS_NO_PATHCONV=1
PW='Pr0be_'"$(date +%s)"'_Aa1!'
docker rm -f ctj-aot-sql ctj-aot-es > /dev/null 2>&1
docker run -d --name ctj-aot-sql -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=$PW" -p 127.0.0.1:21433:1433 mcr.microsoft.com/mssql/server:2022-latest > /dev/null || exit 1
docker run -d --name ctj-aot-es -e discovery.type=single-node -e xpack.security.enabled=false -e "ES_JAVA_OPTS=-Xms512m -Xmx512m" -p 127.0.0.1:21920:9200 docker.elastic.co/elasticsearch/elasticsearch:9.0.0 > /dev/null || exit 1
cleanup() { docker rm -f ctj-aot-sql ctj-aot-es > /dev/null 2>&1; }
trap cleanup EXIT
for i in $(seq 1 60); do
  docker exec ctj-aot-sql /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$PW" -C -b -Q "SELECT 1" > /dev/null 2>&1 && break
  python3 -c "import time;time.sleep(3)"
done
for i in $(seq 1 60); do
  curl -sf http://127.0.0.1:21920/_cluster/health > /dev/null 2>&1 && break
  python3 -c "import time;time.sleep(3)"
done
docker exec ctj-aot-sql /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$PW" -C -b -Q "SELECT 1" > /dev/null 2>&1 || { echo "SQL SERVER NOT READY"; exit 1; }
curl -sf http://127.0.0.1:21920/_cluster/health > /dev/null 2>&1 || { echo "ELASTICSEARCH NOT READY"; exit 1; }
export PROBE_SQL="Server=127.0.0.1,21433;Database=tempdb;User Id=sa;Password=$PW;TrustServerCertificate=True;Encrypt=True"
export PROBE_ELASTIC="http://127.0.0.1:21920"
R=0
# shellcheck disable=SC2086 # the mode list is a word list by design
run "every mode" "$OUT" ${PROBE_MODES:-$DEFAULT_MODES}
if [ -z "${PROBE_MODES:-}" ]; then
  echo "== The next run is the one that discriminates: an executable that never references the outbox registration."
  run "without the outbox registration" "$ISOLATED" outboxshared
fi
exit $R
