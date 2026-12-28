using System;
using System.Collections.Generic;
using MAMI_Logic;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 联机/单机通用纯本地渲染层索敌脚底高亮光环（零帧同步逻辑污染、零外部资源依赖、零 MonoBehaviour、0 GC/帧）。
    /// 按目标类型以「色相 + 几何造型 + 动效」三重区分：
    /// - 敌方英雄/分身：荧光猩红双环 + 旋转四向准星 + 轻微呼吸脉动
    /// - 防御塔/水晶基地：高亮琥珀橙八边形堡垒双环（抬高 0.22f 防塔座遮挡）
    /// - 野怪/大小龙/Boss：电光紫虚线外环 + 逆时针旋转四芒星环
    /// - 小兵/召唤物：清晰亮青白简洁单环
    /// </summary>
    internal static class WemobaTargetRingOverlay
    {
        private enum TargetCategory
        {
            None = 0,
            Hero = 1,
            Tower = 2,
            Jungle = 3,
            Minion = 4
        }

        private const int TEX_SIZE = 128;

        private static GameObject _quadGo;
        private static Mesh _quadMesh;
        private static Material _mat;
        private static Texture2D _texHero;
        private static Texture2D _texTower;
        private static Texture2D _texJungle;
        private static Texture2D _texMinion;
        private static TargetCategory _activeCategory = TargetCategory.None;

        private static readonly Color ColHero   = new Color(1.00f, 0.12f, 0.29f, 0.98f);
        private static readonly Color ColTower  = new Color(1.00f, 0.60f, 0.00f, 0.98f);
        private static readonly Color ColJungle = new Color(0.78f, 0.29f, 1.00f, 0.96f);
        private static readonly Color ColMinion = new Color(0.30f, 0.91f, 1.00f, 0.90f);

        private static readonly Dictionary<int, int> _bodyRadii = new Dictionary<int, int>();

        private static ActorInfo _hudOwner;
        private static ActorInfo _hudTarget;
        private static GameObject _hudModel;

        internal static void Reset()
        {
            if (_hudOwner != null) SyncSelection(null, null);
            Hide();
            _bodyRadii.Clear();
            _activeCategory = TargetCategory.None;
            if (_quadGo != null)
            {
                UnityEngine.Object.Destroy(_quadGo);
                _quadGo = null;
            }
            if (_quadMesh != null)
            {
                UnityEngine.Object.Destroy(_quadMesh);
                _quadMesh = null;
            }
            if (_mat != null)
            {
                UnityEngine.Object.Destroy(_mat);
                _mat = null;
            }
            DestroyTex(ref _texHero);
            DestroyTex(ref _texTower);
            DestroyTex(ref _texJungle);
            DestroyTex(ref _texMinion);
        }

        private static void DestroyTex(ref Texture2D tex)
        {
            if (tex != null)
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
            }
        }

        private static void Hide()
        {
            if (_quadGo != null && _quadGo.activeSelf)
            {
                _quadGo.SetActive(false);
            }
        }

        // The native [pos] proxy is a detached object updated by ActorEffectCtrl.
        // Resolve the actual bone on the current model, including after a model swap.
        internal static Transform Spine(ActorInfo info)
        {
            if (info == null || info.sceneObj == null || !info.sceneObj.activeInHierarchy ||
                info.behavior == null || info.behavior.actorMovement == null) return null;
            ActorEffectCtrl effect = info.behavior.actorMovement.ActorEff;
            Transform bone = effect != null ? effect.GetAnchor("e_spine") : null;
            return bone != null && bone.IsChildOf(info.sceneObj.transform) ? bone : null;
        }

        private static void SyncSelection(ActorInfo owner, ActorInfo target)
        {
            GameObject model = target != null ? target.sceneObj : null;
            BattleActor clicked = BattleActorPicker.ClickSelectedActor;
            if (clicked != null && (target == null || clicked != target.battleActor))
                BattleActorPicker.ClickSelectedActor = null;

            bool changed = target != _hudTarget || model != _hudModel || (target != null && owner != _hudOwner);
            if (changed && _hudTarget != null && !_hudTarget.IsCleanUP && _hudTarget.battleActor != null &&
                _hudTarget.battleActor.m_HideController != null)
                BattleActorPicker.HighLightTarget(_hudTarget, false);

            // InitHalo installs IndicatorFollow for minions and parents hero rings
            // to the model. Neither stops itself when the actor dies or is pooled.
            GameObject hero = BattleIndicator.mTargetHeroHalo;
            GameObject unit = BattleIndicator.mTargetHalo;
            bool heroTarget = target != null && target.battleActor.ActorType == 0;
            if (!heroTarget && hero != null && hero.activeSelf)
            {
                hero.SetActive(false);
                hero.transform.parent = null;
            }
            if ((target == null || heroTarget) && unit != null && unit.activeSelf)
            {
                unit.SetActive(false);
                IndicatorFollow follow = unit.GetComponent(typeof(IndicatorFollow)) as IndicatorFollow;
                if (follow != null) follow.parent = null;
            }
            if (BattleIndicator.mFriendHalo != null && BattleIndicator.mFriendHalo.activeSelf)
                BattleIndicator.mFriendHalo.SetActive(false);
            if (target != null)
            {
                GameObject halo = heroTarget ? hero : unit;
                if (changed || (halo != null && !halo.activeSelf))
                {
                    BattleIndicator.InitHalo(target, BattleIndicator.HaloType.HT_ENEMY);
                    if (!heroTarget && BattleIndicator.mTargetHalo != null)
                        BattleIndicator.mTargetHalo.transform.position = model.transform.position + Vector3.up * .4f;
                }
                if (changed) BattleActorPicker.HighLightTarget(target, true);
            }
            if (changed)
            {
                LanHooks.BroadcastSelectTargetZeroSpec(owner ?? _hudOwner, target);
                _hudOwner = target != null ? owner : null;
                _hudTarget = target;
                _hudModel = model;
            }

            GameObject arc = BattleIndicator.LockHeroIndication;
            if (arc == null) return;
            Transform bone = target != null && BattleActor.IsHeroActorType(target.battleActor.ActorType)
                ? Spine(target) : null;
            if (bone == null)
            {
                if (arc.activeSelf) BattleIndicator.HideHeroIndication();
                return;
            }
            // HeroSelect10 has its own billboards. Never inherit bone scale or rotation.
            Transform tr = arc.transform;
            if (tr.parent != null) tr.parent = null;
            tr.position = bone.position;
            tr.localRotation = Quaternion.identity;
            // Both Rune meshes are four units wide before the native pulse.
            tr.localScale = Vector3.one * .7f;
            if (!arc.activeSelf) arc.SetActive(true);
        }

        internal static void Tick(BattleActor owner, BattleActor target)
        {
            if (!WemobaWildRiftTargeting.InBattle)
            {
                if (_hudOwner != null) SyncSelection(null, null);
                Hide();
                return;
            }

            bool alive = WemobaLanLockstepDriver.IsAliveForTargeting(owner);
            GameObject self = BattleIndicator.mHeroHalo;
            if (self != null)
            {
                bool show = WemobaWildRiftTargeting.Enabled && alive && owner.actorInfo.sceneObj.activeInHierarchy;
                if (self.activeSelf != show) self.SetActive(show);
                if (show) self.transform.position = owner.actorInfo.sceneObj.transform.position + Vector3.up * .4f;
            }
            if (!alive && owner != null) BattleIndicator.HideAllIndicator();
            SyncSelection(alive ? owner.actorInfo : null, target != null ? target.actorInfo : null);

            // Only the extra coloured quad belongs to the optional control style.
            if (!WemobaWildRiftTargeting.Enabled || target == null)
            {
                Hide();
                return;
            }

            TargetCategory cat = ClassifyTarget(target);
            if (cat == TargetCategory.None)
            {
                Hide();
                return;
            }

            EnsureQuadAndTextures();
            if (_quadGo == null || _mat == null)
            {
                return;
            }

            if (!_quadGo.activeSelf)
            {
                _quadGo.SetActive(true);
            }

            if (_activeCategory != cat)
            {
                _activeCategory = cat;
                ApplyStyleForCategory(cat);
            }

            Vector3 pos = target.actorInfo.sceneObj.transform.position;
            float yLift = (cat == TargetCategory.Tower) ? 0.22f : 0.14f;
            _quadGo.transform.position = new Vector3(pos.x, pos.y + yLift, pos.z);

            int role = target.actorInfo.iRole;
            int rawR;
            if (!_bodyRadii.TryGetValue(role, out rawR))
                _bodyRadii[role] = rawR = ActorDataBase.GetBodyRadius(role);
            float bodyR = rawR > 0 ? (float)rawR / 10000f : 0.85f;

            float diameter = ComputeDiameter(cat, target.ActorType, bodyR);
            float now = Time.realtimeSinceStartup;
            if (cat == TargetCategory.Hero)
            {
                float pulse = 1.0f + 0.06f * Mathf.Sin(now * 6.5f);
                diameter *= pulse;
                _quadGo.transform.rotation = Quaternion.Euler(0f, (now * 42f) % 360f, 0f);
            }
            else if (cat == TargetCategory.Jungle)
            {
                _quadGo.transform.rotation = Quaternion.Euler(0f, (-now * 28f) % 360f, 0f);
            }
            else
            {
                _quadGo.transform.rotation = Quaternion.identity;
            }

            _quadGo.transform.localScale = new Vector3(diameter, 1f, diameter);
        }

        private static TargetCategory ClassifyTarget(BattleActor target)
        {
            int t = target.ActorType;
            if (t == 0 || t == 10 || t == 11 || t == 12)
            {
                return TargetCategory.Hero;
            }
            if (t == 4 || t == 5 || t == 6)
            {
                return TargetCategory.Tower;
            }
            if (t == 2 || t == 3 || (target.Team != null && target.Team.m_TeamType == BattleTeamType.TeamType_White))
            {
                return TargetCategory.Jungle;
            }
            return TargetCategory.Minion;
        }

        private static float ComputeDiameter(TargetCategory cat, int actorType, float bodyR)
        {
            switch (cat)
            {
                case TargetCategory.Hero:
                    return Mathf.Clamp(bodyR * 1.45f, 1.45f, 2.35f) * 2.0f;
                case TargetCategory.Tower:
                    if (actorType == 6)
                    {
                        return Mathf.Max(bodyR * 1.25f, 3.85f) * 2.0f;
                    }
                    return Mathf.Max(bodyR * 1.28f, 2.75f) * 2.0f;
                case TargetCategory.Jungle:
                    return Mathf.Clamp(bodyR * 1.25f, 1.30f, 3.40f) * 2.0f;
                default:
                    return Mathf.Clamp(bodyR * 1.15f, 0.92f, 1.45f) * 2.0f;
            }
        }

        private static void ApplyStyleForCategory(TargetCategory cat)
        {
            if (_mat == null) return;
            Texture2D tex = _texMinion;
            Color col = ColMinion;
            switch (cat)
            {
                case TargetCategory.Hero:
                    tex = _texHero;
                    col = ColHero;
                    break;
                case TargetCategory.Tower:
                    tex = _texTower;
                    col = ColTower;
                    break;
                case TargetCategory.Jungle:
                    tex = _texJungle;
                    col = ColJungle;
                    break;
            }
            _mat.mainTexture = tex;
            if (_mat.HasProperty("_TintColor"))
            {
                _mat.SetColor("_TintColor", col);
            }
            if (_mat.HasProperty("_Color"))
            {
                _mat.SetColor("_Color", col);
            }
        }

        private static void EnsureQuadAndTextures()
        {
            if (_texHero == null) _texHero = BuildRingTexture(TargetCategory.Hero);
            if (_texTower == null) _texTower = BuildRingTexture(TargetCategory.Tower);
            if (_texJungle == null) _texJungle = BuildRingTexture(TargetCategory.Jungle);
            if (_texMinion == null) _texMinion = BuildRingTexture(TargetCategory.Minion);

            if (_quadGo != null && _mat != null)
            {
                return;
            }

            _quadGo = new GameObject("__WemobaTargetRingOverlay__");
            MeshFilter mf = _quadGo.AddComponent(typeof(MeshFilter)) as MeshFilter;
            MeshRenderer mr = _quadGo.AddComponent(typeof(MeshRenderer)) as MeshRenderer;

            _quadMesh = new Mesh();
            _quadMesh.name = "WemobaTargetRingQuad";
            _quadMesh.vertices = new Vector3[]
            {
                new Vector3(-0.5f, 0f, -0.5f),
                new Vector3( 0.5f, 0f, -0.5f),
                new Vector3( 0.5f, 0f,  0.5f),
                new Vector3(-0.5f, 0f,  0.5f)
            };
            _quadMesh.uv = new Vector2[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f)
            };
            _quadMesh.triangles = new int[] { 0, 2, 1, 0, 3, 2 };
            _quadMesh.RecalculateNormals();
            mf.sharedMesh = _quadMesh;

            Shader shader = Shader.Find("Particles/Alpha Blended");
            if (shader == null) shader = Shader.Find("Unlit/Transparent Colored");
            if (shader == null) shader = Shader.Find("Mobile/Particles/Alpha Blended");
            if (shader == null) shader = Shader.Find("Sprites/Default");

            _mat = new Material(shader);
            _mat.renderQueue = 3150;
            mr.sharedMaterial = _mat;
            _activeCategory = TargetCategory.None;
        }

        private static Texture2D BuildRingTexture(TargetCategory cat)
        {
            Texture2D tex = new Texture2D(TEX_SIZE, TEX_SIZE, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            Color[] px = new Color[TEX_SIZE * TEX_SIZE];
            float half = (TEX_SIZE - 1) * 0.5f;

            for (int y = 0; y < TEX_SIZE; y++)
            {
                float ny = (y - half) / half;
                for (int x = 0; x < TEX_SIZE; x++)
                {
                    float nx = (x - half) / half;
                    float r = Mathf.Sqrt(nx * nx + ny * ny);
                    float ang = Mathf.Atan2(ny, nx);
                    float alpha = 0f;
                    float coreBoost = 0f;

                    if (cat == TargetCategory.Hero)
                    {
                        float outerRing = Mathf.Clamp01(1f - Mathf.Abs(r - 0.80f) / 0.065f);
                        float innerRing = Mathf.Clamp01(1f - Mathf.Abs(r - 0.62f) / 0.040f) * 0.75f;
                        float glow = Mathf.Clamp01(1f - Mathf.Abs(r - 0.78f) / 0.14f) * 0.30f;

                        float absX = Mathf.Abs(nx);
                        float absY = Mathf.Abs(ny);
                        bool onTickX = (absY < 0.075f && absX >= 0.68f && absX <= 0.98f);
                        bool onTickY = (absX < 0.075f && absY >= 0.68f && absY <= 0.98f);
                        float tick = (onTickX || onTickY) ? 1.0f : 0f;

                        alpha = Mathf.Max(Mathf.Max(outerRing, innerRing), Mathf.Max(glow, tick));
                        coreBoost = (outerRing > 0.7f || tick > 0.5f) ? 0.35f : 0f;
                    }
                    else if (cat == TargetCategory.Tower)
                    {
                        float oct = Mathf.Max(Mathf.Max(Mathf.Abs(nx), Mathf.Abs(ny)), (Mathf.Abs(nx) + Mathf.Abs(ny)) * 0.70710678f);
                        float outerOct = Mathf.Clamp01(1f - Mathf.Abs(oct - 0.84f) / 0.075f);
                        float innerOct = Mathf.Clamp01(1f - Mathf.Abs(oct - 0.68f) / 0.045f) * 0.70f;
                        float glow = Mathf.Clamp01(1f - Mathf.Abs(oct - 0.82f) / 0.14f) * 0.28f;
                        alpha = Mathf.Max(Mathf.Max(outerOct, innerOct), glow);
                        coreBoost = (outerOct > 0.7f) ? 0.25f : 0f;
                    }
                    else if (cat == TargetCategory.Jungle)
                    {
                        float dashWave = Mathf.Sin(ang * 12f);
                        float dashedOuter = (dashWave > -0.15f)
                            ? Mathf.Clamp01(1f - Mathf.Abs(r - 0.84f) / 0.055f)
                            : 0f;
                        float starR = 0.62f + 0.16f * Mathf.Pow(Mathf.Abs(Mathf.Sin(ang * 2f)), 3f);
                        float starRing = Mathf.Clamp01(1f - Mathf.Abs(r - starR) / 0.055f);
                        float glow = Mathf.Clamp01(1f - Mathf.Abs(r - 0.74f) / 0.15f) * 0.25f;
                        alpha = Mathf.Max(Mathf.Max(dashedOuter, starRing), glow);
                        coreBoost = (starRing > 0.75f) ? 0.25f : 0f;
                    }
                    else
                    {
                        float singleRing = Mathf.Clamp01(1f - Mathf.Abs(r - 0.78f) / 0.065f);
                        float glow = Mathf.Clamp01(1f - Mathf.Abs(r - 0.78f) / 0.13f) * 0.28f;
                        alpha = Mathf.Max(singleRing, glow);
                    }

                    float rgb = Mathf.Clamp01(0.88f + coreBoost);
                    px[y * TEX_SIZE + x] = new Color(rgb, rgb, rgb, Mathf.Clamp01(alpha));
                }
            }

            tex.SetPixels(px);
            tex.Apply(false, true);
            return tex;
        }
    }
}
