using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using Graph.Core;

namespace Graph.Cli;

/// <summary>Bounded IFC4/IFC4X3 tessellated subset. It does not claim analytic B-Rep or arbitrary IFC import.</summary>
internal static class IfcGeometryExchange
{
    private const int MaxTriangles = 200000;
    private const int MaxBytes = 32 * 1024 * 1024;
    private const string GuidAlphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_$";

    public static byte[] Write(GeometryResult result, string id, BimMetadata? bim, string schema)
    {
        var mesh = result.Mesh ?? throw new GeometryKernelException("mesh_unavailable", "IFC requires a genuine tessellated body.");
        return Write(mesh,result.Kernel,result.Fidelity,id,bim,schema);
    }

    public static byte[] Write(GeometryMesh mesh, GeometryKernelFingerprint kernel, GeometryFidelity fidelity, string id, BimMetadata? bim, string schema)
    {
        if (schema is not ("IFC4" or "IFC4X3_ADD2")) throw new ArgumentException("IFC schema must be IFC4 or IFC4X3_ADD2.");
        if (mesh.TriangleCount > MaxTriangles) throw new GeometryKernelException("geometry_budget_exceeded", "IFC triangle limit exceeded.");
        var vertices = new List<(double X,double Y,double Z)>();
        var indexMap = new Dictionary<(double,double,double),int>();
        var vertexIndices = new int[mesh.Positions.Count/3];
        double scale = kernel.MillimetersPerUnit;
        for (int i=0;i<vertexIndices.Length;i++)
        {
            var key = ((double)mesh.Positions[3*i]*scale,(double)mesh.Positions[3*i+1]*scale,(double)mesh.Positions[3*i+2]*scale);
            if (!double.IsFinite(key.Item1) || !double.IsFinite(key.Item2) || !double.IsFinite(key.Item3))
                throw new GeometryKernelException("invalid_mesh", "Non-finite IFC vertex.");
            if (!indexMap.TryGetValue(key,out int j)) { j=vertices.Count+1; indexMap.Add(key,j); vertices.Add(key); }
            vertexIndices[i]=j;
        }
        var triangles = new List<(int A,int B,int C)>();
        var edges = new Dictionary<(int,int), (int Count,int Orientation)>();
        for(int i=0;i<mesh.Indices.Count;i+=3)
        {
            int a=vertexIndices[mesh.Indices[i]],b=vertexIndices[mesh.Indices[i+1]],c=vertexIndices[mesh.Indices[i+2]];
            if(a==b||b==c||c==a) throw new GeometryKernelException("invalid_mesh", "Degenerate IFC triangle.");
            var p=vertices[a-1]; var q=vertices[b-1]; var r=vertices[c-1];
            var u=(q.X-p.X,q.Y-p.Y,q.Z-p.Z); var v=(r.X-p.X,r.Y-p.Y,r.Z-p.Z);
            var cross=(u.Item2*v.Item3-u.Item3*v.Item2,u.Item3*v.Item1-u.Item1*v.Item3,u.Item1*v.Item2-u.Item2*v.Item1);
            if(cross.Item1==0&&cross.Item2==0&&cross.Item3==0) throw new GeometryKernelException("invalid_mesh", "Collinear IFC triangle.");
            triangles.Add((a,b,c)); AddEdge(a,b);AddEdge(b,c);AddEdge(c,a);
        }
        bool closed=edges.Values.All(e=>e.Count==2&&e.Orientation==0);
        var sb=new StringBuilder("ISO-10303-21;\nHEADER;\nFILE_DESCRIPTION(('ViewDefinition [ReferenceView]'),'2;1');\n");
        sb.Append("FILE_NAME('nvp.ifc','").Append(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss",CultureInfo.InvariantCulture))
          .Append("',('NVP'),('NVP'),'nanoCAD Visual Programming','NVP','');\nFILE_SCHEMA(('").Append(schema).Append("'));\nENDSEC;\nDATA;\n");
        int next=1;
        int Entity(string name,string values){int n=next++;sb.Append('#').Append(n).Append('=').Append(name).Append('(').Append(values).Append(");\n");return n;}
        string Ref(int n)=>"#"+n.ToString(CultureInfo.InvariantCulture);
        int origin=Entity("IFCCARTESIANPOINT","(0.,0.,0.)");
        int axis=Entity("IFCAXIS2PLACEMENT3D",Ref(origin)+",$,$");
        int context=Entity("IFCGEOMETRICREPRESENTATIONCONTEXT","$,'Model',3,0.000001,"+Ref(axis)+",$");
        int unit=Entity("IFCSIUNIT","*,.LENGTHUNIT.,.MILLI.,.METRE.");
        int area=Entity("IFCSIUNIT","*,.AREAUNIT.,$,.SQUARE_METRE.");
        int volume=Entity("IFCSIUNIT","*,.VOLUMEUNIT.,$,.CUBIC_METRE.");
        int units=Entity("IFCUNITASSIGNMENT","("+Ref(unit)+","+Ref(area)+","+Ref(volume)+")");
        int project=Entity("IFCPROJECT",G()+",$,'NVP project',$,$,$,$,("+Ref(context)+"),"+Ref(units));
        int placeSite=Entity("IFCLOCALPLACEMENT","$,"+Ref(axis));
        int site=Entity("IFCSITE",G()+",$,'Site',$,$,"+Ref(placeSite)+",$,$,.ELEMENT.,$,$,$,$,$");
        int placeBuilding=Entity("IFCLOCALPLACEMENT",Ref(placeSite)+","+Ref(axis));
        int building=Entity("IFCBUILDING",G()+",$,'Building',$,$,"+Ref(placeBuilding)+",$,$,.ELEMENT.,$,$,$");
        int placeStorey=Entity("IFCLOCALPLACEMENT",Ref(placeBuilding)+","+Ref(axis));
        int storey=Entity("IFCBUILDINGSTOREY",G()+",$,"+S(string.IsNullOrWhiteSpace(bim?.Level)?"Storey":bim!.Level)+",$,$,"+Ref(placeStorey)+",$,$,.ELEMENT.,0.");
        foreach(var pair in new[]{(project,site),(site,building),(building,storey)})
            Entity("IFCRELAGGREGATES",G()+",$,$,$,"+Ref(pair.Item1)+",("+Ref(pair.Item2)+")");
        // Point-list attribute TagList exists in IFC4.3, not IFC4.
        var coords=string.Join(",",vertices.Select(p=>$"({N(p.X)},{N(p.Y)},{N(p.Z)})"));
        int points=Entity("IFCCARTESIANPOINTLIST3D","("+coords+")"+(schema=="IFC4"?"":",$"));
        var indices=string.Join(",",triangles.Select(t=>$"({t.A},{t.B},{t.C})"));
        int faces=Entity("IFCTRIANGULATEDFACESET",Ref(points)+",$,"+(closed?".T.":".F.")+",("+indices+"),$");
        int rep=Entity("IFCSHAPEREPRESENTATION",Ref(context)+",'Body','Tessellation',("+Ref(faces)+")");
        int productShape=Entity("IFCPRODUCTDEFINITIONSHAPE","$,$,("+Ref(rep)+")");
        int placeProduct=Entity("IFCLOCALPLACEMENT",Ref(placeStorey)+","+Ref(axis));
        int element=Entity("IFCBUILDINGELEMENTPROXY",G()+",$,"+S(id)+",$,$,"+Ref(placeProduct)+","+Ref(productShape)+",$,.NOTDEFINED.");
        Entity("IFCRELCONTAINEDINSPATIALSTRUCTURE",G()+",$,$,$,("+Ref(element)+"),"+Ref(storey));
        var properties=new List<int>();
        void Property(string name,string value)=>properties.Add(Entity("IFCPROPERTYSINGLEVALUE",S(name)+",$,IFCLABEL("+S(value)+"),$"));
        Property("OutputId",id);Property("GeometryRepresentation","Tessellation");Property("SourceFidelity",fidelity.ToString());
        Property("Kernel",kernel.KernelId+" "+kernel.KernelVersion);
        Property("SceneMillimetersPerUnit",N(scale));
        if(bim!=null){Property("Category",bim.Category);Property("Mark",bim.Mark);Property("Material",bim.Material);Property("Level",bim.Level);Property("Layer",bim.Layer);}
        int pset=Entity("IFCPROPERTYSET",G()+",$,'NVP_Geometry',$,("+string.Join(",",properties.Select(Ref))+")");
        Entity("IFCRELDEFINESBYPROPERTIES",G()+",$,$,$,("+Ref(element)+"),"+Ref(pset));
        sb.Append("ENDSEC;\nEND-ISO-10303-21;\n");
        if(sb.Length>MaxBytes)throw new GeometryKernelException("geometry_budget_exceeded","IFC output exceeds 32 MiB.");
        return Encoding.ASCII.GetBytes(sb.ToString());
        void AddEdge(int a,int b)
        {
            var k=(Math.Min(a,b),Math.Max(a,b));edges.TryGetValue(k,out var e);edges[k]=(e.Count+1,e.Orientation+(a<b?1:-1));
        }
    }

    private static string N(double x)
    {
        if(!double.IsFinite(x))throw new GeometryKernelException("invalid_geometry","Non-finite IFC scalar.");
        string s=x.ToString("G17",CultureInfo.InvariantCulture);int e=s.IndexOf('E');
        if(e>=0){if(!s[..e].Contains('.'))s=s.Insert(e,".");return s;}
        return s.Contains('.')?s:s+".";
    }
    private static string S(string? value)
    {
        value??=""; if(value.Length>1024)throw new GeometryKernelException("geometry_budget_exceeded","IFC label too long.");
        var sb=new StringBuilder("'");
        foreach(char c in value)
        {
            if(c=='\'')sb.Append("''");
            else if(c>=' '&&c<='~'&&c!='\\')sb.Append(c);
            else sb.Append("\\X2\\").Append(((int)c).ToString("X4",CultureInfo.InvariantCulture)).Append("\\X0\\");
        }
        return sb.Append('\'').ToString();
    }
    private static string G()
    {
        // Encode 128 random bits in the IFC 22-character base-64 alphabet.
        var n=new BigInteger(Guid.NewGuid().ToByteArray(),isUnsigned:true,isBigEndian:true);
        var chars=new char[22];for(int i=21;i>=0;i--){n=BigInteger.DivRem(n,64,out var rem);chars[i]=GuidAlphabet[(int)rem];}
        return "'"+new string(chars)+"'";
    }
}
