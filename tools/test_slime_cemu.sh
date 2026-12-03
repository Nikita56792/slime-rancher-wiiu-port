#!/bin/bash
# Automated Slime Rancher Wii U (0005000021000002) boot, input, screenshot & log harness for Cemu.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CEMU='/Applications/Cemu.app/Contents/MacOS/Cemu'
LOG="$HOME/Library/Application Support/Cemu/log.txt"
SDLOG="$HOME/Library/Application Support/Cemu/sdcard/slime_wiiu.log"
OUT="${SLIME_LOG:-$ROOT/boot-logs/slime-boot.txt}"
RUN_SECS="${RUN_SECS:-45}"
TITLE_ID="0005000021000002"

mkdir -p "$(dirname "$OUT")"
if pgrep -f "Cemu.*$TITLE_ID" >/dev/null; then
  echo "Cemu ($TITLE_ID) is already running; refusing to interrupt it" >&2
  exit 2
fi

: > "$LOG"
rm -f "$SDLOG"

# Optional SIM_WIIU=1: activate live Real Wii U Hardware Simulator inside slime_wiiu.rpl (Cemu mem>900MB ONLY!)
SIMFLAG="$HOME/Library/Application Support/Cemu/sdcard/cemu_sim_wiiu.txt"
rm -f "$SIMFLAG"
if [[ "${SIM_WIIU:-0}" == "1" ]]; then
  echo "1" > "$SIMFLAG"
  echo "[sim] Enabled live Real Wii U Hardware Simulator ($SIMFLAG)"
fi

# Optional HEAVY_SAVE=1: temporarily switch Cemu active save to 570KB Day 87 Игра1 and restore on exit
SDIR="$HOME/Library/Application Support/Cemu/mlc01/usr/save/00050000/21000002/user/80000001/SlimeRancher"
SAVBAK=""
if [[ "${HEAVY_SAVE:-0}" == "1" && -f "$SDIR/20180317182343_1_0.sav" ]]; then
  SAVBAK="/tmp/sr_sav_bak.$$"
  mkdir -p "$SAVBAK"
  mv "$SDIR"/20261122031841_* "$SAVBAK"/ 2>/dev/null || true
  mv "$SDIR"/20180317182343_1_1.sav "$SAVBAK"/ 2>/dev/null || true
  echo "[sim] Loaded 570KB Day 87 Игра1 heavy save for realistic Wii U benchmark"
fi

