#!/usr/bin/env python3
"""Build a minimal valid Wii U Mono AOT stub .rpl by binary-patching a template.

Template: smallest real AOT module (Assembly-CSharp-firstpass_dll.rpl, 9.6 KB).
Patched:  mono_assembly_guid, mono_image_table[0] name+guid, FILEINFO filename,
          mono_aot_*_got export name. Recompresses sections (4-byte BE size +
          zlib, flagged by sh_flags 0x8000000) and refreshes SHT_RPL_CRCS.

Usage:
  python3 build_stub.py <template.rpl> <out.rpl> <AssemblyName> <GUID>
  python3 build_stub.py Assembly-CSharp-firstpass_dll.rpl stub.rpl \
      Assembly-CSharp E46F9CD7-5E80-41E2-A46B-F3C8F4DCE4C2
"""
import struct
import sys
import zlib

SHF_COMPRESSED = 0x8000000
SHT_NULL, SHT_NOBITS = 0, 8
SHT_RPL_CRCS, SHT_RPL_FILEINFO = 0x80000003, 0x80000004


def parse_rpl(data):
    e_shoff, = struct.unpack('>I', data[0x20:0x24])
    e_shentsize, e_shnum, e_shstrndx = struct.unpack('>HHH', data[0x2E:0x34])
    secs = []
    for i in range(e_shnum):
        raw = data[e_shoff + i * e_shentsize:e_shoff + (i + 1) * e_shentsize]
        hdr = list(struct.unpack('>IIIIIIIIII', raw))
        name_off, sh_type, sh_flags, sh_addr, sh_offset, sh_size = hdr[:6]
        if sh_type == SHT_NULL or sh_size == 0:
            content = b''
        else:
            blob = data[sh_offset:sh_offset + sh_size]
            if sh_flags & SHF_COMPRESSED:
                content = zlib.decompress(blob[4:])
            else:
                content = blob
        secs.append({'hdr': hdr, 'content': content})
    return data[:0x40], secs


def rebuild(ehdr, secs):
    e_shoff, = struct.unpack('>I', ehdr[0x20:0x24])
    e_shentsize, e_shnum, _ = struct.unpack('>HHH', ehdr[0x2E:0x34])
    # layout: ehdr, shdrs, then sections at 32-byte alignment in original
    # offset order (CRCS/FILEINFO keep their positions from the order list).
    order = sorted(range(e_shnum), key=lambda i: secs[i]['hdr'][4] or (1 << 62))
    off = 0x40 + e_shnum * e_shentsize
    for i in order:
        s = secs[i]
        sh_type, sh_flags = s['hdr'][1], s['hdr'][2]
        if sh_type == SHT_NULL or sh_type == SHT_NOBITS:
            continue
        if sh_type not in (SHT_RPL_CRCS, SHT_RPL_FILEINFO):
            off = (off + 31) & ~31
        blob = s['content']
        if sh_flags & SHF_COMPRESSED:
            blob = struct.pack('>I', len(s['content'])) + zlib.compress(s['content'])
        s['blob'] = blob
        s['hdr'][4], s['hdr'][5] = off, len(blob)
        off += len(blob)
    total = (off + 31) & ~31
    out = bytearray(total)
    out[:0x40] = ehdr
    for i, s in enumerate(secs):
        struct.pack_into('>IIIIIIIIII', out, e_shoff + i * e_shentsize, *s['hdr'])
        if 'blob' in s:
            out[s['hdr'][4]:s['hdr'][4] + len(s['blob'])] = s['blob']
    # CRCS: per-section crc32 of uncompressed content (0 for NULL/NOBITS/CRCS)
    crc_i = next(i for i, s in enumerate(secs) if s['hdr'][1] == SHT_RPL_CRCS)
    crcs = bytearray(secs[crc_i]['content'])
    for i, s in enumerate(secs):
        if s['hdr'][1] in (SHT_NULL, SHT_NOBITS, SHT_RPL_CRCS) or not s['content']:
            val = 0
        else:
            val = zlib.crc32(s['content']) & 0xffffffff
        struct.pack_into('>I', crcs, i * 4, val)
    secs[crc_i]['content'] = bytes(crcs)
    # rebuild once more with final CRCS content
    if secs[crc_i].get('blob') is not None:
        secs[crc_i]['blob'] = bytes(crcs)
        out[secs[crc_i]['hdr'][4]:secs[crc_i]['hdr'][4] + len(crcs)] = crcs
    return bytes(out)


