using System;
using System.Collections.Generic;
using Edge = WemobaLan.WemobaAuthNavData.Edge;

namespace WemobaLan
{
    // One reusable, non-reentrant workspace per concurrent caller. Coordinates are
    // signed world D4. Bound inputs so cross products and squared lengths fit Int64.
    public sealed partial class WemobaAuthNavEngine
    {
        readonly WemobaAuthNavData d;
        readonly int[] seen, queue;
        readonly bool[] connected;
        readonly int[] wallFrom;
        internal const int BuildingInset = 3500;
        readonly bool[] buildingWall;
        readonly List<int> buildingEdges = new List<int>();
        readonly Dictionary<int, int[]> buildings = new Dictionary<int, int[]>();
        int stamp;
        WemobaAuthObb[] obstacles;
        int obstacleCount;

        internal int GroundY { get { return d.GroundY; } }
        internal WemobaAuthGrassTable Grass { get { return d.Grass; } }

        public WemobaAuthNavEngine(WemobaAuthNavData data)
        {
            d = data;
            int n = d.CX.Length;
            seen = new int[n]; queue = new int[n];
            // The four shipped maps have one connected surface plus a single
            // portal-less fragment on bigmap. It cannot be a movement anchor.
            connected = new bool[n];
            buildingWall = new bool[d.Edges.Length];
            wallFrom = new int[d.X.Length];
            for (int p = 0; p < n; ++p)
                for (int i = d.Start[p]; i < d.Start[p+1]; ++i)
                {
                    Edge e = d.Edges[i];
                    if (e.Next >= 0) connected[p] = true;
                    else
                    {
                        WemobaAuthNavData.Require(wallFrom[e.A] == 0);
                        wallFrom[e.A] = i+1;
                    }
                }
            heap = new int[n]; slot = new int[n]; parent = new int[n];
            via = new int[n]; visit = new int[n]; corridor = new int[n+1];
            cost = new long[n]; heuristic = new long[n];
        }

        void Begin()
        {
            if (stamp == Int32.MaxValue) { Array.Clear(seen, 0, seen.Length); stamp = 0; }
            ++stamp;
        }

        static bool Valid(int x, int z)
        {
            return x >= -1000000000 && x <= 1000000000 && z >= -1000000000 && z <= 1000000000;
        }

        static long Sq(long x, long z) { return x*x+z*z; }

        static int Root(long n)
        {
            long bit = 1L << 62, result = 0;
            while (bit > n) bit >>= 2;
            while (bit != 0)
            {
                if (n >= result+bit) { n -= result+bit; result = (result >> 1)+bit; }
                else result >>= 1;
                bit >>= 2;
            }
            return (int)result;
        }

        // Divide a*n without overflowing the product. Here 0 <= n <= m.
        static long MultiplyDivide(long a, long n, long m, out long rem)
        {
            if (a == 0 || n <= Int64.MaxValue/a)
            {
                rem = a*n%m;
                return a*n/m;
            }
            long q = 0, bit = 1;
            while (bit <= a/2) bit <<= 1;
            rem = 0;
            for (; bit != 0; bit >>= 1)
            {
                rem = 2*rem+((a & bit) == 0 ? 0 : n);
                q = 2*q+rem/m; rem %= m;
            }
            return q;
        }

        static int Scale(int delta, long n, long m)
        {
            long rem;
            long q = MultiplyDivide(Math.Abs((long)delta), n, m, out rem);
            if (2*rem >= m) ++q;
            return delta < 0 ? -(int)q : (int)q;
        }

        static long Cross(int ax, int az, int bx, int bz, int x, int z)
        {
            return ((long)bx-ax)*(z-(long)az)-((long)bz-az)*(x-(long)ax);
        }

        long Side(Edge e, int x, int z)
        {
            return Cross(d.X[e.A], d.Z[e.A], d.X[e.B], d.Z[e.B], x, z);
        }

        bool Inside(int p, int x, int z)
        {
            for (int i = d.Start[p]; i < d.Start[p+1]; ++i)
                if (Side(d.Edges[i], x, z) > 0) return false;
            return true;
        }

        public bool ContainsPointD4(int x, int z, out int polyId)
        {
            polyId = -1;
            long u = (long)x-d.X0, v = (long)z-d.Z0;
            if (u < 0 || v < 0 || u >= d.Width*d.Cell || v >= d.Height*d.Cell) return false;
            int[] cell = d.Grid[(int)(v/d.Cell)*d.Width+(int)(u/d.Cell)];
            for (int i = 0; i < cell.Length; ++i)
                if (connected[cell[i]] && Inside(cell[i], x, z)) { polyId = cell[i]; return true; }
            return false;
        }

