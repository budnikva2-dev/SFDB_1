using System;
using System.Collections.Generic;

namespace SFDB_1.Fluid;

/// <summary>
/// Analytic intersections of sketch primitives, intended for trim/extend (stage 3).
/// Methods are static and independent of Sketch state. Point coincidence tolerance is 1e-6.
/// </summary>
public static class Intersections
{
    const double Eps = 1e-12;
    const double DedupEps = 1e-6;

    /// <summary>Finds the intersection of two line segments.</summary>
    /// <param name="ax1">The first endpoint X coordinate of the first segment.</param>
    /// <param name="ay1">The first endpoint Y coordinate of the first segment.</param>
    /// <param name="ax2">The second endpoint X coordinate of the first segment.</param>
    /// <param name="ay2">The second endpoint Y coordinate of the first segment.</param>
    /// <param name="bx1">The first endpoint X coordinate of the second segment.</param>
    /// <param name="by1">The first endpoint Y coordinate of the second segment.</param>
    /// <param name="bx2">The second endpoint X coordinate of the second segment.</param>
    /// <param name="by2">The second endpoint Y coordinate of the second segment.</param>
    /// <returns>Zero or one intersection point.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No exception is thrown by this method.</exception>
    public static List<(double X, double Y)> LineLine(
        double ax1, double ay1, double ax2, double ay2,
        double bx1, double by1, double bx2, double by2)
    {
        var result = new List<(double X, double Y)>();
        double dx1 = ax2 - ax1, dy1 = ay2 - ay1;
        double dx2 = bx2 - bx1, dy2 = by2 - by1;
        double den = dx1 * dy2 - dy1 * dx2;
        if (Math.Abs(den) < Eps) return result; // Parallel or collinear segments have no unique intersection.
        double t = ((bx1 - ax1) * dy2 - (by1 - ay1) * dx2) / den;
        double u = ((bx1 - ax1) * dy1 - (by1 - ay1) * dx1) / den;
        if (t >= 0 && t <= 1 && u >= 0 && u <= 1)
            result.Add((ax1 + t * dx1, ay1 + t * dy1));
        return result;
    }

    /// <summary>Finds the intersection of a line segment and a circle.</summary>
    /// <param name="lx1">The first endpoint X coordinate of the line segment.</param>
    /// <param name="ly1">The first endpoint Y coordinate of the line segment.</param>
    /// <param name="lx2">The second endpoint X coordinate of the line segment.</param>
    /// <param name="ly2">The second endpoint Y coordinate of the line segment.</param>
    /// <param name="cx">The circle center X coordinate.</param>
    /// <param name="cy">The circle center Y coordinate.</param>
    /// <param name="r">The circle radius.</param>
    /// <returns>Zero, one, or two intersection points.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No exception is thrown by this method.</exception>
    public static List<(double X, double Y)> LineCircle(
        double lx1, double ly1, double lx2, double ly2,
        double cx, double cy, double r)
    {
        var result = new List<(double X, double Y)>();
        double dx = lx2 - lx1, dy = ly2 - ly1;
        double fx = lx1 - cx, fy = ly1 - cy;
        double a = dx * dx + dy * dy;
        double b = 2 * (fx * dx + fy * dy);
        double c = fx * fx + fy * fy - r * r;
        double disc = b * b - 4 * a * c;
        if (disc < 0) return result;
        double sq = Math.Sqrt(Math.Max(0, disc));
        foreach (double sign in new[] { -1.0, 1.0 })
        {
            double t = (-b + sign * sq) / (2 * a);
            if (t >= 0 && t <= 1)
                result.Add((lx1 + t * dx, ly1 + t * dy));
        }
        return Dedup(result);
    }

    /// <summary>Finds the intersection of two circles.</summary>
    /// <param name="c1x">The first circle center X coordinate.</param>
    /// <param name="c1y">The first circle center Y coordinate.</param>
    /// <param name="r1">The first circle radius.</param>
    /// <param name="c2x">The second circle center X coordinate.</param>
    /// <param name="c2y">The second circle center Y coordinate.</param>
    /// <param name="r2">The second circle radius.</param>
    /// <returns>Zero, one, or two intersection points.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No exception is thrown by this method.</exception>
    public static List<(double X, double Y)> CircleCircle(
        double c1x, double c1y, double r1,
        double c2x, double c2y, double r2)
    {
        var result = new List<(double X, double Y)>();
        double dx = c2x - c1x, dy = c2y - c1y;
        double d2 = dx * dx + dy * dy, d = Math.Sqrt(d2);
        if (d > r1 + r2 || d < Math.Abs(r1 - r2) || d < Eps) return result;
        double a = (r1 * r1 - r2 * r2 + d2) / (2 * d);
        double h2 = r1 * r1 - a * a;
        if (h2 < 0) return result;
        double h = Math.Sqrt(Math.Max(0, h2));
        double mx = c1x + a * dx / d, my = c1y + a * dy / d;
        if (h < DedupEps) { result.Add((mx, my)); return result; } // A tangent has a single contact point.
        result.Add((mx + h * dy / d, my - h * dx / d));
        result.Add((mx - h * dy / d, my + h * dx / d));
        return result;
    }

