using System;
using System.Collections.Generic;
using System.Reflection;
using MAMI;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Task G2: Runtime-only TDR patches executed once at GameDataMgr.AfterLoadTdrFinish():
    ///   1. Unlock all 11 built-in hidden skins (HeroSkinDesc + HeroSkinMgr.CacheSkin2Hero + H_R/H_T fallback + 10741 ResMapDict registration).
    ///   2. Hook up 8 unused native standalone skin voice packs (HeroSkinDesc.szAudioPath).
    ///   3. Restore 1.19.0 uncensored texts (BattleSignalDesc, LoadingTipsDesc, HeroDescCompress, MainlandRatingPointDesc).
    /// Zero third-party deps, zero System.Core, zero generic MethodSpec, zero MonoBehaviour (Unity 4.6.7p3 / Mono 2.0 safe).
    /// </summary>
    public static class WemobaHiddenSkinsAndAudio
    {
        private static bool _applied;
        private static bool _registered10741Art;

        private static readonly string[] FallbackArtSkinIds = new string[]
        {
            "10391",
            "10453",
            "10505",
            "10271",
            "10701",
            "10731",
            "10911",
            "10642",
            "10682",
            "10721"
        };

        public static void ApplyAll(GameDataMgr dm)
        {
            if (_applied || dm == null || dm.gameTables == null)
            {
                return;
            }
            _applied = true;

            InjectHiddenSkins(dm);
            Ensure10741ResMapRegistered();
            PatchSkinAudioPaths(dm);
            RestoreUncensoredTexts(dm);
        }

        // ------------------------------------------------------------------
        // 1. Unlock all 11 built-in hidden skins
        // ------------------------------------------------------------------
        private static void InjectHiddenSkins(GameDataMgr dm)
        {
            try
            {
                object rawTable;
                if (!dm.gameTables.TryGetValue(typeof(HeroSkinDesc).GetHashCode(), out rawTable))
                {
                    return;
                }
                GameData<DataKey1, HeroSkinDesc> skinTable = rawTable as GameData<DataKey1, HeroSkinDesc>;
                if (skinTable == null || skinTable.dataTable == null)
                {
                    return;
                }

                int injected = 0;
                injected += InjectSkin(skinTable, 10821, 82, "星辰灯神 阿拉丁",
                    "Prefab/Character/h_alading/h_alading_t01_pre",
                    "Prefab/Character/h_alading_g/h_alading_t01_g_pre",
                    "Prefab/Character/h_alading/h_alading_t01_pre_low",
                    "amumu", "H_T_82_10821");

                injected += InjectSkin(skinTable, 10741, 74, "秘银炼金 梅维尔",
                    "Prefab/Character/h_lianjinhuanghou/h_lianjinhuanghou_t01_pre",
                    "Prefab/Character/h_lianjinhuanghou_g/h_lianjinhuanghou_t01_g_pre",
                    "Prefab/Character/h_lianjinhuanghou/h_lianjinhuanghou_t01_pre_low",
                    "lianjinhuanghou", "H_T_74_10741");

                injected += InjectSkin(skinTable, 10453, 45, "暗影女皇 赫尔",
                    "Prefab/Character/h_heiannvfashi_t02/h_heiannvfashi_t02_pre",
                    "Prefab/Character/h_heiannvfashi_t02_g/h_heiannvfashi_t02_g_pre",
                    "Prefab/Character/h_heiannvfashi_t02/h_heiannvfashi_t02_pre_low",
                    "heiannvfashi", "H_T_45_1045");

                injected += InjectSkin(skinTable, 10505, 50, "秘林游侠 索林",
                    "Prefab/Character/h_jinglingwangzi/h_jinglingwangzi_t02_pre",
                    "Prefab/Character/h_jinglingwangzi_g/h_jinglingwangzi_t02_g_pre",
                    "Prefab/Character/h_jinglingwangzi/h_jinglingwangzi_t02_pre_low",
                    "jinglingwangzi", "H_T_50_1050");

                injected += InjectSkin(skinTable, 10271, 27, "黄金矿工 皮奇",
                    "Prefab/Character/h_dijingzhishen/h_dijingzhishen_t01_pre",
                    "Prefab/Character/h_dijingzhishen_g/h_dijingzhishen_t01_g_pre",
                    "Prefab/Character/h_dijingzhishen/h_dijingzhishen_t01_pre_low",
                    "dijingzhishen", "H_T_27_1027");

                injected += InjectSkin(skinTable, 10701, 70, "霓裳琴仙 貂蝉",
                    "Prefab/Character/h_qinnv/h_qinnv_t01_pre",
                    "Prefab/Character/h_qinnv_g/h_qinnv_t01_g_pre",
                    "Prefab/Character/h_qinnv/h_qinnv_t01_pre_low",
                    "pipaxiannv", "H_T_70_1070");

                injected += InjectSkin(skinTable, 10731, 73, "星辰女皇 丽芙",
                    "Prefab/Character/h_yuyannvwang/h_yuyannvwang_t01_pre",
                    "Prefab/Character/h_yuyannvwang_g/h_yuyannvwang_t01_g_pre",
                    "Prefab/Character/h_yuyannvwang/h_yuyannvwang_t01_pre_low",
                    "yuyannvwang", "H_T_73_1073");

                injected += InjectSkin(skinTable, 10911, 91, "丛林猎手 潘神",
                    "Prefab/Character/h_panshen/h_panshen_t01_pre",
                    "Prefab/Character/h_panshen_g/h_panshen_t01_g_pre",
                    "Prefab/Character/h_panshen/h_panshen_t01_pre_low",
                    "panshen", "H_T_91_1091");

                injected += InjectSkin(skinTable, 10642, 64, "星际机甲 ZERO",
                    "Prefab/Character/h_jixieji/h_jixieji_t02_pre",
                    "Prefab/Character/h_jixieji_g/h_jixieji_t02_g_pre",
                    "Prefab/Character/h_jixieji/h_jixieji_t02_pre_low",
                    "jiqiren", "H_T_64_1064");

                injected += InjectSkin(skinTable, 10682, 68, "熔岩巨像 奥卡姆",
                    "Prefab/Character/h_shitouren/h_shitouren_t02_pre",
                    "Prefab/Character/h_shitouren_g/h_shitouren_t02_g_pre",
                    "Prefab/Character/h_shitouren/h_shitouren_t02_pre_low",
                    "shitouren", "H_T_68_1068");

                injected += InjectSkin(skinTable, 10721, 72, "风暴战神 托尔",
                    "Prefab/Character/h_tuoer/h_tuoer_t01_pre",
                    "Prefab/Character/h_tuoer_g/h_tuoer_t01_g_pre",
                    "Prefab/Character/h_tuoer/h_tuoer_t01_pre_low",
                    "leishenzhichui", "H_T_72_1072");

                Debug.Log("[WemobaHiddenSkinsAndAudio] Injected " + injected + "/11 hidden skins into HeroSkinDesc");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHiddenSkinsAndAudio] InjectHiddenSkins failed: " + ex.Message);
            }
        }

        private static int InjectSkin(
            GameData<DataKey1, HeroSkinDesc> skinTable,
            ushort skinId,
            ushort heroId,
            string displayName,
            string modelPath,
            string uiModelPath,
            string lowModelPath,
            string audioPath,
            string posterName)
        {
            DataKey1 key = DataKey1.Key(skinId);
            int added = 0;
            if (!skinTable.dataTable.ContainsKey(key))
            {
                HeroSkinDesc desc = new HeroSkinDesc();
                desc.wSkinID = skinId;
                desc.wHeroID = heroId;
                desc.bMoneyType = 2;
                desc.iPrice = 500;
                desc.dwAsyncArenaPrice = 0u;
                desc.tShowBeginTime = 0uL;
                desc.tShowEndTime = 0uL;
                GameDataMgr.StringToDBBytes(desc.szName, displayName);
                GameDataMgr.StringToDBBytes(desc.szModel, modelPath);
                GameDataMgr.StringToDBBytes(desc.szUImodel, uiModelPath);
                GameDataMgr.StringToDBBytes(desc.szLowModel, lowModelPath);
                GameDataMgr.StringToDBBytes(desc.szAudioPath, audioPath);
                GameDataMgr.StringToDBBytes(desc.szPoster, posterName);
                skinTable.dataTable[key] = desc;
                added = 1;
            }
            HeroSkinMgr.CacheSkin2Hero(skinId, heroId);
            return added;
        }

        /// <summary>
        /// 10741 (炼金皇后 梅维尔) has native H_R_74_10741.bytes & H_T_74_10741.bytes in assets/Res/,
        /// but both keys were omitted from ResMapDict.xml. Register them directly into ResMgr.Instance.Mapper
        /// so EntryTexture loads the native bundles cleanly; if registration fails, ResolveSkin*TextureName
        /// falls back to default 1074 art.
        /// </summary>
        private static void Ensure10741ResMapRegistered()
        {
            if (_registered10741Art)
            {
                return;
            }
            try
            {
                ResMgr mgr = ResMgr.Instance;
                if (mgr == null)
                {
                    return;
                }
                FieldInfo mapperFi = typeof(ResMgr).GetField("Mapper", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (mapperFi == null)
                {
                    return;
                }
                ResNameMapper.MapperLoaderInterface mapper = mapperFi.GetValue(mgr) as ResNameMapper.MapperLoaderInterface;
                if (mapper == null)
                {
                    return;
                }

                bool hasR = mapper.GetResType("H_R_74_10741", ResNameMapper.ResLod.Universal).Flag == 1;
                bool hasT = mapper.GetResType("H_T_74_10741", ResNameMapper.ResLod.Universal).Flag == 1;
                if (!hasR || !hasT)
                {
                    MethodInfo addMi = mapper.GetType().GetMethod(
                        "Add",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                        null,
                        new Type[] { typeof(string), typeof(string), typeof(string), typeof(ResNameMapper.ResLod), typeof(int) },
                        null);
                    if (addMi == null)
                    {
                        return;
                    }
                    if (!hasR)
                    {
                        addMi.Invoke(mapper, new object[] { "H_R_74_10741", "H_R_74_10741", "H_R_74_10741", ResNameMapper.ResLod.Universal, 1 });
                    }
                    if (!hasT)
                    {
                        addMi.Invoke(mapper, new object[] { "H_T_74_10741", "H_T_74_10741", "H_T_74_10741", ResNameMapper.ResLod.Universal, 1 });
                    }
                    hasR = mapper.GetResType("H_R_74_10741", ResNameMapper.ResLod.Universal).Flag == 1;
                    hasT = mapper.GetResType("H_T_74_10741", ResNameMapper.ResLod.Universal).Flag == 1;
                }
                if (hasR && hasT)
                {
                    _registered10741Art = true;
                    Debug.Log("[WemobaHiddenSkinsAndAudio] Registered H_R_74_10741 & H_T_74_10741 in ResNameMapper");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHiddenSkinsAndAudio] Ensure10741ResMapRegistered failed: " + ex.Message);
            }
        }

        private static bool ShouldFallbackArt(string skinId)
        {
            if (string.IsNullOrEmpty(skinId))
            {
                return false;
            }
            if (string.Equals(skinId, "10741", StringComparison.Ordinal))
            {
                Ensure10741ResMapRegistered();
                return !_registered10741Art;
            }
            for (int i = 0; i < FallbackArtSkinIds.Length; i++)
            {
                if (string.Equals(skinId, FallbackArtSkinIds[i], StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        public static string ResolveSkinMiddleTextureName(string orig, int heroId, string skinId)
        {
            if (heroId > 0 && ShouldFallbackArt(skinId))
            {
                return "H_R_" + heroId + "_" + (1000 + heroId);
            }
            return orig;
        }

        public static string ResolveSkinBigTextureName(string orig, int heroId, string skinId)
        {
            if (heroId > 0 && ShouldFallbackArt(skinId))
            {
                return "H_T_" + heroId + "_" + (1000 + heroId);
            }
            return orig;
        }

        private static bool RestoreWeapon(Transform dummy, string path, Vector3 rest)
        {
            Transform bone = dummy.Find(path);
            if (bone == null) return false;
            bone.parent = dummy;
            bone.localPosition = rest;
            bone.localRotation = new Quaternion(0.5f, -0.5f, 0.5f, 0.5f);
            bone.localScale = Vector3.one;
            return true;
        }

        // UIHeroModelCtrl renames the instance to its audio key. Match the skin and
        // the two confirmed bad paths, never the already-correct battle skeleton.
        internal static void RepairQueenPreview(UIHeroModelCtrl model)
        {
            if (model.heroSkin != 10731 || model.m_Hero == null || model.m_Animation == null) return;
            Transform dummy = model.m_Hero.transform.Find("Dummy001");
            if (dummy == null) return;
            const string spine = "Bip001/Bip001 Pelvis/Bip001 Spine/Bip001 Spine1/";
            bool changed = RestoreWeapon(dummy, spine + "Bip001 L Clavicle/Bip001 L UpperArm/Bip001 L Forearm/Bip001 L Hand/B_bone20_position",
                new Vector3(-1.94172156f, 0.04804175f, 1.46418369f));
            changed |= RestoreWeapon(dummy, spine + "Bip001 R Clavicle/Bip001 R UpperArm/Bip001 R Forearm/Bip001 R Hand/B_bone21_position",
                new Vector3(1.92327571f, 0.04804194f, 1.46418369f));
            if (!changed) return;

            // LoadHero yields before activation. On a late bind, keep every live AnimationState:
            // the stripped player cannot read weights, layers or blend modes, and stopping even
            // one side of a CrossFade discards its native fade clock.
            Animation anim = model.m_Animation;
            AnimationClip defaultClip = anim.clip;
            string[] idle = new string[anim.GetClipCount()];
            int count = 0;
            foreach (AnimationState state in anim)
                if (!anim.IsPlaying(state.name)) idle[count++] = state.name;
            for (int i = 0; i < count; ++i)
            {
                AnimationClip clip = anim.GetClip(idle[i]);
                anim.RemoveClip(idle[i]);
                anim.AddClip(clip, idle[i]);
            }
            if (anim.clip != defaultClip) anim.clip = defaultClip;
            if (anim.isPlaying) anim.Sample();
        }

        // PVPHeroSelectCtrl shares the model loader with non-selection previews.
        private static PVPHeroSelectCtrl _selection;
        private static GameObject _voicedModel;

        internal static void BindSelectionVoice(PVPHeroSelectCtrl ctrl)
        {
            if (object.ReferenceEquals(_selection, ctrl)) return;
            if (object.ReferenceEquals(_selection, null))
                Messenger.AddListener("UI_AwardHeroMgr_HeroLoaded", OnSelectionModelLoaded);
            _selection = ctrl;
            _voicedModel = null;
        }

        internal static void UnbindSelectionVoice(PVPHeroSelectCtrl ctrl)
        {
            if (object.ReferenceEquals(_selection, null)) return;
            if (!object.ReferenceEquals(ctrl, null) && !object.ReferenceEquals(_selection, ctrl)) return;
            Messenger.RemoveListener("UI_AwardHeroMgr_HeroLoaded", OnSelectionModelLoaded);
            _selection = null;
            _voicedModel = null;
        }

        private static void OnSelectionModelLoaded()
        {
            // LoadHero broadcasts after ChangeAct. Other previews share this event.
            if (_selection == null || !_selection.gameObject.activeInHierarchy) return;
            UIHeroModelCtrl model = _selection.heroModel;
            if (model.m_Hero == null || !model.m_Hero.activeInHierarchy ||
                model.m_Hero == _voicedModel || model.m_duAction != 0) return;
            _voicedModel = model.m_Hero;
            if (!RoleSystemMgr.AudioPlay || AudioManager.IsClosed()) return;

            AudioManager audio = AudioManager.Inst();
            string action = model.GetAnimAudioName(model.m_CurrentAction);
            AudioPlayer playing = audio.GetPlayingAudioPlayer(action);
            if (playing != null && playing.asset.GetDefault() != null) return;

            // OneSoundPlay only reads the preload cache. The selection line is
            // a Resources event and need not have a matching animation clip.
            string path = model.GetAnimAudioName("select");
            AudioEventAsset voice = audio.GetAndLoadAudioAsset(path);
            // Some shipped packs (e.g. moli) contain empty enter01 AND select events.
            if (voice == null || voice.GetDefault() == null)
            {
                path = model.GetAnimAudioName("standby01");
                voice = audio.GetAndLoadAudioAsset(path);
            }
            if (voice != null && voice.GetDefault() != null)
                CoreEntry.shoutMgr.OneSoundPlay(path);
        }

        // ------------------------------------------------------------------
        // 2. Patch 8 existing skins to use their unused standalone voice packs
        // ------------------------------------------------------------------
        private static void PatchSkinAudioPaths(GameDataMgr dm)
        {
            try
            {
                object rawTable;
                if (!dm.gameTables.TryGetValue(typeof(HeroSkinDesc).GetHashCode(), out rawTable))
                {
                    return;
                }
                GameData<DataKey1, HeroSkinDesc> skinTable = rawTable as GameData<DataKey1, HeroSkinDesc>;
                if (skinTable == null || skinTable.dataTable == null)
                {
                    return;
                }

                int patched = 0;
                patched += PatchAudioRow(skinTable, 10564, "shenzhibeigu");
                patched += PatchAudioRow(skinTable, 10414, "yanlongshengkai");
                patched += PatchAudioRow(skinTable, 10852, "zilongshengkai");
                patched += PatchAudioRow(skinTable, 10771, "anyenvwushen");
                patched += PatchAudioRow(skinTable, 10811, "jixiegongdi");
                patched += PatchAudioRow(skinTable, 10343, "shourenbaonuzhe");
                patched += PatchAudioRow(skinTable, 10352, "baoliexianfeng");
                patched += PatchAudioRow(skinTable, 10401, "gongfupanda");

                Debug.Log("[WemobaHiddenSkinsAndAudio] Patched standalone voice packs for " + patched + "/8 skins");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHiddenSkinsAndAudio] PatchSkinAudioPaths failed: " + ex.Message);
            }
        }

        private static int PatchAudioRow(GameData<DataKey1, HeroSkinDesc> skinTable, int skinId, string audioPath)
        {
            HeroSkinDesc row;
            if (skinTable.dataTable.TryGetValue(DataKey1.Key(skinId), out row) && row != null && row.szAudioPath != null)
            {
                GameDataMgr.StringToDBBytes(row.szAudioPath, audioPath);
                return 1;
            }
            return 0;
        }

        // ------------------------------------------------------------------
        // 3. Restore 1.19.0 uncensored texts (gank / 击杀 / BUFF)
        // ------------------------------------------------------------------
        private static void RestoreUncensoredTexts(GameDataMgr dm)
        {
            RestoreBattleSignalTexts(dm);
            RestoreLoadingTipTexts(dm);
            RestoreHeroDescTexts(dm);
            RestoreMainlandRatingTexts(dm);
        }

        private static void RestoreBattleSignalTexts(GameDataMgr dm)
        {
            try
            {
                object rawTable;
                if (!dm.gameTables.TryGetValue(typeof(BattleSignalDesc).GetHashCode(), out rawTable))
                {
                    return;
                }
                GameData<DataKey1, BattleSignalDesc> tbl = rawTable as GameData<DataKey1, BattleSignalDesc>;
                if (tbl == null || tbl.dataTable == null)
                {
                    return;
                }

                int patched = 0;
                patched += PatchBattleSignalRow(tbl, 7, null, "敌方失踪，小心被gank");
                patched += PatchBattleSignalRow(tbl, 209, "杀落单", "优先击杀落单英雄");
                patched += PatchBattleSignalRow(tbl, 210, "杀脆皮", "优先击杀脆皮");
                patched += PatchBattleSignalRow(tbl, 211, null, "我去游走gank");
                patched += PatchBattleSignalRow(tbl, 301, null, "敌方失踪，小心被gank");
                patched += PatchBattleSignalRow(tbl, 400, "要buff", "我要buff");

                Debug.Log("[WemobaHiddenSkinsAndAudio] Restored " + patched + "/6 BattleSignalDesc rows");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHiddenSkinsAndAudio] RestoreBattleSignalTexts failed: " + ex.Message);
            }
        }

        private static int PatchBattleSignalRow(GameData<DataKey1, BattleSignalDesc> tbl, int id, string name, string desc)
        {
            BattleSignalDesc row;
            if (!tbl.dataTable.TryGetValue(DataKey1.Key(id), out row) || row == null)
            {
                return 0;
            }
            if (name != null && row.szName != null)
            {
                GameDataMgr.StringToDBBytes(row.szName, name);
            }
            if (desc != null && row.szSignalDesc != null)
            {
                GameDataMgr.StringToDBBytes(row.szSignalDesc, desc);
            }
            return 1;
        }

        private static void RestoreLoadingTipTexts(GameDataMgr dm)
        {
            try
            {
                object rawTable;
                if (!dm.gameTables.TryGetValue(typeof(LoadingTipsDesc).GetHashCode(), out rawTable))
                {
                    return;
                }
                GameData<DataKey1, LoadingTipsDesc> tbl = rawTable as GameData<DataKey1, LoadingTipsDesc>;
                if (tbl == null || tbl.dataTable == null)
                {
                    return;
                }

                LoadingTipsDesc row;
                if (tbl.dataTable.TryGetValue(DataKey1.Key(55), out row) && row != null && row.szTips != null)
                {
                    GameDataMgr.StringToDBBytes(row.szTips, "MOBA对战中击杀野区的怪物可获得很强的BUFF加成");
                    Debug.Log("[WemobaHiddenSkinsAndAudio] Restored LoadingTipsDesc iID=55");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHiddenSkinsAndAudio] RestoreLoadingTipTexts failed: " + ex.Message);
            }
        }

        private static void RestoreHeroDescTexts(GameDataMgr dm)
        {
            try
            {
                object rawTable;
                if (!dm.gameTables.TryGetValue(typeof(HeroDescCompress).GetHashCode(), out rawTable))
                {
                    return;
                }
                GameData<DataKey1, HeroDescCompress> tbl = rawTable as GameData<DataKey1, HeroDescCompress>;
                if (tbl == null || tbl.dataTable == null)
                {
                    return;
                }

                FieldInfo helperFi = typeof(HeroDescCompress).GetField("helper", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (helperFi == null)
                {
                    return;
                }
                DescCompressHelper helper = helperFi.GetValue(null) as DescCompressHelper;
                if (helper == null)
                {
                    return;
                }

                int patched = 0;
                HeroDescCompress hero37;
                if (tbl.dataTable.TryGetValue(DataKey1.Key(37), out hero37) && hero37 != null)
                {
                    string src = hero37.GetString(hero37.szSourceDesc);
                    if (!string.IsNullOrEmpty(src) && src.IndexOf("击败", StringComparison.Ordinal) >= 0)
                    {
                        hero37.szSourceDesc = helper.GetStringId(src.Replace("击败", "击杀"));
                        patched++;
                    }
                }

                HeroDescCompress hero83;
                if (tbl.dataTable.TryGetValue(DataKey1.Key(83), out hero83) && hero83 != null)
                {
                    string story = hero83.GetString(hero83.szStoryDesc);
                    if (!string.IsNullOrEmpty(story) && story.IndexOf("被我击败~", StringComparison.Ordinal) >= 0)
                    {
                        hero83.szStoryDesc = helper.GetStringId(story.Replace("被我击败~", "被我杀死~"));
                        patched++;
                    }
                }

                Debug.Log("[WemobaHiddenSkinsAndAudio] Restored " + patched + "/2 HeroDescCompress rows");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHiddenSkinsAndAudio] RestoreHeroDescTexts failed: " + ex.Message);
            }
        }

        private static void RestoreMainlandRatingTexts(GameDataMgr dm)
        {
            try
            {
                object rawTable;
                if (!dm.gameTables.TryGetValue(typeof(MainlandRatingPointDesc).GetHashCode(), out rawTable))
                {
                    return;
                }
                GameData<DataKey2, MainlandRatingPointDesc> tbl = rawTable as GameData<DataKey2, MainlandRatingPointDesc>;
                if (tbl == null || tbl.dataTable == null)
                {
                    return;
                }

                int patched = 0;
                Dictionary<DataKey2, MainlandRatingPointDesc>.Enumerator it = tbl.dataTable.GetEnumerator();
                while (it.MoveNext())
                {
                    MainlandRatingPointDesc row = it.Current.Value;
                    if (row == null || row.astCondition == null)
                    {
                        continue;
                    }
                    for (int i = 0; i < row.astCondition.Length; i++)
                    {
                        MainlandRatingCondition cond = row.astCondition[i];
                        if (cond == null || cond.szRatingDesc == null)
                        {
                            continue;
                        }
                        string text = GameDataMgr.GetDBString(cond.szRatingDesc);
                        if (!string.IsNullOrEmpty(text) && text.IndexOf("击败", StringComparison.Ordinal) >= 0)
                        {
                            GameDataMgr.StringToDBBytes(cond.szRatingDesc, text.Replace("击败", "击杀"));
                            patched++;
                        }
                    }
                }
                it.Dispose();

                Debug.Log("[WemobaHiddenSkinsAndAudio] Restored " + patched + " MainlandRatingPointDesc condition strings");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHiddenSkinsAndAudio] RestoreMainlandRatingTexts failed: " + ex.Message);
            }
        }
    }
}
