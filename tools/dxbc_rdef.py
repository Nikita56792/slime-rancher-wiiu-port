#!/usr/bin/env python3
"""Synthesize a valid DirectX DXBC RDEF chunk from Unity SerializedSubProgram metadata
and inject it into Unity's stripped DX11 DXBC bytecode so HLSLcc can translate
it directly into OpenGL Core GLSL (matching Unity's platform-15 GLCore output!).
"""
import struct

# Unity TextureDimension -> DXBC REFLECT_RESOURCE_DIMENSION
UNITY_DIM_TO_DXBC = {
    2: 4,   # 2D -> TEXTURE2D
    3: 8,   # 3D -> TEXTURE3D
    4: 9,   # Cube -> TEXTURECUBE
    5: 5,   # 2DArray -> TEXTURE2DARRAY
    6: 10,  # CubeArray -> TEXTURECUBEARRAY
}

# Unity ShaderParamType -> DXBC SHADER_VARIABLE_TYPE
# Unity: 0=Float, 1=Int, 2=Bool, 3=Half, 4=Short, 5=UInt
UNITY_TYPE_TO_SVT = {
    0: 3,   # SVT_FLOAT
    1: 2,   # SVT_INT
    2: 1,   # SVT_BOOL
    3: 3,   # Half -> SVT_FLOAT (SM 4.0)
    4: 2,   # Short -> SVT_INT
    5: 19,  # SVT_UINT
}


