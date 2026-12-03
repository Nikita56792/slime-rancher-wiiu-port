#!/bin/bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
PPC="/opt/devkitpro/devkitPPC/bin"
TOOLS="/opt/devkitpro/tools/bin"
WUT="/opt/devkitpro/wut"
WORK="$ROOT/aotbuild/native-plugins/build-slime-rpl"
EXTRA_CFLAGS=()
OUT="$ROOT/aotbuild/native-plugins/slime_wiiu.rpl"
if [[ "${1:-}" == "--no-log" || "${WIIU_NO_LOG:-0}" == "1" ]]; then
  WORK="$ROOT/aotbuild/native-plugins/build-slime-rpl-nolog"
  OUT="$ROOT/aotbuild/native-plugins/slime_wiiu_nolog.rpl"
  EXTRA_CFLAGS+=("-DWIIU_NO_LOG")
fi

mkdir -p "$WORK"
cat > "$WORK/link.ld" <<'LD'
ENTRY(rpl_entry)
SECTIONS {
 .text 0x02000000 : { *(.text) *(.text.*) }
 .rodata 0x10000000 : { *(.rodata) *(.rodata.*) *(.sdata2) *(.sdata2.*) }
 .data : { *(.data) *(.data.*) *(.sdata) *(.sdata.*) }
 .bss (NOLOAD) : { *(.bss) *(.bss.*) *(.sbss) *(.sbss.*) *(COMMON) }
 .fexports 0xC0000000 : { KEEP(*(.fexports)) }
 .dexports : { KEEP(*(.dexports)) }
 .fimport_coreinit ALIGN(16) : { KEEP(*(.fimport_coreinit)) *(.fimport_coreinit.*) }
 .dimport_coreinit ALIGN(16) : { KEEP(*(.dimport_coreinit)) *(.dimport_coreinit.*) }
 /DISCARD/ : { *(.eh_frame*) *(.gnu.attributes*) *(.debug*) *(.comment) *(.note*) }
}
LD

"$PPC/powerpc-eabi-gcc" -mcpu=750 -meabi -mhard-float -O2 -Wa,-m750cl -ffunction-sections -fdata-sections \
  -fno-asynchronous-unwind-tables -fno-unwind-tables -fno-builtin -ffreestanding -Wall -Wextra \
  -D__WIIU__ -D__WUT__ "${EXTRA_CFLAGS[@]+"${EXTRA_CFLAGS[@]}"}" -I"$WUT/include" \
  -c "$ROOT/tools/native-plugins/slime_wiiu.c" -o "$WORK/slime_wiiu.o"

"$TOOLS/rplexportgen" "$ROOT/tools/native-plugins/exports.def" "$WORK/exports.S"
"$PPC/powerpc-eabi-as" -mregnames -mppc -o "$WORK/exports.o" "$WORK/exports.S"

"$PPC/powerpc-eabi-gcc" -nostdlib "-Wl,-T,$WORK/link.ld" -Wl,-q -Wl,--gc-sections -Wl,--no-undefined \
  "$WORK/slime_wiiu.o" "$WORK/exports.o" -L"$WUT/lib" -lwut -lgcc -o "$WORK/slime_wiiu.elf"

"$TOOLS/elf2rpl" -r "$WORK/slime_wiiu.elf" "$OUT"
"$TOOLS/readrpl" -x "$OUT"
ls -lh "$OUT"
