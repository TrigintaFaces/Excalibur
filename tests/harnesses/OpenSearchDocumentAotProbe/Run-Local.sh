#!/usr/bin/env bash
# Publish the probe as Native AOT, start an OpenSearch of our own, run the native executable once per mode.
# The OpenSearch package declares itself not AOT compatible, so trim diagnostics are counted and printed, not failed on.
SC="$(mktemp -d)"; HERE="$(cd "$(dirname "$0")" && pwd)"
cd "$HERE/../../.." || exit 1
P=tests/harnesses/OpenSearchDocumentAotProbe/OpenSearchDocumentAotProbe.csproj
OUT=artifacts/opensearch-document-aot/publish
rm -rf "$OUT"
timeout 3000 dotnet publish "$P" -c Release -r win-x64 -p:BuildExamplesAndTests=true -p:UseSharedCompilation=false -nodeReuse:false -o "$OUT" > "$SC/aot_publish.log" 2>&1 < /dev/null
E=$?
echo "publish exit=$E"
echo "errors: $(grep -cE ': error ' "$SC/aot_publish.log" < /dev/null)"
grep -E ': error ' "$SC/aot_publish.log" < /dev/null | cut -c1-230 | sort -u | head -8
echo "trim/AOT diagnostics, all: $(grep -E 'warning IL[0-9]+' "$SC/aot_publish.log" < /dev/null | sort -u | wc -l)"
echo "trim/AOT diagnostics whose subject is a framework type: $(grep -E 'warning IL[0-9]+' "$SC/aot_publish.log" < /dev/null | sed -E 's/^.*warning (IL[0-9]+): /\1 /' | grep -E '^IL[0-9]+ Excalibur\.' | sort -u | wc -l)"
echo "by assembly/vendor:"; grep -E 'warning IL[0-9]+' "$SC/aot_publish.log" < /dev/null | sort -u | sed -E 's/^.*warning (IL[0-9]+): ([A-Za-z]+\.[A-Za-z]+).*/\1 \2/' | sort | uniq -c | sort -rn | head -8
[ $E -eq 0 ] && [ -f "$OUT/OpenSearchDocumentAotProbe.exe" ] || { echo "NO NATIVE EXECUTABLE"; exit 1; }

export MSYS_NO_PATHCONV=1
docker rm -f ctj-aot-os > /dev/null 2>&1
docker run -d --name ctj-aot-os -e discovery.type=single-node -e DISABLE_SECURITY_PLUGIN=true -e DISABLE_INSTALL_DEMO_CONFIG=true -e "OPENSEARCH_JAVA_OPTS=-Xms512m -Xmx512m" -p 127.0.0.1:21921:9200 opensearchproject/opensearch:2.16.0 > /dev/null || exit 1
cleanup() { docker rm -f ctj-aot-os > /dev/null 2>&1; }
trap cleanup EXIT
for i in $(seq 1 60); do
  curl -sf http://127.0.0.1:21921/_cluster/health > /dev/null 2>&1 && break
  python3 -c "import time;time.sleep(3)"
done
curl -sf http://127.0.0.1:21921/_cluster/health > /dev/null 2>&1 || { echo "OPENSEARCH NOT READY"; exit 1; }
export PROBE_OPENSEARCH="http://127.0.0.1:21921"
R=0
for mode in ${PROBE_MODES:-deadletter views persistence projection}; do
  echo "== native run: $mode"
  timeout 300 "$OUT/OpenSearchDocumentAotProbe.exe" "$mode" > "$SC/aot_run_$mode.log" 2>&1 < /dev/null
  X=$?
  cut -c1-600 "$SC/aot_run_$mode.log" | head -40
  echo "exit=$X"
  [ $X -eq 0 ] || R=1
done
exit $R
