using System;
using System.IO;
using System.Text;

namespace WemobaLan
{
    // WMAP v1 is little endian. Load once, share between per-agent workspaces.
    public sealed class WemobaAuthNavData
    {
        internal struct Edge
        {
            public int A, B, Next, NX, NZ;
        }

        public readonly string Name, SourceSHA256;
        public readonly ulong GeometryFNV64;
        public readonly int MapId, GroundY;
        internal readonly int[] X, Z, Start, CX, CZ;
        internal readonly Edge[] Edges;
        internal readonly int X0, Z0, Cell, Width, Height;
        internal readonly int[][] Grid;
        public readonly WemobaAuthGrassTable Grass;

        public static string Resolve(string name)
        {
            if (name == "1902" || name == "1913" || name == "1914" || name == "moba3_new" ||
                name == "moba5" || name == "bigmap" || name == "BigMap") return "bigmap";
            if (name == "1901" || name == "moba2" || name == "classicmap" || name == "ClassicMap")
                return "classicmap";
            if (name == "1908" || name == "1915" || name == "moba4") return "moba4";
            if (name == "1" || name == "map1" || name == "Map1") return "map1";
            return null;
        }

        public static int GroundYD4(string name)
        {
            string key = Resolve(name);
            if (key == "bigmap") return 80520;
            if (key == "classicmap") return 1090;
            if (key == "moba4") return 190;
            if (key == "map1") return 28710;
            throw new ArgumentException("Unknown WMAP");
        }

        static readonly System.Collections.Hashtable cache = new System.Collections.Hashtable();

        public static WemobaAuthNavData Load(string name)
        {
            string key = Resolve(name);
            if (key == null) throw new ArgumentException("Unknown WMAP: " + name);
            lock (cache)
            {
                WemobaAuthNavData data = cache[key] as WemobaAuthNavData;
                if (data != null) return data;
                using (Stream stream = typeof(WemobaAuthNavData).Assembly.GetManifestResourceStream(key + ".wmap"))
                {
                    Require(stream != null && stream.Length <= 262144);
                    using (BinaryReader reader = new BinaryReader(stream))
                        data = new WemobaAuthNavData(reader.ReadBytes((int)stream.Length));
                }
                Require(data.Name == key);
                cache[key] = data;
                return data;
            }
        }

        public static string GetGeometryHashHex(int canonicalMapId)
        {
            return Load(canonicalMapId.ToString()).GeometryFNV64.ToString("x16");
        }

        internal static void Require(bool ok)
        {
            if (!ok) throw new IOException("Invalid WMAP v1");
        }