OFFSET_TABLES = ("code_offsets", "method_info_offsets", "extra_method_info_offsets",
                 "ex_info_offsets", "class_info_offsets")


def neutralize_tables(d, exports, data_addr):
    """Make the stub identity-only, per mono v67 aot-runtime.c semantics:
    * code_offsets (flat i32 array): every entry 0xffffffff -> load_method
      returns clean "AOT NOT FOUND" for rids within the template range.
    * offset tables (method/ex/got/class_info): zero index+varint stream ->
      every entry resolves to blob offset 0.
    * blob[0..5] = encode_value(-1) -> decode_cached_class_info sees
      vtable_size=-1 ("unusable") and mono computes vtable/instance sizes
      at runtime (fixes class.c `cur_slot == class->vtable_size` assert).
    * extra_method_table = {2, zeros} -> find_extra_method returns not-found.
    * class_name_table: keep u16 bucket count, zero buckets -> name lookups
      fall through to the (correct) metadata scan.
    """
    size = len(d)
    data_vals = sorted(v - data_addr for v in exports.values()
                       if data_addr <= v < data_addr + size)

    def next_sym(off):
        return next((x for x in data_vals if x > off), size)

    # code_offsets: flat array of i32 up to the next data symbol
    v = exports.get("code_offsets")
    if v is not None and data_addr <= v < data_addr + size:
        off = v - data_addr
        end = next_sym(off)
        d[off:end] = b'\xff' * (end - off)

    for name in OFFSET_TABLES:
        v = exports.get(name)
        if v is None or not (data_addr <= v < data_addr + size):
            continue
        off = v - data_addr
        if off + 16 > size:
            continue
        n, gs, ng, idx = struct.unpack_from('>IIII', d, off)
        if not (0 < n < 1000000 and gs == 10 and 0 <= ng <= (n + 9) // 10 + 1
                and idx in (2, 4)):
            continue  # unexpected layout (e.g. extra_method_info); leave alone
        end = 16 + ng * idx + n  # all-zero entries: 1 varint byte each
        if off + end <= size:
            d[off + 16:off + end] = b'\0' * (end - 16)

    v = exports.get("extra_method_table")
    if v is not None and data_addr <= v < data_addr + size:
        off = v - data_addr
        nxt = next_sym(off)
        struct.pack_into('>I', d, off, 2)  # smallest prime, zero entries
        d[off + 4:nxt] = b'\0' * (nxt - off - 4)

    v = exports.get("class_name_table")
    if v is not None and data_addr <= v < data_addr + size:
        off = v - data_addr
        nxt = next_sym(off)
        cnt, = struct.unpack_from('>H', d, off)
        if 1 <= cnt <= 65535 and off + 2 + cnt * 4 <= nxt:
            d[off + 2:off + 2 + cnt * 4] = b'\0' * (cnt * 4)

    # blob[0] (reserved byte) becomes the "unusable" class-info record
    v = exports.get("blob")
    if v is not None and data_addr <= v < data_addr + size:
        off = v - data_addr
        d[off:off + 5] = b'\xff' * 5  # encode_value(-1)


