# Optional standalone geometry kernel (v2.2–v2.7 implementation)

The original Graph.Core records and JSON v1 graphs still evaluate as before. New
`Solid.*` nodes produce immutable, backend-independent `GeometryRecipe` values.
They are not B-Rep handles and are not materialized in Graph.Core. Select an
explicit kernel in a consuming client. A legacy `Extrusion3`, loft or sweep has
already lost analytic curve identity; converting it is labelled Approximate.
For exact circular sections use the explicit circle loft/sweep recipe nodes.

- **Basic** is a managed analytic primitive mode (box, cylinder, sphere, cone,
  torus; box mesh). Unsupported solid operations and file exchange fail explicitly.
- **OCCT** is a separate x64 C ABI bridge, native handles owned by SafeHandle
  and released as soon as a recipe request completes. Graph caches contain
  pure recipe values only. Native results carry a kernel fingerprint,
  fidelity, mass properties, tight bounds, validity and centroidal inertia.
  Custom modelling tolerance overrides are rejected: ABI v1 uses native
  OCCT modelling tolerances. No claim is made that arbitrary user-defined
  tolerances are implemented.
- **Worker** is the preferred runtime for potentially expensive/untrusted
  shapes. It uses a random current-user NamedPipe on Windows and dedicated
  framed stdio pipes on Linux; native stdout is redirected away from the wire.
  Length-prefixed JSON control records plus bounded binary float/index/artifact
  buffers. One request at a time, bounded operation tree, triangle and byte
  budgets, timeout/cancellation terminate the process, RSS watchdog checks
  total worker process memory (not a precise native-heap measurement).
  The next call starts a fresh process after cancellation/crash/error. Native
  shapes never cross the worker boundary. The worker gets no caller-provided
  output paths: exchange internally uses private temporary directories; only
  bytes leave. The client must apply L2 approval and trusted-root path policy
  before creating user files. Explicit in-process adapter is for trusted
  short operations; it can only notice cancellation between native calls.
- Geometry settings support scene units mm, cm, m. OCCT inputs/STEP/BREP/IGES
  are mm; result mass/positions/inertia are returned in scene length units,
  squared/cubed/fifth power respectively. STL/OBJ use mm; GLB uses metres and
  transforms native Z-up to glTF Y-up.
- Native supported exact recipes: box/cylinder/sphere/cone/torus, binary
  union/subtract/intersection, polygon prism/loft/sweep, circle loft/sweep,
  fillet/chamfer of all edges. Polygon sweep follows piecewise-linear spine
  and local XY profile in a frame normal to its initial tangent. Legacy
  sampled sweeps are intentionally marked approximate. No AABB substitute
  for failed operations. B-Rep volume/distance comparison distinguishes
  disjoint, contact, and volumetric overlap (Clash matrix uses AABB only as
  negative prefilter). Mesh exports carry Approximate fidelity.
- Real STEP AP242, BREP and IGES solid bytes import/export; mesh STL/OBJ/GLB
  export, no live nanoCAD transport verification. Exact recipe and mesh-only
  outputs must not pass through old CAD sync as an empty/partial desired set.
- `Mesh.*` nodes provide managed mesh vertices/indices, bounded deterministic
  2D Delaunay and clipped Voronoi, edge incidence/orientation/duplicate checks,
  algebraic volume for watertight meshes, boundary-preserving Laplacian
  smoothing and grid-cluster decimation. These are numerical, tessellated
  operations; topology validation does not prove absence of self-intersection.
  Decimation can change topology, and users must retest. Delaunay/Voronoi
  use double predicates; numerically degenerate cases are rejected.
- Native Shell, arbitrary B-Rep surface thickening, Split/DraftAngle, guided
  loft and arbitrary exact curved spine sweep, edge/face topology selection,
  native general curves/surfaces, commercial C3D, and actual Windows/nanoCAD
  SDK/host validation are not implemented by this kernel slice. None is
  silently replaced by a bounding box.

## Build/run portable tests
```sh
dotnet build tests/Graph.Geometry.Tests/Graph.Geometry.Tests.csproj -c Release
dotnet tests/Graph.Geometry.Tests/bin/Release/net6.0/Graph.Geometry.Tests.dll
# Build native/nvp_occt_bridge according to its README and provide exact paths:
dotnet tests/Graph.Geometry.Tests/bin/Release/net6.0/Graph.Geometry.Tests.dll \
  /path/to/libnvp_occt_bridge.so \
  src/Graph.Geometry.Worker/bin/Release/net6.0/Graph.Geometry.Worker.dll
```
The no-argument suite runs the managed tests only and reports the native tests
not requested; it does not imply native acceptance. On Windows pass the
matching x64 DLL instead of .so (with its OCCT dependencies). The worker must
be distributed with its own runtimeconfig/deps files. No native binary is
required for Graph.Core/Basic builds.
