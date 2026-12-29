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

        internal static readonly bool IsKirin = DetectKirin();

        private static bool DetectKirin()
        {
            string gpu = SystemInfo.graphicsDeviceName ?? string.Empty;
            string model = SystemInfo.deviceModel ?? string.Empty;
            return gpu.IndexOf("maleoon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                gpu.IndexOf("kirin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                model.IndexOf("kirin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                model.IndexOf("mate 60", StringComparison.OrdinalIgnoreCase) >= 0 ||
                model.IndexOf("BRA-AL00", StringComparison.OrdinalIgnoreCase) >= 0 ||
                model.IndexOf("ALN-AL", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool KirinHigh(int pic) { return IsKirin && (pic == 1 || pic == 3); }
        internal static bool DirectHigh(int pic) { return !IsKirin && (pic == 1 || pic == 3); }
        internal static bool Scaled(int pic) { return Low(pic) || KirinHigh(pic); }

        internal static float ScaleForTier(int pic)
        {
            int shortEdge = Screen.width < Screen.height ? Screen.width : Screen.height;
            if (shortEdge <= 0) return 1f;
            if (KirinHigh(pic)) return Mathf.Min(1f, (pic == 1 ? 760f : 900f) / shortEdge);
            if (pic == 2)
            {
                // 省电 (Low): visibly softer low-res (~45% scale, capped at 480p short edge)
                float s = 0.45f;
                if (shortEdge * s > 480f) s = 480f / shortEdge;
                return s;
            }
            if (pic == 0)
            {
                // 流畅 (Mid): balanced mid-res (~62% scale, capped at 680p short edge)
                float s = 0.62f;
                if (shortEdge * s > 680f) s = 680f / shortEdge;
                return s;
            }
            return 1f;
        }

        internal static int Dimension(int pixels, int pic)
        {
            float s = ScaleForTier(pic);
            if (s >= 0.999f) return pixels;
            int scaled = Mathf.RoundToInt(pixels * s);
            return scaled < 4 ? 4 : scaled;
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
                // Unity 4.6 defaults to one sample. The shipped API strips set_antiAliasing.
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
            // The frozen OnEnable prefix owns both tiers. Never re-enter
            // native OnEnable from Update while a previous target is bound.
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

        internal static void PrepareFinal(Camera main, Camera output)
        {
            // Both final components blit in OnPreRender. A subsequent clear
            // or scene draw on this camera would erase the completed frame.
            output.clearFlags = CameraClearFlags.Nothing;
            output.cullingMask = 0;
            if (output.depth <= main.depth) output.depth = main.depth + 0.01f;
        }

        private static bool PrepareMaterial(PostProcessChain chain)
        {
            if (chain.postProcessingShader == null)
                chain.postProcessingShader = Shader.Find("Hidden/PostProcessChain");
            if (!SystemInfo.supportsImageEffects || chain.postProcessingShader == null ||
                !chain.postProcessingShader.isSupported) return false;
            if (chain.postProcessingMaterial == null)
            {
                chain.postProcessingMaterial = new Material(chain.postProcessingShader);
                chain.postProcessingMaterial.hideFlags = HideFlags.HideAndDontSave;
            }
            return chain.postProcessingMaterial.shader == chain.postProcessingShader;
        }

        public static void Configure(PostProcessChain chain)
        {
            Camera main = chain._cameraSelf;
            if (main == null) return;
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            bool low = Scaled(pic);
            bool directHigh = DirectHigh(pic);
            PostProcessChainInternal final = FindFinal(chain);
            Camera output = final == null ? null : final.camera;
            bool ready = !directHigh && chain.enabled && output != null && output != main &&
                         output.gameObject.activeInHierarchy && output.targetTexture == null;
            int w = Dimension(Screen.width, pic), h = Dimension(Screen.height, pic);
            RenderTexture old = chain._originRenderTexture;
            RenderTexture next = null;
            if (ready && main != forced && w >= 4 && h >= 4 && (low || PrepareMaterial(chain)))
            {
                if (old != null && old.width == w && old.height == h && old.Create()) next = old;
                else next = Allocate(w, h, low ? 16 : 24);
            }
            ReleaseDistort(chain);
            chain.toneMapping = pic == 4;
            chain.bloomBlurIterations = pic == 4 ? 3 : 1;
            if (chain.bloomRT0 != null && (old != next || low || directHigh || next == null))
            {
                Object.Destroy(chain.bloomRT0);
                chain.bloomRT0 = null;
            }
            // The stock bloom pass creates an unchecked RT during the final
            // draw. Preflight it now; a failed allocation still permits blit.
            if (pic == 4 && next != null && chain.bloomRT0 == null)
                chain.bloomRT0 = Allocate(w / 4, h / 4, 0);
            chain.fastBloom = pic == 4 && chain.bloomRT0 != null;

            // Commit only a complete main -> RT -> final pair, otherwise keep direct output.
            if (output != null && output != main)
            {
                final.ppc = chain;
                final.enabled = next != null;
                if (next != null) PrepareFinal(main, output);
                output.enabled = next != null;
            }
            chain._width = w;
            chain._height = h;
            chain._originRenderTexture = next;
            main.targetTexture = next;
            if (next != null && (low || next.width != Screen.width || next.height != Screen.height)) scaledCamera = main;
            else if (main == scaledCamera) scaledCamera = null;
            if (old != null && old != next) Object.Destroy(old);
        }

        public static void UpdateChain(PostProcessChain chain)
        {
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            PostProcessChainInternal final = chain._cameraInternal;
            Camera output = final == null ? null : final.camera;
            Camera main = chain._cameraSelf;
            if (main == null) return;
            if (DirectHigh(pic))
            {
                if (chain._originRenderTexture != null || main.targetTexture != null ||
                    (output != null && output.enabled) || (final != null && final.enabled))
                    Configure(chain);
                return;
            }
            if (chain._width != Dimension(Screen.width, pic) || chain._height != Dimension(Screen.height, pic) ||
                main.targetTexture != chain._originRenderTexture ||
                (chain._originRenderTexture != null && (output == null || !final.enabled || final.ppc != chain ||
                 !output.isActiveAndEnabled || output.targetTexture != null || output.depth <= main.depth ||
                 (!Scaled(pic) && chain.postProcessingMaterial == null))))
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
            if (pic == 4 && chain.postProcessingMaterial != null)
            {
                // Native OnPreRender releases last frame's temporary texture.
                if (chain.distortCamera != null) chain.distortCamera.targetTexture = null;
                return false;
            }
            ReleaseDistort(chain);
            return true;
        }

        public static bool BlitLow(PostProcessChain chain, RenderTexture dest)
        {
            if (chain._originRenderTexture == null) return true;
            if (WemobaGraphicsQuality.GetPictureToggle() == 4 && chain.postProcessingMaterial != null &&
                chain.postProcessingShader != null && chain.postProcessingShader.isSupported &&
                chain.fastBloom && chain.bloomRT0 != null)
            {
                // Stock PostProcess binds coverTex itself. Only OnPreRender binds
                // _DistortTex, which may still reference a released temporary RT.
                if (chain.distortRT == null)
                {
                    if (black == null)
                    {
                        black = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                        black.SetPixel(0, 0, new Color(0, 0, 0, 0));
                        black.Apply(false, true);
                    }
                    chain.postProcessingMaterial.SetTexture("_DistortTex", black);
                }
                return false;
            }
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

        internal static bool OwnsPlain(Camera main)
        {
            return plainOwner == main && plainTarget != null && main.targetTexture == plainTarget &&
                   plainFinal != null && plainFinal.isActiveAndEnabled && plainFinal.targetTexture == null;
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
            if (!Scaled(pic) || main == null || main == forced || !main.isActiveAndEnabled ||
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

        internal static void Direct(Camera main, PostProcessChain chain, bool manual)
        {
            forced = main;
            ClearPlain();
            if (chain != null) Configure(chain);
            main.targetTexture = null;
            main.enabled = true;
            if (!manual) forced = null;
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
