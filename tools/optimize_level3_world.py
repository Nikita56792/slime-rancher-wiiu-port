#!/usr/bin/env python3
"""Console-class level3 world optimizer for Slime Rancher Wii U (v28):
  1. simplify_level3_colliders():
     - Disables unreachable high-foliage MeshColliders (treeLeaves01_Sm, treeBranch01/02)
     - Replaces convex solid prop/rock/bush/pillar/wall MeshColliders with exact-fitted
       primitive SphereCollider / BoxCollider (ALL mountains/cliffs/mounds/canopies untouched!).
  2. assign_level3_cull_layers():
     - Moves pure-visual (NO Collider!) grass/flowers/vines/shrooms/sprouts to Layer 24 (68m cull)
     - Moves pure-visual (NO Collider!) medium canopies/crags/ruinBlocks/deco to Layer 25 (145m cull)
     - Zero physics impact; driven by native C++ Camera.layerCullDistances!
  3. bake_level3_pvs() — Dual-Volume WPVS v2 (`StreamingAssets/wiiu_pvs.bin`):
     - Volume 0 (Ground world): X=[-1120..1120], Y=[-80..200], Z=[-1100..1150]
       (Ranch, Reef, Moss, Quarry, Ruins, Mochi, Ogden, Wilds, Valley)
     - Volume 1 (Glass Desert): X=[-280..250], Y=[950..1170], Z=[-390..970]
       (Glass Desert solid MeshCollider occluders!)

  WPVS v2 Binary Layout (Little-Endian):
    Header (20 bytes, `<5I`):
      +0x00  uint32  magic           = 0x53565057 ('WPVS')
      +0x04  uint32  version         = 2
      +0x08  uint32  numBatches
      +0x0C  uint32  strideU32       = (numBatches + 31) // 32
      +0x10  uint32  numVolumes      = 2
    Volume Descriptors (`numVolumes` * 48 bytes at offset 20, `<fffIIIffIIII`):
      +0x00  float32 ox, oy, oz      (world-space min origin)
      +0x0C  uint32  nx, ny, nz      (view cell grid dimensions)
      +0x18  float32 cellXZ, cellY   (cell size in meters: 28.0, 20.0)
      +0x20  uint32  numCells        (active playable cells in volume)
      +0x24  uint32  lutOffsetBytes  (file byte offset to uint16[nx*ny*nz] LUT, 4B aligned)
      +0x28  uint32  bitsOffsetBytes (file byte offset to uint32[numCells*strideU32], 4B aligned)
      +0x2C  uint32  reserved0       = 0
    Volume Payloads (for each volume v in 0..numVolumes-1):
      - LUT at lutOffsetBytes: uint16[nx*ny*nz] C-order (ix*ny*nz + iy*nz + iz), 0xFFFF = unmapped
        (padded to 4-byte boundary if nx*ny*nz is odd)
      - Bitsets at bitsOffsetBytes: uint32[numCells * strideU32], row-major [cellIdx, wordIdx]
"""
from __future__ import annotations

import math
import struct
import time
from pathlib import Path

import numpy as np
import UnityPy
from UnityPy.files.ObjectReader import ObjectReader
from UnityPy.streams import EndianBinaryReader


# 1. MeshCollider simplification classification (100% verified convex/foliage props in level3)
DISABLE_MC_MESHES = {
    "treeLeaves01_Sm",
    "treeBranch01",
    "treeBranch02",
}

SPHERE_MC_MESHES = {
    # ONLY true near-unit spheres (aspect ratio <= 1.15!) strictly inset so ZERO invisible walls can ever protrude!
    "popper01": 0.88,                     # 769x popCoral01 (aspect=1.1, 115,350 tris)
    "polySphere01_Sm": 0.88,              # 460x bushBlob01 (aspect=1.0, 103,040 tris)
}

# BoxCollider scale factors (sx, sy, sz) relative to full local AABB size (2 * extent)
# ONLY strictly straight-sided blocks, walls, pillars, pipes, and vertical trunks (inset inside visual mesh!).
# ALL mountains, cliffs, mounds, strata, canopies, mushroom caps, and irregular rocks keep their EXACT MeshCollider!
BOX_MC_MESHES = {
    "treeTrunk01": (0.76, 0.96, 0.76),            # 101x straight vertical trunk (52,520 tris)
    "COL_rock_square": (0.88, 0.88, 0.88),        # 359x cube rock (aspect=1.1, 38,772 tris)
    "ruinPillar01_COL": (0.86, 0.96, 0.86),       # 762x rectangular pillar (33,528 tris)
    "COL_rock_tall": (0.82, 0.92, 0.82),          # 333x vertical block rock (26,640 tris)
    "platHex03": (0.86, 0.98, 0.86),              # 459x hex column (22,032 tris)
    "techPipeMid": (0.85, 0.96, 0.85),            # 73x  straight pipe (21,024 tris)
    "techPipeAttach": (0.85, 0.96, 0.85),         # 35x  straight pipe (15,400 tris)
    "ruinWall01_COL": (0.95, 0.96, 0.90),         # 394x flat rectangular wall (14,972 tris)
    "ruinStatue01_COL": (0.85, 0.92, 0.85),       # 67x  compact block statue (aspect=1.2, 11,256 tris)
    "desert_sprout_trunk02_COL": (0.76, 0.94, 0.76),  # 164x vertical trunk (10,496 tris)
    "ruinCube01_COL": (0.94, 0.94, 0.94),         # 126x literal cube (9,576 tris)
}

