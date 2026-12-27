using System;
using System.Reflection;
using MAMI;
using UnityEngine;

namespace WemobaLan
{
    // Render-only. BattleCamera is the rig, not necessarily the Camera component.
    internal static class WemobaBattleRenderGuard
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static readonly FieldInfo Root = typeof(BattleCamera).GetField("m_cameraRoot", Fields);
        private static readonly FieldInfo HdMaterial = typeof(PostProcessChain).GetField("postProcessingMaterial", Fields);
        private static readonly FieldInfo Origin = typeof(PostProcessChain).GetField("_originRenderTexture", Fields);
        private static readonly FieldInfo HdDistort = typeof(PostProcessChain).GetField("distortRT", Fields);
        private static readonly FieldInfo HdOwner = typeof(PostProcessChainInternal).GetField("ppc", Fields);
        private static readonly FieldInfo FxOwner = typeof(DistortEffectFinal).GetField("distortEffect", Fields);

        private static BattleCamera _rig, _observedRig;
        private static Camera _observedCamera;
        private static Camera _main, _final;
        private static PostProcessChain _hd;
        private static RenderTexture _coveredTarget;
        private static PostProcessChainInternal _hdFinal;
        private static DistortEffect _fx;
        private static DistortEffectFinal _fxFinal;
        private static WeMobaPostProcessChain _legacy;
        private static string _lastResult;
        private static int _start, _next = -1, _sceneStart, _sceneNext = -1;
        private static string _reason;

        private static readonly FieldInfo[] Resources = {
            Origin, HdMaterial, typeof(PostProcessChain).GetField("bloomRT0", Fields),
            typeof(PostProcessChain).GetField("distortCameraGameObject", Fields),
            typeof(PostProcessChain).GetField("distortCamera", Fields), HdDistort
        };
        private static readonly UnityEngine.Object[] Retired = new UnityEngine.Object[Resources.Length];
        private static int _retiredAt = -1, _stableFrames, _lastFrame = -1;
        private static RenderTexture _stableTarget;
        private static readonly System.Collections.Generic.List<PostProcessChain> Direct =
            new System.Collections.Generic.List<PostProcessChain>(2);
        private static CameraEventProxy _probe;
        private static readonly CameraEventProxy.PreRenderByCamera CountRender = OnMainRender;

        // Count only actual consecutive renders. This callback never changes a camera or RT.
        private static void OnMainRender(Camera camera)
        {
            if (!_sceneReady || camera != _main || _coveredTarget == null || camera.targetTexture != _coveredTarget ||
                _hd == null || !_hd.enabled || !FinalReady() || _hdFinal == null || !_hdFinal.enabled) return;
            int frame = Time.frameCount;
            if (frame == _lastFrame) return;
            if (_lastFrame + 1 != frame || _stableTarget != _coveredTarget) _stableFrames = 0;
            _lastFrame = frame;
            _stableTarget = _coveredTarget;
            ++_stableFrames;
        }

        private static void SetProbe(CameraEventProxy probe)
        {
            if (object.ReferenceEquals(_probe, probe)) return;
            if (_probe != null) _probe.UnRegistPreRender(CountRender);
            _probe = probe;
            _stableFrames = 0;
            _stableTarget = null;
            if (_probe != null) _probe.RegistPreRender(CountRender);
        }
        private static bool _sceneReady;
        private static bool DirectOutput { get { return _hd != null && !_hd.enabled && Direct.Contains(_hd); } }

        // Called from the persistent overlay, including when the scene exits immediately after switching.
        internal static void ReleaseRetired()
        {
            if (_retiredAt < 0 || Time.frameCount == _retiredAt) return;
            RenderTexture active = RenderTexture.active;
            if (active != null && (active == Retired[0] || active == Retired[2] || active == Retired[5])) return;
            for (int i = 0; i < Retired.Length; ++i)
            {
                UnityEngine.Object resource = Retired[i];
                if (resource != null && i != 4)
                {
                    if (i == 5) RenderTexture.ReleaseTemporary((RenderTexture)resource);
                    else UnityEngine.Object.Destroy(resource);
                }
                Retired[i] = null;
            }
            _retiredAt = -1;
        }

        internal static bool HasDirectCamera { get { return Direct.Count > 0; } }

