using System;
using LandingRegion = WemobaLan.WemobaAuthNavEngine.LandingRegion;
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

        internal static string GroundMapName(int id)
        {
            switch (id)
            {
                case 1902: case 1913: case 1914: return "bigmap";
                case 1901: return "classicmap";
                case 1908: case 1915: return "moba4";
                case 1: return "map1";
                default: return null;
            }
        }

        // OnBattleInit clears both geometry and engine, even when consecutive
        // matches use the same WMAP. Never use a previous PvP ID for a PvE stage.
        private static bool TryEnsurePullNav()
        {
            if (ShouldUseAuthoritativeNav())
            {
                if (engine == null) BindGeometry(WemobaLanSession.CurrentMatchInit.MapId.ToString());
                return true;
            }
            Battle battle = BattleUitls.CurrentBattle;
            int id = battle.CreationParams.stageParams.stageID;
            if (id <= 0) id = BattleServerLogicCtrl.iMapID;
            string map = GroundMapName(id);
            if (map == null) return false;
            if (geometry == null || geometry.Name != map) BindGeometry(map);
            // Snapshot live buildings and walls without touching native carving.
            _offlinePullObstructs.Clear();
            CollectTeamActiveBattleObstructs(battle.BlueTeam,true);
            CollectTeamActiveBattleObstructs(battle.RedTeam,true);
            return true;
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

        // 5 cm is well below half the smallest portal on all four maps (2400 D4).
        private const int HeroInset = 500;

        private static bool ClearForHero(int x, int z)
        {
            int dx, dz;
            return !Nav.NearWallD4(x,z,x,z,HeroInset,out dx,out dz) && !Covered(x,z,0,0,HeroInset);
        }

        // Keep N02's exact existence query. For corner/obstacle recovery sample
        // cell centers down to half the inset instead of enumerating D4 units.
        private static bool FindFreePoint(int x, int z, int l, int b, int r, int t,
            bool any, ref long limit, ref LogicVector3 best, LandingRegion region = default(LandingRegion))
        {
            long u = Math.Max(l, Math.Max(-r, 0)), v = Math.Max(b, Math.Max(-t, 0));
            if (u*u + v*v > limit) return false;
            int mx = (l+r) >> 1, mz = (b+t) >> 1, hx = r-mx, hz = t-mz;
            bool landing = region.BudgetSq != 0;
            if (!region.Intersects(x+mx,z+mz,hx,hz) ||
                Covered(x+mx,z+mz,hx,hz,landing ? HeroInset : 0)) return false;
            int px, pz, poly;
            // Do not discard a thin legal strip at maximum range. Prune fully
            // obstructed cells and refine the remainder to individual D4 points.
            if (landing && hx+hz < WemobaAuthNavEngine.BuildingInset &&
                Nav.NearWallD4(x+mx,z+mz,x+mx,z+mz,HeroInset,out px,out pz,hx+hz)) return false;
            if (!Nav.NearestPointD4(x+mx, z+mz, hx+hz, out px, out pz, out poly)) return false;
            long dx = px-x, dz = pz-z;
            long dist = dx*dx + dz*dz;
            bool found = dist <= limit && region.Intersects(px,pz,0,0) && (any ? !Covered(px,pz,0,0) : ClearForHero(px,pz));
            if (found)
            {
                limit = dist-1;
                best.x = px; best.z = pz;
                if (any || limit < u*u + v*v) return true;
            }
            if (any || landing ? r == l && t == b : r-l <= HeroInset/2 && t-b <= HeroInset/2) return found;
            // Visit the half nearer the source first to tighten the distance bound.
            for (int i = 0; i < 2; ++i)
            {
                if (r-l >= t-b)
                {
                    bool left = (mx >= 0) == (i == 0);
                    found |= FindFreePoint(x,z,left ? l : mx+1,b,left ? mx : r,t,any,ref limit,ref best,region);
                }
                else
                {
                    bool lower = (mz >= 0) == (i == 0);
                    found |= FindFreePoint(x,z,l,lower ? b : mz+1,r,lower ? mz : t,any,ref limit,ref best,region);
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
            int dx, dz;
            bool near = Nav.NearWallD4(x,z,x,z,HeroInset,out dx,out dz);
            if (!near && !Covered(x,z,0,0,HeroInset))
                return new LogicVector3(x,pos.y,z);

            if (near)
            {
                int u = x+dx, v = z+dz;
                if (Nav.ContainsPointD4(u,v,out poly) && ClearForHero(u,v))
                    return new LogicVector3(u,pos.y,v);
            }
            // At a concave corner one normal can push into the other wall.
            // Search around the mesh contact, even for a far off-map source.
            long limit = long.MaxValue;
            int local = near && (Math.Abs(dx) > HeroInset || Math.Abs(dz) > HeroInset)
                ? 2*WemobaAuthNavEngine.BuildingInset : 4*HeroInset;
            if (FindFreePoint(x,z,-local,-local,local,local,false,ref limit,ref pos)) return pos;
            int l = geometry.X0-x, b = geometry.Z0-z;
            if (!FindFreePoint(x,z,l,b,l+geometry.Width*geometry.Cell-1,
                b+geometry.Height*geometry.Cell-1,false,ref limit,ref pos))
                throw new InvalidOperationException("No uncovered hero position");
            return pos;
        }

        private static bool IsHeroSafeD4(int x, int z)
        {
            int poly;
            return Nav.ContainsPointD4(x,z,out poly) && ClearForHero(x,z);
        }

        // Seed the same deterministic nearest-point search used by ProjectHeroD4
        // with the wall normal. Equal squared distances retain the first candidate.
        private static bool FindLanding(LogicVector3 aim, LandingRegion region, int radius, out LogicVector3 best)
        {
            best = aim;
            if (region.Intersects(aim.x,aim.z,0,0) && IsHeroSafeD4(aim.x,aim.z)) return true;
            long limit = (long)radius*radius;
            int x, z, poly, dx, dz;
            bool found = false;
            if (Nav.NearestPointD4(aim.x,aim.z,radius,out x,out z,out poly) &&
                Nav.NearWallD4(x,z,x,z,HeroInset,out dx,out dz))
            {
                x += dx; z += dz;
                long u = x-aim.x, v = z-aim.z;
                if (u*u+v*v <= limit && region.Intersects(x,z,0,0) && IsHeroSafeD4(x,z))
                {
                    best.x = x; best.z = z;
                    limit = u*u+v*v-1;
                    found = true;
                }
            }
            return FindFreePoint(aim.x,aim.z,-radius,-radius,radius,radius,false,ref limit,ref best,region) || found;
        }

        internal static void RadialKnockback(BattleActor caster, BattleActor target, int distance)
        {
            if (!TryEnsurePullNav()) return;
            LogicVector3 start = target.actorInfo.Transform.position;
            LogicVector3 origin = caster.actorInfo.Transform.position;
            long dx = (long)start.x - origin.x, dz = (long)start.z - origin.z;
            while (Math.Abs(dx) > int.MaxValue || Math.Abs(dz) > int.MaxValue) { dx /= 2; dz /= 2; }
            LogicVector3 direction = new LogicVector3((int)dx, 0, (int)dz);
            if (direction.x == 0 && direction.z == 0) direction = caster.actorInfo.Transform.faceToD4;
            LogicVector3 offset = HorizontalOffsetD4(direction, distance);
            LogicVector3 goal = new LogicVector3(checked(start.x + offset.x), start.y, checked(start.z + offset.z));
            target.SetActorPosition(SkillLandingD4(start, goal, distance, false));
        }

        internal static LogicVector3 SkillLandingD4(LogicVector3 src, LogicVector3 dst, int range = 0,
            bool crossTerrain = true)
        {
            // Keep the budget centered on the actual cast origin, even during overlapping moves.
            long dx = (long)dst.x-src.x, dz = (long)dst.z-src.z;
            long sq = dx*dx+dz*dz;
            if (sq == 0) return src;
            int length = (int)ISqrt64Hooks(sq);
            if ((long)length*length < sq) ++length;
            if (range <= 0) range = length;
            long budgetSq = (long)range*range;
            if (length > range)
            {
                dst.x = src.x+(int)(dx*range/length);
                dst.z = src.z+(int)(dz*range/length);
            }
            LogicVector3 hit;
            if (!crossTerrain)
            {
                Nav.ClipBuildingD4(src.x,src.z,ref dst.x,ref dst.z);
                if (TraceD4(src,dst,out hit)) { dst.x = hit.x; dst.z = hit.z; }
            }
            dx = (long)dst.x-src.x; dz = (long)dst.z-src.z;
            sq = dx*dx+dz*dz;
            // A rounded sweep contact must obey the same disk as a searched point.
            if (sq > budgetSq) return src;
            int poly;
            bool inside = Nav.ContainsPointD4(dst.x,dst.z,out poly);
            if (inside && ClearForHero(dst.x,dst.z)) return dst;
            length = (int)ISqrt64Hooks(sq);
            if (length == 0) return src;
            if (crossTerrain)
            {
                // Off mesh, prefer the far bank. On mesh allow a local inward
                // correction too, but never back across an entire pedestal.
                long slack = inside ? (long)length*WemobaAuthNavEngine.BuildingInset : 0;
                LandingRegion region = new LandingRegion { X=src.x, Z=src.z, DX=(int)dx, DZ=(int)dz,
                    BudgetSq=budgetSq, MinProgress=sq-slack };
                int radius = 1+(int)ISqrt64Hooks(region.BudgetSq-sq+2*slack);
                if (FindLanding(dst,region,radius,out hit)) return hit;
            }
            // Blocked moves never leave their swept segment. Crossing moves
            // only retreat here when there was no safe target-side candidate.
            for (int t = length-1; t > 0; t -= HeroInset/2)
            {
                int x = src.x+(int)(dx*t/length), z = src.z+(int)(dz*t/length);
                if (IsHeroSafeD4(x,z)) return new LogicVector3(x,dst.y,z);
            }
            return src;
        }

        private static bool Covered(int x, int z, int hx, int hz, int margin = 0)
        {
            var walls = ShouldUseAuthoritativeNav() ? _activeOnlineObstructs : _offlinePullObstructs;
            for (int i = 0; i < walls.Count; ++i)
            {
                OnlineDynamicObstruct wall = walls[i];
                if (wall.IsRing)
                {
                    long ax = Math.Abs((long)x-wall.CenterX), az = Math.Abs((long)z-wall.CenterZ);
                    long ux = Math.Max(0L, ax-hx), uz = Math.Max(0L, az-hz);
                    long inner = Math.Max(0,wall.InnerR-margin), outer = wall.OuterR+margin;
                    if (ux*ux+uz*uz >= inner*inner &&
                        (ax+hx)*(ax+hx)+(az+hz)*(az+hz) <= outer*outer) return true;
                    continue;
                }
                OnlineDoorObb box = wall.Obb;
                long dx = x-box.CenterX, dz = z-box.CenterZ;
                long u = Math.Abs(dx*box.AxisUX + dz*box.AxisUZ) + (long)hx*Math.Abs(box.AxisUX) + (long)hz*Math.Abs(box.AxisUZ);
                long v = Math.Abs(dx*box.AxisVX + dz*box.AxisVZ) + (long)hx*Math.Abs(box.AxisVX) + (long)hz*Math.Abs(box.AxisVZ);
                if (u/10000 <= box.HalfExtU+margin && v/10000 <= box.HalfExtV+margin) return true;
            }
            return false;
        }

        public static bool IsPostionCanReachEx(MeshMapMgr map, ref Vector3 pos)
        {
            return Sample(ref pos, 40000);
        }

        public static bool GetPositionAround(MeshMapMgr map, ref Vector3 pos, float distance)
        {
            SnapshotHeroMovesBeforeSample();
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
            // PathMgr.SetPath samples its waypoint within 5 m. Keep that waypoint
            // stable across the Vector3 bridge. Steering needs the actor's actual
            // tick budget and world direction, available in the move agent.
            int x, z, poly;
            if (Nav.NearestPointD4(dst.x,dst.z,50000,out x,out z,out poly))
                return new LogicVector3(x,Ground,z);
            return dst;
        }

        // cos(0..90 degrees) in 11.25 degree increments, D4.
        private static readonly int[] SlideOffsets = { 10000,9808,9239,8315,7071,5556,3827,1951,0 };

        internal static LogicVector3 AdjustStickD4(LogicVector3 src, LogicVector3 dir, long step,
            ref int side, ref LogicVector3 contactDir)
        {
            long dx = dir.x, dz = dir.z;
            long len = ISqrt64Hooks(dx*dx+dz*dz);
            // Use the original input threshold against the direction at contact,
            // not against the previous packet (slow turns must release the side too).
            if (side != 0 && (dir-contactDir).magnitudeSq > 200L*200) side = 0;
            LogicVector3 end = new LogicVector3(src.x+(int)(dx*step/len),Ground,src.z+(int)(dz*step/len));
            if (ValidSlideStep(src,end))
            {
                if (side != 0 && ValidSlideStep(src,new LogicVector3(src.x+(int)(dx*10000/len),
                    Ground,src.z+(int)(dz*10000/len)))) side = 0;
                return end;
            }

            // Use the stock tangent sign only to choose the initial side. A raw
            // ray can miss the clearance disk, so only a swept step grants motion.
            int first = side;
            if (first == 0)
            {
                int hx, hz, nx, nz, dist;
                bool wall = Nav.Raycast2DD4(src.x,src.z,src.x+dir.x,src.z+dir.z,out hx,out hz,out nx,out nz,out dist);
                if (wall) first = nx*dz < nz*dx ? -1 : 1;
            }
            // Never reverse along the wall inside a concavity. Try shorter steps
            // down to the existing 3 cm threshold, then hold the valid position.
            for (long distance = step; distance > 0; distance /= 2)
            {
                if (distance < 300 && distance != step) break;
                for (int i = distance == step ? 1 : 0; i <= 8; ++i)
                {
                    for (int sign = 1; sign >= -1; sign -= 2)
                    {
                        if (first != 0 && sign != first) continue;
                        long forward = SlideOffsets[i], lateral = sign*SlideOffsets[8-i];
                        int x = (int)((dx*forward-dz*lateral)*distance/(len*10000));
                        int z = (int)((dz*forward+dx*lateral)*distance/(len*10000));
                        // Round a tangent toward the forward half-plane.
                        if (x*dx+z*dz < 0)
                        {
                            if (Math.Abs(dx) >= Math.Abs(dz)) x += dx > 0 ? 1 : -1;
                            else z += dz > 0 ? 1 : -1;
                        }
                        if (x == 0 && z == 0) continue;
                        end = new LogicVector3(src.x+x,Ground,src.z+z);
                        if (!ValidSlideStep(src,end)) continue;
                        if (i != 0 && side == 0)
                        {
                            side = sign;
                            contactDir = dir;
                        }
                        return end;
                    }
                }
            }
            return src;
        }

        private static bool ValidSlideStep(LogicVector3 src, LogicVector3 dst)
        {
            int poly, dx, dz;
            if (!Nav.ContainsPointD4(dst.x,dst.z,out poly) ||
                Nav.NearWallD4(src.x,src.z,dst.x,dst.z,HeroInset,out dx,out dz)) return false;
            int hx, hz, dist;
            if (Nav.Raycast2DD4(src.x,src.z,dst.x,dst.z,out hx,out hz,out dx,out dz,out dist)) return false;
            for (int i = 0; i < _activeOnlineObstructs.Count; ++i)
            {
                OnlineDynamicObstruct wall = _activeOnlineObstructs[i];
                if (wall.IsRing)
                {
                    long x = src.x-wall.CenterX, z = src.z-wall.CenterZ;
                    long u = dst.x-wall.CenterX, v = dst.z-wall.CenterZ;
                    long inner = Math.Max(0,wall.InnerR-HeroInset), outer = wall.OuterR+HeroInset;
                    if (x*x+z*z < inner*inner)
                    {
                        if (u*u+v*v >= inner*inner) return false;
                    }
                    else if (u*u+v*v <= outer*outer || WemobaAuthNavEngine.ClipsVertex(
                        src.x,src.z,dst.x,dst.z,wall.CenterX,wall.CenterZ,(int)outer+1)) return false;
                    continue;
                }
                OnlineDoorObb b = wall.Obb;
                long sx = src.x-b.CenterX, sz = src.z-b.CenterZ;
                long tx = dst.x-b.CenterX, tz = dst.z-b.CenterZ;
                if (SegmentIntersectsObb2D((sx*b.AxisUX+sz*b.AxisUZ)/10000,(sx*b.AxisVX+sz*b.AxisVZ)/10000,
                    (tx*b.AxisUX+tz*b.AxisUZ)/10000,(tx*b.AxisVX+tz*b.AxisVZ)/10000,
                    b.HalfExtU+HeroInset,b.HalfExtV+HeroInset)) return false;
            }
            return true;
        }
    }
}
