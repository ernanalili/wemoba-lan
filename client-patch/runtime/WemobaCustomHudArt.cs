using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Procedural anti-aliased circular / aspect-matched rounded UI textures for the Wild Rift style
    /// Custom HUD Layout Editor (zero external assets, zero MonoBehaviour, Unity 4.6 Mono 2.0 safe).
    /// </summary>
    internal static class WemobaCustomHudArt
    {
        private static Texture2D _circleDisc;
        private static Texture2D _circleRing;
        private static Texture2D _doubleRing;
        private static Texture2D _joystickPad;
        private static Texture2D _joystickThumb;
        private static Texture2D _roundedRect;
        private static Texture2D _roundedFrame;
        private static Texture2D _toolbarFill;
        private static Texture2D _toolbarFrame;
        private static Texture2D _btnFill;
        private static Texture2D _btnFrame;
        private static Texture2D _pillFill;
        private static Texture2D _pillFrame;
        private static Texture2D _miniMapPreview;

        internal static Texture2D CircleDisc { get { Ensure(); return _circleDisc; } }
        internal static Texture2D CircleRing { get { Ensure(); return _circleRing; } }
        internal static Texture2D DoubleRing { get { Ensure(); return _doubleRing; } }
        internal static Texture2D JoystickPad { get { Ensure(); return _joystickPad; } }
        internal static Texture2D JoystickThumb { get { Ensure(); return _joystickThumb; } }
        internal static Texture2D RoundedRect { get { Ensure(); return _roundedRect; } }
        internal static Texture2D RoundedFrame { get { Ensure(); return _roundedFrame; } }
        internal static Texture2D ToolbarFill { get { Ensure(); return _toolbarFill; } }
        internal static Texture2D ToolbarFrame { get { Ensure(); return _toolbarFrame; } }
        internal static Texture2D BtnFill { get { Ensure(); return _btnFill; } }
        internal static Texture2D BtnFrame { get { Ensure(); return _btnFrame; } }
        internal static Texture2D PillFill { get { Ensure(); return _pillFill; } }
        internal static Texture2D PillFrame { get { Ensure(); return _pillFrame; } }
        internal static Texture2D MiniMapPreview { get { Ensure(); return _miniMapPreview; } }

        internal static void Ensure()
        {
            if (_circleDisc == null) _circleDisc = BuildCircleDisc(128);
            if (_circleRing == null) _circleRing = BuildCircleRing(128, 0.885f, 0.985f, false);
            if (_doubleRing == null) _doubleRing = BuildCircleRing(128, 0.835f, 0.99f, true);
            if (_joystickPad == null) _joystickPad = BuildJoystickPad(160);
            if (_joystickThumb == null) _joystickThumb = BuildJoystickThumb(96);
            if (_roundedRect == null) _roundedRect = BuildRoundedRectWH(96, 96, 14f, 2.5f, false);
            if (_roundedFrame == null) _roundedFrame = BuildRoundedRectWH(96, 96, 14f, 2.5f, true);
            if (_toolbarFill == null) _toolbarFill = BuildRoundedRectWH(420, 58, 11f, 1.8f, false);
            if (_toolbarFrame == null) _toolbarFrame = BuildRoundedRectWH(420, 58, 11f, 1.8f, true);
            if (_btnFill == null) _btnFill = BuildRoundedRectWH(128, 44, 9f, 1.8f, false);
            if (_btnFrame == null) _btnFrame = BuildRoundedRectWH(128, 44, 9f, 1.8f, true);
            if (_pillFill == null) _pillFill = BuildRoundedRectWH(220, 60, 12f, 2.2f, false);
            if (_pillFrame == null) _pillFrame = BuildRoundedRectWH(220, 60, 12f, 2.2f, true);
            if (_miniMapPreview == null) _miniMapPreview = BuildMiniMapPreview(160);
        }

        private static Texture2D MakeTex(int w, int h, Color[] px)
        {
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.SetPixels(px);
            tex.Apply(false, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            return tex;
        }

        private static Texture2D BuildCircleDisc(int size)
        {
            Color[] px = new Color[size * size];
            float c = (size - 1) * 0.5f;
            float rad = size * 0.485f;
            for (int y = 0; y < size; y++)
            {
                float dy = y - c;
                float ny = dy / rad;
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float edge = Mathf.Clamp01((rad - dist) * 0.85f + 0.5f);
                    if (edge <= 0.001f) { px[y * size + x] = Color.clear; continue; }
                    float rNorm = dist / rad;
                    float shade = Mathf.Clamp01(0.84f + ny * 0.14f - rNorm * rNorm * 0.16f);
                    float innerBevel = (rNorm > 0.82f && rNorm < 0.94f) ? 0.10f : 0f;
                    float v = Mathf.Clamp01(shade + innerBevel);
                    px[y * size + x] = new Color(v, v, v, edge);
                }
            }
            return MakeTex(size, size, px);
        }

        private static Texture2D BuildCircleRing(int size, float innerFrac, float outerFrac, bool glow)
        {
            Color[] px = new Color[size * size];
            float c = (size - 1) * 0.5f;
            float maxR = size * 0.495f;
            float rIn = maxR * innerFrac;
            float rOut = maxR * outerFrac;
            for (int y = 0; y < size; y++)
            {
                float dy = y - c;
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float a;
                    if (glow)
                    {
                        float mainIn = maxR * 0.875f;
                        float mainOut = maxR * 0.950f;
                        float core = Mathf.Clamp01((dist - mainIn) * 0.9f + 0.5f) *
                                     Mathf.Clamp01((mainOut - dist) * 0.9f + 0.5f);
                        float mid = (mainIn + mainOut) * 0.5f;
                        float halo = Mathf.Clamp01(1f - Mathf.Abs(dist - mid) / (maxR * 0.13f)) * 0.40f;
                        a = Mathf.Clamp01(Mathf.Max(core, halo));
                    }
                    else
                    {
                        a = Mathf.Clamp01((dist - rIn) * 0.9f + 0.5f) *
                            Mathf.Clamp01((rOut - dist) * 0.9f + 0.5f);
                    }
                    px[y * size + x] = a > 0.001f ? new Color(1f, 1f, 1f, a) : Color.clear;
                }
            }
            return MakeTex(size, size, px);
        }

        private static Texture2D BuildJoystickPad(int size)
        {
            Color[] px = new Color[size * size];
            float c = (size - 1) * 0.5f;
            float rad = size * 0.485f;
            for (int y = 0; y < size; y++)
            {
                float dy = y - c;
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float disc = Mathf.Clamp01((rad - dist) * 0.8f + 0.5f);
                    if (disc <= 0.001f) { px[y * size + x] = Color.clear; continue; }

                    float r = dist / rad;
                    float a = 0.28f * disc;
                    float bright = 0.55f;

                    if (r > 0.91f && r <= 0.99f)
                    {
                        a = Mathf.Max(a, 0.78f * disc);
                        bright = 0.90f;
                    }
                    else if (Mathf.Abs(r - 0.56f) < 0.025f)
                    {
                        a = Mathf.Max(a, 0.34f);
                        bright = 0.80f;
                    }

                    float adx = Mathf.Abs(dx) / rad;
                    float ady = Mathf.Abs(dy) / rad;
                    bool horizArrow = adx > 0.68f && adx < 0.84f && ady < (0.84f - adx) * 0.75f;
                    bool vertArrow = ady > 0.68f && ady < 0.84f && adx < (0.84f - ady) * 0.75f;
                    if (horizArrow || vertArrow)
                    {
                        a = Mathf.Max(a, 0.84f);
                        bright = 0.96f;
                    }

                    px[y * size + x] = new Color(bright, bright, bright, a);
                }
            }
            return MakeTex(size, size, px);
        }

        private static Texture2D BuildJoystickThumb(int size)
        {
            Color[] px = new Color[size * size];
            float c = (size - 1) * 0.5f;
            float rad = size * 0.46f;
            for (int y = 0; y < size; y++)
            {
                float dy = y - c;
                float ny = dy / rad;
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float edge = Mathf.Clamp01((rad - dist) * 0.85f + 0.5f);
                    if (edge <= 0.001f) { px[y * size + x] = Color.clear; continue; }
                    float r = dist / rad;
                    float spec = Mathf.Clamp01(0.75f + ny * 0.22f - r * 0.22f);
                    if (r > 0.80f && r < 0.95f) spec = 1f;
                    px[y * size + x] = new Color(spec, spec, spec, edge * 0.90f);
                }
            }
            return MakeTex(size, size, px);
        }

        private static Texture2D BuildRoundedRectWH(int w, int h, float cornerR, float borderPx, bool outlineOnly)
        {
            Color[] px = new Color[w * h];
            float hx = (w - 1) * 0.5f;
            float hy = (h - 1) * 0.5f;
            float bx = hx - cornerR - 1f;
            float by = hy - cornerR - 1f;
            for (int y = 0; y < h; y++)
            {
                float qy = Mathf.Abs(y - hy) - by;
                for (int x = 0; x < w; x++)
                {
                    float qx = Mathf.Abs(x - hx) - bx;
                    float ox = qx > 0f ? qx : 0f;
                    float oy = qy > 0f ? qy : 0f;
                    float sdf = Mathf.Sqrt(ox * ox + oy * oy) + Mathf.Min(Mathf.Max(qx, qy), 0f) - cornerR;
                    float a = outlineOnly
                        ? Mathf.Clamp01((0.55f - sdf) * 0.95f) * Mathf.Clamp01((sdf + borderPx) * 0.95f)
                        : Mathf.Clamp01((0.50f - sdf) * 0.95f);
                    px[y * w + x] = a > 0.001f ? new Color(1f, 1f, 1f, a) : Color.clear;
                }
            }
            return MakeTex(w, h, px);
        }

        private static Texture2D BuildMiniMapPreview(int size)
        {
            Color[] px = new Color[size * size];
            float half = (size - 1) * 0.5f;
            float cornerR = 14f;
            float b = half - cornerR - 1f;
            Color bg = new Color(0.06f, 0.12f, 0.16f, 0.92f);
            Color lane = new Color(0.24f, 0.34f, 0.40f, 0.92f);
            Color river = new Color(0.11f, 0.36f, 0.52f, 0.95f);
            Color blueBase = new Color(0.22f, 0.76f, 1.0f, 1.0f);
            Color redBase = new Color(0.95f, 0.28f, 0.28f, 1.0f);
            Color border = new Color(0.55f, 0.74f, 0.88f, 0.85f);

            for (int y = 0; y < size; y++)
            {
                float ny = (float)y / (float)(size - 1);
                float qy = Mathf.Abs(y - half) - b;
                for (int x = 0; x < size; x++)
                {
                    float nx = (float)x / (float)(size - 1);
                    float qx = Mathf.Abs(x - half) - b;
                    float ox = qx > 0f ? qx : 0f;
                    float oy = qy > 0f ? qy : 0f;
                    float sdf = Mathf.Sqrt(ox * ox + oy * oy) + Mathf.Min(Mathf.Max(qx, qy), 0f) - cornerR;
                    float alpha = Mathf.Clamp01((0.5f - sdf) * 0.95f);
                    if (alpha <= 0.001f) { px[y * size + x] = Color.clear; continue; }

                    Color c = bg;
                    bool edgeLane = ((nx > 0.12f && nx < 0.88f) && (Mathf.Abs(ny - 0.14f) < 0.032f || Mathf.Abs(ny - 0.86f) < 0.032f)) ||
                                    ((ny > 0.12f && ny < 0.88f) && (Mathf.Abs(nx - 0.14f) < 0.032f || Mathf.Abs(nx - 0.86f) < 0.032f));
                    bool midLane = (nx > 0.14f && nx < 0.86f && ny > 0.14f && ny < 0.86f) && Mathf.Abs(nx - ny) < 0.034f;
                    bool isRiver = (nx > 0.16f && nx < 0.84f && ny > 0.16f && ny < 0.84f) && Mathf.Abs((nx + ny) - 1f) < 0.042f;
                    if (edgeLane || midLane) c = lane;
                    if (isRiver) c = river;

                    float dBlue = Mathf.Sqrt((nx - 0.17f) * (nx - 0.17f) + (ny - 0.17f) * (ny - 0.17f));
                    float dRed = Mathf.Sqrt((nx - 0.83f) * (nx - 0.83f) + (ny - 0.83f) * (ny - 0.83f));
                    if (dBlue < 0.065f) c = blueBase;
                    else if (dRed < 0.065f) c = redBase;

                    if (sdf > -2.5f) c = border;
                    c.a *= alpha;
                    px[y * size + x] = c;
                }
            }
            return MakeTex(size, size, px);
        }
    }
}