        private static void ObserveHd()
        {
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            if (!_sceneReady || (pic != 0 && pic != 2) || _hd == null || !_hd.enabled ||
                _fx != null || _legacy != null || _main == null || !_main.enabled ||
                !_main.gameObject.activeInHierarchy || _coveredTarget == null ||
                _main.targetTexture != _coveredTarget || !FinalReady() || _hdFinal == null || !_hdFinal.enabled)
            {
                _stableFrames = 0;
                return;
            }
            int now = Time.frameCount;
            if (_stableFrames < 10 || now != _lastFrame + 1 || _stableTarget != _coveredTarget ||
                now - _sceneStart < 10 || _retiredAt >= 0) return;
            _stableFrames = 0;
            if (HdFault(pic) != null) return;
            for (int i = 0; i < Resources.Length; ++i)
                if (Resources[i] == null) return;
            for (int i = 0; i < Resources.Length; ++i)
                Retired[i] = Resources[i].GetValue(_hd) as UnityEngine.Object;
            Camera helper = Retired[4] as Camera;
            if (Retired[1] == null || helper == null || helper.gameObject != Retired[3] ||
                helper.enabled || Retired[5] == null || helper.targetTexture != Retired[5])
            {
                Array.Clear(Retired, 0, Retired.Length);
                return;
            }
            try
            {
                _final.enabled = false;
                _hdFinal.enabled = false;
                _main.targetTexture = null;
                _main.enabled = true;
                helper.targetTexture = null;
                for (int i = 0; i < Resources.Length; ++i) Resources[i].SetValue(_hd, null);
                for (int i = 0; i < Resources.Length; ++i)
                    if (Resources[i].GetValue(_hd) != null) throw new InvalidOperationException("HD resource retained");
            }
            catch
            {
                for (int i = 0; i < Resources.Length; ++i) Resources[i].SetValue(_hd, Retired[i]);
                helper.targetTexture = (RenderTexture)Retired[5];
                _main.targetTexture = _coveredTarget;
                _hdFinal.enabled = true;
                _final.enabled = true;
                throw;
            }
            // OnDisable sees null for every DestroyImmediate branch. Never re-arm a
            // live chain: native OnEnable allocates and binds an unchecked target.
            _hd.enabled = false;
            _retiredAt = now;
            Direct.Add(_hd);
            SetProbe(null);
            _coveredTarget = _stableTarget = null;
            Debug.Log("[WemobaRender] HD direct");
        }

        internal static void ResetMatch()
        {
            if (_retiredAt < 0) Array.Clear(Retired, 0, Retired.Length);
            _sceneReady = false;
            _stableTarget = null;
            _stableFrames = 0;
            Direct.Clear();
            SetProbe(null);
            _rig = _observedRig = null;
            _main = _final = _observedCamera = null;
            _hd = null;
            _coveredTarget = null;
            _hdFinal = null;
            _fx = null;
            _fxFinal = null;
            _legacy = null;
            _lastResult = null;
            _next = _sceneNext = -1;
        }

        internal static void RequestCheck(string reason)
        {
            // A resize or quality callback during loading must not postpone FinishBattleAll probes.
            if (reason == "scene")
            {
                _sceneReady = true;
                _stableFrames = 0;
                _sceneStart = Time.frameCount;
                _sceneNext = _sceneStart + 4;
                return;
            }
            if (reason == "quality") _lastResult = null;
            _stableFrames = 0;
            _reason = reason;
            _start = Time.frameCount;
            _next = _start + 4;
        }

        private static int NextProbe(int start, int now)
        {
            int age = now - start;
            return age < 10 ? start + 10 : (age < 30 ? start + 30 : -1);
        }

        internal static void Tick(BattleCamera rig)
        {
            if (_retiredAt >= 0) ReleaseRetired();
            if (object.ReferenceEquals(rig, null)) return;
            bool changed = !object.ReferenceEquals(_observedRig, rig) || !object.ReferenceEquals(_observedCamera, rig.camera);
            // A camera root can be deactivated and reactivated with the same rig
            // and Camera. OnEnable then creates a new material and a new target.
            if (!changed && !object.ReferenceEquals(_coveredTarget, null) && _main != null &&
                !object.ReferenceEquals(_main.targetTexture, _coveredTarget)) changed = true;
            if (!changed && _stableFrames >= 10 && rig == BattleCamera.Instance) ObserveHd();
            if (!changed && _next < 0 && _sceneNext < 0) return;
            int now = Time.frameCount;
            bool scene = _sceneNext >= 0 && now >= _sceneNext;
            if (!changed && !scene && (_next < 0 || now < _next)) return;
            if (rig != BattleCamera.Instance) return;
            _observedRig = rig;
            _observedCamera = rig.camera;
            if (changed)
            {
                RequestCheck("camera");
                _coveredTarget = null;
                ApplyCameraQuality(rig);
                // An older scene probe must also wait for the new camera's Start.
                if (_sceneNext >= 0 && _sceneNext < _next) _sceneNext = _next;
                _lastResult = null;
                return;
            }
            if (scene) _sceneNext = NextProbe(_sceneStart, now);
            if (_next >= 0 && now >= _next) _next = NextProbe(_start, now);
            Check(rig, scene ? "scene" : _reason, false);
        }