# 2. Pure-visual Layer Culling keywords (ONLY applied to Layer-0 GOs with NO Collider & NO Rigidbody!)
LAYER24_KEYWORDS = (
    "grassthin", "grassruin", "grass", "decoshroom", "flower", "vine",
    "fern", "clover", "sprout", "growthstem", "weed", "lily", "petal",
    "shrub", "foliage", "tuft",
)
LAYER25_KEYWORDS = (
    "canopy", "leaves", "leaf", "mushroomcap", "rocks_long",
    "areacragchunk", "ruinblock", "pebble", "stump", "twig", "branch", "deco",
)
EXCLUDED_LAYER_ANCESTORS = {
    "Build Sites", "Plot", "Corral", "Silo", "Garden",
    "Coop", "Incinerator", "Pond", "Tech", "Decor", "Gadgets",
}

# 3. Solid occluder exclusion keywords for conservative PVS baking
PVS_OCCLUDER_EXCLUDE = (
    "door", "arch", "cave", "tunnel", "bridge", "gate", "ring", "frame",
    "hole", "pass", "window", "corral", "plot", "ranch", "root", "canopy",
    "leaves", "branch", "grass", "vine", "bush", "coral", "shroom", "mushroom",
    "pipe", "rail", "stair", "fence", "trigger", "water", "sea", "ocean",
)


