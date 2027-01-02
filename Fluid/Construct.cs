namespace SFDB_1.Fluid;

/// <summary>Промежуточный узел стенки в абсолютных координатах эскиза.</summary>
public class WallNode
{
    public double X, Y;
    public WallNode() { }
    public WallNode(double x, double y) { X = x; Y = y; }
}

/// <summary>Что находится под курсором. Решение принимает модель, а не окно —
/// поэтому оно проверяется тестами без мыши и без окна.</summary>
public enum PickKind { None, Node, Junction, Zone, Wall }

public struct PickTarget
{
    public PickKind Kind;
    public LineSeg? Line;
    /// <summary>Stores the polymorphic segment hit when the wall uses the new sketch model.</summary>
    public SketchSegment? Segment;
    public int Index;          // индекс промежуточного узла в Line.Nodes
    public FlowZone? Zone;
}

/// <summary>Specifies the sketch feature kinds eligible for cursor snapping.</summary>
[System.Flags]
public enum SnapMask { None = 0, End = 1, Mid = 2, Center = 4, Intersection = 8, Grid = 16 }

/// <summary>Represents a snap point found near the cursor.</summary>
public struct SnapResult
{
    /// <summary>Stores the snapped coordinates in sketch space.</summary>
    public double X, Y;
    /// <summary>Stores the kind of feature that supplied the snap point.</summary>
    public SnapMask Kind;
    /// <summary>Indicates whether a snap point was found.</summary>
    public bool Found;
}

/// <summary>Base type for polymorphically serialized sketch geometry.</summary>
[System.Text.Json.Serialization.JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(LineSegment), "line")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(PolylineSegment), "polyline")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(RectSegment), "rect")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(CircleSegment), "circle")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(ArcSegment), "arc")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(EllipseSegment), "ellipse")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(SplineSegment), "spline")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(BezierSegment), "bezier")]
public abstract class SketchSegment
{
    /// <summary>Gets the ordered point chain used for rasterization.</summary>
    /// <returns>The points in traversal order.</returns>
    public abstract (double X, double Y)[] Chain();
    /// <summary>Gets the segment bounds used when creating the solver grid.</summary>
    /// <returns>The minimum and maximum coordinates of the segment.</returns>
    public abstract (double MinX, double MinY, double MaxX, double MaxY) Bounds();
    /// <summary>Creates a deep copy of this segment.</summary>
    /// <returns>A new segment containing equivalent geometry and properties.</returns>
    public abstract SketchSegment Clone();
}

/// <summary>A straight wall segment in the new sketch API.</summary>
public class LineSegment : SketchSegment
{
    /// <summary>Stores the segment endpoint coordinates.</summary>
    public double X1, Y1, X2, Y2;
    /// <summary>Stores the wall heat-transfer coefficient and ambient temperature.</summary>
    public double HWall = 0.1, TWall = 20.0;
    /// <summary>Stores the optional segment name.</summary>
    public string Name = "";
    /// <summary>References the paired legacy wall so edits can keep both sketch models synchronized.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public LineSeg? LegacyRef;
    /// <summary>Stores intermediate points in chain order.</summary>
    public List<WallNode> Nodes = new();

    /// <summary>Creates an empty line segment for deserialization.</summary>
    public LineSegment() { }
    /// <summary>Creates a line segment from its endpoint coordinates.</summary>
    /// <param name="x1">The start X coordinate.</param><param name="y1">The start Y coordinate.</param>
    /// <param name="x2">The end X coordinate.</param><param name="y2">The end Y coordinate.</param>
    public LineSegment(double x1, double y1, double x2, double y2)
        { X1 = x1; Y1 = y1; X2 = x2; Y2 = y2; }

    /// <inheritdoc />
    public override (double X, double Y)[] Chain()
    {
        var pts = new (double X, double Y)[Nodes.Count + 2];
        pts[0] = (X1, Y1);
        for (int i = 0; i < Nodes.Count; i++) pts[i + 1] = (Nodes[i].X, Nodes[i].Y);
        pts[^1] = (X2, Y2);
        return pts;
    }

    /// <inheritdoc />
    public override (double MinX, double MinY, double MaxX, double MaxY) Bounds()
    {
        var p = Chain();
        double minX = p[0].X, minY = p[0].Y, maxX = minX, maxY = minY;
        for (int i = 1; i < p.Length; i++)
        {
            if (p[i].X < minX) minX = p[i].X; if (p[i].Y < minY) minY = p[i].Y;
            if (p[i].X > maxX) maxX = p[i].X; if (p[i].Y > maxY) maxY = p[i].Y;
        }
        return (minX, minY, maxX, maxY);
    }

    /// <inheritdoc />
    public override SketchSegment Clone()
    {
        var c = new LineSegment(X1, Y1, X2, Y2) { HWall = HWall, TWall = TWall, Name = Name };
        foreach (var n in Nodes) c.Nodes.Add(new WallNode(n.X, n.Y));
        return c;
    }

    /// <summary>Inserts a point at the nearest subsegment projection within the screen-space radius.</summary>
    /// <param name="x">The cursor X coordinate in sketch space.</param><param name="y">The cursor Y coordinate in sketch space.</param>
    /// <param name="zoom">The current view zoom.</param><param name="wallPx">The maximum hit distance in screen pixels.</param>
    /// <returns>The inserted point index, or -1 if no subsegment is close enough.</returns>
    public int InsertNodeNear(double x, double y, double zoom, double wallPx = 9)
    {
        double rad = wallPx / Math.Max(0.05, zoom);
        var p = Chain(); int bestSeg = -1; double bestD = rad, bestT = 0;
        for (int i = 0; i + 1 < p.Length; i++)
        {
            double dx = p[i+1].X - p[i].X, dy = p[i+1].Y - p[i].Y;
            double len2 = dx*dx + dy*dy;
            double t = len2 < 1e-9 ? 0 : Math.Clamp(((x-p[i].X)*dx+(y-p[i].Y)*dy)/len2, 0, 1);
            double qx = p[i].X + t*dx - x, qy = p[i].Y + t*dy - y;
            double d = Math.Sqrt(qx*qx + qy*qy);
            if (d < bestD) { bestD = d; bestSeg = i; bestT = t; }
        }
        if (bestSeg < 0) return -1;
        Nodes.Insert(bestSeg, new WallNode(
            p[bestSeg].X + bestT*(p[bestSeg+1].X - p[bestSeg].X),
            p[bestSeg].Y + bestT*(p[bestSeg+1].Y - p[bestSeg].Y)));
        return bestSeg;
    }

    /// <summary>Finds the first longest subsegment.</summary>
    /// <returns>The first point index of the longest subsegment.</returns>
    public int LongestSegmentIndex()
    {
        var p = Chain(); int best = 0; double bl = -1;
        for (int i = 0; i + 1 < p.Length; i++)
        {
            double l2 = (p[i+1].X-p[i].X)*(p[i+1].X-p[i].X) + (p[i+1].Y-p[i].Y)*(p[i+1].Y-p[i].Y);
            if (l2 > bl) { bl = l2; best = i; }
        }
        return best;
    }

    /// <summary>Inserts a point at the midpoint of a subsegment.</summary>
    /// <param name="seg">The subsegment index.</param>
    /// <returns>The newly inserted wall node.</returns>
    public WallNode InsertNodeMid(int seg)
    {
        var p = Chain(); seg = Math.Clamp(seg, 0, p.Length - 2);
        var n = new WallNode(0.5*(p[seg].X+p[seg+1].X), 0.5*(p[seg].Y+p[seg+1].Y));
        Nodes.Insert(seg, n);
        return n;
    }
}

/// <summary>A connected polyline sketch segment.</summary>
public class PolylineSegment : SketchSegment
{
    /// <summary>Stores the ordered polyline points.</summary>
    public List<(double X, double Y)> Points = new();
    /// <summary>Stores the wall heat-transfer coefficient and ambient temperature.</summary>
    public double HWall = 0.1, TWall = 20.0;
    /// <summary>Stores the optional segment name.</summary>
    public string Name = "";
    /// <inheritdoc />
    public override (double X, double Y)[] Chain() => Points.ToArray();
    /// <inheritdoc />
    public override (double MinX, double MinY, double MaxX, double MaxY) Bounds()
    {
        if (Points.Count == 0) return (0,0,0,0);
        double minX=Points[0].X, minY=Points[0].Y, maxX=minX, maxY=minY;
        foreach (var p in Points) { if(p.X<minX)minX=p.X; if(p.Y<minY)minY=p.Y; if(p.X>maxX)maxX=p.X; if(p.Y>maxY)maxY=p.Y; }
        return (minX,minY,maxX,maxY);
    }
    /// <inheritdoc />
    public override SketchSegment Clone()
    {
        var c = new PolylineSegment { HWall=HWall, TWall=TWall, Name=Name };
        foreach (var p in Points) c.Points.Add(p);
        return c;
    }
}

/// <summary>A rectangular sketch segment.</summary>
public class RectSegment : SketchSegment
{
    /// <summary>Stores the origin and dimensions of the rectangle.</summary>
    public double X, Y, W, H;
    /// <summary>Stores the wall heat-transfer coefficient and ambient temperature.</summary>
    public double HWall = 0.1, TWall = 20.0;
    /// <summary>Stores the optional segment name.</summary>
    public string Name = "";
    /// <inheritdoc />
    public override (double X, double Y)[] Chain() => new[] {(X,Y),(X+W,Y),(X+W,Y+H),(X,Y+H),(X,Y)};
    /// <inheritdoc />
    public override (double MinX, double MinY, double MaxX, double MaxY) Bounds()
        => (Math.Min(X,X+W), Math.Min(Y,Y+H), Math.Max(X,X+W), Math.Max(Y,Y+H));
    /// <inheritdoc />
    public override SketchSegment Clone() => new RectSegment { X=X, Y=Y, W=W, H=H, HWall=HWall, TWall=TWall, Name=Name };
}

