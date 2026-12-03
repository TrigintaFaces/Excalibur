#!/usr/bin/env bash
# Publish the probe as Native AOT, fail on any trim or AOT diagnostic about the framework or the probe's own
# call sites, then run the native executable. It serves on a loopback port it picks itself.
SC="$(mktemp -d)"; HERE="$(cd "$(dirname "$0")" && pwd)"
cd "$HERE/../../.." || exit 1
P=tests/harnesses/EndpointRegistrationAotProbe/EndpointRegistrationAotProbe.csproj
OUT=artifacts/endpoint-registration-aot/publish
rm -rf "$OUT"
timeout 3000 dotnet publish "$P" -c Release -r win-x64 -p:BuildExamplesAndTests=true -p:UseSharedCompilation=false -nodeReuse:false -o "$OUT" > "$SC/aot_publish.log" 2>&1 < /dev/null
E=$?
echo "publish exit=$E errors=$(grep -cE ': error ' "$SC/aot_publish.log" < /dev/null)"
OURS=$(grep -E '(warning|error) IL[0-9]+' "$SC/aot_publish.log" < /dev/null | sed -E 's/^.*(warning|error) (IL[0-9]+): /\2 /' | grep -E '^IL[0-9]+ (Excalibur\.|EndpointRegistrationAotProbe\.)|Excalibur\.Dispatch\.Hosting\.AspNetCore' | sort -u)
echo "trim/AOT diagnostics about the framework or the probe: $(printf '%s' "$OURS" | grep -c .)"
printf '%s\n' "$OURS" | cut -c1-220 | head -12
[ -z "$OURS" ] || { echo "TRIM DIAGNOSTICS PRESENT"; exit 1; }
[ $E -eq 0 ] && [ -f "$OUT/EndpointRegistrationAotProbe.exe" ] || { echo "NO NATIVE EXECUTABLE"; tail -20 "$SC/aot_publish.log"; exit 1; }
echo "== native run"
timeout 300 "$OUT/EndpointRegistrationAotProbe.exe" > "$SC/aot_run.log" 2>&1 < /dev/null
X=$?
cut -c1-260 "$SC/aot_run.log" | head -40
echo "exit=$X"
exit $X
