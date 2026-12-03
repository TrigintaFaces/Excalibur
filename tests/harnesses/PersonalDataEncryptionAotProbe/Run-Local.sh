#!/usr/bin/env bash
# Publish the probe as Native AOT and run the native executable. No containers are needed.
SC="$(mktemp -d)"; HERE="$(cd "$(dirname "$0")" && pwd)"
cd "$HERE/../../.." || exit 1
P=tests/harnesses/PersonalDataEncryptionAotProbe/PersonalDataEncryptionAotProbe.csproj
OUT=artifacts/personal-data-encryption-aot/publish
rm -rf "$OUT"
timeout 3000 dotnet publish "$P" -c Release -r win-x64 -p:BuildExamplesAndTests=true -p:UseSharedCompilation=false -nodeReuse:false -o "$OUT" > "$SC/aot_publish.log" 2>&1 < /dev/null
E=$?
echo "publish exit=$E"
echo "errors: $(grep -cE ': error ' "$SC/aot_publish.log" < /dev/null)"
grep -E ': error ' "$SC/aot_publish.log" < /dev/null | sed -E 's/^.*[\\/]([A-Za-z.]+\.cs)\(([0-9]+),[0-9]+\)/\1:\2/' | cut -c1-230 | sort -u | head -8
echo "trim/AOT diagnostics, all: $(grep -E 'warning IL[0-9]+|error IL[0-9]+' "$SC/aot_publish.log" < /dev/null | sort -u | wc -l)"
FW=$(grep -E '(warning|error) IL[0-9]+' "$SC/aot_publish.log" < /dev/null | sed -E 's/^.*(warning|error) (IL[0-9]+): /\2 /' | grep -E '^IL[0-9]+ Excalibur\.' | sort -u)
echo "trim/AOT diagnostics whose subject is a framework type: $(printf '%s' "$FW" | grep -c .)"
printf '%s\n' "$FW" | cut -c1-220 | head -12
[ -z "$FW" ] || { echo "FRAMEWORK TRIM DIAGNOSTICS PRESENT"; exit 1; }
[ $E -eq 0 ] && [ -f "$OUT/PersonalDataEncryptionAotProbe.exe" ] || { echo "NO NATIVE EXECUTABLE"; tail -20 "$SC/aot_publish.log"; exit 1; }
ls -la "$OUT/PersonalDataEncryptionAotProbe.exe" | awk '{print "native exe bytes:", $5}'
echo "== native run"
timeout 300 "$OUT/PersonalDataEncryptionAotProbe.exe" > "$SC/aot_run.log" 2>&1 < /dev/null
X=$?
cut -c1-260 "$SC/aot_run.log" | head -40
echo "exit=$X"
exit $X
