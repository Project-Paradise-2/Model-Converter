using System;
using System.Collections.Generic;
using System.Numerics;

namespace Tdu1ToTdu2.Core.Model
{
    public static class MeshUtil
    {
        /// <summary>Flächennormalen gemittelt (falls das TDU1-Mesh keine Normalen hat).</summary>
        public static Vector3[] ComputeNormals(Vector3[] pos, List<int> tris)
        {
            var n = new Vector3[pos.Length];
            for (int i = 0; i + 2 < tris.Count; i += 3)
            {
                int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                var fn = Vector3.Cross(pos[b] - pos[a], pos[c] - pos[a]);
                n[a] += fn; n[b] += fn; n[c] += fn;
            }
            for (int i = 0; i < n.Length; i++)
            {
                float l = n[i].Length();
                n[i] = l > 1e-8f ? n[i] / l : Vector3.UnitY;
            }
            return n;
        }

        /// <summary>Tangenten/Binormalen aus den UVs (Lengyel), orthonormalisiert zur Normalen.</summary>
        public static void ComputeTangents(Vector3[] pos, Vector3[] nrm, Vector2[] uv, List<int> tris,
                                           out Vector4[] tangents, out Vector3[] binormals)
        {
            int n = pos.Length;
            var t1 = new Vector3[n];
            var t2 = new Vector3[n];
            if (uv != null)
                for (int i = 0; i + 2 < tris.Count; i += 3)
                {
                    int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                    Vector3 e1 = pos[b] - pos[a], e2 = pos[c] - pos[a];
                    Vector2 d1 = uv[b] - uv[a], d2 = uv[c] - uv[a];
                    float r = d1.X * d2.Y - d2.X * d1.Y;
                    if (Math.Abs(r) < 1e-12f) continue;
                    r = 1f / r;
                    var sdir = (e1 * d2.Y - e2 * d1.Y) * r;
                    var tdir = (e2 * d1.X - e1 * d2.X) * r;
                    t1[a] += sdir; t1[b] += sdir; t1[c] += sdir;
                    t2[a] += tdir; t2[b] += tdir; t2[c] += tdir;
                }
            tangents = new Vector4[n];
            binormals = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                var nn = nrm[i];
                var t = t1[i] - nn * Vector3.Dot(nn, t1[i]);
                if (t.LengthSquared() < 1e-12f)
                {
                    // beliebige senkrechte Achse
                    t = Math.Abs(nn.X) < 0.9f ? Vector3.Cross(nn, Vector3.UnitX) : Vector3.Cross(nn, Vector3.UnitY);
                }
                t = Vector3.Normalize(t);
                float w = Vector3.Dot(Vector3.Cross(nn, t), t2[i]) < 0 ? -1f : 1f;
                tangents[i] = new Vector4(t, w);
                binormals[i] = Vector3.Normalize(Vector3.Cross(nn, t) * w);
            }
        }

        /// <summary>
        /// Dreiecksliste -> ein Triangle-Strip (Dreiecke einzeln, über degenerierte Dreiecke verbunden,
        /// Parität so gewählt, dass jede Wicklung erhalten bleibt). Benachbarte Dreiecke werden, wenn möglich,
        /// zu längeren Läufen zusammengefasst.
        /// </summary>
        public static List<int> ListToStrip(List<int> tris)
        {
            var runs = new List<List<int>>();
            List<int> cur = null;
            for (int i = 0; i + 2 < tris.Count; i += 3)
            {
                int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                if (a == b || b == c || a == c) continue;
                if (cur != null)
                {
                    int n = cur.Count;
                    // Fortsetzung prüfen: nächstes Dreieck im Strip an Position n-2 hätte (je nach Parität)
                    // die Kante (cur[n-2], cur[n-1]) bzw. (cur[n-1], cur[n-2]).
                    int x = cur[n - 2], y = cur[n - 1];
                    bool odd = ((n - 2) & 1) == 1; // Index des neuen Dreiecks im Lauf = n-2
                    int[] tri = { a, b, c };
                    bool appended = false;
                    for (int r = 0; r < 3 && !appended; r++)
                    {
                        int p = tri[r], q = tri[(r + 1) % 3], s = tri[(r + 2) % 3];
                        // gerades Dreieck (x,y,s) hat Wicklung x,y,s; ungerades (x,y,s) wird als (y,x,s) gezeichnet
                        if (!odd && p == x && q == y) { cur.Add(s); appended = true; }
                        else if (odd && p == y && q == x) { cur.Add(s); appended = true; }
                    }
                    if (appended) continue;
                }
                cur = new List<int> { a, b, c };
                runs.Add(cur);
            }
            var outS = new List<int>();
            foreach (var run in runs)
            {
                if (outS.Count > 0)
                {
                    outS.Add(outS[outS.Count - 1]);
                    outS.Add(run[0]);
                    if ((outS.Count & 1) != 0) outS.Add(run[0]);
                }
                outS.AddRange(run);
            }
            return outS;
        }

        public static Vector4 BoundingSphere(IEnumerable<Vector3> pts)
        {
            bool any = false;
            Vector3 mn = new Vector3(float.MaxValue), mx = new Vector3(float.MinValue);
            var list = new List<Vector3>();
            foreach (var p in pts) { any = true; mn = Vector3.Min(mn, p); mx = Vector3.Max(mx, p); list.Add(p); }
            if (!any) return Vector4.Zero;
            var c = (mn + mx) * 0.5f;
            float r = 0;
            foreach (var p in list) r = Math.Max(r, Vector3.Distance(c, p));
            return new Vector4(c, r);
        }
    }
}
