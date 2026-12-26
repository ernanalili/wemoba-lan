using System;
using MAMI_Logic;
using Moba;
using Moba.MeshMap;
using UnityEngine;

namespace WemobaLan
{
    public static partial class LanHooks
    {
        private static WemobaAuthNavData geometry;
        private static WemobaAuthNavEngine engine;

        public static bool ShouldUseAuthoritativeNav()
        {
            return WemobaLanSession.IsOnlineGame || WemobaLanSession.IsReplayMode;
        }

        private static void BindGeometry(string name)
        {
            WemobaAuthNavData data = WemobaAuthNavData.Load(name);
            if (geometry == data) return;
            engine = new WemobaAuthNavEngine(data);
            geometry = data;
        }

        internal static WemobaAuthNavEngine Nav
        {
            get
            {
                if (engine == null)
                    BindGeometry(WemobaLanSession.CurrentMatchInit.MapId.ToString());
                return engine;
            }
        }

        internal static int Ground
        {
            get { return Nav.GroundY; }
        }

        private static float GroundFloat
        {
            get { return DecimalMath.IntD4ToFloatD3(Ground); }
        }

        public static float GetMapBaseY(MapBaseY self)
        {
            float y = GroundFloat;
            self.baseY = y;
            self.bHasBaseY = true;
            return y;
        }

        public static void CalcMapBaseY(MapBaseY self, Vector3 pos)
        {
            GetMapBaseY(self);
        }

        public static Vector3 ConvertServerPosToClient(MeshMapMgr map, int x, int z)
        {
            Vector3 p = new LogicVector3(x + map.mMapSpec.LeftDownPointX, 0,
                                         z + map.mMapSpec.LeftDownPointZ).ToFloat();
            p.y = GroundFloat;
            return p;
        }

        public static bool IsPostionCanReach(MeshMapMgr map, Vector3 pos)
        {
            LogicVector3 p = LogicVector3.FromFloat(pos);
            int x, z, poly;
            if (!Nav.NearestPointD4(p.x, p.z, 10000, out x, out z, out poly)) return false;
            if (!Covered(x, z, 0, 0)) return true;
            return HasFreePoint(p.x, p.z, -10000, -10000, 10000, 10000);
        }

        // Only N02 asks for existence when the nearest static point is covered.
        // Reject whole rectangles inside a wall, outside the disk or off mesh.
        private static bool HasFreePoint(int x, int z, int l, int b, int r, int t)
        {
            int u = Math.Max(l, Math.Max(-r, 0)), v = Math.Max(b, Math.Max(-t, 0));
            if (u*u + v*v > 100000000) return false;
            int mx = (l+r) >> 1, mz = (b+t) >> 1, hx = r-mx, hz = t-mz;
            if (Covered(x+mx, z+mz, hx, hz)) return false;
            int px, pz, poly;
            if (!Nav.NearestPointD4(x+mx, z+mz, hx+hz, out px, out pz, out poly)) return false;
            long dx = px-x, dz = pz-z;
            if (dx*dx + dz*dz <= 100000000 && !Covered(px, pz, 0, 0)) return true;
            if (r == l && t == b) return false;
            if (r-l >= t-b)
                return HasFreePoint(x,z,l,b,mx,t) || HasFreePoint(x,z,mx+1,b,r,t);
            return HasFreePoint(x,z,l,b,r,mz) || HasFreePoint(x,z,l,mz+1,r,t);
        }

        private static bool Covered(int x, int z, int hx, int hz)
        {
            for (int i = 0; i < _activeOnlineObstructs.Count; ++i)
            {
                OnlineDynamicObstruct wall = _activeOnlineObstructs[i];
                if (wall.IsRing)
                {
                    long ax = Math.Abs((long)x-wall.CenterX), az = Math.Abs((long)z-wall.CenterZ);
                    long ux = Math.Max(0L, ax-hx), uz = Math.Max(0L, az-hz);
                    if (ux*ux+uz*uz >= (long)wall.InnerR*wall.InnerR &&
                        (ax+hx)*(ax+hx)+(az+hz)*(az+hz) <= (long)wall.OuterR*wall.OuterR) return true;
                    continue;
                }
                OnlineDoorObb box = wall.Obb;
                long dx = x-box.CenterX, dz = z-box.CenterZ;
                long u = Math.Abs(dx*box.AxisUX + dz*box.AxisUZ) + hx*Math.Abs(box.AxisUX) + hz*Math.Abs(box.AxisUZ);
                long v = Math.Abs(dx*box.AxisVX + dz*box.AxisVZ) + hx*Math.Abs(box.AxisVX) + hz*Math.Abs(box.AxisVZ);
                if (u/10000 <= box.HalfExtU && v/10000 <= box.HalfExtV) return true;
            }
            return false;
        }

