using MAMI;
using MAMI_Logic;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    // Local HUD/input only. Never consulted when replaying an authoritative frame.
    internal static class WemobaWildRiftTargeting
    {
        private const string Key = "Wemoba_TargetLockStyle_v1";
        private static int _style = -1;
        private static EnemyListCtrl _list;
        private static bool _laidOut, _listening;
        private static float _nextScan;
        private static readonly Collider[] _hits = new Collider[5];
        private static readonly bool[] _added = new bool[5];
        private static readonly bool[] _enabled = new bool[5];
        private static readonly Vector3[] _scales = new Vector3[5];

        internal static int Style
        {
            get
            {
                if (_style < 0)
                {
                    _style = PlayerPrefs.GetInt(Key, 0);
                    if (_style < 0 || _style > 2) _style = 0;
                }
                return _style;
            }
        }

        internal static string Label
        {
            get { return "手游锁敌:" + (Style == 0 ? "原版" : Style == 1 ? "头像" : "拖拽"); }
        }

        internal static bool Enabled
        {
            get
            {
                if (Style == 0 || BattleUitls.IsArenaMode()) return false;
                Battle battle = BattleUitls.CurrentBattle;
                return battle != null && !battle.IsGuideMode() &&
                    (WemobaLanSession.IsOnlineGame || WemobaOfflineCustomRoom.IsInBattle ||
                     (!battle.IsPveMobaMode() && (MobaGameType.gameType == GameType.PVP || MobaGameType.gameType == GameType.SINGLE)));
            }
        }

        internal static void Cycle(GameObject button)
        {
            SetStyle((Style + 1) % 3, true);
        }

        internal static void SetStyle(int style, bool showToast)
        {
            if (style < 0 || style > 2) style = 0;
            LanHooks.ClearHoldNormalAttackState();
            _style = style;
            PlayerPrefs.SetInt(Key, _style);
            PlayerPrefs.Save();
            if (_list != null)
            {
                if (!Enabled && _laidOut)
                {
                    Restore();
                    if (!_list.ShowEnemyHeadItem()) _list.OnResetUI();
                }
                _list.UIModeSettingChanged();
                Tick();
            }
            Messenger.Broadcast("UI_UIShowEnemyTargetSettingChanged");
            WemobaSkillMargin.RefreshAllLabels();
            WemobaHomeBgSettingsUi.RefreshTargetStyle();
            if (showToast)
            {
                string tip = (_style == 0)
                    ? "LOL手游切敌：已切换为「原版切敌」"
                    : ((_style == 1)
                        ? "LOL手游切敌：已开启「手游头像锁敌」（点击敌方头像锁敌/再点解锁）"
                        : "LOL手游切敌：已开启「手游头像+普攻拖拽锁敌」（支持360°拖拽普攻键锁敌）");
                WemobaHomeBgSettingsUi.ShowSettingsToast(tip);
            }
        }

        internal static bool Skip(EnemyListCtrl list, ActorInfo info)
        {
            BattleActor a = info != null ? info.battleActor : null;
            if (a == null || a.IsInvalid || a.ActorType != 0 || a.Team == null || list.enemies == null) return true;
            for (int i = 0; i < list.enemies.Count; ++i)
            {
                EnemyItem item = list.enemies[i];
                ActorInfo other = item != null ? item.actorInfo : null;
                if (other == null || other.battleActor == null || other.battleActor.ActorId != a.ActorId) continue;
                if (!object.ReferenceEquals(other.battleActor, a) && other.battleActor.IsInvalid)
                    list.InitEnemyItem(a, i);
                return true;
            }
            return false;
        }

        internal static void Layout(EnemyListCtrl list)
        {
            if (!object.ReferenceEquals(_list, list))
            {
                if (_laidOut) Restore();
                _list = list;
            }
            if (!Enabled || list.enemies == null) return;
            for (int i = 0; i < list.enemies.Count && i < 5; ++i)
            {
                EnemyItem item = list.enemies[i];
                if (item == null) continue;
                Transform t = item.transform;
                if (!_laidOut)
                {
                    _scales[i] = t.localScale;
                    _hits[i] = item.collider;
                    _enabled[i] = _hits[i] != null && _hits[i].enabled;
                    _added[i] = _hits[i] == null;
                    if (_added[i])
                    {
                        BoxCollider box = item.gameObject.AddComponent(typeof(BoxCollider)) as BoxCollider;
                        box.size = new Vector3(56f, 56f, 1f);
                        _hits[i] = box;
                    }
                    _hits[i].enabled = false;
                }
                // Follow the HUD's own safe-area anchors, including skill margin updates.
                Transform slot = list.EnemyHeros.transform.Find("Layout1/Slot" + (i + 1));
                if (slot != null) t.parent = slot;
                t.localPosition = Vector3.zero;
                t.localScale = Vector3.one;
                if (item.actorInfo == null) item.Mode = 0;
                else item.ChangeMode(0);
                item.Show();
            }
            _laidOut = true;
            _nextScan = 0f;
            if (!_listening && Style == 2)
            {
                FingerRecognizer.On_FingerMoveHandler += Move;
                _listening = true;
            }
        }

        private static void Restore()
        {
            if (_listening) FingerRecognizer.On_FingerMoveHandler -= Move;
            _listening = false;
            LanHooks.ClearHoldNormalAttackState();
            for (int i = 0; i < 5; ++i)
            {
                if (_hits[i] != null)
                {
                    _hits[i].enabled = _enabled[i];
                    if (_added[i]) Object.Destroy(_hits[i]);
                }
                _hits[i] = null;
                if (_list != null && _list.enemies != null && i < _list.enemies.Count && _list.enemies[i] != null)
                    _list.enemies[i].transform.localScale = _scales[i];
            }
            _laidOut = false;
            if (_panel != null) Object.Destroy(_panel);
            if (_ringTexture != null) Object.Destroy(_ringTexture);
            _panel = null;
            _line = _ring = null;
            _ringTexture = null;
        }

        internal static void Detach(EnemyListCtrl list)
        {
            if (!object.ReferenceEquals(list, _list)) return;
            if (_laidOut) Restore();
            _list = null;
        }

        internal static void Tick()
        {
            if (_list == null || !Enabled)
            {
                if (_laidOut) Restore();
                return;
            }
            if (!_laidOut) Layout(_list);
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (!_laidOut || owner == null || owner.IsInvalid || owner.Team == null || owner.OwnerBattle == null) return;
            if (_list.enemyHeroCount < 5 && Time.realtimeSinceStartup >= _nextScan)
            {
                _nextScan = Time.realtimeSinceStartup + .5f;
                BattleTeam team = owner.OwnerBattle.GetOppositeTeam(owner.Team);
                if (team != null && team.Members != null)
                    for (int i = 0; i < team.Members.Count; ++i)
                    {
                        BattleActor a = team.Members[i];
                        if (a != null && !a.IsInvalid && a.ActorType == 0 && a.actorInfo != null)
                            _list.InitMapObj(a.actorInfo);
                    }
            }
            for (int i = 0; i < 5 && i < _list.enemies.Count; ++i)
                if (_hits[i] != null)
                {
                    EnemyItem item = _list.enemies[i];
                    bool selectable = item != null && item.actorInfo != null && owner.actorInfo != null && item.CanbeSelect();
                    if (_hits[i].enabled != selectable) _hits[i].enabled = selectable;
                }
        }

        private static FingerGestures.Finger _finger;
        private static bool _dragging;
        private static BattleActor _candidate;
        internal static bool Tracking { get { return _finger != null; } }
        internal static int CandidateId { get { return _candidate == null ? 0 : _candidate.ActorId; } }

        internal static void Begin(FingerGestures.Finger finger)
        {
            if (Style == 2 && Enabled) _finger = finger;
        }

        internal static bool Cancel()
        {
            if (!Tracking) return false;
            _finger = null;
            _dragging = false;
            _candidate = null;
            if (_panel != null) _panel.SetActive(false);
            return true;
        }

        private static void Move(FingerEvent e)
        {
            if (Tracking && e != null && e.Finger != null && e.Finger.Index == _finger.Index)
                Aim(e.Position, true);
        }

        internal static bool Aim(Vector2 position, bool draw)
        {
            Vector2 delta = position - _finger.StartPosition;
            float length = delta.magnitude;
            float dead = Mathf.Max(26f, Screen.height * .032f);
            if (!_dragging && length < dead) return false;
            _dragging = true; // Returning to center cancels, never resumes hold fire.
            BattleActor previous = _candidate;
            _candidate = null;
            if (_panel != null && _panel.activeSelf && length <= dead * .65f) _panel.SetActive(false);
            if (length <= dead * .65f) return true;
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            Camera cam = BattleCamera.Instance != null ? BattleCamera.Instance.camera : null;
            if (cam == null) cam = Camera.main;
            if (cam == null || !WemobaLanLockstepDriver.CanUnlock(owner) || owner.OwnerBattle == null || owner.Team == null)
            {
                if (_panel != null) _panel.SetActive(false);
                return true;
            }
            Vector3 origin = cam.WorldToScreenPoint(Feet(owner));
            Vector2 direction = delta / length;
            float reach = Mathf.Clamp01((length - dead) / Mathf.Max(1f, Screen.height * .18f));
            float score = -1f;
            Scan(owner.OwnerBattle.GetOppositeTeam(owner.Team), owner, previous, cam, origin, direction, reach, ref score);
            Scan(owner.OwnerBattle.WhiteTeam, owner, previous, cam, origin, direction, reach, ref score);
            if (draw && origin.z > 0f)
            {
                Vector3 end = _candidate == null ? origin + (Vector3)(direction * length) : cam.WorldToScreenPoint(Feet(_candidate));
                Draw(origin, end);
            }
            return true;
        }

        private static Vector3 Feet(BattleActor a)
        {
            return a.actorInfo.sceneObj != null ? a.actorInfo.sceneObj.transform.position : a.actorInfo.Position.ToFloat();
        }

        private static void Scan(BattleTeam team, BattleActor owner, BattleActor previous, Camera cam,
            Vector3 origin, Vector2 direction, float reach, ref float best)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor a = team.Members[i];
                // CanPick calls CanBeSelect(owner), including grass/stealth visibility.
                if (a == null || a.ActorType < 0 || a.ActorType > 6 || a.m_HideController == null ||
                    !WemobaLanLockstepDriver.CanPick(owner, a)) continue;
                float distance = (a.actorInfo.Position - owner.actorInfo.Position).magnitudeD4;
                if (distance >= BattleActorPicker.outViewRange) continue;
                Vector3 screen = cam.WorldToScreenPoint(Feet(a));
                if (screen.z <= 0f) continue;
                Vector2 offset = screen - origin;
                float dot = Vector2.Dot(direction, offset.normalized);
                if (dot < .70710678f) continue;
                float value = dot - .48f * Mathf.Abs(distance / BattleActorPicker.outViewRange - reach);
                if (object.ReferenceEquals(a, previous)) value += .04f;
                if (value > best || (value == best && a.ActorId < CandidateId))
                {
                    best = value;
                    _candidate = a;
                }
            }
        }

        private static GameObject _panel;
        private static UITexture _line, _ring;
        private static Texture2D _ringTexture;

        private static UITexture Marker(string name, Texture texture)
        {
            GameObject go = new GameObject(name);
            go.layer = _panel.layer;
            go.transform.parent = _panel.transform;
            go.transform.localScale = Vector3.one;
            go.transform.localRotation = Quaternion.identity;
            UITexture widget = go.AddComponent(typeof(UITexture)) as UITexture;
            widget.mainTexture = texture;
            widget.shader = Shader.Find("Unlit/Transparent Colored");
            widget.color = new Color(.3f, 1f, .92f, .85f);
            return widget;
        }

        private static void Draw(Vector3 start, Vector3 end)
        {
            if (_list == null || _list.EnemyHeros == null) return;
            GameObject root = _list.EnemyHeros;
            Camera ui = NGUITools.FindCameraForLayer(root.layer);
            if (ui == null) ui = UICamera.mainCamera;
            if (ui == null) return;
            if (_panel == null)
            {
                _panel = new GameObject("__WemobaDragAim__");
                _panel.layer = root.layer;
                _panel.transform.parent = root.transform;
                _panel.transform.localPosition = Vector3.zero;
                _panel.transform.localRotation = Quaternion.identity;
                _panel.transform.localScale = Vector3.one;
                UIPanel panel = _panel.AddComponent(typeof(UIPanel)) as UIPanel;
                panel.depth = 500;
                _line = Marker("Direction", Texture2D.whiteTexture);
                _line.height = 3;
                _ringTexture = new Texture2D(64, 64, TextureFormat.RGBA32, false);
                Color[] pixels = new Color[64 * 64];
                for (int y = 0; y < 64; ++y)
                    for (int x = 0; x < 64; ++x)
                    {
                        float radius = Mathf.Sqrt((x - 31.5f) * (x - 31.5f) + (y - 31.5f) * (y - 31.5f));
                        pixels[y * 64 + x] = new Color(1f, 1f, 1f, Mathf.Clamp01(2.5f - Mathf.Abs(radius - 29f)));
                    }
                _ringTexture.SetPixels(pixels);
                _ringTexture.Apply(false, true);
                _ring = Marker("Candidate", _ringTexture);
                _ring.width = 86;
                _ring.height = 52;
                _ring.depth = 1;
            }
            _panel.SetActive(true);
            Transform basis = _panel.transform;
            start.z = end.z = ui.WorldToScreenPoint(basis.position).z;
            Vector3 a = basis.InverseTransformPoint(ui.ScreenToWorldPoint(start));
            Vector3 b = basis.InverseTransformPoint(ui.ScreenToWorldPoint(end));
            a.z = b.z = 0f;
            _line.transform.localPosition = (a + b) * .5f;
            _line.transform.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(b.y - a.y, b.x - a.x) * Mathf.Rad2Deg);
            _line.width = Mathf.Max(2, Mathf.RoundToInt((b - a).magnitude));
            _ring.enabled = _candidate != null;
            _ring.transform.localPosition = b;
        }
    }
}
