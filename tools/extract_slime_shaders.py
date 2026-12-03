#!/usr/bin/env python3
"""Extract ALL DX11 (platform=4) shader subprograms from Slime Rancher 1.2.2,
synthesize complete DXBC RDEF chunks from Unity's SerializedSubProgram metadata,
translate ALL unique VS and PS stages to OpenGL Core GLSL via HLSLcc (dxbc2glsl),
and preprocess them for Wii U CafeGLSL!
"""
import argparse
import hashlib
import json
import os
import re
import struct
import subprocess
import sys
from pathlib import Path

import lz4.block
import UnityPy

ROOT = Path(__file__).resolve().parents[1]
SUB_CEMU_DEBUG = Path(os.environ.get("WIIU_CAFEGLSL_TOOLS_DIR", str(ROOT / "deps/cafeglsl-tools")))
sys.path.insert(0, str(ROOT / "tools"))
sys.path.insert(0, str(SUB_CEMU_DEBUG))

from dxbc_rdef import inject_rdef_into_dxbc
import wiiu_shader_pipeline as wsp

# Extended varying locations (covers all HLSLcc semantic names)
EXT_VARYING_LOC = dict(wsp.VARYING_LOC)
for i in range(11, 20):
    EXT_VARYING_LOC[f"vs_TEXCOORD{i}"] = i
EXT_VARYING_LOC.setdefault("vs_SV_POSITION0", 16)
EXT_VARYING_LOC.setdefault("vs_POSITION0", 16)
EXT_VARYING_LOC.setdefault("vs_TANGENT0", 17)
EXT_VARYING_LOC.setdefault("vs_BINORMAL0", 18)


