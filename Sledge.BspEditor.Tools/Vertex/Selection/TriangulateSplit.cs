using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Sledge.DataStructures.Geometric;
using Plane = Sledge.DataStructures.Geometric.Plane;

namespace Sledge.BspEditor.Tools.Vertex.Selection
{
    /// <summary>
    /// Triangulates the non-planar faces of a solid. If the triangulated shape is convex it stays one solid;
    /// if it isn't, the solid is cut along the diagonal of the main face into two convex solids.
    /// </summary>
    public static class TriangulateSplit
    {
        private const float PlanarEpsilon = 0.02f;
        private const float ConvexEpsilon = 0.05f;

        public class Face
        {
            public Vector3[] Vertices;
            public int Source; // index of the original face this came from
            public bool IsCut; // the new face made by cutting
        }

        /// <param name="faces">Face vertex loops, clockwise seen from outside</param>
        /// <param name="diagonal">Optional pair of vertices to triangulate along</param>
        /// <returns>One or two solids. Null if there is nothing to do or no valid result was found (see failed)</returns>
        public static List<List<Face>> Run(IList<Vector3[]> faces, Tuple<Vector3, Vector3> diagonal, out bool failed)
        {
            failed = false;
            var bent = Enumerable.Range(0, faces.Count).Where(i => !IsPlanar(faces[i])).ToList();
            if (!bent.Any()) return null;

            // The main face keeps its diagonal: the one with the chosen diagonal, else the one facing up the most
            var primary = bent
                .OrderByDescending(i => DiagonalStart(faces[i], diagonal) >= 0)
                .ThenByDescending(i => Normal(faces[i]).Z)
                .First();
            var start = Math.Max(0, DiagonalStart(faces[primary], diagonal));

            // Other bent faces may use either diagonal
            var others = bent.Where(i => i != primary).Take(10).ToList();
            var choices = Enumerable.Range(0, 1 << others.Count).Select(mask =>
            {
                var result = new List<Face>();
                for (var i = 0; i < faces.Count; i++)
                {
                    var bit = others.IndexOf(i);
                    var apex = i == primary ? start : bit >= 0 ? (mask >> bit) & 1 : 0;
                    if (!bent.Contains(i)) result.Add(new Face { Vertices = faces[i], Source = i });
                    else result.AddRange(Fan(faces[i], apex).Select(t => new Face { Vertices = t, Source = i }));
                }
                return result;
            }).ToList();

            var whole = choices.FirstOrDefault(IsConvex);
            if (whole != null) return new List<List<Face>> { MergeCoplanar(whole) };

            // Cut along the main face's diagonal (apex to the opposite vertex)
            var poly = faces[primary];
            var a = poly[start];
            var c = poly[(start + 2) % poly.Length];
            var normal = Vector3.Cross(c - a, Normal(poly));
            if (normal.LengthSquared() > 1e-6f)
            {
                normal = Vector3.Normalize(normal);
                foreach (var choice in choices)
                {
                    var first = Half(choice, normal, a, primary);
                    var second = Half(choice, -normal, a, primary);
                    if (first != null && second != null) return new List<List<Face>> { first, second };
                }
            }

            failed = true;
            return null;
        }

        /// <summary>The part of the solid behind the cut plane, closed with a new face. Null if not a valid solid.</summary>
        private static List<Face> Half(List<Face> faces, Vector3 normal, Vector3 point, int primary)
        {
            var parts = faces
                .Select(f => new Face { Vertices = Clip(f.Vertices, normal, point), Source = f.Source })
                .Where(f => f.Vertices.Length >= 3 && Area(f.Vertices) > 0.01f)
                .ToList();
            if (parts.Count < 3) return null;

            var cut = new Plane(normal, point);
            var planes = new List<Plane>();
            var sources = new List<Face>();
            foreach (var part in parts)
            {
                var plane = PlaneOf(part.Vertices);
                if (planes.Any(p => SamePlane(p, plane))) continue;
                planes.Add(plane);
                sources.Add(part);
            }
            if (!planes.Any(p => SamePlane(p, cut)))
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
                var index = planes.FindIndex(p => SamePlane(p, pg.Plane));
                var src = index >= 0 ? sources[index] : sources[0];
                return new Face { Vertices = pg.Vertices.ToArray(), Source = src.Source, IsCut = src.IsCut };
            }).ToList();
        }

        /// <summary>Faces with more than four corners can fan into triangles on one plane: join those again</summary>
        private static List<Face> MergeCoplanar(List<Face> faces)
        {
            var planes = new List<Plane>();
            var sources = new List<Face>();
            foreach (var face in faces.Where(f => Area(f.Vertices) > 0.01f))
            {
                var plane = PlaneOf(face.Vertices);
                if (planes.Any(p => SamePlane(p, plane))) continue;
                planes.Add(plane);
                sources.Add(face);
            }
            if (planes.Count == faces.Count) return faces;

            return PlanePolyhedron.Build(planes).Polygons.Select(pg =>
            {
                var index = Math.Max(0, planes.FindIndex(p => SamePlane(p, pg.Plane)));
                return new Face { Vertices = pg.Vertices.ToArray(), Source = sources[index].Source };
            }).ToList();
        }

        private static bool IsConvex(List<Face> faces)
        {
            var points = faces.SelectMany(x => x.Vertices).ToList();
            return faces.Where(f => Area(f.Vertices) > 0.01f).Select(f => PlaneOf(f.Vertices))
                .All(p => points.All(v => Vector3.Dot(p.Normal, v) - p.DistanceFromOrigin <= ConvexEpsilon));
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
            // Fan() and the cut use apex -> apex + 2
            return (a + 2) % v.Length == b ? a : (b + 2) % v.Length == a ? b : a;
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
