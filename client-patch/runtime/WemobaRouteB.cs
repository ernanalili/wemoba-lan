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
            long limit = 100000000;
            return FindFreePoint(p.x, p.z, -10000, -10000, 10000, 10000, true, ref limit, ref p);
        }

        // N02 needs only existence. Recovery needs the closest free lattice
        // point, even where a dynamic wall overlaps a static hole or another wall.
        private static bool FindFreePoint(int x, int z, int l, int b, int r, int t,
            bool any, ref long limit, ref LogicVector3 best)
        {
            long u = Math.Max(l, Math.Max(-r, 0)), v = Math.Max(b, Math.Max(-t, 0));
            if (u*u + v*v > limit) return false;
            int mx = (l+r) >> 1, mz = (b+t) >> 1, hx = r-mx, hz = t-mz;
            if (Covered(x+mx, z+mz, hx, hz)) return false;
            int px, pz, poly;
            if (!Nav.NearestPointD4(x+mx, z+mz, hx+hz, out px, out pz, out poly)) return false;
            long dx = px-x, dz = pz-z;
            long dist = dx*dx + dz*dz;
            bool found = dist <= limit && !Covered(px, pz, 0, 0);
            if (found)
            {
                limit = dist-1;
                best.x = px; best.z = pz;
                if (any || limit < u*u + v*v) return true;
            }
            if (r == l && t == b) return found;
            // Visit the half nearer the source first to tighten the distance bound.
            for (int i = 0; i < 2; ++i)
            {
                if (r-l >= t-b)
                {
                    bool left = (mx >= 0) == (i == 0);
                    found |= FindFreePoint(x,z,left ? l : mx+1,b,left ? mx : r,t,any,ref limit,ref best);
                }
                else
                {
                    bool lower = (mz >= 0) == (i == 0);
                    found |= FindFreePoint(x,z,l,lower ? b : mz+1,r,lower ? mz : t,any,ref limit,ref best);
                }
                if (found && any) return true;
            }
            return found;
        }

        internal static LogicVector3 ProjectHeroD4(LogicVector3 pos)
        {
            int x, z, poly;
            if (!Nav.NearestPointD4(pos.x,pos.z,geometry.Cell,out x,out z,out poly) &&
                !Nav.NearestPointD4(pos.x,pos.z,int.MaxValue,out x,out z,out poly))
                throw new InvalidOperationException("No WMAP surface for hero");
            if (!Covered(x,z,0,0))
                return new LogicVector3(x,pos.y,z);

            // Minimize distance to the original point, not the covered projection.
            int l = geometry.X0-pos.x, b = geometry.Z0-pos.z;
            long limit = long.MaxValue;
            if (!FindFreePoint(pos.x,pos.z,l,b,l+geometry.Width*geometry.Cell-1,
                b+geometry.Height*geometry.Cell-1,false,ref limit,ref pos))
                throw new InvalidOperationException("No uncovered hero position");
            return pos;
        }

        internal static LogicVector3 SkillLandingD4(LogicVector3 src, LogicVector3 dst)
        {
            int poly;
            LogicVector3 hit;
            if (!Nav.ContainsPointD4(src.x,src.z,out poly)) src = ProjectHeroD4(src);
            if (!Nav.ContainsPointD4(dst.x,dst.z,out poly) || Covered(dst.x,dst.z,0,0))
            {
                // The stock 1 m reachability probe never adjusts the input point.
                TraceD4(src,dst,out hit);
                dst.x = hit.x; dst.z = hit.z;
            }
            else
                Nav.ClipBuildingD4(src.x,src.z,ref dst.x,ref dst.z);
            return ProjectHeroD4(dst);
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
