# Native OCCT bridge (ABI 1)

Opt-in exact B-Rep backend for **nanoCAD Visual Programming**, independent of
nanoCAD and the managed editor. Nothing in Graph.Core needs to load this
module for Basic-mode operation. This is a native foundation, not a verified
Windows release or complete Dynamo/Grasshopper equivalent.

## What is implemented

- C ABI (see [header](include/nvp_occt_bridge.h)): x64 process-local 64-bit
  opaque owning handles, checked status codes, thread-local diagnostic, release
  and live-object counters, ABI/OCCT version discovery.
- Exact solid box/cylinder/sphere/cone/ring torus; polygon prism; two-section
  ruled polygon or analytical circular loft; polygon or analytical circular
  sweep on an open piecewise-linear spine. Input coordinates are in mm and
  polygon/profile/spine counts are point counts. Legacy sampled curves remain
  approximations at the input even when OCCT constructs their B-Rep exactly.
- Exact union/subtract/intersect, symmetrical all-edge fillet/chamfer, valid
  closed solid checks, volume, area, centroid, centroidal inertia tensor, tight bounds,
  exact intersection volume (zero for contact/disjoint) and solid distance. Failed or
  empty-solid results are explicit errors, never a substitute bounding box.
- Native STEP AP242DIS/mm, IGES manifold-solid B-Rep and OCCT BREP import/export
  of valid solid(s) (no guaranteed arbitrary surface or assembly metadata
  transfer). BREP uses OCCT's native format and the kernel's mm convention.
- Tessellation with linear/angular deflection, caller buffer capacities and
  a returned triangle cap; outward triangle winding and flat unit normals.
  Tessellation works on a copy, not the cached exact shape. The mesh is a
  display/export approximation, not the source for exact volumes.

The registry serializes its calls, never recycles a handle in the same process,
and catches C++/OCCT exceptions at the boundary. OCCT's usual stdout messenger
is temporarily redirected to stderr during bridge calls so that exchange
diagnostics do not corrupt a JSON-RPC stream. Other printer objects are
preserved and the original stdout printers restored. The managed worker
is still the recommended boundary: a native abort, hard fault, blocking
operation or malicious exchange file cannot safely be contained by a C++ catch.
The triangle cap is applied to returned buffers and does not prevent OCCT from
allocating or spending time before meshing completes.

Handles are not cross-worker or cross-document serialization IDs. On a
worker restart, the managed client must invalidate its previous generation's
handles and recompute. The raw file APIs are for a trusted authorized caller:
the L2 grant, allowed-root validation, size and overwrite budget, temporary
file staging/atomic replacement and human approval must occur above this ABI.
Do not register the raw DLL directly as an untrusted script/MCP capability.

## Build and test on Linux x64

With a shared OCCT SDK >= 7.8 (development headers, CMake config and runtime)
installed, from repository root:

```bash
cmake -S native/nvp_occt_bridge -B artifacts/occt/build -DCMAKE_BUILD_TYPE=Release \
      -DOpenCASCADE_DIR="/path/to/occt/lib/cmake/opencascade"
cmake --build artifacts/occt/build --parallel 2
ctest --test-dir artifacts/occt/build --output-on-failure -V
cmake --install artifacts/occt/build --prefix artifacts/occt/install
```

On Debian 13 the SDK packages are
`libocct-foundation-dev`, `libocct-modeling-data-dev`,
`libocct-modeling-algorithms-dev`, `libocct-visualization-dev`,
`libocct-ocaf-dev`, and `libocct-data-exchange-dev`, plus the packages
for their link dependencies. A relocated SDK can set
`-DNVP_OCCT_INCLUDE_DIR=/path/to/include/opencascade`; the OCCT imported
targets must resolve to the matching shared runtime rather than a different
version. This flag does not disable OCCT version/architecture checks.

## Reproduce Windows x64 (not run here)

From a Visual Studio 2022 x64 developer PowerShell with CMake >= 3.20, a
compatible **shared** OCCT >= 7.8 MSVC x64 SDK, and its matching 3rd-party
runtime dependencies:

```powershell
$occt = 'C:\sdk\occt-7.8.1'
$occtConfig = Join-Path $occt 'cmake'  # directory containing OpenCASCADEConfig.cmake
$occtBin = 'C:\sdk\occt-7.8.1\win64\vc143\bin'  # adjust to actual SDK
# Add the SDK vendor-specified dependency DLL directories too.
$env:Path = "$occtBin;$env:Path"
cmake -S native/nvp_occt_bridge -B artifacts/occt/build-win-x64 `
      -G 'Visual Studio 17 2022' -A x64 `
      "-DOpenCASCADE_DIR=$occtConfig"
cmake --build artifacts/occt/build-win-x64 --config Release --parallel 2
ctest --test-dir artifacts/occt/build-win-x64 -C Release --output-on-failure -V
cmake --install artifacts/occt/build-win-x64 --config Release --prefix artifacts/occt/install-win-x64
Get-FileHash artifacts/occt/install-win-x64/bin/nvp_occt_bridge.dll -Algorithm SHA256
```

