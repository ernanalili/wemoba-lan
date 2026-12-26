using System;
using System.IO;

namespace WemobaLan
{
    public struct WemobaAuthObb
    {
        public int TriggerId, X, Z, UX, UZ, VX, VZ, HalfU, HalfV;

        public bool Overlaps(int x, int z, int radius)
        {
            if (radius < 0) return false;
            long dx = (long)x-X, dz = (long)z-Z;
            long u = Math.Max(0L, Math.Abs((dx*UX+dz*UZ)/10000)-HalfU);
            long v = Math.Max(0L, Math.Abs((dx*VX+dz*VZ)/10000)-HalfV);
            return u <= radius && v <= radius && u*u+v*v <= (long)radius*radius;
        }
    }

    public sealed class WemobaAuthGrassTable
    {
        readonly WemobaAuthObb[] zones;
        readonly int[] radius = new int[1000];

        internal WemobaAuthGrassTable(BinaryReader r, int count, int heroes)
        {
            zones = new WemobaAuthObb[count];
            for (int i = 0; i < count; ++i)
            {
                WemobaAuthObb g;
                g.TriggerId = r.ReadInt32(); g.X = r.ReadInt32(); g.Z = r.ReadInt32();
                g.UX = r.ReadInt32(); g.UZ = r.ReadInt32();
                g.VX = r.ReadInt32(); g.VZ = r.ReadInt32();
                g.HalfU = r.ReadInt32(); g.HalfV = r.ReadInt32();
                WemobaAuthNavData.Require(g.TriggerId > 0 && g.TriggerId < 64 &&
                    (i == 0 || zones[i-1].TriggerId <= g.TriggerId) &&
                    g.VX == -g.UZ && g.VZ == g.UX && g.HalfU > 0 && g.HalfV > 0);
                zones[i] = g;
            }
            for (int i = 0; i < heroes; ++i)
            {
                int id = r.ReadUInt16(), value = r.ReadInt16();
                WemobaAuthNavData.Require(id > 0 && id < radius.Length && radius[id] == 0 &&
                                          (id == 31 ? value == -1 : value > 0));
                radius[id] = value;
            }
            WemobaAuthNavData.Require(radius[62] == 9800 && radius[42] == 8700);
        }

        public int Count { get { return zones.Length; } }
        public WemobaAuthObb Zone(int i) { return zones[i]; }

        // Return the original trigger for HideController.delayGrass, zero outside.
        public int GrassQuery(int x, int z, int radiusD4)
        {
            for (int i = 0; i < zones.Length; ++i)
                if (zones[i].Overlaps(x, z, radiusD4)) return zones[i].TriggerId;
            return 0;
        }

        public int RadiusD4(int role, int actorType, bool building, int bodyRadius, int scale)
        {
            if (building || (actorType >= 4 && actorType <= 9) ||
                actorType == 14 || actorType == 15 || actorType == 17) return -1;
            if (role >= 10000000 && role < 20000000) role -= 10000000;
            if (role <= 0 || role >= 10000000) return -1;
            if (role < 1000) return radius[role] == 0 ? -1 : radius[role];
            if (bodyRadius <= 0) return -1;
            long scaled = (long)bodyRadius*(scale > 0 ? scale : 10000)/10000;
            return scaled <= Int32.MaxValue ? (int)scaled : -1;
        }
    }
}
