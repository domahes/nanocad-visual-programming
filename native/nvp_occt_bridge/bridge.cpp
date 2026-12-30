#include "nvp_occt_bridge.h"

#include <BRepAlgoAPI_Cut.hxx>
#include <BRepAlgoAPI_Common.hxx>
#include <BRepAlgoAPI_Fuse.hxx>
#include <BRepBuilderAPI_Copy.hxx>
#include <BRepBuilderAPI_MakeFace.hxx>
#include <BRepBuilderAPI_MakeEdge.hxx>
#include <BRepBuilderAPI_MakeWire.hxx>
#include <BRepBuilderAPI_MakePolygon.hxx>
#include <BRepBndLib.hxx>
#include <Bnd_Box.hxx>
#include <BRepFilletAPI_MakeFillet.hxx>
#include <BRepFilletAPI_MakeChamfer.hxx>
#include <BRepOffsetAPI_ThruSections.hxx>
#include <BRepOffsetAPI_MakePipeShell.hxx>
#include <BRepCheck_Analyzer.hxx>
#include <BRepGProp.hxx>
#include <BRepExtrema_DistShapeShape.hxx>
#include <BRepMesh_IncrementalMesh.hxx>
#include <BRepPrimAPI_MakeBox.hxx>
#include <BRepPrimAPI_MakeCylinder.hxx>
#include <BRepPrimAPI_MakeSphere.hxx>
#include <BRepPrimAPI_MakeCone.hxx>
#include <BRepPrimAPI_MakeTorus.hxx>
#include <BRepPrimAPI_MakePrism.hxx>
#include <BRep_Tool.hxx>
#include <BRep_Builder.hxx>
#include <BRepTools.hxx>
#include <IGESControl_Controller.hxx>
#include <IGESControl_Writer.hxx>
#include <IGESControl_Reader.hxx>
#include <GProp_GProps.hxx>
#include <Interface_Static.hxx>
#include <Message.hxx>
#include <Message_Messenger.hxx>
#include <Message_PrinterOStream.hxx>
#include <Poly_Triangulation.hxx>
#include <STEPControl_Controller.hxx>
#include <STEPControl_Reader.hxx>
#include <STEPControl_Writer.hxx>
#include <Standard_Failure.hxx>
#include <Standard_Version.hxx>
#include <TopExp_Explorer.hxx>
#include <TopExp.hxx>
#include <TopTools_IndexedMapOfShape.hxx>
#include <Precision.hxx>
#include <TopLoc_Location.hxx>
#include <TopoDS.hxx>
#include <TopoDS_Face.hxx>
#include <TopoDS_Wire.hxx>
#include <TopoDS_Iterator.hxx>
#include <TopTools_ListOfShape.hxx>
#include <TopoDS_Shape.hxx>
#include <gp_Ax2.hxx>
#include <gp_Circ.hxx>
#include <gp_Dir.hxx>
#include <gp_Pnt.hxx>
#include <gp_Vec.hxx>

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <limits>
#include <mutex>
#include <new>
#include <stdexcept>
#include <unordered_map>
#include <utility>
#include <vector>