The path layout of an OCCT SDK varies by supplier; select the actual
`OpenCASCADEConfig.cmake` directory and the matching x64 Release DLLs.
The commands intentionally do not download any binary or vendor SDK.
Installation from CMake includes only this bridge, its import library where
applicable and public header. A distribution builder must explicitly gather
the matching dynamic dependencies, initialize any required OCCT resource
directories as specified by the SDK, verify DLL resolution on a clean Windows
x64 machine with **no nanoCAD**, run all three tests and record the result
before shipping a native package.

Recommended optional native-package layout (separate from the portable managed
core; do not put a random OCCT build on the global PATH):

```
nvp-geometry-occt/
  bin/win-x64/
    nvp_occt_bridge.dll
    TK*.dll                    # matching actually required OCCT shared libraries
    ...                        # matching third-party redistributable runtime dependencies
  resources/                   # version-matched OCCT resource files if needed
  include/nvp_occt_bridge.h
  licenses/
    LICENSE_LGPL_21.txt        # from the exact OCCT release
    OCCT_LGPL_EXCEPTION.txt    # from the exact OCCT release
    ...                        # third-party dependency notices/licenses
  manifest.json                # kernel ID/version, ABI 1, architecture, SHA-256 per file
  THIRD_PARTY_NOTICES.md
```

See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for redistribution
requirements. Do not statically link OCCT; do not commit SDK/runtime binaries
or third-party source to this repository.

## Actual verification, 30 December 2026

- Linux Debian 13 x86-64, GCC/G++ 14.2.0, CMake/CTest 3.31.6,
  OCCT 7.8.1 shared runtime. The matching official Debian SDK headers and CMake
  were extracted into an isolated work directory (no system installs), and
  its developer symlinks were resolved to the already-installed exact runtime.
- C consumer test: invalid dimensions, empty cut, input persistence, shape
  types, bad buffers, triangle cap, stale handle and release checks. Exact
  box minus through-cylinder: **874.336293856408 mm³** vs analytical
  **874.336293856408 mm³** (relative error **2.6e-16**).
- Exact analytic sphere/area/centroid, cylinder/cone/torus, union/intersection,
  polygon prism/frustum, circular-section frustum with offset center, straight
  and right-angle polygon sweeps, circular-section sweep, fillet/chamfer,
  validity and bounds were exercised through the C ABI. Positive-volume
  intersection, mere contact, disjoint/contained solid distance, and analytic
  shifted-box centroidal inertia were also checked.
- STEP AP242 roundtrip **874.336293856404 mm³**; native BREP and IGES roundtrips
  **874.336293856408 mm³** each. 268 triangles for the example; signed mesh
  volume **874.544536908 mm³** confirms consistent orientation (mesh volume is
  not claimed exact).
- 1000 create → boolean → measure → release cycles: exact expected volume
  and zero registered shape and mesh handles after every cycle. Linux RSS at
  cycles 100 / 500 / 1000: **26912 / 26944 / 26952 KiB** in one measured run;
  no progressive RSS growth in this scenario, not a full native-heap audit.
- Explicit native stdout/stderr capture: the successful C test's stdout had
  only the test result lines; OCCT exchange diagnostics went to stderr.
- Release Linux bridge shared-library size **193,000 bytes** in that build;
  its 27 transitive OCCT shared-library files total **69,087,760 bytes**
  uncompressed (excluding external/system libs). This is **not** a Windows
  archive-size measurement.
- CMake's CTest includes a C ABI regression, the 1000-cycle stress and,
  when Python 3 is found, standard-library ctypes Unicode-path exchange.
  All three passed in the final Linux run (18.42 s total; native spike 0.34 s,
  stress 17.65 s, Unicode STEP/BREP/IGES 0.40 s).

Not verified: Windows x64 DLL build/runtime, Windows Unicode filenames, WPF
3D view performance, CAD/BIM interoperability with installed nanoCAD,
commercial SDKs, arbitrary adversarial imports, complete scripts or native
worker recovery in the C test. Exact NURBS curve/surface public APIs,
multi-profile guided loft, arbitrary smooth spine/closed sweeps, per-edge
modification selection, shell/split, metadata-aware exchange,
IFC and commercial kernels require their own contracts and acceptance tests.
