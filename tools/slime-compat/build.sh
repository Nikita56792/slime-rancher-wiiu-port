#!/bin/bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
SOURCE="${MANAGED_DIR:-${SLIME_PC_DATA:-$ROOT/deps/SlimeRancher_Data}/Managed}"
WIIU_CUP_MGD="${WIIU_DONOR_MANAGED:-${WIIU_DONOR_DIR:-$ROOT/deps/unity565-wiiu-donor}/content/Data/Managed}"
WIIU_UNITYENGINE_DLL="$WIIU_CUP_MGD/UnityEngine.dll"
CECIL="/Library/Frameworks/Mono.framework/Versions/Current/lib/mono/gac/Mono.Cecil/0.11.1.0__0738eb9f132ed756/Mono.Cecil.dll"
MCS="/Library/Frameworks/Mono.framework/Versions/Current/bin/mcs"
MONO="/Library/Frameworks/Mono.framework/Versions/Current/bin/mono"

DEST="${1:?Usage: build.sh OUTPUT_MANAGED_DIR}"
rm -rf "$DEST"
mkdir -p "$DEST/.tools" "$DEST/.stages"

# Copy source DLLs (we'll replace BCL5 + Unity3 with Cuphead Wii U stamped DLLs right after!)
cp "$SOURCE"/*.dll "$DEST/"

# Compile RewriteSlimeWiiU.exe
"$MCS" -r:"$CECIL" -out:"$DEST/.tools/RewriteSlimeWiiU.exe" "$ROOT/tools/slime-compat/RewriteSlimeWiiU.cs"

# Compile SlimeWiiUHelper.dll against Cuphead Wii U UnityEngine.dll + UnityEngine.UI.dll + Slime Assembly-CSharp.dll
"$MCS" -nostdlib \
  -r:"$SOURCE/mscorlib.dll" \
  -r:"$SOURCE/System.dll" \
  -r:"$SOURCE/System.Core.dll" \
  -r:"$WIIU_UNITYENGINE_DLL" \
  -r:"$WIIU_CUP_MGD/UnityEngine.UI.dll" \
  -r:"$SOURCE/Assembly-CSharp.dll" \
  -t:library \
  -out:"$DEST/.tools/SlimeWiiUHelper.dll" \
  "$ROOT/tools/slime-compat/SlimeWiiUHelper.cs"

# Rewrite all 4 Slime Rancher game DLLs
"$MONO" "$DEST/.tools/RewriteSlimeWiiU.exe" main "$SOURCE/Assembly-CSharp.dll" "$DEST/.tools/SlimeWiiUHelper.dll" "$DEST/.stages/Assembly-CSharp.dll"
"$MONO" "$DEST/.tools/RewriteSlimeWiiU.exe" generic "$SOURCE/Assembly-CSharp-firstpass.dll" "$DEST/.tools/SlimeWiiUHelper.dll" "$DEST/.stages/Assembly-CSharp-firstpass.dll"
"$MONO" "$DEST/.tools/RewriteSlimeWiiU.exe" generic "$SOURCE/Assembly-UnityScript.dll" "$DEST/.tools/SlimeWiiUHelper.dll" "$DEST/.stages/Assembly-UnityScript.dll"
"$MONO" "$DEST/.tools/RewriteSlimeWiiU.exe" generic "$SOURCE/Logger.dll" "$DEST/.tools/SlimeWiiUHelper.dll" "$DEST/.stages/Logger.dll"

mv "$DEST/.stages/Assembly-CSharp.dll" "$DEST/Assembly-CSharp.dll"
mv "$DEST/.stages/Assembly-CSharp-firstpass.dll" "$DEST/Assembly-CSharp-firstpass.dll"
mv "$DEST/.stages/Assembly-UnityScript.dll" "$DEST/Assembly-UnityScript.dll"
mv "$DEST/.stages/Logger.dll" "$DEST/Logger.dll"

echo "Built Slime Rancher Wii U managed DLLs in $DEST"