def build_rdef_chunk(subprog: dict, name_map: dict, is_ps: bool, shader_major: int = 4, shader_minor: int = 0) -> bytes:
    """Build a standard DXBC RDEF chunk payload (without the 8-byte 'RDEF'+size header)."""
    strings = bytearray()
    str_cache = {}

    def add_str(s: str) -> int:
        if s in str_cache:
            return str_cache[s]
        off = len(strings)
        strings.extend(s.encode("utf-8") + b"\x00")
        str_cache[s] = off
        return off

    # Resolve CB bindings: name -> bindPoint
    cb_bind_map = {}
    for b in subprog.get("m_ConstantBufferBindings", []):
        cname = name_map.get(b["m_NameIndex"], f"cb{b['m_Index']}")
        cb_bind_map[cname] = b["m_Index"]

    # Collect ConstantBuffers and ResourceBindings
    cbs = []
    res_bindings = []

    for cb in subprog.get("m_ConstantBuffers", []):
        cname = name_map.get(cb["m_NameIndex"], "$Globals")
        bind_pt = cb_bind_map.get(cname, len(cbs))
        vars_list = []

        for vp in cb.get("m_VectorParams", []):
            vname = name_map.get(vp["m_NameIndex"], f"u_vec_{vp['m_Index']}")
            off = int(vp["m_Index"])
            dim = max(1, min(4, int(vp.get("m_Dim", 4))))
            arr = int(vp.get("m_ArraySize", 0))
            svt = UNITY_TYPE_TO_SVT.get(int(vp.get("m_Type", 0)), 3)
            vclass = 0 if dim == 1 else 1  # SVC_SCALAR vs SVC_VECTOR
            elem_size = dim * 4
            if arr > 1:
                total_sz = (arr - 1) * 16 + elem_size
            else:
                total_sz = elem_size
            vars_list.append((vname, off, total_sz, vclass, svt, 1, dim, arr))

        for mp in cb.get("m_MatrixParams", []):
            mname = name_map.get(mp["m_NameIndex"], f"u_mat_{mp['m_Index']}")
            off = int(mp["m_Index"])
            rows = max(1, min(4, int(mp.get("m_RowCount", 4))))
            cols = 4
            arr = int(mp.get("m_ArraySize", 0))
            svt = UNITY_TYPE_TO_SVT.get(int(mp.get("m_Type", 0)), 3)
            # Unity matrices in DXBC are column-major (SVC_MATRIX_COLUMNS = 3)
            vclass = 3
            mat_sz = rows * 16
            total_sz = mat_sz * arr if arr > 1 else mat_sz
            vars_list.append((mname, off, total_sz, vclass, svt, rows, cols, arr))

        # Sort variables by byte offset and deduplicate identical offsets
        vars_list.sort(key=lambda x: x[1])
        dedup_vars = []
        seen_offs = set()
        for v in vars_list:
            if v[1] not in seen_offs:
                seen_offs.add(v[1])
                dedup_vars.append(v)

        cb_size = max(16, int(cb.get("m_Size", 0)))
        if dedup_vars:
            last = dedup_vars[-1]
            cb_size = max(cb_size, (last[1] + last[2] + 15) & ~15)

        cbs.append((cname, cb_size, dedup_vars))
        # ResourceBinding for CBuffer: eType=0 (RTYPE_CBUFFER), ret=0, dim=0, samples=0
        res_bindings.append((cname, 0, 0, 0, 0, bind_pt, 1, 0))

    # ResourceBindings for Textures & Samplers
    used_sampler_slots = set()
    tex_by_sampler = {}
    for tp in subprog.get("m_TextureParams", []):
        tname = name_map.get(tp["m_NameIndex"], f"_Tex{tp['m_Index']}")
        tex_slot = int(tp["m_Index"])
        samp_slot = int(tp.get("m_SamplerIndex", -1))
        dim_u = int(tp.get("m_Dim", 2))
        dx_dim = UNITY_DIM_TO_DXBC.get(dim_u, 4)
        # eType=2 (RTYPE_TEXTURE), returnType=5 (FLOAT), dim=dx_dim, numSamples=0xFFFFFFFF
        res_bindings.append((tname, 2, 5, dx_dim, 0xFFFFFFFF, tex_slot, 1, 0))
        if samp_slot >= 0 and samp_slot < 128:
            used_sampler_slots.add(samp_slot)
            tex_by_sampler.setdefault(samp_slot, tname)

    for sp in subprog.get("m_Samplers", []):
        bp = int(sp.get("bindPoint", -1))
        if 0 <= bp < 128:
            used_sampler_slots.add(bp)

    for sslot in sorted(used_sampler_slots):
        tname = tex_by_sampler.get(sslot, f"s{sslot}")
        sname = f"sampler{tname}" if tname.startswith("_") else f"sampler_{tname}"
        # eType=3 (RTYPE_SAMPLER), returnType=0, dim=0, numSamples=0
        res_bindings.append((sname, 3, 0, 0, 0, sslot, 1, 0))

    # ResourceBindings for Buffers (if any)
    for bp in subprog.get("m_BufferParams", []):
        bname = name_map.get(bp["m_NameIndex"], f"_Buf{bp['m_Index']}")
        bslot = int(bp["m_Index"])
        res_bindings.append((bname, 5, 6, 1, 0, bslot, 1, 0))

    # Layout RDEF payload:
    # Header: 7 uint32s (28 bytes)
    #   0: num_cb, 1: cb_offset, 2: num_res, 3: res_offset, 4: shader_model, 5: flags, 6: creator_offset
    hdr_size = 28
    res_entry_size = 32  # 8 uint32s (SM 4.0 / 5.0)
    cb_entry_size = 24   # 6 uint32s
    var_entry_size = 24 if shader_major < 5 else 40
    type_entry_size = 16  # 6 uint16s (12 bytes) + memberOffset (4 bytes)

    res_offset = hdr_size
    cb_offset = res_offset + len(res_bindings) * res_entry_size
    vars_base = cb_offset + len(cbs) * cb_entry_size

    # Pre-assign offsets for each CB's variables and types
    total_vars = sum(len(c[2]) for c in cbs)
    types_base = vars_base + total_vars * var_entry_size
    strings_base = types_base + total_vars * type_entry_size

    # Populate strings table
    creator_rel = add_str("UnitySlimeRDEF")
    rb_name_rels = [add_str(rb[0]) for rb in res_bindings]
    cb_name_rels = [add_str(cb[0]) for cb in cbs]
    var_name_rels = [[add_str(v[0]) for v in cb[2]] for cb in cbs]

    # Shader model word: (program_type << 16) | (major << 8) | minor
    # Pixel shader = 0xFFFF, Vertex shader = 0xFFFE
    sm_word = ((0xFFFF if is_ps else 0xFFFE) << 16) | (shader_major << 8) | shader_minor

    out = bytearray()
    out.extend(struct.pack(
        "<7I",
        len(cbs), cb_offset,
        len(res_bindings), res_offset,
        sm_word, 0,
        strings_base + creator_rel,
    ))

    # Resource bindings
    for i, rb in enumerate(res_bindings):
        _, etype, rtype, edim, nsamp, bpt, bcnt, flags = rb
        out.extend(struct.pack(
            "<8I",
            strings_base + rb_name_rels[i],
            etype, rtype, edim, nsamp, bpt, bcnt, flags,
        ))

    # Constant buffers
    cur_var_idx = 0
    for ci, (cname, csize, vlist) in enumerate(cbs):
        v_off = vars_base + cur_var_idx * var_entry_size
        out.extend(struct.pack(
            "<6I",
            strings_base + cb_name_rels[ci],
            len(vlist),
            v_off if vlist else 0,
            csize,
            0,  # flags
            0,  # type (CT_CBUFFER)
        ))
        cur_var_idx += len(vlist)

    # Variables
    cur_var_idx = 0
    for ci, (_, _, vlist) in enumerate(cbs):
        for vi, (vname, voff, vsz, vclass, svt, rows, cols, arr) in enumerate(vlist):
            t_off = types_base + cur_var_idx * type_entry_size
            if shader_major < 5:
                out.extend(struct.pack(
                    "<6I",
                    strings_base + var_name_rels[ci][vi],
                    voff, vsz,
                    2,      # D3D_SVF_USED
                    t_off,
                    0,      # defaultValueOffset
                ))
            else:
                out.extend(struct.pack(
                    "<10I",
                    strings_base + var_name_rels[ci][vi],
                    voff, vsz,
                    2, t_off, 0,
                    0xFFFFFFFF, 0, 0xFFFFFFFF, 0,
                ))
            cur_var_idx += 1

    # Types (D3D11_SHADER_TYPE_DESC)
    for _, _, vlist in cbs:
        for _, _, _, vclass, svt, rows, cols, arr in vlist:
            out.extend(struct.pack("<6HI", vclass, svt, rows, cols, arr, 0, 0))

    # Strings
    assert len(out) == strings_base
    out.extend(strings)
    while len(out) % 4 != 0:
        out.append(0)
    return bytes(out)


