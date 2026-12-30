"""Optional standard-library-only test of the ABI as a dynamic-library consumer."""
import ctypes as c
import math
import os
import pathlib
import sys
import tempfile

if hasattr(os, "add_dll_directory"):
    os.add_dll_directory(str(pathlib.Path(sys.argv[1]).resolve().parent))
    for extra in os.environ.get("NVP_OCCT_DLL_DIR", "").split(os.pathsep):
        if extra and os.path.isdir(extra):
            os.add_dll_directory(extra)

lib = c.CDLL(sys.argv[1])
handle = c.c_uint64
out_handle = c.POINTER(handle)
double = c.c_double

def bind(name, *args):
    fn = getattr(lib, name)
    fn.argtypes = args
    fn.restype = c.c_int32
    return fn

box = bind("nvp_make_box", *([double]*6), out_handle)
volume = bind("nvp_solid_volume", handle, c.POINTER(double))
release = bind("nvp_release", handle)
counts = bind("nvp_live_counts", c.POINTER(c.c_uint32), c.POINTER(c.c_uint32))
lib.nvp_last_error.argtypes = []
lib.nvp_last_error.restype = c.c_char_p

def ok(status):
    if status != 0:
        raise AssertionError((status, lib.nvp_last_error().decode("utf8", errors="replace")))

source = handle()
ok(box(0, 0, 0, 2, 3, 4, c.byref(source)))
try:
    with tempfile.TemporaryDirectory(prefix="nvp-occt-") as root:
        for fmt in ("step", "brep", "iges"):
            write = bind("nvp_export_"+fmt, handle, c.c_char_p)
            read = bind("nvp_import_"+fmt, c.c_char_p, out_handle)
            path = pathlib.Path(root) / ("чертёж-模型."+fmt)
            encoded = str(path).encode("utf8")
            ok(write(source, encoded))
            assert path.is_file() and path.stat().st_size > 0
            imported = handle()
            ok(read(encoded, c.byref(imported)))
            try:
                mass = double()
                ok(volume(imported, c.byref(mass)))
                assert math.isclose(mass.value, 24.0, rel_tol=1e-6)
            finally:
                ok(release(imported))
            missing = handle(999)
            assert read(str(path.with_suffix(".absent")).encode("utf8"), c.byref(missing)) != 0
            assert missing.value == 0
            print(f"{fmt.upper()} UTF-8 roundtrip PASS, {path.stat().st_size} bytes")
finally:
    ok(release(source))
shapes, meshes = c.c_uint32(), c.c_uint32()
ok(counts(c.byref(shapes), c.byref(meshes)))
assert (shapes.value, meshes.value) == (0, 0)
