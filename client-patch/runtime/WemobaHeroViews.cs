using System;
using System.Collections.Generic;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace WemobaLan
{
    // Render-only. Meshes are shared for the lifetime of one battle.
    internal static class WemobaHeroViews
    {
        internal const string GoldPrefab = "prefab/dldeffect/shuitianshi_skilla03_buff_gold";

        private struct Mark
        {
            internal GameObject Root, Native;
            internal Transform Model, Outer, Inner, Glass, Sand;
            internal Material Gold;
            internal int Id;
            internal bool Seen, Flower;
            internal Transform Top;
        }

        private static readonly List<Mark> Live = new List<Mark>();
        private static bool _shaderUnavailable;
        private static Mesh outer, inner, glass, sand, petals;
        private static readonly List<Vector3> Points = new List<Vector3>();
        private static readonly List<Color> Colors = new List<Color>();
        private static readonly List<int> Indices = new List<int>();
        private static readonly Color Amber = new Color(1f, .49f, .025f, 1f);
        private static readonly Color Light = new Color(1f, .94f, .52f, 1f);
        private static readonly Color Glow = new Color(1f, .66f, .08f, .4f);
        private static readonly Color Fade = new Color(1f, .85f, .35f, 0f);
        private static readonly string[] Shaders = {
            "Particles/Alpha Blended", "Mobile/Particles/Alpha Blended", "Sprites/Default",
            "Unlit/Transparent Colored", "Effect_Mid/Alpha Blend"
        };

        private static void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color bottom, Color top)
        {
            int n = Points.Count;
            Points.Add(a); Points.Add(b); Points.Add(c); Points.Add(d);
            Colors.Add(bottom); Colors.Add(bottom); Colors.Add(top); Colors.Add(top);
            Indices.Add(n); Indices.Add(n+1); Indices.Add(n+2);
            Indices.Add(n); Indices.Add(n+2); Indices.Add(n+3);
        }

        private static Mesh FinishMesh()
        {
            Mesh mesh = new Mesh();
            bool complete = false;
            try
            {
                mesh.vertices = Points.ToArray();
                mesh.colors = Colors.ToArray();
                mesh.uv = new Vector2[Points.Count];
                mesh.triangles = Indices.ToArray();
                mesh.RecalculateBounds();
                complete = true;
            }
            finally
            {
                if (!complete) Object.Destroy(mesh);
            }
            Points.Clear();
            Colors.Clear();
            Indices.Clear();
            return mesh;
        }

        private static Mesh Ring(float radius, bool pillars)
        {
            for (int i = 0; i < 96; ++i)
            {
                float a = i * Mathf.PI / 48f, b = (i + 1) * Mathf.PI / 48f;
                Vector3 p = new Vector3(Mathf.Sin(a), 0, Mathf.Cos(a));
                Vector3 q = new Vector3(Mathf.Sin(b), 0, Mathf.Cos(b));
                Quad(p * (radius-.11f), q * (radius-.11f), q * radius, p * radius, Fade, Glow);
                if (i % 24 < 21)
                    Quad(p * (radius-.038f), q * (radius-.038f), q * (radius+.038f), p * (radius+.038f), Amber, Light);
                if (i % 4 != 0) continue;
                Vector3 t = new Vector3(p.z, 0, -p.x);
                bool major = i % 12 == 0;
                Vector3 tip = p * (radius + (major ? .19f : .11f));
                Vector3 foot = p * (radius + .05f);
                Quad(foot - t*.028f, foot + t*.028f, tip + t*.014f, tip - t*.014f, Light, Amber);
                if (!major || !pillars) continue;
                Vector3 cap = foot + Vector3.up * (i % 24 == 0 ? 1.65f : 1.05f);
                Quad(foot - t*.13f, foot + t*.13f, cap + t*.045f, cap - t*.045f, Glow, Fade);
                Quad(foot - t*.025f, foot + t*.025f, cap + t*.009f, cap - t*.009f, Light, Fade);
            }
            return FinishMesh();
        }

        private static void Stroke(Vector3 a, Vector3 b, float width)
        {
            Vector3 side = new Vector3(b.y-a.y, a.x-b.x, 0).normalized * width;
            Quad(a-side*2f, a+side*2f, b+side*2f, b-side*2f, Glow, Glow);
            Quad(a-side, a+side, b+side, b-side, Amber, Light);
        }

        private static Mesh FullBloom()
        {
            // Leave the centre clear for Lanyancike_biaoji_buff_L3.
            Color blue = new Color(.15f, .36f, 1f, .8f);
            Color ice = new Color(.69f, 1f, 1f, 1f);
            for (int i = 0; i < 4; ++i)
            {
                float angle = (i + .5f) * Mathf.PI * .5f;
                Vector3 axis = new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0);
                Vector3 side = new Vector3(axis.y, -axis.x, 0);
                for (int j = 0; j < 8; ++j)
                {
                    float a = j / 8f, b = (j + 1) / 8f;
                    Vector3 p = axis * (.34f + .42f*a), q = axis * (.34f + .42f*b);
                    Vector3 u = side * (.125f*Mathf.Sin(a*Mathf.PI));
                    Vector3 v = side * (.125f*Mathf.Sin(b*Mathf.PI));
                    Quad(p-u, p+u, q+v, q-v, Color.Lerp(blue, ice, a), Color.Lerp(blue, ice, b));
                    Quad(p-side*.014f, p+side*.014f, q+side*.014f, q-side*.014f, ice, ice);
                }
            }
            return FinishMesh();
        }

        private static Mesh Hourglass()
        {
            for (int sign = -1; sign <= 1; sign += 2)
            {
                float y = sign * .45f;
                Stroke(new Vector3(-.39f,y,0), new Vector3(.39f,y,0), .046f);
                Stroke(new Vector3(-.32f,y,0), Vector3.zero, .032f);
                Stroke(Vector3.zero, new Vector3(.32f,y,0), .032f);
            }
            // Top reservoir and the mound in the lower chamber.
            Quad(new Vector3(-.19f,.33f,0), new Vector3(.19f,.33f,0),
                 new Vector3(.01f,.05f,0), new Vector3(-.01f,.05f,0), Amber, Light);
            Quad(new Vector3(-.23f,-.39f,0), new Vector3(.23f,-.39f,0),
                 new Vector3(.01f,-.23f,0), new Vector3(-.01f,-.23f,0), Amber, Light);
            return FinishMesh();
        }

        private static Mesh Grains()
        {
            for (int i = 0; i < 3; ++i)
            {
                Vector3 p = Vector3.down * (.04f + i * .075f);
                Quad(p + Vector3.up*.035f, p + Vector3.right*.023f,
                     p - Vector3.up*.035f, p - Vector3.right*.023f, Light, Amber);
            }
            return FinishMesh();
        }

        private static Transform Part(string name, Transform parent, Mesh mesh, Material material)
        {
            GameObject part = new GameObject(name);
            bool attached = false;
            try
            {
                Transform tr = part.transform;
                tr.parent = parent;
                tr.localPosition = Vector3.zero;
                ((MeshFilter)part.AddComponent(typeof(MeshFilter))).sharedMesh = mesh;
                ((MeshRenderer)part.AddComponent(typeof(MeshRenderer))).sharedMaterial = material;
                attached = true;
                return tr;
            }
            finally
            {
                if (!attached) Object.Destroy(part);
            }
        }

        private static Material GoldMaterial()
        {
            for (int i = 0; i < Shaders.Length; ++i)
            {
                Material mat = null;
                try
                {
                    Shader shader = Shader.Find(Shaders[i]);
                    if (shader == null || !shader.isSupported) continue;
                    mat = new Material(shader);
                    mat.mainTexture = Texture2D.whiteTexture;
                    mat.renderQueue = 3150;
                    if (shader.name == "Unlit/Transparent Colored") mat.EnableKeyword("GRAY_OFF");
                    if (shader.name == "Effect_Mid/Alpha Blend")
                    {
                        mat.SetTexture("_AlphaTex", Texture2D.whiteTexture);
                        mat.SetFloat("_Brightness", 1f);
                        mat.EnableKeyword("MASK_OFF");
                        mat.EnableKeyword("_FLOW_OFF");
                        mat.EnableKeyword("_SCALE_OFF");
                    }
                    return mat;
                }
                catch (UnityException) { if (mat != null) Object.Destroy(mat); }
                catch (ArgumentException) { if (mat != null) Object.Destroy(mat); }
            }
            _shaderUnavailable = true;
            Debug.LogWarning("[Wemoba] No supported rebirth mark shader");
            return null;
        }

        private static void Create(BattleActor actor, ref Mark mark)
        {
            mark.Id = actor.ActorId;
            mark.Model = actor.actorInfo.sceneObj.transform;
            mark.Gold = GoldMaterial();
            if (mark.Gold == null) return;
            if (mark.Flower)
            {
                if (petals == null) petals = FullBloom();
                mark.Root = new GameObject("__WemobaFullBloom");
                mark.Glass = Part("Petals", mark.Root.transform, petals, mark.Gold);
                SubObjectCached bones = (SubObjectCached)mark.Model.GetComponent(typeof(SubObjectCached));
                if (bones != null) mark.Top = bones.FindSubTransform("e_top");
                return;
            }
            if (outer == null)
            {
                outer = Ring(1.25f, true);
                inner = Ring(.95f, false);
                glass = Hourglass();
                sand = Grains();
            }
            mark.Root = new GameObject("__WemobaRebornMark");
            mark.Outer = Part("Clock", mark.Root.transform, outer, mark.Gold);
            mark.Inner = Part("Dial", mark.Root.transform, inner, mark.Gold);
            mark.Glass = Part("Hourglass", mark.Root.transform, glass, mark.Gold);
            mark.Sand = Part("Sand", mark.Glass, sand, mark.Gold);
            // TryFetch can return null on a pool budget limit or an absent optional prefab.
            if (actor.behavior.actorMovement != null && ResPoolForNc.instanse != null &&
                MAMI.CoreEntry.resourceMgr.GetResPrefabByLowerName(GoldPrefab) != null)
            {
                try
                {
                    mark.Native = ResPoolForNc.MobaTryFetchForActor(GoldPrefab, mark.Model.position,
                        Quaternion.identity, 1f, actor.actorInfo.sceneObj, actor.behavior.actorMovement.ActorEff);
                }
                catch (UnityException e)
                {
                    Debug.LogWarning("[Wemoba] Optional rebirth prefab unavailable: " + e.Message);
                }
            }
        }

        internal static void SyncMark(BattleActor actor, BattleActor me, bool flower)
        {
            ActorInfo info = actor.actorInfo;
            if (info.behavior == null || info.behavior.mBuffMgr == null || info.behavior.lstBuff == null) return;
            Buff buff = flower ? info.behavior.GetBuff(190001) : null;
            if (flower && (buff == null || actor.varHelper == null || actor.varHelper.GetVar("assassincoe") != 4)) return;
            if (info.IsDead() || info.attrib.bIsReborn ||
                info.sceneObj == null || !info.sceneObj.activeInHierarchy || info.sceneObjTransform == null ||
                (actor.m_HideController != null && actor.m_HideController.GetHideStateWithOutGrassDelay(me) == HiddinState.Hiddin))
                return;
            for (int id = 146040; !flower && id <= 146042; ++id)
            {
                buff = info.behavior.GetBuff(id);
                if (buff != null && !buff.IsFinished()) break;
            }
            if (buff == null || buff.IsFinished() || buff.iRestFrames <= 0 || buff.iRestFrames == int.MaxValue) return;
            Camera cam = WemobaEffectSanitizer.FrameBattleCamera();
            if (cam == null) return;
            int index = 0;
            while (index < Live.Count && (Live[index].Flower != flower || Live[index].Id != actor.ActorId || Live[index].Model != info.sceneObj.transform ||
                   Live[index].Root == null)) ++index;
            if (index == Live.Count)
            {
                if (_shaderUnavailable) return;
                Mark created = new Mark { Flower = flower };
                bool complete = false;
                try
                {
                    Create(actor, ref created);
                    if (created.Root == null) return;
                    Live.Add(created);
                    complete = true;
                }
                catch (UnityException ex)
                {
                    _shaderUnavailable = true;
                    Debug.LogWarning("[Wemoba] Rebirth mark disabled: " + ex.Message);
                    return;
                }
                finally
                {
                    if (!complete)
                    {
                        DestroyMark(created);
                        Points.Clear();
                        Colors.Clear();
                        Indices.Clear();
                    }
                }
            }
            Mark mark = Live[index];
            mark.Seen = true;
            Live[index] = mark;
            float t = Time.unscaledTime;
            if (flower)
            {
                mark.Root.transform.position = mark.Top != null ? mark.Top.position + Vector3.up :
                    info.sceneObjTransform.position + Vector3.up * 3f;
                mark.Glass.rotation = cam.transform.rotation;
                mark.Glass.localScale = Vector3.one * (1f + .045f * Mathf.Sin(t * 5f));
                return;
            }
            bool urgent = buff.iRestFrames <= 15;
            float pulse = .5f + .5f * Mathf.Sin(t * (urgent ? 24f : 5f));
            float size = 1f + (urgent ? .16f : .035f) * pulse;
            float bright = (urgent ? .66f : .84f) + (urgent ? .34f : .16f) * pulse;
            Color tint = new Color(bright, bright, bright, bright);
            if (mark.Gold.HasProperty("_TintColor")) mark.Gold.SetColor("_TintColor", tint * .64f);
            if (mark.Gold.HasProperty("_Color")) mark.Gold.SetColor("_Color", tint);
            mark.Root.transform.position = info.sceneObjTransform.position + Vector3.up*.09f;
            mark.Outer.localRotation = Quaternion.Euler(0, t*90f % 360f, 0);
            mark.Inner.localRotation = Quaternion.Euler(0, -t*135f % 360f, 0);
            mark.Outer.localScale = mark.Inner.localScale = Vector3.one * size;
            mark.Glass.localPosition = Vector3.up * (2.51f + .08f*Mathf.Sin(t*4f));
            mark.Glass.rotation = cam.transform.rotation;
            mark.Glass.localScale = Vector3.one * size;
            mark.Sand.localPosition = Vector3.down * (.075f * (t*6f % 1f));
            mark.Sand.localScale = Vector3.one * (.95f + .28f*Mathf.Sin(t*29f));
        }

        private static void DestroyMark(Mark mark)
        {
            if (mark.Native != null && ResPoolForNc.instanse != null)
            {
                PoolResItem item = ResPoolForNc.GetItem(mark.Native);
                // parentAttach refers to the topmost ancestor, not necessarily the supplied model.
                if (item != null && item.bUsing && item.effectPlayer != null &&
                    object.ReferenceEquals(item.effectPlayer.rootBind.bindPointTransform, mark.Model))
                    ResPoolForNc.Resycle(mark.Native);
            }
            if (mark.Root != null)
            {
                mark.Root.SetActive(false);
                Object.Destroy(mark.Root);
            }
            if (mark.Gold != null) Object.Destroy(mark.Gold);
        }

        internal static void EndFrame()
        {
            for (int i = Live.Count-1; i >= 0; --i)
            {
                Mark mark = Live[i];
                if (!mark.Seen)
                {
                    DestroyMark(mark);
                    Live.RemoveAt(i);
                    continue;
                }
                mark.Seen = false;
                Live[i] = mark;
            }
        }

        private static void ReleaseMeshes()
        {
            if (petals != null)
            {
                Object.Destroy(petals);
                petals = null;
            }
            if (outer != null)
            {
                Object.Destroy(outer);
                Object.Destroy(inner);
                Object.Destroy(glass);
                Object.Destroy(sand);
                outer = inner = glass = sand = null;
            }
        }

        private const BindingFlags ViewFields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static readonly FieldInfo HeadBar = typeof(UnitHeadInfo).GetField("progressBar", ViewFields);
        private static readonly FieldInfo NativeSlots = typeof(BuffListCtrl).GetField("buffs", ViewFields);
        private static readonly FieldInfo EffectObject = typeof(EffectOnActorNode).GetField("effObject", ViewFields);
        private static readonly Color Ready = new Color(1f, .82f, .22f, .97f);

        private struct Attachment
        {
            internal EffectOnActorNode Node;
            internal SkillFlowHandle Flow;
            internal BattleActorHandle Target;
        }

        private static readonly List<Attachment> Attachments = new List<Attachment>();

        internal static void QueueAttachment(EffectOnActorNode node, BattleActor clone)
        {
            if (node.graphicObjParent == "Target")
                Attachments.Add(new Attachment { Node = node, Flow = node.owner.GetHandle(), Target = BattleActorHandle.CreateHandle(clone) });
        }

        private static void MoveAttachment(Attachment item)
        {
            EffectOnActorNode node = item.Node;
            if (!item.Flow.IsValid() || node.owner != item.Flow.flow || node.bIsEnd ||
                !item.Target.IsVaild()) return;
            SkillVar target = node.GetVar("Target");
            if (target == null || target.GetActor() != item.Target.battleActor) return;
            GameObject effect = (GameObject)EffectObject.GetValue(node);
            if (effect == null || ResPoolForNc.instanse == null) return;
            PoolResItem pool = ResPoolForNc.GetItem(effect);
            if (pool == null || !pool.bUsing || pool.effectPlayer == null) return;
            GameObject parent = node.GetFirstPosRot().parent;
            if (parent != null) pool.effectPlayer.rootBind.bindPointTransform = parent.transform;
        }

        private sealed class Border
        {
            internal GameObject Root;
            internal bool Seen;
        }

        private static readonly List<Border> Borders = new List<Border>();

        private static void Edge(GameObject parent, int w, int h, float x, float y)
        {
            UITexture edge = (UITexture)NGUITools.AddChild(parent).AddComponent(typeof(UITexture));
            edge.mainTexture = Texture2D.whiteTexture;
            edge.depth = 30;
            edge.color = Ready;
            edge.width = w;
            edge.height = h;
            edge.transform.localPosition = new Vector3(x, y, 0f);
        }

        // A separate outline leaves the pooled bar's fill, grid and team color intact.
        internal static void Highlight(ActorInfo actor)
        {
            UnitHeadInfo head = actor.headInfo;
            if (head == null || head.attachedActor != actor) return;
            UIProgress3 bar = (UIProgress3)HeadBar.GetValue(head);
            if (bar == null || !bar.gameObject.activeInHierarchy || bar.progressBars.Length == 0) return;
            AnimProgress3 hp = bar.progressBars[0];
            DynamicSprite dynamicBar = hp.dynamicBg != null ? hp.dynamicBg : hp.dynamicFore;
            UIWidget sprite = hp.b;
            if (sprite == null && hp.progressBar != null) sprite = hp.progressBar.backgroundWidget;
            if (sprite == null) sprite = hp.f;
            if (dynamicBar == null && sprite == null) return;
            Transform anchor = dynamicBar != null ? dynamicBar.transform : sprite.transform;
            for (int i = 0; i < Borders.Count; ++i)
            {
                Border old = Borders[i];
                if (old.Root == null || old.Root.transform.parent != anchor) continue;
                old.Seen = true;
                return;
            }
            int w = dynamicBar != null ? Mathf.RoundToInt(dynamicBar.fWidth) : sprite.width;
            int h = dynamicBar != null ? Mathf.RoundToInt(dynamicBar.fHeight) : sprite.height;
            if (w <= 0 || h <= 0) return;
            GameObject root = NGUITools.AddChild(anchor.gameObject);
            root.name = "PassiveReady";
            if (dynamicBar == null)
                root.transform.localPosition = (sprite.localCorners[0] + sprite.localCorners[2]) * .5f;
            Edge(root, w + 4, 2, 0, h * .5f + 1);
            Edge(root, w + 4, 2, 0, -h * .5f - 1);
            Edge(root, 2, h, -w * .5f - 1, 0);
            Edge(root, 2, h, w * .5f + 1, 0);
            Borders.Add(new Border { Root = root, Seen = true });
        }

        private sealed class PassiveSlot
        {
            internal PVPBuff Item;
            internal UITexture Art;
            internal int Seconds = -1;
            internal void TextureLoaded(Texture texture) { if (Art != null) Art.mainTexture = texture; }
            internal void MaterialLoaded(Material material) { if (Art != null) Art.material = material; }
        }

        private static BuffListCtrl barList;
        private static PassiveSlot slot;
        private static List<PVPBuff> native;
        private static float nextBarScan;

        private static void RemoveSlot()
        {
            if (slot != null && slot.Item != null)
            {
                slot.Item.gameObject.SetActive(false);
                Object.Destroy(slot.Item.gameObject);
            }
            slot = null;
        }

        internal static void PassiveIcon(int role, bool rapid, int left, int duration)
        {
            if (barList == null || !barList.gameObject.activeInHierarchy)
            {
                RemoveSlot();
                native = null;
                float now = Time.realtimeSinceStartup;
                if (now < nextBarScan) return;
                nextBarScan = now + .5f;
                barList = Object.FindObjectOfType(typeof(BuffListCtrl)) as BuffListCtrl;
            }
            if (barList == null || barList.BuffItemRoot == null || barList.BuffItemPrefab == null) return;
            int id = role == 27 ? WemobaDataOverlay.GoblinIcon : WemobaDataOverlay.DecoyIcon;
            if (slot == null || slot.Item == null || slot.Item.id != id)
            {
                RemoveSlot();
                // BuffListCtrl only accepts whitelisted objective buffs. Keep a
                // sibling native slot so a passive never evicts one of those.
                GameObject go = NGUITools.AddChild(barList.BuffItemRoot, barList.BuffItemPrefab);
                PVPBuff widget = (PVPBuff)go.GetComponent(typeof(PVPBuff));
                widget.SetBuff(id);
                widget.ResetCD();
                widget.icon.enabled = false;
                UITexture icon = (UITexture)NGUITools.AddChild(go).AddComponent(typeof(UITexture));
                icon.width = widget.icon.width;
                icon.height = widget.icon.height;
                icon.depth = widget.icon.depth;
                slot = new PassiveSlot { Item = widget, Art = icon };
                BuffDescCompress desc = ActorDataBase.GetBuffDesc(id);
                HeroResMgr.LoadSkillIcon(desc.GetString(desc.szIcon), slot.TextureLoaded, slot.MaterialLoaded, true);
            }
            if (native == null) native = (List<PVPBuff>)NativeSlots.GetValue(barList);
            int count = 0;
            for (int i = 0; i < native.Count; ++i)
                if (native[i] != null && !native[i].IsFree()) ++count;
            PVPBuff item = slot.Item;
            item.transform.localPosition = new Vector3(100 - 59 * count, -165f, 0f);
            item.m_CDMask.fillAmount = left > 0 && duration > 0 ? (float)left / duration : 0f;
            item.m_CDMask.color = rapid ? Glow : Color.white;
            int seconds = (int)(((long)left + 14) / 15);
            if (slot.Seconds != seconds)
            {
                slot.Seconds = seconds;
                item.skillTriggerPointLbl.enabled = true;
                item.skillTriggerPointLbl.text = seconds == 0 ? "就绪" : seconds.ToString();
            }
            item.skillTriggerPointLbl.color = rapid || left == 0 ? Ready : Color.white;
        }

        internal static void FinishPassives(bool hud, bool ranked)
        {
            if (!ranked)
                for (int i = 0; i < Attachments.Count; ++i) MoveAttachment(Attachments[i]);
            Attachments.Clear();
            if (!hud) RemoveSlot();
            for (int i = Borders.Count - 1; i >= 0; --i)
            {
                Border border = Borders[i];
                if (border.Seen && !ranked) { border.Seen = false; continue; }
                if (border.Root != null)
                {
                    border.Root.SetActive(false);
                    Object.Destroy(border.Root);
                }
                Borders.RemoveAt(i);
            }
        }

        internal static void Clear()
        {
            FinishPassives(false, true);
            barList = null;
            native = null;
            nextBarScan = 0;
            _shaderUnavailable = false;
            for (int i = 0; i < Live.Count; ++i) DestroyMark(Live[i]);
            Live.Clear();
            ReleaseMeshes();
        }
    }
}
