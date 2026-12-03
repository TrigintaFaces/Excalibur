#!/usr/bin/env bash
# Publish the probe as Native AOT and run it. Both halves are checked: the publish must REPORT the registration
# call (IL2026 and IL3050 naming the package), and the native executable must be refused at registration.
SC="$(mktemp -d)"; HERE="$(cd "$(dirname "$0")" && pwd)"
cd "$HERE/../../.." || exit 1
P=tests/harnesses/GcsColdStoreAotRefusalProbe/GcsColdStoreAotRefusalProbe.csproj
OUT=artifacts/gcs-cold-store-aot-refusal/publish
rm -rf "$OUT"
timeout 3000 dotnet publish "$P" -c Release -r win-x64 -p:BuildExamplesAndTests=true -p:UseSharedCompilation=false -nodeReuse:false -o "$OUT" > "$SC/aot_publish.log" 2>&1 < /dev/null
E=$?
echo "publish exit=$E errors=$(grep -cE ': error ' "$SC/aot_publish.log" < /dev/null)"
for CODE in IL2026 IL3050; do
  N=$(grep -E "(warning|error) $CODE" "$SC/aot_publish.log" < /dev/null | grep -c 'UseGcsColdEventStore.*Excalibur.EventSourcing.Gcs is not supported')
  echo "$CODE reported at the registration call: $N"
  [ "$N" -gt 0 ] || { echo "THE PUBLISH DID NOT REPORT THE REGISTRATION"; exit 1; }
done
[ $E -eq 0 ] && [ -f "$OUT/GcsColdStoreAotRefusalProbe.exe" ] || { echo "NO NATIVE EXECUTABLE"; tail -20 "$SC/aot_publish.log"; exit 1; }
echo "== native run"
timeout 300 "$OUT/GcsColdStoreAotRefusalProbe.exe" > "$SC/aot_run.log" 2>&1 < /dev/null
X=$?
cut -c1-400 "$SC/aot_run.log" | head -10
echo "exit=$X"
exit $X