def patch(data, assembly, guid, nmethods=0, ntypedefs=0):
    ehdr, secs = parse_rpl(data)
    # --- .data ---
    di = next(i for i, s in enumerate(secs) if s['hdr'][3] == 0x10000000)
    d = bytearray(secs[di]['content'])
    g = guid.encode()
    assert len(g) == 36
    # mono_assembly_guid: 36-char GUID right before b'67\x00' (mono_aot_version)
    vpos = bytes(d).rfind(b'67\x00')
    guid_off = vpos - 37
    assert bytes(d)[guid_off + 36] == 0, 'guid not NUL terminated'
    old_guid = bytes(d)[guid_off:guid_off + 36]
    d[guid_off:guid_off + 36] = g
    # --- neutralize inherited AOT tables -----------------------------------
    # The stub carries the template's code/method/class/got/ex tables. Their
    # entries are indexed by the TEMPLATE assembly's tokens; mono consulting
    # them for the renamed assembly resolves wrong code or garbage cached
    # vtable/instance sizes (class.c assert `cur_slot == class->vtable_size`).
    # Zero every offset-table entry to "none" and empty extra_method_table so
    # the module is identity-only: lookups fail cleanly as "not AOT-compiled"
    # instead of running template code.
    si0 = next(i for i, s in enumerate(secs)
               if s['hdr'][1] == 0x80000001 and s['hdr'][3] >= 0xC0000000
               and b'mono_aot' in s['content'])
    st0 = secs[si0]['content']
    exp_count0, = struct.unpack_from('>I', st0, 0)
    exports = {}
    for e in range(exp_count0):
        v, no = struct.unpack_from('>II', st0, 8 + 8 * e)
        end = st0.index(b'\0', no)
        exports[st0[no:end].decode()] = v
    neutralize_tables(d, exports, secs[di]['hdr'][3])
    # mono_image_table: u32 count, then per entry 4 NUL strings
    # (name,guid,token,extra) + 20-byte tail at ((extra_nul+8)&~7); next
    # entry follows at tail+20. Entries are variable-length -- never NUL-pad
    # a shortened string: the parser would read the padding as empty fields.
    di_off = 0x530
    count, = struct.unpack('>I', bytes(d[di_off:di_off + 4]))
    cur = di_off + 4
    entries = []
    for _ in range(count):
        def read_str(cur):
            end = bytes(d).index(b'\0', cur)
            return bytes(d[cur:end]), end + 1
        nm, cur = read_str(cur)
        gd, cur = read_str(cur)
        tk, cur = read_str(cur)
        ex_, cur = read_str(cur)
        tail = ((cur - 1) + 8) & ~7
        entries.append([nm, gd, tk, ex_, bytes(d[tail:tail + 20])])
        cur = tail + 20
    old_name = entries[0][0]
    entries[0][0] = assembly.encode()
    entries[0][1] = g

    def encode_table(ents):
        out = bytearray(struct.pack('>I', len(ents)))
        for nm, gd, tk, ex_, tail20 in ents:
            out += nm + b'\0' + gd + b'\0' + tk + b'\0' + ex_ + b'\0'
            # tail is 8-aligned relative to .data start (table base 0x530 is aligned)
            tail = ((di_off + len(out) - 1) + 8) & ~7
            out += b'\0' * (tail - di_off - len(out))
            out += tail20
        return out

    out = encode_table(entries)
    if di_off + len(out) > 0x630:
        # long assembly name: keep only the self entry (deps are resolved by
        # mono at load anyway; fewer image_table entries = fewer checks)
        entries = entries[:1]
        count = 1
        out = encode_table(entries)
    assert di_off + len(out) <= 0x630, 'image_table overflow into got_addr'
    d[di_off:di_off + len(out)] = out
    for i in range(di_off + len(out), 0x630):
        d[i] = 0

    # --- grow tables to the TARGET assembly's size ---------------------------
    # The runtime indexes code_offsets / class_info_offsets by the loaded
    # assembly's token rids WITHOUT bounds checks (aot-runtime.c load_method,
    # mono_aot_get_cached_class_info). Template-sized tables would be read
    # out of bounds -> garbage code pointers / vtable sizes. Append properly
    # sized all-"none" tables and move .bss (GOT) past the grown .data.
    data_addr = secs[di]['hdr'][3]
    new_values = {}          # export name -> new vaddr
    new_got_vaddr = None
    fileinfo_region = None
    if nmethods or ntypedefs:
        while len(d) % 16:
            d += b'\0'
        if ntypedefs:
            c_off = len(d)
            ng = (ntypedefs + 9) // 10
            # offset-table header {n, group_size=10, ngroups, idx_size=2},
            # zero index + zero varint stream -> every entry = blob offset 0
            # = the encode_value(-1) "unusable" class-info record.
            d += struct.pack('>IIII', ntypedefs, 10, ng, 2)
            d += b'\0' * (ng * 2 + ntypedefs)
            new_values['class_info_offsets'] = data_addr + c_off
        k_off = (len(d) + 3) & ~3
        d += b'\0' * (k_off - len(d))
        if nmethods:
            d += b'\xff' * (nmethods * 4)   # flat i32 array, all "AOT NOT FOUND"
            new_values['code_offsets'] = data_addr + k_off
        new_values['mem_end'] = data_addr + len(d)
        # file_info.nmethods (word 3) drives find_jit_info's code_offsets scan
        struct.pack_into('>I', d, 0x638 + 12, nmethods or 0)
        # move .bss (GOT) past the grown .data; keep the original 0x40 alignment
        bi = next(i for i, s in enumerate(secs) if s['hdr'][1] == SHT_NOBITS)
        old_bss = secs[bi]['hdr'][3]
        bss_size = secs[bi]['hdr'][5]
        align = 0x40
        new_bss = (data_addr + len(d) + align - 1) & ~(align - 1)
        secs[bi]['hdr'][3] = new_bss
        # Cemu allocates the data region per FILEINFO word 0x0c
        # (= bss_end - data_base); grow it or the loader reports
        # "section not fully contained in its bounding region" and the
        # out-of-region mapping corrupts the heap.
        fileinfo_region = (new_bss - data_addr) + bss_size
        got_delta = new_bss - old_bss
        old_got_name = f'mono_aot_{old_name.decode().replace("-", "_")}_got'
        if old_got_name in exports:
            new_got_vaddr = exports[old_got_name] + got_delta
            new_values[f'mono_aot_{assembly.replace("-", "_")}_got'] = new_got_vaddr
            # static content of the mono_aot_got_addr pointer word (also fixed
            # by .rela.data at load)
            gw = exports.get('mono_aot_got_addr')
            if gw is not None and data_addr <= gw < data_addr + len(d):
                struct.pack_into('>I', d, gw - data_addr, new_got_vaddr)
    secs[di]['content'] = bytes(d)
    # --- FILEINFO: rename build filename (<Name>_dll.rpl) ---
    fi = next(i for i, s in enumerate(secs) if s['hdr'][1] == SHT_RPL_FILEINFO)
    f = bytearray(secs[fi]['content'])
    assert f[0:4] == b'\xca\xfe\x04\x02'
    if fileinfo_region is not None:
        struct.pack_into('>I', f, 0x0c, fileinfo_region)
    fname_off = 0x60
    fend = bytes(f).index(b'\0', fname_off)
    old_fn = bytes(f)[fname_off:fend].decode()
    base = old_fn.replace('\\', '/').split('/')[-1]  # e.g. Assembly-CSharp-firstpass_dll.rpl
    new_fn = f'{assembly}_dll.rpl'
    if not base.endswith('_dll.rpl'):
        new_fn = base  # leave alone if template naming differs
    # keep the path prefix, swap basename; tags follow the NUL -> shift left
    prefix = old_fn[:len(old_fn) - len(base)]
    new_full = (prefix + new_fn).encode() + b'\0'
    tail = bytes(f)[fend + 1:]
    f = bytearray(bytes(f)[:fname_off] + new_full + tail)
    # tagsOffset field (word at 0x3C) points at the first tag ("BUILD_TYPE")
    struct.pack_into('>I', f, 0x3C, fname_off + len(new_full))
    secs[fi]['content'] = bytes(f)
    # --- .dexports: rename mono_aot_<Asm>_got + apply new export values ---
    # section layout: {u32 count, u32 hash} + count*{u32 value, u32 nameoff},
    # NUL-terminated strings at the end of the same section; nameoff is
    # relative to section start. Full string-area rebuild: the old (now
    # unreferenced) got string is dropped, keeping the section size.
    si = si0
    st = bytearray(secs[si]['content'])
    old_got = f'mono_aot_{old_name.decode().replace("-", "_")}_got'.encode()
    new_got_name = f'mono_aot_{assembly.replace("-", "_")}_got'.encode()
    exp_count, = struct.unpack_from('>I', st, 0)
    xentries = []   # [value, nameoff, name_bytes]
    for e in range(exp_count):
        value, nameoff = struct.unpack_from('>II', st, 8 + 8 * e)
        end = st.index(b'\0', nameoff)
        nm = bytes(st[nameoff:end])
        if nm == old_got:
            nm = new_got_name
        xentries.append([value, nameoff, nm])
    for en in xentries:
        nm = en[2].decode()
        if nm in new_values:
            en[0] = new_values[nm]
    strs_start = min(en[1] for en in xentries)
    new_strings = bytearray()
    out_st = bytearray(st[:strs_start])
    for e, en in enumerate(xentries):
        en[1] = strs_start + len(new_strings)
        new_strings += en[2] + b'\0'
        struct.pack_into('>II', out_st, 8 + 8 * e, en[0], en[1])
    out_st += new_strings
    assert len(out_st) <= len(st), f'exports section would grow {len(st)}->{len(out_st)}'
    out_st += b'\0' * (len(st) - len(out_st))
    secs[si]['content'] = bytes(out_st)

    # --- RELA fixups ---------------------------------------------------------
    # Export values and text/data immediates are relocated at load via RELA
    # (ADDR32/ADDR16_*, sym = data region base, addend = vaddr - base). The
    # .bss move invalidates every addend that referenced the old bss range:
    # shift them all by got_delta. This covers .rela.text (prologue/PLT GOT
    # immediates — rpl_entry runs template code!), .rela.data (the
    # mono_aot_got_addr pointer word) and .rela.dexports (export values).
    if new_values:
        si_addr = secs[si]['hdr'][3]
        name_to_value = {en[2].decode(): en[0] for en in xentries}
        old_bss_off = old_bss - data_addr
        for i, s in enumerate(secs):
            if s['hdr'][1] != 4 or not s['content']:   # SHT_RELA
                continue
            tgt = s['hdr'][7]                           # sh_info = target section
            c = bytearray(s['content'])
            changed = False
            for o in range(0, len(c) - 11, 12):
                off, info, add = struct.unpack_from('>IIi', c, o)
                new_add = add
                if old_bss_off <= add < old_bss_off + bss_size:
                    new_add = add + got_delta
                if tgt == si:
                    # keep dexport value words in sync with rebuilt entries
                    idx = (off - (si_addr + 8)) // 8
                    if 0 <= idx < len(xentries) and off == si_addr + 8 + 8 * idx:
                        nm = xentries[idx][2].decode()
                        if nm in name_to_value:
                            new_add = name_to_value[nm] - data_addr
                if new_add != add:
                    struct.pack_into('>Ii', c, o + 4, info, new_add)
                    changed = True
            if changed:
                s['content'] = bytes(c)

        # --- symtab: keep values of moved symbols consistent ----------------
        syi = next((i for i, s in enumerate(secs) if s['hdr'][1] == 2), None)
        sty = next((i for i, s in enumerate(secs) if s['hdr'][1] == 3), None)
        if syi is not None and sty is not None:
            sym = bytearray(secs[syi]['content'])
            strs = secs[sty]['content']
            got_sym_old = old_got.decode()
            for so in range(0, len(sym) - 15, 16):
                nm_off, = struct.unpack_from('>I', sym, so)
                if nm_off >= len(strs):
                    continue
                end = strs.index(b'\0', nm_off)
                nm = strs[nm_off:end].decode()
                target = None
                if nm in new_values:
                    target = new_values[nm]
                elif nm == got_sym_old and new_got_vaddr is not None:
                    target = new_got_vaddr
                if target is not None:
                    struct.pack_into('>I', sym, so + 4, target)
            secs[syi]['content'] = bytes(sym)

    out = rebuild(ehdr, secs)
    return out, {'old_guid': old_guid.decode(), 'old_name': old_name.decode(), 'old_fn': old_fn}


def main():
    args = sys.argv[1:]
    tpl, outp, assembly, guid = args[0:4]
    nmethods = int(args[4]) if len(args) > 4 else 0
    ntypedefs = int(args[5]) if len(args) > 5 else 0
    data = open(tpl, 'rb').read()
    out, info = patch(data, assembly, guid, nmethods, ntypedefs)
    open(outp, 'wb').write(out)
    print(f'wrote {outp} ({len(out)} bytes)')
    print(f"  patched guid {info['old_guid']} -> {guid}")
    print(f"  patched image {info['old_name']} -> {assembly}")
    print(f"  patched file  {info['old_fn']}")
    if nmethods or ntypedefs:
        print(f"  sized tables: nmethods={nmethods} ntypedefs={ntypedefs}")


if __name__ == '__main__':
    main()
