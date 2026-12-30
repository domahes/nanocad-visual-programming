using System;
using System.IO;
using System.Linq;
using System.Text;
using Graph.Cli;
using Graph.Core;

namespace Graph.Cli.Tests;
internal static class IfcImportTests
{
    // Fixture produced by the standalone NVP IFC4 tessellated exporter.
    private static readonly string Fixture = @"ISO-10303-21;
HEADER;
FILE_DESCRIPTION(('ViewDefinition [ReferenceView]'),'2;1');
FILE_NAME('nvp.ifc','2026-12-30T06:05:40',('NVP'),('NVP'),'nanoCAD Visual Programming','NVP','');
FILE_SCHEMA(('IFC4'));
ENDSEC;
DATA;
#1=IFCCARTESIANPOINT((0.,0.,0.));
#2=IFCAXIS2PLACEMENT3D(#1,$,$);
#3=IFCGEOMETRICREPRESENTATIONCONTEXT($,'Model',3,0.000001,#2,$);
#4=IFCSIUNIT(*,.LENGTHUNIT.,.MILLI.,.METRE.);
#5=IFCSIUNIT(*,.AREAUNIT.,$,.SQUARE_METRE.);
#6=IFCSIUNIT(*,.VOLUMEUNIT.,$,.CUBIC_METRE.);
#7=IFCUNITASSIGNMENT((#4,#5,#6));
#8=IFCPROJECT('03e0iv9WG6JQveSLHEpPYA',$,'NVP project',$,$,$,$,(#3),#7);
#9=IFCLOCALPLACEMENT($,#2);
#10=IFCSITE('2_1OQNVkCxG9W3ePM5g9o$',$,'Site',$,$,#9,$,$,.ELEMENT.,$,$,$,$,$);
#11=IFCLOCALPLACEMENT(#9,#2);
#12=IFCBUILDING('11vTkLuEYLIeNd_2ZiGD2G',$,'Building',$,$,#11,$,$,.ELEMENT.,$,$,$);
#13=IFCLOCALPLACEMENT(#11,#2);
#14=IFCBUILDINGSTOREY('3dOUFiDW6yGwI5ghljaihC',$,'Storey',$,$,#13,$,$,.ELEMENT.,0.);
#15=IFCRELAGGREGATES('2bXl_VdhQ7Hxtobg5xy$aY',$,$,$,#8,(#10));
#16=IFCRELAGGREGATES('08L1LovPxJIeu2REixWprL',$,$,$,#10,(#12));
#17=IFCRELAGGREGATES('3lwiuwWCpJHQiIrbUjtR0Q',$,$,$,#12,(#14));
#18=IFCCARTESIANPOINTLIST3D(((0.,30.,0.),(20.,30.,0.),(20.,0.,0.),(0.,0.,0.),(0.,0.,40.),(20.,0.,40.),(20.,30.,40.),(0.,30.,40.)));
#19=IFCTRIANGULATEDFACESET(#18,$,.T.,((1,2,3),(1,3,4),(5,6,7),(5,7,8),(4,3,6),(4,6,5),(3,2,7),(3,7,6),(2,1,8),(2,8,7),(1,4,5),(1,5,8)),$);
#20=IFCSHAPEREPRESENTATION(#3,'Body','Tessellation',(#19));
#21=IFCPRODUCTDEFINITIONSHAPE($,$,(#20));
#22=IFCLOCALPLACEMENT(#13,#2);
#23=IFCBUILDINGELEMENTPROXY('37GNgd8Sr_GAm9kok1Sgxl',$,'Recipe',$,$,#22,#21,$,.NOTDEFINED.);
#24=IFCRELCONTAINEDINSPATIALSTRUCTURE('36E873sX2DGxP6bCdx7RlO',$,$,$,(#23),#14);
#25=IFCPROPERTYSINGLEVALUE('OutputId',$,IFCLABEL('Recipe'),$);
#26=IFCPROPERTYSINGLEVALUE('GeometryRepresentation',$,IFCLABEL('Tessellation'),$);
#27=IFCPROPERTYSINGLEVALUE('SourceFidelity',$,IFCLABEL('Analytic'),$);
#28=IFCPROPERTYSINGLEVALUE('Kernel',$,IFCLABEL('basic 1'),$);
#29=IFCPROPERTYSINGLEVALUE('SceneMillimetersPerUnit',$,IFCLABEL('10.'),$);
#30=IFCPROPERTYSET('2UHQzRhz0tHRUkSCgtLFwU',$,'NVP_Geometry',$,(#25,#26,#27,#28,#29));
#31=IFCRELDEFINESBYPROPERTIES('2fkLZEqwTyIezPIRlo4Lq$',$,$,$,(#23),#30);
ENDSEC;
END-ISO-10303-21;
".Replace("\r\n", "\n");
    private static string Ifc43=>Fixture.Replace("FILE_SCHEMA(('IFC4'))","FILE_SCHEMA(('IFC4X3_ADD2'))")
        .Replace("(0.,30.,40.)));","(0.,30.,40.)),$);");
    private static void Check(bool result,string message){if(!result)throw new Exception(message);}
    private static IfcImportedModel Read(string text)=>IfcTessellatedImport.Read(Encoding.ASCII.GetBytes(text));
    private static IfcIdsReport Ids(IfcImportedModel model,string text)
    {using var stream=new MemoryStream(Encoding.UTF8.GetBytes(text));return IfcIdsChecks.Check(model,stream);}
    private static void Reject(Action action,string expected)
    {
        try{action();throw new Exception("Expected rejection: "+expected);}
        catch(GeometryKernelException e){Check(e.Code==expected,$"Expected {expected}, got {e.Code}: {e.Message}");}
    }
    private static string Spec(string value="Recipe",string required="required",string version="IFC4 IFC4X3_ADD2",
        string minimum="1",string maximum="unbounded",string property="OutputId")=>
        "<ids xmlns='http://standards.buildingsmart.org/IDS'><info><title>NVP</title></info><specifications>"+
        $"<specification name='Metadata' ifcVersion='{version}'><applicability minOccurs='{minimum}' maxOccurs='{maximum}'>"+
        "<entity><name><simpleValue>IFCBUILDINGELEMENTPROXY</simpleValue></name></entity></applicability>"+
        $"<requirements><property dataType='IFCLABEL' cardinality='{required}'><propertySet><simpleValue>NVP_Geometry</simpleValue></propertySet>"+
        $"<baseName><simpleValue>{property}</simpleValue></baseName><value><simpleValue>{value}</simpleValue></value></property>"+
        "</requirements></specification></specifications></ids>";

