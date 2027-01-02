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
        internal static readonly string[] Titles = { "经典 5v5", "1v1 地图", "大地图/无限火力/克隆/大乱斗滤镜" };
        internal static readonly string[] Options = { "跟随画质", "冰雪节", "暗夜经典", "日间标准", "暗夜", "默认原版", "夜景模式", "雪景模式" };
        internal static readonly int[] First = { 0, 3, 5, 8 };
        internal const string Hint = "跨主题联机零失步 · 切换后下一局生效";

        internal static int Read(int group)
        {
            try
            {
                int v = PlayerPrefs.GetInt(Keys[group], 0);
                if (v >= 0 && v < First[group + 1] - First[group]) return v;
            }
            catch (PlayerPrefsException e) { Warn("read " + Keys[group], e); return 0; }
            Debug.LogWarning("[WemobaTheme] Invalid preference " + Keys[group]);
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
            }
            catch (PlayerPrefsException e)
            {
                Warn("save " + Keys[group], e);
                WemobaLanNativeRoomUI.ShowToast("地图主题保存失败");
                return;
            }
            WemobaHomeBgSettingsUi.RefreshAllThemeViews();
            WemobaLanNativeRoomUI.ShowToast(Options[i] + "已保存，下一局生效");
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
            return name != null && Application.CanStreamedLevelBeLoaded(name) ? name : null;
        }

        private static int filter, quality = -1;
        private static int miniFilter;
        private static UITexture miniWidget;
        private static Texture miniOriginal;
        private static Texture2D miniCopy;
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
            miniFilter = visual == "map1_y" ? 1 : 0;
            if (normal != "moba2" && normal != "moba3_new" && normal != "moba5" && normal != "moba4") return;
            scene = visual;
            ground = normal == "moba2" ? .109f : normal == "moba4" ? .019f : 8.052f;
            filter = Read(2);
            if (normal == "moba2")
            {
                int classic = Read(0);
                // The streamed night scene already contains its own lighting.
                if (visual == "moba2_y") filter = 0;
                else if (classic == 1) filter = 2;
                else if (classic == 2) filter = 1;
            }
            miniFilter = visual == "moba2_y" ? 1 : filter;
        }

        private static void Warn(string channel, Exception e)
        {
            Debug.LogWarning("[WemobaTheme] " + channel + " " + e.Message);
        }

        // RenderManager.Update normally rewrites the same globals every frame.
        public static bool OverridesSceneFog()
        {
            return fog && appliedRoot != null;
        }

        internal static void ApplyBattleFilterIfNeeded()
        {
            if (filter == 0 || appliedRoot != null) return;
            string loaded = Application.loadedLevelName;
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
            catch (UnityException e) { Warn("lightmaps", e); RestoreLightmaps(); }
            catch (InvalidOperationException e) { Warn("lightmaps", e); RestoreLightmaps(); }
            try
            {
                Shader.SetGlobalColor("_HeightFogColor", snow ? new Color(.76f,.87f,.98f,1) : new Color(.055f,.085f,.22f,1));
                Shader.SetGlobalColor("_DistanceFogColor", snow ? new Color(.80f,.90f,.99f,1) : new Color(.08f,.12f,.28f,1));
                Shader.SetGlobalVector("_FogParam", new Vector4(ground-.25f, ground-16f,
                                                               snow ? 36f : 34f, snow ? 115f : 105f));
                Shader.DisableKeyword("_FOG_OFF");
                Shader.EnableKeyword("_FOG_ON");
                fog = true;
            }
            catch (UnityException e) { Warn("fog", e); }
            try { ApplyWater(root, snow); }
            catch (UnityException e) { Warn("water", e); }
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
            // Serialized v9 LightmapSettings: moba5_HD shares moba3_HD's two pairs.
            // Built-in moba5 and moba3_new share one 1024 LightmapFar-0.
            int count = scene == "moba_HD" ? 4 : scene == "moba3_HD" || scene == "moba5_HD" ? 2 : 1;
            int size = scene == "moba4" || scene == "map1" || scene == "map1_y" ||
                       scene == "moba2_s" || scene == "moba3_new_s" ? 512 : 1024;
            bool hd = count > 1;
            Object[] all = Resources.FindObjectsOfTypeAll(typeof(Texture2D));
            LightmapData[] original = new LightmapData[count], next = new LightmapData[count];
            graded = new Texture2D[count];
            for (int i = 0; i < count; ++i)
            {
                Texture2D far = FindMap(all, hd ? "LightmapColor-" + i : "LightmapFar-0", size);
                Texture2D near = hd ? FindMap(all, "LightmapScale-" + i, 1024) : null;
                original[i] = Slot(far, near);
                graded[i] = Grade(far, limit, snow);
                next[i] = Slot(graded[i], near);
            }
            _origLightmaps = original;
            LightmapSettings.lightmaps = next;
            Debug.Log("[WemobaTheme] " + scene + " lightmaps=" + count + " size=" + size);
        }

        private static byte Channel(float v)
        {
            return (byte)(Mathf.Clamp01(v) * 255 + .5f);
        }

        internal static Color32 GradePixel(Color32 pixel, bool snow)
        {
            float r = pixel.r / 255f, g = pixel.g / 255f, b = pixel.b / 255f;
            float lum = .299f*r + .587f*g + .114f*b;
            if (snow)
            {
                // The shader doubles the lightmap. Compress highlights before tinting
                // so the blue channel retains detail and the albedo supplies the hue.
                float frost = lum - .60f*Mathf.Max(0f, lum-.55f);
                r = frost*.86f+.07f;
                g = frost*.91f+.09f;
                b = frost*1.06f+.14f;
            }
            else
            {
                r += (lum-r)*.22f;
                g += (lum-g)*.22f;
                b += (lum-b)*.22f;
                float hi = Mathf.Clamp01((lum-.62f)/.38f);
                r = r*(.26f+.55f*hi)+.012f;
                g = g*(.34f+.39f*hi)+.020f;
                b = b*(.67f+.19f*hi)+.055f;
            }
            return new Color32(Channel(r), Channel(g), Channel(b), 255);
        }

        private static void ReleaseMiniMap()
        {
            if (miniWidget != null && miniCopy != null && miniWidget.mainTexture == miniCopy)
                miniWidget.mainTexture = miniOriginal;
            if (miniCopy != null) Object.Destroy(miniCopy);
            miniWidget = null;
            miniCopy = null;
            miniOriginal = null;
        }

        internal static void SyncMiniMap(UITexture widget)
        {
            if (miniFilter == 0 || widget == null) return;
            Texture src = widget.mainTexture;
            if (src == null || src == miniCopy) return;
            if (src != miniOriginal || widget != miniWidget)
            {
                ReleaseMiniMap();
                miniOriginal = src;
                miniWidget = widget;
                // Remember failed sources too, so GPU readback is never retried per frame.
                try { miniCopy = Grade(src, Math.Max(src.width, src.height), miniFilter == 2, true); }
                catch (UnityException e) { Warn("minimap", e); }
                catch (InvalidOperationException e) { Warn("minimap", e); }
            }
            if (miniCopy != null) widget.mainTexture = miniCopy;
        }

        private static Texture2D Grade(Texture src, int limit, bool snow, bool preserveAlpha = false)
        {
            int w = Math.Min(limit, src.width), h = Math.Min(limit, src.height);
            Texture2D read = null, packed = null;
            try
            {
                // ReadPixels on GLES requires a matching 32-bit staging texture.
                read = new Texture2D(w, h, TextureFormat.ARGB32, !preserveAlpha);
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
                for (int i = 0; i < pixels.Length; ++i)
                {
                    Color32 color = GradePixel(pixels[i], snow);
                    if (preserveAlpha) color.a = pixels[i].a;
                    pixels[i] = color;
                }
                if (preserveAlpha)
                {
                    read.wrapMode = TextureWrapMode.Clamp;
                    read.filterMode = FilterMode.Bilinear;
                    read.SetPixels32(pixels);
                    read.Apply(false, true);
                    Texture2D rgba = read;
                    read = null;
                    return rgba;
                }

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
                catch (UnityException e) { Warn("RGB565", e); }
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

        private const int MaxFlakes = 96;
        private const float SnowHeight = 11.5f;
        private static GameObject flakes;
        private static ParticleSystem system;
        private static Material snowMaterial;
        private static Texture2D dot, snowAlpha;
        private static ParticleSystem.Particle[] particles, seeds;
        private static Vector3[] world;
        private static int cap, live, serial;
        private static float credit;

        internal static void OnGraphicsQualityChanged(int pic)
        {
            if (filter != 2 || appliedRoot == null || pic == quality) return;
            quality = pic;
            cap = pic == 2 ? 28 : pic == 0 ? 48 : pic == 1 ? 72 : MaxFlakes;
            if (system != null) { live = Math.Min(live, cap); return; }
            try { CreateSnow(); }
            catch (UnityException e) { Warn("snow", e); ClearSnow(); }
            catch (InvalidOperationException e) { Warn("snow", e); ClearSnow(); }
        }

        private static void CreateSnow()
        {
            string[] names = { "Sprites/Default", "Unlit/Transparent Colored", "Effect_Mid/Alpha Blend" };
            Shader shader = null;
            for (int i = 0; i < names.Length; ++i)
            {
                Shader s = Shader.Find(names[i]);
                if (s != null && s.isSupported) { shader = s; break; }
            }
            if (shader == null) throw new InvalidOperationException("No supported snow shader");
            dot = new Texture2D(64, 64, TextureFormat.ARGB32, false);
            dot.filterMode = FilterMode.Bilinear;
            dot.wrapMode = TextureWrapMode.Clamp;
            Color32[] texels = new Color32[64*64];
            for (int i = 0; i < texels.Length; ++i)
            {
                // Radius 29.5 leaves the outer two rows and columns fully transparent.
                float x = Mathf.Abs(i % 64 - 31.5f), y = Mathf.Abs(i / 64 - 31.5f);
                float rr = x*x + y*y;
                // Distance to the closest of three axes spaced 60 degrees apart.
                float d = Mathf.Min(x, Mathf.Abs(.5f*x - .8660254f*y));
                float halo = .55f * Mathf.Pow(2.7182818f, -rr / 220f);
                float rays = .43f * Mathf.Pow(2.7182818f, -rr / 390f - d*d / 6f);
                float edge = Mathf.Clamp01((29.5f*29.5f - rr) / 300f);
                texels[i] = new Color32(255, 255, 255, Channel((halo + rays)*edge*edge));
            }
            dot.SetPixels32(texels);
            dot.Apply(false, true);
            snowMaterial = new Material(shader);
            snowMaterial.mainTexture = dot;
            if (shader.name == "Effect_Mid/Alpha Blend")
            {
                snowMaterial.DisableKeyword("_SEPARATEALPHA_ON");
                snowMaterial.EnableKeyword("_SEPARATEALPHA_OFF");
                snowMaterial.DisableKeyword("MASK_ON");
                snowMaterial.EnableKeyword("MASK_OFF");
                snowMaterial.DisableKeyword("_FLOW_ON");
                snowMaterial.EnableKeyword("_FLOW_OFF");
                snowMaterial.DisableKeyword("_SCALE_ON");
                snowMaterial.EnableKeyword("_SCALE_OFF");
                // RenderManager.Start enables global split alpha. This variant reads
                // _AlphaTex.r, so the white main texture cannot double as its mask.
                for (int i = 0; i < texels.Length; ++i) texels[i].r = texels[i].a;
                snowAlpha = new Texture2D(64, 64, TextureFormat.ARGB32, false);
                snowAlpha.filterMode = FilterMode.Bilinear;
                snowAlpha.wrapMode = TextureWrapMode.Clamp;
                snowAlpha.SetPixels32(texels);
                snowAlpha.Apply(false, true);
                snowMaterial.SetTexture("_AlphaTex", snowAlpha);
                snowMaterial.color = Color.white;
                snowMaterial.SetFloat("_Brightness", 1);
            }
            if (shader.name == "Unlit/Transparent Colored") snowMaterial.EnableKeyword("GRAY_OFF");
            Debug.Log("[WemobaTheme] snow shader=" + shader.name);
            snowMaterial.renderQueue = 2950;
            flakes = new GameObject("__WemobaBattleSnowFx__");
            system = (ParticleSystem)flakes.AddComponent(typeof(ParticleSystem));
            system.enableEmission = false;
            system.startSpeed = 0;
            system.startLifetime = 4.8f;
            system.startSize = .38f;
            system.Pause(false);
            system.Clear(false);
            flakes.renderer.sharedMaterial = snowMaterial;
            // Unity 4 stripped set_simulationSpace and set_maxParticles. Keep
            // positions in world space, projecting to emitter-local only at upload.
            particles = new ParticleSystem.Particle[MaxFlakes];
            world = new Vector3[MaxFlakes];
            system.Emit(1);
            if (system.GetParticles(particles) != 1) throw new InvalidOperationException("No snow particle");
            // v55 strips Particle.color. Prepare the four vertex alpha levels once.
            FieldInfo color = typeof(ParticleSystem.Particle).GetField("m_Color", BindingFlags.NonPublic | BindingFlags.Instance);
            if (color == null) throw new MissingFieldException("Particle.m_Color");
            seeds = new ParticleSystem.Particle[4];
            object seed = particles[0];
            for (int i = 0; i < seeds.Length; ++i)
            {
                color.SetValue(seed, new Color32(255, 255, 255, Channel(.62f + .28f*i/3f)));
                seeds[i] = (ParticleSystem.Particle)seed;
            }
            system.Clear(false);
        }

        internal static void TickSnow(Camera camera)
        {
            if (system == null || camera == null || cap == 0) return;
            Transform view = camera.transform;
            Vector3 center = view.position + view.forward * 11f;
            center.y = ground + SnowHeight;
            Vector3 right = view.right;
            right.y = 0;
            right = right.normalized;
            Vector3 forward = new Vector3(-right.z, 0, right.x);
            flakes.transform.position = center;
            flakes.layer = (camera.cullingMask & 1) != 0 ? 0 : 12;
            float dt = Mathf.Min(.1f, Time.deltaTime);
            credit += dt * (cap / 4f);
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
                float depth = (n*41%103)/102f;
                world[live] = center + right*((n*73%101-50)*.23f) + forward*(depth*15f-7.5f);
                particles[live] = seeds[n % 4];
                particles[live].size = .50f - .24f*depth;
                particles[live].lifetime = SnowHeight / (2f + 1.8f*particles[live].size);
                ++live;
            }
            for (int i = 0; i < live; ++i)
            {
                float size = particles[i].size;
                // Vary lateral velocity with a triangle wave, keeping each flake in world space.
                float phase = .65f*particles[i].lifetime + 5f*size;
                float sway = 2.2f*(Mathf.Abs(phase - (int)phase - .5f) - .25f);
                world[i] += (right*(sway-.36f) + forward*.14f)*dt;
                world[i].y = ground + particles[i].lifetime*(2f + 1.8f*size);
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
            if (snowAlpha != null) Object.Destroy(snowAlpha);
            flakes = null;
            snowMaterial = null;
            dot = snowAlpha = null;
            particles = seeds = null;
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
            catch (UnityException e) { Warn("restore", e); }
            _origLightmaps = null;
            if (graded != null)
                for (int i = 0; i < graded.Length; ++i)
                    if (graded[i] != null) Object.Destroy(graded[i]);
            graded = null;
        }

        public static void CleanupBattleTheme()
        {
            ReleaseMiniMap();
            miniFilter = 0;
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
                catch (UnityException e) { Warn("clear fog", e); }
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
            catch (UnityException e) { Warn("restore water", e); }
            water = null;
            ClearSnow();
            scene = null;
            appliedRoot = null;
        }
    }
}
