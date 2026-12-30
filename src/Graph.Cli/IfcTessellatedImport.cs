using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Graph.Core;

namespace Graph.Cli;

internal sealed record IfcSpatialReference(string GlobalId, string IfcType, string Name);
internal sealed record IfcProperty(string DataType, string Value);
internal sealed record IfcImportedProduct(
    string GlobalId, string IfcType, string? Name, string? Description,
    string? ObjectType, string? Tag, string? PredefinedType,
    IReadOnlyList<IfcSpatialReference> SpatialPath,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, IfcProperty>> PropertySets,
    GeometryMesh Mesh, bool Closed, GeometryBounds Bounds)
{
    public GeometryFidelity Fidelity => GeometryFidelity.Approximate;
}
internal sealed record IfcImportedModel(
    string Schema, string SourceLengthUnit, double SourceMillimetersPerUnit,
    IfcSpatialReference Project, IReadOnlyList<IfcImportedProduct> Products)
{
    public string CoordinateUnit => "mm";
    public string Representation => "Tessellation";
}

/// <summary>
/// Strict reader for the standalone IFC4/IFC4X3_ADD2 tessellated proxy subset.
/// It rejects rather than flattens unsupported geometry, transforms, metadata,
/// units, unknown entities or orphaned parts of the model.
/// </summary>
internal static class IfcTessellatedImport
{
    internal const int MaxBytes = 32 * 1024 * 1024;
    private const int MaxTriangles = 200000;
    private const int MaxProducts = 1000;
    private const int MaxEntities = 50000;
    private const int MaxValues = 3500000;
    private const int MaxList = 600000;
    private const int MaxDepth = 16;
    private static readonly string GuidAlphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_$";

    private static GeometryKernelException Bad(string message) => new("invalid_ifc", message);
    private static GeometryKernelException Unsupported(string message) => new("unsupported_ifc", message);
    private static GeometryKernelException Budget(string message) => new("geometry_budget_exceeded", message);
    private static void Require(bool condition, string message)
    { if (!condition) throw Bad(message); }
    private static void Support(bool condition, string message)
    { if (!condition) throw Unsupported(message); }

