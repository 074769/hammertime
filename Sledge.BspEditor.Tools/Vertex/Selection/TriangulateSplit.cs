using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Sledge.DataStructures.Geometric;
using Plane = Sledge.DataStructures.Geometric.Plane;

namespace Sledge.BspEditor.Tools.Vertex.Selection
{
    /// <summary>
    /// Triangulates one face of a solid and cuts the solid along the diagonals, giving one convex solid per triangle.
    /// </summary>
    public static class TriangulateSplit
    {
        private const float PlanarEpsilon = 0.02f;
        private const float ConvexEpsilon = 0.05f;

        public class Face
        {
            public Vector3[] Vertices;
            public int Source; // index of the original face this came from
            public bool IsCut; // a new face made by cutting
        }

        /// <param name="faces">Face vertex loops, clockwise seen from outside</param>
        /// <param name="diagonal">Optional pair of vertices: picks the face to split and where its triangles fan from</param>
        /// <returns>The new solids. Null if there is nothing to split or no valid result was found (see failed)</returns>
        public static List<List<Face>> Run(IList<Vector3[]> faces, Tuple<Vector3, Vector3> diagonal, out bool failed)
        {
            failed = false;
            var bent = Enumerable.Range(0, faces.Count).Where(i => !IsPlanar(faces[i])).ToList();
            var candidates = Enumerable.Range(0, faces.Count).Where(i => faces[i].Length > 3).ToList();
            if (!candidates.Any()) return null;

            // The face to split: the one with the chosen diagonal, else a bent one, else the one facing up the most
            var primary = candidates
                .OrderByDescending(i => DiagonalStart(faces[i], diagonal) >= 0)
                .ThenByDescending(i => bent.Contains(i))
                .ThenByDescending(i => Normal(faces[i]).Z)
                .First();
            var poly = faces[primary];
            var start = Math.Max(0, DiagonalStart(poly, diagonal));
            Vector3 Corner(int k) => poly[(start + k) % poly.Length];

            // One cut plane per diagonal, running along the edges that lead away from the face
            var cuts = new List<Plane>();
            for (var k = 2; k <= poly.Length - 2; k++)
            {
                var a = Corner(0);
                var c = Corner(k);
                var depth = Depth(faces, primary, a) + Depth(faces, primary, c);
                var normal = Vector3.Cross(c - a, depth);
                if (normal.LengthSquared() < 1e-6f) normal = Vector3.Cross(c - a, Normal(poly));
                if (normal.LengthSquared() < 1e-6f) { failed = true; return null; }
                normal = Vector3.Normalize(normal);
                // Point the normal at the later corners
                if (Vector3.Dot(normal, Corner(k + 1) - a) < 0) normal = -normal;
                cuts.Add(new Plane(normal, a));
            }

            // Other bent faces may use either diagonal
            var others = bent.Where(i => i != primary).Take(10).ToList();
            for (var mask = 0; mask < 1 << others.Count; mask++)
            {
                var triangulated = new List<Face>();
                for (var i = 0; i < faces.Count; i++)
                {
                    var bit = others.IndexOf(i);
                    var apex = i == primary ? start : bit >= 0 ? (mask >> bit) & 1 : 0;
                    if (i != primary && !bent.Contains(i)) triangulated.Add(new Face { Vertices = faces[i], Source = i });
                    else triangulated.AddRange(Fan(faces[i], apex).Select(t => new Face { Vertices = t, Source = i }));
                }

                var pieces = new List<List<Face>>();
                for (var n = 0; n <= cuts.Count; n++)
                {
                    var bounds = new List<Plane>(); // each keeps what is behind it
                    if (n > 0) bounds.Add(new Plane(-cuts[n - 1].Normal, cuts[n - 1].PointOnPlane));
                    if (n < cuts.Count) bounds.Add(cuts[n]);
                    var piece = Piece(triangulated, bounds, primary);
                    if (piece == null) break;
                    pieces.Add(piece);
                }
                if (pieces.Count == cuts.Count + 1) return pieces;
            }

            failed = true;
            return null;
        }

        /// <summary>The direction of the edge leading from a corner of the face into the rest of the solid</summary>
        private static Vector3 Depth(IList<Vector3[]> faces, int primary, Vector3 corner)
        {
            var own = faces[primary];
            foreach (var face in faces)
            {
                var i = Array.FindIndex(face, x => Vector3.Distance(x, corner) < 0.05f);
                if (i < 0) continue;
                foreach (var next in new[] { face[(i + 1) % face.Length], face[(i + face.Length - 1) % face.Length] })
                {
                    if (own.All(x => Vector3.Distance(x, next) >= 0.05f)) return Vector3.Normalize(next - corner);
                }
            }
            return Vector3.Zero;
        }

