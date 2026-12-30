#ifndef NVP_OCCT_BRIDGE_H
#define NVP_OCCT_BRIDGE_H
#include <stdint.h>

#if defined(_WIN32)
# if defined(NVP_OCCT_BUILD)
#  define NVP_API __declspec(dllexport)
# else
#  define NVP_API __declspec(dllimport)
# endif
# define NVP_CALL __cdecl
#else
# define NVP_API __attribute__((visibility("default")))
# define NVP_CALL
#endif
#ifdef __cplusplus
extern "C" {
#endif

/* ABI v1, process-local monotonically allocated IDs. Zero is never valid.
   A handle owns a native result and is released exactly once via nvp_release.
   IDs are not serialized geometry; after worker restart all handles are invalid.
   One operation at a time (OCCT exchange routines have global configuration).
   Caller-owned pointers must be valid for the stated length; no ownership of
   caller buffers is transferred through the interface. */
typedef uint64_t nvp_handle;
typedef int32_t nvp_status;
enum {
    NVP_OK = 0,
    NVP_INVALID_ARGUMENT = 1,
    NVP_INVALID_HANDLE = 2,
    NVP_GEOMETRY_ERROR = 3,
    NVP_BUFFER_TOO_SMALL = 4,
    NVP_LIMIT_EXCEEDED = 5,
    NVP_IO_ERROR = 6,
    NVP_INTERNAL_ERROR = 7
};

NVP_API uint32_t NVP_CALL nvp_abi_version(void);
NVP_API const char* NVP_CALL nvp_occt_version(void);
/* Thread-local UTF-8 diagnostic, valid until the next status-returning call
   on the same thread. Copy immediately. Error details are not an API contract. */
NVP_API const char* NVP_CALL nvp_last_error(void);

/* Finite coordinates and strictly positive dimensions. Units are millimetres
   at this spike boundary; STEP exchange is explicitly configured in mm.
   Cylinder extends along +Z from (x,y,z). All outputs are exact B-Rep solids. */
NVP_API nvp_status NVP_CALL nvp_make_box(double x, double y, double z,
    double width, double depth, double height, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_make_cylinder(double x, double y, double z,
    double radius, double height, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_make_sphere(double x, double y, double z,
    double radius, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_make_cone(double x, double y, double z,
    double radius1, double radius2, double height, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_make_torus(double x, double y, double z,
    double major_radius, double minor_radius, nvp_handle* out_shape);
/* Interleaved XY polygon points in mm, no holes; count is points not doubles.
   Optional repeated closing vertex, at most 4096 points. Clockwise sections
   normalized to CCW. Loft constructs a solid ruled between two valid profiles. */
NVP_API nvp_status NVP_CALL nvp_make_polygon_prism(const double* xy, uint32_t count,
    double z, double height, nvp_handle* out_shape);
/* Analytical circular sections, not tessellated polygon rings. */
NVP_API nvp_status NVP_CALL nvp_make_circle_loft(double x_a, double y_a, double z_a, double radius_a,
    double x_b, double y_b, double z_b, double radius_b, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_make_loft(const double* xy_a, uint32_t count_a, double z_a,
    const double* xy_b, uint32_t count_b, double z_b, nvp_handle* out_shape);
/* Sweep over an open, piecewise-linear path in XYZ. The XY section contains
   local offsets placed in a deterministic perpendicular frame at the first
   path point. This is exact for the supplied polygon/polyline, not for curves
   sampled by a legacy caller. Sharp corners use OCCT RightCorner transitions. */
NVP_API nvp_status NVP_CALL nvp_make_sweep(const double* profile_xy, uint32_t profile_count,
    const double* path_xyz, uint32_t path_count, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_make_circle_sweep(double local_x, double local_y,
    double radius, const double* path_xyz, uint32_t path_count, nvp_handle* out_shape);
/* Modification of every unique edge. Unsupported radius/topology fails
   explicitly rather than returning the source body as if modified. */
NVP_API nvp_status NVP_CALL nvp_fillet_all(nvp_handle shape, double radius, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_chamfer_all(nvp_handle shape, double distance, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_boolean_subtract(nvp_handle left, nvp_handle right,
    nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_boolean_union(nvp_handle left, nvp_handle right,
    nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_boolean_intersect(nvp_handle left, nvp_handle right,
    nvp_handle* out_shape);
/* Non-empty, valid, closed solid(s) only. An empty cut/intersection is reported explicitly
   as NVP_GEOMETRY_ERROR; a failed operation never produces an AABB substitute. */
/* Intersection measurement differs from constructing an intersection body:
   successful disjoint/contact-only cases return 0 volume, not an error. */
NVP_API nvp_status NVP_CALL nvp_intersection_volume(nvp_handle left,nvp_handle right,
    double* out_mm3);
NVP_API nvp_status NVP_CALL nvp_solid_distance(nvp_handle left,nvp_handle right,
    double* out_mm);
/* Centroidal inertia tensor, implicit unit density (units mm^5).
   Off-diagonal entries use the OCCT matrix sign convention. */
NVP_API nvp_status NVP_CALL nvp_solid_inertia(nvp_handle shape,
    double* out_ixx,double* out_iyy,double* out_izz,
    double* out_ixy,double* out_ixz,double* out_iyz);
NVP_API nvp_status NVP_CALL nvp_solid_volume(nvp_handle shape, double* out_mm3);
NVP_API nvp_status NVP_CALL nvp_solid_properties(nvp_handle shape,
    double* out_mm3, double* out_area_mm2,
    double* out_centroid_x, double* out_centroid_y, double* out_centroid_z);

NVP_API nvp_status NVP_CALL nvp_tight_bounds(nvp_handle shape,
    double* out_minx, double* out_miny, double* out_minz,
    double* out_maxx, double* out_maxy, double* out_maxz);
NVP_API nvp_status NVP_CALL nvp_check_validity(nvp_handle shape, int32_t* out_valid);

/* Trusted caller only: file access authorization (L2, allowed roots, consent,
   overwrite decisions, and any import byte budget) belongs to the future
   managed/worker layer, not this geometry ABI. UTF-8 path, no CAD host needed.
   Export uses STEP AP242DIS and mm. */
NVP_API nvp_status NVP_CALL nvp_export_step(nvp_handle shape, const char* utf8_path);
NVP_API nvp_status NVP_CALL nvp_import_step(const char* utf8_path, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_export_brep(nvp_handle shape, const char* utf8_path);
NVP_API nvp_status NVP_CALL nvp_import_brep(const char* utf8_path, nvp_handle* out_shape);
NVP_API nvp_status NVP_CALL nvp_export_iges(nvp_handle shape, const char* utf8_path);
NVP_API nvp_status NVP_CALL nvp_import_iges(const char* utf8_path, nvp_handle* out_shape);

/* Triangle soup with outward-oriented float positions, flat normals, and
   uint32 indices. Coordinates remain millimetres. angular_deflection in rad.
   A cap on returned triangles is not an execution-time/native-memory sandbox.
   Call mesh_counts then copy into caller-owned buffers. */
NVP_API nvp_status NVP_CALL nvp_tessellate(nvp_handle shape,
    double linear_deflection, double angular_deflection, uint32_t max_triangles,
    nvp_handle* out_mesh);
NVP_API nvp_status NVP_CALL nvp_mesh_counts(nvp_handle mesh,
    uint32_t* out_vertices, uint32_t* out_indices);
/* capacities are element counts, not bytes (3 floats per vertex). */
NVP_API nvp_status NVP_CALL nvp_mesh_copy(nvp_handle mesh,
    float* positions, uint32_t position_capacity,
    float* normals, uint32_t normal_capacity,
    uint32_t* indices, uint32_t index_capacity);

NVP_API nvp_status NVP_CALL nvp_release(nvp_handle handle);
NVP_API nvp_status NVP_CALL nvp_live_counts(uint32_t* out_shapes, uint32_t* out_meshes);

#ifdef __cplusplus
}
#endif
#endif