/// <summary>A circle approximated by a closed chain of points.</summary>
public class CircleSegment : SketchSegment
{
    /// <summary>Stores the center and radius of the circle.</summary>
    public double CX, CY, Radius;
    /// <summary>Stores the wall heat-transfer coefficient and ambient temperature.</summary>
    public double HWall = 0.1, TWall = 20.0;
    /// <summary>Stores the optional segment name.</summary>
    public string Name = "";
    const int DefaultSteps = 64;
    /// <inheritdoc />
    public override (double X, double Y)[] Chain()
    {
        var pts = new (double X, double Y)[DefaultSteps + 1];
        for (int i = 0; i <= DefaultSteps; i++)
        {
            double a = 2 * Math.PI * i / DefaultSteps;
            pts[i] = (CX + Radius * Math.Cos(a), CY + Radius * Math.Sin(a));
        }
        return pts;
    }
    /// <inheritdoc />
    public override (double MinX, double MinY, double MaxX, double MaxY) Bounds()
        => (CX-Radius, CY-Radius, CX+Radius, CY+Radius);
    /// <inheritdoc />
    public override SketchSegment Clone() => new CircleSegment { CX=CX, CY=CY, Radius=Radius, HWall=HWall, TWall=TWall, Name=Name };
}

/// <summary>A circular arc stored by center, radius and start/end angles in radians.</summary>
public class ArcSegment : SketchSegment
{
    /// <summary>Stores the center, radius and endpoint angles of the arc.</summary>
    public double CX, CY, Radius, StartAngle, EndAngle;
    /// <summary>Stores whether the arc is traversed clockwise.</summary>
    public bool Clockwise = false;
    /// <summary>Stores the wall heat-transfer coefficient and ambient temperature.</summary>
    public double HWall = 0.1, TWall = 20.0;
    /// <summary>Stores the optional segment name.</summary>
    public string Name = "";

    /// <summary>Approximates the arc as an ordered point chain.</summary>
    /// <returns>The sampled arc points.</returns>
    public override (double X, double Y)[] Chain()
    {
        double sweep = EndAngle - StartAngle;
        if (!Clockwise && sweep < 0) sweep += 2 * Math.PI;
        if (Clockwise && sweep > 0) sweep -= 2 * Math.PI;
        int steps = Math.Max(8, (int)(Math.Abs(sweep) * Radius / 2.0));
        var pts = new (double X, double Y)[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            double a = StartAngle + sweep * i / steps;
            pts[i] = (CX + Radius * Math.Cos(a), CY + Radius * Math.Sin(a));
        }
        return pts;
    }

    /// <summary>Calculates axis-aligned bounds from the sampled arc.</summary>
    /// <returns>The minimum and maximum arc coordinates.</returns>
    public override (double MinX, double MinY, double MaxX, double MaxY) Bounds()
    {
        var p = Chain();
        double minX = p[0].X, minY = p[0].Y, maxX = minX, maxY = minY;
        for (int i = 1; i < p.Length; i++)
        {
            if (p[i].X < minX) minX = p[i].X; if (p[i].Y < minY) minY = p[i].Y;
            if (p[i].X > maxX) maxX = p[i].X; if (p[i].Y > maxY) maxY = p[i].Y;
        }
        return (minX, minY, maxX, maxY);
    }

    /// <summary>Creates an equivalent copy of this arc.</summary>
    /// <returns>A new arc segment with the same geometry and wall properties.</returns>
    public override SketchSegment Clone() => new ArcSegment
    {
        CX = CX, CY = CY, Radius = Radius, StartAngle = StartAngle, EndAngle = EndAngle,
        Clockwise = Clockwise, HWall = HWall, TWall = TWall, Name = Name
    };
}

/// <summary>An ellipse stored by center, semi-axes and rotation angle in radians.</summary>
public class EllipseSegment : SketchSegment
{
    /// <summary>Stores the center, semi-axis lengths and rotation of the ellipse.</summary>
    public double CX, CY, A, B, Rotation;
    /// <summary>Stores the wall heat-transfer coefficient and ambient temperature.</summary>
    public double HWall = 0.1, TWall = 20.0;
    /// <summary>Stores the optional segment name.</summary>
    public string Name = "";

    /// <summary>Approximates the ellipse as an ordered point chain.</summary>
    /// <returns>The sampled ellipse points.</returns>
    public override (double X, double Y)[] Chain()
    {
        int steps = Math.Max(32, (int)(Math.PI * (A + B) / 2.0));
        var pts = new (double X, double Y)[steps + 1];
        double cosR = Math.Cos(Rotation), sinR = Math.Sin(Rotation);
        for (int i = 0; i <= steps; i++)
        {
            double t = 2 * Math.PI * i / steps;
            double ex = A * Math.Cos(t), ey = B * Math.Sin(t);
            pts[i] = (CX + ex * cosR - ey * sinR, CY + ex * sinR + ey * cosR);
        }
        return pts;
    }

    /// <summary>Calculates axis-aligned bounds from the sampled ellipse.</summary>
    /// <returns>The minimum and maximum ellipse coordinates.</returns>
    public override (double MinX, double MinY, double MaxX, double MaxY) Bounds()
    {
        var p = Chain();
        double minX = p[0].X, minY = p[0].Y, maxX = minX, maxY = minY;
        for (int i = 1; i < p.Length; i++)
        {
            if (p[i].X < minX) minX = p[i].X; if (p[i].Y < minY) minY = p[i].Y;
            if (p[i].X > maxX) maxX = p[i].X; if (p[i].Y > maxY) maxY = p[i].Y;
        }
        return (minX, minY, maxX, maxY);
    }

    /// <summary>Creates an equivalent copy of this ellipse.</summary>
    /// <returns>A new ellipse segment with the same geometry and wall properties.</returns>
    public override SketchSegment Clone() => new EllipseSegment
    {
        CX = CX, CY = CY, A = A, B = B, Rotation = Rotation,
        HWall = HWall, TWall = TWall, Name = Name
    };
}

/// <summary>An interpolating cubic spline through control points; its wall passes through every point.
/// <see cref="Chain"/> returns a polyline approximation. Closure is determined by matching the first and last points.</summary>
public class SplineSegment : SketchSegment
{
    /// <summary>Stores the ordered control points interpolated by the spline.</summary>
    public List<(double X, double Y)> Points = new();
    /// <summary>Stores the wall heat-transfer coefficient and ambient temperature.</summary>
    public double HWall = 0.1, TWall = 20.0;
    /// <summary>Stores the optional segment name.</summary>
    public string Name = "";

    /// <inheritdoc />
    public override (double X, double Y)[] Chain()
    {
        if (Points.Count < 2) return Points.Select(p => (p.X, p.Y)).ToArray();
        int n = Points.Count;
        bool closed = Math.Abs(Points[0].X - Points[n - 1].X) < 1e-9
                   && Math.Abs(Points[0].Y - Points[n - 1].Y) < 1e-9;
        // Use the natural cubic spline independently for X and Y over the uniform parameter t=0..n-1.
        double[] tx = new double[n], ty = new double[n];
        for (int i = 0; i < n; i++) { tx[i] = Points[i].X; ty[i] = Points[i].Y; }
        double[] mx = NaturalCubicSpline(tx, closed);
        double[] my = NaturalCubicSpline(ty, closed);
        // Sample each interval densely enough to keep the polyline approximation smooth.
        var result = new List<(double X, double Y)>();
        int segs = closed ? n - 1 : n - 1;
        for (int i = 0; i < segs; i++)
        {
            double dx = tx[i + 1] - tx[i], dy = ty[i + 1] - ty[i];
            double len = Math.Sqrt(dx * dx + dy * dy);
            int sub = Math.Max(4, (int)(len / 2.0));
            for (int s = 0; s <= sub; s++)
            {
                double t = (double)s / sub;
                double x = CubicEval(tx[i], tx[i + 1], mx[i], mx[i + 1], t);
                double y = CubicEval(ty[i], ty[i + 1], my[i], my[i + 1], t);
                // Avoid duplicate vertices at adjacent interval boundaries.
                if (result.Count == 0 || Math.Abs(result[^1].X - x) > 1e-12 || Math.Abs(result[^1].Y - y) > 1e-12)
                    result.Add((x, y));
            }
        }
        if (closed && result.Count > 0)
        {
            var first = result[0];
            if (Math.Abs(result[^1].X - first.X) > 1e-9 || Math.Abs(result[^1].Y - first.Y) > 1e-9)
                result.Add(first);
        }
        return result.ToArray();
    }

    /// <inheritdoc />
    public override (double MinX, double MinY, double MaxX, double MaxY) Bounds()
    {
        var p = Chain();
        if (p.Length == 0) return (0, 0, 0, 0);
        double minX = p[0].X, minY = p[0].Y, maxX = minX, maxY = minY;
        for (int i = 1; i < p.Length; i++)
        {
            if (p[i].X < minX) minX = p[i].X; if (p[i].Y < minY) minY = p[i].Y;
            if (p[i].X > maxX) maxX = p[i].X; if (p[i].Y > maxY) maxY = p[i].Y;
        }
        return (minX, minY, maxX, maxY);
    }

    /// <inheritdoc />
    public override SketchSegment Clone()
    {
        var c = new SplineSegment { HWall = HWall, TWall = TWall, Name = Name };
        foreach (var p in Points) c.Points.Add(p);
        return c;
    }

