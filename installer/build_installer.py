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


def build_resources(repo_root, here, version):
    """Compile icon + version info + manifest into a COFF object.

    An installer with no icon, no version info and no manifest looks
    anonymous to Windows and antivirus heuristics, so these are not
    optional. Returns the object path, or None on failure.
    """
    import shutil
    windres = None
    for cand in ("llvm-windres", "llvm-windres-23", "llvm-windres-22",
                 "llvm-windres-21", "llvm-windres-20", "llvm-windres-19",
                 "llvm-windres-18", "x86_64-w64-mingw32-windres",
                 "windres"):
        windres = shutil.which(cand)
        if windres:
            break
    if not windres:
        print("ERROR: no windres found, installer would have no "
              "icon/version info")
        return None
    parts = (version.split(".") + ["0", "0", "0", "0"])[:4]
    quad = ",".join(str(int(x)) if x.isdigit() else "0" for x in parts)
    icon = os.path.join(repo_root, "src", "Playdeck", "app.ico")
    manifest = os.path.join(here, "_installer.manifest")
    with open(manifest, "w") as f:
        f.write('<?xml version="1.0" encoding="UTF-8" '
                'standalone="yes"?>\n')
        f.write('<assembly xmlns="urn:schemas-microsoft-com:asm.v1" '
                'manifestVersion="1.0">\n')
        f.write('  <assemblyIdentity version="' + version + '.0" '
                'name="Playdeck.Setup"/>\n')
        f.write('  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v2">'
                '<security><requestedPrivileges '
                'xmlns="urn:schemas-microsoft-com:asm.v3">'
                '<requestedExecutionLevel level="asInvoker" '
                'uiAccess="false"/>'
                '</requestedPrivileges></security></trustInfo>\n')
        f.write('  <compatibility '
                'xmlns="urn:schemas-microsoft-com:compatibility.v1">'
                '<application>'
                '<supportedOS '
                'Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}"/>'
                '<supportedOS '
                'Id="{1f676c76-80e1-4239-95bb-83d0f6d0da78}"/>'
                '</application></compatibility>\n</assembly>\n')
    rc = os.path.join(here, "_installer.rc")
    lines = [
        '1 ICON "' + icon + '"',
        '1 24 "_installer.manifest"',
        "1 VERSIONINFO",
        "FILEVERSION " + quad,
        "PRODUCTVERSION " + quad,
        "FILEFLAGSMASK 0x3fL",
        "FILEFLAGS 0x0L",
        "FILEOS 0x40004L",
        "FILETYPE 0x1L",
        "FILESUBTYPE 0x0L",
        "BEGIN",
        '    BLOCK "StringFileInfo"',
        "    BEGIN",
        '        BLOCK "040904b0"',
        "        BEGIN",
        '            VALUE "CompanyName", "omggSarahhwastaken"',
        '            VALUE "FileDescription", "Playdeck Setup"',
        '            VALUE "FileVersion", "' + version + '"',
        '            VALUE "InternalName", "PlaydeckSetup"',
        '            VALUE "LegalCopyright", '
        '                  "Copyright (c) 2026 omggSarahhwastaken"',
        '            VALUE "OriginalFilename", "PlaydeckSetup_x64.exe"',
        '            VALUE "ProductName", "Playdeck"',
        '            VALUE "ProductVersion", "' + version + '"',
        "        END",
        "    END",
        '    BLOCK "VarFileInfo"',
        "    BEGIN",
        '        VALUE "Translation", 0x409, 1200',
        "    END",
        "END",
    ]
    with open(rc, "w") as f:
        f.write("\n".join(lines) + "\n")
    obj = os.path.join(here, "_installer_res.o")
    r = subprocess.run([windres, "-O", "coff", "-o", obj, rc],
                       capture_output=True, text=True, cwd=here)
    if r.returncode != 0:
        print("ERROR: windres failed")
        print(r.stdout)
        print(r.stderr)
        return None
    print(f"resources: icon + version {version} + manifest")
    return obj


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
    res_obj = build_resources(repo_root, here, version)
    if not res_obj:
        return 1
    cmd = [zig, "cc", "-target", "x86_64-windows-gnu", "-O2",
           f'-DAPP_VERSION="{version}"',
           src_c, res_obj, "-o", exe_tmp,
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
    for junk in ("_installer_res.o", "_installer.rc",
                 "_installer.manifest"):
        try:
            os.remove(os.path.join(here, junk))
        except OSError:
            pass
    # The resource section must be present, or the installer is back
    # to looking anonymous.
    _pe = struct.unpack_from("<I", exe, 0x3c)[0]
    _rsrc = struct.unpack_from("<II", exe, _pe + 24 + 112 + 16)
    assert _rsrc[1] > 0, "installer has no resource section!"
    print(f"resource section: {_rsrc[1]} bytes")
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
