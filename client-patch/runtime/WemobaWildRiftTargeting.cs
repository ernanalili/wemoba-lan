using MAMI;
using MAMI_Logic;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    // Local HUD/input only. Never consulted when replaying an authoritative frame.
    internal static class WemobaWildRiftTargeting
    {
        // Temporarily hidden & forced back to official vanilla targeting (Style == 0);
        // keep implementation intact so it can be re-enabled in a future release.
        internal static readonly bool FeatureHidden = true;
        private const string Key = "Wemoba_TargetLockStyle_v1";
        private static int _style = -1;
        private static EnemyListCtrl _list;
        private static bool _laidOut;
        private static float _nextScan;
        private static readonly Collider[] _hits = new Collider[5];
        private static readonly bool[] _added = new bool[5];
        private static readonly bool[] _enabled = new bool[5];
        private static readonly Vector3[] _scales = new Vector3[5];
        private static readonly Vector3[] _boxSizes = new Vector3[5];
        private static readonly Vector3[] _boxCenters = new Vector3[5];
        private static readonly bool[] _overlapsSkill = new bool[5];

        internal static int Style
        {
            get
            {
                if (FeatureHidden) return 0;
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

        internal static bool Enabled { get { return Style != 0 && InBattle; } }

        internal static bool InBattle
        {
            get
            {
                if (BattleUitls.IsArenaMode()) return false;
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
                        : "LOL手游切敌：已开启「手游头像+普攻拖拽锁敌」（拖拽普攻键锁敌，射程内松手即攻）");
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
                _skills = list.transform.parent.GetComponent(typeof(SkillListCtrl)) as SkillListCtrl;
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
                        BoxCollider addedBox = item.gameObject.AddComponent(typeof(BoxCollider)) as BoxCollider;
                        addedBox.size = new Vector3(60f, 60f, 1f);
                        addedBox.center = Vector3.zero;
                        _hits[i] = addedBox;
                    }
                    else
                    {
                        BoxCollider existingBox = _hits[i] as BoxCollider;
                        if (existingBox != null)
                        {
                            _boxSizes[i] = existingBox.size;
                            _boxCenters[i] = existingBox.center;
                            existingBox.size = new Vector3(60f, 60f, 1f);
                            existingBox.center = Vector3.zero;
                        }
                    }
                    _hits[i].enabled = false;
                }
                // Prefer EnemyListCtrl.UIModeSettingChanged()'s native layout slot; only bind fallback slot if unparented.
                if (list.EnemyHeros != null && object.ReferenceEquals(t.parent, list.EnemyHeros.transform))
                {
                    if (list.Slots != null && i < list.Slots.Length && list.Slots[i] != null)
                    {
                        t.parent = list.Slots[i].transform;
                    }
                    else
                    {
                        Transform slot = list.EnemyHeros.transform.Find("Layout1/Slot" + (i + 1));
                        if (slot != null) t.parent = slot;
                    }
                }
                t.localPosition = Vector3.zero;
                if (t.localScale != Vector3.one) t.localScale = Vector3.one;
                if (item.actorInfo == null) item.Mode = 0;
                else item.ChangeMode(0);
                item.Show();
                _overlapsSkill[i] = false;
            }
            _laidOut = true;
            _nextScan = 0f;
            RefreshSkillOverlapGuard();
        }

        internal static void RefreshSkillOverlapGuard()
        {
            if (!_laidOut || _list == null || _list.enemies == null) return;
            for (int i = 0; i < 5 && i < _list.enemies.Count; ++i)
            {
                Collider col = _hits[i];
                if (col == null)
                {
                    _overlapsSkill[i] = false;
                    continue;
                }
                bool prevEn = col.enabled;
                col.enabled = true;
                bool overlaps = WemobaSkillCancelFix.OverlapsSkillButton(col.bounds);
                col.enabled = prevEn;
                _overlapsSkill[i] = overlaps;
            }
        }

        private static void Restore()
        {
            LanHooks.ClearHoldNormalAttackState();
            for (int i = 0; i < 5; ++i)
            {
                if (_hits[i] != null)
                {
                    BoxCollider box = _hits[i] as BoxCollider;
                    if (box != null && !_added[i])
                    {
                        box.size = _boxSizes[i];
                        box.center = _boxCenters[i];
                    }
                    _hits[i].enabled = _enabled[i];
                    if (_added[i]) Object.Destroy(_hits[i]);
                }
                _hits[i] = null;
                _overlapsSkill[i] = false;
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
            if (_buffPanel != null) _buffPanel.localPosition = Vector3.zero;
            _buffPanel = null;
            _buffRoot = null;
            _skills = null;
            _list = null;
        }

        private static Transform _buffPanel;
        private static UIRoot _buffRoot;

        private static SkillListCtrl _skills;

        internal static void Tick()
        {
            if (_skills != null && InBattle)
            {
                if (_buffPanel == null && UIManager.Instance != null)
                {
                    GameObject buffs = UIManager.Instance.GetInterface("BuffList");
                    if (buffs != null)
                    {
                        _buffPanel = ((BuffListCtrl)buffs.GetComponent(typeof(BuffListCtrl))).BuffItemRoot.transform;
                        _buffRoot = LanHooks.FindParentUIRoot(_buffPanel);
                    }
                }
                if (_buffPanel != null && _buffRoot != null)
                {
                    // DownSlots runs right to left: up to two summoners, heal, recall.
                    // Read the anchored slot after NGUI has applied the margin and scale.
                    GameObject[] slots = _skills.downSlots;
                    int last = 3;
                    while (last > 0 && slots[last].transform.childCount == 0) --last;
                    Transform slot = slots[last].transform;
                    Transform root = _buffRoot.transform;
                    Vector3 center = root.InverseTransformPoint(slot.position);
                    // SkillSprite is 128 square, scaled by the slot (normally 0.75).
                    Vector3 corner = root.InverseTransformPoint(slot.TransformPoint(new Vector3(-64f, 64f, 0f)));
                    float aspect = (float)Screen.width / Screen.height;
                    float left = _buffRoot.activeHeight * aspect * (WemobaSkillMargin.GetBattleLeftInsetRatio(aspect) - .5f) + 12f;
                    if (corner.x < left && !WemobaCustomHudLayout.CustomDownRow)
                    {
                        // On narrow screens keep the four buttons together inside the safe edge.
                        Transform row = _skills.downSlotCtrl.transform;
                        Vector3 pos = root.InverseTransformPoint(row.position);
                        pos.x += left - corner.x;
                        row.position = root.TransformPoint(pos);
                        corner.x = left;
                    }

                    // BuffListCtrl starts at (100,-165), with five slots spaced 59 apart.
                    // Reserve the shadow (27), count (+34) and lower badge (-35).
                    // Keep the row on the left of the target links even on wide screens,
                    // unless the player customized the Buff bar position in Custom HUD Layout.
                    if (!WemobaCustomHudLayout.CustomBuffBar)
                    {
                        float x = Mathf.Min(-60f, corner.x - 34f - 12f);
                        float y = center.y;
                        if (x - 4f * 59f - 27f < left)
                        {
                            x = Mathf.Max(-60f, left + 4f * 59f + 27f);
                            y = corner.y + 35f + 12f;
                        }
                        Transform parent = _buffPanel.parent;
                        Vector3 dock = parent.InverseTransformPoint(root.TransformPoint(new Vector3(x, y, 0f)));
                        dock.x -= 100f;
                        dock.y += 165f;
                        dock.z = 0f;
                        if (_buffPanel.localPosition != dock) _buffPanel.localPosition = dock;
                    }
                }
            }
            if (_list == null || !Enabled)
            {
                if (_laidOut) Restore();
                return;
            }
            if (!_laidOut) Layout(_list);
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            if (!_laidOut) return;
            bool alive = WemobaLanLockstepDriver.IsAliveForTargeting(owner) &&
                owner.Team != null && owner.OwnerBattle != null && !owner.OwnerBattle.CheckRunningComplete();
            if (alive && _list.enemyHeroCount < 5 && Time.realtimeSinceStartup >= _nextScan)
            {
                int before = _list.enemyHeroCount;
                _nextScan = Time.realtimeSinceStartup + .5f;
                BattleTeam team = owner.OwnerBattle.GetOppositeTeam(owner.Team);
                if (team != null && team.Members != null)
                    for (int i = 0; i < team.Members.Count; ++i)
                    {
                        BattleActor a = team.Members[i];
                        if (a != null && !a.IsInvalid && a.ActorType == 0 && a.actorInfo != null)
                            _list.InitMapObj(a.actorInfo);
                    }
                if (_list.enemyHeroCount != before) RefreshSkillOverlapGuard();
            }
            for (int i = 0; i < 5 && i < _list.enemies.Count; ++i)
            {
                if (_hits[i] != null)
                {
                    EnemyItem item = _list.enemies[i];
                    bool selectable = alive && !_overlapsSkill[i] && item != null && item.actorInfo != null &&
                        item.CanbeSelect() && WemobaLanLockstepDriver.CanPick(owner, item.actorInfo.battleActor);
                    if (_hits[i].enabled != selectable) _hits[i].enabled = selectable;
                }
            }
        }

        private static FingerGestures.Finger _finger;
        private static bool _dragging;
        private static bool _cancelled;
        private static BattleActor _candidate;
        private static Vector2 _start;
        private static float _dead;
        private static float _full;

        internal static bool Tracking { get { return _finger != null; } }
        internal static bool Dragging { get { return _dragging; } }
        internal static bool Cancelled { get { return _cancelled; } }
        internal static int CandidateId { get { return _candidate == null ? 0 : _candidate.ActorId; } }
        internal static BattleActor Candidate { get { return _candidate; } }

        internal static void Begin(FingerGestures.Finger finger)
        {
            if (Style != 2 || !Enabled || finger == null) return;
            _finger = finger;
            _start = finger.StartPosition;
            _dragging = false;
            _cancelled = false;
            _candidate = null;

            float scale = (float)Screen.height / 640f;
            _dead = Mathf.Max(12f, 13f * scale);
            _full = Mathf.Max(_dead + 24f, 94f * scale);
        }

        internal static bool Cancel()
        {
            bool hadFinger = _finger != null;
            _finger = null;
            _dragging = false;
            _cancelled = false;
            _candidate = null;
            if (_panel != null) _panel.SetActive(false);
            return hadFinger;
        }

        internal static bool Aim(Vector2 position, bool draw)
        {
            if (_finger == null) return false;
            Vector2 delta = position - _start;
            float length = delta.magnitude;
            if (!_dragging && length < _dead) return false;
            _dragging = true;

            if (length <= _dead * 0.65f)
            {
                _cancelled = true;
                _candidate = null;
                if (_panel != null) _panel.SetActive(false);
                return true;
            }
            if (_cancelled && length < _dead)
            {
                return true;
            }
            _cancelled = false;

            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            Camera cam = WemobaEffectSanitizer.FrameBattleCamera();
            if (cam == null || !WemobaLanLockstepDriver.CanUnlock(owner) || owner.OwnerBattle == null ||
                owner.Team == null || owner.actorInfo.sceneObj == null)
            {
                _candidate = null;
                if (_panel != null) _panel.SetActive(false);
                return true;
            }
            Vector3 origin = WemobaBattleResolution.WorldToScreenPoint(cam, Feet(owner));
            if (origin.z <= 0f)
            {
                _candidate = null;
                if (_panel != null) _panel.SetActive(false);
                return true;
            }

            BattleActor previous = _candidate;
            _candidate = null;

            Vector2 direction = delta / length;
            float p = Mathf.Clamp01((length - _dead) / Mathf.Max(1f, _full - _dead));
            float reach = p * (2f - p); // Quadratic ease-out for silky near-to-mid targeting precision
            float score = -100f;

            Scan(owner.OwnerBattle.GetOppositeTeam(owner.Team), owner, previous, cam, origin, direction, reach, ref score);
            Scan(owner.OwnerBattle.WhiteTeam, owner, previous, cam, origin, direction, reach, ref score);

            if (draw)
            {
                Vector3 end = _candidate != null
                    ? WemobaBattleResolution.WorldToScreenPoint(cam, Feet(_candidate))
                    : origin + (Vector3)(direction * Mathf.Min(length, _full));
                Draw(origin, end);
            }
            return true;
        }

        private static Vector3 Feet(BattleActor a)
        {
            return a.actorInfo.sceneObj.transform.position;
        }

        private static void Scan(BattleTeam team, BattleActor owner, BattleActor previous, Camera cam,
            Vector3 origin, Vector2 direction, float reach, ref float best)
        {
            if (team == null || team.Members == null) return;
            for (int i = 0; i < team.Members.Count; ++i)
            {
                BattleActor a = team.Members[i];
                if (!WemobaLanLockstepDriver.CanPick(owner, a) || a.actorInfo.sceneObj == null ||
                    !a.actorInfo.sceneObj.activeInHierarchy) continue;

                int type = a.ActorType;
                bool hero = (type == 0 || type == 11 || type == 12);
                bool building = (type == 4 || type == 5 || type == 6);
                bool unit = (type == 1 || type == 2 || type == 3 || type == 13 || type == 16);
                if (!hero && !building && !unit) continue;

                Vector3 screen = WemobaBattleResolution.WorldToScreenPoint(cam, Feet(a));
                if (screen.z <= 0f || screen.x < 0f || screen.x > Screen.width ||
                    screen.y < 0f || screen.y > Screen.height) continue;

                Vector2 offset = screen - origin;
                if (offset.sqrMagnitude < 9f) continue;

                float dot = Vector2.Dot(direction, offset.normalized);
                bool retained = object.ReferenceEquals(a, previous);
                float minDot = retained ? 0.78801075f : 0.84804810f; // 32° enter, 38° hysteresis retain
                if (dot < minDot) continue;

                float distance = (a.actorInfo.Transform.position - owner.actorInfo.Transform.position).magnitudeD4;
                float normalizedDistance = Mathf.Clamp01(distance / 130000f);

                float value = dot - 0.16f * Mathf.Abs(normalizedDistance - reach);
                if (hero) value += 0.14f;
                if (building) value -= 0.025f;
                if (retained) value += 0.075f;

                if (_candidate == null || value > best || (value == best && a.ActorId < _candidate.ActorId))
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
            if (_list == null || _list.EnemyHeros == null)
            {
                if (_panel != null) _panel.SetActive(false);
                return;
            }
            GameObject root = _list.EnemyHeros;
            Camera ui = LanHooks.UiCameraForLayer(root.layer);
            if (ui == null)
            {
                if (_panel != null) _panel.SetActive(false);
                return;
            }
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