    /// <summary>Calculates the second derivatives of a natural cubic spline; closed curves currently use
    /// the natural spline approximation for the periodic case.</summary>
    /// <param name="y">The coordinate values at the control points.</param>
    /// <param name="periodic">Indicates whether the control points form a closed curve.</param>
    /// <returns>The second derivative at each control point.</returns>
    static double[] NaturalCubicSpline(double[] y, bool periodic)
    {
        int n = y.Length;
        if (n < 3) return new double[n];
        double[] h = new double[n - 1];
        for (int i = 0; i < n - 1; i++) h[i] = 1.0;
        double[] alpha = new double[n];
        for (int i = 1; i < n - 1; i++)
            alpha[i] = 3.0 * ((y[i + 1] - y[i]) / h[i] - (y[i] - y[i - 1]) / h[i - 1]);
        double[] l = new double[n], mu = new double[n], z = new double[n], M = new double[n];
        if (!periodic)
        {
            l[0] = 1; mu[0] = 0; z[0] = 0;
            for (int i = 1; i < n - 1; i++)
            {
                l[i] = 2.0 * (h[i - 1] + h[i]) - h[i - 1] * mu[i - 1];
                mu[i] = h[i] / l[i];
                z[i] = (alpha[i] - h[i - 1] * z[i - 1]) / l[i];
            }
            l[n - 1] = 1; z[n - 1] = 0; M[n - 1] = 0;
            for (int j = n - 2; j >= 0; j--)
                M[j] = z[j] - mu[j] * M[j + 1];
        }
        else
        {
            // Periodic spline: M[0]=M[n-1], with a continuous first derivative at the seam.
            // Solve the cyclic tridiagonal system using a modified Thomas algorithm.
            int nm = n - 1;
            double[] a = new double[nm], b = new double[nm], c = new double[nm], d = new double[nm];
            for (int i = 0; i < nm; i++)
            {
                int im1 = i > 0 ? i - 1 : nm - 1;
                a[i] = h[im1];
                b[i] = 2.0 * (h[im1] + h[i]);
                c[i] = h[i];
                d[i] = alpha[i + 1];
            }
            // Sherman-Morrison modification for the cyclic system.
            double gamma = -b[0];
            b[0] -= gamma;
            b[nm - 1] -= a[0] * c[nm - 1] / gamma;
            // Forward elimination.
            for (int i = 1; i < nm; i++)
            {
                double m = a[i] / b[i - 1];
                b[i] -= m * c[i - 1];
                d[i] -= m * d[i - 1];
            }
            // Back substitution.
            double[] x = new double[nm];
            x[nm - 1] = d[nm - 1] / b[nm - 1];
            for (int i = nm - 2; i >= 0; i--)
                x[i] = (d[i] - c[i] * x[i + 1]) / b[i];
            for (int i = 0; i < nm; i++) M[i + 1] = x[i];
            M[0] = M[nm];
        }
        return M;
    }

    /// <summary>Evaluates the cubic polynomial on [0,1] from endpoint values and second derivatives.</summary>
    /// <param name="y0">The value at the start of the interval.</param>
    /// <param name="y1">The value at the end of the interval.</param>
    /// <param name="m0">The second derivative at the start of the interval.</param>
    /// <param name="m1">The second derivative at the end of the interval.</param>
    /// <param name="t">The normalized interval coordinate.</param>
    /// <returns>The interpolated coordinate value.</returns>
    static double CubicEval(double y0, double y1, double m0, double m1, double t)
    {
        double t2 = t * t, t3 = t2 * t;
        return (2 * t3 - 3 * t2 + 1) * y0 + (t3 - 2 * t2 + t) * m0
             + (-2 * t3 + 3 * t2) * y1 + (t3 - t2) * m1;
    }
}

/// <summary>A cubic Bezier curve defined by four control points. Chain() approximates it with an adaptive polyline.</summary>
public class BezierSegment : SketchSegment
{
    /// <summary>Stores the four Bezier control points.</summary>
    public (double X, double Y) P0, P1, P2, P3;
    /// <summary>Stores the wall heat-transfer coefficient and ambient temperature.</summary>
    public double HWall = 0.1, TWall = 20.0;
    /// <summary>Stores the optional segment name.</summary>
    public string Name = "";

    /// <inheritdoc />
    public override (double X, double Y)[] Chain()
    {
        // Curvature estimates from second differences control tessellation density.
        double dx1 = P1.X - P0.X, dy1 = P1.Y - P0.Y;
        double dx2 = P2.X - P1.X, dy2 = P2.Y - P1.Y;
        double dx3 = P3.X - P2.X, dy3 = P3.Y - P2.Y;
        double curv = Math.Sqrt((dx2 - dx1) * (dx2 - dx1) + (dy2 - dy1) * (dy2 - dy1))
                    + Math.Sqrt((dx3 - dx2) * (dx3 - dx2) + (dy3 - dy2) * (dy3 - dy2));
        double len = Math.Sqrt((P3.X - P0.X) * (P3.X - P0.X) + (P3.Y - P0.Y) * (P3.Y - P0.Y));
        int steps = Math.Max(16, (int)(len + curv * 4));
        var pts = new (double X, double Y)[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps, u = 1 - t;
            double x = u*u*u*P0.X + 3*u*u*t*P1.X + 3*u*t*t*P2.X + t*t*t*P3.X;
            double y = u*u*u*P0.Y + 3*u*u*t*P1.Y + 3*u*t*t*P2.Y + t*t*t*P3.Y;
            pts[i] = (x, y);
        }
        return pts;
    }

    /// <inheritdoc />
    public override (double MinX, double MinY, double MaxX, double MaxY) Bounds()
    {
        var p = Chain();
        double minX = p[0].X, minY = p[0].Y, maxX = minX, maxY = minY;
        for (int i = 1; i < p.Length; i++)
        {
            if (p[i].X < minX) minX = p[i].X; if (p[i].Y < minY) minY = p[i].Y;
            if (p[i].X > maxX) maxX = p[i].X; if (p[i].Y > maxY) maxY = p[i].Y;
        }
        return (minX, minY, maxX, maxY);
    }

    /// <inheritdoc />
    public override SketchSegment Clone() => new BezierSegment
    {
        P0 = P0, P1 = P1, P2 = P2, P3 = P3,
        HWall = HWall, TWall = TWall, Name = Name
    };
}

/// <summary>Примитив-линия (отрезок) контура. Несёт параметры теплообмена через стенку.</summary>
public class LineSeg
{
    public double X1, Y1, X2, Y2;
    /// <summary>Коэффициент теплопередачи к среде за стенкой, Вт/(м²·К). По умолчанию 0,1 — стенка
    /// практически теплоизолирована (пользователь задаёт свои параметры, если стенка «подключена»).</summary>
    public double HWall = 0.1;
    /// <summary>Температура среды за стенкой, °C (по умолчанию 20). Для внутренних стенок
    /// (жидкость с обеих сторон) не используется — там считается температура стенки.</summary>
    public double TWall = 20.0;
    /// <summary>Имя стенки для подписи на схеме. Пусто — показывать характеристики.</summary>
    public string Name = "";
    /// <summary>Промежуточные узлы стенки в абсолютных координатах эскиза.
    /// Порядок списка = порядок обхода от (X1,Y1) к (X2,Y2). Пусто — прямая линия.
    /// Концы линии — узлы соединения, они хранятся в X1/Y1/X2/Y2 и здесь НЕ дублируются.</summary>
    public List<WallNode> Nodes = new();

    /// <summary>Inserts a node at the projection onto the nearest subsegment when the cursor is
    /// within the screen-space wall radius. The node is inserted in chain order.</summary>
    /// <param name="x">Cursor X coordinate in sketch space.</param>
    /// <param name="y">Cursor Y coordinate in sketch space.</param>
    /// <param name="zoom">Current view zoom; screen radius is divided by this value.</param>
    /// <param name="wallPx">Maximum hit distance in screen pixels.</param>
    /// <returns>The inserted node's index, or -1 when no segment is close enough.</returns>
    public int InsertNodeNear(double x, double y, double zoom, double wallPx = 9)
    {
        double rad = wallPx / Math.Max(0.05, zoom);
        var p = Chain();
        int bestSeg = -1; double bestD = rad, bestT = 0;
        for (int i = 0; i + 1 < p.Length; i++)
        {
            double dx = p[i + 1].X - p[i].X, dy = p[i + 1].Y - p[i].Y;
            double len2 = dx * dx + dy * dy;
            double t = len2 < 1e-9 ? 0 : Math.Clamp(((x - p[i].X) * dx + (y - p[i].Y) * dy) / len2, 0, 1);
            double qx = p[i].X + t * dx - x, qy = p[i].Y + t * dy - y;
            double d = Math.Sqrt(qx * qx + qy * qy);
            if (d < bestD) { bestD = d; bestSeg = i; bestT = t; }
        }
        if (bestSeg < 0) return -1;
        double nx = p[bestSeg].X + bestT * (p[bestSeg + 1].X - p[bestSeg].X);
        double ny = p[bestSeg].Y + bestT * (p[bestSeg + 1].Y - p[bestSeg].Y);
        Nodes.Insert(bestSeg, new WallNode(nx, ny));
        return bestSeg;
    }

    /// <summary>Returns the index of the longest subsegment, where the Insert key can add a node.</summary>
    /// <returns>The first index of the longest subsegment.</returns>
    public int LongestSegmentIndex()
    {
        var p = Chain(); int best = 0; double bl = -1;
        for (int i = 0; i + 1 < p.Length; i++)
        {
            double dx = p[i + 1].X - p[i].X, dy = p[i + 1].Y - p[i].Y;
            double l2 = dx * dx + dy * dy;
            if (l2 > bl) { bl = l2; best = i; }
        }
        return best;
    }

