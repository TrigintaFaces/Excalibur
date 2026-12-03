#!/usr/bin/env bash
# Publish the probe TRIMMED (not Native AOT) and run it. No containers are needed.
SC="$(mktemp -d)"; HERE="$(cd "$(dirname "$0")" && pwd)"
cd "$HERE/../../.." || exit 1
P=tests/harnesses/HandlerPromotionTrimProbe/HandlerPromotionTrimProbe.csproj
OUT=artifacts/handler-promotion-trim/publish
rm -rf "$OUT"
timeout 3000 dotnet publish "$P" -c Release -r win-x64 -p:BuildExamplesAndTests=true -p:UseSharedCompilation=false -nodeReuse:false -o "$OUT" > "$SC/trim_publish.log" 2>&1 < /dev/null
E=$?
echo "publish exit=$E errors=$(grep -cE ': error ' "$SC/trim_publish.log" < /dev/null)"
[ $E -eq 0 ] && [ -f "$OUT/HandlerPromotionTrimProbe.exe" ] || { echo "NO TRIMMED EXECUTABLE"; tail -20 "$SC/trim_publish.log"; exit 1; }
echo "== trimmed run"
timeout 300 "$OUT/HandlerPromotionTrimProbe.exe" > "$SC/trim_run.log" 2>&1 < /dev/null
X=$?
cut -c1-260 "$SC/trim_run.log" | head -40
echo "exit=$X"
exit $X