        // Both ends of a walking step can clear a vertex while its interior clips it.
        // Compare squared distances as fractions so the cross product isn't squared.
        internal static bool ClipsVertex(int sx, int sz, int tx, int tz, int x, int z, int radius)
        {
            long dx = tx-sx, dz = tz-sz, u = x-sx, v = z-sz;
            long dot = dx*u+dz*v, length = Sq(dx,dz);
            if (dot <= 0 || dot >= length) return false;
            long cross = Math.Abs(dx*v-dz*u);
            return cross == 0 || Compare(cross,length,(long)radius*radius,cross) < 0;
        }

        // A portal may be arbitrarily close to a real wall in another polygon.
        // For a step from a clear source, check the endpoint and both wall tips.
        // Raycast2DD4 separately rejects actual edge crossings.
        internal bool NearWallD4(int sx, int sz, int x, int z, int terrainInset, out int pushX, out int pushZ)
        {
            pushX = pushZ = 0;
            int reach = Math.Max(terrainInset, BuildingInset);
            int left = Math.Max(0,(Math.Min(sx,x)-d.X0-reach)/d.Cell);
            int bottom = Math.Max(0,(Math.Min(sz,z)-d.Z0-reach)/d.Cell);
            int right = Math.Min(d.Width-1,(Math.Max(sx,x)-d.X0+reach)/d.Cell);
            int top = Math.Min(d.Height-1,(Math.Max(sz,z)-d.Z0+reach)/d.Cell);
            for (int row = bottom; row <= top; ++row)
                for (int col = left; col <= right; ++col)
                {
                    int[] cell = d.Grid[row*d.Width+col];
                    for (int j = 0; j < cell.Length; ++j)
                    {
                        int p = cell[j];
                        if (!connected[p]) continue;
                        for (int i = d.Start[p]; i < d.Start[p+1]; ++i)
                        {
                            Edge e = d.Edges[i];
                            if (e.Next >= 0) continue;
                            int radius = buildingWall[i] ? BuildingInset : terrainInset;
                            int a = d.X[e.A], b = d.Z[e.A], c = d.X[e.B], f = d.Z[e.B];
                            if ((sx != x || sz != z) &&
                                (ClipsVertex(sx,sz,x,z,a,b,radius) || ClipsVertex(sx,sz,x,z,c,f,radius))) return true;
                            if (x+radius < Math.Min(a,c) || x-radius > Math.Max(a,c) ||
                                z+radius < Math.Min(b,f) || z-radius > Math.Max(b,f)) continue;
                            long dot = (long)(x-a)*(c-a)+(long)(z-b)*(f-b);
                            long length = Sq(c-a,f-b), r2 = (long)radius*radius;
                            long side = Side(e,x,z);
                            int len = Root(length)+1;
                            if (Math.Abs(side) >= (long)radius*len ||
                                (dot <= 0 && Sq(x-a,z-b) >= r2) ||
                                (dot >= length && Sq(x-c,z-f) >= r2)) continue;
                            // Correct only the missing clearance. Leave four
                            // units for rounding and the stock Vector3 bridge.
                            int push = radius+4+(int)(Math.Min(0L,side)/len);
                            pushX = -e.NX*push/10000;
                            pushZ = -e.NZ*push/10000;
                            return true;
                        }
                    }
                }
            return false;
        }

        struct Projection
        {
            public int X, Z, Poly, Edge;
            // Exact squared distance = Distance - Rem/Den. Only round the output.
            public long Distance, Rem, Den;
        }

