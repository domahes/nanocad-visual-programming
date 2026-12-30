#include "nvp_occt_bridge.h"
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CHECK(expr) do { if (!(expr)) { fprintf(stderr, "failed: %s (line %d): %s\n", #expr, __LINE__, nvp_last_error()); return 1; } } while (0)
#define OK(expr) CHECK((expr) == NVP_OK)
#define CLOSE(actual, expected, tolerance) CHECK(fabs((actual) - (expected)) <= (tolerance) * fabs(expected))

static int stress(void) {
    const double expected=1000-40*3.14159265358979323846;
    for (int i=0; i<1000; ++i) {
        nvp_handle box=0,hole=0,cut=0;
        uint32_t shapes=99, meshes=99;
        double volume=0;
        OK(nvp_make_box(0,0,0,10,10,10,&box));
        OK(nvp_make_cylinder(5,5,-1,2,12,&hole));
        OK(nvp_boolean_subtract(box,hole,&cut));
        OK(nvp_solid_volume(cut,&volume)); CLOSE(volume,expected,1e-6);
        OK(nvp_release(cut)); OK(nvp_release(hole)); OK(nvp_release(box));
        OK(nvp_live_counts(&shapes,&meshes)); CHECK(shapes==0 && meshes==0);
        if (i==99 || i==499 || i==999) {
            printf("stress cycle %d: %u live shapes, %u meshes",i+1,shapes,meshes);
#ifdef __linux__
            FILE* rss=fopen("/proc/self/status","r");
            if (rss) {
                char line[512];
                while (fgets(line,sizeof line,rss)) if (strncmp(line,"VmRSS:",6)==0) {
                    line[strcspn(line,"\r\n")]='\0';
                    printf(", %s",line);
                    break;
                }
                fclose(rss);
            }
#endif
            puts("");
        }
    }
    puts("OCCT 1000-cycle stress PASS");
    return 0;
}

int main(int argc, char** argv) {
    if (argc==2 && strcmp(argv[1],"--stress")==0) return stress();
    const double pi = 3.14159265358979323846;
    double volume = 0, expected = 10.0 * 10.0 * 10.0 - pi * 4.0 * 10.0;
    nvp_handle box = 0, cylinder = 0, cut = 0, mesh = 0, roundtrip = 0, rejected = 99;
    uint32_t shapes = 0, meshes = 0, vertices = 0, indices = 0;
    printf("ABI=%u OCCT=%s\n", nvp_abi_version(), nvp_occt_version());
    CHECK(nvp_abi_version() == 1);
    CHECK(nvp_make_box(0, 0, 0, -1, 1, 1, &rejected) == NVP_INVALID_ARGUMENT && rejected == 0);
    CHECK(nvp_make_cylinder(0, 0, 0, NAN, 1, &rejected) == NVP_INVALID_ARGUMENT && rejected == 0);
    OK(nvp_make_box(0, 0, 0, 10, 10, 10, &box));
    OK(nvp_make_cylinder(5, 5, -1, 2, 12, &cylinder));
    OK(nvp_solid_volume(box, &volume));
    CLOSE(volume, 1000, 1e-10);
    OK(nvp_solid_volume(cylinder, &volume));
    CLOSE(volume, pi * 4 * 12, 1e-10);
    {
        double area = 0, cx = 0, cy = 0, cz = 0;
        nvp_handle sphere = 0, intersection = 0, unified = 0;
        OK(nvp_make_sphere(1, 2, 3, 4, &sphere));
        OK(nvp_solid_properties(sphere, &volume, &area, &cx, &cy, &cz));
        CLOSE(volume, 4.0*pi*64/3, 1e-8); CLOSE(area, 4*pi*16, 1e-8);
        CLOSE(cx, 1, 1e-8); CLOSE(cy, 2, 1e-8); CLOSE(cz, 3, 1e-8);
        OK(nvp_boolean_intersect(box, cylinder, &intersection));
        OK(nvp_solid_volume(intersection, &volume)); CLOSE(volume, pi*4*10, 1e-8);
        OK(nvp_boolean_union(box, cylinder, &unified));
        OK(nvp_solid_volume(unified, &volume)); CLOSE(volume, 1000+pi*4*2, 1e-8);
        OK(nvp_release(sphere)); OK(nvp_release(intersection)); OK(nvp_release(unified));
    }
    {
        nvp_handle cone=0, torus=0, prism=0, loft=0, circle_loft=0, sweep=0, circle_sweep=0, bend=0, fillet=0, chamfer=0;
        double minx=0,miny=0,minz=0,maxx=0,maxy=0,maxz=0;
        int32_t valid=0;
        const double square[]={-2,-2, 2,-2, 2,2, -2,2};
        const double smaller[]={-1,-1, 1,-1, 1,1, -1,1};
        const double bowtie[]={-1,-1, 1,1, -1,1, 1,-1};
        const double line[]={10,20,30, 10,20,40};
        const double corner[]={0,0,0, 0,0,10, 10,0,10};
        OK(nvp_make_cone(0,0,0,3,0,6,&cone));
        OK(nvp_solid_volume(cone,&volume)); CLOSE(volume,18*pi,1e-8);
        OK(nvp_make_torus(0,0,0,5,2,&torus));
        OK(nvp_solid_volume(torus,&volume)); CLOSE(volume,40*pi*pi,1e-8);
        OK(nvp_make_polygon_prism(square,4,5,10,&prism));
        OK(nvp_solid_volume(prism,&volume)); CLOSE(volume,160,1e-8);
        CHECK(nvp_make_polygon_prism(bowtie,4,0,1,&rejected) != NVP_OK && rejected==0);
        OK(nvp_make_loft(square,4,0,smaller,4,9,&loft));
        OK(nvp_solid_volume(loft,&volume)); CLOSE(volume,84,1e-8);
        OK(nvp_make_circle_loft(0,0,0,2,1,2,9,1,&circle_loft));
        OK(nvp_solid_volume(circle_loft,&volume)); CLOSE(volume,21*pi,1e-6);
        OK(nvp_release(circle_loft));
        OK(nvp_make_circle_sweep(0,0,2,line,2,&circle_sweep));
        OK(nvp_solid_volume(circle_sweep,&volume)); CLOSE(volume,40*pi,1e-7); OK(nvp_release(circle_sweep));
        OK(nvp_make_sweep(square,4,line,2,&sweep));
        OK(nvp_solid_volume(sweep,&volume)); CLOSE(volume,160,1e-8);
        OK(nvp_tight_bounds(sweep,&minx,&miny,&minz,&maxx,&maxy,&maxz));
        CLOSE(minx,8,1e-7); CLOSE(miny,18,1e-7); CLOSE(minz,30,1e-7);
        CLOSE(maxx,12,1e-7); CLOSE(maxy,22,1e-7); CLOSE(maxz,40,1e-7);
        OK(nvp_make_sweep(smaller,4,corner,3,&bend));
        OK(nvp_solid_volume(bend,&volume)); CLOSE(volume,80,1e-7);
        OK(nvp_fillet_all(box,1,&fillet));
        OK(nvp_solid_volume(fillet,&volume)); CHECK(volume>900 && volume<1000);
        OK(nvp_chamfer_all(box,1,&chamfer));
        OK(nvp_solid_volume(chamfer,&volume)); CHECK(volume>900 && volume<1000);
        OK(nvp_check_validity(chamfer,&valid)); CHECK(valid==1);
        OK(nvp_release(cone)); OK(nvp_release(torus)); OK(nvp_release(prism));
        OK(nvp_release(loft)); OK(nvp_release(sweep)); OK(nvp_release(bend));
        OK(nvp_release(fillet)); OK(nvp_release(chamfer));
    }
    {
        nvp_handle apart=0,touch=0,shifted=0,inside=0;
        double ixx=0,iyy=0,izz=0,ixy=0,ixz=0,iyz=0;
        OK(nvp_make_box(15,0,0,2,3,4,&apart));
        OK(nvp_make_box(10,0,0,2,3,4,&touch));
        OK(nvp_make_box(9,0,0,2,3,4,&shifted));
        OK(nvp_make_box(1,1,1,1,1,1,&inside));
        OK(nvp_intersection_volume(box,apart,&volume)); CHECK(volume==0);
        OK(nvp_intersection_volume(box,touch,&volume)); CHECK(volume==0);
        OK(nvp_intersection_volume(box,shifted,&volume)); CLOSE(volume,12,1e-8);
        OK(nvp_solid_distance(box,apart,&volume)); CLOSE(volume,5,1e-8);
        OK(nvp_solid_distance(box,touch,&volume)); CHECK(volume<1e-8);
        OK(nvp_solid_distance(box,shifted,&volume)); CHECK(volume<1e-8);
        OK(nvp_solid_distance(box,inside,&volume)); CHECK(volume<1e-8);
        OK(nvp_solid_inertia(apart,&ixx,&iyy,&izz,&ixy,&ixz,&iyz));
        CLOSE(ixx,50,1e-8); CLOSE(iyy,40,1e-8); CLOSE(izz,26,1e-8);
        CHECK(fabs(ixy)<1e-8 && fabs(ixz)<1e-8 && fabs(iyz)<1e-8);
        OK(nvp_release(apart)); OK(nvp_release(touch)); OK(nvp_release(shifted)); OK(nvp_release(inside));
    }
    OK(nvp_boolean_subtract(box, cylinder, &cut));
    OK(nvp_solid_volume(cut, &volume));
    CLOSE(volume, expected, 1e-6); /* roadmap: 1e-4% relative */
    printf("cut volume: %.12f mm3, analytical %.12f, relative error %.3g\n",
        volume, expected, fabs(volume-expected)/expected);
    CHECK(nvp_boolean_subtract(box, box, &rejected) == NVP_GEOMETRY_ERROR && rejected == 0);
    OK(nvp_solid_volume(box, &volume)); /* non-destructive inputs */
    CLOSE(volume, 1000, 1e-10);

    /* Test through STEP AP242 export/import rather than only file existence. */
    const char* file = "nvp-occt-spike.step";
    OK(nvp_export_step(cut, file));
    FILE* input = fopen(file, "rb");
    CHECK(input != NULL);
    char header[4096] = {0};
    CHECK(fread(header, 1, sizeof(header)-1, input) > 0);
    CHECK(fclose(input) == 0);
    CHECK(strstr(header, "ISO-10303-21") != NULL);
    CHECK(strstr(header, "AP242") != NULL);
    OK(nvp_import_step(file, &roundtrip));
    OK(nvp_solid_volume(roundtrip, &volume));
    CLOSE(volume, expected, 1e-6);
    printf("STEP roundtrip: %.12f mm3\n", volume);
    {
        nvp_handle brep=0,iges=0;
        OK(nvp_export_brep(cut,"nvp-occt-spike.brep"));
        OK(nvp_import_brep("nvp-occt-spike.brep",&brep));
        OK(nvp_solid_volume(brep,&volume)); CLOSE(volume,expected,1e-6); OK(nvp_release(brep));
        printf("BREP roundtrip: %.12f mm3\n",volume);
        OK(nvp_export_iges(cut,"nvp-occt-spike.igs"));
        OK(nvp_import_iges("nvp-occt-spike.igs",&iges));
        OK(nvp_solid_volume(iges,&volume)); CLOSE(volume,expected,1e-6); OK(nvp_release(iges));
        printf("IGES roundtrip: %.12f mm3\n",volume);
        CHECK(remove("nvp-occt-spike.brep")==0);
        CHECK(remove("nvp-occt-spike.igs")==0);
    }

    CHECK(nvp_tessellate(cut, 0.1, 0.25, 1, &rejected) == NVP_LIMIT_EXCEEDED && rejected == 0);
    OK(nvp_tessellate(cut, 0.05, 0.2, 100000, &mesh));
    OK(nvp_mesh_counts(mesh, &vertices, &indices));
    CHECK(vertices > 0 && indices == vertices && indices % 3 == 0);
    float* positions = (float*)calloc((size_t)vertices*3, sizeof(float));
    float* normals = (float*)calloc((size_t)vertices*3, sizeof(float));
    uint32_t* ix = (uint32_t*)calloc(indices, sizeof(uint32_t));
    CHECK(positions && normals && ix);
    CHECK(nvp_mesh_copy(mesh, positions, vertices*3-1, normals, vertices*3, ix, indices) == NVP_BUFFER_TOO_SMALL);
    CHECK(positions[0] == 0 && ix[indices-1] == 0); /* no partial copy on capacity failure */
    OK(nvp_mesh_copy(mesh, positions, vertices*3, normals, vertices*3, ix, indices));
    double mesh_signed_volume = 0;
    for (uint32_t i = 0; i < vertices; ++i) {
        CHECK(ix[i] == i);
        for (uint32_t c = 0; c < 3; ++c)
            CHECK(isfinite(positions[3*i+c]) && positions[3*i+c] >= -1e-5 && positions[3*i+c] <= 10.00001);
        double normal_squared = 0;
        for (uint32_t c = 0; c < 3; ++c) normal_squared += normals[3*i+c]*normals[3*i+c];
        CHECK(fabs(normal_squared-1) < 1e-5);
    }
    for (uint32_t i = 0; i < vertices; i += 3) {
        const float *a = positions+3*i, *b = a+3, *c = b+3;
        mesh_signed_volume += (a[0]*(b[1]*c[2]-b[2]*c[1])
                              +a[1]*(b[2]*c[0]-b[0]*c[2])
                              +a[2]*(b[0]*c[1]-b[1]*c[0]))/6.0;
    }
    CLOSE(mesh_signed_volume, expected, 0.01); /* outward winding incl. hole, mesh is only approximation */
    printf("tessellation: %u triangles, signed mesh volume %.9f mm3\n", indices/3, mesh_signed_volume);
    free(positions); free(normals); free(ix);
    OK(nvp_live_counts(&shapes, &meshes)); CHECK(shapes == 4 && meshes == 1);
    CHECK(nvp_solid_volume(mesh, &volume) == NVP_INVALID_HANDLE);
    OK(nvp_release(mesh)); CHECK(nvp_release(mesh) == NVP_INVALID_HANDLE);
    OK(nvp_release(roundtrip)); OK(nvp_release(cut)); OK(nvp_release(cylinder)); OK(nvp_release(box));
    CHECK(nvp_solid_volume(box, &volume) == NVP_INVALID_HANDLE);
    OK(nvp_live_counts(&shapes, &meshes)); CHECK(shapes == 0 && meshes == 0);
    nvp_handle newer;
    OK(nvp_make_box(0, 0, 0, 1, 1, 1, &newer)); CHECK(newer != box);
    CHECK(nvp_release(box) == NVP_INVALID_HANDLE); OK(nvp_release(newer));
    CHECK(remove(file) == 0);
    puts("OCCT spike PASS");
    return 0;
}