    public static void Run()
    {
        foreach(var fixture in new[]{Fixture,Ifc43})
        {
            var model=Read(fixture);var body=model.Products.Single();
            Check(model.SourceMillimetersPerUnit==1&&model.CoordinateUnit=="mm","IFC units");
            Check(body.Mesh.TriangleCount==12&&body.Mesh.Indices.Count==36&&body.Closed,"IFC mesh/closure");
            Check(body.Bounds.Minimum==new Point3(0,0,0)&&body.Bounds.Maximum==new Point3(20,30,40),"IFC bounds");
            Check(body.SpatialPath.Select(p=>p.IfcType).SequenceEqual(new[]{"IFCPROJECT","IFCSITE","IFCBUILDING","IFCBUILDINGSTOREY"}),"IFC hierarchy");
            Check(body.PropertySets["NVP_Geometry"]["GeometryRepresentation"].Value=="Tessellation"&&
                body.PropertySets["NVP_Geometry"]["OutputId"].DataType=="IFCLABEL","IFC scalar metadata");
            Check(body.Fidelity==GeometryFidelity.Approximate,"Tessellation must not be labeled B-Rep");
            Check(Ids(model,Spec()).Passed,"IDS required property");
            Check(!Ids(model,Spec("wrong")).Passed,"IDS mismatch");
        }
        var changedUnits=Read(Fixture.Replace(".MILLI.,.METRE.",".CENTI.,.METRE."));
        Check(changedUnits.SourceMillimetersPerUnit==10&&changedUnits.Products.Single().Bounds.Maximum==new Point3(200,300,400),"IFC cm to mm");
        var names=Read(Fixture.Replace("'Recipe'","'A''B\\X2\\041F04400438043204350442\\X0\\'"));
        Check(names.Products.Single().Name=="A'BПривет"&&names.Products.Single().PropertySets["NVP_Geometry"]["OutputId"].Value=="A'BПривет","STEP Unicode and apostrophe");
        var model4=Read(Fixture);
        Check(Ids(model4,Spec("wrong",required:"optional",property:"Absent")).Passed,"IDS optional absent");
        Check(!Ids(model4,Spec("wrong",required:"optional")).Passed,"IDS optional present mismatch");
        Check(!Ids(model4,Spec(required:"prohibited")).Passed,"IDS prohibited match");
        Check(Ids(model4,Spec("wrong",required:"prohibited")).Passed,"IDS prohibited nonmatch");
        Check(!Ids(model4,Spec(version:"IFC4X3_ADD2")).Passed,"IDS schema mismatch is not a pass");
        Check(!Ids(model4,Spec(minimum:"2")).Passed,"IDS too few");
        Check(!Ids(model4,Spec(minimum:"0",maximum:"0")).Passed,"IDS too many");
        Reject(()=>Ids(model4,Spec().Replace("<simpleValue>Recipe</simpleValue>","<restriction/>")),"unsupported_ids");
        Reject(()=>Ids(model4,Spec().Replace("</entity></applicability>","</entity><material/></applicability>")),"unsupported_ids");
        Reject(()=>Ids(model4,"<!DOCTYPE ids [<!ENTITY x SYSTEM 'file:///etc/passwd'>]>"+Spec()),"invalid_ids");
        using(var oversized=new MemoryStream(new byte[1024*1024+1]))Reject(()=>IfcIdsChecks.Check(model4,oversized),"geometry_budget_exceeded");
        Reject(()=>Read(Fixture.Replace("FILE_SCHEMA(('IFC4'))","FILE_SCHEMA(('IFC2X3'))")),"unsupported_ifc");
        Reject(()=>Read(Fixture.Replace("#2=IFCAXIS2PLACEMENT3D(#1,$,$)","#2=IFCAXIS2PLACEMENT3D(#1,#1,$)")),"unsupported_ifc");
        Reject(()=>Read(Fixture.Replace("((0.,0.,0.))","((1.,0.,0.))")),"unsupported_ifc");
        Reject(()=>Read(Fixture.Replace(".MILLI.,.METRE.",".KILO.,.METRE.")),"unsupported_ifc");
        Reject(()=>Read(Fixture.Replace("IFCTRIANGULATEDFACESET(#18","IFCTRIANGULATEDFACESET(#999")),"invalid_ifc");
        Reject(()=>Read(Fixture.Replace("(1,2,3)","(1,2,99)")),"invalid_ifc");
        Reject(()=>Read(Fixture.Replace("(1,2,3)","(1,2,2)")),"invalid_ifc");
        Reject(()=>Read(Fixture.Replace(",(1,5,8)","")),"invalid_ifc");
        Reject(()=>Read(Fixture.Replace("IFCTRIANGULATEDFACESET(#18,$,.T.","IFCTRIANGULATEDFACESET(#18,$,.F.")),"invalid_ifc");
        Reject(()=>Read(Fixture.Replace("'Body','Tessellation'","'Body','SweptSolid'")),"unsupported_ifc");
        Reject(()=>Read(Fixture.Replace("IFCLABEL('Recipe')","IFCLENGTHMEASURE(42.)")),"unsupported_ifc");
        Reject(()=>Read(Fixture.Replace("IFCCARTESIANPOINTLIST3D(((0.,30.,0.)","IFCCARTESIANPOINTLIST3D(((1E999,30.,0.)")),"invalid_ifc");
        Reject(()=>Read(Fixture.Replace("ENDSEC;\nEND-ISO", "#999=IFCUNKNOWN($);\nENDSEC;\nEND-ISO")),"unsupported_ifc");
        Reject(()=>Read(Fixture.Replace("ENDSEC;\nEND-ISO", "#1=IFCUNKNOWN($);\nENDSEC;\nEND-ISO")),"invalid_ifc");
        Reject(()=>Read(Fixture.Replace("IFCAXIS2PLACEMENT3D(#1,$,$)","IFCAXIS2PLACEMENT3D("+new string('(',18)+"1"+new string(')',18)+",$,$)")),"geometry_budget_exceeded");
        Reject(()=>IfcTessellatedImport.Read(new byte[IfcTessellatedImport.MaxBytes+1]),"geometry_budget_exceeded");
    }
}
