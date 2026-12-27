using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace WemobaLan
{
    public static class WemobaBattleResolution
    {
        private static Texture2D black;
        private static Camera scaledCamera, plainOwner, plainFinal, forced;
        private static RenderTexture plainTarget;
        private static int plainWidth, plainHeight, plainPic = -1;

        internal static bool Low(int pic) { return pic == 0 || pic == 2; }

        internal static int Dimension(int pixels, int pic)
        {
            if (!Low(pic)) return pixels;
            // Scale the battle camera even on 720p/1080p screens. NGUI stays native.
            return Mathf.RoundToInt(pixels * (pic == 2 ? 0.65f : 0.75f));
        }

        // Use normalized viewport coordinates for our RT only. The UI cameras
        // and stock projection (including non-battle gestures) remain untouched.
        private static Vector3 Viewport(Vector3 p)
        {
            p.x /= Screen.width;
            p.y /= Screen.height;
            return p;
        }

        public static Vector3 WorldToScreenPoint(Camera cam, Vector3 p)
        {
            if (!object.ReferenceEquals(cam, scaledCamera)) return cam.WorldToScreenPoint(p);
            Vector3 v = cam.WorldToViewportPoint(p);
            v.x *= Screen.width;
            v.y *= Screen.height;
            return v;
        }

        public static Vector3 ScreenToWorldPoint(Camera cam, Vector3 p)
        {
            return object.ReferenceEquals(cam, scaledCamera) ? cam.ViewportToWorldPoint(Viewport(p)) : cam.ScreenToWorldPoint(p);
        }

        public static Ray ScreenPointToRay(Camera cam, Vector3 p)
        {
            return object.ReferenceEquals(cam, scaledCamera) ? cam.ViewportPointToRay(Viewport(p)) : cam.ScreenPointToRay(p);
        }

        private static RenderTexture Allocate(int width, int height, int depth)
        {
            RenderTexture next = null;
            try
            {
                next = new RenderTexture(width, height, depth, RenderTextureFormat.Default);
                next.useMipMap = false;
                next.filterMode = FilterMode.Bilinear;
                next.anisoLevel = 1;
                next.hideFlags = HideFlags.HideAndDontSave;
                if (next.Create()) return next;
            }
            catch (Exception e) { Debug.LogWarning("[WemobaRender] RT " + e.Message); }
            if (next != null) Object.Destroy(next);
            return null;
        }

        public static bool EnableLow(PostProcessChain chain)
        {
            if (!Low(WemobaGraphicsQuality.GetPictureToggle())) return false;
            chain._cameraSelf = chain.camera;
            Configure(chain);
            return true;
        }

        private static PostProcessChainInternal FindFinal(PostProcessChain chain)
        {
            if (chain._cameraInternal != null) return chain._cameraInternal;
            // The shipped CameraFinal is a direct child of Camera_Battle_main.
            // Looking up the child also excludes Bigmap's other camera root.
            Transform child = chain.transform.Find("CameraFinal");
            if (child != null)
                chain._cameraInternal = child.GetComponent(typeof(PostProcessChainInternal)) as PostProcessChainInternal;
            return chain._cameraInternal;
        }

        public static void StartFinal(PostProcessChainInternal final)
        {
            // Camera.main may still refer to the previous rig while loading.
            Transform parent = final.transform.parent;
            if (final.ppc == null && parent != null)
                final.ppc = parent.GetComponent(typeof(PostProcessChain)) as PostProcessChain;
            if (final.ppc == null || !final.ppc.enabled || final.ppc._originRenderTexture == null)
            {
                final.camera.enabled = false;
                final.enabled = false;
            }
        }

        public static void Configure(PostProcessChain chain)
        {
            Camera main = chain._cameraSelf;
            if (main == null) return;
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            bool low = Low(pic);
            PostProcessChainInternal final = FindFinal(chain);
            bool ready = final != null && final.gameObject.activeInHierarchy && final.camera != null &&
                         final.camera != main && final.camera.targetTexture == null;
            int w = Dimension(Screen.width, pic), h = Dimension(Screen.height, pic);
            RenderTexture old = chain._originRenderTexture;
            RenderTexture next = null;
            if (ready && main != forced && w > 0 && h > 0 && (low || chain.postProcessingMaterial != null))
                next = old != null && old.width == w && old.height == h ? old : Allocate(w, h, low ? 16 : 24);

            // Commit only a complete main -> RT -> final pair, otherwise keep direct output.
            if (final != null && final.camera != null && final.camera != main)
            {
                final.ppc = chain;
                final.enabled = next != null;
                final.camera.enabled = next != null;
            }
            chain._width = w;
            chain._height = h;
            chain._originRenderTexture = next;
            main.targetTexture = next;
            if (low && next != null) scaledCamera = main;
            else if (main == scaledCamera) scaledCamera = null;
            if (old != null && old != next) Object.Destroy(old);
            if (chain.bloomRT0 != null && (old != next || low))
            {
                Object.Destroy(chain.bloomRT0);
                chain.bloomRT0 = null;
            }
        }

        public static void UpdateChain(PostProcessChain chain)
        {
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            if (!Low(pic) && chain.postProcessingMaterial == null && chain._cameraSelf != forced)
            {
                chain.OnEnable();
                return;
            }
            PostProcessChainInternal final = chain._cameraInternal;
            Camera output = final == null ? null : final.camera;
            if (chain._width != Dimension(Screen.width, pic) || chain._height != Dimension(Screen.height, pic) ||
                (chain._originRenderTexture != null && (output == null || !final.enabled ||
                 !output.isActiveAndEnabled || output.targetTexture != null)))
                Configure(chain);
        }

        private static void ReleaseDistort(PostProcessChain chain)
        {
            if (chain.distortRT == null) return;
            if (chain.distortCamera != null) chain.distortCamera.targetTexture = null;
            RenderTexture.ReleaseTemporary(chain.distortRT);
            chain.distortRT = null;
        }

        public static bool SkipDistort(PostProcessChain chain)
        {
            if (chain._originRenderTexture == null)
            {
                ReleaseDistort(chain);
                return true;
            }
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            if (pic == 3) return false;
            ReleaseDistort(chain);
            if (pic == 1 && chain.postProcessingMaterial != null)
            {
                if (black == null)
                {
                    black = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                    black.SetPixel(0, 0, new Color(0, 0, 0, 0));
                    black.Apply(false, true);
                }
                chain.postProcessingMaterial.SetTexture("_DistortTex", black);
            }
            return true;
        }

        public static bool BlitLow(PostProcessChain chain, RenderTexture dest)
        {
            if (chain._originRenderTexture == null) return true;
            if (!Low(WemobaGraphicsQuality.GetPictureToggle()) && chain.postProcessingMaterial != null) return false;
            Graphics.Blit(chain._originRenderTexture, dest);
            return true;
        }

        public static void DisableChain(PostProcessChain chain)
        {
            if (chain._cameraInternal != null && chain._cameraInternal.ppc == chain)
            {
                chain._cameraInternal.enabled = false;
                if (chain._cameraInternal.camera != null) chain._cameraInternal.camera.enabled = false;
            }
            if (chain._cameraSelf != null && chain._cameraSelf.targetTexture == chain._originRenderTexture)
                chain._cameraSelf.targetTexture = null;
            if (scaledCamera == chain._cameraSelf) scaledCamera = null;
            ReleaseDistort(chain);
            if (chain._originRenderTexture != null) Object.Destroy(chain._originRenderTexture);
            if (chain.bloomRT0 != null) Object.Destroy(chain.bloomRT0);
            if (chain.postProcessingMaterial != null) Object.Destroy(chain.postProcessingMaterial);
            if (chain.distortCameraGameObject != null) Object.Destroy(chain.distortCameraGameObject);
            chain._originRenderTexture = chain.bloomRT0 = null;
            chain.postProcessingMaterial = null;
            chain.distortCameraGameObject = null;
            chain.distortCamera = null;
        }

        // SD scenes often have no PostProcessChain. Reuse the shipped camera
        // event proxy as a zero-culling final pass before the native NGUI camera.
        private static void BlitPlain(Camera camera)
        {
            if (camera == plainFinal && plainTarget != null && plainOwner != null &&
                plainOwner.targetTexture == plainTarget) Graphics.Blit(plainTarget, null);
        }

        private static void ClearPlain()
        {
            if (plainOwner != null && plainOwner.targetTexture == plainTarget) plainOwner.targetTexture = null;
            if (scaledCamera == plainOwner) scaledCamera = null;
            if (plainFinal != null)
            {
                plainFinal.enabled = false;
                Object.Destroy(plainFinal.gameObject);
            }
            if (plainTarget != null) Object.Destroy(plainTarget);
            plainFinal = plainOwner = null;
            plainTarget = null;
            plainPic = -1;
        }

        internal static void TickPlain(Camera main)
        {
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            if (!Low(pic) || main == null || main == forced || !main.isActiveAndEnabled ||
                Screen.width <= 0 || Screen.height <= 0)
            {
                if (plainPic >= 0) ClearPlain();
                return;
            }
            if (plainOwner == main && plainWidth == Screen.width && plainHeight == Screen.height && plainPic == pic &&
                main.targetTexture == plainTarget && (plainTarget == null ||
                (plainFinal != null && plainFinal.isActiveAndEnabled && plainFinal.targetTexture == null))) return;
            ClearPlain();
            if (main.targetTexture != null) return;
            plainOwner = main;
            plainPic = pic;
            plainWidth = Screen.width;
            plainHeight = Screen.height;
            plainTarget = Allocate(Dimension(plainWidth, pic), Dimension(plainHeight, pic), 16);
            if (plainTarget == null) return;
            GameObject go = null;
            try
            {
                go = new GameObject("__WemobaScaledFinal__");
                go.transform.parent = main.transform;
                plainFinal = (Camera)go.AddComponent(typeof(Camera));
                plainFinal.enabled = false;
                plainFinal.clearFlags = CameraClearFlags.Nothing;
                plainFinal.cullingMask = 0;
                plainFinal.depth = main.depth + 0.01f;
                CameraEventProxy proxy = (CameraEventProxy)go.AddComponent(typeof(CameraEventProxy));
                proxy.RegistPreRender(BlitPlain);
                plainFinal.enabled = true;
                main.targetTexture = plainTarget;
                scaledCamera = main;
            }
            catch
            {
                if (plainFinal == null && go != null) Object.Destroy(go);
                ClearPlain();
                throw;
            }
        }

        internal static void Direct(Camera main, PostProcessChain chain)
        {
            forced = main;
            ClearPlain();
            if (chain != null) Configure(chain);
            main.enabled = true;
        }

        internal static void Reset()
        {
            ClearPlain();
            forced = scaledCamera = null;
            if (black != null) Object.Destroy(black);
            black = null;
        }
    }
}