    /// <summary>Inserts a node at the midpoint of a subsegment for keyboard editing.</summary>
    /// <param name="seg">Subsegment index in the chain.</param>
    /// <returns>The newly inserted node.</returns>
    public WallNode InsertNodeMid(int seg)
    {
        var p = Chain();
        seg = Math.Clamp(seg, 0, p.Length - 2);
        var n = new WallNode(0.5 * (p[seg].X + p[seg + 1].X), 0.5 * (p[seg].Y + p[seg + 1].Y));
        Nodes.Insert(seg, n);
        return n;
    }

    /// <summary>Цепочка точек стенки: начало, промежуточные узлы, конец.</summary>
    public (double X, double Y)[] Chain()
    {
        var pts = new (double X, double Y)[Nodes.Count + 2];
        pts[0] = (X1, Y1);
        for (int i = 0; i < Nodes.Count; i++) pts[i + 1] = (Nodes[i].X, Nodes[i].Y);
        pts[^1] = (X2, Y2);
        return pts;
    }
    public LineSeg() { }
    public LineSeg(double x1, double y1, double x2, double y2) { X1 = x1; Y1 = y1; X2 = x2; Y2 = y2; }
}

/// <summary>Порт (краевое условие) — прямоугольник, перекрывающий стенку контура.
/// Направления нет: поток определяется перепадом давления относительно соседнего поля.</summary>
public class FlowZone
{
    public double X1, Y1, X2, Y2;
    /// <summary>Тумблер порта: true — открыт (активен), false — заглушён (ячейки стенкой).</summary>
    public bool IsOpen = true;
    /// <summary>Избыточное давление точки, кПа. Задаёт граничное условие Дирихле.</summary>
    public double Pressure = 2.25;
    /// <summary>Температура, °C.</summary>
    public double Temperature = 20.0;
    /// <summary>Состав потока.</summary>
    public Composition Comp = Composition.DefaultAir();
}

/// <summary>Арматура (задвижка): отрезок поперёк канала. Открыта — проход (преграда не ставится, контурные линии не разрезаются),
/// закрыта — преграда-стенка (канал перекрыт). Минимальная длина — две ячейки сетки.</summary>
public class Gate
{
    public double X1, Y1, X2, Y2;
    /// <summary>Тумблер: true — проход (стенка снята), false — стенка (канал перекрыт).</summary>
    public bool IsOpen = true;
}

/// <summary>Эскиз: линии-примитивы + порты → решатель.</summary>
public class Sketch
{
    public List<LineSeg> Lines = new();
    public List<FlowZone> Zones = new();
    public List<Gate> Gates = new();
    /// <summary>Polymorphic segments, populated separately when reading legacy files that only contain Lines.</summary>
    public List<SketchSegment> Segments = new();
    /// <summary>Неблокирующее примечание последнего BuildSolver (например, равные давления портов).</summary>
    public string? LastNote;

    static double DistToSeg(double px, double py, LineSeg s)
    {
        var p = s.Chain();
        double best = double.MaxValue;
        for (int i = 0; i + 1 < p.Length; i++)
        {
            double dx = p[i + 1].X - p[i].X, dy = p[i + 1].Y - p[i].Y;
            double len2 = dx * dx + dy * dy;
            double t = len2 < 1e-9 ? 0 : Math.Clamp(((px - p[i].X) * dx + (py - p[i].Y) * dy) / len2, 0, 1);
            double qx = p[i].X + t * dx - px, qy = p[i].Y + t * dy - py;
            best = Math.Min(best, Math.Sqrt(qx * qx + qy * qy));
        }
        return best;
    }

