using Rhino;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;
namespace PrintGear;
internal readonly record struct TrussSupportParameters(
    double NozzleSize, double PrintThickness, double HeadLength,
    double Width, double RodDiameter = 0, double BaseWidth = 0, double FootHeight = 3, double MillimetersToDocument = 1)
{
    public double WallThickness => NozzleSize * 2;
    public double TipSide => NozzleSize + .1 * MillimetersToDocument;
    public double TipPenetration => Math.Min(TipSide*.05,PrintThickness*.1);
    public double EffectiveBaseWidth => BaseWidth == 0 ? Width : BaseWidth;
}
internal static class TrussSupportBuilder
{
    internal static IReadOnlyList<Vector3d> ContactNormals(Brep target,Point3d picked,double tolerance,out Point3d contact)
    {
        if(!target.ClosestPoint(picked,out contact,out var component,out _,out _,tolerance*10,out _))
            throw new ArgumentException("沒有取得量體上的接觸點，請重新選點。");
        // ClosestPoint may choose either adjacent face at an edge. Its edge output is
        // a tangent, not a face normal. Resolve all coincident trimmed faces instead.
        target.FindCoincidentBrepComponents(contact,tolerance*2,out var faces,out var edges,out _);
        var faceIds=new HashSet<int>(faces ?? Array.Empty<int>());
        foreach(var edge in edges ?? Array.Empty<int>())
            foreach(var face in target.Edges[edge].AdjacentFaces())faceIds.Add(face);
        if(component.ComponentIndexType==ComponentIndexType.BrepFace)faceIds.Add(component.Index);
        if(component.ComponentIndexType==ComponentIndexType.BrepEdge)
            foreach(var face in target.Edges[component.Index].AdjacentFaces())faceIds.Add(face);
        var normals=new List<Vector3d>();
        foreach(var index in faceIds.OrderBy(i=>i))
        {
            var face=target.Faces[index];
            if(!face.ClosestPoint(contact,out var u,out var v))continue;
            var normal=face.NormalAt(u,v);
            // BrepFace.NormalAt already honors the face orientation. Only normalize
            // the whole solid if the caller supplied an inward-oriented Brep.
            if(target.SolidOrientation==BrepSolidOrientation.Inward)normal=-normal;
            if(!normal.Unitize() || normal.Z>.25)continue;
            if(normals.All(n=>n*normal<.999999))normals.Add(normal);
        }
        if(normals.Count==0)
            throw new ArgumentException("此接觸點沒有可向下支撐的相鄰面；請重新選取側面、下懸面或其邊線。");
        return normals.OrderBy(n=>n.Z).ToArray();
    }

    internal static Brep BuildAtContact(Brep target,Point3d picked,TrussSupportParameters p,double tolerance,
        out Point3d contact,Action? checkpoint=null)
    {
        var normals=ContactNormals(target,picked,tolerance,out contact);
        Exception? failure=null;
        foreach(var normal in normals)
        {
            checkpoint?.Invoke();
            try { return Build(target,contact,normal,p,tolerance,checkpoint); }
            catch(OperationCanceledException){throw;}
            catch(ArgumentException e){failure ??= e;}
            catch(InvalidOperationException e){failure ??= e;}
        }
        throw new InvalidOperationException(normals.Count>1
            ? "已嘗試相鄰側面／下懸面，仍無法建立："+failure!.Message
            : failure!.Message,failure);
    }

