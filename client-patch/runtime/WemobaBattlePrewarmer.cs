using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Zero-desync first-match cold-start prewarmer (Unity 4.7 / Mono 2.0 compatible, 0 generic MethodSpec).
    /// Runs under the Loading screen before battle reveal:
    /// 1) NGUI dynamic font glyph pre-bake (fixes GameType.SINGLE omitting PreparePVPText())
    /// 2) RAM-gated Boehm GC working-set pre-expansion (once per process)
    /// 3) Time-budgeted Mono 2.0 JIT precompilation of hot combat/AI runtime types (once per process)
    /// 4) Shader.WarmupAllShaders() + 16x16 offscreen glLinkProgram compile for pooled materials
    /// </summary>
    public static class WemobaBattlePrewarmer
    {
        private static bool _jitWarmedOnce = false;
        private static bool _gcHeapWarmedOnce = false;
        private static bool _shadersWarmedOnce = false;
        private static bool _fontWarmedOnce = false;
        private static int _lastWarmBattleHash = 0;

        private static bool _prepareMethodLookedUp = false;
        private static MethodInfo _prepareMethodInfo = null;

        private static readonly string[] BattleGlyphSeedStrings = new string[]
        {
            "0123456789%.+-:,/()[]smkK ",
            "大杀特杀", "主宰比赛", "超神", "双杀", "三杀", "四杀", "五杀",
            "第一滴血", "终结", "团灭", "我方士兵已强化", "上路", "中路", "下路",
            "敌方", "我方", "即将刷新攻城炮车", "暴击", "法术", "物理", "金币",
            "防御塔已被摧毁", "水晶", "小龙", "大龙", "复活", "投降", "胜利", "失败"
        };

        private static readonly string[] JitHotTypeNames = new string[]
        {
            "WemobaLan.WemobaSmartAiV2",
            "WemobaLan.WemobaAiSkillAndSummoner",
            "WemobaLan.WemobaAiMacroAndBuild",
            "WemobaLan.WemobaAiVisionAndDodge",
            "WemobaLan.WemobaLanDeterministicMoveAgent",
            "WemobaLan.WemobaHeroFixes",
            "WemobaLan.WemobaSuperCreepSystem",
            "WemobaLan.WemobaSurrenderAndModeRules"
        };

        public static void RunPrewarmUnderLoading(Battle battle)
        {
            if (battle == null)
            {
                return;
            }
            int battleHash = battle.GetHashCode();
            if (battleHash == _lastWarmBattleHash)
            {
                return;
            }
            _lastWarmBattleHash = battleHash;

            float tAll0 = Time.realtimeSinceStartup;
            float tFont = WarmBattleDynamicFontOnce();
            float tHeap = WarmBoehmHeapOnce();
            float tJit = WarmMonoJitOnce(0.180f);
            float tShader = WarmShadersAndPoolMaterials(96);

            float totalMs = (Time.realtimeSinceStartup - tAll0) * 1000f;
            Debug.Log(
                "[WemobaPrewarm] Done total=" + totalMs.ToString("F1") + "ms " +
                "(font=" + tFont.ToString("F1") + "ms, " +
                "heap=" + tHeap.ToString("F1") + "ms, " +
                "jit=" + tJit.ToString("F1") + "ms, " +
                "shader=" + tShader.ToString("F1") + "ms, " +
                "memMB=" + SystemInfo.systemMemorySize + ")"
            );
        }

        private static float WarmBattleDynamicFontOnce()
        {
            if (_fontWarmedOnce)
            {
                return 0f;
            }
            float t0 = Time.realtimeSinceStartup;
            try
            {
                for (int i = 0; i < BattleGlyphSeedStrings.Length; i++)
                {
                    NGUIText.Prepare(BattleGlyphSeedStrings[i]);
                }
                _fontWarmedOnce = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaPrewarm] WarmBattleDynamicFontOnce warning: " + ex.Message);
            }
            return (Time.realtimeSinceStartup - t0) * 1000f;
        }

        private static float WarmBoehmHeapOnce()
        {
            if (_gcHeapWarmedOnce)
            {
                return 0f;
            }
            _gcHeapWarmedOnce = true;

            int sysMemMb = SystemInfo.systemMemorySize;
            int targetPadMb = 0;
            if (sysMemMb >= 5120)
            {
                targetPadMb = 20;
            }
            else if (sysMemMb >= 3072)
            {
                targetPadMb = 12;
            }
            else
            {
                return 0f;
            }

            float t0 = Time.realtimeSinceStartup;
            try
            {
                const int chunkBytes = 256 * 1024;
                int chunkCount = (targetPadMb * 1024 * 1024) / chunkBytes;
                byte[][] scratch = new byte[chunkCount][];
                for (int i = 0; i < chunkCount; i++)
                {
                    scratch[i] = new byte[chunkBytes];
                    scratch[i][0] = 1;
                }
                scratch = null;
                GC.Collect();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaPrewarm] WarmBoehmHeapOnce skipped: " + ex.Message);
            }
            return (Time.realtimeSinceStartup - t0) * 1000f;
        }

        private static float WarmMonoJitOnce(float budgetSeconds)
        {
            if (_jitWarmedOnce)
            {
                return 0f;
            }
            _jitWarmedOnce = true;

            float t0 = Time.realtimeSinceStartup;
            try
            {
                if (!_prepareMethodLookedUp)
                {
                    _prepareMethodLookedUp = true;
                    _prepareMethodInfo = typeof(RuntimeHelpers).GetMethod(
                        "PrepareMethod",
                        BindingFlags.Public | BindingFlags.Static,
                        null,
                        new Type[] { typeof(RuntimeMethodHandle) },
                        null
                    );
                }
                if (_prepareMethodInfo == null)
                {
                    return 0f;
                }

                Assembly runtimeAsm = typeof(WemobaBattlePrewarmer).Assembly;
                object[] invokeArgs = new object[1];
                int compiledCount = 0;

                for (int t = 0; t < JitHotTypeNames.Length; t++)
                {
                    if (Time.realtimeSinceStartup - t0 >= budgetSeconds)
                    {
                        break;
                    }
                    Type tp = runtimeAsm.GetType(JitHotTypeNames[t], false);
                    if (tp == null)
                    {
                        continue;
                    }
                    try
                    {
                        MethodInfo runCctor = typeof(RuntimeHelpers).GetMethod(
                            "RunClassConstructor",
                            BindingFlags.Public | BindingFlags.Static,
                            null,
                            new Type[] { typeof(RuntimeTypeHandle) },
                            null
                        );
                        if (runCctor != null)
                        {
                            runCctor.Invoke(null, new object[] { tp.TypeHandle });
                        }
                    }
                    catch
                    {
                    }

                    MethodInfo[] methods = tp.GetMethods(
                        BindingFlags.Public | BindingFlags.NonPublic |
                        BindingFlags.Static | BindingFlags.Instance |
                        BindingFlags.DeclaredOnly
                    );
                    for (int m = 0; m < methods.Length; m++)
                    {
                        if ((m & 7) == 0 && (Time.realtimeSinceStartup - t0 >= budgetSeconds))
                        {
                            break;
                        }
                        MethodInfo mi = methods[m];
                        if (mi == null || mi.IsAbstract || mi.IsGenericMethod || mi.ContainsGenericParameters)
                        {
                            continue;
                        }
                        try
                        {
                            invokeArgs[0] = mi.MethodHandle;
                            _prepareMethodInfo.Invoke(null, invokeArgs);
                            compiledCount++;
                        }
                        catch
                        {
                        }
                    }
                }
                Debug.Log("[WemobaPrewarm] Mono JIT precompiled methods=" + compiledCount);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaPrewarm] WarmMonoJitOnce warning: " + ex.Message);
            }
            return (Time.realtimeSinceStartup - t0) * 1000f;
        }

        private static float WarmShadersAndPoolMaterials(int maxUniqueMaterials)
        {
            float t0 = Time.realtimeSinceStartup;
            try
            {
                if (!_shadersWarmedOnce)
                {
                    MethodInfo warmupMi = typeof(Shader).GetMethod(
                        "WarmupAllShaders",
                        BindingFlags.Public | BindingFlags.Static,
                        null,
                        Type.EmptyTypes,
                        null
                    );
                    if (warmupMi != null)
                    {
                        warmupMi.Invoke(null, null);
                    }
                    _shadersWarmedOnce = true;
                }

                List<Material> uniqueMats = new List<Material>(maxUniqueMaterials);
                Dictionary<int, bool> seenMatIds = new Dictionary<int, bool>(maxUniqueMaterials);

                CollectMaterialsFromRoot(ResPoolProxy.poolRootTrans, uniqueMats, seenMatIds, maxUniqueMaterials);
                if (ResPoolForNc.instanse != null)
                {
                    CollectMaterialsFromRoot(ResPoolForNc.instanse.effectRootTrans, uniqueMats, seenMatIds, maxUniqueMaterials);
                }

                if (uniqueMats.Count > 0)
                {
                    RenderMaterialsOffscreen16x16(uniqueMats);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaPrewarm] WarmShadersAndPoolMaterials warning: " + ex.Message);
            }
            return (Time.realtimeSinceStartup - t0) * 1000f;
        }

        private static void CollectMaterialsFromRoot(
            Transform root,
            List<Material> outMats,
            Dictionary<int, bool> seenMatIds,
            int maxCount)
        {
            if (root == null || root.gameObject == null || outMats.Count >= maxCount)
            {
                return;
            }
            Component[] renderers = root.gameObject.GetComponentsInChildren(typeof(Renderer), true);
            if (renderers == null)
            {
                return;
            }
            for (int i = 0; i < renderers.Length && outMats.Count < maxCount; i++)
            {
                Renderer r = renderers[i] as Renderer;
                if (r == null)
                {
                    continue;
                }
                Material[] mats = r.sharedMaterials;
                if (mats == null)
                {
                    continue;
                }
                for (int j = 0; j < mats.Length && outMats.Count < maxCount; j++)
                {
                    Material mat = mats[j];
                    if (mat == null || mat.shader == null)
                    {
                        continue;
                    }
                    int id = mat.GetInstanceID();
                    if (!seenMatIds.ContainsKey(id))
                    {
                        seenMatIds[id] = true;
                        outMats.Add(mat);
                    }
                }
            }
        }

        private static void RenderMaterialsOffscreen16x16(List<Material> materials)
        {
            RenderTexture rt = null;
            Camera cam = null;
            GameObject camObj = null;
            GameObject quadObj = null;
            try
            {
                const int warmupLayer = 31;
                rt = RenderTexture.GetTemporary(16, 16, 0, RenderTextureFormat.ARGB32);

                camObj = new GameObject("__WemobaShaderWarmCam");
                camObj.transform.position = new Vector3(0f, -9999f, -2f);
                camObj.transform.rotation = Quaternion.identity;
                cam = camObj.AddComponent(typeof(Camera)) as Camera;
                cam.enabled = false;
                cam.clearFlags = CameraClearFlags.Nothing;
                cam.cullingMask = 1 << warmupLayer;
                cam.orthographic = true;
                cam.orthographicSize = 1f;
                cam.nearClipPlane = 0.1f;
                cam.farClipPlane = 10f;
                cam.targetTexture = rt;

                quadObj = GameObject.CreatePrimitive(PrimitiveType.Quad);
                quadObj.name = "__WemobaShaderWarmQuad";
                quadObj.layer = warmupLayer;
                quadObj.transform.position = new Vector3(0f, -9999f, 0f);
                Collider col = quadObj.GetComponent(typeof(Collider)) as Collider;
                if (col != null)
                {
                    UnityEngine.Object.DestroyImmediate(col);
                }
                MeshRenderer mr = quadObj.GetComponent(typeof(MeshRenderer)) as MeshRenderer;

                if (cam != null && mr != null)
                {
                    for (int i = 0; i < materials.Count; i++)
                    {
                        mr.sharedMaterial = materials[i];
                        cam.Render();
                    }
                }
            }
            finally
            {
                if (rt != null) RenderTexture.active = null;
                if (cam != null) cam.targetTexture = null;
                if (quadObj != null)
                {
                    UnityEngine.Object.DestroyImmediate(quadObj);
                }
                if (camObj != null)
                {
                    UnityEngine.Object.DestroyImmediate(camObj);
                }
                if (rt != null)
                {
                    RenderTexture.ReleaseTemporary(rt);
                }
            }
        }
    }
}