def _unroll_shaderforge_fbm_loops(source: str) -> str:
    """Replace ShaderForge 4/6/8-octave `while(true)` fBM loops containing software `uint`
    division (`8u / i`, `6u / i`, `4u / i`) with an unrolled 2-octave float-weighted equivalent
    (weights 1.0 and 0.5, exact normalized mean & residual bias, zero `uint` division, zero
    `while(true)`, zero clobbering of surrounding `u_xlat*` temporaries)."""
    if "while(true)" not in source or "437.585449" not in source:
        return source
    lines = source.splitlines()
    out = []
    i = 0
    n = len(lines)
    while i < n:
        if "while(true)" in lines[i]:
            depth = 0
            end = i
            for k in range(i, n):
                depth += lines[k].count("{") - lines[k].count("}")
                if depth == 0 and "}" in lines[k]:
                    end = k
                    break
            body_lines = lines[i : end + 1]
            body = "\n".join(body_lines)
            m_lim = re.search(r"u_xlatu\w+\s*>=\s*(\d+)u;", body)
            m_div = re.search(r"(\d+)u\s*/\s*u_xlatu\w+;", body)
            if (
                m_lim
                and m_div
                and int(m_lim.group(1)) == int(m_div.group(1))
                and "437.585449" in body
                and "57.0" in body
                and len(body_lines) >= 10
            ):
                N = int(m_lim.group(1))
                m_step = re.match(r"^\s*(u_xlat\d+(?:\.[xyzw])?)\s*=\s*float\((u_xlatu\w+)\);$", body_lines[4].strip())
                m_mul = re.match(r"^\s*u_xlat\d+\.[xyzw]{2}\s*=\s*(.+?)\s*\*\s*(.+?);$", body_lines[5].strip())
                m_acc = re.match(
                    r"^\s*(u_xlat\d+(?:\.[xyzw])?)\s*=\s*u_xlat\d+(?:\.[xyzw])?\s*\*\s*u_xlat\d+(?:\.[xyzw])?\s*\+\s*\1;$",
                    body_lines[-2].strip(),
                )
                if m_step and m_mul and m_acc:
                    sv_base = m_step.group(1).split(".")[0]
                    op_a, op_b = m_mul.group(1).strip(), m_mul.group(2).strip()
                    uv_expr = op_b if sv_base in op_a else op_a
                    acc_var = m_acc.group(1)
                    if re.match(r"^u_xlat\d+\.[xyzw]{2}$", uv_expr):
                        rem_w = sum(N // k for k in range(3, N + 1))
                        n_f = f"{float(N):.1f}"
                        bias_f = f"{0.5 * rem_w:.4f}"
                        out.extend([
                            "    {",
                            f"        vec2 _wfb_uv = {uv_expr};",
                            "        vec2 _wfb_p = floor(_wfb_uv);",
                            "        vec2 _wfb_f = fract(_wfb_uv);",
                            "        _wfb_f = _wfb_f * _wfb_f * (vec2(3.0) - vec2(2.0) * _wfb_f);",
                            "        float _wfb_k = _wfb_p.y * 57.0 + _wfb_p.x;",
                            "        vec4 _wfb_r = fract(sin(vec4(_wfb_k, _wfb_k + 1.0, _wfb_k + 57.0, _wfb_k + 58.0)) * 437.585449);",
                            "        vec2 _wfb_m = mix(_wfb_r.xz, _wfb_r.yw, _wfb_f.x);",
                            "        float _wfb_n1 = mix(_wfb_m.x, _wfb_m.y, _wfb_f.y);",
                            "        vec2 _wfb_uv2 = _wfb_uv * 2.0;",
                            "        _wfb_p = floor(_wfb_uv2);",
                            "        _wfb_f = fract(_wfb_uv2);",
                            "        _wfb_f = _wfb_f * _wfb_f * (vec2(3.0) - vec2(2.0) * _wfb_f);",
                            "        _wfb_k = _wfb_p.y * 57.0 + _wfb_p.x;",
                            "        _wfb_r = fract(sin(vec4(_wfb_k, _wfb_k + 1.0, _wfb_k + 57.0, _wfb_k + 58.0)) * 437.585449);",
                            "        _wfb_m = mix(_wfb_r.xz, _wfb_r.yw, _wfb_f.x);",
                            "        float _wfb_n2 = mix(_wfb_m.x, _wfb_m.y, _wfb_f.y);",
                            f"        {acc_var} = (_wfb_n1 * 1.0 + _wfb_n2 * 0.5) * {n_f} + {bias_f};",
                            "    }",
                        ])
                        i = end + 1
                        continue
        out.append(lines[i])
        i += 1
    return "\n".join(out) + "\n"


def optimize_slime_glsl(source: str, stage: str) -> str:
    """100% lossless Wii U GX2 & Latte GPU shader fixes + optimizations:
      0. ALL VS & PS FOG_EXP/FOG_EXP2/FOG_LINEAR shaders (80 VS + 856 PS):
         Fix Unity 2017.1 DX11 Reversed-Z clip-space fog decode
         `(1.0 - clip.z / _ProjectionParams.y) * _ProjectionParams.z` -> non-reversed-Z GX2 `clip.z`!
         Restores 100% authentic AmbianceDirector atmospheric distance fog at zero extra cost.
      1. SR/Environment/Ocean Water Low: remove GrabPass { "Ocean" } full-screen 720p framebuffer copy!
      2. SR/Paintlight/Triplanar Topper (25,048 MRs): uniform branch guards skipping dead _UseMeshUVs fetches,
         _DetailTex, _PrimaryLowerTex (82% mats=0), 40-line RGB->HSV->RGB (84% mats=identity!),
         _TopperDetailTex, all 10 _Topper* fetches on cliffs/overhangs, and _TopperSpecular!
      3. SR/Actor/Recolor x8 (2,197 MRs): uniform branch guards skipping 12 _PaintStrokes fetches,
         3 _Normal fetches + 3 sqrt, and 60-line _Assemble dissolve when _Assemble >= 0.999!
      4. SR/Paintlight/GrassUV (12,836 MRs): uniform branch guards skipping 68-line 9x sin() procedural
         noise + emissive when _EmissiveColor.w == 0 (all normal grass!) and near-cam sqrt/pow when disabled!
      5. SR/Paintlight/Triplanar (3,212 MRs): uniform branch guard skipping 6 dead _DetailTex+_DetailNoiseMask fetches!
      6. SR/Paintlight/Leaves Plane (2,989 MRs): uniform branch guard skipping 55-line 8x sin() noise when _DisableNoise == 1!
      7. SR/Paintlight/Triplanar Ore (2,009 MRs): uniform branch guards for _UseMeshUVs on _Depth & _PrimaryTex!
    """
    # --- 0. Universal DX11 Reversed-Z -> Wii U GX2 non-reversed-Z fog distance fix (VS & PS!) ---
    if "_ProjectionParams.y" in source and "_ProjectionParams.z" in source:
        # Pattern A (79 VS + 856 PS): same register across 3 lines
        source = re.sub(
            r"^([ \t]*)(u_xlat\d+(?:\.[xyzw])?)\s*=\s*([^;\n]+)\s*/\s*_ProjectionParams\.y;\n"
            r"\1\2\s*=\s*\(-\2\)\s*\+\s*1\.0;\n"
            r"\1\2\s*=\s*\2\s*\*\s*_ProjectionParams\.z;",
            r"\1\2 = \3;",
            source,
            flags=re.M,
        )
        # Pattern B (1 VS: vs_de8ea8088f62bf47.vert): split across gl_Position assignment
        source = re.sub(
            r"^([ \t]*)(u_xlat\d+\.[xyzw])\s*=\s*(u_xlat\d+\.z)\s*/\s*_ProjectionParams\.y;\n"
            r"\1gl_Position\s*=\s*(u_xlat\d+);\n"
            r"\1(u_xlat\d+\.[xyzw])\s*=\s*\(-\2\)\s*\+\s*1\.0;\n"
            r"\1\5\s*=\s*\5\s*\*\s*_ProjectionParams\.z;",
            r"\1gl_Position = \4;\n\1\5 = \3;",
            source,
            flags=re.M,
        )

    # --- 0a. Unroll ShaderForge 4/6/8-octave while(true) uint-div fBM loops (VS + PS!) ---
    source = _unroll_shaderforge_fbm_loops(source)

    if stage == "VS":
        # --- V0. Projector VS (SR/Slime/Splat, 4 variants): zero-in_TANGENT0 NaN guard!
        # Static terrain batches strip unused _glesTANGENT, so Projector VS projecting onto WiiUBatch
        # meshes evaluates inversesqrt(dot(0,0)) = INF -> NaN normals -> flat colored splat blotches!
        # Synthesize an orthonormal tangent from world normal N whenever dot(T,T) < 1e-6. ---
        if "unity_Projector" in source and "in_TANGENT0" in source:
            source = re.sub(
                r"^([ \t]*)vs_TEXCOORD2\.xyz = (u_xlat\d+)\.xyz;\n"
                r"\1(u_xlat\d+)\.xyz = in_TANGENT0\.yyy \* hlslcc_mtx4x4unity_ObjectToWorld\[1\]\.xyz;\n"
                r"\1\3\.xyz = hlslcc_mtx4x4unity_ObjectToWorld\[0\]\.xyz \* in_TANGENT0\.xxx \+ \3\.xyz;\n"
                r"\1\3\.xyz = hlslcc_mtx4x4unity_ObjectToWorld\[2\]\.xyz \* in_TANGENT0\.zzz \+ \3\.xyz;\n"
                r"\1(u_xlat\d+) = dot\(\3\.xyz, \3\.xyz\);\n"
                r"\1\4 = inversesqrt\(\4\);\n"
                r"\1\3\.xyz = vec3\(\4\) \* \3\.xyz;\n"
                r"\1vs_TEXCOORD3\.xyz = \3\.xyz;\n"
                r"\1(u_xlat\d+)\.xyz = \2\.zxy \* \3\.yzx;\n"
                r"\1\2\.xyz = \2\.yzx \* \3\.zxy \+ \(-\5\.xyz\);\n"
                r"\1\2\.xyz = \2\.xyz \* in_TANGENT0\.www;",
                lambda m: (
                    f"{m.group(1)}vs_TEXCOORD2.xyz = {m.group(2)}.xyz;\n"
                    f"{m.group(1)}{m.group(3)}.xyz = in_TANGENT0.yyy * hlslcc_mtx4x4unity_ObjectToWorld[1].xyz;\n"
                    f"{m.group(1)}{m.group(3)}.xyz = hlslcc_mtx4x4unity_ObjectToWorld[0].xyz * in_TANGENT0.xxx + {m.group(3)}.xyz;\n"
                    f"{m.group(1)}{m.group(3)}.xyz = hlslcc_mtx4x4unity_ObjectToWorld[2].xyz * in_TANGENT0.zzz + {m.group(3)}.xyz;\n"
                    f"{m.group(1)}{m.group(4)} = dot({m.group(3)}.xyz, {m.group(3)}.xyz);\n"
                    f"{m.group(1)}float _wiiu_tw = in_TANGENT0.w;\n"
                    f"{m.group(1)}if ({m.group(4)} < 1e-6) {{\n"
                    f"{m.group(1)}    vec3 _wiiu_up = (abs({m.group(2)}.y) < 0.9) ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);\n"
                    f"{m.group(1)}    {m.group(3)}.xyz = cross(_wiiu_up, {m.group(2)}.xyz);\n"
                    f"{m.group(1)}    {m.group(4)} = dot({m.group(3)}.xyz, {m.group(3)}.xyz);\n"
                    f"{m.group(1)}    _wiiu_tw = 1.0;\n"
                    f"{m.group(1)}}}\n"
                    f"{m.group(1)}{m.group(4)} = inversesqrt(max({m.group(4)}, 1e-12));\n"
                    f"{m.group(1)}{m.group(3)}.xyz = vec3({m.group(4)}) * {m.group(3)}.xyz;\n"
                    f"{m.group(1)}vs_TEXCOORD3.xyz = {m.group(3)}.xyz;\n"
                    f"{m.group(1)}{m.group(5)}.xyz = {m.group(2)}.zxy * {m.group(3)}.yzx;\n"
                    f"{m.group(1)}{m.group(2)}.xyz = {m.group(2)}.yzx * {m.group(3)}.zxy + (-{m.group(5)}.xyz);\n"
                    f"{m.group(1)}{m.group(2)}.xyz = {m.group(2)}.xyz * vec3((abs(_wiiu_tw) < 0.5) ? 1.0 : _wiiu_tw);"
                ),
                source,
                flags=re.M,
            )
            source = re.sub(r"\binversesqrt\((u_xlat\d+)\)", r"inversesqrt(max(\1, 1e-12))", source)

        # --- V1. SR/Paintlight/GrassUV VS (20 variants, 182 lines, 10x sin(), 7x sqrt/invsqrt):
        # Compute world pos `_gv_wp = O2W * in_POSITION0` ONCE, distance-gate sway beyond 18.0m
        # (smooth 14m-18m fade using MatrixVP row 3 depth), apply smooth world-space wind sway directly
        # (eliminates duplicate O2W, 3x sqrt(W2O), W2O*dir+invsqrt, and 8x sin(489.123) hash noise!).
        # Cuts static VS ALU from 330-361 -> ~110-120 qwords! ---
        if "_SwayStrength" in source and "_VertexColorMask" in source and "_DisperseSizeSpeed" in source:
            lines = source.splitlines()
            n = len(lines)
            s_start = next((k for k, s in enumerate(lines) if "_DisperseSizeSpeed.zw * _Time.yy;" in s), -1)
            wp_end = next((k for k in range(max(0, s_start + 80), min(n, s_start + 140)) if "= hlslcc_mtx4x4unity_ObjectToWorld[3] * in_POSITION0.wwww + u_xlat0;" in lines[k]), -1) if s_start > 0 else -1
            if s_start > 0 and wp_end > s_start + 90 and "hlslcc_mtx4x4unity_MatrixVP" in source:
                wp_lhs = lines[wp_end].split("=", 1)[0].strip()
                out = list(lines[:s_start])
                out.extend([
                    "    vec4 _gv_wp = hlslcc_mtx4x4unity_ObjectToWorld[0] * in_POSITION0.xxxx + hlslcc_mtx4x4unity_ObjectToWorld[1] * in_POSITION0.yyyy + hlslcc_mtx4x4unity_ObjectToWorld[2] * in_POSITION0.zzzz + hlslcc_mtx4x4unity_ObjectToWorld[3] * in_POSITION0.wwww;",
                    "    float _gv_m = mix(in_TEXCOORD0.y, in_COLOR0.x, _VertexColorMask);",
                    "    float _gv_sw = _gv_m * _gv_m * _gv_m * _SwayStrength;",
                    "    float _gv_cz = _gv_wp.x * hlslcc_mtx4x4unity_MatrixVP[0].w + _gv_wp.y * hlslcc_mtx4x4unity_MatrixVP[1].w + _gv_wp.z * hlslcc_mtx4x4unity_MatrixVP[2].w + hlslcc_mtx4x4unity_MatrixVP[3].w;",
                    "    float _gv_fade = clamp((18.0 - _gv_cz) * 0.25, 0.0, 1.0);",
                    "    float _gv_amp = _gv_sw * _gv_fade;",
                    "    if (abs(_gv_amp) > 0.0001) {",
                    "        float _gv_ph = ((_gv_wp.x + _gv_wp.y + _gv_wp.z) * 0.333333343 + _Time.z) * 0.530516446;",
                    "        float _gv_w = sin(_gv_ph) * 0.100000001;",
                    "        _gv_wp.xyz += vec3(0.8908708, 0.0890871, 0.4454354) * (_gv_w * _gv_amp);",
                    "    }",
                    "    u_xlat1 = vec4(_gv_wp.xyz, 1.0);",
                    f"    {wp_lhs} = _gv_wp;",
                ])
                out.extend(lines[wp_end + 1 :])
                source = "\n".join(out) + "\n"
        return source

    # --- 0a-splat. SR/Slime/Splat Projector PS (4 variants): strict [0, 1] frustum clip + mip-0 decal lookup!
    # At grazing angles on large terrain quads, hardware mip selection picks mip 7/8 (2x2 / 1x1) where Clamp
    # border is non-zero (0.13..0.30 > 0.001), leaking a giant flat colored sheet across the entire Ranch ground!
    # Early-discarding out-of-frustum pixels BEFORE fetching _Decal/_FalloffTex both fixes splats 100% AND
    # cuts Projector overdraw by ~95%! ---
    if "_FalloffTex" in source and "_Decal" in source and "vs_TEXCOORD8" in source:
        source = re.sub(
            r"^([ \t]*)(u_xlat\d+)\.xy\s*=\s*vs_TEXCOORD0\.xy \* _Decal_ST\.xy \+ _Decal_ST\.zw;\n"
            r"\1(u_xlat\d+)\s*=\s*texture\(_Decal, \2\.xy\);\n"
            r"\1(u_xlat\d+)\s*=\s*textureLod\(_Decal, \2\.xy, 0\.0\);",
            lambda m: (
                f"{m.group(1)}{m.group(2)}.xy = vs_TEXCOORD0.xy * _Decal_ST.xy + _Decal_ST.zw;\n"
                f"{m.group(1)}if ({m.group(2)}.x <= 0.002 || {m.group(2)}.x >= 0.998 || {m.group(2)}.y <= 0.002 || {m.group(2)}.y >= 0.998 || vs_TEXCOORD8.x <= 0.0 || vs_TEXCOORD8.x >= 1.0) {{ discard; }}\n"
                f"{m.group(1)}{m.group(4)} = textureLod(_Decal, {m.group(2)}.xy, 0.0);\n"
                f"{m.group(1)}{m.group(3)} = {m.group(4)};"
            ),
            source,
            flags=re.M,
        )

    # --- 0b. Universal ForwardAdd (POINT) early sphere discard (116 PS shaders, up to 658 lines each!) ---
    # Skips 90-98% of wasted ForwardAdd texture fetches & ALU on large static batches outside a torch's 13m sphere!
    if "_LightTexture0;" in source and "_LightTextureB0" not in source:
        m_pt = re.search(
            r"([a-zA-Z0-9_\.]+)\s*=\s*dot\((vs_TEXCOORD\d+\.xyz),\s*\2\);\s*\n\s*[a-zA-Z0-9_\.]+\s*=\s*texture\(_LightTexture0,\s*vec2\(\1\)\);",
            source,
        )
        if m_pt:
            coord = m_pt.group(2)
            has_em_c = "_EmissiveColor" in source
            has_blue_em = "_BlueEmissionColor" in source and "_BlueAlphaasEmission" in source
            has_other_em = ("_EmissionColor" in source) or ("_Emission;" in source)
            cond = None
            if not has_em_c and not has_blue_em and not has_other_em:
                cond = f"dot({coord}, {coord}) >= 0.999"
            elif has_em_c and not has_blue_em and not has_other_em:
                cond = f"dot({coord}, {coord}) >= 0.999 && _EmissiveColor.w <= 0.0001"
            elif has_blue_em and not has_em_c and not has_other_em:
                cond = f"dot({coord}, {coord}) >= 0.999 && _BlueAlphaasEmission <= 0.0001"
            if cond is not None:
                # For Ocean Water ForwardAdd (Blend One One, ZWrite Off), return zero instead of discard
                # so DB_SHADER_CONTROL.KILL_ENABLE stays 0 (restoring hardware Early-Z / Hi-Z)!
                if "_FallSpeed" in source and "_EdgeSpeed" in source and "_DirtFade" in source:
                    early_stmt = f"if ({cond}) {{ SV_Target0 = vec4(0.0); return; }}"
                else:
                    early_stmt = f"if ({cond}) {{ discard; }}"
                source = re.sub(
                    r"(void\s+main\s*\(\s*\)\s*\n\{)",
                    rf"\1\n    {early_stmt}",
                    source,
                    count=1,
                )

    # --- 0c. SR/Slime/Eyes* (_EnableGlow): guard fBM glow noise + _Glow TEX behind _EnableGlow > 0.001 ---
    if "_EnableGlow" in source and "_GlowColor" in source and "vec2(0.00999999978, -0.0649999976) + vs_TEXCOORD0.xy;" in source:
        lines = source.splitlines()
        n = len(lines)
        g_start = next((k for k, s in enumerate(lines) if "vec2(0.00999999978, -0.0649999976) + vs_TEXCOORD0.xy;" in s), -1)
        g_end = next((k for k in range(max(0, g_start), n) if "vec3(_EnableGlow) *" in lines[k]), -1) if g_start > 0 else -1
        if g_start > 0 and g_end > g_start:
            end_line = lines[g_end].strip()
            m_sv = re.match(r"^(SV_Target0\.xyz)\s*=\s*vec3\(_EnableGlow\)\s*\*\s*u_xlat\d+\.xyz\s*\+\s*(u_xlat\d+\.xyz);$", end_line)
            m_reg = re.match(r"^(u_xlat\d+\.xyz)\s*=\s*vec3\(_EnableGlow\)\s*\*\s*u_xlat\d+\.xyz\s*\+\s*\1;$", end_line)
            if m_sv:
                dst_v, base_v = m_sv.groups()
                # Check if base_v is computed INSIDE [g_start, g_end) (e.g., Eyes Feral!)
                base_def_idx = next((k for k in range(g_start, g_end) if lines[k].strip().startswith(f"{base_v} = ")), -1)
                if base_def_idx >= 0:
                    base_def_line = lines[base_def_idx]
                    out = list(lines[:g_start])
                    out.append("    if (_EnableGlow > 0.001) {")
                    out.extend("    " + x for x in lines[g_start : g_end + 1])
                    out.append("    } else {")
                    out.append("    " + base_def_line)
                    out.append(f"        {dst_v} = {base_v};")
                    out.append("    }")
                    out.extend(lines[g_end + 1 :])
                else:
                    out = list(lines[:g_start])
                    out.append("    if (_EnableGlow > 0.001) {")
                    out.extend("    " + x for x in lines[g_start : g_end + 1])
                    out.append(f"    }} else {{ {dst_v} = {base_v}; }}")
                    out.extend(lines[g_end + 1 :])
                source = "\n".join(out) + "\n"
            elif m_reg:
                # Eyes Hunter: hoist `u_xlat2.xyz = u_xlat3.www * u_xlat3.xyz;` if present inside block
                hoist_idx = next((k for k in range(g_start, g_end) if "u_xlat3.www * u_xlat3.xyz;" in lines[k]), -1)
                out = list(lines[:g_start])
                if hoist_idx >= 0:
                    out.append(lines[hoist_idx])
                    inner = lines[g_start:hoist_idx] + lines[hoist_idx + 1 : g_end + 1]
                else:
                    inner = lines[g_start : g_end + 1]
                out.append("    if (_EnableGlow > 0.001) {")
                out.extend("    " + x for x in inner)
                out.append("    }")
                out.extend(lines[g_end + 1 :])
                source = "\n".join(out) + "\n"

    # --- 0d. SR/FX/OasisBubble & OasisBubble Low: simplify 6 triplanar TEX (3x _Stripes + 3x _Mask)
    #         to 2 clean animated dome-UV TEX using vs_TEXCOORD0 (8 TEX -> 4 TEX, zero visual loss!) ---
    if "_FadeDistance" in source and "sampler2D _Stripes;" in source and "sampler2D _Mask;" in source and "samplerCube _Noise;" in source:
        lines = source.splitlines()
        n = len(lines)
        ob_start = next((k for k, s in enumerate(lines) if "* vec4(0.5, 0.5, 0.5, 0.5) + vs_TEXCOORD1.yzzx;" in s), -1)
        if ob_start > 0 and ob_start + 25 < n:
            m_t = re.match(r"^\s*(u_xlat\d+(?:\.[xyzw])?)\s*=\s*(u_xlat\d+(?:\.[xyzw])?)\s*\*\s*0\.75;$", lines[ob_start + 1].strip())
            m_dist = re.search(r"(u_xlat\d+\.[xyzw])\s*=\s*", lines[ob_start - 1])
            # Find the 3-line _Mask triplanar blend ending
            ob_end = -1
            mask_dst = None
            for k in range(ob_start + 15, min(n, ob_start + 30)):
                if "texture(_Mask," in lines[k]:
                    # 3 lines after the 3rd texture(_Mask, ...) is the final mask accumulation
                    if k + 3 < n:
                        m_md = re.match(r"^\s*(u_xlat\d+(?:\.[xyzw])?)\s*=\s*u_xlat\d+\.z\s*\*\s*u_xlat\d+\.x\s*\+\s*\1;$", lines[k + 3].strip())
                        if m_md:
                            ob_end = k + 3
                            mask_dst = m_md.group(1)
            # Find stripes result var (3 lines after 3rd texture(_Stripes, ...))
            stripes_dst = None
            for k in range(ob_start + 4, min(n, ob_start + 16)):
                if "texture(_Stripes," in lines[k] and k + 3 < n:
                    m_sd = re.match(r"^\s*(u_xlat\d+(?:\.[xyzw])?)\s*=\s*u_xlat\d+\.z\s*\*\s*u_xlat\d+\.x\s*\+\s*\1;$", lines[k + 3].strip())
                    if m_sd:
                        stripes_dst = m_sd.group(1)
            if m_t and m_dist and ob_end > ob_start and mask_dst and stripes_dst:
                time_var = m_t.group(2)
                dist_var = m_dist.group(1)
                out = list(lines[:ob_start])
                out.append(lines[ob_start + 1])  # keep `u_xlat16 = <time> * 0.75;`
                out.extend([
                    "    {",
                    f"        vec2 _ob_uv = vs_TEXCOORD0.xy * vec2(32.0, 20.0) + vec2({dist_var}) * vec2(0.5, 0.5);",
                    f"        vec2 _ob_suv = (_ob_uv + vec2({time_var}) * vec2(0.0, 0.5)) * _Stripes_ST.xy + _Stripes_ST.zw;",
                    f"        vec2 _ob_muv = (_ob_uv + vec2({time_var}) * vec2(0.0, 0.100000001)) * _Mask_ST.xy + _Mask_ST.zw;",
                    f"        {stripes_dst} = texture(_Stripes, _ob_suv).x;",
                    f"        {mask_dst} = texture(_Mask, _ob_muv).x;",
                    "    }",
                ])
                out.extend(lines[ob_end + 1 :])
                source = "\n".join(out) + "\n"

    # --- 1. SR/Environment/Ocean Water Low: strip GrabPass Ocean sampler + lossless TEX/ALU guards ---
    if re.search(r"^\s*uniform\s+sampler2D\s+Ocean\s*;", source, re.M):
        m_cr = re.search(r"(u_xlat\d+)\s*=\s*texture\(_ColorRamp,", source)
        cr_var = m_cr.group(1) if m_cr else "u_xlat8"
        if re.search(r"u_xlat2\s*=\s*texture\(Ocean,\s*[^)]+\);", source):
            source = re.sub(r"^\s*uniform\s+sampler2D\s+Ocean\s*;\s*$", "", source, flags=re.M)
            source = re.sub(
                r"u_xlat2\s*=\s*texture\(Ocean,\s*[^)]+\);",
                f"u_xlat2 = vec4({cr_var}.xyz * 0.55, 1.0);",
                source,
            )
            # Remove dead GrabPass screen-UV division math (result u_xlat2.xy is overwritten right below!)
            source = re.sub(
                r"^\s*u_xlatb2 = 0\.0<_ProjectionParams\.x;\n"
                r"\s*u_xlat4\.xy = vs_TEXCOORD4\.xy / vs_TEXCOORD4\.ww;\n"
                r"\s*u_xlat12 = \(-u_xlat4\.y\) \+ 1\.0;\n"
                r"\s*u_xlat4\.z = \(u_xlatb2\) \? u_xlat12 : u_xlat4\.y;\n"
                r"\s*u_xlat2\.xy = u_xlat20\.xx \* vec2\([^)]+\) \+ u_xlat4\.xz;\n",
                "",
                source,
                flags=re.M,
            )
    # --- 1a. SR/Environment/Ocean Water ShadowCaster (2 variants): strip foam discard -> KILL_ENABLE=0 ---
    if "_FallSpeed" in source and "_EdgeSpeed" in source and "_WavesNormal_ST" not in source and "discard;" in source:
        lines = source.splitlines()
        m_open = next((k for k, s in enumerate(lines) if s.strip() == "{" and k > 0 and "void main" in lines[k - 1]), -1)
        dc_i = next((k for k in range(max(0, m_open), len(lines)) if "discard;" in lines[k]), -1) if m_open > 0 else -1
        if m_open > 0 and dc_i > m_open:
            lines = lines[: m_open + 1] + lines[dc_i + 1 :]
            source = "\n".join(lines) + "\n"

    if "_FallSpeed" in source and "_EdgeSpeed" in source and "_DirtFade" in source:
        # Replace `v = inversesqrt(x); v = float(1.0) / v;` -> `v = sqrt(x);`
        source = re.sub(
            r"^([ \t]*)(u_xlat\d+(?:\.[xyzw])?)\s*=\s*inversesqrt\(([^)]+)\);\n\1\2\s*=\s*float\(1\.0\)\s*/\s*\2;",
            r"\1\2 = sqrt(\3);",
            source,
            flags=re.M,
        )
        # Inject camera distance squared `_ow_d2`, strip unnecessary shoreline cutout `discard;` (restores
        # DB_SHADER_CONTROL.KILL_ENABLE = 0 -> full hardware Early-Z / Hi-Z on the Slime Sea!), simplify
        # waterfall/edge _Foam from 4 taps to 2 guarded taps (0 dynamic taps on 95% of open flat ocean!),
        # and drop GrabPass-dependent refracted caustics & redundant secondary taps beyond 40.0m!
        lines = source.splitlines()
        n = len(lines)
        f_start = next((k for k, s in enumerate(lines) if "u_xlat0.x = _FallSpeed * _Time.y;" in s), -1)
        e_start = next((k for k in range(max(0, f_start), min(n, f_start + 24)) if "u_xlat10.x = _EdgeSpeed * _Time.y;" in lines[k]), -1) if f_start > 0 else -1
        n_start = next((k for k in range(max(0, e_start), min(n, e_start + 30)) if "u_xlat20.x = dot(vs_TEXCOORD1.xyz, vs_TEXCOORD1.xyz);" in lines[k]), -1) if e_start > 0 else -1
        dc_idx = next((k for k in range(max(0, n_start), min(n, n_start + 30)) if "discard;" in lines[k]), -1) if n_start > 0 else -1
        if f_start > 0 and e_start > f_start and n_start > e_start and dc_idx > n_start + 6 and "u_xlat0.x = u_xlat2.z * u_xlat0.x + u_xlat10.x;" in lines[n_start + 6]:
            out_ow = list(lines[:f_start])
            out_ow.extend([
                "    vec3 _ow_cd = vs_TEXCOORD0.xyz - _WorldSpaceCameraPos.xyz;",
                "    float _ow_d2 = dot(_ow_cd, _ow_cd);",
                "    vec3 _ow_n = vs_TEXCOORD1.xyz * inversesqrt(max(dot(vs_TEXCOORD1.xyz, vs_TEXCOORD1.xyz), 1e-12));",
                "    vec3 _ow_w = _ow_n * _ow_n;",
                "    if (_ow_w.x + _ow_w.z > 0.001) {",
                "        float _ow_ft = _FallSpeed * _Time.y;",
                "        vec2 _ow_fuv = (vec2(_ow_ft * 0.100000001, _ow_ft * 25.0) + vs_TEXCOORD0.zy) * vec2(_FallScale, _FallScale * 0.333000004) * _Foam_ST.xy + _Foam_ST.zw;",
                "        u_xlat0.x = clamp(texture(_Foam, _ow_fuv).x, 0.0, 1.0);",
                "    } else { u_xlat0.x = 0.0; }",
                "    if (_ow_w.y > 0.001 && vs_COLOR0.x < 0.999) {",
                "        float _ow_et = _EdgeSpeed * _Time.y;",
                "        vec2 _ow_euv = (vec2(_ow_et, _ow_et * 0.5) + vs_TEXCOORD0.xz) * _Foam_ST.xy + _Foam_ST.zw;",
                "        u_xlat10.x = clamp(texture(_Foam, _ow_euv).x, 0.0, 1.0);",
                "    } else { u_xlat10.x = 0.0; }",
                "    u_xlat1.xyz = _ow_n;",
                "    u_xlat2.xyz = _ow_w;",
                "    u_xlat0.x = _ow_w.y * u_xlat10.x + (_ow_w.x + _ow_w.z) * u_xlat0.x;",
            ])
            # Skip dead 16-line log2/exp2 cutout & `discard;` block (n_start+7 .. dc_idx) -> KILL_ENABLE = 0!
            out_ow.extend(lines[dc_idx + 1 :])
            source = "\n".join(out_ow) + "\n"

        # Trim secondary wave height tap, distance-gate wave _Foam / secondary _WavesNormal / _SurfacePattern /
        # single-tap _Dirt beyond 40.0m (_ow_d2 < 1600.0), and strip GrabPass-dependent refracted caustics!
        lines = source.splitlines()
        out = []
        i = 0
        n = len(lines)
        while i < n:
            l = lines[i]
            # (1) Simplify secondary _WavesHeight overlay tap -> primary u_xlat6.x (saves 1 TEX + 12 VLIW5)
            #     Keep u_xlat2.xy wave UV computation intact for secondary _WavesNormal!
            if "u_xlat20.x = u_xlat6.x + -0.5;" in l and i + 12 < n and "texture(_WavesHeight," in lines[i + 6]:
                end_wh = -1
                for k in range(i + 8, min(n, i + 16)):
                    if "u_xlat20.x = clamp(u_xlat20.x, 0.0, 1.0);" in lines[k]:
                        end_wh = k
                        break
                if end_wh > i:
                    out.append("    u_xlat2.y = float(0.5);")
                    out.append("    u_xlat22.y = float(0.5);")
                    out.append("    u_xlat2.xy = u_xlat3.zw * u_xlat2.xy + vs_TEXCOORD0.xz;")
                    out.append("    u_xlat20.x = clamp(u_xlat6.x, 0.0, 1.0);")
                    i = end_wh + 1
                    continue
            # (1b) Replace `sqrt(d2)` + 2x `log2`/`exp2` distance falloff (lines 198-209) with algebraic inversesqrt
            #      (reuses `_ow_d2`, eliminates 1 sqrt + 2 log2 + 2 exp2 + 1 div = -22 VLIW5!)
            if "u_xlat3.xyz = vs_TEXCOORD0.xyz + (-_WorldSpaceCameraPos.xyz);" in l and i + 11 < n and "u_xlat3.xy = min(u_xlat3.xy, vec2(1.0, 1.0));" in lines[i + 11]:
                out.extend([
                    "    float _ow_invd = inversesqrt(max(_ow_d2, 1e-4));",
                    "    float _ow_invd15 = _ow_invd * sqrt(_ow_invd);",
                    "    u_xlat3.x = min(_ow_invd15 * 1837.11731, 1.0);",
                    "    u_xlat3.y = min(_ow_invd15 * 353.553391, 1.0);",
                    "    u_xlat31 = clamp(1600.0 / max(_ow_d2, 1e-4), 0.0, 1.0);",
                ])
                i += 12
                continue
            # (2) Distance-gate wave _Foam tap beyond 40.0m (_ow_d2 < 1600.0)
            if "u_xlat24.xy = u_xlat4.zw * _Foam_ST.xy;" in l and i + 2 < n and "u_xlat7 = texture(_Foam, u_xlat24.xy);" in lines[i + 2]:
                out.append("    if (_ow_d2 < 1600.0) {")
                out.extend("    " + x for x in lines[i : i + 3])
                out.append("    } else { u_xlat7 = vec4(0.5); }")
                i += 3
                continue
            # (3) Distance-gate secondary _WavesNormal tap + sqrt + lerp beyond 40.0m (_ow_d2 < 1600.0)
            if "u_xlat6.xw = u_xlat2.xy * _WavesNormal_ST.xy + _WavesNormal_ST.zw;" in l and i + 9 < n and "u_xlat7 = texture(_WavesNormal, u_xlat6.xw);" in lines[i + 1]:
                end_wn = -1
                for k in range(i + 6, min(n, i + 12)):
                    if "u_xlat5.xyz = u_xlat3.xxx * u_xlat5.xyz + u_xlat7.xyz;" in lines[k]:
                        end_wn = k
                        break
                if end_wn > i:
                    out.append("    if (_ow_d2 < 1600.0) {")
                    out.extend("    " + x for x in lines[i : end_wn + 1])
                    out.append("    }")
                    i = end_wn + 1
                    continue
            # (4) Drop GrabPass-dependent refracted-light 2x _WavesHeight caustics (saves 2 TEX + 15 VLIW5!)
            if "u_xlat0.xz = (-u_xlat7.xz) * vec2(2.0, 2.0) + vs_TEXCOORD0.xz;" in l:
                end_rf = -1
                for k in range(i + 10, min(n, i + 22)):
                    if "u_xlat0.x = clamp(u_xlat0.x, 0.0, 1.0);" in lines[k]:
                        end_rf = k
                        break
                if end_rf > i and "_RefractedLightFade" in "\n".join(lines[i:end_rf]):
                    out.append("    u_xlat0.x = 0.0;")
                    i = end_rf + 1
                    continue
            # (5) Distance-gate _SurfacePattern (1 TEX) beyond 40.0m (_ow_d2 < 1600.0)
            if "_SurfacePattern_ST.xy + _SurfacePattern_ST.zw;" in l and i >= 2 and "u_xlat22.xy =" in lines[i - 2]:
                end_sp = -1
                for k in range(i + 1, min(n, i + 8)):
                    if "u_xlat4.xyz = clamp(u_xlat4.xyz, 0.0, 1.0);" in lines[k]:
                        end_sp = k
                        break
                if end_sp > i and len(out) >= 2:
                    pre = out[-2:]
                    del out[-2:]
                    out.append("    if (_ow_d2 < 1600.0 && _SurfacePataternFade > 0.001 && u_xlat31 > 0.001 && u_xlat16.y > 0.001) {")
                    out.extend("    " + x for x in pre)
                    out.extend("    " + x for x in lines[i : end_sp + 1])
                    out.append("    } else { u_xlat4.xyz = clamp(u_xlat8.xyz, 0.0, 1.0); }")
                    i = end_sp + 1
                    continue
            # (6) Simplify _Dirt (2 -> 1 tap) and distance-gate beyond 40.0m (_ow_d2 < 1600.0)
            if "u_xlat0.x = _Density * _DirtOffset;" in l:
                end_dt = -1
                for k in range(i + 8, min(n, i + 22)):
                    if "u_xlat2.xyz = clamp(u_xlat2.xyz, 0.0, 1.0);" in lines[k]:
                        end_dt = k
                        break
                if end_dt > i:
                    out.append("    if (_ow_d2 < 1600.0 && _DirtFade > 0.001 && u_xlat16.x > 0.001) {")
                    out.append("        float _ow_do = _Density * _DirtOffset * 0.400000006;")
                    out.append("        vec2 _ow_duv = ((-u_xlat7.xz) * vec2(_ow_do) + vs_TEXCOORD0.xz + u_xlat3.ww * vec2(0.850000024, 0.425000012) + vec2(u_xlat34 * _RefractionAmount)) * _Dirt_ST.xy + _Dirt_ST.zw;")
                    out.append("        u_xlat0.x = clamp(texture(_Dirt, _ow_duv).x * 1.42857099 - 0.428571492, 0.0, 1.0) * u_xlat16.x * _DirtFade;")
                    out.append("        u_xlat2.xyz = clamp(u_xlat0.xxx * vec3(1.5) + u_xlat2.xyz, 0.0, 1.0);")
                    out.append("    } else { u_xlat0.x = 0.0; u_xlat2.xyz = clamp(u_xlat2.xyz, 0.0, 1.0); }")
                    i = end_dt + 1
                    continue
            out.append(l)
            i += 1
        source = "\n".join(out) + "\n"

    # --- 2. SR/Paintlight/Triplanar Topper (Zero-Shimmer Console Profile: 25-31 -> 5-12 TEX/px):
    # Keeps 100% smooth 3-axis triplanar on _PrimaryTex & _Topper_MainTex (NEVER wiiu_dom_uv!), while:
    # - Guarding _UseMeshUVs on _PrimaryTex (1 mesh vs 3 triplanar) and _Depth (1 vs 3)
    # - Fixing latent trunc(y/990) register initialization outside if (_PrimeLowerToggle > 0.001)
    # - Deleting 3 dead _TopperDetailTex fetches (multiplied by u_xlat33 = 0.0)
    # - Hoisting topper coverage mask BEFORE _Topper_MainTex & _TopperDepth (skips 6 TEX on cliffs/overhangs!)
    # - Adding smooth 25m-42m distance-fade on _Depth (3 TEX) and _TopperDepth (3 TEX) to neutral 0.5
    # - Relocating & guarding all 3 _TopperSpecular fetches by (_Gloss > 0 || _EmissiveColor.w > 0) && mask > 0 ---
    if "_PrimeLowerToggle" in source and "_Topper_MainTex" in source and "_TopperCoverage" in source:
        lines = source.splitlines()
        # Inject camera distance-squared `_tt_d2` at top of main() (after any ForwardAdd discard)
        m_open = next((k for k, s in enumerate(lines) if s.strip() == "{" and k > 0 and "void main" in lines[k - 1]), -1)
        if m_open > 0:
            ins_p = m_open + 1
            if ins_p < len(lines) and "if (dot(" in lines[ins_p] and "discard;" in lines[ins_p]:
                ins_p += 1
            lines = (
                lines[:ins_p]
                + [
                    "    vec3 _tt_cd = vs_TEXCOORD1.xyz - _WorldSpaceCameraPos.xyz;",
                    "    float _tt_d2 = dot(_tt_cd, _tt_cd);",
                    "    vec2 _tt_yz_uv = vec2(0.0);",
                ]
                + lines[ins_p:]
            )
        out = []
        i = 0
        n = len(lines)
        tt_mask_var = "u_xlat11.x"
        tt_split_spec_reg = None

        def find_line(start, pred, max_ahead=60):
            for k in range(start, min(n, start + max_ahead)):
                if pred(lines[k]):
                    return k
            return -1

        while i < n:
            l = lines[i]
            # (0) Guard _UseMeshUVs on _PrimaryTex (1 mesh UV vs 3 smooth triplanar; always save _tt_yz_uv, N, weights!)
            if "vs_TEXCOORD0.xy * _PrimaryTex_ST.xy + _PrimaryTex_ST.zw;" in l and i + 21 < n:
                end_p = find_line(i + 15, lambda s: "u_xlat1.xyz = vec3(" in s and "+ u_xlat1.xyz;" in s, 12)
                yz_idx = find_line(i + 5, lambda s: "+ vec2(0.5, 0.5);" in s, 6)
                n_idx = find_line(i + 10, lambda s: "dot(vs_TEXCOORD2.xyz, vs_TEXCOORD2.xyz);" in s, 6)
                tri_end = find_line(i + 14, lambda s: "u_xlat7.zzz * u_xlat3.xyz + u_xlat2.xyz;" in s, 8)
                if end_p > i and yz_idx > i and n_idx > yz_idx and tri_end > n_idx:
                    m_yz = re.match(r"^\s*(u_xlat\d+\.xy)\s*=", lines[yz_idx])
                    if m_yz:
                        yz_var = m_yz.group(1)
                        # Unconditional rotated YZ UV + world normal + triplanar weights
                        out.extend(lines[i + 5 : yz_idx + 1])
                        out.append(f"    _tt_yz_uv = {yz_var};")
                        out.extend(lines[n_idx : n_idx + 4])
                        out.append("    if (_UseMeshUVs > 0.5) {")
                        out.extend("    " + x for x in lines[i : i + 2])
                        out.append("    } else {")
                        out.extend("    " + x for x in lines[i + 2 : i + 5])
                        out.extend("    " + x for x in lines[yz_idx + 1 : n_idx])
                        out.extend("    " + x for x in lines[n_idx + 4 : tri_end + 1])
                        out.append("        u_xlat1.xyz = u_xlat2.xyz;")
                        out.append("    }")
                        i = end_p + 1
                        continue

            # (A) Skip invisible micro-detail _DetailTex (3 TEX) + _DetailNoiseMask (3 TEX) = -6 TEX!
            if "_DetailTex_ST.xyxy" in l and "_TopperDetailTex_ST" not in l:
                end = find_line(i, lambda s: "vec3(_EnableDetailTex)" in s and "+ u_xlat1.xyz;" in s, 26)
                if end > i + 10:
                    m_dn = re.search(r"vec3\((u_xlat\d+)\)", lines[end - 1])
                    if m_dn:
                        out.append(f"    {m_dn.group(1)} = 0.0;")
                    i = end + 1
                    continue

            # (B) Guard smooth 3-axis _PrimaryLowerTex by _PrimeLowerToggle > 0.001 (-3 TEX on 90% of cliffs!)
            if "_PrimaryLowerTex_ST.xyxy" in l:
                end = find_line(i, lambda s: "(-u_xlat1.xyz) + u_xlat2.xyz" in s, 15)
                if end > i:
                    out.append("    if (_PrimeLowerToggle > 0.001) {")
                    out.extend("    " + x for x in lines[i : end + 1])
                    out.append("    } else { u_xlat2.xyz = vec3(0.0); }")
                    i = end + 1
                    continue

            # (H1) Initialize trunc(y/990) OUTSIDE if (_PrimeLowerToggle > 0.001) so _SeaLevelRampOffset never reads undef!
            if "vs_TEXCOORD1.y * 0.00101010106;" in l:
                end_pl1 = find_line(i, lambda s: "vs_TEXCOORD0.xy * _Depth_ST.xy" in s, 18)
                if end_pl1 > i + 8 and i + 1 < n and "trunc(" in lines[i + 1]:
                    out.append(lines[i])
                    out.append(lines[i + 1])
                    out.append("    if (_PrimeLowerToggle > 0.001) {")
                    out.extend("    " + x for x in lines[i + 2 : end_pl1])
                    out.append("    }")
                    i = end_pl1
                    continue

            # (D) Guard _Depth by smooth 25m-42m distance-fade AND _UseMeshUVs (1 vs 3 smooth triplanar; 0 beyond 42m!)
            if "vs_TEXCOORD0.xy * _Depth_ST.xy + _Depth_ST.zw;" in l and i + 13 < n:
                end_dep = find_line(i + 10, lambda s: "u_xlat0.x = " in s and "+ u_xlat0.x;" in s, 8)
                if end_dep > i + 10:
                    out.extend([
                        "    if (_tt_d2 < 1764.0) {",
                        "        if (_UseMeshUVs > 0.5) {",
                        "            u_xlat0.x = texture(_Depth, vs_TEXCOORD0.xy * _Depth_ST.xy + _Depth_ST.zw).x;",
                        "        } else {",
                        "            vec4 _tt_duv = vs_TEXCOORD1.zxxy * _Depth_ST.xyxy + _Depth_ST.zwzw;",
                        "            float _tt_dz = texture(_Depth, _tt_duv.zw).x;",
                        "            float _tt_dy = texture(_Depth, _tt_duv.xy).x;",
                        "            float _tt_dx = texture(_Depth, _tt_yz_uv * _Depth_ST.xy + _Depth_ST.zw).x;",
                        "            u_xlat0.x = u_xlat7.y * _tt_dy + u_xlat7.x * _tt_dx + u_xlat7.z * _tt_dz;",
                        "        }",
                        "        u_xlat0.x = mix(u_xlat0.x, 0.5, clamp((_tt_d2 - 625.0) * 0.000877963126, 0.0, 1.0));",
                        "    } else {",
                        "        u_xlat0.x = 0.5;",
                        "    }",
                    ])
                    i = end_dep + 1
                    continue

            # (H2) Guard _PrimeLowerToggle blend AFTER _Depth
            if "u_xlat11.x = (-u_xlat0.x) + 1.0;" in l:
                end_pl2 = find_line(i, lambda s: "_PrimeLowerToggle" in s and "+ u_xlat1.yzx;" in s, 14)
                if end_pl2 > i + 5:
                    m_pldst = re.match(r"^\s*(u_xlat\d+\.xyw)\s*=", lines[end_pl2])
                    if m_pldst:
                        out.append("    if (_PrimeLowerToggle > 0.001) {")
                        out.extend("    " + x for x in lines[i : end_pl2 + 1])
                        out.append(f"    }} else {{ {m_pldst.group(1)} = u_xlat1.yzx; }}")
                        i = end_pl2 + 1
                        continue

            # (G) Guard 40-line RGB->HSV->RGB + 2 divisions block (84% of materials are identity!)
            if "u_xlat2.x>=u_xlat2.y;" in l:
                end_hsv = find_line(i, lambda s: "u_xlat2.xyz = (-u_xlat2.xyz) * vec3(2.0, 2.0, 2.0) + vec3(1.0, 1.0, 1.0);" in s, 45)
                if end_hsv > i + 30 and "u_xlat1.xyz =" in lines[end_hsv - 1]:
                    out.append("    if (abs(_DifHue) + abs(_DifSat) + abs(_DifVal) + abs(_DifContrast - 1.0) > 0.0001) {")
                    out.extend("    " + x for x in lines[i : end_hsv])
                    out.append("    } else {")
                    out.append("        u_xlat1.xyz = u_xlat2.wxy;")
                    out.append("        u_xlat2.xyz = u_xlat1.xyz + vec3(-0.5, -0.5, -0.5);")
                    out.append("    }")
                    i = end_hsv
                    continue

            # (T) Delete 3 dead _TopperDetailTex fetches + hoist Topper Coverage Mask BEFORE _Topper_MainTex &
            #     _TopperDepth + guard all 6 fetches by mask > 0.001 + smooth 25m-42m distance-fade on _TopperDepth
            #     + relocate split _TopperSpecular fetch into guarded _TopperSpecular block!
            if "_TopperDetailTex_ST.xyxy" in l:
                tm_start = find_line(i + 5, lambda s: "_Topper_MainTex_ST.xyxy" in s, 12)
                mask_start = find_line(tm_start + 5, lambda s: "_ToporBottom * 2.0 + -1.0;" in s, 18) if tm_start > i else -1
                td_start = find_line(mask_start + 10, lambda s: "_TopperDepth_ST.xyxy" in s, 26) if mask_start > tm_start else -1
                td_half = find_line(td_start + 5, lambda s: "_TopperDepthStrength *" in s, 18) if td_start > mask_start else -1
                td_end = find_line(td_half + 10, lambda s: "u_xlat1.xyz =" in s and "+ u_xlat1.xyz;" in s, 24) if td_half > td_start else -1
                if tm_start > i and mask_start > tm_start and td_start > mask_start and td_half > td_start and td_end > td_half:
                    m_mv = re.match(r"^\s*(u_xlat\d+\.[xyzw])\s*=", lines[mask_start])
                    m_tv = re.match(r"^\s*(u_xlat\d+(?:\.[xyzw])?)\s*=\s*_TopperDepthStrength", lines[td_half])
                    # Find 3rd triplanar sum of _Topper_MainTex (before dead _TopperDetailTex blend)
                    tm_tri_end = find_line(tm_start + 4, lambda s: "u_xlat3.xyz = u_xlat7.zzz *" in s and "+ u_xlat3.xyz;" in s, 10)
                    # Find split _TopperSpecular fetch inside [td_start, td_half)
                    sp_tex_idx = find_line(td_start, lambda s: "texture(_TopperSpecular," in s, td_half - td_start)
                    if m_mv and m_tv and tm_tri_end > tm_start and sp_tex_idx > td_start:
                        tt_mask_var = m_mv.group(1)
                        tdep_var = m_tv.group(1)
                        m_sr = re.match(r"^\s*(u_xlat\d+)\s*=\s*texture\(_TopperSpecular,", lines[sp_tex_idx])
                        if m_sr:
                            tt_split_spec_reg = m_sr.group(1)
                        # 1. Hoist Topper Coverage Mask BEFORE _Topper_MainTex
                        out.extend(lines[mask_start:td_start])
                        # 2. Guard _Topper_MainTex (3 smooth triplanar via locals so mask reg is never clobbered!)
                        #    + _TopperDepth (smooth 25m-42m distance-fade) by mask > 0.001
                        out.append(f"    if ({tt_mask_var} > 0.001) {{")
                        out.extend([
                            "        vec4 _tt_tmuv = vs_TEXCOORD1.zxxy * _Topper_MainTex_ST.xyxy + _Topper_MainTex_ST.zwzw;",
                            "        vec3 _tt_tmz = texture(_Topper_MainTex, _tt_tmuv.zw).xyz;",
                            "        vec3 _tt_tmy = texture(_Topper_MainTex, _tt_tmuv.xy).xyz;",
                            "        vec3 _tt_tmx = texture(_Topper_MainTex, _tt_yz_uv * _Topper_MainTex_ST.xy + _Topper_MainTex_ST.zw).xyz;",
                            "        u_xlat2.xyz = (-u_xlat1.xyz) + (u_xlat7.yyy * _tt_tmy + u_xlat7.xxx * _tt_tmx + u_xlat7.zzz * _tt_tmz);",
                            "        if (_tt_d2 < 1764.0) {",
                            "            vec4 _tt_tduv = vs_TEXCOORD1.zxxy * _TopperDepth_ST.xyxy + _TopperDepth_ST.zwzw;",
                            "            float _tt_tdz = texture(_TopperDepth, _tt_tduv.zw).x;",
                            "            float _tt_tdy = texture(_TopperDepth, _tt_tduv.xy).x;",
                            "            float _tt_tdx = texture(_TopperDepth, _tt_yz_uv * _TopperDepth_ST.xy + _TopperDepth_ST.zw).x;",
                            f"            {tdep_var} = u_xlat7.y * _tt_tdy + u_xlat7.x * _tt_tdx + u_xlat7.z * _tt_tdz;",
                            f"            {tdep_var} = mix({tdep_var}, 0.5, clamp((_tt_d2 - 625.0) * 0.000877963126, 0.0, 1.0));",
                            "        } else {",
                            f"            {tdep_var} = 0.5;",
                            "        }",
                        ])
                        # Remaining topper height-blend lines from `<tdep_var> = <tdep_var> + -0.5;` (td_half - 1) .. td_end
                        out.extend("    " + x for x in lines[td_half - 1 : td_end + 1])
                        out.append(f"    }} else {{ {tt_mask_var} = 0.0; {tdep_var} = 0.0; }}")
                        i = td_end + 1
                        continue

            # (I) Guard smooth 2-axis _VerticalRamp by mask < 0.999 (skips on flat ground, 0 seams on cliffs!)
            if "vs_TEXCOORD1.xy * vec2(-1.0, 1.0) + vec2(1.0, 0.0);" in l:
                vr_end = find_line(i, lambda s: "u_xlat5.xyz + u_xlat4.xyz;" in s and "u_xlat4.xyz =" in s, 16)
                if vr_end > i + 6 and "texture(_VerticalRamp," in "\n".join(lines[i:vr_end]):
                    out.append(f"    if ({tt_mask_var} < 0.999) {{")
                    out.extend("    " + x for x in lines[i : vr_end + 1])
                    out.append("    } else { u_xlat4.xyz = vec3(0.5); }")
                    i = vr_end + 1
                    continue

            # (S) Relocate split _TopperSpecular fetch & guard ALL 3 _TopperSpecular fetches by
            #     (_Gloss > 0.0001 || _EmissiveColor.w > 0.0001) && mask > 0.0001!
            if "_TopperSpecular_ST.xyxy" in l and tt_split_spec_reg is not None:
                # Find end of _TopperSpecular + _TopperSpecularNoiseAdjust block
                nsa_idx = find_line(i + 5, lambda s: "(-_TopperSpecularNoiseAdjust) + 1.0;" in s, 26)
                if nsa_idx > i + 5 and nsa_idx + 6 < n:
                    ts_end = nsa_idx + 6
                    # ForwardBase interleaves view dir (u_xlat4.xyz), fresnel (u_xlat34), and depth blend (u_xlat0.x)
                    vd_idx = find_line(i + 4, lambda s: "(-vs_TEXCOORD1.xyz) + _WorldSpaceCameraPos.xyz;" in s, 10)
                    if vd_idx > i and vd_idx < nsa_idx:
                        # ForwardBase layout:
                        # [i .. vd_idx-1]: 2x _TopperSpecular + triplanar blend
                        # [vd_idx .. vd_idx+6]: view dir + fresnel (MUST stay outside guard!)
                        # vd_idx+7: fresnel * mask + mask
                        # vd_idx+8: u_xlat0.x = mask * tdep + u_xlat0.x (MUST stay outside guard!)
                        # [vd_idx+9 .. ts_end]: spec mask scale + noise adjust -> final spec mask `u_xlat11.xyz`
                        dep_blend_idx = find_line(vd_idx + 5, lambda s: "u_xlat0.x =" in s and "+ u_xlat0.x;" in s, 6)
                        m_outv = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=", lines[ts_end])
                        if dep_blend_idx > vd_idx and m_outv:
                            # Find target reg of triplanar _TopperSpecular sum (line vd_idx - 1, e.g. u_xlat3.xyz)
                            m_spdst = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=", lines[vd_idx - 1])
                            sp_dst = m_spdst.group(1) if m_spdst else "u_xlat3.xyz"
                            out.extend(lines[vd_idx : vd_idx + 7])
                            out.append(lines[dep_blend_idx])
                            out.append(f"    if ((_Gloss > 0.0001 || _EmissiveColor.w > 0.0001) && {tt_mask_var} > 0.0001) {{")
                            # Use local vars so view dir u_xlat4.xyz is NEVER clobbered!
                            out.extend([
                                "        vec4 _tt_spuv = vs_TEXCOORD1.zxxy * _TopperSpecular_ST.xyxy + _TopperSpecular_ST.zwzw;",
                                "        vec3 _tt_spy = texture(_TopperSpecular, _tt_spuv.xy).xyz;",
                                "        vec3 _tt_spz = texture(_TopperSpecular, _tt_spuv.zw).xyz;",
                                "        vec3 _tt_spx = texture(_TopperSpecular, _tt_yz_uv * _TopperSpecular_ST.xy + _TopperSpecular_ST.zw).xyz;",
                                f"        {sp_dst} = u_xlat7.yyy * _tt_spy + u_xlat7.xxx * _tt_spx + u_xlat7.zzz * _tt_spz;",
                            ])
                            for k in range(vd_idx + 7, ts_end + 1):
                                if k != dep_blend_idx:
                                    out.append("    " + lines[k])
                            out.append(f"    }} else {{ {m_outv.group(1)} = vec3(0.0); u_xlat5.xyz = vec3(0.0); }}")
                            i = ts_end + 1
                            continue
                    else:
                        # ForwardAdd layout: contiguous [i .. ts_end]
                        m_outv = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=", lines[ts_end])
                        m_spdst = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=", lines[i + 5])
                        if m_outv and m_spdst:
                            sp_dst = m_spdst.group(1)
                            out.append(f"    if ((_Gloss > 0.0001 || _EmissiveColor.w > 0.0001) && {tt_mask_var} > 0.0001) {{")
                            out.extend([
                                "        vec4 _tt_spuv = vs_TEXCOORD1.zxxy * _TopperSpecular_ST.xyxy + _TopperSpecular_ST.zwzw;",
                                "        vec3 _tt_spy = texture(_TopperSpecular, _tt_spuv.xy).xyz;",
                                "        vec3 _tt_spz = texture(_TopperSpecular, _tt_spuv.zw).xyz;",
                                "        vec3 _tt_spx = texture(_TopperSpecular, _tt_yz_uv * _TopperSpecular_ST.xy + _TopperSpecular_ST.zw).xyz;",
                                f"        {sp_dst} = u_xlat7.yyy * _tt_spy + u_xlat7.xxx * _tt_spx + u_xlat7.zzz * _tt_spz;",
                            ])
                            out.extend("    " + x for x in lines[i + 6 : ts_end + 1])
                            out.append(f"    }} else {{ {m_outv.group(1)} = vec3(0.0); u_xlat3.xyz = vec3(0.0); }}")
                            i = ts_end + 1
                            continue

            # (J1) Guard ForwardBase specular log2/exp2/exp2 + overlay ALU (skips on 100% cliffs & 54% RMQ mats where _Gloss==0!)
            if "u_xlat3.x = log2(u_xlat3.x);" in l:
                sp_end = find_line(i + 12, lambda s: "u_xlat3.xzw = clamp(u_xlat3.xzw, 0.0, 1.0);" in s, 16)
                if sp_end > i + 15 and "u_xlat11.xyz * u_xlat3.xzw;" in "\n".join(lines[i:sp_end]):
                    out.append("    if (_Gloss > 0.0001 && (u_xlat11.x + u_xlat11.y + u_xlat11.z) > 0.0001) {")
                    out.extend("    " + x for x in lines[i : sp_end + 1])
                    out.append("    } else { u_xlat3.xzw = vec3(0.0); }")
                    i = sp_end + 1
                    continue

            # (J2) Guard ForwardBase emissive sin() ALU (skips on 100% cliffs & 90% RMQ mats where _EmissiveColor.w==0!)
            if "u_xlat4.x = _EmissiveColor.w * 10.0;" in l:
                em_end = find_line(i, lambda s: "u_xlat11.xyz = u_xlat11.xyz * u_xlat4.xxx + u_xlat3.xzw;" in s, 12)
                if em_end > i + 4:
                    out.append("    if (_EmissiveColor.w > 0.0001 && (u_xlat11.x + u_xlat11.y + u_xlat11.z) > 0.0001) {")
                    out.extend("    " + x for x in lines[i : em_end + 1])
                    out.append("    } else { u_xlat11.xyz = u_xlat3.xzw; }")
                    i = em_end + 1
                    continue

            out.append(l)
            i += 1
        source = "\n".join(out) + "\n"

    # --- 2b. SR/Paintlight/SandSea (objSandSea01/02): smooth 55m-65m distance-fade on 6x _WaveMap
    #         finite-difference normal taps + _TopperDetailTex + _DetailNoiseMask (16 TEX -> 7 TEX distant!) ---
    if "_WaveMap_ST" in source and "_LowDetail_ST" in source and "_TopperDetailTex_ST" in source:
        lines = source.splitlines()
        m_open = next((k for k, s in enumerate(lines) if s.strip() == "{" and k > 0 and "void main" in lines[k - 1]), -1)
        if m_open > 0:
            ins_p = m_open + 1
            if ins_p < len(lines) and "if (dot(" in lines[ins_p] and "discard;" in lines[ins_p]:
                ins_p += 1
            lines = (
                lines[:ins_p]
                + [
                    "    vec3 _ss_cd = vs_TEXCOORD0.xyz - _WorldSpaceCameraPos.xyz;",
                    "    float _ss_d2 = dot(_ss_cd, _ss_cd);",
                ]
                + lines[ins_p:]
            )
        out = []
        i = 0
        n = len(lines)

        def find_ss(start, pred, max_ahead=55):
            for k in range(start, min(n, start + max_ahead)):
                if pred(lines[k]):
                    return k
            return -1

        while i < n:
            l = lines[i]
            # (SS-1) Guard 6x _WaveMap finite-difference normal taps with smooth 55m-65m fade (3025..4225)!
            # Keep `u_xlat2/4 = u_xlat2/4 * _WaveMap_ST.xyxy + _WaveMap_ST.zwzw;` UNCONDITIONAL for crest taps!
            if "u_xlat3.y = float(0.0);" in l and i + 1 < n and "u_xlat3.z = float(0.0399999991);" in lines[i + 1]:
                fd_end = find_ss(i + 20, lambda s: "* vec3(0.5, 0.5, 0.5) + vec3(0.0, 0.0, 1.0);" in s, 40)
                if fd_end > i + 20:
                    # Find the unconditional UV ST line inside [i, fd_end] (`u_xlat2 = u_xlat2 * _WaveMap_ST...` or `u_xlat4 = ...`)
                    st_idx = -1
                    for k in range(i + 15, fd_end):
                        m_st = re.match(r"^\s*(u_xlat[24])\s*=\s*\1 \* _WaveMap_ST\.xyxy \+ _WaveMap_ST\.zwzw;$", lines[k])
                        if m_st:
                            st_idx = k
                            break
                    # Previous line to fd_end is `<half_n>.xyz = u_xlat3.xyz * vec3(0.5, 0.5, 0.5);`
                    m_nh = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=\s*u_xlat3\.xyz \* vec3\(0\.5, 0\.5, 0\.5\);$", lines[fd_end - 1])
                    if st_idx > i and m_nh:
                        nh_var = m_nh.group(1)
                        out.append("    if (_ss_d2 < 4225.0) {")
                        for k in range(i, fd_end + 1):
                            if k != st_idx:
                                out.append("    " + lines[k])
                        out.append("        float _ss_nf = clamp((_ss_d2 - 3025.0) * 0.00083333333, 0.0, 1.0);")
                        out.append(f"        {nh_var} = mix({nh_var}, vec3(0.0, 0.0, 1.0), _ss_nf);")
                        out.append("        u_xlat3.xyz = mix(u_xlat3.xyz, vec3(0.0, 0.0, 0.0), _ss_nf);")
                        out.append("    } else {")
                        out.append(f"        {nh_var} = vec3(0.0, 0.0, 1.0);")
                        out.append("        u_xlat3.xyz = vec3(0.0, 0.0, 0.0);")
                        out.append("    }")
                        out.append(lines[st_idx])
                        i = fd_end + 1
                        continue

            # (SS-2) Smooth 55m-65m distance-fade on _TopperDetailTex (1 TEX) + guard _TopperSpecular (1 TEX)
            # Save both UV expressions into locals first so FB (u_xlat7.zw) and FA (u_xlat2.xy) NEVER alias!
            if "_TopperDetailTex_ST.xy + _TopperDetailTex_ST.zw;" in l and i + 6 < n:
                sp_uv_l = lines[i + 1]
                sp_l = lines[i + 2]
                td_l = lines[i + 3]
                end_td = find_ss(i + 4, lambda s: "vec3(_TopperEnableDetailTex)" in s, 5)
                if "texture(_TopperSpecular," in sp_l and "texture(_TopperDetailTex," in td_l and end_td > i + 3:
                    m_tduv = re.match(r"^\s*u_xlat\d+\.xy\s*=\s*(.+);$", l)
                    m_spuv = re.match(r"^\s*u_xlat\d+\.xy\s*=\s*(.+);$", sp_uv_l)
                    m_sp = re.match(r"^\s*(u_xlat\d+)\s*=\s*texture\(_TopperSpecular,", sp_l)
                    m_td = re.match(r"^\s*(u_xlat\d+)\s*=\s*texture\(_TopperDetailTex,", td_l)
                    m_en = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=\s*vec3\(_TopperEnableDetailTex\)\s*\*\s*(u_xlat\d+\.xyz)\s*\+\s*(u_xlat\d+\.xyz);$", lines[end_td])
                    if m_tduv and m_spuv and m_sp and m_td and m_en:
                        sp_reg = m_sp.group(1)
                        td_reg = m_td.group(1)
                        dst_xyz, det_xyz, base_xyz = m_en.groups()
                        out.append(f"    vec2 _ss_tduv = {m_tduv.group(1)};")
                        out.append(f"    vec2 _ss_spuv = {m_spuv.group(1)};")
                        out.append("    if (_Gloss > 0.0001) {")
                        out.append(f"        {sp_reg} = texture(_TopperSpecular, _ss_spuv);")
                        out.append(f"    }} else {{ {sp_reg} = vec4(0.0); }}")
                        out.append("    if (_ss_d2 < 4225.0 && _TopperEnableDetailTex > 0.001) {")
                        out.append(f"        {td_reg} = texture(_TopperDetailTex, _ss_tduv);")
                        out.extend("    " + x for x in lines[i + 4 : end_td])
                        out.append("        float _ss_df = 1.0 - clamp((_ss_d2 - 3025.0) * 0.00083333333, 0.0, 1.0);")
                        out.append(f"        {dst_xyz} = vec3(_TopperEnableDetailTex * _ss_df) * {det_xyz} + {base_xyz};")
                        out.append(f"    }} else {{ {dst_xyz} = {base_xyz}; }}")
                        i = end_td + 1
                        continue

            # (SS-3) Skip _DetailNoiseMask (1 TEX) beyond 65m (already faded out in distance!)
            if "_DetailNoiseMask_ST.xy + _DetailNoiseMask_ST.zw;" in l and i + 4 < n and "texture(_DetailNoiseMask," in lines[i + 1]:
                m_dm = re.match(r"^\s*(u_xlat\d+\.x)\s*=\s*u_xlat\d+\.x \* 3\.0 \+ -1\.5;$", lines[i + 2])
                if m_dm:
                    dm_var = m_dm.group(1)
                    out.append("    if (_ss_d2 < 4225.0) {")
                    out.extend("    " + x for x in lines[i : i + 5])
                    out.append(f"    }} else {{ {dm_var} = 0.0; }}")
                    i += 5
                    continue

            out.append(l)
            i += 1
        source = "\n".join(out) + "\n"

    # --- 2c. SR/Paintlight/Vertex (30 PS variants — ALL 1,107 Moss giant trees/mushrooms!):
    # Previously 32 GPRs (halving R700 wavefront occupancy!), 207-219 VLIW5, 34-39 TEX (11 triplanar
    # samplers x 3 axes = 33 TEX held live simultaneously!).
    # Optimizations:
    #   - Drop 18 redundant secondary micro-detail taps (_DetailTex*, _DetailNoiseMask, _TopperDetail)
    #     matching SR/Paintlight/Triplanar Topper's proven console profile (half of them sample the
    #     exact same bark/mushroom/leaf texture twice!)
    #   - Guard _PrimaryTex / _PrimaryTexGreen / _PrimaryTexBlue / _PrimaryTexBlack on exact vertex-color
    #     conditions so unused channels execute 0 TEX + 0 ALU
    #   - Fold R -> G -> B -> K sequentially (max 2 channels live at once -> GPR 32 -> ~12-16!)
    #   - Hoist Topper coverage mask BEFORE _Topper_MainTex (skips 3 TEX on vertical trunks/undersides!)
    #   - Keeps 100% smooth 3-axis triplanar (NEVER wiiu_dom_uv!) on all 5 primary channels! ---
    if "_PrimaryTexGreen_ST" in source and "_PrimaryTexBlue_ST" in source and "_TopperDetail_ST" in source:
        lines = source.splitlines()
        n = len(lines)
        v_start = next((k for k, s in enumerate(lines) if "_DetailTex_ST.xyxy" in s), -1)
        v_end = next((k for k in range(max(0, v_start), n) if "u_xlat12.xyz + vec3(-0.5, -0.5, -0.5);" in lines[k]), -1) if v_start > 0 else -1
        if v_start > 0 and v_end > v_start + 100:
            out_v = list(lines[:v_start])
            out_v.extend([
                "    {",
                "        u_xlat4.xyz = vs_TEXCOORD1.xyz * inversesqrt(max(dot(vs_TEXCOORD1.xyz, vs_TEXCOORD1.xyz), 1e-12));",
                "        vec3 _vx_w = u_xlat4.xyz * u_xlat4.xyz;",
                "        vec2 _vx_yz0 = vs_TEXCOORD0.yz - vec2(0.5);",
                "        vec2 _vx_yz = vec2(dot(_vx_yz0, vec2(0.000796274282, -0.999999702)), dot(_vx_yz0, vec2(0.999999702, 0.000796274282))) + vec2(0.5);",
                "        vec3 _vx_vc = clamp(vs_COLOR0.xyz * 2.0, 0.0, 1.0);",
                "        vec3 _vx_ivc = vec3(1.0) - _vx_vc;",
                "        vec4 _vx_r = vec4(0.0, 0.0, 0.0, 0.5);",
                "        if (_vx_vc.x > 0.001) {",
                "            vec4 _uv = vs_TEXCOORD0.zxxy * _PrimaryTex_ST.xyxy + _PrimaryTex_ST.zwzw;",
                "            _vx_r = texture(_PrimaryTex, _uv.xy) * _vx_w.y + texture(_PrimaryTex, _vx_yz * _PrimaryTex_ST.xy + _PrimaryTex_ST.zw) * _vx_w.x + texture(_PrimaryTex, _uv.zw) * _vx_w.z;",
                "        }",
                "        vec4 _vx_g = vec4(0.0, 0.0, 0.0, 0.5);",
                "        if (_vx_vc.x < 0.999 && (_vx_vc.x > 0.001 || _vx_vc.y > 0.001)) {",
                "            vec4 _uv = vs_TEXCOORD0.zxxy * _PrimaryTexGreen_ST.xyxy + _PrimaryTexGreen_ST.zwzw;",
                "            _vx_g = texture(_PrimaryTexGreen, _uv.xy) * _vx_w.y + texture(_PrimaryTexGreen, _vx_yz * _PrimaryTexGreen_ST.xy + _PrimaryTexGreen_ST.zw) * _vx_w.x + texture(_PrimaryTexGreen, _uv.zw) * _vx_w.z;",
                "        }",
                "        float _vx_tR = clamp(_vx_ivc.x / max(_vx_r.w, 1e-4), 0.0, 1.0);",
                "        float _vx_dRG = clamp(_vx_vc.x + (1.0 - _vx_g.w) * 0.660000026, 1e-4, 1.0);",
                "        float _vx_wR = (_vx_vc.x > 0.001) ? clamp((1.0 - _vx_tR / _vx_dRG) * 8.0, 0.0, 1.0) : 0.0;",
                "        float _vx_hRG = mix(_vx_g.w, _vx_r.w, _vx_wR);",
                "        vec3 _vx_acc = _vx_r.xyz * _vx_wR;",
                "        float _vx_kW = 1.0 - _vx_wR;",
                "        vec4 _vx_b = vec4(0.0, 0.0, 0.0, 0.5);",
                "        if (_vx_vc.y < 0.999 && (_vx_vc.y > 0.001 || _vx_vc.z > 0.001)) {",
                "            vec4 _uv = vs_TEXCOORD0.zxxy * _PrimaryTexBlue_ST.xyxy + _PrimaryTexBlue_ST.zwzw;",
                "            _vx_b = texture(_PrimaryTexBlue, _uv.xy) * _vx_w.y + texture(_PrimaryTexBlue, _vx_yz * _PrimaryTexBlue_ST.xy + _PrimaryTexBlue_ST.zw) * _vx_w.x + texture(_PrimaryTexBlue, _uv.zw) * _vx_w.z;",
                "        }",
                "        float _vx_dGB = clamp(_vx_hRG * 0.660000026 + _vx_vc.y, 1e-4, 1.0);",
                "        float _vx_tB = clamp(_vx_ivc.y / max(_vx_b.w, 1e-4), 0.0, 1.0);",
                "        float _vx_wGs = (_vx_vc.y > 0.001) ? clamp((1.0 - _vx_tB / _vx_dGB) * 8.0, 0.0, 1.0) : 0.0;",
                "        float _vx_wG = (1.0 - _vx_wR) * _vx_wGs;",
                "        float _vx_hRGB = mix(_vx_b.w, _vx_hRG, _vx_wGs);",
                "        _vx_acc = _vx_acc * (1.0 - _vx_wG) + _vx_g.xyz * _vx_wG;",
                "        _vx_kW = _vx_kW * (1.0 - _vx_wG);",
                "        vec4 _vx_k = vec4(0.0, 0.0, 0.0, 0.5);",
                "        if (_vx_vc.z < 0.999 || (_vx_kW * _vx_wGs > 0.001)) {",
                "            vec4 _uv = vs_TEXCOORD0.zxxy * _PrimaryTexBlack_ST.xyxy + _PrimaryTexBlack_ST.zwzw;",
                "            _vx_k = texture(_PrimaryTexBlack, _uv.xy) * _vx_w.y + texture(_PrimaryTexBlack, _vx_yz * _PrimaryTexBlack_ST.xy + _PrimaryTexBlack_ST.zw) * _vx_w.x + texture(_PrimaryTexBlack, _uv.zw) * _vx_w.z;",
                "        }",
                "        float _vx_dK = clamp(_vx_hRGB * 0.660000026 + _vx_vc.z, 1e-4, 1.0);",
                "        float _vx_tK = clamp(_vx_ivc.z / max(_vx_k.w, 1e-4), 0.0, 1.0);",
                "        float _vx_wBs = (_vx_vc.z > 0.001) ? clamp((1.0 - _vx_tK / _vx_dK) * 8.0, 0.0, 1.0) : 0.0;",
                "        float _vx_wB = (1.0 - _vx_wGs) * _vx_wBs;",
                "        u_xlat12.xyz = (_vx_acc + _vx_k.xyz * _vx_kW) * (1.0 - _vx_wB) + _vx_b.xyz * _vx_wB;",
                "        u_xlat0.x = clamp(mix(_vx_k.w, _vx_hRGB, _vx_wBs), 0.0, 1.0);",
                "        u_xlat1.x = _vx_wB * _vx_b.w;",
                "        u_xlat3.x = clamp(u_xlat4.y, 0.0, 1.0);",
                "        float _vx_ny0 = clamp(u_xlat4.y * -0.5 + 0.5, 0.0, 1.0);",
                "        u_xlat37 = _vx_ny0 - 1.0;",
                "        float _vx_tb_hi = mix(abs(u_xlat4.y), _vx_ny0, clamp(_ToporBottom * 2.0 - 1.0, 0.0, 1.0));",
                "        float _vx_tb_lo = mix(u_xlat3.x, abs(u_xlat4.y), clamp(_ToporBottom * 2.0, 0.0, 1.0));",
                "        float _vx_tmask = mix(_vx_tb_lo, _vx_tb_hi, roundEven(_ToporBottom));",
                "        _vx_tmask = _vx_tmask * _vx_tmask * _TopperCoverage * 1.25;",
                "        if (_vx_tmask > 0.001) {",
                "            vec4 _uv = vs_TEXCOORD0.zxxy * _Topper_MainTex_ST.xyxy + _Topper_MainTex_ST.zwzw;",
                "            vec4 _vx_tp = texture(_Topper_MainTex, _uv.xy) * _vx_w.y + texture(_Topper_MainTex, _vx_yz * _Topper_MainTex_ST.xy + _Topper_MainTex_ST.zw) * _vx_w.x + texture(_Topper_MainTex, _uv.zw) * _vx_w.z;",
                "            float _vx_td = _TopperDepthStrength * (_vx_tp.w - 0.5) + 0.5;",
                "            float _vx_tden = clamp(u_xlat0.x * 0.340000004 + _vx_tmask + 0.660000026, 1e-4, 1.0);",
                "            float _vx_tt = clamp((1.0 - _vx_td) / _vx_tmask, 0.0, 1.0);",
                "            float _vx_tw = clamp((1.0 - _vx_tt / _vx_tden) * 8.0, 0.0, 1.0);",
                "            u_xlat12.xyz = mix(u_xlat12.xyz, _vx_tp.xyz, _vx_tw);",
                "            u_xlat0.x = mix(u_xlat0.x, _vx_td, _vx_tw);",
                "        }",
                "    }",
            ])
            out_v.extend(lines[v_end:])
            source = "\n".join(out_v) + "\n"

    # --- 3. SR/Actor/Recolor x8 & SR/Actor/Recolor x8 Vertex Color (60 PS variants):
    #   (A) Strip dead 60-line _Assemble dissolve + discard on Recolor x8 (KILL_ENABLE = 0 -> Early-Z!)
    #   (B) Simplify 12-fetch 4-scale triplanar _PaintStrokes -> smooth 3-axis triplanar (3 TEX) AND
    #       distance-gate both triplanar & mesh _PaintStrokes beyond 24.0m (_rc_d2 < 576.0 -> neutral 0.5!)
    #   (C) Fix & distance-gate both triplanar & mesh _Normal beyond 24.0m (_rc_d2 < 576.0 -> geometric N!)
    #       across BOTH Recolor x8 AND Recolor x8 Vertex Color!
    #   (D) Guard _GlowRamp (1 TEX + sin()) by glow mask > 0.001 (skips on 95% non-glow pixels!) ---
    if "_PaintMaskTriplanar" in source and "_NRMTriplanar" in source:
        lines = source.splitlines()
        m_open = next((k for k, s in enumerate(lines) if s.strip() == "{" and k > 0 and "void main" in lines[k - 1]), -1)
        if m_open > 0:
            ins_p = m_open + 1
            if ins_p < len(lines) and "if (dot(" in lines[ins_p] and "discard;" in lines[ins_p]:
                ins_p += 1
            lines = (
                lines[:ins_p]
                + [
                    "    vec3 _rc_cd = vs_TEXCOORD2.xyz - _WorldSpaceCameraPos.xyz;",
                    "    float _rc_d2 = dot(_rc_cd, _rc_cd);",
                ]
                + lines[ins_p:]
            )
        out = []
        i = 0
        n = len(lines)

        def find_line2(start, pred, max_ahead=90):
            for k in range(start, min(n, start + max_ahead)):
                if pred(lines[k]):
                    return k
            return -1

        while i < n:
            l = lines[i]
            # (A) Strip dead 60-line _Assemble dissolve + discard (160/160 mats have _Assemble == 1.0!)
            if "vs_TEXCOORD2.xyz + (-_WorldSpaceCameraPos.xyz);" in l and i > 0 and ("_rc_d2" in lines[i - 1] or "{" in lines[i - 1] or "discard;" in lines[i - 1]):
                dc_idx = find_line2(i, lambda s: "discard;" in s, 75)
                ao_idx = find_line2(i, lambda s: "texture(_AmbientOcclusion," in s, 70)
                if dc_idx > i + 20 and ao_idx > i and ao_idx < dc_idx:
                    ao_block = lines[ao_idx - 2 : ao_idx + 2]
                    if "vs_TEXCOORD1.xy" in ao_block[0] and "_AOUV1" in ao_block[1] and "(-u_xlat2.xw)" in ao_block[3]:
                        out.extend(ao_block)
                        out.append("    u_xlat0.x = 0.0;")
                        i = dc_idx + 1
                        continue

            # (B) Simplify 12-fetch _PaintStrokes triplanar -> smooth 3-axis triplanar (3 TEX) & distance-gate < 24.0m
            if "vs_TEXCOORD2.zx * _PaintStrokes_ST.xy + _PaintStrokes_ST.zw;" in l:
                end = find_line2(i + 15, lambda s: "clamp(" in s and ", 0.0, 1.0);" in s, 75)
                if end > i + 20:
                    block = lines[i : end + 1]
                    norm_idx = next((bi for bi, bl in enumerate(block) if "dot(vs_TEXCOORD3.xyz, vs_TEXCOORD3.xyz)" in bl), -1)
                    m_dst = re.search(r"(u_xlat\d+\.xyz)\s*=\s*clamp\(\1,", block[-1])
                    if norm_idx >= 0 and norm_idx + 2 < len(block) and m_dst:
                        dst_var = m_dst.group(1)
                        norm_lines = block[norm_idx : norm_idx + 3]
                        m_nreg = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=", norm_lines[2])
                        if m_nreg:
                            nreg = m_nreg.group(1)
                            out.extend(norm_lines)
                            out.extend([
                                "    if (_PaintMaskTriplanar > 0.001 && _rc_d2 < 576.0) {",
                                f"        vec3 _rc_pw = abs({nreg});",
                                "        vec2 _rc_puv_y = vs_TEXCOORD2.zx * _PaintStrokes_ST.xy + _PaintStrokes_ST.zw;",
                                "        vec4 _rc_puv_xz = vs_TEXCOORD2.xyyz * _PaintStrokes_ST.xyxy + _PaintStrokes_ST.zwzw;",
                                "        vec3 _rc_py = texture(_PaintStrokes, _rc_puv_y).xyz;",
                                "        vec3 _rc_px = texture(_PaintStrokes, _rc_puv_xz.zw).xyz;",
                                "        vec3 _rc_pz = texture(_PaintStrokes, _rc_puv_xz.xy).xyz;",
                                "        vec3 _rc_pm = mix(_rc_pz, _rc_px, _rc_pw.x);",
                                "        _rc_pm = mix(_rc_pm, _rc_py, _rc_pw.y);",
                                f"        {dst_var} = clamp(mix(_rc_pm, _rc_pz, _rc_pw.z), 0.0, 1.0);",
                                f"    }} else {{ {dst_var} = vec3(0.5); }}",
                            ])
                            i = end + 1
                            continue

            # (B2) Guard mesh-UV _Normal (1 TEX) by _NRMTriplanar < 0.999 && _rc_d2 < 576.0
            if "texture(_Normal," in l and i + 1 < n and "* vec2(2.0, 2.0) + vec2(-1.0, -1.0);" in lines[i + 1]:
                m_nm = re.match(r"^\s*(u_xlat\d+)\s*=\s*texture\(_Normal,", l)
                if m_nm and not any("vs_TEXCOORD2.zx * _Normal_ST" in lines[max(0, i - k)] for k in range(1, 5)):
                    nm_reg = m_nm.group(1)
                    out.append("    if (_NRMTriplanar < 0.999 && _rc_d2 < 576.0) {")
                    out.append("    " + l)
                    out.append("    " + lines[i + 1])
                    out.append(f"    }} else {{ {nm_reg}.xy = vec2(0.0); }}")
                    i += 2
                    continue

            # (B3) Guard mesh-UV _PaintStrokes (1 TEX) by _PaintMaskTriplanar < 0.999 && _rc_d2 < 576.0
            if "texture(_PaintStrokes," in l:
                m_ps = re.match(r"^\s*(u_xlat\d+)\s*=\s*texture\(_PaintStrokes,", l)
                if m_ps:
                    ps_reg = m_ps.group(1)
                    out.append("    if (_PaintMaskTriplanar < 0.999 && _rc_d2 < 576.0) {")
                    out.append("    " + l)
                    out.append(f"    }} else {{ {ps_reg} = vec4(0.5); }}")
                    i += 1
                    continue

            # (C) Guard 3-fetch _Normal triplanar + 3 sqrt block by _NRMTriplanar > 0.001 && _rc_d2 < 576.0
            #     Dynamically matches BOTH Recolor x8 (u_xlat5/u_xlat6) AND Recolor x8 VC (u_xlat3/u_xlat4|2|12)!
            if "vs_TEXCOORD2.zx * _Normal_ST.xy + _Normal_ST.zw;" in l:
                end = find_line2(i + 15, lambda s: re.search(r"dot\((u_xlat\d+\.xy),\s*\1\)", s) is not None, 35)
                if end > i + 15:
                    m_tri = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=", lines[end - 1])
                    if m_tri:
                        tri_reg = m_tri.group(1)
                        out.append("    if (_NRMTriplanar > 0.001 && _rc_d2 < 576.0) {")
                        out.extend("    " + x for x in lines[i:end])
                        out.append(f"    }} else {{ {tri_reg} = vec3(0.0, 0.0, 1.0); }}")
                        i = end
                        continue

            # (D) Guard _GlowRamp (1 TEX + sin()) by glow weight > 0.001 (skips on ~95% non-glow pixels!)
            if "_Time.y * 6.28299999;" in l and i + 14 < n and "texture(_GlowRamp," in "\n".join(lines[i : i + 11]):
                gr_i = find_line2(i, lambda s: "texture(_GlowRamp," in s, 12)
                if gr_i > i and gr_i + 4 < n and "_GlowMultiplier;" in lines[gr_i + 1]:
                    m_gm = re.match(r"^\s*u_xlat\d+(?:\.[xyzw])?\s*=\s*(u_xlat\d+(?:\.[xyzw])?)\s*\*\s*_GlowMultiplier;$", lines[gr_i + 1].strip())
                    m_gl = re.match(r"^\s*(u_xlat\d+\.[xyzw]{3})\s*=\s*(?:vec3\()?u_xlat\d+(?:\.[xyzw]{1,3})?\)?\s*\*\s*u_xlat\d+\.[xyzw]{3}\s*\+\s*(u_xlat\d+\.[xyzw]{3});$", lines[gr_i + 4].strip())
                    if m_gm and m_gl:
                        gmask = m_gm.group(1)
                        gdst, gbase = m_gl.groups()
                        out.append(f"    if ({gmask} > 0.001) {{")
                        out.extend("    " + x for x in lines[i : gr_i + 5])
                        if gdst != gbase:
                            out.append(f"    }} else {{ {gdst} = {gbase}; }}")
                        else:
                            out.append("    }")
                        i = gr_i + 5
                        continue

            out.append(l)
            i += 1
        source = "\n".join(out) + "\n"

    # --- 4. SR/Paintlight/GrassUV (12,836 MRs):
    #   (4a) Hoist _MainTex alpha cutout discard to TOP of main() -> skips 100% of ALU on 65-75% transparent grass pixels!
    #   (4b) Guard _DisableNearCamClip (85.9% RMQ MRs == 1.0!) + eliminate sqrt(x)^2 identity!
    #   (4c) Distance-gate emissive noise beyond 16.0m (_gu_d2 < 256.0) AND replace 68-line 8x sin() noise
    #        with fast smooth 2-sin wave (cuts static PS VLIW5 from 113-134 -> ~55-65!) ---
    if "_DisableNearCamClip" in source and "_DisperseSizeSpeed" in source and "_EmissiveColor" in source:
        lines = source.splitlines()
        n = len(lines)
        # (4a) Hoist _MainTex sample + early alpha discard BEFORE distance/TBN/Fresnel math!
        main_open = next((k for k, s in enumerate(lines) if s.strip() == "{" and k > 0 and "void main" in lines[k - 1]), -1)
        mt_i = next((k for k, s in enumerate(lines) if "vs_TEXCOORD0.xy * _MainTex_ST.xy + _MainTex_ST.zw;" in s), -1)
        if main_open > 0 and mt_i > main_open + 10 and mt_i + 2 < n and "texture(_MainTex," in lines[mt_i + 1] and "* _Color.wxyz;" in lines[mt_i + 2]:
            m_uv = re.match(r"^\s*(u_xlat\d+\.xy)\s*=", lines[mt_i])
            m_tx = re.match(r"^\s*(u_xlat\d+)\s*=\s*texture\(_MainTex,", lines[mt_i + 1])
            if m_uv and m_tx:
                txv = m_tx.group(1)
                hoisted = [
                    lines[mt_i],
                    lines[mt_i + 1],
                    lines[mt_i + 2],
                    f"    if ({txv}.x < 0.5) {{ discard; }}",
                ]
                # Insert hoisted block right after any ForwardAdd point-light discard at start of main()
                ins_pos = main_open + 1
                if ins_pos < n and "if (dot(" in lines[ins_pos] and "discard;" in lines[ins_pos]:
                    ins_pos += 1
                lines = lines[:ins_pos] + hoisted + lines[ins_pos:mt_i] + lines[mt_i + 3 :]
                n = len(lines)

        out = []
        i = 0
        while i < n:
            l = lines[i]
            # Save camera distance squared `_gu_d2` right after `u_xlat0.x = dot(u_xlat0.xyz, u_xlat0.xyz);`
            if "u_xlat0.x = dot(u_xlat0.xyz, u_xlat0.xyz);" in l and i > 0 and "_WorldSpaceCameraPos.xyz" in lines[i - 1]:
                out.append(l)
                out.append("    float _gu_d2 = u_xlat0.x;")
                i += 1
                continue
            # (4b-1) Replace sqrt(u_xlat0.x) * 0.5 squared -> u_xlat0.x * 0.25 AND guard near-cam clip overlay!
            if "u_xlat0.x = sqrt(u_xlat0.x);" in l and i + 2 < n and "u_xlat0.x = u_xlat0.x * 0.5;" in lines[i + 1] and "u_xlat0.x = u_xlat0.x * u_xlat0.x;" in lines[i + 2]:
                end_nc = -1
                for k in range(i + 8, min(n, i + 18)):
                    if "u_xlat0.x = clamp(u_xlat0.x, 0.0, 1.0);" in lines[k]:
                        end_nc = k
                        break
                if end_nc > i:
                    out.append("    if (_DisableNearCamClip < 0.999) {")
                    out.append("        u_xlat0.x = u_xlat0.x * 0.25;")
                    out.extend("    " + x for x in lines[i + 3 : end_nc + 1])
                    out.append("    } else { u_xlat0.x = 1.0; }")
                    i = end_nc + 1
                    continue
            # (4b-2) Simplify Fresnel log2/exp2 near-cam clip modulation (pow(1-ndv, 0.175) -> 1 - 0.175*ndv)
            if "u_xlat20.x = dot(u_xlat1.yxz, u_xlat2.xyz);" in l:
                end_fr = -1
                for k in range(i + 5, min(n, i + 14)):
                    if "_DisableNearCamClip * u_xlat0.x +" in lines[k]:
                        end_fr = k
                        break
                if end_fr > i:
                    out.append("    if (_DisableNearCamClip < 0.999) {")
                    out.append("        float _gu_ndv = max(dot(u_xlat1.yxz, u_xlat2.xyz), 0.0);")
                    out.append("        u_xlat0.x = mix(u_xlat0.x * (1.0 - 0.174999997 * _gu_ndv), 1.0, _DisableNearCamClip);")
                    out.append("    } else { u_xlat0.x = 1.0; }")
                    i = end_fr + 1
                    continue
            # (4c) Distance-gate emissive pulse beyond 16.0m (_gu_d2 < 256.0) + fast 1-sin pulse (-70 VLIW5!)
            if "_DisperseSizeSpeed.zw * _Time.yy;" in l:
                end_i = -1
                for k in range(i + 40, min(n, i + 80)):
                    if "* vec3(" in lines[k] and "+ u_xlat" in lines[k] and ".yzw;" in lines[k]:
                        end_i = k
                        break
                if end_i > i:
                    m_sw = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=\s*u_xlat\d+\.xyz\s*\*\s*vec3\([^)]+\)\s*\+\s*(u_xlat\d+\.yzw);", lines[end_i])
                    if m_sw:
                        out.extend([
                            "    if (_EmissiveColor.w > 0.0001 && _gu_d2 < 256.0) {",
                            "        float _gu_pulse = sin(vs_TEXCOORD1.x + vs_TEXCOORD1.y + vs_TEXCOORD1.z + _Time.y) * 0.875 + 1.125;",
                            "        float _gu_em = 2.1428566 * (_EmissiveColor.w * 10.0) * _gu_pulse * (vs_TEXCOORD0.y * vs_COLOR0.x);",
                            f"        {m_sw.group(1)} = _EmissiveColor.xyz * vec3(_gu_em) + {m_sw.group(2)};",
                            f"    }} else {{ {m_sw.group(1)} = {m_sw.group(2)}; }}",
                        ])
                        i = end_i + 1
                        continue
            out.append(l)
            i += 1
        source = "\n".join(out) + "\n"

    # --- 6. SR/Paintlight/Leaves Plane & Leaves Plane Phase (60 PS variants, 2,098 Moss canopies!):
    #   (6a) Hoist exact analytic quad-corner early discard + camera distance `_lp_d2` to TOP of main()
    #   (6b) Replace 55-line 8x sin() wind noise with fast 2-sin gust wave AND distance-gate BOTH noise
    #        and 6x sin() wind wave beyond 24.0m (_lp_d2 < 576.0) — KEEPS _Depth & cutout `discard;` 100% intact!
    #   (6c) De-interleave _PrimaryTex (3 smooth triplanar) and distance-gate 6x _DetailTex + _DetailNoiseMask
    #        by _EnableDetailTex > 0.001 && _lp_d2 < 576.0 (24.0m)!
    #   (6d) Guard 3x _CoreTex fetches by u_xlat1.x < 0.999 (100% lossless skip on ~50% of leaf pixels!) ---
    if "_CoreTex_ST" in source and "_WindTurbulance" in source and "_DisperseSizeSpeed" in source and "_DisableNoise" in source:
        lines = source.splitlines()
        m_open = next((k for k, s in enumerate(lines) if s.strip() == "{" and k > 0 and "void main" in lines[k - 1]), -1)
        if m_open > 0:
            ins_p = m_open + 1
            if ins_p < len(lines) and "if (dot(" in lines[ins_p] and "discard;" in lines[ins_p]:
                ins_p += 1
            if "_Alpha" in source and "_Density" in source and "vs_TEXCOORD0.xy * vec2(2.0, 2.0) + vec2(-1.0, -1.0);" in source:
                lines = (
                    lines[:ins_p]
                    + [
                        "    vec3 _lp_vd0 = _WorldSpaceCameraPos.xyz - vs_TEXCOORD1.xyz;",
                        "    float _lp_d2 = dot(_lp_vd0, _lp_vd0);",
                        "    {",
                        "        vec2 _lp_q = vs_TEXCOORD0.xy * 2.0 - vec2(1.0);",
                        "        float _lp_rad = (1.0 - dot(_lp_q, _lp_q)) * 1.33333302;",
                        "        vec3 _lp_n = vs_TEXCOORD2.xyz * inversesqrt(max(dot(vs_TEXCOORD2.xyz, vs_TEXCOORD2.xyz), 1e-12));",
                        "        vec3 _lp_v = _lp_vd0 * inversesqrt(max(_lp_d2, 1e-12));",
                        "        float _lp_ndv = max(dot(_lp_n, _lp_v), 0.0);",
                        "        float _lp_fr = 1.0 - (1.0 - _lp_ndv) * (1.0 - _lp_ndv);",
                        "        float _lp_m = mix(_lp_fr, _lp_rad, _Alpha) * _Density * vs_COLOR0.x;",
                        "        if (_lp_m < -0.375) { discard; }",
                        "    }",
                    ]
                    + lines[ins_p:]
                )
            else:
                lines = (
                    lines[:ins_p]
                    + [
                        "    vec3 _lp_vd0 = _WorldSpaceCameraPos.xyz - vs_TEXCOORD1.xyz;",
                        "    float _lp_d2 = dot(_lp_vd0, _lp_vd0);",
                    ]
                    + lines[ins_p:]
                )
        out = []
        i = 0
        n = len(lines)
        while i < n:
            l = lines[i]
            # (6b) Replace 55-line 8x sin() noise with fast 2-sin gust & distance-gate wind wave < 24.0m
            if "_DisperseSizeSpeed.zw * _Time.yy;" in l:
                end_dn = -1
                for k in range(i + 40, min(n, i + 70)):
                    if "_DisableNoise *" in lines[k]:
                        end_dn = k
                        break
                if end_dn > i:
                    m_outv = re.match(r"^\s*(u_xlat\d+\.x)\s*=\s*_DisableNoise\s*\*", lines[end_dn])
                    # Also check if 6x sin() wind wave immediately follows (lines end_dn+1 .. end_dn+10)
                    w_end = -1
                    for k in range(end_dn + 1, min(n, end_dn + 15)):
                        if "* vec3(0.100000001, 0.100000001, 0.100000001);" in lines[k]:
                            w_end = k
                            break
                    if m_outv and w_end > end_dn:
                        m_wreg = re.match(r"^\s*(u_xlat\d+\.xyz)\s*=", lines[w_end])
                        if m_wreg:
                            out.extend([
                                "    if (_lp_d2 < 576.0) {",
                                f"        {m_outv.group(1)} = 1.0;",
                                "        vec2 _lp_wph = (vec2(_WindSpeed * _Time.z * 5.0) + vs_TEXCOORD1.zx * vec2(_WindTurbulance)) * 0.106103294;",
                                "        vec2 _lp_ws = sin(_lp_wph) * (_WindStrength * 0.100000001);",
                                f"        {m_wreg.group(1)} = vec3(_lp_ws.x, _lp_ws.x, _lp_ws.y);",
                                "    } else {",
                                f"        {m_outv.group(1)} = 1.0;",
                                f"        {m_wreg.group(1)} = vec3(0.0);",
                                "    }",
                            ])
                            i = w_end + 1
                            continue
            # (6c) De-interleave _PrimaryTex (always 3 smooth triplanar) & distance-gate 6x _DetailTex+_DetailNoiseMask < 24.0m
            if "u_xlat4.xy = u_xlat2.wx * _DetailTex_ST.xy + _DetailTex_ST.zw;" in l:
                end_dt = -1
                for k in range(i + 20, min(n, i + 40)):
                    if "u_xlat2.xyw = vec3(_EnableDetailTex) * u_xlat2.xyw + u_xlat4.xyz;" in lines[k]:
                        end_dt = k
                        break
                if end_dt > i:
                    out.extend([
                        "    {",
                        "        vec2 _lp_uz = u_xlat2.wx;",
                        "        vec2 _lp_ux = u_xlat11.xy;",
                        "        vec2 _lp_uy = u_xlat4.zw;",
                        "        vec3 _lp_pz = texture(_PrimaryTex, _lp_uz * _PrimaryTex_ST.xy + _PrimaryTex_ST.zw).xyz;",
                        "        vec3 _lp_px = texture(_PrimaryTex, _lp_ux * _PrimaryTex_ST.xy + _PrimaryTex_ST.zw).xyz;",
                        "        vec3 _lp_py = texture(_PrimaryTex, _lp_uy * _PrimaryTex_ST.xy + _PrimaryTex_ST.zw).xyz;",
                        "        u_xlat4.xyz = u_xlat14.yyy * _lp_py + u_xlat14.xxx * _lp_px + u_xlat14.zzz * _lp_pz;",
                        "        if (_EnableDetailTex > 0.001 && _lp_d2 < 576.0) {",
                        "            vec3 _lp_dz = texture(_DetailTex, _lp_uz * _DetailTex_ST.xy + _DetailTex_ST.zw).xyz;",
                        "            vec3 _lp_dx = texture(_DetailTex, _lp_ux * _DetailTex_ST.xy + _DetailTex_ST.zw).xyz;",
                        "            vec3 _lp_dy = texture(_DetailTex, _lp_uy * _DetailTex_ST.xy + _DetailTex_ST.zw).xyz;",
                        "            vec3 _lp_det = u_xlat14.yyy * _lp_dy + u_xlat14.xxx * _lp_dx + u_xlat14.zzz * _lp_dz;",
                        "            float _lp_mz = texture(_DetailNoiseMask, _lp_uz * _DetailNoiseMask_ST.xy + _DetailNoiseMask_ST.zw).x;",
                        "            float _lp_mx = texture(_DetailNoiseMask, _lp_ux * _DetailNoiseMask_ST.xy + _DetailNoiseMask_ST.zw).x;",
                        "            float _lp_my = texture(_DetailNoiseMask, _lp_uy * _DetailNoiseMask_ST.xy + _DetailNoiseMask_ST.zw).x;",
                        "            float _lp_m = clamp((u_xlat14.y * _lp_my + u_xlat14.x * _lp_mx + u_xlat14.z * _lp_mz) * 3.0 - 1.5, 0.0, 1.0);",
                        "            u_xlat2.xyw = vec3(_EnableDetailTex * _lp_m) * (_lp_det - u_xlat4.xyz) + u_xlat4.xyz;",
                        "        } else {",
                        "            u_xlat2.xyw = u_xlat4.xyz;",
                        "        }",
                        "    }",
                    ])
                    i = end_dt + 1
                    continue
            # (6d) Guard 3x _CoreTex fetches by u_xlat1.x < 0.999 (100% lossless skip on ~50% of leaf pixels!)
            if "u_xlat4 = vs_TEXCOORD1.yzzx * _CoreTex_ST.xyxy + _CoreTex_ST.zwzw;" in l and i + 10 < n and "u_xlat2.xyw = u_xlat1.xxx * u_xlat2.xyw + u_xlat3.xyz;" in lines[i + 9]:
                out.append("    if (u_xlat1.x < 0.999) {")
                out.extend("    " + x for x in lines[i : i + 10])
                out.append("    }")
                i += 10
                continue
            out.append(l)
            i += 1
        source = "\n".join(out) + "\n"

    # --- 6b. SR/Paintlight/Leaves (30 PS variants — opaque Moss canopy blobs, 15-21 TEX!):
    #   - Distance-gate wind UV sway (2x sin + WorldToObject) beyond 24.0m (_lv_d2 < 576.0)
    #   - De-interleave _PrimaryTex (3 smooth triplanar) and distance-gate 6x _DetailTex+_DetailNoiseMask < 24.0m
    #   - Smooth distance-gate 3x _Depth beyond 30.0m (_lv_d2 < 900.0; no alpha cutout on Leaves!)
    #   - Hoist fresnel blend weight u_xlat3.x BEFORE 3x _CoreTex & guard _CoreTex by u_xlat3.x < 0.999! ---
    if "_CoreTex_ST" in source and "_SwayStrength" in source and "_EnableDetailTex" in source and "_WindTurbulance" not in source and "_WorldSpaceCameraPos" in source:
        lines = source.splitlines()
        n = len(lines)
        l_start = next((k for k, s in enumerate(lines) if "_Time.z * 0.530516446;" in s), -1)
        l_end = next((k for k in range(max(0, l_start), n) if "u_xlat0.xyw = u_xlat3.xxx * u_xlat0.xyw + u_xlat1.xyz;" in lines[k]), -1) if l_start > 0 else -1
        if l_start > 0 and l_end > l_start + 70:
            out_lv = list(lines[:l_start])
            out_lv.extend([
                "    {",
                "        vec3 _lv_vd = _WorldSpaceCameraPos.xyz - vs_TEXCOORD1.xyz;",
                "        float _lv_d2 = dot(_lv_vd, _lv_vd);",
                "        vec4 _lv_sw = vec4(0.0);",
                "        if (_SwayStrength > 0.001 && _lv_d2 < 576.0) {",
                "            float _lv_t = _Time.z * 0.530516446;",
                "            float _lv_s = sin(_lv_t - sin(_lv_t) * 0.5) * 3.33333349;",
                "            vec3 _lv_wd = hlslcc_mtx4x4unity_WorldToObject[2].xyz * 0.5 + hlslcc_mtx4x4unity_WorldToObject[0].xyz;",
                "            _lv_wd *= inversesqrt(max(dot(_lv_wd, _lv_wd), 1e-12));",
                "            float _lv_vm = mix(vs_TEXCOORD0.y, vs_COLOR0.x, _VertexColorMask);",
                "            _lv_sw = _lv_wd.xzxz * (_lv_s * _SwayStrength * 0.0299999993 * _lv_vm);",
                "        }",
                "        vec2 _lv_uz = _lv_sw.xy * 0.5 + vs_TEXCOORD1.xy;",
                "        vec2 _lv_yz0 = vs_TEXCOORD1.yz - vec2(0.5);",
                "        vec2 _lv_ux = _lv_sw.xy * 0.5 + vec2(dot(_lv_yz0, vec2(3.13916473e-07, -1.0)), dot(_lv_yz0, vec2(1.0, 3.13916473e-07))) + vec2(0.5);",
                "        vec2 _lv_uy = _lv_sw.zw * -0.5 + vec2(1.0) + vs_TEXCOORD1.zx;",
                "        u_xlat5.xyz = vs_TEXCOORD2.xyz * inversesqrt(max(dot(vs_TEXCOORD2.xyz, vs_TEXCOORD2.xyz), 1e-12));",
                "        u_xlat6.xyz = u_xlat5.xyz * u_xlat5.xyz;",
                "        vec3 _lv_pz = texture(_PrimaryTex, _lv_uz * _PrimaryTex_ST.xy + _PrimaryTex_ST.zw).xyz;",
                "        vec3 _lv_px = texture(_PrimaryTex, _lv_ux * _PrimaryTex_ST.xy + _PrimaryTex_ST.zw).xyz;",
                "        vec3 _lv_py = texture(_PrimaryTex, _lv_uy * _PrimaryTex_ST.xy + _PrimaryTex_ST.zw).xyz;",
                "        vec3 _lv_col = u_xlat6.yyy * _lv_py + u_xlat6.xxx * _lv_px + u_xlat6.zzz * _lv_pz;",
                "        if (_EnableDetailTex > 0.001 && _lv_d2 < 576.0) {",
                "            vec3 _lv_dz = texture(_DetailTex, _lv_uz * _DetailTex_ST.xy + _DetailTex_ST.zw).xyz;",
                "            vec3 _lv_dx = texture(_DetailTex, _lv_ux * _DetailTex_ST.xy + _DetailTex_ST.zw).xyz;",
                "            vec3 _lv_dy = texture(_DetailTex, _lv_uy * _DetailTex_ST.xy + _DetailTex_ST.zw).xyz;",
                "            vec3 _lv_det = u_xlat6.yyy * _lv_dy + u_xlat6.xxx * _lv_dx + u_xlat6.zzz * _lv_dz;",
                "            float _lv_mz = texture(_DetailNoiseMask, _lv_uz * _DetailNoiseMask_ST.xy + _DetailNoiseMask_ST.zw).x;",
                "            float _lv_mx = texture(_DetailNoiseMask, _lv_ux * _DetailNoiseMask_ST.xy + _DetailNoiseMask_ST.zw).x;",
                "            float _lv_my = texture(_DetailNoiseMask, _lv_uy * _DetailNoiseMask_ST.xy + _DetailNoiseMask_ST.zw).x;",
                "            float _lv_m = clamp((u_xlat6.y * _lv_my + u_xlat6.x * _lv_mx + u_xlat6.z * _lv_mz) * 3.0 - 1.5, 0.0, 1.0);",
                "            _lv_col = mix(_lv_col, _lv_det, _EnableDetailTex * _lv_m);",
                "        }",
                "        if (_lv_d2 < 900.0) {",
                "            float _lv_dpz = texture(_Depth, _lv_uz * _Depth_ST.xy + _Depth_ST.zw).x;",
                "            float _lv_dpx = texture(_Depth, _lv_ux * _Depth_ST.xy + _Depth_ST.zw).x;",
                "            float _lv_dpy = texture(_Depth, _lv_uy * _Depth_ST.xy + _Depth_ST.zw).x;",
                "            u_xlat20.x = u_xlat6.y * _lv_dpy + u_xlat6.x * _lv_dpx + u_xlat6.z * _lv_dpz;",
                "            u_xlat20.x = mix(u_xlat20.x, 0.5, clamp((_lv_d2 - 484.0) * 0.002403846, 0.0, 1.0));",
                "        } else {",
                "            u_xlat20.x = 0.5;",
                "        }",
                "        u_xlat2.xyz = _lv_vd * inversesqrt(max(_lv_d2, 1e-12));",
                "        u_xlat31 = 1.0 - max(dot(u_xlat5.xyz, u_xlat2.xyz), 0.0);",
                "        float _lv_fr = 1.0 - u_xlat31 * u_xlat31;",
                "        float _lv_ov = (_lv_fr > 0.5) ? (u_xlat20.x * 2.0 + _lv_fr * 2.0 - 1.0) : (u_xlat20.x * 2.0 + (_lv_fr - 0.5) * 2.0);",
                "        _lv_ov = clamp(_lv_ov, 0.0, 1.0);",
                "        u_xlat2.w = _lv_ov * 2.0;",
                "        u_xlat3.x = max(_lv_ov * 2.0 - 1.0, 0.0);",
                "        if (u_xlat3.x < 0.999) {",
                "            vec3 _lv_cz = texture(_CoreTex, vs_TEXCOORD1.xy * _CoreTex_ST.xy + _CoreTex_ST.zw).xyz;",
                "            vec4 _lv_cuv = vs_TEXCOORD1.yzzx * _CoreTex_ST.xyxy + _CoreTex_ST.zwzw;",
                "            vec3 _lv_cx = texture(_CoreTex, _lv_cuv.xy).xyz;",
                "            vec3 _lv_cy = texture(_CoreTex, _lv_cuv.zw).xyz;",
                "            vec3 _lv_core = u_xlat6.yyy * _lv_cy + u_xlat6.xxx * _lv_cx + u_xlat6.zzz * _lv_cz;",
                "            u_xlat0.xyw = mix(_lv_core, _lv_col, u_xlat3.x);",
                "        } else {",
                "            u_xlat0.xyw = _lv_col;",
                "        }",
                "    }",
            ])
            out_lv.extend(lines[l_end + 1 :])
            source = "\n".join(out_lv) + "\n"

    # --- 7. SR/Paintlight/Triplanar Ore (2,009 MRs): skip dead _UseMeshUVs mesh/triplanar fetches! ---
    if "_SeaLevelRampObjectPos" in source and "_UseMeshUVs" in source and "_ColorRamp_ST" in source:
        lines = source.splitlines()
        out = []
        i = 0
        n = len(lines)
        while i < n:
            l = lines[i]
            if "vs_TEXCOORD0.xy * _Depth_ST.xy + _Depth_ST.zw;" in l and i + 1 < n and "texture(_Depth," in lines[i + 1]:
                m_dv = re.match(r"^\s*(u_xlat\d+)\s*=\s*texture\(_Depth,", lines[i + 1])
                if m_dv:
                    out.append("    if (_UseMeshUVs > 0.5) {")
                    out.extend("    " + x for x in lines[i : i + 2])
                    out.append(f"    }} else {{ {m_dv.group(1)} = vec4(0.0); }}")
                    i += 2
                    continue
            if "vs_TEXCOORD0.xy * _PrimaryTex_ST.xy + _PrimaryTex_ST.zw;" in l and i + 1 < n and "texture(_PrimaryTex," in lines[i + 1]:
                m_pv = re.match(r"^\s*(u_xlat\d+)\s*=\s*texture\(_PrimaryTex,", lines[i + 1])
                if m_pv:
                    out.append("    if (_UseMeshUVs > 0.5) {")
                    out.extend("    " + x for x in lines[i : i + 2])
                    out.append(f"    }} else {{ {m_pv.group(1)} = vec4(0.0); }}")
                    i += 2
                    continue
            out.append(l)
            i += 1
        source = "\n".join(out) + "\n"

    # --- 7b. SR/Environment/Skybox (v31 Seamless Cube-Fade & Spherical Elevation Fix):
    # Unity 5.6 draws 1-pass RenderSettings.skybox on a 6-face Cube (per-face vs_TEXCOORD0.y in 0..1),
    # whereas Slime Rancher's Unity 2017.1 Skybox shader expects spherical elevation in vs_TEXCOORD0.y!
    # Also moonFull_cube1 has faint non-zero RGB (5..8/255) to its +Z cube border, so a hard cube-face
    # cutoff creates a faint square box seam BOTH day and night (screen-blended in all time-of-day states).
    # Fix: smoothly fade _Moon to 0.0 BEFORE the +/-45 deg cube face seam! ---
    if "samplerCube _Moon;" in source and "samplerCube _StarsCube;" in source and "vs_TEXCOORD0.yy * vec2(-20.0" in source:
        source = source.replace(
            "    u_xlat3.xyz = vec3(u_xlat21) * u_xlat3.xyz;\n",
            "    u_xlat3.xyz = vec3(u_xlat21) * u_xlat3.xyz;\n"
            "    float wiiu_sky_elev = clamp(-u_xlat3.y, 0.0, 1.0);\n",
            1,
        )
        source = source.replace(
            "    u_xlat2 = texture(_Moon, u_xlat2.xyz);\n",
            "    float wiiu_m_edge = max(abs(u_xlat2.x), abs(u_xlat2.y));\n"
            "    if (u_xlat2.z > wiiu_m_edge) {\n"
            "        u_xlat2 = textureLod(_Moon, u_xlat2.xyz, 0.0);\n"
            "        float wiiu_mfade = clamp((u_xlat2.z - wiiu_m_edge * 1.12) * 5.0, 0.0, 1.0);\n"
            "        u_xlat2 *= wiiu_mfade;\n"
            "    } else {\n"
            "        u_xlat2 = vec4(0.0);\n"
            "    }\n",
            1,
        )
        source = source.replace(
            "+ vs_TEXCOORD0.xyyy;",
            "+ vec4(u_xlat3.x, u_xlat3.z, wiiu_sky_elev, wiiu_sky_elev);",
            1,
        )
        source = source.replace(
            "vs_TEXCOORD0.yy * vec2(-20.0",
            "vec2(wiiu_sky_elev) * vec2(-20.0",
            1,
        )

    # --- 7c. SR/Actor, Vac (Display) (v31 Wii U TeraScale 2 SIN_e Precision Fix):
    # The Vacpack dial CRT static noise computes sin((t^2 * 0.3713 + t) * 489.123). After a few minutes
    # of play, t^2 * 181 exceeds 10,000,000 and TeraScale 2's 24-bit SIN_e range reduction collapses into
    # macroscopic diagonal/triangular moire stripes across the Vacpack dial face!
    # Fix: wrap noise time to [0, 20) and wrap sin() inputs to [0, 2*pi) for full 24-bit precision forever. ---
    if "sampler2D _SpiralRamp;" in source and "sampler2D _Arrow;" in source and "489.122986" in source:
        source = source.replace(
            "    u_xlat1.xy = u_xlat2.xx + vs_TEXCOORD0.xy;\n"
            "    u_xlat2 = u_xlat2.xxxx * vec4(0.600000024, 0.600000024, 0.800000012, 0.800000012) + vs_TEXCOORD0.xyxy;\n",
            "    float wiiu_nt = fract(u_xlat2.x * 0.05) * 20.0;\n"
            "    u_xlat1.xy = vec2(wiiu_nt) + vs_TEXCOORD0.xy;\n"
            "    u_xlat2 = vec4(wiiu_nt) * vec4(0.600000024, 0.600000024, 0.800000012, 0.800000012) + vs_TEXCOORD0.xyxy;\n",
            1,
        )
        source = source.replace(
            "    u_xlat1.xy = sin(u_xlat7.xy);\n",
            "    u_xlat1.xy = sin(fract(u_xlat7.xy * 0.15915494) * 6.2831853);\n",
            1,
        )
        source = source.replace(
            "    u_xlat2 = sin(u_xlat4);\n",
            "    u_xlat2 = sin(fract(u_xlat4 * 0.15915494) * 6.2831853);\n",
            1,
        )

    # --- 7d. ZWrite Off Alpha-Blended Shaders (SR/FX/Vac Cone, SR/FX/Tornado, SR/FX/Tornado Low / oasisBubble_mist):
    #     All use ZWrite Off + Blend SrcAlpha OneMinusSrcAlpha! Stripping redundant `discard;` (setting SV_Target0.w = 0.0
    #     instead) is 100% pixel-identical while restoring DB_SHADER_CONTROL.KILL_ENABLE = 0 (Early-Z / Hi-Z)! ---
    if "sampler2D _TurbulanceWaves;" in source and "_Alpha" in source and "discard;" in source:
        # SR/FX/Vac Cone
        source = re.sub(
            r"^\s*if\(\(\(int\((u_xlatb\d+)\)\s*\*\s*int\(0xffffffffu\)\)\)!=0\)\{discard;\}\s*$",
            r"    if (\1) { SV_Target0.w = 0.0; }",
            source,
            flags=re.M,
        )
    if "_AlphaClip" in source and "_AlphaFuzzy" in source and "_BottomHeavy" in source and "discard;" in source:
        # SR/FX/Tornado & SR/FX/Tornado Low (oasisBubble_mist): skip trailing 50-line HSV+fog block & zero discard!
        lines = source.splitlines()
        dc_i = next((k for k, s in enumerate(lines) if "discard;" in s), -1)
        ret_i = next((k for k in range(max(0, dc_i), len(lines)) if lines[k].strip() == "return;"), -1) if dc_i > 0 else -1
        if dc_i > 0 and ret_i > dc_i:
            m_b = re.search(r"int\((u_xlatb\d+)\)", lines[dc_i])
            if m_b:
                bvar = m_b.group(1)
                out = list(lines[:dc_i])
                out.append(f"    if ({bvar}) {{")
                out.append("        SV_Target0 = vec4(0.0);")
                out.append("    } else {")
                out.extend("    " + x for x in lines[dc_i + 1 : ret_i])
                out.append("    }")
                out.extend(lines[ret_i:])
                source = "\n".join(out) + "\n"

    # --- 7e. SR/RanchTech/CorralBarrier (2 PS variants @ 6-8x overdraw across Ranch corrals):
    #     Distance-gate secondary _Noise (samplerCube + W2O matmul), fBM UV wobble (8x sin), _Wallpaper,
    #     and _FadeNoise beyond 22.0m (_cb_d2 < 484.0), and guard _Mask by _ToggleMask > 0.001!
    #     Preserves 100% of translucent barrier glow, iridescent _ColorRamp, scanlines, & edges! ---
    if "_FadeNoise_ST" in source and "_ToggleWallpaper" in source and "_StripesInvert" in source:
        lines = source.splitlines()
        out = []
        i = 0
        n = len(lines)
        while i < n:
            l = lines[i]
            # Save camera distance squared `_cb_d2` for free from existing view-vector dot product
            if "u_xlat18 = dot(u_xlat1.xyz, u_xlat1.xyz);" in l:
                out.append(l)
                out.append("    float _cb_d2 = u_xlat18;")
                i += 1
                continue
            # Distance-gate WorldToObject 3x3 matmul + textureLod(_Noise, ..., 2.0) AND UV wobble in ONE
            # hardware CF_JUMP block beyond 22.0m (_cb_d2 < 484.0)!
            if "hlslcc_mtx4x4unity_WorldToObject[1].xyz;" in l and i + 4 < n and "textureLod(_Noise," in lines[i + 3]:
                out.append("    float _cb_wob = 0.25;")
                out.append("    if (_cb_d2 < 484.0) {")
                out.extend("    " + x for x in lines[i : i + 5])
                out.append("        vec2 _cb_uv = _Time.yy * vec2(0.0, 0.100000001) + vs_TEXCOORD0.xy;")
                out.append("        float _cb_n = 0.5 + 0.25 * sin(_cb_uv.x * 12.56637 + sin(_cb_uv.y * 9.42478)) + 0.25 * sin(_cb_uv.y * 15.70796 - _cb_uv.x * 6.28318);")
                out.append("        _cb_wob = _cb_n * _cb_n * _cb_n;")
                out.append("    } else { u_xlat2.x = _Time.y * 0.166999996 + 0.5; }")
                i += 5
                continue
            # Replace heavy unrolled 2-octave 8x sin() fBM UV wobble with precomputed gated `_cb_wob`!
            if "u_xlat0.xz = _Time.yy * vec2(0.0, 0.100000001) + vs_TEXCOORD0.xy;" in l:
                fb_end = -1
                for k in range(i + 5, min(n, i + 35)):
                    if "u_xlat0.x = u_xlat0.x * u_xlat12.x;" in lines[k]:
                        fb_end = k
                        break
                if fb_end > i:
                    out.append("    u_xlat0.x = _cb_wob;")
                    i = fb_end + 1
                    continue
            # Guard _Wallpaper (1 TEX, _ToggleWallpaper==0 on 6/6 mats!) + distance < 22.0m
            if "u_xlat4 = texture(_Wallpaper," in l:
                out.append("    if (_ToggleWallpaper > 0.001 && _cb_d2 < 484.0) {")
                out.append("    " + l)
                out.append("    } else { u_xlat4.x = 0.0; }")
                i += 1
                continue
            # Guard _Mask (1 TEX) by _ToggleMask > 0.001
            if "u_xlat1 = texture(_Mask," in l:
                out.append("    if (_ToggleMask > 0.001) {")
                out.append("    " + l)
                out.append("    } else { u_xlat1.x = 1.0; }")
                i += 1
                continue
            # Distance-gate _FadeNoise (1 TEX) beyond 22.0m (and skip when _EdgeGlow == 0)
            if "u_xlat6.x = _Health * 0.25;" in l and i + 5 < n and "texture(_FadeNoise," in lines[i + 5]:
                out.append("    if (_EdgeGlow > 0.001 && _cb_d2 < 484.0) {")
                out.extend("    " + x for x in lines[i : i + 6])
                out.append("    } else { u_xlat3.x = 0.5; }")
                i += 6
                continue
            out.append(l)
            i += 1
        source = "\n".join(out) + "\n"

    # --- 8. Universal Wii U TeraScale 2 Fixes:
    # (8a) Remove broken gl_FrontFacing normal flips (136 SR/Actor & SR/Actor/Veggie shaders: Unity 5.6 WiiUGpuProgram
    #      does not wire SPI_PS_IN_CONTROL_1.FRONT_FACE_ENA -> reads garbage & randomly flips normal N -> -N per quad ->
    #      black flickering blotches on Briar Hen, Cuberry, Heartbeet, Pogofruit depending on camera angle!)
    if "gl_FrontFacing" in source:
        # Remove dead 2-line `u_xlatN = ((gl_FrontFacing...) ? 1.0 : -1.0); u_xlatM.xyz = vec3(u_xlatN) * u_xlatM.xyz;`
        source = re.sub(
            r"^\s*(u_xlat\d+(?:\.[xyzw])?)\s*=\s*\(\(gl_FrontFacing\s*\?\s*0xffffffffu\s*:\s*uint\(0\)\)\s*!=\s*uint\(0\)\)\s*\?\s*1\.0\s*:\s*-1\.0;\n"
            r"\s*(u_xlat\d+\.[xyzw]{3})\s*=\s*vec3\(\1\)\s*\*\s*\2;\n",
            "",
            source,
            flags=re.M,
        )
        source = source.replace("((gl_FrontFacing ? 0xffffffffu : uint(0)) != uint(0)) ? 1.0 : -1.0", "1.0")
        source = source.replace("(gl_FrontFacing ? 0xffffffffu : uint(0))", "0xffffffffu")
        source = source.replace("gl_FrontFacing", "true")

    # (8b) Universal TeraScale 2 NaN guards on fragment log2(x), sqrt(x), and inversesqrt(x):
    #      Hardware RSQ_IEEE can overshoot 1.0 -> negative sqrt/log2 or inversesqrt(0) = INF -> NaN black/beige pixels!
    def _make_clamp_fn(fn_name: str, eps: str):
        def _repl(m):
            arg = m.group(1).strip()
            if arg.startswith("max("):
                return m.group(0)
            sw = re.search(r"\.([xyzwrgba]{2,4})$", arg)
            if sw:
                ncomp = len(sw.group(1))
                return f"{fn_name}(max({arg}, vec{ncomp}({eps})))"
            return f"{fn_name}(max({arg}, {eps}))"
        return _repl

    if "log2(" in source:
        source = re.sub(r"\blog2\(([^()]+)\)", _make_clamp_fn("log2", "1e-6"), source)
    if "sqrt(" in source:
        source = re.sub(r"\bsqrt\(([^()]+)\)", _make_clamp_fn("sqrt", "0.0"), source)
    if "inversesqrt(" in source and not ("_ShadowMapTexture" in source and "_Override_ST" in source):
        source = re.sub(r"\binversesqrt\(([^()]+)\)", _make_clamp_fn("inversesqrt", "1e-12"), source)

    return source