    public static Brep Build(Brep target, Point3d contact, Vector3d outward,
        TrussSupportParameters p, double tolerance, Action? checkpoint = null)
    {
        if (!target.IsValid || !target.IsSolid || !outward.Unitize() || !contact.IsValid)
            throw new ArgumentException("請選有效封閉量體與接觸點。");
        if (new[]{p.NozzleSize,p.PrintThickness,p.HeadLength,p.Width,p.MillimetersToDocument}.Any(v=>!double.IsFinite(v)||v<=0))
            throw new ArgumentException("尺寸須為正數。");
        if (!double.IsFinite(p.BaseWidth) || p.BaseWidth<0 || (p.BaseWidth!=0 && (p.BaseWidth<p.Width || p.BaseWidth>p.Width*3)))
            throw new ArgumentException("底部寬度須為 0 或介於桁架寬度與三倍之間。");
        if(p.Width/4<=p.WallThickness+tolerance*8)
            throw new ArgumentException("桁架寬度太小，無法保留中空；外接圓直徑須大於牆厚的四倍。");
        if(outward.Z>.25)throw new ArgumentException("此面朝上，請選側面或下懸面。");
        checkpoint?.Invoke();
        var baseZ=target.GetBoundingBox(true).Min.Z;
        var origin=new Point3d(contact.X,contact.Y,baseZ);
        var c=new Point3d(0,0,contact.Z-baseZ);
        var ballRadius=p.TipSide/2;
        var ballCenter=c+outward*(ballRadius-p.TipPenetration);
        var down=new Vector3d(outward.X*.5,outward.Y*.5,-Math.Sqrt(3)/2);
        if(outward.Z<-.8660254)down=outward;
        down.Unitize();
        var coneRadius=Math.Max(p.WallThickness,ballRadius*2);
        var coneLength=Math.Max(p.HeadLength,(coneRadius-ballRadius)*Math.Sqrt(3));
        var coneBase=ballCenter+down*coneLength;
        var tipCenter=coneBase-down*coneRadius*.25;
        var tipPlane=new Plane(tipCenter,-down);
        var r=p.Width/2;var rb=p.EffectiveBaseWidth/2;
        var cx=outward.X*(r+p.WallThickness);var cy=outward.Y*(r+p.WallThickness);
        Point3d[] Ring(double radius,double z)=>Enumerable.Range(0,3).Select(i=>new Point3d(cx+radius*Math.Cos(i*2*Math.PI/3),cy+radius*Math.Sin(i*2*Math.PI/3),z)).ToArray();
        var tip=Enumerable.Range(0,3).Select(i=>tipPlane.PointAt(coneRadius*.7*Math.Cos(i*2*Math.PI/3),coneRadius*.7*Math.Sin(i*2*Math.PI/3))).ToArray();
        var shoulder=Ring(r,0);
        var run=shoulder.Max(a=>tip.Max(b=>Math.Sqrt(Math.Pow(a.X-b.X,2)+Math.Pow(a.Y-b.Y,2))));
        var z=tip.Min(a=>a.Z)-Math.Max(p.HeadLength,Math.Sqrt(3)*run);
        if(z<=p.PrintThickness*3+p.WallThickness*2)
            throw new ArgumentException("高度不足以容納中空三角管與至少 60° 的三角錐，請提高接觸點或縮小寬度。");
        if ((rb-r)/z>1/Math.Sqrt(3))throw new ArgumentException("底部加寬幅度過大，管壁傾角不足 60°。");
        shoulder=Ring(r,z);
        var exactTolerance=Math.Min(tolerance*.01,p.TipSide*1e-6);
        (Brep outer,Brep inner) Segment(Point3d[] vertices)
        {
            var planes=HullPlanes(vertices,exactTolerance);
            var exterior=Polyhedron(planes,vertices,exactTolerance);
            var innerPlanes=planes.Select(plane=>{
                var atJoint=Math.Abs(plane.Origin.Z-z)<tolerance && Math.Abs(plane.Normal.Z)>.999999;
                var atBottom=plane.Normal.Z<-.999999 && Math.Abs(plane.Origin.Z)<tolerance;
                var inset=atJoint ? 0 : atBottom ? -p.WallThickness : p.WallThickness;
                plane.Origin-=plane.Normal*inset;return plane;
            }).ToArray();
            var inside=new List<Point3d>();
            for(var i=0;i<innerPlanes.Length;i++)for(var j=i+1;j<innerPlanes.Length;j++)for(var k=j+1;k<innerPlanes.Length;k++)
                if(Intersection.PlanePlanePlane(innerPlanes[i],innerPlanes[j],innerPlanes[k],out var v) &&
                    innerPlanes.All(q=>q.DistanceTo(v)<=exactTolerance) && inside.All(q=>q.DistanceTo(v)>exactTolerance))inside.Add(v);
            if(inside.Count<4){exterior.Dispose();throw new ArgumentException("尺寸無法保留中空區域，請增加寬度或高度。");}
            return (exterior,Polyhedron(HullPlanes(inside.ToArray(),exactTolerance),inside.ToArray(),exactTolerance));
        }
        var tube=Segment(Ring(rb,0).Concat(shoulder).ToArray());
        var crown=Segment(shoulder.Concat(tip).ToArray());
        using var tubeOuter=tube.outer;using var tubeInner=tube.inner;
        using var crownOuter=crown.outer;using var crownInner=crown.inner;
        Brep Merge(Brep a,Brep b)
        {
            var parts=Brep.CreateBooleanUnion(new[]{a,b},exactTolerance*10);
            if(parts is null||parts.Length!=1)throw new InvalidOperationException("無法連接三角管與三角錐。");
            return parts[0];
        }
        using var outer=Merge(tubeOuter,crownOuter);
        using var cavity=Merge(tubeInner,crownInner);
        checkpoint?.Invoke();
        // Cut the cavity through the bottom so the inner and outer walls form
        // one connected shell, rather than nested closed shells.
        var cut=Brep.CreateBooleanDifference(outer,cavity,exactTolerance*10);
        if(cut is null || cut.Length!=1)
        { if(cut is not null)foreach(var item in cut)item.Dispose();throw new InvalidOperationException("無法建立底部開口的中空三角管。"); }
        using var body=cut[0];
        using var smallCircle=new Circle(new Plane(ballCenter,-down),ballRadius).ToNurbsCurve();
        using var largeCircle=new Circle(new Plane(coneBase,-down),coneRadius).ToNurbsCurve();
        var loft=Brep.CreateFromLoft(new Curve[]{largeCircle,smallCircle},Point3d.Unset,Point3d.Unset,LoftType.Straight,false);
        if(loft is null || loft.Length!=1)throw new InvalidOperationException("無法建立圓錐尖端。");
        using var coneSkin=loft[0];
        using var cone=coneSkin.CapPlanarHoles(exactTolerance*10);
        if(cone.SolidOrientation==BrepSolidOrientation.Inward)cone.Flip();
        using var ball=new Sphere(ballCenter,ballRadius).ToBrep();
        using var head=Merge(cone,ball);
        var result=Merge(body,head);
        if(!result.IsValid || !result.IsSolid){result.Dispose();throw new InvalidOperationException("中空管壁未形成封閉實體。");}
        try {
            result.Translate((Vector3d)origin);
            var contactPlane=new Plane(contact,outward);
            bool AtTip(Point3d v)=>Math.Abs(contactPlane.DistanceTo(v))<=p.TipPenetration+tolerance*2 &&
                v.DistanceTo(contact)<=p.TipSide/Math.Sqrt(3)+p.TipPenetration*(1+Math.Sqrt(3)*run/Math.Max(p.WallThickness,tolerance))+tolerance*2;
            if(!Intersection.BrepBrep(target,result,tolerance,out var curves,out var points))throw new InvalidOperationException("無法確認量體交線。");
            var collision=points.Any(v=>!AtTip(v));
            var bad=points.FirstOrDefault(v=>!AtTip(v));
            foreach(var curve in curves){using(curve)for(var i=0;i<=24;i++)if(!AtTip(curve.PointAtNormalizedLength(i/24.0))){collision=true;bad=curve.PointAtNormalizedLength(i/24.0);}}
            foreach(var pair in new[]{(a:result,b:target),(a:target,b:result)})
            {
                checkpoint?.Invoke();
                var meshes=Mesh.CreateFromBrep(pair.a,MeshingParameters.Default);
                if(meshes is null)throw new InvalidOperationException("無法檢查碰撞。");
                foreach(var mesh in meshes)using(mesh)foreach(var v in mesh.Vertices){var point=new Point3d(v);if(!AtTip(point)&&pair.b.IsPointInside(point,tolerance,true)){collision=true;bad=point;}}
            }
            if(collision)throw new InvalidOperationException("支撐穿入量體，請換接觸點或調整寬度。");
            return result;
        }catch{result.Dispose();throw;}
    }
    private static Plane[] HullPlanes(Point3d[] vertices,double tolerance)
    {
        var planes=new List<Plane>();
        for(var i=0;i<vertices.Length;i++)for(var j=i+1;j<vertices.Length;j++)for(var k=j+1;k<vertices.Length;k++)
        {
            var n=Vector3d.CrossProduct(vertices[j]-vertices[i],vertices[k]-vertices[i]);
            if(!n.Unitize())continue;
            var plane=new Plane(vertices[i],n);
            if(vertices.All(v=>plane.DistanceTo(v)>=-tolerance))plane.Flip();
            if(vertices.Any(v=>plane.DistanceTo(v)>tolerance))continue;
            if(planes.Any(q=>q.Normal*plane.Normal>1-1e-10 && Math.Abs(q.DistanceTo(plane.Origin))<tolerance))continue;
            planes.Add(plane);
        }
        return planes.ToArray();
    }
    private static Brep Polyhedron(Plane[] planes,Point3d[] vertices,double tolerance)
    {
        var faces=new List<Brep>();
        try {
            foreach(var plane in planes)
            {
                var on=vertices.Where(v=>Math.Abs(plane.DistanceTo(v))<=tolerance*2).ToArray();
                if(on.Length<3)continue;
                var center=new Point3d(on.Average(v=>v.X),on.Average(v=>v.Y),on.Average(v=>v.Z));
                var ordered=on.OrderBy(v=>Math.Atan2((v-center)*plane.YAxis,(v-center)*plane.XAxis)).ToList();ordered.Add(ordered[0]);
                using var loop=new PolylineCurve(ordered);
                var patches=Brep.CreatePlanarBreps(loop,tolerance);
                if(patches is null || patches.Length!=1)throw new InvalidOperationException("無法建立三角管壁面。");
                faces.Add(patches[0]);
            }
            var joined=Brep.JoinBreps(faces,tolerance);
            if(joined is null || joined.Length!=1 || !joined[0].IsSolid || !joined[0].IsValid)throw new InvalidOperationException($"三角管壁面未封閉：planes={planes.Length}, vertices={vertices.Length}, faces={faces.Count}, joined={joined?.Length}, solid={joined?[0].IsSolid}, valid={joined?[0].IsValid}");
            if(joined[0].SolidOrientation==BrepSolidOrientation.Inward)joined[0].Flip();
            return joined[0];
        }finally{foreach(var face in faces)face.Dispose();}
    }
}
