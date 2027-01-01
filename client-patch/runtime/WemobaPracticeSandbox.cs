using System;
using System.Collections.Generic;
using System.Reflection;
using MAMI;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MOBAProtocol;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Offline-only Practice Sandbox & Timescale Controller.
    /// Hard-disabled whenever WemobaLanSession.IsOnlineGame is true.
    /// Zero OnGUI, zero generic MethodSpec, zero System.Core/LINQ.
    /// </summary>
    public static class WemobaPracticeSandbox
    {
        public static bool IsSandboxSession = false;
        public static bool HasUsedCheatThisMatch = false;
        public static bool AutoOpenOnBattleStart = false;

        private static readonly float[] SpeedSteps = new float[] { 1f, 2f, 4f, 0.5f };

        private static bool _isPaused = false;
        private static int _speedIdx = 0;
        private static float _speedMult = 1f;
        private static bool _noCd = false;
        private static bool _godMode = false;
        private static bool _freezeMinions = false;
        private static int _freezeStartedAt;
        private static bool _disableTowers = false;
        private static bool _drawerOpen = false;
        private static BattleActor _initialControlledActor = null;
        private static int _initialPlayerId = 0;
        private static BattleTeamType _initialTeamType = BattleTeamType.TeamType_Blue;
        private static bool _preserveSandboxOnNextReload = false;

        private static readonly int[] _telemetry = new int[8];

        private sealed class DummyEntry
        {
            public BattleActor Actor;
            public int LastHp;
            public long TotalDamage;
            public int PeakHit;
            public float LastHitRealtime;
            public readonly List<float> HitTimes = new List<float>(32);
            public readonly List<int> HitAmounts = new List<int>(32);
        }

        private static readonly List<DummyEntry> _dummies = new List<DummyEntry>(8);
        private static int _dummySerial = 0;

        // Native NGUI references (pure UITexture + harvested dynamic font; never clones gp.setting gear sprite)
        private static Texture2D _solidWhiteTex = null;
        private const int DrawerWidth = 460;
        private const int PickerWidth = 540;
        private static GameObject _toggleRoot = null;
        private static UILabel _toggleBtnLabel = null;
        private static GameObject _drawerRoot = null;
        private static UILabel _drawerTitleLabel = null;
        private static UILabel _btnPauseLabel = null;
        private static UILabel _btnSpeedLabel = null;
        private static UILabel _btnNoCdLabel = null;
        private static UILabel _btnGodLabel = null;
        private static UILabel _btnMinionLabel = null;
        private static UILabel _btnTowerLabel = null;
        private static UILabel _btnSwitchHeroLabel = null;
        private static UILabel _dummyStatsLabel = null;
        private static UILabel _telemetryLabel = null;
        private static GameObject _pickerRoot = null;
        private static UILabel _pickerModeLabel = null;
        private static UILabel _pickerPageLabel = null;
        private static readonly UILabel[] _pickerCellLabels = new UILabel[16];
        private static readonly int[] _pickerCellHeroIds = new int[16];
        private static readonly int[] PickerIds = WemobaLanDetRandom.PickerIds();
        private static readonly string[] PickerNames = new string[PickerIds.Length];
        private static int _pickerPageIdx = 0;
        private static bool _pickerTargetEnemy = false;
        private static FieldInfo _fiHeroInfoActor = null;
        private static FieldInfo _fiHeroInfoArmRule = null;
        private static MethodInfo _miHeroInfoMoneyChanged = null;
        private static FieldInfo _fiPlaySkillActorInfo = null;
        private static bool _reflectionInitDone = false;
        private static float _nextUiRefreshRealtime = 0f;

        // ---------------- Lifecycle & Hard Online Cutoff ----------------

        public static void ResetOnBattleExit()
        {
            bool keepSandbox = _preserveSandboxOnNextReload;
            _preserveSandboxOnNextReload = false;

            IsSandboxSession = keepSandbox;
            HasUsedCheatThisMatch = false;
            AutoOpenOnBattleStart = keepSandbox;
            _isPaused = false;
            _speedIdx = 0;
            _speedMult = 1f;
            _noCd = false;
            _godMode = false;
            _freezeMinions = false;
            _disableTowers = false;
            _drawerOpen = false;
            _initialControlledActor = null;
            _temporaryActorId = 0;
            _initialPlayerId = 0;
            _initialTeamType = BattleTeamType.TeamType_Blue;
            _dummySerial = 0;
            _dummies.Clear();
            for (int i = 0; i < _telemetry.Length; i++)
            {
                _telemetry[i] = 0;
            }
            _toggleRoot = null;
            _toggleBtnLabel = null;
            _drawerRoot = null;
            _drawerTitleLabel = null;
            _btnPauseLabel = null;
            _btnSpeedLabel = null;
            _btnNoCdLabel = null;
            _btnGodLabel = null;
            _btnMinionLabel = null;
            _btnTowerLabel = null;
            _btnSwitchHeroLabel = null;
            _dummyStatsLabel = null;
            _telemetryLabel = null;
            _pickerRoot = null;
            _pickerModeLabel = null;
            _pickerPageLabel = null;
            for (int i = 0; i < _pickerCellLabels.Length; i++)
            {
                _pickerCellLabels[i] = null;
                _pickerCellHeroIds[i] = 0;
            }
            _pickerPageIdx = 0;
            _pickerTargetEnemy = false;
            _nextUiRefreshRealtime = 0f;

            Time.timeScale = 1f;
        }

        public static void OnSurrenderOrMatchEnding()
        {
            _isPaused = false;
            Time.timeScale = 1f;
        }

        public static void CleanupBeforeSettlement()
        {
            _speedIdx = 0;
            _speedMult = SpeedSteps[0];
            OnSurrenderOrMatchEnding();

            try
            {
                Battle battle = GetActiveBattle();
                for (int i = _dummies.Count - 1; i >= 0; i--)
                {
                    BattleActor d = _dummies[i].Actor;
                    if (d != null)
                    {
                        if (d.Team != null)
                        {
                            d.Team.ForceDeleteActor(d);
                        }
                        else if (battle != null)
                        {
                            if (battle.mRedTeam != null) battle.mRedTeam.ForceDeleteActor(d);
                            if (battle.mBlueTeam != null) battle.mBlueTeam.ForceDeleteActor(d);
                        }
                    }
                }
                _dummies.Clear();

                if (_initialControlledActor != null && battle != null && battle.mPlayerManager != null)
                {
                    BattleActor cur = GetControlledActor(battle);
                    if (cur != null && cur != _initialControlledActor)
                    {
                        SwitchControlToActor(battle, _initialControlledActor, true);
                    }
                    if (CoreEntry.gameContext != null)
                    {
                        CoreEntry.gameContext.OwnerPlayerObjID = _initialControlledActor.ActorId;
                        if (_initialControlledActor.actorInfo != null)
                        {
                            CoreEntry.gameContext.MobaPlayerID = _initialControlledActor.actorInfo.iRole;
                        }
                        CoreEntry.gameContext.battleTeamType = _initialTeamType;
                    }
                    battle.mPlayerManager.SetControlTeamType(_initialTeamType);
                }
            }
            catch
            {
            }
            finally
            {
                _initialControlledActor = null;
                _initialPlayerId = 0;
            }
        }

        public static bool ShouldSkipLocalDriverUpdate()
        {
            if (WemobaLanSession.IsOnlineGame) return false;
            if (_isPaused)
            {
                if (Time.timeScale != 0f) Time.timeScale = 0f;
                return true;
            }
            return false;
        }

        public static bool ShouldBlockMinionSpawn()
        {
            if (WemobaLanSession.IsOnlineGame) return false;
            return _freezeMinions;
        }

        public static void CycleSpeedMult()
        {
            if (WemobaLanSession.IsOnlineGame) return;
            _speedIdx = (_speedIdx + 1) % SpeedSteps.Length;
            _speedMult = SpeedSteps[_speedIdx];
            if (!_isPaused)
            {
                Time.timeScale = _speedMult;
            }
            RefreshDrawerLabels();
        }

        public static void RecordTelemetry(int metricId, int delta)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            if (metricId < 0 || metricId >= _telemetry.Length) return;
            _telemetry[metricId] += delta;
        }

        public static string FormatTelemetrySummary()
        {
            if (WemobaLanSession.IsOnlineGame) return "";
            return "AI遥测 | 躲避:" + _telemetry[0] + " 空放:" + _telemetry[1] + " 召技:" + _telemetry[2];
        }

        // ---------------- Per-Logic-Frame Simulation Hook ----------------

        public static void OnLocalDriverTick()
        {
            if (WemobaLanSession.IsOnlineGame) return;
            if (_isPaused) return;

            Battle battle = GetActiveBattle();
            if (battle == null) return;

            BattleActor playerActor = GetControlledActor(battle);
            if (playerActor != null && playerActor.actorInfo != null)
            {
                if (_noCd)
                {
                    ClearActorCooldownsAndFillMp(playerActor.actorInfo);
                }
                if (_godMode)
                {
                    EnforceGodMode(playerActor.actorInfo);
                }
            }

            if (_disableTowers)
            {
                SuppressAllTowers(battle);
            }

            if (_dummies.Count > 0)
            {
                UpdateDummiesTick();
            }
        }

        // ---------------- Native NGUI Lifecycle & Builder ----------------

        public static void OnGamePlayAwake(GamePlay gp)
        {
            if (gp == null) return;
            if (WemobaLanSession.IsOnlineGame ||
                !IsSandboxSession ||
                GodxRankedLocal.ranked ||
                BattleUitls.IsPVEMode() ||
                BattleUitls.IsArenaMode() ||
                GodxModesLocal.ChallengeActive())
            {
                return;
            }

            EnsureSandboxUi(gp);

            if (AutoOpenOnBattleStart)
            {
                AutoOpenOnBattleStart = false;
                SetDrawerOpen(true);
            }
            else
            {
                SetDrawerOpen(false);
            }
            RefreshDrawerLabels();
        }

        public static void TickUi()
        {
            if (WemobaLanSession.IsOnlineGame) return;

            float desiredScale = _isPaused ? 0f : _speedMult;
            if (Mathf.Abs(Time.timeScale - desiredScale) > 0.001f)
            {
                Time.timeScale = desiredScale;
            }

            float now = Time.realtimeSinceStartup;
            if (now < _nextUiRefreshRealtime) return;
            _nextUiRefreshRealtime = now + 0.25f;

            if (_drawerRoot != null && _drawerRoot.activeSelf)
            {
                RefreshTelemetryAndDummyHud(now);
            }
            else if (_dummyStatsLabel != null && _dummies.Count > 0)
            {
                RefreshTelemetryAndDummyHud(now);
            }
        }

        private static Texture2D EnsureSolidWhiteTex()
        {
            if (_solidWhiteTex == null)
            {
                _solidWhiteTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                Color[] px = new Color[] { Color.white, Color.white, Color.white, Color.white };
                _solidWhiteTex.SetPixels(px);
                _solidWhiteTex.Apply(false, false);
                _solidWhiteTex.hideFlags = HideFlags.HideAndDontSave;
            }
            return _solidWhiteTex;
        }

        internal static void HarvestHudFont(GamePlay gp, out Font outTtf, out UIFont outBitmap)
        {
            outTtf = null;
            outBitmap = null;

            UIFont fallbackBitmap = null;
            if (gp != null && gp.gameObject != null)
            {
                Component[] comps = gp.gameObject.GetComponentsInChildren(typeof(UILabel), true);
                if (comps != null)
                {
                    for (int i = 0; i < comps.Length; i++)
                    {
                        UILabel lbl = comps[i] as UILabel;
                        if (lbl == null) continue;
                        if (lbl.trueTypeFont != null)
                        {
                            outTtf = lbl.trueTypeFont;
                            return;
                        }
                        if (lbl.bitmapFont != null)
                        {
                            if (lbl.bitmapFont.isDynamic && lbl.bitmapFont.dynamicFont != null)
                            {
                                outTtf = lbl.bitmapFont.dynamicFont;
                                return;
                            }
                            if (fallbackBitmap == null) fallbackBitmap = lbl.bitmapFont;
                        }
                    }
                }
            }

            UnityEngine.Object[] allLabels = UnityEngine.Object.FindObjectsOfType(typeof(UILabel));
            if (allLabels != null)
            {
                for (int i = 0; i < allLabels.Length; i++)
                {
                    UILabel lbl = allLabels[i] as UILabel;
                    if (lbl == null) continue;
                    if (lbl.trueTypeFont != null)
                    {
                        outTtf = lbl.trueTypeFont;
                        return;
                    }
                    if (lbl.bitmapFont != null)
                    {
                        if (lbl.bitmapFont.isDynamic && lbl.bitmapFont.dynamicFont != null)
                        {
                            outTtf = lbl.bitmapFont.dynamicFont;
                            return;
                        }
                        if (fallbackBitmap == null) fallbackBitmap = lbl.bitmapFont;
                    }
                }
            }

            UnityEngine.Object[] fonts = Resources.FindObjectsOfTypeAll(typeof(Font));
            if (fonts != null)
            {
                Font anyFont = null;
                for (int i = 0; i < fonts.Length; i++)
                {
                    Font f = fonts[i] as Font;
                    if (f == null) continue;
                    if (anyFont == null) anyFont = f;
                    if (!string.IsNullOrEmpty(f.name) && f.name != "Arial")
                    {
                        outTtf = f;
                        return;
                    }
                }
                if (anyFont != null)
                {
                    outTtf = anyFont;
                    return;
                }
            }

            outBitmap = fallbackBitmap;
        }

        internal static UITexture CreateSolidRect(GameObject parent, string name, float x, float y, int width, int height, Color color, int depth, int layer)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent.transform;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UITexture tex = go.AddComponent(typeof(UITexture)) as UITexture;
            if (tex != null)
            {
                tex.mainTexture = EnsureSolidWhiteTex();
                tex.shader = Shader.Find("Unlit/Transparent Colored");
                tex.width = width;
                tex.height = height;
                tex.color = color;
                tex.depth = depth;
            }
            return tex;
        }

        internal static UILabel CreateHudLabel(GameObject parent, string name, float x, float y, int width, int height, int fontSize, string text, Color color, int depth, int layer, Font ttf, UIFont bmFont, NGUIText.Alignment align)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent.transform;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UILabel lbl = go.AddComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                if (ttf != null)
                {
                    lbl.trueTypeFont = ttf;
                }
                else if (bmFont != null)
                {
                    lbl.bitmapFont = bmFont;
                }
                lbl.fontSize = fontSize;
                lbl.width = width;
                lbl.height = height;
                lbl.color = color;
                lbl.text = text;
                lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                lbl.alignment = align;
                lbl.effectStyle = UILabel.Effect.Outline;
                lbl.effectColor = new Color(0f, 0f, 0f, 0.85f);
                lbl.effectDistance = new Vector2(1f, 1f);
                lbl.depth = depth;
            }
            return lbl;
        }

        private static UILabel CreateFlatButton(GameObject parent, string name, float x, float y, int width, int height, Color bgColor, Color borderColor, string text, int fontSize, int baseDepth, int layer, Font ttf, UIFont bmFont, UIEventListener.VoidDelegate onClick)
        {
            GameObject btnGo = new GameObject(name);
            btnGo.layer = layer;
            btnGo.transform.parent = parent.transform;
            btnGo.transform.localPosition = new Vector3(x, y, 0f);
            btnGo.transform.localRotation = Quaternion.identity;
            btnGo.transform.localScale = Vector3.one;

            CreateSolidRect(btnGo, "Border", 0f, 0f, width + 2, height + 2, borderColor, baseDepth, layer);
            CreateSolidRect(btnGo, "Bg", 0f, 0f, width, height, bgColor, baseDepth + 1, layer);

            // UICamera requires the same hit on press and release. Keep the named root
            // above the HUD hit areas, independent of the child texture's visibility.
            if (name == "BtnPrevPage" || name == "BtnNextPage")
                ((UICustomDepth)btnGo.AddComponent(typeof(UICustomDepth))).mDepth = int.MaxValue - 1;
            BoxCollider bc = btnGo.AddComponent(typeof(BoxCollider)) as BoxCollider;
            if (bc != null)
            {
                bc.size = new Vector3((float)width, (float)height, 2f);
                bc.center = Vector3.zero;
            }

            UIEventListener ev = UIEventListener.Get(btnGo);
            if (ev != null)
            {
                ev.onClick = onClick;
            }

            return CreateHudLabel(btnGo, "Label", 0f, 0f, width - 8, height - 4, fontSize, text, Color.white, baseDepth + 2, layer, ttf, bmFont, NGUIText.Alignment.Center);
        }

        // Reserve the minimap/signal and skill columns, including user-adjusted HUD insets.
        internal static void FitSandboxPanel(GameObject panel, int outerWidth, float leftReserve, float rightReserve)
        {
            float width = Screen.width * UIRoot.GetPixelSizeAdjustment(panel);
            float left = width * (WidescreenSafe55.GetSafeInsetRatio() - 0.5f) + leftReserve;
            float right = width * (0.5f - WemobaSkillMargin.GetBattleRightInsetRatio()) - rightReserve;
            float scale = Mathf.Clamp((right - left) / outerWidth, 0.45f, 1f);
            float x = (left + right) * 0.5f;
            if (right - left >= outerWidth)
                x = Mathf.Clamp(0f, left + outerWidth * 0.5f, right - outerWidth * 0.5f);
            panel.transform.localPosition = new Vector3(x, 16f, 0f);
            panel.transform.localScale = new Vector3(scale, scale, 1f);
        }

        private static void EnsureSandboxUi(GamePlay gp)
        {
            if (gp == null) return;

            int uiLayer = gp.gameObject.layer;
            Font hudTtf;
            UIFont hudBitmap;
            HarvestHudFont(gp, out hudTtf, out hudBitmap);

            Color borderGold = new Color(0.84f, 0.67f, 0.28f, 0.90f);
            Color borderSlate = new Color(0.32f, 0.45f, 0.62f, 0.85f);
            Color btnSlate = new Color(0.12f, 0.18f, 0.27f, 0.94f);
            Color btnLevelDown = new Color(0.28f, 0.15f, 0.16f, 0.95f);
            Color btnLevelUp = new Color(0.13f, 0.26f, 0.20f, 0.95f);
            Color btnAccent = new Color(0.18f, 0.24f, 0.36f, 0.95f);

            // 1. Target bar ends at +178. Lantern quick-buy starts at +232 even at 16:9 with 8% inset.
            if (_toggleRoot == null)
            {
                _toggleRoot = new GameObject("__WemobaPracticeToggleRoot__");
                _toggleRoot.layer = uiLayer;
                _toggleRoot.transform.parent = gp.transform;
                _toggleRoot.transform.localPosition = Vector3.zero;
                _toggleRoot.transform.localRotation = Quaternion.identity;
                _toggleRoot.transform.localScale = Vector3.one;

                UIPanel togglePanel = _toggleRoot.AddComponent(typeof(UIPanel)) as UIPanel;
                if (togglePanel != null)
                {
                    togglePanel.depth = 590;
                }

                UIAnchor anchor = _toggleRoot.AddComponent(typeof(UIAnchor)) as UIAnchor;
                if (anchor != null)
                {
                    // Panel coordinates scale with UIRoot and include the widescreen safe inset.
                    anchor.container = gp.gameObject;
                    anchor.side = UIAnchor.Side.Top;
                    anchor.pixelOffset = new Vector2(206f, -26f);
                    anchor.runOnlyOnce = false;
                }

                _toggleBtnLabel = CreateFlatButton(
                    _toggleRoot, "BtnToggleSandbox", 0f, 0f, 44, 38,
                    new Color(0.10f, 0.16f, 0.24f, 0.92f), borderGold,
                    "沙盒", 18, 10, uiLayer, hudTtf, hudBitmap,
                    new UIEventListener.VoidDelegate(OnToggleDrawerClicked));
            }

            // 2. Clean translucent sandbox console in upper-center area (pure UITexture rectangles, zero stretched icons)
            if (_drawerRoot == null)
            {
                _drawerRoot = new GameObject("__WemobaPracticeDrawer__");
                _drawerRoot.layer = uiLayer;
                _drawerRoot.transform.parent = gp.transform;
                _drawerRoot.transform.localRotation = Quaternion.identity;

                UIPanel drawerPanel = _drawerRoot.AddComponent(typeof(UIPanel)) as UIPanel;
                if (drawerPanel != null)
                {
                    drawerPanel.depth = 600;
                }

                const int panelW = DrawerWidth;
                const int panelH = 456;

                CreateSolidRect(_drawerRoot, "OuterBorder", 0f, 0f, panelW + 4, panelH + 4, borderGold, 1, uiLayer);
                UITexture bg = CreateSolidRect(_drawerRoot, "Backdrop", 0f, 0f, panelW, panelH, new Color(0.05f, 0.08f, 0.13f, 0.92f), 2, uiLayer);
                if (bg != null)
                {
                    BoxCollider blockClick = bg.gameObject.AddComponent(typeof(BoxCollider)) as BoxCollider;
                    if (blockClick != null)
                    {
                        blockClick.size = new Vector3((float)panelW, (float)panelH, 2f);
                    }
                }

                // Header bar + dynamic level display + explicit [×] close button
                CreateSolidRect(_drawerRoot, "HeaderBar", 0f, 209f, panelW, 38, new Color(0.10f, 0.15f, 0.23f, 0.96f), 4, uiLayer);
                _drawerTitleLabel = CreateHudLabel(
                    _drawerRoot, "LblTitle", -20f, 209f, 380, 30, 19,
                    "[fbc932]沙盒控制台 · Lv.1[-]", Color.white, 6, uiLayer, hudTtf, hudBitmap, NGUIText.Alignment.Center);
                CreateFlatButton(
                    _drawerRoot, "BtnCloseDrawer", 206f, 209f, 36, 28,
                    new Color(0.45f, 0.14f, 0.16f, 0.95f), borderGold,
                    "×", 20, 8, uiLayer, hudTtf, hudBitmap,
                    new UIEventListener.VoidDelegate(OnCloseDrawerClicked));

                // Row 0: Full hero level up & down controls (4 compact buttons)
                CreateFlatButton(_drawerRoot, "BtnLevelDown", -165f, 162f, 100, 36, btnLevelDown, borderSlate, "-1级", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnLevelDownClicked));
                CreateFlatButton(_drawerRoot, "BtnLevelUp", -55f, 162f, 100, 36, btnLevelUp, borderSlate, "+1级", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnLevelUpClicked));
                CreateFlatButton(_drawerRoot, "BtnMaxLevel", 55f, 162f, 100, 36, btnLevelUp, borderGold, "满15级", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnMaxLevelClicked));
                CreateFlatButton(_drawerRoot, "BtnResetLevel", 165f, 162f, 100, 36, btnLevelDown, borderSlate, "重置1级", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnResetLevelClicked));

                // Row 1: Economy & Sustain
                CreateFlatButton(_drawerRoot, "BtnAddGold", -110f, 118f, 208, 36, btnSlate, borderSlate, "金币 +10000", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnAddGoldClicked));
                CreateFlatButton(_drawerRoot, "BtnFullRestore", 110f, 118f, 208, 36, btnSlate, borderSlate, "满血蓝 / 秒复活", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnFullRestoreClicked));

                // Row 2: Bot Hero Level & Gold Controls (#24)
                CreateFlatButton(_drawerRoot, "BtnBotLevelUp", -144f, 74f, 136, 36, btnLevelUp, borderSlate, "人机 +1级", 16, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnBotLevelUpClicked));
                CreateFlatButton(_drawerRoot, "BtnBotMaxLevel", 0f, 74f, 136, 36, btnLevelUp, borderGold, "人机满15级", 16, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnBotMaxLevelClicked));
                CreateFlatButton(_drawerRoot, "BtnBotAddGold", 144f, 74f, 136, 36, btnAccent, borderGold, "人机 +10000金", 15, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnBotAddGoldClicked));

                // Row 3: Combat Cheats
                _btnNoCdLabel = CreateFlatButton(_drawerRoot, "BtnNoCd", -110f, 30f, 208, 36, btnSlate, borderSlate, "无CD无限蓝: 关", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnNoCdClicked));
                _btnGodLabel = CreateFlatButton(_drawerRoot, "BtnGodMode", 110f, 30f, 208, 36, btnSlate, borderSlate, "无敌锁血: 关", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnGodModeClicked));

                // Row 4: Time Controls
                _btnPauseLabel = CreateFlatButton(_drawerRoot, "BtnPause", -110f, -14f, 208, 36, btnSlate, borderSlate, "暂停", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnPauseClicked));
                _btnSpeedLabel = CreateFlatButton(_drawerRoot, "BtnSpeed", 110f, -14f, 208, 36, btnSlate, borderSlate, "倍速: 1x", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnSpeedClicked));

                // Row 5: Dummies
                CreateFlatButton(_drawerRoot, "BtnSpawnDummy", -110f, -58f, 208, 36, btnSlate, borderSlate, "生成敌方木桩", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnSpawnDummyClicked));
                CreateFlatButton(_drawerRoot, "BtnClearDummy", 110f, -58f, 208, 36, btnSlate, borderSlate, "清除木桩", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnClearDummyClicked));

                // Row 6: Minions & Towers
                _btnMinionLabel = CreateFlatButton(_drawerRoot, "BtnMinions", -110f, -102f, 208, 36, btnSlate, borderSlate, "兵线: 开/清兵", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnToggleMinionsClicked));
                _btnTowerLabel = CreateFlatButton(_drawerRoot, "BtnTowers", 110f, -102f, 208, 36, btnSlate, borderSlate, "禁塔攻击: 关", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnToggleTowersClicked));

                // Row 7: Hero Switch (Ability A: Takeover on-map hero | Ability B: Pick any of 73 heroes & seamless reload)
                _btnSwitchHeroLabel = CreateFlatButton(_drawerRoot, "BtnSwitchHero", -110f, -146f, 208, 34, btnAccent, borderSlate, "接管场上英雄", 16, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnSwitchHeroClicked));
                CreateFlatButton(_drawerRoot, "BtnPickAnyHero", 110f, -146f, 208, 34, btnAccent, borderGold, "更换任意英雄", 16, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnOpenHeroPickerClicked));

                // Footer stats
                _dummyStatsLabel = CreateHudLabel(_drawerRoot, "LblDummyStats", 0f, -182f, 432, 24, 15, "[9ee8ff]木桩统计: 未生成[-]", Color.white, 12, uiLayer, hudTtf, hudBitmap, NGUIText.Alignment.Center);
                _telemetryLabel = CreateHudLabel(_drawerRoot, "LblTelemetry", 0f, -208f, 432, 22, 14, FormatTelemetrySummary(), new Color(0.82f, 0.88f, 0.95f, 1f), 12, uiLayer, hudTtf, hudBitmap, NGUIText.Alignment.Center);
            }
        }

        private static void SetDrawerOpen(bool open)
        {
            _drawerOpen = open;
            if (_pickerRoot != null) _pickerRoot.SetActive(false);
            if (_drawerRoot != null)
            {
                if (open) FitSandboxPanel(_drawerRoot, DrawerWidth + 4, 340f, 360f);
                _drawerRoot.SetActive(_drawerOpen);
            }
            if (_toggleBtnLabel != null)
            {
                _toggleBtnLabel.text = _drawerOpen ? "收起" : "沙盒";
            }
        }

        private static void RefreshDrawerLabels()
        {
            if (_drawerTitleLabel != null)
            {
                int curLv = GetControlledActorLevel();
                _drawerTitleLabel.text = "[fbc932]沙盒控制台 · Lv." + curLv + "[-]";
            }
            if (_btnPauseLabel != null) _btnPauseLabel.text = _isPaused ? "[ffcc44]继续[-]" : "暂停";
            if (_btnSpeedLabel != null) _btnSpeedLabel.text = "倍速: " + FormatSpeed(_speedMult);
            if (_btnNoCdLabel != null) _btnNoCdLabel.text = _noCd ? "[66ff88]无CD无限蓝: 开[-]" : "无CD无限蓝: 关";
            if (_btnGodLabel != null) _btnGodLabel.text = _godMode ? "[66ff88]无敌锁血: 开[-]" : "无敌锁血: 关";
            if (_btnMinionLabel != null) _btnMinionLabel.text = _freezeMinions ? "[ff8866]兵线: 冻/已清[-]" : "兵线: 开/清兵";
            if (_btnTowerLabel != null) _btnTowerLabel.text = _disableTowers ? "[ff8866]禁塔攻击: 开[-]" : "禁塔攻击: 关";
            if (_btnSwitchHeroLabel != null)
            {
                BattleActor ctrl = GetControlledActor(GetActiveBattle());
                string heroTag = string.Empty;
                if (ctrl != null && ctrl.Team != null && ctrl.actorInfo != null)
                {
                    string side = (ctrl.Team.m_TeamType == BattleTeamType.TeamType_Blue) ? "蓝" : "红";
                    string hName = WemobaLanDetRandom.ResolveHeroName(ctrl.actorInfo.iRole);
                    if (hName.Length > 4) hName = hName.Substring(0, 4);
                    heroTag = "(" + side + ":" + hName + ")";
                }
                _btnSwitchHeroLabel.text = "接管英雄" + heroTag;
            }
            RefreshTelemetryAndDummyHud(Time.realtimeSinceStartup);
        }

        private static int GetControlledActorLevel()
        {
            BattleActor actor = GetControlledActor(GetActiveBattle());
            if (actor != null && actor.actorInfo != null && actor.actorInfo.RoleData != null && actor.actorInfo.RoleData.Level > 0)
            {
                return (int)actor.actorInfo.RoleData.Level;
            }
            return 1;
        }

        private static string FormatSpeed(float mult)
        {
            if (mult < 0.75f) return "0.5x";
            if (mult < 1.5f) return "1x";
            if (mult < 3.0f) return "2x";
            return "4x";
        }

        private static void RefreshTelemetryAndDummyHud(float now)
        {
            if (_drawerTitleLabel != null && _drawerRoot != null && _drawerRoot.activeSelf)
            {
                _drawerTitleLabel.text = "[fbc932]沙盒控制台 · Lv." + GetControlledActorLevel() + "[-]";
            }
            if (_telemetryLabel != null)
            {
                _telemetryLabel.text = FormatTelemetrySummary();
            }
            if (_dummyStatsLabel != null)
            {
                if (_dummies.Count == 0)
                {
                    _dummyStatsLabel.text = "[9ee8ff]木桩统计: 未生成[-]";
                }
                else
                {
                    DummyEntry latest = _dummies[_dummies.Count - 1];
                    int dps5s = Compute5sDps(latest, now);
                    _dummyStatsLabel.text = "[9ee8ff]木桩(" + _dummies.Count + ") 总伤:" + latest.TotalDamage + " 5sDPS:" + dps5s + " 峰值:" + latest.PeakHit + "[-]";
                }
            }
        }

        // ---------------- Sandbox Button Callbacks ----------------

        private static void OnToggleDrawerClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            SetDrawerOpen(!_drawerOpen);
            RefreshDrawerLabels();
        }

        private static void OnCloseDrawerClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            SetDrawerOpen(false);
        }

        private static void OnBtnPauseClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            _isPaused = !_isPaused;
            Time.timeScale = _isPaused ? 0f : _speedMult;
            RefreshDrawerLabels();
        }

        private static void OnBtnSpeedClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            CycleSpeedMult();
        }

        private static void OnBtnLevelUpClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            BattleActor actor = GetControlledActor(GetActiveBattle());
            if (actor == null || actor.actorInfo == null || actor.actorInfo.RoleData == null) return;
            int targetLv = (int)actor.actorInfo.RoleData.Level + 1;
            if (targetLv > 15) targetLv = 15;
            SetControlledActorLevel(actor, targetLv, false, false);
        }

        private static void OnBtnLevelDownClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            BattleActor actor = GetControlledActor(GetActiveBattle());
            if (actor == null || actor.actorInfo == null || actor.actorInfo.RoleData == null) return;
            int targetLv = (int)actor.actorInfo.RoleData.Level - 1;
            if (targetLv < 1) targetLv = 1;
            SetControlledActorLevel(actor, targetLv, false, false);
        }

        private static void OnBtnMaxLevelClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            BattleActor actor = GetControlledActor(GetActiveBattle());
            if (actor == null || actor.actorInfo == null || actor.actorInfo.RoleData == null) return;
            SetControlledActorLevel(actor, 15, true, false);
        }

        private static void OnBtnResetLevelClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            BattleActor actor = GetControlledActor(GetActiveBattle());
            if (actor == null || actor.actorInfo == null || actor.actorInfo.RoleData == null) return;
            SetControlledActorLevel(actor, 1, false, true);
        }

        private static void SetControlledActorLevel(BattleActor actor, int targetLv, bool fullRestoreOnUp, bool resetAllSkills)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.RoleData == null) return;
            if (targetLv < 1) targetLv = 1;
            if (targetLv > 15) targetLv = 15;

            ActorInfo info = actor.actorInfo;
            int curLv = (int)info.RoleData.Level;
            if (curLv < 1) curLv = 1;

            if (targetLv > curLv)
            {
                ushort addLv = (ushort)(targetLv - curLv);
                info.LevelUp(addLv);
                if (fullRestoreOnUp)
                {
                    FillActorHpAndMp(info);
                }
                RefreshDrawerLabels();
                return;
            }

            if (targetLv < curLv)
            {
                int drop = curLv - targetLv;
                ActorAttribute attrib = info.attrib;
                int oldMaxHp = (attrib != null) ? attrib.GetAttr(AttrType.EN_ATTR_MAX_HP) : 0;
                int oldHp = (attrib != null) ? attrib.GetAttr(AttrType.EN_ATTR_HP) : 0;
                int oldMaxMp = (attrib != null) ? attrib.GetAttr(AttrType.EN_ATTR_MAX_MP) : 0;
                int oldMp = (attrib != null) ? attrib.GetAttr(AttrType.EN_ATTR_MP) : 0;

                info.RoleData.Level = (ushort)targetLv;
                info.RoleData.Exp = 0u;

                if (attrib != null)
                {
                    HeroPVPAttrLevelDesc desc = ActorDataBase.GetRoleAttrLevelDesc(info.iRole);
                    if (desc != null)
                    {
                        SubtractBaseAttr(attrib, AttrType.EN_ATTR_ARMOR, (int)((long)desc.iArmorLv * (long)drop / 10000L), 0);
                        SubtractBaseAttr(attrib, AttrType.EN_ATTR_ATK, (int)((long)desc.iAttackLv * (long)drop / 10000L), 1);
                        SubtractBaseAttr(attrib, AttrType.EN_ATTR_MAGIC, (int)((long)desc.iAPLv * (long)drop / 10000L), 0);
                        SubtractBaseAttr(attrib, AttrType.EN_ATTR_MAX_HP, (int)((long)desc.iHPLv * (long)drop / 10000L), 100);
                        SubtractBaseAttr(attrib, AttrType.EN_ATTR_MAX_MP, (int)DecimalMath.Product(desc.iMPLv, drop), 0);
                        SubtractBaseAttr(attrib, AttrType.EN_ATTR_MAGIC_DEF, (int)((long)desc.iMagicDefLv * (long)drop / 10000L), 0);
                        SubtractBaseAttr(attrib, AttrType.EN_ATTR_HP_RECOVERY, (int)((long)desc.iHPRecoveryLv * (long)drop / 10000L), 0);
                        SubtractBaseAttr(attrib, AttrType.EN_ATTR_MP_RECOVER, (int)((long)desc.iMPRecoveryLv * (long)drop / 10000L), 0);
                        SubtractBaseAttr(attrib, AttrType.EN_ATTR_ATK_SPEED, desc.iAtkSpeedLv * drop, 0);
                    }

                    if (VersusStones39.Applies(info))
                    {
                        info.InitHeroDataStoneAttibute(info, -drop, 10000L);
                    }

                    int newMaxHp = attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                    if (newMaxHp > 0)
                    {
                        int newHp = (oldMaxHp > 0) ? (int)((long)oldHp * (long)newMaxHp / (long)oldMaxHp) : newMaxHp;
                        if (newHp < 1 && oldHp > 0) newHp = 1;
                        if (newHp > newMaxHp) newHp = newMaxHp;
                        attrib.SetAttr(AttrType.EN_ATTR_HP, newHp);
                    }

                    int newMaxMp = attrib.GetAttr(AttrType.EN_ATTR_MAX_MP);
                    if (newMaxMp >= 0)
                    {
                        int newMp = (oldMaxMp > 0) ? (int)((long)oldMp * (long)newMaxMp / (long)oldMaxMp) : newMaxMp;
                        if (newMp < 0) newMp = 0;
                        if (newMp > newMaxMp) newMp = newMaxMp;
                        attrib.SetAttr(AttrType.EN_ATTR_MP, newMp);
                    }
                    LanHooks.BroadcastTyped1("RefreshMP", info);
                }

                ReconcileSkillsForTargetLevel(info, targetLv, resetAllSkills);

                if (info.headInfo != null)
                {
                    info.headInfo.UpdateLevelExp();
                }
                Messenger.Broadcast("PlayerSpellPointChanged");
                LanHooks.BroadcastTyped1("ActorLevelUp", info);
                RefreshDrawerLabels();
                return;
            }

            if (resetAllSkills)
            {
                ReconcileSkillsForTargetLevel(info, targetLv, true);
                Messenger.Broadcast("PlayerSpellPointChanged");
                LanHooks.BroadcastTyped1("ActorLevelUp", info);
            }
            RefreshDrawerLabels();
        }

        private static void SubtractBaseAttr(ActorAttribute attrib, AttrType type, int delta, int minFloor)
        {
            if (attrib == null || delta <= 0) return;
            int curBase = attrib.GetAttrBase(type);
            int nextBase = curBase - delta;
            if (nextBase < minFloor) nextBase = minFloor;
            attrib.SetAttrValue(type, nextBase);
        }

        private static void ReconcileSkillsForTargetLevel(ActorInfo info, int targetLv, bool resetAllSkills)
        {
            if (info == null || info.RoleData == null) return;
            List<HeroSpellInfo> spells = info.RoleData.Spells;
            if (spells == null) return;

            int[] slotLv = new int[4];
            bool[] slotIsXp = new bool[4];

            if (!resetAllSkills)
            {
                for (int i = 0; i < spells.Count; i++)
                {
                    HeroSpellInfo sp = spells[i];
                    if (sp == null) continue;
                    int slot = sp.capIndex / 10;
                    if (slot < 1 || slot > 3) continue;
                    if ((int)sp.Level > slotLv[slot]) slotLv[slot] = (int)sp.Level;
                    if (sp.IsXP()) slotIsXp[slot] = true;
                }

                // Clamp any skill whose current rank is illegal at targetLv (e.g. ult below Lv.4/8/12)
                for (int s = 1; s <= 3; s++)
                {
                    while (slotLv[s] > 0 && !ActorDataBase.QuerySpellCanUpLevel((ushort)(slotLv[s] - 1), targetLv, slotIsXp[s]))
                    {
                        slotLv[s]--;
                    }
                }

                // If total spent points still exceed targetLv, trim from highest-rank slot (preferring ult -> skill2 -> skill1)
                while ((slotLv[1] + slotLv[2] + slotLv[3]) > targetLv)
                {
                    int pick = 3;
                    for (int s = 2; s >= 1; s--)
                    {
                        if (slotLv[s] > slotLv[pick]) pick = s;
                    }
                    if (slotLv[pick] <= 0) break;
                    slotLv[pick]--;
                }
            }

            int totalSpent = slotLv[1] + slotLv[2] + slotLv[3];
            int remainPts = targetLv - totalSpent;
            if (remainPts < 0) remainPts = 0;
            info.RoleData.SpellPoint = (uint)remainPts;

            SkillContainerArray arr = (info.behavior != null) ? info.behavior.containerArray : null;
            for (int i = 0; i < spells.Count; i++)
            {
                HeroSpellInfo sp = spells[i];
                if (sp == null) continue;
                int slot = sp.capIndex / 10;
                if (slot < 1 || slot > 3) continue;
                sp.Level = (ushort)slotLv[slot];
                if (arr != null)
                {
                    arr.FreshSkill(sp.capIndex);
                }
            }
        }

        private static void OnBtnAddGoldClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            Battle battle = GetActiveBattle();
            BattleActor actor = GetControlledActor(battle);
            if (actor == null || actor.actorInfo == null) return;

            actor.actorInfo.TestMoney = actor.actorInfo.TestMoney + 10000;
            actor.actorInfo.SyncMoney();
        }

        private static bool IsPracticeDummy(BattleActor actor)
        {
            if (actor == null) return false;
            for (int i = 0; i < _dummies.Count; i++)
            {
                if (object.ReferenceEquals(_dummies[i].Actor, actor)) return true;
            }
            return false;
        }

        private static void CollectAllBotHeroes(Battle battle, BattleActor controlled, List<BattleActor> dst)
        {
            if (battle == null || dst == null) return;
            CollectTeamBotHeroes(battle.mBlueTeam, controlled, dst);
            CollectTeamBotHeroes(battle.mRedTeam, controlled, dst);
        }

        private static void CollectTeamBotHeroes(BattleTeam team, BattleActor controlled, List<BattleActor> dst)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; i++)
            {
                BattleActor a = team.Members[i];
                if (a == null || a.IsInvalid || a.ActorType != 0 || a.actorInfo == null || a.actorInfo.RoleData == null) continue;
                if (object.ReferenceEquals(a, controlled) || IsPracticeDummy(a)) continue;
                dst.Add(a);
            }
        }

        private static void OnBtnBotLevelUpClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            Battle battle = GetActiveBattle();
            BattleActor ctrl = GetControlledActor(battle);
            List<BattleActor> bots = new List<BattleActor>(10);
            CollectAllBotHeroes(battle, ctrl, bots);
            int count = 0;
            for (int i = 0; i < bots.Count; i++)
            {
                ActorInfo info = bots[i].actorInfo;
                int curLv = (int)info.RoleData.Level;
                if (curLv < 1) curLv = 1;
                if (curLv >= 15) continue;
                info.LevelUp(1);
                if (info.headInfo != null) info.headInfo.UpdateLevelExp();
                count++;
            }
            try { TipsMgr.ShowTransParentTips(count > 0 ? ("全体人机已升级 +1（" + count + "名）") : "所有人机已满级", Color.white, new Vector3(0f, 160f, 0f), 1.4f, string.Empty); }
            catch { }
        }

        private static void OnBtnBotMaxLevelClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            Battle battle = GetActiveBattle();
            BattleActor ctrl = GetControlledActor(battle);
            List<BattleActor> bots = new List<BattleActor>(10);
            CollectAllBotHeroes(battle, ctrl, bots);
            int count = 0;
            for (int i = 0; i < bots.Count; i++)
            {
                ActorInfo info = bots[i].actorInfo;
                int curLv = (int)info.RoleData.Level;
                if (curLv < 1) curLv = 1;
                if (curLv < 15)
                {
                    info.LevelUp((ushort)(15 - curLv));
                    count++;
                }
                FillActorHpAndMp(info);
                if (info.headInfo != null) info.headInfo.UpdateLevelExp();
            }
            try { TipsMgr.ShowTransParentTips(count > 0 ? ("全体人机已升至满级15级（" + count + "名）") : "所有人机已满级", Color.white, new Vector3(0f, 160f, 0f), 1.4f, string.Empty); }
            catch { }
        }

        private static void OnBtnBotAddGoldClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            Battle battle = GetActiveBattle();
            BattleActor ctrl = GetControlledActor(battle);
            List<BattleActor> bots = new List<BattleActor>(10);
            CollectAllBotHeroes(battle, ctrl, bots);
            for (int i = 0; i < bots.Count; i++)
            {
                ActorInfo info = bots[i].actorInfo;
                info.TestMoney = info.TestMoney + 10000;
                info.SyncMoney();
            }
            try { TipsMgr.ShowTransParentTips(bots.Count > 0 ? ("全体人机已加钱 +10000（" + bots.Count + "名）") : "当前场上没有其他人机英雄", Color.white, new Vector3(0f, 160f, 0f), 1.4f, string.Empty); }
            catch { }
        }

        private static void OnBtnNoCdClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            _noCd = !_noCd;
            if (_noCd)
            {
                BattleActor actor = GetControlledActor(GetActiveBattle());
                if (actor != null && actor.actorInfo != null)
                {
                    ClearActorCooldownsAndFillMp(actor.actorInfo);
                }
            }
            RefreshDrawerLabels();
        }

        private static void OnBtnGodModeClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            _godMode = !_godMode;
            BattleActor actor = GetControlledActor(GetActiveBattle());
            if (actor != null && actor.actorInfo != null)
            {
                actor.actorInfo.god = _godMode;
                if (_godMode)
                {
                    EnforceGodMode(actor.actorInfo);
                }
            }
            RefreshDrawerLabels();
        }

        private static void OnBtnFullRestoreClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            Battle battle = GetActiveBattle();
            BattleActor actor = GetControlledActor(battle);
            if (actor == null || actor.actorInfo == null) return;

            if (actor.actorInfo.attrib != null && !actor.actorInfo.attrib.IsAlive())
            {
                actor.Respawn();
            }
            FillActorHpAndMp(actor.actorInfo);
            ClearActorCooldownsAndFillMp(actor.actorInfo);
        }

        private static void OnBtnSpawnDummyClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            Battle battle = GetActiveBattle();
            BattleActor player = GetControlledActor(battle);
            if (battle == null || player == null || player.actorInfo == null) return;

            BattleTeam enemyTeam = GetEnemyTeam(battle, player);
            if (enemyTeam == null) return;

            int actorId = (battle.mActorManager != null) ? battle.mActorManager.NextActorId : (90000 + (++_dummySerial));
            LogicVector3 pos = player.GetPosition();
            pos.x += 3500;

            int heroResId = (player.actorInfo.iRole > 0) ? player.actorInfo.iRole : 22;
            BattleHero dummy = enemyTeam.CreateHero(heroResId, actorId, 0, pos, 0, player.BirthBuilding, 0UL, 15, 0U);
            if (dummy == null) return;

            dummy.EnableAutoAI(false);
            dummy.EnableAI(false);
            if (dummy.actorInfo != null && dummy.actorInfo.attrib != null)
            {
                int maxHp = dummy.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                if (maxHp < 50000)
                {
                    dummy.actorInfo.attrib.SetAttrBase(AttrType.EN_ATTR_MAX_HP, 50000);
                    dummy.actorInfo.attrib.SetAttr(AttrType.EN_ATTR_MAX_HP, 50000);
                    maxHp = 50000;
                }
                dummy.actorInfo.attrib.SetAttr(AttrType.EN_ATTR_HP, maxHp);

                DummyEntry entry = new DummyEntry();
                entry.Actor = dummy;
                entry.LastHp = maxHp;
                entry.LastHitRealtime = Time.realtimeSinceStartup;
                _dummies.Add(entry);
            }
            RefreshDrawerLabels();
        }

        private static void OnBtnClearDummyClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            for (int i = 0; i < _dummies.Count; i++)
            {
                BattleActor d = _dummies[i].Actor;
                if (d != null && d.Team != null)
                {
                    d.Team.ForceDeleteActor(d);
                }
            }
            _dummies.Clear();
            RefreshDrawerLabels();
        }

        internal static bool IsMinionGroup(PVCSpawnMgr.SpawnGroupInfo group)
        {
            GroupSpawnOne wave = group.groupSpawnOne;
            return wave.iMonsterNum > 0 &&
                ActorDataBase.GetMonsterType(wave.astMonsterList[0].iResId) == BattleObjType.EN_ACT_TYPE_DOGFACE;
        }

        private static void OnBtnToggleMinionsClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            Battle battle = GetActiveBattle();
            if (battle == null) return;
            HasUsedCheatThisMatch = true;
            _freezeMinions = !_freezeMinions;
            if (_freezeMinions)
            {
                _freezeStartedAt = battle.AccuTime;
                WemobaSuperCreepSystem.ClearPendingWaves();
                ClearAllMinionsOnTeam(battle.mBlueTeam);
                ClearAllMinionsOnTeam(battle.mRedTeam);
            }
            else
            {
                // FillSpawnGroupDesc keys the groups by spawn-list index. Move each
                // absolute deadline by the paused duration, preserving staggered waves.
                PVCSpawnMgr mgr = battle.GetPVCSpawnMgr();
                int paused = battle.AccuTime - _freezeStartedAt;
                for (int i = 0; i < battle.PVPSpawnDesc.iGroupCnt; ++i)
                {
                    PVCSpawnMgr.SpawnGroupInfo group;
                    if (!mgr.m_CurGourpList.TryGetValue(i, out group) || !IsMinionGroup(group)) continue;
                    if (group.hasBirth) group.lastRefreshTime += paused;
                    else group.birthTime += paused;
                }
            }
            RefreshDrawerLabels();
        }

        private static void OnBtnToggleTowersClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            _disableTowers = !_disableTowers;
            Battle battle = GetActiveBattle();
            if (battle != null)
            {
                HealAndConfigureTowers(battle.mBlueTeam, _disableTowers);
                HealAndConfigureTowers(battle.mRedTeam, _disableTowers);
            }
            RefreshDrawerLabels();
        }

        private static void OnBtnSwitchHeroClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            Battle battle = GetActiveBattle();
            if (battle == null || battle.mPlayerManager == null) return;

            List<BattleActor> candidates = new List<BattleActor>(12);
            CollectAliveHeroes(battle.mBlueTeam, candidates);
            CollectAliveHeroes(battle.mRedTeam, candidates);
            if (candidates.Count <= 1) return;

            BattleActor cur = GetControlledActor(battle);
            if (_initialControlledActor == null && cur != null)
            {
                _initialControlledActor = cur;
                Moba.BattlePlayer p0 = battle.mPlayerManager.GetControlPlayer();
                if (p0 != null) _initialPlayerId = p0.PlayerId;
                if (CoreEntry.gameContext != null) _initialTeamType = CoreEntry.gameContext.battleTeamType;
            }

            int curIdx = -1;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i] == cur)
                {
                    curIdx = i;
                    break;
                }
            }
            int nextIdx = (curIdx + 1) % candidates.Count;

            BattleActor target = candidates[nextIdx];
            if (target == null || target == cur) return;

            SwitchControlToActor(battle, target, false);
            RefreshDrawerLabels();
        }

        private static int _temporaryActorId;

        private static void ResetControl(BattleActor actor)
        {
            BattleActorPicker.SetTarget(actor, null);
            actor.LastSelAim = null;
            actor.AIActorAIVisual.UnLockTarget();
            actor.m_AISystem.SetBevMoveForwardCapture(false);
            actor.m_AISystem.m_AICmdSystem.Reset();
            actor.m_AISystem.EnableCmd(true);
            actor.SetCmdMoving(false);
            WemobaCastContinuation.Clear(actor.ActorId);
            WemobaFlashIntent.Clear(actor.ActorId);
        }

        private static void RefreshPerspective(BattleTeam team, BattleActor prev, BattleActor target)
        {
            if (team == null) return;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor actor = team.Members[i];
                if (actor == null || actor.IsInvalid || actor.Team == null || actor.actorInfo == null ||
                    actor.actorInfo.IsDead() || actor.actorInfo.headInfo == null) continue;
                BloodColor expected = actor.Team.m_TeamType == target.Team.m_TeamType ? BloodColor.Ally : BloodColor.Enemy;
                if (actor == prev || actor == target || actor.actorInfo.headInfo.bloodColor != expected)
                    actor.actorInfo.headInfo.AttachToActor(actor.actorInfo, expected);
            }
        }

        private static void SwitchControlToActor(Battle battle, BattleActor target, bool isSettlementRestore)
        {
            if (battle == null || battle.mPlayerManager == null || target == null || target.actorInfo == null) return;

            Moba.BattlePlayer ctrlPlayer = battle.mPlayerManager.GetControlPlayer();
            if (ctrlPlayer == null && _initialPlayerId > 0)
            {
                ctrlPlayer = battle.mPlayerManager.GetPlayerById(_initialPlayerId);
            }
            if (ctrlPlayer == null) return;

            BattleActor prev = ctrlPlayer.GetControlledActor();

            if (target.Team == null || target.m_AISystem == null) return;
            if (HudInput.inst != null && HudInput.inst.easyJoystick != null)
                HudInput.inst.easyJoystick.StopMove();
            battle.SendCmd_MoveEnd();
            BattleActorPicker.IsJoystickInUse = false;
            BattleActorPicker.joystickIsValid = false;
            BattleActorPicker.ClickSelectedActor = null;
            LanHooks.ClearHoldNormalAttackState();
            WemobaInputBuffer.Clear("sandbox_switch");
            BattleIndicator.HideAllIndicator();

            List<BattleActor> actors = ctrlPlayer.GetActorList();
            if (prev != null && prev != target)
            {
                ResetControl(prev);
                if (_godMode) prev.actorInfo.god = false;
                if (prev.ActorId == _temporaryActorId) actors.Remove(prev);
                _temporaryActorId = 0;
                prev.EnableAI(true);
                prev.EnableAutoAI(true);
            }
            // AddBattleActor binds the player halo before the perspective switches.
            int targetListIdx = actors.IndexOf(target);
            if (targetListIdx < 0)
            {
                _temporaryActorId = target.ActorId;
                targetListIdx = actors.Count;
                actors.Add(target);
            }
            ResetControl(target);
            target.actorInfo.god = !isSettlementRestore && _godMode;

            battle.mPlayerManager.SetControlTeamType(target.Team.m_TeamType);
            if (CoreEntry.gameContext != null)
            {
                CoreEntry.gameContext.battleTeamType = target.Team.m_TeamType;
                CoreEntry.gameContext.OwnerPlayerObjID = target.ActorId;
                CoreEntry.gameContext.MobaPlayerID = target.actorInfo.iRole;
            }
            ctrlPlayer.ChangeBattleActorByIndex(targetListIdx);
            target.EnableAI(true);
            target.EnableAutoAI(false);
            RefreshPerspective(battle.mBlueTeam, prev, target);
            RefreshPerspective(battle.mRedTeam, prev, target);
            BattleIndicator.InitHalo(target.actorInfo, BattleIndicator.HaloType.HT_PLAYER);
            if (target.actorInfo.headInfo != null)
            {
                target.actorInfo.headInfo.ChangePVCBloodDisp(true);
            }

            EnsureControlledActorVisualSetup(target);
            Messenger.Broadcast("OnSetControlPlayerId");

            if (isSettlementRestore) return;

            try
            {
                if (SkillHandlerMgr.Instance != null)
                {
                    SkillHandlerMgr.Instance.Reset();
                }
            }
            catch
            {
            }

            LanHooks.BroadcastTyped1("Event_Battle_PVEHeroChange", ctrlPlayer);
            RebindAllPlaySkillActorInfos(target.actorInfo);

            try
            {
                if (battle.mShowCountCtrl != null)
                {
                    battle.mShowCountCtrl.OnSwitchCtrlActor();
                }
            }
            catch
            {
            }
            Messenger.Broadcast("PlayerSpellPointChanged");

            try
            {
                BattleEquipSystem equipSys = battle.GetBattleEquipSystem();
                if (equipSys != null)
                {
                    if (prev != null && prev != target && prev.actorInfo != null)
                    {
                        if (equipSys.GetAIArmActor(prev.actorInfo) == null)
                        {
                            equipSys.InitArmShopServer(AIActorType.PVC, prev.actorInfo);
                        }
                        equipSys.EnableActorArmAI(prev.actorInfo, true, 0u);
                    }
                    equipSys.EnableActorArmAI(target.actorInfo, false, 0u);
                    equipSys.InitPlayerArmShop(target.actorInfo);
                }
            }
            catch
            {
            }

            RebindGameHeroInfo(target.actorInfo);

            try
            {
                if (BattleCamera.Instance != null)
                {
                    BattleCamera.Instance.Reset();
                }
            }
            catch
            {
            }
        }

        private static void EnsureReflectionCached()
        {
            if (_reflectionInitDone) return;
            _reflectionInitDone = true;
            try
            {
                BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                _fiHeroInfoActor = typeof(MobaGameHeroInfo).GetField("_actorInfo", bf);
                _fiHeroInfoArmRule = typeof(MobaGameHeroInfo).GetField("armRecommendRule", bf);
                _miHeroInfoMoneyChanged = typeof(MobaGameHeroInfo).GetMethod("MoneryChanged", bf);
                _fiPlaySkillActorInfo = typeof(PlaySkill).GetField("mActorInfo", bf);
            }
            catch
            {
            }
        }

        private static void EnsureControlledActorVisualSetup(BattleActor actor)
        {
            if (actor == null || actor.actorInfo == null || actor.actorInfo.behavior == null) return;
            ActorMovement move = actor.actorInfo.behavior.actorMovement;
            if (move == null) return;
            try
            {
                Animation anim = move.GetComponent(typeof(Animation)) as Animation;
                if (anim != null)
                {
                    anim.cullingType = AnimationCullingType.AlwaysAnimate;
                }
                if (CoreEntry.m_isInHDScene)
                {
                    Rigidbody rb = move.GetComponent(typeof(Rigidbody)) as Rigidbody;
                    if (rb == null)
                    {
                        rb = move.gameObject.AddComponent(typeof(Rigidbody)) as Rigidbody;
                    }
                    if (rb != null)
                    {
                        rb.mass = 1f;
                        rb.drag = 0f;
                        rb.angularDrag = 0.05f;
                        rb.isKinematic = false;
                    }
                    if (move.gameObject.GetComponent(typeof(TouchListener)) == null)
                    {
                        move.gameObject.AddComponent(typeof(TouchListener));
                    }
                    CapsuleCollider cc = move.GetComponent(typeof(CapsuleCollider)) as CapsuleCollider;
                    if (cc != null) cc.enabled = true;
                }
            }
            catch
            {
            }
        }

        private static void RebindAllPlaySkillActorInfos(ActorInfo newActor)
        {
            if (newActor == null) return;
            EnsureReflectionCached();
            try
            {
                UnityEngine.Object[] allSkills = UnityEngine.Object.FindObjectsOfType(typeof(PlaySkill));
                if (allSkills == null) return;
                for (int i = 0; i < allSkills.Length; i++)
                {
                    PlaySkill ps = allSkills[i] as PlaySkill;
                    if (ps == null) continue;
                    if (_fiPlaySkillActorInfo != null)
                    {
                        _fiPlaySkillActorInfo.SetValue(ps, newActor);
                    }
                    try
                    {
                        ps.InitEnergyPoint(newActor.iRole);
                        ps.RefreshSkillIcon();
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private static void RebindGameHeroInfo(ActorInfo newActor)
        {
            if (newActor == null || CoreEntry.uiMgr == null || CoreEntry.uiMgr.DataRoot == null) return;
            MobaGameHeroInfo heroInfo = CoreEntry.uiMgr.DataRoot.gameHeroInfo;
            if (heroInfo == null) return;
            EnsureReflectionCached();

            try
            {
                ActorInfo.MoneyChanged moneyCb = null;
                if (_miHeroInfoMoneyChanged != null)
                {
                    moneyCb = Delegate.CreateDelegate(typeof(ActorInfo.MoneyChanged), heroInfo, _miHeroInfoMoneyChanged) as ActorInfo.MoneyChanged;
                }

                if (_fiHeroInfoActor != null)
                {
                    ActorInfo oldActor = _fiHeroInfoActor.GetValue(heroInfo) as ActorInfo;
                    if (oldActor != null && moneyCb != null)
                    {
                        oldActor.moneyChanged = (ActorInfo.MoneyChanged)Delegate.Remove(oldActor.moneyChanged, moneyCb);
                    }
                    _fiHeroInfoActor.SetValue(heroInfo, newActor);
                }

                if (_fiHeroInfoArmRule != null)
                {
                    ArmRecommendRule oldRule = _fiHeroInfoArmRule.GetValue(heroInfo) as ArmRecommendRule;
                    if (oldRule != null)
                    {
                        oldRule.UnInit();
                    }
                    ArmRecommendRule newRule = new ArmRecommendRule();
                    newRule.Init(newActor, ChapterDataCache.CurMainlandID, true, true, true);
                    _fiHeroInfoArmRule.SetValue(heroInfo, newRule);
                }

                if (moneyCb != null)
                {
                    newActor.moneyChanged = (ActorInfo.MoneyChanged)Delegate.Combine(newActor.moneyChanged, moneyCb);
                }

                heroInfo.UpdatePlayerInfo();
                heroInfo.UpdateMoney();
                if (newActor.RoleData != null)
                {
                    heroInfo.Level = newActor.RoleData.Level;
                    uint needExp = ActorDataBase.GetHeroLevelUpNeedExp(newActor.RoleData.Level);
                    if (needExp == 0u) needExp = 1u;
                    heroInfo.UpdateExp((int)newActor.RoleData.Exp, (int)needExp);
                }
                if (newActor.attrib != null)
                {
                    int maxHp = newActor.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP);
                    int curHp = newActor.attrib.GetAttrValue(AttrType.EN_ATTR_HP);
                    int maxMp = newActor.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_MP);
                    int curMp = newActor.attrib.GetAttrValue(AttrType.EN_ATTR_MP);
                    heroInfo.UpdateHP(curHp, (maxHp > 0) ? maxHp : 1);
                    heroInfo.UpdateMP(curMp, (maxMp > 0) ? maxMp : 1);
                }
                heroInfo.EnableArmShop();
                heroInfo.ForceUpdateQuickItems();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaSandbox] RebindGameHeroInfo warning: " + ex.Message);
            }
        }

        // ---------------- Ability B: Pure NGUI 73-Hero Picker Modal + Seamless Sandbox Reload ----------------

        private static void OnBtnOpenHeroPickerClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            if (_drawerRoot == null || _drawerRoot.transform == null || _drawerRoot.transform.parent == null) return;

            EnsureHeroPickerUi(_drawerRoot.transform.parent.gameObject);

            _pickerPageIdx = 0;
            RefreshHeroPickerUi();
            if (_pickerRoot != null)
            {
                FitSandboxPanel(_pickerRoot, PickerWidth + 4, 120f, 120f);
                _drawerRoot.SetActive(false);
                _pickerRoot.SetActive(true);
            }
        }

        private static void EnsureHeroPickerUi(GameObject gpRoot)
        {
            if (_pickerRoot != null || gpRoot == null) return;

            int uiLayer = gpRoot.layer;
            Font hudTtf;
            UIFont hudBitmap;
            GamePlay gp = gpRoot.GetComponent(typeof(GamePlay)) as GamePlay;
            HarvestHudFont(gp, out hudTtf, out hudBitmap);

            Color borderGold = new Color(0.84f, 0.67f, 0.28f, 0.95f);
            Color borderSlate = new Color(0.32f, 0.45f, 0.62f, 0.90f);
            Color btnSlate = new Color(0.12f, 0.18f, 0.27f, 0.95f);
            Color btnAccent = new Color(0.18f, 0.25f, 0.38f, 0.96f);

            _pickerRoot = new GameObject("__WemobaSandboxHeroPicker__");
            _pickerRoot.layer = uiLayer;
            _pickerRoot.transform.parent = gpRoot.transform;
            _pickerRoot.transform.localRotation = Quaternion.identity;

            UIPanel panel = _pickerRoot.AddComponent(typeof(UIPanel)) as UIPanel;
            if (panel != null) panel.depth = 620;

            const int w = PickerWidth;
            const int h = 388;

            CreateSolidRect(_pickerRoot, "OuterBorder", 0f, 0f, w + 4, h + 4, borderGold, 1, uiLayer);
            UITexture bg = CreateSolidRect(_pickerRoot, "Backdrop", 0f, 0f, w, h, new Color(0.04f, 0.07f, 0.12f, 0.96f), 2, uiLayer);
            if (bg != null)
            {
                BoxCollider bc = bg.gameObject.AddComponent(typeof(BoxCollider)) as BoxCollider;
                if (bc != null) bc.size = new Vector3((float)w, (float)h, 2f);
            }

            CreateSolidRect(_pickerRoot, "HeaderBar", 0f, 174f, w, 38, new Color(0.10f, 0.15f, 0.23f, 0.98f), 4, uiLayer);
            CreateHudLabel(
                _pickerRoot, "LblPickerTitle", -70f, 174f, 340, 30, 18,
                "[fbc932]沙盒更换英雄（重载对局）[-]", Color.white, 6, uiLayer, hudTtf, hudBitmap, NGUIText.Alignment.Center);

            _pickerModeLabel = CreateFlatButton(
                _pickerRoot, "BtnToggleTarget", 142f, 174f, 140, 28,
                btnAccent, borderGold, "目标: 我方主角", 15, 8, uiLayer, hudTtf, hudBitmap,
                new UIEventListener.VoidDelegate(OnPickerToggleTargetClicked));

            CreateFlatButton(
                _pickerRoot, "BtnClosePicker", 244f, 174f, 36, 28,
                new Color(0.45f, 0.14f, 0.16f, 0.95f), borderGold, "×", 20, 8, uiLayer, hudTtf, hudBitmap,
                new UIEventListener.VoidDelegate(OnPickerCloseClicked));

            const int cols = 4;
            const int cellW = 122;
            const int cellH = 54;
            const float startX = -192f;
            const float startY = 110f;
            const float stepX = 128f;
            const float stepY = 64f;

            for (int i = 0; i < 16; i++)
            {
                int r = i / cols;
                int c = i % cols;
                float cx = startX + c * stepX;
                float cy = startY - r * stepY;
                string btnName = "BtnHeroCell_" + i;
                _pickerCellLabels[i] = CreateFlatButton(
                    _pickerRoot, btnName, cx, cy, cellW, cellH,
                    btnSlate, borderSlate, "", 15, 10, uiLayer, hudTtf, hudBitmap,
                    new UIEventListener.VoidDelegate(OnPickerHeroCellClicked));
                _pickerCellLabels[i].effectStyle = UILabel.Effect.None;
                _pickerCellLabels[i].overflowMethod = UILabel.Overflow.ClampContent;
            }

            CreateFlatButton(_pickerRoot, "BtnPrevPage", -160f, -153f, 148, 54, btnAccent, borderSlate, "上一页", 18, 30, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnPickerPrevPageClicked));
            _pickerPageLabel = CreateHudLabel(_pickerRoot, "LblPage", 0f, -158f, 160, 30, 16, "1 / 5", Color.white, 12, uiLayer, hudTtf, hudBitmap, NGUIText.Alignment.Center);
            CreateFlatButton(_pickerRoot, "BtnNextPage", 160f, -153f, 148, 54, btnAccent, borderSlate, "下一页", 18, 30, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnPickerNextPageClicked));
        }

        private static void RefreshHeroPickerUi()
        {
            if (_pickerRoot == null) return;
            int total = PickerIds.Length;
            int totalPages = (total > 0) ? ((total + 15) / 16) : 1;
            if (_pickerPageIdx < 0) _pickerPageIdx = 0;
            if (_pickerPageIdx >= totalPages) _pickerPageIdx = totalPages - 1;

            if (_pickerModeLabel != null)
            {
                _pickerModeLabel.text = _pickerTargetEnemy ? "[ff8866]目标: 敌方英雄[-]" : "[66ff88]目标: 我方主角[-]";
            }
            if (_pickerPageLabel != null)
            {
                _pickerPageLabel.text = (_pickerPageIdx + 1) + " / " + totalPages + " (" + total + "人)";
            }

            int baseIdx = _pickerPageIdx * 16;
            for (int i = 0; i < 16; i++)
            {
                int idx = baseIdx + i;
                UILabel lbl = _pickerCellLabels[i];
                if (lbl == null || lbl.transform == null || lbl.transform.parent == null) continue;
                GameObject cellGo = lbl.transform.parent.gameObject;

                if (idx < total)
                {
                    int id = PickerIds[idx];
                    _pickerCellHeroIds[i] = id;
                    if (PickerNames[idx] == null)
                    {
                        PickerNames[idx] = HeroCache.GetHeroName(id) + "\n[99b8d8]#" + id + "[-]";
                    }
                    lbl.text = PickerNames[idx];
                    if (!cellGo.activeSelf) cellGo.SetActive(true);
                }
                else
                {
                    _pickerCellHeroIds[i] = 0;
                    cellGo.SetActive(false);
                }
            }
        }

        private static void OnPickerToggleTargetClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            _pickerTargetEnemy = !_pickerTargetEnemy;
            RefreshHeroPickerUi();
        }

        private static void OnPickerPrevPageClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            if (_pickerPageIdx == 0) return;
            _pickerPageIdx--;
            RefreshHeroPickerUi();
        }

        private static void OnPickerNextPageClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            if ((_pickerPageIdx + 1) * 16 >= PickerIds.Length) return;
            _pickerPageIdx++;
            RefreshHeroPickerUi();
        }

        private static void OnPickerCloseClicked(GameObject go)
        {
            SetDrawerOpen(true);
        }

        private static void OnPickerHeroCellClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame || go == null) return;
            string name = go.name;
            const string prefix = "BtnHeroCell_";
            if (string.IsNullOrEmpty(name) || !name.StartsWith(prefix)) return;

            int slotIdx;
            if (!int.TryParse(name.Substring(prefix.Length), out slotIdx)) return;
            if (slotIdx < 0 || slotIdx >= 16) return;

            int pickedHeroId = _pickerCellHeroIds[slotIdx];
            if (pickedHeroId <= 0) return;

            SetDrawerOpen(true);
            ReloadOfflineSandboxWithHero(pickedHeroId, _pickerTargetEnemy);
        }

        private static void ReloadOfflineSandboxWithHero(int newHeroId, bool replaceEnemy)
        {
            if (WemobaLanSession.IsOnlineGame || newHeroId <= 0) return;
            try
            {
                Battle battle = GetActiveBattle();
                GameContext gc = CoreEntry.gameContext;
                if (gc == null || CoreEntry.transActionMgr == null) return;

                int[] blueIds = ExtractTeamHeroIds(battle != null ? battle.mBlueTeam : null, BattleServerLogicCtrl.myTeam, 22);
                int[] redIds = ExtractTeamHeroIds(battle != null ? battle.mRedTeam : null, BattleServerLogicCtrl.enemyTeam, 23);

                bool playerIsRed = WemobaOfflineCustomRoom.IsInBattle && (WemobaOfflineCustomRoom.PlayerTeam == 2);
                int[] myIds = playerIsRed ? redIds : blueIds;
                int[] enemyIds = playerIsRed ? blueIds : redIds;

                if (replaceEnemy)
                {
                    enemyIds[0] = newHeroId;
                }
                else
                {
                    myIds[0] = newHeroId;
                }

                MBHeroData[] myLineup = BuildOfflineLineup(myIds);
                MBHeroData[] enemyLineup = BuildOfflineLineup(enemyIds);

                BattleServerLogicCtrl.myTeam = myIds;
                BattleServerLogicCtrl.enemyTeam = enemyIds;
                GodxBotRoster.Begin(myLineup, enemyLineup);

                MBHeroData[] blueLineup = playerIsRed ? enemyLineup : myLineup;
                MBHeroData[] redLineup = playerIsRed ? myLineup : enemyLineup;

                gc.InitLocalTeam(blueLineup, redLineup);
                gc.SetOwnerPlayerID(myIds[0]);
                gc.battleTeamType = playerIsRed ? BattleTeamType.TeamType_Red : BattleTeamType.TeamType_Blue;

                int realMapId = (BattleServerLogicCtrl.iMapID > 0) ? BattleServerLogicCtrl.iMapID : ChapterDataCache.CurEnterMainlandID;
                if (realMapId == 3) realMapId = 1;
                if (realMapId <= 0) realMapId = 1;
                gc.InitMap(realMapId);

                BattleServerLogicCtrl.Default = false;
                GodxRankedLocal.ranked = false;
                GodxRankedLocal.StartBattle();

                _preserveSandboxOnNextReload = true;
                _isPaused = false;
                Time.timeScale = 1f;
                CoreEntry.transActionMgr.ChangeScene(SceneType.MobaEntry, "MobaEntry", false);
            }
            catch (Exception ex)
            {
                _preserveSandboxOnNextReload = false;
                Debug.LogWarning("[WemobaSandbox] ReloadOfflineSandboxWithHero error: " + ex);
            }
        }

        private static int[] ExtractTeamHeroIds(BattleTeam team, int[] fallbackIds, int defaultHeroId)
        {
            List<int> ids = new List<int>(5);
            if (team != null)
            {
                List<BattleActor> heroes = null;
                team.GetMembersByType(BattleActorType.BattleActorTypeHero, ref heroes);
                if (heroes != null)
                {
                    for (int i = 0; i < heroes.Count; i++)
                    {
                        BattleActor h = heroes[i];
                        if (h == null || h.actorInfo == null || IsDummyActor(h)) continue;
                        if (h.actorInfo.iRole > 0)
                        {
                            ids.Add(h.actorInfo.iRole);
                        }
                    }
                }
            }
            if (ids.Count == 0 && fallbackIds != null && fallbackIds.Length > 0)
            {
                for (int i = 0; i < fallbackIds.Length; i++)
                {
                    if (fallbackIds[i] > 0) ids.Add(fallbackIds[i]);
                }
            }
            if (ids.Count == 0)
            {
                ids.Add(defaultHeroId);
            }
            return ids.ToArray();
        }

        private static MBHeroData[] BuildOfflineLineup(int[] heroIds)
        {
            MBHeroData[] arr = new MBHeroData[heroIds.Length];
            for (int i = 0; i < heroIds.Length; i++)
            {
                HeroDataCS hd = new HeroDataCS();
                hd.wID = (ushort)heroIds[i];
                hd.dwUsingSkin = 0u;
                arr[i] = MBHeroData.CreateHeroDataBySeverData(hd);
            }
            return arr;
        }

        // ---------------- Internal Battle Helpers ----------------

        private static Battle GetActiveBattle()
        {
            if (BattleDriver.Instance == null) return null;
            return BattleDriver.Instance.CurrentBattle;
        }

        private static BattleActor GetControlledActor(Battle battle)
        {
            if (battle == null || battle.mPlayerManager == null) return null;
            Moba.BattlePlayer player = battle.mPlayerManager.GetControlPlayer();
            if (player == null) return null;
            return player.GetControlledActor();
        }

        private static BattleTeam GetEnemyTeam(Battle battle, BattleActor actor)
        {
            if (battle == null || actor == null) return null;
            if (actor.Team == battle.mBlueTeam) return battle.mRedTeam;
            return battle.mBlueTeam;
        }

        private static void FillActorHpAndMp(ActorInfo info)
        {
            if (info == null || info.attrib == null) return;
            int maxHp = info.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
            if (maxHp > 0) info.attrib.SetAttr(AttrType.EN_ATTR_HP, maxHp);
            int maxMp = info.attrib.GetAttr(AttrType.EN_ATTR_MAX_MP);
            if (maxMp > 0) info.attrib.SetAttr(AttrType.EN_ATTR_MP, maxMp);
        }

        private static void EnforceGodMode(ActorInfo info)
        {
            if (info == null || info.attrib == null) return;
            info.god = true;
            int maxHp = info.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
            if (maxHp > 0 && info.attrib.GetAttr(AttrType.EN_ATTR_HP) < maxHp)
            {
                info.attrib.SetAttr(AttrType.EN_ATTR_HP, maxHp);
            }
        }

        private static void ClearActorCooldownsAndFillMp(ActorInfo info)
        {
            if (info == null) return;
            if (info.attrib != null)
            {
                int maxMp = info.attrib.GetAttr(AttrType.EN_ATTR_MAX_MP);
                if (maxMp > 0 && info.attrib.GetAttr(AttrType.EN_ATTR_MP) < maxMp)
                {
                    info.attrib.SetAttr(AttrType.EN_ATTR_MP, maxMp);
                }
            }
            if (info.behavior == null || info.behavior.containerArray == null) return;

            SkillContainerArray arr = info.behavior.containerArray;
            ClearContainerCooldown(arr.GetCommon());
            ClearContainerCooldown(arr.GetTalent());
            ClearContainerCooldown(arr.GetProps());
            ClearContainerCooldown(arr.GetPassive());
        }

        private static void ClearContainerCooldown(SkillContainer sc)
        {
            if (sc != null)
            {
                sc.ClearCoolDown();
            }
        }

        private static void ClearAllMinionsOnTeam(BattleTeam team)
        {
            if (team == null) return;
            List<BattleActor> minions = null;
            team.GetMembersByType(BattleActorType.BattleActorTypeDogface, ref minions);
            if (minions == null) return;
            for (int i = minions.Count - 1; i >= 0; i--)
            {
                BattleActor m = minions[i];
                if (m != null)
                {
                    // ForceDeleteActor hides the unit without BattleActor.OnDead.
                    // Release its spawn slot exactly once, even if death processing follows.
                    if (!m.actorInfo.IsDead() && m.GetPvcGroupID() >= 0)
                    {
                        m.OwnerBattle.GetPVCSpawnMgr().OnBattleActorDead(m);
                        m.SetPvcGroupID(-1);
                    }
                    team.ForceDeleteActor(m);
                }
            }
        }

        private static void SuppressAllTowers(Battle battle)
        {
            SuppressTeamTowers(battle.mBlueTeam);
            SuppressTeamTowers(battle.mRedTeam);
        }

        private static void SuppressTeamTowers(BattleTeam team)
        {
            if (team == null) return;
            List<BattleActor> towers = null;
            team.GetMembersByType(BattleActorType.BattleActorTypeTower, ref towers);
            if (towers == null) return;
            for (int i = 0; i < towers.Count; i++)
            {
                BattleActor t = towers[i];
                if (t == null) continue;
                t.EnableAI(false);
                t.curAim = null;
                if (t.actorInfo != null && t.actorInfo.behavior != null && t.actorInfo.behavior.containerArray != null)
                {
                    t.actorInfo.behavior.containerArray.StopAllSkill();
                }
            }
        }

        private static void HealAndConfigureTowers(BattleTeam team, bool disableAttack)
        {
            if (team == null) return;
            List<BattleActor> towers = null;
            team.GetMembersByType(BattleActorType.BattleActorTypeTower, ref towers);
            if (towers == null) return;
            for (int i = 0; i < towers.Count; i++)
            {
                BattleActor t = towers[i];
                if (t == null) continue;
                t.EnableAI(!disableAttack);
                if (disableAttack) t.curAim = null;
                if (t.actorInfo != null)
                {
                    FillActorHpAndMp(t.actorInfo);
                }
            }
        }

        private static void CollectAliveHeroes(BattleTeam team, List<BattleActor> dst)
        {
            if (team == null) return;
            List<BattleActor> heroes = null;
            team.GetMembersByType(BattleActorType.BattleActorTypeHero, ref heroes);
            if (heroes == null) return;
            for (int i = 0; i < heroes.Count; i++)
            {
                BattleActor h = heroes[i];
                if (h == null || h.actorInfo == null || h.actorInfo.attrib == null) continue;
                if (!h.actorInfo.attrib.IsAlive()) continue;
                if (IsDummyActor(h)) continue;
                dst.Add(h);
            }
        }

        private static bool IsDummyActor(BattleActor actor)
        {
            for (int i = 0; i < _dummies.Count; i++)
            {
                if (_dummies[i].Actor == actor) return true;
            }
            return false;
        }

        private static void UpdateDummiesTick()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = _dummies.Count - 1; i >= 0; i--)
            {
                DummyEntry d = _dummies[i];
                if (d.Actor == null || d.Actor.actorInfo == null || d.Actor.actorInfo.attrib == null)
                {
                    _dummies.RemoveAt(i);
                    continue;
                }

                d.Actor.EnableAI(false);
                d.Actor.EnableAutoAI(false);

                int maxHp = d.Actor.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                int curHp = d.Actor.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_HP);

                if (curHp < d.LastHp)
                {
                    int dmg = d.LastHp - curHp;
                    d.TotalDamage += dmg;
                    if (dmg > d.PeakHit) d.PeakHit = dmg;
                    d.LastHitRealtime = now;
                    d.HitTimes.Add(now);
                    d.HitAmounts.Add(dmg);
                }

                // Prevent dummy from dying so DPS testing stays uninterrupted
                if (maxHp > 0 && curHp < maxHp / 10)
                {
                    d.Actor.actorInfo.attrib.SetAttr(AttrType.EN_ATTR_HP, maxHp);
                    curHp = maxHp;
                }
                else if (maxHp > 0 && curHp < maxHp && (now - d.LastHitRealtime) >= 3.0f)
                {
                    // Auto full-heal after 3s out of combat
                    d.Actor.actorInfo.attrib.SetAttr(AttrType.EN_ATTR_HP, maxHp);
                    curHp = maxHp;
                }

                d.LastHp = curHp;
            }
        }

        private static int Compute5sDps(DummyEntry d, float now)
        {
            float cutoff = now - 5.0f;
            int sum = 0;
            for (int i = d.HitTimes.Count - 1; i >= 0; i--)
            {
                if (d.HitTimes[i] < cutoff)
                {
                    d.HitTimes.RemoveAt(i);
                    d.HitAmounts.RemoveAt(i);
                }
                else
                {
                    sum += d.HitAmounts[i];
                }
            }
            return sum / 5;
        }
    }
}
