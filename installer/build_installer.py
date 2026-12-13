#!/usr/bin/env python3
"""Build PlaydeckSetup_x64.exe.

Zips the publish folder, compiles installer.c with zig, and appends
the zip to the exe: [exe][zip][u64 LE zip size][b"PDCKINST"].

Usage:
    python3 build_installer.py <repo_root> <zig> <out_exe>
        --payload-dir <publish dir> --native-dll-dir <build dir>

The native WPF DLLs have to sit beside Playdeck.exe in the payload.
The copies the single-file exe extracts itself fail to load on some
machines, and the installer wipes the install folder every time.
"""
import os
import struct
import subprocess
import sys
import zipfile

MAGIC = b"PDCKINST"


NATIVE_DLLS = ["D3DCompiler_47_cor3.dll", "PenImc_cor3.dll",
               "PresentationNative_cor3.dll", "vcruntime140_cor3.dll",
               "wpfgfx_cor3.dll"]


def native_dll_files(dll_dir):
    """Top-level *_cor3.dll files + app.ico from a build output dir."""
    found = []
    try:
        entries = os.listdir(dll_dir)
    except OSError:
        return found
    for fn in entries:
        full = os.path.join(dll_dir, fn)
        if os.path.isfile(full) and (fn in NATIVE_DLLS or fn == "app.ico"):
            found.append((full, fn))
    return found


def make_payload(repo_root, skip_files=(), extra=()):
    names = []
    for dirpath, dirnames, filenames in os.walk(repo_root):
        dirnames[:] = [d for d in dirnames if d not in (".git", "bin", "obj")]
        for fn in filenames:
            # Never embed build leftovers or the installer output itself.
            if fn in skip_files or fn.endswith(".pdb"):
                continue
            full = os.path.join(dirpath, fn)
            rel = os.path.relpath(full, repo_root)
            if rel in skip_files or rel.replace(os.sep, "/") in skip_files:
                continue
            names.append((full, rel))
    seen = {rel for _, rel in names}
    for full, rel in extra:
        if rel not in seen:
            names.append((full, rel))
            seen.add(rel)
    names.sort(key=lambda t: t[1])
    buf = bytearray()
    import io
    bio = io.BytesIO()
    with zipfile.ZipFile(bio, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for full, rel in names:
            z.write(full, rel.replace(os.sep, "/"))
    return bio.getvalue(), [r for _, r in names]


def app_version(repo_root):
    """Read <Version> from the csproj so the installer reports it honestly."""
    import re
    csproj = os.path.join(repo_root, "src", "Playdeck", "Playdeck.csproj")
    try:
        m = re.search(r"<Version>([^<]+)</Version>", open(csproj).read())
        if m:
            return m.group(1).strip()
    except OSError:
        pass
    return "1.0.0"


def main(argv):
    args = argv[1:]
    payload_dir = None
    native_dll_dir = None
    if "--payload-dir" in args:
        i = args.index("--payload-dir")
        payload_dir = args[i + 1]
        del args[i:i + 2]
    if "--native-dll-dir" in args:
        i = args.index("--native-dll-dir")
        native_dll_dir = args[i + 1]
        del args[i:i + 2]
    if len(args) != 3:
        print(__doc__.strip().splitlines()[-3])
        print("  [--payload-dir <dir>]: zip a publish folder instead of the source tree")
        return 2
    repo_root, zig, out_exe = args
    here = os.path.dirname(os.path.abspath(__file__))
    src_c = os.path.join(here, "installer.c")
    exe_tmp = os.path.join(here, "_installer_tmp.exe")

    if payload_dir:
        extra = []
        if native_dll_dir:
            extra = native_dll_files(native_dll_dir)
            missing = [d for d in NATIVE_DLLS
                       if d not in {os.path.basename(f) for f, _ in extra}]
            if missing:
                print(f"ERROR: native DLLs missing from {native_dll_dir}: {missing}")
                return 1
            print(f"native DLLs: {sorted(os.path.basename(f) for f, _ in extra)}")
        payload, names = make_payload(payload_dir, skip_files={
            "_installer_tmp.exe", "_installer_tmp.pdb",
            os.path.basename(out_exe), "PlaydeckSetup_x64.exe",
        }, extra=extra)
        print(f"payload: {len(payload)} bytes, {len(names)} files (self-contained app)")
        for n in names:
            print(f"  {n}")
        assert any(n == "Playdeck.exe" for n in names), "app exe missing from payload!"
    else:
        payload, names = make_payload(repo_root, skip_files={
            "_installer_tmp.exe", "_installer_tmp.pdb",
            os.path.basename(out_exe), "PlaydeckSetup_x64.exe",
        })
        print(f"payload: {len(payload)} bytes, {len(names)} files")
        assert any(n == "Playdeck.sln" for n in names), "solution missing from payload!"
        assert any(n == "src/Playdeck/Playdeck.csproj" for n in names), "csproj missing!"

    version = app_version(repo_root)
    cmd = [zig, "cc", "-target", "x86_64-windows-gnu", "-O2",
           f'-DAPP_VERSION="{version}"',
           src_c, "-o", exe_tmp,
           "-lole32", "-lshell32", "-luuid"]
    print("compiling:", " ".join(cmd))
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode != 0:
        print(r.stdout)
        print(r.stderr)
        return 1
    if r.stderr.strip():
        print("compiler warnings:\n" + r.stderr)

    with open(exe_tmp, "rb") as f:
        exe = f.read()
    os.remove(exe_tmp)
    # zig leaves a .pdb next to the exe, drop it
    pdb_tmp = os.path.splitext(exe_tmp)[0] + ".pdb"
    if os.path.exists(pdb_tmp):
        os.remove(pdb_tmp)

    with open(out_exe, "wb") as f:
        f.write(exe)
        f.write(payload)
        f.write(struct.pack("<Q", len(payload)))
        f.write(MAGIC)

    # verify footer
    with open(out_exe, "rb") as f:
        f.seek(-16, os.SEEK_END)
        footer = f.read(16)
    size = struct.unpack("<Q", footer[:8])[0]
    assert footer[8:] == MAGIC, "magic mismatch"
    assert size == len(payload), "size mismatch"
    total = os.path.getsize(out_exe)
    assert total == len(exe) + len(payload) + 16
    print(f"OK: {out_exe} ({total} bytes, exe={len(exe)} payload={len(payload)})")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
