#!/usr/bin/env bash
# Publish 13 framework assemblies rooted whole under Native AOT and list every trim/AOT diagnostic whose subject is a framework type.
SC="$(mktemp -d)"; HERE="$(cd "$(dirname "$0")" && pwd)"
cd "$HERE/../../.." || exit 1
P=tests/harnesses/WholeAssemblyTrimAnalysisProbe/WholeAssemblyTrimAnalysisProbe.csproj
OUT=artifacts/whole-assembly-trim/publish
rm -rf "$OUT"
timeout 5000 dotnet publish "$P" -c Release -r win-x64 -p:BuildExamplesAndTests=true -p:UseSharedCompilation=false -nodeReuse:false -o "$OUT" > "$SC/whole_publish.log" 2>&1 < /dev/null
E=$?
echo "publish exit=$E errors=$(grep -cE ': error ' "$SC/whole_publish.log" < /dev/null) exe=$([ -f "$OUT/WholeAssemblyTrimAnalysisProbe.exe" ] && echo yes || echo no)"
grep -E ': error ' "$SC/whole_publish.log" < /dev/null | sed -E 's/^.*: error/error/' | cut -c1-220 | sort -u | head -6
grep -E '(warning|error) IL[0-9]+' "$SC/whole_publish.log" < /dev/null | sed -E 's/^.*(warning|error) (IL[0-9]+): /\2 /' | sort -u > "$SC/whole_all.txt"
grep -E '^IL[0-9]+ Excalibur\.' "$SC/whole_all.txt" > "$SC/whole_fw.txt"
echo "distinct diagnostics: all=$(wc -l < "$SC/whole_all.txt") framework-subject=$(wc -l < "$SC/whole_fw.txt") control-vendor=$(grep -cE '^IL[0-9]+ (Microsoft|System|Npgsql|Oracle|MongoDB|StackExchange|Amazon|Elastic|Dapper)' "$SC/whole_all.txt")"
echo "--- framework-subject, by code:"; cut -d' ' -f1 "$SC/whole_fw.txt" | sort | uniq -c | sort -rn
echo "--- framework-subject, by namespace (first three segments):"; cut -d' ' -f2 "$SC/whole_fw.txt" | sed -E 's/^(Excalibur\.[A-Za-z]+\.[A-Za-z]+).*/\1/' | sort | uniq -c | sort -rn | head -30
echo "full list: $SC/whole_fw.txt"; [ ! -s "$SC/whole_fw.txt" ]