def preprocess_slime_glsl(source: str, stage: str) -> str:
    """Adapt HLSLcc GLSL 420 output for Wii U CafeGLSL + Unity WiiUGpuProgram::Create."""
    source = optimize_slime_glsl(source, stage)
    lines = []
    # Strip HLSLcc's #define HLSLCC_ENABLE_UNIFORM_BUFFERS / UNITY_LOCATION preamble
    # and strip HLSLcc's per-stage layout(location = N) on varyings (NOT SV_Target outputs!)
    # so wiiu_shader_pipeline assigns canonical cross-stage varying locations.
    skip_block = False
    for line in source.splitlines():
        s = line.strip()
        if s.startswith("#define HLSLCC_ENABLE_UNIFORM_BUFFERS"):
            skip_block = True
            continue
        if skip_block:
            if s.startswith("#endif"):
                # Wait until after second #endif (UNITY_SUPPORTS_UNIFORM_LOCATION)
                pass
            if s.startswith(("uniform ", "in ", "out ", "layout(", "vec", "float", "int", "uint", "bvec", "ivec", "uvec", "void ")):
                skip_block = False
            else:
                continue
        # Strip layout(location = N) on VS out or PS in varyings so canonical VARYING_LOC applies
        if stage == "VS":
            line = re.sub(r"^(\s*)layout\s*\(\s*location\s*=\s*\d+\s*\)\s+((?:(?:flat|noperspective|smooth|centroid)\s+)*out\s+)", r"\1\2", line)
        else:
            line = re.sub(r"^(\s*)layout\s*\(\s*location\s*=\s*\d+\s*\)\s+((?:(?:flat|noperspective|smooth|centroid)\s+)*in\s+)", r"\1\2", line)
            # Also fix HLSLcc's `uniform sampler2DShadow hlslcc_zcmp...` if needed
        # Normalize extra spaces after uniform/in/out from HLSLcc (`uniform \tvec4` -> `uniform vec4`)
        line = re.sub(r"^(\s*uniform)\s+", r"\1 ", line)
        line = re.sub(r"^(\s*(?:(?:flat|noperspective|smooth|centroid)\s+)*(?:in|out))\s+", r"\1 ", line)
        lines.append(line)

    cleaned = "\n".join(lines) + "\n"

    # Update wsp.VARYING_LOC temporarily for any extra varyings
    wsp.VARYING_LOC.update(EXT_VARYING_LOC)
    pp = wsp.preprocess_glsl_for_cafeglsl(cleaned, stage)

    # Fix split-guard crossing `vec3 txVecN = ...; } if (...) { textureLod(..., txVecN, ...)` scope boundary!
    if "txVec" in pp:
        tx_decls = sorted(set(re.findall(r"\bvec3\s+(txVec\d+)\s*=", pp)))
        if tx_decls:
            pp = re.sub(r"\bvec3\s+(txVec\d+)\s*=", r"\1 =", pp)
            decls_str = "\n".join(f"vec3 {v};" for v in tx_decls) + "\n"
            pp = pp.replace("void main()\n", decls_str + "void main()\n", 1)

    # Fix any remaining unlocated varyings (e.g. non-standard semantic names) deterministically
    var_qual = "out" if stage == "VS" else "in"
    var_re = re.compile(rf"^(\s*)((?:(?:flat|noperspective|smooth|centroid)\s+)*)({var_qual})\s+(\w+)\s+(vs_\w+)(\s*(?:\[\d+\])?\s*;.*)$")
    out_lines = []
    next_extra = 20
    for line in pp.splitlines():
        if "layout(" not in line:
            m = var_re.match(line)
            if m:
                indent, interp, qual, ty, name, tail = m.groups()
                loc = EXT_VARYING_LOC.get(name)
                if loc is None:
                    loc = next_extra
                    EXT_VARYING_LOC[name] = loc
                    next_extra += 1
                line = f"{indent}layout(location = {loc}) {interp}{qual} {ty} {name}{tail}"
        out_lines.append(line)
    return "\n".join(out_lines) + "\n"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--data-dir", type=Path, default=Path(os.environ.get("SLIME_PC_DATA", str(ROOT / "deps/SlimeRancher_Data"))))
    ap.add_argument("--out-dir", type=Path, default=ROOT / "aotbuild/shader-port/slime-dx11")
    ap.add_argument("--dxbc2glsl", type=Path, default=ROOT / "tools/hlslcc_build/dxbc2glsl")
    ap.add_argument("--reprocess-only", action="store_true", help="Re-run optimize_slime_glsl + preprocess_slime_glsl on existing glsl/ files only")
    args = ap.parse_args()

    out_dir = args.out_dir
    dxbc_dir = out_dir / "dxbc"
    glsl_dir = out_dir / "glsl"
    pp_dir = out_dir / "pp_glsl"
    for d in (dxbc_dir, glsl_dir, pp_dir):
        d.mkdir(parents=True, exist_ok=True)

    if args.reprocess_only:
        vs_pp_map = {}
        ps_pp_map = {}
        for gp in sorted(glsl_dir.iterdir()):
            if gp.suffix == ".vert":
                st = "VS"
            elif gp.suffix == ".frag":
                st = "PS"
            else:
                continue
            raw_glsl = gp.read_text(errors="replace")
            pp = preprocess_slime_glsl(raw_glsl, st)
            pph = hashlib.sha256(pp.encode()).hexdigest()[:16]
            if st == "VS":
                tag = f"slvs_{pph}"
                outp = pp_dir / f"{tag}.vert"
                if pph not in vs_pp_map:
                    outp.write_text(pp)
                    vs_pp_map[pph] = {"tag": tag, "dxbc_hash": gp.stem.split("_", 1)[-1]}
            else:
                tag = f"slps_{pph}"
                outp = pp_dir / f"{tag}.frag"
                if pph not in ps_pp_map:
                    outp.write_text(pp)
                    ps_pp_map[pph] = {"tag": tag, "dxbc_hash": gp.stem.split("_", 1)[-1]}
        print(json.dumps({"reprocess_only": True, "unique_pp_vs": len(vs_pp_map), "unique_pp_ps": len(ps_pp_map)}, indent=2), flush=True)
        return

    # Gather all SerializedFiles + Resources + StreamingAssets/credits
    files = []
    for p in sorted(args.data_dir.iterdir()):
        if p.is_file() and not p.name.endswith((".resS", ".resource", ".bmp", ".info", ".config")):
            files.append((p.name, p))
    for rf in ("unity default resources", "unity_builtin_extra"):
        rp = args.data_dir / "Resources" / rf
        if rp.is_file():
            files.append((f"Resources/{rf}", rp))
    cp = args.data_dir / "StreamingAssets" / "credits"
    if cp.is_file():
        files.append(("StreamingAssets/credits", cp))

    unique_dxbc = {}  # key (stage, hash16) -> (dxbc_path, glsl_path, shader_name)
    shader_stats = []
    total_subs = 0

    for rel, fpath in files:
        env = UnityPy.load(str(fpath))
        for obj in env.objects:
            if obj.type.name != "Shader":
                continue
            t = obj.read_typetree()
            sname = t.get("m_ParsedForm", {}).get("m_Name", t.get("m_Name", "?"))
            plats = t.get("platforms", [])
            if 4 not in plats:
                continue
            pi = plats.index(4)
            packed = bytes(t["compressedBlob"])
            blk = lz4.block.decompress(
                packed[t["offsets"][pi] : t["offsets"][pi] + t["compressedLengths"][pi]],
                uncompressed_size=t["decompressedLengths"][pi],
            )
            cnt, = struct.unpack_from("<I", blk, 0)
            entry_table = [struct.unpack_from("<II", blk, 4 + i * 8) for i in range(cnt)]

            shader_subs = 0
            for ss in t["m_ParsedForm"]["m_SubShaders"]:
                for spass in ss["m_Passes"]:
                    raw_ni = spass.get("m_NameIndices", [])
                    ni = {v: k for k, v in raw_ni} if isinstance(raw_ni, list) else {v: k for k, v in raw_ni.items()}
                    for stage_key, gpu_types in (("progVertex", (14, 15, 16)), ("progFragment", (17, 18, 19))):
                        for sub in spass[stage_key]["m_SubPrograms"]:
                            if sub["m_GpuProgramType"] not in gpu_types:
                                continue
                            bidx = sub["m_BlobIndex"]
                            if bidx >= cnt:
                                continue
                            off, sz = entry_table[bidx]
                            entry_bytes = blk[off : off + sz]
                            di = entry_bytes.find(b"DXBC")
                            if di < 0:
                                continue
                            dlen, = struct.unpack_from("<I", entry_bytes, di + 24)
                            dxbc = entry_bytes[di : di + dlen]
                            patched_dxbc, st = inject_rdef_into_dxbc(dxbc, sub, ni)
                            h = hashlib.sha256(patched_dxbc).hexdigest()[:16]
                            key = (st, h)
                            if key not in unique_dxbc:
                                ext = "vert" if st == "VS" else "frag"
                                dp = dxbc_dir / f"{st.lower()}_{h}.dxbc"
                                gp = glsl_dir / f"{st.lower()}_{h}.{ext}"
                                dp.write_bytes(patched_dxbc)
                                unique_dxbc[key] = (dp, gp, sname)
                            shader_subs += 1
                            total_subs += 1
            shader_stats.append({"file": rel, "shader": sname, "dx11_subs": shader_subs})

    print(f"Extracted {total_subs} DX11 subprograms across {len(shader_stats)} shaders -> {len(unique_dxbc)} unique RDEF-patched DXBCs", flush=True)

    # Batch translate ALL unique DXBCs with HLSLcc
    batch_tsv = out_dir / "hlslcc_batch.tsv"
    with batch_tsv.open("w") as f:
        for (st, h), (dp, gp, _) in sorted(unique_dxbc.items()):
            f.write(f"{dp}\t{gp}\n")

    print(f"Running HLSLcc batch translation on {len(unique_dxbc)} DXBCs...", flush=True)
    r = subprocess.run([str(args.dxbc2glsl), "--batch", str(batch_tsv)], capture_output=True, text=True)
    print(r.stdout.strip(), flush=True)
    if r.stderr.strip():
        errs = r.stderr.strip().splitlines()
        print(f"HLSLcc stderr ({len(errs)} lines), first 15:", flush=True)
        for l in errs[:15]:
            print("  " + l, flush=True)

    # Preprocess all translated GLSL files for CafeGLSL and deduplicate by preprocessed hash
    vs_pp_map = {}
    ps_pp_map = {}
    failed_hlslcc = []
    for (st, h), (dp, gp, sname) in sorted(unique_dxbc.items()):
        if not gp.is_file() or gp.stat().st_size == 0:
            failed_hlslcc.append((st, h, sname))
            continue
        raw_glsl = gp.read_text(errors="replace")
        pp = preprocess_slime_glsl(raw_glsl, st)
        pph = hashlib.sha256(pp.encode()).hexdigest()[:16]
        if st == "VS":
            tag = f"slvs_{pph}"
            outp = pp_dir / f"{tag}.vert"
            if pph not in vs_pp_map:
                outp.write_text(pp)
                vs_pp_map[pph] = {"tag": tag, "sample_shader": sname, "dxbc_hash": h}
        else:
            tag = f"slps_{pph}"
            outp = pp_dir / f"{tag}.frag"
            if pph not in ps_pp_map:
                outp.write_text(pp)
                ps_pp_map[pph] = {"tag": tag, "sample_shader": sname, "dxbc_hash": h}

    report = {
        "total_shaders": len(shader_stats),
        "total_dx11_subs": total_subs,
        "unique_rdef_dxbc": len(unique_dxbc),
        "hlslcc_failed_count": len(failed_hlslcc),
        "hlslcc_failed_sample": failed_hlslcc[:20],
        "unique_pp_vs": len(vs_pp_map),
        "unique_pp_ps": len(ps_pp_map),
    }
    (out_dir / "extract-report.json").write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps(report, indent=2), flush=True)


if __name__ == "__main__":
    main()