def _load_mesh_meta(src_data_dir: Path) -> dict[tuple[str, int], tuple[str, int, dict]]:
    """Map (asset_file_lower, path_id) -> (mesh_name, tri_count, local_aabb)."""
    info = {}
    for fn in (
        "sharedassets0.assets", "sharedassets1.assets", "sharedassets2.assets",
        "sharedassets3.assets", "resources.assets", "level3",
    ):
        p = src_data_dir / fn
        if not p.is_file():
            continue
        env = UnityPy.load(str(p))
        for o in env.objects:
            if o.type.value == 43:
                t = o.read_typetree()
                subs = t.get("m_SubMeshes", [])
                tris = sum(s.get("indexCount", 0) // 3 for s in subs)
                info[(fn.lower(), o.path_id)] = (t.get("m_Name", ""), tris, t.get("m_LocalAABB", {}))
    return info


def _save_and_sync(obj, tree: dict):
    data = obj.save_typetree(tree)
    obj.reader = EndianBinaryReader(data, endian=obj.reader.endian)
    obj.byte_start = 0
    obj.byte_size = len(data)
    return data


def _create_component_obj(sf, type_idx: int, stype, class_id: int, cid_enum, new_pid: int, tree: dict):
    dummy = EndianBinaryReader(b"\x00" * 32, endian="<")
    obj = ObjectReader(
        assets_file=sf,
        reader=dummy,
        path_id=new_pid,
        type_id=type_idx,
        serialized_type=stype,
        class_id=class_id,
        type=cid_enum,
        byte_start=0,
        byte_size=0,
        is_destroyed=0,
        is_stripped=0,
    )
    _save_and_sync(obj, tree)
    sf.objects[new_pid] = obj
    return obj


def simplify_level3_colliders(env, src_data_dir: Path, stats: dict):
    """Replace ~5,500+ convex prop/rock/bush/pillar/wall MeshColliders with BoxCollider/SphereCollider
    and disable unreachable foliage MeshColliders (treeLeaves/treeBranch) in level3."""
    sf = next(f for f in env.files.values() if hasattr(f, "objects"))
    exts = ["level3"] + [Path(e.path).name.lower() for e in getattr(sf, "externals", [])]

    box_tidx = next((i for i, st in enumerate(sf.types) if st.class_id == 65), -1)
    sph_tidx = next((i for i, st in enumerate(sf.types) if st.class_id == 135), -1)
    if box_tidx < 0 or sph_tidx < 0:
        print("  [col-opt] level3 missing BoxCollider/SphereCollider type, skipping", flush=True)
        return
    box_stype = sf.types[box_tidx]
    sph_stype = sf.types[sph_tidx]

    mesh_meta = _load_mesh_meta(src_data_dir)
    go_objs = {}
    for o in sf.objects.values():
        if o.type.value == 1:
            go_objs[o.path_id] = o

    next_pid = max(sf.objects.keys()) + 50000
    disabled_cnt = 0
    sphere_cnt = 0
    box_cnt = 0
    tris_saved = 0
    go_adds = {}  # go_pid -> list of new component path_ids
    go_removes = {}  # go_pid -> set of dead MeshCollider path_ids to delete completely

    for o in list(sf.objects.values()):
        if o.type.value != 64:  # MeshCollider
            continue
        t = o.read_typetree()
        if not t.get("m_Enabled", True) or t.get("m_IsTrigger", False):
            continue
        mp = t.get("m_Mesh", {})
        fid, pid = mp.get("m_FileID", 0), mp.get("m_PathID", 0)
        if pid == 0:
            continue
        mfile = exts[fid] if 0 <= fid < len(exts) else ""
        meta = mesh_meta.get((mfile, pid))
        if meta is None:
            continue
        mname, mtris, aabb = meta
        gp = t["m_GameObject"]["m_PathID"]
        if gp not in go_objs:
            continue

        if mname in DISABLE_MC_MESHES:
            go_removes.setdefault(gp, set()).add(o.path_id)
            disabled_cnt += 1
            tris_saved += mtris
            continue

        if mname in SPHERE_MC_MESHES and aabb:
            ctr = aabb.get("m_Center", {"x": 0.0, "y": 0.0, "z": 0.0})
            ext = aabb.get("m_Extent", {"x": 0.5, "y": 0.5, "z": 0.5})
            rad = max(0.05, max(float(ext["x"]), float(ext["y"]), float(ext["z"])) * SPHERE_MC_MESHES[mname])
            stree = {
                "m_GameObject": {"m_FileID": 0, "m_PathID": gp},
                "m_Material": t.get("m_Material", {"m_FileID": 0, "m_PathID": 0}),
                "m_IsTrigger": False,
                "m_Enabled": True,
                "m_Radius": float(rad),
                "m_Center": {"x": float(ctr["x"]), "y": float(ctr["y"]), "z": float(ctr["z"])},
            }
            new_pid = next_pid
            next_pid += 1
            _create_component_obj(sf, sph_tidx, sph_stype, 135, UnityPy.enums.ClassIDType.SphereCollider, new_pid, stree)
            go_adds.setdefault(gp, []).append(new_pid)
            go_removes.setdefault(gp, set()).add(o.path_id)
            sphere_cnt += 1
            tris_saved += mtris
            continue

        if mname in BOX_MC_MESHES and aabb:
            ctr = aabb.get("m_Center", {"x": 0.0, "y": 0.0, "z": 0.0})
            ext = aabb.get("m_Extent", {"x": 0.5, "y": 0.5, "z": 0.5})
            kx, ky, kz = BOX_MC_MESHES[mname]
            sx = max(0.05, float(ext["x"]) * 2.0 * kx)
            sy = max(0.05, float(ext["y"]) * 2.0 * ky)
            sz = max(0.05, float(ext["z"]) * 2.0 * kz)
            # For slimmed walkable tops (canopy / mushroomCap), shift box slightly upward toward the top surface
            cy = float(ctr["y"])
            if ky < 0.80:
                cy += float(ext["y"]) * (1.0 - ky) * 0.65
            btree = {
                "m_GameObject": {"m_FileID": 0, "m_PathID": gp},
                "m_Material": t.get("m_Material", {"m_FileID": 0, "m_PathID": 0}),
                "m_IsTrigger": False,
                "m_Enabled": True,
                "m_Size": {"x": sx, "y": sy, "z": sz},
                "m_Center": {"x": float(ctr["x"]), "y": cy, "z": float(ctr["z"])},
            }
            new_pid = next_pid
            next_pid += 1
            _create_component_obj(sf, box_tidx, box_stype, 65, UnityPy.enums.ClassIDType.BoxCollider, new_pid, btree)
            go_adds.setdefault(gp, []).append(new_pid)
            go_removes.setdefault(gp, set()).add(o.path_id)
            box_cnt += 1
            tris_saved += mtris

    # Attach newly created BoxCollider/SphereCollider components AND delete dead replaced MeshColliders
    # (saves 5,684 Unity C++ object instantiations & MEM2 RAM during level3 load!)
    deleted_mc_cnt = 0
    touched_gos = set(go_adds.keys()) | set(go_removes.keys())
    for gp in touched_gos:
        go_obj = go_objs[gp]
        gt = go_obj.read_typetree()
        rem_set = go_removes.get(gp, ())
        comps = [c for c in gt.get("m_Component", []) if c["component"]["m_PathID"] not in rem_set]
        for npid in go_adds.get(gp, ()):
            comps.append({"component": {"m_FileID": 0, "m_PathID": npid}})
        gt["m_Component"] = comps
        _save_and_sync(go_obj, gt)
        for rpid in rem_set:
            if rpid in sf.objects:
                del sf.objects[rpid]
                deleted_mc_cnt += 1

    stats["level3_mc_disabled"] = disabled_cnt
    stats["level3_mc_to_sphere"] = sphere_cnt
    stats["level3_mc_to_box"] = box_cnt
    stats["level3_mc_deleted"] = deleted_mc_cnt
    stats["level3_mc_tris_saved"] = tris_saved
    print(
        f"  [col-opt] level3: {disabled_cnt} foliage MCs removed, {sphere_cnt} -> SphereCollider, "
        f"{box_cnt} -> BoxCollider ({deleted_mc_cnt} dead MCs deleted from level3, -{tris_saved:,} collision tris!)",
        flush=True,
    )


def assign_level3_cull_layers(env, stats: dict):
    """Assign pure-visual (NO Collider, NO Rigidbody) Layer-0 world decor MRs to:
      - Layer 24 (68m spherical cull): small grass, flowers, vines, mushrooms, sprouts
      - Layer 25 (145m spherical cull): medium canopies, leaves, crags, ruin blocks, deco rocks
    Runs BEFORE merge_static_meshes.py so static batches cleanly split & cull by layer!"""
    sf = next(f for f in env.files.values() if hasattr(f, "objects"))

    has_phys = set()
    has_mr = set()
    tfs = {}
    go_to_tf = {}
    go_info = {}  # go_pid -> (obj, name, layer, active)

    for o in sf.objects.values():
        cid = o.type.value
        if cid == 1:
            t = o.read_typetree()
            go_info[o.path_id] = (o, t.get("m_Name", ""), int(t.get("m_Layer", 0)), bool(t.get("m_IsActive", True)))
        elif cid == 4:
            t = o.read_typetree()
            gp = t["m_GameObject"]["m_PathID"]
            tfs[o.path_id] = (gp, t["m_Father"]["m_PathID"])
            go_to_tf[gp] = o.path_id
        elif cid == 23:
            t = o.read_typetree()
            if t.get("m_Enabled", True):
                has_mr.add(t["m_GameObject"]["m_PathID"])
        elif cid in (54, 64, 65, 135, 136):  # Rigidbody or any Collider
            t = o.read_typetree()
            # Only protect enabled colliders / rigidbodies (or any collider on the GO for safety)
            if cid == 54 or t.get("m_Enabled", True):
                has_phys.add(t["m_GameObject"]["m_PathID"])

    def is_in_sector_world(gp: int) -> bool:
        tid = go_to_tf.get(gp)
        if not tid:
            return False
        saw_sector = False
        saw_cell = False
        for _ in range(18):
            if not tid or tid not in tfs:
                break
            g, p = tfs[tid]
            nm = go_info.get(g, (None, "", 0, False))[1]
            if nm in EXCLUDED_LAYER_ANCESTORS:
                return False
            if nm == "Sector":
                saw_sector = True
            elif nm.startswith("cell"):
                saw_cell = True
            tid = p
        return saw_sector and saw_cell

    cnt24 = 0
    cnt25 = 0
    for gp in has_mr:
        if gp in has_phys:
            continue
        info = go_info.get(gp)
        if not info:
            continue
        go_obj, gname, layer, active = info
        if not active or layer != 0:
            continue
        if not is_in_sector_world(gp):
            continue
        nl = gname.lower()
        new_layer = 0
        if any(k in nl for k in LAYER24_KEYWORDS):
            new_layer = 24
        elif any(k in nl for k in LAYER25_KEYWORDS):
            new_layer = 25
        if new_layer != 0:
            gt = go_obj.read_typetree()
            gt["m_Layer"] = new_layer
            _save_and_sync(go_obj, gt)
            if new_layer == 24:
                cnt24 += 1
            else:
                cnt25 += 1

    stats["level3_layer24_mrs"] = cnt24
    stats["level3_layer25_mrs"] = cnt25
    print(
        f"  [layer-cull] level3: assigned {cnt24:,} pure-visual grass/decor MRs -> Layer 24 (68m) "
        f"and {cnt25:,} medium decor MRs -> Layer 25 (145m)",
        flush=True,
    )


def _mat4_trs(pos, rot, scl):
    qx, qy, qz, qw = rot["x"], rot["y"], rot["z"], rot["w"]
    sx, sy, sz = scl["x"], scl["y"], scl["z"]
    xx, yy, zz = qx * qx, qy * qy, qz * qz
    xy, xz, yz = qx * qy, qx * qz, qy * qz
    wx, wy, wz = qw * qx, qw * qy, qw * qz
    return np.array([
        [(1.0 - 2.0 * (yy + zz)) * sx, (2.0 * (xy - wz)) * sy,       (2.0 * (xz + wy)) * sz,       pos["x"]],
        [(2.0 * (xy + wz)) * sx,       (1.0 - 2.0 * (xx + zz)) * sy, (2.0 * (yz - wx)) * sz,       pos["y"]],
        [(2.0 * (xz - wy)) * sx,       (2.0 * (yz + wx)) * sy,       (1.0 - 2.0 * (xx + yy)) * sz, pos["z"]],
        [0.0,                          0.0,                          0.0,                          1.0],
    ], dtype=np.float32)


def bake_level3_pvs(
    env,
    src_data_dir: Path,
    mesh_cache: dict,
    batch_records: list[dict],
    out_pvs_path: Path,
    stats: dict,
):
    """Bake Dual-Volume WPVS v2 (`StreamingAssets/wiiu_pvs.bin`) for all WiiUBatch_level3_* clusters!
    Volume 0 (Ground World): X=[-1120..1120], Y=[-80..200], Z=[-1100..1150]
      (Ranch, Reef, Moss, Quarry, Ruins, Mochi, Ogden, Wilds, Valley)
    Volume 1 (Glass Desert): X=[-280..250], Y=[950..1170], Z=[-390..970]
      (Glass Desert solid MeshCollider occluders!)
    Uses 4m conservative solid cliff/mountain occluder voxel grids + jetpack-safe multi-point raycasting
    (6 eye points -> 9 padded target corners) so ZERO geometry ever falsely disappears."""
    t0 = time.time()
    n_batches = len(batch_records)
    if n_batches == 0:
        return

    # Load original unmodified level3 so simplified block MeshColliders STILL act as full solid occluders!
    src_env = UnityPy.load(str(src_data_dir / "level3"))
    sf = next(f for f in src_env.files.values() if hasattr(f, "objects"))
    exts = ["level3"] + [Path(e.path).name.lower() for e in getattr(sf, "externals", [])]

    gos = {}
    tfs = {}
    go_to_tf = {}
    for o in sf.objects.values():
        cid = o.type.value
        if cid == 1:
            t = o.read_typetree()
            gos[o.path_id] = (t.get("m_Name", ""), bool(t.get("m_IsActive", True)))
        elif cid == 4:
            t = o.read_typetree()
            gp = t["m_GameObject"]["m_PathID"]
            tfs[o.path_id] = (gp, t["m_Father"]["m_PathID"], _mat4_trs(t["m_LocalPosition"], t["m_LocalRotation"], t["m_LocalScale"]))
            go_to_tf[gp] = o.path_id

    wm_cache = {}
    def get_wm(tid: int):
        m = wm_cache.get(tid)
        if m is not None:
            return m
        gp, par, lm = tfs[tid]
        if par == 0 or par not in tfs:
            wm_cache[tid] = lm
            return lm
        m = get_wm(par) @ lm
        wm_cache[tid] = m
        return m

    b_mins = np.array([b["min"] for b in batch_records], dtype=np.float32)
    b_maxs = np.array([b["max"] for b in batch_records], dtype=np.float32)
    b_layers = np.array([b["layer"] for b in batch_records], dtype=np.int32)
    b_ctrs = 0.5 * (b_mins + b_maxs)

    VOX = 4.0
    CELL_XZ = 28.0
    CELL_Y = 20.0

    # Define the 2 WPVS v2 world volumes:
    #   Volume 0: Ground world (Ranch, Reef, Moss, Quarry, Ruins, Mochi Z->-1100, Ogden X->1100, Wilds, Valley)
    #   Volume 1: Glass Desert (X=[-280..250], Y=[950..1170], Z=[-390..970])
    vol_specs = [
        {"name": "Ground",      "bounds": (-1120.0, -80.0, -1100.0, 1120.0, 200.0, 1150.0)},
        {"name": "GlassDesert", "bounds": ( -280.0, 950.0,  -390.0,  250.0, 1170.0, 970.0)},
    ]

    vols = []
    for spec in vol_specs:
        wx0, wy0, wz0, wx1, wy1, wz1 = spec["bounds"]
        vx = int(math.ceil((wx1 - wx0) / VOX))
        vy = int(math.ceil((wy1 - wy0) / VOX))
        vz = int(math.ceil((wz1 - wz0) / VOX))
        vols.append({
            "name": spec["name"],
            "wx0": wx0, "wy0": wy0, "wz0": wz0,
            "wx1": wx1, "wy1": wy1, "wz1": wz1,
            "vx": vx, "vy": vy, "vz": vz,
            "occ_grid": np.zeros((vx, vy, vz), dtype=np.uint8),
            "walk_pts": [],
            "occ_mesh_cnt": 0,
            "occ_tri_cnt": 0,
        })

    # Single pass over all solid level3 MeshColliders -> rasterize into any overlapping WPVS volume!
    mesh_meta = _load_mesh_meta(src_data_dir)
    for o in sf.objects.values():
        if o.type.value != 64:
            continue
        t = o.read_typetree()
        if not t.get("m_Enabled", True) or t.get("m_IsTrigger", False):
            continue
        gp = t["m_GameObject"]["m_PathID"]
        if gp not in go_to_tf:
            continue
        gname, gact = gos.get(gp, ("", False))
        if not gact:
            continue
        mp = t.get("m_Mesh", {})
        fid, pid = mp.get("m_FileID", 0), mp.get("m_PathID", 0)
        if pid == 0:
            continue
        mfile = exts[fid] if 0 <= fid < len(exts) else ""
        meta = mesh_meta.get((mfile, pid))
        md = mesh_cache.get((mfile, pid))
        if not meta or not md:
            continue
        mname = meta[0]
        nl = (mname + " " + gname).lower()
        wm = get_wm(go_to_tf[gp])

        sd = md["submeshes"][0]
        vc = sd["vc"]
        if vc < 3:
            continue
        vb = np.frombuffer(sd["vb"], dtype=np.uint8).reshape(vc, sd["stride"])
        p_off = sd["p_off"]
        verts = vb[:, p_off : p_off + 12].copy().view(np.float32).reshape(vc, 3)
        wverts = verts @ wm[:3, :3].T + wm[:3, 3]
        wmin = wverts.min(axis=0)
        wmax = wverts.max(axis=0)

        # Find which volume(s) this MeshCollider overlaps
        hit_vols = [
            v for v in vols
            if not (wmax[0] < v["wx0"] or wmin[0] >= v["wx1"]
                    or wmax[1] < v["wy0"] or wmin[1] >= v["wy1"]
                    or wmax[2] < v["wz0"] or wmin[2] >= v["wz1"])
        ]
        if not hit_vols:
            continue

        # Collect coarse walkable surface samples (every 12th vertex) for each overlapping volume
        samp = wverts[::12]
        for v in hit_vols:
            in_b = (
                (samp[:, 0] >= v["wx0"]) & (samp[:, 0] < v["wx1"]) &
                (samp[:, 1] >= v["wy0"]) & (samp[:, 1] < v["wy1"] - 16.0) &
                (samp[:, 2] >= v["wz0"]) & (samp[:, 2] < v["wz1"])
            )
            if np.any(in_b):
                v["walk_pts"].append(samp[in_b])

        # Only large solid opaque cliff/mountain/wall/terrain meshes become conservative PVS occluders
        if any(ex in nl for ex in PVS_OCCLUDER_EXCLUDE):
            continue
        wsz = wmax - wmin
        if wsz[1] < 6.0 or max(wsz[0], wsz[2]) < 8.0:
            continue

        inds = np.array(sd["indices"], dtype=np.int32).reshape(-1, 3)
        v0 = wverts[inds[:, 0]]
        v1 = wverts[inds[:, 1]]
        v2 = wverts[inds[:, 2]]
        # Conservative 12% shrink toward triangle centroid so edges/gaps NEVER leak solid voxels!
        tc = (v0 + v1 + v2) * (1.0 / 3.0)
        v0 = v0 + (tc - v0) * 0.12
        v1 = v1 + (tc - v1) * 0.12
        v2 = v2 + (tc - v2) * 0.12

        pts_list = [
            tc,
            (v0 + v1) * 0.5, (v1 + v2) * 0.5, (v2 + v0) * 0.5,
            (v0 + tc) * 0.5, (v1 + tc) * 0.5, (v2 + tc) * 0.5,
        ]
        e_len = np.maximum(
            np.linalg.norm(v1 - v0, axis=1),
            np.maximum(np.linalg.norm(v2 - v1, axis=1), np.linalg.norm(v0 - v2, axis=1)),
        )
        big = e_len > 7.0
        if np.any(big):
            bv0, bv1, bv2 = v0[big], v1[big], v2[big]
            for u in (0.15, 0.35, 0.55, 0.75):
                for wv in (0.15, 0.35, 0.55, 0.75):
                    if u + wv <= 0.90:
                        wt = 1.0 - u - wv
                        pts_list.append(bv0 * u + bv1 * wv + bv2 * wt)

        pts = np.concatenate(pts_list, axis=0)
        for v in hit_vols:
            ix = ((pts[:, 0] - v["wx0"]) * (1.0 / VOX)).astype(np.int32)
            iy = ((pts[:, 1] - v["wy0"]) * (1.0 / VOX)).astype(np.int32)
            iz = ((pts[:, 2] - v["wz0"]) * (1.0 / VOX)).astype(np.int32)
            valid = (ix >= 0) & (ix < v["vx"]) & (iy >= 0) & (iy < v["vy"]) & (iz >= 0) & (iz < v["vz"])
            if np.any(valid):
                v["occ_grid"][ix[valid], iy[valid], iz[valid]] = 1
                v["occ_mesh_cnt"] += 1
                v["occ_tri_cnt"] += len(inds)

    # Precompute 9 padded target sample points per batch (+6m safety expansion!)
    PAD = 6.0
    pmin = b_mins - PAD
    pmax = b_maxs + PAD
    tpts = np.empty((n_batches, 9, 3), dtype=np.float32)
    tpts[:, 0] = np.stack([pmin[:, 0], pmin[:, 1], pmin[:, 2]], axis=1)
    tpts[:, 1] = np.stack([pmax[:, 0], pmin[:, 1], pmin[:, 2]], axis=1)
    tpts[:, 2] = np.stack([pmin[:, 0], pmax[:, 1], pmin[:, 2]], axis=1)
    tpts[:, 3] = np.stack([pmax[:, 0], pmax[:, 1], pmin[:, 2]], axis=1)
    tpts[:, 4] = np.stack([pmin[:, 0], pmin[:, 1], pmax[:, 2]], axis=1)
    tpts[:, 5] = np.stack([pmax[:, 0], pmin[:, 1], pmax[:, 2]], axis=1)
    tpts[:, 6] = np.stack([pmin[:, 0], pmax[:, 1], pmax[:, 2]], axis=1)
    tpts[:, 7] = np.stack([pmax[:, 0], pmax[:, 1], pmax[:, 2]], axis=1)
    tpts[:, 8] = b_ctrs

    eye_offsets = np.array([
        [0.50, 0.25, 0.50],
        [0.15, 0.35, 0.15],
        [0.85, 0.35, 0.15],
        [0.15, 0.35, 0.85],
        [0.85, 0.35, 0.85],
        [0.50, 0.85, 0.50],
    ], dtype=np.float32) * np.array([CELL_XZ, CELL_Y, CELL_XZ], dtype=np.float32)

    t_steps = np.linspace(0.14, 0.86, 18, dtype=np.float32)
    inv_vox = np.float32(1.0 / VOX)
    stride_u32 = (n_batches + 31) // 32
    max_d = np.where(b_layers == 24, 95.0, np.where(b_layers == 25, 175.0, 370.0))

    baked_vols = []
    total_cells_all = 0
    total_tested_all = 0
    total_culled_all = 0

    for v in vols:
        wx0, wy0, wz0 = v["wx0"], v["wy0"], v["wz0"]
        wx1, wy1, wz1 = v["wx1"], v["wy1"], v["wz1"]
        vx, vy, vz = v["vx"], v["vy"], v["vz"]
        occ_grid = v["occ_grid"]
        solid_vox = int(occ_grid.sum())

        nx = int(math.ceil((wx1 - wx0) / CELL_XZ))
        ny = int(math.ceil((wy1 - wy0) / CELL_Y))
        nz = int(math.ceil((wz1 - wz0) / CELL_XZ))
        cell_occ = np.zeros((nx, ny, nz), dtype=bool)

        if v["walk_pts"]:
            wp = np.concatenate(v["walk_pts"], axis=0)
            cx = np.clip(((wp[:, 0] - wx0) / CELL_XZ).astype(np.int32), 0, nx - 1)
            cy = np.clip(((wp[:, 1] + 2.0 - wy0) / CELL_Y).astype(np.int32), 0, ny - 1)
            cz = np.clip(((wp[:, 2] - wz0) / CELL_XZ).astype(np.int32), 0, nz - 1)
            cell_occ[cx, cy, cz] = True
            cy_up = np.clip(cy + 1, 0, ny - 1)
            cell_occ[cx, cy_up, cz] = True

        active_coords = np.argwhere(cell_occ)
        num_cells = len(active_coords)
        grid_lut = np.full((nx, ny, nz), 0xFFFF, dtype=np.uint16)
        if num_cells > 65534:
            active_coords = active_coords[:65534]
            num_cells = 65534
        for ci, (ix, iy, iz) in enumerate(active_coords):
            grid_lut[ix, iy, iz] = ci

        vis_bits = np.zeros((num_cells, stride_u32), dtype=np.uint32)
        org = np.array([wx0, wy0, wz0], dtype=np.float32)

        vol_tested = 0
        vol_culled = 0

        for ci in range(num_cells):
            ix, iy, iz = active_coords[ci]
            c_base = np.array([wx0 + ix * CELL_XZ, wy0 + iy * CELL_Y, wz0 + iz * CELL_XZ], dtype=np.float32)
            c_mid = c_base + np.array([CELL_XZ * 0.5, CELL_Y * 0.5, CELL_XZ * 0.5], dtype=np.float32)

            d_vec = np.maximum(0.0, np.maximum(b_mins - c_mid, c_mid - b_maxs))
            dist = np.linalg.norm(d_vec, axis=1)

            vis = np.zeros(n_batches, dtype=bool)
            near = dist <= 58.0
            vis[near] = True

            cand_idx = np.nonzero((dist > 58.0) & (dist <= max_d))[0]
            vol_tested += len(cand_idx)

            if len(cand_idx) > 0:
                rem = cand_idx.copy()
                for eo in eye_offsets:
                    if len(rem) == 0:
                        break
                    eye = c_base + eo
                    tg = tpts[rem]
                    still_blocked = np.ones(len(rem), dtype=bool)
                    for s0 in range(0, len(rem), 192):
                        s1 = min(len(rem), s0 + 192)
                        sub_tg = tg[s0:s1]
                        diff = sub_tg - eye
                        rlen = np.linalg.norm(diff, axis=2)
                        any_short = np.any(rlen < 24.0, axis=1)
                        pts = eye[None, None, None, :] + diff[:, :, None, :] * t_steps[None, None, :, None]
                        gx = ((pts[..., 0] - org[0]) * inv_vox).astype(np.int32)
                        gy = ((pts[..., 1] - org[1]) * inv_vox).astype(np.int32)
                        gz = ((pts[..., 2] - org[2]) * inv_vox).astype(np.int32)
                        inb = (gx >= 0) & (gx < vx) & (gy >= 0) & (gy < vy) & (gz >= 0) & (gz < vz)
                        gx = np.where(inb, gx, 0)
                        gy = np.where(inb, gy, 0)
                        gz = np.where(inb, gz, 0)
                        hits = (occ_grid[gx, gy, gz] != 0) & inb
                        ray_blocked = hits.sum(axis=2) >= 2
                        batch_blocked = np.all(ray_blocked, axis=1) & (~any_short)
                        still_blocked[s0:s1] = batch_blocked

                    seen_now = rem[~still_blocked]
                    if len(seen_now) > 0:
                        vis[seen_now] = True
                    rem = rem[still_blocked]

                vol_culled += len(rem)

            vis_idx = np.nonzero(vis)[0]
            if len(vis_idx) > 0:
                words = vis_idx >> 5
                bits = (np.uint32(1) << (vis_idx & 31).astype(np.uint32))
                np.bitwise_or.at(vis_bits[ci], words, bits)

        lut_bytes = grid_lut.astype("<u2").tobytes(order="C")
        if len(lut_bytes) % 4 != 0:
            lut_bytes += b"\xff\xff"  # 4-byte align bitsOffsetBytes
        bits_bytes = vis_bits.astype("<u4").tobytes(order="C")
        vol_cull_pct = 100.0 * vol_culled / max(1, vol_tested)
        baked_vols.append({
            "name": v["name"],
            "ox": wx0, "oy": wy0, "oz": wz0,
            "nx": nx, "ny": ny, "nz": nz,
            "cellXZ": CELL_XZ, "cellY": CELL_Y,
            "numCells": num_cells,
            "lut_bytes": lut_bytes,
            "bits_bytes": bits_bytes,
            "occ_mesh_cnt": v["occ_mesh_cnt"],
            "occ_tri_cnt": v["occ_tri_cnt"],
            "solid_vox": solid_vox,
            "cull_pct": vol_cull_pct,
        })
        total_cells_all += num_cells
        total_tested_all += vol_tested
        total_culled_all += vol_culled

    # Write Dual-Volume WPVS v2 binary:
    #   Global Header (20 bytes): <5I = (magic=0x53565057, version=2, numBatches, strideU32, numVolumes)
    #   Volume Table (numVolumes * 48 bytes): <fffIIIffIIII =
    #     (ox, oy, oz, nx, ny, nz, cellXZ, cellY, numCells, lutOffsetBytes, bitsOffsetBytes, reserved0=0)
    #   Followed by each volume's 4B-aligned lut_bytes and bits_bytes.
    num_volumes = len(baked_vols)
    header = struct.pack("<5I", 0x53565057, 2, n_batches, stride_u32, num_volumes)
    cur_off = len(header) + num_volumes * 48
    vol_descs = []
    for bv in baked_vols:
        lut_off = cur_off
        cur_off += len(bv["lut_bytes"])
        bits_off = cur_off
        cur_off += len(bv["bits_bytes"])
        vol_descs.append(struct.pack(
            "<fffIIIffIIII",
            float(bv["ox"]), float(bv["oy"]), float(bv["oz"]),
            int(bv["nx"]), int(bv["ny"]), int(bv["nz"]),
            float(bv["cellXZ"]), float(bv["cellY"]),
            int(bv["numCells"]), int(lut_off), int(bits_off), 0,
        ))

    out_pvs_path.parent.mkdir(parents=True, exist_ok=True)
    with out_pvs_path.open("wb") as f:
        f.write(header)
        for vd in vol_descs:
            f.write(vd)
        for bv in baked_vols:
            f.write(bv["lut_bytes"])
            f.write(bv["bits_bytes"])

    file_kb = out_pvs_path.stat().st_size / 1024.0
    cull_pct = (100.0 * total_culled_all / max(1, total_tested_all))
    elapsed = time.time() - t0
    stats["level3_pvs_version"] = 2
    stats["level3_pvs_volumes"] = num_volumes
    stats["level3_pvs_batches"] = n_batches
    stats["level3_pvs_cells"] = total_cells_all
    stats["level3_pvs_vol0_cells"] = baked_vols[0]["numCells"]
    stats["level3_pvs_vol1_cells"] = baked_vols[1]["numCells"] if num_volumes > 1 else 0
    stats["level3_pvs_vol0_occluded_pct"] = round(baked_vols[0]["cull_pct"], 1)
    stats["level3_pvs_vol1_occluded_pct"] = round(baked_vols[1]["cull_pct"], 1) if num_volumes > 1 else 0.0
    stats["level3_pvs_kb"] = round(file_kb, 1)
    stats["level3_pvs_occluded_pct"] = round(cull_pct, 1)
    v_summary = " | ".join(
        f"{bv['name']}: {bv['numCells']} cells ({bv['nx']}x{bv['ny']}x{bv['nz']}), "
        f"{bv['occ_mesh_cnt']} occl ({bv['solid_vox']:,} vox), culled {bv['cull_pct']:.1f}%"
        for bv in baked_vols
    )
    print(
        f"  [pvs-bake] WPVS v2 ({num_volumes} vols, {n_batches} batches): {v_summary} -> "
        f"{out_pvs_path.name}={file_kb:.1f} KB ({elapsed:.1f}s)",
        flush=True,
    )