        internal static bool ForceDirectCameraOutput(BattleCamera rig)
        {
            if (rig == null) return false;
            try { return Check(rig, "manual", true); }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaRender] manual " + ex.Message);
                return false;
            }
        }

        private static bool Bind(BattleCamera rig, bool manual)
        {
            Camera main = rig.camera;
            Transform root = Root != null ? Root.GetValue(rig) as Transform : null;
            if (root == null && main != null) root = main.transform.parent;
            if (root == null || !root.gameObject.activeInHierarchy) return false;
            if (main == null || !main.gameObject.activeInHierarchy || !main.transform.IsChildOf(root))
            {
                Transform node = root.Find("Camera_Battle_main");
                if (node == null || !node.gameObject.activeInHierarchy) return false;
                main = node.GetComponent(typeof(Camera)) as Camera;
                if (main == null) return false;
                if (manual) rig.camera = main;
            }
            if (_main == main && _rig == rig && _final != null && _final.transform.IsChildOf(root)) return true;
            _rig = rig;
            _main = main;
            _hd = main.GetComponent(typeof(PostProcessChain)) as PostProcessChain;
            _fx = main.GetComponent(typeof(DistortEffect)) as DistortEffect;
            _legacy = main.GetComponent(typeof(WeMobaPostProcessChain)) as WeMobaPostProcessChain;
            _final = null;
            // Never search the entire rig: Bigmap has another CameraFinal in the inactive root.
            Component[] cameras = root.gameObject.GetComponentsInChildren(typeof(Camera), true);
            for (int i = 0; i < cameras.Length; i++)
            {
                Camera candidate = cameras[i] as Camera;
                if (candidate == null || candidate == main) continue;
                if (candidate.name != "CameraFinal" &&
                    candidate.GetComponent(typeof(PostProcessChainInternal)) == null &&
                    candidate.GetComponent(typeof(DistortEffectFinal)) == null) continue;
                _final = candidate;
                if (candidate.gameObject.activeInHierarchy) break;
            }
            _hdFinal = _final == null ? null : _final.GetComponent(typeof(PostProcessChainInternal)) as PostProcessChainInternal;
            _fxFinal = _final == null ? null : _final.GetComponent(typeof(DistortEffectFinal)) as DistortEffectFinal;
            return true;
        }

        private static RenderTexture HdTexture()
        {
            return _hd != null && Origin != null ? Origin.GetValue(_hd) as RenderTexture : null;
        }

        private static bool Supported(Shader shader)
        {
            return SystemInfo.supportsImageEffects && shader != null && shader.isSupported;
        }

        private static bool FinalReady()
        {
            return _final != null && _final.gameObject.activeInHierarchy && _final.enabled && _final.targetTexture == null;
        }

        // Use the stock composite until the owned chain has rendered ten stable frames.
        internal static bool ApplyCameraQuality(BattleCamera rig)
        {
            SetProbe(null);
            if (rig == null || !Bind(rig, false)) return false;
            _coveredTarget = null;
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            if (_hd == null)
            {
                // Non-5v5 can use DistortEffect even on an HD map. Its native
                // LodDistortChange tears down or reallocates both camera targets.
                // Keep direct output direct until load. For an active chain the
                // shader's black default gives a zero UV offset, including GLES3.
                if (_fx == null || !CoreEntry.m_isInHDScene) return true;
                if (!_fx.enabled) return pic != 3;
                if (_fx.distortRenderTexture == null || _fx.cameraRenderTexture == null ||
                    _main.targetTexture != _fx.cameraRenderTexture || !FinalReady()) return false;
                _fx.compositeMaterial.SetTexture("_DistortTex", pic == 3 ? _fx.distortRenderTexture : null);
                _fx.enableDistort = pic == 3;
                return true;
            }
            if (DirectOutput) return pic == 0 || pic == 2;
            if (!_hd.enabled) return false;
            bool bloom = pic == 1 || pic == 3;
            if (!bloom)
            {
                // Both GLES BLOOM_OFF variants still sample _CoverTex (default
                // opaque white). The stock script binds it only inside fastBloom.
                Material mat = HdMaterial == null ? null : HdMaterial.GetValue(_hd) as Material;
                if (mat == null || _hd.coverTex == null)
                {
                    _hd.fastBloom = true;
                    return false;
                }
                mat.SetTexture("_CoverTex", _hd.coverTex);
                _coveredTarget = _main.targetTexture;
                if (_coveredTarget != null) SetProbe(rig.eventProxy);
            }
            _hd.bloomBlurIterations = pic == 3 ? 3 : 1;
            _hd.toneMapping = pic != 2;
            _hd.fastBloom = bloom;
            // Never broadcast a live target change on a legacy DistortEffect rig.
            // The HD helper itself always CopyFrom/Render()s, regardless of this LOD.
            LODManager lod = LODManager.Instance;
            if (_fx == null && lod != null)
                lod.SetLod(LOD_TYPE.DISTORT, pic == 3 ? LOD_STATE.ENABLE : LOD_STATE.DISABLE);
            return true;
        }

        private static string HdFault(int pic)
        {
            if (!_main.enabled || !_hd.enabled || !Supported(_hd.postProcessingShader)) return "hd-support";
            if (!FinalReady() || _hdFinal == null || !_hdFinal.enabled || HdOwner == null ||
                !object.ReferenceEquals(HdOwner.GetValue(_hdFinal), _hd)) return "hd-final";
            if (_hd.fastBloom != (pic == 1 || pic == 3) || _hd.toneMapping != (pic != 2) ||
                (_hd.fastBloom && _hd.bloomBlurIterations != (pic == 3 ? 3 : 1))) return "hd-tier";
            if (_fx == null && LODManager.Instance != null && LODManager.Instance.GetLod(LOD_TYPE.DISTORT) !=
                (pic == 3 ? LOD_STATE.ENABLE : LOD_STATE.DISABLE)) return "hd-distort-lod";
            RenderTexture rt = HdTexture();
            if (rt == null || _main.targetTexture != rt) return "hd-target";
            return rt.width != Screen.width || rt.height != Screen.height ? "hd-size" : null;
        }

        private static string FxFault(int pic)
        {
            if (!Supported(_fx.compositeShader)) return "fx-support";
            if (!_fx.enabled && _main.enabled && _main.targetTexture == null &&
                (_final == null || !_final.enabled)) return null; // Native LOD already chose direct output.
            if (!_main.enabled || !_fx.enabled || !FinalReady() || _fxFinal == null || !_fxFinal.enabled ||
                _fx.finalCam != _final || _fx.finalDistort != _fxFinal || FxOwner == null ||
                !object.ReferenceEquals(FxOwner.GetValue(_fxFinal), _fx)) return "fx-final";
            RenderTexture rt = _fx.cameraRenderTexture;
            LODManager lod = LODManager.Instance;
            if (rt == null || rt != _main.targetTexture || _fx.distortRenderTexture == null || lod == null)
                return "fx-target";
            if (CoreEntry.m_isInHDScene && _fx.enableDistort != (pic == 3)) return "fx-tier";
            Vector2 size = lod.GetCameraRenderTextureSize(_main);
            Vector2 distort = lod.GetDistortTexSize();
            return rt.width != (int)size.x || rt.height != (int)size.y ||
                _fx.distortRenderTexture.width != (int)distort.x ||
                _fx.distortRenderTexture.height != (int)distort.y ? "fx-size" : null;
        }

        private static bool Check(BattleCamera rig, string reason, bool manual)
        {
            if (!Bind(rig, manual))
            {
                if (manual || (_lastResult == null && _next < 0 && _sceneNext < 0))
                    Debug.LogWarning("[WemobaRender] " + reason + " no active camera root");
                return false;
            }
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            string fault = null;
            try
            {
                if (manual) fault = "manual";
                else if (_hd != null)
                {
                    fault = DirectOutput ? "direct" : HdFault(pic);
                    if (fault == "hd-tier" && ApplyCameraQuality(rig)) fault = HdFault(pic);
                }
                else if (_fx != null)
                {
                    fault = FxFault(pic);
                    if (fault == "fx-tier" && ApplyCameraQuality(rig)) fault = FxFault(pic);
                }
                else if (_legacy != null && _legacy.enabled &&
                    (!Supported(_legacy.distortShader) || !Supported(_legacy.outlineShader) ||
                     _legacy.finalRT == null || _main.targetTexture != _legacy.finalRT)) fault = "legacy";
                else if (!_main.enabled) fault = "disabled";
            }
            catch (Exception ex) { fault = ex.GetType().Name; }

            // Manual recovery must obey the same ownership and stability checks.
            if (manual && _hd != null && _main == rig.camera) ObserveHd();
            else if (manual && _fx == null && _legacy == null && _main.targetTexture == null)
                _main.enabled = true;
            string result = fault ?? "ok";
            if (manual || result != _lastResult)
            {
                _lastResult = result;
                Debug.Log("[WemobaRender] " + reason + " pic=" + pic + " " + Screen.width + "x" + Screen.height +
                    " pipe=" + (_hd != null ? "hd" : _fx != null ? "fx" : _legacy != null ? "legacy" : "plain") +
                    (_hd == null ? (_fx == null ? "" : " distort=" + (_fx.enabled && _fx.enableDistort)) : " blurPasses=" + (_hd.fastBloom ? 2 * _hd.bloomBlurIterations : 0) +
                        " tone=" + _hd.toneMapping) +
                    " result=" + result + " screen=" + (_main.targetTexture == null));
            }
            return _main.enabled && _main.targetTexture == null;
        }
    }
}