    /// <summary>Что под курсором (координаты эскиза). Приоритет: промежуточный узел → стык
    /// (конец стенки) → порт → стенка. Радиусы заданы в ЭКРАННЫХ пикселях и делятся на масштаб,
    /// поэтому захват постоянен на экране при любом зуме. При равном приоритете выигрывает
    /// первый по порядку в списке.</summary>
    public PickTarget PickAt(double x, double y, double zoom, double nodePx = 5, double wallPx = 9)
    {
        double z = Math.Max(0.05, zoom);
        double rNode = nodePx / z, rWall = wallPx / z;
        foreach (var l in Lines)
            for (int i = 0; i < l.Nodes.Count; i++)
                if (Dist(x, y, l.Nodes[i].X, l.Nodes[i].Y) <= rNode)
                    return new PickTarget { Kind = PickKind.Node, Line = l, Index = i };
        foreach (var l in Lines)
            if (Dist(x, y, l.X1, l.Y1) <= rNode || Dist(x, y, l.X2, l.Y2) <= rNode)
                return new PickTarget { Kind = PickKind.Junction, Line = l };
        foreach (var zz in Zones)
            if (x >= Math.Min(zz.X1, zz.X2) && x <= Math.Max(zz.X1, zz.X2)
                && y >= Math.Min(zz.Y1, zz.Y2) && y <= Math.Max(zz.Y1, zz.Y2))
                return new PickTarget { Kind = PickKind.Zone, Zone = zz };
        double bestDistance = rWall;
        var best = new PickTarget { Kind = PickKind.None };
        foreach (var l in Lines)
        {
            double d = DistToSeg(x, y, l);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = new PickTarget { Kind = PickKind.Wall, Line = l };
            }
        }
        foreach (var segment in Segments)
        {
            // Chain() is the shared picking representation for straight and curved polymorphic geometry.
            var chain = segment.Chain();
            for (int i = 0; i + 1 < chain.Length; i++)
            {
                double dx = chain[i + 1].X - chain[i].X, dy = chain[i + 1].Y - chain[i].Y;
                double lengthSquared = dx * dx + dy * dy;
                double t = lengthSquared < 1e-9 ? 0
                    : Math.Clamp(((x - chain[i].X) * dx + (y - chain[i].Y) * dy) / lengthSquared, 0, 1);
                double qx = chain[i].X + t * dx - x, qy = chain[i].Y + t * dy - y;
                double d = Math.Sqrt(qx * qx + qy * qy);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = new PickTarget { Kind = PickKind.Wall, Segment = segment };
                }
            }
        }
        return best;
    }

    /// <summary>Splits a line, arc, or circle at the nearest point to the supplied coordinates.</summary>
    /// <param name="seg">The segment to split.</param>
    /// <param name="x">The split point X coordinate.</param>
    /// <param name="y">The split point Y coordinate.</param>
    /// <returns>The two parts, or two null values when the point is not on a supported segment.</returns>
    public (SketchSegment? left, SketchSegment? right) SplitAt(SketchSegment seg, double x, double y)
    {
        if (seg is null) throw new System.ArgumentNullException(nameof(seg));
        if (seg is CircleSegment circle)
        {
            double radius = Math.Sqrt((x - circle.CX) * (x - circle.CX) + (y - circle.CY) * (y - circle.CY));
            if (circle.Radius <= 0 || Math.Abs(radius - circle.Radius) > 1.0) return (null, null);
            double angle = Math.Atan2(y - circle.CY, x - circle.CX);
            var a = new ArcSegment { CX = circle.CX, CY = circle.CY, Radius = circle.Radius, StartAngle = 0, EndAngle = angle,
                HWall = circle.HWall, TWall = circle.TWall, Name = circle.Name };
            var b = new ArcSegment { CX = circle.CX, CY = circle.CY, Radius = circle.Radius, StartAngle = angle, EndAngle = 2 * Math.PI,
                HWall = circle.HWall, TWall = circle.TWall, Name = circle.Name };
            return (a, b);
        }
        if (seg is ArcSegment arc)
        {
            double angle = Math.Atan2(y - arc.CY, x - arc.CX);
            if (angle < 0) angle += 2 * Math.PI;
            double radius = Math.Sqrt((x - arc.CX) * (x - arc.CX) + (y - arc.CY) * (y - arc.CY));
            if (Math.Abs(radius - arc.Radius) > 1.0 || !AngleOnArc(angle, arc.StartAngle, arc.EndAngle, arc.Clockwise)) return (null, null);
            return (CopyArc(arc, arc.StartAngle, angle), CopyArc(arc, angle, arc.EndAngle));
        }
        if (seg is not LineSegment line) return (null, null);

        var points = line.Chain();
        int bestIndex = -1;
        double bestT = 0, bestDistance = double.MaxValue;
        for (int i = 0; i + 1 < points.Length; i++)
        {
            double dx = points[i + 1].X - points[i].X, dy = points[i + 1].Y - points[i].Y;
            double lengthSquared = dx * dx + dy * dy;
            double t = lengthSquared < 1e-9 ? 0 : Math.Clamp(((x - points[i].X) * dx + (y - points[i].Y) * dy) / lengthSquared, 0, 1);
            double qx = points[i].X + t * dx - x, qy = points[i].Y + t * dy - y;
            double distance = Math.Sqrt(qx * qx + qy * qy);
            if (distance < bestDistance) { bestDistance = distance; bestIndex = i; bestT = t; }
        }
        if (bestIndex < 0 || bestDistance > 1.0) return (null, null);
        double splitX = points[bestIndex].X + bestT * (points[bestIndex + 1].X - points[bestIndex].X);
        double splitY = points[bestIndex].Y + bestT * (points[bestIndex + 1].Y - points[bestIndex].Y);
        var left = new LineSegment(line.X1, line.Y1, splitX, splitY) { HWall = line.HWall, TWall = line.TWall, Name = line.Name };
        var right = new LineSegment(splitX, splitY, line.X2, line.Y2) { HWall = line.HWall, TWall = line.TWall, Name = line.Name };
        for (int i = 1; i <= bestIndex && i < points.Length - 1; i++) left.Nodes.Add(new WallNode(points[i].X, points[i].Y));
        for (int i = bestIndex + 1; i < points.Length - 1; i++) right.Nodes.Add(new WallNode(points[i].X, points[i].Y));
        return (left, right);
    }

    /// <summary>Trims a target segment at its nearest intersection with a boundary.</summary>
    /// <param name="boundary">The segment used as the trimming boundary.</param>
    /// <param name="target">The segment to trim; it must be stored in <see cref="Segments"/>.</param>
    /// <param name="clickX">The X coordinate selecting the side to remove.</param>
    /// <param name="clickY">The Y coordinate selecting the side to remove.</param>
    /// <returns>True if the target was replaced by its retained portion.</returns>
    public bool Trim(SketchSegment boundary, SketchSegment target, double clickX, double clickY)
    {
        if (boundary is null) throw new System.ArgumentNullException(nameof(boundary));
        if (target is null) throw new System.ArgumentNullException(nameof(target));
        if (ReferenceEquals(boundary, target)) return false;
        int index = Segments.IndexOf(target);
        if (index < 0) return false;
        var hits = FindChainIntersections(boundary, target);
        if (hits.Count == 0) return false;

        (double X, double Y) hit = hits[0];
        double bestHitDistance = double.MaxValue;
        foreach (var candidate in hits)
        {
            double dx = candidate.X - clickX, dy = candidate.Y - clickY;
            double d = dx * dx + dy * dy;
            if (d < bestHitDistance) { bestHitDistance = d; hit = candidate; }
        }

        if (target is CircleSegment circle && hits.Count >= 2)
        {
            var first = hits[0]; var second = hits[1];
            double a1 = Math.Atan2(first.Y - circle.CY, first.X - circle.CX);
            double a2 = Math.Atan2(second.Y - circle.CY, second.X - circle.CX);
            var arc1 = new ArcSegment { CX = circle.CX, CY = circle.CY, Radius = circle.Radius, StartAngle = a1, EndAngle = a2,
                HWall = circle.HWall, TWall = circle.TWall, Name = circle.Name };
            var arc2 = new ArcSegment { CX = circle.CX, CY = circle.CY, Radius = circle.Radius, StartAngle = a2, EndAngle = a1,
                HWall = circle.HWall, TWall = circle.TWall, Name = circle.Name };
            Segments[index] = ChainDistance(arc1, clickX, clickY) > ChainDistance(arc2, clickX, clickY) ? arc1 : arc2;
            if (boundary is LineSegment circleBoundary) SyncSegmentToLine(circleBoundary);
            return true;
        }

        var (left, right) = SplitAt(target, hit.X, hit.Y);
        if (left is null || right is null) return false;
        double leftDistance = ChainDistance(left, clickX, clickY), rightDistance = ChainDistance(right, clickX, clickY);
        var retained = leftDistance < rightDistance ? right : left;
        if (target is LineSegment originalLine && retained is LineSegment retainedLine)
            retainedLine.LegacyRef = originalLine.LegacyRef;
        Segments[index] = retained;
        if (retained is LineSegment targetLine) SyncSegmentToLine(targetLine);
        if (boundary is LineSegment boundaryLine) SyncSegmentToLine(boundaryLine);
        return true;
    }

    /// <summary>Trims a legacy target wall through the polymorphic API and synchronizes its retained geometry.</summary>
    /// <param name="boundary">The polymorphic segment used as the trimming boundary.</param>
    /// <param name="target">The legacy wall to trim.</param>
    /// <param name="clickX">The X coordinate selecting the side to remove.</param>
    /// <param name="clickY">The Y coordinate selecting the side to remove.</param>
    /// <returns>True if the target was replaced by its retained portion.</returns>
    public bool Trim(SketchSegment boundary, LineSeg target, double clickX, double clickY)
    {
        if (boundary is null || target is null) return false;
        return TrimLegacyTarget(boundary, target, clickX, clickY);
    }

    /// <summary>Trim legacy walls by delegating to matching polymorphic segments.</summary>
    /// <param name="boundary">The legacy wall used as the trimming boundary.</param>
    /// <param name="target">The legacy wall to trim.</param>
    /// <param name="clickX">The X coordinate selecting the side to remove.</param>
    /// <param name="clickY">The Y coordinate selecting the side to remove.</param>
    /// <returns>True if the target was trimmed.</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when a required segment is null.</exception>
    public bool Trim(LineSeg boundary, LineSeg target, double clickX, double clickY)
    {
        // Match by endpoint coordinates so the legacy API uses the same geometry as the UI.
        SketchSegment? bSeg = null, tSeg = null;
        foreach (var s in Segments)
        {
            if (s is LineSegment ls)
            {
                if (Math.Abs(ls.X1 - boundary.X1) < 0.01 && Math.Abs(ls.Y1 - boundary.Y1) < 0.01
                    && Math.Abs(ls.X2 - boundary.X2) < 0.01 && Math.Abs(ls.Y2 - boundary.Y2) < 0.01)
                    bSeg = s;
                if (Math.Abs(ls.X1 - target.X1) < 0.01 && Math.Abs(ls.Y1 - target.Y1) < 0.01
                    && Math.Abs(ls.X2 - target.X2) < 0.01 && Math.Abs(ls.Y2 - target.Y2) < 0.01)
                    tSeg = s;
            }
        }
        if (bSeg is not null && tSeg is not null)
        {
            bool ok = Trim(bSeg, tSeg, clickX, clickY);
            if (ok) SyncSegmentToLine(bSeg as LineSegment);
            if (ok) SyncSegmentToLine(tSeg as LineSegment);
            return ok;
        }
        // Older sketches may not yet have matching polymorphic segments.
        var tempB = new LineSegment(boundary.X1, boundary.Y1, boundary.X2, boundary.Y2)
            { HWall = boundary.HWall, TWall = boundary.TWall, Name = boundary.Name ?? "" };
        var tempT = new LineSegment(target.X1, target.Y1, target.X2, target.Y2)
            { HWall = target.HWall, TWall = target.TWall, Name = target.Name ?? "" };
        return Trim(tempB, tempT, clickX, clickY);
    }

    /// <summary>Synchronizes a line segment with its directly paired legacy wall after trimming or editing.</summary>
    /// <param name="ls">The line segment whose geometry and wall properties are copied.</param>
    void SyncSegmentToLine(LineSegment? ls)
    {
        if (ls is null) return;
        var l = ls.LegacyRef;
        if (l is null) return;
        l.X1 = ls.X1; l.Y1 = ls.Y1; l.X2 = ls.X2; l.Y2 = ls.Y2;
        l.HWall = ls.HWall; l.TWall = ls.TWall; l.Name = ls.Name ?? "";
        l.Nodes.Clear();
        foreach (var n in ls.Nodes) l.Nodes.Add(new WallNode(n.X, n.Y));
    }

    /// <summary>Restores legacy links once after JSON loading, where LegacyRef is not serialized.
    /// Coordinate matching is restricted to this pre-mutation restoration and checks both endpoints.</summary>
    public void RebuildLegacyLinks()
    {
        var keep = new List<SketchSegment>();
        var used = new List<LineSeg>();
        foreach (var l in Lines)
        {
            LineSegment? match = null;
            foreach (var s in Segments)
                if (s is LineSegment ls
                    && !used.Contains(ls.LegacyRef!)
                    && Math.Abs(ls.X1 - l.X1) < 0.01 && Math.Abs(ls.Y1 - l.Y1) < 0.01
                    && Math.Abs(ls.X2 - l.X2) < 0.01 && Math.Abs(ls.Y2 - l.Y2) < 0.01)
                { match = ls; break; }
            if (match is null)
            {
                match = new LineSegment(l.X1, l.Y1, l.X2, l.Y2)
                    { HWall = l.HWall, TWall = l.TWall, Name = l.Name ?? "" };
                foreach (var n in l.Nodes) match.Nodes.Add(new WallNode(n.X, n.Y));
            }
            match.LegacyRef = l;
            used.Add(l);
            keep.Add(match);
        }
        foreach (var s in Segments) if (s is not LineSegment) keep.Add(s);
        Segments.Clear();
        foreach (var s in keep) Segments.Add(s);
    }

    /// <summary>Trims a polymorphic target against a legacy boundary wall.</summary>
    /// <param name="boundary">The legacy wall used as the trimming boundary.</param>
    /// <param name="target">The segment to trim; it must be stored in <see cref="Segments"/>.</param>
    /// <param name="clickX">The X coordinate selecting the side to remove.</param>
    /// <param name="clickY">The Y coordinate selecting the side to remove.</param>
    /// <returns>True if the target was replaced by its retained portion.</returns>
    public bool Trim(LineSeg boundary, SketchSegment target, double clickX, double clickY)
    {
        if (boundary is null || target is null) return false;
        return Trim(ToLineSegment(boundary), target, clickX, clickY);
    }

    bool TrimLegacyTarget(SketchSegment boundary, LineSeg target, double clickX, double clickY)
    {
        var targetSegment = FindLegacySegment(target);
        bool addedTemporary = targetSegment is null;
        targetSegment ??= ToLineSegment(target);
        if (addedTemporary) Segments.Add(targetSegment);
        int targetIndex = Segments.IndexOf(targetSegment);

        bool trimmed = Trim(boundary, targetSegment, clickX, clickY);
        if (!trimmed)
        {
            if (addedTemporary && targetIndex >= 0 && targetIndex < Segments.Count
                && ReferenceEquals(Segments[targetIndex], targetSegment))
                Segments.RemoveAt(targetIndex);
            return false;
        }

        if (targetIndex >= 0 && targetIndex < Segments.Count && Segments[targetIndex] is LineSegment retained)
        {
            CopyToLegacyLine(retained, target);
            if (addedTemporary && ReferenceEquals(Segments[targetIndex], retained))
                Segments.RemoveAt(targetIndex);
        }
        return true;
    }

    static LineSegment ToLineSegment(LineSeg source)
    {
        var segment = new LineSegment(source.X1, source.Y1, source.X2, source.Y2)
        {
            HWall = source.HWall, TWall = source.TWall, Name = source.Name ?? ""
        };
        foreach (var node in source.Nodes) segment.Nodes.Add(new WallNode(node.X, node.Y));
        return segment;
    }

    LineSegment? FindLegacySegment(LineSeg source)
    {
        foreach (var segment in Segments)
            if (segment is LineSegment line
                && line.X1 == source.X1 && line.Y1 == source.Y1
                && line.X2 == source.X2 && line.Y2 == source.Y2)
                return line;
        return null;
    }

    static void CopyToLegacyLine(LineSegment source, LineSeg destination)
    {
        destination.X1 = source.X1; destination.Y1 = source.Y1;
        destination.X2 = source.X2; destination.Y2 = source.Y2;
        destination.HWall = source.HWall; destination.TWall = source.TWall; destination.Name = source.Name;
        destination.Nodes.Clear();
        foreach (var node in source.Nodes) destination.Nodes.Add(new WallNode(node.X, node.Y));
    }

    /// <summary>Reports whether a segment can be extended; extension is deferred to the next implementation round.</summary>
    /// <param name="target">The target segment.</param>
    /// <param name="fromEnd">True to extend the end, false to extend the start.</param>
    /// <returns>False because extension is not implemented in this round.</returns>
    public bool Extend(SketchSegment target, bool fromEnd) => false;

    static ArcSegment CopyArc(ArcSegment source, double start, double end) => new()
    {
        CX = source.CX, CY = source.CY, Radius = source.Radius, StartAngle = start, EndAngle = end,
        Clockwise = source.Clockwise, HWall = source.HWall, TWall = source.TWall, Name = source.Name
    };

    static bool AngleOnArc(double angle, double start, double end, bool clockwise)
    {
        if (start < 0) start += 2 * Math.PI;
        if (end < 0) end += 2 * Math.PI;
        return !clockwise
            ? (start <= end ? angle >= start && angle <= end : angle >= start || angle <= end)
            : (start >= end ? angle <= start && angle >= end : angle <= start || angle >= end);
    }

    static List<(double X, double Y)> FindChainIntersections(SketchSegment a, SketchSegment b)
    {
        var result = new List<(double X, double Y)>();
        var first = a.Chain(); var second = b.Chain();
        for (int i = 0; i + 1 < first.Length; i++)
            for (int j = 0; j + 1 < second.Length; j++)
                foreach (var point in Intersections.LineLine(first[i].X, first[i].Y, first[i + 1].X, first[i + 1].Y,
                             second[j].X, second[j].Y, second[j + 1].X, second[j + 1].Y))
            {
                bool duplicate = false;
                foreach (var existing in result)
                    if (Math.Abs(existing.X - point.X) < 1e-6 && Math.Abs(existing.Y - point.Y) < 1e-6) { duplicate = true; break; }
                if (!duplicate) result.Add(point);
            }
        return result;
    }

    static double ChainDistance(SketchSegment segment, double x, double y)
    {
        var points = segment.Chain();
        double best = double.MaxValue;
        for (int i = 0; i + 1 < points.Length; i++)
        {
            double dx = points[i + 1].X - points[i].X, dy = points[i + 1].Y - points[i].Y;
            double lengthSquared = dx * dx + dy * dy;
            double t = lengthSquared < 1e-9 ? 0 : Math.Clamp(((x - points[i].X) * dx + (y - points[i].Y) * dy) / lengthSquared, 0, 1);
            double qx = points[i].X + t * dx - x, qy = points[i].Y + t * dy - y;
            best = Math.Min(best, Math.Sqrt(qx * qx + qy * qy));
        }
        return best;
    }

    /// <summary>Finds the nearest eligible geometry feature within the screen-space snap radius.</summary>
    /// <param name="x">Cursor X coordinate in sketch space.</param>
    /// <param name="y">Cursor Y coordinate in sketch space.</param>
    /// <param name="zoom">Current view zoom.</param>
    /// <param name="mask">Kinds of features eligible for snapping.</param>
    /// <param name="snapPx">Maximum snap distance in screen pixels.</param>
    /// <param name="gridStep">Grid spacing in sketch units.</param>
    /// <returns>The nearest snap candidate, or an unfound result at the cursor position.</returns>
    public SnapResult SnapTo(double x, double y, double zoom, SnapMask mask, double snapPx = 8, double gridStep = 10)
    {
        double r = snapPx / Math.Max(0.05, zoom);
        double bestD = r;
        var best = new SnapResult { X = x, Y = y, Found = false };

        void Try(double sx, double sy, SnapMask kind)
        {
            double d = Math.Sqrt((sx - x) * (sx - x) + (sy - y) * (sy - y));
            if (d < bestD) { bestD = d; best = new SnapResult { X = sx, Y = sy, Kind = kind, Found = true }; }
        }

        if ((mask & SnapMask.End) != 0)
            foreach (var l in Lines) { Try(l.X1, l.Y1, SnapMask.End); Try(l.X2, l.Y2, SnapMask.End); }

        if ((mask & SnapMask.Mid) != 0)
        {
            foreach (var l in Lines)
            {
                Try(0.5 * (l.X1 + l.X2), 0.5 * (l.Y1 + l.Y2), SnapMask.Mid);
                foreach (var n in l.Nodes) Try(n.X, n.Y, SnapMask.Mid);
            }
        }

        if ((mask & SnapMask.Center) != 0)
            foreach (var s in Segments)
            {
                if (s is CircleSegment c) Try(c.CX, c.CY, SnapMask.Center);
                else if (s is ArcSegment a) Try(a.CX, a.CY, SnapMask.Center);
                else if (s is EllipseSegment e) Try(e.CX, e.CY, SnapMask.Center);
                else if (s is RectSegment rr) Try(rr.X + rr.W / 2, rr.Y + rr.H / 2, SnapMask.Center);
            }

        if ((mask & SnapMask.Intersection) != 0)
            for (int i = 0; i < Lines.Count; i++)
                for (int j = i + 1; j < Lines.Count; j++)
                    if (LineLineIntersect(Lines[i], Lines[j], out double ix, out double iy))
                        Try(ix, iy, SnapMask.Intersection);

        if ((mask & SnapMask.Grid) != 0)
            Try(Math.Round(x / gridStep) * gridStep, Math.Round(y / gridStep) * gridStep, SnapMask.Grid);

        return best;
    }

    static bool LineLineIntersect(LineSeg a, LineSeg b, out double x, out double y)
    {
        double dx1 = a.X2 - a.X1, dy1 = a.Y2 - a.Y1;
        double dx2 = b.X2 - b.X1, dy2 = b.Y2 - b.Y1;
        double den = dx1 * dy2 - dy1 * dx2;
        if (Math.Abs(den) < 1e-12) { x = y = 0; return false; }
        double t = ((b.X1 - a.X1) * dy2 - (b.Y1 - a.Y1) * dx2) / den;
        double u = ((b.X1 - a.X1) * dy1 - (b.Y1 - a.Y1) * dx1) / den;
        if (t < 0 || t > 1 || u < 0 || u > 1) { x = y = 0; return false; }
        x = a.X1 + t * dx1; y = a.Y1 + t * dy1;
        return true;
    }

    /// <summary>Replaces this sketch's contents rather than appending them; the model is the single writer.</summary>
    /// <param name="src">Sketch whose lines, zones, and gates replace the current contents.</param>
    public void ReplaceWith(Sketch src)
    {
        Segments.Clear();
        Lines.Clear(); Zones.Clear(); Gates.Clear();
        foreach (var l in src.Lines) Lines.Add(l);
        foreach (var s in src.Segments) Segments.Add(s.Clone());
        foreach (var z in src.Zones) Zones.Add(z);
        foreach (var g in src.Gates) Gates.Add(g);
        LastNote = null;
    }

    /// <summary>Clears all sketch contents and the last build note.</summary>
    public void ClearAll() { Segments.Clear(); Lines.Clear(); Zones.Clear(); Gates.Clear(); LastNote = null; }

    static double Dist(double ax, double ay, double bx, double by)
    { double dx = ax - bx, dy = ay - by; return Math.Sqrt(dx * dx + dy * dy); }

    /// <summary>Замкнут ли контур: ни один конец линии не висит в воздухе.</summary>
    public bool IsClosed(double tol = 1.5)
    {
        int n = Lines.Count;
        if (n < 3) return false;
        foreach (var l in Lines)
        {
            if (!EndpointSupported(l.X1, l.Y1, l, tol)) return false;
            if (!EndpointSupported(l.X2, l.Y2, l, tol)) return false;
        }
        return true;
    }

    bool EndpointSupported(double x, double y, LineSeg self, double tol)
    {
        foreach (var o in Lines)
        {
            if (ReferenceEquals(o, self)) continue;
            if (DistToSeg(x, y, o) <= tol) return true;
        }
        return false;
    }

    /// <summary>Удалить линии с висячими концами (не опирающимися на другие стенки).</summary>
    public int PruneDangling(double tol = 1.5)
    {
        int removed = 0;
        bool changed;
        do
        {
            changed = false;
            foreach (var l in Lines.ToArray())
            {
                if (!EndpointSupported(l.X1, l.Y1, l, tol) || !EndpointSupported(l.X2, l.Y2, l, tol))
                {
                    Lines.Remove(l); removed++; changed = true;
                }
            }
        } while (changed && Lines.Count > 0);
        return removed;
    }

    /// <summary>Проверка портов. «Вход/выход» больше не различаются: порт сам становится
    /// источником или стоком по знаку перепада. Правило «вывод ниже ввода» снято.</summary>
    public string? ValidatePorts()
    {
        if (Zones.Count == 0) return "Задайте хотя бы один порт (краевое условие)";
        LastNote = null;
        double pMin = double.MaxValue, pMax = double.MinValue;
        int open = 0;
        foreach (var z in Zones)
        {
            double pAbs = Components.Atmosphere + z.Pressure * 1000.0;
            if (pAbs <= 1000.0) return "Абсолютное давление порта должно быть выше нуля";
            if (!z.IsOpen) continue;
            open++;
            pMin = Math.Min(pMin, z.Pressure); pMax = Math.Max(pMax, z.Pressure);
        }
        if (open == 0) return "Все порты закрыты — нет краевых условий давления";
        if (pMax - pMin < 1e-9) LastNote = "Давления всех портов равны — течения не будет";
        return null;
    }

    /// <summary>Растеризация эскиза в решатель: линии → стенки, BFS «снаружи»,
    /// зоны → ячейки-порты с фиксированным давлением.</summary>
    public FluidSolver? BuildSolver(int cell, out string? warning)
    {
        warning = null;
        if (Lines.Count < 3) { warning = "Нужно минимум 3 линии"; return null; }
        if (!IsClosed()) { warning = "Контур не замкнут — достройте линии"; return null; }
        if (ValidatePorts() is { } vz) { warning = vz; return null; }

        // габарит по ВСЕМ точкам ломаной: узел за габаритом концов иначе был бы обрезан
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var l in Lines) { var b = l.Chain(); foreach (var p in b) { if(p.X<minX)minX=p.X; if(p.Y<minY)minY=p.Y; if(p.X>maxX)maxX=p.X; if(p.Y>maxY)maxY=p.Y; } }
        foreach (var s in Segments) { var b = s.Bounds(); if(b.MinX<minX)minX=b.MinX; if(b.MinY<minY)minY=b.MinY; if(b.MaxX>maxX)maxX=b.MaxX; if(b.MaxY>maxY)maxY=b.MaxY; }
        if (minX == double.MaxValue) { warning = "Нет геометрии"; return null; }
        minX -= 2*cell; minY -= 2*cell; maxX += 2*cell; maxY += 2*cell;
        int W = (int)((maxX - minX) / cell) + 3, H = (int)((maxY - minY) / cell) + 3;
        if (Rasterize(minX, minY, W, H, cell, out var solid, out var zoneCells, out var wallLine) is { } rz)
        { warning = rz; return null; }

        var solver = new FluidSolver(cell, minX, minY, W, H) { Solid = solid };
        FillZoneSpecs(solver, zoneCells);
        FillWallProps(solver, wallLine);
        solver.Initialize();
        return solver;
    }

    /// <summary>Параметры теплообмена стенок: ячейка стенки → линия эскиза (h, T). Арматура и порты
    /// без параметров — теплоизолированы (h = 0).</summary>
    void FillWallProps(FluidSolver solver, int[] wallLine)
    {
        for (int k = 0; k < wallLine.Length; k++)
        {
            int li = wallLine[k];
            if (li >= 0 && li < Lines.Count) { solver.WallH[k] = Lines[li].HWall; solver.WallT[k] = Lines[li].TWall; }
            else { solver.WallH[k] = 0; solver.WallT[k] = 0; }
        }
        // Negative wallLine values encode the corresponding new segment index.
        for (int k = 0; k < wallLine.Length; k++)
        {
            int li = wallLine[k];
            if (li >= 0) continue;
            int si = -(li + 1);
            if (si >= 0 && si < Segments.Count)
            {
                var seg = Segments[si];
                solver.WallH[k] = seg switch { LineSegment ls => ls.HWall, PolylineSegment ps => ps.HWall,
                                                RectSegment rs => rs.HWall, CircleSegment cs => cs.HWall,
                                                SplineSegment sp => sp.HWall, BezierSegment bz => bz.HWall, _ => 0 };
                solver.WallT[k] = seg switch { LineSegment ls => ls.TWall, PolylineSegment ps => ps.TWall,
                                                RectSegment rs => rs.TWall, CircleSegment cs => cs.TWall,
                                                SplineSegment sp => sp.TWall, BezierSegment bz => bz.TWall, _ => 0 };
            }
        }
    }

    /// <summary>Раскладка зон по решателю: пустые/закрытые порты — без ячеек (стенка).</summary>
    void FillZoneSpecs(FluidSolver solver, List<List<int>> zoneCells)
    {
        solver.ZoneSpecs.Clear();
        Array.Fill(solver.PortZone, -1);
        for (int zi = 0; zi < Zones.Count; zi++)
        {
            var z = Zones[zi];
            var cells = zi < zoneCells.Count ? zoneCells[zi] : new List<int>();
            foreach (int k in cells) solver.PortZone[k] = zi;
            solver.ZoneSpecs.Add(new ZoneSpec { P = z.Pressure, T = z.Temperature, Comp = z.Comp, Cells = cells });
        }
    }

    /// <summary>Растеризация геометрии в готовую сетку (minX,minY,W,H,cell):
    /// 1 — стенка, 2 — снаружи, 0 — расчётная область; открытые порты становятся ячейками области.
    /// Возвращает текст ошибки или null.</summary>
    public string? Rasterize(double minX, double minY, int W, int H, int cell,
                             out byte[] solidOut, out List<List<int>> zoneCellsOut, out int[] wallLineOut)
    {
        var solid = new byte[W * H];
        var zoneCells = new List<List<int>>();
        var wallLine = new int[W * H];
        Array.Fill(wallLine, -1);
        solidOut = solid; zoneCellsOut = zoneCells; wallLineOut = wallLine;
        int Idx(int i, int j) => j * W + i;
        void Mark(double x, double y, int li)
        {
            int i = (int)((x - minX) / cell), j = (int)((y - minY) / cell);
            if (i >= 0 && j >= 0 && i < W && j < H) { int k = Idx(i, j); solid[k] = 1; wallLine[k] = li; }
        }

        // по каждому подотрезку цепочки — той же формулой шага, что и для прямой:
        // при пустом Nodes результат побитово прежний
        for (int li = 0; li < Lines.Count; li++)
        {
            var pts = Lines[li].Chain();
            for (int seg = 0; seg + 1 < pts.Length; seg++)
            {
                double ax = pts[seg].X, ay = pts[seg].Y, bx = pts[seg + 1].X, by = pts[seg + 1].Y;
                double len = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
                int steps = Math.Max(2, (int)(len / (cell * 0.5)));
                for (int s = 0; s <= steps; s++)
                {
                    double t = (double)s / steps;
                    Mark(ax + (bx - ax) * t, ay + (by - ay) * t, li);
                }
            }
        }

        // New polymorphic segments are rasterized through their ordered point chains.
        for (int si = 0; si < Segments.Count; si++)
        {
            var seg = Segments[si];
            var pts = seg.Chain();
            for (int s = 0; s + 1 < pts.Length; s++)
            {
                double ax = pts[s].X, ay = pts[s].Y, bx = pts[s+1].X, by = pts[s+1].Y;
                double len = Math.Sqrt((bx-ax)*(bx-ax)+(by-ay)*(by-ay));
                int steps = Math.Max(2, (int)(len / (cell * 0.5)));
                for (int t = 0; t <= steps; t++)
                {
                    double f = (double)t / steps;
                    Mark(ax + (bx-ax)*f, ay + (by-ay)*f, -(si + 1));
                }
            }
        }

        // Арматура: открытая — проход (ничего не добавляем; контурные линии не разрезаются),
        // закрытая — преграда-стенка
        foreach (var gt in Gates)
        {
            double gx = gt.X2 - gt.X1, gy = gt.Y2 - gt.Y1;
            double glen = Math.Sqrt(gx * gx + gy * gy);
            if (glen < 2 * cell)
                return $"Арматура короче двух ячеек ({glen / cell:F1} яч.) — проём был бы перекрыт";
            if (gt.IsOpen) continue;
            int gsteps = Math.Max(2, (int)(glen / (cell * 0.25)));
            for (int s = 0; s <= gsteps; s++)
            {
                double t = (double)s / gsteps;
                double x = gt.X1 + gx * t, y = gt.Y1 + gy * t;
                int i = (int)((x - minX) / cell), j = (int)((y - minY) / cell);
                if (i < 0 || j < 0 || i >= W || j >= H) continue;
                solid[Idx(i, j)] = 1;
            }
        }

        // BFS от рамки: всё достижимое — «снаружи»
        var q = new Queue<int>();
        for (int i = 0; i < W; i++) { q.Enqueue(Idx(i, 0)); q.Enqueue(Idx(i, H - 1)); }
        for (int j = 0; j < H; j++) { q.Enqueue(Idx(0, j)); q.Enqueue(Idx(W - 1, j)); }
        while (q.Count > 0)
        {
            int k = q.Dequeue();
            if (solid[k] != 0) continue;
            solid[k] = 2;
            int i = k % W, j = k / W;
            if (i > 0) q.Enqueue(k - 1);
            if (i < W - 1) q.Enqueue(k + 1);
            if (j > 0) q.Enqueue(k - W);
            if (j < H - 1) q.Enqueue(k + W);
        }

        int interiorCount = 0;
        for (int k = 0; k < W * H; k++) if (solid[k] == 0) interiorCount++;
        if (interiorCount < 10) return "Внутри контура нет расчётной области";

        bool AdjacentInterior(int i, int j)
        {
            if (i < 1 || j < 1 || i >= W - 1 || j >= H - 1) return false;
            return solid[Idx(i - 1, j)] == 0 || solid[Idx(i + 1, j)] == 0
                || solid[Idx(i, j - 1)] == 0 || solid[Idx(i, j + 1)] == 0;
        }

        // Порты: ячейки стенки в прямоугольнике зоны, граничащие с внутренней областью
        for (int zi = 0; zi < Zones.Count; zi++)
        {
            var z = Zones[zi];
            var portCells = new List<int>();
            zoneCells.Add(portCells);
            if (!z.IsOpen) continue;                   // заглушённый порт — стенка
            for (int pad = 0; pad <= 2 && portCells.Count == 0; pad++)
            {
                int i0 = Math.Max(1, (int)((Math.Min(z.X1, z.X2) - pad * cell - minX) / cell));
                int i1 = Math.Min(W - 2, (int)((Math.Max(z.X1, z.X2) + pad * cell - minX) / cell));
                int j0 = Math.Max(1, (int)((Math.Min(z.Y1, z.Y2) - pad * cell - minY) / cell));
                int j1 = Math.Min(H - 2, (int)((Math.Max(z.Y1, z.Y2) + pad * cell - minY) / cell));
                for (int j = j0; j <= j1; j++)
                    for (int i = i0; i <= i1; i++)
                    {
                        int k = Idx(i, j);
                        if (solid[k] == 1 && AdjacentInterior(i, j))
                        {
                            solid[k] = 0;                 // порт — открытая ячейка с фиксированным давлением
                            portCells.Add(k);
                        }
                    }
            }
            if (portCells.Count == 0) return $"Порт {(zi + 1)} не примыкает к стенке контура";
        }
        return null;
    }

    /// <summary>Warm-start: применить новые состояния портов/арматуры к уже идущему расчёту
    /// без сброса полей (U, P, T, состав сохраняются).</summary>
    public bool TryApplyBoundary(FluidSolver solver, out string? warning)
    {
        warning = null;
        if (ValidatePorts() is { } vz) { warning = vz; return false; }
        if (Rasterize(solver.OriginX, solver.OriginY, solver.W, solver.H, solver.Cell,
                      out var solid, out var zoneCells, out var wallLine) is { } err)
        { warning = err; return false; }
        if (solid.Length != solver.Solid.Length) { warning = "Сетка изменилась — перезапустите расчёт"; return false; }
        Array.Copy(solid, solver.Solid, solid.Length);
        FillZoneSpecs(solver, zoneCells);
        FillWallProps(solver, wallLine);
        solver.RefreshMasks();
        return true;
    }
}

