# Mono AOT v67 RPL module format (Wii U 'Latte' Unity player)

Reference: `Cuphead_v130_decrypted/code/Assembly-CSharp_dll.rpl` (A-C#), `mscorlib_dll.rpl`; validated on 10 modules. Inspect with `readrpl -s/-r/-x/-S`, `powerpc-eabi-objdump`. PROGBITS sections: `4-byte BE uncompressed-size || zlib`; `sh_size` = 4+compressed length (update `sh_size` when recompressing). All table integers are **big-endian**; `encode_value` varints: `0xxxxxxx` (0–127), `10xxxxxx xxxxxxxx` (0–16383), `11xxxxxx +3B BE` (≤0x1fffffff), `0xff + 4B BE` (negative/full).

## Section/symbol layout (A-C# addresses)

`.text` @0x02000000: `methods`…`methods_end` (compiled code; method symbols `Class__method[_ParamTypes]`, value types like `bool_CompareTo_bool`), then `plt`…`plt_end` (28B entries: 24B PPC stub `lis/ori/add r11,r11,r30;lwz;mtctr;bctr` + 4B BE `info_offset` into `got_info_offsets` blob records), then local `memmove`/`__call_ctors`. First 16B of `.text` reserved (first code offset always 0x10). `.data` table order (no gaps):

| symbol | A-C# VA | size | format |
|---|---|---|---|
| `code_offsets` | 0x10000000 | 0x2F450 | `nmethods` × u32 BE: code offset from `methods`; **0xFFFFFFFF = not compiled** |
| `method_info_offsets` | 0x1002F450 | 0x12380 | *offset table* over `nmethods` → blob offsets of method-info records |
| `extra_method_table` | 0x100417D0 | 0x486A0 | u32 `table_size` (prime≈1.5×extra count; 21089) + 12B entries `{u32 blob_info_off, u32 method_index, u32 next}`; `(0,0,0)`=empty; chained hash over `mono_aot_method_hash` |
| `extra_method_info_offsets` | 0x10089E70 | 0x1D280 | u32 count (14927) + count×8B `{u32 method_index, u32 blob_info_off}` (size exact) |
| `class_name_table` | 0x100A70F0 | 0xA818 | u16 BE bucket count (9371, prime≈1.5×classes) + 4B entries `{u16 token_index, u16 next}`; `mono_metadata_str_hash(fullname)%buckets`; 0,0=empty; pad to 8 |
| `got_info_offsets` | 0x100B1908 | 0x19E38 | *offset table* over (non-PLT GOT slots) → blob patch-info records (`encode_patch_list`) |
| `ex_info_offsets` | 0x100CB740 | 0x14B58 | *offset table* over `nmethods` → blob exception-info records |
| `unwind_info` | 0x100E0298 | 0x7628 | stream of `encode_value(len) ‖ len bytes` (mono unwind-op encoding); referenced by ex-info |
| `class_info_offsets` | 0x100E78C0 | 0x21C8 | *offset table* over TypeDef row count (5561) → blob class-info records |
| `mono_image_table` | 0x100E9A88 | 0x2A8 | u32 count (images referenced, self first) + per image: `name\0 guid\0 culture\0 pkt\0`, pad to 8, **5×u32 BE** `{flags, major, minor, build, revision}` (mscorlib: flags=1, 2.0.5.0) |
| `mono_aot_got_addr` | 0x100E9D30 | 8 | relocated pointer to GOT (only `.rela.data` entry: `$DATA+0x2C6208`) |
| `mono_aot_file_info` | 0x100E9D38 | 0x40 | see below |
| `blob` | 0x100E9D78 | 0x1DC420 | varint record pool (byte 0 reserved) |
| `mono_assembly_guid` / `mono_aot_version` / `mono_runtime_version` / `mem_end` | 0x102C6198… | | C strings: assembly MVID (uppercase `E46F9CD7-…`), `"67"`, `""`; `mem_end` = end of .data |

`.bss` @0x102C6200 = 8B + **GOT** (`got_size` bytes, 4B slots) + 4B. GOT slots = `got_size/4`; PLT entry *i* uses GOT slot `got_info_count + i`. Tables contain **no relocated pointers** (single `.rela.data` entry) — loader resolves tables by export name.

**Offset table** (method/ex/class/got info): `u32 noffsets; u32 group_size=10; u32 ngroups=ceil(n/10); u32 index_entry_size (2 if last index <65000 else 4)`; index `[ngroups]` = byte offset of each group in the data stream; stream = `encode_value(absolute)` for i%10==0 else `encode_value(delta)` (0 entry = "none", deltas may be negative).

**Blob records**: *method info* = `encode_value(has_cctor) [klass_ref]` + patch list (`encode_value(n)` + refs: got-slot pairs); empty record = `00 00`. *class info* = `encode_value(-1)` if unusable, else `vtable_size, flags-bitfield, [cctor ref], [finalizer ref], instance_size, class_data_size, packing_size, min_align, vtable_size × method_ref (0=null)`. *ex info* = `encode_value(flags)` (bits: genericjit=1, unwind=2, clauses=4, seqpoints=8, llvm=16, holes=32, gcmap=64, archeh=128), unwind offset, optional counts, then clauses.

## mono_aot_file_info (16×u32 BE)

| +off | A-C# | mscorlib | meaning |
|---|---|---|---|
| 0x00 | 62361 | 9907 | non-PLT GOT slots = `got_size/4 − plt_count` |
| 0x04 | 0x47E70 | 0xE754 | `got_size` bytes (= bss_size−12) |
| 0x08 | 11267 | 4898 | PLT entry count (`(plt_end−plt)/28`) |
| 0x0c | 48404 | 21327 | `nmethods` (code_offsets entries) |
| 0x10 | 2 | 2 | const 2 |
| 0x14 | 0x031129FF | same | const opts/feature flags |
| 0x18/1c/20 | 1024/1024/128 | same | const (trampoline config) |
| 0x24..38 | 0… | 5683,7731,9779,36,36,64 | corlib-only: 2048-spaced GOT bases + counts (shared trampolines); 0 in non-corlib |
| 0x3c | 0 | 0 | reserved |

`mono_aot_register_module` requires exported: `mono_aot_file_info`, `mono_aot_got_addr`, `mono_aot_version`("67"), `mono_runtime_version`(""), `mono_assembly_guid` (== managed MVID), `mono_image_table`, `methods`, `methods_end`, `plt`, `plt_end`, `mem_end`, `blob`, `code_offsets`, `method_info_offsets`, `ex_info_offsets`, `class_info_offsets`, `class_name_table`, `got_info_offsets`, `extra_method_table`, `extra_method_info_offsets`, `unwind_info` (code exports in `.fexports`, data in `.dexports`; each export needs an ADDR32 `.rela.*exports` fixup).

## Minimal zero-method module

`.text` = 16B reserved, `methods`==`methods_end`==`plt`==`plt_end`==0x02000010. `.data`: `code_offsets` empty (0 bytes); each *offset table* = just 16B header `(0,10,0,2)`; `extra_method_table` = `u32 2` (or smallest prime) + 0 entries; `extra_method_info_offsets` = `u32 0`; `class_name_table` = `u16 2` + no entries; `unwind_info`/`blob` = 1 zero byte (blob offsets start at 1); `mono_image_table` = count 1 + self entry; strings; file_info = `00,got_size,00,00,2,0x031129FF,400,400,80,0…`; `.bss` = 8+got_size+4. Cross-check template: `Assembly-CSharp-firstpass_dll.rpl` (nmethods=40) is the smallest real instance.
