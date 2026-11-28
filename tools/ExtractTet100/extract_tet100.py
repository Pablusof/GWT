import os
import struct
import zipfile

PACKAGES_DIR = r"D:\Games\Tanki\res\packages"
OUT_DIR = r"D:\Games\Ground War Tanks\Ground War Tanks\AssetBundles\custom"

def read_from_pkgs(pkg_names, inner_path):
    for name in pkg_names:
        p = os.path.join(PACKAGES_DIR, name)
        if not os.path.exists(p):
            continue
        with zipfile.ZipFile(p) as z:
            if inner_path in z.namelist():
                return z.read(inner_path)
    raise FileNotFoundError(f"{inner_path} not found in {pkg_names}")

def parse_primitives_sections(data):
    magic = struct.unpack_from("<I", data, 0)[0]
    assert magic == 0x42A14E65, f"Unexpected primitives magic: 0x{magic:08x}"
    idx_len = struct.unpack_from("<I", data, len(data) - 4)[0]
    pos = len(data) - 4 - idx_len
    data_off = 4
    sections = {}
    while pos < len(data) - 4:
        sec_len = struct.unpack_from("<I", data, pos)[0]
        name_len = struct.unpack_from("<I", data, pos + 20)[0]
        name = data[pos + 24 : pos + 24 + name_len].decode("ascii", errors="replace")
        pos += 24 + ((name_len + 3) & ~3)
        sections[name] = data[data_off : data_off + sec_len]
        data_off += (sec_len + 3) & ~3
    return sections

def unpack_bpvt_vertices(sec, flip_z=False):
    fmt2 = sec[68:132].split(b"\x00")[0].decode("ascii", errors="replace")
    vcount = struct.unpack_from("<I", sec, 132)[0]
    rem = len(sec) - 136
    assert vcount > 0 and rem % vcount == 0, f"Bad BPVT {fmt2}: vcount={vcount} rem={rem}"
    stride = rem // vcount
    verts = []
    norm_lens = []
    for i in range(vcount):
        o = 136 + i * stride
        x, y, z = struct.unpack_from("<3f", sec, o)
        # Packed uint8 normal in [0..255] -> [-1..1]
        nb = sec[o + 12 : o + 16]
        nx = (nb[0] / 127.5) - 1.0
        ny = (nb[1] / 127.5) - 1.0
        nz = (nb[2] / 127.5) - 1.0
        nlen = (nx * nx + ny * ny + nz * nz) ** 0.5
        if nlen > 1e-4:
            nx /= nlen; ny /= nlen; nz /= nlen
        else:
            nx, ny, nz = 0.0, 1.0, 0.0
        if i < 64:
            norm_lens.append(nlen)
        u, v = struct.unpack_from("<2f", sec, o + 16)
        if flip_z:
            z = -z
            nz = -nz
        verts.append((x, y, z, nx, ny, nz, u, v))
    avg_n = sum(norm_lens) / max(1, len(norm_lens))
    print(f"  verts ({fmt2}, stride={stride}): count={vcount}, avg_raw_nlen={avg_n:.3f}")
    return verts

def unpack_indices(sec, vcount, flip_winding=False):
    fmt = sec[:64].split(b"\x00")[0].decode("ascii", errors="replace")
    n_idx, n_grp = struct.unpack_from("<2I", sec, 64)
    if fmt == "list":
        idxs = list(struct.unpack_from(f"<{n_idx}H", sec, 72))
    elif fmt == "list32":
        idxs = list(struct.unpack_from(f"<{n_idx}I", sec, 72))
    else:
        raise ValueError(f"Unsupported index format: {fmt}")
    assert max(idxs) < vcount, f"Index out of bounds: {max(idxs)} >= {vcount}"
    if flip_winding:
        for i in range(0, len(idxs) - 2, 3):
            idxs[i + 1], idxs[i + 2] = idxs[i + 2], idxs[i + 1]
    print(f"  indices ({fmt}): count={n_idx} ({n_idx // 3} tris), groups={n_grp}")
    return idxs

def merge_meshes(mesh_list):
    all_v = []
    all_i = []
    for verts, idxs in mesh_list:
        base = len(all_v)
        all_v.extend(verts)
        all_i.extend(idx + base for idx in idxs)
    return all_v, all_i

def parse_dds(dds_bytes, label):
    assert dds_bytes[:4] == b"DDS ", f"Invalid DDS magic for {label}"
    height, width = struct.unpack_from("<II", dds_bytes, 12)
    mips = struct.unpack_from("<I", dds_bytes, 28)[0]
    fourcc = dds_bytes[84:88]
    if fourcc == b"DXT1":
        fmt_id = 1
    elif fourcc == b"DXT5":
        fmt_id = 5
    else:
        raise ValueError(f"Unsupported DDS fourcc {fourcc} for {label}")
    raw = dds_bytes[128:]
    print(f"  tex {label:12s}: {width}x{height} mips={mips} {fourcc.decode()} raw={len(raw)} B")
    return (width, height, mips, fmt_id, raw)

