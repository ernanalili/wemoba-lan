using System;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace WemobaLan
{
    // The three preferences never enter creation params, the packet stream or WMAP lookup.
    public static class WemobaBattleMapTheme
    {
        public const string PrefClassic5v5ThemeKey = "wemoba_map_theme_classic5v5_v1";
        public const string PrefMap1v1ThemeKey = "wemoba_map_theme_1v1_v1";
        public const string PrefFilterThemeKey = "wemoba_map_theme_filter_v1";
        private static readonly string[] Keys = { PrefClassic5v5ThemeKey, PrefMap1v1ThemeKey, PrefFilterThemeKey };
        internal static readonly string[] Titles = { "经典 5v5", "1v1 地图", "大地图 & 大乱斗滤镜" };
        internal static readonly string[] Options = { "高清标准", "冰雪节", "暗夜经典", "日间标准", "暗夜", "默认原版", "夜景模式", "雪景模式" };
        internal static readonly int[] First = { 0, 3, 5, 8 };
        internal const string Hint = "跨主题联机零失步 · 切换后下一局生效";

        internal static int Read(int group)
        {
            try
            {
                int v = PlayerPrefs.GetInt(Keys[group], 0);
                if (v >= 0 && v < First[group + 1] - First[group]) return v;
            }
            catch { }
            return 0;
        }

        internal static void Choose(GameObject go)
        {
            if (go == null) return;
            int i;
            if (!int.TryParse(go.name, out i) || i < 0 || i >= Options.Length) return;
            int group = i < First[1] ? 0 : i < First[2] ? 1 : 2;
            try
            {
                PlayerPrefs.SetInt(Keys[group], i - First[group]);
                PlayerPrefs.Save();
                WemobaHomeBgSettingsUi.RefreshAllThemeViews();
                WemobaLanNativeRoomUI.ShowToast(Options[i] + "已保存，下一局生效");
            }
            catch (Exception e) { Warn("prefs", e); }
        }

        internal static string BuiltIn(string normal)
        {
            string name = null;
            if (normal == "moba2")
            {
                int classic = Read(0);
                if (classic != 0) name = classic == 1 ? "moba2" : "moba2_y";
            }
            else if (normal == "map1" && Read(1) == 1) name = "map1_y";
            try { if (name != null && Application.CanStreamedLevelBeLoaded(name)) return name; }
            catch { }
            return null;
        }

        private static int filter, quality = -1;
        private static string scene;
        private static GameObject appliedRoot;
        private static float ground;
        private static bool fog;
        private static LightmapData[] _origLightmaps;
        private static Texture2D[] graded;
        private static Material water;
        private static Color oldWater, oldSpecular;

        internal static void Freeze(string normal, string visual)
        {
            if (normal != "moba3_new" && normal != "moba5" && normal != "moba4") return;
            scene = visual;
            ground = normal == "moba4" ? 0.019f : 8.052f;
            filter = Read(2);
        }

        private static void Warn(string channel, Exception e)
        {
            Debug.LogWarning("[WemobaTheme] " + channel + " " + e.Message);
        }

        internal static void ApplyBattleFilterIfNeeded(string loaded)
        {
            if (filter == 0 || appliedRoot != null) return;
            // TransAction.LoadScene may fall back to the built-in level when
            // the HD package disappears between selection and load.
            if (loaded != scene && HDSceneController.GetNormalSceneName(scene) != loaded) return;
            scene = loaded;
            GameObject root = GameObject.Find("scene");
            if (root == null) return;
            appliedRoot = root;
            bool snow = filter == 2;
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            try { ApplyLightmaps(snow, WemobaBattleResolution.Low(pic) ? 256 : 512); }
            catch (Exception e) { Warn("lightmaps", e); RestoreLightmaps(); }
            try
            {
                fog = true;
                Shader.SetGlobalColor("_HeightFogColor", snow ? new Color(.760f,.855f,.950f,1) : new Color(.055f,.105f,.220f,1));
                Shader.SetGlobalColor("_DistanceFogColor", snow ? new Color(.810f,.885f,.960f,1) : new Color(.075f,.130f,.260f,1));
                Shader.SetGlobalVector("_FogParam", snow ? new Vector4(ground+2.5f, ground-20, 24, 88)
                                                        : new Vector4(ground+1.5f, ground-22, 26, 92));
                Shader.EnableKeyword("_FOG_ON");
            }
            catch (Exception e) { Warn("fog", e); }
            try { ApplyWater(root, snow); }
            catch (Exception e) { Warn("water", e); }
            OnGraphicsQualityChanged(pic);
        }

        // v55 strips get_lightmaps and both near accessors. The serialized
        // m_IndirectLightmap field remains. Reconstruct only the verified v9
        // slots, rejecting ambiguous or incomplete sets before any assignment.
        private static Texture2D FindMap(Object[] all, string name, int size)
        {
            Texture2D found = null;
            for (int i = 0; i < all.Length; ++i)
            {
                Texture2D t = all[i] as Texture2D;
                if (t == null || t.width != size || t.height != size || t.name != name) continue;
                if (found != null) throw new InvalidOperationException("Duplicate " + name);
                found = t;
            }
            if (found == null) throw new InvalidOperationException("Missing " + name);
            return found;
        }

        private static LightmapData Slot(Texture2D far, Texture2D near)
        {
            LightmapData slot = new LightmapData();
            slot.lightmapFar = far;
            if (near != null)
            {
                FieldInfo field = typeof(LightmapData).GetField("m_IndirectLightmap",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                if (field == null) throw new MissingFieldException("m_IndirectLightmap");
                field.SetValue(slot, near);
            }
            return slot;
        }

        private static void ApplyLightmaps(bool snow, int limit)
        {
            bool hd = scene == "moba3_HD" || scene == "moba5_HD";
            int count = hd ? 2 : 1;
            Object[] all = Resources.FindObjectsOfTypeAll(typeof(Texture2D));
            LightmapData[] original = new LightmapData[count], next = new LightmapData[count];
            graded = new Texture2D[count];
            for (int i = 0; i < count; ++i)
            {
                Texture2D far = FindMap(all, hd ? "LightmapColor-" + i : "LightmapFar-0", scene == "moba4" ? 512 : 1024);
                Texture2D near = hd ? FindMap(all, "LightmapScale-" + i, 1024) : null;
                original[i] = Slot(far, near);
                graded[i] = Grade(far, limit, snow);
                next[i] = Slot(graded[i], near);
            }
            _origLightmaps = original;
            LightmapSettings.lightmaps = next;
        }

        private static byte Channel(float v)
        {
            return (byte)(Mathf.Clamp01(v) * 255 + .5f);
        }

        internal static Color32 GradePixel(Color32 pixel, bool snow)
        {
            float r = pixel.r / 255f, g = pixel.g / 255f, b = pixel.b / 255f;
            float lum = .299f*r + .587f*g + .114f*b;
            float desat = snow ? .52f : .28f;
            r += (lum-r)*desat;
            g += (lum-g)*desat;
            b += (lum-b)*desat;
            if (snow)
            {
                r = Mathf.Clamp01(r*.92f+.12f);
                g = Mathf.Clamp01(g*.98f+.15f);
                b = Mathf.Clamp01(b*1.08f+.20f);
                float peak = Mathf.Max(r, Mathf.Max(g,b));
                if (peak > .92f)
                {
                    float scale = .92f/peak;
                    r *= scale;
                    g *= scale;
                    b *= scale;
                }
            }
            else
            {
                float hi = Mathf.Clamp01((lum-.62f)/.38f);
                r *= .30f+.38f*hi;
                g *= .42f+.30f*hi;
                b = b*(.76f+.16f*hi)+.025f;
            }
            return new Color32(Channel(r), Channel(g), Channel(b), 255);
        }

        private static Texture2D Grade(Texture2D src, int limit, bool snow)
        {
            int w = Math.Min(limit, src.width), h = Math.Min(limit, src.height);
            Texture2D read = null, packed = null;
            try
            {
                // ReadPixels on GLES requires a matching 32-bit staging texture.
                read = new Texture2D(w, h, TextureFormat.RGBA32, true);
                RenderTexture prev = RenderTexture.active;
                RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
                if (rt == null) throw new InvalidOperationException("No lightmap RT");
                try
                {
                    Graphics.Blit(src, rt); // built-in Hidden/BlitCopy
                    RenderTexture.active = rt;
                    read.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                }
                finally
                {
                    RenderTexture.active = prev;
                    RenderTexture.ReleaseTemporary(rt);
                }
                Color32[] pixels = read.GetPixels32();
                if (pixels.Length != w*h) throw new InvalidOperationException("Lightmap read failed");
                for (int i = 0; i < pixels.Length; ++i) pixels[i] = GradePixel(pixels[i], snow);

                // Some Unity 4 backends silently ignore SetPixels32 on RGB565.
                // Check a sentinel before choosing that upload path.
                Color32 first = pixels[0];
                try
                {
                    packed = new Texture2D(w, h, TextureFormat.RGB565, true);
                    packed.wrapMode = TextureWrapMode.Clamp;
                    pixels[0] = new Color32(255, 0, 255, 255);
                    packed.SetPixels32(pixels);
                    pixels[0] = first;
                    Color probe = packed.GetPixelBilinear(0, 0);
                    if (probe.r > .95f && probe.b > .95f && probe.g < .05f)
                    {
                        packed.SetPixels32(pixels);
                        packed.Apply(true, true);
                        Texture2D result = packed;
                        packed = null;
                        return result;
                    }
                }
                catch (Exception e) { Warn("RGB565", e); }
                pixels[0] = first;
                read.SetPixels32(pixels);
                read.Apply(true, true);
                Texture2D fallback = read;
                read = null;
                return fallback;
            }
            finally
            {
                if (read != null) Object.Destroy(read);
                if (packed != null) Object.Destroy(packed);
            }
        }

        private static void ApplyWater(GameObject root, bool snow)
        {
            Component[] renderers = root.GetComponentsInChildren(typeof(MeshRenderer), true);
            for (int i = 0; i < renderers.Length; ++i)
            {
                Material m = ((MeshRenderer)renderers[i]).sharedMaterial;
                if (m == null || m.shader == null || m.shader.name != "QS/Water" ||
                    !m.HasProperty("WaterColor") || !m.HasProperty("SpecularColor")) continue;
                oldWater = m.GetColor("WaterColor");
                oldSpecular = m.GetColor("SpecularColor");
                water = m;
                m.SetColor("WaterColor", snow ? new Color(.42f,.64f,.78f,1) : new Color(.04f,.10f,.20f,1));
                m.SetColor("SpecularColor", snow ? new Color(.82f,.92f,1,1) : new Color(.35f,.55f,.85f,1));
                return;
            }
        }

        private static GameObject flakes;
        private static ParticleSystem system;
        private static Material snowMaterial;
        private static Texture2D dot;
        private static ParticleSystem.Particle[] particles;
        private static Vector3[] world;
        private static int cap, live, serial;
        private static float credit;

        internal static void OnGraphicsQualityChanged(int pic)
        {
            if (filter != 2 || appliedRoot == null || pic == quality) return;
            quality = pic;
            cap = pic == 2 ? 0 : pic == 0 ? 28 : pic == 1 ? 45 : 55;
            if (cap == 0) { ClearSnow(); return; }
            if (system != null) { live = Math.Min(live, cap); return; }
            try { CreateSnow(); }
            catch (Exception e) { Warn("snow", e); ClearSnow(); }
        }

        private static void CreateSnow()
        {
            string[] names = { "Effect_Mid/Alpha Blend", "Sprites/Default", "Unlit/Transparent Colored" };
            Shader shader = null;
            for (int i = 0; i < names.Length; ++i)
            {
                Shader s = Shader.Find(names[i]);
                if (s != null && s.isSupported) { shader = s; break; }
            }
            if (shader == null) return;
            dot = new Texture2D(32, 32, TextureFormat.RGBA32, false);
            dot.filterMode = FilterMode.Bilinear;
            Color32[] texels = new Color32[1024];
            for (int i = 0; i < texels.Length; ++i)
            {
                float x = ((i % 32)-15.5f)/16f, y = ((i / 32)-15.5f)/16f;
                float t = Mathf.Clamp01(1-Mathf.Sqrt(x*x+y*y));
                texels[i] = new Color32(235, 245, 255, Channel(.55f*Mathf.Pow(t*t*(3-2*t),1.8f)));
            }
            dot.SetPixels32(texels);
            dot.Apply(false, true);
            snowMaterial = new Material(shader);
            snowMaterial.mainTexture = dot;
            if (snowMaterial.HasProperty("_Brightness"))
            {
                snowMaterial.color = Color.white;
                snowMaterial.SetFloat("_Brightness", 1);
            }
            snowMaterial.renderQueue = 2950;
            flakes = new GameObject("__WemobaBattleSnowFx__");
            system = (ParticleSystem)flakes.AddComponent(typeof(ParticleSystem));
            system.enableEmission = false;
            system.startSpeed = 0;
            system.startLifetime = 3.2f;
            system.startSize = .26f;
            system.Pause(false);
            system.Clear(false);
            flakes.renderer.sharedMaterial = snowMaterial;
            // Unity 4 stripped set_simulationSpace and set_maxParticles. Keep
            // positions in world space, projecting to emitter-local only at upload.
            particles = new ParticleSystem.Particle[55];
            world = new Vector3[55];
            system.Emit(1);
            if (system.GetParticles(particles) != 1) throw new InvalidOperationException("No snow particle");
            for (int i = 1; i < 55; ++i) particles[i] = particles[0];
            system.Clear(false);
        }

        internal static void TickSnow(Camera camera)
        {
            if (system == null || camera == null || cap == 0) return;
            Vector3 center = camera.transform.position + camera.transform.forward * 12;
            center.y = ground + 11;
            flakes.transform.position = center;
            flakes.layer = (camera.cullingMask & 1) != 0 ? 0 : 12;
            float dt = Mathf.Min(.1f, Time.deltaTime);
            credit += dt * (quality == 0 ? 8 : 14);
            bool local = system.simulationSpace == ParticleSystemSimulationSpace.Local;
            for (int i = live-1; i >= 0; --i)
            {
                particles[i].lifetime -= dt;
                if (particles[i].lifetime <= 0)
                {
                    --live;
                    particles[i] = particles[live];
                    world[i] = world[live];
                }
            }
            while (credit >= 1)
            {
                credit -= 1;
                if (live >= cap) continue;
                // Visual-only sequence. No game RNG or UnityEngine.Random.
                int n = ++serial;
                world[live] = center + new Vector3((n*73%101-50)*.28f, 0, (n*41%103-51)*.18f);
                particles[live].lifetime = 3.2f;
                particles[live].size = .18f+(n*19%18)*.01f;
                ++live;
            }
            for (int i = 0; i < live; ++i)
            {
                world[i] += new Vector3(-.8f,-3.2f,-.4f)*dt;
                particles[i].position = local ? world[i]-center : world[i];
            }
            system.SetParticles(particles, live);
        }

        private static void ClearSnow()
        {
            system = null;
            if (flakes != null) { flakes.SetActive(false); Object.Destroy(flakes); }
            if (snowMaterial != null) Object.Destroy(snowMaterial);
            if (dot != null) Object.Destroy(dot);
            flakes = null;
            snowMaterial = null;
            dot = null;
            particles = null;
            world = null;
            credit = 0;
            live = serial = 0;
        }

        private static void RestoreLightmaps()
        {
            try
            {
                if (_origLightmaps != null && appliedRoot != null && Application.loadedLevelName == scene)
                    LightmapSettings.lightmaps = _origLightmaps;
            }
            catch (Exception e) { Warn("restore", e); }
            _origLightmaps = null;
            if (graded != null)
                for (int i = 0; i < graded.Length; ++i)
                    if (graded[i] != null) Object.Destroy(graded[i]);
            graded = null;
        }

        public static void CleanupBattleTheme()
        {
            filter = 0;
            quality = -1;
            if (fog)
            {
                fog = false;
                try
                {
                    Shader.DisableKeyword("_FOG_ON");
                    Shader.SetGlobalColor("_HeightFogColor", Color.clear);
                    Shader.SetGlobalColor("_DistanceFogColor", Color.clear);
                    Shader.SetGlobalVector("_FogParam", Vector4.zero);
                }
                catch (Exception e) { Warn("clear fog", e); }
            }
            RestoreLightmaps();
            try
            {
                if (water != null)
                {
                    water.SetColor("WaterColor", oldWater);
                    water.SetColor("SpecularColor", oldSpecular);
                }
            }
            catch (Exception e) { Warn("restore water", e); }
            water = null;
            ClearSnow();
            scene = null;
            appliedRoot = null;
        }
    }
}