        /// <summary>The part of the solid behind all the cut planes, closed with new faces. Null if not a valid solid.</summary>
        private static List<Face> Piece(List<Face> faces, List<Plane> cuts, int primary)
        {
            var parts = faces
                .Select(f => new Face
                {
                    Vertices = cuts.Aggregate(f.Vertices, (v, cut) => Clip(v, cut.Normal, cut.PointOnPlane)),
                    Source = f.Source
                })
                .Where(f => f.Vertices.Length >= 3 && Area(f.Vertices) > 0.01f)
                .ToList();
            if (parts.Count < 3) return null;

            var planes = new List<Plane>();
            var sources = new List<Face>();
            foreach (var part in parts)
            {
                var plane = PlaneOf(part.Vertices);
                if (planes.Any(p => SamePlane(p, plane))) continue;
                planes.Add(plane);
                sources.Add(part);
            }
            foreach (var cut in cuts.Where(c => !planes.Any(p => SamePlane(p, c))))
            {
                planes.Add(cut);
                sources.Add(new Face { Source = primary, IsCut = true });
            }

            var points = parts.SelectMany(x => x.Vertices).ToList();
            if (planes.Any(p => points.Any(v => Vector3.Dot(p.Normal, v) - p.DistanceFromOrigin > ConvexEpsilon))) return null;

            var built = PlanePolyhedron.Build(planes).Polygons;
            if (built.Count < 4) return null;

            return built.Select(pg =>
            {
                var index = Math.Max(0, planes.FindIndex(p => SamePlane(p, pg.Plane)));
                var src = sources[index];
                return new Face { Vertices = pg.Vertices.ToArray(), Source = src.Source, IsCut = src.IsCut };
            }).ToList();
        }

        private static bool SamePlane(Plane a, Plane b)
        {
            return Vector3.Dot(a.Normal, b.Normal) > 0.9999f && Math.Abs(a.DistanceFromOrigin - b.DistanceFromOrigin) < 0.05f;
        }

        // Uses the largest corner triangle, so a straight edge at the start of the loop can't give a bad plane
        private static Plane PlaneOf(Vector3[] v)
        {
            var best = Enumerable.Range(1, v.Length - 2)
                .OrderByDescending(i => Vector3.Cross(v[i] - v[0], v[i + 1] - v[0]).LengthSquared())
                .First();
            return new Plane(v[0], v[best], v[best + 1]);
        }

        // Newell's method (works for bent faces), pointing the same way as PlaneOf
        private static Vector3 Normal(Vector3[] v)
        {
            var sum = Vector3.Zero;
            for (var i = 1; i < v.Length - 1; i++) sum += Vector3.Cross(v[i + 1] - v[0], v[i] - v[0]);
            return sum.LengthSquared() > 0 ? Vector3.Normalize(sum) : sum;
        }

        private static float Area(Vector3[] v)
        {
            var sum = Vector3.Zero;
            for (var i = 1; i < v.Length - 1; i++) sum += Vector3.Cross(v[i] - v[0], v[i + 1] - v[0]);
            return sum.Length() / 2;
        }

        private static bool IsPlanar(Vector3[] v)
        {
            if (v.Length <= 3) return true;
            var plane = PlaneOf(v);
            return v.All(x => Math.Abs(Vector3.Dot(plane.Normal, x) - plane.DistanceFromOrigin) <= PlanarEpsilon);
        }

        private static int DiagonalStart(Vector3[] v, Tuple<Vector3, Vector3> diagonal)
        {
            if (diagonal == null) return -1;
            var a = Array.FindIndex(v, x => Vector3.Distance(x, diagonal.Item1) < 0.05f);
            var b = Array.FindIndex(v, x => Vector3.Distance(x, diagonal.Item2) < 0.05f);
            if (a < 0 || b < 0) return -1;
            var gap = Math.Abs(a - b);
            if (gap <= 1 || gap == v.Length - 1) return -1; // same point or an edge
            return a;
        }

        private static IEnumerable<Vector3[]> Fan(Vector3[] v, int apex)
        {
            for (var i = 1; i < v.Length - 1; i++)
            {
                yield return new[] { v[apex % v.Length], v[(apex + i) % v.Length], v[(apex + i + 1) % v.Length] };
            }
        }

        private static Vector3[] Clip(Vector3[] v, Vector3 normal, Vector3 point)
        {
            var result = new List<Vector3>();
            for (var i = 0; i < v.Length; i++)
            {
                var p = v[i];
                var q = v[(i + 1) % v.Length];
                var dp = Vector3.Dot(normal, p - point);
                var dq = Vector3.Dot(normal, q - point);
                if (dp <= 0.01f) result.Add(p);
                if ((dp < -0.01f && dq > 0.01f) || (dp > 0.01f && dq < -0.01f)) result.Add(Vector3.Lerp(p, q, dp / (dp - dq)));
            }
            return result.ToArray();
        }
    }
}