        static string Hex(byte[] bytes)
        {
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        public WemobaAuthNavData(byte[] bytes)
        {
            Require(bytes != null && bytes.Length >= 116 && bytes.Length <= 262144);
            int end = bytes.Length - 8;
            ulong sum = 14695981039346656037UL;
            for (int i = 0; i < end; ++i) sum = unchecked((sum ^ bytes[i])*1099511628211UL);
            GeometryFNV64 = sum;
            using (BinaryReader r = new BinaryReader(new MemoryStream(bytes)))
            {
                Require(r.ReadUInt32() == 0x50414d57 && r.ReadUInt16() == 1);
                MapId = r.ReadUInt16();
                Name = Encoding.ASCII.GetString(r.ReadBytes(12)).TrimEnd('\0');
                SourceSHA256 = Hex(r.ReadBytes(32));
                GroundY = r.ReadInt32();
                Require(Name == Resolve(MapId.ToString()) && GroundY == GroundYD4(Name));
                int nv = r.ReadUInt16(), np = r.ReadUInt16(), ne = r.ReadUInt16();
                int ng = r.ReadUInt16(), doors = r.ReadUInt16(), heroes = r.ReadUInt16();
                Require(doors == 0 && heroes == 101 && nv > 0 && ne >= np*3);
                Require((MapId == 1902 && np == 1145 && ng == 42) ||
                        (MapId == 1901 && np == 438 && ng == 27) ||
                        (MapId == 1908 && np == 154 && ng == 8) ||
                        (MapId == 1 && np == 109 && ng == 4));
                X0 = r.ReadInt32(); Z0 = r.ReadInt32(); Cell = r.ReadInt32();
                Width = r.ReadUInt16(); Height = r.ReadUInt16();
                Require(Cell == 50000 && Width > 0 && Height > 0 && Width <= 256 && Height <= 256);
                X = new int[nv]; Z = new int[nv];
                for (int i = 0; i < nv; i++)
                {
                    X[i] = r.ReadInt32(); Z[i] = r.ReadInt32();
                    Require(Math.Abs((long)X[i]) <= 10000000 && Math.Abs((long)Z[i]) <= 10000000);
                    Require(X[i] >= X0 && Z[i] >= Z0 && X[i]-(long)X0 < Width*Cell &&
                            Z[i]-(long)Z0 < Height*Cell);
                }
                Start = new int[np+1]; CX = new int[np]; CZ = new int[np];
                Edges = new Edge[ne];
                int pos = 0;
                for (int p = 0; p < np; p++)
                {
                    int n = r.ReadByte();
                    Require(n >= 3 && n <= 16 && pos+n <= ne);
                    Start[p] = pos;
                    for (int j = 0; j < n; j++)
                    {
                        Edge e;
                        e.A = r.ReadUInt16(); e.B = r.ReadUInt16(); e.Next = r.ReadInt16();
                        e.NX = r.ReadInt16(); e.NZ = r.ReadInt16();
                        Require(e.A < nv && e.B < nv && e.A != e.B &&
                                e.Next >= -1 && e.Next < np && e.Next != p);
                        Require((X[e.A] != X[e.B] || Z[e.A] != Z[e.B]) &&
                                (e.Next < 0 ? e.NX != 0 || e.NZ != 0 : e.NX == 0 && e.NZ == 0));
                        CX[p] += X[e.A]; CZ[p] += Z[e.A];
                        Edges[pos++] = e;
                    }
                    CX[p] /= n; CZ[p] /= n;
                }
                Start[np] = pos;
                Require(pos == ne);
                ValidateEdges();
                Grid = new int[Width*Height][];
                for (int i = 0; i < Grid.Length; ++i)
                {
                    int count = r.ReadUInt16();
                    Require(count <= np);
                    int[] cell = Grid[i] = new int[count];
                    for (int j = 0; j < count; ++j)
                    {
                        cell[j] = r.ReadUInt16();
                        Require(cell[j] < np && (j == 0 || cell[j] > cell[j-1]));
                    }
                }
                ValidateGrid();
                Grass = new WemobaAuthGrassTable(r, ng, heroes);
                Require(r.BaseStream.Position == end && r.ReadUInt64() == GeometryFNV64);
            }
        }

        void ValidateGrid()
        {
            for (int p = 0; p < CX.Length; ++p)
            {
                int left = Width, right = 0, bottom = Height, top = 0;
                for (int i = Start[p]; i < Start[p+1]; ++i)
                {
                    int a = Edges[i].A, x = (X[a]-X0)/Cell, z = (Z[a]-Z0)/Cell;
                    left = Math.Min(left, x); right = Math.Max(right, x);
                    bottom = Math.Min(bottom, z); top = Math.Max(top, z);
                }
                for (int z = bottom; z <= top; ++z)
                    for (int x = left; x <= right; ++x)
                    {
                        int[] cell = Grid[z*Width+x];
                        int j = 0;
                        while (j < cell.Length && cell[j] < p) ++j;
                        Require(j < cell.Length && cell[j] == p);
                    }
            }
        }

        void ValidateEdges()
        {
            for (int p = 0; p < CX.Length; ++p)
                for (int i = Start[p]; i < Start[p+1]; ++i)
                {
                    Edge e = Edges[i];
                    Require(e.B == Edges[i+1 == Start[p+1] ? Start[p] : i+1].A);
                    long dx = X[e.B]-X[e.A], dz = Z[e.B]-Z[e.A];
                    bool area = false;
                    for (int j = Start[p]; j < Start[p+1]; ++j)
                    {
                        int v = Edges[j].A;
                        long side = dx*(Z[v]-Z[e.A])-dz*(X[v]-X[e.A]);
                        Require(side <= 0);
                        if (side < 0) area = true;
                    }
                    Require(area);
                    if (e.Next < 0)
                    {
                        long n = (long)e.NX*e.NX+(long)e.NZ*e.NZ;
                        Require(n >= 99980000 && n <= 100020000 && dx*e.NZ > dz*e.NX);
                        continue;
                    }
                    bool found = false;
                    for (int j = Start[e.Next]; j < Start[e.Next+1]; ++j)
                    {
                        Edge f = Edges[j];
                        if (f.Next == p && f.A == e.B && f.B == e.A) found = true;
                    }
                    Require(found);
                }
        }
    }
}