def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    veh_pkgs = [
        "vehicles_level_10-part1.pkg",
        "vehicles_level_10-part2.pkg",
        "vehicles_level_10-part3.pkg",
    ]
    gui_pkgs = ["gui-part2.pkg", "gui-part1.pkg"]
    base = "vehicles/russian/R213_TET_100"

    print("Extracting R213_TET_100 meshes...")
    hull_sec = parse_primitives_sections(read_from_pkgs(veh_pkgs, f"{base}/normal/lod0/Hull.primitives_processed"))
    hull_v = unpack_bpvt_vertices(hull_sec["hull_Shape.vertices"])
    hull_i = unpack_indices(hull_sec["hull_Shape.indices"], len(hull_v))

    turret_sec = parse_primitives_sections(read_from_pkgs(veh_pkgs, f"{base}/normal/lod0/Turret_01.primitives_processed"))
    turret_v = unpack_bpvt_vertices(turret_sec["turret_01_Shape.vertices"])
    turret_i = unpack_indices(turret_sec["turret_01_Shape.indices"], len(turret_v))

    # Gun_01 vertices are authored in Gun_BlendBone space (Z_scale = -1), so flip Z and triangle winding
    gun_sec = parse_primitives_sections(read_from_pkgs(veh_pkgs, f"{base}/normal/lod0/Gun_01.primitives_processed"))
    gun_v = unpack_bpvt_vertices(gun_sec["gun_01_Shape.vertices"], flip_z=True)
    gun_i = unpack_indices(gun_sec["gun_01_Shape.indices"], len(gun_v), flip_winding=True)

    chassis_sec = parse_primitives_sections(read_from_pkgs(veh_pkgs, f"{base}/normal/lod0/Chassis.primitives_processed"))
    chL_v = unpack_bpvt_vertices(chassis_sec["chassis_L_Shape.vertices"])
    chL_i = unpack_indices(chassis_sec["chassis_L_Shape.indices"], len(chL_v))
    trL_v = unpack_bpvt_vertices(chassis_sec["track_L_Shape.vertices"])
    trL_i = unpack_indices(chassis_sec["track_L_Shape.indices"], len(trL_v))
    chassisL_v, chassisL_i = merge_meshes([(chL_v, chL_i), (trL_v, trL_i)])

    chR_v = unpack_bpvt_vertices(chassis_sec["chassis_R_Shape.vertices"])
    chR_i = unpack_indices(chassis_sec["chassis_R_Shape.indices"], len(chR_v))
    trR_v = unpack_bpvt_vertices(chassis_sec["track_R_Shape.vertices"])
    trR_i = unpack_indices(chassis_sec["track_R_Shape.indices"], len(trR_v))
    chassisR_v, chassisR_i = merge_meshes([(chR_v, chR_i), (trR_v, trR_i)])

    print("Extracting R213_TET_100 textures...")
    textures = [
        parse_dds(read_from_pkgs(veh_pkgs, f"{base}/TET_100_hull_01_AM.dds"), "hull"),
        parse_dds(read_from_pkgs(veh_pkgs, f"{base}/TET_100_turret_01_AM.dds"), "turret"),
        parse_dds(read_from_pkgs(veh_pkgs, f"{base}/TET_100_guns_AM.dds"), "gun"),
        parse_dds(read_from_pkgs(veh_pkgs, f"{base}/TET_100_chassis_01_AM.dds"), "chassis"),
    ]

    meshes = [
        (hull_v, hull_i),
        (turret_v, turret_i),
        (gun_v, gun_i),
        (chassisL_v, chassisL_i),
        (chassisR_v, chassisR_i),
    ]

    out_mesh = os.path.join(OUT_DIR, "tet100.gwtmesh")
    with open(out_mesh, "wb") as f:
        f.write(b"GWTM")
        f.write(struct.pack("<I", 1))  # version 1
        # Exact R213_TET_100 pivots from R213_TET_100.xml + visual_processed
        f.write(struct.pack("<3f", 0.0, 1.406363, 0.0))          # hullOffset
        f.write(struct.pack("<3f", 0.0, 0.593637, 0.079552))     # turretPivot (relative to hull)
        f.write(struct.pack("<3f", 0.01, 0.8244, 2.093552))      # gunPivot (relative to turret)
        f.write(struct.pack("<3f", 0.0, 0.0, 5.835))             # firePoint (relative to gun)
        f.write(struct.pack("<I", len(meshes)))
        for verts, idxs in meshes:
            f.write(struct.pack("<I", len(verts)))
            for v in verts:
                f.write(struct.pack("<8f", *v))
            f.write(struct.pack("<I", len(idxs)))
            f.write(struct.pack(f"<{len(idxs)}I", *idxs))
        f.write(struct.pack("<I", len(textures)))
        for w, h, mips, fmt_id, raw in textures:
            f.write(struct.pack("<5I", w, h, mips, fmt_id, len(raw)))
            f.write(raw)

    print(f"Wrote {out_mesh} ({os.path.getsize(out_mesh):,} bytes)")

    # Extract real 2D UI icon PNG from Мир Танков
    icon_bytes = read_from_pkgs(gui_pkgs, "gui/maps/icons/vehicle/ussr-R213_TET_100.png")
    out_icon = os.path.join(OUT_DIR, "tet100_icon.png")
    with open(out_icon, "wb") as f:
        f.write(icon_bytes)
    print(f"Wrote {out_icon} ({len(icon_bytes):,} bytes)")

if __name__ == "__main__":
    main()
