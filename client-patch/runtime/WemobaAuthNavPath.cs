using System;
using Edge = WemobaLan.WemobaAuthNavData.Edge;

namespace WemobaLan
{
    public sealed partial class WemobaAuthNavEngine
    {
        readonly int[] heap, slot, parent, via, visit, corridor;
        readonly long[] cost, heuristic;
        int open, epoch;

        bool Before(int p, int q)
        {
            long a = cost[p]+heuristic[p], b = cost[q]+heuristic[q];
            if (a != b) return a < b;
            if (heuristic[p] != heuristic[q]) return heuristic[p] < heuristic[q];
            if (p != q) return p < q;
            return parent[p] < parent[q];
        }

        void Put(int i, int p)
        {
            heap[i] = p; slot[p] = i;
        }

        void Rise(int i, int p)
        {
            while (i > 0)
            {
                int j = (i-1)/2;
                if (!Before(p, heap[j])) break;
                Put(i, heap[j]); i = j;
            }
            Put(i, p);
        }

        int Pop()
        {
            int result = heap[0], p = heap[--open], i = 0;
            slot[result] = -1;
            if (open == 0) return result;
            while (2*i+1 < open)
            {
                int j = 2*i+1;
                if (j+1 < open && Before(heap[j+1], heap[j])) ++j;
                if (!Before(heap[j], p)) break;
                Put(i, heap[j]); i = j;
            }
            Put(i, p);
            return result;
        }

        // Ceil edge lengths and floor the heuristic to keep it consistent.
        long Distance(int a, int b, bool roundUp)
        {
            long n = Sq(d.CX[a]-d.CX[b], d.CZ[a]-d.CZ[b]);
            long r = Root(n);
            return roundUp && r*r < n ? r+1 : r;
        }

        int Search(int start, int goal)
        {
            if (epoch == Int32.MaxValue) { Array.Clear(visit, 0, visit.Length); epoch = 0; }
            visit[start] = ++epoch;
            cost[start] = 0; heuristic[start] = goal < 0 ? 0 : Distance(start, goal, false);
            parent[start] = -1; open = 1; Put(0, start);
            while (open > 0)
            {
                int p = Pop();
                if (p == goal) return p;
                for (int i = d.Start[p]; i < d.Start[p+1]; ++i)
                {
                    int q = d.Edges[i].Next;
                    if (q < 0) continue;
                    long g = cost[p]+Math.Max(1L, Distance(p, q, true));
                    if (visit[q] != epoch)
                    {
                        visit[q] = epoch; slot[q] = open++;
                        heuristic[q] = goal < 0 ? 0 : Distance(q, goal, false);
                    }
                    // Decrease-key coalesces entries with identical polygon ID.
                    else if (slot[q] < 0 || cost[q] < g || (cost[q] == g && parent[q] <= p)) continue;
                    parent[q] = p; via[q] = i; cost[q] = g;
                    Rise(slot[q], q);
                }
            }
            return -1;
        }

        static bool Append(int[] xs, int[] zs, int limit, ref int count, int x, int z)
        {
            if (count > 0 && xs[count-1] == x && zs[count-1] == z) return true;
            if (count >= limit) return false;
            xs[count] = x; zs[count++] = z;
            return true;
        }

        // Reconstruct backwards. The final portal collapses to the destination.
        bool Funnel(int goal, int sx, int sz, int tx, int tz, int[] xs, int[] zs, int limit, ref int count)
        {
            int end = corridor.Length-1, first = end;
            for (int p = goal; parent[p] >= 0; p = parent[p]) corridor[--first] = via[p];
            int ax = sx, az = sz, lx = sx, lz = sz, rx = sx, rz = sz;
            int li = first-1, ri = first-1;
            Append(xs, zs, limit, ref count, sx, sz);
            for (int i = first; i <= end; ++i)
            {
                int u = tx, v = tz, x = tx, z = tz;
                if (i < end)
                {
                    Edge e = d.Edges[corridor[i]];
                    u = d.X[e.A]; v = d.Z[e.A]; x = d.X[e.B]; z = d.Z[e.B];
                }
                if (Cross(ax, az, rx, rz, x, z) >= 0)
                {
                    if ((ax == rx && az == rz) || Cross(ax, az, lx, lz, x, z) < 0)
                    {
                        rx = x; rz = z; ri = i;
                    }
                    else
                    {
                        if (!Append(xs, zs, limit, ref count, lx, lz)) return false;
                        ax = rx = lx; az = rz = lz;
                        i = ri = li;
                        continue;
                    }
                }
                if (Cross(ax, az, lx, lz, u, v) <= 0)
                {
                    if ((ax == lx && az == lz) || Cross(ax, az, rx, rz, u, v) > 0)
                    {
                        lx = u; lz = v; li = i;
                    }
                    else
                    {
                        if (!Append(xs, zs, limit, ref count, rx, rz)) return false;
                        ax = lx = rx; az = lz = rz;
                        i = li = ri;
                    }
                }
            }
            return Append(xs, zs, limit, ref count, tx, tz);
        }

        // Source must be on mesh. An unreachable endpoint or insufficient corner
        // capacity returns a usable prefix and marks the result partial.
        public bool FindPathD4(int sx, int sz, int tx, int tz, int[] outCornersX, int[] outCornersZ,
                               int maxCorners, out int cornerCount, out bool isPartial)
        {
            cornerCount = 0; isPartial = false;
            int start, goal;
            if (outCornersX == null || outCornersZ == null || outCornersX == outCornersZ ||
                maxCorners < 1 || maxCorners > outCornersX.Length || maxCorners > outCornersZ.Length ||
                !Valid(tx, tz) || !ContainsPointD4(sx, sz, out start)) return false;
            ContainsPointD4(tx, tz, out goal);
            if (Search(start, goal) < 0)
            {
                Projection best = new Projection();
                best.Poly = -1; best.Distance = Int64.MaxValue;
                for (int p = 0; p < visit.Length; ++p)
                    if (visit[p] == epoch) Project(p, tx, tz, ref best);
                goal = best.Poly; tx = best.X; tz = best.Z;
                isPartial = best.Distance != 0;
            }
            if (!Funnel(goal, sx, sz, tx, tz, outCornersX, outCornersZ, maxCorners, ref cornerCount))
                isPartial = true;
            return true;
        }
    }
}
