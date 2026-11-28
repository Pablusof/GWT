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
    for i in range(vcount):
        o = 136 + i * stride
        x, y, z = struct.unpack_from("<3f", sec, o)
        nb = sec[o + 12 : o + 16]
        nx = (nb[0] / 127.5) - 1.0
        ny = (nb[1] / 127.5) - 1.0
        nz = (nb[2] / 127.5) - 1.0
        nlen = (nx * nx + ny * ny + nz * nz) ** 0.5
        if nlen > 1e-4:
            nx /= nlen; ny /= nlen; nz /= nlen
        else:
            nx, ny, nz = 0.0, 1.0, 0.0
        u, v = struct.unpack_from("<2f", sec, o + 16)
        if flip_z:
            z = -z
            nz = -nz
        verts.append((x, y, z, nx, ny, nz, u, v))
    print(f"  verts ({fmt2}, stride={stride}): count={vcount}")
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
    print(f"  indices ({fmt}): count={n_idx} ({n_idx // 3} tris), flip_winding={flip_winding}")
    return idxs

def verify_outward_winding(verts, idxs, label):
    dot = 0.0
    for t in range(0, len(idxs) - 2, 3):
        a, b, c = verts[idxs[t]], verts[idxs[t + 1]], verts[idxs[t + 2]]
        e1 = (b[0] - a[0], b[1] - a[1], b[2] - a[2])
        e2 = (c[0] - a[0], c[1] - a[1], c[2] - a[2])
        cx = e1[1] * e2[2] - e1[2] * e2[1]
        cy = e1[2] * e2[0] - e1[0] * e2[2]
        cz = e1[0] * e2[1] - e1[1] * e2[0]
        dot += cx * (a[3] + b[3] + c[3]) / 3 + cy * (a[4] + b[4] + c[4]) / 3 + cz * (a[5] + b[5] + c[5]) / 3
    print(f"  winding check {label:10s}: (e1 x e2).vn = {dot:+.2f} ({'OUTWARD OK' if dot > 0 else 'INVERTED!'})")
    assert dot > 0, f"Mesh {label} winding is inverted ({dot:.2f})!"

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

    print("Extracting R213_TET_100 meshes (GWTM v2: fixed outward gun mantlet + separate scrolling tracks)...")
    hull_sec = parse_primitives_sections(read_from_pkgs(veh_pkgs, f"{base}/normal/lod0/Hull.primitives_processed"))
    hull_v = unpack_bpvt_vertices(hull_sec["hull_Shape.vertices"])
    hull_i = unpack_indices(hull_sec["hull_Shape.indices"], len(hull_v))
    verify_outward_winding(hull_v, hull_i, "Hull")

    turret_sec = parse_primitives_sections(read_from_pkgs(veh_pkgs, f"{base}/normal/lod0/Turret_01.primitives_processed"))
    turret_v = unpack_bpvt_vertices(turret_sec["turret_01_Shape.vertices"])
    turret_i = unpack_indices(turret_sec["turret_01_Shape.indices"], len(turret_v))
    verify_outward_winding(turret_v, turret_i, "Turret")

    # Gun_01 raw vertices are authored under Gun_BlendBone (Z_scale = -1) with ALREADY inverted raw winding (-20.08).
    # Flipping Z alone restores positive outward winding (+20.08) — do NOT double-flip winding!
    gun_sec = parse_primitives_sections(read_from_pkgs(veh_pkgs, f"{base}/normal/lod0/Gun_01.primitives_processed"))
    gun_v = unpack_bpvt_vertices(gun_sec["gun_01_Shape.vertices"], flip_z=True)
    gun_i = unpack_indices(gun_sec["gun_01_Shape.indices"], len(gun_v), flip_winding=False)
    verify_outward_winding(gun_v, gun_i, "Gun")

    # Separate road wheels/suspension (ChassisL/R) from steel track bands (TrackL/R) so tracks scroll smoothly!
    chassis_sec = parse_primitives_sections(read_from_pkgs(veh_pkgs, f"{base}/normal/lod0/Chassis.primitives_processed"))
    chL_v = unpack_bpvt_vertices(chassis_sec["chassis_L_Shape.vertices"])
    chL_i = unpack_indices(chassis_sec["chassis_L_Shape.indices"], len(chL_v))
    chR_v = unpack_bpvt_vertices(chassis_sec["chassis_R_Shape.vertices"])
    chR_i = unpack_indices(chassis_sec["chassis_R_Shape.indices"], len(chR_v))

    trL_v = unpack_bpvt_vertices(chassis_sec["track_L_Shape.vertices"])
    trL_i = unpack_indices(chassis_sec["track_L_Shape.indices"], len(trL_v))
    trR_v = unpack_bpvt_vertices(chassis_sec["track_R_Shape.vertices"])
    trR_i = unpack_indices(chassis_sec["track_R_Shape.indices"], len(trR_v))

    print("Extracting R213_TET_100 textures (including dedicated TET_100_track_AM.dds)...")
    textures = [
        parse_dds(read_from_pkgs(veh_pkgs, f"{base}/TET_100_hull_01_AM.dds"), "hull"),
        parse_dds(read_from_pkgs(veh_pkgs, f"{base}/TET_100_turret_01_AM.dds"), "turret"),
        parse_dds(read_from_pkgs(veh_pkgs, f"{base}/TET_100_guns_AM.dds"), "gun"),
        parse_dds(read_from_pkgs(veh_pkgs, f"{base}/TET_100_chassis_01_AM.dds"), "chassis"),
        parse_dds(read_from_pkgs(veh_pkgs, "vehicles/russian/tracks/TET_100_track_AM.dds"), "track"),
    ]

    meshes = [
        (hull_v, hull_i),       # 0 = Hull
        (turret_v, turret_i),   # 1 = Turret
        (gun_v, gun_i),         # 2 = Gun (fixed outward mantlet & barrel)
        (chL_v, chL_i),         # 3 = ChassisL (road wheels & suspension)
        (chR_v, chR_i),         # 4 = ChassisR (road wheels & suspension)
        (trL_v, trL_i),         # 5 = TrackL (animated scrolling track band)
        (trR_v, trR_i),         # 6 = TrackR (animated scrolling track band)
    ]

    out_mesh = os.path.join(OUT_DIR, "tet100.gwtmesh")
    with open(out_mesh, "wb") as f:
        f.write(b"GWTM")
        f.write(struct.pack("<I", 2))  # version 2: 7 meshes + 5 textures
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

    icon_bytes = read_from_pkgs(gui_pkgs, "gui/maps/icons/vehicle/ussr-R213_TET_100.png")
    out_icon = os.path.join(OUT_DIR, "tet100_icon.png")
    with open(out_icon, "wb") as f:
        f.write(icon_bytes)
    print(f"Wrote {out_icon} ({len(icon_bytes):,} bytes)")

if __name__ == "__main__":
    main()
