using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Graph.Core;

namespace Graph.Cli;
internal sealed record IfcIdsFinding(string Specification,string? GlobalId,string Requirement,string Message);
internal sealed record IfcIdsSpecificationResult(string Name,bool ApplicableToSchema,int MatchedProducts,int FailedChecks);
internal sealed record IfcIdsReport(bool Passed,string Scope,
    IReadOnlyList<IfcIdsSpecificationResult> Specifications,IReadOnlyList<IfcIdsFinding> Findings,bool FindingsTruncated);

/// <summary>Bounded subset of buildingSMART IDS 1.0, not full IDS certification.
/// Unsupported facets or complex constraints fail closed.</summary>
internal static class IfcIdsChecks
{
    private const int MaxBytes=1024*1024, MaxFindings=10000;
    private static readonly XNamespace Ns="http://standards.buildingsmart.org/IDS";
    private static readonly XNamespace Xsi="http://www.w3.org/2001/XMLSchema-instance";
    private static GeometryKernelException Bad(string message)=>new("invalid_ids",message);
    private static GeometryKernelException Unsupported(string message)=>new("unsupported_ids",message);
    private static GeometryKernelException Budget(string message)=>new("geometry_budget_exceeded",message);
    private static void Require(bool condition,string message){if(!condition)throw Bad(message);}
    private static void Support(bool condition,string message){if(!condition)throw Unsupported(message);}
    private sealed record Selector(string Entity,string? PredefinedType)
    {
        public bool Matches(IfcImportedProduct p)=>p.IfcType==Entity&&(PredefinedType==null||p.PredefinedType==PredefinedType);
    }
    private sealed record Requirement(string Kind,string? Set,string Name,string? Type,string? Expected,string Cardinality)
    {public string Label=>Set==null?Name:Set+"."+Name;}