        void Project(int p, int x, int z, ref Projection best)
        {
            if (Inside(p, x, z))
            {
                if (best.Poly < 0 || best.Distance > 0 || p < best.Poly)
                {
                    best.X = x; best.Z = z; best.Poly = p;
                    best.Distance = best.Rem = 0; best.Den = 1;
                }
                return;
            }
            for (int i = d.Start[p]; i < d.Start[p+1]; ++i)
            {
                Edge e = d.Edges[i];
                int a = d.X[e.A], b = d.Z[e.A], dx = d.X[e.B]-a, dz = d.Z[e.B]-b;
                long length = Sq(dx, dz), dot = (long)(x-a)*dx+(long)(z-b)*dz;
                int u = a, v = b;
                long rem = 0, dist = Sq(x-a, z-b);
                if (dot >= length) { u += dx; v += dz; dist = Sq(x-u, z-v); }
                else if (dot > 0) dist -= MultiplyDivide(dot, dot, length, out rem);
                if (dist > best.Distance) continue;
                if (dist == best.Distance && best.Poly >= 0)
                {
                    int cmp = Compare(rem, length, best.Rem, best.Den);
                    if (cmp < 0 || (cmp == 0 && (p > best.Poly ||
                        (p == best.Poly && i >= best.Edge)))) continue;
                }
                if (dot > 0 && dot < length)
                {
                    u += Scale(dx, dot, length); v += Scale(dz, dot, length);
                    if (!Inside(p, u, v))
                    {
                        // Snap inward if component rounding crossed a sloped wall.
                        int rx = u, rz = v;
                        long nearest = Int64.MaxValue;
                        for (int j = -1; j <= 1; ++j)
                            for (int k = -1; k <= 1; ++k)
                            {
                                long delta = Sq(rx+j-x, rz+k-z);
                                if (delta >= nearest || !Inside(p, rx+j, rz+k)) continue;
                                u = rx+j; v = rz+k; nearest = delta;
                            }
                        if (nearest == Int64.MaxValue)
                        {
                            u = dot*2 < length ? a : a+dx;
                            v = dot*2 < length ? b : b+dz;
                        }
                    }
                }
                best.Poly = p; best.Edge = i; best.Distance = dist;
                best.Rem = rem; best.Den = length; best.X = u; best.Z = v;
            }
        }

        // N04 rejects negative radii. Use Int32.MaxValue for an unrestricted search.
        public bool NearestPointD4(int x, int z, int maxRadiusD4, out int outX, out int outZ, out int polyId)
        {
            outX = x; outZ = z; polyId = -1;
            if (maxRadiusD4 < 0) return false;
            if (ContainsPointD4(x, z, out polyId)) return true;
            if (!Valid(x, z) || maxRadiusD4 == 0) return false;
            long r = maxRadiusD4;
            Projection best = new Projection();
            best.Distance = r*r; best.Poly = -1;
            Begin();
            long u = (long)x-d.X0, v = (long)z-d.Z0;
            int x1 = (int)Math.Max(0L, (u-r)/d.Cell), x2 = (int)Math.Min(d.Width-1, (u+r)/d.Cell);
            int z1 = (int)Math.Max(0L, (v-r)/d.Cell), z2 = (int)Math.Min(d.Height-1, (v+r)/d.Cell);
            for (int row = z1; row <= z2; row++)
                for (int col = x1; col <= x2; col++)
                {
                    int[] cell = d.Grid[row*d.Width+col];
                    for (int j = 0; j < cell.Length; ++j)
                    {
                        int p = cell[j];
                        if (!connected[p] || seen[p] == stamp) continue;
                        seen[p] = stamp;
                        Project(p, x, z, ref best);
                    }
                }
            if (best.Poly < 0) return false;
            outX = best.X; outZ = best.Z; polyId = best.Poly;
            return true;
        }

        // Borrowed dynamic ray overlay. Index order breaks ties after static geometry.
        public void SetRayObstacles(WemobaAuthObb[] boxes, int count)
        {
            if (count < 0 || (count > 0 && (boxes == null || count > boxes.Length)))
                throw new ArgumentOutOfRangeException("count");
            obstacles = boxes; obstacleCount = count;
        }

        // Compare two nonnegative fractions by continued fractions, no wide multiply.
        static int Compare(long a, long b, long c, long f)
        {
            int sign = 1;
            for (;;)
            {
                if (a/b != c/f) return a/b < c/f ? -sign : sign;
                long u = a%b, v = c%f;
                if (u == 0 || v == 0) return u == v ? 0 : u == 0 ? -sign : sign;
                a = b; b = u; c = f; f = v; sign = -sign;
            }
        }

        struct Hit
        {
            public long N, D;
            public int X, Z;
        }