    /// <summary>Finds the intersection of a line segment and a circular arc.</summary>
    /// <param name="lx1">The first endpoint X coordinate of the line segment.</param>
    /// <param name="ly1">The first endpoint Y coordinate of the line segment.</param>
    /// <param name="lx2">The second endpoint X coordinate of the line segment.</param>
    /// <param name="ly2">The second endpoint Y coordinate of the line segment.</param>
    /// <param name="acx">The arc center X coordinate.</param>
    /// <param name="acy">The arc center Y coordinate.</param>
    /// <param name="ar">The arc radius.</param>
    /// <param name="startAngle">The start angle of the arc in radians.</param>
    /// <param name="endAngle">The end angle of the arc in radians.</param>
    /// <param name="clockwise">Whether the arc is traversed clockwise.</param>
    /// <returns>The segment-circle intersection points that lie within the arc.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No exception is thrown by this method.</exception>
    public static List<(double X, double Y)> LineArc(
        double lx1, double ly1, double lx2, double ly2,
        double acx, double acy, double ar, double startAngle, double endAngle, bool clockwise)
    {
        var candidates = LineCircle(lx1, ly1, lx2, ly2, acx, acy, ar);
        var result = new List<(double X, double Y)>();
        foreach (var pt in candidates)
        {
            double angle = Math.Atan2(pt.Y - acy, pt.X - acx);
            if (angle < 0) angle += 2 * Math.PI;
            double sa = startAngle, ea = endAngle;
            if (sa < 0) sa += 2 * Math.PI;
            if (ea < 0) ea += 2 * Math.PI;
            bool inArc;
            if (!clockwise)
                inArc = sa <= ea ? (angle >= sa && angle <= ea) : (angle >= sa || angle <= ea);
            else
                inArc = sa >= ea ? (angle <= sa && angle >= ea) : (angle <= sa || angle >= ea);
            if (inArc) result.Add(pt);
        }
        return Dedup(result);
    }

    static List<(double X, double Y)> Dedup(List<(double X, double Y)> pts)
    {
        var unique = new List<(double X, double Y)>();
        foreach (var p in pts)
        {
            bool dup = false;
            foreach (var q in unique)
                if (Math.Abs(p.X - q.X) < DedupEps && Math.Abs(p.Y - q.Y) < DedupEps) { dup = true; break; }
            if (!dup) unique.Add(p);
        }
        return unique;
    }

    /// <summary>Finds the intersection of a line segment and a spline by subdividing the spline chain.</summary>
    /// <param name="lx1">The first endpoint X coordinate of the line segment.</param>
    /// <param name="ly1">The first endpoint Y coordinate of the line segment.</param>
    /// <param name="lx2">The second endpoint X coordinate of the line segment.</param>
    /// <param name="ly2">The second endpoint Y coordinate of the line segment.</param>
    /// <param name="sp">The spline to intersect.</param>
    /// <returns>The distinct intersection points.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No exception is thrown by this method.</exception>
    public static List<(double X, double Y)> LineSpline(
        double lx1, double ly1, double lx2, double ly2, SplineSegment sp)
    {
        var result = new List<(double X, double Y)>();
        var chain = sp.Chain();
        for (int i = 0; i + 1 < chain.Length; i++)
        {
            var sub = LineLine(lx1, ly1, lx2, ly2,
                chain[i].X, chain[i].Y, chain[i+1].X, chain[i+1].Y);
            result.AddRange(sub);
        }
        return Dedup(result);
    }

    /// <summary>Finds the intersection of a line segment and a Bezier curve by subdividing its chain.</summary>
    /// <param name="lx1">The first endpoint X coordinate of the line segment.</param>
    /// <param name="ly1">The first endpoint Y coordinate of the line segment.</param>
    /// <param name="lx2">The second endpoint X coordinate of the line segment.</param>
    /// <param name="ly2">The second endpoint Y coordinate of the line segment.</param>
    /// <param name="bz">The Bezier curve to intersect.</param>
    /// <returns>The distinct intersection points.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No exception is thrown by this method.</exception>
    public static List<(double X, double Y)> LineBezier(
        double lx1, double ly1, double lx2, double ly2, BezierSegment bz)
    {
        var result = new List<(double X, double Y)>();
        var chain = bz.Chain();
        for (int i = 0; i + 1 < chain.Length; i++)
        {
            var sub = LineLine(lx1, ly1, lx2, ly2,
                chain[i].X, chain[i].Y, chain[i+1].X, chain[i+1].Y);
            result.AddRange(sub);
        }
        return Dedup(result);
    }

    /// <summary>Finds spline intersections by subdividing both spline chains.</summary>
    /// <param name="a">The first spline.</param>
    /// <param name="b">The second spline.</param>
    /// <returns>The distinct intersection points.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No exception is thrown by this method.</exception>
    public static List<(double X, double Y)> SplineSpline(SplineSegment a, SplineSegment b)
    {
        var result = new List<(double X, double Y)>();
        var ca = a.Chain(); var cb = b.Chain();
        for (int i = 0; i + 1 < ca.Length; i++)
            for (int j = 0; j + 1 < cb.Length; j++)
            {
                var sub = LineLine(ca[i].X, ca[i].Y, ca[i+1].X, ca[i+1].Y,
                    cb[j].X, cb[j].Y, cb[j+1].X, cb[j+1].Y);
                result.AddRange(sub);
            }
        return Dedup(result);
    }

    /// <summary>Finds Bezier curve intersections by subdividing both curve chains.</summary>
    /// <param name="a">The first Bezier curve.</param>
    /// <param name="b">The second Bezier curve.</param>
    /// <returns>The distinct intersection points.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No exception is thrown by this method.</exception>
    public static List<(double X, double Y)> BezierBezier(BezierSegment a, BezierSegment b)
    {
        var result = new List<(double X, double Y)>();
        var ca = a.Chain(); var cb = b.Chain();
        for (int i = 0; i + 1 < ca.Length; i++)
            for (int j = 0; j + 1 < cb.Length; j++)
            {
                var sub = LineLine(ca[i].X, ca[i].Y, ca[i+1].X, ca[i+1].Y,
                    cb[j].X, cb[j].Y, cb[j+1].X, cb[j+1].Y);
                result.AddRange(sub);
            }
        return Dedup(result);
    }
}