namespace {
constexpr uint32_t kMaxShapes = 10000;
constexpr uint32_t kMaxMeshes = 1024;
constexpr uint32_t kMaxTriangles = 1000000;
constexpr uint32_t kMaxProfilePoints = 4096;
constexpr double kPi = 3.14159265358979323846;
struct Mesh {
    std::vector<float> positions, normals;
    std::vector<uint32_t> indices;
};
std::mutex gate;
std::unordered_map<nvp_handle, TopoDS_Shape> shapes;
std::unordered_map<nvp_handle, Mesh> meshes;
nvp_handle nextHandle = 1; // never recycled; a stale owner cannot release a newer object
thread_local char lastError[1024] = {};

struct Error {
    nvp_status code;
    const char* message;
};
[[noreturn]] void fail(nvp_status code, const char* message) {
    throw Error{code, message};
}
nvp_status report(nvp_status code, const char* message) noexcept {
    std::snprintf(lastError, sizeof(lastError), "%s", message ? message : "Unknown error");
    return code;
}
// OCCT's default messenger uses stdout. That would corrupt a JSON-RPC MCP
// transport if the bridge was loaded in-process. Redirect default stdout
// printers to stderr only for serialized bridge operations, retaining other
// printers and restoring the original handles. The worker remains preferred
// if another component also uses OCCT's process-wide state.
class ScopedDiagnostics {
public:
    ScopedDiagnostics() : messenger(Message::DefaultMessenger()) {
        auto& printers=messenger->ChangePrinters();
        for (Standard_Integer i=1;i<=printers.Length();++i) {
            auto stream=Handle(Message_PrinterOStream)::DownCast(printers.Value(i));
            if (stream.IsNull() || &stream->GetStream()!=&std::cout) continue;
            Handle(Message_PrinterOStream) replacement =
                new Message_PrinterOStream("cerr",Standard_False,stream->GetTraceLevel());
            replacement->SetToColorize(Standard_False);
            changes.push_back({i,printers.Value(i),replacement});
        }
        for (auto& change:changes) printers.ChangeValue(change.index)=change.replacement;
    }
    ~ScopedDiagnostics() noexcept {
        try {
            auto& printers=messenger->ChangePrinters();
            for (const auto& change:changes) {
                // OCCT internals may alter printer sets; restore only our entries.
                for (Standard_Integer i=1;i<=printers.Length();++i)
                    if (printers.Value(i)==change.replacement) {
                        printers.ChangeValue(i)=change.original;
                        break;
                    }
            }
        } catch (...) {
            // A diagnostics failure must not escape the C ABI.
        }
    }
    ScopedDiagnostics(const ScopedDiagnostics&)=delete;
    ScopedDiagnostics& operator=(const ScopedDiagnostics&)=delete;
private:
    struct Change {
        Standard_Integer index;
        Handle(Message_Printer) original;
        Handle(Message_Printer) replacement;
    };
    Handle(Message_Messenger) messenger;
    std::vector<Change> changes;
};
template<class Fn> nvp_status guarded(Fn&& fn) noexcept {
    lastError[0] = '\0';
    try {
        std::lock_guard<std::mutex> lock(gate);
        ScopedDiagnostics diagnostics;
        fn();
        return NVP_OK;
    } catch (const Error& error) {
        return report(error.code, error.message);
    } catch (const Standard_Failure& error) {
        return report(NVP_GEOMETRY_ERROR, error.GetMessageString());
    } catch (const std::bad_alloc&) {
        return report(NVP_LIMIT_EXCEEDED, "Native allocation failed");
    } catch (const std::exception&) {
        // Do not expose arbitrary std::exception strings (including file paths).
        return report(NVP_INTERNAL_ERROR, "Unexpected native exception");
    } catch (...) {
        return report(NVP_INTERNAL_ERROR, "Unknown native exception");
    }
}
void require(bool condition, const char* message) {
    if (!condition) fail(NVP_INVALID_ARGUMENT, message);
}
template<class T> void prepareOutput(T* value) {
    require(value != nullptr, "Missing output pointer");
    *value = T{};
}
bool isFinite(double val) { return std::isfinite(val); }
bool positive(double val) { return isFinite(val) && val > 0; }
void requirePoint(double x, double y, double z) {
    require(isFinite(x) && isFinite(y) && isFinite(z), "Coordinates must be finite");
}
nvp_handle allocateHandle() {
    if (nextHandle == std::numeric_limits<nvp_handle>::max())
        fail(NVP_LIMIT_EXCEEDED, "Handle IDs exhausted");
    return nextHandle++;
}
const TopoDS_Shape& getShape(nvp_handle id) {
    const auto item = shapes.find(id);
    if (item == shapes.end()) fail(NVP_INVALID_HANDLE, "Unknown shape handle");
    return item->second;
}
const Mesh& getMesh(nvp_handle id) {
    const auto item = meshes.find(id);
    if (item == meshes.end()) fail(NVP_INVALID_HANDLE, "Unknown mesh handle");
    return item->second;
}
bool onlySolids(const TopoDS_Shape& shape) {
    if (shape.IsNull()) return false;
    if (shape.ShapeType() == TopAbs_SOLID) return true;
    if (shape.ShapeType() != TopAbs_COMPOUND && shape.ShapeType() != TopAbs_COMPSOLID)
        return false;
    bool found = false;
    for (TopoDS_Iterator part(shape); part.More(); part.Next()) {
        if (!onlySolids(part.Value())) return false;
        found = true;
    }
    return found;
}
GProp_GProps validVolumeProperties(const TopoDS_Shape& shape) {
    if (!onlySolids(shape) || !BRepCheck_Analyzer(shape).IsValid())
        fail(NVP_GEOMETRY_ERROR, "Result is not a non-empty valid solid");
    GProp_GProps props;
    BRepGProp::VolumeProperties(shape, props, Standard_True);
    const double volume = props.Mass();
    if (!positive(volume)) fail(NVP_GEOMETRY_ERROR, "Solid is empty, open or reversed");
    return props;
}
double validVolume(const TopoDS_Shape& shape) {
    return validVolumeProperties(shape).Mass();
}
nvp_handle storeShape(const TopoDS_Shape& shape) {
    if (shapes.size() >= kMaxShapes) fail(NVP_LIMIT_EXCEEDED, "Too many live solids");
    (void)validVolume(shape);
    const auto id = allocateHandle();
    shapes.emplace(id, shape);
    return id;
}
nvp_handle storeMesh(Mesh&& mesh) {
    if (meshes.size() >= kMaxMeshes) fail(NVP_LIMIT_EXCEEDED, "Too many live meshes");
    const auto id = allocateHandle();
    meshes.emplace(id, std::move(mesh));
    return id;
}
template<class Operation> nvp_status booleanBody(nvp_handle left, nvp_handle right,
    nvp_handle* out_shape) noexcept {
    return guarded([&] {
        prepareOutput(out_shape);
        TopTools_ListOfShape args, tools;
        args.Append(getShape(left));
        tools.Append(getShape(right));
        Operation op;
        op.SetArguments(args);
        op.SetTools(tools);
        op.SetNonDestructive(Standard_True);
        op.Build();
        if (!op.IsDone() || op.HasErrors())
            fail(NVP_GEOMETRY_ERROR, "Exact B-Rep boolean failed");
        *out_shape = storeShape(op.Shape());
    });
}
// Reject invalid or self-intersecting sections before attempting a solid.
template<class PointAt> TopoDS_Wire polygonWire(const double* xy, uint32_t count, PointAt pointAt) {
    require(xy != nullptr && count >= 3 && count <= kMaxProfilePoints, "Invalid polygon point count");
    for (uint32_t i = 0; i < count; ++i)
        require(isFinite(xy[2*i]) && isFinite(xy[2*i+1]), "Polygon coordinates must be finite");
    if (pointAt(0).Distance(pointAt(count - 1)) <= Precision::Confusion()) --count;
    require(count >= 3, "Polygon has fewer than three unique points");
    // Translated shoelace avoids catastrophic cancellation for offset profiles.
    long double area2 = 0;
    const long double ox = xy[0], oy = xy[1];
    for (uint32_t i = 0; i < count; ++i) {
        const auto j = (i + 1) % count;
        require(pointAt(i).Distance(pointAt(j)) > Precision::Confusion(), "Polygon contains duplicates");
        area2 += (static_cast<long double>(xy[2*i])-ox)*(static_cast<long double>(xy[2*j+1])-oy)
                -(static_cast<long double>(xy[2*j])-ox)*(static_cast<long double>(xy[2*i+1])-oy);
    }
    require(std::isfinite(area2) && std::abs(area2) > 1e-12, "Polygon has no finite area");
    BRepBuilderAPI_MakePolygon maker;
    for (uint32_t i = 0; i < count; ++i)
        maker.Add(pointAt(area2 > 0 ? i : (count-i)%count));
    maker.Close();
    if (!maker.IsDone()) fail(NVP_GEOMETRY_ERROR, "Cannot construct closed polygon wire");
    auto wire = maker.Wire();
    BRepBuilderAPI_MakeFace face(wire, Standard_True);
    if (!face.IsDone() || !BRepCheck_Analyzer(face.Face()).IsValid())
        fail(NVP_GEOMETRY_ERROR, "Polygon is not a valid planar face");
    return wire;
}
TopoDS_Wire sectionWire(const double* xy, uint32_t count, double z) {
    require(isFinite(z), "Section elevation must be finite");
    return polygonWire(xy, count, [&](uint32_t i) { return gp_Pnt(xy[2*i], xy[2*i+1], z); });
}
TopoDS_Wire circleWire(double x,double y,double z,double radius) {
    requirePoint(x,y,z);
    require(positive(radius), "Circle radius must be positive and finite");
    BRepBuilderAPI_MakeEdge edge(gp_Circ(gp_Ax2(gp_Pnt(x,y,z),gp_Dir(0,0,1)),radius));
    if (!edge.IsDone()) fail(NVP_GEOMETRY_ERROR, "Cannot construct circle");
    BRepBuilderAPI_MakeWire wire(edge.Edge());
    if (!wire.IsDone()) fail(NVP_GEOMETRY_ERROR, "Cannot construct circular section");
    return wire.Wire();
}
template<class MakeSection>
nvp_handle sweepBody(const double* path_xyz,uint32_t path_count,MakeSection makeSection) {
    require(path_xyz && path_count >= 2 && path_count <= kMaxProfilePoints, "Invalid sweep path");
    auto pathPoint = [&](uint32_t i) {
        requirePoint(path_xyz[3*i], path_xyz[3*i+1], path_xyz[3*i+2]);
        return gp_Pnt(path_xyz[3*i], path_xyz[3*i+1], path_xyz[3*i+2]);
    };
    const auto start = pathPoint(0);
    require(start.Distance(pathPoint(path_count-1)) > Precision::Confusion(), "Closed sweep paths not supported");
    BRepBuilderAPI_MakePolygon spine;
    spine.Add(start);
    for (uint32_t i=1; i<path_count; ++i) {
        auto point = pathPoint(i);
        require(point.Distance(pathPoint(i-1)) > Precision::Confusion(), "Sweep contains duplicate path points");
        spine.Add(point);
    }
    if (!spine.IsDone()) fail(NVP_GEOMETRY_ERROR, "Invalid sweep spine");
    const gp_Dir tangent(gp_Vec(start,pathPoint(1)));
    const gp_Vec reference(std::abs(tangent.X()) < .9 ? gp_Dir(1,0,0) : gp_Dir(0,1,0));
    const gp_Vec normal(tangent);
    auto u = reference - normal * reference.Dot(normal);
    u.Normalize();
    const auto v = normal.Crossed(u);
    auto section=makeSection(start,tangent,u,v);
    BRepOffsetAPI_MakePipeShell op(spine.Wire());
    op.SetMode(Standard_False);
    op.SetTransitionMode(BRepBuilderAPI_RightCorner);
    // Associate the section with the first spine vertex, not nearest-axis guessing.
    op.Add(section,spine.FirstVertex(),Standard_False,Standard_False);
    op.Build();
    if (!op.IsDone() || !op.MakeSolid()) fail(NVP_GEOMETRY_ERROR, "Sweep failed to produce a solid");
    return storeShape(op.Shape());
}
nvp_handle loftBody(TopoDS_Wire first,TopoDS_Wire second) {
    BRepOffsetAPI_ThruSections op(Standard_True,Standard_True,1e-6);
    op.CheckCompatibility(Standard_True);
    op.AddWire(first);
    op.AddWire(second);
    op.Build();
    if (!op.IsDone()) fail(NVP_GEOMETRY_ERROR, "Ruled loft failed");
    return storeShape(op.Shape());
}
template<class Operation> nvp_status finishAll(nvp_handle id, double distance, nvp_handle* out_shape) noexcept {
    return guarded([&] {
        prepareOutput(out_shape);
        require(positive(distance), "Edge modification distance must be positive and finite");
        BRepBuilderAPI_Copy copy(getShape(id), Standard_True, Standard_False);
        auto body = copy.Shape();
        TopTools_IndexedMapOfShape edges;
        TopExp::MapShapes(body, TopAbs_EDGE, edges);
        if (edges.IsEmpty()) fail(NVP_GEOMETRY_ERROR, "No edges to modify");
        Operation op(body);
        for (Standard_Integer i = 1; i <= edges.Extent(); ++i)
            op.Add(distance, TopoDS::Edge(edges(i)));
        op.Build();
        if (!op.IsDone()) fail(NVP_GEOMETRY_ERROR, "Exact edge modification failed");
        *out_shape = storeShape(op.Shape());
    });
}
std::filesystem::path checkedPath(const char* p) {
    require(p != nullptr && p[0] != '\0', "Missing UTF-8 STEP path");
    return std::filesystem::u8path(p);
}
void configureStep(bool writing) {
    STEPControl_Controller::Init();
    if (!Interface_Static::SetCVal("xstep.cascade.unit", "MM"))
        fail(NVP_INTERNAL_ERROR, "Could not configure STEP input units");
    if (writing && (!Interface_Static::SetCVal("write.step.unit", "MM")
        || !Interface_Static::SetCVal("write.step.schema", "AP242DIS")))
        fail(NVP_INTERNAL_ERROR, "Could not configure STEP AP242/mm");
}
float checkedFloat(double value) {
    if (!isFinite(value) || std::abs(value) > std::numeric_limits<float>::max())
        fail(NVP_GEOMETRY_ERROR, "Mesh coordinate cannot be represented");
    return static_cast<float>(value);
}
void appendTriangle(Mesh& mesh, const gp_Pnt& p, const gp_Pnt& q, const gp_Pnt& r,
                    uint32_t maxTriangles) {
    const gp_Vec a(p, q), b(p, r);
    gp_Vec normal = a.Crossed(b);
    const double norm = normal.Magnitude();
    if (!isFinite(norm)) fail(NVP_GEOMETRY_ERROR, "Invalid mesh normal");
    if (norm <= std::numeric_limits<double>::min()) return; // degenerate seam face
    if (mesh.indices.size() / 3 >= maxTriangles)
        fail(NVP_LIMIT_EXCEEDED, "Triangle budget exceeded");
    normal /= norm;
    for (const auto& point : {p, q, r}) {
        mesh.indices.push_back(static_cast<uint32_t>(mesh.positions.size() / 3));
        mesh.positions.insert(mesh.positions.end(),
            {checkedFloat(point.X()), checkedFloat(point.Y()), checkedFloat(point.Z())});
        mesh.normals.insert(mesh.normals.end(),
            {checkedFloat(normal.X()), checkedFloat(normal.Y()), checkedFloat(normal.Z())});
    }
}
} // namespace

