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

        private static bool DirectOutput { get { return _hd != null && _main != null && _main.targetTexture == null; } }
        internal static bool HasDirectCamera { get { return DirectOutput; } }

        internal static void ResetMatch()
        {
            WemobaBattleResolution.Reset();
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
                _sceneStart = Time.frameCount;
                _sceneNext = _sceneStart + 4;
                return;
            }
            if (reason == "quality") _lastResult = null;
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
            if (object.ReferenceEquals(rig, null)) return;
            bool changed = !object.ReferenceEquals(_observedRig, rig) || !object.ReferenceEquals(_observedCamera, rig.camera);
            // A camera root can be deactivated and reactivated with the same rig
            // and Camera. OnEnable then creates a new material and a new target.
            if (!changed && !object.ReferenceEquals(_coveredTarget, null) && _main != null &&
                !object.ReferenceEquals(_main.targetTexture, _coveredTarget)) changed = true;
            if (rig != BattleCamera.Instance) return;
            if (changed) Bind(rig, false);
            WemobaBattleResolution.TickPlain(_hd == null && (_legacy == null || !_legacy.enabled) &&
                (_fx == null || !_fx.enabled) ? rig.camera : null);
            if (!changed && _next < 0 && _sceneNext < 0) return;
            int now = Time.frameCount;
            bool scene = _sceneNext >= 0 && now >= _sceneNext;
            if (!changed && !scene && (_next < 0 || now < _next)) return;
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

        private static bool Supported(Shader shader)
        {
            return SystemInfo.supportsImageEffects && shader != null && shader.isSupported;
        }

        private static bool FinalReady()
        {
            return _final != null && _final.gameObject.activeInHierarchy && _final.enabled && _final.targetTexture == null;
        }

        internal static bool ApplyCameraQuality(BattleCamera rig)
        {
            if (rig == null || !Bind(rig, false)) return false;
            _coveredTarget = null;
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            if (_hd == null)
            {
                if (_fx == null || _legacy != null) return true;
                // SD final and our scaled pass must never own the target together.
                LODManager manager = LODManager.Instance;
                LOD_STATE wanted = pic == 3 ? LOD_STATE.ENABLE : LOD_STATE.DISABLE;
                if (manager != null && manager.GetLod(LOD_TYPE.DISTORT) != wanted &&
                    _fx.finalCam != null && _fx.finalDistort != null && (pic != 3 || Supported(_fx.compositeShader)))
                {
                    WemobaBattleResolution.TickPlain(null);
                    // Start can be deferred until the next Update when enabling
                    // from LateUpdate. Bind the stock final before its first draw.
                    if (pic == 3 && FxOwner != null) FxOwner.SetValue(_fx.finalDistort, _fx);
                    manager.SetLod(LOD_TYPE.DISTORT, wanted);
                    if (!_fx.enabled) WemobaBattleResolution.TickPlain(_main);
                }
                if (!_fx.enabled) return pic != 3;
                if (_fx.distortRenderTexture == null || _fx.cameraRenderTexture == null ||
                    _main.targetTexture != _fx.cameraRenderTexture || !FinalReady()) return false;
                if (pic == 3) _fx.compositeMaterial.SetTexture("_DistortTex", _fx.distortRenderTexture);
                _fx.enableDistort = pic == 3;
                return true;
            }
            if (!_hd.enabled) return false;
            if (_hdFinal != null && _hd._cameraInternal == null) _hd._cameraInternal = _hdFinal;
            WemobaBattleResolution.UpdateChain(_hd);
            WemobaBattleResolution.Configure(_hd);
            _coveredTarget = _main.targetTexture;
            bool bloom = pic == 1 || pic == 3;
            _hd.bloomBlurIterations = pic == 3 ? 3 : 1;
            _hd.toneMapping = pic != 2;
            _hd.fastBloom = bloom;
            // Never broadcast a live target change on a legacy DistortEffect rig.
            LODManager lod = LODManager.Instance;
            if (_fx == null && lod != null)
                lod.SetLod(LOD_TYPE.DISTORT, pic == 3 ? LOD_STATE.ENABLE : LOD_STATE.DISABLE);
            return true;
        }

        private static string HdFault(int pic)
        {
            if (!_main.enabled || !_hd.enabled || (!WemobaBattleResolution.Low(pic) && !Supported(_hd.postProcessingShader))) return "hd-support";
            if (!FinalReady() || _hdFinal == null || !_hdFinal.enabled ||
                !object.ReferenceEquals(_hdFinal.ppc, _hd)) return "hd-final";
            if (_hd.fastBloom != (pic == 1 || pic == 3) || _hd.toneMapping != (pic != 2) ||
                (_hd.fastBloom && _hd.bloomBlurIterations != (pic == 3 ? 3 : 1))) return "hd-tier";
            if (_fx == null && LODManager.Instance != null && LODManager.Instance.GetLod(LOD_TYPE.DISTORT) !=
                (pic == 3 ? LOD_STATE.ENABLE : LOD_STATE.DISABLE)) return "hd-distort-lod";
            RenderTexture rt = _hd._originRenderTexture;
            if (rt == null || _main.targetTexture != rt) return "hd-target";
            return rt.width != WemobaBattleResolution.Dimension(Screen.width, pic) ||
                   rt.height != WemobaBattleResolution.Dimension(Screen.height, pic) ? "hd-size" : null;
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
                else if (_hd == null && _main.targetTexture != null && (_fx == null || !_fx.enabled) &&
                         (_legacy == null || !_legacy.enabled)) fault = "scaled";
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

            if (manual && _main == rig.camera && (_hd != null || (_legacy == null && (_fx == null || !_fx.enabled))))
                WemobaBattleResolution.Direct(_main, _hd);
            else if (manual && _fx == null && _legacy == null && _main.targetTexture == null)
                _main.enabled = true;
            string result = fault ?? "ok";
            if (manual || result != _lastResult)
            {
                _lastResult = result;
                RenderTexture target = _main.targetTexture;
                Debug.Log("[WemobaRender] " + reason + " pic=" + pic + " " + Screen.width + "x" + Screen.height +
                    " pipe=" + (_hd != null ? "hd" : _fx != null ? "fx" : _legacy != null ? "legacy" : "plain") +
                    (_hd == null ? (_fx == null ? "" : " distort=" + (_fx.enabled && _fx.enableDistort)) : " blurPasses=" + (_hd.fastBloom ? 2 * _hd.bloomBlurIterations : 0) +
                        " tone=" + _hd.toneMapping) +
                    " result=" + result + " screen=" + (target == null) +
                    (target == null ? "" : " rt=" + target.width + "x" + target.height));
            }
            return _main.enabled && _main.targetTexture == null;
        }
    }
}