        // Tower/base centers are inside baked holes. The first eastward exit
        // identifies the contour. The pedestal remains even after tower death.
        internal void RegisterBuilding(int id, int x, int z)
        {
            if (buildings.ContainsKey(id)) return;
            buildings.Add(id, null);
            int first = -1;
            long num = 0, den = 1;
            for (int i = 0; i < d.Edges.Length; ++i)
            {
                Edge e = d.Edges[i];
                if (e.Next >= 0 || d.Z[e.A] > z || d.Z[e.B] <= z) continue;
                long a = Side(e, x, z), b = d.Z[e.B]-d.Z[e.A];
                if (a <= 0 || (first >= 0 && Compare(a,b,num,den) >= 0)) continue;
                first = i; num = a; den = b;
            }
            if (first < 0 || buildingWall[first]) return;
            int edge = first, winding = 0, start = buildingEdges.Count;
            do
            {
                Edge e = d.Edges[edge];
                if (d.Z[e.A] <= z && z < d.Z[e.B] && Side(e,x,z) > 0) ++winding;
                if (d.Z[e.B] <= z && z < d.Z[e.A] && Side(e,x,z) < 0) --winding;
                buildingEdges.Add(edge);
                edge = wallFrom[e.B]-1;
            } while (edge != first);
            if (winding != 1) buildingEdges.RemoveRange(start, buildingEdges.Count-start);
            else
            {
                int[] edges = new int[buildingEdges.Count-start];
                for (int i = 0; i < edges.Length; ++i) edges[i] = buildingEdges[start+i];
                buildings[id] = edges;
                for (int i = 0; i < edges.Length; ++i) buildingWall[edges[i]] = true;
            }
        }

        internal void UnregisterBuilding(int id)
        {
            int[] edges;
            if (!buildings.TryGetValue(id, out edges)) return;
            buildings.Remove(id);
            if (edges == null) return;
            for (int i = 0; i < edges.Length; ++i)
            {
                buildingWall[edges[i]] = false;
                buildingEdges.Remove(edges[i]);
            }
        }

        // Unlike a walking ray, a blink can leave and re-enter the surface
        // across terrain. Only intersect the tagged contours, in segment order.
        internal bool ClipBuildingD4(int sx, int sz, ref int tx, ref int tz)
        {
            if (sx == tx && sz == tz) return false;
            long num = 1, den = 1;
            for (int i = 0; i < buildingEdges.Count; ++i)
            {
                Edge e = d.Edges[buildingEdges[i]];
                long a = -Side(e,sx,sz), b = Side(e,tx,tz);
                if (a < 0 || b <= 0 || Compare(a,a+b,num,den) >= 0) continue;
                long l = Cross(sx,sz,tx,tz,d.X[e.A],d.Z[e.A]);
                long r = Cross(sx,sz,tx,tz,d.X[e.B],d.Z[e.B]);
                if (l < 0 || r > 0) continue;
                num = a; den = a+b;
            }
            if (num == den) return false;
            tx = sx+Scale(tx-sx,num,den);
            tz = sz+Scale(tz-sz,num,den);
            return true;
        }

        // Clip the ray from an off-mesh aim against convex walkable faces.
        // A zero-length interval only touches a vertex and cannot be a bank.
        Hit FirstSurface(int x, int z, int tx, int tz)
        {
            Hit best = new Hit { N = 1, D = 1 };
            Begin();
            int left = Math.Max(0,(Math.Min(x,tx)-d.X0)/d.Cell);
            int bottom = Math.Max(0,(Math.Min(z,tz)-d.Z0)/d.Cell);
            int right = Math.Min(d.Width-1,(Math.Max(x,tx)-d.X0)/d.Cell);
            int top = Math.Min(d.Height-1,(Math.Max(z,tz)-d.Z0)/d.Cell);
            for (int row = bottom; row <= top; ++row)
                for (int col = left; col <= right; ++col)
                {
                    int[] cell = d.Grid[row*d.Width+col];
                    for (int j = 0; j < cell.Length; ++j)
                    {
                        int p = cell[j];
                        if (!connected[p] || seen[p] == stamp) continue;
                        seen[p] = stamp;
                        Hit enter = new Hit { D = 1 }, exit = best;
                        for (int i = d.Start[p]; i < d.Start[p+1]; ++i)
                        {
                            Edge e = d.Edges[i];
                            long a = Side(e,x,z), b = Side(e,tx,tz);
                            if (a > 0 && b > 0) { exit.N = 0; break; }
                            if (a > 0 && Compare(a,a-b,enter.N,enter.D) > 0)
                            { enter.N = a; enter.D = a-b; }
                            if (b > 0 && Compare(-a,b-a,exit.N,exit.D) < 0)
                            { exit.N = -a; exit.D = b-a; }
                        }
                        if (Compare(enter.N,enter.D,exit.N,exit.D) < 0) best = enter;
                    }
                }
            return best;
        }

        internal bool TerrainBanksD4(int sx, int sz, int x, int z, int length, int range,
            out int near, out int far)
        {
            Hit back = FirstSurface(x,z,sx,sz);
            near = length-Scale(length,back.N,back.D);
            far = 0;
            if (range <= length) return false;
            // Equal ray lengths let us compare exact fractions. Ties stay near.
            Hit ahead = FirstSurface(x,z,x+(x-sx),z+(z-sz));
            if (Compare(ahead.N,ahead.D,back.N,back.D) >= 0) return false;
            far = length+Scale(length,ahead.N,ahead.D);
            return far <= range;
        }

