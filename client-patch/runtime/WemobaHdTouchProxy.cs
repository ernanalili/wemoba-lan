using System;
using MAMI;
using Moba;
using System.IO;
using UnityEngine;

namespace WemobaLan
{
    public static partial class LanHooks
    {
        public static void AttachHdTouchProxy(ActorMovement actor)
        {
            try { WemobaHdTouchProxy.Attach(actor); }
            catch (Exception ex)
            {
                WemobaHdTouchProxy.Clear();
                Debug.LogWarning("[Wemoba] Touch proxy: " + ex.Message);
            }
        }
    }

    internal static class WemobaHdTouchProxy
    {
        private static ActorMovement target;
        private static GameObject proxy;

        internal static void Clear()
        {
            if (proxy != null)
            {
                proxy.SetActive(false);
                UnityEngine.Object.Destroy(proxy);
            }
            proxy = null;
            target = null;
        }

        internal static void Attach(ActorMovement actor)
        {
            if (!CoreEntry.m_isInHDScene || actor == null) { Clear(); return; }
            if (proxy != null && target == actor) { Tick(); return; }
            Clear();
            target = actor;
            proxy = new GameObject("WemobaTouchProxy");
            proxy.SetActive(false);
            proxy.layer = actor.gameObject.layer;
            Rigidbody body = (Rigidbody)proxy.AddComponent(typeof(Rigidbody));
            body.isKinematic = true;
            body.useGravity = false;
            CapsuleCollider cap = (CapsuleCollider)proxy.AddComponent(typeof(CapsuleCollider));
            BattleHero hero = actor.OwnerActor as BattleHero;
            int skin = hero != null ? hero.skinId : 0;
            if (actor.GetComponent(typeof(CapsuleCollider)) == null ||
                (!CopyCapsule(cap, skin) && !CopyCapsule(cap, WemobaLanDetRandom.GetDefaultSkinIdForHero(actor.actorInfo.iRole))))
            {
                cap.direction = 1;
                cap.center = Vector3.up;
                cap.radius = 0.5f;
                cap.height = 2f;
            }
            cap.isTrigger = true;
            cap.enabled = true;
            ((TouchListener)proxy.AddComponent(typeof(TouchListener))).enabled = true;
            Tick();
        }

        // Unity 4's stripped CapsuleCollider exposes setters only. Use the
        // exact serialized prefab floats, including skin-specific overrides.
        private static bool CopyCapsule(CapsuleCollider cap, int skin)
        {
            if (skin <= 0) return false;
            using (BinaryReader r = new BinaryReader(typeof(WemobaHdTouchProxy).Assembly.GetManifestResourceStream("touch.bin")))
            {
                while (r.BaseStream.Position < r.BaseStream.Length)
                {
                    if (r.ReadInt32() != skin) { r.BaseStream.Position += 24; continue; }
                    float radius = r.ReadSingle(), height = r.ReadSingle();
                    cap.direction = r.ReadInt32();
                    cap.radius = radius;
                    cap.height = height;
                    cap.center = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    return true;
                }
            }
            return false;
        }

        internal static void Tick()
        {
            if (object.ReferenceEquals(proxy, null)) return;
            if (proxy == null || target == null || !CoreEntry.m_isInHDScene) { Clear(); return; }
            bool active = target.enabled && target.gameObject.activeInHierarchy;
            if (active)
            {
                Transform t = target.transform;
                Transform visual = proxy.transform;
                visual.position = t.position;
                visual.rotation = t.rotation;
                visual.localScale = t.lossyScale;
            }
            if (proxy.activeSelf != active) proxy.SetActive(active);
        }
    }
}
