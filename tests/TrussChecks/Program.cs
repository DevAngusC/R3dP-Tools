using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PrintGear;
using Rhino;
using Rhino.Geometry;
using Rhino.FileIO;
using Rhino.Runtime.InProcess;

internal static class Program
{
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] private static extern bool SetDllDirectory(string path);
    [STAThread] private static int Main()
    {
        var system = Environment.GetEnvironmentVariable("RHINO_SYSTEM_DIR") ?? @"C:\Program Files\Rhino 8\System";
        SetDllDirectory(system);
        AppDomain.CurrentDomain.AssemblyResolve += (_,e) => {
            var file = Path.Combine(system,"netcore",new AssemblyName(e.Name).Name+".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        try { return Run(); } catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
    [MethodImpl(MethodImplOptions.NoInlining)] private static int Run()
    {
        using var core = new RhinoCore(new[] { "/NOSPLASH" },WindowStyle.NoWindow);
        var results=new List<string>();
        foreach(var scale in new[]{1.0,1.0/25.4})
        foreach(var side in new[]{false,true})
        foreach(var width in new[]{10.0,14.0})
        foreach(var baseFactor in new[]{1.0,2.0})
        {
            var name=$"scale={scale} side={side} width={width} base={baseFactor}";
            try {
                using var target=Brep.CreateFromBox(new BoundingBox(-20,-20,0,20,20,100));
                var contact=side?new Point3d(20,0,80):new Point3d(0,0,0);
                if(!side){target.Translate(0,0,80);using var leg=Brep.CreateFromBox(new BoundingBox(-20,-20,0,-18,20,90));var merged=Brep.CreateBooleanUnion(new[]{target,leg},.001);target.Dispose();targetHolder=merged[0];}
                var actual=side?target:targetHolder!;
                actual.Transform(Transform.Scale(Point3d.Origin,scale));
                contact=side?new Point3d(20*scale,0,80*scale):new Point3d(0,0,80*scale);
                var normal=side?Vector3d.XAxis:-Vector3d.ZAxis;
                var p=new TrussSupportParameters(.4*scale,.2*scale,3*scale,width*scale,0,width*baseFactor*scale,3*scale,scale);
                using var result=TrussSupportBuilder.Build(actual,contact,normal,p,.001*scale);
                if(!result.IsValid||!result.IsSolid)throw new Exception("Not closed valid solid");
                if(Math.Abs(result.GetBoundingBox(true).Min.Z)>.002*scale)throw new Exception("Wrong base Z");
                var cx=contact.X+normal.X*(width/2+.8)*scale;
                var center=new Point3d(cx,0,20*scale);
                if(baseFactor==1){
                    var outerX=cx-width*scale/4;
                    if(!result.IsPointInside(new Point3d(outerX+.7*scale,0,20*scale),.0001*scale,true))throw new Exception("Missing continuous wall");
                    if(result.IsPointInside(new Point3d(outerX+.81*scale,0,20*scale),.0001*scale,true))throw new Exception("Wall exceeds two nozzle widths");
                    if(!result.IsPointInside(new Point3d(outerX+.79*scale,0,20*scale),.0001*scale,true))throw new Exception("Wall thinner than two nozzle widths");
                }
                if(result.IsPointInside(center,.0001*scale,true))throw new Exception("Cavity filled");
                if(result.IsPointInside(new Point3d(cx,0,.3*scale),.0001*scale,true))throw new Exception("Bottom opening blocked");
                if(result.GetConnectedComponents().Length>1)throw new Exception("Disconnected inner shell");
                if(!result.Faces.Any(f=>f.TryGetSphere(out var sphere,.00001*scale)&&Math.Abs(sphere.Radius-.25*scale)<.00001*scale))throw new Exception("Missing round tip");
                if(!result.IsPointInside(contact-normal*.01*scale,.0001*scale,true))throw new Exception("No contact overlap");
                using var mesh=new Mesh();foreach(var m in Mesh.CreateFromBrep(result,MeshingParameters.Default)){mesh.Append(m);m.Dispose();}mesh.Vertices.CombineIdentical(true,true);mesh.Weld(Math.PI);
                if(!mesh.IsClosed)throw new Exception("Export mesh open");
                results.Add("PASS "+name);
                if(scale==1&&width==10&&baseFactor==1){using var file=new File3dm();file.Objects.AddBrep(actual);file.Objects.AddBrep(result);file.Write($"artifacts/truss-checks/triangle-tube-{side}.3dm",8);}
            }catch(Exception e){results.Add("FAIL "+name+": "+e.Message);}
            finally {targetHolder?.Dispose();targetHolder=null;}
            Console.WriteLine(results[^1]);
        }
        File.WriteAllLines("artifacts/truss-checks/triangle-tube-checks.txt",results);
        return results.Any(r=>r.StartsWith("FAIL"))?1:0;
    }
    private static Brep? targetHolder;
}