    public static IfcImportedModel Read(Stream source)
    {
        if (source == null || !source.CanRead) throw new ArgumentException("Readable IFC source required.");
        // Limit nonseekable inputs as well as ordinary files. The parser never opens paths.
        if (source.CanSeek && source.Length-source.Position > MaxBytes) throw Budget("IFC exceeds 32 MiB.");
        using var bytes = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            int remaining = MaxBytes-(int)bytes.Length;
            int count = source.Read(buffer,0,Math.Min(buffer.Length, remaining+1));
            if (count == 0) break;
            if (count > remaining) throw Budget("IFC exceeds 32 MiB.");
            bytes.Write(buffer,0,count);
        }
        return Read(bytes.ToArray());
    }

    public static IfcImportedModel Read(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) throw Bad("Empty IFC.");
        if (bytes.Length > MaxBytes) throw Budget("IFC exceeds 32 MiB.");
        foreach (byte b in bytes)
            Support(b is >= 32 and <= 126 or 9 or 10 or 13, "Only ASCII Part 21 with STEP Unicode escapes is supported.");
        var parser = new Parser(Encoding.ASCII.GetString(bytes));
        var (schema, entities) = parser.Read();
        return new Reader(schema, entities).Read();
    }

    private enum Kind { Null, Omitted, Reference, Integer, Real, Text, Enum, List, Typed }
    private readonly record struct Value(Kind Kind, double Number = 0, object? Data = null)
    {
        public int Ref => Kind == Kind.Reference ? (int)Number : throw Bad("Expected IFC entity reference.");
        public string Text => Kind == Kind.Text ? (string)Data! : throw Bad("Expected IFC text.");
        public string? OptionalText => Kind == Kind.Null ? null : Text;
        public string Enum => Kind == Kind.Enum ? (string)Data! : throw Bad("Expected IFC enumeration.");
        public string? OptionalEnum => Kind == Kind.Null ? null : Enum;
        public Value[] Items => Kind == Kind.List ? (Value[])Data! : throw Bad("Expected IFC aggregate.");
        public double Real => Kind is Kind.Integer or Kind.Real ? Number : throw Bad("Expected finite IFC number.");
        public int Integer => Kind == Kind.Integer && Number >= int.MinValue && Number <= int.MaxValue
            ? (int)Number : throw Bad("Expected IFC integer.");
        public bool Null => Kind == Kind.Null;
        public (string Type, Value[] Values) Typed => Kind == Kind.Typed
            ? ((string, Value[]))Data! : throw Bad("Expected typed IFC property.");
    }
    private sealed record Entity(int Id, string Type, Value[] Args);

    private sealed class Parser
    {
        private readonly string text;
        private int position, valueCount;
        public Parser(string text) => this.text = text;
        private bool Done => position >= text.Length;
        private char Peek => Done ? '\0' : text[position];
        private static bool Digit(char c) => c is >= '0' and <= '9';
        private static bool Letter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
        private void Space()
        {
            while (!Done)
            {
                if (char.IsWhiteSpace(Peek)) { position++; continue; }
                if (Peek == '/' && position+1 < text.Length && text[position+1]=='*')
                {
                    int end = text.IndexOf("*/",position+2,StringComparison.Ordinal);
                    if (end < 0) throw Bad("Unclosed STEP comment.");
                    position=end+2; continue;
                }
                break;
            }
        }
        private bool Take(char c) { Space(); if (Peek != c) return false; position++; return true; }
        private void Expect(char c) { if (!Take(c)) throw Bad("Malformed IFC delimiter."); }
        private string Word()
        {
            Space();
            int start=position;
            Require(Letter(Peek), "Expected IFC keyword.");
            while (Letter(Peek) || Digit(Peek) || Peek is '_' or '-') position++;
            Require(position-start<=64,"IFC keyword too long.");
            return text[start..position].ToUpperInvariant();
        }
        private void Word(string expected) { Require(Word()==expected,"Unexpected IFC section or keyword."); }
        private int Identifier()
        {
            Space(); int start=position;
            while (Digit(Peek)) position++;
            Require(position-start is >0 and <=10 && int.TryParse(text[start..position],NumberStyles.None,CultureInfo.InvariantCulture,out int _),
                "Invalid IFC entity identifier.");
            int id=int.Parse(text[start..position],CultureInfo.InvariantCulture);
            Require(id>0,"Invalid IFC entity identifier.");
            return id;
        }
        private string ReadText()
        {
            // STEP strings: doubled quotes and Unicode X2/X4 blocks.
            Expect('\''); var builder=new StringBuilder();
            while (!Done)
            {
                char c=text[position++];
                if (c=='\'')
                {
                    if (Peek=='\'') { position++; builder.Append('\''); }
                    else
                    {
                        string result=builder.ToString();
                        for(int i=0;i<result.Length;i++)
                        {
                            if(char.IsHighSurrogate(result[i]))
                            { Require(i+1<result.Length&&char.IsLowSurrogate(result[++i]),"Invalid IFC Unicode pair."); }
                            else Require(!char.IsLowSurrogate(result[i]),"Invalid IFC Unicode pair.");
                        }
                        return result;
                    }
                }
                else if (c=='\\')
                {
                    if (Peek=='\\') { position++; builder.Append('\\'); }
                    else
                    {
                        bool x2=text.AsSpan(position).StartsWith("X2\\",StringComparison.Ordinal);
                        bool x4=text.AsSpan(position).StartsWith("X4\\",StringComparison.Ordinal);
                        Support(x2||x4,"Unsupported STEP string escape.");
                        position+=3;
                        int end=text.IndexOf("\\X0\\",position,StringComparison.Ordinal);
                        int width=x2?4:8;
                        Require(end>=position && end>position && (end-position)%width==0,"Malformed STEP Unicode escape.");
                        if(end-position>8192)throw Budget("IFC string escape too long.");
                        for(;position<end;position+=width)
                        {
                            Require(uint.TryParse(text.AsSpan(position,width),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint cp),"Malformed STEP Unicode hex.");
                            if(x2) builder.Append((char)cp);
                            else
                            {
                                Require(cp<=0x10ffff && cp is not (>=0xd800 and <=0xdfff),"Invalid STEP Unicode scalar.");
                                builder.Append(char.ConvertFromUtf32((int)cp));
                            }
                        }
                        position+=4;
                    }
                }
                else { Require(c>=' ',"Invalid raw IFC string control character."); builder.Append(c); }
                if(builder.Length>1024)throw Budget("IFC text exceeds 1024 UTF-16 code units.");
            }
            throw Bad("Unterminated IFC string.");
        }
        private Value ReadValue(int depth)
        {
            if (++valueCount > MaxValues || depth > MaxDepth) throw Budget("IFC token or nesting budget exceeded.");
            Space();
            if (Take('$')) return new(Kind.Null);
            if (Take('*')) return new(Kind.Omitted);
            if (Take('#')) return new(Kind.Reference, Identifier());
            if (Peek=='\'') return new(Kind.Text,Data:ReadText());
            if (Peek=='(') return new(Kind.List,Data:ReadList(depth+1));
            if (Peek=='.' && position+1<text.Length && Letter(text[position+1]))
            { position++; string enumeration=Word(); Expect('.'); return new(Kind.Enum,Data:enumeration); }
            if(Letter(Peek))
            { string type=Word(); return new(Kind.Typed,Data:(type,ReadList(depth+1))); }
            int start=position;
            if(Peek is '+' or '-')position++;
            while(Digit(Peek))position++;
            bool real=false;
            if(Peek=='.'){real=true;position++;while(Digit(Peek))position++;}
            if(Peek is 'E' or 'e')
            {real=true;position++;if(Peek is '+' or '-')position++;while(Digit(Peek))position++;}
            Require(position-start is >0 and <=64,"Invalid IFC number.");
            Require(double.TryParse(text.AsSpan(start,position-start),NumberStyles.Float,CultureInfo.InvariantCulture,out double value)
                && double.IsFinite(value),"Non-finite or invalid IFC number.");
            if(!real)Require(Math.Truncate(value)==value,"Invalid integer IFC number.");
            return new(real?Kind.Real:Kind.Integer,value);
        }
        private Value[] ReadList(int depth)
        {
            if(depth>MaxDepth)throw Budget("IFC nesting limit exceeded.");
            Expect('('); var result=new List<Value>();
            if(Take(')'))return result.ToArray();
            do
            {
                if(result.Count>=MaxList)throw Budget("IFC aggregate limit exceeded.");
                result.Add(ReadValue(depth));
            }while(Take(','));
            Expect(')');return result.ToArray();
        }
        public (string,Dictionary<int,Entity>) Read()
        {
            Word("ISO-10303-21");Expect(';');Word("HEADER");Expect(';');
            string? schema=null;var header=new HashSet<string>(StringComparer.Ordinal);
            while(true)
            {
                string keyword=Word();
                if(keyword=="ENDSEC"){Expect(';');break;}
                Support(keyword is "FILE_DESCRIPTION" or "FILE_NAME" or "FILE_SCHEMA","Unsupported IFC header record.");
                Require(header.Add(keyword),"Duplicate IFC header record.");
                var values=ReadList(1);Expect(';');
                if(keyword=="FILE_SCHEMA")
                {
                    Require(values.Length==1&&values[0].Items.Length==1,"Exactly one IFC schema required.");
                    schema=values[0].Items[0].Text;
                }
            }
            Require(header.Count==3,"Incomplete IFC header.");
            Support(schema is "IFC4" or "IFC4X3_ADD2","Only IFC4 and IFC4X3_ADD2 are supported.");
            Word("DATA");Expect(';');
            var entities=new Dictionary<int,Entity>();
            while(Take('#'))
            {
                if(entities.Count>=MaxEntities)throw Budget("IFC entity budget exceeded.");
                int id=Identifier();Expect('=');string type=Word();var args=ReadList(1);Expect(';');
                Require(entities.TryAdd(id,new(id,type,args)),"Duplicate IFC entity identifier.");
            }
            Word("ENDSEC");Expect(';');Word("END-ISO-10303-21");Expect(';');Space();
            Require(Done,"Trailing IFC data is not supported.");
            Require(entities.Count>0,"No IFC entities.");
            return(schema!,entities);
        }
    }

    private sealed class Reader
    {
        private readonly string schema;
        private readonly Dictionary<int,Entity> entities;
        private readonly HashSet<int> used=new();
        private readonly HashSet<string> globalIds=new(StringComparer.Ordinal);
        private readonly Dictionary<int,int> parents=new();
        private readonly Dictionary<int,int> containment=new();
        private readonly Dictionary<int,List<Entity>> propertySets=new();
        private readonly Dictionary<int,IfcSpatialReference> spatial=new();
        private double millimeters;
        private int remainingTriangles=MaxTriangles;
        private int contextId, projectId;
        public Reader(string schema,Dictionary<int,Entity> entities){this.schema=schema;this.entities=entities;}
        private Entity Get(int id,string type)
        {
            Require(entities.TryGetValue(id,out Entity? e),"Dangling IFC entity reference.");
            Support(e!.Type==type,"Wrong or unsupported referenced IFC entity type.");
            used.Add(id);return e;
        }
        private Entity Ref(Value value,string type)=>Get(value.Ref,type);
        private Entity[] All(string type)=>entities.Values.Where(e=>e.Type==type).OrderBy(e=>e.Id).ToArray();
        private static Value[] Args(Entity e,int count)
        {Require(e.Args.Length==count,"Incorrect IFC entity arity.");return e.Args;}
        private static void Absent(params Value[] values)
        {Support(values.All(v=>v.Null),"Unsupported optional IFC attributes are present.");}
        private static void Nonempty(Value[] values)
        {Require(values.Length>0,"Empty IFC aggregate.");}
        private static void Root(Value[] a)
        {Absent(a[1]); _=a[2].OptionalText;_=a[3].OptionalText;}
        private string GlobalId(Value value)
        {
            string id=value.Text;
            Require(id.Length==22&&id[0] is >= '0' and <= '3'&&id.All(GuidAlphabet.Contains),"Invalid IFC GlobalId.");
            Require(globalIds.Add(id),"Duplicate IFC GlobalId.");
            return id;
        }
        private static string Name(Value value)=>value.OptionalText??"";
        private void IdentityAxis(Value reference)
        {
            var a=Args(Ref(reference,"IFCAXIS2PLACEMENT3D"),3);
            Absent(a[1],a[2]);var p=Args(Ref(a[0],"IFCCARTESIANPOINT"),1)[0].Items;
            Support(p.Length==3&&p.All(v=>v.Real==0),"Only origin/identity IFC placements are supported; do not silently discard a transform.");
        }
        private void Placement(Value reference,int? parent)
        {
            var a=Args(Ref(reference,"IFCLOCALPLACEMENT"),2);
            if(parent==null)Support(a[0].Null,"Unsupported IFC root placement.");
            else Support(!a[0].Null&&a[0].Ref==parent,"IFC placement must follow spatial parent.");
            IdentityAxis(a[1]);
        }
        private void Context(Value reference)
        {
            var e=Ref(reference,"IFCGEOMETRICREPRESENTATIONCONTEXT");
            contextId=e.Id;var a=Args(e,6);
            Support(a[0].Null&&a[1].Text=="Model"&&a[2].Integer==3,"Only 3D Model representation contexts are supported.");
            Require(a[3].Real>0,"Invalid IFC precision.");
            IdentityAxis(a[4]);Absent(a[5]);
        }
        private string Units(Value reference)
        {
            var list=Args(Ref(reference,"IFCUNITASSIGNMENT"),1)[0].Items;
            var kinds=new HashSet<string>(StringComparer.Ordinal);
            string? source=null;
            foreach(var entry in list)
            {
                var a=Args(Ref(entry,"IFCSIUNIT"),4);
                Require(a[0].Kind==Kind.Omitted,"Expected derived IFC SI dimensions.");
                string type=a[1].Enum;Require(kinds.Add(type),"Duplicate IFC unit kind.");
                string? prefix=a[2].OptionalEnum;string name=a[3].Enum;
                if(type=="LENGTHUNIT")
                {
                    Support(name=="METRE","Unsupported IFC length unit.");
                    (source,millimeters)=prefix switch{null=>("m",1000), "CENTI"=>("cm",10), "MILLI"=>("mm",1),
                        _=>throw Unsupported("Only m/cm/mm IFC length units supported.")};
                }
                else Support(type=="AREAUNIT"&&name=="SQUARE_METRE"&&prefix==null ||
                             type=="VOLUMEUNIT"&&name=="CUBIC_METRE"&&prefix==null,
                             "Unsupported IFC unit assignment.");
            }
            Require(source!=null,"IFC length unit missing.");return source!;
        }
        private IfcSpatialReference ReadSpatial(Entity e,string expectedParentType)
        {
            if(spatial.TryGetValue(e.Id,out var cached))return cached;
            int count=e.Type switch{"IFCSITE"=>14,"IFCBUILDING"=>12,"IFCBUILDINGSTOREY"=>10,_=>throw Unsupported("Unsupported IFC hierarchy type.")};
            var a=Args(Get(e.Id,e.Type),count);Root(a);Absent(a[4],a[6],a[7]);
            Support(a[8].Enum=="ELEMENT","Only ELEMENT spatial composition is supported.");
            if(e.Type=="IFCBUILDINGSTOREY")
                Support(a[9].Null||a[9].Real==0,"Only zero storey elevation with identity placement is supported.");
            else Absent(a.Skip(9).ToArray());
            Require(parents.TryGetValue(e.Id,out int parent),"Missing IFC spatial parent.");
            var parentEntity=Get(parent,expectedParentType);
            Placement(a[5],parentEntity.Type=="IFCPROJECT"?null:parentEntity.Args[5].Ref);
            var item=new IfcSpatialReference(GlobalId(a[0]),e.Type,Name(a[2]));spatial.Add(e.Id,item);return item;
        }
        private void Relationships()
        {
            foreach(var e in All("IFCRELAGGREGATES"))
            {
                var a=Args(Get(e.Id,e.Type),6);Root(a);_=GlobalId(a[0]);
                var children=a[5].Items;Nonempty(children);
                foreach(var child in children)
                    Require(parents.TryAdd(child.Ref,a[4].Ref),"Multiple IFC spatial parents.");
            }
            foreach(var e in All("IFCRELCONTAINEDINSPATIALSTRUCTURE"))
            {
                var a=Args(Get(e.Id,e.Type),6);Root(a);_=GlobalId(a[0]);
                var children=a[4].Items;Nonempty(children);
                foreach(var child in children)
                    Require(containment.TryAdd(child.Ref,a[5].Ref),"Multiple IFC product containers.");
            }
            foreach(var e in All("IFCRELDEFINESBYPROPERTIES"))
            {
                var a=Args(Get(e.Id,e.Type),6);Root(a);_=GlobalId(a[0]);
                var children=a[4].Items;Nonempty(children);
                var set=Ref(a[5],"IFCPROPERTYSET");
                foreach(var child in children)
                {
                    var target=Get(child.Ref,"IFCBUILDINGELEMENTPROXY");
                    if(!propertySets.TryGetValue(target.Id,out var list))propertySets[target.Id]=list=new();
                    Require(!list.Any(p=>p.Id==set.Id),"Duplicate IFC property set relationship.");
                    list.Add(set);
                }
            }
        }
        private readonly Dictionary<int,(string Name,IReadOnlyDictionary<string,IfcProperty> Values)> readPropertySets=new();
        private (string,IReadOnlyDictionary<string,IfcProperty>) ReadPropertySet(Entity e)
        {
            if(readPropertySets.TryGetValue(e.Id,out var cached))return cached;
            var a=Args(Get(e.Id,"IFCPROPERTYSET"),5);Root(a);_=GlobalId(a[0]);
            string name=a[2].Text;Require(name.Length>0,"Empty IFC property set name.");
            var properties=new Dictionary<string,IfcProperty>(StringComparer.Ordinal);
            var items=a[4].Items;Nonempty(items);
            if(items.Length>1000)throw Budget("IFC property set too large.");
            foreach(var item in items)
            {
                var p=Args(Ref(item,"IFCPROPERTYSINGLEVALUE"),4);Absent(p[3]);_=p[1].OptionalText;
                string label=p[0].Text;
                var (type,values)=p[2].Typed;Require(values.Length==1,"Malformed IFC typed property.");
                string raw;
                if(type is "IFCLABEL" or "IFCTEXT" or "IFCIDENTIFIER")raw=values[0].Text;
                else if(type=="IFCBOOLEAN"){raw=values[0].Enum;Support(raw is "T" or "F","Unsupported IFC boolean.");raw=raw=="T"?"true":"false";}
                else if(type=="IFCINTEGER")raw=values[0].Integer.ToString(CultureInfo.InvariantCulture);
                else if(type=="IFCREAL")raw=values[0].Real.ToString("R",CultureInfo.InvariantCulture);
                else throw Unsupported("Only scalar untyped-unit IFC property values are supported.");
                Require(label.Length>0&&properties.TryAdd(label,new(type,raw)),"Duplicate or empty IFC property name.");
            }
            var value=(name,(IReadOnlyDictionary<string,IfcProperty>)new System.Collections.ObjectModel.ReadOnlyDictionary<string,IfcProperty>(properties));
            readPropertySets.Add(e.Id,value);return value;
        }
        private (GeometryMesh Mesh,bool Closed,GeometryBounds Bounds) Tessellated(Value reference)
        {
            var pds=Args(Ref(reference,"IFCPRODUCTDEFINITIONSHAPE"),3);
            _=pds[0].OptionalText;_=pds[1].OptionalText;
            var reps=pds[2].Items;Support(reps.Length==1,"Only one body representation per product is supported.");
            var rep=Args(Ref(reps[0],"IFCSHAPEREPRESENTATION"),4);
            Support(rep[0].Ref==contextId&&rep[1].Text=="Body"&&rep[2].Text=="Tessellation","Unsupported IFC representation.");
            var items=rep[3].Items;Support(items.Length==1,"Only a single triangulated faceset per body is supported.");
            var face=Args(Ref(items[0],"IFCTRIANGULATEDFACESET"),5);
            Absent(face[1],face[4]); // no explicit normals nor PnIndex indirection
            string? closedFlag=face[2].OptionalEnum;
            Support(closedFlag is null or "T" or "F" or "U","Unsupported IFC closed flag.");
            var pointList=Args(Ref(face[0],"IFCCARTESIANPOINTLIST3D"),schema=="IFC4"?1:2);
            if(schema!="IFC4")Absent(pointList[1]);
            var coords=pointList[0].Items;Nonempty(coords);
            var triangles=face[3].Items;Nonempty(triangles);
            if(triangles.Length>remainingTriangles || coords.Length>MaxTriangles*3)throw Budget("IFC triangle/vertex budget exceeded.");
            remainingTriangles-=triangles.Length;
            return BuildMesh(coords,triangles,closedFlag);
        }
        private (GeometryMesh,bool,GeometryBounds) BuildMesh(Value[] coords,Value[] triangles,string? closedFlag)
        {
            var vertices=new Point3[coords.Length];var usedVertices=new bool[coords.Length];
            for(int i=0;i<coords.Length;i++)
            {
                var p=coords[i].Items;Require(p.Length==3,"Malformed IFC coordinate.");
                double x=p[0].Real*millimeters,y=p[1].Real*millimeters,z=p[2].Real*millimeters;
                Require(double.IsFinite(x)&&double.IsFinite(y)&&double.IsFinite(z)&&
                    Math.Abs(x)<=1e12&&Math.Abs(y)<=1e12&&Math.Abs(z)<=1e12,"IFC coordinate is outside supported millimetre range.");
                vertices[i]=new(x,y,z);
            }
            var positions=new float[triangles.Length*9];var normals=new float[positions.Length];
            var indices=new uint[triangles.Length*3];var edgeCounts=new Dictionary<(int,int),(int Count,int Direction)>();
            var triangleKeys=new HashSet<(int,int,int)>();
            var low=new Point3(double.PositiveInfinity,double.PositiveInfinity,double.PositiveInfinity);
            var high=new Point3(double.NegativeInfinity,double.NegativeInfinity,double.NegativeInfinity);
            for(int i=0;i<triangles.Length;i++)
            {
                var t=triangles[i].Items;Require(t.Length==3,"IFC face is not triangular.");
                int a=t[0].Integer-1,b=t[1].Integer-1,c=t[2].Integer-1;
                Require((uint)a<vertices.Length&&(uint)b<vertices.Length&&(uint)c<vertices.Length&&a!=b&&b!=c&&c!=a,
                    "Invalid IFC triangle index.");
                int[] key={a,b,c};Array.Sort(key);Require(triangleKeys.Add((key[0],key[1],key[2])),"Duplicate IFC triangle.");
                var p=vertices[a];var q=vertices[b];var r=vertices[c];
                // Compute normals from the actual float mesh that will be returned;
                // reject rather than collapse a geometrically tiny face on conversion.
                double ux=(float)q.X-(double)(float)p.X,uy=(float)q.Y-(double)(float)p.Y,uz=(float)q.Z-(double)(float)p.Z;
                double vx=(float)r.X-(double)(float)p.X,vy=(float)r.Y-(double)(float)p.Y,vz=(float)r.Z-(double)(float)p.Z;
                double nx=uy*vz-uz*vy,ny=uz*vx-ux*vz,nz=ux*vy-uy*vx;
                double length=Math.Sqrt(nx*nx+ny*ny+nz*nz);Require(double.IsFinite(length)&&length>0,"IFC triangle degenerates at mesh precision.");
                int[] source={a,b,c};
                for(int j=0;j<3;j++)
                {
                    int k=source[j],o=9*i+3*j;var v=vertices[k];usedVertices[k]=true;
                    positions[o]=(float)v.X;positions[o+1]=(float)v.Y;positions[o+2]=(float)v.Z;
                    normals[o]=(float)(nx/length);normals[o+1]=(float)(ny/length);normals[o+2]=(float)(nz/length);
                    indices[3*i+j]=(uint)(3*i+j);
                    low=new(Math.Min(low.X,v.X),Math.Min(low.Y,v.Y),Math.Min(low.Z,v.Z));
                    high=new(Math.Max(high.X,v.X),Math.Max(high.Y,v.Y),Math.Max(high.Z,v.Z));
                }
                AddEdge(a,b);AddEdge(b,c);AddEdge(c,a);
            }
            Require(usedVertices.All(v=>v),"Unused IFC coordinates are not supported.");
            bool closed=edgeCounts.Values.All(e=>e.Count==2&&e.Direction==0);
            Require((closedFlag!="T"||closed)&&(closedFlag!="F"||!closed),"IFC Closed flag contradicts oriented mesh topology.");
            return(new GeometryMesh(positions,normals,indices),closed,new(low,high));
            void AddEdge(int a,int b)
            {
                var edge=(Math.Min(a,b),Math.Max(a,b));edgeCounts.TryGetValue(edge,out var e);
                edgeCounts[edge]=(e.Count+1,e.Direction+(a<b?1:-1));
            }
        }
        public IfcImportedModel Read()
        {
            var roots=All("IFCPROJECT");Require(roots.Length==1,"Exactly one IFC project required.");
            var project=Get(roots[0].Id,"IFCPROJECT");projectId=project.Id;
            var a=Args(project,9);Root(a);Absent(a[4],a[5],a[6]);
            var projectRef=new IfcSpatialReference(GlobalId(a[0]),project.Type,Name(a[2]));
            var contexts=a[7].Items;Support(contexts.Length==1,"Only one project representation context supported.");
            Context(contexts[0]);string unit=Units(a[8]);
            Relationships();
            var sites=All("IFCSITE");var buildings=All("IFCBUILDING");var storeys=All("IFCBUILDINGSTOREY");
            Require(sites.Length>0&&buildings.Length>0&&storeys.Length>0,"Incomplete IFC spatial hierarchy.");
            foreach(var site in sites)ReadSpatial(site,"IFCPROJECT");
            foreach(var building in buildings)ReadSpatial(building,"IFCSITE");
            foreach(var storey in storeys)ReadSpatial(storey,"IFCBUILDING");
            Require(parents.Count==sites.Length+buildings.Length+storeys.Length,"Unsupported IFC aggregate relations.");
            var products=All("IFCBUILDINGELEMENTPROXY");
            Require(products.Length>0,"No supported IFC tessellated products.");
            if(products.Length>MaxProducts)throw Budget("IFC product budget exceeded.");
            Require(containment.Count==products.Length,"Unsupported IFC containment relations.");
            var results=new List<IfcImportedProduct>();
            foreach(var product in products)
            {
                var p=Args(Get(product.Id,product.Type),9);Root(p);
                string gid=GlobalId(p[0]);
                Require(containment.TryGetValue(product.Id,out int storeyId),"IFC product must be contained in a storey.");
                var storey=Get(storeyId,"IFCBUILDINGSTOREY");var building=Get(parents[storey.Id],"IFCBUILDING");var site=Get(parents[building.Id],"IFCSITE");
                Require(parents[site.Id]==projectId,"IFC hierarchy does not belong to project.");
                Placement(p[5],storey.Args[5].Ref);
                var (mesh,closed,bounds)=Tessellated(p[6]);
                var properties=new Dictionary<string,IReadOnlyDictionary<string,IfcProperty>>(StringComparer.Ordinal);
                if(propertySets.TryGetValue(product.Id,out var sets))
                    foreach(var set in sets){var (name,values)=ReadPropertySet(set);Require(properties.TryAdd(name,values),"Duplicate IFC property set name for product.");}
                results.Add(new(gid,product.Type,p[2].OptionalText,p[3].OptionalText,p[4].OptionalText,p[7].OptionalText,p[8].OptionalEnum,
                    Array.AsReadOnly(new[]{projectRef,spatial[site.Id],spatial[building.Id],spatial[storey.Id]}),
                    new System.Collections.ObjectModel.ReadOnlyDictionary<string,IReadOnlyDictionary<string,IfcProperty>>(properties),mesh,closed,bounds));
            }
            Support(used.Count==entities.Count,"IFC contains unsupported or unreferenced entities; refusing partial import.");
            return new(schema,unit,millimeters,projectRef,results.AsReadOnly());
        }
    }
}
