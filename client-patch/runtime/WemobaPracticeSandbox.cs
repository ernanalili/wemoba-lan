using System;
using System.Collections.Generic;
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
        private static bool _disableTowers = false;
        private static bool _drawerOpen = false;
        private static int _controlCycleIdx = 0;
        private static BattleActor _initialControlledActor = null;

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
        private static float _nextUiRefreshRealtime = 0f;

        // ---------------- Lifecycle & Hard Online Cutoff ----------------

        public static void ResetOnBattleExit()
        {
            IsSandboxSession = false;
            HasUsedCheatThisMatch = false;
            AutoOpenOnBattleStart = false;
            _isPaused = false;
            _speedIdx = 0;
            _speedMult = 1f;
            _noCd = false;
            _godMode = false;
            _freezeMinions = false;
            _disableTowers = false;
            _drawerOpen = false;
            _controlCycleIdx = 0;
            _initialControlledActor = null;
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
            _isPaused = false;
            Time.timeScale = 1f;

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
                        cur.EnableAutoAI(true);
                    }
                    _initialControlledActor.EnableAutoAI(false);
                    Moba.BattlePlayer ctrlPlayer = battle.mPlayerManager.GetControlPlayer();
                    if (ctrlPlayer != null)
                    {
                        ctrlPlayer.BindActor(_initialControlledActor);
                    }
                    battle.mPlayerManager.SetControlPlayerId(_initialControlledActor.ActorId);
                    if (_initialControlledActor.Team != null)
                    {
                        battle.mPlayerManager.SetControlTeamType(_initialControlledActor.Team.m_TeamType);
                    }
                    if (CoreEntry.gameContext != null)
                    {
                        CoreEntry.gameContext.OwnerPlayerObjID = _initialControlledActor.ActorId;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                _initialControlledActor = null;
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

        private static void HarvestHudFont(GamePlay gp, out Font outTtf, out UIFont outBitmap)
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

        private static UITexture CreateSolidRect(GameObject parent, string name, float x, float y, int width, int height, Color color, int depth, int layer)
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

        private static UILabel CreateHudLabel(GameObject parent, string name, float x, float y, int width, int height, int fontSize, string text, Color color, int depth, int layer, Font ttf, UIFont bmFont, NGUIText.Alignment align)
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

            // 1. Compact top-center pill toggle (never clones gp.setting gear icon, never collides with top-left/top-right HUD)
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
                    anchor.side = UIAnchor.Side.Top;
                    anchor.pixelOffset = new Vector2(0f, -24f);
                    anchor.runOnlyOnce = false;
                }

                _toggleBtnLabel = CreateFlatButton(
                    _toggleRoot, "BtnToggleSandbox", 0f, 0f, 96, 34,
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
                _drawerRoot.transform.localPosition = new Vector3(0f, 24f, 0f);
                _drawerRoot.transform.localRotation = Quaternion.identity;
                _drawerRoot.transform.localScale = Vector3.one;

                UIPanel drawerPanel = _drawerRoot.AddComponent(typeof(UIPanel)) as UIPanel;
                if (drawerPanel != null)
                {
                    drawerPanel.depth = 600;
                }

                const int panelW = 460;
                const int panelH = 412;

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
                CreateSolidRect(_drawerRoot, "HeaderBar", 0f, 187f, panelW, 38, new Color(0.10f, 0.15f, 0.23f, 0.96f), 4, uiLayer);
                _drawerTitleLabel = CreateHudLabel(
                    _drawerRoot, "LblTitle", -20f, 187f, 380, 30, 19,
                    "[fbc932]沙盒控制台 · Lv.1[-]", Color.white, 6, uiLayer, hudTtf, hudBitmap, NGUIText.Alignment.Center);
                CreateFlatButton(
                    _drawerRoot, "BtnCloseDrawer", 206f, 187f, 36, 28,
                    new Color(0.45f, 0.14f, 0.16f, 0.95f), borderGold,
                    "×", 20, 8, uiLayer, hudTtf, hudBitmap,
                    new UIEventListener.VoidDelegate(OnCloseDrawerClicked));

                // Row 0: Full hero level up & down controls (4 compact buttons)
                CreateFlatButton(_drawerRoot, "BtnLevelDown", -165f, 140f, 100, 36, btnLevelDown, borderSlate, "-1级", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnLevelDownClicked));
                CreateFlatButton(_drawerRoot, "BtnLevelUp", -55f, 140f, 100, 36, btnLevelUp, borderSlate, "+1级", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnLevelUpClicked));
                CreateFlatButton(_drawerRoot, "BtnMaxLevel", 55f, 140f, 100, 36, btnLevelUp, borderGold, "满15级", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnMaxLevelClicked));
                CreateFlatButton(_drawerRoot, "BtnResetLevel", 165f, 140f, 100, 36, btnLevelDown, borderSlate, "重置1级", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnResetLevelClicked));

                // Row 1: Economy & Sustain
                CreateFlatButton(_drawerRoot, "BtnAddGold", -110f, 96f, 208, 36, btnSlate, borderSlate, "金币 +10000", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnAddGoldClicked));
                CreateFlatButton(_drawerRoot, "BtnFullRestore", 110f, 96f, 208, 36, btnSlate, borderSlate, "满血蓝 / 秒复活", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnFullRestoreClicked));

                // Row 2: Combat Cheats
                _btnNoCdLabel = CreateFlatButton(_drawerRoot, "BtnNoCd", -110f, 52f, 208, 36, btnSlate, borderSlate, "无CD无限蓝: 关", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnNoCdClicked));
                _btnGodLabel = CreateFlatButton(_drawerRoot, "BtnGodMode", 110f, 52f, 208, 36, btnSlate, borderSlate, "无敌锁血: 关", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnGodModeClicked));

                // Row 3: Time Controls
                _btnPauseLabel = CreateFlatButton(_drawerRoot, "BtnPause", -110f, 8f, 208, 36, btnSlate, borderSlate, "暂停", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnPauseClicked));
                _btnSpeedLabel = CreateFlatButton(_drawerRoot, "BtnSpeed", 110f, 8f, 208, 36, btnSlate, borderSlate, "倍速: 1x", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnSpeedClicked));

                // Row 4: Dummies
                CreateFlatButton(_drawerRoot, "BtnSpawnDummy", -110f, -36f, 208, 36, btnSlate, borderSlate, "生成敌方木桩", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnSpawnDummyClicked));
                CreateFlatButton(_drawerRoot, "BtnClearDummy", 110f, -36f, 208, 36, btnSlate, borderSlate, "清除木桩", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnClearDummyClicked));

                // Row 5: Minions & Towers
                _btnMinionLabel = CreateFlatButton(_drawerRoot, "BtnMinions", -110f, -80f, 208, 36, btnSlate, borderSlate, "兵线: 开/清兵", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnToggleMinionsClicked));
                _btnTowerLabel = CreateFlatButton(_drawerRoot, "BtnTowers", 110f, -80f, 208, 36, btnSlate, borderSlate, "禁塔攻击: 关", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnToggleTowersClicked));

                // Row 6: Hero Switch
                _btnSwitchHeroLabel = CreateFlatButton(_drawerRoot, "BtnSwitchHero", 0f, -124f, 428, 34, btnAccent, borderSlate, "切换接管英雄", 17, 10, uiLayer, hudTtf, hudBitmap, new UIEventListener.VoidDelegate(OnBtnSwitchHeroClicked));

                // Footer stats
                _dummyStatsLabel = CreateHudLabel(_drawerRoot, "LblDummyStats", 0f, -160f, 432, 24, 15, "[9ee8ff]木桩统计: 未生成[-]", Color.white, 12, uiLayer, hudTtf, hudBitmap, NGUIText.Alignment.Center);
                _telemetryLabel = CreateHudLabel(_drawerRoot, "LblTelemetry", 0f, -186f, 432, 22, 14, FormatTelemetrySummary(), new Color(0.82f, 0.88f, 0.95f, 1f), 12, uiLayer, hudTtf, hudBitmap, NGUIText.Alignment.Center);
            }
        }

        private static void SetDrawerOpen(bool open)
        {
            _drawerOpen = open;
            if (_drawerRoot != null)
            {
                _drawerRoot.SetActive(_drawerOpen);
            }
            if (_toggleBtnLabel != null)
            {
                _toggleBtnLabel.text = _drawerOpen ? "收起沙盒" : "沙盒";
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
                string sideTag = string.Empty;
                if (ctrl != null && ctrl.Team != null)
                {
                    sideTag = (ctrl.Team.m_TeamType == BattleTeamType.TeamType_Blue) ? " (蓝方)" : " (红方)";
                }
                _btnSwitchHeroLabel.text = "切换接管英雄" + sideTag;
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

        private static void OnBtnToggleMinionsClicked(GameObject go)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            HasUsedCheatThisMatch = true;
            _freezeMinions = !_freezeMinions;
            Battle battle = GetActiveBattle();
            if (battle != null)
            {
                ClearAllMinionsOnTeam(battle.mBlueTeam);
                ClearAllMinionsOnTeam(battle.mRedTeam);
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
            if (candidates.Count == 0) return;

            BattleActor prev = GetControlledActor(battle);
            if (_initialControlledActor == null && prev != null)
            {
                _initialControlledActor = prev;
            }

            _controlCycleIdx = (_controlCycleIdx + 1) % candidates.Count;
            BattleActor target = candidates[_controlCycleIdx];
            if (target == null) return;

            if (prev != null && prev != target)
            {
                prev.EnableAutoAI(true);
            }

            target.EnableAutoAI(false);
            Moba.BattlePlayer ctrlPlayer = battle.mPlayerManager.GetControlPlayer();
            if (ctrlPlayer != null)
            {
                ctrlPlayer.BindActor(target);
            }
            battle.mPlayerManager.SetControlPlayerId(target.ActorId);
            if (target.Team != null)
            {
                battle.mPlayerManager.SetControlTeamType(target.Team.m_TeamType);
            }
            if (CoreEntry.gameContext != null)
            {
                CoreEntry.gameContext.OwnerPlayerObjID = target.ActorId;
            }
            RefreshDrawerLabels();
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