extern "C" {
uint32_t NVP_CALL nvp_abi_version(void) { return 1; }
const char* NVP_CALL nvp_occt_version(void) { return OCC_VERSION_COMPLETE; }
const char* NVP_CALL nvp_last_error(void) { return lastError; }

nvp_status NVP_CALL nvp_make_box(double x, double y, double z,
    double width, double depth, double height, nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        requirePoint(x, y, z);
        require(positive(width) && positive(depth) && positive(height), "Box dimensions must be positive and finite");
        BRepPrimAPI_MakeBox op(gp_Pnt(x, y, z), width, depth, height);
        op.Build();
        if (!op.IsDone()) fail(NVP_GEOMETRY_ERROR, "Box construction failed");
        *out_shape = storeShape(op.Shape());
    });
}
nvp_status NVP_CALL nvp_make_cylinder(double x, double y, double z,
    double radius, double height, nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        requirePoint(x, y, z);
        require(positive(radius) && positive(height), "Cylinder radius/height must be positive and finite");
        BRepPrimAPI_MakeCylinder op(gp_Ax2(gp_Pnt(x, y, z), gp_Dir(0, 0, 1)), radius, height);
        op.Build();
        if (!op.IsDone()) fail(NVP_GEOMETRY_ERROR, "Cylinder construction failed");
        *out_shape = storeShape(op.Shape());
    });
}
nvp_status NVP_CALL nvp_make_sphere(double x, double y, double z,
    double radius, nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        requirePoint(x, y, z);
        require(positive(radius), "Sphere radius must be positive and finite");
        BRepPrimAPI_MakeSphere op(gp_Pnt(x, y, z), radius);
        op.Build();
        if (!op.IsDone()) fail(NVP_GEOMETRY_ERROR, "Sphere construction failed");
        *out_shape = storeShape(op.Shape());
    });
}
nvp_status NVP_CALL nvp_make_cone(double x, double y, double z, double radius1,
    double radius2, double height, nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        requirePoint(x, y, z);
        require(isFinite(radius1) && radius1 >= 0 && isFinite(radius2) && radius2 >= 0
            && (radius1 > 0 || radius2 > 0) && positive(height), "Invalid cone dimensions");
        if (radius1 == radius2) {
            BRepPrimAPI_MakeCylinder op(gp_Ax2(gp_Pnt(x,y,z), gp_Dir(0,0,1)), radius1, height);
            op.Build();
            if (!op.IsDone()) fail(NVP_GEOMETRY_ERROR, "Equal-radius cone construction failed");
            *out_shape = storeShape(op.Shape());
        } else {
            BRepPrimAPI_MakeCone op(gp_Ax2(gp_Pnt(x,y,z), gp_Dir(0,0,1)), radius1, radius2, height);
            op.Build();
            if (!op.IsDone()) fail(NVP_GEOMETRY_ERROR, "Cone construction failed");
            *out_shape = storeShape(op.Shape());
        }
    });
}
nvp_status NVP_CALL nvp_make_torus(double x, double y, double z, double major_radius,
    double minor_radius, nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        requirePoint(x, y, z);
        require(positive(major_radius) && positive(minor_radius) && major_radius > minor_radius,
            "Only ring tori with major radius greater than minor radius are supported");
        BRepPrimAPI_MakeTorus op(gp_Ax2(gp_Pnt(x,y,z), gp_Dir(0,0,1)), major_radius, minor_radius);
        op.Build();
        if (!op.IsDone()) fail(NVP_GEOMETRY_ERROR, "Torus construction failed");
        *out_shape = storeShape(op.Shape());
    });
}
nvp_status NVP_CALL nvp_make_polygon_prism(const double* xy, uint32_t count, double z,
    double height, nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        require(positive(height), "Prism height must be positive and finite");
        BRepBuilderAPI_MakeFace face(sectionWire(xy,count,z), Standard_True);
        if (!face.IsDone()) fail(NVP_GEOMETRY_ERROR, "Prism section is invalid");
        BRepPrimAPI_MakePrism op(face.Face(), gp_Vec(0,0,height), Standard_True);
        op.Build();
        if (!op.IsDone()) fail(NVP_GEOMETRY_ERROR, "Prism construction failed");
        *out_shape = storeShape(op.Shape());
    });
}
nvp_status NVP_CALL nvp_make_circle_loft(double x_a,double y_a,double z_a,double radius_a,
    double x_b,double y_b,double z_b,double radius_b,nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        require(isFinite(z_a) && isFinite(z_b) && std::abs(z_a-z_b)>Precision::Confusion(),
            "Loft sections require distinct finite elevations");
        auto first=circleWire(x_a,y_a,z_a,radius_a), second=circleWire(x_b,y_b,z_b,radius_b);
        if (z_a>z_b) std::swap(first,second);
        *out_shape=loftBody(first,second);
    });
}
nvp_status NVP_CALL nvp_make_loft(const double* xy_a, uint32_t count_a, double z_a,
    const double* xy_b, uint32_t count_b, double z_b, nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        require(isFinite(z_a) && isFinite(z_b) && std::abs(z_a-z_b)>Precision::Confusion(),
            "Loft sections require distinct finite elevations");
        auto first = sectionWire(xy_a,count_a,z_a), second = sectionWire(xy_b,count_b,z_b);
        if (z_a > z_b) std::swap(first, second);
        *out_shape=loftBody(first,second);
    });
}
nvp_status NVP_CALL nvp_make_sweep(const double* profile_xy, uint32_t profile_count,
    const double* path_xyz, uint32_t path_count, nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        *out_shape=sweepBody(path_xyz,path_count,[&](const gp_Pnt& start,const gp_Dir&,
            const gp_Vec& u,const gp_Vec& v) {
            return polygonWire(profile_xy,profile_count,[&](uint32_t i) {
                return start.Translated(u*profile_xy[2*i] + v*profile_xy[2*i+1]);
            });
        });
    });
}
nvp_status NVP_CALL nvp_make_circle_sweep(double local_x,double local_y,double radius,
    const double* path_xyz,uint32_t path_count,nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        require(isFinite(local_x) && isFinite(local_y) && positive(radius), "Invalid circular sweep section");
        *out_shape=sweepBody(path_xyz,path_count,[&](const gp_Pnt& start,const gp_Dir& tangent,
            const gp_Vec& u,const gp_Vec& v) {
            const auto center=start.Translated(u*local_x+v*local_y);
            BRepBuilderAPI_MakeEdge edge(gp_Circ(gp_Ax2(center,tangent,gp_Dir(u)),radius));
            if (!edge.IsDone()) fail(NVP_GEOMETRY_ERROR,"Cannot construct circular section");
            BRepBuilderAPI_MakeWire wire(edge.Edge());
            if (!wire.IsDone()) fail(NVP_GEOMETRY_ERROR,"Cannot construct circular wire");
            return wire.Wire();
        });
    });
}
nvp_status NVP_CALL nvp_fillet_all(nvp_handle shape, double radius, nvp_handle* out_shape) {
    return finishAll<BRepFilletAPI_MakeFillet>(shape,radius,out_shape);
}
nvp_status NVP_CALL nvp_chamfer_all(nvp_handle shape, double distance, nvp_handle* out_shape) {
    return finishAll<BRepFilletAPI_MakeChamfer>(shape,distance,out_shape);
}
nvp_status NVP_CALL nvp_boolean_subtract(nvp_handle left, nvp_handle right, nvp_handle* out_shape) {
    return booleanBody<BRepAlgoAPI_Cut>(left, right, out_shape);
}
nvp_status NVP_CALL nvp_boolean_union(nvp_handle left, nvp_handle right, nvp_handle* out_shape) {
    return booleanBody<BRepAlgoAPI_Fuse>(left, right, out_shape);
}
nvp_status NVP_CALL nvp_boolean_intersect(nvp_handle left, nvp_handle right, nvp_handle* out_shape) {
    return booleanBody<BRepAlgoAPI_Common>(left, right, out_shape);
}
nvp_status NVP_CALL nvp_intersection_volume(nvp_handle left,nvp_handle right,double* out_mm3) {
    return guarded([&] {
        prepareOutput(out_mm3);
        TopTools_ListOfShape args,tools;
        args.Append(getShape(left)); tools.Append(getShape(right));
        BRepAlgoAPI_Common op;
        op.SetArguments(args); op.SetTools(tools);
        op.SetNonDestructive(Standard_True);
        op.Build();
        if (!op.IsDone() || op.HasErrors()) fail(NVP_GEOMETRY_ERROR,"Exact intersection measurement failed");
        // Contact surfaces/edges and disjoint shapes have no 3D volume. A
        // genuine native failure above is distinct from a successful zero.
        if (op.Shape().IsNull()) return;
        TopTools_IndexedMapOfShape solids;
        TopExp::MapShapes(op.Shape(),TopAbs_SOLID,solids);
        double volume=0;
        for (Standard_Integer i=1;i<=solids.Extent();++i) volume+=validVolume(solids(i));
        if (!isFinite(volume)) fail(NVP_GEOMETRY_ERROR,"Intersection volume is invalid");
        *out_mm3=volume;
    });
}
nvp_status NVP_CALL nvp_solid_distance(nvp_handle left,nvp_handle right,double* out_mm) {
    return guarded([&] {
        prepareOutput(out_mm);
        BRepExtrema_DistShapeShape distance(getShape(left),getShape(right));
        if (!distance.IsDone() || !isFinite(distance.Value()) || distance.Value()<0)
            fail(NVP_GEOMETRY_ERROR,"Distance calculation failed");
        *out_mm=distance.InnerSolution() ? 0 : distance.Value();
    });
}
nvp_status NVP_CALL nvp_solid_inertia(nvp_handle shape,double* out_ixx,double* out_iyy,double* out_izz,
    double* out_ixy,double* out_ixz,double* out_iyz) {
    return guarded([&] {
        prepareOutput(out_ixx); prepareOutput(out_iyy); prepareOutput(out_izz);
        prepareOutput(out_ixy); prepareOutput(out_ixz); prepareOutput(out_iyz);
        const auto matrix=validVolumeProperties(getShape(shape)).MatrixOfInertia();
        const double values[]={matrix.Value(1,1),matrix.Value(2,2),matrix.Value(3,3),
            matrix.Value(1,2),matrix.Value(1,3),matrix.Value(2,3)};
        for (double v:values) if (!isFinite(v)) fail(NVP_GEOMETRY_ERROR,"Inertia tensor is invalid");
        *out_ixx=values[0]; *out_iyy=values[1]; *out_izz=values[2];
        *out_ixy=values[3]; *out_ixz=values[4]; *out_iyz=values[5];
    });
}
nvp_status NVP_CALL nvp_solid_volume(nvp_handle shape, double* out_mm3) {
    return guarded([&] { prepareOutput(out_mm3); *out_mm3 = validVolume(getShape(shape)); });
}
nvp_status NVP_CALL nvp_solid_properties(nvp_handle shape, double* out_mm3, double* out_area_mm2,
    double* out_centroid_x, double* out_centroid_y, double* out_centroid_z) {
    return guarded([&] {
        prepareOutput(out_mm3);
        prepareOutput(out_area_mm2);
        prepareOutput(out_centroid_x);
        prepareOutput(out_centroid_y);
        prepareOutput(out_centroid_z);
        const auto& body = getShape(shape);
        const auto mass = validVolumeProperties(body);
        GProp_GProps surface;
        BRepGProp::SurfaceProperties(body, surface);
        const auto centroid = mass.CentreOfMass();
        if (!positive(surface.Mass()))
            fail(NVP_GEOMETRY_ERROR, "Solid surface area is invalid");
        requirePoint(centroid.X(), centroid.Y(), centroid.Z());
        *out_mm3 = mass.Mass();
        *out_area_mm2 = surface.Mass();
        *out_centroid_x = centroid.X();
        *out_centroid_y = centroid.Y();
        *out_centroid_z = centroid.Z();
    });
}
nvp_status NVP_CALL nvp_tight_bounds(nvp_handle shape, double* out_minx, double* out_miny, double* out_minz,
    double* out_maxx, double* out_maxy, double* out_maxz) {
    return guarded([&] {
        prepareOutput(out_minx); prepareOutput(out_miny); prepareOutput(out_minz);
        prepareOutput(out_maxx); prepareOutput(out_maxy); prepareOutput(out_maxz);
        Bnd_Box box;
        BRepBndLib::AddOptimal(getShape(shape),box,Standard_False,Standard_False);
        if (box.IsVoid() || box.IsOpen()) fail(NVP_GEOMETRY_ERROR, "Shape bounds are not finite");
        box.Get(*out_minx,*out_miny,*out_minz,*out_maxx,*out_maxy,*out_maxz);
    });
}
nvp_status NVP_CALL nvp_check_validity(nvp_handle shape, int32_t* out_valid) {
    return guarded([&] {
        prepareOutput(out_valid);
        const auto& body = getShape(shape);
        *out_valid = onlySolids(body) && BRepCheck_Analyzer(body).IsValid() ? 1 : 0;
    });
}
nvp_status NVP_CALL nvp_export_step(nvp_handle shape, const char* utf8_path) {
    return guarded([&] {
        const auto path = checkedPath(utf8_path);
        const auto& body = getShape(shape);
        configureStep(true);
        STEPControl_Writer writer;
        if (writer.Transfer(body, STEPControl_AsIs) != IFSelect_RetDone)
            fail(NVP_GEOMETRY_ERROR, "STEP transfer failed");
        // Stream API plus filesystem::u8path handles native Windows wide paths.
        std::ofstream file(path, std::ios::binary | std::ios::trunc);
        if (!file) fail(NVP_IO_ERROR, "Cannot open STEP output");
        if (writer.WriteStream(file) != IFSelect_RetDone)
            fail(NVP_IO_ERROR, "STEP write failed");
        file.close();
        if (!file) fail(NVP_IO_ERROR, "STEP output did not close cleanly");
    });
}
nvp_status NVP_CALL nvp_import_step(const char* utf8_path, nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        const auto path = checkedPath(utf8_path);
        std::ifstream file(path, std::ios::binary);
        if (!file) fail(NVP_IO_ERROR, "Cannot open STEP input");
        configureStep(false);
        STEPControl_Reader reader;
        if (reader.ReadStream("nvp.step", file) != IFSelect_RetDone)
            fail(NVP_GEOMETRY_ERROR, "STEP read failed");
        if (reader.TransferRoots() <= 0)
            fail(NVP_GEOMETRY_ERROR, "STEP has no transferable shapes");
        *out_shape = storeShape(reader.OneShape());
    });
}
nvp_status NVP_CALL nvp_export_brep(nvp_handle shape,const char* utf8_path) {
    return guarded([&] {
        const auto path=checkedPath(utf8_path);
        const auto& body=getShape(shape);
        std::ofstream file(path,std::ios::binary|std::ios::trunc);
        if (!file) fail(NVP_IO_ERROR,"Cannot open BREP output");
        BRepTools::Write(body,file,Standard_False,Standard_False,TopTools_FormatVersion_CURRENT);
        file.close();
        if (!file) fail(NVP_IO_ERROR,"BREP write failed");
    });
}
nvp_status NVP_CALL nvp_import_brep(const char* utf8_path,nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        std::ifstream file(checkedPath(utf8_path),std::ios::binary);
        if (!file) fail(NVP_IO_ERROR,"Cannot open BREP input");
        TopoDS_Shape body;
        BRep_Builder builder;
        BRepTools::Read(body,file,builder);
        if (file.bad()) fail(NVP_IO_ERROR,"BREP read failed");
        *out_shape=storeShape(body);
    });
}
nvp_status NVP_CALL nvp_export_iges(nvp_handle shape,const char* utf8_path) {
    return guarded([&] {
        const auto path=checkedPath(utf8_path);
        const auto& body=getShape(shape);
        IGESControl_Controller::Init();
        IGESControl_Writer writer("MM",1); // manifold-solid BRep, not trimmed surfaces only
        if (!writer.AddShape(body)) fail(NVP_GEOMETRY_ERROR,"IGES transfer failed");
        writer.ComputeModel();
        std::ofstream file(path,std::ios::binary|std::ios::trunc);
        if (!file) fail(NVP_IO_ERROR,"Cannot open IGES output");
        if (!writer.Write(file)) fail(NVP_IO_ERROR,"IGES write failed");
        file.close();
        if (!file) fail(NVP_IO_ERROR,"IGES output did not close cleanly");
    });
}
nvp_status NVP_CALL nvp_import_iges(const char* utf8_path,nvp_handle* out_shape) {
    return guarded([&] {
        prepareOutput(out_shape);
        const auto path=checkedPath(utf8_path);
        if (!std::filesystem::is_regular_file(path)) fail(NVP_IO_ERROR,"Cannot open IGES input");
        IGESControl_Controller::Init();
        if (!Interface_Static::SetCVal("xstep.cascade.unit","MM"))
            fail(NVP_INTERNAL_ERROR,"Could not configure IGES input units");
        IGESControl_Reader reader;
        // OCCT 7.8's IGESSelect_WorkLibrary implements ReadFile, not ReadStream.
        // It calls OSD_OpenFile(const char*,...) on UTF-8 paths.
        if (reader.ReadFile(utf8_path)!=IFSelect_RetDone)
            fail(NVP_GEOMETRY_ERROR,"IGES read failed");
        if (reader.TransferRoots()<=0) fail(NVP_GEOMETRY_ERROR,"IGES has no transferable shapes");
        *out_shape=storeShape(reader.OneShape());
    });
}
nvp_status NVP_CALL nvp_tessellate(nvp_handle shape,
    double linear_deflection, double angular_deflection, uint32_t max_triangles, nvp_handle* out_mesh) {
    return guarded([&] {
        prepareOutput(out_mesh);
        require(positive(linear_deflection) && positive(angular_deflection)
            && angular_deflection <= kPi, "Invalid linear/angular deflection");
        require(max_triangles > 0 && max_triangles <= kMaxTriangles, "Invalid triangle budget");
        // Copy the exact body so meshing never changes the cached input shape.
        BRepBuilderAPI_Copy copy(getShape(shape), Standard_True, Standard_False);
        TopoDS_Shape body = copy.Shape();
        BRepMesh_IncrementalMesh mesher(body, linear_deflection, Standard_False,
                                       angular_deflection, Standard_False);
        if (!mesher.IsDone()) fail(NVP_GEOMETRY_ERROR, "Tessellation failed");
        Mesh mesh;
        for (TopExp_Explorer ex(body, TopAbs_FACE); ex.More(); ex.Next()) {
            const auto face = TopoDS::Face(ex.Current());
            TopLoc_Location location;
            const auto triangles = BRep_Tool::Triangulation(face, location);
            if (triangles.IsNull()) fail(NVP_GEOMETRY_ERROR, "A face was not tessellated");
            const auto transform = location.Transformation();
            for (Standard_Integer i = 1; i <= triangles->NbTriangles(); ++i) {
                Standard_Integer a, b, c;
                triangles->Triangle(i).Get(a, b, c);
                if (face.Orientation() == TopAbs_REVERSED) std::swap(b, c);
                appendTriangle(mesh, triangles->Node(a).Transformed(transform),
                    triangles->Node(b).Transformed(transform), triangles->Node(c).Transformed(transform),
                    max_triangles);
            }
        }
        if (mesh.indices.empty()) fail(NVP_GEOMETRY_ERROR, "Tessellation produced no triangles");
        *out_mesh = storeMesh(std::move(mesh));
    });
}
nvp_status NVP_CALL nvp_mesh_counts(nvp_handle mesh, uint32_t* out_vertices, uint32_t* out_indices) {
    return guarded([&] {
        prepareOutput(out_vertices);
        prepareOutput(out_indices);
        const auto& value = getMesh(mesh);
        *out_vertices = static_cast<uint32_t>(value.positions.size() / 3);
        *out_indices = static_cast<uint32_t>(value.indices.size());
    });
}
nvp_status NVP_CALL nvp_mesh_copy(nvp_handle mesh,
    float* positions, uint32_t position_capacity, float* normals, uint32_t normal_capacity,
    uint32_t* indices, uint32_t index_capacity) {
    return guarded([&] {
        const auto& value = getMesh(mesh);
        require(positions && normals && indices, "Missing mesh buffer");
        if (position_capacity < value.positions.size() || normal_capacity < value.normals.size()
            || index_capacity < value.indices.size())
            fail(NVP_BUFFER_TOO_SMALL, "Mesh buffer too small");
        std::copy(value.positions.begin(), value.positions.end(), positions);
        std::copy(value.normals.begin(), value.normals.end(), normals);
        std::copy(value.indices.begin(), value.indices.end(), indices);
    });
}
nvp_status NVP_CALL nvp_release(nvp_handle handle) {
    return guarded([&] {
        if (shapes.erase(handle) == 0 && meshes.erase(handle) == 0)
            fail(NVP_INVALID_HANDLE, "Unknown or already released handle");
    });
}
nvp_status NVP_CALL nvp_live_counts(uint32_t* out_shapes, uint32_t* out_meshes) {
    return guarded([&] {
        prepareOutput(out_shapes);
        prepareOutput(out_meshes);
        *out_shapes = static_cast<uint32_t>(shapes.size());
        *out_meshes = static_cast<uint32_t>(meshes.size());
    });
}
} // extern "C"