/// <summary>
/// Команды правки узлов. Решения принимает модель, окно только вызывает и перерисовывает.
/// Поэтому сценарий клавиш/мыши проверяется без окна и без ввода (audit T26).
/// Стыки (концы стенок) не перемещаются и не удаляются — решение владельца.
/// </summary>
public static class NodeEdit
{
    /// <summary>Узел можно удалить: только промежуточный, индекс в границах списка.</summary>
    public static bool CanDeleteNode(LineSeg? l, int idx)
        => l is not null && idx >= 0 && idx < l.Nodes.Count;

    /// <summary>Вставить узел в проекцию курсора на ближайший подотрезок. -1 — отказ (вне радиуса).</summary>
    public static int InsertAt(LineSeg l, double x, double y, double zoom)
        => l.InsertNodeNear(x, y, zoom);

    /// <summary>Вставить узел в середину самого длинного подотрезка; возвращает индекс.</summary>
    public static int InsertMid(LineSeg l)
    {
        int seg = l.LongestSegmentIndex();
        l.InsertNodeMid(seg);
        return seg;
    }

    /// <summary>Сдвинуть узел. false — индекс вне границ (стык сдвинуть нельзя).</summary>
    public static bool Move(LineSeg l, int idx, double dx, double dy)
    {
        if (!CanDeleteNode(l, idx)) return false;
        l.Nodes[idx].X += dx; l.Nodes[idx].Y += dy;
        return true;
    }