        public static bool IsPostionCanReachEx(MeshMapMgr map, ref Vector3 pos)
        {
            return Sample(ref pos, 40000);
        }

        public static bool GetPositionAround(MeshMapMgr map, ref Vector3 pos, float distance)
        {
            int radius = !(distance >= 0f) ? -1 : distance >= 214748f ? int.MaxValue : (int)(distance * 10000f);
            return Sample(ref pos, radius);
        }

        private static bool Sample(ref Vector3 pos, int radius)
        {
            pos.y = GroundFloat;
            LogicVector3 p = LogicVector3.FromFloat(pos);
            int x, z, poly;
            if (!Nav.NearestPointD4(p.x, p.z, radius, out x, out z, out poly)) return false;
            pos = new LogicVector3(x, Ground, z).ToFloat();
            return true;
        }

        private static LogicVector3 ActorPoint(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null) return LogicVector3.Zero();
            LogicTransform t = actor.actorInfo.Transform;
            return t == null ? actor.actorInfo.Position : t.position;
        }

        public static bool IsActorInCanReach(MeshMapMgr map, BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null) return false;
            LogicVector3 p = ActorPoint(actor);
            int x, z, poly;
            return Nav.NearestPointD4(p.x, p.z, 1000, out x, out z, out poly);
        }

        public static bool IsPositionInGrass(MeshMapMgr map, Vector3 pos)
        {
            LogicVector3 p = LogicVector3.FromFloat(pos);
            return Nav.Grass.GrassQuery(p.x, p.z, 0) != 0;
        }

        public static int TryGetOnlineActorGrassId(Moba.Grass.ActorGrassInfo info)
        {
            if (!ShouldUseAuthoritativeNav()) return -1;
            BattleActor actor = info == null ? null : info.mActor;
            if (actor == null || actor.IsInvalid || actor.actorInfo == null || actor.IsBuilding()) return 0;
            int role = actor.actorInfo.iRole;
            if (Battle.IsCopy(role)) role = Battle.GetCopySrcRoleId(role);
            bool creature = role >= 1000 && Battle.InCreatureDesc(role);
            WemobaAuthGrassTable grass = Nav.Grass;
            int radius = grass.RadiusD4(role, actor.ActorType, false,
                creature ? ActorDataBase.GetBodyRadius(role) : 0,
                creature ? ActorDataBase.GetRoleModelScale(role) : 10000);
            if (radius < 0) return 0;
            LogicVector3 p = ActorPoint(actor);
            return grass.GrassQuery(p.x, p.z, radius);
        }

        public static bool HasObstructBetween(MeshMapMgr map, Vector3 src, Vector3 dst)
        {
            return WallD4(LogicVector3.FromFloat(src), LogicVector3.FromFloat(dst));
        }

        internal static bool WallD4(LogicVector3 src, LogicVector3 dst)
        {
            LogicVector3 hit;
            return TraceD4(src, dst, out hit);
        }

        private static bool TraceD4(LogicVector3 src, LogicVector3 dst, out LogicVector3 hit)
        {
            int x, z, nx, nz, dist;
            bool wall = Nav.Raycast2DD4(src.x, src.z, dst.x, dst.z, out x, out z, out nx, out nz, out dist);
            LogicVector3 end = new LogicVector3(x, Ground, z);
            src.y = Ground;
            return RaycastOnlineDynamicObstructs(src, end, out hit) || wall;
        }

        public static LogicVector3 DoMeshAdjust(LogicVector3 src, LogicVector3 dst)
        {
            int x, z, nx, nz, dist;
            if (!Nav.Raycast2DD4(src.x, src.z, dst.x, dst.z, out x, out z, out nx, out nz, out dist))
                return dst;
            long len = ISqrt64Hooks((long)nx * nx + (long)nz * nz);
            if (dist > 10000 || len == 0) return new LogicVector3(x, Ground, z);
            long step = (long)nx * (dst.z - src.z) < (long)nz * (dst.x - src.x) ? -40000L : 40000L;
            return new LogicVector3(src.x - (int)(nz * step / len), Ground, src.z + (int)(nx * step / len));
        }
    }
}
