using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.ProtocolHelpers;

namespace BNLReloadedServer.Bots;

// The solid part of a slope cell. A slope block's VData marks cut corners (SlopeBuilder.IsCorner: a set bit is a
// cut corner); the client builds the cell's mesh and collider as the convex hull of the corners that remain, so a
// shot or a drill is stopped by that hull, not by the whole cell and not by nothing. One corner cut leaves 7/8 of
// the cell solid. Hulls are built once per VData byte as the planes of their faces.
public static class SlopeSolid
{
    private static readonly Vector3[] CornerPoints = CoordsHelper.AllCorners
        .Select(c => new Vector3(c is BlockCorner.C100 or BlockCorner.C110 or BlockCorner.C101 or BlockCorner.C111 ? 1 : 0,
                                 c is BlockCorner.C010 or BlockCorner.C110 or BlockCorner.C011 or BlockCorner.C111 ? 1 : 0,
                                 c is BlockCorner.C001 or BlockCorner.C011 or BlockCorner.C101 or BlockCorner.C111 ? 1 : 0))
        .ToArray();

    // null: the remaining corners enclose no volume (the cell is open).
    private static readonly (Vector3 Normal, float Offset)[]?[] Hulls = Enumerable.Range(0, 256).Select(v => BuildHull((byte)v)).ToArray();

    private static (Vector3, float)[]? BuildHull(byte vdata)
    {
        var points = CoordsHelper.AllCorners.Select((c, i) => (c, i)).Where(p => SlopeBuilder.IsCorner(p.c, vdata))
            .Select(p => CornerPoints[p.i]).ToArray();
        if (points.Length < 4) return null;
        var planes = new List<(Vector3, float)>();
        for (var a = 0; a < points.Length; a++)
        for (var b = a + 1; b < points.Length; b++)
        for (var c = b + 1; c < points.Length; c++)
        {
            var n = Vector3.Cross(points[b] - points[a], points[c] - points[a]);
            if (n.LengthSquared() < 1e-6f) continue;
            n = Vector3.Normalize(n);
            var d = Vector3.Dot(n, points[a]);
            int above = 0, below = 0;
            foreach (var p in points)
            {
                var s = Vector3.Dot(n, p) - d;
                if (s > 1e-4f) above++;
                else if (s < -1e-4f) below++;
            }
            if (above > 0 && below > 0) continue;               // not a face
            if (above > 0) { n = -n; d = -d; }                    // outward normal: every corner on or behind the plane
            if (above == 0 && below == 0) return null;           // all corners coplanar: no volume
            if (!planes.Any(q => Vector3.Dot(q.Item1, n) > 0.9999f && MathF.Abs(q.Item2 - d) < 1e-4f)) planes.Add((n, d));
        }
        return planes.ToArray();
    }

    // Whether a point (in map coordinates) lies inside the solid part of the slope cell with this VData.
    public static bool Contains(ushort vdata, Vector3 cell, Vector3 point)
    {
        if (Hulls[(byte)vdata] is not { } hull) return false;
        var local = point - cell;
        foreach (var (n, d) in hull)
            if (Vector3.Dot(n, local) - d > 1e-4f) return false;
        return true;
    }
}