    /// <summary>Удалить промежуточный узел; стенка спрямляется через соседей.</summary>
    public static bool Remove(LineSeg l, int idx)
    {
        if (!CanDeleteNode(l, idx)) return false;
        l.Nodes.RemoveAt(idx);
        return true;
    }

    /// <summary>Следующая стенка по кругу; null — стенок нет.</summary>
    public static LineSeg? NextWall(Sketch sk, LineSeg? cur)
    {
        if (sk.Lines.Count == 0) return null;
        int i = cur is null ? -1 : sk.Lines.IndexOf(cur);
        return sk.Lines[(i + 1) % sk.Lines.Count];
    }

    /// <summary>Следующий узел по кругу; -1 — узлов нет.</summary>
    public static int NextNode(LineSeg l, int cur)
        => l.Nodes.Count == 0 ? -1 : (cur + 1) % l.Nodes.Count;

    /// <summary>Finds wall endpoints that converge near the specified point. Intermediate nodes are excluded because they are edited through Insert, Move, and Remove.</summary>
    /// <param name="sk">The sketch whose wall endpoints are searched.</param>
    /// <param name="x">The world-space X coordinate of the junction.</param>
    /// <param name="y">The world-space Y coordinate of the junction.</param>
    /// <param name="tol">The maximum endpoint distance from the junction.</param>
    /// <returns>The matching line endpoints and whether each match is a start endpoint.</returns>
    /// <exception cref="NullReferenceException"><paramref name="sk"/> is null.</exception>
    public static List<(LineSeg line, bool isStart)> WeldGroup(Sketch sk, double x, double y, double tol = 1.5)
    {
        var g = new List<(LineSeg line, bool isStart)>();
        foreach (var l in sk.Lines)
        {
            if (DistW(l.X1, l.Y1, x, y) <= tol) g.Add((l, true));
            if (DistW(l.X2, l.Y2, x, y) <= tol) g.Add((l, false));
        }
        return g;
    }

