using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HostMgd.ApplicationServices;
using Teigha.DatabaseServices;
using Teigha.Geometry;
using Teigha.GraphicsInterface;

namespace Graph.NanoCad;

/// <summary>Empirical probe checking which 3D and BIM APIs work in the active nanoCAD 26 configuration.</summary>
internal static class Cad3dProbe
{
    public static IReadOnlyList<string> Run(Document doc)
    {
        var results = new List<string>
        {
            $"PROBE|HOST|OK|version={Application.Version}, doc={doc.Name}"
        };

        Database db = doc.Database;
        RunTest(results, "Line3D", () => ProbeLine3D(db));
        RunTest(results, "Polyline3d", () => ProbePolyline3d(db));
        RunTest(results, "Solid3d_Box", () => ProbeSolid3dBox(db));
        RunTest(results, "Solid3d_Extrude", () => ProbeSolid3dExtrude(db));
        RunTest(results, "SubDMesh", () => ProbeSubDMesh(db));
        RunTest(results, "PolyFaceMesh", () => ProbePolyFaceMesh(db));
        RunTest(results, "BlockRef_BIM", () => ProbeBlockRefBim(db));
        RunTest(results, "Transient3D", () => ProbeTransient3D(doc));
        RunTest(results, "MultiCAD_Reflect", ProbeMultiCadReflect);

        return results;
    }

    private static void RunTest(List<string> results, string key, Func<string> probe)
    {
        try
        {
            string details = probe();
            results.Add($"PROBE|{key}|OK|{details}");
        }
        catch (Exception ex)
        {
            results.Add($"PROBE|{key}|FAIL|{ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }
    }

    private static string ProbeLine3D(Database db)
    {
        ObjectId id;
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var model = OpenModelWrite(db, tr);
            var line = new Line(new Point3d(0, 0, 10), new Point3d(100, 50, 35));
            line.SetDatabaseDefaults(db);
            id = model.AppendEntity(line);
            tr.AddNewlyCreatedDBObject(line, true);
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var line = (Line)tr.GetObject(id, OpenMode.ForWrite);
            line.EndPoint = new Point3d(120, 60, 55);
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartOpenCloseTransaction())
        {
            var line = (Line)tr.GetObject(id, OpenMode.ForRead);
            bool ok = Math.Abs(line.StartPoint.Z - 10) < 1e-6 && Math.Abs(line.EndPoint.Z - 55) < 1e-6;
            if (!ok) throw new InvalidOperationException($"Unexpected Z: {line.StartPoint.Z}->{line.EndPoint.Z}");
            return $"create+update+read handle={line.Handle}, start={Fmt(line.StartPoint)}, end={Fmt(line.EndPoint)}";
        }
    }

    private static string ProbePolyline3d(Database db)
    {
        ObjectId id;
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var model = OpenModelWrite(db, tr);
            var pts = new Point3dCollection
            {
                new Point3d(0, 0, 0),
                new Point3d(50, 0, 20),
                new Point3d(50, 40, 40)
            };
            var pl = new Polyline3d(Poly3dType.SimplePoly, pts, false);
            pl.SetDatabaseDefaults(db);
            id = model.AppendEntity(pl);
            tr.AddNewlyCreatedDBObject(pl, true);
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var pl = (Polyline3d)tr.GetObject(id, OpenMode.ForRead);
            int idx = 0;
            foreach (ObjectId vId in pl)
            {
                if (idx == 2)
                {
                    var v = (PolylineVertex3d)tr.GetObject(vId, OpenMode.ForWrite);
                    v.Position = new Point3d(50, 40, 60);
                    break;
                }
                idx++;
            }
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartOpenCloseTransaction())
        {
            var pl = (Polyline3d)tr.GetObject(id, OpenMode.ForRead);
            var coords = new List<string>();
            double lastZ = 0;
            foreach (ObjectId vId in pl)
            {
                var v = (PolylineVertex3d)tr.GetObject(vId, OpenMode.ForRead);
                coords.Add(Fmt(v.Position));
                lastZ = v.Position.Z;
            }
            if (Math.Abs(lastZ - 60) > 1e-6)
                throw new InvalidOperationException($"Vertex 2 Z expected 60, got {lastZ}");
            return $"create+update+read handle={pl.Handle}, verts=[{string.Join(";", coords)}]";
        }
    }

