using System.Drawing;
using System.Globalization;
using Rhino;
using Rhino.Commands;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
using Rhino.UI;

namespace PrintGear;

public sealed partial class PrintSupportCommand
{
    private static double lastTrussBaseWidthMm;
    private static double lastTrussWidthMm = 10, lastTrussHeadMm = 3;

    private static Result RunTrussMode(RhinoDoc doc, double nozzle, double printThickness, double scale)
    {
        var width = new OptionDouble(lastTrussWidthMm*scale,true,doc.ModelAbsoluteTolerance);
        var baseWidth = new OptionDouble(lastTrussBaseWidthMm*scale,true,0);
        var head = new OptionDouble(lastTrussHeadMm*scale,true,doc.ModelAbsoluteTolerance);
        using var options = new GetOption();
        options.SetCommandPrompt("第 3 層：設定桁架參數（中空三角管，尖端至少 60°）；尺寸採文件單位，Enter 選取量體");
        options.AcceptNothing(true);
        options.AddOptionDouble(new LocalizeStringPair("TrussWidth","桁架寬度"),ref width);
        options.AddOptionDouble(new LocalizeStringPair("BaseWidth","底部桁架寬度"),ref baseWidth);
        options.AddOptionDouble(new LocalizeStringPair("HeadLength","尖端長度"),ref head);
        while (true)
        {
            var parameterResult=options.Get();
            if(parameterResult==GetResult.Cancel)return Result.Cancel;
            if(parameterResult==GetResult.Nothing)break;
            if(parameterResult!=GetResult.Option)return Result.Failure;
        }

        using var selection = new GetObject();
        selection.SetCommandPrompt("選取需要支撐的封閉量體（支撐底部對齊整個量體最低 Z）");
        selection.GeometryFilter = ObjectType.Brep | ObjectType.Surface | ObjectType.Extrusion;
        selection.SubObjectSelect = false;
        var selectionResult = selection.Get();
        if (selectionResult != GetResult.Object)
        {
            if (selectionResult != GetResult.Cancel)
                RhinoApp.WriteLine($"未取得量體（{selectionResult}），請重新執行並選取一個完整實體。");
            return selection.CommandResult();
        }
        var reference = selection.Object(0);
        using var target = reference.Brep()?.DuplicateBrep();
        if (target is null)
        { RhinoApp.WriteLine("無法讀取量體，請選完整的多重曲面或擠出物件。"); return Result.Failure; }
        if (!target.IsValid)
        {
            // Imported closed solids may have inconsistent trim direction flags.
            // Repair only our duplicate; never alter the user's source object.
            if (!target.Repair(doc.ModelAbsoluteTolerance) || !target.IsValid)
            {
                target.IsValidWithLog(out var reason);
                RhinoApp.WriteLine($"量體副本無法修復：{reason} 請使用 Check 檢查物件。");
                return Result.Failure;
            }
            RhinoApp.WriteLine("已修復支撐計算用副本的幾何資料；原始量體未修改。");
        }
        if (!target.IsSolid)
        { RhinoApp.WriteLine("所選量體未封閉，請使用 ShowEdges 檢查裸邊。"); return Result.Failure; }
        if (target.SolidOrientation == BrepSolidOrientation.Inward) target.Flip();
        using var point = new GetPoint();
        point.SetCommandPrompt("在量體側面、下懸面或其邊線上點選支撐接觸點");
        // Some valid trimmed polysurfaces cannot be used as a native point
        // constraint. Keep a mesh alive for picking, then project onto the exact Brep.
        using var pickMesh = new Mesh();
        var meshPicking = !point.Constrain(target,-1,-1,false);
        if (meshPicking)
        {
            var pieces = Mesh.CreateFromBrep(target, MeshingParameters.Default);
            if (pieces is not null)
                foreach (var piece in pieces) { pickMesh.Append(piece); piece.Dispose(); }
            if (!pickMesh.IsValid || pickMesh.Vertices.Count == 0 || !point.Constrain(pickMesh,false))
            {
                RhinoApp.WriteLine("無法建立此量體的接觸點選取約束；請提供模型以檢查曲面結構。");
                return Result.Failure;
            }
            RhinoApp.WriteLine("已改用網格輔助選點，接觸點會投影回原始實體表面。");
        }
        Point3d ContactPoint() => meshPicking ? target.ClosestPoint(point.Point()) : point.Point();
        point.Get();
        if (point.CommandResult() != Result.Success) return point.CommandResult();
        var contact=ContactPoint();
        var reselectOption=options.AddOption(new LocalizeStringPair("ReselectPoint","重新選點"));
        options.SetCommandPrompt("預覽桁架支撐；中空三角管，尖端至少 60°，可調整桁架參數，Enter 建立，Esc 取消");
        var preview = new TrussPreview();
        var cancelled = false;
        void Escape(object? sender,EventArgs args) => cancelled = true;
        RhinoApp.EscapeKeyPressed += Escape;
        try
        {
            while(true)
            {
                cancelled = false;
                preview.Enabled=false;
                preview.Solid?.Dispose(); preview.Solid=null;
                var p=new TrussSupportParameters(nozzle,printThickness,head.CurrentValue,width.CurrentValue,0,baseWidth.CurrentValue,3*scale,scale);
                try
                {
                    preview.Solid=TrussSupportBuilder.BuildAtContact(target,contact,p,doc.ModelAbsoluteTolerance,out contact,() => {
                        RhinoApp.Wait(); if(cancelled)throw new OperationCanceledException();
                    });
                }
                catch(OperationCanceledException) { return Result.Cancel; }
                catch(Exception e) { RhinoApp.WriteLine("無有效預覽："+e.Message); }
                preview.Enabled=preview.Solid is not null;
                doc.Views.Redraw();
                var result=options.Get();
                if(result==GetResult.Cancel)return Result.Cancel;
                if(result==GetResult.Option)
                {
                    if(options.OptionIndex()==reselectOption)
                    {
                        preview.Enabled=false;doc.Views.Redraw();
                        point.Get();
                        if(point.CommandResult()!=Result.Success)return point.CommandResult();
                        contact=ContactPoint();
                    }
                    continue;
                }
                if(result!=GetResult.Nothing)return Result.Failure;
                if(preview.Solid is null)continue;
                using var attributes=new ObjectAttributes { Name="PrintSupport_Truss",LayerIndex=doc.Layers.CurrentLayerIndex };
                attributes.SetUserString("PrintSupport.Type","Truss");
                attributes.SetUserString("PrintSupport.TrussStyle","HollowTriangularTube");
                attributes.SetUserString("PrintSupport.TipMinAngleDegrees","60");
                attributes.SetUserString("PrintSupport.TipShape","ConeWithHemisphericalTip");
                attributes.SetUserString("PrintSupport.TargetId",reference.ObjectId.ToString());
                void Put(string name,double value) => attributes.SetUserString("PrintSupport."+name,(value/scale).ToString("R",CultureInfo.InvariantCulture));
                Put("NozzleSizeMm",nozzle); Put("PrintThicknessMm",printThickness);
                Put("TipDiameterMm",p.TipSide);Put("WallThicknessMm",p.WallThickness);Put("TipPenetrationMm",p.TipPenetration);
                Put("TrussWidthMm",p.Width);Put("HeadLengthMm",p.HeadLength);
                attributes.SetUserString("PrintSupport.BottomOpening","Open");
                Put("BaseWidthInputMm",p.BaseWidth);Put("BaseWidthMm",p.EffectiveBaseWidth);
                Put("BaseZMm",target.GetBoundingBox(true).Min.Z);
                Put("ContactXMm",contact.X);Put("ContactYMm",contact.Y);Put("ContactZMm",contact.Z);
                if(doc.Objects.AddBrep(preview.Solid,attributes)==Guid.Empty)return Result.Failure;
                lastTrussBaseWidthMm=p.BaseWidth/scale;
                lastTrussWidthMm=p.Width/scale;lastTrussHeadMm=p.HeadLength/scale;
                RhinoApp.WriteLine("已建立封閉桁架支撐；底部對齊所選量體最低 Z，原量體保留。");
                return Result.Success;
            }
        }
        finally
        {
            RhinoApp.EscapeKeyPressed -= Escape;
            preview.Enabled=false;preview.Solid?.Dispose();doc.Views.Redraw();
        }
    }

    private sealed class TrussPreview : DisplayConduit
    {
        public Brep? Solid { get; set; }
        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
        { if(Solid is not null)e.IncludeBoundingBox(Solid.GetBoundingBox(false)); }
        protected override void PostDrawObjects(DrawEventArgs e)
        {
            if(Solid is null)return;
            using var material=new DisplayMaterial(Color.DarkOrange,.25);
            e.Display.DrawBrepShaded(Solid,material);e.Display.DrawBrepWires(Solid,Color.OrangeRed,1);
        }
    }
}