    /// <summary>Moves all converging endpoints together and rolls the move back if the sketch would become open.</summary>
    /// <param name="sk">The sketch whose endpoints are moved.</param>
    /// <param name="group">The endpoints that form the junction.</param>
    /// <param name="dx">The world-space X displacement.</param>
    /// <param name="dy">The world-space Y displacement.</param>
    /// <returns><see langword="true"/> if the move is accepted; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="NullReferenceException"><paramref name="sk"/> is null.</exception>
    public static bool TryMoveWeld(Sketch sk, List<(LineSeg line, bool isStart)> group, double dx, double dy)
    {
        if (group is null || group.Count == 0) return false;
        if (dx == 0 && dy == 0) return true;
        var save = new (double x, double y)[group.Count];
        for (int i = 0; i < group.Count; i++)
        {
            var (l, s) = group[i];
            save[i] = s ? (l.X1, l.Y1) : (l.X2, l.Y2);
        }
        for (int i = 0; i < group.Count; i++)
        {
            var (l, s) = group[i];
            if (s) { l.X1 = save[i].x + dx; l.Y1 = save[i].y + dy; }
            else { l.X2 = save[i].x + dx; l.Y2 = save[i].y + dy; }
        }
        if (sk.IsClosed()) return true;
        for (int i = 0; i < group.Count; i++)
        {
            var (l, s) = group[i];
            if (s) { l.X1 = save[i].x; l.Y1 = save[i].y; }
            else { l.X2 = save[i].x; l.Y2 = save[i].y; }
        }
        return false;
    }

    /// <summary>Returns unique wall endpoints in the order in which their walls appear in the sketch.</summary>
    /// <param name="sk">The sketch whose wall endpoints are enumerated.</param>
    /// <returns>The unique junction coordinates.</returns>
    /// <exception cref="NullReferenceException"><paramref name="sk"/> is null.</exception>
    public static List<(double x, double y)> JunctionPoints(Sketch sk)
    {
        var pts = new List<(double x, double y)>();
        foreach (var l in sk.Lines) { AddUnique(pts, l.X1, l.Y1); AddUnique(pts, l.X2, l.Y2); }
        return pts;
    }

    /// <summary>Returns the next junction in cyclic order, or <see cref="double.NaN"/> coordinates when none exist.</summary>
    /// <param name="sk">The sketch whose junctions are enumerated.</param>
    /// <param name="cx">The current junction's world-space X coordinate.</param>
    /// <param name="cy">The current junction's world-space Y coordinate.</param>
    /// <param name="hasCur">Whether the current coordinates identify a junction to advance from.</param>
    /// <returns>The next junction coordinates, or (<see cref="double.NaN"/>, <see cref="double.NaN"/>) if there are no junctions.</returns>
    /// <exception cref="NullReferenceException"><paramref name="sk"/> is null.</exception>
    public static (double x, double y) NextJunction(Sketch sk, double cx, double cy, bool hasCur)
    {
        var pts = JunctionPoints(sk);
        if (pts.Count == 0) return (double.NaN, double.NaN);
        int cur = -1;
        if (hasCur)
            for (int i = 0; i < pts.Count; i++)
                if (Math.Abs(pts[i].x - cx) < 1.5 && Math.Abs(pts[i].y - cy) < 1.5) { cur = i; break; }
        return pts[(cur + 1) % pts.Count];
    }

    static void AddUnique(List<(double x, double y)> pts, double x, double y)
    {
        foreach (var q in pts) if (Math.Abs(q.x - x) < 1.5 && Math.Abs(q.y - y) < 1.5) return;
        pts.Add((x, y));
    }

    static double DistW(double ax, double ay, double bx, double by)
    { double dx = ax - bx, dy = ay - by; return Math.Sqrt(dx * dx + dy * dy); }
}