PID=''
cleanup() {
  if [[ -n "$PID" ]] && kill -0 "$PID" 2>/dev/null; then
    if grep -qE 'Error: signal|OSPanic|abort\(\) called' "$LOG" 2>/dev/null; then
      kill -KILL "$PID" 2>/dev/null || true
    else
      kill -TERM "$PID" 2>/dev/null || true
      for _ in {1..10}; do
        if ! kill -0 "$PID" 2>/dev/null; then break; fi
        sleep 0.5
      done
      kill -KILL "$PID" 2>/dev/null || true
    fi
    wait "$PID" 2>/dev/null || true
  fi
  rm -f "$SIMFLAG"
  if [[ -n "$SAVBAK" && -d "$SAVBAK" ]]; then
    cp -f "$SAVBAK"/* "$SDIR"/ 2>/dev/null || true
    rm -rf "$SAVBAK"
  fi
}
trap cleanup EXIT HUP INT TERM

"$CEMU" -t "$TITLE_ID" >/dev/null 2>&1 &
PID=$!

capture_pid_shot() {
  local out_path="$1"
  local wids
  wids="$(TARGET_PID="$PID" swift -e 'import CoreGraphics; import Foundation; let targetPid = Int(ProcessInfo.processInfo.environment["TARGET_PID"] ?? "-1") ?? -1; var found: [(Int, Int)] = []; for w in (CGWindowListCopyWindowInfo(.optionOnScreenOnly, kCGNullWindowID) as! [[String: Any]]) { if (w["kCGWindowOwnerPID"] as? Int) == targetPid, (w["kCGWindowLayer"] as? Int) == 0, let id = w["kCGWindowNumber"] as? Int, let b = w["kCGWindowBounds"] as? [String: Any], let width = b["Width"] as? Int { found.append((width, id)) } }; found.sort { $0.0 > $1.0 }; for pair in found { print("\(pair.1)") }' 2>/dev/null || true)"
  local idx=0
  for wid in $wids; do
    if [[ $idx -eq 0 ]]; then
      screencapture -x -l "$wid" "$out_path" || true
      echo "[shot] saved $out_path (tv wid=$wid)"
    else
      local drc_path="${out_path%.png}-drc.png"
      screencapture -x -l "$wid" "$drc_path" || true
      echo "[shot] saved $drc_path (drc wid=$wid)"
    fi
    idx=$((idx + 1))
  done
}

send_pid_key() {
  local spec="$1"
  local keycodes="${spec%%@*}"
  local hold_ms="180"
  if [[ "$spec" == *@* ]]; then
    hold_ms="${spec#*@}"
  fi
  TARGET_PID="$PID" KEYCODES="$keycodes" HOLD_US="$((hold_ms * 1000))" swift -e '
import CoreGraphics; import Foundation
let pid = pid_t(Int(ProcessInfo.processInfo.environment["TARGET_PID"] ?? "-1") ?? -1)
let holdUs = UInt32(Int(ProcessInfo.processInfo.environment["HOLD_US"] ?? "180000") ?? 180000)
let parts = (ProcessInfo.processInfo.environment["KEYCODES"] ?? "0").split(separator: "+").compactMap { Int($0) }
if pid > 0, let src = CGEventSource(stateID: .hidSystemState) {
    for k in parts {
        if let down = CGEvent(keyboardEventSource: src, virtualKey: CGKeyCode(k), keyDown: true) { down.postToPid(pid) }
    }
    usleep(holdUs)
    for k in parts.reversed() {
        if let up = CGEvent(keyboardEventSource: src, virtualKey: CGKeyCode(k), keyDown: false) { up.postToPid(pid) }
    }
}
' 2>/dev/null || true
}

for ((t=0; t<RUN_SECS; t++)); do
  if ! kill -0 "$PID" 2>/dev/null; then break; fi
  if [[ -n "${KEY_SCHEDULE:-}" ]]; then
    IFS=',' read -ra _kentries <<< "$KEY_SCHEDULE"
    for _ke in "${_kentries[@]}"; do
      if [[ "${_ke%%:*}" == "$t" ]]; then
        echo "[t=${t}s] Sending keycode ${_ke#*:} to PID $PID"
        send_pid_key "${_ke#*:}"
      fi
    done
  fi
  if [[ -n "${SHOT_SCHEDULE:-}" && -n "${SCREENSHOT_PREFIX:-}" ]]; then
    IFS=',' read -ra _sentries <<< "$SHOT_SCHEDULE"
    for _se in "${_sentries[@]}"; do
      if [[ "${_se%%:*}" == "$t" ]]; then
        capture_pid_shot "${SCREENSHOT_PREFIX}-${_se#*:}.png"
      fi
    done
  fi
  if tail -c 131072 "$LOG" 2>/dev/null | grep -qE 'Error: signal|OSPanic|coreinit\.exit'; then
    sleep 1
    break
  fi
  sleep 1
done

cleanup
PID=''

if [[ -f "$LOG" ]]; then
  cp "$LOG" "$OUT"
fi

echo "=== SLIME RANCHER WII U BOOT SUMMARY ($OUT) ==="
echo "platform-17 missing: $(grep -c 'Desired shader compiler platform 17 is not available' "$OUT" || true)"
echo "Failed to load GpuProgram: $(grep -c 'Failed to load GpuProgram' "$OUT" || true)"
echo "GX2SwapScanBuffers: $(grep -c 'GX2SwapScanBuffers' "$OUT" || true)"
echo "--- KEY LOG LINES ---"
grep -nEi 'Loaded module|Completed reload|Load first level|SlimeWiiU|WiiUFPS|WiiUMem|WiiU-Rend|Assertion|Exception|MissingMethod|DllNotFound|EntryPointNotFound|Error: signal|OSPanic|coreinit\.exit|Failed to load|Unable to open|Desired shader|Read [0-9]+|Mismatch|corrupt' "$OUT" | tail -n 80 || true
if [[ -f "$SDLOG" ]]; then
  echo "--- SD CARD TELEMETRY ($SDLOG) ---"
  cat "$SDLOG"
  if [[ -f "$ROOT/tools/wiiu_perf_model.py" ]]; then
    echo "--- CALIBRATED REAL WII U PERFORMANCE PROJECTION ---"
    python3 "$ROOT/tools/wiiu_perf_model.py" "$SDLOG" || true
  fi
fi