    public static IfcIdsReport Check(IfcImportedModel model,Stream input)
    {
        if(model==null||input==null||!input.CanRead)throw new ArgumentException("IFC model and readable IDS source required.");
        if(input.CanSeek&&input.Length-input.Position>MaxBytes)throw Budget("IDS exceeds 1 MiB.");
        using var bytes=new MemoryStream();var buffer=new byte[16384];
        while(true)
        {
            int remaining=MaxBytes-(int)bytes.Length;
            int read=input.Read(buffer,0,Math.Min(buffer.Length,remaining+1));
            if(read==0)break;
            if(read>remaining)throw Budget("IDS exceeds 1 MiB.");
            bytes.Write(buffer,0,read);
        }
        XmlReaderSettings SafeSettings()=>new(){DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,
            MaxCharactersInDocument=MaxBytes,MaxCharactersFromEntities=0,IgnoreComments=true,IgnoreProcessingInstructions=true};
        XDocument doc;
        try
        {
            // Validate depth before building DOM; no DTD or URL resolution.
            bytes.Position=0;
            using(var preflight=XmlReader.Create(bytes,SafeSettings()))
                while(preflight.Read())if(preflight.Depth>16)throw Budget("IDS XML nesting limit exceeded.");
            bytes.Position=0;
            using var reader=XmlReader.Create(bytes,SafeSettings());doc=XDocument.Load(reader,LoadOptions.None);
        }
        catch(XmlException){throw Bad("Malformed or unsupported IDS XML (DTD forbidden).");}
        var root=doc.Root??throw Bad("Empty IDS XML.");
        Require(root.Name==Ns+"ids","IDS 1.0 namespace/root required.");
        Attributes(root,true);Children(root,"info","specifications");
        var info=One(root,"info");Attributes(info);Children(info,"title","copyright","version","description","author","date","purpose","milestone");
        _=Leaf(One(info,"title"));
        foreach(var node in info.Elements().Where(e=>e.Name!=Ns+"title"))_=Leaf(node);
        var specsNode=One(root,"specifications");Attributes(specsNode);Children(specsNode,"specification");
        var specs=specsNode.Elements().ToArray();
        Require(specs.Length>0,"IDS must contain at least one specification.");
        if(specs.Length>128)throw Budget("Too many IDS specifications.");
        var results=new List<IfcIdsSpecificationResult>();var findings=new List<IfcIdsFinding>();
        bool truncated=false;
        foreach(var spec in specs)
        {
            Attributes(spec,false,"name","ifcVersion","identifier","description","instructions");
            Children(spec,"applicability","requirements");
            string name=RequiredAttr(spec,"name");
            var versions=RequiredAttr(spec,"ifcVersion").Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            Require(versions.Length>0&&versions.All(v=>v is "IFC2X3" or "IFC4" or "IFC4X3_ADD2"),"Invalid IDS ifcVersion.");
            var app=One(spec,"applicability");Attributes(app,false,"minOccurs","maxOccurs");
            Children(app,"entity");
            var selector=ReadSelector(One(app,"entity"));
            int minimum=Occurs(app,"minOccurs",1,false),maximum=Occurs(app,"maxOccurs",1,true);
            Require(minimum<=maximum,"Invalid IDS applicability occurrence range.");
            var requirementsNode=Optional(spec,"requirements");
            var requirements=new List<Requirement>();
            if(requirementsNode!=null)
            {
                Attributes(requirementsNode,false,"description");Children(requirementsNode,"attribute","property","entity");
                foreach(var facet in requirementsNode.Elements())
                {
                    if(requirements.Count>=64)throw Budget("Too many IDS requirements in specification.");
                    if(facet.Name==Ns+"entity")
                    {
                        var req=ReadSelector(facet,true);
                        requirements.Add(new("entity",null,req.Entity,null,req.PredefinedType,"required"));
                        continue;
                    }
                    bool property=facet.Name==Ns+"property";
                    if(property)Attributes(facet,false,"dataType","cardinality","uri","instructions");
                    else Attributes(facet,false,"cardinality","instructions");
                    Children(facet,property?new[]{"propertySet","baseName","value"}:new[]{"name","value"});
                    string? set=property?Simple(One(facet,"propertySet")):null;
                    string baseName=Simple(One(facet,property?"baseName":"name"));
                    Require(baseName.Length>0&&(set==null||set.Length>0),"Empty IDS property/attribute name.");
                    if(!property)Support(baseName is "GlobalId" or "Name" or "Description" or "ObjectType" or "Tag" or "PredefinedType",
                        "Unsupported IDS attribute.");
                    string? dataType=property?Attr(facet,"dataType"):null;
                    Support(dataType is null or "IFCLABEL" or "IFCTEXT" or "IFCIDENTIFIER" or "IFCBOOLEAN" or "IFCINTEGER" or "IFCREAL",
                        "Unsupported IDS property type; no measure-unit conversion in this subset.");
                    var value=Optional(facet,"value");string? expected=value!=null?Simple(value):null;
                    string cardinality=Attr(facet,"cardinality")??"required";
                    Support(cardinality is "required" or "optional" or "prohibited","Unsupported IDS cardinality.");
                    requirements.Add(new(property?"property":"attribute",set,baseName,dataType,expected,cardinality));
                }
                Require(requirements.Count>0,"Empty IDS requirements section.");
            }
            bool applicable=versions.Contains(model.Schema,StringComparer.Ordinal);
            if(!applicable){results.Add(new(name,false,0,0));continue;}
            var matched=model.Products.Where(selector.Matches).ToArray();
            int failed=0;
            if(matched.Length<minimum||matched.Length>maximum)
                Add(null,"applicability",$"Expected {minimum}…{(maximum==int.MaxValue?"unbounded":maximum.ToString(CultureInfo.InvariantCulture))} matching products; got {matched.Length}.");
            foreach(var product in matched)
                foreach(var requirement in requirements)
                    if(!Satisfies(product,requirement))Add(product.GlobalId,requirement.Label,"IDS "+requirement.Cardinality+" facet not satisfied.");
            results.Add(new(name,true,matched.Length,failed));
            void Add(string? gid,string req,string message)
            {
                failed++;
                if(findings.Count<MaxFindings)findings.Add(new(name,gid,req,message));else truncated=true;
            }
        }
        bool passed=results.Any(r=>r.ApplicableToSchema)&&results.All(r=>r.FailedChecks==0);
        return new(passed,"IDS 1.0 subset: tessellated IfcBuildingElementProxy occurrence attributes and scalar properties only",
            results.AsReadOnly(),findings.AsReadOnly(),truncated);
    }
    private static bool Satisfies(IfcImportedProduct product,Requirement r)
    {
        if(r.Kind=="entity")return product.IfcType==r.Name&&(r.Expected==null||product.PredefinedType==r.Expected);
        string? actual=null,type=null;
        if(r.Kind=="property")
        {
            if(product.PropertySets.TryGetValue(r.Set!,out var set)&&set.TryGetValue(r.Name,out var value))
            {actual=value.Value;type=value.DataType;}
        }
        else actual=r.Name switch
        {
            "GlobalId"=>product.GlobalId,"Name"=>product.Name,"Description"=>product.Description,
            "ObjectType"=>product.ObjectType,"Tag"=>product.Tag,"PredefinedType"=>product.PredefinedType,
            _=>null
        };
        bool present=!string.IsNullOrEmpty(actual);
        bool matches=present&&(r.Type==null||r.Type==type)&&(r.Expected==null||Equal(actual!,r.Expected,type));
        return r.Cardinality switch
        {"required"=>matches,"optional"=>!present||matches,"prohibited"=>!matches,_=>false};
    }
    private static bool Equal(string actual,string expected,string? type)
    {
        if(type=="IFCBOOLEAN")return expected is "true" or "TRUE" or "1"?actual=="true":
            expected is "false" or "FALSE" or "0"?actual=="false":false;
        if(type=="IFCINTEGER")return int.TryParse(actual,NumberStyles.Integer,CultureInfo.InvariantCulture,out int a)&&
            int.TryParse(expected,NumberStyles.Integer,CultureInfo.InvariantCulture,out int b)&&a==b;
        if(type=="IFCREAL")return double.TryParse(actual,NumberStyles.Float,CultureInfo.InvariantCulture,out double x)&&
            double.TryParse(expected,NumberStyles.Float,CultureInfo.InvariantCulture,out double y)&&double.IsFinite(x)&&double.IsFinite(y)&&x==y;
        return string.Equals(actual,expected,StringComparison.Ordinal);
    }
    private static Selector ReadSelector(XElement element,bool requirement=false)
    {
        if(requirement)Attributes(element,false,"instructions");else Attributes(element);
        Children(element,"name","predefinedType");
        string name=Simple(One(element,"name"));
        Support(name=="IFCBUILDINGELEMENTPROXY","This IDS subset checks only the imported IFCBUILDINGELEMENTPROXY occurrence; inherited or other entity classes are unsupported.");
        var type=Optional(element,"predefinedType");
        return new(name,type==null?null:Simple(type));
    }
    private static int Occurs(XElement node,string name,int defaultValue,bool allowUnbounded)
    {
        string? value=Attr(node,name);if(value==null)return defaultValue;
        if(allowUnbounded&&value=="unbounded")return int.MaxValue;
        Require(int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out int result)&&result>=0,"Invalid IDS occurrence cardinality.");
        return result;
    }
    private static void Attributes(XElement node,bool allowSchemaLocation=false,params string[] names)
    {
        foreach(var a in node.Attributes())
        {
            if(a.IsNamespaceDeclaration)continue;
            if(allowSchemaLocation&&a.Name==Xsi+"schemaLocation")continue; // inert
            Support(a.Name.Namespace==XNamespace.None&&names.Contains(a.Name.LocalName,StringComparer.Ordinal),"Unsupported IDS attribute.");
            if(a.Value.Length>1024)throw Budget("IDS attribute too long.");
        }
    }
    private static string? Attr(XElement node,string name)=>node.Attribute(name)?.Value;
    private static string RequiredAttr(XElement node,string name)
    {string? value=Attr(node,name);Require(!string.IsNullOrWhiteSpace(value),"Missing required IDS attribute.");return value!;}
    private static void Children(XElement node,params string[] names)
    {
        Support(node.Elements().All(e=>e.Name.Namespace==Ns&&names.Contains(e.Name.LocalName,StringComparer.Ordinal)),
            "Unsupported IDS facet or complex restriction.");
        Require(node.Nodes().OfType<XText>().All(t=>string.IsNullOrWhiteSpace(t.Value)),"Unexpected IDS container text.");
    }
    private static XElement One(XElement node,string name)=>Optional(node,name)??throw Bad("Required IDS field missing.");
    private static XElement? Optional(XElement node,string name)
    {
        var values=node.Elements(Ns+name).Take(2).ToArray();
        Require(values.Length<=1,"Duplicate IDS field.");
        return values.SingleOrDefault();
    }
    private static string Leaf(XElement node)
    {
        Attributes(node);Support(!node.HasElements,"Unsupported complex IDS restriction.");
        string value=node.Value;if(value.Length>1024)throw Budget("IDS text too long.");
        return value;
    }
    private static string Simple(XElement node)
    {Attributes(node);Children(node,"simpleValue");return Leaf(One(node,"simpleValue"));}
}