    private static string ProbeSolid3dBox(Database db)
    {
        ObjectId id;
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var model = OpenModelWrite(db, tr);
            var solid = new Solid3d();
            solid.SetDatabaseDefaults(db);
            solid.CreateBox(40, 20, 30);
            solid.TransformBy(Matrix3d.Displacement(new Vector3d(20, 10, 15)));
            id = model.AppendEntity(solid);
            tr.AddNewlyCreatedDBObject(solid, true);
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var solid = (Solid3d)tr.GetObject(id, OpenMode.ForWrite);
            solid.CreateBox(60, 25, 45);
            solid.TransformBy(Matrix3d.Displacement(new Vector3d(30, 12.5, 22.5)));
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartOpenCloseTransaction())
        {
            var solid = (Solid3d)tr.GetObject(id, OpenMode.ForRead);
            var ext = solid.GeometricExtents;
            return $"create+update+read handle={solid.Handle}, min={Fmt(ext.MinPoint)}, max={Fmt(ext.MaxPoint)}";
        }
    }

    private static string ProbeSolid3dExtrude(Database db)
    {
        ObjectId id;
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var model = OpenModelWrite(db, tr);
            using var pl = BuildRectPolyline(40, 20);
            var curves = new DBObjectCollection { pl };
            using var regions = Region.CreateFromCurves(curves);
            if (regions.Count == 0) throw new InvalidOperationException("Region.CreateFromCurves returned 0 regions.");
            using var region = (Region)regions[0];
            var solid = new Solid3d();
            solid.SetDatabaseDefaults(db);
            solid.Extrude(region, 30, 0);
            id = model.AppendEntity(solid);
            tr.AddNewlyCreatedDBObject(solid, true);
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var solid = (Solid3d)tr.GetObject(id, OpenMode.ForWrite);
            using var pl = BuildRectPolyline(40, 20);
            var curves = new DBObjectCollection { pl };
            using var regions = Region.CreateFromCurves(curves);
            using var region = (Region)regions[0];
            solid.Extrude(region, 50, 0);
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartOpenCloseTransaction())
        {
            var solid = (Solid3d)tr.GetObject(id, OpenMode.ForRead);
            var ext = solid.GeometricExtents;
            return $"create+update+read handle={solid.Handle}, min={Fmt(ext.MinPoint)}, max={Fmt(ext.MaxPoint)}";
        }
    }

    private static string ProbeSubDMesh(Database db)
    {
        ObjectId id;
        var faces = new Int32Collection(new[]
        {
            4, 0, 3, 2, 1,
            4, 4, 5, 6, 7,
            4, 0, 1, 5, 4,
            4, 2, 3, 7, 6,
            4, 0, 4, 7, 3,
            4, 1, 2, 6, 5
        });
        Point3dCollection MakeBoxVerts(double w, double d, double h, double ox) => new()
        {
            new Point3d(ox, 0, 0),
            new Point3d(ox + w, 0, 0),
            new Point3d(ox + w, d, 0),
            new Point3d(ox, d, 0),
            new Point3d(ox, 0, h),
            new Point3d(ox + w, 0, h),
            new Point3d(ox + w, d, h),
            new Point3d(ox, d, h)
        };

        using (var tr = db.TransactionManager.StartTransaction())
        {
            var model = OpenModelWrite(db, tr);
            var mesh = new SubDMesh();
            mesh.SetDatabaseDefaults(db);
            mesh.SetSubDMesh(MakeBoxVerts(40, 20, 30, 100), faces, 0);
            id = model.AppendEntity(mesh);
            tr.AddNewlyCreatedDBObject(mesh, true);
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var mesh = (SubDMesh)tr.GetObject(id, OpenMode.ForWrite);
            mesh.SetSubDMesh(MakeBoxVerts(40, 20, 55, 100), faces, 0);
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartOpenCloseTransaction())
        {
            var mesh = (SubDMesh)tr.GetObject(id, OpenMode.ForRead);
            var ext = mesh.GeometricExtents;
            return $"create+update+read handle={mesh.Handle}, min={Fmt(ext.MinPoint)}, max={Fmt(ext.MaxPoint)}";
        }
    }

    private static string ProbePolyFaceMesh(Database db)
    {
        ObjectId id;
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var model = OpenModelWrite(db, tr);
            var pfm = new PolyFaceMesh();
            pfm.SetDatabaseDefaults(db);
            id = model.AppendEntity(pfm);
            tr.AddNewlyCreatedDBObject(pfm, true);

            var pts = new[]
            {
                new Point3d(200, 0, 0),
                new Point3d(240, 0, 0),
                new Point3d(240, 20, 10),
                new Point3d(200, 20, 10)
            };
            foreach (var p in pts)
            {
                var v = new PolyFaceMeshVertex(p);
                pfm.AppendVertex(v);
                tr.AddNewlyCreatedDBObject(v, true);
            }
            var face = new FaceRecord(1, 2, 3, 4);
            pfm.AppendFaceRecord(face);
            tr.AddNewlyCreatedDBObject(face, true);
            tr.Commit();
        }
        using (var tr = db.TransactionManager.StartOpenCloseTransaction())
        {
            var pfm = (PolyFaceMesh)tr.GetObject(id, OpenMode.ForRead);
            var ext = pfm.GeometricExtents;
            return $"create+read handle={pfm.Handle}, min={Fmt(ext.MinPoint)}, max={Fmt(ext.MaxPoint)}";
        }
    }

    private static string ProbeBlockRefBim(Database db)
    {
        const string blockName = "NVP_BIM_PROBE";
        const string xrecName = "NVP_BIM_META";
        string step = "init";
        try
        {
            ObjectId refId;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                step = "block_table";
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForWrite);
                ObjectId btrId;
                if (bt.Has(blockName))
                {
                    btrId = bt[blockName];
                }
                else
                {
                    step = "btr_create";
                    var btr = new BlockTableRecord { Name = blockName };
                    btrId = bt.Add(btr);
                    tr.AddNewlyCreatedDBObject(btr, true);

                    var geom = new Line(new Point3d(0, 0, 0), new Point3d(20, 0, 0));
                    geom.SetDatabaseDefaults(db);
                    btr.AppendEntity(geom);
                    tr.AddNewlyCreatedDBObject(geom, true);

                    step = "attdef_create";
                    var attDef = new AttributeDefinition(new Point3d(0, 5, 0), "K0", "MARK", "Марка", db.Textstyle)
                    {
                        Height = 2.5
                    };
                    attDef.SetDatabaseDefaults(db);
                    btr.AppendEntity(attDef);
                    tr.AddNewlyCreatedDBObject(attDef, true);
                }

                step = "bref_create";
                var model = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var br = new BlockReference(new Point3d(300, 0, 0), btrId);
                br.SetDatabaseDefaults(db);
                refId = model.AppendEntity(br);
                tr.AddNewlyCreatedDBObject(br, true);

                step = "attref_create";
                var defRecord = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                foreach (ObjectId childId in defRecord)
                {
                    if (tr.GetObject(childId, OpenMode.ForRead) is AttributeDefinition ad && !ad.Constant)
                    {
                        var ar = new AttributeReference();
                        ar.SetAttributeFromBlock(ad, br.BlockTransform);
                        ar.TextString = "K1";
                        br.AttributeCollection.AppendAttribute(ar);
                        tr.AddNewlyCreatedDBObject(ar, true);
                    }
                }

                step = "xrec_create";
                br.CreateExtensionDictionary();
                var extDict = (DBDictionary)tr.GetObject(br.ExtensionDictionary, OpenMode.ForWrite);
                var xrec = new Xrecord
                {
                    Data = new ResultBuffer(new TypedValue((int)DxfCode.Text, "category=Column;mark=K1;level=L1"))
                };
                extDict.SetAt(xrecName, xrec);
                tr.AddNewlyCreatedDBObject(xrec, true);
                tr.Commit();
            }
            using (var tr = db.TransactionManager.StartTransaction())
            {
                step = "update";
                var br = (BlockReference)tr.GetObject(refId, OpenMode.ForWrite);
                br.Position = new Point3d(320, 15, 5);
                foreach (ObjectId attId in br.AttributeCollection)
                {
                    var ar = (AttributeReference)tr.GetObject(attId, OpenMode.ForWrite);
                    if (ar.Tag == "MARK") ar.TextString = "K2";
                }
                var extDict = (DBDictionary)tr.GetObject(br.ExtensionDictionary, OpenMode.ForRead);
                var xrec = (Xrecord)tr.GetObject(extDict.GetAt(xrecName), OpenMode.ForWrite);
                xrec.Data = new ResultBuffer(new TypedValue((int)DxfCode.Text, "category=Column;mark=K2;level=L2"));
                tr.Commit();
            }
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                step = "read";
                var br = (BlockReference)tr.GetObject(refId, OpenMode.ForRead);
                string mark = "";
                foreach (ObjectId attId in br.AttributeCollection)
                {
                    var ar = (AttributeReference)tr.GetObject(attId, OpenMode.ForRead);
                    if (ar.Tag == "MARK") mark = ar.TextString;
                }
                var extDict = (DBDictionary)tr.GetObject(br.ExtensionDictionary, OpenMode.ForRead);
                var xrec = (Xrecord)tr.GetObject(extDict.GetAt(xrecName), OpenMode.ForRead);
                string meta = xrec.Data?.AsArray().FirstOrDefault().Value?.ToString() ?? "";
                return $"create+update+read handle={br.Handle}, pos={Fmt(br.Position)}, attr={mark}, xrec=[{meta}]";
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"step={step}: {ex.Message}", ex);
        }
    }

    private static string ProbeTransient3D(Document doc)
    {
        var tm = TransientManager.CurrentTransientManager;
        var vps = new IntegerCollection();
        int dbModBefore = CadTransientPreview.ReadDbMod();
        string lineStatus, solidStatus;

        try
        {
            using var line = new Line(new Point3d(0, 0, 0), new Point3d(30, 30, 30)) { ColorIndex = 4 };
            tm.AddTransient(line, TransientDrawingMode.Main, 128, vps);
            tm.EraseTransient(line, vps);
            lineStatus = "OK";
        }
        catch (Exception ex) { lineStatus = $"FAIL({ex.GetType().Name})"; }

        try
        {
            using var solid = new Solid3d { ColorIndex = 4 };
            solid.CreateBox(10, 10, 10);
            tm.AddTransient(solid, TransientDrawingMode.Main, 128, vps);
            tm.EraseTransient(solid, vps);
            solidStatus = "OK";
        }
        catch (Exception ex) { solidStatus = $"FAIL({ex.GetType().Name})"; }

        int dbModAfter = CadTransientPreview.ReadDbMod();
        return $"line3d={lineStatus}, solid3d={solidStatus}, dbMod={dbModBefore}->{dbModAfter}";
    }

    private static string ProbeMultiCadReflect()
    {
        Assembly? mapi = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, "mapimgd", StringComparison.OrdinalIgnoreCase));
        bool loadedNow = false;
        if (mapi == null)
        {
            try
            {
                mapi = Assembly.Load("mapimgd");
                loadedNow = true;
            }
            catch (Exception ex)
            {
                return $"mapimgd=UNAVAILABLE({ex.GetType().Name}: {ex.Message})";
            }
        }

        string CheckType(string name)
        {
            var t = mapi.GetType(name, throwOnError: false);
            if (t == null) return "missing";
            bool hasCtor = t.GetConstructor(Type.EmptyTypes) != null;
            return hasCtor ? "found+ctor" : "found(no-default-ctor)";
        }

        return $"mapimgd={(loadedNow ? "loaded" : "preloaded")}({mapi.GetName().Version}), " +
               $"Mc3dSolid={CheckType("Multicad.Mc3D.Mc3dSolid")}, " +
               $"McPTColumn={CheckType("Multicad.Architecture.McPTColumn")}, " +
               $"McIfcEntity={CheckType("Multicad.Ifc.IfcViewer.McIfcEntity")}";
    }

    private static BlockTableRecord OpenModelWrite(Database db, Transaction tr)
    {
        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        return (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
    }

    private static Teigha.DatabaseServices.Polyline BuildRectPolyline(double w, double h)
    {
        var pl = new Teigha.DatabaseServices.Polyline(4) { Normal = Vector3d.ZAxis, Elevation = 0 };
        pl.AddVertexAt(0, new Point2d(0, 0), 0, 0, 0);
        pl.AddVertexAt(1, new Point2d(w, 0), 0, 0, 0);
        pl.AddVertexAt(2, new Point2d(w, h), 0, 0, 0);
        pl.AddVertexAt(3, new Point2d(0, h), 0, 0, 0);
        pl.Closed = true;
        return pl;
    }

    private static string Fmt(Point3d p) =>
        FormattableString.Invariant($"({p.X:0.###},{p.Y:0.###},{p.Z:0.###})");
}