        static bool Slab(long start, long delta, long half, int x, int z, ref Hit enter, ref Hit exit)
        {
            if (delta < 0) { delta = -delta; start = -start; x = -x; z = -z; }
            if (start > half || start+delta < -half) return false;
            if (delta == 0) return true;
            if (start <= -half && Compare(-half-start, delta, enter.N, enter.D) >= 0)
            {
                enter.N = -half-start; enter.D = delta; enter.X = -x; enter.Z = -z;
            }
            if (Compare(half-start, delta, exit.N, exit.D) < 0)
            {
                exit.N = half-start; exit.D = delta;
            }
            return Compare(enter.N, enter.D, exit.N, exit.D) <= 0;
        }

        static bool BoxHit(WemobaAuthObb b, int sx, int sz, long dx, long dz, out Hit h)
        {
            long x = (long)sx-b.X, z = (long)sz-b.Z;
            h = new Hit(); h.D = 1;
            Hit exit = new Hit(); exit.N = exit.D = 1;
            return Slab(x*b.UX+z*b.UZ, dx*b.UX+dz*b.UZ, b.HalfU*10000L, b.UX, b.UZ, ref h, ref exit)
                && Slab(x*b.VX+z*b.VZ, dx*b.VX+dz*b.VZ, b.HalfV*10000L, b.VX, b.VZ, ref h, ref exit);
        }

        // Follow only intersected portals. Convexity makes the union of visited
        // segment intervals contiguous. At vertex ties explore the full incident fan.
        public bool Raycast2DD4(int sx, int sz, int tx, int tz, out int hitX, out int hitZ,
            out int normalX, out int normalZ, out int hitDistD4)
        {
            hitX = sx; hitZ = sz; normalX = normalZ = hitDistD4 = 0;
            int source;
            if (!ContainsPointD4(sx, sz, out source) || !Valid(tx, tz)) return true;
            Begin();
            queue[0] = source; seen[source] = stamp;
            int tail = 1, wall = -1;
            Hit h = new Hit(); h.D = 1;
            for (int head = 0; head < tail; ++head)
            {
                int p = queue[head];
                if (Inside(p, tx, tz)) { wall = -1; h.N = h.D = 1; h.X = h.Z = 0; break; }
                for (int i = d.Start[p]; i < d.Start[p+1]; ++i)
                {
                    Edge e = d.Edges[i];
                    if (e.Next >= 0 && seen[e.Next] == stamp) continue;
                    long a = -Side(e, sx, sz), b = Side(e, tx, tz);
                    if ((a < 0 || b < 0) && (a > 0 || b > 0)) continue;
                    int x = d.X[e.A], z = d.Z[e.A], u = d.X[e.B], v = d.Z[e.B];
                    if (Math.Max(sx,tx) < Math.Min(x,u) || Math.Min(sx,tx) > Math.Max(x,u) ||
                        Math.Max(sz,tz) < Math.Min(z,v) || Math.Min(sz,tz) > Math.Max(z,v)) continue;
                    long l = Cross(sx,sz,tx,tz,x,z), r = Cross(sx,sz,tx,tz,u,v);
                    if ((l > 0 && r > 0) || (l < 0 && r < 0)) continue;
                    if (e.Next >= 0)
                    {
                        seen[e.Next] = stamp; queue[tail++] = e.Next;
                    }
                    else if (a >= 0 && b > 0)
                    {
                        int cmp = Compare(a, a+b, h.N, h.D);
                        if (cmp < 0 || (cmp == 0 && wall >= 0 && i > wall)) continue;
                        wall = i; h.N = a; h.D = a+b; h.X = e.NX; h.Z = e.NZ;
                    }
                }
            }
            bool blocked = wall >= 0 || h.N != h.D;
            for (int i = 0; i < obstacleCount; ++i)
            {
                Hit box;
                if (!BoxHit(obstacles[i], sx, sz, tx-sx, tz-sz, out box)) continue;
                if (!blocked || Compare(box.N, box.D, h.N, h.D) < 0) { h = box; blocked = true; }
            }
            hitX = sx+Scale(tx-sx, h.N, h.D); hitZ = sz+Scale(tz-sz, h.N, h.D);
            normalX = h.X; normalZ = h.Z;
            hitDistD4 = Root(Sq(hitX-sx, hitZ-sz));
            return blocked;
        }
    }
}