def inject_rdef_into_dxbc(dxbc: bytes, subprog: dict, name_map: dict) -> tuple[bytes, str]:
    """Return (patched_dxbc, stage_str 'VS'|'PS') with a synthesized RDEF chunk prepended."""
    assert dxbc[:4] == b"DXBC", "Not DXBC"
    nchunks, = struct.unpack_from("<I", dxbc, 28)
    chunks = []
    is_ps = False
    maj, min_ = 4, 0
    has_rdef = False
    for i in range(nchunks):
        off, = struct.unpack_from("<I", dxbc, 32 + i * 4)
        fcc = dxbc[off : off + 4]
        sz, = struct.unpack_from("<I", dxbc, off + 4)
        payload = dxbc[off + 8 : off + 8 + sz]
        if fcc == b"RDEF":
            has_rdef = True
        if fcc in (b"SHDR", b"SHEX"):
            ver_tok, = struct.unpack_from("<I", payload, 0)
            ptype = (ver_tok >> 16) & 0xFFFF
            maj = (ver_tok >> 4) & 0xF
            min_ = ver_tok & 0xF
            is_ps = (ptype == 0)
        chunks.append((fcc, payload))

    stage = "PS" if is_ps else "VS"
    if not has_rdef:
        rdef_payload = build_rdef_chunk(subprog, name_map, is_ps=is_ps, shader_major=maj, shader_minor=min_)
        chunks.insert(0, (b"RDEF", rdef_payload))

    # Rebuild DXBC container
    new_n = len(chunks)
    hdr_len = 32 + new_n * 4
    offsets = []
    body = bytearray()
    for fcc, payload in chunks:
        offsets.append(hdr_len + len(body))
        body.extend(fcc)
        body.extend(struct.pack("<I", len(payload)))
        body.extend(payload)
    total_len = hdr_len + len(body)
    hdr = bytearray(b"DXBC")
    hdr.extend(b"\x00" * 16)  # checksum (unused by HLSLcc)
    hdr.extend(struct.pack("<III", 1, total_len, new_n))
    for off in offsets:
        hdr.extend(struct.pack("<I", off))
    return bytes(hdr + body), stage
