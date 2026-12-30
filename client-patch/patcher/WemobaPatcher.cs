using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WemobaPatcher
{
    public static partial class Program
    {
        private sealed class DevHotfixOptions
        {
            public string BootDllIn;
            public string BootDllOut;
            public string HotfixVersion;
            public string HotfixBaseUrl;
            public string AbiTxtOut;
            public string AbiSymbolsOut;
        }

        public static int Main(string[] args)
        {
            try
            {
                if (args.Length == 4 && args[0] == "--obfuscate-runtime")
                {
                    ObfuscateRuntime(args[1], args[2], args[3]);
                    return 0;
                }
                if (args.Length >= 3 && args[0] == "--prepare")
                {
                    string managedDir = args[1];
                    string outPublicDll = args[2];
                    RunPrepare(managedDir, outPublicDll);
                    return 0;
                }
                if (args.Length >= 5 && args[0] == "--apply")
                {
                    string managedDir = args[1];
                    string runtimeDll = args[2];
                    string hdScenesPath = args[3];
                    string outPatchedDll = args[4];
                    string abiTxtOut = null;
                    string abiSymbolsOut = null;
                    DevHotfixOptions devHotfix = null;
                    int idx = 5;
                    while (idx < args.Length)
                    {
                        string flag = args[idx];
                        if (flag == "--abi-out")
                        {
                            if (idx + 2 >= args.Length)
                            {
                                throw new ArgumentException("--abi-out requires <abiTxtPath> <abiSymbolsPath>");
                            }
                            abiTxtOut = args[idx + 1];
                            abiSymbolsOut = args[idx + 2];
                            idx += 3;
                        }
                        else if (flag == "--dev-hotfix")
                        {
                            if (idx + 6 >= args.Length)
                            {
                                throw new ArgumentException("--dev-hotfix requires <bootDllIn> <bootDllOut> <hotfixVersion> <hotfixUrl> <abiTxtPath> <abiSymbolsPath>");
                            }
                            devHotfix = new DevHotfixOptions
                            {
                                BootDllIn = args[idx + 1],
                                BootDllOut = args[idx + 2],
                                HotfixVersion = args[idx + 3],
                                HotfixBaseUrl = args[idx + 4],
                                AbiTxtOut = args[idx + 5],
                                AbiSymbolsOut = args[idx + 6]
                            };
                            abiTxtOut = devHotfix.AbiTxtOut;
                            abiSymbolsOut = devHotfix.AbiSymbolsOut;
                            idx += 7;
                        }
                        else
                        {
                            throw new ArgumentException("Unknown --apply option: " + flag);
                        }
                    }
                    RunApply(managedDir, runtimeDll, hdScenesPath, outPatchedDll, abiTxtOut, abiSymbolsOut, devHotfix);
                    return 0;
                }
                if (args.Length >= 4 && args[0] == "--dump-mresource")
                {
                    string dllPath = args[1];
                    string resName = args[2];
                    string outPath = args[3];
                    DumpEmbeddedResource(dllPath, resName, outPath);
                    return 0;
                }
                if (args.Length >= 3 && args[0] == "--verify-notserialized")
                {
                    string origDllPath = args[1];
                    string patchedDllPath = args[2];
                    VerifyNotSerializedOnPromotedFields(origDllPath, patchedDllPath);
                    return 0;
                }
                if (args.Length >= 3 && args[0] == "--verify-hotfix-abi")
                {
                    string runtimeDllPath = args[1];
                    string abiSymbolsPath = args[2];
                    VerifyHotfixAbiCli(runtimeDllPath, abiSymbolsPath);
                    return 0;
                }

                Console.Error.WriteLine("Usage:");
                Console.Error.WriteLine("  WemobaPatcher.exe --prepare <managedDir> <outPublicDll>");
                Console.Error.WriteLine("  WemobaPatcher.exe --obfuscate-runtime <runtimeDllPath> <managedDir> <publicAcDllPath>");
                Console.Error.WriteLine("  WemobaPatcher.exe --apply <managedDir> <runtimeDll> <hdScenesPath> <outPatchedDll> [--abi-out <abiTxt> <abiSyms>] [--dev-hotfix <bootIn> <bootOut> <ver> <url> <abiTxt> <abiSyms>]");
                Console.Error.WriteLine("  WemobaPatcher.exe --dump-mresource <dllPath> <resName> <outPath>");
                Console.Error.WriteLine("  WemobaPatcher.exe --verify-notserialized <origDllPath> <patchedDllPath>");
                Console.Error.WriteLine("  WemobaPatcher.exe --verify-hotfix-abi <runtimeDllPath> <abiSymbolsPath>");
                return 2;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[WemobaPatcher] FATAL: " + ex);
                return 1;
            }
        }

        private static DefaultAssemblyResolver CreateUnity20Resolver(string managedDir, string extraDir)
        {
            DefaultAssemblyResolver resolver = new DefaultAssemblyResolver();
            foreach (string dir in resolver.GetSearchDirectories())
            {
                resolver.RemoveSearchDirectory(dir);
            }
            resolver.AddSearchDirectory(managedDir);
            if (!string.IsNullOrEmpty(extraDir) && Directory.Exists(extraDir))
            {
                resolver.AddSearchDirectory(extraDir);
            }
            return resolver;
        }

        private static void RunPrepare(string managedDir, string outPublicDll)
        {
            string srcDll = Path.Combine(managedDir, "Assembly-CSharp.dll");
            DefaultAssemblyResolver resolver = CreateUnity20Resolver(managedDir, null);
            ReaderParameters rp = new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadWrite = false,
                InMemory = true
            };

            using (AssemblyDefinition asm = AssemblyDefinition.ReadAssembly(srcDll, rp))
            {
                NormalizeMscorlibReferences(asm.MainModule);
                PromoteVisibility(asm.MainModule);
                SanitizeConstantlessLiteralsForMcs(asm.MainModule.Types);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPublicDll)));
                asm.Write(outPublicDll);
            }
            Console.WriteLine("[WemobaPatcher] Prepared v55-merged compile-time reference DLL -> " + outPublicDll);
        }

        private static void NormalizeMscorlibReferences(ModuleDefinition mod)
        {
            AssemblyNameReference canonicalMscorlib = null;
            List<AssemblyNameReference> staleMscorlibs = new List<AssemblyNameReference>();
            foreach (AssemblyNameReference aref in mod.AssemblyReferences)
            {
                if (aref.Name == "mscorlib")
                {
                    if (aref.Version != null && aref.Version.Major == 2 && aref.Version.Build == 5 && canonicalMscorlib == null)
                    {
                        canonicalMscorlib = aref;
                    }
                    else if (aref.Version != null && aref.Version.Major >= 4)
                    {
                        staleMscorlibs.Add(aref);
                    }
                }
            }
            if (canonicalMscorlib == null || staleMscorlibs.Count == 0)
            {
                return;
            }

            int retargeted = 0;
            foreach (TypeReference tr in mod.GetTypeReferences())
            {
                AssemblyNameReference scopeRef = tr.Scope as AssemblyNameReference;
                if (scopeRef != null && scopeRef.Name == "mscorlib" && scopeRef.Version != null && scopeRef.Version.Major >= 4)
                {
                    tr.Scope = canonicalMscorlib;
                    retargeted++;
                }
            }

            foreach (AssemblyNameReference stale in staleMscorlibs)
            {
                stale.Version = canonicalMscorlib.Version;
                stale.PublicKeyToken = canonicalMscorlib.PublicKeyToken;
                mod.AssemblyReferences.Remove(stale);
            }
            Console.WriteLine("[WemobaPatcher] Normalized " + staleMscorlibs.Count + " legacy mscorlib 4.x AssemblyRef(s) (" + retargeted + " TypeRef(s) retargeted to mscorlib 2.0.5.0).");
        }

        private static void SanitizeConstantlessLiteralsForMcs(IEnumerable<TypeDefinition> types)
        {
            foreach (TypeDefinition td in types)
            {
                foreach (FieldDefinition fd in td.Fields)
                {
                    if (fd.IsLiteral && !fd.HasConstant)
                    {
                        fd.IsLiteral = false;
                        fd.IsInitOnly = true;
                    }
                }
                if (td.HasNestedTypes)
                {
                    SanitizeConstantlessLiteralsForMcs(td.NestedTypes);
                }
            }
        }

        private static void VerifyNotSerializedOnPromotedFields(string origDllPath, string patchedDllPath)
        {
            ReaderParameters rp = new ReaderParameters { InMemory = true };
            using (AssemblyDefinition origAsm = AssemblyDefinition.ReadAssembly(origDllPath, rp))
            using (AssemblyDefinition patchedAsm = AssemblyDefinition.ReadAssembly(patchedDllPath, rp))
            {
                Dictionary<string, FieldDefinition> origFields = new Dictionary<string, FieldDefinition>();
                CollectFieldsRecursive(origAsm.MainModule.Types, origFields);

                Dictionary<string, FieldDefinition> patchedFields = new Dictionary<string, FieldDefinition>();
                CollectFieldsRecursive(patchedAsm.MainModule.Types, patchedFields);

                int checkedPromoted = 0;
                foreach (KeyValuePair<string, FieldDefinition> kv in patchedFields)
                {
                    FieldDefinition pfd = kv.Value;
                    FieldDefinition ofd;
                    if (!origFields.TryGetValue(kv.Key, out ofd)) continue;

                    if (!ofd.IsPublic && pfd.IsPublic && !ofd.IsStatic)
                    {
                        bool hasSerializeField = false;
                        if (ofd.HasCustomAttributes)
                        {
                            foreach (CustomAttribute ca in ofd.CustomAttributes)
                            {
                                if (ca.AttributeType != null && ca.AttributeType.Name == "SerializeField")
                                {
                                    hasSerializeField = true;
                                    break;
                                }
                            }
                        }
                        if (!hasSerializeField)
                        {
                            checkedPromoted++;
                            if (!pfd.IsNotSerialized)
                            {
                                throw new InvalidOperationException("Prefab serialization safety violation! Promoted field missing IsNotSerialized: " + kv.Key);
                            }
                        }
                        else if (pfd.IsNotSerialized)
                        {
                            throw new InvalidOperationException("Prefab serialization safety violation! [SerializeField] field erroneously marked IsNotSerialized: " + kv.Key);
                        }
                    }
                }
                Console.WriteLine("[WemobaPatcher] Verified IsNotSerialized safety on all " + checkedPromoted + " promoted non-SerializeField instance fields (and preserved [SerializeField] fields).");
            }
        }

        private static void CollectFieldsRecursive(IEnumerable<TypeDefinition> types, Dictionary<string, FieldDefinition> map)
        {
            foreach (TypeDefinition td in types)
            {
                foreach (FieldDefinition fd in td.Fields)
                {
                    map[td.FullName + "::" + fd.Name] = fd;
                }
                if (td.HasNestedTypes)
                {
                    CollectFieldsRecursive(td.NestedTypes, map);
                }
            }
        }

        private static TypeDefinition ResolveTypeSupportingNested(ModuleDefinition mod, string typeName)
        {
            if (typeName.IndexOf('/') < 0)
            {
                TypeDefinition direct = mod.GetType(typeName);
                if (direct == null && typeName.IndexOf('.') < 0)
                {
                    direct = mod.GetType("Moba." + typeName);
                }
                return direct;
            }
            string[] parts = typeName.Split('/');
            TypeDefinition cur = mod.GetType(parts[0]) ?? mod.GetType("Moba." + parts[0]);
            for (int i = 1; i < parts.Length && cur != null; i++)
            {
                TypeDefinition foundNested = null;
                foreach (TypeDefinition nt in cur.NestedTypes)
                {
                    if (nt.Name == parts[i])
                    {
                        foundNested = nt;
                        break;
                    }
                }
                cur = foundNested;
            }
            return cur;
        }

        private static void PromoteVisibility(ModuleDefinition mod)
        {
            // Minimal set of types accessed by WemobaLanRuntime.dll on v55-merged chassis
            string[] fullTypePromotions = new string[]
            {
                "LocalArena18",
                "WidescreenSafe55",
                "VersusStones39",
                "GodxBotRoster",
                "GodxRankedLocal",
                "LoadingArtwork",
                "Moba.BattleResultEfx",
                "ResultFrameCtrl",
                "Moba.ResultData",
                "MoneyBarCtrl",
                "MainMenuCtrl",
                "EnergyCtrl",
                "UIAnchor",
                "UIStretch",
                "Moba.BattleDriver",
                "Moba.LocalBattleDriver",
                "Moba.Battle",
                "Moba.BattleTeam",
                "Moba.BattleActor",
                "Moba.BattleHero",
                "Moba.BattleTower",
                "Moba.AISystem",
                "Moba.BattleInput",
                "Moba.BattleInputArgs_MoveForward",
                "Moba.BattleInputArgs_PlaySkill",
                "Moba.BevActionMoving",
                "Moba.BattleTips",
                "Moba.EasyJoyStickHandle",
                "Moba.BattleEquipSystem",
                "Moba.BattlePvcMobaEquipSystem",
                "Moba.AIPVPArm",
                "Moba.Skill.LineEffect",
                "SurrenderAI",
                "Moba.Surrender",
                "DefineEquipMgr",
                "Moba.PvcMobaPhase_Running",
                "Moba.PvcMobaPhase_Ready",
                "Moba.PvcMobaPhase_Complete",
                "Moba.GameShopingPanelCtrl",
                "Moba.ArmRecommendRule",
                "Moba.MobaMiniMap",
                "Moba.BattleRandMgr",
                "Moba.Skill.GetAroundPosNode",
                "Moba.Skill.RandomSummonPosNode",
                "BattleGuideUI",
                "BattleCamera",
                "AllyHeroInfo",
                "PVPHeroSelectCtrl",
                "PVPHeroHeadCtrl",
                "UIHeroModelCtrl",
                "HeroSkinItem",
                "HeroSkinMgr",
                "PVPSystemCtrl",
                "PVPTeamPanelCtrl",
                "PVPTeamCtrl",
                "PVPPlayerItem",
                "PVPRoomTipsCtrl",
                "PVCLoadingCtrl",
                "LoadingCtrl",
                "PVCPlayerItem",
                "PlayerHeadCtrl",
                "BattleServerLogicCtrl",
                "MainEntryCtrl",
                "RankMainUICtrl",
                "LoginCtrl",
                "UIInterface",
                "MessageBox",
                "PlaySkill",
                "PvpBattleTest",
                "LocalBattleTest",
                "UnitHeadInfo",
                "TopHeadLevelInfo",
                "MAMI.MobaGameHeroInfo",
                "MAMI.GameContext",
                "Moba.HeroCache",
                "Moba.RoleInfoCache",
                "Moba.MobaGameType",
                "ChapterDataCache",
                "UIEntryMgr",
                "MAMI.UIManager",
                "MAMI.CoreEntry",
                "GameDataMgr",
                "Messenger",
                "TipsMgr",
                "IDIPCache",
                "SystemSetingsData",
                "SystemSetingsDataCache",
                "PVPStoneCache",
                "VersusStoneLevels40",
                "Growth35",
                "GodxModesLocal",
                "TalentSkillMgr",
                "EChatChn",
                "FChatInfo",
                "FChatPlayer",
                "FChatMgr",
                "Moba.MBHeroData",
                "Moba.BattleUitls",
                "Moba.AIBattleSetting",
                "Moba.BevAI_LVL",
                "Moba.AIBattleConfig",
                "Moba.BattleRecordSystem",
                "Moba.BattlePvcMobaRecordSystem",
                "Moba.ActorAIVisual",
                "MAMI_Logic.ActorInfo",
                "MAMI_Logic.HeroData",
                "MAMI_Logic.ActorAttribute",
                "MAMI_Logic.RandSeq",
                "GamePlay",
                "Moba.GamePlay5V5",
                "Moba.GamePlayDLD",
                "BattleChatChannel",
                "BattleChatInfo",
                "BattleChatMaskItemCtrl",
                "BattleChatPanel",
                "BattleChatSender",
                "BattleChatSwitcher",
                "BattleChatView",
                "Moba.FastChat",
                "Moba.FastChatSender",
                "Moba.FastChatCommand",
                "Moba.FastChatSignalTable",
                "FastChatBubble",
                "HUDRoot",
                "ActorDataBase",
                "Moba.PlayerData",
                "UIInput",
                "UIGrid",
                "NGUITools",
                "FmodMgr",
                "FChatRecord",
                "FChatMiniPanel",
                "FChatPanel",
                "Moba.PlayerOperation",
                "Moba.AreaOperation",
                "Moba.DirOperation",
                "Moba.OperationMgr",
                "SkillHandlerMgr",
                "Moba.Bev_AIAutoControlType",
                "Moba.Bev_AIAutoHostMode",
                "Moba.ActorAIFoundtion",
                "Moba.ActorAIHeroFoundtion",
                "Moba.BevActionMovingSkill",
                "MAMI_Logic.AloneScanerEffect",
                "Moba.BattleTimer",
                "Moba.BattleRatingPointSystem",
                "UIDataRoot",
                "MAMI.MobaGamePlayData",
                "Mediator",
                "V",
                "Moba.BattleInputCollection",
                "Moba.BattleInputArgs",
                "Moba.BattleInputArgs_MoveEnd",
                "Moba.BattleInputArgs_Pick",
                "Moba.BattleInputArgs_Lock",
                "Moba.BattleInputHander",
                "Moba.BattleActorPicker",
                "Moba.MapQuadTreeMgr",
                "Moba.BattleActorManager",
                "Moba.BattlePlayerManager",
                "Moba.BattlePlayer",
                "Moba.BattleActorBuffCtrlEffect",
                "MAMI_Logic.ActorBehavior",
                "MAMI_Logic.LogicTransform",
                "Moba.Skill.MobaSkill",
                "Moba.Skill.MobaSkillData",
                "Moba.BattleResult",
                "Moba.BattleResultType",
                "Moba.BattleWinType",
                "Moba.BattleResultEvaluator",
                "Moba.BattlePvcMobaResultEvaluator",
                "Moba.PVCMobaBattle",
                "Moba.BattleInfo",
                "Moba.BattleTeamType",
                "Moba.Move.ActorMoveAgent",
                "Moba.Move.MoveCtrl",
                "Moba.Move.RunBehavior",
                "Moba.Move.ObstructInterface",
                "Moba.MeshMap.MeshMapMgr",
                "Moba.MeshMap.MapBaseY",
                "Moba.MeshMap.GlobalDOInterface",
                "Moba.Skill.LockMoveDir",
                "Moba.Skill.ActorIsOwner",
                "Moba.Skill.NodeOutPoint",
                "Moba.Skill.SkillNodeConnection",
                "Moba.Skill.SkillNode",
                "Moba.Skill.EliteSkillMgr",
                "Moba.Skill.EliteSkillMgr/EliteNode",
                "MAMI_Logic.HideController",
                "GamePlay",
                "EnemyListCtrl",
                "MAMI.NetDelayInfo",
                "PVPHeroTalentSkillChooseCtrl",
                "PauseEffect",
                "MAMI_Logic.AddNewBuffOneShotLocal",
                "MAMI_Logic.BuffEffect",
                "MAMI_Logic.Buff",
                "MAMI_Logic.DisableLS",
                "DisableState",
                "ToughSys",
                "MAMI_Logic.SkillInfoCarrier",
                "Moba.Skill.SkillFlowMgr",
                "Moba.Skill.MobaSkillData/SkillPhase",
                "Moba.Skill.MobaSkillData/SkillEffect",
                "Moba.Skill.MobaSkillData/DamageType",
                "ActorDisplayCtrl",
                "MAMI_Logic.PullBuffEffect",
                "Moba.PullMove.BaseMoveNode",
                "Moba.Skill.HeroTrackMove",
                "Moba.EnemyItem",
                "Moba.BattleAIGankGroupSystem",
                "Moba.ActorAIHeroVisual",
                "Moba.BattleObstruct",
                "Moba.Skill.CreateFlyArrow",
                "Moba.Skill.FlyBackArrow",
                "Moba.WuDiMgr",
                "Moba.XSpaceMgr",
                "Moba.Skill.IsActorSameTeam",
                "Moba.BevHeroCondFollowTarget",
                "CtrlElement",
                "Moba.Skill.SkillFlow",
                "Moba.Skill.RockerProcess",
                "Moba.Skill.TurningCmdProxy",
                "Moba.Skill.TurningCmdLocal",
                "Moba.Skill.TurningCmdSelf",
                "Moba.Skill.SetJoystickParamNode",
                "Moba.AdjustDirSpecialHandle",
                "Moba.SkillHandlerArg",
                "HeroHeadIconMgr",
                "Moba.HeroIconOp.EnemyHeroIconContainer",
                "Moba.Skill.SkillMsgMgr",
                "GrassTriggerObj",
                "Moba.Grass.ActorGrassInfo",
                "ActorMovement",
                "ActorEffectCtrl",
                "ResPoolForNc",
                "HUDText",
                "UIPanel",
                "PostProcessChain",
                "PostProcessChainInternal",
                "PoolResItem",
                "Moba.EffectPlayer",
                "Moba.Skill.VarCtrlFlyEffectNode",
                "Moba.Skill.SpeedEffect",
                "Moba.Skill.SNTwoPoint",
                "Moba.Skill.ColliderCheckNode",
                "Moba.Skill.HeroTimeMove",
                "Moba.Skill.Repeat",
                "Moba.Skill.SNIf5v5",
                "Moba.BevHeroCondStand",
                "Moba.BevActionSkill",
                "PVPSetingsCtrl",
                "Moba.Skill.MoveP2PNode",
                "Moba.Skill.EffectRandomPlay",
                "Moba.Skill.SNOnePoint",
                "Moba.Skill.SkillVar",
                "Moba.Skill.SkillVarDomain",
                "Moba.Skill.POS_ROT_INFO",
                "Moba.Move.PathMgr",
                "Moba.PVCSpawnMgr",
                "Moba.PVCSpawnMgr/SpawnGroupInfo",
                "Moba.AIMapPathSystem",
                "Moba.BattleIndicator",
                "Moba.BattleCreator",
                "ActorState",
                "BeatBackState",
                "Moba.Skill.SkillFlowMgr",
                "Moba.Skill.EffectOnActorNode",
                "Moba.Skill.EffectOnActorNodeExtend",
                "Moba.Skill.CameraTweenFollow",
                "Moba.BevActionFollowTarget",
                "Moba.Skill.ReboundEffect",
                "Moba.Skill.BlackFlash",
                "Moba.Skill.UIInteractiveSliderSkillNode",
                "Moba.ActorAIEventSystem",
                "Moba.Skill.RangeHitInterval",
                "MAMI_Logic.ChangeAttrEffect",
                "MAMI_Logic.BuffEffect",
                "Moba.BattleEquipSystem",
                // Stage B [Batch H2 + H3 Hero Fixes]
                "Moba.Skill.SNAttack",
                "Moba.Skill.SetDirTransform",
                "Moba.Skill.GetPositionRoleToward",
                "Moba.Skill.TeleportNode",
                "Moba.Skill.Transparent",
                "Moba.Skill.DoHurtEffect",
                "Moba.Skill.NodeOutPoint",
                "Moba.Skill.SkillNodeConnection",
                "Moba.Skill.HurtNode",
                "MAMI_Logic.DamageCalculator",
                // Stage B [Offline Custom Room Plan B]
                "MAMI_Logic.BattleUtils",
                "Moba.BattlePlayerManager",
                "Moba.BattlePlayer",
                "PVPPlayerItem",
                // Stage B [Smart Hard AI v2]
                "Moba.ActorAIFoundtion",
                "Moba.ActorAISkillSelect",
                "Moba.ActorAIUtils",
                "Moba.BevNodePrecondition",
                "Moba.BevCommonCondMp",
                "Moba.BevHeroCondTp",
                "Moba.BevHeroCondEscape",
                "Moba.BevHeroCondSkill",
                "Moba.BevHeroCondNormalSkill",
                "Moba.BevHeroCondGank",
                "Moba.BattleSkillPtSystem",
                "Moba.BattleActorBuffCtrlEffect",
                "Moba.Tomato.TomatoContainer",
                "Moba.Skill.MobaSkill",
                "Moba.Skill.MobaSkillData",
                "Moba.Skill.SkillTriggerParam",
                "MAMI_Logic.HeroSpellInfo",
                "MAMI_Logic.ActorBehavior",
                "MAMI_Logic.LogicMovement",
                "MAMI_Logic.LogicState",
                "MAMI_Logic.LogicTransform",
                // Stage C [Pkg 3: SmartAiV3 & Singleplayer Full Suite] (deduplicated)
                "Moba.Skill.SkillFlowMgr",
                "Moba.Skill.SkillFlow",
                "Moba.Skill.CreateFlyArrow",
                "Moba.Skill.ItemArrowActor",
                "Moba.Skill.CreateHelixArrow",
                "Moba.Skill.RangeHitInterval",
                "Moba.MagicFieldActor",
                "MAMI_Logic.MagicFieldBuffEffect",
                "MagicField.MFBase",
                "MagicField.MFShapeSearch",
                "MagicField.MFShapeSearch/Searcher",
                "Moba.Grass.ActorGrassInfo",
                "GrassTriggerObj",
                "Moba.Skill.PlayerSkillLoaderProxy",
                "Moba.Skill.PlayerSkillLoaderProxyLocal",
                "Moba.Skill.PlayerSkillProxy",
                "Moba.BattleAIGankGroupSystem",
                "Moba.GankGroupList",
                "Moba.ArmRecommendRule",
                "Moba.ArmRecommendRule/QuickBuyItem",
                "Moba.BevCondSpecificSkillGroup",
                "Moba.PVEMobaBattle",
                "Moba.PVESingleBattle",
                "PVEBattle",
                "GodxModesLocal",
                "SectionInfoCtrl",
                "ChapterItemCtrl",
                "ChapterInfo",
                "PVPMatchRecordMgr",
                "PVPMatchRecordCtrl",
                "PVPMatchRecordItemCtrl",
                "PVPRoleInfoCtrl",
                "QualifyingSystemCtrl",
                "MainEntryCtrl",
                "EntryUI",
                "PVPSystemCtrl",
                "SchoolCtrl",
                "Moba.FastChatSender",
                "Moba.MobaMiniMap",
                "Moba.BattlePvcMobaResultEvaluator",
                "OffLineArenaCtrl",
                "ChallengePanelCtrl",
                // Batch 6-Bug Fixes: Jungle LOS, Tower Escape Stall, Clown Puppet Leash, Challenge Jump
                "Moba.BevHeroCondSeekTarget",
                "Moba.BevActionEscape",
                "Moba.BevActionTp",
                "Moba.BevActionRescueBase",
                "UnitHeadInfo",
                "Moba.BattleSyncSummon",
                "MAMI_Logic.CheckSummonDistLocal",
                "PVEHeroSelecetCtrl",
                "PVEToolItemCtrl",
                "ChallengeJumpFXCtrl",
                "ChallengeDataCache",
                "ChallengeManager",
                "SignCache",
                "GodxLeaderboards"
            };

            foreach (string typeName in fullTypePromotions)
            {
                TypeDefinition td = ResolveTypeSupportingNested(mod, typeName);
                if (td == null)
                {
                    throw new InvalidOperationException("Required v55-merged type missing during PromoteVisibility: " + typeName);
                }
                MakeTypeAndMembersPublic(td);
            }

            TypeDefinition runningPhaseTd = RequireType(mod, "Moba.PvcMobaPhase_Running");
            FieldDefinition aiOpenFinishFd = RequireField(runningPhaseTd, "m_bAIOpenFinish");
            if (!runningPhaseTd.IsPublic || !aiOpenFinishFd.IsPublic || !aiOpenFinishFd.IsNotSerialized)
            {
                throw new InvalidOperationException("Moba.PvcMobaPhase_Running or m_bAIOpenFinish failed public/NotSerialized promotion");
            }
        }

        private static void MakeTypeAndMembersPublic(TypeDefinition td)
        {
            if (td.IsNested)
            {
                td.IsNestedPublic = true;
            }
            else
            {
                td.IsPublic = true;
            }

            foreach (FieldDefinition fd in td.Fields)
            {
                if (fd.IsLiteral && !fd.HasConstant)
                {
                    continue;
                }
                if (!fd.IsCompilerControlled && !fd.IsPublic)
                {
                    bool hasSerializeField = false;
                    if (fd.HasCustomAttributes)
                    {
                        foreach (CustomAttribute ca in fd.CustomAttributes)
                        {
                            if (ca.AttributeType != null && ca.AttributeType.Name == "SerializeField")
                            {
                                hasSerializeField = true;
                                break;
                            }
                        }
                    }
                    if (!fd.IsStatic && !hasSerializeField)
                    {
                        fd.IsNotSerialized = true;
                    }
                    fd.IsPublic = true;
                }
            }

            foreach (MethodDefinition md in td.Methods)
            {
                if (!md.IsCompilerControlled)
                {
                    md.IsPublic = true;
                }
            }

            foreach (TypeDefinition nested in td.NestedTypes)
            {
                if (!nested.Name.StartsWith("<"))
                {
                    MakeTypeAndMembersPublic(nested);
                }
            }
        }

        private static void RunApply(
            string managedDir,
            string runtimeDllPath,
            string hdScenesPath,
            string outPatchedDll,
            string abiTxtOut,
            string abiSymbolsOut,
            DevHotfixOptions devHotfix)
        {
            string srcDll = Path.Combine(managedDir, "Assembly-CSharp.dll");
            string runtimeDir = Path.GetDirectoryName(Path.GetFullPath(runtimeDllPath));
            DefaultAssemblyResolver resolver = CreateUnity20Resolver(managedDir, runtimeDir);

            ReaderParameters rp = new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadWrite = false,
                InMemory = true
            };

            using (AssemblyDefinition asm = AssemblyDefinition.ReadAssembly(srcDll, rp))
            using (AssemblyDefinition runtimeAsm = AssemblyDefinition.ReadAssembly(runtimeDllPath, rp))
            {
                ModuleDefinition mod = asm.MainModule;
                TypeDefinition hooksType = runtimeAsm.MainModule.GetType("WemobaLan.LanHooks");
                if (hooksType == null)
                {
                    throw new InvalidOperationException("WemobaLan.LanHooks not found in " + runtimeDllPath);
                }

                // 0. Normalize any pre-existing mscorlib 4.0.0.0 AssemblyRef to Unity 2.0.5.0
                NormalizeMscorlibReferences(mod);

                // 1. Promote visibility identically to --prepare
                PromoteVisibility(mod);

                // 2. Strip 8 high-frequency Debug.Log calls inside GodxLocalSkin AND remove Hero #38 magic skin 65500 hijack
                StripGodxLocalSkinLogSpamAndRemoveHero38Hijack(mod);

                // 3. Native Room Takeover + Lockstep + Symmetric MovePath MeshAdjust + Tower AI Guard + Tower Tip Mute + Teammate Camera Switch
                ApplyFeatureAHooks(mod, hooksType);
                ApplyTowerAiGuardAndTowerTipFilter(mod, hooksType);
                ApplyTeammateAvatarCameraSwitchHooks(mod, hooksType);

                // 4. Max Graphics (PictureToggle=3, HighEff) + Locked 60fps & HalveFram=false + Switchable HDScenes (2x ETC2 102MB / Orig 54MB)
                ApplyFeatureBGraphicsAnd60Fps(mod, hooksType);
                ReplaceEmbeddedOfficialHdScenes(mod, managedDir, hdScenesPath);

                // 5. In-Battle Right-Side 1.8% Exact Limit (Zero Center HUD Shift) & Top MoneyBar Overflow Shrink Guard
                ApplyBattleSkillButtonsRightShift(mod, hooksType);
                ApplyTopMoneyBarOverflowFix(mod, hooksType);

                // 6. 8/8 All-Mode Bot Skins: Arena Attacking Player Self-Chosen Skins + Defending AI Bots Random Non-Default Skins + Isolated HeroData Clone
                ApplyFeatureCArenaBotSkins(mod, hooksType);

                // 7. Official Winter Festival Dynamic Home Background Default (UI_BG_jgns)
                ApplyFeatureDHomeBgSwitcher(mod, hooksType);

                // 8. Full Official Winter Snow Festival Theme (Home snow + effectObjs + Rank snow + effectObjs + 21:9 full-bleed + Festival BGM)
                ApplyFeatureEFestivalWinterTheme(mod, hooksType);

                // 9. Gem System Precision Fix (Offline 9-Lv Bot Gems + Online 5-Lv Fair PVP Gems + Cold-Start wID Root Fix)
                ApplyFeatureFGemSystemFixes(mod, hooksType);

                // 10. Offline Arena Full Growth Restoration (P0-2) + Online Summoner Skills System Openness (P1-2)
                ApplyFeatureHArenaGrowthAndOnlineTalentSkills(mod, hooksType);

                // 11. Official Smart Hard AI (Strictly Hero ActorType == 0) + Eliminate Online AI Desync
                ApplyFeatureGSmartAiAndOnlineDeterminism(mod, hooksType);

                // 12. Native Open-Source & Anti-Resale / Anti-Traffic-Diversion Notice (Login version bar + Reliable 1.2s Home MessageBox + System Chat)
                ApplyFeatureIOpenSourceAntiResaleNotice(mod, hooksType);

                // 13. Replace 7-Day Login Promo Ad Loading Screens (xinshou_loading01..03) with 6 Clean Built-In Hero Artworks + 21:9 Full-Bleed
                ApplyFeatureJCleanLoadingArtwork(mod, managedDir, hooksType);

                // 14. Clean Lobby World Chat (100% Purge GodxWorldChatLocal Fake Bots, Keep Only User Open-Source Notice)
                ApplyFeatureKCleanLobbyWorldChat(mod, hooksType);

                // 15. Package 1 Online Lockstep Desync Root Elimination (ROOT-1..7), Target/Tower Switch & Settlement Null-Safety
                ApplyOnlineLockstepDesyncAndTargetFixes(mod, hooksType);
                ApplyStageAZeroDesyncRootFixes(mod, hooksType);
                ApplyStageBHeroFixesBatchH1(mod, hooksType);

                // v6 Parallel Fix #2: P0/P1 Divergence Bosses, Async Door/Obstruct/Arrows & Vision/Settlement Fixes
                ApplyFeatureV6DeterminismAndAsyncFixes(mod, hooksType);

                // v7 Split Fix #1B: Full base-DLL wall-clock replacement + single-client local-view symmetry + FlyBackArrow/UpDownLock hooks
                ApplyFeatureV7ClockSymmetryAndArrowHooks(mod, hooksType);

                // v7.1 Room 165641 Frame 960 Root Fix: Team-symmetric 15Hz online hero respawn duration + SetDead/OnDead/HurtCallback determinism
                ApplyFeatureV71RespawnAndDeathSymmetryFixes(mod, hooksType);

                // v8 Ultimate Stable Client: 11 deterministic P0/P1 sync fixes (64-bit integer grass, skill graphic->logic migration, FightMode/outViewRange/IsHpOk, 1913/1914 closure)
                ApplyFeatureV8UltimateDeterminismFixes(mod, hooksType);

                // Stage B [Package 2 Completion]: Batch H2/H3 Hero Fixes, Offline Custom Room (Plan B) & Smart Hard AI v2
                ApplyStageBPackage2Hooks(mod, hooksType);

                // Toolchain Runtime Resource Override Gates (188 TDR tables + 2,108 SkillFlow XMLs + 47 BevTrees + 385 Spawners)
                ApplyRuntimeDataOverlayHooks(mod, hooksType);

                // 2026-12-25 Bugfix Batch (#3 Shop ClearSelShopItem + Boots Quality, #4 Golden Summoner, #5 Clown CommCD, #6 Garen RunAttack Summoner)
                ApplyBugfixBatch20261225Hooks(mod, hooksType);

                // 2026-12-25 M1/M2/M4 (Lv9 Gem Isolation, Online Custom Lv5 Stones Sync, Shop Compose Links + Recipe Tree + In-Battle Pre-Order)
                ApplyGemsEquipShopM1M4Hooks(mod, hooksType);

                // v12 Unified Fixes: LineEffect P0, NavMesh Seal, 32-bit DBT C# Sanitization, Surrender Plan 1, ARAM 1908, BigMap/MiniMap/Growth/#102
                ApplyV12UnifiedFixesAndDbtSanitization(mod, hooksType);

                // Stage C [Pkg 3 Merged & Audited]: SmartAiV3, Practice Sandbox, PVE Campaign Revival, Lobby Cleanup & Career
                ApplyStageCPkg3Hooks(mod, hooksType);
                ApplyPhase2A(mod, runtimeAsm.MainModule);

                if (!string.IsNullOrEmpty(abiTxtOut) || !string.IsNullOrEmpty(abiSymbolsOut) || devHotfix != null)
                {
                    List<string> abiSymbols;
                    string patcherAbi = CollectPatcherAbiAndSymbols(mod, out abiSymbols);
                    VerifyHotfixAbiAgainstRuntimeModule(runtimeAsm.MainModule, abiSymbols);

                    if (!string.IsNullOrEmpty(abiTxtOut))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(abiTxtOut)));
                        File.WriteAllText(abiTxtOut, patcherAbi + "\n", new UTF8Encoding(false));
                    }
                    if (!string.IsNullOrEmpty(abiSymbolsOut))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(abiSymbolsOut)));
                        File.WriteAllText(abiSymbolsOut, string.Join("\n", abiSymbols.ToArray()) + "\n", new UTF8Encoding(false));
                    }
                    Console.WriteLine("[WemobaPatcher] Computed PATCHER_ABI=" + patcherAbi + " across " + abiSymbols.Count + " WemobaLanRuntime TypeRef/MemberRef signatures.");

                    if (devHotfix != null)
                    {
                        ApplyDevHotfixBootstrap(mod, managedDir, runtimeDllPath, patcherAbi, devHotfix);
                        List<string> postSymbols;
                        string postAbi = CollectPatcherAbiAndSymbols(mod, out postSymbols);
                        if (!string.Equals(postAbi, patcherAbi, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException("DEV_HOTFIX ABI drift detected after bootstrap injection: " + patcherAbi + " -> " + postAbi);
                        }
                    }
                }

                // Verify AssemblyNameReferences never pulled .NET 4.x
                foreach (AssemblyNameReference aref in mod.AssemblyReferences)
                {
                    if (aref.Version != null && aref.Version.Major >= 4)
                    {
                        throw new InvalidOperationException("FORBIDDEN AssemblyReference " + aref.Name + " " + aref.Version);
                    }
                }

                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPatchedDll)));
                asm.Write(outPatchedDll);
                Console.WriteLine("[WemobaPatcher] Successfully wrote patched v55-merged Assembly-CSharp.dll -> " + outPatchedDll);
            }
        }

        private static MethodReference ImportHook(ModuleDefinition mod, TypeDefinition hooksType, string methodName, int paramCount)
        {
            foreach (MethodDefinition md in hooksType.Methods)
            {
                if (md.Name == methodName && md.Parameters.Count == paramCount)
                {
                    if (md.HasGenericParameters)
                    {
                        throw new InvalidOperationException("Hook method MUST NOT be generic: " + methodName);
                    }
                    return mod.ImportReference(md);
                }
            }
            throw new InvalidOperationException("Hook method not found: WemobaLan.LanHooks::" + methodName + "/" + paramCount);
        }

        private static TypeDefinition RequireType(ModuleDefinition mod, string fullName)
        {
            TypeDefinition td = ResolveTypeSupportingNested(mod, fullName);
            if (td == null)
            {
                throw new InvalidOperationException("Type not found: " + fullName);
            }
            return td;
        }

        private static MethodDefinition FindMethod(TypeDefinition td, string name, int paramCount)
        {
            if (td == null) return null;
            for (int i = 0; i < td.Methods.Count; i++)
            {
                MethodDefinition m = td.Methods[i];
                if (m.Name == name && m.Parameters.Count == paramCount)
                {
                    return m;
                }
            }
            return null;
        }

        private static MethodDefinition RequireMethod(TypeDefinition td, string name, int paramCount)
        {
            foreach (MethodDefinition md in td.Methods)
            {
                if (md.Name == name && md.Parameters.Count == paramCount)
                {
                    return md;
                }
            }
            throw new InvalidOperationException("Method not found: " + td.FullName + "::" + name + "/" + paramCount);
        }

        private static MethodDefinition RequireMethodByFirstParam(TypeDefinition td, string name, int paramCount, string firstParamTypeFullName)
        {
            foreach (MethodDefinition md in td.Methods)
            {
                if (md.Name == name && md.Parameters.Count == paramCount)
                {
                    if (paramCount == 0 || md.Parameters[0].ParameterType.FullName == firstParamTypeFullName)
                    {
                        return md;
                    }
                }
            }
            throw new InvalidOperationException("Method overload not found: " + td.FullName + "::" + name + "(" + firstParamTypeFullName + ")");
        }

        private static void ExpandShortBranches(MethodBody body)
        {
            if (body == null) return;
            foreach (Instruction ins in body.Instructions)
            {
                Code c = ins.OpCode.Code;
                switch (c)
                {
                    case Code.Br_S: ins.OpCode = OpCodes.Br; break;
                    case Code.Brfalse_S: ins.OpCode = OpCodes.Brfalse; break;
                    case Code.Brtrue_S: ins.OpCode = OpCodes.Brtrue; break;
                    case Code.Beq_S: ins.OpCode = OpCodes.Beq; break;
                    case Code.Bge_S: ins.OpCode = OpCodes.Bge; break;
                    case Code.Bgt_S: ins.OpCode = OpCodes.Bgt; break;
                    case Code.Ble_S: ins.OpCode = OpCodes.Ble; break;
                    case Code.Blt_S: ins.OpCode = OpCodes.Blt; break;
                    case Code.Bne_Un_S: ins.OpCode = OpCodes.Bne_Un; break;
                    case Code.Bge_Un_S: ins.OpCode = OpCodes.Bge_Un; break;
                    case Code.Bgt_Un_S: ins.OpCode = OpCodes.Bgt_Un; break;
                    case Code.Ble_Un_S: ins.OpCode = OpCodes.Ble_Un; break;
                    case Code.Blt_Un_S: ins.OpCode = OpCodes.Blt_Un; break;
                    case Code.Leave_S: ins.OpCode = OpCodes.Leave; break;
                }
            }
        }

        private static void RetargetBranches(MethodBody body, Instruction oldTarget, Instruction newTarget)
        {
            if (body == null || oldTarget == null || newTarget == null || oldTarget == newTarget)
            {
                return;
            }
            foreach (Instruction ins in body.Instructions)
            {
                if (ins.Operand == oldTarget)
                {
                    ins.Operand = newTarget;
                }
                else
                {
                    Instruction[] switchTargets = ins.Operand as Instruction[];
                    if (switchTargets != null)
                    {
                        for (int s = 0; s < switchTargets.Length; s++)
                        {
                            if (switchTargets[s] == oldTarget)
                            {
                                switchTargets[s] = newTarget;
                            }
                        }
                    }
                }
            }
            if (body.HasExceptionHandlers)
            {
                foreach (ExceptionHandler eh in body.ExceptionHandlers)
                {
                    if (eh.TryStart == oldTarget) eh.TryStart = newTarget;
                    if (eh.TryEnd == oldTarget) eh.TryEnd = newTarget;
                    if (eh.HandlerStart == oldTarget) eh.HandlerStart = newTarget;
                    if (eh.HandlerEnd == oldTarget) eh.HandlerEnd = newTarget;
                    if (eh.FilterStart == oldTarget) eh.FilterStart = newTarget;
                }
            }
        }

        private static void PrependVoidCall(MethodDefinition md, MethodReference hookRef, params Instruction[] loadArgs)
        {
            ExpandShortBranches(md.Body);
            ILProcessor il = md.Body.GetILProcessor();
            Instruction first = md.Body.Instructions[0];
            foreach (Instruction argIns in loadArgs)
            {
                il.InsertBefore(first, argIns);
            }
            il.InsertBefore(first, il.Create(OpCodes.Call, hookRef));
        }

        private static void PrependBoolInterceptVoid(MethodDefinition md, MethodReference hookRef, params Instruction[] loadArgs)
        {
            ExpandShortBranches(md.Body);
            ILProcessor il = md.Body.GetILProcessor();
            Instruction first = md.Body.Instructions[0];
            foreach (Instruction argIns in loadArgs)
            {
                il.InsertBefore(first, argIns);
            }
            il.InsertBefore(first, il.Create(OpCodes.Call, hookRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
        }

        private static void PrependTriStateBoolOverride(ModuleDefinition mod, MethodDefinition md, MethodReference hookRef, params Instruction[] loadArgs)
        {
            ExpandShortBranches(md.Body);
            md.Body.InitLocals = true;
            VariableDefinition vRes = new VariableDefinition(mod.TypeSystem.Int32);
            md.Body.Variables.Add(vRes);
            ILProcessor il = md.Body.GetILProcessor();
            Instruction origFirst = md.Body.Instructions[0];

            foreach (Instruction argIns in loadArgs)
            {
                il.InsertBefore(origFirst, argIns);
            }
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, hookRef));
            il.InsertBefore(origFirst, il.Create(OpCodes.Stloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(origFirst, il.Create(OpCodes.Blt, origFirst));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(origFirst, il.Create(OpCodes.Cgt_Un));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
        }

        private static void PrependTriStateIntOverride(ModuleDefinition mod, MethodDefinition md, MethodReference hookRef, params Instruction[] loadArgs)
        {
            ExpandShortBranches(md.Body);
            md.Body.InitLocals = true;
            VariableDefinition vRes = new VariableDefinition(mod.TypeSystem.Int32);
            md.Body.Variables.Add(vRes);
            ILProcessor il = md.Body.GetILProcessor();
            Instruction origFirst = md.Body.Instructions[0];

            foreach (Instruction argIns in loadArgs)
            {
                il.InsertBefore(origFirst, argIns);
            }
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, hookRef));
            il.InsertBefore(origFirst, il.Create(OpCodes.Stloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(origFirst, il.Create(OpCodes.Blt, origFirst));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
        }

        private static void PrependSentinelIntOverride(ModuleDefinition mod, MethodDefinition md, int passThroughSentinel, MethodReference hookRef, params Instruction[] loadArgs)
        {
            ExpandShortBranches(md.Body);
            md.Body.InitLocals = true;
            VariableDefinition vRes = new VariableDefinition(mod.TypeSystem.Int32);
            md.Body.Variables.Add(vRes);
            ILProcessor il = md.Body.GetILProcessor();
            Instruction origFirst = md.Body.Instructions[0];

            foreach (Instruction argIns in loadArgs)
            {
                il.InsertBefore(origFirst, argIns);
            }
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, hookRef));
            il.InsertBefore(origFirst, il.Create(OpCodes.Stloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4, passThroughSentinel));
            il.InsertBefore(origFirst, il.Create(OpCodes.Beq, origFirst));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
        }

        private static void InsertBeforeEveryRet(MethodDefinition md, MethodReference hookRef, Func<ILProcessor, Instruction[]> makeArgs)
        {
            ExpandShortBranches(md.Body);
            ILProcessor il = md.Body.GetILProcessor();
            List<Instruction> rets = new List<Instruction>();
            var bodyIns = md.Body.Instructions;
            for (int idx = 0; idx < bodyIns.Count; idx++)
            {
                Instruction ins = bodyIns[idx];
                if (ins.OpCode == OpCodes.Ret)
                {
                    if (md.Body.HasExceptionHandlers)
                    {
                        foreach (ExceptionHandler eh in md.Body.ExceptionHandlers)
                        {
                            int tryStart = eh.TryStart != null ? bodyIns.IndexOf(eh.TryStart) : -1;
                            int tryEnd = eh.TryEnd != null ? bodyIns.IndexOf(eh.TryEnd) : bodyIns.Count;
                            int hStart = eh.HandlerStart != null ? bodyIns.IndexOf(eh.HandlerStart) : -1;
                            int hEnd = eh.HandlerEnd != null ? bodyIns.IndexOf(eh.HandlerEnd) : bodyIns.Count;
                            if ((tryStart >= 0 && idx >= tryStart && idx < tryEnd) ||
                                (hStart >= 0 && idx >= hStart && idx < hEnd))
                            {
                                throw new InvalidOperationException("Invalid CIL: ret inside protected ExceptionHandler region in " + md.FullName);
                            }
                        }
                    }
                    rets.Add(ins);
                }
            }
            foreach (Instruction retIns in rets)
            {
                Instruction[] args = makeArgs != null ? makeArgs(il) : new Instruction[0];
                Instruction callIns = il.Create(OpCodes.Call, hookRef);
                Instruction newRet = il.Create(OpCodes.Ret);

                if (args.Length > 0)
                {
                    retIns.OpCode = args[0].OpCode;
                    retIns.Operand = args[0].Operand;
                    Instruction cursor = retIns;
                    for (int i = 1; i < args.Length; i++)
                    {
                        il.InsertAfter(cursor, args[i]);
                        cursor = args[i];
                    }
                    il.InsertAfter(cursor, callIns);
                    il.InsertAfter(callIns, newRet);
                }
                else
                {
                    retIns.OpCode = callIns.OpCode;
                    retIns.Operand = callIns.Operand;
                    il.InsertAfter(retIns, newRet);
                }
            }
        }

        private static MethodDefinition WaveMethod(ModuleDefinition mod, string type, string signature)
        {
            MethodDefinition found = null;
            foreach (MethodDefinition method in RequireType(mod, type).Methods)
            {
                if (method.FullName != signature || method.IsStatic) continue;
                if (found != null) throw new InvalidOperationException("Duplicate " + signature);
                found = method;
            }
            if (found == null || !found.HasBody) throw new InvalidOperationException("Missing " + signature);
            return found;
        }

        private static void PatchWaveThree(ModuleDefinition mod, TypeDefinition hooks)
        {
            MethodDefinition create = WaveMethod(mod, "Mediator",
                "Moba.BattleInput Mediator::CreateSkillInput(System.Int32,System.Boolean,MAMI_Logic.LogicVector3,MAMI_Logic.LogicVector3,System.Int32)");
            MethodDefinition update = WaveMethod(mod, "Moba.Skill.SkillFlowMgr",
                "System.Void Moba.Skill.SkillFlowMgr::LogicUpdate(System.Int64)");
            MethodDefinition windup = WaveMethod(mod, "Moba.Skill.SNAttack", "System.Void Moba.Skill.SNAttack::LogicEnterQiaoYao()");
            MethodDefinition end = WaveMethod(mod, "Moba.Skill.HeroTimeMove", "System.Void Moba.Skill.HeroTimeMove::OnEnd()");
            foreach (MethodDefinition method in new MethodDefinition[] { create, update, end })
            {
                int exits = 0;
                foreach (Instruction instruction in method.Body.Instructions)
                    if (instruction.OpCode == OpCodes.Ret) ++exits;
                if (exits != 1) throw new InvalidOperationException("Unexpected exits: " + method.FullName);
            }
            InsertBeforeEveryRet(create, ImportHook(mod, hooks, "FreezeFlashInput", 1),
                il => new Instruction[] { il.Create(OpCodes.Dup) });
            InsertBeforeEveryRet(update, ImportHook(mod, hooks, "OnAfterSkillLogicUpdate", 0), null);
            ExpandShortBranches(windup.Body);
            Instruction go = EconomyCall(windup, "Go");
            if (((MethodReference)go.Operand).FullName != "System.Void Moba.Skill.NodeOutPoint::Go(Moba.Skill.SkillNode,Moba.Skill.SkillVarDomain)")
                throw new InvalidOperationException(windup.FullName);
            ILProcessor windupIl = windup.Body.GetILProcessor();
            Instruction load = windupIl.Create(OpCodes.Ldarg_0);
            windupIl.InsertAfter(go, load);
            windupIl.InsertAfter(load, windupIl.Create(OpCodes.Call, ImportHook(mod, hooks, "OnAfterWindup", 1)));
            InsertBeforeEveryRet(end, ImportHook(mod, hooks, "OnAfterHeroMove", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            foreach (string action in new string[] { "Stop", "ForceFinished" })
                PrependVoidCall(WaveMethod(mod, "Moba.Skill.SkillFlow", "System.Void Moba.Skill.SkillFlow::" + action + "()"),
                    ImportHook(mod, hooks, "OnInterruptedFlow", 1), Instruction.Create(OpCodes.Ldarg_0));
            foreach (string type in new string[] { "Moba.Skill.AllocArrow", "Moba.Skill.AllocSerialArrow" })
                PrependVoidCall(WaveMethod(mod, type, "System.Void " + type + "::OnStart(Moba.Skill.SkillFlow)"),
                    ImportHook(mod, hooks, "OnArrowAllocation", 1), Instruction.Create(OpCodes.Ldarg_1));

            PrependVoidCall(WaveMethod(mod, "AidSkillRecocgnize", "System.Void AidSkillRecocgnize::OnFingerUp(FingerEvent)"),
                ImportHook(mod, hooks, "OnAidLift", 2), Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            MethodReference drag = ImportHook(mod, hooks, "IsSkillDrag", 2);
            foreach (string action in new string[] { "OnFingerMove", "OnFingerUp" })
            {
                MethodDefinition gesture = WaveMethod(mod, "SkillRecognize", "System.Void SkillRecognize::" + action + "(FingerEvent)");
                ExpandShortBranches(gesture.Body);
                ILProcessor il = gesture.Body.GetILProcessor();
                Instruction store = null;
                foreach (Instruction ins in gesture.Body.Instructions)
                {
                    if (ins.OpCode != OpCodes.Stfld || ((FieldReference)ins.Operand).FullName != "System.Boolean SkillRecognize::isManual") continue;
                    if (store != null) throw new InvalidOperationException(gesture.FullName);
                    store = ins;
                }
                if (store == null) throw new InvalidOperationException(gesture.FullName);
                if (action == "OnFingerMove")
                {
                    Instruction value = store.Previous;
                    if (value.OpCode != OpCodes.Ldc_I4_1) throw new InvalidOperationException(gesture.FullName);
                    value.OpCode = OpCodes.Ldarg_0;
                    il.InsertBefore(store, il.Create(OpCodes.Ldarg_1));
                    il.InsertBefore(store, il.Create(OpCodes.Call, drag));
                }
                else
                {
                    // Run only on the owning finger. Replace the value at the release reads.
                    int reads = 0;
                    foreach (Instruction ins in new List<Instruction>(gesture.Body.Instructions))
                    {
                        if (ins.OpCode != OpCodes.Ldfld || ((FieldReference)ins.Operand).FullName != "System.Boolean SkillRecognize::isManual") continue;
                        ins.OpCode = OpCodes.Ldarg_1;
                        ins.Operand = null;
                        il.InsertAfter(ins, il.Create(OpCodes.Call, drag));
                        ++reads;
                    }
                    if (reads != 2) throw new InvalidOperationException(gesture.FullName);
                }
            }
        }

        private static void SetReturnArg0(MethodDefinition md)
        {
            md.Body.Variables.Clear();
            md.Body.ExceptionHandlers.Clear();
            md.Body.InitLocals = false;
            md.Body.Instructions.Clear();
            ILProcessor il = md.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ret));
        }

        // ---------------- Core Patch 1: Strip GodxLocalSkin Debug.Log Spam & Remove Hero #38 Magic Skin 65500 Hijack ----------------

        private static void StripGodxLocalSkinLogSpamAndRemoveHero38Hijack(ModuleDefinition mod)
        {
            TypeDefinition skinType = RequireType(mod, "GodxLocalSkin");
            int stripped = 0;
            foreach (MethodDefinition md in skinType.Methods)
            {
                if (!md.HasBody) continue;
                ExpandShortBranches(md.Body);
                foreach (Instruction ins in md.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                    {
                        MethodReference mr = ins.Operand as MethodReference;
                        if (mr != null &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "UnityEngine.Debug" &&
                            mr.Name == "Log" &&
                            mr.Parameters.Count == 1 &&
                            mr.ReturnType.FullName == "System.Void")
                        {
                            ins.OpCode = OpCodes.Pop;
                            ins.Operand = null;
                            stripped++;
                        }
                    }
                }
            }
            if (stripped != 8)
            {
                throw new InvalidOperationException("Expected 8 Debug::Log(object) sites in GodxLocalSkin, stripped " + stripped);
            }

            SetReturnArg0(RequireMethod(skinType, "UseId", 2));
            SetReturnArg0(RequireMethod(skinType, "AddSkinArray", 2));
            SetReturnArg0(RequireMethod(skinType, "AddShowSkin", 2));
            SetReturnArg0(RequireMethod(skinType, "AddOwnSkin", 1));
            SetReturnArg0(RequireMethod(skinType, "AddOwnership", 2));

            Console.WriteLine("[WemobaPatcher] Stripped all " + stripped + " Debug::Log(object) spam sites in GodxLocalSkin and removed Hero #38 magic skin 65500 hijack (UseId/AddSkinArray/AddShowSkin/AddOwnSkin/AddOwnership -> ldarg.0; ret).");
        }

        // ---------------- Core Patch 2: In-Battle Right-Side 1.8% Exact Limit (Zero Center HUD Shift) + Non-Battle 21:9 Fullscreen ----------------

        private static void ApplyBattleSkillButtonsRightShift(ModuleDefinition mod, TypeDefinition hooksType)
        {
            TypeDefinition wsType = RequireType(mod, "WidescreenSafe55");

            // Non-battle symmetric 2.4% safe inset (strictly keeps 0.04f in battle so in-battle HUD is 100% untouched!)
            MethodDefinition getInset = RequireMethod(wsType, "GetSafeInsetRatio", 0);
            MethodReference overrideInset = ImportHook(mod, hooksType, "OverrideGetSafeInsetRatio", 0);
            getInset.Body.Variables.Clear();
            getInset.Body.ExceptionHandlers.Clear();
            getInset.Body.InitLocals = false;
            getInset.Body.Instructions.Clear();
            {
                ILProcessor iil = getInset.Body.GetILProcessor();
                iil.Append(iil.Create(OpCodes.Call, overrideInset));
                iil.Append(iil.Create(OpCodes.Ret));
            }

            // Full-bleed non-battle UITexture/UISprite backgrounds & 1200x960 popup blur/dark masks (no-op in battle)
            MethodDefinition adaptWidget = RequireMethod(wsType, "AdaptWidget", 1);
            MethodReference adaptNonBattleWidget = ImportHook(mod, hooksType, "AdaptNonBattleFullScreenWidget", 1);
            InsertBeforeEveryRet(
                adaptWidget,
                adaptNonBattleWidget,
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            // True 640p (568f half-width) idempotent 21:9 left safe-edge adaptation for RankMainUICtrl & standalone MainMenuCtrl
            MethodDefinition adaptRank = RequireMethod(wsType, "AdaptRankDrawer", 1);
            MethodReference adaptRankHook = ImportHook(mod, hooksType, "AdaptRankDrawer21x9", 1);
            adaptRank.Body.Variables.Clear();
            adaptRank.Body.ExceptionHandlers.Clear();
            adaptRank.Body.InitLocals = false;
            adaptRank.Body.Instructions.Clear();
            {
                ILProcessor ril = adaptRank.Body.GetILProcessor();
                ril.Append(ril.Create(OpCodes.Ldarg_0));
                ril.Append(ril.Create(OpCodes.Call, adaptRankHook));
                ril.Append(ril.Create(OpCodes.Ret));
            }

            MethodDefinition adaptMainMenu = RequireMethod(wsType, "AdaptMainMenuTopBar", 1);
            MethodReference adaptMainMenuHook = ImportHook(mod, hooksType, "AdaptMainMenuTopBar21x9", 1);
            adaptMainMenu.Body.Variables.Clear();
            adaptMainMenu.Body.ExceptionHandlers.Clear();
            adaptMainMenu.Body.InitLocals = false;
            adaptMainMenu.Body.Instructions.Clear();
            {
                ILProcessor mil = adaptMainMenu.Body.GetILProcessor();
                mil.Append(mil.Create(OpCodes.Ldarg_0));
                mil.Append(mil.Create(OpCodes.Call, adaptMainMenuHook));
                mil.Append(mil.Create(OpCodes.Ret));
            }

            // Widen UIStretch(Style.BasedOnHeight) full-screen masks/backgrounds (e.g. MessageBox/blur 1.79, UIBG 1.79, Loading BlackBG 2.00) on 21:9
            TypeDefinition uiStretchType = RequireType(mod, "UIStretch");
            PrependVoidCall(
                RequireMethod(uiStretchType, "Update", 0),
                ImportHook(mod, hooksType, "AdaptNonBattleUIStretch", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            MethodDefinition getRightVp = RequireMethod(wsType, "GetSafeRightViewport", 1);
            MethodReference adjustRightVp = ImportHook(mod, hooksType, "AdjustBattleRightViewport", 2);
            getRightVp.Body.InitLocals = true;
            VariableDefinition vOrigRight = new VariableDefinition(mod.TypeSystem.Single);
            getRightVp.Body.Variables.Add(vOrigRight);
            InsertBeforeEveryRet(
                getRightVp,
                adjustRightVp,
                il => new Instruction[]
                {
                    il.Create(OpCodes.Stloc, vOrigRight),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldloc, vOrigRight)
                }
            );

            TypeDefinition uiAnchorType = RequireType(mod, "UIAnchor");
            MethodDefinition anchorUpdate = RequireMethod(uiAnchorType, "Update", 0);
            ExpandShortBranches(anchorUpdate.Body);

            MethodReference adjustUnclippedPanel = ImportHook(mod, hooksType, "AdjustBattleAnchorUnclippedPanel", 2);
            MethodReference adjustCameraPixelRect = ImportHook(mod, hooksType, "AdjustBattleAnchorCameraPixelRect", 1);

            if (anchorUpdate.Body.Variables.Count <= 4 || anchorUpdate.Body.Variables[4].VariableType.FullName != "System.Single")
            {
                throw new InvalidOperationException("Expected V_4 (float32 halfScale) in UIAnchor::Update");
            }
            VariableDefinition vHalfScale = anchorUpdate.Body.Variables[4];

            ILProcessor ail = anchorUpdate.Body.GetILProcessor();
            var uIns = anchorUpdate.Body.Instructions;
            bool patchedUnclippedBranch = false;
            bool patchedNullContainerBranch = false;

            for (int i = 0; i < uIns.Count; i++)
            {
                MethodReference mr = uIns[i].Operand as MethodReference;
                if (!patchedUnclippedBranch &&
                    uIns[i].OpCode == OpCodes.Call &&
                    mr != null &&
                    mr.Name == "GetSafeScreenWidth" &&
                    mr.DeclaringType != null &&
                    mr.DeclaringType.Name == "WidescreenSafe55")
                {
                    for (int j = i + 1; j < Math.Min(uIns.Count, i + 30); j++)
                    {
                        MethodReference mr2 = uIns[j].Operand as MethodReference;
                        if (uIns[j].OpCode == OpCodes.Call && mr2 != null && mr2.Name == "set_yMax")
                        {
                            Instruction ldThis = ail.Create(OpCodes.Ldarg_0);
                            Instruction ldHalf = ail.Create(OpCodes.Ldloc, vHalfScale);
                            Instruction callHook = ail.Create(OpCodes.Call, adjustUnclippedPanel);
                            ail.InsertAfter(uIns[j], ldThis);
                            ail.InsertAfter(ldThis, ldHalf);
                            ail.InsertAfter(ldHalf, callHook);
                            patchedUnclippedBranch = true;
                            break;
                        }
                    }
                }
                else if (!patchedNullContainerBranch &&
                         uIns[i].OpCode == OpCodes.Call &&
                         mr != null &&
                         mr.Name == "AdjustPixelRect" &&
                         mr.DeclaringType != null &&
                         mr.DeclaringType.Name == "WidescreenSafe55" &&
                         i + 1 < uIns.Count &&
                         uIns[i + 1].OpCode == OpCodes.Stfld)
                {
                    FieldReference fr = uIns[i + 1].Operand as FieldReference;
                    if (fr != null && fr.Name == "mRect")
                    {
                        Instruction ldThis = ail.Create(OpCodes.Ldarg_0);
                        Instruction callHook = ail.Create(OpCodes.Call, adjustCameraPixelRect);
                        ail.InsertAfter(uIns[i + 1], ldThis);
                        ail.InsertAfter(ldThis, callHook);
                        patchedNullContainerBranch = true;
                    }
                }
            }

            if (!patchedUnclippedBranch || !patchedNullContainerBranch)
            {
                throw new InvalidOperationException("Failed to patch UIAnchor::Update right-side branches (unclippedPanel=" + patchedUnclippedBranch + ", nullContainer=" + patchedNullContainerBranch + ")");
            }

            Console.WriteLine("[WemobaPatcher] Applied In-Battle 1.8% Right-Side Exact Limit + Non-Battle 21:9 Fullscreen Adaptation (WidescreenSafe55 + UIStretch + UIAnchor).");
        }

        // ---------------- Core Patch 2b: Top MoneyBar 21:9 Edge Expansion & Gold / Diamond / Stamina Overflow ShrinkContent Guard ----------------

        private static void ApplyTopMoneyBarOverflowFix(ModuleDefinition mod, TypeDefinition hooksType)
        {
            TypeDefinition moneyBar = RequireType(mod, "MoneyBarCtrl");
            MethodReference fixMoneyBar = ImportHook(mod, hooksType, "FixMoneyBarOverflow", 1);

            InsertBeforeEveryRet(RequireMethod(moneyBar, "OnShow", 1), fixMoneyBar, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(moneyBar, "OnEntryUI", 0), fixMoneyBar, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(moneyBar, "OnActivityBtnChange", 0), fixMoneyBar, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(moneyBar, "ShowGoldTxt", 0), fixMoneyBar, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(moneyBar, "ShowDiamondTxt", 0), fixMoneyBar, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(moneyBar, "ShowOtherMoney", 1), fixMoneyBar, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            TypeDefinition energyCtrl = RequireType(mod, "EnergyCtrl");
            MethodReference fixEnergy = ImportHook(mod, hooksType, "FixEnergyCtrlOverflow", 1);
            InsertBeforeEveryRet(RequireMethod(energyCtrl, "ShowEnergy", 0), fixEnergy, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            Console.WriteLine("[WemobaPatcher] Applied Top MoneyBar 21:9 symmetric edge expansion & Gold / Diamond / Stamina ShrinkContent overflow guards.");
        }

        // ---------------- Feature A: Online Room + Lockstep + Symmetric MovePath MeshAdjust + Red-Team HUD ----------------

        private static void ApplyFeatureAHooks(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // H-00: Bootstrap background network poller + 60fps/vSync=0 on CoreEntry::Start & PVPSystemCtrl::OnShow
            MethodReference ensureBootstrap = ImportHook(mod, hooksType, "EnsureBootstrap", 0);
            PrependVoidCall(RequireMethod(RequireType(mod, "MAMI.CoreEntry"), "Start", 0), ensureBootstrap);

            TypeDefinition pvpSys = RequireType(mod, "PVPSystemCtrl");
            PrependVoidCall(RequireMethod(pvpSys, "OnShow", 1), ensureBootstrap);
            MethodReference onPvpSysRefresh = ImportHook(mod, hooksType, "OnPvpSystemRefresh", 1);
            InsertBeforeEveryRet(RequireMethod(pvpSys, "OnShow", 1), onPvpSysRefresh, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(pvpSys, "ShowModeList", 1), onPvpSysRefresh, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            // H-00b: Guarantee ALL offline modes clear any active online room session
            MethodReference ensureOfflineClean = ImportHook(mod, hooksType, "EnsureOfflineModeClean", 0);
            string[] offlinePvpMethods = new string[]
            {
                "PVE1Fuc",
                "PVE3Fuc",
                "PVE5Fuc",
                "BigPVE5Fuc",
                "QualifyingMobaFuc",
                "QualifyingJJCFuc",
                "DLDTeamFuc",
                "UnlimtTeamFuc",
                "CloneTeamFuc"
            };
            foreach (string offlineMethod in offlinePvpMethods)
            {
                PrependVoidCall(RequireMethod(pvpSys, offlineMethod, 1), ensureOfflineClean);
            }
            TypeDefinition qualSys = mod.GetType("QualifyingSystemCtrl");
            if (qualSys != null)
            {
                PrependVoidCall(RequireMethod(qualSys, "SingleMobaFuc", 1), ensureOfflineClean);
            }

            // H-00c: Native「创建房间」&「加入房间」buttons takeover + Stage B「离线自定义」entry buttons
            MethodReference create1v1 = ImportHook(mod, hooksType, "OnClickCreateRoom1v1", 0);
            MethodReference create3v3 = ImportHook(mod, hooksType, "OnClickCreateRoom3v3", 0);
            MethodReference create5v5Small = ImportHook(mod, hooksType, "OnClickCreateRoom5v5Small", 0);
            MethodReference create5v5Big = ImportHook(mod, hooksType, "OnClickCreateRoom5v5Big", 0);
            MethodReference createDld = ImportHook(mod, hooksType, "OnClickCreateRoomDld", 0);
            MethodReference createClone = ImportHook(mod, hooksType, "OnClickCreateRoomClone", 0);
            MethodReference createUnlimt = ImportHook(mod, hooksType, "OnClickCreateRoomUnlimt", 0);
            MethodReference joinRoom = ImportHook(mod, hooksType, "OnClickJoinRoom", 0);

            PrependBoolInterceptVoid(RequireMethod(pvpSys, "Team1Fuc", 1), create1v1);
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "Team3Fuc", 1), create3v3);
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "CreateMobaTeam", 1), create5v5Small);
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "BigCreateMobaTeam", 1), create5v5Big);
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "DLDCreateTeam", 1), createDld);
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "CloneCreateTeam", 1), createClone);
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "UnlimtCreateTeam", 1), createUnlimt);
            foreach (string joinMethod in new string[] { "ReqMobaTeam", "DLDReqTeam", "CloneReqTeam", "UnlimtReqTeam" })
            {
                PrependBoolInterceptVoid(RequireMethod(pvpSys, joinMethod, 1), joinRoom);
            }

            // Stage B Offline Custom Room (Plan B): hijack dead System Match & duplicate team buttons
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "PVP1Fuc", 1), ImportHook(mod, hooksType, "OnClickOfflineCustom1v1", 0));
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "PVP3Fuc", 1), ImportHook(mod, hooksType, "OnClickOfflineCustom3v3", 0));
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "TeamMobaFuc", 1), ImportHook(mod, hooksType, "OnClickOfflineCustom5v5Small", 0));
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "BigTeamMobaFuc", 1), ImportHook(mod, hooksType, "OnClickOfflineCustom5v5Big", 0));
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "DLDPlayerFuc", 1), ImportHook(mod, hooksType, "OnClickOfflineCustomDld", 0));
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "ClonePlayerFuc", 1), ImportHook(mod, hooksType, "OnClickOfflineCustomClone", 0));
            PrependBoolInterceptVoid(RequireMethod(pvpSys, "UnlimtPlayerFuc", 1), ImportHook(mod, hooksType, "OnClickOfflineCustomUnlimt", 0));

            // H-00f: Native in-room Team Chat (FChatMgr::SendChatReq -> 0x19 ROOM_CHAT_REQ when IsOnlineRoom && chn == EChatChn.Team)
            TypeDefinition chatMgrType = RequireType(mod, "FChatMgr");
            PrependBoolInterceptVoid(
                RequireMethod(chatMgrType, "SendChatReq", 4),
                ImportHook(mod, hooksType, "InterceptSendChatReq", 3),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_2)
            );

                        TypeDefinition battleChatChnType = RequireType(mod, "BattleChatChannel");
                        PrependBoolInterceptVoid(
                            RequireMethod(battleChatChnType, "SendChatReq", 4),
                            ImportHook(mod, hooksType, "InterceptBattleSendChatReq", 3),
                            Instruction.Create(OpCodes.Ldarg_0),
                            Instruction.Create(OpCodes.Ldarg_1),
                            Instruction.Create(OpCodes.Ldarg_2)
                        );

                        TypeDefinition fastChatSenderType = RequireType(mod, "Moba.FastChatSender");
                        PrependBoolInterceptVoid(
                            RequireMethod(fastChatSenderType, "SendSignal", 1),
                            ImportHook(mod, hooksType, "InterceptFastChatSendSignal", 1),
                            Instruction.Create(OpCodes.Ldarg_0)
                        );

                        TypeDefinition gamePlayType = RequireType(mod, "GamePlay");
                        InsertBeforeEveryRet(
                            RequireMethod(gamePlayType, "Awake", 0),
                            ImportHook(mod, hooksType, "OnGamePlayAwake", 1),
                            il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                        );

                        TypeDefinition maskItemType = RequireType(mod, "BattleChatMaskItemCtrl");
                        InsertBeforeEveryRet(
                            RequireMethod(maskItemType, "SetMask", 1),
                            ImportHook(mod, hooksType, "OnBattleChatSetMask", 2),
                            il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
                        );

                        TypeDefinition battleChatPanelType = RequireType(mod, "BattleChatPanel");
                        InsertBeforeEveryRet(
                            RequireMethod(battleChatPanelType, "Awake", 0),
                            ImportHook(mod, hooksType, "OnBattleChatPanelAwake", 1),
                            il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                        );
                        InsertBeforeEveryRet(
                            RequireMethod(battleChatPanelType, "OnShow", 1),
                            ImportHook(mod, hooksType, "OnBattleChatPanelShow", 1),
                            il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                        );

                        MethodReference overrideShowFastChat = ImportHook(mod, hooksType, "OverrideShowFastChat", 0);
                        PrependTriStateBoolOverride(
                            mod,
                            RequireMethod(RequireType(mod, "Moba.GamePlay5V5"), "ShowFastChat", 0),
                            overrideShowFastChat
                        );
                        PrependTriStateBoolOverride(
                            mod,
                            RequireMethod(RequireType(mod, "Moba.SkillListCtrl"), "ShowFastChatBtn", 0),
                            overrideShowFastChat
                        );
                        TypeDefinition gamePlayDldType = RequireType(mod, "Moba.GamePlayDLD");
                        PrependTriStateBoolOverride(
                            mod,
                            RequireMethod(gamePlayDldType, "ShowFastChat", 0),
                            overrideShowFastChat
                        );
                        PrependBoolInterceptVoid(
                            RequireMethod(gamePlayDldType, "HideLocalBrawlBottomChat", 0),
                            ImportHook(mod, hooksType, "IsOnlineMatch", 0)
                        );
                        PrependBoolInterceptVoid(
                            RequireMethod(gamePlayDldType, "UIModeChanged", 0),
                            ImportHook(mod, hooksType, "InterceptOnlineDldUIModeChanged", 1),
                            Instruction.Create(OpCodes.Ldarg_0)
                        );
                        {
                            MethodDefinition miniMapUiModeMd = RequireMethod(RequireType(mod, "Moba.MobaMiniMap"), "UIModeSettingChanged", 0);
                            MethodReference isOffline5v5PvcHook = ImportHook(mod, hooksType, "IsOffline5V5PvcForMiniMapLayout", 0);
                            int miniMapPvcReplaced = 0;
                            foreach (Instruction ins in miniMapUiModeMd.Body.Instructions)
                            {
                                if (ins.OpCode == OpCodes.Call)
                                {
                                    MethodReference mr = ins.Operand as MethodReference;
                                    if (mr != null &&
                                        mr.Name == "Is5V5PVCMode" &&
                                        mr.Parameters.Count == 0 &&
                                        mr.DeclaringType != null &&
                                        mr.DeclaringType.FullName == "Moba.BattleUitls")
                                    {
                                        ins.Operand = isOffline5v5PvcHook;
                                        miniMapPvcReplaced++;
                                    }
                                }
                            }
                            if (miniMapPvcReplaced != 1)
                            {
                                throw new InvalidOperationException("Expected 1 BattleUitls::Is5V5PVCMode call in Moba.MobaMiniMap::UIModeSettingChanged, replaced " + miniMapPvcReplaced);
                            }
                        }

                        InsertBeforeEveryRet(
                            RequireMethod(RequireType(mod, "UnitHeadInfo"), "InitFastChatBubble", 0),
                            ImportHook(mod, hooksType, "EnsureOnlineFastChatBubbleInitialized", 1),
                            il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                        );

                        PrependTriStateBoolOverride(
                            mod,
                            RequireMethod(RequireType(mod, "BattleServerLogicCtrl"), "UseMatchName", 1),
                            ImportHook(mod, hooksType, "OverrideUseMatchName", 1),
                            Instruction.Create(OpCodes.Ldarg_0)
                        );
                        InsertBeforeEveryRet(
                            RequireMethod(RequireType(mod, "Moba.PlayerData"), "RefreshNickName", 0),
                            ImportHook(mod, hooksType, "OnPlayerDataRefreshNickName", 1),
                            il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                        );

            // H-00d: Native Join Room / Create Secret NGUI Dialog (PVPRoomTipsCtrl)
            TypeDefinition roomTips = RequireType(mod, "PVPRoomTipsCtrl");
            MethodReference onRoomTipsShow = ImportHook(mod, hooksType, "OnRoomTipsShow", 1);
            MethodReference onRoomTipsHide = ImportHook(mod, hooksType, "OnRoomTipsHide", 0);
            MethodReference onRoomTipsConfirm = ImportHook(mod, hooksType, "OnRoomTipsConfirm", 1);
            InsertBeforeEveryRet(RequireMethod(roomTips, "OnShow", 1), onRoomTipsShow, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            PrependVoidCall(RequireMethod(roomTips, "OnHide", 1), onRoomTipsHide);
            PrependBoolInterceptVoid(RequireMethod(roomTips, "EnterFuc", 1), onRoomTipsConfirm, Instruction.Create(OpCodes.Ldarg_0));

            // H-00e: Native Custom Room Panel (PVPTeamPanelCtrl) & BattleServerLogicCtrl Team Hooks
            TypeDefinition teamPanel = RequireType(mod, "PVPTeamPanelCtrl");
            MethodReference onTeamPanelRefresh = ImportHook(mod, hooksType, "OnTeamPanelRefresh", 1);
            MethodReference onTeamPanelStartMatch = ImportHook(mod, hooksType, "OnTeamPanelStartMatch", 1);
            MethodReference onTeamPanelAuxBtn = ImportHook(mod, hooksType, "OnTeamPanelAuxBtn", 0);

            InsertBeforeEveryRet(RequireMethod(teamPanel, "OnShow", 1), onTeamPanelRefresh, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(teamPanel, "InitPanel", 0), onTeamPanelRefresh, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(teamPanel, "TeamInfoNotify", 1), onTeamPanelRefresh, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(teamPanel, "ReloadIn", 0), onTeamPanelRefresh, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            PrependBoolInterceptVoid(RequireMethod(teamPanel, "SendMATCH", 1), onTeamPanelStartMatch, Instruction.Create(OpCodes.Ldarg_0));
            PrependBoolInterceptVoid(RequireMethod(teamPanel, "InvateMobaTeam", 1), onTeamPanelAuxBtn);
            PrependBoolInterceptVoid(RequireMethod(teamPanel, "ShowMap", 1), onTeamPanelAuxBtn);

            TypeDefinition bslc = RequireType(mod, "BattleServerLogicCtrl");
            PrependTriStateBoolOverride(mod, RequireMethod(bslc, "IsLeader", 0), ImportHook(mod, hooksType, "IsLeaderOverride", 0));
            PrependBoolInterceptVoid(RequireMethod(bslc, "SendTeamQuit", 2), ImportHook(mod, hooksType, "InterceptSendTeamQuit", 0));
            PrependBoolInterceptVoid(
                RequireMethod(bslc, "SendTeamChgPos", 6),
                ImportHook(mod, hooksType, "InterceptSendTeamChgPos", 1),
                Instruction.Create(OpCodes.Ldarg_2)
            );

            // H-01: Native 3D Hero Select (PVPHeroSelectCtrl) & HeroSkinItem::UseSkin
            TypeDefinition heroSel = RequireType(mod, "PVPHeroSelectCtrl");
            InsertBeforeEveryRet(RequireMethod(heroSel, "OnShow", 1), ImportHook(mod, hooksType, "OnHeroSelectShow", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(heroSel, "OnHide", 1), ImportHook(mod, hooksType, "OnHeroSelectHide", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            PrependBoolInterceptVoid(RequireMethod(heroSel, "CheckStart", 1), ImportHook(mod, hooksType, "OnHeroSelectConfirm", 1), Instruction.Create(OpCodes.Ldarg_0));

            TypeDefinition heroSkinItem = RequireType(mod, "HeroSkinItem");
            PrependBoolInterceptVoid(RequireMethod(heroSkinItem, "UseSkin", 1), ImportHook(mod, hooksType, "OnHeroSkinItemUse", 1), Instruction.Create(OpCodes.Ldarg_0));

            // H-01b: Red-Team HUD / Minimap / Teammate Avatar Strip Source Fix (6 entry points)
            ApplyRedTeamBattleTeamTypeFix(mod, hooksType);

            // H-02: Replace all `newobj Moba.LocalBattleDriver::.ctor()` with `call LanHooks::CreateBattleDriver()`
            MethodReference createBattleDriver = ImportHook(mod, hooksType, "CreateBattleDriver", 0);
            int driverReplaced = 0;
            foreach (TypeDefinition td in mod.Types)
            {
                driverReplaced += ReplaceLocalBattleDriverInType(td, createBattleDriver);
            }
            Console.WriteLine("[WemobaPatcher] Replaced LocalBattleDriver::.ctor sites: " + driverReplaced);
            if (driverReplaced < 2)
            {
                throw new InvalidOperationException("Expected at least 2 LocalBattleDriver::.ctor sites, found " + driverReplaced);
            }

            // H-02b: Symmetric Wall-Hugging MoveAdjust::DoMeshAdjust in Moba.BevActionMoving::MovePath(BevNodeInputParam)
            //        Replaces local-only `BattleUitls::isPlayer(actor)` at IL_0025 with deterministic `LanHooks::ShouldApplyMoveMeshAdjust(actor)`
            MethodDefinition movePathMd = RequireMethod(RequireType(mod, "Moba.BevActionMoving"), "MovePath", 1);
            ExpandShortBranches(movePathMd.Body);
            MethodReference shouldMeshAdjust = ImportHook(mod, hooksType, "ShouldApplyMoveMeshAdjust", 1);
            int movePathReplaced = 0;
            foreach (Instruction ins in movePathMd.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Call)
                {
                    MethodReference mr = ins.Operand as MethodReference;
                    if (mr != null &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "Moba.BattleUitls" &&
                        string.Equals(mr.Name, "isPlayer", StringComparison.OrdinalIgnoreCase) &&
                        mr.Parameters.Count == 1)
                    {
                        ins.Operand = shouldMeshAdjust;
                        movePathReplaced++;
                    }
                }
            }
            if (movePathReplaced != 1)
            {
                throw new InvalidOperationException("Expected 1 BattleUitls::isPlayer call in Moba.BevActionMoving::MovePath, replaced " + movePathReplaced);
            }

            MethodDefinition initBcp = RequireMethod(RequireType(mod, "PvpBattleTest"), "InitializeBattleCreationParams", 0);
            MethodReference onPvpTestInitParams = ImportHook(mod, hooksType, "OnPvpBattleTestInitParams", 1);
            InsertBeforeEveryRet(initBcp, onPvpTestInitParams, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            // H-03: Moba.Battle::OnInit() -> seed m_BattleRand & deterministic RNGs before returning
            MethodDefinition battleOnInit = RequireMethod(RequireType(mod, "Moba.Battle"), "OnInit", 0);
            MethodReference onBattleInit = ImportHook(mod, hooksType, "OnBattleInit", 1);
            InsertBeforeEveryRet(battleOnInit, onBattleInit, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            // H-04: Moba.Battle::SendCmd_MoveEnd() -> route through CurrentInputCollection in online mode
            MethodDefinition sendMoveEnd = RequireMethod(RequireType(mod, "Moba.Battle"), "SendCmd_MoveEnd", 0);
            MethodReference onSendMoveEnd = ImportHook(mod, hooksType, "OnSendCmdMoveEnd", 1);
            PrependBoolInterceptVoid(sendMoveEnd, onSendMoveEnd, Instruction.Create(OpCodes.Ldarg_0));

            // H-05: Moba.BattleCreator::IsLocalHero(BattleTeamType type, BattleHero hero, int32 position)
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BattleCreator"), "IsLocalHero", 3),
                ImportHook(mod, hooksType, "IsLocalHeroOverride", 3),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_2),
                Instruction.Create(OpCodes.Ldarg_3)
            );

            // H-06: Symmetric AI opening & respawn AI protection
            MethodDefinition readyOnLeave = RequireMethod(RequireType(mod, "Moba.PvcMobaPhase_Ready"), "OnLeave", 1);
            MethodReference onReadyLeave = ImportHook(mod, hooksType, "OnReadyPhaseLeave", 1);
            PrependBoolInterceptVoid(readyOnLeave, onReadyLeave, Instruction.Create(OpCodes.Ldarg_1));

            // PvcMobaPhase_Running::OnTimeOpenAI(Battle) is intercepted by [P0-Boss-2] InterceptOnlineOnTimeOpenAI in ApplyStageAZeroDesyncRootFixes

            MethodDefinition respawnAI = RequireMethod(RequireType(mod, "Moba.BattleActor"), "RespawnAI", 0);
            MethodReference onActorRespawnAI = ImportHook(mod, hooksType, "OnActorRespawnAI", 1);
            InsertBeforeEveryRet(respawnAI, onActorRespawnAI, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            // H-07: Match Settlement Moba.PvcMobaPhase_Complete::OnEnter(Battle battle)
            MethodDefinition completeOnEnter = RequireMethod(RequireType(mod, "Moba.PvcMobaPhase_Complete"), "OnEnter", 1);
            MethodReference onBattleComplete = ImportHook(mod, hooksType, "OnBattleComplete", 1);
            InsertBeforeEveryRet(completeOnEnter, onBattleComplete, il => new Instruction[] { il.Create(OpCodes.Ldarg_1) });

            // H-07b: Crystal Settlement Re-entrancy & Rapid-Click Crash Guards
            TypeDefinition resultEfx = RequireType(mod, "Moba.BattleResultEfx");
            MethodDefinition showResult = RequireMethod(resultEfx, "ShowBattleResultFrame", 0);
            MethodDefinition updateResult = RequireMethod(resultEfx, "Update", 0);
            Instruction storeShown = updateResult.Body.Instructions[updateResult.Body.Instructions.Count - 2];
            if (storeShown.OpCode != OpCodes.Stfld || storeShown.Operand != RequireField(resultEfx, "m_bResultFrameShow") ||
                storeShown.Previous.OpCode != OpCodes.Ldc_I4_1 || storeShown.Previous.Previous.OpCode != OpCodes.Ldarg_0 ||
                storeShown.Previous.Previous.Previous.Operand != showResult)
                throw new InvalidOperationException("Unexpected BattleResultEfx.Update completion store");
            ILProcessor resultIL = updateResult.Body.GetILProcessor();
            resultIL.Remove(storeShown.Previous);
            resultIL.Remove(storeShown.Previous);
            resultIL.Remove(storeShown);
            InsertBeforeEveryRet(RequireMethod(RequireType(mod, "ResultFrameCtrl"), "OnShow", 1),
                ImportHook(mod, hooksType, "OnResultFrameShown", 0), null);
            PrependBoolInterceptVoid(
                showResult,
                ImportHook(mod, hooksType, "GuardShowBattleResultFrame", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "ResultFrameCtrl"), "ClickContinue", 1),
                ImportHook(mod, hooksType, "GuardResultClickContinue", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // H-08: Disable offline enemy difficulty bonus in online mode
            MethodDefinition applyDiff = RequireMethod(RequireType(mod, "Moba.BattleHero"), "ApplyEnemyDifficultyStats", 0);
            MethodReference isOnlineMatch = ImportHook(mod, hooksType, "IsOnlineMatch", 0);
            PrependBoolInterceptVoid(applyDiff, isOnlineMatch);

            // H-09: Gem consistency VersusStones39::SelectPage(byte playerPage, ActorInfo info) -> route online to per-slot custom Lv5 / AI Lv9
            MethodDefinition selectPage = RequireMethod(RequireType(mod, "VersusStones39"), "SelectPage", 2);
            MethodReference selectOnlineStonePageRef = ImportHook(mod, hooksType, "SelectOnlineStonePage", 2);
            {
                ExpandShortBranches(selectPage.Body);
                ILProcessor il = selectPage.Body.GetILProcessor();
                Instruction origFirst = selectPage.Body.Instructions[0];
                il.InsertBefore(origFirst, il.Create(OpCodes.Call, isOnlineMatch));
                il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(origFirst, il.Create(OpCodes.Call, selectOnlineStonePageRef));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
            }

            // H-10: Prevent bot auto-buy & auto-skill-point on human heroes BEFORE EnableAllActorArmAI(true, 0u) runs!
            MethodDefinition equipRun = RequireMethod(RequireType(mod, "Moba.BattlePvcMobaEquipSystem"), "Run", 0);
            PrependBoolInterceptVoid(
                equipRun,
                ImportHook(mod, hooksType, "InterceptOnlineEquipSystemRun", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            MethodReference filterEquipArmAI = ImportHook(mod, hooksType, "FilterEquipArmAI", 1);
            InsertBeforeEveryRet(equipRun, filterEquipArmAI, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            MethodDefinition aiUseSkillPt = RequireMethod(RequireType(mod, "Moba.BattleSkillPtSystem"), "AIUseSkillPoint", 2);
            MethodReference shouldBlockAISkillPt = ImportHook(mod, hooksType, "ShouldBlockAISkillPoint", 1);
            PrependBoolInterceptVoid(aiUseSkillPt, shouldBlockAISkillPt, Instruction.Create(OpCodes.Ldarg_1));

            // H-11: Side-channel inputs -> Lockstep extended commands (16..21)
            MethodDefinition quickBuy1 = RequireMethodByFirstParam(RequireType(mod, "MAMI.MobaGameHeroInfo"), "SendQuickBuyArm", 1, "System.UInt32");
            MethodReference interceptQuickBuy = ImportHook(mod, hooksType, "InterceptQuickBuyArm", 1);
            PrependBoolInterceptVoid(quickBuy1, interceptQuickBuy, Instruction.Create(OpCodes.Ldarg_1));

                        TypeDefinition shopCtrl = RequireType(mod, "Moba.GameShopingPanelCtrl");
                        PrependVoidCall(
                            RequireMethod(shopCtrl, "DoubleClickShopItem", 1),
                            ImportHook(mod, hooksType, "OnPreDoubleClickShopItem", 2),
                            Instruction.Create(OpCodes.Ldarg_0),
                            Instruction.Create(OpCodes.Ldarg_1)
                        );
                        PrependBoolInterceptVoid(RequireMethod(shopCtrl, "_Buy", 0), ImportHook(mod, hooksType, "InterceptShopBuy", 1), Instruction.Create(OpCodes.Ldarg_0));
                        PrependBoolInterceptVoid(RequireMethod(shopCtrl, "_Sell", 0), ImportHook(mod, hooksType, "InterceptShopSell", 1), Instruction.Create(OpCodes.Ldarg_0));
                        PrependBoolInterceptVoid(RequireMethod(shopCtrl, "_BuyAttr", 0), ImportHook(mod, hooksType, "InterceptShopBuyAttr", 1), Instruction.Create(OpCodes.Ldarg_0));

                        TypeDefinition shopSelHandler = RequireType(mod, "Moba.GameShopingPanelCtrl/ShopingSelectItemHandler");
                        PrependBoolInterceptVoid(
                            RequireMethod(shopSelHandler, "ClearSelArmItem", 0),
                            ImportHook(mod, hooksType, "InterceptClearSelArmItem", 1),
                            Instruction.Create(OpCodes.Ldarg_0)
                        );

            MethodDefinition clickAddLevel = RequireMethod(RequireType(mod, "PlaySkill"), "ClickAddLevel", 1);
            PrependBoolInterceptVoid(clickAddLevel, ImportHook(mod, hooksType, "InterceptSkillUpgrade", 1), Instruction.Create(OpCodes.Ldarg_0));

            MethodDefinition signalReq = RequireMethod(RequireType(mod, "NetSyncMessage"), "BattleSVRBattleSignalReq", 3);
            PrependBoolInterceptVoid(
                signalReq,
                ImportHook(mod, hooksType, "InterceptMiniMapSignal", 3),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_2),
                Instruction.Create(OpCodes.Ldarg_3)
            );

            // H-11b: Online-only UnitHeadInfo::UpdateName & PVCLoadingCtrl::InitPanel (offline GodxBotRoster untouched)
            MethodDefinition unitUpdateName = RequireMethod(RequireType(mod, "UnitHeadInfo"), "UpdateName", 0);
            InsertBeforeEveryRet(
                unitUpdateName,
                ImportHook(mod, hooksType, "OnUnitHeadUpdateName", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            MethodDefinition pvcLoadingInit = RequireMethod(RequireType(mod, "PVCLoadingCtrl"), "InitPanel", 0);
            PatchPvcLoadingNonBigMapReset(pvcLoadingInit);
            InsertBeforeEveryRet(
                pvcLoadingInit,
                ImportHook(mod, hooksType, "OnPvcLoadingInit", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            // H-12: Deterministic Random replacements across Battle / AI / Skill nodes
            MethodReference createDetRandom = ImportHook(mod, hooksType, "CreateDetRandom", 0);
            MethodReference detRangeInt = ImportHook(mod, hooksType, "DetRangeInt", 2);

            string[] randomCtorTypes = new string[]
            {
                "Moba.AIMapPathSystem",
                "Moba.BevActionFollowTarget",
                "Moba.BevActionPveEscape",
                "Moba.BevActionPveMeansFight",
                "Moba.BevActionPveSeekPath",
                "Moba.BevActionSeekTarget",
                "Moba.BevActionSoftBuff",
                "Moba.BattleRandMgr",
                "Moba.Skill.GetAroundPosNode",
                "Moba.Skill.RandomSummonPosNode",
                "Moba.Skill.RandomValidPosNode"
            };

            int randCtorReplaced = 0;
            foreach (string tName in randomCtorTypes)
            {
                TypeDefinition td = RequireType(mod, tName);
                randCtorReplaced += ReplaceParameterlessSystemRandomCtorsInType(td, createDetRandom);
            }
            Console.WriteLine("[WemobaPatcher] Replaced parameterless System.Random::.ctor sites (incl. NestedTypes): " + randCtorReplaced);

            int unityRangeReplaced = 0;
            string[] unityRangeTypes = new string[]
            {
                "Moba.AIMapPathSystem",
                "Moba.Skill.RandomSelect",
                "Moba.Skill.RandomSummonPosNode",
                "Moba.Skill.RandomValidPosNode"
            };
            foreach (string tName in unityRangeTypes)
            {
                TypeDefinition td = ResolveTypeSupportingNested(mod, tName);
                if (td == null) continue;
                unityRangeReplaced += ReplaceUnityRandomRangeIntInType(td, detRangeInt);
            }
            Console.WriteLine("[WemobaPatcher] Replaced battle UnityEngine.Random::Range(int,int) sites (incl. NestedTypes): " + unityRangeReplaced);
        }

        private static int ReplaceParameterlessSystemRandomCtorsInType(TypeDefinition td, MethodReference createDetRandom)
        {
            int count = 0;
            foreach (MethodDefinition md in td.Methods)
            {
                if (!md.HasBody) continue;
                bool expanded = false;
                foreach (Instruction ins in md.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Newobj)
                    {
                        MethodReference mr = ins.Operand as MethodReference;
                        if (mr != null && mr.DeclaringType.FullName == "System.Random" && mr.Name == ".ctor" && mr.Parameters.Count == 0)
                        {
                            if (!expanded)
                            {
                                ExpandShortBranches(md.Body);
                                expanded = true;
                            }
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = createDetRandom;
                            count++;
                        }
                    }
                }
            }
            if (td.HasNestedTypes)
            {
                foreach (TypeDefinition nested in td.NestedTypes)
                {
                    count += ReplaceParameterlessSystemRandomCtorsInType(nested, createDetRandom);
                }
            }
            return count;
        }

        private static int ReplaceUnityRandomRangeIntInType(TypeDefinition td, MethodReference detRangeInt)
        {
            int count = 0;
            foreach (MethodDefinition md in td.Methods)
            {
                if (!md.HasBody) continue;
                bool expanded = false;
                foreach (Instruction ins in md.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ins.Operand as MethodReference;
                        if (mr != null &&
                            mr.DeclaringType.FullName == "UnityEngine.Random" &&
                            mr.Name == "Range" &&
                            mr.Parameters.Count == 2 &&
                            mr.Parameters[0].ParameterType.FullName == "System.Int32" &&
                            mr.Parameters[1].ParameterType.FullName == "System.Int32")
                        {
                            if (!expanded)
                            {
                                ExpandShortBranches(md.Body);
                                expanded = true;
                            }
                            ins.Operand = detRangeInt;
                            count++;
                        }
                    }
                }
            }
            if (td.HasNestedTypes)
            {
                foreach (TypeDefinition nested in td.NestedTypes)
                {
                    count += ReplaceUnityRandomRangeIntInType(nested, detRangeInt);
                }
            }
            return count;
        }

        // ---------------- Items 2 & 3: Defense Tower AI Safeguard + Mute Tower-Attack Spam Tips ----------------

                private static void SetReturnVoid(MethodDefinition md)
                {
                    md.Body.Variables.Clear();
                    md.Body.ExceptionHandlers.Clear();
                    md.Body.InitLocals = false;
                    md.Body.Instructions.Clear();
                    md.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
                }

                private static void ApplyTowerAiGuardAndTowerTipFilter(ModuleDefinition mod, TypeDefinition hooksType)
                {
                    // 1. BattleTower::Init(7) & BattleTower::InitOnStart(0) -> LanHooks::EnsureTowerAiReady(BattleTower)
                    TypeDefinition towerType = RequireType(mod, "Moba.BattleTower");
                    MethodReference ensureTowerAi = ImportHook(mod, hooksType, "EnsureTowerAiReady", 1);
                    InsertBeforeEveryRet(RequireMethod(towerType, "Init", 7), ensureTowerAi, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                    InsertBeforeEveryRet(RequireMethod(towerType, "InitOnStart", 0), ensureTowerAi, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

                    // 2. Mute ALL 4 building-hit bubbleTips & voice spam blocks in MobaMiniMap::HitActorDamage:
                    //    - duanyu16 ("我方防御塔正在被攻击") & duanyu17 ("正在攻击敌方防御塔")
                    //    - duanyu20 ("我方基地正在被攻击")   & duanyu21 ("正在攻击敌方基地")
                    //    Preserves _AddSignalPoint minimap defense ping, OnActorDead tower-destroyed (duanyu18/19), and DragonEnterBattle (duanyu15)!
                    MethodDefinition hitDmgMd = RequireMethod(RequireType(mod, "Moba.MobaMiniMap"), "HitActorDamage", 1);
                    ExpandShortBranches(hitDmgMd.Body);
                    var hIns = hitDmgMd.Body.Instructions;
                    int mutedBuildingBlocks = 0;
                    for (int i = 5; i + 2 < hIns.Count; i++)
                    {
                        if (hIns[i].OpCode == OpCodes.Ldstr)
                        {
                            string s = hIns[i].Operand as string;
                            if (s == "AudioEvent/Voice/Notice/duanyu16" ||
                                s == "AudioEvent/Voice/Notice/duanyu17" ||
                                s == "AudioEvent/Voice/Notice/duanyu20" ||
                                s == "AudioEvent/Voice/Notice/duanyu21")
                            {
                                MethodReference tipCall = hIns[i - 2].Operand as MethodReference;
                                MethodReference sndCall = hIns[i + 2].Operand as MethodReference;
                                if (tipCall == null || tipCall.Name != "bubbleTips" || sndCall == null || sndCall.Name != "OneSoundPlay")
                                {
                                    throw new InvalidOperationException("Unexpected IL pattern around " + s + " in MobaMiniMap::HitActorDamage");
                                }
                                AssertNoExternalBranchTargetsRange(hitDmgMd, i - 5, i + 2);
                                for (int k = i - 5; k <= i + 2; k++)
                                {
                                    hIns[k].OpCode = OpCodes.Nop;
                                    hIns[k].Operand = null;
                                }
                                mutedBuildingBlocks++;
                            }
                        }
                    }
                    if (mutedBuildingBlocks != 4)
                    {
                        throw new InvalidOperationException("Expected 4 tower/base-attack notice blocks (duanyu16/17/20/21) in MobaMiniMap::HitActorDamage, muted " + mutedBuildingBlocks);
                    }

                    // 3. Intercept BattleTips::bubbleTips / bubbleColorText / bubbleItem / ShowScrollText for tower/crystal/novice prompts
                    //    (strictly preserves all tower-destroyed, dragon, kill/multi-kill & open-source notices!)
                    TypeDefinition tipsType = RequireType(mod, "Moba.BattleTips");
                    MethodReference blockTowerTip = ImportHook(mod, hooksType, "ShouldBlockTowerTipText", 1);
                    PrependBoolInterceptVoid(RequireMethod(tipsType, "bubbleTips", 3), blockTowerTip, Instruction.Create(OpCodes.Ldarg_0));
                    PrependBoolInterceptVoid(RequireMethod(tipsType, "bubbleColorText", 3), blockTowerTip, Instruction.Create(OpCodes.Ldarg_0));
                    PrependBoolInterceptVoid(RequireMethod(tipsType, "bubbleItem", 2), blockTowerTip, Instruction.Create(OpCodes.Ldarg_0));
                    PrependBoolInterceptVoid(RequireMethod(tipsType, "ShowScrollText", 4), blockTowerTip, Instruction.Create(OpCodes.Ldarg_0));

                    // 4. Root-seal in-battle BattleGuideMgr auto-launch (FirstPvPGuide=14, PvPGuide=7, VoiceTips=9, SelectEnemyTips=10, PVE=1..6)
                    //    and eliminate MainPlayerPause + dialog/voice popups across BattleGuideMgr / BattleGuideUI / BattleDialogCtrl.
                    TypeDefinition bgMgrType = RequireType(mod, "BattleGuideMgr");
                    SetReturnVoid(RequireMethod(bgMgrType, "PreChangeScene", 1));
                    SetReturnVoid(RequireMethod(bgMgrType, "CheckGuideByMainLandID", 1));
                    SetReturnVoid(RequireMethod(bgMgrType, "PlayGuideById", 1));
                    SetReturnVoid(RequireMethod(bgMgrType, "UIInteractive", 1));
                    SetReturnVoid(RequireMethod(bgMgrType, "ShowDialog", 1));
                    SetReturnVoid(RequireMethod(bgMgrType, "ShowImageDialog", 1));
                    SetReturnVoid(RequireMethod(bgMgrType, "ShowDialog", 3));
                    SetReturnVoid(RequireMethod(bgMgrType, "ShowBuityful", 1));
                    SetReturnConstInt(RequireMethod(bgMgrType, "IsGuide", 0), 0);

                    TypeDefinition guideUiType = RequireType(mod, "BattleGuideUI");
                    SetReturnVoid(RequireMethod(guideUiType, "ShowDialog", 9));
                    SetReturnVoid(RequireMethod(guideUiType, "ShowDialog", 1));
                    SetReturnVoid(RequireMethod(guideUiType, "ShowBuityful", 0));

                    TypeDefinition dialogCtrlType = RequireType(mod, "BattleDialogCtrl");
                    SetReturnVoid(RequireMethod(dialogCtrlType, "ShowDialog", 1));
                    SetReturnVoid(RequireMethod(dialogCtrlType, "ShowDialog", 7));
                    SetReturnVoid(RequireMethod(dialogCtrlType, "ShowImageDialog", 5));
                    SetReturnVoid(RequireMethod(dialogCtrlType, "ShowPrefabDialog", 2));
                    SetReturnVoid(RequireMethod(dialogCtrlType, "ShowSubtitle", 4));
                    SetReturnVoid(RequireMethod(dialogCtrlType, "ShowTopSubtitle", 2));
                    SetReturnVoid(RequireMethod(dialogCtrlType, "ShowBuityful", 0));

                    // 5. Belt-and-suspenders seal on Top-Right QuickBuyItem Blue Halo + White Glowing Hand (MaskPanelCtrl._taptipsR / _tapCyclo)
                    //    and all in-battle weak-guide operation handlers (QuickShopCtrl / QuickBuyItem / GameShopingPanelCtrl 100% untouched!).
                    TypeDefinition listenPvpOpType = RequireType(mod, "ListenPVPOperationEx");
                    SetReturnVoid(RequireMethod(listenPvpOpType, "Handle", 1));
                    SetReturnVoid(RequireMethod(listenPvpOpType, "LogicUpdate", 1));
                    SetReturnConstInt(RequireMethod(listenPvpOpType, "CheckBuyItem", 0), 0);
                    SetReturnConstInt(RequireMethod(listenPvpOpType, "CheckAddPoint", 0), 0);
                    SetReturnVoid(RequireMethod(listenPvpOpType, "ShowGoHomeTip", 0));
                    SetReturnVoid(RequireMethod(listenPvpOpType, "OpenTip", 3));

                    TypeDefinition equipHandlerType = RequireType(mod, "EquipmentHandler");
                    SetReturnVoid(RequireMethod(equipHandlerType, "Handle", 1));
                    SetReturnVoid(RequireMethod(equipHandlerType, "SetPosition", 0));
                    SetReturnVoid(RequireMethod(equipHandlerType, "LogicUpdate", 1));

                    SetReturnVoid(RequireMethod(RequireType(mod, "ListenBuyEquipment"), "Handle", 1));
                    SetReturnVoid(RequireMethod(RequireType(mod, "TipsGuideHandler"), "Handle", 1));
                    SetReturnVoid(RequireMethod(RequireType(mod, "HandsGuideIntroduce"), "Update", 0));

                    TypeDefinition maskCtrlType = RequireType(mod, "MaskPanelCtrl");
                    SetReturnVoid(RequireMethod(maskCtrlType, "ShowTapCyclo", 2));
                    SetReturnVoid(RequireMethod(maskCtrlType, "ShowMaskPanel", 3));
                    SetReturnVoid(RequireMethod(maskCtrlType, "ShowTakePos", 1));
                    SetReturnVoid(RequireMethod(maskCtrlType, "ShowOpTitleLB", 2));
                    SetReturnVoid(RequireMethod(maskCtrlType, "ShowOpTitleRB", 1));
                    SetReturnVoid(RequireMethod(maskCtrlType, "TapTweenMoveTo", 2));
                    SetReturnVoid(RequireMethod(maskCtrlType, "TapTweenMoveToAndTap", 2));
                    int maskedOpTitleOverloads = 0;
                    foreach (MethodDefinition md in maskCtrlType.Methods)
                    {
                        if (md.Name == "ShowOpTitle" && md.Parameters.Count == 2)
                        {
                            SetReturnVoid(md);
                            maskedOpTitleOverloads++;
                        }
                    }
                    if (maskedOpTitleOverloads != 2)
                    {
                        throw new InvalidOperationException("Expected 2 MaskPanelCtrl::ShowOpTitle/2 overloads, patched " + maskedOpTitleOverloads);
                    }

                    // 6. Out-of-battle & global novice guide root seal (SysGuiderMgr + XiaoShiMeiPrompt* + BagPStoneCtrl + BattleChatSwitcher + UIManager firewall)
                    TypeDefinition sysGuiderType = RequireType(mod, "SysGuiderMgr");
                    FieldDefinition newGuiderFd = RequireField(sysGuiderType, "newGuider");
                    {
                        MethodDefinition sgCctor = RequireMethod(sysGuiderType, ".cctor", 0);
                        sgCctor.Body.Variables.Clear();
                        sgCctor.Body.ExceptionHandlers.Clear();
                        sgCctor.Body.InitLocals = false;
                        sgCctor.Body.Instructions.Clear();
                        ILProcessor cil = sgCctor.Body.GetILProcessor();
                        cil.Append(cil.Create(OpCodes.Ldc_I4_0));
                        cil.Append(cil.Create(OpCodes.Stsfld, newGuiderFd));
                        cil.Append(cil.Create(OpCodes.Ret));

                        MethodDefinition updateSgMd = RequireMethod(sysGuiderType, "UpdateSysGuiderData", 0);
                        ExpandShortBranches(updateSgMd.Body);
                        ILProcessor uil = updateSgMd.Body.GetILProcessor();
                        Instruction lastIns = updateSgMd.Body.Instructions[updateSgMd.Body.Instructions.Count - 1];
                        if (lastIns.OpCode != OpCodes.Ret)
                        {
                            throw new InvalidOperationException("Expected trailing ret in SysGuiderMgr::UpdateSysGuiderData");
                        }
                        Instruction setFalse = uil.Create(OpCodes.Ldc_I4_0);
                        Instruction storeNewGuider = uil.Create(OpCodes.Stsfld, newGuiderFd);
                        Instruction finalRet = uil.Create(OpCodes.Ret);
                        lastIns.OpCode = setFalse.OpCode;
                        lastIns.Operand = setFalse.Operand;
                        uil.InsertAfter(lastIns, storeNewGuider);
                        uil.InsertAfter(storeNewGuider, finalRet);
                    }
                    SetReturnConstInt(RequireMethod(sysGuiderType, "get_IsGuideDisabled", 0), 1);
                    SetReturnConstInt(RequireMethod(sysGuiderType, "get_IsBlocking", 0), 0);
                    SetReturnVoid(RequireMethod(sysGuiderType, "ShowBlocker", 0));
                    SetReturnConstInt(RequireMethod(sysGuiderType, "IsSysGuiderFinish", 1), 1);
                    SetReturnConstInt(RequireMethod(sysGuiderType, "GetBattleGuideDateByIndex", 1), 1);
                    SetReturnConstInt(RequireMethod(sysGuiderType, "GetSysguiderDataByIndex", 1), 1);
                    SetReturnVoid(RequireMethod(sysGuiderType, "SetBattleGuideDataByIndex", 2));
                    SetReturnVoid(RequireMethod(sysGuiderType, "SetSysguiderDataByIndex", 2));
                    SetReturnVoid(RequireMethod(sysGuiderType, "SendBattleGuiderStep", 0));
                    SetReturnVoid(RequireMethod(sysGuiderType, "RecordGuiderStep", 3));
                    // Keep SignCache::IsActivePanelStop() == true so EntryUI::OnClickEntry (PVP/Rank/Fun/Hero/Shop) is never deadlocked at popIndex=0!
                    {
                        MethodDefinition sgEntryMd = RequireMethod(sysGuiderType, "Entry", 1);
                        MethodDefinition disablePopMd = RequireMethod(RequireType(mod, "SignCache"), "DiablePopActivePanel", 0);
                        sgEntryMd.Body.Variables.Clear();
                        sgEntryMd.Body.ExceptionHandlers.Clear();
                        sgEntryMd.Body.InitLocals = false;
                        sgEntryMd.Body.Instructions.Clear();
                        ILProcessor eil = sgEntryMd.Body.GetILProcessor();
                        eil.Append(eil.Create(OpCodes.Call, disablePopMd));
                        eil.Append(eil.Create(OpCodes.Ret));
                    }
                    SetReturnVoid(RequireMethod(sysGuiderType, "NewSysGuiderHandle", 1));
                    SetReturnVoid(RequireMethod(sysGuiderType, "BeginSysGuider", 2));
                    SetReturnConstInt(RequireMethod(sysGuiderType, "PVPNewGuider", 0), 0);
                    SetReturnConstInt(RequireMethod(sysGuiderType, "PVPMobaGuider", 0), 0);
                    SetReturnVoid(RequireMethod(sysGuiderType, "OnPVPGuideDialogClosed", 0));
                    SetReturnVoid(RequireMethod(RequireType(mod, "SysGuiderMgr/GuiderUILoad"), "Load", 2));

                    // XiaoShiMeiPromptTaskManager::Update runs even when IsGuideDisabled == true -> seal Update & callbacks directly
                    SetReturnVoid(RequireMethod(RequireType(mod, "XiaoShiMeiPromptTaskManager"), "Update", 1));
                    TypeDefinition xsmTaskCtrlType = RequireType(mod, "XiaoShiMeiPromptTaskCtrl");
                    SetReturnVoid(RequireMethod(xsmTaskCtrlType, "Update", 0));
                    SetReturnVoid(RequireMethod(xsmTaskCtrlType, "TaskNodeStartCallback", 1));
                    SetReturnVoid(RequireMethod(xsmTaskCtrlType, "PlaySound", 2));
                    SetReturnVoid(RequireMethod(RequireType(mod, "XiaoShiMeiDialogGuide"), "PlayVoice", 0));

                    // BagPStoneCtrl::StartPStoneSchemeGuide coroutine weak-guide finger seal
                    TypeDefinition bagStoneType = RequireType(mod, "BagPStoneCtrl");
                    int disabledStoneGuideCoroutines = 0;
                    foreach (TypeDefinition nt in bagStoneType.NestedTypes)
                    {
                        if (nt.Name.StartsWith("<StartPStoneSchemeGuide>"))
                        {
                            SetReturnConstInt(RequireMethod(nt, "MoveNext", 0), 0);
                            disabledStoneGuideCoroutines++;
                        }
                    }
                    if (disabledStoneGuideCoroutines < 1)
                    {
                        throw new InvalidOperationException("Expected <StartPStoneSchemeGuide> coroutine nested type not found in BagPStoneCtrl");
                    }

                    // BattleChatSwitcher::Awake frame-0 "SysBattleChatGuide" popup strip (preserves OpenInputUI -> "BattleChat"!)
                    MethodDefinition chatAwakeMd = RequireMethod(RequireType(mod, "BattleChatSwitcher"), "Awake", 0);
                    ExpandShortBranches(chatAwakeMd.Body);
                    {
                        var cIns = chatAwakeMd.Body.Instructions;
                        bool strippedChatGuide = false;
                        for (int i = 1; i + 7 < cIns.Count; i++)
                        {
                            if (cIns[i].OpCode == OpCodes.Ldstr && (cIns[i].Operand as string) == "SysBattleChatGuide")
                            {
                                MethodReference enCall = cIns[i + 4].Operand as MethodReference;
                                FieldReference flagFd = cIns[i + 7].Operand as FieldReference;
                                if (enCall == null || enCall.Name != "EnableInterface" || flagFd == null || flagFd.Name != "guideUIPopup")
                                {
                                    throw new InvalidOperationException("Unexpected IL pattern around SysBattleChatGuide in BattleChatSwitcher::Awake");
                                }
                                AssertNoExternalBranchTargetsRange(chatAwakeMd, i - 1, i + 7);
                                for (int k = i - 1; k <= i + 7; k++)
                                {
                                    cIns[k].OpCode = OpCodes.Nop;
                                    cIns[k].Operand = null;
                                }
                                strippedChatGuide = true;
                                break;
                            }
                        }
                        if (!strippedChatGuide)
                        {
                            throw new InvalidOperationException("Expected SysBattleChatGuide block not found in BattleChatSwitcher::Awake");
                        }
                    }

                    // Global UIManager::EnableInterface firewall for all 39 novice guide panels (MessageBox / ResultFrame / BattleChat / ChatPanel untouched!)
                    PrependBoolInterceptVoid(
                        RequireMethod(RequireType(mod, "MAMI.UIManager"), "EnableInterface", 4),
                        ImportHook(mod, hooksType, "ShouldBlockNoviceGuideInterface", 1),
                        Instruction.Create(OpCodes.Ldarg_1)
                    );

                    Console.WriteLine("[WemobaPatcher] Applied BattleTower AI safeguard & full-chain novice guide / crystal-attack / equip-hand elimination (duanyu16/17/20/21 + BattleGuideMgr + MaskPanelCtrl + SysGuiderMgr + XiaoShiMei + UIManager firewall).");
                }

        // ---------------- Item 4: Left Teammate Avatar Tap-to-Switch & Hold-to-Peek Camera ----------------

        private static void ApplyTeammateAvatarCameraSwitchHooks(ModuleDefinition mod, TypeDefinition hooksType)
        {
            TypeDefinition allyType = RequireType(mod, "AllyHeroInfo");
            PrependBoolInterceptVoid(
                RequireMethod(allyType, "OnPress", 1),
                ImportHook(mod, hooksType, "InterceptAllyHeroOnPress", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            TypeDefinition joyType = RequireType(mod, "Moba.EasyJoyStickHandle");
            MethodReference snapSelfOnMove = ImportHook(mod, hooksType, "SnapCameraToSelfOnLocalMove", 0);
            PrependVoidCall(RequireMethod(joyType, "OnJoystickMoveStart", 1), snapSelfOnMove);
            PrependVoidCall(RequireMethod(joyType, "HandleMovingCmd", 1), snapSelfOnMove);
            PrependBoolInterceptVoid(
                RequireMethod(joyType, "OnJoystickMoveEnd", 1),
                ImportHook(mod, hooksType, "ShouldIgnoreJoystickMoveEnd", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            TypeDefinition camType = RequireType(mod, "BattleCamera");
            PrependVoidCall(
                RequireMethod(camType, "LateUpdate", 0),
                ImportHook(mod, hooksType, "OnBattleCameraPreLateUpdate", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // G1: Make BattleCamera.UpdateBufferedPos camera smoothing frame-rate-independent (60 / 90 / 120 FPS)
            {
                MethodDefinition updBufMd = RequireMethod(camType, "UpdateBufferedPos", 1);
                MethodReference smoothHook = ImportHook(mod, hooksType, "ComputeCameraSmoothLerpFactor", 1);
                ExpandShortBranches(updBufMd.Body);
                ILProcessor ilCam = updBufMd.Body.GetILProcessor();
                var camIns = updBufMd.Body.Instructions;
                int patchedSmooth = 0;
                for (int i = 0; i < camIns.Count; i++)
                {
                    Instruction ins = camIns[i];
                    if (ins.OpCode == OpCodes.Ldfld && ins.Operand is FieldReference)
                    {
                        FieldReference fr = (FieldReference)ins.Operand;
                        if (fr.Name == "CameraSmoothPercent")
                        {
                            Instruction callSmooth = ilCam.Create(OpCodes.Call, smoothHook);
                            ilCam.InsertAfter(ins, callSmooth);
                            patchedSmooth++;
                            i++;
                        }
                    }
                }
                if (patchedSmooth == 0)
                {
                    throw new InvalidOperationException("[WemobaPatcher] G1 failed: CameraSmoothPercent ldfld not found in BattleCamera::UpdateBufferedPos");
                }
                Console.WriteLine("[WemobaPatcher] G1: Patched BattleCamera::UpdateBufferedPos CameraSmoothPercent (" + patchedSmooth + " site(s)) for 90/120fps smoothing.");
            }

            Console.WriteLine("[WemobaPatcher] Applied Left Teammate Avatar tap-to-switch & hold-to-peek camera hooks (AllyHeroInfo + BattleCamera + EasyJoyStickHandle).");
        }

        private static void ApplyRedTeamBattleTeamTypeFix(ModuleDefinition mod, TypeDefinition hooksType)
        {
            MethodReference resolveTeamType = ImportHook(mod, hooksType, "ResolveLocalBattleTeamType", 1);

            string[][] targets = new string[][]
            {
                new string[] { "Moba.ArenaBattleCreator", "BeginCreateBattle", "1" },
                new string[] { "ArenaBattleEnter", "OnBattlePreCreated", "1" },
                new string[] { "LocalBattleTest", "OnBattlePreCreated", "1" },
                new string[] { "GuideBattleEnter", "OnBattlePreCreated", "1" },
                new string[] { "ObBattleEnter", "OnBattlePreCreated", "1" },
                new string[] { "ReplayBattleEnter", "OnBattlePreCreated", "1" }
            };

            int patchedCount = 0;
            foreach (string[] t in targets)
            {
                MethodDefinition md = RequireMethod(RequireType(mod, t[0]), t[1], int.Parse(t[2]));
                ExpandShortBranches(md.Body);
                ILProcessor il = md.Body.GetILProcessor();
                var insList = md.Body.Instructions;
                bool foundInMethod = false;
                for (int i = 1; i < insList.Count; i++)
                {
                    FieldReference fr = insList[i].Operand as FieldReference;
                    if (insList[i].OpCode == OpCodes.Stfld &&
                        fr != null &&
                        fr.Name == "battleTeamType" &&
                        fr.DeclaringType.FullName == "MAMI.GameContext" &&
                        insList[i - 1].OpCode == OpCodes.Ldc_I4_1)
                    {
                        il.InsertBefore(insList[i], il.Create(OpCodes.Call, resolveTeamType));
                        patchedCount++;
                        foundInMethod = true;
                        break;
                    }
                }
                if (!foundInMethod)
                {
                    throw new InvalidOperationException("Expected `ldc.i4.1; stfld GameContext::battleTeamType` not found in " + md.FullName);
                }
            }
            Console.WriteLine("[WemobaPatcher] Applied Red-Team HUD source fix across " + patchedCount + " battle entry points.");
        }

        private static void PatchPvcLoadingNonBigMapReset(MethodDefinition pvcLoadingInit)
        {
            ExpandShortBranches(pvcLoadingInit.Body);
            var ins = pvcLoadingInit.Body.Instructions;
            bool patched = false;
            for (int i = 0; i + 2 < ins.Count; i++)
            {
                FieldReference fr = ins[i].Operand as FieldReference;
                if (ins[i].OpCode == OpCodes.Ldsfld &&
                    fr != null &&
                    fr.Name == "iMapID" &&
                    fr.DeclaringType != null &&
                    fr.DeclaringType.Name == "BattleServerLogicCtrl" &&
                    ins[i + 1].OpCode == OpCodes.Ldc_I4 &&
                    (ins[i + 1].Operand is int) &&
                    ((int)ins[i + 1].Operand) == 1901 &&
                    ins[i + 2].OpCode == OpCodes.Bne_Un)
                {
                    // Mutate in place to Nop so `if (iMapID == 1902)` bne.un target at ins[i] stays valid
                    // and every non-1902 5v5 map (1901 / 1908 / 1913 / 1914) resets myzz=true, bigmap=false on cached panel.
                    ins[i].OpCode = OpCodes.Nop;
                    ins[i].Operand = null;
                    ins[i + 1].OpCode = OpCodes.Nop;
                    ins[i + 1].Operand = null;
                    ins[i + 2].OpCode = OpCodes.Nop;
                    ins[i + 2].Operand = null;
                    patched = true;
                    break;
                }
            }
            if (!patched)
            {
                throw new InvalidOperationException("Expected `else if (BattleServerLogicCtrl.iMapID == 1901)` pattern not found in PVCLoadingCtrl::InitPanel");
            }
        }

        private static int ReplaceLocalBattleDriverInType(TypeDefinition td, MethodReference createBattleDriver)
        {
            int count = 0;
            foreach (MethodDefinition md in td.Methods)
            {
                if (md.HasBody)
                {
                    bool expanded = false;
                    foreach (Instruction ins in md.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Newobj)
                        {
                            MethodReference mr = ins.Operand as MethodReference;
                            if (mr != null && mr.DeclaringType.FullName == "Moba.LocalBattleDriver" && mr.Name == ".ctor" && mr.Parameters.Count == 0)
                            {
                                if (!expanded)
                                {
                                    ExpandShortBranches(md.Body);
                                    expanded = true;
                                }
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = createBattleDriver;
                                count++;
                            }
                        }
                    }
                }
            }
            foreach (TypeDefinition nested in td.NestedTypes)
            {
                count += ReplaceLocalBattleDriverInType(nested, createBattleDriver);
            }
            return count;
        }

        // ---------------- Feature B (v10): 4-Tier Zero-Desync Graphics Quality, Independent 30/60fps & HalveFram=false ----------------

        private static void ApplyFeatureBGraphicsAnd60Fps(ModuleDefinition mod, TypeDefinition hooksType)
        {
            TypeDefinition sysSettings = RequireType(mod, "SystemSetingsData");
            MethodReference getPictureToggle = ImportHook(mod, hooksType, "GetPictureToggle", 0);
            MethodReference setPictureToggle = ImportHook(mod, hooksType, "SetPictureToggle", 1);
            MethodReference getDefaultLodLevel = ImportHook(mod, hooksType, "GetDefaultLodLevel", 0);
            MethodReference applyGraphicsQuality = ImportHook(mod, hooksType, "ApplyGraphicsQuality", 0);
            MethodReference getFrameRateSetting = ImportHook(mod, hooksType, "GetFrameRateSetting", 0);
            MethodReference setFrameRateSetting = ImportHook(mod, hooksType, "SetFrameRateSetting", 1);
            MethodReference applyFpsAndVsync = ImportHook(mod, hooksType, "ApplyFrameRateAndVSync", 0);
            MethodReference resolveBattleSceneName = ImportHook(mod, hooksType, "ResolveVisualBattleSceneName", 1);
            MethodReference onDeleteHdBlocked = ImportHook(mod, hooksType, "OnDeleteHDPackageBlocked", 0);

            ReplaceBodyWithStaticCall0(RequireMethod(sysSettings, "get_PictureToggle", 0), getPictureToggle);
            ReplaceInstanceSetterWithStaticCall1(RequireMethod(sysSettings, "set_PictureToggle", 1), setPictureToggle);
            ReplaceBodyWithStaticCall0(RequireMethod(sysSettings, "ApplyPictureToggle", 0), applyGraphicsQuality);

            TypeDefinition lodMgr = RequireType(mod, "MAMI.LODManager");
            ReplaceBodyWithStaticCall0(RequireMethod(lodMgr, "GetLodLevel", 0), getDefaultLodLevel);
            ReplaceBodyWithStaticCall0(RequireMethod(lodMgr, "UseHighEff", 0), applyGraphicsQuality);
            ReplaceBodyWithStaticCall0(RequireMethod(lodMgr, "UseMiddleEff", 0), applyGraphicsQuality);
            ReplaceBodyWithStaticCall0(RequireMethod(lodMgr, "UseLowEff", 0), applyGraphicsQuality);
            ReplaceBodyWithStaticCall0(RequireMethod(lodMgr, "AutoLOD", 0), applyGraphicsQuality);

            ReplaceBodyWithStaticCall0(RequireMethod(sysSettings, "get_FrameRate", 0), getFrameRateSetting);
            ReplaceInstanceSetterWithStaticCall1(RequireMethod(sysSettings, "set_FrameRate", 1), setFrameRateSetting);

            // Disable frame halving in ALL modes (offline 5v5/3v3/1v1/Ranked/Arena + online) -> permanent 15Hz lockstep integrity!
            MethodDefinition getHalveFram = RequireMethod(RequireType(mod, "MAMI.GameContext"), "get_HalveFram", 0);
            getHalveFram.Body.Variables.Clear();
            getHalveFram.Body.ExceptionHandlers.Clear();
            getHalveFram.Body.InitLocals = false;
            getHalveFram.Body.Instructions.Clear();
            {
                ILProcessor hil = getHalveFram.Body.GetILProcessor();
                hil.Append(hil.Create(OpCodes.Ldc_I4_0));
                hil.Append(hil.Create(OpCodes.Ret));
            }

            ReplaceBodyWithStaticCall0(RequireMethod(RequireType(mod, "MAMI.RefreshRateCtrl"), "ApplySetting", 0), applyFpsAndVsync);

            // Seal original bug: switching to Low quality (PictureToggle == 2) used to physically delete 54MB HDScenes bundle.
            ReplaceBodyWithStaticCall0(RequireMethod(RequireType(mod, "HDSceneController"), "DeleteHDPackage", 0), onDeleteHdBlocked);

            // Select only the visual scene here.
            MethodDefinition highSceneMd = RequireMethod(RequireType(mod, "GodxVisuals"), "HighScene", 1);
            highSceneMd.Body.Variables.Clear();
            highSceneMd.Body.ExceptionHandlers.Clear();
            highSceneMd.Body.InitLocals = false;
            highSceneMd.Body.Instructions.Clear();
            {
                ILProcessor hsil = highSceneMd.Body.GetILProcessor();
                hsil.Append(hsil.Create(OpCodes.Ldarg_0));
                hsil.Append(hsil.Create(OpCodes.Call, resolveBattleSceneName));
                hsil.Append(hsil.Create(OpCodes.Ret));
            }

            // Keep RenderManager.Start (global split alpha) and the stock fog outside themed battles.
            TypeDefinition theme = RequireType(hooksType.Module, "WemobaLan.WemobaBattleMapTheme");
            PrependBoolInterceptVoid(RequireMethod(RequireType(mod, "RenderManager"), "Update", 0),
                ImportHook(mod, theme, "OverridesSceneFog", 0));

            // Route LevelDataBase::GetMapFileName(int) return value through ResolveLogicMapFileName so stageName stays identical across all 4 tiers.
            MethodDefinition getMapFileMd = RequireMethod(RequireType(mod, "LevelDataBase"), "GetMapFileName", 1);
            ExpandShortBranches(getMapFileMd.Body);
            List<Instruction> mapRetSites = new List<Instruction>();
            foreach (Instruction ins in getMapFileMd.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ret)
                {
                    mapRetSites.Add(ins);
                }
            }
            if (mapRetSites.Count == 0)
            {
                throw new InvalidOperationException("No ret instruction found in LevelDataBase::GetMapFileName");
            }
            ILProcessor mfil = getMapFileMd.Body.GetILProcessor();
            foreach (Instruction retIns in mapRetSites)
            {
                Instruction callResolve = mfil.Create(OpCodes.Call, ImportHook(mod, hooksType, "ResolveLogicMapFileName", 1));
                mfil.InsertBefore(retIns, callResolve);
                RetargetBranches(getMapFileMd.Body, retIns, callResolve);
            }

            // Defense-in-depth: prevent TransAction::ChangeScene from ever routing Low quality into *_s scenes with divergent NavMesh.
            MethodDefinition changeSceneMd = RequireMethod(RequireType(mod, "MAMI.TransAction"), "ChangeScene", 7);
            int lowSceneNeutralized = 0;
            foreach (Instruction ins in changeSceneMd.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldstr)
                {
                    string s = ins.Operand as string;
                    if (s == "moba2_s")
                    {
                        ins.Operand = "moba2";
                        lowSceneNeutralized++;
                    }
                    else if (s == "moba3_s")
                    {
                        ins.Operand = "moba3_new";
                        lowSceneNeutralized++;
                    }
                    else if (s == "moba3_new_s")
                    {
                        ins.Operand = "moba3_new";
                        lowSceneNeutralized++;
                    }
                }
            }
            if (lowSceneNeutralized != 3)
            {
                throw new InvalidOperationException("Expected 3 *_s scene redirects in MAMI.TransAction::ChangeScene, neutralized " + lowSceneNeutralized);
            }

            // Replace legacy "restart game to apply" popup (20141) in SystemSetingsCtrl::OnPic with live non-blocking toast.
            MethodReference onPicPromptIntercept = ImportHook(mod, hooksType, "OnPictureTogglePromptIntercept", 0);
            MethodDefinition onPicMd = RequireMethod(RequireType(mod, "SystemSetingsCtrl"), "OnPic", 1);
            ExpandShortBranches(onPicMd.Body);
            int promptPatched = 0;
            var picIns = onPicMd.Body.Instructions;
            for (int i = 1; i < picIns.Count; i++)
            {
                if (picIns[i].OpCode == OpCodes.Call)
                {
                    MethodReference mr = picIns[i].Operand as MethodReference;
                    if (mr != null &&
                        mr.Name == "ShowPromptMessageBox" &&
                        picIns[i - 1].OpCode == OpCodes.Ldc_I4 &&
                        picIns[i - 1].Operand is int &&
                        (int)picIns[i - 1].Operand == 20141)
                    {
                        picIns[i - 1].OpCode = OpCodes.Nop;
                        picIns[i - 1].Operand = null;
                        picIns[i].Operand = onPicPromptIntercept;
                        promptPatched++;
                    }
                }
            }
            if (promptPatched != 1)
            {
                throw new InvalidOperationException("Expected 1 ShowPromptMessageBox(20141) in SystemSetingsCtrl::OnPic, patched=" + promptPatched);
            }
            VerifyPatchedMethodStackBalance(onPicMd);

            Console.WriteLine("[WemobaPatcher] Applied v10 4-Tier Zero-Desync Graphics Quality, Independent 30/60fps, DeleteHDPackage seal, Unified HD Scene Base (LevelDataBase+GodxVisuals+TransAction), Live OnPic Toast & HalveFram=false IL patches.");
        }

        private static void ReplaceBodyWithStaticCall0(MethodDefinition md, MethodReference target)
        {
            md.Body.Variables.Clear();
            md.Body.ExceptionHandlers.Clear();
            md.Body.InitLocals = false;
            md.Body.Instructions.Clear();
            ILProcessor il = md.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Call, target));
            il.Append(il.Create(OpCodes.Ret));
        }

        private static void ReplaceInstanceSetterWithStaticCall1(MethodDefinition md, MethodReference target)
        {
            md.Body.Variables.Clear();
            md.Body.ExceptionHandlers.Clear();
            md.Body.InitLocals = false;
            md.Body.Instructions.Clear();
            ILProcessor il = md.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Call, target));
            il.Append(il.Create(OpCodes.Ret));
        }

        private static void SetReturnConstInt(MethodDefinition md, int val)
        {
            md.Body.Variables.Clear();
            md.Body.ExceptionHandlers.Clear();
            md.Body.InitLocals = false;
            md.Body.Instructions.Clear();
            ILProcessor il = md.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldc_I4, val));
            il.Append(il.Create(OpCodes.Ret));
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        private static void DumpEmbeddedResource(string dllPath, string resName, string outPath)
        {
            ReaderParameters rp = new ReaderParameters { InMemory = true };
            using (AssemblyDefinition asm = AssemblyDefinition.ReadAssembly(dllPath, rp))
            {
                foreach (Resource r in asm.MainModule.Resources)
                {
                    EmbeddedResource er = r as EmbeddedResource;
                    if (er != null && er.Name == resName)
                    {
                        byte[] data = er.GetResourceData();
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
                        File.WriteAllBytes(outPath, data);
                        Console.WriteLine("[WemobaPatcher] Extracted .mresource '" + resName + "' (" + data.Length + " bytes, SHA-256=" + ComputeSha256Hex(data) + ") -> " + outPath);
                        return;
                    }
                }
            }
            throw new InvalidOperationException("EmbeddedResource '" + resName + "' not found in " + dllPath);
        }

        // ---------------- Item 8: Switchable 2x Lossless ETC2 HD Map (102MB) / Official Orig HD Map (54MB) ----------------

        private static void ReplaceEmbeddedOfficialHdScenes(ModuleDefinition mod, string managedDir, string hdScenesPath)
        {
            const int ExpectedEtc2HdBytes = 102217448;
            const string ExpectedEtc2HdSha256 = "f12ad34554f0124936ac846a7bcc9fd085c0627458ef2268733cef1725559357";
            const int ExpectedOrigHdBytes = 54153897;
            const string ExpectedOrigHdSha256 = "afc8dab5df4a6319cb3c6556f773cc57a7001ffb0e2820142098fe04de956435";

            const string EmbeddedResName = "qmcs.hd.HDScenes.unity3d";
            const string LegacyModdedPkgName = "HDScenes_92f25a2d.unity3d";

            if (!File.Exists(hdScenesPath))
            {
                throw new FileNotFoundException("Target HD map file not found: " + hdScenesPath);
            }
            byte[] hdBytes = File.ReadAllBytes(hdScenesPath);
            string actualSha = ComputeSha256Hex(hdBytes).ToLowerInvariant();

            bool isValidEtc2 = (hdBytes.Length == ExpectedEtc2HdBytes && actualSha == ExpectedEtc2HdSha256);
            bool isValidOrig = (hdBytes.Length == ExpectedOrigHdBytes && actualSha == ExpectedOrigHdSha256);
            if (!isValidEtc2 && !isValidOrig)
            {
                throw new InvalidOperationException(
                    "HDScenes bundle verification failed: got " + hdBytes.Length + " bytes (SHA-256=" + actualSha + "), " +
                    "expected either 2x ETC2 (" + ExpectedEtc2HdBytes + " bytes, " + ExpectedEtc2HdSha256 + ") " +
                    "or official orig (" + ExpectedOrigHdBytes + " bytes, " + ExpectedOrigHdSha256 + ").");
            }

            string hash8 = actualSha.Substring(0, 8);
            string targetPkgName = "HDScenes_" + hash8 + ".unity3d";
            int targetByteLen = hdBytes.Length;

            // 1. Replace EmbeddedResource 'qmcs.hd.HDScenes.unity3d' in Assembly-CSharp.dll
            int resIdx = -1;
            ManifestResourceAttributes origAttrs = ManifestResourceAttributes.Private;
            for (int i = 0; i < mod.Resources.Count; i++)
            {
                if (mod.Resources[i].Name == EmbeddedResName)
                {
                    resIdx = i;
                    origAttrs = mod.Resources[i].Attributes;
                    break;
                }
            }
            if (resIdx < 0)
            {
                throw new InvalidOperationException("EmbeddedResource '" + EmbeddedResName + "' not found in Assembly-CSharp.dll");
            }
            mod.Resources[resIdx] = new EmbeddedResource(EmbeddedResName, origAttrs, hdBytes);

            // 2. Retarget HDSceneController::GetHDScenePackage(string) (moba_HD, moba3_HD, moba5_HD) to content-addressed targetPkgName
            MethodDefinition getPkgMd = RequireMethod(RequireType(mod, "HDSceneController"), "GetHDScenePackage", 1);
            ExpandShortBranches(getPkgMd.Body);
            int pkgUpdated = 0;
            foreach (Instruction ins in getPkgMd.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldstr && (ins.Operand as string) == LegacyModdedPkgName)
                {
                    ins.Operand = targetPkgName;
                    pkgUpdated++;
                }
            }
            if (pkgUpdated != 3)
            {
                throw new InvalidOperationException("Expected 3 '" + LegacyModdedPkgName + "' sites in HDSceneController::GetHDScenePackage, updated " + pkgUpdated);
            }

            // 3. Patch IIPSVersionUpdate::EnsureEmbeddedHdResources() so switching between etc2_2x & orig:
            //    (a) automatically deletes all non-matching stale cache files (HDScenes_92f25a2d / HDScenes_afc8dab5 / HDScenes_f12ad345),
            //    (b) extracts to targetPkgName whenever missing OR FileInfo.Length != targetByteLen.
            MethodDefinition ensureMd = RequireMethod(RequireType(mod, "IIPSVersionUpdate"), "EnsureEmbeddedHdResources", 0);
            ExpandShortBranches(ensureMd.Body);

            string unityMscorlibPath = Path.Combine(managedDir, "mscorlib.dll");
            MethodReference strConcat2Ref;
            MethodReference fileExistsRef;
            MethodReference fileDeleteRef;
            MethodReference fileInfoCtorRef;
            MethodReference fileInfoGetLenRef;
            using (AssemblyDefinition mscorlibAsm = AssemblyDefinition.ReadAssembly(unityMscorlibPath, new ReaderParameters { InMemory = true }))
            {
                ModuleDefinition msMod = mscorlibAsm.MainModule;
                TypeDefinition strTd = RequireType(msMod, "System.String");
                MethodDefinition concat2Md = null;
                foreach (MethodDefinition m in strTd.Methods)
                {
                    if (m.Name == "Concat" && m.IsStatic && m.Parameters.Count == 2 &&
                        m.Parameters[0].ParameterType.FullName == "System.String" &&
                        m.Parameters[1].ParameterType.FullName == "System.String")
                    {
                        concat2Md = m;
                        break;
                    }
                }
                if (concat2Md == null)
                {
                    throw new InvalidOperationException("System.String::Concat(string,string) not found in Unity mscorlib.dll");
                }
                TypeDefinition fileTd = RequireType(msMod, "System.IO.File");
                MethodDefinition existsMd = RequireMethodByFirstParam(fileTd, "Exists", 1, "System.String");
                MethodDefinition deleteMd = RequireMethodByFirstParam(fileTd, "Delete", 1, "System.String");
                TypeDefinition fiTd = RequireType(msMod, "System.IO.FileInfo");
                MethodDefinition fiCtorMd = RequireMethodByFirstParam(fiTd, ".ctor", 1, "System.String");
                MethodDefinition fiLenMd = RequireMethod(fiTd, "get_Length", 0);

                strConcat2Ref = mod.ImportReference(concat2Md);
                fileExistsRef = mod.ImportReference(existsMd);
                fileDeleteRef = mod.ImportReference(deleteMd);
                fileInfoCtorRef = mod.ImportReference(fiCtorMd);
                fileInfoGetLenRef = mod.ImportReference(fiLenMd);
            }

            var eIns = ensureMd.Body.Instructions;
            int ldstrIdx = -1;
            for (int i = 0; i < eIns.Count; i++)
            {
                if (eIns[i].OpCode == OpCodes.Ldstr && (eIns[i].Operand as string) == LegacyModdedPkgName)
                {
                    eIns[i].Operand = targetPkgName;
                    ldstrIdx = i;
                    break;
                }
            }
            if (ldstrIdx <= 0)
            {
                throw new InvalidOperationException("Expected '" + LegacyModdedPkgName + "' ldstr not found in IIPSVersionUpdate::EnsureEmbeddedHdResources");
            }

            Instruction buildTargetStart = eIns[ldstrIdx - 1];
            Instruction existsBrIns = null;
            for (int i = ldstrIdx + 1; i < Math.Min(eIns.Count, ldstrIdx + 10); i++)
            {
                if (eIns[i].OpCode == OpCodes.Brtrue)
                {
                    existsBrIns = eIns[i];
                    break;
                }
            }
            if (existsBrIns == null || !(existsBrIns.Operand is Instruction))
            {
                throw new InvalidOperationException("Expected File.Exists brtrue not found in IIPSVersionUpdate::EnsureEmbeddedHdResources");
            }

            ILProcessor eil = ensureMd.Body.GetILProcessor();
            VariableDefinition vDir = ensureMd.Body.Variables[0];
            VariableDefinition vPath = ensureMd.Body.Variables[1];

            // Upgrade File.Exists(V_1) -> File.Exists(V_1) && new FileInfo(V_1).Length == (long)targetByteLen
            Instruction skipTarget = (Instruction)existsBrIns.Operand;
            Instruction extractStart = existsBrIns.Next;
            existsBrIns.OpCode = OpCodes.Brfalse;
            existsBrIns.Operand = extractStart;
            eil.InsertBefore(extractStart, eil.Create(OpCodes.Ldloc, vPath));
            eil.InsertBefore(extractStart, eil.Create(OpCodes.Newobj, fileInfoCtorRef));
            eil.InsertBefore(extractStart, eil.Create(OpCodes.Callvirt, fileInfoGetLenRef));
            eil.InsertBefore(extractStart, eil.Create(OpCodes.Ldc_I4, targetByteLen));
            eil.InsertBefore(extractStart, eil.Create(OpCodes.Conv_I8));
            eil.InsertBefore(extractStart, eil.Create(OpCodes.Beq, skipTarget));

            // Purge all non-matching stale cache files before building V_1
            string[] knownCacheNames = new string[]
            {
                "HDScenes_92f25a2d.unity3d",
                "HDScenes_afc8dab5.unity3d",
                "HDScenes_f12ad345.unity3d"
            };

            Instruction cleanupSentinel = eil.Create(OpCodes.Nop);
            eil.InsertBefore(buildTargetStart, cleanupSentinel);
            RetargetBranches(ensureMd.Body, buildTargetStart, cleanupSentinel);

            Instruction anchor = buildTargetStart;
            for (int idx = knownCacheNames.Length - 1; idx >= 0; idx--)
            {
                string staleName = knownCacheNames[idx];
                if (string.Equals(staleName, targetPkgName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Instruction tryStart = eil.Create(OpCodes.Ldloc, vDir);
                Instruction tryLeave = eil.Create(OpCodes.Leave, anchor);
                Instruction catchStart = eil.Create(OpCodes.Pop);
                Instruction catchLeave = eil.Create(OpCodes.Leave, anchor);

                eil.InsertBefore(anchor, tryStart);
                eil.InsertBefore(anchor, eil.Create(OpCodes.Ldstr, staleName));
                eil.InsertBefore(anchor, eil.Create(OpCodes.Call, strConcat2Ref));
                eil.InsertBefore(anchor, eil.Create(OpCodes.Stloc, vPath));
                eil.InsertBefore(anchor, eil.Create(OpCodes.Ldloc, vPath));
                eil.InsertBefore(anchor, eil.Create(OpCodes.Call, fileExistsRef));
                eil.InsertBefore(anchor, eil.Create(OpCodes.Brfalse, tryLeave));
                eil.InsertBefore(anchor, eil.Create(OpCodes.Ldloc, vPath));
                eil.InsertBefore(anchor, eil.Create(OpCodes.Call, fileDeleteRef));
                eil.InsertBefore(anchor, tryLeave);
                eil.InsertBefore(anchor, catchStart);
                eil.InsertBefore(anchor, catchLeave);

                ExceptionHandler eh = new ExceptionHandler(ExceptionHandlerType.Catch);
                eh.TryStart = tryStart;
                eh.TryEnd = catchStart;
                eh.HandlerStart = catchStart;
                eh.HandlerEnd = anchor;
                eh.CatchType = mod.TypeSystem.Object;
                ensureMd.Body.ExceptionHandlers.Add(eh);

                anchor = tryStart;
            }

            RetargetBranches(ensureMd.Body, cleanupSentinel, anchor);
            eil.Remove(cleanupSentinel);

            Console.WriteLine("[WemobaPatcher] Embedded HD map '" + EmbeddedResName + "' -> " + targetPkgName + " (" + targetByteLen + " bytes, SHA-256=" + actualSha + ") with automatic stale cache cleanup.");
        }

        // ---------------- Feature C: 8/8 All-Mode Bot Skins (Arena Attacking Self-Chosen + Defending Bot Non-Default + Isolated Clone) ----------------

        private static void ApplyFeatureCArenaBotSkins(ModuleDefinition mod, TypeDefinition hooksType)
        {
            MethodReference pickArenaBotSkin = ImportHook(mod, hooksType, "PickArenaBotSkin", 1);
            MethodReference resolveArenaLineupSkin = ImportHook(mod, hooksType, "ResolveArenaLineupSkin", 2);
            MethodReference cloneArenaHeroWithSkin = ImportHook(mod, hooksType, "CloneArenaHeroDataWithSkin", 2);

            MethodDefinition lineup = RequireMethod(RequireType(mod, "LocalArena18"), "Lineup", 3);
            ExpandShortBranches(lineup.Body);
            bool patchedLineup = false;
            var lIns = lineup.Body.Instructions;
            for (int i = 0; i + 8 < lIns.Count; i++)
            {
                if (lIns[i].OpCode == OpCodes.Ldarg_2 &&
                    lIns[i + 1].OpCode == OpCodes.Brfalse)
                {
                    for (int j = i + 2; j < Math.Min(lIns.Count, i + 14); j++)
                    {
                        MethodReference mr = lIns[j].Operand as MethodReference;
                        if (lIns[j].OpCode == OpCodes.Call && mr != null && mr.Name == "GetUseSkinId")
                        {
                            lIns[i].OpCode = OpCodes.Nop;
                            lIns[i].Operand = null;
                            lIns[i + 1].OpCode = OpCodes.Nop;
                            lIns[i + 1].Operand = null;

                            Instruction callIns = lIns[j];
                            callIns.Operand = resolveArenaLineupSkin;
                            ILProcessor il = lineup.Body.GetILProcessor();
                            il.InsertBefore(callIns, il.Create(OpCodes.Ldarg_2));
                            patchedLineup = true;
                            break;
                        }
                    }
                    if (patchedLineup) break;
                }
            }
            if (!patchedLineup)
            {
                throw new InvalidOperationException("Expected SkinList assignment pattern not found in LocalArena18::Lineup");
            }

            TypeDefinition godxModes = RequireType(mod, "GodxModesLocal");
            bool patchedGodxArenaTeam = false;
            {
                MethodDefinition arenaTeam = RequireMethod(godxModes, "ArenaTeam", 2);
                ExpandShortBranches(arenaTeam.Body);
                var aIns = arenaTeam.Body.Instructions;
                for (int i = 0; i + 2 < aIns.Count; i++)
                {
                    if (aIns[i].OpCode == OpCodes.Pop &&
                        aIns[i + 1].OpCode == OpCodes.Ldc_I4_0 &&
                        aIns[i + 2].OpCode == OpCodes.Stelem_I4)
                    {
                        aIns[i].OpCode = OpCodes.Nop;
                        aIns[i].Operand = null;
                        aIns[i + 1].OpCode = OpCodes.Call;
                        aIns[i + 1].Operand = pickArenaBotSkin;
                        patchedGodxArenaTeam = true;
                        break;
                    }
                }
                if (!patchedGodxArenaTeam)
                {
                    throw new InvalidOperationException("Expected defending bot `pop; ldc.i4.0; stelem.i4` pattern not found in GodxModesLocal::ArenaTeam");
                }
            }

            bool patchedGodxArenaHeroData = false;
            {
                MethodDefinition arenaHeroData = RequireMethod(godxModes, "ArenaHeroData", 1);
                ExpandShortBranches(arenaHeroData.Body);
                var hIns = arenaHeroData.Body.Instructions;
                for (int i = 0; i < hIns.Count; i++)
                {
                    MethodReference mr = hIns[i].Operand as MethodReference;
                    if (hIns[i].OpCode == OpCodes.Call && mr != null && mr.Name == "GetAdventureHeroData")
                    {
                        ILProcessor hil = arenaHeroData.Body.GetILProcessor();
                        Instruction ldReq = hil.Create(OpCodes.Ldarg_0);
                        Instruction callClone = hil.Create(OpCodes.Call, cloneArenaHeroWithSkin);
                        hil.InsertAfter(hIns[i], ldReq);
                        hil.InsertAfter(ldReq, callClone);
                        patchedGodxArenaHeroData = true;
                        break;
                    }
                }
                if (!patchedGodxArenaHeroData)
                {
                    throw new InvalidOperationException("Expected GetAdventureHeroData call not found in GodxModesLocal::ArenaHeroData");
                }
            }

            Console.WriteLine("[WemobaPatcher] Applied 8/8 All-Mode Bot Skins: Arena hooks (LocalArena18::Lineup=" + patchedLineup + ", GodxModesLocal::ArenaTeam=" + patchedGodxArenaTeam + ", GodxModesLocal::ArenaHeroData=" + patchedGodxArenaHeroData + ").");
        }

        // ---------------- Feature D: Official Winter Festival Dynamic Home Background Default (UI_BG_jgns) ----------------

        private static void ApplyFeatureDHomeBgSwitcher(ModuleDefinition mod, TypeDefinition hooksType)
        {
            MethodReference resolveBgKey = ImportHook(mod, hooksType, "ResolveSavedHomeBgKey", 1);
            TypeDefinition mainEntry = RequireType(mod, "MainEntryCtrl");

            MethodDefinition loadGifCfg = RequireMethod(mainEntry, "LoadMainUIGifConfig", 0);
            ExpandShortBranches(loadGifCfg.Body);
            loadGifCfg.Body.InitLocals = true;
            VariableDefinition vSaved = new VariableDefinition(mod.TypeSystem.String);
            loadGifCfg.Body.Variables.Add(vSaved);
            ILProcessor il = loadGifCfg.Body.GetILProcessor();
            Instruction origFirst = loadGifCfg.Body.Instructions[0];

            il.InsertBefore(origFirst, il.Create(OpCodes.Ldnull));
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, resolveBgKey));
            il.InsertBefore(origFirst, il.Create(OpCodes.Stloc, vSaved));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vSaved));
            il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vSaved));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ret));

            Console.WriteLine("[WemobaPatcher] Applied Official Winter Festival Home Background resolver hook (default UI_BG_jgns).");
        }

        private static FieldDefinition RequireField(TypeDefinition td, string fieldName)
        {
            foreach (FieldDefinition fd in td.Fields)
            {
                if (fd.Name == fieldName)
                {
                    return fd;
                }
            }
            throw new InvalidOperationException("Field not found: " + td.FullName + "::" + fieldName);
        }

        private static void PrependNonNegIntOverride(ModuleDefinition mod, MethodDefinition md, MethodReference hookRef, params Instruction[] loadArgs)
        {
            ExpandShortBranches(md.Body);
            md.Body.InitLocals = true;
            VariableDefinition vRes = new VariableDefinition(mod.TypeSystem.Int32);
            md.Body.Variables.Add(vRes);
            ILProcessor il = md.Body.GetILProcessor();
            Instruction origFirst = md.Body.Instructions[0];

            foreach (Instruction argIns in loadArgs)
            {
                il.InsertBefore(origFirst, argIns);
            }
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, hookRef));
            il.InsertBefore(origFirst, il.Create(OpCodes.Stloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(origFirst, il.Create(OpCodes.Blt, origFirst));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vRes));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
        }

        // ---------------- Feature E: Full Official Winter Snow Festival Theme (21:9 Full-Bleed, effectObjs=ON, Zero Floating Windows) ----------------

        private static void EnableShowEffectParticles(MethodDefinition showEffectMd)
        {
            ExpandShortBranches(showEffectMd.Body);
            var ins = showEffectMd.Body.Instructions;
            bool patched = false;
            for (int i = 0; i + 1 < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Ldc_I4_0 && ins[i + 1].OpCode == OpCodes.Stloc_1)
                {
                    ins[i].OpCode = OpCodes.Ldc_I4_1;
                    patched = true;
                    break;
                }
            }
            if (!patched)
            {
                throw new InvalidOperationException("Expected `ldc.i4.0; stloc.1` not found in " + showEffectMd.FullName);
            }
        }

        private static void ApplyFeatureEFestivalWinterTheme(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // 1. Rewrite IDIPCache::GetFestivalOpenState() -> ldc.i4.1; ret
            //    Activates V54 home bottom snow/red-Fu/icicles (MainEntryCtrl::festivalObj) & left rank drawer snow (RankMainUICtrl::festivalObj)
            MethodDefinition getFest = RequireMethod(RequireType(mod, "IDIPCache"), "GetFestivalOpenState", 0);
            getFest.Body.Variables.Clear();
            getFest.Body.ExceptionHandlers.Clear();
            getFest.Body.InitLocals = false;
            getFest.Body.Instructions.Clear();
            {
                ILProcessor fil = getFest.Body.GetILProcessor();
                fil.Append(fil.Create(OpCodes.Ldc_I4_1));
                fil.Append(fil.Create(OpCodes.Ret));
            }

            // 2. Enable official ambient winter particle effects (`effectObjs`) in BOTH MainEntryCtrl::ShowEffect & RankMainUICtrl::ShowEffect
            //    (original code hardcoded `ldc.i4.0; stloc.1`, keeping effectObjs disabled offline!)
            TypeDefinition mainEntryType = RequireType(mod, "MainEntryCtrl");
            EnableShowEffectParticles(RequireMethod(mainEntryType, "ShowEffect", 0));

            TypeDefinition rankMainType = RequireType(mod, "RankMainUICtrl");
            EnableShowEffectParticles(RequireMethod(rankMainType, "ShowEffect", 0));

            // 3. Ensure 21:9 full-bleed winter background scaling on MainEntryCtrl::OnShow
            InsertBeforeEveryRet(
                RequireMethod(mainEntryType, "OnShow", 1),
                ImportHook(mod, hooksType, "EnsureHomeFestivalFullScreen", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            // 4. Trigger SystemSetingsDataCache::OnRefreshBgMusic() at the end of SystemSetingsDataCache::Init()
            //    so cold-start immediately switches Normal(4)->Festival(3) / BigBang(1)->BigBang_Festival(2),
            //    activating LoginCtrl::m_FestivalBg and BgMusicMode.Festival without waiting for an online IDIP packet.
            TypeDefinition sysCacheType = RequireType(mod, "SystemSetingsDataCache");
            MethodDefinition initMd = RequireMethod(sysCacheType, "Init", 0);
            MethodDefinition onRefreshMd = RequireMethod(sysCacheType, "OnRefreshBgMusic", 0);
            InsertBeforeEveryRet(initMd, onRefreshMd, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            Console.WriteLine("[WemobaPatcher] Applied Full Official Winter Snow Festival Theme (GetFestivalOpenState=true, MainEntryCtrl/RankMainUICtrl effectObjs=true, 21:9 full-bleed, Festival BGM).");
        }

        // ---------------- Feature F: Gem System Precision Fix (Offline 9-Lv Bot Gems + Online 5-Lv Fair PVP Gems + Cold-Start wID Root Fix) ----------------

        private static void ApplyFeatureFGemSystemFixes(ModuleDefinition mod, TypeDefinition hooksType)
        {
            MethodReference findVersusStone = ImportHook(mod, hooksType, "FindVersusStone", 1);
            MethodReference readVersusStoneScheme = ImportHook(mod, hooksType, "ReadVersusStoneScheme", 3);

            MethodDefinition findStoneMd = RequireMethod(RequireType(mod, "VersusStoneLevels40"), "FindStone", 1);
            findStoneMd.Body.Variables.Clear();
            findStoneMd.Body.ExceptionHandlers.Clear();
            findStoneMd.Body.InitLocals = false;
            findStoneMd.Body.Instructions.Clear();
            {
                ILProcessor fil = findStoneMd.Body.GetILProcessor();
                fil.Append(fil.Create(OpCodes.Ldarg_0));
                fil.Append(fil.Create(OpCodes.Call, findVersusStone));
                fil.Append(fil.Create(OpCodes.Ret));
            }

            MethodDefinition readSchemeMd = RequireMethod(RequireType(mod, "VersusStones39"), "ReadScheme", 3);
            readSchemeMd.Body.Variables.Clear();
            readSchemeMd.Body.ExceptionHandlers.Clear();
            readSchemeMd.Body.InitLocals = false;
            readSchemeMd.Body.Instructions.Clear();
            {
                ILProcessor ril = readSchemeMd.Body.GetILProcessor();
                ril.Append(ril.Create(OpCodes.Ldarg_0));
                ril.Append(ril.Create(OpCodes.Ldarg_1));
                ril.Append(ril.Create(OpCodes.Ldarg_2));
                ril.Append(ril.Create(OpCodes.Call, readVersusStoneScheme));
                ril.Append(ril.Create(OpCodes.Ret));
            }

            TypeDefinition heroDataType = RequireType(mod, "MAMI_Logic.HeroData");
            MethodDefinition heroGetIdMd = RequireMethod(heroDataType, "get_ID", 0);
            MethodDefinition hdStoneInit = RequireMethod(heroDataType, "InitHeroDataStoneAttibute", 3);
            PatchGetSchemePropertyHeroIdArg(hdStoneInit, OpCodes.Call, heroGetIdMd);

            TypeDefinition actorInfoType = RequireType(mod, "MAMI_Logic.ActorInfo");
            FieldDefinition actorIRoleFd = RequireField(actorInfoType, "iRole");
            MethodDefinition aiStoneInit = RequireMethod(actorInfoType, "InitHeroDataStoneAttibute", 3);
            PatchGetSchemePropertyHeroIdArg(aiStoneInit, OpCodes.Ldfld, actorIRoleFd);

            Console.WriteLine("[WemobaPatcher] Applied Gem System Precision Fix (Offline 9-Lv Bot Gems + Online 5-Lv Fair Gems + HeroData/ActorInfo cold-start wID root fix).");
        }

        private static void PatchGetSchemePropertyHeroIdArg(MethodDefinition md, OpCode secondOp, object secondOperand)
        {
            ExpandShortBranches(md.Body);
            var ins = md.Body.Instructions;

            // 1. Upgrade HeroCache::GetHeroDataByID(id, false) -> GetHeroDataByID(id, true) so cold-start heroes
            //    not yet materialized in HeroCache still initialize MBHeroData and apply gem attributes.
            bool upgradedCreateFlag = false;
            for (int i = 1; i < ins.Count; i++)
            {
                MethodReference mr = ins[i].Operand as MethodReference;
                if (ins[i].OpCode == OpCodes.Call &&
                    mr != null &&
                    mr.Name == "GetHeroDataByID" &&
                    mr.DeclaringType != null &&
                    mr.DeclaringType.FullName == "Moba.HeroCache" &&
                    ins[i - 1].OpCode == OpCodes.Ldc_I4_0)
                {
                    ins[i - 1].OpCode = OpCodes.Ldc_I4_1;
                    upgradedCreateFlag = true;
                    break;
                }
            }
            if (!upgradedCreateFlag)
            {
                throw new InvalidOperationException("Expected `ldc.i4.0; call HeroCache::GetHeroDataByID` not found in " + md.FullName);
            }

            // 2. Replace `V_11.wID` argument in PVPStoneCache::GetSchemeProperty with `this.ID` / `this.iRole`.
            bool patched = false;
            for (int i = 3; i < ins.Count; i++)
            {
                MethodReference mr = ins[i].Operand as MethodReference;
                if (ins[i].OpCode == OpCodes.Call &&
                    mr != null &&
                    mr.Name == "GetSchemeProperty" &&
                    mr.DeclaringType != null &&
                    mr.DeclaringType.Name == "PVPStoneCache")
                {
                    FieldReference fr = ins[i - 2].Operand as FieldReference;
                    if (ins[i - 1].OpCode == OpCodes.Ldc_I4_0 &&
                        ins[i - 2].OpCode == OpCodes.Ldfld &&
                        fr != null &&
                        fr.Name == "wID")
                    {
                        ins[i - 3].OpCode = OpCodes.Ldarg_0;
                        ins[i - 3].Operand = null;
                        ins[i - 2].OpCode = secondOp;
                        ins[i - 2].Operand = secondOperand;
                        patched = true;
                        break;
                    }
                }
            }
            if (!patched)
            {
                throw new InvalidOperationException("Expected `ldloc V_11; ldfld HeroDataCS::wID; ldc.i4.0; call PVPStoneCache::GetSchemeProperty` not found in " + md.FullName);
            }

            // 3. Nop both residual `if (V_11 != null)` (`ldloc.s V_11; brfalse`) guards that otherwise skip
            //    PVPStoneCache::GetSchemeProperty and every iteration of the AttrPVE2PVPDesc gem loop offline
            //    when MOBAProtocol.HeroDataCS (`heroSeverData`/`freeHeroData`) is null.
            if (md.Body.Variables.Count <= 11 || md.Body.Variables[11].VariableType.FullName != "MOBAProtocol.HeroDataCS")
            {
                throw new InvalidOperationException("Expected V_11 (MOBAProtocol.HeroDataCS) in " + md.FullName);
            }
            VariableDefinition v11 = md.Body.Variables[11];
            int noppedV11Guards = 0;
            for (int i = 0; i + 1 < ins.Count; i++)
            {
                if ((ins[i].OpCode == OpCodes.Ldloc_S || ins[i].OpCode == OpCodes.Ldloc) &&
                    ins[i].Operand == v11 &&
                    ins[i + 1].OpCode == OpCodes.Brfalse)
                {
                    AssertNoExternalBranchTargetsRange(md, i + 1, i + 1);
                    ins[i].OpCode = OpCodes.Nop;
                    ins[i].Operand = null;
                    ins[i + 1].OpCode = OpCodes.Nop;
                    ins[i + 1].Operand = null;
                    noppedV11Guards++;
                }
            }
            if (noppedV11Guards != 2)
            {
                throw new InvalidOperationException("Expected 2 residual `ldloc V_11; brfalse` guards in " + md.FullName + ", nopped " + noppedV11Guards);
            }
            foreach (Instruction checkIns in ins)
            {
                if ((checkIns.OpCode == OpCodes.Ldloc || checkIns.OpCode == OpCodes.Ldloc_S ||
                     checkIns.OpCode == OpCodes.Ldloca || checkIns.OpCode == OpCodes.Ldloca_S) &&
                    checkIns.Operand == v11)
                {
                    throw new InvalidOperationException("Unexpected remaining V_11 read after removing V_11 null-guards in " + md.FullName);
                }
            }
        }

        // ---------------- Feature H: Offline Arena Full Growth Restoration (P0-2) + Online Summoner Skills Openness (P1-2) ----------------

        private static void ApplyFeatureHArenaGrowthAndOnlineTalentSkills(ModuleDefinition mod, TypeDefinition hooksType)
        {
            TypeDefinition godxModes = RequireType(mod, "GodxModesLocal");

            PrependVoidCall(
                RequireMethod(godxModes, "PrepareArena", 0),
                ImportHook(mod, hooksType, "OnPrepareOfflineArena", 0)
            );

            MethodDefinition createArenaTeam = RequireMethod(godxModes, "CreateArenaTeam", 5);
            ExpandShortBranches(createArenaTeam.Body);
            MethodReference applyArenaGrowth = ImportHook(mod, hooksType, "ApplyArenaTeamFullGrowth", 2);
            bool patchedCreateArena = false;
            {
                var cIns = createArenaTeam.Body.Instructions;
                ILProcessor cil = createArenaTeam.Body.GetILProcessor();
                for (int i = 1; i < cIns.Count; i++)
                {
                    MethodReference mr = cIns[i].Operand as MethodReference;
                    if ((cIns[i].OpCode == OpCodes.Callvirt || cIns[i].OpCode == OpCodes.Call) &&
                        mr != null &&
                        mr.Name == "InitBattleCamera" &&
                        cIns[i - 1].OpCode == OpCodes.Ldarg_2)
                    {
                        Instruction anchor = cIns[i - 1];
                        anchor.OpCode = OpCodes.Ldarg_1;
                        anchor.Operand = null;
                        Instruction ldBattleForHook = cil.Create(OpCodes.Ldarg_2);
                        Instruction callHook = cil.Create(OpCodes.Call, applyArenaGrowth);
                        Instruction ldBattleForCam = cil.Create(OpCodes.Ldarg_2);
                        cil.InsertAfter(anchor, ldBattleForHook);
                        cil.InsertAfter(ldBattleForHook, callHook);
                        cil.InsertAfter(callHook, ldBattleForCam);
                        patchedCreateArena = true;
                        break;
                    }
                }
            }
            if (!patchedCreateArena)
            {
                throw new InvalidOperationException("Expected `ldarg.2; callvirt Battle::InitBattleCamera` not found in GodxModesLocal::CreateArenaTeam");
            }

            InsertBeforeEveryRet(
                RequireMethod(godxModes, "ArenaCreated", 1),
                ImportHook(mod, hooksType, "OnArenaCreatedRefresh", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "TalentSkillMgr"), "IsOpenTalentSkillSystem", 0),
                ImportHook(mod, hooksType, "OverrideIsOpenTalentSkillSystem", 0)
            );

            Console.WriteLine("[WemobaPatcher] Applied Offline Arena Full Growth Restoration (PrepareArena + CreateArenaTeam + ArenaCreated) and Online 5v5 TalentSkillMgr::IsOpenTalentSkillSystem hook.");
        }

        // ---------------- Feature G: Official Smart Hard AI (Strictly Hero ActorType == 0) + Eliminate Online AI Desync ----------------

        private static void ApplyFeatureGSmartAiAndOnlineDeterminism(ModuleDefinition mod, TypeDefinition hooksType)
        {
            InsertBeforeEveryRet(
                RequireMethod(RequireType(mod, "GodxRankedLocal"), "StartBattle", 0),
                ImportHook(mod, hooksType, "OnRankedStartBattle", 0),
                il => new Instruction[0]
            );

            MethodDefinition checkStart = RequireMethod(RequireType(mod, "PVPHeroSelectCtrl"), "CheckStart", 1);
            ExpandShortBranches(checkStart.Body);
            MethodReference fixHiddenDiff = ImportHook(mod, hooksType, "FixHiddenToggleAiDifficulty", 1);
            bool patchedCheckStart = false;
            {
                var sIns = checkStart.Body.Instructions;
                ILProcessor sil = checkStart.Body.GetILProcessor();
                for (int i = 0; i < sIns.Count; i++)
                {
                    MethodReference mr = sIns[i].Operand as MethodReference;
                    if (sIns[i].OpCode == OpCodes.Call &&
                        mr != null &&
                        mr.Name == "StartBattle" &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.Name == "GodxRankedLocal")
                    {
                        Instruction ldThis = sil.Create(OpCodes.Ldarg_0);
                        Instruction callFix = sil.Create(OpCodes.Call, fixHiddenDiff);
                        sil.InsertAfter(sIns[i], ldThis);
                        sil.InsertAfter(ldThis, callFix);
                        patchedCheckStart = true;
                        break;
                    }
                }
            }
            if (!patchedCheckStart)
            {
                throw new InvalidOperationException("Expected `call GodxRankedLocal::StartBattle` not found in PVPHeroSelectCtrl::CheckStart");
            }

            TypeDefinition aiCfgType = RequireType(mod, "Moba.AIBattleConfig");
            PrependNonNegIntOverride(
                mod,
                RequireMethod(aiCfgType, "GetAIMode", 2),
                ImportHook(mod, hooksType, "OverrideGetAIMode", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            TypeDefinition recSysType = RequireType(mod, "Moba.BattleRecordSystem");
            MethodReference overrideRatio = ImportHook(mod, hooksType, "OverrideOnlineAiStatRatio", 1);
            InsertBeforeEveryRet(RequireMethod(recSysType, "GetHeroAIAttackRatio", 1), overrideRatio, il => new Instruction[0]);
            InsertBeforeEveryRet(RequireMethod(recSysType, "GetHeroAIDefRatio", 1), overrideRatio, il => new Instruction[0]);

            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.BattlePvcMobaRecordSystem"), "InitModifyAttribute", 1),
                ImportHook(mod, hooksType, "InterceptOnlineInitModifyAttribute", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            // Pass `this` (ActorAIVisual) so LanHooks::OverrideAIVisualSeekMode strictly filters visual.m_Owner.ActorType == 0!
            PrependNonNegIntOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.ActorAIVisual"), "GetAIVisualSeekMode", 0),
                ImportHook(mod, hooksType, "OverrideAIVisualSeekMode", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "SystemSetingsData"), "get_IsAIAutoUseBigSkillToggle", 0),
                ImportHook(mod, hooksType, "OverrideOnlineAutoBigSkillToggle", 0)
            );

            InsertBeforeEveryRet(
                RequireMethod(aiCfgType, "Get_AIGrindBloodMpMin", 0),
                ImportHook(mod, hooksType, "TuneGrindBloodMpMin", 1),
                il => new Instruction[0]
            );
            InsertBeforeEveryRet(
                RequireMethod(aiCfgType, "Get_AIGankDura", 0),
                ImportHook(mod, hooksType, "TuneGankDurationMs", 1),
                il => new Instruction[0]
            );

            // Fix multi-human lockstep desync: BattleInputHander::ExecuteMoveHook originally called
            // BattleUitls.GetOwnerControlledActor() (local player) instead of looking up input.playerID.
            TypeDefinition bihType = RequireType(mod, "Moba.BattleInputHander");
            MethodDefinition execMoveHookMd = RequireMethod(bihType, "ExecuteMoveHook", 2);
            TypeDefinition battleType = RequireType(mod, "Moba.Battle");
            TypeDefinition battleInputType = RequireType(mod, "Moba.BattleInput");
            TypeDefinition playerMgrType = RequireType(mod, "Moba.BattlePlayerManager");
            TypeDefinition battlePlayerType = RequireType(mod, "Moba.BattlePlayer");
            TypeDefinition battleHeroType = RequireType(mod, "Moba.BattleHero");
            TypeDefinition moveHookerType = RequireType(mod, "Moba.InputHook.InputMoveHooker");

            MethodReference getPlayerMgrRef = RequireMethod(battleType, "get_PlayerManager", 0);
            FieldReference playerIdField = RequireField(battleInputType, "playerID");
            MethodReference getPlayerByIdRef = RequireMethod(playerMgrType, "GetPlayerById", 1);
            MethodReference getControlledActorRef = RequireMethod(battlePlayerType, "GetControlledActor", 0);
            FieldReference moveInputHookField = RequireField(battleHeroType, "mMoveInputHook");
            MethodReference executeHookRef = RequireMethod(moveHookerType, "ExecuteHook", 2);

            execMoveHookMd.Body.Variables.Clear();
            execMoveHookMd.Body.ExceptionHandlers.Clear();
            execMoveHookMd.Body.InitLocals = true;
            VariableDefinition vPm = new VariableDefinition(playerMgrType);
            VariableDefinition vPlayer = new VariableDefinition(battlePlayerType);
            VariableDefinition vHero = new VariableDefinition(battleHeroType);
            VariableDefinition vHook = new VariableDefinition(moveHookerType);
            execMoveHookMd.Body.Variables.Add(vPm);
            execMoveHookMd.Body.Variables.Add(vPlayer);
            execMoveHookMd.Body.Variables.Add(vHero);
            execMoveHookMd.Body.Variables.Add(vHook);
            execMoveHookMd.Body.Instructions.Clear();
            {
                ILProcessor hil = execMoveHookMd.Body.GetILProcessor();
                Instruction retFalse = hil.Create(OpCodes.Ldc_I4_0);
                // if (battle == null || input == null) return false;
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Brfalse, retFalse));
                hil.Append(hil.Create(OpCodes.Ldarg_1));
                hil.Append(hil.Create(OpCodes.Brfalse, retFalse));
                // var pm = battle.PlayerManager; if (pm == null) return false;
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Callvirt, getPlayerMgrRef));
                hil.Append(hil.Create(OpCodes.Stloc, vPm));
                hil.Append(hil.Create(OpCodes.Ldloc, vPm));
                hil.Append(hil.Create(OpCodes.Brfalse, retFalse));
                // var player = pm.GetPlayerById(input.playerID); if (player == null) return false;
                hil.Append(hil.Create(OpCodes.Ldloc, vPm));
                hil.Append(hil.Create(OpCodes.Ldarg_1));
                hil.Append(hil.Create(OpCodes.Ldfld, playerIdField));
                hil.Append(hil.Create(OpCodes.Callvirt, getPlayerByIdRef));
                hil.Append(hil.Create(OpCodes.Stloc, vPlayer));
                hil.Append(hil.Create(OpCodes.Ldloc, vPlayer));
                hil.Append(hil.Create(OpCodes.Brfalse, retFalse));
                // var hero = player.GetControlledActor() as BattleHero; if (hero == null) return false;
                hil.Append(hil.Create(OpCodes.Ldloc, vPlayer));
                hil.Append(hil.Create(OpCodes.Callvirt, getControlledActorRef));
                hil.Append(hil.Create(OpCodes.Isinst, battleHeroType));
                hil.Append(hil.Create(OpCodes.Stloc, vHero));
                hil.Append(hil.Create(OpCodes.Ldloc, vHero));
                hil.Append(hil.Create(OpCodes.Brfalse, retFalse));
                // var hook = hero.mMoveInputHook; if (hook == null) return false;
                hil.Append(hil.Create(OpCodes.Ldloc, vHero));
                hil.Append(hil.Create(OpCodes.Ldfld, moveInputHookField));
                hil.Append(hil.Create(OpCodes.Stloc, vHook));
                hil.Append(hil.Create(OpCodes.Ldloc, vHook));
                hil.Append(hil.Create(OpCodes.Brfalse, retFalse));
                // return hook.ExecuteHook(battle, input);
                hil.Append(hil.Create(OpCodes.Ldloc, vHook));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Ldarg_1));
                hil.Append(hil.Create(OpCodes.Callvirt, executeHookRef));
                hil.Append(hil.Create(OpCodes.Ret));
                hil.Append(retFalse);
                hil.Append(hil.Create(OpCodes.Ret));
            }

            Console.WriteLine("[WemobaPatcher] Applied Smart Hard AI & Online Determinism (incl. BattleInputHander::ExecuteMoveHook playerID symmetry; Towers/Bases untouched).");
        }

        // ---------------- Feature I: Native Open-Source & Anti-Resale / Anti-Traffic-Diversion Notice ----------------

        private static void ApplyFeatureIOpenSourceAntiResaleNotice(ModuleDefinition mod, TypeDefinition hooksType)
        {
            TypeDefinition loginType = RequireType(mod, "LoginCtrl");
            ApplyAccountLogin(mod, loginType, RequireType(hooksType.Module, "WemobaLan.WemobaAccountAuth"));
            MethodReference applyLoginNotice = ImportHook(mod, hooksType, "ApplyLoginVersionNotice", 1);
            InsertBeforeEveryRet(RequireMethod(loginType, "Awake", 0), applyLoginNotice, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(loginType, "OnShow", 1), applyLoginNotice, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(loginType, "returnToLoginUI", 0), applyLoginNotice, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            TypeDefinition mainEntryType = RequireType(mod, "MainEntryCtrl");
            MethodReference showColdStartNotice = ImportHook(mod, hooksType, "ShowColdStartOpenSourceNotice", 0);
            InsertBeforeEveryRet(RequireMethod(mainEntryType, "OnShow", 1), showColdStartNotice, il => new Instruction[0]);

            TypeDefinition msgBoxType = RequireType(mod, "MessageBox");
            MethodReference ensureNoticeLayout = ImportHook(mod, hooksType, "EnsureOpenSourceNoticeMessageBoxLayout", 1);
            InsertBeforeEveryRet(RequireMethod(msgBoxType, "OnShow", 1), ensureNoticeLayout, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            Console.WriteLine("[WemobaPatcher] Applied Native Open-Source & Anti-Resale Notice (LoginCtrl::m_version + 1.2s delayed cold-start MessageBox + FChatMgr::addSystemChatInfo).");
        }

        private static void AssertNoExternalBranchTargetsRange(MethodDefinition md, int startIdx, int endIdx)
        {
            var ins = md.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                if (i >= startIdx && i <= endIdx) continue;
                Instruction target = ins[i].Operand as Instruction;
                if (target != null)
                {
                    int tIdx = ins.IndexOf(target);
                    if (tIdx >= startIdx && tIdx <= endIdx)
                    {
                        throw new InvalidOperationException("External branch at index " + i + " targets instruction index " + tIdx + " inside Nop range [" + startIdx + ".." + endIdx + "] in " + md.FullName);
                    }
                }
                Instruction[] switchTargets = ins[i].Operand as Instruction[];
                if (switchTargets != null)
                {
                    foreach (Instruction st in switchTargets)
                    {
                        int tIdx = ins.IndexOf(st);
                        if (tIdx >= startIdx && tIdx <= endIdx)
                        {
                            throw new InvalidOperationException("External switch at index " + i + " targets instruction index " + tIdx + " inside Nop range [" + startIdx + ".." + endIdx + "] in " + md.FullName);
                        }
                    }
                }
            }
        }

        // ---------------- Feature J: Clean Built-In Loading Artwork (Zero-Frame Pure-IL Seal of 7-Day Promo Ad) ----------------

        private static void ApplyFeatureJCleanLoadingArtwork(ModuleDefinition mod, string managedDir, TypeDefinition hooksType)
        {
            // 1. Strip all 6 `UITexture/xinshou_loading01..03` dictionary entries from Moba.UIGlobalConstant::.ctor()
            MethodDefinition uiConstCtor = RequireMethod(RequireType(mod, "Moba.UIGlobalConstant"), ".ctor", 0);
            ExpandShortBranches(uiConstCtor.Body);
            {
                var cIns = uiConstCtor.Body.Instructions;
                int strippedDictSets = 0;
                for (int i = 3; i < cIns.Count; i++)
                {
                    MethodReference mr = cIns[i].Operand as MethodReference;
                    FieldReference fr = cIns[i - 3].Operand as FieldReference;
                    if (cIns[i].OpCode == OpCodes.Callvirt &&
                        mr != null &&
                        mr.Name == "set_Item" &&
                        cIns[i - 3].OpCode == OpCodes.Ldsfld &&
                        fr != null &&
                        (fr.Name == "s_GuideTypeToLoadingPngDict" || fr.Name == "s_NextLoadingPngDict"))
                    {
                        AssertNoExternalBranchTargetsRange(uiConstCtor, i - 3, i);
                        for (int k = i - 3; k <= i; k++)
                        {
                            cIns[k].OpCode = OpCodes.Nop;
                            cIns[k].Operand = null;
                        }
                        strippedDictSets++;
                    }
                }
                if (strippedDictSets != 6)
                {
                    throw new InvalidOperationException("Expected 6 xinshou_loading dictionary entries in Moba.UIGlobalConstant::.ctor, stripped " + strippedDictSets);
                }
            }

            TypeDefinition loadingType = RequireType(mod, "LoadingCtrl");
            MethodReference onLoadingAwake = ImportHook(mod, hooksType, "OnLoadingCtrlAwake", 1);
            MethodReference onLoadingOnShow = ImportHook(mod, hooksType, "OnLoadingCtrlOnShow", 1);

            // 2. Hook LoadingCtrl::Awake() entry
            MethodDefinition awakeMd = RequireMethod(loadingType, "Awake", 0);
            PrependVoidCall(awakeMd, onLoadingAwake, Instruction.Create(OpCodes.Ldarg_0));

            // 3. Pure-IL seal on LoadingCtrl::OnShow(object): eliminate BOTH synchronous xinshou_loading load branches
            //    (Guide branch + 7-day dwCreateTime <= 604800s promo ad branch) BEFORE OnLoadingCtrlOnShow runs at ret,
            //    so Resources.Load("UITexture/xinshou_loading01..03") executes 0 times and flashes for 0 frames.
            MethodDefinition onShowMd = RequireMethod(loadingType, "OnShow", 1);
            ExpandShortBranches(onShowMd.Body);
            {
                var sIns = onShowMd.Body.Instructions;

                // 3a. Guide branch: `ldarg.0; ldloc.2; stfld m_xinShouBgTextureName; ldarg.0; ldc.r4 3f; stfld m_xinShouBgTimer; ldarg.0; ldloc.2; call setBGTexture`
                bool strippedGuideAd = false;
                for (int i = 0; i + 8 < sIns.Count; i++)
                {
                    FieldReference fr1 = sIns[i + 2].Operand as FieldReference;
                    FieldReference fr2 = sIns[i + 5].Operand as FieldReference;
                    MethodReference mr3 = sIns[i + 8].Operand as MethodReference;
                    if (sIns[i].OpCode == OpCodes.Ldarg_0 &&
                        sIns[i + 1].OpCode == OpCodes.Ldloc_2 &&
                        sIns[i + 2].OpCode == OpCodes.Stfld && fr1 != null && fr1.Name == "m_xinShouBgTextureName" &&
                        sIns[i + 3].OpCode == OpCodes.Ldarg_0 &&
                        sIns[i + 4].OpCode == OpCodes.Ldc_R4 &&
                        sIns[i + 5].OpCode == OpCodes.Stfld && fr2 != null && fr2.Name == "m_xinShouBgTimer" &&
                        sIns[i + 6].OpCode == OpCodes.Ldarg_0 &&
                        sIns[i + 7].OpCode == OpCodes.Ldloc_2 &&
                        sIns[i + 8].OpCode == OpCodes.Call && mr3 != null && mr3.Name == "setBGTexture")
                    {
                        AssertNoExternalBranchTargetsRange(onShowMd, i, i + 8);
                        for (int k = i; k <= i + 8; k++)
                        {
                            sIns[k].OpCode = OpCodes.Nop;
                            sIns[k].Operand = null;
                        }
                        strippedGuideAd = true;
                        break;
                    }
                }
                if (!strippedGuideAd)
                {
                    throw new InvalidOperationException("Expected Guide xinshou_loading block not found in LoadingCtrl::OnShow");
                }

                // 3b. 7-day promo ad branch (`bool flag = false` .. `call setBGTexture; br ret` right before `this.SetBg(V_3)`)
                int promoStart = -1;
                int promoEnd = -1;
                for (int i = 0; i + 4 < sIns.Count; i++)
                {
                    MethodReference mr = sIns[i + 2].Operand as MethodReference;
                    if (sIns[i].OpCode == OpCodes.Ldc_I4_0 &&
                        sIns[i + 1].OpCode == OpCodes.Stloc_S &&
                        sIns[i + 2].OpCode == OpCodes.Call && mr != null && mr.Name == "get_playerBase")
                    {
                        promoStart = i;
                        break;
                    }
                }
                for (int i = Math.Max(0, promoStart); i + 3 < sIns.Count; i++)
                {
                    MethodReference mrSetBg = sIns[i + 3].Operand as MethodReference;
                    if (sIns[i].OpCode == OpCodes.Br &&
                        sIns[i + 1].OpCode == OpCodes.Ldarg_0 &&
                        sIns[i + 2].OpCode == OpCodes.Ldloc_3 &&
                        sIns[i + 3].OpCode == OpCodes.Call && mrSetBg != null && mrSetBg.Name == "SetBg")
                    {
                        promoEnd = i;
                        break;
                    }
                }
                if (promoStart < 0 || promoEnd < promoStart)
                {
                    throw new InvalidOperationException("Expected 7-day xinshou_loading02 promo branch not found in LoadingCtrl::OnShow");
                }
                AssertNoExternalBranchTargetsRange(onShowMd, promoStart, promoEnd);
                for (int k = promoStart; k <= promoEnd; k++)
                {
                    sIns[k].OpCode = OpCodes.Nop;
                    sIns[k].Operand = null;
                }
            }
            InsertBeforeEveryRet(
                onShowMd,
                onLoadingOnShow,
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            // 3c. Full-bleed 20:9/21:9 fallback for match loading screens whose prefab background UITextures
            //     may be smaller than WidescreenSafe55::AdaptWidget's 1136x640 threshold (e.g. 1024x512).
            MethodReference ensureLoadingChildren = ImportHook(mod, hooksType, "EnsureFullBleedLoadingChildren", 1);
            foreach (string loadingCtrlName in new string[] { "PVP5V5LoadingUICtrl", "PVP3V3LoadingUICtrl", "PVCLoadingCtrl" })
            {
                TypeDefinition ctrlType = RequireType(mod, loadingCtrlName);
                InsertBeforeEveryRet(
                    RequireMethod(ctrlType, "OnShow", 1),
                    ensureLoadingChildren,
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                );
            }

            // 4. Eliminate 3-second ad rotation timer & coroutine (`Update`, `LoadingPngOutFinishEnterAnimation`, `<LoadingNextBgPng>::MoveNext`)
            foreach (string voidMethodName in new string[] { "Update", "LoadingPngOutFinishEnterAnimation" })
            {
                MethodDefinition vMd = RequireMethod(loadingType, voidMethodName, 0);
                vMd.Body.Variables.Clear();
                vMd.Body.ExceptionHandlers.Clear();
                vMd.Body.InitLocals = false;
                vMd.Body.Instructions.Clear();
                vMd.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
            }
            int disabledCoroutines = 0;
            foreach (TypeDefinition nt in loadingType.NestedTypes)
            {
                if (nt.Name.StartsWith("<LoadingNextBgPng>"))
                {
                    MethodDefinition moveNext = RequireMethod(nt, "MoveNext", 0);
                    moveNext.Body.Variables.Clear();
                    moveNext.Body.ExceptionHandlers.Clear();
                    moveNext.Body.InitLocals = false;
                    moveNext.Body.Instructions.Clear();
                    ILProcessor cil = moveNext.Body.GetILProcessor();
                    cil.Append(cil.Create(OpCodes.Ldc_I4_0));
                    cil.Append(cil.Create(OpCodes.Ret));
                    disabledCoroutines++;
                }
            }
            if (disabledCoroutines < 1)
            {
                throw new InvalidOperationException("Expected <LoadingNextBgPng> coroutine nested type not found in LoadingCtrl");
            }

            // 5. Defense-in-depth Unity 2.0 entry guard on LoadingCtrl::setBGTexture(string): block null/empty or "xinshou_loading"
            MethodReference strIsNullOrEmptyRef;
            MethodReference strIndexOfRef;
            string unityMscorlibPath = Path.Combine(managedDir, "mscorlib.dll");
            using (AssemblyDefinition mscorlibAsm = AssemblyDefinition.ReadAssembly(unityMscorlibPath, new ReaderParameters { InMemory = true }))
            {
                TypeDefinition strTd = RequireType(mscorlibAsm.MainModule, "System.String");
                MethodDefinition isNullOrEmptyMd = RequireMethodByFirstParam(strTd, "IsNullOrEmpty", 1, "System.String");
                MethodDefinition indexOfStrMd = RequireMethodByFirstParam(strTd, "IndexOf", 1, "System.String");
                strIsNullOrEmptyRef = mod.ImportReference(isNullOrEmptyMd);
                strIndexOfRef = mod.ImportReference(indexOfStrMd);
            }
            MethodDefinition setBgTexMd = RequireMethod(loadingType, "setBGTexture", 1);
            ExpandShortBranches(setBgTexMd.Body);
            {
                ILProcessor bil = setBgTexMd.Body.GetILProcessor();
                Instruction origFirst = setBgTexMd.Body.Instructions[0];
                Instruction retGuard = bil.Create(OpCodes.Ret);
                bil.InsertBefore(origFirst, bil.Create(OpCodes.Ldarg_1));
                bil.InsertBefore(origFirst, bil.Create(OpCodes.Call, strIsNullOrEmptyRef));
                bil.InsertBefore(origFirst, bil.Create(OpCodes.Brtrue, retGuard));
                bil.InsertBefore(origFirst, bil.Create(OpCodes.Ldarg_1));
                bil.InsertBefore(origFirst, bil.Create(OpCodes.Ldstr, "xinshou_loading"));
                bil.InsertBefore(origFirst, bil.Create(OpCodes.Callvirt, strIndexOfRef));
                bil.InsertBefore(origFirst, bil.Create(OpCodes.Ldc_I4_0));
                bil.InsertBefore(origFirst, bil.Create(OpCodes.Blt, origFirst));
                bil.InsertBefore(origFirst, retGuard);
            }

            // 6. Pure-IL root fix in MAMI.TransAction/<LoadScene>::MoveNext:
            //    In offline/LAN mode LoginLogic.GetLoginStatus() is not LoginSuccess; if ChangeScene(Mainmenu)
            //    ever runs when currentSceneType != SceneType.Battle (e.g. re-entry or abort from MobaEntry),
            //    LoadScene silently skipped PreLoadMenuScene() and left "Loading" stuck on screen forever.
            {
                TypeDefinition taType = RequireType(mod, "MAMI.TransAction");
                int patchedLoadScene = 0;
                foreach (TypeDefinition nt in taType.NestedTypes)
                {
                    if (!nt.Name.StartsWith("<LoadScene>")) continue;
                    MethodDefinition moveNextMd = RequireMethod(nt, "MoveNext", 0);
                    ExpandShortBranches(moveNextMd.Body);
                    var lIns = moveNextMd.Body.Instructions;
                    for (int i = 0; i + 11 < lIns.Count; i++)
                    {
                        FieldReference frThis1 = lIns[i + 1].Operand as FieldReference;
                        FieldReference frCurScene = lIns[i + 2].Operand as FieldReference;
                        MethodReference mrPreLoad = lIns[i + 11].Operand as MethodReference;
                        if (lIns[i].OpCode == OpCodes.Ldarg_0 &&
                            lIns[i + 1].OpCode == OpCodes.Ldfld && frThis1 != null && frThis1.Name == "<>f__this" &&
                            lIns[i + 2].OpCode == OpCodes.Ldfld && frCurScene != null && frCurScene.Name == "currentSceneType" &&
                            lIns[i + 3].OpCode == OpCodes.Ldc_I4_2 &&
                            (lIns[i + 4].OpCode == OpCodes.Bne_Un || lIns[i + 4].OpCode == OpCodes.Bne_Un_S) &&
                            lIns[i + 11].OpCode == OpCodes.Call && mrPreLoad != null && mrPreLoad.Name == "PreLoadMenuScene")
                        {
                            // Keep instruction i as the branch target of LoginStatus!=LoginSuccess;
                            // verify no branch targets interior instructions i+1..i+4, then NOP i..i+4.
                            AssertNoExternalBranchTargetsRange(moveNextMd, i + 1, i + 4);
                            for (int k = i; k <= i + 4; k++)
                            {
                                lIns[k].OpCode = OpCodes.Nop;
                                lIns[k].Operand = null;
                            }
                            patchedLoadScene++;
                            break;
                        }
                    }
                }
                if (patchedLoadScene != 1)
                {
                    throw new InvalidOperationException("Expected 1 offline currentSceneType==Battle gate in MAMI.TransAction/<LoadScene>::MoveNext, patched " + patchedLoadScene);
                }
            }

            Console.WriteLine("[WemobaPatcher] Applied Clean Built-In Loading Artwork (4-layer pure-IL zero-frame xinshou_loading01..03 seal + 6 clean 1024x512 artworks + 21:9 full-bleed + TransAction LoadScene Mainmenu unstick fix).");
        }

                // ---------------- Feature K: Clean Lobby World Chat (Eliminate All Bot Dialogues, Keep User Notice Only) ----------------
        private static void ApplyFeatureKCleanLobbyWorldChat(ModuleDefinition mod, TypeDefinition hooksType)
                {
                    // 1. Pure-IL root elimination of GodxWorldChatLocal fake bot generator & logcat spam
                    TypeDefinition botChatType = RequireType(mod, "GodxWorldChatLocal");
                    SetReturnVoid(RequireMethod(botChatType, "Tick", 1));
                    SetReturnVoid(RequireMethod(botChatType, "Reset", 1));
                    SetReturnVoid(RequireMethod(botChatType, "Emit", 2));
                    SetReturnVoid(RequireMethod(botChatType, "BuildPeople", 0));
                    SetReturnVoid(RequireMethod(botChatType, "BeginScene", 0));

                    MethodDefinition tryWorldSendMd = RequireMethod(botChatType, "TryWorldSend", 3);
                    ExpandShortBranches(tryWorldSendMd.Body);
                    int strippedTrySendLogs = 0;
                    foreach (Instruction ins in tryWorldSendMd.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                        {
                            MethodReference mr = ins.Operand as MethodReference;
                            if (mr != null &&
                                mr.DeclaringType != null &&
                                mr.DeclaringType.FullName == "UnityEngine.Debug" &&
                                mr.Name == "Log" &&
                                mr.Parameters.Count == 1 &&
                                mr.ReturnType.FullName == "System.Void")
                            {
                                ins.OpCode = OpCodes.Pop;
                                ins.Operand = null;
                                strippedTrySendLogs++;
                            }
                        }
                    }
                    if (strippedTrySendLogs != 1)
                    {
                        throw new InvalidOperationException("Expected 1 Debug::Log site in GodxWorldChatLocal::TryWorldSend, stripped " + strippedTrySendLogs);
                    }

                    // 2. Eliminate per-frame GodxWorldChatLocal::Tick polling in FChatMiniPanel::Update & FChatPanel::Update
                    TypeDefinition miniPanelType = RequireType(mod, "FChatMiniPanel");
                    TypeDefinition chatPanelType = RequireType(mod, "FChatPanel");
                    SetReturnVoid(RequireMethod(miniPanelType, "Update", 0));
                    SetReturnVoid(RequireMethod(chatPanelType, "Update", 0));

                    // 3. Defense-in-depth runtime filter & persistent user notice seeding across All(0) + World(1) + System(4)
                    TypeDefinition chatMgrType = RequireType(mod, "FChatMgr");
                    MethodReference ensureNoticeRef = ImportHook(mod, hooksType, "EnsureCleanLobbyWorldChatNotice", 1);

                    MethodDefinition welcomeMd = RequireMethod(chatMgrType, "ShowSystemWelcom", 0);
                    welcomeMd.Body.Variables.Clear();
                    welcomeMd.Body.ExceptionHandlers.Clear();
                    welcomeMd.Body.InitLocals = false;
                    welcomeMd.Body.Instructions.Clear();
                    {
                        ILProcessor wil = welcomeMd.Body.GetILProcessor();
                        wil.Append(wil.Create(OpCodes.Ldarg_0));
                        wil.Append(wil.Create(OpCodes.Call, ensureNoticeRef));
                        wil.Append(wil.Create(OpCodes.Ret));
                    }

                    PrependBoolInterceptVoid(
                        RequireMethod(chatMgrType, "addChatInfo", 2),
                        ImportHook(mod, hooksType, "ShouldBlockLobbyWorldBotChat", 2),
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldarg_1)
                    );

                    InsertBeforeEveryRet(
                        RequireMethod(chatMgrType, "Init", 0),
                        ensureNoticeRef,
                        il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                    );
                    InsertBeforeEveryRet(
                        RequireMethod(chatMgrType, "OnLogin", 0),
                        ensureNoticeRef,
                        il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                    );

                    PrependVoidCall(
                        RequireMethod(miniPanelType, "OnEnable", 0),
                        ImportHook(mod, hooksType, "OnChatMiniPanelEnable", 1),
                        Instruction.Create(OpCodes.Ldarg_0)
                    );
                    PrependVoidCall(
                        RequireMethod(chatPanelType, "OnShow", 1),
                        ImportHook(mod, hooksType, "OnChatPanelShowPre", 1),
                        Instruction.Create(OpCodes.Ldarg_0)
                    );

                    Console.WriteLine("[WemobaPatcher] Applied Clean Lobby World Chat (GodxWorldChatLocal Tick/Reset/Emit/BuildPeople/BeginScene -> ret, FChatMiniPanel/FChatPanel Update -> ret, All+World+System notice persistence).");
                }

        // ---------------- Feature L: Package 1 Online Lockstep Desync Root Elimination (ROOT-1..7), Target/Tower Switch & Blank Settlement Guards ----------------

        private static int ReplaceIsPlayerCallsInMethod(MethodDefinition md, MethodReference replacementHook)
        {
            ExpandShortBranches(md.Body);
            int count = 0;
            foreach (Instruction ins in md.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Call)
                {
                    MethodReference mr = ins.Operand as MethodReference;
                    if (mr != null &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "Moba.BattleUitls" &&
                        string.Equals(mr.Name, "isPlayer", StringComparison.OrdinalIgnoreCase) &&
                        mr.Parameters.Count == 1)
                    {
                        ins.Operand = replacementHook;
                        count++;
                    }
                }
            }
            return count;
        }

        private static int ReplaceIsSwitchByDistFieldReadsInType(TypeDefinition td, MethodReference getSwitchByDistHook)
        {
            int count = 0;
            foreach (MethodDefinition md in td.Methods)
            {
                if (!md.HasBody) continue;
                bool expanded = false;
                foreach (Instruction ins in md.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Ldfld)
                    {
                        FieldReference fr = ins.Operand as FieldReference;
                        if (fr != null &&
                            fr.Name == "isSwitchByDist" &&
                            fr.DeclaringType != null &&
                            fr.DeclaringType.Name == "SkillHandlerMgr")
                        {
                            if (!expanded)
                            {
                                ExpandShortBranches(md.Body);
                                expanded = true;
                            }
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = getSwitchByDistHook;
                            count++;
                        }
                    }
                }
            }
            return count;
        }

        private static int GuardAimNoTargetTipsInOperationMethod(MethodDefinition md, FieldReference ownerField, MethodReference ownerTipHook)
        {
            ExpandShortBranches(md.Body);
            ILProcessor il = md.Body.GetILProcessor();
            List<Instruction> targets = new List<Instruction>();
            foreach (Instruction ins in md.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Call)
                {
                    MethodReference mr = ins.Operand as MethodReference;
                    if (mr != null &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.Name == "TipsMgr" &&
                        mr.Name == "ShowTransParentTips" &&
                        mr.Parameters.Count == 5)
                    {
                        targets.Add(ins);
                    }
                }
            }
            foreach (Instruction callIns in targets)
            {
                il.InsertBefore(callIns, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(callIns, il.Create(OpCodes.Ldfld, ownerField));
                callIns.Operand = ownerTipHook;
            }
            return targets.Count;
        }

        private static int ReplaceNullCanBeSelectWithArg0(MethodDefinition md)
        {
            ExpandShortBranches(md.Body);
            var ins = md.Body.Instructions;
            int count = 0;
            for (int i = 1; i < ins.Count; i++)
            {
                if ((ins[i].OpCode == OpCodes.Callvirt || ins[i].OpCode == OpCodes.Call) &&
                    ins[i - 1].OpCode == OpCodes.Ldnull)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (mr != null &&
                        mr.Name == "CanBeSelect" &&
                        mr.Parameters.Count == 1 &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "Moba.BattleActor")
                    {
                        ins[i - 1].OpCode = OpCodes.Ldarg_0;
                        ins[i - 1].Operand = null;
                        count++;
                    }
                }
            }
            return count;
        }

        private static void PrependArg1Sanitizer(MethodDefinition md, MethodReference sanitizerHook)
        {
            if (md.IsStatic)
            {
                throw new InvalidOperationException("PrependArg1Sanitizer requires instance method: " + md.FullName);
            }
            if (md.Parameters.Count < 1)
            {
                throw new InvalidOperationException("Expected at least 1 parameter on " + md.FullName);
            }
            ParameterDefinition p0 = md.Parameters[0];
            ExpandShortBranches(md.Body);
            ILProcessor il = md.Body.GetILProcessor();
            Instruction origFirst = md.Body.Instructions[0];
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, sanitizerHook));
            il.InsertBefore(origFirst, il.Create(OpCodes.Starg, p0));
        }

        private static void ApplyOnlineLockstepDesyncAndTargetFixes(ModuleDefinition mod, TypeDefinition hooksType)
        {
            MethodReference isOnlineMatch = ImportHook(mod, hooksType, "IsOnlineMatch", 0);
            MethodReference isHumanOpActor = ImportHook(mod, hooksType, "IsHumanControlledOperationActor", 1);
            MethodReference shouldMeshAdjust = ImportHook(mod, hooksType, "ShouldApplyMoveMeshAdjust", 1);
            MethodReference getSwitchByDist = ImportHook(mod, hooksType, "GetEffectiveIsSwitchByDist", 1);
            MethodReference normalizePlayerOp = ImportHook(mod, hooksType, "NormalizeOnlinePlayerOperation", 1);
            MethodReference showAimTipOwnerOnly = ImportHook(mod, hooksType, "ShowAimTipForOwnerOnly", 6);

            // 1. ROOT-1: Symmetric remote human skill/attack aiming (PlayerOperation / AreaOperation / OperationMgr / SkillHandlerMgr)
            TypeDefinition playerOpType = RequireType(mod, "Moba.PlayerOperation");
            TypeDefinition areaOpType = RequireType(mod, "Moba.AreaOperation");
            FieldDefinition opOwnerFd = RequireField(playerOpType, "owner");

            MethodDefinition playerSetCurAim = RequireMethod(playerOpType, "SetCurAim", 0);
            MethodDefinition areaSetCurAim = RequireMethod(areaOpType, "SetCurAim", 0);
            MethodDefinition playerGetTargetPos = RequireMethod(playerOpType, "GetTargetPos", 0);

            if (ReplaceIsPlayerCallsInMethod(playerSetCurAim, isHumanOpActor) != 1)
            {
                throw new InvalidOperationException("Expected 1 BattleUitls::isPlayer in Moba.PlayerOperation::SetCurAim");
            }
            if (ReplaceIsPlayerCallsInMethod(areaSetCurAim, isHumanOpActor) != 1)
            {
                throw new InvalidOperationException("Expected 1 BattleUitls::isPlayer in Moba.AreaOperation::SetCurAim");
            }
            if (ReplaceIsPlayerCallsInMethod(playerGetTargetPos, isHumanOpActor) != 1)
            {
                throw new InvalidOperationException("Expected 1 BattleUitls::isPlayer in Moba.PlayerOperation::GetTargetPos");
            }

            if (GuardAimNoTargetTipsInOperationMethod(playerSetCurAim, opOwnerFd, showAimTipOwnerOnly) != 1)
            {
                throw new InvalidOperationException("Expected 1 ShowTransParentTips in Moba.PlayerOperation::SetCurAim");
            }
            if (GuardAimNoTargetTipsInOperationMethod(areaSetCurAim, opOwnerFd, showAimTipOwnerOnly) != 1)
            {
                throw new InvalidOperationException("Expected 1 ShowTransParentTips in Moba.AreaOperation::SetCurAim");
            }
            MethodDefinition playerAutoCastAim = RequireMethod(playerOpType, "AutoCastAim", 0);
            MethodDefinition playerTargetPrecond = RequireMethod(playerOpType, "TargetPreconditon", 0);
            if (GuardAimNoTargetTipsInOperationMethod(playerAutoCastAim, opOwnerFd, showAimTipOwnerOnly) != 1)
            {
                throw new InvalidOperationException("Expected 1 ShowTransParentTips in Moba.PlayerOperation::AutoCastAim");
            }
            if (GuardAimNoTargetTipsInOperationMethod(playerTargetPrecond, opOwnerFd, showAimTipOwnerOnly) != 2)
            {
                throw new InvalidOperationException("Expected 2 ShowTransParentTips in Moba.PlayerOperation::TargetPreconditon");
            }

            TypeDefinition hudRootType = RequireType(mod, "HUDRoot");
            MethodReference skipNonOwnerBuffPopup25 = ImportHook(mod, hooksType, "ShouldSkipNonOwnerBuffPopup25", 2);
            PrependBoolInterceptVoid(
                RequireMethod(hudRootType, "ShowBuffTypeInteval", 3),
                skipNonOwnerBuffPopup25,
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_2)
            );
            PrependBoolInterceptVoid(
                RequireMethod(hudRootType, "ShowBuffType", 2),
                skipNonOwnerBuffPopup25,
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_2)
            );

            TypeDefinition pickerType = RequireType(mod, "Moba.BattleActorPicker");
            int opSwitchReads = ReplaceIsSwitchByDistFieldReadsInType(playerOpType, getSwitchByDist);
            int pickerSwitchReads = ReplaceIsSwitchByDistFieldReadsInType(pickerType, getSwitchByDist);
            if (opSwitchReads != 3 || pickerSwitchReads != 1)
            {
                throw new InvalidOperationException("Unexpected isSwitchByDist site counts (PlayerOperation=" + opSwitchReads + ", BattleActorPicker=" + pickerSwitchReads + ")");
            }

            TypeDefinition opMgrType = RequireType(mod, "Moba.OperationMgr");
            MethodDefinition getOpMd = RequireMethodByFirstParam(opMgrType, "GetOperation", 2, "Moba.Skill.MobaSkill");
            InsertBeforeEveryRet(
                getOpMd,
                normalizePlayerOp,
                il => new Instruction[] { il.Create(OpCodes.Dup) }
            );

            // 2. ROOT-3 & ROOT-5: Seal remote human AI auto-combat resurrection & 5 asymmetric local leaks
            // (Moba.AISystem::SetSeekNormalFlags is sealed by [P0-Boss-3] ShouldRunSetSeekNormalFlags in ApplyStageAZeroDesyncRootFixes)
            TypeDefinition aiSysType = RequireType(mod, "Moba.AISystem");

            PrependBoolInterceptVoid(
                RequireMethod(aiSysType, "SetAutoFlag", 2),
                ImportHook(mod, hooksType, "ShouldBlockOnlineHumanAutoFlag", 3),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_2)
            );

            MethodDefinition movingSkillDoMoving = RequireMethod(RequireType(mod, "Moba.BevActionMovingSkill"), "_DoMoving", 1);
            if (ReplaceIsPlayerCallsInMethod(movingSkillDoMoving, shouldMeshAdjust) != 1)
            {
                throw new InvalidOperationException("Expected 1 BattleUitls::isPlayer in Moba.BevActionMovingSkill::_DoMoving");
            }

            MethodDefinition aloneScanerTick = RequireMethod(RequireType(mod, "MAMI_Logic.AloneScanerEffect"), "FrameTick", 1);
            if (ReplaceIsPlayerCallsInMethod(aloneScanerTick, ImportHook(mod, hooksType, "ShouldRunAloneScanerEffect", 1)) != 1)
            {
                throw new InvalidOperationException("Expected 1 BattleUitls::isPlayer in MAMI_Logic.AloneScanerEffect::FrameTick");
            }

            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.ActorAIHeroFoundtion"), "OnFixedUpdate", 0),
                ImportHook(mod, hooksType, "ShouldSkipOnlineHeroAIFoundation", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            MethodDefinition bevMovingDoEnter = RequireMethod(RequireType(mod, "Moba.BevActionMoving"), "_DoEnter", 1);
            if (ReplaceIsPlayerCallsInMethod(bevMovingDoEnter, isHumanOpActor) != 1)
            {
                throw new InvalidOperationException("Expected 1 BattleUitls::isPlayer in Moba.BevActionMoving::_DoEnter");
            }

            MethodDefinition cmdMoveForwardMd = RequireMethod(aiSysType, "CmdMoveForward", 1);
            ExpandShortBranches(cmdMoveForwardMd.Body);
            {
                MethodReference updateDownMovedHook = ImportHook(mod, hooksType, "OnCmdMoveForwardUpdateDownMoved", 1);
                var cIns = cmdMoveForwardMd.Body.Instructions;
                bool patchedDownMoved = false;
                for (int i = 0; i + 5 < cIns.Count; i++)
                {
                    FieldReference f1 = cIns[i + 1].Operand as FieldReference;
                    FieldReference f5 = cIns[i + 5].Operand as FieldReference;
                    if (cIns[i].OpCode == OpCodes.Call &&
                        cIns[i + 1].OpCode == OpCodes.Ldfld && f1 != null && f1.Name == "isAreaFingerDown" &&
                        cIns[i + 2].OpCode == OpCodes.Brfalse &&
                        cIns[i + 3].OpCode == OpCodes.Call &&
                        cIns[i + 4].OpCode == OpCodes.Ldc_I4_1 &&
                        cIns[i + 5].OpCode == OpCodes.Stfld && f5 != null && f5.Name == "isDownMoved")
                    {
                        AssertNoExternalBranchTargetsRange(cmdMoveForwardMd, i + 1, i + 5);
                        cIns[i].OpCode = OpCodes.Ldarg_0;
                        cIns[i].Operand = null;
                        cIns[i + 1].OpCode = OpCodes.Call;
                        cIns[i + 1].Operand = updateDownMovedHook;
                        for (int k = i + 2; k <= i + 5; k++)
                        {
                            cIns[k].OpCode = OpCodes.Nop;
                            cIns[k].Operand = null;
                        }
                        patchedDownMoved = true;
                        break;
                    }
                }
                if (!patchedDownMoved)
                {
                    throw new InvalidOperationException("Expected isAreaFingerDown -> isDownMoved block not found in Moba.AISystem::CmdMoveForward");
                }
            }

            // 3. ROOT-2: Deterministic logic-frame BattleTimer (0 wall-clock Time.time desync, exact frame-120 OpenDoor & gold catch-up)
            TypeDefinition timerType = RequireType(mod, "Moba.BattleTimer");
            PrependBoolInterceptVoid(
                RequireMethod(timerType, "Update", 0),
                ImportHook(mod, hooksType, "InterceptOnlineBattleTimerUpdate", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            PrependBoolInterceptVoid(RequireMethod(timerType, "ReSetStartTime", 1), isOnlineMatch);
            PrependBoolInterceptVoid(RequireMethod(timerType, "ServerTimeCallBack", 0), isOnlineMatch);

            // 4. ROOT-6 + Target-Switch / Defense-Tower-Switch Full-Chain Fixes
            TypeDefinition mediatorType = RequireType(mod, "Mediator");
            PrependBoolInterceptVoid(
                RequireMethod(mediatorType, "CreateLockInput", 1),
                ImportHook(mod, hooksType, "InterceptOnlineCreateLockInput", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependBoolInterceptVoid(
                RequireMethod(mediatorType, "CreatePickInput", 1),
                ImportHook(mod, hooksType, "InterceptOnlineCreatePickInput", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            MethodDefinition convertTargetTypeMd = RequireMethod(pickerType, "ConvertActorType2TargetType", 1);
            MethodReference convertHookRef = ImportHook(mod, hooksType, "ConvertActorTypeToTargetSelectType", 1);
            convertTargetTypeMd.Body.Variables.Clear();
            convertTargetTypeMd.Body.ExceptionHandlers.Clear();
            convertTargetTypeMd.Body.InitLocals = false;
            convertTargetTypeMd.Body.Instructions.Clear();
            {
                ILProcessor cil = convertTargetTypeMd.Body.GetILProcessor();
                cil.Append(cil.Create(OpCodes.Ldarg_0));
                cil.Append(cil.Create(OpCodes.Call, convertHookRef));
                cil.Append(cil.Create(OpCodes.Ret));
            }

            MethodDefinition setTargetMd = RequireMethod(pickerType, "SetTarget", 3);
            MethodDefinition resetTargetListMd = RequireMethod(pickerType, "ResetTargetList", 2);
            MethodDefinition resetTargetListUsedMd = RequireMethod(pickerType, "ResetTargetListUsed", 2);

            int nullCanBeSelectFixed =
                ReplaceNullCanBeSelectWithArg0(setTargetMd) +
                ReplaceNullCanBeSelectWithArg0(resetTargetListMd) +
                ReplaceNullCanBeSelectWithArg0(resetTargetListUsedMd);
            if (nullCanBeSelectFixed < 3)
            {
                throw new InvalidOperationException("Expected at least 3 CanBeSelect(null) sites in BattleActorPicker, replaced " + nullCanBeSelectFixed);
            }

            PrependBoolInterceptVoid(
                setTargetMd,
                ImportHook(mod, hooksType, "ShouldRejectSetTarget", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            InsertBeforeEveryRet(
                resetTargetListMd,
                ImportHook(mod, hooksType, "OnPostResetTargetList", 2),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
            );

            MethodDefinition handlePickMd = RequireMethod(RequireType(mod, "Moba.BattleInputHander"), "HandlePick", 2);
            ExpandShortBranches(handlePickMd.Body);
            {
                MethodReference rejectPickHook = ImportHook(mod, hooksType, "ShouldRejectPickTarget", 2);
                MethodReference getCtrlActorRef = RequireMethod(RequireType(mod, "Moba.BattlePlayer"), "GetControlledActor", 0);
                var pIns = handlePickMd.Body.Instructions;
                ILProcessor pil = handlePickMd.Body.GetILProcessor();
                bool patchedHandlePick = false;
                for (int i = 5; i < pIns.Count; i++)
                {
                    MethodReference mr = pIns[i].Operand as MethodReference;
                    if (pIns[i].OpCode == OpCodes.Call &&
                        mr != null &&
                        mr.Name == "SetTarget" &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "Moba.BattleActorPicker" &&
                        pIns[i - 5].OpCode == OpCodes.Ldloc_0)
                    {
                        Instruction setTargetBlockStart = pIns[i - 5];
                        Instruction retIns = pIns[pIns.Count - 1];
                        if (retIns.OpCode != OpCodes.Ret)
                        {
                            throw new InvalidOperationException("Expected trailing ret in Moba.BattleInputHander::HandlePick");
                        }
                        Instruction pickGuardFirst = pil.Create(OpCodes.Ldloc_0);
                        pil.InsertBefore(setTargetBlockStart, pickGuardFirst);
                        RetargetBranches(handlePickMd.Body, setTargetBlockStart, pickGuardFirst);
                        pil.InsertBefore(setTargetBlockStart, pil.Create(OpCodes.Callvirt, getCtrlActorRef));
                        pil.InsertBefore(setTargetBlockStart, pil.Create(OpCodes.Ldloc_2));
                        pil.InsertBefore(setTargetBlockStart, pil.Create(OpCodes.Call, rejectPickHook));
                        pil.InsertBefore(setTargetBlockStart, pil.Create(OpCodes.Brtrue, retIns));
                        patchedHandlePick = true;
                        break;
                    }
                }
                if (!patchedHandlePick)
                {
                    throw new InvalidOperationException("Expected BattleActorPicker::SetTarget call block not found in Moba.BattleInputHander::HandlePick");
                }
            }

            MethodDefinition handleLockMd = RequireMethod(RequireType(mod, "Moba.BattleInputHander"), "HandleLock", 2);
            ExpandShortBranches(handleLockMd.Body);
            {
                MethodReference showNoNormalAttHook = ImportHook(mod, hooksType, "ShowNoNormalAttDebuffTipForOwnerOnly", 2);
                MethodReference getCtrlActorRef = RequireMethod(RequireType(mod, "Moba.BattlePlayer"), "GetControlledActor", 0);
                var hIns = handleLockMd.Body.Instructions;
                int patchedHandleLock = 0;
                for (int i = 11; i + 4 < hIns.Count; i++)
                {
                    MethodReference tipMr = hIns[i].Operand as MethodReference;
                    MethodReference sndMr = hIns[i + 4].Operand as MethodReference;
                    if (hIns[i].OpCode == OpCodes.Call &&
                        tipMr != null && tipMr.Name == "ShowTransParentTips" &&
                        tipMr.DeclaringType != null && tipMr.DeclaringType.Name == "TipsMgr" &&
                        hIns[i - 11].OpCode == OpCodes.Ldloc_3 &&
                        hIns[i + 2].OpCode == OpCodes.Ldstr && (hIns[i + 2].Operand as string) == "AudioEvent/General/Warn_4" &&
                        (hIns[i + 4].OpCode == OpCodes.Callvirt || hIns[i + 4].OpCode == OpCodes.Call) &&
                        sndMr != null && sndMr.Name == "OneSoundPlay")
                    {
                        AssertNoExternalBranchTargetsRange(handleLockMd, i - 10, i + 4);
                        hIns[i - 10].OpCode = OpCodes.Ldloc_0;
                        hIns[i - 10].Operand = null;
                        hIns[i - 9].OpCode = OpCodes.Callvirt;
                        hIns[i - 9].Operand = getCtrlActorRef;
                        hIns[i - 8].OpCode = OpCodes.Call;
                        hIns[i - 8].Operand = showNoNormalAttHook;
                        for (int k = i - 7; k <= i + 4; k++)
                        {
                            hIns[k].OpCode = OpCodes.Nop;
                            hIns[k].Operand = null;
                        }
                        patchedHandleLock++;
                    }
                }
                if (patchedHandleLock != 1)
                {
                    throw new InvalidOperationException("Expected 1 ShowTransParentTips + Warn_4 block in Moba.BattleInputHander::HandleLock, patched " + patchedHandleLock);
                }
            }

            // 5. ROOT-4: Blank Settlement Crash & Null BattleResult Defense-in-Depth
            TypeDefinition resultDataType = RequireType(mod, "Moba.ResultData");
            MethodReference ensureBattleResRef = ImportHook(mod, hooksType, "EnsureValidBattleResult", 1);
            PrependArg1Sanitizer(RequireMethod(resultDataType, "GetWinLoseResult", 1), ensureBattleResRef);
            PrependArg1Sanitizer(RequireMethod(resultDataType, "RefreshResult", 1), ensureBattleResRef);

            TypeDefinition resultFrameType = RequireType(mod, "ResultFrameCtrl");
            PrependArg1Sanitizer(
                RequireMethod(resultFrameType, "OnShow", 1),
                ImportHook(mod, hooksType, "EnsureValidResultFrameParam", 1)
            );

            Console.WriteLine("[WemobaPatcher] Applied Package 1 Online Lockstep Desync Root Elimination (ROOT-1..7), Target/Tower Switch Fixes & Blank Settlement Null-Safety Guards.");
        }

        private static int ReplaceTimeGetTimeCalls(MethodDefinition md, MethodReference detTimeHook)
        {
            ExpandShortBranches(md.Body);
            int replaced = 0;
            var ins = md.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Call)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (mr != null &&
                        mr.Name == "get_time" &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "UnityEngine.Time")
                    {
                        ins[i].Operand = detTimeHook;
                        replaced++;
                    }
                }
            }
            return replaced;
        }

        private static void ApplyStageAZeroDesyncRootFixes(ModuleDefinition mod, TypeDefinition hooksType)
        {
            ApplyRouteB(mod, hooksType);

            // Never allow ActorMovement::EnableNavAgent() to re-enable C++ NavMeshAgent in online matches
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "ActorMovement"), "EnableNavAgent", 0),
                ImportHook(mod, hooksType, "ShouldBlockOnlineNavMeshAgentEnable", 0)
            );

            // BattleActor::GetActorPosition() reads deterministic LogicTransform.position in online matches
            MethodDefinition getActorPosMd = RequireMethod(RequireType(mod, "Moba.BattleActor"), "GetActorPosition", 0);
            MethodReference getPosHook = ImportHook(mod, hooksType, "GetBattleActorPosition", 1);
            getActorPosMd.Body.Variables.Clear();
            getActorPosMd.Body.ExceptionHandlers.Clear();
            getActorPosMd.Body.InitLocals = false;
            getActorPosMd.Body.Instructions.Clear();
            {
                ILProcessor il = getActorPosMd.Body.GetILProcessor();
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Call, getPosHook));
                il.Append(il.Create(OpCodes.Ret));
            }

            // 2. P0-4: Remove NavMeshAgent + Time.deltaTime from Moba.Skill.LockMoveDir::OnFrameUpdate(long)
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.Skill.LockMoveDir"), "OnFrameUpdate", 1),
                ImportHook(mod, hooksType, "InterceptOnlineLockMoveDirFrameUpdate", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            // 2b. Live-Probe Desync Fix: Move PullBuffEffect (knockback/pull/push/dash) & HeroTrackMove
            //     from render Update(Time.deltaTime) into authoritative logic FrameTick / OnFrameUpdate!
            TypeDefinition pullBuffType = RequireType(mod, "MAMI_Logic.PullBuffEffect");
            PrependBoolInterceptVoid(
                RequireMethod(pullBuffType, "Update", 1),
                ImportHook(mod, hooksType, "InterceptOnlinePullBuffUpdate", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            InsertBeforeEveryRet(
                RequireMethod(pullBuffType, "FrameTick", 1),
                ImportHook(mod, hooksType, "OnOnlinePullBuffFrameTick", 2),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
            );

            TypeDefinition icons = RequireType(mod, "HeroHeadIconMgr");
            PrependBoolInterceptVoid(RequireMethod(icons, "OnFriendModeMove", 2),
                ImportHook(mod, hooksType, "PreviewChargeTarget", 3),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Ldarg_2));
            PrependVoidCall(RequireMethod(icons, "OnFriedModePressUp", 2),
                ImportHook(mod, hooksType, "ValidateChargeTarget", 2),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            PrependVoidCall(RequireMethod(icons, "ResetCameraToSelfPlayer", 0),
                ImportHook(mod, hooksType, "ClearChargePreview", 0));
            PrependBoolInterceptVoid(RequireMethod(RequireType(mod, "Moba.HeroIconOp.EnemyHeroIconContainer"),
                "FlushHeroHeadIcon", 2), ImportHook(mod, hooksType, "ReuseChargeCandidates", 3),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Ldarg_2));

            TypeDefinition heroTrackType = RequireType(mod, "Moba.Skill.HeroTrackMove");
            PrependVoidCall(RequireMethod(heroTrackType, "OnEnd", 0),
                ImportHook(mod, hooksType, "OnTrackEnd", 1), Instruction.Create(OpCodes.Ldarg_0));
            PrependBoolInterceptVoid(
                RequireMethod(heroTrackType, "OnGraphicUpate", 1),
                ImportHook(mod, hooksType, "InterceptOnlineHeroTrackMoveGraphicUpdate", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            InsertBeforeEveryRet(
                RequireMethod(heroTrackType, "OnFrameUpdate", 1),
                ImportHook(mod, hooksType, "OnOnlineHeroTrackMoveFrameUpdate", 2),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
            );

            // 3. P0-2: Route general heal skill 99901 (SkillJiaXue) through lockstep ExtCmdId.CAST_JIAXUE
            MethodDefinition onCastSkillMd = RequireMethod(RequireType(mod, "Moba.SkillManager"), "OnCastSkill", 1);
            ExpandShortBranches(onCastSkillMd.Body);
            {
                MethodReference dispatchHealHook = ImportHook(mod, hooksType, "DispatchSkillJiaXue", 1);
                int healReplaced = 0;
                var ins = onCastSkillMd.Body.Instructions;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Callvirt || ins[i].OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null &&
                            mr.Name == "SkillJiaXue" &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "MAMI_Logic.ActorBehavior")
                        {
                            ins[i].OpCode = OpCodes.Call;
                            ins[i].Operand = dispatchHealHook;
                            healReplaced++;
                        }
                    }
                }
                if (healReplaced != 1)
                {
                    throw new InvalidOperationException("Expected 1 ActorBehavior::SkillJiaXue call in SkillManager::OnCastSkill, replaced " + healReplaced);
                }
                // Flush summoner skills (Flash/Ignite/Sprint/Smite) immediately on press instead of waiting 16.7~33.3ms
                MethodReference flushInputsHook = ImportHook(mod, hooksType, "FlushOnlineDriverInputs", 0);
                ILProcessor flushIl = onCastSkillMd.Body.GetILProcessor();
                int appendFlushed = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Callvirt || ins[i].OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null &&
                            mr.Name == "Append" &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "Moba.BattleInputCollection")
                        {
                            flushIl.InsertAfter(ins[i], flushIl.Create(OpCodes.Call, flushInputsHook));
                            appendFlushed++;
                            i++;
                        }
                    }
                }
                if (appendFlushed < 1)
                {
                    throw new InvalidOperationException("Expected >=1 BattleInputCollection::Append in SkillManager::OnCastSkill, got " + appendFlushed);
                }
            }

            // 3b. Never let V::SetEffectClipLod clamp modern-device effect pool caps back down to 16/5 in 5v5/1913/1914
            MethodDefinition setEffectClipLodMd = FindMethod(RequireType(mod, "V"), "SetEffectClipLod", 1);
            if (setEffectClipLodMd != null)
            {
                InsertBeforeEveryRet(
                    setEffectClipLodMd,
                    ImportHook(mod, hooksType, "EnsureBattleEffectPoolCaps", 0),
                    il => new Instruction[0]
                );
            }

            // 4. P0-3: Replace wall-clock Time.time with deterministic logic seconds in kill/assist attribution
            MethodReference detTimeHook = ImportHook(mod, hooksType, "GetOnlineDeterministicBattleTimeSeconds", 0);
            int hitTimeReplaced = ReplaceTimeGetTimeCalls(
                RequireMethod(RequireType(mod, "Moba.BattleRecordSystem"), "OnActorHit", 3),
                detTimeHook
            );
            int dieTimeReplaced = ReplaceTimeGetTimeCalls(
                RequireMethod(RequireType(mod, "Moba.BattlePvcMobaRecordSystem"), "OnActorDie", 3),
                detTimeHook
            );
            if (hitTimeReplaced != 1 || dieTimeReplaced != 1)
            {
                throw new InvalidOperationException(
                    "Expected 1 Time::get_time in OnActorHit and 1 in OnActorDie, got " + hitTimeReplaced + " / " + dieTimeReplaced
                );
            }

            // 5. P0-5a: Symmetric ActorIsOwner::DoIsOwner() evaluation for gameplay skill-flow branches
            MethodDefinition doIsOwnerMd = RequireMethod(RequireType(mod, "Moba.Skill.ActorIsOwner"), "DoIsOwner", 0);
            ExpandShortBranches(doIsOwnerMd.Body);
            {
                MethodReference evalOwnerHook = ImportHook(mod, hooksType, "EvaluateActorIsOwnerSymmetrically", 1);
                var ins = doIsOwnerMd.Body.Instructions;
                ILProcessor il = doIsOwnerMd.Body.GetILProcessor();
                int ownerReplaced = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null &&
                            mr.Name == "isPlayer" &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "Moba.BattleUitls")
                        {
                            Instruction targetIns = ins[i];
                            il.InsertBefore(targetIns, il.Create(OpCodes.Pop));
                            il.InsertBefore(targetIns, il.Create(OpCodes.Ldarg_0));
                            targetIns.Operand = evalOwnerHook;
                            ownerReplaced++;
                            i += 2;
                        }
                    }
                }
                if (ownerReplaced != 1)
                {
                    throw new InvalidOperationException("Expected 1 BattleUitls::isPlayer in ActorIsOwner::DoIsOwner, replaced " + ownerReplaced);
                }
            }

            // 6. P0-5b: Symmetric HideController::FrameTick(int) grass/stealth UpdateVision for all heroes
            //    Injected right after validity/alive guards + GetOwnerControlledActor() stloc.0 and immediately BEFORE
            //    `if (this.sendAI)` (IL_0047), so online mode updates all teams symmetrically & clears sendAI=false.
            MethodDefinition hideTickMd = RequireMethod(RequireType(mod, "MAMI_Logic.HideController"), "FrameTick", 1);
            ExpandShortBranches(hideTickMd.Body);
            {
                MethodReference hideHook = ImportHook(mod, hooksType, "HandleOnlineHideControllerSendAI", 1);
                ILProcessor il = hideTickMd.Body.GetILProcessor();
                var hIns = hideTickMd.Body.Instructions;
                int hidePatched = 0;
                for (int i = 0; i + 3 < hIns.Count; i++)
                {
                    MethodReference mr = hIns[i].Operand as MethodReference;
                    FieldReference fr = hIns[i + 3].Operand as FieldReference;
                    if (hIns[i].OpCode == OpCodes.Call &&
                        mr != null &&
                        mr.Name == "GetOwnerControlledActor" &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "Moba.BattleUitls" &&
                        hIns[i + 1].OpCode == OpCodes.Stloc_0 &&
                        hIns[i + 2].OpCode == OpCodes.Ldarg_0 &&
                        hIns[i + 3].OpCode == OpCodes.Ldfld &&
                        fr != null &&
                        fr.Name == "sendAI")
                    {
                        Instruction sendAiCheckStart = hIns[i + 2];
                        Instruction callFirst = il.Create(OpCodes.Ldarg_0);
                        il.InsertBefore(sendAiCheckStart, callFirst);
                        RetargetBranches(hideTickMd.Body, sendAiCheckStart, callFirst);
                        il.InsertBefore(sendAiCheckStart, il.Create(OpCodes.Call, hideHook));
                        hidePatched++;
                        break;
                    }
                }
                if (hidePatched != 1)
                {
                    throw new InvalidOperationException("Expected GetOwnerControlledActor -> stloc.0 -> this.sendAI block in HideController::FrameTick, patched " + hidePatched);
                }
            }

            // 7. Fountain enemy target HUD / halo isolation (Audit #5 P1-4):
            //    Local & remote heroes 100% share ShouldRejectSetTarget + CanBeSelect(arg0) + LockTarget + curAim + LastSelAim;
            //    skip ONLY the 3 pure-UI blocks (ClickSelectedActor, BattleIndicator/HighLightTarget, Messenger.Broadcast("SelectTarget")).
            MethodDefinition setTargetMd = RequireMethod(RequireType(mod, "Moba.BattleActorPicker"), "SetTarget", 3);
            PatchSetTargetSkipNonLocalVisuals(
                setTargetMd,
                ImportHook(mod, hooksType, "ShouldSkipNonLocalSetTargetVisual", 1)
            );

            MethodReference ignoreSelectTarget = ImportHook(mod, hooksType, "ShouldIgnoreNonLocalSelectTarget", 1);
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "GamePlay"), "SelectTarget", 2),
                ignoreSelectTarget,
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "EnemyListCtrl"), "SelectTarget", 2),
                ignoreSelectTarget,
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "MAMI.MobaGamePlayData"), "SelectTarget", 2),
                ignoreSelectTarget,
                Instruction.Create(OpCodes.Ldarg_1)
            );
            TypeDefinition enemyItemType = RequireType(mod, "Moba.EnemyItem");
            PrependBoolInterceptVoid(
                RequireMethod(enemyItemType, "SelectActor", 0),
                ImportHook(mod, hooksType, "InterceptOnlineEnemyItemSelect", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            PrependVoidCall(
                RequireMethod(enemyItemType, "LateUpdate", 0),
                ImportHook(mod, hooksType, "OnPreEnemyItemLateUpdate", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            PrependBoolInterceptVoid(
                RequireMethod(enemyItemType, "UpdateLinkTarget", 0),
                ImportHook(mod, hooksType, "InterceptEnemyItemUpdateLinkTarget", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // [P0-Boss-1] Moba.BevActionSkill::IsNeedUseAITarget(Moba.BattleActor): eliminate 1v9 skill AI-target divergence
            {
                MethodDefinition isNeedAiTargetMd = RequireMethod(RequireType(mod, "Moba.BevActionSkill"), "IsNeedUseAITarget", 1);
                if (isNeedAiTargetMd.IsStatic || !isNeedAiTargetMd.HasThis ||
                    isNeedAiTargetMd.ReturnType.FullName != "System.Boolean" ||
                    isNeedAiTargetMd.Parameters[0].ParameterType.FullName != "Moba.BattleActor")
                {
                    throw new InvalidOperationException("Unexpected signature on Moba.BevActionSkill::IsNeedUseAITarget");
                }
                if (isNeedAiTargetMd.Body.HasExceptionHandlers)
                {
                    throw new InvalidOperationException("Unexpected exception handlers in Moba.BevActionSkill::IsNeedUseAITarget");
                }
                ExpandShortBranches(isNeedAiTargetMd.Body);
                var bIns = isNeedAiTargetMd.Body.Instructions;
                MethodReference getGameTypeRef = (bIns.Count >= 3 && bIns[0].OpCode == OpCodes.Call) ? (bIns[0].Operand as MethodReference) : null;
                if (getGameTypeRef == null || getGameTypeRef.Name != "get_gameType" ||
                    getGameTypeRef.DeclaringType == null || getGameTypeRef.DeclaringType.FullName != "Moba.MobaGameType" ||
                    bIns[1].OpCode != OpCodes.Ldc_I4_1 ||
                    bIns[2].OpCode != OpCodes.Bne_Un)
                {
                    throw new InvalidOperationException("Unexpected gameType prologue in Moba.BevActionSkill::IsNeedUseAITarget");
                }
                int autoBattleCalls = 0;
                int isPlayerCalls = 0;
                for (int i = 0; i < bIns.Count; i++)
                {
                    MethodReference mr = bIns[i].Operand as MethodReference;
                    if (mr != null && mr.Name == "IsAutoBattle" && mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.Battle")
                    {
                        autoBattleCalls++;
                    }
                    else if (mr != null && mr.Name == "isPlayer" && mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.BattleUitls")
                    {
                        isPlayerCalls++;
                    }
                }
                if (autoBattleCalls != 1 || isPlayerCalls != 1)
                {
                    throw new InvalidOperationException("Unexpected body calls in Moba.BevActionSkill::IsNeedUseAITarget (IsAutoBattle=" + autoBattleCalls + ", isPlayer=" + isPlayerCalls + ")");
                }

                MethodReference useAiTargetHook = ImportHook(mod, hooksType, "ShouldUseAITargetInBevActionSkill", 1);
                isNeedAiTargetMd.Body.Variables.Clear();
                bIns.Clear();
                Instruction retFalseLdc = Instruction.Create(OpCodes.Ldc_I4_0);
                bIns.Add(Instruction.Create(OpCodes.Call, getGameTypeRef));
                bIns.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                bIns.Add(Instruction.Create(OpCodes.Bne_Un, retFalseLdc));
                bIns.Add(Instruction.Create(OpCodes.Ldarg_1));
                bIns.Add(Instruction.Create(OpCodes.Call, useAiTargetHook));
                bIns.Add(Instruction.Create(OpCodes.Ret));
                bIns.Add(retFalseLdc);
                bIns.Add(Instruction.Create(OpCodes.Ret));
            }

            // [P0-Boss-2] Moba.PvcMobaPhase_Running::OnTimeOpenAI(Moba.Battle): eliminate asymmetric local-team sequential EnableAI
            {
                MethodDefinition onTimeOpenAIMd = RequireMethod(RequireType(mod, "Moba.PvcMobaPhase_Running"), "OnTimeOpenAI", 1);
                if (onTimeOpenAIMd.IsStatic || !onTimeOpenAIMd.HasThis ||
                    onTimeOpenAIMd.ReturnType.FullName != "System.Void" ||
                    onTimeOpenAIMd.Parameters[0].ParameterType.FullName != "Moba.Battle")
                {
                    throw new InvalidOperationException("Unexpected signature on Moba.PvcMobaPhase_Running::OnTimeOpenAI");
                }
                PrependBoolInterceptVoid(
                    onTimeOpenAIMd,
                    ImportHook(mod, hooksType, "InterceptOnlineOnTimeOpenAI", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1)
                );
            }

            // [P0-Boss-3] Moba.AISystem::SetSeekNormalFlags(Moba.Skill.MobaSkill): symmetric SEEKTARGET(3) clear across all human actors
            {
                TypeDefinition aiSysTd = RequireType(mod, "Moba.AISystem");
                FieldDefinition aiOwnerFd = RequireField(aiSysTd, "m_Owner");
                MethodDefinition setSeekFlagsMd = RequireMethod(aiSysTd, "SetSeekNormalFlags", 1);
                if (setSeekFlagsMd.IsStatic || !setSeekFlagsMd.HasThis ||
                    setSeekFlagsMd.ReturnType.FullName != "System.Void" ||
                    setSeekFlagsMd.Parameters[0].ParameterType.FullName != "Moba.Skill.MobaSkill")
                {
                    throw new InvalidOperationException("Unexpected signature on Moba.AISystem::SetSeekNormalFlags");
                }
                ExpandShortBranches(setSeekFlagsMd.Body);
                MethodReference shouldRunSeekHook = ImportHook(mod, hooksType, "ShouldRunSetSeekNormalFlags", 1);
                var sIns = setSeekFlagsMd.Body.Instructions;
                int seekGuardMatches = 0;
                for (int i = 0; i + 4 < sIns.Count; i++)
                {
                    MethodReference mr0 = (sIns[i].OpCode == OpCodes.Call) ? (sIns[i].Operand as MethodReference) : null;
                    FieldReference fr2 = (sIns[i + 2].OpCode == OpCodes.Ldfld) ? (sIns[i + 2].Operand as FieldReference) : null;
                    if (mr0 != null && mr0.Name == "GetOwnerControlledActor" &&
                        mr0.DeclaringType != null && mr0.DeclaringType.FullName == "Moba.BattleUitls" &&
                        sIns[i + 1].OpCode == OpCodes.Ldarg_0 &&
                        fr2 != null && fr2.Name == "m_Owner" &&
                        sIns[i + 3].OpCode == OpCodes.Beq &&
                        sIns[i + 4].OpCode == OpCodes.Ret)
                    {
                        AssertNoExternalBranchTargetsRange(setSeekFlagsMd, i + 1, i + 3);
                        sIns[i].OpCode = OpCodes.Ldarg_0;
                        sIns[i].Operand = null;
                        sIns[i + 1].OpCode = OpCodes.Ldfld;
                        sIns[i + 1].Operand = aiOwnerFd;
                        sIns[i + 2].OpCode = OpCodes.Call;
                        sIns[i + 2].Operand = shouldRunSeekHook;
                        sIns[i + 3].OpCode = OpCodes.Brtrue;
                        seekGuardMatches++;
                    }
                }
                if (seekGuardMatches != 1)
                {
                    throw new InvalidOperationException("Expected 1 GetOwnerControlledActor==m_Owner guard in Moba.AISystem::SetSeekNormalFlags, matched " + seekGuardMatches);
                }
            }

            // [P0-Boss-4] Moba.BattlePvcMobaRecordSystem::InitModifyAttribute(Moba.BattleActor): symmetric tower & minion attack ratio
            {
                MethodDefinition initModAttrMd = RequireMethod(RequireType(mod, "Moba.BattlePvcMobaRecordSystem"), "InitModifyAttribute", 1);
                if (initModAttrMd.IsStatic || !initModAttrMd.HasThis ||
                    initModAttrMd.ReturnType.FullName != "System.Void" ||
                    initModAttrMd.Parameters[0].ParameterType.FullName != "Moba.BattleActor")
                {
                    throw new InvalidOperationException("Unexpected signature on Moba.BattlePvcMobaRecordSystem::InitModifyAttribute");
                }
                ExpandShortBranches(initModAttrMd.Body);
                MethodReference nonHeroRatioHook = ImportHook(mod, hooksType, "ShouldUseMySideNonHeroRatio", 1);
                TypeDefinition actorInfoTd = RequireType(mod, "MAMI_Logic.ActorInfo");
                VariableDefinition vTmpActorInfo = null;
                ILProcessor initIl = initModAttrMd.Body.GetILProcessor();
                var mIns = initModAttrMd.Body.Instructions;
                int isPlayerTeamReplaced = 0;
                for (int i = 0; i < mIns.Count; i++)
                {
                    if (mIns[i].OpCode == OpCodes.Call || mIns[i].OpCode == OpCodes.Callvirt)
                    {
                        MethodReference mr = mIns[i].Operand as MethodReference;
                        if (mr != null &&
                            mr.Name == "isPlayerTeam" &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "Moba.BattleRecordSystem" &&
                            mr.Parameters.Count == 1 &&
                            mr.Parameters[0].ParameterType.FullName == "MAMI_Logic.ActorInfo")
                        {
                            Instruction callIns = mIns[i];
                            if (mr.HasThis)
                            {
                                if (vTmpActorInfo == null)
                                {
                                    vTmpActorInfo = new VariableDefinition(actorInfoTd);
                                    initModAttrMd.Body.Variables.Add(vTmpActorInfo);
                                    initModAttrMd.Body.InitLocals = true;
                                }
                                Instruction stActor = initIl.Create(OpCodes.Stloc, vTmpActorInfo);
                                initIl.InsertBefore(callIns, stActor);
                                RetargetBranches(initModAttrMd.Body, callIns, stActor);
                                initIl.InsertBefore(callIns, initIl.Create(OpCodes.Pop));
                                initIl.InsertBefore(callIns, initIl.Create(OpCodes.Ldloc, vTmpActorInfo));
                                i += 3;
                            }
                            callIns.OpCode = OpCodes.Call;
                            callIns.Operand = nonHeroRatioHook;
                            isPlayerTeamReplaced++;
                        }
                    }
                }
                if (isPlayerTeamReplaced != 2)
                {
                    throw new InvalidOperationException("Expected 2 BattleRecordSystem::isPlayerTeam(ActorInfo) calls in BattlePvcMobaRecordSystem::InitModifyAttribute, replaced " + isPlayerTeamReplaced);
                }
            }

            Console.WriteLine("[WemobaPatcher] Applied Stage A Zero-Desync Root Fixes (P0-1..P0-5, P0-Boss-1..4, DeterministicMoveAgent, LockMoveDir, 99901 JiaXue, LogicTime Record, Symmetric ActorIsOwner/HideController, Shared-Logic Target HUD Isolation).");
        }

        private static void PatchSetTargetSkipNonLocalVisuals(MethodDefinition setTargetMd, MethodReference skipVisualHook)
        {
            ExpandShortBranches(setTargetMd.Body);
            ILProcessor il = setTargetMd.Body.GetILProcessor();
            var ins = setTargetMd.Body.Instructions;

            // UI Block 1: static ClickSelectedActor clear block [ldarg.1; brfalse; call get_ClickSelectedActor ... call set_ClickSelectedActor]
            int clickGetIdx = -1;
            int clickSetIdx = -1;
            for (int i = 2; i < ins.Count; i++)
            {
                MethodReference mr = ins[i].Operand as MethodReference;
                if (clickGetIdx < 0 && ins[i].OpCode == OpCodes.Call && mr != null && mr.Name == "get_ClickSelectedActor")
                {
                    clickGetIdx = i;
                }
                else if (clickGetIdx >= 0 && ins[i].OpCode == OpCodes.Call && mr != null && mr.Name == "set_ClickSelectedActor")
                {
                    clickSetIdx = i;
                    break;
                }
            }
            if (clickGetIdx < 2 || clickSetIdx <= clickGetIdx || clickSetIdx + 1 >= ins.Count ||
                ins[clickGetIdx - 2].OpCode != OpCodes.Ldarg_1 || ins[clickGetIdx - 1].OpCode != OpCodes.Brfalse)
            {
                throw new InvalidOperationException("Unexpected ClickSelectedActor UI block in Moba.BattleActorPicker::SetTarget");
            }
            Instruction clickBlockStart = ins[clickGetIdx - 2];
            Instruction afterClickBlock = ins[clickSetIdx + 1];

            // UI Block 2: BattleIndicator / HighLightTarget block [ldarg.0; callvirt get_LastSelAim ... ldnull; stloc.2]
            int firstLastSelIdx = -1;
            for (int i = clickSetIdx + 1; i < ins.Count; i++)
            {
                MethodReference mr = ins[i].Operand as MethodReference;
                if ((ins[i].OpCode == OpCodes.Callvirt || ins[i].OpCode == OpCodes.Call) && mr != null && mr.Name == "get_LastSelAim")
                {
                    firstLastSelIdx = i;
                    break;
                }
            }
            if (firstLastSelIdx < 1 || ins[firstLastSelIdx - 1].OpCode != OpCodes.Ldarg_0)
            {
                throw new InvalidOperationException("Expected halo UI block start (ldarg.0; callvirt get_LastSelAim) not found in BattleActorPicker::SetTarget");
            }
            int curAimLogicStartIdx = -1;
            for (int i = firstLastSelIdx + 1; i + 1 < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Ldnull && ins[i + 1].OpCode == OpCodes.Stloc_2)
                {
                    curAimLogicStartIdx = i;
                    break;
                }
            }
            if (curAimLogicStartIdx < 0)
            {
                throw new InvalidOperationException("Expected curAim logic block start (ldnull; stloc.2) not found in BattleActorPicker::SetTarget");
            }
            for (int k = firstLastSelIdx - 1; k < curAimLogicStartIdx; k++)
            {
                FieldReference fr = ins[k].Operand as FieldReference;
                MethodReference mr = ins[k].Operand as MethodReference;
                if ((fr != null && fr.Name == "curAim") ||
                    (mr != null && (mr.Name == "LockTarget" || mr.Name == "set_LastSelAim")))
                {
                    throw new InvalidOperationException("Safety check failed: logic mutation found inside BattleActorPicker::SetTarget halo UI range at index " + k);
                }
            }
            Instruction haloBlockStart = ins[firstLastSelIdx - 1];
            Instruction curAimLogicStart = ins[curAimLogicStartIdx];

            // UI Block 3: trailing Messenger::Broadcast("SelectTarget", ...) right after set_LastSelAim
            int broadcastStartIdx = -1;
            for (int i = curAimLogicStartIdx + 1; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Ldstr && (ins[i].Operand as string) == "SelectTarget")
                {
                    broadcastStartIdx = i;
                    break;
                }
            }
            Instruction finalRet = ins[ins.Count - 1];
            if (broadcastStartIdx < 0 || finalRet.OpCode != OpCodes.Ret)
            {
                throw new InvalidOperationException("Expected trailing SelectTarget broadcast + ret not found in BattleActorPicker::SetTarget");
            }
            Instruction broadcastStart = ins[broadcastStartIdx];

            // Inject skip guards from bottom to top and retarget any branches pointing to each block start
            {
                Instruction g3 = il.Create(OpCodes.Ldarg_0);
                il.InsertBefore(broadcastStart, g3);
                RetargetBranches(setTargetMd.Body, broadcastStart, g3);
                il.InsertBefore(broadcastStart, il.Create(OpCodes.Call, skipVisualHook));
                il.InsertBefore(broadcastStart, il.Create(OpCodes.Brtrue, finalRet));
            }
            {
                Instruction g2 = il.Create(OpCodes.Ldarg_0);
                il.InsertBefore(haloBlockStart, g2);
                RetargetBranches(setTargetMd.Body, haloBlockStart, g2);
                il.InsertBefore(haloBlockStart, il.Create(OpCodes.Call, skipVisualHook));
                il.InsertBefore(haloBlockStart, il.Create(OpCodes.Brtrue, curAimLogicStart));
            }
            {
                Instruction g1 = il.Create(OpCodes.Ldarg_0);
                il.InsertBefore(clickBlockStart, g1);
                RetargetBranches(setTargetMd.Body, clickBlockStart, g1);
                il.InsertBefore(clickBlockStart, il.Create(OpCodes.Call, skipVisualHook));
                il.InsertBefore(clickBlockStart, il.Create(OpCodes.Brtrue, afterClickBlock));
            }
        }

        private static void ApplyStageBHeroFixesBatchH1(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // 1. P0 #90 吞神童子 Buff 190200 single-shot consumption after Addbuff(190201)
            MethodDefinition applyNewBuffMd = RequireMethod(RequireType(mod, "MAMI_Logic.AddNewBuffOneShotLocal"), "ApplyNewBuff", 2);
            ExpandShortBranches(applyNewBuffMd.Body);
            {
                FieldDefinition ownerBuffFd = RequireField(RequireType(mod, "MAMI_Logic.BuffEffect"), "ownerBuff");
                FieldDefinition bFinishedFd = RequireField(RequireType(mod, "MAMI_Logic.Buff"), "bFinished");
                MethodReference postAddBuffHook = ImportHook(mod, hooksType, "OnPostAddNewBuffOneShot", 2);
                ILProcessor il = applyNewBuffMd.Body.GetILProcessor();
                var ins = applyNewBuffMd.Body.Instructions;

                // Skip re-triggering if ownerBuff was already marked bFinished earlier in the same frame
                Instruction origFirst = ins[0];
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldfld, ownerBuffFd));
                il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldfld, ownerBuffFd));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldfld, bFinishedFd));
                il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ret));

                int patched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Callvirt)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null &&
                            mr.Name == "Addbuff" &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "MAMI_Logic.ActorBehavior")
                        {
                            Instruction addBuffIns = ins[i];
                            Instruction n1 = il.Create(OpCodes.Ldarg_0);
                            Instruction n2 = il.Create(OpCodes.Ldloc_0);
                            Instruction n3 = il.Create(OpCodes.Call, postAddBuffHook);
                            il.InsertAfter(addBuffIns, n1);
                            il.InsertAfter(n1, n2);
                            il.InsertAfter(n2, n3);
                            patched++;
                            break;
                        }
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 ActorBehavior::Addbuff in AddNewBuffOneShotLocal::ApplyNewBuff, patched " + patched);
                }
            }

            // 2. P0 #90 吞神童子 (Audit #5 P0-7): Abort non-cleanse PlaySkill ONLY if caster was NOT disabled before
            //    TriggerSkillCasting and just got reactively stunned/silenced during TriggerSkillCasting.
            MethodDefinition playSkillMd = RequireMethod(RequireType(mod, "Moba.Skill.MobaSkill"), "PlaySkill", 2);
            if (playSkillMd.ReturnType.FullName != "System.Void")
            {
                throw new InvalidOperationException("Expected MobaSkill::PlaySkill return type System.Void, got " + playSkillMd.ReturnType.FullName);
            }
            if (playSkillMd.Body.Variables.Count < 1 ||
                (playSkillMd.Body.Variables[0].VariableType.FullName != "MAMI_Logic.SkillInfoCarrier" &&
                 playSkillMd.Body.Variables[0].VariableType.FullName != "Moba.Skill.SkillInfoCarrier"))
            {
                throw new InvalidOperationException("Expected MobaSkill::PlaySkill V_0 to be SkillInfoCarrier");
            }
            ExpandShortBranches(playSkillMd.Body);
            {
                MethodReference preCheckHook = ImportHook(mod, hooksType, "IsSkillCasterDisabledBeforeTrigger", 1);
                MethodReference abortHookV2 = ImportHook(mod, hooksType, "ShouldAbortSkillAfterCastingTriggerV2", 3);
                VariableDefinition wasDisabledVar = new VariableDefinition(mod.TypeSystem.Boolean);
                playSkillMd.Body.Variables.Add(wasDisabledVar);
                playSkillMd.Body.InitLocals = true;

                ILProcessor il = playSkillMd.Body.GetILProcessor();
                var ins = playSkillMd.Body.Instructions;
                int patched = 0;
                for (int i = 5; i < ins.Count - 1; i++)
                {
                    if (ins[i].OpCode == OpCodes.Callvirt)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null &&
                            mr.Name == "TriggerSkillCasting" &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "MAMI_Logic.ActorBehavior")
                        {
                            FieldReference ownerFr = ins[i - 4].Operand as FieldReference;
                            if (ins[i - 5].OpCode != OpCodes.Ldarg_0 ||
                                ins[i - 4].OpCode != OpCodes.Ldfld ||
                                ownerFr == null ||
                                ownerFr.Name != "owner")
                            {
                                throw new InvalidOperationException("Unexpected stack setup before TriggerSkillCasting in MobaSkill::PlaySkill");
                            }
                            Instruction beforeTriggerSeq = ins[i - 5];
                            Instruction sampleFirst = il.Create(OpCodes.Ldarg_0);
                            il.InsertBefore(beforeTriggerSeq, sampleFirst);
                            RetargetBranches(playSkillMd.Body, beforeTriggerSeq, sampleFirst);
                            il.InsertBefore(beforeTriggerSeq, il.Create(OpCodes.Call, preCheckHook));
                            il.InsertBefore(beforeTriggerSeq, il.Create(OpCodes.Stloc, wasDisabledVar));

                            Instruction afterTrigger = beforeTriggerSeq.Next.Next.Next.Next.Next.Next;
                            if (afterTrigger != ins[ins.IndexOf(beforeTriggerSeq) + 6])
                            {
                                throw new InvalidOperationException("Internal instruction cursor mismatch around TriggerSkillCasting");
                            }
                            il.InsertBefore(afterTrigger, il.Create(OpCodes.Ldarg_0));
                            il.InsertBefore(afterTrigger, il.Create(OpCodes.Ldloc_0));
                            il.InsertBefore(afterTrigger, il.Create(OpCodes.Ldloc, wasDisabledVar));
                            il.InsertBefore(afterTrigger, il.Create(OpCodes.Call, abortHookV2));
                            il.InsertBefore(afterTrigger, il.Create(OpCodes.Brfalse, afterTrigger));
                            il.InsertBefore(afterTrigger, il.Create(OpCodes.Ret));
                            patched++;
                            break;
                        }
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 TriggerSkillCasting in MobaSkill::PlaySkill, patched " + patched);
                }
            }

            // 3. P1 #39 风暴天使 10392/10393: Fallback to default buff SkillFlow when skin-replaced XML is missing
            MethodDefinition getSkinBuffPathMd = RequireMethod(RequireType(mod, "ActorDisplayCtrl"), "GetReplaceSkinBuffActionPath", 3);
            ExpandShortBranches(getSkinBuffPathMd.Body);
            {
                MethodReference validatePathHook = ImportHook(mod, hooksType, "ResolveValidSkinBuffActionPath", 2);
                ILProcessor il = getSkinBuffPathMd.Body.GetILProcessor();
                var ins = getSkinBuffPathMd.Body.Instructions;
                int patched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Callvirt)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null &&
                            mr.Name == "GetString" &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "MobaResDBMeta.SkinBuffReplaceDescCompress")
                        {
                            Instruction getStrIns = ins[i];
                            Instruction n1 = il.Create(OpCodes.Ldarg_2);
                            Instruction n2 = il.Create(OpCodes.Call, validatePathHook);
                            il.InsertAfter(getStrIns, n1);
                            il.InsertAfter(n1, n2);
                            patched++;
                            break;
                        }
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 SkinBuffReplaceDescCompress::GetString in GetReplaceSkinBuffActionPath, patched " + patched);
                }
                // Also wrap runtime ActorInfo::GetReplaceBuffActionPath / GetReplaceBuffFinishActionPath & preload Finished path
                // so missing skin Buff XMLs never drop in-battle VFX or control effects (Audit #4 P1).
                TypeDefinition actorInfoTd = RequireType(mod, "MAMI_Logic.ActorInfo");
                string[] runtimeBuffPathMethods = new string[] { "GetReplaceBuffActionPath", "GetReplaceBuffFinishActionPath" };
                for (int mIdx = 0; mIdx < runtimeBuffPathMethods.Length; mIdx++)
                {
                    MethodDefinition m = FindMethod(actorInfoTd, runtimeBuffPathMethods[mIdx], 2);
                    if (m != null && m.HasBody && !m.IsStatic && m.ReturnType.FullName == "System.String")
                    {
                        if (m.Parameters.Count != 2 || m.Parameters[1].ParameterType.FullName != "System.String")
                            throw new InvalidOperationException("Unexpected param signature on ActorInfo::" + m.Name);
                        if (m.Body.ExceptionHandlers.Count > 0)
                            throw new InvalidOperationException("Unexpected EH handlers on ActorInfo::" + m.Name);
                        ExpandShortBranches(m.Body);
                        ILProcessor mil = m.Body.GetILProcessor();
                        var rets = new List<Instruction>();
                        for (int r = 0; r < m.Body.Instructions.Count; r++)
                        {
                            if (m.Body.Instructions[r].OpCode == OpCodes.Ret) rets.Add(m.Body.Instructions[r]);
                        }
                        for (int r = 0; r < rets.Count; r++)
                        {
                            Instruction retIns = rets[r];
                            Instruction loadDef = mil.Create(OpCodes.Ldarg_2);
                            mil.InsertBefore(retIns, loadDef);
                            RetargetBranches(m.Body, retIns, loadDef);
                            mil.InsertBefore(retIns, mil.Create(OpCodes.Call, validatePathHook));
                        }
                    }
                }
                MethodDefinition getSkinFinishMd = FindMethod(RequireType(mod, "ActorDisplayCtrl"), "GetReplaceSkinBuffFinishedActionPath", 3);
                if (getSkinFinishMd != null && getSkinFinishMd.HasBody && getSkinFinishMd.ReturnType.FullName == "System.String")
                {
                    if (!getSkinFinishMd.IsStatic || getSkinFinishMd.Parameters.Count != 3 || getSkinFinishMd.Parameters[2].ParameterType.FullName != "System.String")
                        throw new InvalidOperationException("Unexpected param signature on ActorDisplayCtrl::GetReplaceSkinBuffFinishedActionPath");
                    if (getSkinFinishMd.Body.ExceptionHandlers.Count > 0)
                        throw new InvalidOperationException("Unexpected EH handlers on ActorDisplayCtrl::GetReplaceSkinBuffFinishedActionPath");
                    ExpandShortBranches(getSkinFinishMd.Body);
                    ILProcessor fil = getSkinFinishMd.Body.GetILProcessor();
                    var rets = new List<Instruction>();
                    for (int r = 0; r < getSkinFinishMd.Body.Instructions.Count; r++)
                    {
                        if (getSkinFinishMd.Body.Instructions[r].OpCode == OpCodes.Ret) rets.Add(getSkinFinishMd.Body.Instructions[r]);
                    }
                    for (int r = 0; r < rets.Count; r++)
                    {
                        Instruction retIns = rets[r];
                        Instruction loadDef = fil.Create(OpCodes.Ldarg_2);
                        fil.InsertBefore(retIns, loadDef);
                        RetargetBranches(getSkinFinishMd.Body, retIns, loadDef);
                        fil.InsertBefore(retIns, fil.Create(OpCodes.Call, validatePathHook));
                    }
                }
            }

            // 4. Batch H1 + H4: Deterministic MobaSkillData memory hotfixes right after all phases load
            MethodDefinition loadFinishMd = RequireMethod(RequireType(mod, "Moba.Skill.MobaSkillData"), "LoadPhaseFinishCheck", 0);
            InsertBeforeEveryRet(
                loadFinishMd,
                ImportHook(mod, hooksType, "OnPostLoadSkillDataPhases", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            Console.WriteLine("[WemobaPatcher] Applied Stage B Batch H1 + H4 Hero Fixes (#90 P0 seal/abort, #28/#39 skin blacklist & buff fallback, #40/#98/#27/#48/#90/#91/#62/#41/#76 + death-recap headers).");
        }

        private static void ApplyStageBPackage2Hooks(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // ===== 1. Batch H2: Whitelisted Skill-Node Fixes =====

            // H2-1: SNAttack::LogicEnterDamage -> consume one-shot EN_ATTR_NORMAL_VARIANT(59) buffed AA on spawn
            InsertBeforeEveryRet(
                RequireMethod(RequireType(mod, "Moba.Skill.SNAttack"), "LogicEnterDamage", 0),
                ImportHook(mod, hooksType, "OnPostSNAttackLogicEnterDamage", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            // H2-2: SetDirTransform::GetTargetPos -> restore #90 步生花 Lv1..4 iDist dash scaling
            PrependVoidCall(
                RequireMethod(RequireType(mod, "Moba.Skill.SetDirTransform"), "GetTargetPos", 0),
                ImportHook(mod, hooksType, "OnPreSetDirTransformStart", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // H2-3: HeroTimeMove::OnStart (right after base SkillNode::OnStart) -> move #90 HurtNode to mStartFlyOut
            {
                MethodDefinition htmStart = RequireMethod(RequireType(mod, "Moba.Skill.HeroTimeMove"), "OnStart", 1);
                ExpandShortBranches(htmStart.Body);
                ILProcessor il = htmStart.Body.GetILProcessor();
                var ins = htmStart.Body.Instructions;
                MethodReference preHtmHook = ImportHook(mod, hooksType, "OnPreHeroTimeMoveStart", 1);
                int patched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (ins[i].OpCode == OpCodes.Call && mr != null && mr.Name == "OnStart" &&
                        mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.Skill.SkillNode")
                    {
                        Instruction ld0 = il.Create(OpCodes.Ldarg_0);
                        Instruction callHook = il.Create(OpCodes.Call, preHtmHook);
                        il.InsertAfter(ins[i], ld0);
                        il.InsertAfter(ld0, callHook);
                        patched++;
                        break;
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 SkillNode::OnStart in HeroTimeMove::OnStart, patched " + patched);
                }
            }

            // H2-4a: GetPositionRoleToward::OnStart -> implement rotToHit == true pure-D4 facing
            {
                MethodDefinition gprStart = RequireMethod(RequireType(mod, "Moba.Skill.GetPositionRoleToward"), "OnStart", 1);
                ExpandShortBranches(gprStart.Body);
                var ltVars = new List<VariableDefinition>();
                for (int v = 0; v < gprStart.Body.Variables.Count; v++)
                {
                    if (gprStart.Body.Variables[v].VariableType.FullName == "MAMI_Logic.LogicTransform")
                    {
                        ltVars.Add(gprStart.Body.Variables[v]);
                    }
                }
                if (ltVars.Count < 2)
                {
                    throw new InvalidOperationException("Expected at least 2 LogicTransform locals in GetPositionRoleToward::OnStart, found " + ltVars.Count);
                }
                MethodReference rotHook = ImportHook(mod, hooksType, "OnPostGetPositionRoleToward", 3);
                ILProcessor il = gprStart.Body.GetILProcessor();
                var ins = gprStart.Body.Instructions;
                int patched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    FieldReference fr = ins[i].Operand as FieldReference;
                    if (ins[i].OpCode == OpCodes.Stfld && fr != null && fr.Name == "faceToD4" &&
                        fr.DeclaringType != null && fr.DeclaringType.FullName == "MAMI_Logic.LogicTransform")
                    {
                        Instruction n1 = il.Create(OpCodes.Ldarg_0);
                        Instruction n2 = il.Create(OpCodes.Ldloc, ltVars[0]);
                        Instruction n3 = il.Create(OpCodes.Ldloc, ltVars[1]);
                        Instruction n4 = il.Create(OpCodes.Call, rotHook);
                        il.InsertAfter(ins[i], n1);
                        il.InsertAfter(n1, n2);
                        il.InsertAfter(n2, n3);
                        il.InsertAfter(n3, n4);
                        patched++;
                        break;
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 stfld LogicTransform::faceToD4 in GetPositionRoleToward::OnStart, patched " + patched);
                }
            }

            // H2-4b: TeleportNode::DoTeleport -> honor rotToHit-tagged LogicTransform.faceToD4 before TurnToDir
            {
                TypeDefinition teleport = RequireType(mod, "Moba.Skill.TeleportNode");
                PrependBoolInterceptVoid(RequireMethod(teleport, "InitTeleport", 0),
                    ImportHook(mod, hooksType, "PreserveTeleportAim", 1), Instruction.Create(OpCodes.Ldarg_0));
                MethodDefinition tpDo = RequireMethod(teleport, "DoTeleport", 0);
                PrependBoolInterceptVoid(tpDo, ImportHook(mod, hooksType, "ResolveTeleportLanding", 1),
                    Instruction.Create(OpCodes.Ldarg_0));
                ExpandShortBranches(tpDo.Body);
                MethodReference resolveDirHook = ImportHook(mod, hooksType, "ResolveTeleportTurnDir", 2);
                ILProcessor il = tpDo.Body.GetILProcessor();
                var ins = tpDo.Body.Instructions;
                int patched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (ins[i].OpCode == OpCodes.Callvirt && mr != null && mr.Name == "TurnToDir" &&
                        mr.DeclaringType != null && mr.DeclaringType.FullName == "MAMI_Logic.LogicMovement")
                    {
                        Instruction turnCall = ins[i];
                        Instruction ld0 = il.Create(OpCodes.Ldarg_0);
                        Instruction callHook = il.Create(OpCodes.Call, resolveDirHook);
                        il.InsertBefore(turnCall, ld0);
                        il.InsertBefore(turnCall, callHook);
                        if (turnCall.Previous != callHook || callHook.Previous != ld0)
                        {
                            throw new InvalidOperationException("TeleportNode::DoTeleport IL order assertion failed");
                        }
                        patched++;
                        break;
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 LogicMovement::TurnToDir in TeleportNode::DoTeleport, patched " + patched);
                }
            }

            // H2-5: Transparent::OnStart (right after base SkillNode::OnStart) -> guard timeLen <= 0 div-by-zero & #33/#90 blink
            {
                MethodDefinition trStart = RequireMethod(RequireType(mod, "Moba.Skill.Transparent"), "OnStart", 1);
                ExpandShortBranches(trStart.Body);
                ILProcessor il = trStart.Body.GetILProcessor();
                var ins = trStart.Body.Instructions;
                MethodReference preTrHook = ImportHook(mod, hooksType, "OnPreTransparentStart", 1);
                int patched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (ins[i].OpCode == OpCodes.Call && mr != null && mr.Name == "OnStart" &&
                        mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.Skill.SkillNode")
                    {
                        Instruction ld0 = il.Create(OpCodes.Ldarg_0);
                        Instruction callHook = il.Create(OpCodes.Call, preTrHook);
                        il.InsertAfter(ins[i], ld0);
                        il.InsertAfter(ld0, callHook);
                        patched++;
                        break;
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 SkillNode::OnStart in Transparent::OnStart, patched " + patched);
                }
            }

            // ===== 2. Batch H3: Deterministic Pure-Int64 Formula Resistance & Pierce Fixes =====
            {
                MethodDefinition calcHitMd = RequireMethod(RequireType(mod, "Moba.Skill.DoHurtEffect"), "CalcHitValue", 0);
                ExpandShortBranches(calcHitMd.Body);
                VariableDefinition finalDmgVar = new VariableDefinition(mod.TypeSystem.Int64);
                calcHitMd.Body.Variables.Add(finalDmgVar);
                calcHitMd.Body.InitLocals = true;

                MethodReference tryFormulaHook = ImportHook(mod, hooksType, "TryCalcDeterministicFormulaHurt", 2);
                ILProcessor il = calcHitMd.Body.GetILProcessor();
                Instruction origFirst = calcHitMd.Body.Instructions[0];
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldloca, finalDmgVar));
                il.InsertBefore(origFirst, il.Create(OpCodes.Call, tryFormulaHook));
                il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, finalDmgVar));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
            }

            // ===== 3. Offline Custom Room (Plan B): CloseItem & BattleUitls::IsPlayer(BattleActor) =====
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "PVPPlayerItem"), "CloseItem", 1),
                ImportHook(mod, hooksType, "InterceptPlayerItemClose", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            {
                TypeDefinition buType = RequireType(mod, "Moba.BattleUitls");
                MethodDefinition isPlayerActorMd = null;
                for (int i = 0; i < buType.Methods.Count; i++)
                {
                    MethodDefinition m = buType.Methods[i];
                    if (m.Name == "IsPlayer" && m.Parameters.Count == 1 &&
                        m.Parameters[0].ParameterType.FullName == "Moba.BattleActor")
                    {
                        isPlayerActorMd = m;
                        break;
                    }
                }
                if (isPlayerActorMd == null)
                {
                    throw new InvalidOperationException("Required Moba.BattleUitls::IsPlayer(Moba.BattleActor) not found");
                }
                PrependTriStateBoolOverride(
                    mod,
                    isPlayerActorMd,
                    ImportHook(mod, hooksType, "OverrideBattleUitlsIsPlayer", 1),
                    Instruction.Create(OpCodes.Ldarg_0)
                );
            }

            // ===== 4. Smart Hard AI v2 (10 new hooks + 1 unified in ActorAIHeroFoundtion::OnFixedUpdate) =====
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.ActorAIHeroVisual"), "UpdateVision", 0),
                ImportHook(mod, hooksType, "InterceptHeroUpdateVision", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.ActorAIUtils"), "CheckUnderTowerEscape", 1),
                ImportHook(mod, hooksType, "OverrideCheckUnderTowerEscape", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BevHeroCondEscape"), "ExternalCondition", 1),
                ImportHook(mod, hooksType, "OverrideHeroCondEscape", 1),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BevHeroCondTp"), "ExternalCondition", 1),
                ImportHook(mod, hooksType, "OverrideHeroCondTp", 1),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BevCommonCondMp"), "ExternalCondition", 1),
                ImportHook(mod, hooksType, "OverrideCommonCondMp", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BevHeroCondGank"), "ExternalCondition", 1),
                ImportHook(mod, hooksType, "OverrideHeroCondGank", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BevHeroCondSkill"), "ExternalCondition", 1),
                ImportHook(mod, hooksType, "OverrideHeroCondSkill", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BevHeroCondNormalSkill"), "ExternalCondition", 1),
                ImportHook(mod, hooksType, "OverrideHeroCondNormalSkill", 1),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.AIMapPathSystem"), "ChangePvcSeekPathID", 1),
                ImportHook(mod, hooksType, "InterceptChangePvcSeekPathID", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependNonNegIntOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BattleSkillPtSystem"), "GetLowLevelSkillID", 1),
                ImportHook(mod, hooksType, "OverrideGetLowLevelSkillID", 1),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            Console.WriteLine("[WemobaPatcher] Applied Stage B Package 2 Hooks (Batch H2/H3 Hero Fixes, Offline Custom Room Plan B, Smart Hard AI v2).");
        }

        // ---------------- v6 Parallel Fix #2: P0/P1 Divergence Bosses, Async Door/Obstruct/Arrows & Vision/Settlement Fixes ----------------

        private static void ApplyFeatureV6DeterminismAndAsyncFixes(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // A.1: BattleAIGankGroupSystem::CheckGankGroupStatus() symmetric human skip & null-local guard
            {
                MethodDefinition md = RequireMethod(RequireType(mod, "Moba.BattleAIGankGroupSystem"), "CheckGankGroupStatus", 0);
                ExpandShortBranches(md.Body);
                ILProcessor il = md.Body.GetILProcessor();
                var ins = md.Body.Instructions;
                MethodReference skipNullHook = ImportHook(mod, hooksType, "ShouldSkipGankGroupNullLocalOwner", 1);
                MethodReference skipMemberHook = ImportHook(mod, hooksType, "ShouldSkipGankGroupMember", 2);

                int nullPatched = 0;
                int memberPatched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (mr != null && mr.Name == "GetOwnerControlledActor" &&
                        i + 3 < ins.Count &&
                        (ins[i + 1].OpCode == OpCodes.Stloc || ins[i + 1].OpCode == OpCodes.Stloc_S) &&
                        (ins[i + 2].OpCode == OpCodes.Ldloc || ins[i + 2].OpCode == OpCodes.Ldloc_S) &&
                        ins[i + 3].OpCode == OpCodes.Brfalse)
                    {
                        // Insert ShouldSkipGankGroupNullLocalOwner(V_20) right before brfalse
                        Instruction brFalseNull = ins[i + 3];
                        Instruction callSkipNull = il.Create(OpCodes.Call, skipNullHook);
                        il.InsertBefore(brFalseNull, callSkipNull);
                        brFalseNull.OpCode = OpCodes.Brtrue;
                        nullPatched++;
                        i += 4;
                        continue;
                    }
                    if (mr != null && mr.Name == "GetPVPMobaHostAI" &&
                        i + 2 < ins.Count &&
                        ins[i + 1].OpCode == OpCodes.Brtrue &&
                        ins[i + 2].OpCode == OpCodes.Br)
                    {
                        // Walk backward to find ldloc(.s) V_20; ldloc(.s) V_22; bne.un
                        int startIdx = -1;
                        for (int k = i - 1; k >= Math.Max(0, i - 12); k--)
                        {
                            if (ins[k].OpCode == OpCodes.Bne_Un && k >= 2 &&
                                (ins[k - 2].OpCode == OpCodes.Ldloc || ins[k - 2].OpCode == OpCodes.Ldloc_S) &&
                                (ins[k - 1].OpCode == OpCodes.Ldloc || ins[k - 1].OpCode == OpCodes.Ldloc_S))
                            {
                                startIdx = k - 2;
                                break;
                            }
                        }
                        if (startIdx >= 0)
                        {
                            Instruction brCont = ins[i + 2];
                            Instruction skipTarget = (Instruction)brCont.Operand;
                            Instruction ldLocal = ins[startIdx];
                            Instruction ldMember = ins[startIdx + 1];
                            Instruction newLdLocal = il.Create(OpCodes.Ldloc, (VariableDefinition)ldLocal.Operand);
                            Instruction newLdMember = il.Create(OpCodes.Ldloc, (VariableDefinition)ldMember.Operand);
                            Instruction callHook = il.Create(OpCodes.Call, skipMemberHook);
                            Instruction brTrueSkip = il.Create(OpCodes.Brtrue, skipTarget);
                            var toRemove = new List<Instruction>();
                            for (int r = startIdx; r <= i + 2; r++)
                            {
                                toRemove.Add(ins[r]);
                            }
                            il.InsertBefore(ldLocal, newLdLocal);
                            RetargetBranches(md.Body, ldLocal, newLdLocal);
                            il.InsertAfter(newLdLocal, newLdMember);
                            il.InsertAfter(newLdMember, callHook);
                            il.InsertAfter(callHook, brTrueSkip);
                            for (int r = 0; r < toRemove.Count; r++)
                            {
                                il.Remove(toRemove[r]);
                            }
                            memberPatched++;
                            break;
                        }
                    }
                }
                if (nullPatched != 1 || memberPatched != 1)
                {
                    throw new InvalidOperationException("CheckGankGroupStatus patch count mismatch: null=" + nullPatched + ", member=" + memberPatched);
                }
            }

            // A.2: ActorAIVisual::CheckDistanceActorVisual & ActorAIHeroVisual::GetTargetPosNearsetBattleActor
            {
                MethodReference skipPassiveHook = ImportHook(mod, hooksType, "ShouldSkipPassiveAICandidate", 2);
                MethodDefinition[] passiveTargets = new MethodDefinition[]
                {
                    RequireMethod(RequireType(mod, "Moba.ActorAIVisual"), "CheckDistanceActorVisual", 5),
                    RequireMethod(RequireType(mod, "Moba.ActorAIHeroVisual"), "GetTargetPosNearsetBattleActor", 1)
                };
                for (int t = 0; t < passiveTargets.Length; t++)
                {
                    MethodDefinition md = passiveTargets[t];
                    ExpandShortBranches(md.Body);
                    ILProcessor il = md.Body.GetILProcessor();
                    var ins = md.Body.Instructions;
                    int patched = 0;
                    for (int i = 0; i < ins.Count; i++)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null && mr.Name == "GetOwnerControlledActor" &&
                            i + 3 < ins.Count &&
                            ins[i + 1].OpCode == OpCodes.Ldarg_0 &&
                            ins[i + 2].OpCode == OpCodes.Ldfld &&
                            ins[i + 3].OpCode == OpCodes.Beq)
                        {
                            FieldReference mOwnerFld = (FieldReference)ins[i + 2].Operand;
                            // Find the following GetPassiveAI() call and its brfalse + br continue
                            int passiveEnd = -1;
                            int passiveStart = i + 4;
                            for (int k = passiveStart; k < Math.Min(ins.Count - 2, passiveStart + 10); k++)
                            {
                                MethodReference pmr = ins[k].Operand as MethodReference;
                                if (pmr != null && pmr.Name == "GetPassiveAI" &&
                                    ins[k + 1].OpCode == OpCodes.Brfalse &&
                                    ins[k + 2].OpCode == OpCodes.Br)
                                {
                                    passiveEnd = k;
                                    break;
                                }
                            }
                            if (passiveEnd < 0) continue;
                            Instruction skipIns = (Instruction)ins[passiveEnd + 2].Operand;
                            // Collect candidate load instructions and instructions to remove
                            var candInsns = new List<Instruction>();
                            for (int k = passiveStart; k < passiveEnd; k++) candInsns.Add(ins[k]);
                            var toRemove = new List<Instruction>();
                            for (int k = i; k < passiveStart; k++) toRemove.Add(ins[k]);
                            for (int k = passiveEnd; k <= passiveEnd + 2; k++) toRemove.Add(ins[k]);

                            Instruction anchor = ins[i];
                            Instruction firstNew = il.Create(OpCodes.Ldarg_0);
                            il.InsertBefore(anchor, firstNew);
                            RetargetBranches(md.Body, anchor, firstNew);
                            Instruction prev = firstNew;
                            Instruction cur = il.Create(OpCodes.Ldfld, mOwnerFld);
                            il.InsertAfter(prev, cur);
                            prev = cur;
                            for (int k = 0; k < candInsns.Count; k++)
                            {
                                il.Remove(candInsns[k]);
                                il.InsertAfter(prev, candInsns[k]);
                                prev = candInsns[k];
                            }
                            cur = il.Create(OpCodes.Call, skipPassiveHook);
                            il.InsertAfter(prev, cur);
                            prev = cur;
                            cur = il.Create(OpCodes.Brtrue, skipIns);
                            il.InsertAfter(prev, cur);
                            for (int r = 0; r < toRemove.Count; r++)
                            {
                                il.Remove(toRemove[r]);
                            }
                            patched++;
                            break;
                        }
                    }
                    if (patched != 1)
                    {
                        throw new InvalidOperationException("PassiveAI symmetric patch count mismatch on " + md.FullName + ": " + patched);
                    }
                }
            }

            // A.3b: BattleObstruct::Update() skip render notify online + FrameTick(int) deterministic notify
            {
                TypeDefinition obsType = RequireType(mod, "Moba.BattleObstruct");
                MethodDefinition updMd = RequireMethod(obsType, "Update", 0);
                ExpandShortBranches(updMd.Body);
                ILProcessor il = updMd.Body.GetILProcessor();
                MethodReference skipObsHook = ImportHook(mod, hooksType, "ShouldSkipBattleObstructRenderNotify", 0);
                int obsPatched = 0;
                for (int i = 0; i < updMd.Body.Instructions.Count; i++)
                {
                    FieldReference fr = updMd.Body.Instructions[i].Operand as FieldReference;
                    if (fr != null && fr.Name == "mNotifyCount" && i >= 1 && updMd.Body.Instructions[i - 1].OpCode == OpCodes.Ldarg_0)
                    {
                        Instruction start = updMd.Body.Instructions[i - 1];
                        Instruction retTarget = updMd.Body.Instructions[updMd.Body.Instructions.Count - 1];
                        Instruction callSkip = il.Create(OpCodes.Call, skipObsHook);
                        Instruction brTrueRet = il.Create(OpCodes.Brtrue, retTarget);
                        il.InsertBefore(start, callSkip);
                        RetargetBranches(updMd.Body, start, callSkip);
                        il.InsertAfter(callSkip, brTrueRet);
                        obsPatched++;
                        break;
                    }
                }
                if (obsPatched != 1)
                {
                    throw new InvalidOperationException("Expected 1 mNotifyCount site in BattleObstruct::Update, patched " + obsPatched);
                }
                MethodDefinition ftMd = RequireMethod(obsType, "FrameTick", 1);
                PrependVoidCall(ftMd, ImportHook(mod, hooksType, "OnBattleObstructFrameTick", 1), Instruction.Create(OpCodes.Ldarg_0));
            }

            // A.3c: CreateFlyArrow::OnGraphicUpateBack / OnFrameUpdate & FlyBackArrow::OnGraphicUpate / OnStart
            {
                MethodReference skipArrowHook = ImportHook(mod, hooksType, "ShouldSkipRenderFrameArrowUpdate", 0);
                TypeDefinition cfaType = RequireType(mod, "Moba.Skill.CreateFlyArrow");
                PrependBoolInterceptVoid(RequireMethod(cfaType, "OnGraphicUpateBack", 1), skipArrowHook);
                InsertBeforeEveryRet(
                    RequireMethod(cfaType, "OnFrameUpdate", 1),
                    ImportHook(mod, hooksType, "OnCreateFlyArrowFrameTick", 1),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                );
                TypeDefinition fbaType = RequireType(mod, "Moba.Skill.FlyBackArrow");
                PrependBoolInterceptVoid(RequireMethod(fbaType, "OnGraphicUpate", 1), skipArrowHook);
                MethodDefinition fbaStart = FindMethod(fbaType, "OnStart", 1);
                if (fbaStart != null)
                {
                    InsertBeforeEveryRet(
                        fbaStart,
                        ImportHook(mod, hooksType, "OnFlyBackArrowStart", 1),
                        il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                    );
                }
            }

            // B.4: Remaining CanBeSelect(null) call sites
            {
                // ActorAIVisual::LastTargetValid -> pass this.m_Owner
                MethodDefinition ltvMd = RequireMethod(RequireType(mod, "Moba.ActorAIVisual"), "LastTargetValid", 1);
                FieldReference mOwnerFld = RequireField(RequireType(mod, "Moba.ActorAIVisual"), "m_Owner");
                ExpandShortBranches(ltvMd.Body);
                ILProcessor il = ltvMd.Body.GetILProcessor();
                int ltvPatched = 0;
                for (int i = 1; i < ltvMd.Body.Instructions.Count; i++)
                {
                    MethodReference mr = ltvMd.Body.Instructions[i].Operand as MethodReference;
                    if (mr != null && mr.Name == "CanBeSelect" && ltvMd.Body.Instructions[i - 1].OpCode == OpCodes.Ldnull)
                    {
                        Instruction ldNull = ltvMd.Body.Instructions[i - 1];
                        Instruction ldThis = il.Create(OpCodes.Ldarg_0);
                        Instruction ldOwner = il.Create(OpCodes.Ldfld, mOwnerFld);
                        il.InsertBefore(ldNull, ldThis);
                        RetargetBranches(ltvMd.Body, ldNull, ldThis);
                        il.InsertAfter(ldThis, ldOwner);
                        il.Remove(ldNull);
                        ltvPatched++;
                        break;
                    }
                }
                if (ltvPatched != 1)
                {
                    throw new InvalidOperationException("Expected 1 CanBeSelect(null) site in ActorAIVisual::LastTargetValid, patched " + ltvPatched);
                }
                // BattleActorPicker::PickCharacter -> pass V_8 (local owner)
                MethodDefinition pickMd = RequireMethod(RequireType(mod, "Moba.BattleActorPicker"), "PickCharacter", 2);
                ExpandShortBranches(pickMd.Body);
                VariableDefinition v8 = (pickMd.Body.Variables.Count > 8) ? pickMd.Body.Variables[8] : null;
                int pickPatched = 0;
                if (v8 != null && v8.VariableType.FullName == "Moba.BattleActor")
                {
                    for (int i = 1; i < pickMd.Body.Instructions.Count; i++)
                    {
                        MethodReference mr = pickMd.Body.Instructions[i].Operand as MethodReference;
                        if (mr != null && mr.Name == "CanBeSelect" && pickMd.Body.Instructions[i - 1].OpCode == OpCodes.Ldnull)
                        {
                            pickMd.Body.Instructions[i - 1].OpCode = OpCodes.Ldloc;
                            pickMd.Body.Instructions[i - 1].Operand = v8;
                            pickPatched++;
                            break;
                        }
                    }
                }
                if (pickPatched != 1)
                {
                    throw new InvalidOperationException("Expected 1 CanBeSelect(null) site in BattleActorPicker::PickCharacter, patched " + pickPatched);
                }
                // BattleActorPicker::TargetSearchByDistance(BattleActor, TargetSelectType, int, int) -> pass ldarg.0
                TypeDefinition pickerType = RequireType(mod, "Moba.BattleActorPicker");
                int distPatched = 0;
                foreach (MethodDefinition m in pickerType.Methods)
                {
                    if (m.Name == "TargetSearchByDistance" && m.Parameters.Count == 4 &&
                        m.Parameters[1].ParameterType.Name == "TargetSelectType")
                    {
                        distPatched += ReplaceNullCanBeSelectWithArg0(m);
                    }
                }
                if (distPatched != 1)
                {
                    throw new InvalidOperationException("Expected 1 CanBeSelect(null) site in BattleActorPicker::TargetSearchByDistance, patched " + distPatched);
                }
            }

            // B.5: WuDiMgr::Enter & XSpaceMgr::Enter symmetric curAim clear across all 10 heroes
            {
                MethodReference clearAllHook = ImportHook(mod, hooksType, "InterceptClearAimAllOnline", 1);
                string[] clearTypes = new string[] { "Moba.WuDiMgr", "Moba.XSpaceMgr" };
                for (int t = 0; t < clearTypes.Length; t++)
                {
                    TypeDefinition td = RequireType(mod, clearTypes[t]);
                    FieldReference mActorFld = RequireField(td, "mActor");
                    MethodDefinition enterMd = RequireMethod(td, "Enter", 0);
                    ExpandShortBranches(enterMd.Body);
                    ILProcessor il = enterMd.Body.GetILProcessor();
                    var ins = enterMd.Body.Instructions;
                    int clearPatched = 0;
                    for (int i = 0; i < ins.Count; i++)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null && mr.Name == "GetOwnerControlledActor")
                        {
                            Instruction target = ins[i];
                            Instruction retTarget = ins[ins.Count - 1];
                            Instruction ldThis = il.Create(OpCodes.Ldarg_0);
                            Instruction ldActor = il.Create(OpCodes.Ldfld, mActorFld);
                            Instruction callHook = il.Create(OpCodes.Call, clearAllHook);
                            Instruction brTrueRet = il.Create(OpCodes.Brtrue, retTarget);
                            il.InsertBefore(target, ldThis);
                            RetargetBranches(enterMd.Body, target, ldThis);
                            il.InsertAfter(ldThis, ldActor);
                            il.InsertAfter(ldActor, callHook);
                            il.InsertAfter(callHook, brTrueRet);
                            clearPatched++;
                            break;
                        }
                    }
                    if (clearPatched != 1)
                    {
                        throw new InvalidOperationException("Expected 1 GetOwnerControlledActor site in " + clearTypes[t] + "::Enter, patched " + clearPatched);
                    }
                }
            }

            // B.6: BattleActor::WalkActorsByRange fixed Blue -> Red team order online
            {
                MethodDefinition walkMd = RequireMethod(RequireType(mod, "Moba.BattleActor"), "WalkActorsByRange", 2);
                ExpandShortBranches(walkMd.Body);
                ILProcessor il = walkMd.Body.GetILProcessor();
                var ins = walkMd.Body.Instructions;
                MethodReference firstTeamHook = ImportHook(mod, hooksType, "GetWalkRangeFirstTeam", 1);
                MethodReference secondTeamHook = ImportHook(mod, hooksType, "GetWalkRangeSecondTeam", 1);
                VariableDefinition v1 = walkMd.Body.Variables[1];
                VariableDefinition v2 = walkMd.Body.Variables[2];
                // Find the first ldc.i4.0; stloc.3 after GetOppositeTeam
                int cutEnd = -1;
                for (int i = 0; i < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (mr != null && mr.Name == "GetOppositeTeam" && i + 2 < ins.Count &&
                        (ins[i + 1].OpCode == OpCodes.Stloc || ins[i + 1].OpCode == OpCodes.Stloc_S || ins[i + 1].OpCode == OpCodes.Stloc_2))
                    {
                        cutEnd = i + 2;
                        break;
                    }
                }
                if (cutEnd > 0)
                {
                    Instruction afterSetup = ins[cutEnd];
                    Instruction retIns = ins[ins.Count - 1];
                    Instruction ld0a = il.Create(OpCodes.Ldarg_0);
                    Instruction callFirst = il.Create(OpCodes.Call, firstTeamHook);
                    Instruction st1 = il.Create(OpCodes.Stloc, v1);
                    Instruction ld1Check = il.Create(OpCodes.Ldloc, v1);
                    Instruction brFalse1 = il.Create(OpCodes.Brfalse, retIns);
                    Instruction ld0b = il.Create(OpCodes.Ldarg_0);
                    Instruction callSecond = il.Create(OpCodes.Call, secondTeamHook);
                    Instruction st2 = il.Create(OpCodes.Stloc, v2);
                    Instruction ld2Check = il.Create(OpCodes.Ldloc, v2);
                    Instruction brFalse2 = il.Create(OpCodes.Brfalse, retIns);

                    il.InsertBefore(afterSetup, ld0a);
                    il.InsertAfter(ld0a, callFirst);
                    il.InsertAfter(callFirst, st1);
                    il.InsertAfter(st1, ld1Check);
                    il.InsertAfter(ld1Check, brFalse1);
                    il.InsertAfter(brFalse1, ld0b);
                    il.InsertAfter(ld0b, callSecond);
                    il.InsertAfter(callSecond, st2);
                    il.InsertAfter(st2, ld2Check);
                    il.InsertAfter(ld2Check, brFalse2);
                    for (int r = 0; r < cutEnd; r++)
                    {
                        il.Remove(ins[0]);
                    }
                }
                else
                {
                    throw new InvalidOperationException("Expected GetOppositeTeam header in BattleActor::WalkActorsByRange");
                }
            }

            // B.7: IsActorSameTeam::OnStart(SkillFlow) maps "Player" to caster online
            {
                MethodDefinition isSameMd = RequireMethod(RequireType(mod, "Moba.Skill.IsActorSameTeam"), "OnStart", 1);
                ExpandShortBranches(isSameMd.Body);
                ILProcessor il = isSameMd.Body.GetILProcessor();
                MethodReference resolveHook = ImportHook(mod, hooksType, "ResolveIsActorSameTeamPlayer", 1);
                int isSamePatched = 0;
                for (int i = 0; i < isSameMd.Body.Instructions.Count; i++)
                {
                    MethodReference mr = isSameMd.Body.Instructions[i].Operand as MethodReference;
                    if (mr != null && mr.Name == "GetOwnerControlledActor")
                    {
                        Instruction orig = isSameMd.Body.Instructions[i];
                        Instruction ldArg1 = il.Create(OpCodes.Ldarg_1);
                        il.InsertBefore(orig, ldArg1);
                        RetargetBranches(isSameMd.Body, orig, ldArg1);
                        orig.Operand = resolveHook;
                        isSamePatched++;
                        break;
                    }
                }
                if (isSamePatched != 1)
                {
                    throw new InvalidOperationException("Expected 1 GetOwnerControlledActor site in IsActorSameTeam::OnStart, patched " + isSamePatched);
                }
            }

            // B.8: BevHeroCondFollowTarget::ExternalCondition type 0 deterministic nearest alive ally
            {
                MethodDefinition followMd = RequireMethod(RequireType(mod, "Moba.BevHeroCondFollowTarget"), "ExternalCondition", 1);
                ExpandShortBranches(followMd.Body);
                ILProcessor il = followMd.Body.GetILProcessor();
                MethodReference followHook = ImportHook(mod, hooksType, "ResolveFollowTargetType0", 1);
                VariableDefinition v0 = followMd.Body.Variables[0];
                int followPatched = 0;
                for (int i = 0; i < followMd.Body.Instructions.Count; i++)
                {
                    MethodReference mr = followMd.Body.Instructions[i].Operand as MethodReference;
                    if (mr != null && mr.Name == "GetOwnerControlledActor")
                    {
                        Instruction orig = followMd.Body.Instructions[i];
                        Instruction ldV0 = il.Create(OpCodes.Ldloc, v0);
                        il.InsertBefore(orig, ldV0);
                        RetargetBranches(followMd.Body, orig, ldV0);
                        orig.Operand = followHook;
                        followPatched++;
                        break;
                    }
                }
                if (followPatched != 1)
                {
                    throw new InvalidOperationException("Expected 1 GetOwnerControlledActor site in BevHeroCondFollowTarget::ExternalCondition, patched " + followPatched);
                }
            }

            // B.9: HideController::GetHideState(BattleTeam AND BattleActor) bypass view-dependent isFading in online mode
            // and allow aggroed neutral monsters to keep tracking their locked target into grass within leash range.
            {
                TypeDefinition hcType = RequireType(mod, "MAMI_Logic.HideController");
                MethodReference ignoreFadeHook = ImportHook(mod, hooksType, "ShouldIgnoreHideFadeInLogic", 1);
                MethodReference watcherGrassHook = ImportHook(mod, hooksType, "ShouldSuppressGrassHideForWatcher", 3);
                int hideFadePatched = 0;
                foreach (MethodDefinition m in hcType.Methods)
                {
                    if (m.Name == "GetHideState" && m.Parameters.Count == 1 &&
                        (m.Parameters[0].ParameterType.FullName == "Moba.BattleTeam" ||
                         m.Parameters[0].ParameterType.FullName == "Moba.BattleActor"))
                    {
                        bool isWatcherOverload = m.Parameters[0].ParameterType.FullName == "Moba.BattleActor";
                        ExpandShortBranches(m.Body);
                        ILProcessor il = m.Body.GetILProcessor();
                        for (int i = 0; i < m.Body.Instructions.Count; i++)
                        {
                            FieldReference fr = m.Body.Instructions[i].Operand as FieldReference;
                            if (fr != null && fr.Name == "isFading")
                            {
                                Instruction ins = m.Body.Instructions[i];
                                if (isWatcherOverload)
                                {
                                    Instruction ldThis = il.Create(OpCodes.Ldarg_0);
                                    Instruction ldWatcher = il.Create(OpCodes.Ldarg_1);
                                    Instruction callHook = il.Create(OpCodes.Call, watcherGrassHook);
                                    il.InsertAfter(ins, ldThis);
                                    il.InsertAfter(ldThis, ldWatcher);
                                    il.InsertAfter(ldWatcher, callHook);
                                }
                                else
                                {
                                    il.InsertAfter(ins, il.Create(OpCodes.Call, ignoreFadeHook));
                                }
                                hideFadePatched++;
                                break;
                            }
                        }
                    }
                }
                if (hideFadePatched != 2)
                {
                    throw new InvalidOperationException("Expected 2 HideController::GetHideState isFading sites (BattleTeam + BattleActor), patched " + hideFadePatched);
                }
            }

            // C.11 + Stage B Offline Custom Red-Team: Guard GodxBotRoster::Result online & remap Red-team offline custom
            {
                TypeDefinition gbrType = FindTypeSupportingNested(mod, "GodxBotRoster");
                if (gbrType != null)
                {
                    MethodDefinition resMd = FindMethod(gbrType, "Result", 1);
                    if (resMd != null)
                    {
                        PrependBoolInterceptVoid(
                            resMd,
                            ImportHook(mod, hooksType, "ShouldSkipOfflineBotRosterResult", 1),
                            Instruction.Create(OpCodes.Ldarg_0)
                        );
                    }
                    MethodDefinition actorSlotMd = FindMethod(gbrType, "ActorSlot", 1);
                    if (actorSlotMd != null)
                    {
                        PrependSentinelIntOverride(
                            mod,
                            actorSlotMd,
                            -2,
                            ImportHook(mod, hooksType, "OverrideGodxBotActorSlot", 1),
                            Instruction.Create(OpCodes.Ldarg_0)
                        );
                    }
                }
            }

            // D.1 (Audit #2 P0-4): RockerProcess::OnGraphicUpate(float) -> deterministic 15Hz OnFrameUpdate
            {
                TypeDefinition rpType = RequireType(mod, "Moba.Skill.RockerProcess");
                PrependBoolInterceptVoid(
                    RequireMethod(rpType, "OnGraphicUpate", 1),
                    ImportHook(mod, hooksType, "ShouldSkipOnlineRockerGraphicUpdate", 0)
                );
                InsertBeforeEveryRet(
                    RequireMethod(rpType, "OnFrameUpdate", 1),
                    ImportHook(mod, hooksType, "OnOnlineRockerProcessFrameUpdate", 2),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
                );
            }

            // D.2 (Audit #2 P1-2): SetJoystickParamNode::OnStart(SkillFlow) skip locking joystick for non-local casters online
            // Insert AFTER base SkillNode::OnStart(SkillFlow) so node state/owner is always initialized first!
            {
                TypeDefinition sjpType = RequireType(mod, "Moba.Skill.SetJoystickParamNode");
                MethodDefinition sjpStart = RequireMethod(sjpType, "OnStart", 1);
                ExpandShortBranches(sjpStart.Body);
                ILProcessor il = sjpStart.Body.GetILProcessor();
                var ins = sjpStart.Body.Instructions;
                MethodReference sjpHook = ImportHook(mod, hooksType, "InterceptNonLocalSetJoystickParamNode", 2);
                int sjpPatched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (ins[i].OpCode == OpCodes.Call && mr != null && mr.Name == "OnStart" &&
                        mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.Skill.SkillNode")
                    {
                        Instruction retTarget = ins[ins.Count - 1];
                        Instruction ld0 = il.Create(OpCodes.Ldarg_0);
                        Instruction ld1 = il.Create(OpCodes.Ldarg_1);
                        Instruction callHook = il.Create(OpCodes.Call, sjpHook);
                        Instruction brTrueRet = il.Create(OpCodes.Brtrue, retTarget);
                        il.InsertAfter(ins[i], ld0);
                        il.InsertAfter(ld0, ld1);
                        il.InsertAfter(ld1, callHook);
                        il.InsertAfter(callHook, brTrueRet);
                        sjpPatched++;
                        break;
                    }
                }
                if (sjpPatched != 1)
                {
                    throw new InvalidOperationException("Expected 1 SkillNode::OnStart call in SetJoystickParamNode::OnStart, patched " + sjpPatched);
                }
            }

            Console.WriteLine("[WemobaPatcher] Applied v6 P0/P1 determinism fixes (CheckGankGroupStatus, PassiveAI, FountainDoor, BattleObstruct, FlyArrows, RockerProcess, SetJoystickParamNode, CanBeSelect, WuDi/XSpace, WalkActorsByRange, IsActorSameTeam, FollowTarget, HideController.isFading, GodxBotRoster).");
        }

        // ---------------- v7 Split Fix #1B: Full Base-DLL Wall-Clock Replacement + Single-Client Local-View Symmetry + Arrow/Normal-Press Hooks ----------------

        private static int ReplaceServerTimeCurrentTimeCalls(MethodDefinition md, MethodReference detServerTimeHook)
        {
            if (md == null || !md.HasBody) return 0;
            ExpandShortBranches(md.Body);
            int replaced = 0;
            var ins = md.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Call)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (mr != null &&
                        mr.Name == "get_CurrentTime" &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "MAMI.ServerTime" &&
                        mr.Parameters.Count == 0 &&
                        mr.ReturnType != null &&
                        mr.ReturnType.FullName == "System.UInt32")
                    {
                        ins[i].Operand = detServerTimeHook;
                        replaced++;
                    }
                }
            }
            return replaced;
        }

        private static void PatchHpSkillSymmetricThreshold(MethodDefinition md, MethodReference shouldUseSymHook)
        {
            ExpandShortBranches(md.Body);
            ILProcessor il = md.Body.GetILProcessor();
            var ins = md.Body.Instructions;
            int patched = 0;
            for (int i = 0; i + 1 < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Call && ins[i + 1].OpCode == OpCodes.Beq)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (mr != null &&
                        mr.Name == "GetOwnerControlledActor" &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "Moba.BattleUitls")
                    {
                        Instruction skipTarget = (Instruction)ins[i + 1].Operand;
                        Instruction callSym = il.Create(OpCodes.Call, shouldUseSymHook);
                        Instruction brTrueSkip = il.Create(OpCodes.Brtrue, skipTarget);
                        il.InsertAfter(ins[i + 1], callSym);
                        il.InsertAfter(callSym, brTrueSkip);
                        patched++;
                        i += 2;
                    }
                }
            }
            if (patched != 1)
            {
                throw new InvalidOperationException("Expected 1 GetOwnerControlledActor/beq HP-skill threshold branch in " + md.FullName + ", patched " + patched);
            }
        }

        private static void ApplyFeatureV7ClockSymmetryAndArrowHooks(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // 1. Wall-clock ServerTime::get_CurrentTime() (uint) & Time::get_time() (float) deterministic replacement
            MethodReference detServerTimeUInt = ImportHook(mod, hooksType, "GetOnlineDeterministicServerTimeUInt", 0);
            MethodReference detBattleTimeSec = ImportHook(mod, hooksType, "GetOnlineDeterministicBattleTimeSeconds", 0);

            int stTotal = 0;
            int ttTotal = 0;

            // Moba.AIPVPArm (all methods): expected ST=3
            int aiPvpArmSt = 0;
            TypeDefinition aiPvpArmType = RequireType(mod, "Moba.AIPVPArm");
            foreach (MethodDefinition md in aiPvpArmType.Methods)
            {
                aiPvpArmSt += ReplaceServerTimeCurrentTimeCalls(md, detServerTimeUInt);
            }
            if (aiPvpArmSt != 3)
            {
                throw new InvalidOperationException("Expected 3 ServerTime::get_CurrentTime calls in Moba.AIPVPArm, replaced " + aiPvpArmSt);
            }
            stTotal += aiPvpArmSt;

            // Single-method ServerTime::get_CurrentTime targets (expected ST=1 each)
            string[][] singleStTargets = new string[][]
            {
                new string[] { "Moba.BattleInfo", "AddArm", "2" },
                new string[] { "Moba.BattleInfo", "AddAttrArm", "2" },
                new string[] { "Moba.BattleInfo", "StartPVP", "0" },
                new string[] { "Moba.BattleUitls", "GetBattleTime", "0" },
                new string[] { "Moba.GuideBattle", "ReadyStartBattle", "0" },
                new string[] { "Moba.PVCMobaBattle", "ReadyStartBattle", "0" },
                new string[] { "Moba.ABMgr.ActorBuffCheckTool", "AddBuff", "2" },
                new string[] { "Moba.Surrender", "OnSurrenderStatusNotify", "1" },
                new string[] { "PVPSetingsCtrl", "InSurrenderCD", "0" },
                new string[] { "PVPSetingsCtrl", "TickSurrenderCD", "0" },
                new string[] { "Moba.Surrender", "Update", "0" }
            };
            foreach (string[] t in singleStTargets)
            {
                MethodDefinition md = RequireMethod(RequireType(mod, t[0]), t[1], int.Parse(t[2]));
                int c = ReplaceServerTimeCurrentTimeCalls(md, detServerTimeUInt);
                if (c != 1)
                {
                    throw new InvalidOperationException("Expected 1 ServerTime::get_CurrentTime call in " + md.FullName + ", replaced " + c);
                }
                stTotal += c;
            }

            // Moba.ABMgr.ActorBuffCheckTool::Update(0): expected ST=2
            int buffCheckUpdateSt = ReplaceServerTimeCurrentTimeCalls(
                RequireMethod(RequireType(mod, "Moba.ABMgr.ActorBuffCheckTool"), "Update", 0),
                detServerTimeUInt);
            if (buffCheckUpdateSt != 2)
            {
                throw new InvalidOperationException("Expected 2 ServerTime::get_CurrentTime calls in Moba.ABMgr.ActorBuffCheckTool::Update, replaced " + buffCheckUpdateSt);
            }
            stTotal += buffCheckUpdateSt;

            // SurrenderAI (global namespace, all methods): expected ST=7, TT=3
            int surrenderAiSt = 0;
            int surrenderAiTt = 0;
            TypeDefinition surrenderAiType = RequireType(mod, "SurrenderAI");
            foreach (MethodDefinition md in surrenderAiType.Methods)
            {
                if (!md.HasBody) continue;
                surrenderAiSt += ReplaceServerTimeCurrentTimeCalls(md, detServerTimeUInt);
                surrenderAiTt += ReplaceTimeGetTimeCalls(md, detBattleTimeSec);
            }
            if (surrenderAiSt != 7 || surrenderAiTt != 3)
            {
                throw new InvalidOperationException("Expected SurrenderAI ST=7 / TT=3, replaced ST=" + surrenderAiSt + " / TT=" + surrenderAiTt);
            }
            stTotal += surrenderAiSt;
            ttTotal += surrenderAiTt;

            // Moba.BattleTimer::Start(3): expected TT=1
            int timerStartTt = ReplaceTimeGetTimeCalls(RequireMethod(RequireType(mod, "Moba.BattleTimer"), "Start", 3), detBattleTimeSec);
            if (timerStartTt != 1)
            {
                throw new InvalidOperationException("Expected 1 Time::get_time call in Moba.BattleTimer::Start/3, replaced " + timerStartTt);
            }
            ttTotal += timerStartTt;

            if (stTotal != 23 || ttTotal != 4)
            {
                throw new InvalidOperationException("v7 #1B clock replacement total mismatch: ST=" + stTotal + " (expected 23), TT=" + ttTotal + " (expected 4)");
            }

            // 2. Single-client local-view symmetrization
            // 2a. MobaSkill::IsSkillAvaliable_ & PreClick (always 100% threshold online, skip *9000)
            MethodReference shouldUseSymHpHook = ImportHook(mod, hooksType, "ShouldUseSymmetricHpSkillThreshold", 0);
            PatchHpSkillSymmetricThreshold(RequireMethod(RequireType(mod, "Moba.Skill.MobaSkill"), "IsSkillAvaliable_", 1), shouldUseSymHpHook);
            PatchHpSkillSymmetricThreshold(RequireMethod(RequireType(mod, "Moba.Skill.MobaSkill"), "PreClick", 2), shouldUseSymHpHook);

            // 2b. MAMI_Logic.ActorInfo::LevelUpAttrInc(int, long) — bypass OwnerPlayerObjID gate online
            MethodReference shouldForceSymStoneHook = ImportHook(mod, hooksType, "ShouldForceSymmetricStoneAttr", 1);
            {
                MethodDefinition lvlMd = RequireMethod(RequireType(mod, "MAMI_Logic.ActorInfo"), "LevelUpAttrInc", 2);
                ExpandShortBranches(lvlMd.Body);
                ILProcessor il = lvlMd.Body.GetILProcessor();
                var ins = lvlMd.Body.Instructions;
                int patched = 0;
                for (int i = 1; i + 1 < ins.Count; i++)
                {
                    FieldReference fr = ins[i - 1].Operand as FieldReference;
                    if (ins[i - 1].OpCode == OpCodes.Ldfld &&
                        fr != null &&
                        fr.Name == "OwnerPlayerObjID" &&
                        fr.DeclaringType != null &&
                        fr.DeclaringType.FullName == "MAMI.GameContext" &&
                        ins[i].OpCode == OpCodes.Bne_Un)
                    {
                        Instruction retTarget = (Instruction)ins[i].Operand;
                        Instruction proceedTarget = ins[i + 1];
                        Instruction bneIns = ins[i];
                        bneIns.OpCode = OpCodes.Ceq;
                        bneIns.Operand = null;
                        Instruction brTrueProceed = il.Create(OpCodes.Brtrue, proceedTarget);
                        Instruction ldThis = il.Create(OpCodes.Ldarg_0);
                        Instruction callForce = il.Create(OpCodes.Call, shouldForceSymStoneHook);
                        Instruction brFalseRet = il.Create(OpCodes.Brfalse, retTarget);
                        il.InsertAfter(bneIns, brTrueProceed);
                        il.InsertAfter(brTrueProceed, ldThis);
                        il.InsertAfter(ldThis, callForce);
                        il.InsertAfter(callForce, brFalseRet);
                        patched++;
                        break;
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 OwnerPlayerObjID bne.un gate in ActorInfo::LevelUpAttrInc, patched " + patched);
                }
            }

            // 2c. MAMI_Logic.HeroData::InitHeroDataAttibute(ActorInfo, bool, long) — bypass battleTeamType/QueryHeroIndex gates online (2 branches)
            {
                MethodDefinition initHdMd = RequireMethod(RequireType(mod, "MAMI_Logic.HeroData"), "InitHeroDataAttibute", 3);
                ExpandShortBranches(initHdMd.Body);
                ILProcessor il = initHdMd.Body.GetILProcessor();
                var ins = initHdMd.Body.Instructions;
                List<int> blockStarts = new List<int>();
                for (int i = 0; i + 1 < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    FieldReference fr = ins[i + 1].Operand as FieldReference;
                    if (ins[i].OpCode == OpCodes.Call &&
                        mr != null &&
                        mr.Name == "get_gameContext" &&
                        ins[i + 1].OpCode == OpCodes.Ldfld &&
                        fr != null &&
                        fr.Name == "battleTeamType")
                    {
                        blockStarts.Add(i);
                    }
                }
                if (blockStarts.Count != 2)
                {
                    throw new InvalidOperationException("Expected 2 battleTeamType gate blocks in HeroData::InitHeroDataAttibute, found " + blockStarts.Count);
                }
                // Process from back to front so earlier indices stay stable
                int hdPatched = 0;
                for (int b = blockStarts.Count - 1; b >= 0; b--)
                {
                    int startIdx = blockStarts[b];
                    Instruction startIns = ins[startIdx];
                    Instruction initStoneCallIns = null;
                    for (int k = startIdx + 1; k < Math.Min(ins.Count, startIdx + 32); k++)
                    {
                        MethodReference mr = ins[k].Operand as MethodReference;
                        if (ins[k].OpCode == OpCodes.Call && mr != null && mr.Name == "InitHeroDataStoneAttibute")
                        {
                            // Walk back 4 args (ldarg.0, ldarg.1, ldarg.2, ldarg.3)
                            if (k >= 4 && ins[k - 4].OpCode == OpCodes.Ldarg_0 && ins[k - 3].OpCode == OpCodes.Ldarg_1)
                            {
                                initStoneCallIns = ins[k - 4];
                                break;
                            }
                        }
                    }
                    if (initStoneCallIns == null)
                    {
                        throw new InvalidOperationException("Could not locate InitHeroDataStoneAttibute call block in HeroData::InitHeroDataAttibute branch " + b);
                    }
                    Instruction ldArg1 = il.Create(OpCodes.Ldarg_1);
                    Instruction callForce = il.Create(OpCodes.Call, shouldForceSymStoneHook);
                    Instruction brTrueInit = il.Create(OpCodes.Brtrue, initStoneCallIns);
                    il.InsertBefore(startIns, ldArg1);
                    RetargetBranches(initHdMd.Body, startIns, ldArg1);
                    il.InsertAfter(ldArg1, callForce);
                    il.InsertAfter(callForce, brTrueInit);
                    hdPatched++;
                }
                if (hdPatched != 2)
                {
                    throw new InvalidOperationException("Expected 2 patched stone-attr gates in HeroData::InitHeroDataAttibute, patched " + hdPatched);
                }
            }

            // 2d. Moba.BattleActor/TargetInfo::get_bIsUsed() — bypass 7000ms local aim check online (always clear _bIsUsed = false)
            MethodReference shouldBypassTargetUsedHook = ImportHook(mod, hooksType, "ShouldBypassLocalAimTargetUsedCheck", 0);
            {
                MethodDefinition targetUsedMd = RequireMethod(RequireType(mod, "Moba.BattleActor/TargetInfo"), "get_bIsUsed", 0);
                ExpandShortBranches(targetUsedMd.Body);
                ILProcessor il = targetUsedMd.Body.GetILProcessor();
                var ins = targetUsedMd.Body.Instructions;
                int patched = 0;
                for (int i = 0; i + 3 < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (ins[i].OpCode == OpCodes.Call &&
                        mr != null &&
                        mr.Name == "GetOwnerControlledActor" &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "Moba.BattleUitls" &&
                        ins[i + 3].OpCode == OpCodes.Brfalse)
                    {
                        Instruction clearTarget = (Instruction)ins[i + 3].Operand;
                        Instruction callBypass = il.Create(OpCodes.Call, shouldBypassTargetUsedHook);
                        Instruction brTrueClear = il.Create(OpCodes.Brtrue, clearTarget);
                        il.InsertBefore(ins[i], callBypass);
                        RetargetBranches(targetUsedMd.Body, ins[i], callBypass);
                        il.InsertAfter(callBypass, brTrueClear);
                        patched++;
                        break;
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 GetOwnerControlledActor/brfalse timeout check in BattleActor/TargetInfo::get_bIsUsed, patched " + patched);
                }
            }

            // 2e. Moba.Skill.ActorSetTarget::OnStart(SkillFlow) — force symmetric SetTarget online
            MethodReference shouldForceActorSetTargetHook = ImportHook(mod, hooksType, "ShouldForceSymmetricActorSetTarget", 0);
            {
                MethodDefinition astMd = RequireMethod(RequireType(mod, "Moba.Skill.ActorSetTarget"), "OnStart", 1);
                ExpandShortBranches(astMd.Body);
                ILProcessor il = astMd.Body.GetILProcessor();
                var ins = astMd.Body.Instructions;
                int patched = 0;
                for (int i = 0; i + 3 < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (ins[i].OpCode == OpCodes.Call &&
                        mr != null &&
                        mr.Name == "GetOwnerControlledActor" &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "Moba.BattleUitls" &&
                        ins[i + 2].OpCode == OpCodes.Bne_Un)
                    {
                        Instruction setTargetStart = ins[i + 3];
                        Instruction callForce = il.Create(OpCodes.Call, shouldForceActorSetTargetHook);
                        Instruction brTrueSet = il.Create(OpCodes.Brtrue, setTargetStart);
                        il.InsertBefore(ins[i], callForce);
                        RetargetBranches(astMd.Body, ins[i], callForce);
                        il.InsertAfter(callForce, brTrueSet);
                        patched++;
                        break;
                    }
                }
                if (patched != 1)
                {
                    throw new InvalidOperationException("Expected 1 GetOwnerControlledActor/bne.un gate in ActorSetTarget::OnStart, patched " + patched);
                }
            }

            // 3. FlyBackArrow lifecycle & UpDownLock normal-attack long-press hooks
            MethodReference onFlyBackEndOrResetHook = ImportHook(mod, hooksType, "OnFlyBackArrowEndOrReset", 1);
            TypeDefinition flyBackArrowType = RequireType(mod, "Moba.Skill.FlyBackArrow");
            InsertBeforeEveryRet(
                RequireMethod(flyBackArrowType, "OnEnd", 0),
                onFlyBackEndOrResetHook,
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            InsertBeforeEveryRet(
                RequireMethod(flyBackArrowType, "OnReset", 0),
                onFlyBackEndOrResetHook,
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            TypeDefinition adjustDirType = RequireType(mod, "Moba.AdjustDirSpecialHandle");
            MethodReference onAdjustDirMoveHook = ImportHook(mod, hooksType, "InterceptOnlineAdjustSkillDirMove", 1);
            MethodReference onAdjustDirPressUpHook = ImportHook(mod, hooksType, "InterceptOnlineAdjustSkillDirPressUp", 1);
            PrependBoolInterceptVoid(
                RequireMethod(adjustDirType, "OnMove", 1),
                onAdjustDirMoveHook,
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependBoolInterceptVoid(
                RequireMethod(adjustDirType, "OnPressUp", 1),
                onAdjustDirPressUpHook,
                Instruction.Create(OpCodes.Ldarg_1)
            );

            Console.WriteLine("[WemobaPatcher] Applied v7 #1B fixes (ServerTime::get_CurrentTime=" + stTotal + ", Time::get_time=" + ttTotal + ", HP-skill 100% symmetry, ActorInfo/HeroData stone-attr symmetry, TargetInfo.bIsUsed & ActorSetTarget symmetry, FlyBackArrow OnEnd/OnReset, UpDownLock.PresNormalSkillTaregt, AdjustDirSpecialHandle OnMove/OnPressUp).");
        }

        private static void ApplyFeatureV71RespawnAndDeathSymmetryFixes(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // 1. Moba.BattleHero::GetRecoverTime() -> TryGetOnlineHeroRecoverTime(BattleHero)
            // Eliminates GetPVCRecoverTime() IL_002d..IL_0042 `battleTeamType != Team.m_TeamType` team asymmetry (6.0s vs 12.5s on Map 1913)
            // and routes online matches to team-symmetric GetPVPRecoverTime() (covering 1901/1902/1908/1913/1914) with 15Hz BattleTimer.ElapsedSec.
            TypeDefinition battleHeroType = RequireType(mod, "Moba.BattleHero");
            MethodDefinition getRecoverTimeMd = RequireMethod(battleHeroType, "GetRecoverTime", 0);
            if (getRecoverTimeMd.ReturnType.FullName != "System.Int64")
            {
                throw new InvalidOperationException("Unexpected return type on Moba.BattleHero::GetRecoverTime: " + getRecoverTimeMd.ReturnType.FullName);
            }
            ExpandShortBranches(getRecoverTimeMd.Body);
            getRecoverTimeMd.Body.InitLocals = true;
            VariableDefinition vOnlineDur = new VariableDefinition(mod.TypeSystem.Int64);
            getRecoverTimeMd.Body.Variables.Add(vOnlineDur);
            MethodReference tryGetOnlineRecoverHook = ImportHook(mod, hooksType, "TryGetOnlineHeroRecoverTime", 1);
            {
                ILProcessor il = getRecoverTimeMd.Body.GetILProcessor();
                Instruction origFirst = getRecoverTimeMd.Body.Instructions[0];
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(origFirst, il.Create(OpCodes.Call, tryGetOnlineRecoverHook));
                il.InsertBefore(origFirst, il.Create(OpCodes.Stloc, vOnlineDur));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vOnlineDur));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(origFirst, il.Create(OpCodes.Conv_I8));
                il.InsertBefore(origFirst, il.Create(OpCodes.Blt, origFirst));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vOnlineDur));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
            }

            // 2. MAMI_Logic.ActorBehavior::SetDead(MAMI_Logic.ActorInfo):
            //   (a) Replace UnityEngine.Time::get_realtimeSinceStartup() -> LanHooks::GetOnlineDeterministicRealtimeSeconds() (lastDeadTime)
            //   (b) Replace local-only BattleUitls::GetOwnerControlledActor() curAim clear with all-hero symmetric OnOnlineActorSetDeadClearAllAims
            TypeDefinition actorBehaviorType = RequireType(mod, "MAMI_Logic.ActorBehavior");
            MethodDefinition setDeadMd = RequireMethod(actorBehaviorType, "SetDead", 1);
            ExpandShortBranches(setDeadMd.Body);
            MethodReference detRealtimeHook = ImportHook(mod, hooksType, "GetOnlineDeterministicRealtimeSeconds", 0);
            MethodReference clearAllAimsOnDeadHook = ImportHook(mod, hooksType, "OnOnlineActorSetDeadClearAllAims", 1);
            int rtReplaced = 0;
            int aimClearPatched = 0;
            {
                var ins = setDeadMd.Body.Instructions;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null &&
                            mr.Name == "get_realtimeSinceStartup" &&
                            mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "UnityEngine.Time")
                        {
                            ins[i].Operand = detRealtimeHook;
                            rtReplaced++;
                        }
                    }
                }
                if (rtReplaced != 1)
                {
                    throw new InvalidOperationException("Expected 1 Time::get_realtimeSinceStartup in ActorBehavior::SetDead, replaced " + rtReplaced);
                }

                ILProcessor il = setDeadMd.Body.GetILProcessor();
                for (int i = 0; i + 1 < ins.Count; i++)
                {
                    FieldReference fr = (ins[i].OpCode == OpCodes.Stfld) ? (ins[i].Operand as FieldReference) : null;
                    MethodReference nextMr = (ins[i + 1].OpCode == OpCodes.Call) ? (ins[i + 1].Operand as MethodReference) : null;
                    if (fr != null && fr.Name == "lastDeadTime" &&
                        nextMr != null && nextMr.Name == "GetOwnerControlledActor")
                    {
                        Instruction postAimClearTarget = null;
                        bool sawSetTarget = false;
                        for (int j = i + 2; j < ins.Count; j++)
                        {
                            if (ins[j].OpCode == OpCodes.Call)
                            {
                                MethodReference cmr = ins[j].Operand as MethodReference;
                                if (cmr != null && cmr.Name == "SetTarget" && cmr.DeclaringType != null && cmr.DeclaringType.Name == "BattleActorPicker")
                                {
                                    sawSetTarget = true;
                                }
                            }
                            else if (sawSetTarget && ins[j].OpCode == OpCodes.Newobj)
                            {
                                MethodReference ctorMr = ins[j].Operand as MethodReference;
                                if (ctorMr != null && ctorMr.DeclaringType != null && ctorMr.DeclaringType.Name == "EnergyChangeInfo")
                                {
                                    postAimClearTarget = ins[j];
                                    break;
                                }
                            }
                        }
                        if (postAimClearTarget == null)
                        {
                            throw new InvalidOperationException("Failed to locate post-SetTarget EnergyChangeInfo::.ctor target in ActorBehavior::SetDead");
                        }
                        Instruction anchor = ins[i + 1];
                        il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(anchor, il.Create(OpCodes.Call, clearAllAimsOnDeadHook));
                        il.InsertBefore(anchor, il.Create(OpCodes.Brtrue, postAimClearTarget));
                        aimClearPatched++;
                        break;
                    }
                }
                if (aimClearPatched != 1)
                {
                    throw new InvalidOperationException("Expected 1 lastDeadTime -> GetOwnerControlledActor aim-clear block in ActorBehavior::SetDead, patched " + aimClearPatched);
                }
            }

            // 3. Remaining in-logic death/damage wall-clock Time::get_time() sites -> GetOnlineDeterministicBattleTimeSeconds()
            MethodReference detBattleTimeSec = ImportHook(mod, hooksType, "GetOnlineDeterministicBattleTimeSeconds", 0);
            int heroOnDeadTt = ReplaceTimeGetTimeCalls(RequireMethod(battleHeroType, "OnDead", 1), detBattleTimeSec);
            if (heroOnDeadTt != 1)
            {
                throw new InvalidOperationException("Expected 1 Time::get_time in Moba.BattleHero::OnDead, replaced " + heroOnDeadTt);
            }
            int hurtCallbackTt = ReplaceTimeGetTimeCalls(RequireMethod(actorBehaviorType, "HurtCallback", 9), detBattleTimeSec);
            if (hurtCallbackTt != 1)
            {
                throw new InvalidOperationException("Expected 1 Time::get_time in MAMI_Logic.ActorBehavior::HurtCallback, replaced " + hurtCallbackTt);
            }

            Console.WriteLine("[WemobaPatcher] Applied v7.1 respawn & death symmetry fixes (BattleHero::GetRecoverTime -> TryGetOnlineHeroRecoverTime, ActorBehavior::SetDead realtimeSinceStartup=" + rtReplaced + " + all-hero aimClear=" + aimClearPatched + ", BattleHero::OnDead Time.time=" + heroOnDeadTt + ", ActorBehavior::HurtCallback Time.time=" + hurtCallbackTt + ").");
        }

        private static void ApplyFeatureV8UltimateDeterminismFixes(ModuleDefinition mod, TypeDefinition hooksType)
        {
            MethodReference isOnlineMatch = ImportHook(mod, hooksType, "IsOnlineMatch", 0);

            // Item 1: Pure 64-bit integer 15Hz authoritative grass geometry
            TypeDefinition grassTriggerType = RequireType(mod, "GrassTriggerObj");
            PrependBoolInterceptVoid(RequireMethod(grassTriggerType, "OnTriggerEnter", 1), ImportHook(mod, hooksType, "ShouldUseAuthoritativeNav", 0));
            PrependBoolInterceptVoid(RequireMethod(grassTriggerType, "OnTriggerExit", 1), ImportHook(mod, hooksType, "ShouldUseAuthoritativeNav", 0));
            PrependTriStateIntOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.Grass.ActorGrassInfo"), "GetCurrentGrassId", 0),
                ImportHook(mod, hooksType, "TryGetOnlineActorGrassId", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // Item 2: Seal HideController::updateView(BattleActor) unilateral curAim / mTargetList mutation
            {
                MethodDefinition updateViewMd = RequireMethod(RequireType(mod, "MAMI_Logic.HideController"), "updateView", 1);
                ExpandShortBranches(updateViewMd.Body);
                MethodReference hideSetTargetHook = ImportHook(mod, hooksType, "OnHideControllerUpdateViewSetTarget", 3);
                MethodReference hideClearFlagHook = ImportHook(mod, hooksType, "OnHideControllerUpdateViewClearSelectedFlag", 2);
                int patchedSetTarget = 0;
                int patchedClearFlag = 0;
                var ins = updateViewMd.Body.Instructions;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ins[i].Operand as MethodReference;
                        if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.BattleActorPicker")
                        {
                            if (mr.Name == "SetTarget" && mr.Parameters.Count == 3)
                            {
                                ins[i].Operand = hideSetTargetHook;
                                patchedSetTarget++;
                            }
                            else if (mr.Name == "ClearSelectedFlag" && mr.Parameters.Count == 2)
                            {
                                ins[i].Operand = hideClearFlagHook;
                                patchedClearFlag++;
                            }
                        }
                    }
                }
                if (patchedSetTarget != 1 || patchedClearFlag != 1)
                {
                    throw new InvalidOperationException("HideController::updateView expected SetTarget=1/ClearSelectedFlag=1, got " + patchedSetTarget + "/" + patchedClearFlag);
                }
            }

            // Item 3: Seal BattlePvcMobaRecordSystem::GetFightMode() local level/achievement/mainland leak
            PrependTriStateIntOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BattlePvcMobaRecordSystem"), "GetFightMode", 0),
                ImportHook(mod, hooksType, "TryGetOnlineFightMode", 0)
            );

            // Item 4: Fixed deterministic BattleActorPicker::get_outViewRange() online (260000)
            PrependTriStateIntOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.BattleActorPicker"), "get_outViewRange", 0),
                ImportHook(mod, hooksType, "TryGetOnlineOutViewRange", 0)
            );

            // Item 5: Apply PatchHpSkillSymmetricThreshold to Moba.Skill.MobaSkill::IsHpOk()
            PatchHpSkillSymmetricThreshold(
                RequireMethod(RequireType(mod, "Moba.Skill.MobaSkill"), "IsHpOk", 0),
                ImportHook(mod, hooksType, "ShouldUseSymmetricHpSkillThreshold", 0)
            );

            // Item 6: CreateFlyArrow::OnGraphicUpateFly & OnFrameUpdateFly + VarCtrlFlyEffectNode::OnGraphicUpate
            {
                TypeDefinition cfaType = RequireType(mod, "Moba.Skill.CreateFlyArrow");
                PrependBoolInterceptVoid(
                    RequireMethod(cfaType, "OnGraphicUpateFly", 1),
                    ImportHook(mod, hooksType, "InterceptOnlineCreateFlyArrowGraphicUpdateFly", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1)
                );

                MethodDefinition flyFrameMd = RequireMethod(cfaType, "OnFrameUpdateFly", 1);
                ExpandShortBranches(flyFrameMd.Body);
                MethodReference syncArrowPosHook = ImportHook(mod, hooksType, "SyncOnlineFlyArrowCurrentPos", 1);
                ILProcessor flyIl = flyFrameMd.Body.GetILProcessor();
                var flyIns = flyFrameMd.Body.Instructions;
                int syncedFlyMpos = 0;
                for (int i = 0; i < flyIns.Count; i++)
                {
                    if (flyIns[i].OpCode == OpCodes.Stfld)
                    {
                        FieldReference fr = flyIns[i].Operand as FieldReference;
                        if (fr != null && fr.Name == "mPos" && fr.DeclaringType != null && fr.DeclaringType.FullName == "Moba.Skill.CreateFlyArrow")
                        {
                            Instruction ldThis = flyIl.Create(OpCodes.Ldarg_0);
                            Instruction callSync = flyIl.Create(OpCodes.Call, syncArrowPosHook);
                            flyIl.InsertAfter(flyIns[i], ldThis);
                            flyIl.InsertAfter(ldThis, callSync);
                            syncedFlyMpos++;
                            i += 2;
                        }
                    }
                }
                if (syncedFlyMpos != 1)
                {
                    throw new InvalidOperationException("Expected 1 stfld mPos in CreateFlyArrow::OnFrameUpdateFly, patched " + syncedFlyMpos);
                }

                TypeDefinition vcfeType = RequireType(mod, "Moba.Skill.VarCtrlFlyEffectNode");
                MethodDefinition vcfeGraphicMd = RequireMethod(vcfeType, "OnGraphicUpate", 1);
                ExpandShortBranches(vcfeGraphicMd.Body);
                MethodReference vcfeMarkHook = ImportHook(mod, hooksType, "OnVarCtrlFlyEffectGraphicMarkPos", 1);
                int patchedVcfeMark = 0;
                for (int i = 0; i < vcfeGraphicMd.Body.Instructions.Count; i++)
                {
                    Instruction ci = vcfeGraphicMd.Body.Instructions[i];
                    if (ci.OpCode == OpCodes.Call || ci.OpCode == OpCodes.Callvirt)
                    {
                        MethodReference mr = ci.Operand as MethodReference;
                        if (mr != null && mr.Name == "MarkCurrentPos" && mr.Parameters.Count == 0)
                        {
                            ci.OpCode = OpCodes.Call;
                            ci.Operand = vcfeMarkHook;
                            patchedVcfeMark++;
                        }
                    }
                }
                if (patchedVcfeMark != 1)
                {
                    throw new InvalidOperationException("Expected 1 MarkCurrentPos call in VarCtrlFlyEffectNode::OnGraphicUpate, patched " + patchedVcfeMark);
                }
            }

            // Item 7: SpeedEffect render port GraphicEnd -> deterministic 15Hz logicReach
            {
                TypeDefinition speedEffType = RequireType(mod, "Moba.Skill.SpeedEffect");
                MethodDefinition seGraphicMd = RequireMethod(speedEffType, "OnGraphicUpate", 1);
                ExpandShortBranches(seGraphicMd.Body);
                MethodReference seGraphicEndHook = ImportHook(mod, hooksType, "OnSpeedEffectGraphicEndGo", 3);
                int patchedSeGraphic = 0;
                for (int i = 0; i < seGraphicMd.Body.Instructions.Count; i++)
                {
                    Instruction ci = seGraphicMd.Body.Instructions[i];
                    if (ci.OpCode == OpCodes.Call || ci.OpCode == OpCodes.Callvirt)
                    {
                        MethodReference mr = ci.Operand as MethodReference;
                        if (mr != null && mr.Name == "Go" && mr.Parameters.Count == 2 &&
                            mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.Skill.NodeOutPoint")
                        {
                            ci.OpCode = OpCodes.Call;
                            ci.Operand = seGraphicEndHook;
                            patchedSeGraphic++;
                        }
                    }
                }
                if (patchedSeGraphic != 1)
                {
                    throw new InvalidOperationException("Expected 1 GraphicEnd.Go(this) in SpeedEffect::OnGraphicUpate, patched " + patchedSeGraphic);
                }

                MethodDefinition seFrameMd = RequireMethod(speedEffType, "OnFrameUpdate", 1);
                ExpandShortBranches(seFrameMd.Body);
                MethodReference seLogicReachHook = ImportHook(mod, hooksType, "OnSpeedEffectLogicReachGo", 3);
                int patchedSeLogic = 0;
                for (int i = 0; i < seFrameMd.Body.Instructions.Count; i++)
                {
                    Instruction ci = seFrameMd.Body.Instructions[i];
                    if (ci.OpCode == OpCodes.Call || ci.OpCode == OpCodes.Callvirt)
                    {
                        MethodReference mr = ci.Operand as MethodReference;
                        if (mr != null && mr.Name == "Go" && mr.Parameters.Count == 2 &&
                            mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.Skill.NodeOutPoint")
                        {
                            ci.OpCode = OpCodes.Call;
                            ci.Operand = seLogicReachHook;
                            patchedSeLogic++;
                        }
                    }
                }
                if (patchedSeLogic != 3)
                {
                    throw new InvalidOperationException("Expected 3 logicReach.Go(this) sites in SpeedEffect::OnFrameUpdate, patched " + patchedSeLogic);
                }
            }

            // Item 8: ColliderCheckNode 15Hz logic collision sweep & authoritative LogicTransform position
            {
                TypeDefinition ccnType = RequireType(mod, "Moba.Skill.ColliderCheckNode");
                PrependBoolInterceptVoid(RequireMethod(ccnType, "OnGraphicUpate", 1), isOnlineMatch);
                InsertBeforeEveryRet(
                    RequireMethod(ccnType, "OnFrameUpdate", 1),
                    ImportHook(mod, hooksType, "OnOnlineColliderCheckFrameUpdate", 2),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
                );
                MethodDefinition doCheckMd = RequireMethod(ccnType, "DoCheck", 0);
                ExpandShortBranches(doCheckMd.Body);
                MethodReference ccnPosHook = ImportHook(mod, hooksType, "GetColliderCheckActorPosition", 1);
                int patchedCcnPos = 0;
                for (int i = 0; i < doCheckMd.Body.Instructions.Count; i++)
                {
                    Instruction ci = doCheckMd.Body.Instructions[i];
                    if (ci.OpCode == OpCodes.Call || ci.OpCode == OpCodes.Callvirt)
                    {
                        MethodReference mr = ci.Operand as MethodReference;
                        if (mr != null && mr.Name == "GetActorPosition" && mr.Parameters.Count == 0 &&
                            mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.BattleActor")
                        {
                            ci.OpCode = OpCodes.Call;
                            ci.Operand = ccnPosHook;
                            patchedCcnPos++;
                        }
                    }
                }
                if (patchedCcnPos != 1)
                {
                    throw new InvalidOperationException("Expected 1 GetActorPosition call in ColliderCheckNode::DoCheck, patched " + patchedCcnPos);
                }
            }

            // Item 9: HeroTimeMove::FlyStateGraphicUpdate/FlyStateFrameUpdate & MoveP2PNode::OnGraphicUpate/OnFrameUpdate
            {
                TypeDefinition htmType = RequireType(mod, "Moba.Skill.HeroTimeMove");
                PrependBoolInterceptVoid(
                    RequireMethod(htmType, "FlyStateGraphicUpdate", 1),
                    ImportHook(mod, hooksType, "InterceptOnlineHeroTimeMoveFlyGraphicUpdate", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1)
                );
                PrependBoolInterceptVoid(
                    RequireMethod(htmType, "FlyStateFrameUpdate", 1),
                    ImportHook(mod, hooksType, "InterceptOnlineHeroTimeMoveFlyFrameUpdate", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1)
                );

                TypeDefinition mp2pType = RequireType(mod, "Moba.Skill.MoveP2PNode");
                PrependBoolInterceptVoid(
                    RequireMethod(mp2pType, "OnGraphicUpate", 1),
                    ImportHook(mod, hooksType, "InterceptOnlineMoveP2PGraphicUpdate", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1)
                );
                PrependBoolInterceptVoid(
                    RequireMethod(mp2pType, "OnFrameUpdate", 1),
                    ImportHook(mod, hooksType, "InterceptOnlineMoveP2PFrameUpdate", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1)
                );
            }

            // Item 10: EffectRandomPlay::RandomCircle(int) & OnFrameUpdate(long)
            {
                TypeDefinition erpType = RequireType(mod, "Moba.Skill.EffectRandomPlay");
                MethodDefinition rcMd = RequireMethod(erpType, "RandomCircle", 1);
                MethodReference rcHook = ImportHook(mod, hooksType, "EvalEffectRandomPlayRandomCircle", 1);
                rcMd.Body.Variables.Clear();
                rcMd.Body.ExceptionHandlers.Clear();
                rcMd.Body.InitLocals = false;
                rcMd.Body.Instructions.Clear();
                {
                    ILProcessor il = rcMd.Body.GetILProcessor();
                    il.Append(il.Create(OpCodes.Ldarg_1));
                    il.Append(il.Create(OpCodes.Call, rcHook));
                    il.Append(il.Create(OpCodes.Ret));
                }

                PrependBoolInterceptVoid(
                    RequireMethod(erpType, "OnFrameUpdate", 1),
                    ImportHook(mod, hooksType, "InterceptOnlineEffectRandomPlayFrameUpdate", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1)
                );
            }

            // Item 11a: BattleActor::GetPosition() authoritative LogicVector3 hook
            {
                TypeDefinition baType = RequireType(mod, "Moba.BattleActor");
                MethodDefinition getLogicPosMd = RequireMethod(baType, "GetPosition", 0);
                MethodReference getLogicPosHook = ImportHook(mod, hooksType, "GetBattleActorLogicPosition", 1);
                getLogicPosMd.Body.Variables.Clear();
                getLogicPosMd.Body.ExceptionHandlers.Clear();
                getLogicPosMd.Body.InitLocals = false;
                getLogicPosMd.Body.Instructions.Clear();
                {
                    ILProcessor il = getLogicPosMd.Body.GetILProcessor();
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Call, getLogicPosHook));
                    il.Append(il.Create(OpCodes.Ret));
                }

                // Item 11d: BattleActor::MyEnterStory(BattleActor) -> IsHumanControlledOperationActor
                MethodDefinition enterStoryMd = RequireMethod(baType, "MyEnterStory", 1);
                ExpandShortBranches(enterStoryMd.Body);
                MethodReference isHumanOpHook = ImportHook(mod, hooksType, "IsHumanControlledOperationActor", 1);
                int patchedStory = 0;
                for (int i = 0; i < enterStoryMd.Body.Instructions.Count; i++)
                {
                    Instruction ci = enterStoryMd.Body.Instructions[i];
                    if (ci.OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ci.Operand as MethodReference;
                        if (mr != null && mr.Name == "isPlayer" && mr.Parameters.Count == 1 &&
                            mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.BattleUitls")
                        {
                            ci.Operand = isHumanOpHook;
                            patchedStory++;
                        }
                    }
                }
                if (patchedStory != 1)
                {
                    throw new InvalidOperationException("Expected 1 BattleUitls::isPlayer call in BattleActor::MyEnterStory, patched " + patchedStory);
                }
            }

            // Item 11b: MapBaseY::GetBaseYAndAdjust(Vector3) & PathMgr::SetPath(List<LogicVector3>)
            {
                MethodDefinition baseYMd = RequireMethod(RequireType(mod, "Moba.MeshMap.MapBaseY"), "GetBaseYAndAdjust", 1);
                MethodReference baseYHook = ImportHook(mod, hooksType, "GetMapBaseYAndAdjust", 2);
                baseYMd.Body.Variables.Clear();
                baseYMd.Body.ExceptionHandlers.Clear();
                baseYMd.Body.InitLocals = false;
                baseYMd.Body.Instructions.Clear();
                {
                    ILProcessor il = baseYMd.Body.GetILProcessor();
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Ldarg_1));
                    il.Append(il.Create(OpCodes.Call, baseYHook));
                    il.Append(il.Create(OpCodes.Ret));
                }

                PrependBoolInterceptVoid(
                    RequireMethod(RequireType(mod, "Moba.Move.PathMgr"), "SetPath", 1),
                    ImportHook(mod, hooksType, "InterceptOnlinePathMgrSetPath", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1)
                );
            }

            // Item 11c: BattleCreator::UpdateHeroPos(BattleStage) -> fixed symmetric 5v5 blue_HeroSeekPath {7, 6, 1, 6, 1}
            {
                MethodDefinition updateHeroPosMd = RequireMethod(RequireType(mod, "Moba.BattleCreator"), "UpdateHeroPos", 1);
                ExpandShortBranches(updateHeroPosMd.Body);
                MethodReference eff5v5CntHook = ImportHook(mod, hooksType, "GetEffectiveUpdateHeroPos5v5Count", 1);
                int patched5v5Cnt = 0;
                for (int i = 0; i < updateHeroPosMd.Body.Instructions.Count; i++)
                {
                    Instruction ci = updateHeroPosMd.Body.Instructions[i];
                    if (ci.OpCode == OpCodes.Ldfld)
                    {
                        FieldReference fr = ci.Operand as FieldReference;
                        if (fr != null && fr.Name == "dw5V5Count")
                        {
                            ci.OpCode = OpCodes.Call;
                            ci.Operand = eff5v5CntHook;
                            patched5v5Cnt++;
                        }
                    }
                }
                if (patched5v5Cnt != 1)
                {
                    throw new InvalidOperationException("Expected 1 dw5V5Count read in BattleCreator::UpdateHeroPos, patched " + patched5v5Cnt);
                }
            }

            // Item 11e: Clone 1914 & Unlimited 1913 mainland ID closure
            PrependTriStateIntOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.MobaGameType"), "GetMainlandIDByGameType", 3),
                ImportHook(mod, hooksType, "TryGetOnlineMainlandIdByGameType", 3),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_2)
            );
            PrependSentinelIntOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.PVCSpawnMgr"), "GetFriendMonsterPathID", 1),
                int.MinValue,
                ImportHook(mod, hooksType, "TryGetOnlineFriendMonsterPathId", 1),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            InsertBeforeEveryRet(
                RequireMethod(RequireType(mod, "Moba.AIMapPathSystem"), "InitMapPathID", 0),
                ImportHook(mod, hooksType, "OnAfterAIMapPathSystemInitMapPathId", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            // v8.1 Root Fix (Room 407360 single-client splits at F=1680/2205/2220/2295):
            // Seal all 4 local-only authoritative state mutations inside Moba.BattleIndicator:
            //   1) ShowDirLightRing(6 args): stop overwriting player.currOperation.skill & mutating mTargetList
            //   2) ShowFingerDownIndicator(2 args): replace BattleActorPicker::GetNearEnemy with pure read-only scan
            //   3) UpdateHalo(): keep visual halo only; move dead/outViewRange curAim+ResetAllUsed into symmetric 10-hero loop
            //   4) AIChangeTargetToUI(): disable unilateral SetTarget online
            TypeDefinition indicatorType = RequireType(mod, "Moba.BattleIndicator");
            {
                MethodDefinition showDirMd = RequireMethod(indicatorType, "ShowDirLightRing", 6);
                MethodReference tryOnlineShowDirRef = ImportHook(mod, hooksType, "TryOnlineShowDirLightRing", 4);
                ExpandShortBranches(showDirMd.Body);
                ILProcessor dil = showDirMd.Body.GetILProcessor();
                Instruction origFirst = showDirMd.Body.Instructions[0];
                Instruction first = dil.Create(OpCodes.Ldarg_2); // BattleActor player
                dil.InsertBefore(origFirst, first);
                RetargetBranches(showDirMd.Body, origFirst, first);
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Ldarg_3)); // MobaSkill skill
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Ldarg, showDirMd.Parameters[4])); // ref Vector3 _dir
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Ldarg, showDirMd.Parameters[5])); // ref int _dis
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Call, tryOnlineShowDirRef));
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Dup));
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Ldc_I4_0));
                Instruction popOffline = dil.Create(OpCodes.Pop);
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Blt, popOffline));
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Ldc_I4_0));
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Cgt));
                dil.InsertBefore(origFirst, dil.Create(OpCodes.Ret));
                dil.InsertBefore(origFirst, popOffline);
            }
            {
                MethodDefinition showFingerMd = RequireMethod(indicatorType, "ShowFingerDownIndicator", 2);
                MethodReference getNearEnemyRoRef = ImportHook(mod, hooksType, "GetNearEnemyForIndicator", 2);
                int replacedNearEnemy = 0;
                for (int i = 0; i < showFingerMd.Body.Instructions.Count; i++)
                {
                    Instruction ci = showFingerMd.Body.Instructions[i];
                    if (ci.OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ci.Operand as MethodReference;
                        if (mr != null && mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "Moba.BattleActorPicker" &&
                            mr.Name == "GetNearEnemy" && mr.Parameters.Count == 2)
                        {
                            ci.Operand = getNearEnemyRoRef;
                            replacedNearEnemy++;
                        }
                    }
                }
                if (replacedNearEnemy != 1)
                {
                    throw new InvalidOperationException("Expected 1 BattleActorPicker::GetNearEnemy call in BattleIndicator::ShowFingerDownIndicator, replaced " + replacedNearEnemy);
                }
            }
            PrependBoolInterceptVoid(
                RequireMethod(indicatorType, "UpdateHalo", 0),
                ImportHook(mod, hooksType, "InterceptOnlineUpdateHalo", 0)
            );
            PrependBoolInterceptVoid(
                RequireMethod(indicatorType, "AIChangeTargetToUI", 0),
                ImportHook(mod, hooksType, "IsOnlineMatch", 0)
            );

            // =========================================================================
            // v9 Ultimate Sync Seals + Gameplay Fixes (Dead-Slow, Super-Creep, Auto-Boots)
            // =========================================================================

            // v9-A1: BattleActor::GetActorGroundPosition() -> pure logic LogicTransform.position online
            {
                TypeDefinition actorType = RequireType(mod, "Moba.BattleActor");
                MethodDefinition getGroundMd = RequireMethod(actorType, "GetActorGroundPosition", 0);
                MethodReference tryGetGroundRef = ImportHook(mod, hooksType, "TryGetOnlineActorGroundPosition", 2);
                ExpandShortBranches(getGroundMd.Body);
                getGroundMd.Body.InitLocals = true;
                VariableDefinition vRes = new VariableDefinition(getGroundMd.ReturnType);
                getGroundMd.Body.Variables.Add(vRes);
                ILProcessor gil = getGroundMd.Body.GetILProcessor();
                Instruction origFirst = getGroundMd.Body.Instructions[0];
                Instruction first = gil.Create(OpCodes.Ldarg_0);
                gil.InsertBefore(origFirst, first);
                RetargetBranches(getGroundMd.Body, origFirst, first);
                gil.InsertBefore(origFirst, gil.Create(OpCodes.Ldloca, vRes));
                gil.InsertBefore(origFirst, gil.Create(OpCodes.Call, tryGetGroundRef));
                gil.InsertBefore(origFirst, gil.Create(OpCodes.Brfalse, origFirst));
                gil.InsertBefore(origFirst, gil.Create(OpCodes.Ldloc, vRes));
                gil.InsertBefore(origFirst, gil.Create(OpCodes.Ret));
            }

            // v9-P0-1: BeatBackState::Update() & OnStateExit() -> visual-only knockup height online (0 writes to LogicTransform.position)
            {
                TypeDefinition beatBackType = RequireType(mod, "BeatBackState");
                PrependBoolInterceptVoid(
                    RequireMethod(beatBackType, "Update", 0),
                    ImportHook(mod, hooksType, "InterceptOnlineBeatBackUpdate", 1),
                    Instruction.Create(OpCodes.Ldarg_0)
                );
                PrependBoolInterceptVoid(
                    RequireMethod(beatBackType, "OnStateExit", 0),
                    ImportHook(mod, hooksType, "InterceptOnlineBeatBackOnExit", 1),
                    Instruction.Create(OpCodes.Ldarg_0)
                );
            }

            // v9-P0-2: SkillFlowMgr::GraphicUpdate() -> never ForceFinished() authoritative SkillFlow on render exception
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.Skill.SkillFlowMgr"), "GraphicUpdate", 1),
                ImportHook(mod, hooksType, "InterceptOnlineSkillFlowGraphicUpdate", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            // v9-P0-3: EffectOnActorNode::OnStart() & EffectOnActorNodeExtend::CreateEffectObject() -> never early SetFinished() on missing bone online
            {
                MethodReference isOnlineRef = ImportHook(mod, hooksType, "IsOnlineMatch", 0);

                // EffectOnActorNode::OnStart: when online, redirect the early (mStartOutput.Go; SetFinished; ret) to the main mStartOutput.Go block
                MethodDefinition effStartMd = RequireMethod(RequireType(mod, "Moba.Skill.EffectOnActorNode"), "OnStart", 1);
                ExpandShortBranches(effStartMd.Body);
                var eIns = effStartMd.Body.Instructions;
                Instruction earlyGoStart = null;
                Instruction mainGoStart = null;
                for (int i = 0; i < eIns.Count; i++)
                {
                    if (eIns[i].OpCode == OpCodes.Ldfld)
                    {
                        FieldReference fr = eIns[i].Operand as FieldReference;
                        if (fr != null && fr.Name == "mStartOutput" && i >= 1 && eIns[i - 1].OpCode == OpCodes.Ldarg_0)
                        {
                            if (earlyGoStart == null) earlyGoStart = eIns[i - 1];
                            else if (mainGoStart == null) { mainGoStart = eIns[i - 1]; break; }
                        }
                    }
                }
                if (earlyGoStart == null || mainGoStart == null)
                {
                    throw new InvalidOperationException("Failed to locate early/main mStartOutput.Go in Moba.Skill.EffectOnActorNode::OnStart");
                }
                ILProcessor eil = effStartMd.Body.GetILProcessor();
                Instruction eChk = eil.Create(OpCodes.Call, isOnlineRef);
                eil.InsertBefore(earlyGoStart, eChk);
                RetargetBranches(effStartMd.Body, earlyGoStart, eChk);
                eil.InsertBefore(earlyGoStart, eil.Create(OpCodes.Brtrue, mainGoStart));

                // EffectOnActorNodeExtend::CreateEffectObject: when online, return cleanly instead of calling mStartOutput.Go + SetFinished
                MethodDefinition effExtCreateMd = RequireMethod(RequireType(mod, "Moba.Skill.EffectOnActorNodeExtend"), "CreateEffectObject", 0);
                ExpandShortBranches(effExtCreateMd.Body);
                var xIns = effExtCreateMd.Body.Instructions;
                Instruction extEarlyStart = null;
                Instruction extEarlyRet = null;
                for (int i = 0; i < xIns.Count; i++)
                {
                    if (xIns[i].OpCode == OpCodes.Ldfld)
                    {
                        FieldReference fr = xIns[i].Operand as FieldReference;
                        if (fr != null && fr.Name == "mStartOutput" && i >= 1 && xIns[i - 1].OpCode == OpCodes.Ldarg_0)
                        {
                            extEarlyStart = xIns[i - 1];
                            for (int k = i; k < xIns.Count && k < i + 12; k++)
                            {
                                if (xIns[k].OpCode == OpCodes.Ret) { extEarlyRet = xIns[k]; break; }
                            }
                            break;
                        }
                    }
                }
                if (extEarlyStart == null || extEarlyRet == null)
                {
                    throw new InvalidOperationException("Failed to locate early mStartOutput.Go/Ret in Moba.Skill.EffectOnActorNodeExtend::CreateEffectObject");
                }
                ILProcessor xil = effExtCreateMd.Body.GetILProcessor();
                Instruction xChk = xil.Create(OpCodes.Call, isOnlineRef);
                xil.InsertBefore(extEarlyStart, xChk);
                RetargetBranches(effExtCreateMd.Body, extEarlyStart, xChk);
                xil.InsertBefore(extEarlyStart, xil.Create(OpCodes.Brtrue, extEarlyRet));
            }

            // v9-P1-4: CameraTweenFollow::OnStart() -> immediate symmetric SetFinished on all 10 clients online
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.Skill.CameraTweenFollow"), "OnStart", 1),
                ImportHook(mod, hooksType, "InterceptOnlineCameraTweenFollowStart", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            // v9-P1-5: BevActionFollowTarget::UpdatePosition() -> remove local GetControlPlayer().GetActorList() ±90 deg asymmetry
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.BevActionFollowTarget"), "UpdatePosition", 1),
                ImportHook(mod, hooksType, "InterceptOnlineBevActionFollowTargetUpdatePosition", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            // v9-P1-6: ReboundEffect::OnGraphicUpate() visual only; fire GraphicEnd deterministically in SetArrive()
            {
                TypeDefinition reboundType = RequireType(mod, "Moba.Skill.ReboundEffect");
                PrependBoolInterceptVoid(
                    RequireMethod(reboundType, "OnGraphicUpate", 1),
                    ImportHook(mod, hooksType, "InterceptOnlineReboundEffectGraphicUpdate", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1)
                );
                InsertBeforeEveryRet(
                    RequireMethod(reboundType, "SetArrive", 0),
                    ImportHook(mod, hooksType, "OnOnlineReboundEffectLogicArrive", 1),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
                );
            }

            // v9-P1-7: BlackFlash & UIInteractiveSliderSkillNode::OnGraphicUpate() -> skip render-driven guide logic online
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.Skill.BlackFlash"), "OnGraphicUpate", 1),
                ImportHook(mod, hooksType, "IsOnlineMatch", 0)
            );
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.Skill.UIInteractiveSliderSkillNode"), "OnGraphicUpate", 1),
                ImportHook(mod, hooksType, "IsOnlineMatch", 0)
            );

            // v9-P2-9: DamageCalculator::CalcHitValue() -> ignore local-only BattleUitls::IsPlayer attakPowerMulti online
            {
                MethodDefinition calcHitMd = RequireMethod(RequireType(mod, "MAMI_Logic.DamageCalculator"), "CalcHitValue", 0);
                MethodReference isPlayerDmgRef = ImportHook(mod, hooksType, "IsPlayerForDamageMultiplier", 1);
                int replacedDmgPlayer = 0;
                for (int i = 0; i < calcHitMd.Body.Instructions.Count; i++)
                {
                    Instruction ci = calcHitMd.Body.Instructions[i];
                    if (ci.OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ci.Operand as MethodReference;
                        if (mr != null && mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "Moba.BattleUitls" &&
                            mr.Name == "IsPlayer" && mr.Parameters.Count == 1)
                        {
                            ci.Operand = isPlayerDmgRef;
                            replacedDmgPlayer++;
                        }
                    }
                }
                if (replacedDmgPlayer != 1)
                {
                    throw new InvalidOperationException("Expected 1 BattleUitls::IsPlayer in DamageCalculator::CalcHitValue, replaced " + replacedDmgPlayer);
                }
            }

            // v9-A2-1/2/3: Deterministic sorted Dictionary traversals in logic ticks
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.ActorAIEventSystem"), "OnFixedUpdate", 0),
                ImportHook(mod, hooksType, "InterceptOnlineActorAIEventFixedUpdate", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.Skill.RangeHitInterval"), "OnFrameUpdate", 1),
                ImportHook(mod, hooksType, "InterceptOnlineRangeHitIntervalFrameUpdate", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.PVCSpawnMgr"), "OnFixedUpdate", 0),
                ImportHook(mod, hooksType, "InterceptOnlinePVCSpawnFixedUpdate", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // v9-B1: Guard BattleActor::OnFinishQianYao & OnNormalAttackBreakFinishQianYao so non-player actors never clear SkillHandlerMgr.Instance.isDownMoved
            {
                TypeDefinition actorType = RequireType(mod, "Moba.BattleActor");
                MethodReference qyGuardRef = ImportHook(mod, hooksType, "OnActorQianYaoClearDownMovedGuarded", 1);
                MethodDefinition[] qyMethods = new MethodDefinition[]
                {
                    RequireMethod(actorType, "OnFinishQianYao", 1),
                    RequireMethod(actorType, "OnNormalAttackBreakFinishQianYao", 0)
                };
                for (int m = 0; m < qyMethods.Length; m++)
                {
                    MethodDefinition qmd = qyMethods[m];
                    ExpandShortBranches(qmd.Body);
                    var qIns = qmd.Body.Instructions;
                    int patchedCount = 0;
                    for (int i = 0; i < qIns.Count; i++)
                    {
                        if (qIns[i].OpCode == OpCodes.Stfld)
                        {
                            FieldReference fr = qIns[i].Operand as FieldReference;
                            if (fr != null && fr.Name == "isDownMoved" && fr.DeclaringType != null &&
                                (fr.DeclaringType.FullName == "SkillHandlerMgr" || fr.DeclaringType.FullName == "Moba.SkillHandlerMgr"))
                            {
                                // Stack before stfld: [mgrInstance, 0(false)]. Pop both and call guarded helper(this).
                                ILProcessor qil = qmd.Body.GetILProcessor();
                                Instruction stIns = qIns[i];
                                Instruction pop1 = qil.Create(OpCodes.Pop);
                                qil.InsertBefore(stIns, pop1);
                                RetargetBranches(qmd.Body, stIns, pop1);
                                qil.InsertBefore(stIns, qil.Create(OpCodes.Pop));
                                qil.InsertBefore(stIns, qil.Create(OpCodes.Ldarg_0));
                                stIns.OpCode = OpCodes.Call;
                                stIns.Operand = qyGuardRef;
                                patchedCount++;
                                i += 3;
                            }
                        }
                    }
                    if (patchedCount != 1)
                    {
                        throw new InvalidOperationException("Expected 1 isDownMoved stfld in " + qmd.FullName + ", patched " + patchedCount);
                    }
                }
            }

            // v9-B2: BattleIndicator::ShowCircSpecialAreaLightRing -> replace sceneObjTransform.position with deterministic logic position online
            {
                MethodDefinition showCircMd = RequireMethod(indicatorType, "ShowCircSpecialAreaLightRing", 4);
                MethodReference getActorInfoPosRef = ImportHook(mod, hooksType, "GetActorInfoPositionFloat", 1);
                ExpandShortBranches(showCircMd.Body);
                var cIns = showCircMd.Body.Instructions;
                int replacedPos = 0;
                for (int i = 0; i + 1 < cIns.Count; i++)
                {
                    if (cIns[i + 1].OpCode == OpCodes.Callvirt)
                    {
                        bool isSceneObjTrans = false;
                        if (cIns[i].OpCode == OpCodes.Ldfld)
                        {
                            FieldReference fr = cIns[i].Operand as FieldReference;
                            isSceneObjTrans = fr != null && fr.Name == "sceneObjTransform";
                        }
                        else if (cIns[i].OpCode == OpCodes.Callvirt || cIns[i].OpCode == OpCodes.Call)
                        {
                            MethodReference trMr = cIns[i].Operand as MethodReference;
                            isSceneObjTrans = trMr != null && trMr.Name == "get_sceneObjTransform";
                        }
                        MethodReference mr = cIns[i + 1].Operand as MethodReference;
                        if (isSceneObjTrans &&
                            mr != null && mr.Name == "get_position" && mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "UnityEngine.Transform")
                        {
                            cIns[i].OpCode = OpCodes.Call;
                            cIns[i].Operand = getActorInfoPosRef;
                            cIns[i + 1].OpCode = OpCodes.Nop;
                            cIns[i + 1].Operand = null;
                            replacedPos++;
                        }
                    }
                }
                if (replacedPos < 1)
                {
                    throw new InvalidOperationException("Expected >=1 sceneObjTransform.position in ShowCircSpecialAreaLightRing, replaced " + replacedPos);
                }
            }

            // v9-B3: BattleActorPicker::PickSrceen(Vector2) -> route taps safely & block unhooked click-move bypass online
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "Moba.BattleActorPicker"), "PickSrceen", 1),
                ImportHook(mod, hooksType, "InterceptOnlinePickScreen", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // v9-DeadSlow (Online + Offline): Protect iDieRemove == 1 (dieClean == false) buffs in ChangeAttrEffect::OnDie
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "MAMI_Logic.ChangeAttrEffect"), "OnDie", 1),
                ImportHook(mod, hooksType, "ShouldSkipDieKeepChangeAttrOnDie", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // Restore equipment before reloading passive buffs, exactly once per rebirth.
            MethodDefinition rebornHero = RequireMethod(RequireType(mod, "Moba.BattleHero"), "Reborn", 0);
            Instruction resetPassives = EconomyCall(rebornHero, "ReSetAll");
            ReplaceEconomyBlock(rebornHero, resetPassives.Previous.Previous, resetPassives.Next,
                Instruction.Create(OpCodes.Call, ImportHook(mod, hooksType, "OnHeroRebornRestoreArmBuffs", 1)));

            // v9-SuperCreep (Online + Offline): Track high-tower/barracks destruction & spawn super-creeps per lane
            InsertBeforeEveryRet(
                RequireMethod(RequireType(mod, "Moba.BattleActor"), "OnDead", 1),
                ImportHook(mod, hooksType, "OnBuildingOrTowerDeadForSuperCreep", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            InsertBeforeEveryRet(
                RequireMethod(RequireType(mod, "Moba.PVCSpawnMgr"), "SpawnGroupBattleActor", 3),
                ImportHook(mod, hooksType, "OnAfterPVCSpawnGroup", 4),
                il => new Instruction[]
                {
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldarg_1),
                    il.Create(OpCodes.Ldarg_2),
                    il.Create(OpCodes.Ldarg_3)
                }
            );

            Console.WriteLine("[WemobaPatcher] Applied v9 ultimate sync seals (13 mines), dead-slow root fix, auto-boots fix, super-creep hooks, and target-switch/blackbox/replay support.");
        }

        private static TypeDefinition FindTypeSupportingNested(ModuleDefinition mod, string typeName)
        {
            return ResolveTypeSupportingNested(mod, typeName);
        }

        // =========================================================================
        // DEV_HOTFIX=1 Automatic PATCHER_ABI Calculation, ABI Verification & Zero-Crash Bootstrap
        // =========================================================================

        private const string RuntimeAssemblyNameConst = "WemobaLanRuntime";
        private const string FallbackRuntimeResourceName = "WemobaLanRuntime.fallback.dll";

        private static bool IsWemobaLanRuntimeScope(IMetadataScope scope)
        {
            if (scope == null)
            {
                return false;
            }
            AssemblyNameReference anr = scope as AssemblyNameReference;
            if (anr != null)
            {
                return string.Equals(anr.Name, RuntimeAssemblyNameConst, StringComparison.Ordinal);
            }
            ModuleDefinition md = scope as ModuleDefinition;
            if (md != null && md.Assembly != null && md.Assembly.Name != null)
            {
                return string.Equals(md.Assembly.Name.Name, RuntimeAssemblyNameConst, StringComparison.Ordinal);
            }
            return string.Equals(scope.Name, RuntimeAssemblyNameConst, StringComparison.Ordinal) ||
                   string.Equals(scope.Name, RuntimeAssemblyNameConst + ".dll", StringComparison.Ordinal);
        }

        private static bool TypeReferencesWemobaLanRuntime(TypeReference tr)
        {
            if (tr == null)
            {
                return false;
            }
            GenericInstanceType git = tr as GenericInstanceType;
            if (git != null)
            {
                if (TypeReferencesWemobaLanRuntime(git.ElementType))
                {
                    return true;
                }
                for (int i = 0; i < git.GenericArguments.Count; i++)
                {
                    if (TypeReferencesWemobaLanRuntime(git.GenericArguments[i]))
                    {
                        return true;
                    }
                }
            }
            TypeSpecification ts = tr as TypeSpecification;
            if (ts != null)
            {
                return TypeReferencesWemobaLanRuntime(ts.ElementType);
            }
            if (IsWemobaLanRuntimeScope(tr.Scope))
            {
                return true;
            }
            if (tr.DeclaringType != null && TypeReferencesWemobaLanRuntime(tr.DeclaringType))
            {
                return true;
            }
            return false;
        }

        private static bool MemberReferencesWemobaLanRuntime(MemberReference mr)
        {
            if (mr == null)
            {
                return false;
            }
            if (TypeReferencesWemobaLanRuntime(mr.DeclaringType))
            {
                return true;
            }
            MethodReference meth = mr as MethodReference;
            if (meth != null)
            {
                if (TypeReferencesWemobaLanRuntime(meth.ReturnType))
                {
                    return true;
                }
                for (int i = 0; i < meth.Parameters.Count; i++)
                {
                    if (TypeReferencesWemobaLanRuntime(meth.Parameters[i].ParameterType))
                    {
                        return true;
                    }
                }
                GenericInstanceMethod gim = meth as GenericInstanceMethod;
                if (gim != null)
                {
                    for (int i = 0; i < gim.GenericArguments.Count; i++)
                    {
                        if (TypeReferencesWemobaLanRuntime(gim.GenericArguments[i]))
                        {
                            return true;
                        }
                    }
                }
            }
            FieldReference fld = mr as FieldReference;
            if (fld != null && TypeReferencesWemobaLanRuntime(fld.FieldType))
            {
                return true;
            }
            return false;
        }

        private static bool MethodReferencesWemobaLanRuntime(MethodDefinition md)
        {
            if (md == null)
            {
                return false;
            }
            if (TypeReferencesWemobaLanRuntime(md.ReturnType))
            {
                return true;
            }
            for (int i = 0; i < md.Parameters.Count; i++)
            {
                if (TypeReferencesWemobaLanRuntime(md.Parameters[i].ParameterType))
                {
                    return true;
                }
            }
            if (!md.HasBody)
            {
                return false;
            }
            if (md.Body.HasVariables)
            {
                for (int i = 0; i < md.Body.Variables.Count; i++)
                {
                    if (TypeReferencesWemobaLanRuntime(md.Body.Variables[i].VariableType))
                    {
                        return true;
                    }
                }
            }
            if (md.Body.HasExceptionHandlers)
            {
                for (int i = 0; i < md.Body.ExceptionHandlers.Count; i++)
                {
                    if (TypeReferencesWemobaLanRuntime(md.Body.ExceptionHandlers[i].CatchType))
                    {
                        return true;
                    }
                }
            }
            var ins = md.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                object op = ins[i].Operand;
                if (op == null)
                {
                    continue;
                }
                TypeReference tr = op as TypeReference;
                if (tr != null && TypeReferencesWemobaLanRuntime(tr))
                {
                    return true;
                }
                MemberReference mr = op as MemberReference;
                if (mr != null && MemberReferencesWemobaLanRuntime(mr))
                {
                    return true;
                }
            }
            return false;
        }

        private static string FormatCanonicalMethodAbiEntry(MethodReference mr)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("METHOD|");
            sb.Append(mr.HasThis ? "instance" : "static");
            sb.Append('|');
            sb.Append(mr.ReturnType.FullName);
            sb.Append('|');
            sb.Append(mr.DeclaringType.FullName);
            sb.Append("::");
            sb.Append(mr.Name);
            sb.Append('(');
            for (int i = 0; i < mr.Parameters.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append(mr.Parameters[i].ParameterType.FullName);
            }
            sb.Append(')');
            return sb.ToString();
        }

        private static string FormatCanonicalFieldAbiEntry(FieldReference fr)
        {
            return "FIELD|" + fr.FieldType.FullName + "|" + fr.DeclaringType.FullName + "::" + fr.Name;
        }

        private static void RecordRuntimeTypeRef(HashSet<string> set, TypeReference tr)
        {
            if (tr == null)
            {
                return;
            }
            TypeReference elem = tr.GetElementType();
            if (elem != null && IsWemobaLanRuntimeScope(elem.Scope))
            {
                set.Add("TYPE|" + elem.FullName);
            }
        }

        private static void RecordRuntimeMemberRef(HashSet<string> set, MemberReference mr)
        {
            if (mr == null || mr.DeclaringType == null)
            {
                return;
            }
            RecordRuntimeTypeRef(set, mr.DeclaringType);
            TypeReference declElem = mr.DeclaringType.GetElementType();
            if (declElem == null || !IsWemobaLanRuntimeScope(declElem.Scope))
            {
                return;
            }
            MethodReference meth = mr as MethodReference;
            if (meth != null)
            {
                MethodReference elemMeth = meth.GetElementMethod();
                set.Add(FormatCanonicalMethodAbiEntry(elemMeth));
                return;
            }
            FieldReference fld = mr as FieldReference;
            if (fld != null)
            {
                set.Add(FormatCanonicalFieldAbiEntry(fld));
            }
        }

        private static void ScanTypeInstructionsForRuntimeSymbols(TypeDefinition td, HashSet<string> set)
        {
            foreach (FieldDefinition fd in td.Fields)
            {
                RecordRuntimeTypeRef(set, fd.FieldType);
            }
            foreach (MethodDefinition md in td.Methods)
            {
                RecordRuntimeTypeRef(set, md.ReturnType);
                for (int i = 0; i < md.Parameters.Count; i++)
                {
                    RecordRuntimeTypeRef(set, md.Parameters[i].ParameterType);
                }
                if (md.HasBody)
                {
                    if (md.Body.HasVariables)
                    {
                        for (int i = 0; i < md.Body.Variables.Count; i++)
                        {
                            RecordRuntimeTypeRef(set, md.Body.Variables[i].VariableType);
                        }
                    }
                    var ins = md.Body.Instructions;
                    for (int i = 0; i < ins.Count; i++)
                    {
                        object op = ins[i].Operand;
                        if (op == null) continue;
                        TypeReference tr = op as TypeReference;
                        if (tr != null)
                        {
                            RecordRuntimeTypeRef(set, tr);
                            continue;
                        }
                        MemberReference mr = op as MemberReference;
                        if (mr != null)
                        {
                            RecordRuntimeMemberRef(set, mr);
                        }
                    }
                }
            }
            if (td.HasNestedTypes)
            {
                foreach (TypeDefinition nt in td.NestedTypes)
                {
                    ScanTypeInstructionsForRuntimeSymbols(nt, set);
                }
            }
        }

        private static string CollectPatcherAbiAndSymbols(ModuleDefinition mod, out List<string> sortedSymbols)
        {
            HashSet<string> symbolSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (TypeReference tr in mod.GetTypeReferences())
            {
                RecordRuntimeTypeRef(symbolSet, tr);
            }
            foreach (MemberReference mr in mod.GetMemberReferences())
            {
                RecordRuntimeMemberRef(symbolSet, mr);
            }
            foreach (TypeDefinition td in mod.Types)
            {
                ScanTypeInstructionsForRuntimeSymbols(td, symbolSet);
            }

            sortedSymbols = new List<string>(symbolSet);
            sortedSymbols.Sort(StringComparer.Ordinal);
            if (sortedSymbols.Count == 0)
            {
                throw new InvalidOperationException("CollectPatcherAbiAndSymbols found 0 WemobaLanRuntime references in Assembly-CSharp.dll!");
            }

            string canonical = string.Join("\n", sortedSymbols.ToArray()) + "\n";
            string fullSha = ComputeSha256Hex(Encoding.UTF8.GetBytes(canonical)).ToLowerInvariant();
            return fullSha.Substring(0, 16);
        }

        private static bool IsTypePublicChain(TypeDefinition td)
        {
            TypeDefinition cur = td;
            while (cur != null)
            {
                if (cur.IsNested)
                {
                    if (!cur.IsNestedPublic)
                    {
                        return false;
                    }
                }
                else if (!cur.IsPublic)
                {
                    return false;
                }
                cur = cur.DeclaringType;
            }
            return td != null;
        }

        private static TypeDefinition ResolveRuntimeTypeDef(ModuleDefinition rtMod, string fullName)
        {
            if (fullName.IndexOf('/') < 0)
            {
                return rtMod.GetType(fullName);
            }
            string[] parts = fullName.Split('/');
            TypeDefinition cur = rtMod.GetType(parts[0]);
            for (int i = 1; i < parts.Length && cur != null; i++)
            {
                TypeDefinition found = null;
                foreach (TypeDefinition nt in cur.NestedTypes)
                {
                    if (nt.Name == parts[i])
                    {
                        found = nt;
                        break;
                    }
                }
                cur = found;
            }
            return cur;
        }

        private static void VerifyHotfixAbiAgainstRuntimeModule(ModuleDefinition rtMod, IList<string> symbols)
        {
            List<string> missing = new List<string>();
            for (int i = 0; i < symbols.Count; i++)
            {
                string entry = symbols[i].Trim();
                if (entry.Length == 0 || entry[0] == '#')
                {
                    continue;
                }
                if (entry.StartsWith("TYPE|", StringComparison.Ordinal))
                {
                    string tName = entry.Substring(5);
                    TypeDefinition td = ResolveRuntimeTypeDef(rtMod, tName);
                    if (td == null || !IsTypePublicChain(td))
                    {
                        missing.Add(entry);
                    }
                }
                else if (entry.StartsWith("METHOD|", StringComparison.Ordinal))
                {
                    // METHOD|static|RetType|DeclType::Name(P1,P2)
                    string body = entry.Substring(7);
                    int p1 = body.IndexOf('|');
                    int p2 = (p1 >= 0) ? body.IndexOf('|', p1 + 1) : -1;
                    if (p1 <= 0 || p2 <= p1)
                    {
                        throw new InvalidOperationException("Malformed METHOD ABI symbol line: " + entry);
                    }
                    string kind = body.Substring(0, p1);
                    string rest = body.Substring(p2 + 1);
                    int sep = rest.IndexOf("::", StringComparison.Ordinal);
                    int lp = (sep > 0) ? rest.IndexOf('(', sep + 2) : -1;
                    if (sep <= 0 || lp <= sep)
                    {
                        throw new InvalidOperationException("Malformed METHOD target in ABI line: " + entry);
                    }
                    string declName = rest.Substring(0, sep);
                    TypeDefinition td = ResolveRuntimeTypeDef(rtMod, declName);
                    bool matched = false;
                    if (td != null && IsTypePublicChain(td))
                    {
                        foreach (MethodDefinition md in td.Methods)
                        {
                            if (!md.IsPublic)
                            {
                                continue;
                            }
                            string candKind = md.HasThis ? "instance" : "static";
                            if (candKind != kind)
                            {
                                continue;
                            }
                            if (string.Equals(FormatCanonicalMethodAbiEntry(md), entry, StringComparison.Ordinal))
                            {
                                matched = true;
                                break;
                            }
                        }
                    }
                    if (!matched)
                    {
                        missing.Add(entry);
                    }
                }
                else if (entry.StartsWith("FIELD|", StringComparison.Ordinal))
                {
                    string body = entry.Substring(6);
                    int p1 = body.IndexOf('|');
                    int sep = (p1 > 0) ? body.IndexOf("::", p1 + 1, StringComparison.Ordinal) : -1;
                    if (p1 <= 0 || sep <= p1)
                    {
                        throw new InvalidOperationException("Malformed FIELD ABI symbol line: " + entry);
                    }
                    string declName = body.Substring(p1 + 1, sep - (p1 + 1));
                    TypeDefinition td = ResolveRuntimeTypeDef(rtMod, declName);
                    bool matched = false;
                    if (td != null && IsTypePublicChain(td))
                    {
                        foreach (FieldDefinition fd in td.Fields)
                        {
                            if (fd.IsPublic && string.Equals(FormatCanonicalFieldAbiEntry(fd), entry, StringComparison.Ordinal))
                            {
                                matched = true;
                                break;
                            }
                        }
                    }
                    if (!matched)
                    {
                        missing.Add(entry);
                    }
                }
                else
                {
                    throw new InvalidOperationException("Unrecognized ABI symbol entry: " + entry);
                }
            }

            if (missing.Count > 0)
            {
                StringBuilder err = new StringBuilder();
                err.AppendLine("Hotfix ABI symbol verification FAILED! Missing or altered symbols in WemobaLanRuntime.dll (" + missing.Count + "):");
                for (int i = 0; i < missing.Count; i++)
                {
                    err.AppendLine("  - " + missing[i]);
                }
                throw new InvalidOperationException(err.ToString());
            }
        }

        private static void VerifyHotfixAbiCli(string runtimeDllPath, string abiSymbolsPath)
        {
            if (!File.Exists(runtimeDllPath))
            {
                throw new FileNotFoundException("Runtime DLL not found: " + runtimeDllPath);
            }
            if (!File.Exists(abiSymbolsPath))
            {
                throw new FileNotFoundException("ABI symbols file not found: " + abiSymbolsPath);
            }
            string[] rawLines = File.ReadAllLines(abiSymbolsPath, Encoding.UTF8);
            List<string> symbols = new List<string>();
            for (int i = 0; i < rawLines.Length; i++)
            {
                string s = rawLines[i].Trim();
                if (s.Length > 0 && s[0] != '#')
                {
                    symbols.Add(s);
                }
            }
            if (symbols.Count == 0)
            {
                throw new InvalidOperationException("ABI symbols file is empty: " + abiSymbolsPath);
            }
            using (AssemblyDefinition rtAsm = AssemblyDefinition.ReadAssembly(runtimeDllPath, new ReaderParameters { InMemory = true }))
            {
                VerifyHotfixAbiAgainstRuntimeModule(rtAsm.MainModule, symbols);
            }
            string canonical = string.Join("\n", symbols.ToArray()) + "\n";
            string expectedAbi = ComputeSha256Hex(Encoding.UTF8.GetBytes(canonical)).ToLowerInvariant().Substring(0, 16);
            Console.WriteLine("[WemobaPatcher] Verified all " + symbols.Count + " base-APK hook symbols exist & are public in " + runtimeDllPath + " (PATCHER_ABI=" + expectedAbi + ").");
        }

        private static int MarkRuntimeReferencingMethodsNoInlining(TypeDefinition td)
        {
            int count = 0;
            foreach (MethodDefinition md in td.Methods)
            {
                if (md.HasBody && MethodReferencesWemobaLanRuntime(md))
                {
                    md.NoInlining = true;
                    count++;
                }
            }
            if (td.HasNestedTypes)
            {
                foreach (TypeDefinition nt in td.NestedTypes)
                {
                    count += MarkRuntimeReferencingMethodsNoInlining(nt);
                }
            }
            return count;
        }

        private static void BakeHotfixBootConstants(
            string managedDir,
            string bootDllIn,
            string bootDllOut,
            string patcherAbi,
            string hotfixVersion,
            string hotfixBaseUrl,
            out AssemblyName bootAssemblyName)
        {
            DefaultAssemblyResolver resolver = CreateUnity20Resolver(managedDir, Path.GetDirectoryName(Path.GetFullPath(bootDllIn)));
            ReaderParameters rp = new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadWrite = false,
                InMemory = true
            };

            using (AssemblyDefinition bootAsm = AssemblyDefinition.ReadAssembly(bootDllIn, rp))
            {
                ModuleDefinition bootMod = bootAsm.MainModule;
                for (int i = 0; i < bootMod.AssemblyReferences.Count; i++)
                {
                    if (string.Equals(bootMod.AssemblyReferences[i].Name, RuntimeAssemblyNameConst, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("FORBIDDEN reference from WemobaHotfixBoot.dll to WemobaLanRuntime!");
                    }
                }

                TypeDefinition bootType = bootMod.GetType("WemobaHotfix.WemobaHotfixBoot");
                if (bootType == null)
                {
                    throw new InvalidOperationException("WemobaHotfix.WemobaHotfixBoot not found in " + bootDllIn);
                }

                FieldDefinition abiFd = RequireField(bootType, "BakedPatcherAbi");
                FieldDefinition verFd = RequireField(bootType, "BakedFallbackVersion");
                FieldDefinition urlFd = RequireField(bootType, "BakedHotfixBaseUrl");
                MethodDefinition cctor = FindMethod(bootType, ".cctor", 0);
                if (cctor == null)
                {
                    cctor = new MethodDefinition(
                        ".cctor",
                        MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.Static,
                        bootMod.TypeSystem.Void);
                    cctor.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
                    bootType.Methods.Add(cctor);
                }

                ExpandShortBranches(cctor.Body);
                ILProcessor il = cctor.Body.GetILProcessor();
                Instruction lastRet = cctor.Body.Instructions[cctor.Body.Instructions.Count - 1];
                if (lastRet.OpCode != OpCodes.Ret)
                {
                    throw new InvalidOperationException("Expected trailing ret in WemobaHotfixBoot::.cctor");
                }

                string safeAbi = patcherAbi ?? string.Empty;
                string safeVer = string.IsNullOrEmpty(hotfixVersion) ? "base" : hotfixVersion.Trim();
                string safeUrl = string.IsNullOrEmpty(hotfixBaseUrl) ? string.Empty : hotfixBaseUrl.Trim();

                il.InsertBefore(lastRet, il.Create(OpCodes.Ldstr, safeAbi));
                il.InsertBefore(lastRet, il.Create(OpCodes.Stsfld, abiFd));
                il.InsertBefore(lastRet, il.Create(OpCodes.Ldstr, safeVer));
                il.InsertBefore(lastRet, il.Create(OpCodes.Stsfld, verFd));
                il.InsertBefore(lastRet, il.Create(OpCodes.Ldstr, safeUrl));
                il.InsertBefore(lastRet, il.Create(OpCodes.Stsfld, urlFd));

                string expectedAsmName = Path.GetFileNameWithoutExtension(bootDllOut);
                bootAsm.Name.Name = expectedAsmName;
                bootMod.Name = Path.GetFileName(bootDllOut);
                bootAssemblyName = new AssemblyName(bootAsm.Name.Name, bootAsm.Name.Version);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(bootDllOut)));
                bootAsm.Write(bootDllOut);
            }
        }

        private sealed class AssemblyName
        {
            public readonly string Name;
            public readonly Version Version;
            public AssemblyName(string name, Version version)
            {
                Name = name;
                Version = version;
            }
        }

        private static void ApplyDevHotfixBootstrap(
            ModuleDefinition mod,
            string managedDir,
            string runtimeDllPath,
            string patcherAbi,
            DevHotfixOptions opts)
        {
            // 1. Bake PATCHER_ABI, fallback version tag, and build-time HOTFIX_BASE_URL into WemobaHotfixBoot.dll
            AssemblyName bootName;
            BakeHotfixBootConstants(
                managedDir,
                opts.BootDllIn,
                opts.BootDllOut,
                patcherAbi,
                opts.HotfixVersion,
                opts.HotfixBaseUrl,
                out bootName);

            // 2. Embed WemobaLanRuntime.dll as ECMA-335 .mresource 'WemobaLanRuntime.fallback.dll' inside Assembly-CSharp.dll
            byte[] fallbackRuntimeBytes = File.ReadAllBytes(runtimeDllPath);
            for (int i = mod.Resources.Count - 1; i >= 0; i--)
            {
                if (mod.Resources[i].Name == FallbackRuntimeResourceName)
                {
                    mod.Resources.RemoveAt(i);
                }
            }
            mod.Resources.Add(new EmbeddedResource(FallbackRuntimeResourceName, ManifestResourceAttributes.Public, fallbackRuntimeBytes));

            // 3. Mark EVERY method in Assembly-CSharp.dll referencing WemobaLanRuntime with MethodImplAttributes.NoInlining
            int noInlineCount = 0;
            foreach (TypeDefinition td in mod.Types)
            {
                noInlineCount += MarkRuntimeReferencingMethodsNoInlining(td);
            }

            // 4. Construct clean non-generic MethodReferences to [WemobaHotfixBoot]WemobaHotfix.WemobaHotfixBoot
            //    using local TypeDefinitions (LoginCtrl, MessageBox) so Assembly-CSharp never adds a self-AssemblyRef
            AssemblyNameReference bootAsmRef = null;
            foreach (AssemblyNameReference existing in mod.AssemblyReferences)
            {
                if (existing.Name == bootName.Name)
                {
                    bootAsmRef = existing;
                    break;
                }
            }
            if (bootAsmRef == null)
            {
                bootAsmRef = new AssemblyNameReference(bootName.Name, bootName.Version);
                mod.AssemblyReferences.Add(bootAsmRef);
            }

            TypeReference bootTypeRef = new TypeReference("WemobaHotfix", "WemobaHotfixBoot", mod, bootAsmRef);
            MethodReference registerResolverOnlyRef = new MethodReference("RegisterResolverOnly", mod.TypeSystem.Void, bootTypeRef)
            {
                HasThis = false
            };
            MethodReference ensureRuntimeRef = new MethodReference("EnsureRuntimeLoaded", mod.TypeSystem.Void, bootTypeRef)
            {
                HasThis = false
            };
            MethodReference onLoginShownRef = new MethodReference("OnLoginCtrlShown", mod.TypeSystem.Void, bootTypeRef)
            {
                HasThis = false
            };
            onLoginShownRef.Parameters.Add(new ParameterDefinition(RequireType(mod, "LoginCtrl")));
            MethodReference ensureMsgLayoutRef = new MethodReference("EnsureHotfixMessageBoxLayout", mod.TypeSystem.Void, bootTypeRef)
            {
                HasThis = false
            };
            ensureMsgLayoutRef.Parameters.Add(new ParameterDefinition(RequireType(mod, "MessageBox")));

            // 5a. Ultra-early zero-IO <Module>::.cctor() resolver registration
            TypeDefinition moduleTd = RequireType(mod, "<Module>");
            MethodDefinition modCctor = FindMethod(moduleTd, ".cctor", 0);
            if (modCctor == null)
            {
                modCctor = new MethodDefinition(
                    ".cctor",
                    MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.Static,
                    mod.TypeSystem.Void);
                modCctor.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
                moduleTd.Methods.Add(modCctor);
            }
            if (MethodReferencesWemobaLanRuntime(modCctor))
            {
                throw new InvalidOperationException("JIT SAFETY VIOLATION: <Module>::.cctor references WemobaLanRuntime!");
            }
            PrependVoidCall(modCctor, registerResolverOnlyRef);

            // 5b. Earliest main-thread Scene 0 & StartScene zero-WemobaLanRuntime lifecycle roots
            string[][] earlyRoots = new string[][]
            {
                new string[] { "Launch", "Awake", "0" },
                new string[] { "CLogoSeqframeUICtrl", "Start", "0" },
                new string[] { "UIRoot", "Awake", "0" },
                new string[] { "UICamera", "Awake", "0" },
                new string[] { "UIRect", "OnEnable", "0" },
                new string[] { "UIWidget", "OnStart", "0" },
                new string[] { "NGUITools", "GetSides", "3" },
                new string[] { "UIAnchor", "Awake", "0" },
                new string[] { "UIStretch", "Awake", "0" },
                new string[] { "MAMI.CoreEntry", ".cctor", "0" },
                new string[] { "MAMI.CoreEntry", "Awake", "0" },
                new string[] { "IIPSVersionUpdate", "Start", "0" }
            };

            for (int i = 0; i < earlyRoots.Length; i++)
            {
                string tName = earlyRoots[i][0];
                string mName = earlyRoots[i][1];
                int pCount = int.Parse(earlyRoots[i][2]);
                TypeDefinition td = RequireType(mod, tName);
                MethodDefinition targetMd;
                if (tName == "NGUITools" && mName == "GetSides" && pCount == 3)
                {
                    targetMd = null;
                    foreach (MethodDefinition cand in td.Methods)
                    {
                        if (cand.Name == "GetSides" && cand.Parameters.Count == 3 &&
                            cand.Parameters[0].ParameterType.FullName == "UnityEngine.Camera" &&
                            cand.Parameters[1].ParameterType.FullName == "System.Single" &&
                            cand.Parameters[2].ParameterType.FullName == "UnityEngine.Transform")
                        {
                            targetMd = cand;
                            break;
                        }
                    }
                    if (targetMd == null)
                    {
                        throw new InvalidOperationException("Required overload NGUITools::GetSides(Camera,Single,Transform) not found!");
                    }
                }
                else
                {
                    targetMd = RequireMethod(td, mName, pCount);
                }

                // Mono JIT Iron Law: NEVER inject EnsureRuntimeLoaded into a method that itself references WemobaLanRuntime!
                if (MethodReferencesWemobaLanRuntime(targetMd))
                {
                    throw new InvalidOperationException("JIT SAFETY VIOLATION: Early bootstrap root already references WemobaLanRuntime: " + targetMd.FullName);
                }
                PrependVoidCall(targetMd, ensureRuntimeRef);
                targetMd.NoInlining = true;
                if (MethodReferencesWemobaLanRuntime(targetMd))
                {
                    throw new InvalidOperationException("JIT SAFETY VIOLATION: Post-injection root references WemobaLanRuntime: " + targetMd.FullName);
                }
            }

            // 6. Hook LoginCtrl::Awake/OnShow/returnToLoginUI & MessageBox::OnShow for native login version badge + 2.8s hotfix check
            TypeDefinition loginTd = RequireType(mod, "LoginCtrl");
            InsertBeforeEveryRet(RequireMethod(loginTd, "Awake", 0), onLoginShownRef, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(loginTd, "OnShow", 1), onLoginShownRef, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(loginTd, "returnToLoginUI", 0), onLoginShownRef, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            TypeDefinition msgBoxTd = RequireType(mod, "MessageBox");
            InsertBeforeEveryRet(RequireMethod(msgBoxTd, "OnShow", 1), ensureMsgLayoutRef, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            Console.WriteLine(
                "[WemobaPatcher] Applied DEV_HOTFIX=1 bootstrap: embedded '" + FallbackRuntimeResourceName + "' (" +
                fallbackRuntimeBytes.Length + " bytes, SHA-256=" + ComputeSha256Hex(fallbackRuntimeBytes) +
                "), NoInlining on " + noInlineCount + " runtime-calling methods, armed <Module>::.cctor + " +
                earlyRoots.Length + " zero-Runtime startup roots, baked version='" + (opts.HotfixVersion ?? "") + "'.");
        }

        private static void ApplyRuntimeDataOverlayHooks(ModuleDefinition mod, TypeDefinition hooksType)
        {
            MethodReference overrideTdrRef = ImportHook(mod, hooksType, "OverrideTdrTableBytes", 2);
            MethodReference overrideSfRef = ImportHook(mod, hooksType, "OverrideSkillFlowXml", 2);
            MethodReference overrideBevRef = ImportHook(mod, hooksType, "OverrideBevTreeXml", 2);
            MethodReference overridePvpSpRef = ImportHook(mod, hooksType, "OverridePvpSpawnerBytes", 3);
            MethodReference overridePveSpRef = ImportHook(mod, hooksType, "OverridePveSpawnerBytes", 2);

            // 1. GameDataMgr::OnTableLoadFinished(ErrorCode, string Name, byte[] dataBytes) -> replace arg3 in-place
            TypeDefinition gdmTd = RequireType(mod, "GameDataMgr");
            MethodDefinition onTableMd = RequireMethod(gdmTd, "OnTableLoadFinished", 3);
            ExpandShortBranches(onTableMd.Body);
            ILProcessor gdmIl = onTableMd.Body.GetILProcessor();
            Instruction first = onTableMd.Body.Instructions[0];
            Instruction ldName = gdmIl.Create(OpCodes.Ldarg_2);
            Instruction ldBytes = gdmIl.Create(OpCodes.Ldarg_3);
            Instruction callOv = gdmIl.Create(OpCodes.Call, overrideTdrRef);
            Instruction stBytes = gdmIl.Create(OpCodes.Starg, onTableMd.Parameters[2]);
            gdmIl.InsertBefore(first, ldName);
            gdmIl.InsertBefore(first, ldBytes);
            gdmIl.InsertBefore(first, callOv);
            gdmIl.InsertBefore(first, stBytes);

            // 2. SkillFlowTemplate::ParseTemplatePath (static, arg0=path) & ParseByTextAsset (instance, arg1=path)
            TypeDefinition sfTd = RequireType(mod, "Moba.Skill.SkillFlowTemplate");
            int sfHookCount = 0;
            sfHookCount += WrapTextAssetGetTextWithOverlay(sfTd, "ParseTemplatePath", 2, true, overrideSfRef);
            sfHookCount += WrapTextAssetGetTextWithOverlay(sfTd, "ParseByTextAsset", 2, false, overrideSfRef);
            if (sfHookCount < 2)
            {
                throw new InvalidOperationException("Expected >=2 TextAsset::get_text sites in SkillFlowTemplate, hooked " + sfHookCount);
            }

            // 3. Moba.BevTreeSerializer::LoadXml(int bevID, ref BevTreeEditorBevDcl) -> wrap Encoding::GetString(byte[])
            TypeDefinition bevTd = RequireType(mod, "Moba.BevTreeSerializer");
            MethodDefinition bevLoadMd = RequireMethod(bevTd, "LoadXml", 2);
            ExpandShortBranches(bevLoadMd.Body);
            int bevHookCount = 0;
            ILProcessor bevIl = bevLoadMd.Body.GetILProcessor();
            for (int i = 0; i < bevLoadMd.Body.Instructions.Count; i++)
            {
                Instruction ins = bevLoadMd.Body.Instructions[i];
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) && ins.Operand is MethodReference)
                {
                    MethodReference mr = (MethodReference)ins.Operand;
                    if (mr.Name == "GetString" && mr.Parameters.Count == 1 && mr.DeclaringType != null && mr.DeclaringType.FullName == "System.Text.Encoding")
                    {
                        Instruction ldId = bevIl.Create(OpCodes.Ldarg_0);
                        Instruction callBev = bevIl.Create(OpCodes.Call, overrideBevRef);
                        bevIl.InsertAfter(ins, ldId);
                        bevIl.InsertAfter(ldId, callBev);
                        i += 2;
                        bevHookCount++;
                    }
                }
            }
            if (bevHookCount < 1)
            {
                throw new InvalidOperationException("Expected >=1 Encoding::GetString site in BevTreeSerializer::LoadXml");
            }

            // 4. PVP & PVE Spawner binaries -> wrap TextAsset::get_bytes()
            int spHookCount = 0;
            spHookCount += WrapTextAssetGetBytes(RequireMethod(gdmTd, "LoadPVPGroupSpawnDesc", 2), overridePvpSpRef, true);
            spHookCount += WrapTextAssetGetBytes(RequireMethod(gdmTd, "LoadGuideMobaGroupSpawnDesc", 2), overridePveSpRef, false, OpCodes.Ldarg_1);
            spHookCount += WrapTextAssetGetBytes(RequireMethod(gdmTd, "LoadPVEMobaGroupSpawnDesc", 2), overridePveSpRef, false, OpCodes.Ldarg_1);
            TypeDefinition pveCfgTd = RequireType(mod, "Moba.MobaPveConfigSerializer");
            spHookCount += WrapTextAssetGetBytes(RequireMethod(pveCfgTd, "LoadBin", 2), overridePveSpRef, false, OpCodes.Ldarg_0);
            if (spHookCount < 4)
            {
                throw new InvalidOperationException("Expected >=4 spawner TextAsset::get_bytes sites, hooked " + spHookCount);
            }

            // 5. G2: Hidden skins H_R / H_T portrait & poster fallback (0 black/white boxes)
            TypeDefinition heroSkinMgrType = RequireType(mod, "HeroSkinMgr");
            InsertBeforeEveryRet(
                RequireMethod(heroSkinMgrType, "GetSkinMiddleTextureName", 2),
                ImportHook(mod, hooksType, "ResolveSkinMiddleTextureName", 3),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
            );
            InsertBeforeEveryRet(
                RequireMethod(heroSkinMgrType, "GetSkinBigTextureName", 2),
                ImportHook(mod, hooksType, "ResolveSkinBigTextureName", 3),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
            );

            Console.WriteLine(
                "[WemobaPatcher] Applied Runtime Resource Override hooks (TDR=1, SkillFlow=" + sfHookCount +
                ", BevTree=" + bevHookCount + ", Spawner=" + spHookCount + ", HiddenSkinArt=2).");
        }

        private static int WrapTextAssetGetBytes(MethodDefinition md, MethodReference hookRef, bool passMapAndId, OpCode idArgOp = default(OpCode))
        {
            ExpandShortBranches(md.Body);
            ILProcessor il = md.Body.GetILProcessor();
            int patched = 0;
            for (int i = 0; i < md.Body.Instructions.Count; i++)
            {
                Instruction ins = md.Body.Instructions[i];
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) && ins.Operand is MethodReference)
                {
                    MethodReference mr = (MethodReference)ins.Operand;
                    if (mr.Name == "get_bytes" && mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.TextAsset")
                    {
                        if (passMapAndId)
                        {
                            Instruction ld0 = il.Create(OpCodes.Ldarg_0);
                            Instruction ld1 = il.Create(OpCodes.Ldarg_1);
                            Instruction callH = il.Create(OpCodes.Call, hookRef);
                            il.InsertAfter(ins, ld0);
                            il.InsertAfter(ld0, ld1);
                            il.InsertAfter(ld1, callH);
                            i += 3;
                        }
                        else
                        {
                            Instruction ldId = il.Create(idArgOp);
                            Instruction callH = il.Create(OpCodes.Call, hookRef);
                            il.InsertAfter(ins, ldId);
                            il.InsertAfter(ldId, callH);
                            i += 2;
                        }
                        patched++;
                    }
                }
            }
            return patched;
        }

        private static int WrapTextAssetGetTextWithOverlay(
            TypeDefinition sfTd,
            string methodName,
            int paramCount,
            bool isStatic,
            MethodReference overrideSfRef)
        {
            MethodDefinition md = RequireMethod(sfTd, methodName, paramCount);
            ExpandShortBranches(md.Body);
            ILProcessor il = md.Body.GetILProcessor();
            int patched = 0;
            for (int i = 0; i < md.Body.Instructions.Count; i++)
            {
                Instruction ins = md.Body.Instructions[i];
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) && ins.Operand is MethodReference)
                {
                    MethodReference mr = (MethodReference)ins.Operand;
                    if (mr.Name == "get_text" && mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.TextAsset")
                    {
                        Instruction ldPath = il.Create(isStatic ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
                        Instruction callOv = il.Create(OpCodes.Call, overrideSfRef);
                        il.InsertAfter(ins, ldPath);
                        il.InsertAfter(ldPath, callOv);
                        i += 2;
                        patched++;
                    }
                }
            }
            return patched;
        }

        private static void ApplyBugfixBatch20261225Hooks(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // Bugfix #3A: GameShopingPanelCtrl/ShopingSelectItemHandler::ClearSelShopItem -> InterceptClearSelShopItem
            TypeDefinition shopSelTd = RequireType(mod, "Moba.GameShopingPanelCtrl/ShopingSelectItemHandler");
            PrependBoolInterceptVoid(
                RequireMethod(shopSelTd, "ClearSelShopItem", 0),
                ImportHook(mod, hooksType, "InterceptClearSelShopItem", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // Bugfix #3B: ArmDataBase::GetArmQuality(uint) -> return 3 for 1411 / 5411 / 6411 boots
            MethodDefinition getArmQualMd = RequireMethod(RequireType(mod, "ArmDataBase"), "GetArmQuality", 1);
            MethodReference ovArmQualRef = ImportHook(mod, hooksType, "OverrideArmQuality", 2);
            InsertBeforeEveryRet(getArmQualMd, ovArmQualRef, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            // Bugfix #4: TalentSkillMgr::get_PlayerTalentSkillList -> loop bound 9 -> 10 (unlock Golden 24000009)
            MethodDefinition getTalentListMd = RequireMethod(RequireType(mod, "TalentSkillMgr"), "get_PlayerTalentSkillList", 0);
            int boundPatched = 0;
            foreach (Instruction ins in getTalentListMd.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldc_I4_S && ins.Operand is sbyte && (sbyte)ins.Operand == 9)
                {
                    ins.Operand = (sbyte)10;
                    boundPatched++;
                }
                else if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int && (int)ins.Operand == 9)
                {
                    ins.Operand = 10;
                    boundPatched++;
                }
            }
            if (boundPatched != 1)
            {
                throw new InvalidOperationException("Expected exactly 1 loop bound '9' in TalentSkillMgr::get_PlayerTalentSkillList, patched " + boundPatched);
            }

            // Bugfix #5A & #5B: MobaSkill::PlaySkill(SkillTriggerParam, bool) pre-set mCommCD before ParseAndPlaySkillFlowByLowerName & remove post-SetCD
            MethodDefinition playSkillMd = RequireMethod(RequireType(mod, "Moba.Skill.MobaSkill"), "PlaySkill", 2);
            MethodReference onBeforePlayFlowRef = ImportHook(mod, hooksType, "OnBeforePlaySkillFlow", 1);
            ExpandShortBranches(playSkillMd.Body);
            ILProcessor psIl = playSkillMd.Body.GetILProcessor();
            int preSetInserted = 0;
            int postSetRemoved = 0;
            for (int i = 0; i < playSkillMd.Body.Instructions.Count; i++)
            {
                Instruction ins = playSkillMd.Body.Instructions[i];
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) && ins.Operand is MethodReference)
                {
                    MethodReference mr = (MethodReference)ins.Operand;
                    if (mr.Name == "ParseAndPlaySkillFlowByLowerName")
                    {
                        // Insert OnBeforePlaySkillFlow(this) right before calling ParseAndPlaySkillFlowByLowerName
                        // (Wait: stack currently holds 4 args for ParseAndPlaySkillFlowByLowerName, so we insert BEFORE the call's arg push OR right before `skillInfoCarrier.playSpeed = GetSkillPlaySpeed();`)
                        // Safest: insert right before `callvirt MobaSkill::GetSkillPlaySpeed()` that precedes ParseAndPlaySkillFlowByLowerName!
                    }
                    else if (mr.Name == "SetCD" && mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.CommCD.CommCD")
                    {
                        // Replace instance call SetCD(int) [consumes (CommCD, int)] with pop; pop (leaves stack balanced)
                        ins.OpCode = OpCodes.Pop;
                        ins.Operand = null;
                        Instruction pop2 = psIl.Create(OpCodes.Pop);
                        psIl.InsertAfter(ins, pop2);
                        i++;
                        postSetRemoved++;
                    }
                }
            }
            // Insert OnBeforePlaySkillFlow(this) right before the first set_playSpeed / GetSkillPlaySpeed call preceding ParseAndPlaySkillFlowByLowerName
            for (int i = 0; i < playSkillMd.Body.Instructions.Count; i++)
            {
                Instruction ins = playSkillMd.Body.Instructions[i];
                if (ins.OpCode == OpCodes.Stfld && ins.Operand is FieldReference && ((FieldReference)ins.Operand).Name == "playSpeed")
                {
                    Instruction ldThis = psIl.Create(OpCodes.Ldarg_0);
                    Instruction callPre = psIl.Create(OpCodes.Call, onBeforePlayFlowRef);
                    psIl.InsertAfter(ins, ldThis);
                    psIl.InsertAfter(ldThis, callPre);
                    preSetInserted++;
                    break;
                }
            }
            if (preSetInserted != 1 || postSetRemoved != 1)
            {
                throw new InvalidOperationException("Bugfix #5 MobaSkill::PlaySkill patch count mismatch: preSet=" + preSetInserted + ", postSet=" + postSetRemoved);
            }

            // Promote SNAttack::LogicEnterQiaoYao() method to public for Bugfix #5B (method only, zero serialization impact)
            MethodDefinition qiaoYaoMd = RequireMethod(RequireType(mod, "Moba.Skill.SNAttack"), "LogicEnterQiaoYao", 0);
            qiaoYaoMd.IsPrivate = false;
            qiaoYaoMd.IsPublic = true;

            // Bugfix #6A: SelfCantCastNode::CanCastSkillEx(MobaSkillData) -> allow summoner skills
            MethodDefinition canCastExMd = RequireMethod(RequireType(mod, "Moba.Tomato.SelfCantCastNode"), "CanCastSkillEx", 1);
            MethodReference allowSummonerRef = ImportHook(mod, hooksType, "ShouldAllowSelfCantCastSkill", 1);
            {
                ExpandShortBranches(canCastExMd.Body);
                ILProcessor il = canCastExMd.Body.GetILProcessor();
                Instruction origFirst = canCastExMd.Body.Instructions[0];
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(origFirst, il.Create(OpCodes.Call, allowSummonerRef));
                il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
            }

            PatchWaveThree(mod, hooksType);
            // Drag gestures otherwise reject windup Flash before CmdPre can see the command.
            Instruction preClick = EconomyCall(RequireMethod(RequireType(mod, "SkillFingerGestureBaseUI"), "SkillCanCast", 3), "PreClick");
            preClick.OpCode = OpCodes.Call;
            preClick.Operand = ImportHook(mod, hooksType, "FlashGesturePreClick", 3);

            // Bugfix #6B: AISystem::CmdPre(BattleInput) -> consume RunAttack targeted summoner skills cleanly
            MethodDefinition cmdPreMd = RequireMethod(RequireType(mod, "Moba.AISystem"), "CmdPre", 1);
            MethodReference consumeRunAtkRef = ImportHook(mod, hooksType, "TryConsumeRunAttackSummonerCmd", 2);
            {
                ExpandShortBranches(cmdPreMd.Body);
                ILProcessor il = cmdPreMd.Body.GetILProcessor();
                Instruction origFirst = cmdPreMd.Body.Instructions[0];
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(origFirst, il.Create(OpCodes.Call, consumeRunAtkRef));
                il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
            }

            Console.WriteLine("[WemobaPatcher] Applied 2026-12-25 Bugfix Batch (#3 Shop+Boots, #4 Golden 24000009, #5 Clown CommCD+QianYao, #6 Garen RunAttack Summoner).");
        }

        private static void ApplyGemsEquipShopM1M4Hooks(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // M1: Clamp all player gem pages to max Lv5 at end of LoadingArtwork::EnsureGemPages()
            InsertBeforeEveryRet(
                RequireMethod(RequireType(mod, "LoadingArtwork"), "EnsureGemPages", 0),
                ImportHook(mod, hooksType, "ClampPlayerGemPagesToMaxLv5", 0),
                null
            );

            // M2: Intercept dead NetSyncMessage::SendUseStoneScheme(int) & notify LAN room on PVPStoneCache::SendUseRoleStoneChcemeReq(int)
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "NetSyncMessage"), "SendUseStoneScheme", 1),
                ImportHook(mod, hooksType, "InterceptSendUseStoneScheme", 1),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            InsertBeforeEveryRet(
                RequireMethod(RequireType(mod, "PVPStoneCache"), "SendUseRoleStoneChcemeReq", 1),
                ImportHook(mod, hooksType, "OnStoneSchemeUsed", 0),
                null
            );

            // M4: Shop compose links fix + recipe tree text + pre-order button + isolated quick-buy priority
            TypeDefinition shopTd = RequireType(mod, "Moba.GameShopingPanelCtrl");
            MethodDefinition drawLinksMd = RequireMethod(shopTd, "DrawComItemLinks", 1);
            PrependBoolInterceptVoid(
                drawLinksMd,
                ImportHook(mod, hooksType, "InterceptDrawComItemLinks", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            MethodDefinition initArmDetailMd = RequireMethod(shopTd, "InitArmDetail", 1);
            InsertBeforeEveryRet(
                initArmDetailMd,
                ImportHook(mod, hooksType, "OnPostInitArmDetail", 2),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
            );
            MethodDefinition clearArmDetailMd = RequireMethod(shopTd, "ClearArmDetail", 0);
            InsertBeforeEveryRet(
                clearArmDetailMd,
                ImportHook(mod, hooksType, "OnPostClearArmDetail", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            MethodDefinition initAttrArmDetailMd = RequireMethod(shopTd, "InitAttrArmDetail", 1);
            InsertBeforeEveryRet(
                initAttrArmDetailMd,
                ImportHook(mod, hooksType, "OnPostClearArmDetail", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            MethodDefinition shopOnHideMd = RequireMethod(shopTd, "OnHide", 1);
            InsertBeforeEveryRet(
                shopOnHideMd,
                ImportHook(mod, hooksType, "OnPostClearArmDetail", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            MethodDefinition updShopListMd = RequireMethod(shopTd, "UpdateShopListStatus", 0);
            InsertBeforeEveryRet(
                updShopListMd,
                ImportHook(mod, hooksType, "OnShopListStatusUpdated", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            MethodDefinition recPageMd = RequireMethod(RequireType(mod, "ArmDataBase"), "GetRecommendPageDescList", 2);
            PrependVoidCall(recPageMd, ImportHook(mod, hooksType, "BeginShopRecommendPageScope", 0));
            InsertBeforeEveryRet(recPageMd, ImportHook(mod, hooksType, "EndShopRecommendPageScope", 0), null);

            MethodDefinition customRecMd = RequireMethod(RequireType(mod, "ArmDataBase"), "GetCustomRecommendDescList", 3);
            InsertBeforeEveryRet(
                customRecMd,
                ImportHook(mod, hooksType, "ApplyPreOrderToCustomRecommendList", 1),
                null
            );
            MethodDefinition popQuickMd = RequireMethod(RequireType(mod, "Moba.ArmRecommendRule"), "PopulateQuickItems", 3);
            InsertBeforeEveryRet(
                popQuickMd,
                ImportHook(mod, hooksType, "OnPostPopulateQuickItems", 2),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
            );
            MethodDefinition quickBuyPostMd = RequireMethodByFirstParam(
                RequireType(mod, "MAMI.MobaGameHeroInfo"), "SendQuickBuyArm", 1, "System.UInt32");
            InsertBeforeEveryRet(
                quickBuyPostMd,
                ImportHook(mod, hooksType, "OnLocalArmBought", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_1) }
            );

            VerifyPatchedMethodStackBalance(initAttrArmDetailMd);
            VerifyPatchedMethodStackBalance(shopOnHideMd);
            VerifyPatchedMethodStackBalance(updShopListMd);
            VerifyPatchedMethodStackBalance(recPageMd);
            VerifyPatchedMethodStackBalance(popQuickMd);
            VerifyPatchedMethodStackBalance(quickBuyPostMd);

            Console.WriteLine("[WemobaPatcher] Applied M1/M2/M4 hooks (Lv9 gem isolation, online custom Lv5 stone sync, shop compose links, recipe tree, isolated quick-buy & Pre-Order).");
        }

        private static void NoOpVoidMethod(MethodDefinition md)
        {
            if (md == null || !md.HasBody) return;
            md.Body.ExceptionHandlers.Clear();
            md.Body.Variables.Clear();
            md.Body.Instructions.Clear();
            md.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
        }

        private static int GetCilPopCount(MethodDefinition md, Instruction ins)
        {
            switch (ins.OpCode.StackBehaviourPop)
            {
                case StackBehaviour.Pop0:
                    return 0;
                case StackBehaviour.Pop1:
                case StackBehaviour.Popi:
                case StackBehaviour.Popref:
                    return 1;
                case StackBehaviour.Pop1_pop1:
                case StackBehaviour.Popi_pop1:
                case StackBehaviour.Popi_popi:
                case StackBehaviour.Popi_popi8:
                case StackBehaviour.Popi_popr4:
                case StackBehaviour.Popi_popr8:
                case StackBehaviour.Popref_pop1:
                case StackBehaviour.Popref_popi:
                    return 2;
                case StackBehaviour.Popi_popi_popi:
                case StackBehaviour.Popref_popi_popi:
                case StackBehaviour.Popref_popi_popi8:
                case StackBehaviour.Popref_popi_popr4:
                case StackBehaviour.Popref_popi_popr8:
                case StackBehaviour.Popref_popi_popref:
                    return 3;
                case StackBehaviour.Varpop:
                    if (ins.OpCode.Code == Code.Ret)
                    {
                        return md.ReturnType.FullName == "System.Void" ? 0 : 1;
                    }
                    IMethodSignature sig = ins.Operand as IMethodSignature;
                    if (sig != null)
                    {
                        int pops = sig.Parameters.Count;
                        if (ins.OpCode.Code != Code.Newobj && sig.HasThis)
                        {
                            pops++;
                        }
                        if (ins.OpCode.Code == Code.Calli)
                        {
                            pops++;
                        }
                        return pops;
                    }
                    return 0;
                default:
                    return 0;
            }
        }

        private static int GetCilPushCount(Instruction ins)
        {
            switch (ins.OpCode.StackBehaviourPush)
            {
                case StackBehaviour.Push0:
                    return 0;
                case StackBehaviour.Push1:
                case StackBehaviour.Pushi:
                case StackBehaviour.Pushi8:
                case StackBehaviour.Pushr4:
                case StackBehaviour.Pushr8:
                case StackBehaviour.Pushref:
                    return 1;
                case StackBehaviour.Push1_push1:
                    return 2;
                case StackBehaviour.Varpush:
                    IMethodSignature sig = ins.Operand as IMethodSignature;
                    return (sig != null && sig.ReturnType != null && sig.ReturnType.FullName != "System.Void") ? 1 : 0;
                default:
                    return 0;
            }
        }

        private static void VerifyPatchedMethodStackBalance(MethodDefinition md)
        {
            if (md == null || !md.HasBody || md.Body.Instructions.Count == 0) return;

            MethodBody body = md.Body;
            int maxArgSlots = md.Parameters.Count + (md.HasThis ? 1 : 0);
            int maxLocSlots = body.Variables.Count;
            foreach (Instruction chk in body.Instructions)
            {
                int argIdx = -1;
                switch (chk.OpCode.Code)
                {
                    case Code.Ldarg_0: argIdx = 0; break;
                    case Code.Ldarg_1: argIdx = 1; break;
                    case Code.Ldarg_2: argIdx = 2; break;
                    case Code.Ldarg_3: argIdx = 3; break;
                    case Code.Ldarg:
                    case Code.Ldarg_S:
                    case Code.Ldarga:
                    case Code.Ldarga_S:
                    case Code.Starg:
                    case Code.Starg_S:
                        if (chk.Operand is ParameterDefinition)
                        {
                            ParameterDefinition pd = (ParameterDefinition)chk.Operand;
                            argIdx = pd.Index + (md.HasThis ? 1 : 0);
                        }
                        break;
                }
                if (argIdx >= 0 && argIdx >= maxArgSlots)
                {
                    throw new InvalidOperationException(
                        string.Format("CIL ldarg/starg out of bounds in {0} at {1}: slot={2}, maxArgSlots={3} (IsStatic={4})",
                            md.FullName, chk, argIdx, maxArgSlots, md.IsStatic));
                }
                int locIdx = -1;
                switch (chk.OpCode.Code)
                {
                    case Code.Ldloc_0: case Code.Stloc_0: locIdx = 0; break;
                    case Code.Ldloc_1: case Code.Stloc_1: locIdx = 1; break;
                    case Code.Ldloc_2: case Code.Stloc_2: locIdx = 2; break;
                    case Code.Ldloc_3: case Code.Stloc_3: locIdx = 3; break;
                    case Code.Ldloc: case Code.Ldloc_S: case Code.Ldloca: case Code.Ldloca_S:
                    case Code.Stloc: case Code.Stloc_S:
                        if (chk.Operand is VariableDefinition) locIdx = ((VariableDefinition)chk.Operand).Index;
                        break;
                }
                if (locIdx >= 0 && locIdx >= maxLocSlots)
                {
                    throw new InvalidOperationException(
                        string.Format("CIL ldloc/stloc out of bounds in {0} at {1}: slot={2}, maxLocSlots={3}",
                            md.FullName, chk, locIdx, maxLocSlots));
                }
            }

            var visited = new Dictionary<Instruction, int>();
            var queue = new Queue<Instruction>();

            Action<Instruction, int, string> enqueue = (target, expectedDepth, ctx) =>
            {
                if (target == null) return;
                if (expectedDepth < 0)
                {
                    throw new InvalidOperationException(
                        string.Format("CIL stack underflow in {0} at {1} ({2}): depth={3}", md.FullName, target, ctx, expectedDepth));
                }
                int prev;
                if (visited.TryGetValue(target, out prev))
                {
                    if (prev != expectedDepth)
                    {
                        throw new InvalidOperationException(
                            string.Format("CIL stack depth mismatch in {0} at {1} ({2}): prev={3}, new={4}", md.FullName, target, ctx, prev, expectedDepth));
                    }
                    return;
                }
                visited[target] = expectedDepth;
                queue.Enqueue(target);
            };

            enqueue(body.Instructions[0], 0, "entry");
            foreach (ExceptionHandler eh in body.ExceptionHandlers)
            {
                if (eh.HandlerStart != null)
                {
                    int hDepth = (eh.HandlerType == ExceptionHandlerType.Catch || eh.HandlerType == ExceptionHandlerType.Filter) ? 1 : 0;
                    enqueue(eh.HandlerStart, hDepth, "eh-handler");
                }
                if (eh.FilterStart != null)
                {
                    enqueue(eh.FilterStart, 1, "eh-filter");
                }
            }

            while (queue.Count > 0)
            {
                Instruction ins = queue.Dequeue();
                int depth = visited[ins];

                if (ins.OpCode.Code == Code.Ret)
                {
                    int expectedRet = md.ReturnType.FullName == "System.Void" ? 0 : 1;
                    if (depth != expectedRet)
                    {
                        throw new InvalidOperationException(
                            string.Format("CIL stack imbalance at ret in {0}: expected={1}, actual={2}", md.FullName, expectedRet, depth));
                    }
                    continue;
                }

                int nextDepth;
                if (ins.OpCode.Code == Code.Leave || ins.OpCode.Code == Code.Leave_S || ins.OpCode.StackBehaviourPop == StackBehaviour.PopAll)
                {
                    nextDepth = 0;
                }
                else
                {
                    int pops = GetCilPopCount(md, ins);
                    if (depth < pops)
                    {
                        throw new InvalidOperationException(
                            string.Format("CIL stack underflow in {0} at {1}: depth={2}, pops={3}", md.FullName, ins, depth, pops));
                    }
                    nextDepth = depth - pops + GetCilPushCount(ins);
                }

                switch (ins.OpCode.FlowControl)
                {
                    case FlowControl.Branch:
                        enqueue(ins.Operand as Instruction, nextDepth, "branch");
                        break;
                    case FlowControl.Cond_Branch:
                        if (ins.Operand is Instruction)
                        {
                            enqueue((Instruction)ins.Operand, nextDepth, "cond-branch");
                        }
                        else if (ins.Operand is Instruction[])
                        {
                            foreach (Instruction t in (Instruction[])ins.Operand)
                            {
                                enqueue(t, nextDepth, "switch");
                            }
                        }
                        enqueue(ins.Next, nextDepth, "fallthrough");
                        break;
                    case FlowControl.Return:
                    case FlowControl.Throw:
                        break;
                    default:
                        enqueue(ins.Next, nextDepth, "next");
                        break;
                }
            }
        }

        private static void ApplyV12UnifiedFixesAndDbtSanitization(ModuleDefinition mod, TypeDefinition hooksType)
        {
            var verifiedMethods = new List<MethodDefinition>();
            PatchAram(mod, hooksType, verifiedMethods);
            PatchWave4V23(mod, hooksType, verifiedMethods);

            // 1. P0 Desync Fix: Moba.Skill.LineEffect::OnStart off-screen mEffectObj == null -> continue GrowEffect deterministically online
            {
                MethodDefinition leStart = RequireMethod(RequireType(mod, "Moba.Skill.LineEffect"), "OnStart", 1);
                ExpandShortBranches(leStart.Body);
                MethodReference handleMissing = ImportHook(mod, hooksType, "HandleLineEffectMissingVisual", 1);
                ILProcessor il = leStart.Body.GetILProcessor();
                var ins = leStart.Body.Instructions;
                int patched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (ins[i].OpCode == OpCodes.Call && mr != null && mr.Name == "ErrorEnd")
                    {
                        if (patched == 1)
                        {
                            Instruction errCall = ins[i];
                            Instruction errThis = errCall.Previous;
                            if (errThis == null || errThis.OpCode != OpCodes.Ldarg_0)
                            {
                                throw new InvalidOperationException("Expected ldarg.0 before second ErrorEnd() in LineEffect::OnStart");
                            }
                            Instruction skipErr = errCall.Next;
                            Instruction ld0 = il.Create(OpCodes.Ldarg_0);
                            Instruction callHook = il.Create(OpCodes.Call, handleMissing);
                            Instruction brTrue = il.Create(OpCodes.Brtrue, skipErr);
                            il.InsertBefore(errThis, ld0);
                            il.InsertBefore(errThis, callHook);
                            il.InsertBefore(errThis, brTrue);
                            RetargetBranches(leStart.Body, errThis, ld0);
                            patched++;
                            break;
                        }
                        patched++;
                    }
                }
                if (patched != 2)
                {
                    throw new InvalidOperationException("Expected 2 ErrorEnd() calls in LineEffect::OnStart, patched=" + patched);
                }
                verifiedMethods.Add(leStart);
            }

            // 2. P1 NavMesh Seal: skip ActorObstructAvoid::DoObstructAvoid C++ NavMesh.SamplePosition during online lockstep
            {
                TypeDefinition avoidTd = RequireType(mod, "Moba.Move.ActorObstructAvoid");
                MethodReference skipHook = ImportHook(mod, hooksType, "ShouldSkipOnlineNavMeshObstructAvoid", 0);
                int avoidPatched = 0;
                foreach (MethodDefinition m in avoidTd.Methods)
                {
                    if (m.Name == "DoObstructAvoid" && m.HasBody)
                    {
                        PrependBoolInterceptVoid(m, skipHook);
                        verifiedMethods.Add(m);
                        avoidPatched++;
                    }
                }
                if (avoidPatched == 0)
                {
                    throw new InvalidOperationException("No ActorObstructAvoid::DoObstructAvoid methods found");
                }
            }

            // 3. 32-bit DBT Sanitization: no-op C# entry points that dlopen stripped libtersafe / libBugly / libtpns / libMMCodecSdk
            {
                TypeDefinition tssTd = mod.GetType("TssAPI");
                if (tssTd != null)
                {
                    string[] tssNames = { "Awake", "Start", "Update", "OnDestroy", "OnApplicationPause", "SetUserInfo", "GameStatusChange" };
                    foreach (MethodDefinition m in tssTd.Methods)
                    {
                        if (Array.IndexOf(tssNames, m.Name) >= 0 && m.ReturnType.FullName == "System.Void")
                        {
                            NoOpVoidMethod(m);
                        }
                    }
                }
                TypeDefinition msdkAndroid = mod.GetType("MSDK_ANDROID");
                if (msdkAndroid != null)
                {
                    foreach (MethodDefinition m in msdkAndroid.Methods)
                    {
                        if (m.Name == "InitMSDKBugly" && m.ReturnType.FullName == "System.Void")
                        {
                            NoOpVoidMethod(m);
                        }
                    }
                }
                TypeDefinition xgTd = mod.GetType("XGPush");
                if (xgTd != null)
                {
                    string[] xgNames = { "Awake", "Start", "registerXGPush", "xgLocalNotification", "xgClearLocalNotifications" };
                    foreach (MethodDefinition m in xgTd.Methods)
                    {
                        if (Array.IndexOf(xgNames, m.Name) >= 0 && m.ReturnType.FullName == "System.Void")
                        {
                            NoOpVoidMethod(m);
                        }
                    }
                }
                TypeDefinition pvpSetTd = RequireType(mod, "PVPSetingsCtrl");
                foreach (MethodDefinition m in pvpSetTd.Methods)
                {
                    if (m.Name == "OnOpenVideoRecorderToggle" && m.ReturnType.FullName == "System.Void")
                    {
                        NoOpVoidMethod(m);
                    }
                }
                TypeDefinition sysSetTd = RequireType(mod, "SystemSetingsCtrl");
                foreach (MethodDefinition m in sysSetTd.Methods)
                {
                    if ((m.Name == "OnOpenVideoRecorderToggle" || m.Name == "OnOpenVideoList") && m.ReturnType.FullName == "System.Void")
                    {
                        NoOpVoidMethod(m);
                    }
                }
                // Strip dead Tencent MidasPay Java bridge calls (assets/MidasPay.zip is stripped, so GetMpInfo/OpenPayView
                // previously triggered APMidasPayHelper openPlugin obj:null -> Android Toast "系统繁忙，请退出重试" on startup)
                TypeDefinition midasTd = mod.GetType("MidasMessage");
                if (midasTd != null)
                {
                    foreach (MethodDefinition m in midasTd.Methods)
                    {
                        if ((m.Name == "GetMpInfo" || m.Name == "ToGetMpInfo" || m.Name == "openPayView") &&
                            m.ReturnType.FullName == "System.Void")
                        {
                            NoOpVoidMethod(m);
                        }
                    }
                }
            }

            // 4. Synchronized Lockstep Surrender (Plan 1)
            {
                TypeDefinition surAi = RequireType(mod, "SurrenderAI");
                MethodDefinition surInit = RequireMethod(surAi, "Init", 0);
                PrependBoolInterceptVoid(
                    surInit,
                    ImportHook(mod, hooksType, "InterceptSurrenderInit", 1),
                    Instruction.Create(OpCodes.Ldarg_0)
                );
                verifiedMethods.Add(surInit);

                MethodDefinition surTick = RequireMethod(surAi, "Tick", 0);
                PrependBoolInterceptVoid(
                    surTick,
                    ImportHook(mod, hooksType, "InterceptSurrenderAiTick", 0)
                );
                verifiedMethods.Add(surTick);

                MethodDefinition surBtn = RequireMethod(RequireType(mod, "PVPSetingsCtrl"), "OnSurrenderButtonClick", 0);
                PrependBoolInterceptVoid(
                    surBtn,
                    ImportHook(mod, hooksType, "InterceptSurrenderButtonClick", 0)
                );
                verifiedMethods.Add(surBtn);

                TypeDefinition surUi = RequireType(mod, "Moba.Surrender");
                MethodDefinition surYes = RequireMethod(surUi, "OnConfirmYES", 1);
                PrependBoolInterceptVoid(
                    surYes,
                    ImportHook(mod, hooksType, "InterceptSurrenderConfirmYes", 0)
                );
                verifiedMethods.Add(surYes);

                MethodDefinition surNo = RequireMethod(surUi, "OnConfirmNO", 1);
                PrependBoolInterceptVoid(
                    surNo,
                    ImportHook(mod, hooksType, "InterceptSurrenderConfirmNo", 0)
                );
                verifiedMethods.Add(surNo);
            }

            // 5. 1908 ARAM Original Rules (Lv3 initial level, Respawn/InReborn fountain reset, AIPVPArm symmetric shop lock)
            {
                MethodDefinition createHero = RequireMethod(RequireType(mod, "Moba.BattleCreator"), "CreateBattleHero", 5);
                ExpandShortBranches(createHero.Body);
                MethodReference resolveLv = ImportHook(mod, hooksType, "ResolveInitialHeroLevel", 1);
                ILProcessor il = createHero.Body.GetILProcessor();
                var ins = createHero.Body.Instructions;
                int lvPatched = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    MethodReference mr = ins[i].Operand as MethodReference;
                    if (ins[i].OpCode == OpCodes.Callvirt && mr != null && mr.Name == "CreateHero" &&
                        mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.BattleTeam")
                    {
                        for (int k = i - 1; k >= Math.Max(0, i - 6); k--)
                        {
                            if (ins[k].OpCode == OpCodes.Ldc_I4_1)
                            {
                                Instruction ldc1 = ins[k];
                                il.InsertAfter(ldc1, il.Create(OpCodes.Call, resolveLv));
                                i++;
                                lvPatched++;
                                break;
                            }
                        }
                    }
                }
                if (lvPatched != 2)
                {
                    throw new InvalidOperationException("Expected 2 CreateHero level=1 patches in BattleCreator::CreateBattleHero, got " + lvPatched);
                }
                verifiedMethods.Add(createHero);

                TypeDefinition heroTd = RequireType(mod, "Moba.BattleHero");
                MethodReference onRespawn = ImportHook(mod, hooksType, "OnHeroRespawnOrReborn", 1);
                MethodDefinition respawnMd = RequireMethod(heroTd, "Respawn", 0);
                InsertBeforeEveryRet(respawnMd, onRespawn, il2 => new Instruction[] { il2.Create(OpCodes.Ldarg_0) });
                verifiedMethods.Add(respawnMd);
                MethodDefinition inRebornMd = RequireMethod(heroTd, "InReborn", 0);
                InsertBeforeEveryRet(inRebornMd, onRespawn, il2 => new Instruction[] { il2.Create(OpCodes.Ldarg_0) });
                verifiedMethods.Add(inRebornMd);

                MethodDefinition aiCanBuy = RequireMethod(RequireType(mod, "Moba.AIPVPArm"), "CanBuyArm", 1);
                ExpandShortBranches(aiCanBuy.Body);
                MethodReference ovAramBuy = ImportHook(mod, hooksType, "OverrideAramCanBuyArm", 2);
                ILProcessor ilBuy = aiCanBuy.Body.GetILProcessor();
                var buyRets = new List<Instruction>();
                foreach (Instruction x in aiCanBuy.Body.Instructions)
                {
                    if (x.OpCode == OpCodes.Ret) buyRets.Add(x);
                }
                VariableDefinition tmpBool = new VariableDefinition(mod.TypeSystem.Boolean);
                aiCanBuy.Body.Variables.Add(tmpBool);
                aiCanBuy.Body.InitLocals = true;
                foreach (Instruction r in buyRets)
                {
                    Instruction firstIns = ilBuy.Create(OpCodes.Stloc, tmpBool);
                    ilBuy.InsertBefore(r, firstIns);
                    ilBuy.InsertBefore(r, ilBuy.Create(OpCodes.Ldarg_0));
                    ilBuy.InsertBefore(r, ilBuy.Create(OpCodes.Ldloc, tmpBool));
                    ilBuy.InsertBefore(r, ilBuy.Create(OpCodes.Call, ovAramBuy));
                    RetargetBranches(aiCanBuy.Body, r, firstIns);
                }
                verifiedMethods.Add(aiCanBuy);
            }

            // 6. Map Modes: Is5V5BigMap (1902/1913/1914), MapAdjustSetting (1914), PVPNatureGrowthDesc (1902->1901), #102 DefineEquipMgr
            {
                MethodDefinition is5v5BigMap = RequireMethod(RequireType(mod, "Moba.BattleUitls"), "Is5V5BigMap", 0);
                InsertBeforeEveryRet(
                    is5v5BigMap,
                    ImportHook(mod, hooksType, "OverrideIs5V5BigMap", 1),
                    null
                );
                verifiedMethods.Add(is5v5BigMap);

                TypeDefinition mapAdj = RequireType(mod, "Moba.MeshMap.MapAdjustSetting");
                MethodReference remapStageRef = ImportHook(mod, hooksType, "RemapMapAdjustStageId", 1);
                foreach (string mName in new[] { "GetMinScaleSetting", "GetMaxScaleSetting", "GetAdjustRectSetting", "GetAdjustRotSetting", "GetBGMaskRect" })
                {
                    MethodDefinition md = RequireMethod(mapAdj, mName, 1);
                    ExpandShortBranches(md.Body);
                    ILProcessor ilM = md.Body.GetILProcessor();
                    Instruction first = md.Body.Instructions[0];
                    Instruction ldArg = ilM.Create(md.IsStatic ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
                    ilM.InsertBefore(first, ldArg);
                    ilM.InsertBefore(first, ilM.Create(OpCodes.Call, remapStageRef));
                    ilM.InsertBefore(first, ilM.Create(OpCodes.Starg, md.Parameters[0]));
                    verifiedMethods.Add(md);
                }

                foreach (string name in new[] { "GetPVPRecoverTime", "GetPVCRecoverTime", "OnInit" })
                {
                    bool gold = name == "OnInit";
                    string type = gold ? "Moba.BattleTimer" : "Moba.BattleHero";
                    MethodDefinition md = Wave3Target(mod, type, (gold ? "System.Void " : "System.Int64 ") + type + "::" + name + "()", false);
                    ExpandShortBranches(md.Body);
                    ILProcessor il = md.Body.GetILProcessor();
                    int growth = 0, fire = 0;
                    foreach (Instruction call in new List<Instruction>(md.Body.Instructions))
                    {
                        MethodReference mr = call.Operand as MethodReference;
                        if (call.OpCode != OpCodes.Call || mr == null) continue;
                        if (mr.FullName == "System.Int32 ChapterDataCache::get_CurMainlandID()")
                        {
                            il.InsertAfter(call, il.Create(OpCodes.Call, ImportHook(mod, hooksType,
                                gold ? "ResolveNatureGrowthMainlandId" : "ResolveRebornMainlandId", 1)));
                            growth++;
                        }
                        // Only the first test selects BaseConfig. Keep the later growth exclusion intact.
                        if (!gold && mr.FullName == "System.Boolean Moba.BattleUitls::IsUNLIMITED()" && ++fire == 1)
                            call.Operand = ImportHook(mod, hooksType, "UseFireRespawnFormula", 0);
                    }
                    if (growth != 1 || (!gold && fire != 2))
                        throw new InvalidOperationException("Unexpected growth/respawn calls in " + md.FullName);
                    verifiedMethods.Add(md);
                }

                MethodDefinition restoreBuilds = RequireMethod(RequireType(mod, "DefineEquipMgr"), "RestoreLocalBuilds", 0);
                InsertBeforeEveryRet(
                    restoreBuilds,
                    ImportHook(mod, hooksType, "OnPostRestoreLocalBuilds", 1),
                    il2 => new Instruction[] { il2.Create(OpCodes.Ldarg_0) }
                );
                verifiedMethods.Add(restoreBuilds);
            }

            // 7. 1908 ARAM Exp Curve (bug5) & Symmetric Bridge SeekPath/Minion Spawn Normalization (bug7)
            {
                TypeDefinition recSysTd = RequireType(mod, "Moba.BattleRecordSystem");
                MethodReference ovExpRatio = ImportHook(mod, hooksType, "OverrideBattleExpIncreaseRatio", 2);
                MethodReference ovExpAssign = ImportHook(mod, hooksType, "OverrideBattleExpAssignFactor", 2);
                foreach (var pair in new[] {
                    new { Name = "GetExpIncreaseRatio", Hook = ovExpRatio },
                    new { Name = "GetExpAssignFactor", Hook = ovExpAssign }
                })
                {
                    MethodDefinition md = RequireMethod(recSysTd, pair.Name, 1);
                    ExpandShortBranches(md.Body);
                    ILProcessor ilE = md.Body.GetILProcessor();
                    var rets = new List<Instruction>();
                    foreach (Instruction x in md.Body.Instructions) { if (x.OpCode == OpCodes.Ret) rets.Add(x); }
                    VariableDefinition tmpI = new VariableDefinition(mod.TypeSystem.Int32);
                    md.Body.Variables.Add(tmpI);
                    md.Body.InitLocals = true;
                    foreach (Instruction r in rets)
                    {
                        Instruction firstIns = ilE.Create(OpCodes.Stloc, tmpI);
                        ilE.InsertBefore(r, firstIns);
                        ilE.InsertBefore(r, ilE.Create(OpCodes.Ldarg_1));
                        ilE.InsertBefore(r, ilE.Create(OpCodes.Ldloc, tmpI));
                        ilE.InsertBefore(r, ilE.Create(OpCodes.Call, pair.Hook));
                        RetargetBranches(md.Body, r, firstIns);
                    }
                    verifiedMethods.Add(md);
                }

                // GameDataMgr::LoadPVPGroupSpawnDesc(string, int) is STATIC -> arg0 is mapName!
                MethodDefinition loadSp = RequireMethod(RequireType(mod, "GameDataMgr"), "LoadPVPGroupSpawnDesc", 2);
                if (!loadSp.IsStatic)
                {
                    throw new InvalidOperationException("Expected GameDataMgr::LoadPVPGroupSpawnDesc to be static");
                }
                ExpandShortBranches(loadSp.Body);
                MethodReference postSp = ImportHook(mod, hooksType, "PostProcessPvpGroupSpawnDesc", 2);
                ILProcessor ilSp = loadSp.Body.GetILProcessor();
                var spRets = new List<Instruction>();
                foreach (Instruction x in loadSp.Body.Instructions) { if (x.OpCode == OpCodes.Ret) spRets.Add(x); }
                VariableDefinition tmpDesc = new VariableDefinition(loadSp.ReturnType);
                loadSp.Body.Variables.Add(tmpDesc);
                loadSp.Body.InitLocals = true;
                foreach (Instruction r in spRets)
                {
                    Instruction firstIns = ilSp.Create(OpCodes.Stloc, tmpDesc);
                    ilSp.InsertBefore(r, firstIns);
                    ilSp.InsertBefore(r, ilSp.Create(OpCodes.Ldloc, tmpDesc));
                    ilSp.InsertBefore(r, ilSp.Create(OpCodes.Ldarg_0));
                    ilSp.InsertBefore(r, ilSp.Create(OpCodes.Call, postSp));
                    ilSp.InsertBefore(r, ilSp.Create(OpCodes.Ldloc, tmpDesc));
                    RetargetBranches(loadSp.Body, r, firstIns);
                }
                verifiedMethods.Add(loadSp);
            }

            // 8. Stage-Loaded ARAM 1400 Gold + Lv3 Initial Spell Points + Map1 Dual-Lane AI + Offline Frame Tick + Online IsPlayer Symmetry + 1914 Clone Table Mapping
            {
                TypeDefinition creatorTd = RequireType(mod, "Moba.BattleCreator");
                MethodDefinition stageLoadedMd = RequireMethod(creatorTd, "OnBattleStageLoaded", 0);
                InsertBeforeEveryRet(
                    stageLoadedMd,
                    ImportHook(mod, hooksType, "OnAfterBattleStageTeamsCreated", 1),
                    il2 => new Instruction[] { il2.Create(OpCodes.Ldarg_0) }
                );
                verifiedMethods.Add(stageLoadedMd);

                MethodDefinition updateHeroPosMd = RequireMethod(creatorTd, "UpdateHeroPos", 1);
                ExpandShortBranches(updateHeroPosMd.Body);
                ILProcessor ilPos = updateHeroPosMd.Body.GetILProcessor();
                Instruction posFirst = updateHeroPosMd.Body.Instructions[0];
                ilPos.InsertBefore(posFirst, ilPos.Create(OpCodes.Ldarg_0));
                ilPos.InsertBefore(posFirst, ilPos.Create(OpCodes.Call, ImportHook(mod, hooksType, "PrepareMap1SymmetricHeroPaths", 1)));
                verifiedMethods.Add(updateHeroPosMd);

                TypeDefinition actorTd = RequireType(mod, "Moba.BattleActor");
                MethodDefinition initSkillPtMd = RequireMethod(actorTd, "InitSkillPt", 0);
                ExpandShortBranches(initSkillPtMd.Body);
                FieldDefinition actorInfoField = null;
                foreach (FieldDefinition fd in actorTd.Fields)
                {
                    if (fd.Name == "actorInfo") { actorInfoField = fd; break; }
                }
                if (actorInfoField == null) throw new InvalidOperationException("BattleActor::actorInfo field not found");
                MethodReference resolveSpellPts = ImportHook(mod, hooksType, "ResolveInitialSpellPoints", 1);
                ILProcessor ilPt = initSkillPtMd.Body.GetILProcessor();
                var ptIns = initSkillPtMd.Body.Instructions;
                int ptPatched = 0;
                for (int i = 0; i < ptIns.Count; i++)
                {
                    MethodReference mr = ptIns[i].Operand as MethodReference;
                    if ((ptIns[i].OpCode == OpCodes.Callvirt || ptIns[i].OpCode == OpCodes.Call) && mr != null && mr.Name == "InitSpellPoint")
                    {
                        for (int k = i - 1; k >= Math.Max(0, i - 5); k--)
                        {
                            if (ptIns[k].OpCode == OpCodes.Ldc_I4_1)
                            {
                                Instruction targetLdc = ptIns[k];
                                Instruction ld0 = ilPt.Create(OpCodes.Ldarg_0);
                                Instruction ldfld = ilPt.Create(OpCodes.Ldfld, actorInfoField);
                                Instruction callPts = ilPt.Create(OpCodes.Call, resolveSpellPts);
                                ilPt.InsertBefore(targetLdc, ld0);
                                ilPt.InsertBefore(targetLdc, ldfld);
                                ilPt.InsertBefore(targetLdc, callPts);
                                RetargetBranches(initSkillPtMd.Body, targetLdc, ld0);
                                ilPt.Remove(targetLdc);
                                ptPatched++;
                                break;
                            }
                        }
                        break;
                    }
                }
                if (ptPatched != 1) throw new InvalidOperationException("Expected 1 InitSpellPoint(1u) patch in BattleActor::InitSkillPt, patched=" + ptPatched);
                verifiedMethods.Add(initSkillPtMd);

                MethodDefinition battleFrameTickMd = RequireMethod(RequireType(mod, "Moba.LocalBattleDriver"), "OnFixedUpdate", 0);
                InsertBeforeEveryRet(
                    battleFrameTickMd,
                    ImportHook(mod, hooksType, "OnOfflineBattleFrameTick", 0),
                    null
                );
                verifiedMethods.Add(battleFrameTickMd);

                // Symmetric online BattleRecordSystem::isPlayer(ActorInfo) -> false online
                TypeDefinition brsTd = RequireType(mod, "Moba.BattleRecordSystem");
                MethodDefinition brsIsPlayer = RequireMethod(brsTd, "isPlayer", 1);
                ExpandShortBranches(brsIsPlayer.Body);
                ILProcessor ilBrs = brsIsPlayer.Body.GetILProcessor();
                Instruction brsFirst = brsIsPlayer.Body.Instructions[0];
                ilBrs.InsertBefore(brsFirst, ilBrs.Create(OpCodes.Call, ImportHook(mod, hooksType, "ShouldForceSymmetricNonPlayerOnline", 0)));
                ilBrs.InsertBefore(brsFirst, ilBrs.Create(OpCodes.Brfalse, brsFirst));
                ilBrs.InsertBefore(brsFirst, ilBrs.Create(OpCodes.Ldc_I4_0));
                ilBrs.InsertBefore(brsFirst, ilBrs.Create(OpCodes.Ret));
                verifiedMethods.Add(brsIsPlayer);

                // Symmetric online BattlePvcMobaEquipSystem::InitArmShop(ActorInfo, bool) -> force player=false online so all 10 slots get AIPVPArm
                MethodDefinition initArmShopMd = RequireMethod(RequireType(mod, "Moba.BattlePvcMobaEquipSystem"), "InitArmShop", 2);
                ExpandShortBranches(initArmShopMd.Body);
                ILProcessor ilArm = initArmShopMd.Body.GetILProcessor();
                Instruction armFirst = initArmShopMd.Body.Instructions[0];
                ilArm.InsertBefore(armFirst, ilArm.Create(OpCodes.Ldarg_2));
                ilArm.InsertBefore(armFirst, ilArm.Create(OpCodes.Call, ImportHook(mod, hooksType, "ResolveOnlineInitArmShopPlayerFlag", 1)));
                ilArm.InsertBefore(armFirst, ilArm.Create(OpCodes.Starg, initArmShopMd.Parameters[1]));
                verifiedMethods.Add(initArmShopMd);

                // 1914 Clone table mapping (1914 -> 1902) for PVPHeroLevelDesc, PvpEquallyDesc & FBAttributeModifyDesc
                MethodReference remapCloneTbl = ImportHook(mod, hooksType, "ResolveCloneMainlandIdForTables", 1);
                foreach (MethodDefinition tblMd in new[] {
                    RequireMethod(RequireType(mod, "ActorDataBase"), "GetHeroLvlDesc", 1),
                    RequireMethod(brsTd, "GetExpAssignFactor", 1),
                    RequireMethod(brsTd, "GetGoldAssignFactor", 1),
                    RequireMethod(brsTd, "GetATMLikeAttenuationFactor", 1)
                })
                {
                    ExpandShortBranches(tblMd.Body);
                    ILProcessor ilT = tblMd.Body.GetILProcessor();
                    var insT = tblMd.Body.Instructions;
                    for (int i = 0; i < insT.Count; i++)
                    {
                        MethodReference mr = insT[i].Operand as MethodReference;
                        if (insT[i].OpCode == OpCodes.Call && mr != null && mr.Name == "get_CurMainlandID" &&
                            mr.DeclaringType != null && mr.DeclaringType.FullName == "ChapterDataCache")
                        {
                            ilT.InsertAfter(insT[i], ilT.Create(OpCodes.Call, remapCloneTbl));
                            i++;
                        }
                    }
                    verifiedMethods.Add(tblMd);
                }

                // ActorInfo::FreshFBAttribute reads ldsfld ChapterDataCache::CurEnterMainlandID -> map 1914 -> 1902
                MethodDefinition freshFbMd = RequireMethod(RequireType(mod, "MAMI_Logic.ActorInfo"), "FreshFBAttribute", 0);
                ExpandShortBranches(freshFbMd.Body);
                ILProcessor ilFb = freshFbMd.Body.GetILProcessor();
                var fbIns = freshFbMd.Body.Instructions;
                for (int i = 0; i < fbIns.Count; i++)
                {
                    FieldReference fr = fbIns[i].Operand as FieldReference;
                    if (fbIns[i].OpCode == OpCodes.Ldsfld && fr != null && fr.Name == "CurEnterMainlandID" &&
                        fr.DeclaringType != null && fr.DeclaringType.FullName == "ChapterDataCache")
                    {
                        ilFb.InsertAfter(fbIns[i], ilFb.Create(OpCodes.Call, remapCloneTbl));
                        i++;
                    }
                }
                verifiedMethods.Add(freshFbMd);

                // BattleSkillPtSystem::InitSpellPoint(ActorInfo, uint, bool) -> honor spellPoint parameter instead of hardcoded 1u
                MethodDefinition initSpellPtMd = RequireMethod(RequireType(mod, "Moba.BattleSkillPtSystem"), "InitSpellPoint", 3);
                PrependBoolInterceptVoid(
                    initSpellPtMd,
                    ImportHook(mod, hooksType, "InitSpellPointWithCount", 4),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1),
                    Instruction.Create(OpCodes.Ldarg_2),
                    Instruction.Create(OpCodes.Ldarg_3)
                );
                verifiedMethods.Add(initSpellPtMd);

                // Seal QMi / libMMCodecSdk root entrypoints & protect scene_lod0 from Object.Destroy
                TypeDefinition toptimeTd = mod.GetType("Moba.ToptimeRecoder");
                if (toptimeTd != null)
                {
                    foreach (MethodDefinition m in toptimeTd.Methods)
                    {
                        if ((m.Name == "initRecorderSDK" || m.Name == "ShowVideoListDialog") && m.ReturnType.FullName == "System.Void")
                        {
                            NoOpVoidMethod(m);
                            verifiedMethods.Add(m);
                        }
                    }
                }
                TypeDefinition lodTd = mod.GetType("MAMI.LODManager");
                if (lodTd != null)
                {
                    foreach (MethodDefinition m in lodTd.Methods)
                    {
                        if (m.Name == "NotifySceneEffect" && m.Parameters.Count == 0 && m.HasBody)
                        {
                            PrependBoolInterceptVoid(m, ImportHook(mod, hooksType, "InterceptNotifySceneEffect", 0));
                            verifiedMethods.Add(m);
                        }
                    }
                }
            }

            foreach (MethodDefinition vm in verifiedMethods)
            {
                VerifyPatchedMethodStackBalance(vm);
            }
            Console.WriteLine("[WemobaPatcher] Verified CIL stack & ldarg bounds on " + verifiedMethods.Count + " v12-patched methods (0 errors).");
            Console.WriteLine("[WemobaPatcher] Applied v12 Unified Fixes (LineEffect P0, NavMesh Seal, 32-bit DBT C# Sanitization, Surrender Plan 1, ARAM 1908 + Exp/Pathing, BigMap/MiniMap/Growth/#102).");
        }

        private static void ApplyBattleInputFixes(ModuleDefinition mod, TypeDefinition hooks, List<MethodDefinition> checkedMethods)
        {
            TypeDefinition manager = RequireType(mod, "Moba.BattleActorManager");
            MethodDefinition next = RequireMethod(manager, "get_NextActorId", 0);
            next.Body.Instructions.Clear();
            next.Body.Variables.Clear();
            ILProcessor il = next.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, ImportHook(mod, hooks, "AllocateActorId", 1));
            il.Emit(OpCodes.Ret);
            checkedMethods.Add(next);
            MethodDefinition register = RequireMethod(manager, "RegisterActor", 1);
            PrependVoidCall(register, ImportHook(mod, hooks, "CheckActorRegistration", 2),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            checkedMethods.Add(register);

            foreach (string name in new string[] { "DeleteActor", "BeDettachedBattle" })
            {
                MethodDefinition md = RequireMethod(RequireType(mod, "Moba.BattleTeam"), name, name == "DeleteActor" ? 1 : 0);
                int count = 0;
                foreach (Instruction ins in md.Body.Instructions)
                {
                    MethodReference mr = ins.Operand as MethodReference;
                    if (mr == null || mr.Name != "UnregisterActor" || mr.DeclaringType.FullName != manager.FullName) continue;
                    Instruction id = ins.Previous;
                    MethodReference get = id.Operand as MethodReference;
                    if (get == null || get.Name != "get_ActorId") throw new InvalidOperationException(name + " actor stack changed");
                    // Retain the actor on the stack instead of reducing it to an integer.
                    id.OpCode = OpCodes.Nop;
                    id.Operand = null;
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = ImportHook(mod, hooks, "UnregisterMatchingActor", 2);
                    count++;
                }
                if (count != 1) throw new InvalidOperationException(name + " unregister count " + count);
                checkedMethods.Add(md);
            }

            TypeDefinition change = RequireType(mod, "MAMI_Logic.ChangeAttrEffect");
            MethodDefinition initAttr = RequireMethod(change, "VarInit", 0);
            il = initAttr.Body.GetILProcessor();
            int stores = 0;
            foreach (Instruction ins in new List<Instruction>(initAttr.Body.Instructions))
            {
                FieldReference field = ins.Operand as FieldReference;
                if (ins.OpCode != OpCodes.Stfld || field.Name != "mType") continue;
                Instruction self = il.Create(OpCodes.Ldarg_0);
                il.InsertAfter(ins, self);
                il.InsertAfter(self, il.Create(OpCodes.Call, ImportHook(mod, hooks, "NormalizeTenacityType", 1)));
                stores++;
            }
            if (stores != 1) throw new InvalidOperationException("ChangeAttrEffect.mType stores " + stores);
            checkedMethods.Add(initAttr);
            MethodDefinition calc = RequireMethod(change, "CalculateVar", 1);
            il = calc.Body.GetILProcessor();
            Instruction first = calc.Body.Instructions[0];
            foreach (string field in new string[] { "mAddValue", "mSubValue", "mMulValue", "mSetValue" })
            {
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(first, il.Create(OpCodes.Stfld, RequireField(change, field)));
            }
            checkedMethods.Add(calc);
            MethodDefinition hit = RequireMethod(RequireType(mod, "MAMI_Logic.BuffEffectOneShot"), "OnHurted", 2);
            PrependBoolInterceptVoid(hit, ImportHook(mod, hooks, "RejectMismatchedAttackHit", 2),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_2));
            checkedMethods.Add(hit);

            MethodDefinition roll = RequireMethod(RequireType(mod, "MAMI_Logic.TriggerSkillPhaseEffectLocal"), "Do", 2);
            MethodDefinition load = RequireMethod(RequireType(mod, "GameDataMgr"), "AfterSkillTableLoad", 3);
            TypeDefinition pad = RequireType(mod, "UpDownLock");
            MethodDefinition down = RequireMethod(pad, "OnFingerDown", 1);
            MethodDefinition up = RequireMethod(pad, "OnFingerUp", 1);
            foreach (MethodDefinition md in new MethodDefinition[] { roll, load, down, up })
            {
                ExpandShortBranches(md.Body);
                il = md.Body.GetILProcessor();
                int count = 0;
                foreach (Instruction ins in new List<Instruction>(md.Body.Instructions))
                {
                    MethodReference mr = ins.Operand as MethodReference;
                    if (mr == null) continue;
                    if (md == roll && mr.Name == "NextRange")
                    {
                        il.InsertBefore(ins, il.Create(OpCodes.Ldarg_0));
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = ImportHook(mod, hooks, "RollLocalTrigger", 4);
                    }
                    else if (md == load && ins.OpCode == OpCodes.Newobj && mr.DeclaringType.FullName == "Moba.Skill.MobaSkillData" &&
                             mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.Name == "SkillDesc")
                    {
                        il.InsertBefore(ins, il.Create(OpCodes.Dup));
                        il.InsertBefore(ins, il.Create(OpCodes.Call, ImportHook(mod, hooks, "RepairSkillFormula", 1)));
                    }
                    else if (md == down && mr.Name == "ShowNormalRadias")
                    {
                        il.InsertBefore(ins, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(ins, il.Create(OpCodes.Ldarg_1));
                        il.InsertBefore(ins, il.Create(OpCodes.Call, ImportHook(mod, hooks, "BeginNormalFinger", 2)));
                    }
                    else if (md == up && mr.Name == "UpdownLock")
                    {
                        il.InsertBefore(ins, il.Create(OpCodes.Ldarg_1));
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = ImportHook(mod, hooks, "ReleaseNormalFinger", 3);
                    }
                    else continue;
                    count++;
                }
                if (count != (md == up ? 4 : 1)) throw new InvalidOperationException(md.FullName + " patch count " + count);
                checkedMethods.Add(md);
            }
            InsertBeforeEveryRet(up, ImportHook(mod, hooks, "EndNormalFinger", 1),
                proc => new Instruction[] { proc.Create(OpCodes.Ldarg_1) });
            PrependBoolInterceptVoid(up, ImportHook(mod, hooks, "FinishAttackDrag", 2),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));

            TypeDefinition list = RequireType(mod, "EnemyListCtrl");
            foreach (string name in new[] { "ShowEnemyHeadItem", "GetEnemyTargetVisible" })
            {
                MethodDefinition visibility = RequireMethod(list, name, 0);
                PrependTriStateBoolOverride(mod, visibility, ImportHook(mod, hooks, "OverridePortraitVisibility", 0));
                checkedMethods.Add(visibility);
            }
            foreach (string name in new[] { "InitEnemyList", "UIModeSettingChanged", "OnDestroy" })
            {
                MethodDefinition lifecycle = RequireMethod(list, name, 0);
                InsertBeforeEveryRet(lifecycle, ImportHook(mod, hooks, name == "OnDestroy" ? "DetachPortraits" : "LayoutPortraits", 1),
                    proc => new Instruction[] { proc.Create(OpCodes.Ldarg_0) });
                checkedMethods.Add(lifecycle);
            }
            MethodDefinition init = RequireMethod(list, "InitMapObj", 1);
            PrependBoolInterceptVoid(init, ImportHook(mod, hooks, "SkipDuplicatePortrait", 2),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            checkedMethods.Add(init);
            MethodDefinition pick = RequireMethod(RequireType(mod, "Moba.BattleInputHander"), "HandlePick", 2);
            PrependBoolInterceptVoid(pick, ImportHook(mod, hooks, "TryHandleOnlinePickUnlock", 2),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            checkedMethods.Add(pick);

            MethodDefinition disable = RequireMethod(pad, "OnDisable", 0);
            PrependVoidCall(disable, ImportHook(mod, hooks, "ClearHoldNormalAttackState", 0));
            checkedMethods.Add(disable);
            TypeDefinition app = RequireType(mod, "AppMgr");
            MethodDefinition pause = RequireMethod(app, "OnApplicationPause", 1);
            PrependVoidCall(pause, ImportHook(mod, hooks, "ClearHoldNormalAttackState", 0));
            checkedMethods.Add(pause);
            MethodDefinition focus = new MethodDefinition("OnApplicationFocus",
                Mono.Cecil.MethodAttributes.Private | Mono.Cecil.MethodAttributes.HideBySig, mod.TypeSystem.Void);
            focus.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Boolean));
            app.Methods.Add(focus);
            il = focus.Body.GetILProcessor();
            Instruction done = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue, done);
            il.Emit(OpCodes.Call, ImportHook(mod, hooks, "ClearHoldNormalAttackState", 0));
            il.Append(done);
            checkedMethods.Add(focus);

            TypeDefinition ai = RequireType(mod, "Moba.AISystem");
            MethodDefinition move = RequireMethod(ai, "CmdMoveForward", 1);
            PrependBoolInterceptVoid(move, ImportHook(mod, hooks, "IgnoreWindupJitter", 2),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            checkedMethods.Add(move);
            MethodDefinition appliedMove = RequireMethod(ai, "SetBevMoveForwardParam", 1);
            PrependVoidCall(appliedMove, ImportHook(mod, hooks, "OnAcceptedMove", 1), Instruction.Create(OpCodes.Ldarg_0));
            checkedMethods.Add(appliedMove);
            MethodDefinition accept = RequireMethod(ai, "SetBevCmdCastSkillParam", 1);
            PrependVoidCall(accept, ImportHook(mod, hooks, "OnAcceptedCast", 2),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            checkedMethods.Add(accept);

            foreach (string typeName in new string[] { "Moba.BevHeroCondCmdMovePos", "Moba.BevHeroCondCmdMovingSkill", "Moba.BevActionMovingSkill" })
            {
                MethodDefinition cond = RequireMethod(RequireType(mod, typeName),
                    typeName == "Moba.BevActionMovingSkill" ? "_DoEnter" : "ExternalCondition", 1);
                ExpandShortBranches(cond.Body);
                Instruction behavior = EconomyCall(cond, "get_behavior");
                Instruction branch = behavior.Next;
                while (branch != null && branch.OpCode.FlowControl != FlowControl.Cond_Branch) branch = branch.Next;
                if (branch == null || branch.OpCode != OpCodes.Bne_Un || branch.Previous.OpCode != OpCodes.Ldc_I4_7)
                    throw new InvalidOperationException("Unexpected RunAttack comparison in " + cond.FullName);
                ReplaceEconomyBlock(cond, behavior, branch, Instruction.Create(OpCodes.Call, ImportHook(mod, hooks, "IsLogicRunAttack", 1)));
                branch.OpCode = OpCodes.Brfalse;
                checkedMethods.Add(cond);
            }

            TypeDefinition ctrl = RequireType(mod, "Moba.BattleActorBuffCtrlEffect");
            MethodDefinition canMove = RequireMethod(ctrl, "IsCanMove", 0);
            ExpandShortBranches(canMove.Body);
            Instruction windup = EconomyCall(canMove, "IsInQianYao");
            if (windup.Previous.OpCode != OpCodes.Ldloc_1 || windup.Next.OpCode != OpCodes.Brfalse ||
                windup.Next.Next.OpCode != OpCodes.Ldc_I4_0 || windup.Next.Next.Next.OpCode != OpCodes.Ret)
                throw new InvalidOperationException("Unexpected IsCanMove windup guard");
            // Rejoin the remaining movement checks at the original non-windup target.
            Instruction deny = windup.Next.Next;
            il = canMove.Body.GetILProcessor();
            il.InsertBefore(deny, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(deny, il.Create(OpCodes.Ldfld, RequireField(ctrl, "m_Owner")));
            il.InsertBefore(deny, il.Create(OpCodes.Ldloc_1));
            il.InsertBefore(deny, il.Create(OpCodes.Call, ImportHook(mod, hooks, "AllowMoveDuringNormalWindup", 2)));
            il.InsertBefore(deny, il.Create(OpCodes.Brtrue, (Instruction)windup.Next.Operand));
            checkedMethods.Add(canMove);
        }

        private static void ApplyNeutralAndToughnessFixes(ModuleDefinition mod, TypeDefinition hooks, List<MethodDefinition> checkedMethods)
        {
            ILProcessor il;
            // Preserve base.OnBehit, intercept only the derived escape trigger.
            foreach (string typeName in new string[] { "Moba.BattleMonster", "Moba.BattleBoss" })
            {
                MethodDefinition neutralHit = RequireMethod(RequireType(mod, typeName), "OnBehit", 2);
                Instruction resume = EconomyCall(neutralHit, "OnBehit").Next;
                il = neutralHit.Body.GetILProcessor();
                il.InsertBefore(resume, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(resume, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(resume, il.Create(OpCodes.Call, ImportHook(mod, hooks, "OnNeutralHit", 2)));
                il.InsertBefore(resume, il.Create(OpCodes.Brfalse, resume));
                il.InsertBefore(resume, il.Create(OpCodes.Ret));
                checkedMethods.Add(neutralHit);
            }
            MethodDefinition receiver = RequireMethod(RequireType(mod, "Moba.ActorAIMonsterSensory"), "Receiver", 3);
            PrependBoolInterceptVoid(receiver, ImportHook(mod, hooks, "OnNeutralSignal", 3),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Ldarg_3));
            checkedMethods.Add(receiver);

            foreach (string typeName in new string[] { "Moba.BevMonsterCondBackSpawn", "Moba.BevBossCondBackSpawn" })
            {
                MethodDefinition back = RequireMethod(RequireType(mod, typeName), "ExternalCondition", 1);
                EconomyCall(back, "GetTargetDistance").Operand = ImportHook(mod, hooks, "BackSpawnDistance", 2);
                checkedMethods.Add(back);
            }
            MethodDefinition radius = RequireMethod(RequireType(mod, "Moba.AISystem"), "GetTraceRadius", 0);
            InsertBeforeEveryRet(radius, ImportHook(mod, hooks, "EffectiveTraceRadius", 2),
                proc => new Instruction[] { proc.Create(OpCodes.Ldarg_0) });
            checkedMethods.Add(radius);

            MethodDefinition tough = RequireMethod(RequireType(mod, "ToughSys"), "ToughTimeRate", 1);
            ReplaceBodyWithStaticCall0(tough, ImportHook(mod, hooks, "ComputeToughTimeRate", 2));
            il = tough.Body.GetILProcessor();
            Instruction callRate = tough.Body.Instructions[0];
            il.InsertBefore(callRate, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(callRate, il.Create(OpCodes.Ldarg_1));
            checkedMethods.Add(tough);

            TypeDefinition buffType = RequireType(mod, "MAMI_Logic.Buff");
            foreach (bool overlay in new bool[] { false, true })
            {
                MethodDefinition duration = RequireMethod(buffType, overlay ? "OnOverlayTime" : "OnEnter", overlay ? 1 : 0);
                ExpandShortBranches(duration.Body);
                Instruction store = overlay ? EconomyCall(duration, "Product") : EconomyCall(duration, "ToughTimeRate");
                while (store != null && store.OpCode != OpCodes.Stfld) store = store.Next;
                if (store == null || ((FieldReference)store.Operand).Name != "iRestFrames")
                    throw new InvalidOperationException("Missing Buff duration store in " + duration.Name);
                il = duration.Body.GetILProcessor();
                Instruction afterStore = store.Next;
                il.InsertBefore(afterStore, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterStore, il.Create(overlay ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                il.InsertBefore(afterStore, il.Create(OpCodes.Call, ImportHook(mod, hooks, "SyncDisableDuration", 2)));
                checkedMethods.Add(duration);
            }

            MethodDefinition exit = RequireMethod(buffType, "OnExit", 3);
            ExpandShortBranches(exit.Body);
            Instruction exitCall = EconomyCall(exit, "ExitDisable");
            Instruction clear = exitCall.Previous;
            while (clear != null && clear.OpCode != OpCodes.Stfld) clear = clear.Previous;
            if (clear == null || ((FieldReference)clear.Operand).Name != "bInDisableState" ||
                clear.Next.OpCode != OpCodes.Ldarg_0)
                throw new InvalidOperationException("Unexpected Buff.OnExit disable block");
            il = exit.Body.GetILProcessor();
            ReplaceEconomyBlock(exit, clear.Next, exitCall.Next, il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Call, ImportHook(mod, hooks, "OnBuffExitDisable", 1)));
            checkedMethods.Add(exit);
        }

        private static Instruction EconomyCall(MethodDefinition md, string name)
        {
            Instruction found = null;
            foreach (Instruction ins in md.Body.Instructions)
            {
                MethodReference mr = ins.Operand as MethodReference;
                if (mr == null || mr.Name != name) continue;
                if (found != null) throw new InvalidOperationException("Ambiguous " + md.Name + "::" + name);
                found = ins;
            }
            if (found == null) throw new InvalidOperationException("Missing " + md.Name + "::" + name);
            return found;
        }

        // Replace a straight-entry region, keeping its first instruction as the branch target.
        private static void ReplaceEconomyBlock(MethodDefinition md, Instruction start, Instruction end, params Instruction[] code)
        {
            ILProcessor il = md.Body.GetILProcessor();
            if (md.Body.Instructions.IndexOf(start) >= md.Body.Instructions.IndexOf(end))
                throw new InvalidOperationException("Invalid economy region: " + md.FullName);
            while (start.Next != end) il.Remove(start.Next);
            start.OpCode = code[0].OpCode;
            start.Operand = code[0].Operand;
            for (int i = 1; i < code.Length; i++) il.InsertBefore(end, code[i]);
        }

        private static void ApplyPvpEconomy(ModuleDefinition mod, TypeDefinition hooks, List<MethodDefinition> verified)
        {
            TypeDefinition record = RequireType(mod, "Moba.BattleRecordSystem");
            TypeDefinition pvc = RequireType(mod, "Moba.BattlePvcMobaRecordSystem");
            MethodDefinition share = RequireMethod(record, "CalcShareGold", 3);
            ExpandShortBranches(share.Body);
            Instruction ratio = EconomyCall(share, "GetMonsterGoldRatio").Previous.Previous;
            Instruction boss = ratio.Previous;
            Instruction monster = boss.Previous.Previous.Previous.Previous.Previous;
            if (boss.OpCode != OpCodes.Bne_Un || monster.OpCode != OpCodes.Bne_Un ||
                boss.Previous.OpCode != OpCodes.Ldc_I4_3 || monster.Previous.OpCode != OpCodes.Ldc_I4_2 ||
                boss.Operand != monster.Operand) throw new InvalidOperationException("Unexpected monster share predicate");
            monster.OpCode = OpCodes.Beq;
            monster.Operand = ratio;
            verified.Add(share);

            MethodDefinition gain = RequireMethod(record, "GainMoneyByKillHero", 2);
            ExpandShortBranches(gain.Body);
            ILProcessor il = gain.Body.GetILProcessor();
            Instruction baseGold = EconomyCall(gain, "GetHeroKillGainMoney");
            Instruction afterBonus = baseGold.Previous.Previous.Previous.Previous;
            Instruction bonus = afterBonus;
            for (int n = 0; n < 6; ++n) bonus = bonus.Previous;
            FieldReference popup = afterBonus.Previous.Operand as FieldReference;
            if (popup == null || popup.Name != "popupGold" || bonus.OpCode != OpCodes.Ldarg_2 ||
                bonus.Next.Next.Next.OpCode != OpCodes.Ldloc_2 || afterBonus.OpCode != OpCodes.Ldarg_0)
                throw new InvalidOperationException("Unexpected first blood popup");
            ReplaceEconomyBlock(gain, bonus, afterBonus, il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1),
                il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Ldloc_2),
                il.Create(OpCodes.Call, ImportHook(mod, hooks, "CreditKillBonus", 4)));
            // Replace the amount before it is stored for BOTH the ledger and the local popup.
            Instruction storeGold = baseGold.Next;
            il.InsertBefore(storeGold, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(storeGold, il.Create(OpCodes.Ldarg_2));
            il.InsertBefore(storeGold, il.Create(OpCodes.Call, ImportHook(mod, hooks, "AdjustKillBounty", 3)));
            verified.Add(gain);

            MethodDefinition death = RequireMethod(pvc, "OnActorDie", 3);
            ExpandShortBranches(death.Body);
            il = death.Body.GetILProcessor();
            Instruction killer = EconomyCall(death, "AddKillingTimes").Previous.Previous;
            Instruction config = killer.Previous;
            while (config != null && config.OpCode != OpCodes.Stloc_S) config = config.Previous;
            // Walk past the old local-only amount to the BaseConfig(37..39) store.
            while (config != null && config.Previous != null && !(config.Previous.Operand is MethodReference &&
                ((MethodReference)config.Previous.Operand).Name == "GetGameData")) config = config.Previous;
            if (config == null || config.OpCode != OpCodes.Stloc_S || killer.OpCode != OpCodes.Ldloc_S ||
                ((VariableDefinition)config.Operand).VariableType.Name != "BaseConfig" ||
                ((VariableDefinition)killer.Operand).VariableType.Name != "ActorInfo")
                throw new InvalidOperationException("Unexpected shutdown payout");
            ReplaceEconomyBlock(death, config.Next, killer, il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldloc, (VariableDefinition)killer.Operand), il.Create(OpCodes.Ldarg_1),
                il.Create(OpCodes.Ldloc, (VariableDefinition)config.Operand),
                il.Create(OpCodes.Call, ImportHook(mod, hooks, "CreditShutdown", 4)));
            Instruction assist = EconomyCall(death, "set_AssistMoney").Previous.Previous;
            if (assist.OpCode != OpCodes.Ldloc_S) throw new InvalidOperationException("Missing assist amount");
            int popups = 0;
            foreach (Instruction ins in death.Body.Instructions)
            {
                MethodReference mr = ins.Operand as MethodReference;
                if (mr == null || mr.Name != "PopupGlodText") continue;
                Instruction amount = ins.Previous.Previous.Previous.Previous;
                if (amount.OpCode != OpCodes.Ldc_I4_S || (sbyte)amount.Operand != 100) continue;
                amount.OpCode = OpCodes.Ldloc;
                amount.Operand = assist.Operand;
                popups++;
            }
            if (popups != 2) throw new InvalidOperationException("Expected two assist popups");
            verified.Add(death);

            MethodReference scale = ImportHook(mod, hooks, "CatchUpCombatExp", 4);
            MethodDefinition biology = RequireMethod(record, "CalcExp", 3);
            InsertBeforeEveryRet(biology, scale, proc => new[] { proc.Create(OpCodes.Ldarg_0),
                proc.Create(OpCodes.Ldarg_1), proc.Create(OpCodes.Ldarg_2) });
            verified.Add(biology);

            MethodDefinition range = RequireMethod(record, "InExpRange", 2);
            ExpandShortBranches(range.Body);
            il = range.Body.GetILProcessor();
            Instruction loop = EconomyCall(range, "GetHeroLevelUpNeedExp").Previous.Previous.Previous;
            Instruction add = loop.Previous.Previous;
            if (add.OpCode != OpCodes.Add || add.Previous.OpCode != OpCodes.Ldloc_0)
                throw new InvalidOperationException("Unexpected InExpRange award");
            il.InsertBefore(add, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(add, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(add, il.Create(OpCodes.Ldarg_2));
            il.InsertBefore(add, il.Create(OpCodes.Call, scale));
            Instruction notify = EconomyCall(range, "LevelUp");
            while (notify != null && notify.OpCode != OpCodes.Ldstr) notify = notify.Next;
            if (loop.OpCode != OpCodes.Ldarg_2 || notify == null || (string)notify.Operand != "HeroExpChanged")
                throw new InvalidOperationException("Unexpected InExpRange loop");
            // CheckLevelUp already delegates to InterceptCheckLevelUp (W8-B3).
            ReplaceEconomyBlock(range, loop, notify, il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_2),
                il.Create(OpCodes.Call, RequireMethod(record, "CheckLevelUp", 1)));
            verified.Add(range);

            FieldDefinition last = new FieldDefinition("__wemobaGrowthSecond", Mono.Cecil.FieldAttributes.Private, mod.TypeSystem.Int32);
            pvc.Fields.Add(last);
            MethodDefinition init = RequireMethod(pvc, "OnInit", 1);
            il = init.Body.GetILProcessor();
            Instruction first = init.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, last));
            verified.Add(init);
            MethodDefinition tick = RequireMethod(pvc, "OnFixedUpdate", 0);
            PrependVoidCall(tick, ImportHook(mod, hooks, "TickPvpCatchUp", 2), Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, last));
            verified.Add(tick);
            MethodDefinition visual = RequireMethod(RequireType(mod, "Moba.BattleActorPicker"), "get_visualRange", 0);
            PrependTriStateIntOverride(mod, visual, ImportHook(mod, hooks, "OverridePvpVisualRange", 0));
            verified.Add(visual);
        }

        private static void ApplyStageCPkg3Hooks(ModuleDefinition mod, TypeDefinition hooksType)
        {
            var verifiedPkg3 = new List<MethodDefinition>();
            ApplyBattleInputFixes(mod, hooksType, verifiedPkg3);
            ApplyNeutralAndToughnessFixes(mod, hooksType, verifiedPkg3);

            // 1. SmartAiV3: Replace BattleAIGankGroupSystem::OnFixedUpdate + #55 SpecificSkillGroup + Smart AutoBuy + Bot Summoners/BossMult
            MethodDefinition gankFixed = RequireMethod(RequireType(mod, "Moba.BattleAIGankGroupSystem"), "OnFixedUpdate", 0);
            PrependBoolInterceptVoid(gankFixed, ImportHook(mod, hooksType, "InterceptGankGroupFixedUpdate", 1), Instruction.Create(OpCodes.Ldarg_0));
            verifiedPkg3.Add(gankFixed);

            MethodDefinition specSkill = RequireMethod(RequireType(mod, "Moba.BevCondSpecificSkillGroup"), "ExternalCondition", 1);
            PrependTriStateBoolOverride(mod, specSkill, ImportHook(mod, hooksType, "OverrideSpecificSkillGroup", 2), Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            verifiedPkg3.Add(specSkill);

            MethodDefinition autoBuy = RequireMethod(RequireType(mod, "Moba.AIPVPArm"), "ProcessAutoBuyArmAction", 2);
            PrependVoidCall(autoBuy, ImportHook(mod, hooksType, "OnBotPreAutoBuy", 1), Instruction.Create(OpCodes.Ldarg_0));
            verifiedPkg3.Add(autoBuy);

            MethodDefinition heroInit = RequireMethod(RequireType(mod, "Moba.BattleHero"), "Init", 7);
            InsertBeforeEveryRet(heroInit, ImportHook(mod, hooksType, "OnPostBattleHeroInit", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(heroInit);

            // 2. Singleplayer Practice Sandbox (True Pause, Timescale, 12-Action NGUI Drawer)
            TypeDefinition lbdTd = RequireType(mod, "Moba.LocalBattleDriver");
            MethodDefinition lbdUpdate = RequireMethod(lbdTd, "OnUpdate", 0);
            PrependBoolInterceptVoid(lbdUpdate, ImportHook(mod, hooksType, "ShouldSkipLocalDriverUpdate", 0));
            verifiedPkg3.Add(lbdUpdate);

            MethodDefinition lbdFixed = RequireMethod(lbdTd, "OnFixedUpdate", 0);
            InsertBeforeEveryRet(lbdFixed, ImportHook(mod, hooksType, "OnLocalDriverTick", 0), null);
            verifiedPkg3.Add(lbdFixed);

            MethodDefinition lbdDeInit = RequireMethod(lbdTd, "OnDeInit", 0);
            InsertBeforeEveryRet(lbdDeInit, ImportHook(mod, hooksType, "OnLocalDriverDeInit", 0), null);
            verifiedPkg3.Add(lbdDeInit);

            TypeDefinition gpTd = RequireType(mod, "GamePlay");
            MethodDefinition gpAwake = RequireMethod(gpTd, "Awake", 0);
            InsertBeforeEveryRet(gpAwake, ImportHook(mod, hooksType, "OnGamePlayAwakeSandbox", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(gpAwake);

            MethodDefinition gpUpdate = RequireMethod(gpTd, "Update", 0);
            InsertBeforeEveryRet(gpUpdate, ImportHook(mod, hooksType, "OnGamePlayUpdate", 0), null);
            verifiedPkg3.Add(gpUpdate);

            // 3. Singleplayer Campaign Revival & Lobby Cleanup
            MethodDefinition mainShow = RequireMethod(RequireType(mod, "MainEntryCtrl"), "OnShow", 1);
            InsertBeforeEveryRet(mainShow, ImportHook(mod, hooksType, "OnMainEntryShowPkg3", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(mainShow);

            MethodDefinition qualShow = RequireMethod(RequireType(mod, "QualifyingSystemCtrl"), "OnShow", 1);
            InsertBeforeEveryRet(qualShow, ImportHook(mod, hooksType, "OnQualifyingShowPkg3", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(qualShow);

            TypeDefinition chalTd = mod.GetType("ChallengePanelCtrl");
            if (chalTd != null)
            {
                foreach (MethodDefinition m in chalTd.Methods)
                {
                    if (m.Name == "OnShow" && m.Parameters.Count == 1 && m.HasBody)
                    {
                        InsertBeforeEveryRet(m, ImportHook(mod, hooksType, "OnChallengePanelShow", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                        verifiedPkg3.Add(m);
                        break;
                    }
                }
            }

            TypeDefinition sysSetUiTd = mod.GetType("SystemSetingsCtrl");
            if (sysSetUiTd != null)
            {
                foreach (MethodDefinition m in sysSetUiTd.Methods)
                {
                    if (m.Name == "OnShow" && m.Parameters.Count == 1 && m.HasBody)
                    {
                        InsertBeforeEveryRet(m, ImportHook(mod, hooksType, "OnSystemSettingsShow", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                        verifiedPkg3.Add(m);
                        break;
                    }
                }
            }

            TypeDefinition secTd = RequireType(mod, "SectionInfoCtrl");
            MethodDefinition saodang = RequireMethod(secTd, "OnSaodang", 1);
            PrependBoolInterceptVoid(saodang, ImportHook(mod, hooksType, "InterceptSectionSaodang", 1), Instruction.Create(OpCodes.Ldarg_0));
            verifiedPkg3.Add(saodang);

            MethodDefinition saodangTen = RequireMethod(secTd, "OnSaodangTen", 1);
            PrependBoolInterceptVoid(saodangTen, ImportHook(mod, hooksType, "InterceptSectionSaodangTen", 1), Instruction.Create(OpCodes.Ldarg_0));
            verifiedPkg3.Add(saodangTen);

            TypeDefinition pveMobaTd = RequireType(mod, "Moba.PVEMobaBattle");
            MethodDefinition pveBegin = RequireMethod(pveMobaTd, "BeginBattle", 0);
            InsertBeforeEveryRet(pveBegin, ImportHook(mod, hooksType, "OnPveMobaBeginBattle", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(pveBegin);

            MethodDefinition pveFixed = RequireMethod(pveMobaTd, "OnFixedUpdate", 3);
            InsertBeforeEveryRet(pveFixed, ImportHook(mod, hooksType, "OnPveMobaFixedUpdate", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(pveFixed);

            MethodDefinition pveDeInit = RequireMethod(pveMobaTd, "OnDeInit", 0);
            InsertBeforeEveryRet(pveDeInit, ImportHook(mod, hooksType, "OnPveMobaDeInit", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(pveDeInit);

            // 4. Local Career Match History (STATIC 0-arg SendGetRecordData & 2-arg SendSaveRecordData!) & 25-Tier Rank Hydration
            TypeDefinition recMgrTd = RequireType(mod, "PVPMatchRecordMgr");
            MethodDefinition sendGetRec = RequireMethod(recMgrTd, "SendGetRecordData", 0);
            PrependBoolInterceptVoid(sendGetRec, ImportHook(mod, hooksType, "InterceptSendGetRecordData", 0));
            verifiedPkg3.Add(sendGetRec);

            MethodDefinition sendSaveRec = RequireMethod(recMgrTd, "SendSaveRecordData", 2);
            PrependBoolInterceptVoid(sendSaveRec, ImportHook(mod, hooksType, "InterceptSendSaveRecordData", 2), Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1));
            verifiedPkg3.Add(sendSaveRec);

            MethodDefinition roleInfoUpd = RequireMethod(RequireType(mod, "PVPRoleInfoCtrl"), "UpdateInfo", 0);
            PrependVoidCall(roleInfoUpd, ImportHook(mod, hooksType, "OnPostRoleInfoUpdate", 1), Instruction.Create(OpCodes.Ldarg_0));
            verifiedPkg3.Add(roleInfoUpd);

            TypeDefinition qualInfoTd = mod.GetType("QualifyingInfoCtrl");
            if (qualInfoTd != null)
            {
                foreach (MethodDefinition m in qualInfoTd.Methods)
                {
                    if (m.Name == "SetRankInfo" && m.Parameters.Count == 0 && m.HasBody)
                    {
                        PrependVoidCall(m, ImportHook(mod, hooksType, "OnPostQualifyingSetRankInfo", 0));
                        verifiedPkg3.Add(m);
                        break;
                    }
                }
            }

            TypeDefinition rankedLocalTd = mod.GetType("GodxRankedLocal");
            if (rankedLocalTd != null)
            {
                foreach (MethodDefinition m in rankedLocalTd.Methods)
                {
                    if (m.Name == "Load" && m.Parameters.Count == 1 && m.HasBody)
                    {
                        InsertBeforeEveryRet(m, ImportHook(mod, hooksType, "OnPostRankedLocalLoad", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                        verifiedPkg3.Add(m);
                        break;
                    }
                }
            }

            TypeDefinition recDataTd = mod.GetType("PVPMatchRecordData");
            if (recDataTd != null)
            {
                foreach (MethodDefinition m in recDataTd.Methods)
                {
                    if (m.Name == "IsFull" && m.Parameters.Count == 0 && m.HasBody)
                    {
                        InsertBeforeEveryRet(m, ImportHook(mod, hooksType, "OverrideSavedMatchListFull", 1), null);
                        verifiedPkg3.Add(m);
                        break;
                    }
                }
            }

            MethodDefinition openNewLearn = RequireMethod(RequireType(mod, "PVPSystemCtrl"), "OpenNewLearn", 1);
            PrependBoolInterceptVoid(openNewLearn, ImportHook(mod, hooksType, "InterceptOpenNewLearn", 0));
            verifiedPkg3.Add(openNewLearn);

            MethodDefinition addSig = RequireMethod(RequireType(mod, "Moba.MobaMiniMap"), "AddSignalPoint", 3);
            InsertBeforeEveryRet(addSig, ImportHook(mod, hooksType, "OnLocalMiniMapSignal", 3), il => new Instruction[] { il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Ldarg_3) });
            verifiedPkg3.Add(addSig);

            // FastChatSender::SendBattleSignal(int, bool) is STATIC -> signalId is Ldarg_0!
            MethodDefinition sendSig = RequireMethod(RequireType(mod, "Moba.FastChatSender"), "SendBattleSignal", 2);
            InsertBeforeEveryRet(sendSig, ImportHook(mod, hooksType, "OnLocalFastChatSignal", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(sendSig);

            MethodDefinition pvcFinish = RequireMethod(RequireType(mod, "Moba.BattlePvcMobaResultEvaluator"), "OnBattleFinished", 0);
            PrependVoidCall(pvcFinish, ImportHook(mod, hooksType, "OnPrePvcBattleFinished", 1), Instruction.Create(OpCodes.Ldarg_0));
            InsertBeforeEveryRet(RequireMethod(pvcFinish.DeclaringType, "SetPVCBattleStatistic", 1),
                ImportHook(mod, hooksType, "OnPvcStatisticsSaved", 0), null);
            InsertBeforeEveryRet(pvcFinish, ImportHook(mod, hooksType, "OnPostPvcBattleFinished", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(pvcFinish);

            TypeDefinition laTd = RequireType(mod, "LoadingArtwork");
            MethodDefinition tickAdvSettle = RequireMethod(laTd, "TickAdventureSettlement", 1);
            InsertBeforeEveryRet(tickAdvSettle, ImportHook(mod, hooksType, "OnPostTickAdventureSettlement", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            verifiedPkg3.Add(tickAdvSettle);

            foreach (MethodDefinition m in laTd.Methods)
            {
                if (m.Name == "RestoreAdventureProgress" && m.Parameters.Count == 0 && m.HasBody)
                {
                    InsertBeforeEveryRet(m, ImportHook(mod, hooksType, "OnPostRestoreAdventureProgress", 0), null);
                    verifiedPkg3.Add(m);
                    break;
                }
            }

            // 5. Batch 6-Bug Fixes: Jungle Leash SeekTarget, BevActionEscape Stall Recovery,
            //    Clown (#98) Puppet Deterministic Leash, and Challenge Mode Jump Stage Revival
            {
                MethodDefinition seekCond = RequireMethod(RequireType(mod, "Moba.BevHeroCondSeekTarget"), "ExternalCondition", 1);
                PrependTriStateBoolOverride(
                    mod,
                    seekCond,
                    ImportHook(mod, hooksType, "OverrideHeroCondSeekTarget", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1));
                verifiedPkg3.Add(seekCond);

                MethodDefinition monster = RequireMethod(RequireType(mod, "Moba.ActorAIMonsterVisual"), "UpdateVision", 0);
                int retained = 0;
                foreach (Instruction ins in monster.Body.Instructions)
                {
                    MethodReference call = ins.Operand as MethodReference;
                    if (call == null || call.Name != "LastTargetValid") continue;
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = ImportHook(mod, hooksType, "KeepMonsterTarget", 2);
                    retained++;
                }
                if (retained != 1) throw new InvalidOperationException("Monster LastTargetValid calls " + retained);
                verifiedPkg3.Add(monster);

                // Keep vanilla reversed-lane construction and its completion callback.
                MethodDefinition escape = RequireMethod(RequireType(mod, "Moba.BevActionEscape"), "DoAction", 1);
                ILProcessor escapeIl = escape.Body.GetILProcessor();
                int moves = 0;
                foreach (Instruction ins in new List<Instruction>(escape.Body.Instructions))
                {
                    MethodReference call = ins.Operand as MethodReference;
                    if (call == null || call.Name != "MoveByPath") continue;
                    escapeIl.InsertBefore(ins, escapeIl.Create(OpCodes.Ldarg_1));
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = ImportHook(mod, hooksType, "MoveEscapePath", 4);
                    moves++;
                }
                if (moves != 1) throw new InvalidOperationException("Escape MoveByPath calls " + moves);
                verifiedPkg3.Add(escape);

                MethodDefinition escExec = RequireMethod(RequireType(mod, "Moba.BevActionEscape"), "_DoExecute", 2);
                PrependVoidCall(
                    escExec,
                    ImportHook(mod, hooksType, "OnBevActionEscapeExecute", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1));
                verifiedPkg3.Add(escExec);

                MethodDefinition symTick = RequireMethod(RequireType(mod, "Moba.BattleSyncSummon"), "FrameTick", 1);
                InsertBeforeEveryRet(symTick, ImportHook(mod, hooksType, "OnSyncSummonFrameTick", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                verifiedPkg3.Add(symTick);

                TypeDefinition csdTd = RequireType(mod, "MAMI_Logic.CheckSummonDistLocal");
                MethodDefinition csdTick = RequireMethod(csdTd, "FrameTick", 1);
                PrependVoidCall(csdTick, ImportHook(mod, hooksType, "EnforceCheckSummonDistFrameTick", 1), Instruction.Create(OpCodes.Ldarg_0));
                verifiedPkg3.Add(csdTick);

                MethodDefinition csdExit = RequireMethod(csdTd, "OnExit", 0);
                PrependVoidCall(csdExit, ImportHook(mod, hooksType, "EnforceCheckSummonDistOnExit", 1), Instruction.Create(OpCodes.Ldarg_0));
                verifiedPkg3.Add(csdExit);

                TypeDefinition godxTd = RequireType(mod, "GodxModesLocal");
                MethodDefinition godxRestore = RequireMethod(godxTd, "RestoreChallenge", 0);
                InsertBeforeEveryRet(godxRestore, ImportHook(mod, hooksType, "OnPostGodxRestoreChallenge", 0), null);
                verifiedPkg3.Add(godxRestore);

                MethodDefinition godxStart = RequireMethod(godxTd, "StartChallenge", 1);
                PrependTriStateBoolOverride(
                    mod,
                    godxStart,
                    ImportHook(mod, hooksType, "OverrideGodxStartChallenge", 1),
                    Instruction.Create(OpCodes.Ldarg_0));
                verifiedPkg3.Add(godxStart);

                MethodDefinition godxFinish = RequireMethod(godxTd, "FinishChallenge", 0);
                PrependBoolInterceptVoid(godxFinish, ImportHook(mod, hooksType, "InterceptGodxFinishChallenge", 0));
                verifiedPkg3.Add(godxFinish);

                MethodDefinition godxReset = RequireMethod(godxTd, "Reset", 0);
                InsertBeforeEveryRet(godxReset, ImportHook(mod, hooksType, "OnPostGodxReset", 0), null);
                verifiedPkg3.Add(godxReset);

                TypeDefinition cdcTd = RequireType(mod, "ChallengeDataCache");
                MethodDefinition cdcDest = RequireMethod(cdcTd, "ChallengeJumpStartDestID", 0);
                PrependNonNegIntOverride(mod, cdcDest, ImportHook(mod, hooksType, "OverrideChallengeJumpStartDestID", 0));
                verifiedPkg3.Add(cdcDest);

                MethodDefinition cdcScore = RequireMethod(cdcTd, "ChallengeJumpGetSocre", 0);
                PrependNonNegIntOverride(mod, cdcScore, ImportHook(mod, hooksType, "OverrideChallengeJumpGetScore", 0));
                verifiedPkg3.Add(cdcScore);

                MethodDefinition cdcGroup = RequireMethod(cdcTd, "ChallengeJumpStartDestGroup", 0);
                PrependNonNegIntOverride(mod, cdcGroup, ImportHook(mod, hooksType, "OverrideChallengeJumpStartDestGroup", 0));
                verifiedPkg3.Add(cdcGroup);

                MethodDefinition cdcSubGroup = RequireMethod(cdcTd, "ChallengeJumpStartDestSubGroup", 0);
                PrependNonNegIntOverride(mod, cdcSubGroup, ImportHook(mod, hooksType, "OverrideChallengeJumpStartDestSubGroup", 0));
                verifiedPkg3.Add(cdcSubGroup);

                MethodDefinition pveUpdTool = RequireMethod(RequireType(mod, "PVEHeroSelecetCtrl"), "UpdateToolPanel", 0);
                InsertBeforeEveryRet(pveUpdTool, ImportHook(mod, hooksType, "OnPostPveHeroSelectUpdateToolPanel", 1), il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                verifiedPkg3.Add(pveUpdTool);

                MethodDefinition pveToolBuy = RequireMethod(RequireType(mod, "PVEToolItemCtrl"), "OnBuy", 1);
                PrependBoolInterceptVoid(
                    pveToolBuy,
                    ImportHook(mod, hooksType, "InterceptPveToolItemOnBuy", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1));
                verifiedPkg3.Add(pveToolBuy);

                MethodDefinition backMatchRes = RequireMethod(RequireType(mod, "BattleServerLogicCtrl"), "BacktMatchRes", 2);
                PrependBoolInterceptVoid(
                    backMatchRes,
                    ImportHook(mod, hooksType, "InterceptBacktMatchRes", 2),
                    Instruction.Create(OpCodes.Ldarg_1),
                    Instruction.Create(OpCodes.Ldarg_2));
                verifiedPkg3.Add(backMatchRes);
            }

            // 6. v16 Fixes: Drag-cast moving skill protection (#90 Q et al.) + First-match cold-start prewarm & reveal GC skip
            {
                TypeDefinition bevMovingTd = RequireType(mod, "Moba.BevActionMoving");
                MethodDefinition bevMovePathMd = RequireMethod(bevMovingTd, "MovePath", 1);
                PrependBoolInterceptVoid(
                    bevMovePathMd,
                    ImportHook(mod, hooksType, "ShouldDeferBevActionMovingMovePath", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1));
                verifiedPkg3.Add(bevMovePathMd);

                MethodDefinition bevChangeDirMd = RequireMethod(bevMovingTd, "ChangeDir", 1);
                PrependBoolInterceptVoid(
                    bevChangeDirMd,
                    ImportHook(mod, hooksType, "ShouldSkipBevActionMovingChangeDir", 1),
                    Instruction.Create(OpCodes.Ldarg_1));
                verifiedPkg3.Add(bevChangeDirMd);

                MethodDefinition aiCmdSkillMd = RequireMethod(RequireType(mod, "Moba.AISystem"), "CmdSkill", 1);
                InsertBeforeEveryRet(
                    aiCmdSkillMd,
                    ImportHook(mod, hooksType, "OnPostAISystemCmdSkillClearMovePos", 2),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) });
                verifiedPkg3.Add(aiCmdSkillMd);

                TypeDefinition taTd = RequireType(mod, "MAMI.TransAction");
                MethodDefinition onFinishBattleAllMd = RequireMethod(taTd, "OnFinishBattleAll", 0);
                FieldDefinition loadingBattleFd = RequireField(taTd, "mLoadingBattle");
                PrependVoidCall(
                    onFinishBattleAllMd,
                    ImportHook(mod, hooksType, "OnTransActionBeforeFinishBattleAll", 1),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldfld, loadingBattleFd));
                verifiedPkg3.Add(onFinishBattleAllMd);

                MethodDefinition taUpdateMd = RequireMethod(taTd, "Update", 0);
                ExpandShortBranches(taUpdateMd.Body);
                MethodReference skipGcHook = ImportHook(mod, hooksType, "ShouldSkipPostLoadingBattleGC", 1);
                ILProcessor ilTa = taUpdateMd.Body.GetILProcessor();
                var taIns = taUpdateMd.Body.Instructions;
                int gcPatched = 0;
                for (int i = 0; i < taIns.Count; i++)
                {
                    MethodReference mr = taIns[i].Operand as MethodReference;
                    if (taIns[i].OpCode == OpCodes.Call &&
                        mr != null &&
                        mr.Name == "UnloadUnusedAssets" &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "UnityEngine.Resources")
                    {
                        Instruction target = taIns[i];
                        Instruction ldArg0 = ilTa.Create(OpCodes.Ldarg_0);
                        ilTa.InsertBefore(target, ldArg0);
                        RetargetBranches(taUpdateMd.Body, target, ldArg0);
                        ilTa.InsertBefore(target, ilTa.Create(OpCodes.Call, skipGcHook));
                        ilTa.InsertBefore(target, ilTa.Create(OpCodes.Brfalse, target));
                        ilTa.InsertBefore(target, ilTa.Create(OpCodes.Ret));
                        gcPatched++;
                        break;
                    }
                }
                if (gcPatched != 1)
                {
                    throw new InvalidOperationException("Expected 1 Resources::UnloadUnusedAssets in MAMI.TransAction::Update, patched=" + gcPatched);
                }
                verifiedPkg3.Add(taUpdateMd);
            }

            // 7. W4-1 / W4-2 / W4-3: 24-Round Challenge Backport, Poseidon 10591 TDR Injection,
            //    Offline Native PVE/Challenge Revive & Blessing Sync, and PVE/Challenge Sandbox + 3x Clone Hero
            {
                TypeDefinition godxModesTd = RequireType(mod, "GodxModesLocal");
                MethodDefinition godxNextMd = RequireMethod(godxModesTd, "NextChallenge", 1);
                PrependBoolInterceptVoid(
                    godxNextMd,
                    ImportHook(mod, hooksType, "InterceptGodxNextChallenge", 1),
                    Instruction.Create(OpCodes.Ldarg_0));
                verifiedPkg3.Add(godxNextMd);

                MethodDefinition godxTickMd = RequireMethod(godxModesTd, "TickChallenge", 1);
                PrependBoolInterceptVoid(
                    godxTickMd,
                    ImportHook(mod, hooksType, "InterceptOfflineAllDeadSettlement", 1),
                    Instruction.Create(OpCodes.Ldarg_0));
                verifiedPkg3.Add(godxTickMd);

                MethodDefinition afterTdrMd = RequireMethod(RequireType(mod, "GameDataMgr"), "AfterLoadTdrFinish", 0);
                PrependVoidCall(
                    afterTdrMd,
                    ImportHook(mod, hooksType, "OnAfterLoadTdrFinish", 1),
                    Instruction.Create(OpCodes.Ldarg_0));
                verifiedPkg3.Add(afterTdrMd);

                MethodDefinition skillLoad = RequireMethod(afterTdrMd.DeclaringType, "AfterSkillTableLoad", 3);
                if (skillLoad.FullName != "System.Void GameDataMgr::AfterSkillTableLoad(System.Byte[],System.Byte[],System.Byte[])" || skillLoad.IsStatic)
                    throw new InvalidOperationException("Unexpected skill loader signature");
                Instruction completed = null;
                foreach (Instruction op in skillLoad.Body.Instructions)
                {
                    MethodReference target = op.Operand as MethodReference;
                    if (op.OpCode != OpCodes.Call || target == null || target.Name != "AfterLoadEliteSkill" ||
                        target.DeclaringType.FullName != "GameDataMgr") continue;
                    if (completed != null || target.ReturnType.FullName != "System.Void" || target.Parameters.Count != 2 ||
                        target.Parameters[0].ParameterType.FullName != "System.Byte[]" ||
                        target.Parameters[1].ParameterType.FullName != "MobaRecordTable`1<MobaResDBMeta.SkillDesc>")
                        throw new InvalidOperationException("Ambiguous skill completion");
                    completed = op;
                }
                if (completed == null) throw new InvalidOperationException("Missing skill completion");
                ILProcessor skillIl = skillLoad.Body.GetILProcessor();
                Instruction manager = skillIl.Create(OpCodes.Ldarg_0);
                skillIl.InsertAfter(completed, manager);
                skillIl.InsertAfter(manager, skillIl.Create(OpCodes.Call, ImportHook(mod, hooksType, "OnBalanceSkillsReady", 1)));
                verifiedPkg3.Add(skillLoad);

                MethodDefinition bindAdvMd = RequireMethod(laTd, "BindAdventurePlayer", 1);
                InsertBeforeEveryRet(
                    bindAdvMd,
                    ImportHook(mod, hooksType, "OnPostBindAdventurePlayer", 1),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                verifiedPkg3.Add(bindAdvMd);

                PrependBoolInterceptVoid(
                    tickAdvSettle,
                    ImportHook(mod, hooksType, "InterceptOfflineAllDeadSettlement", 1),
                    Instruction.Create(OpCodes.Ldarg_0));
                verifiedPkg3.Add(tickAdvSettle);

                MethodDefinition pveSingleDeadMd = RequireMethod(RequireType(mod, "Moba.BattlePveSingleActorEventDispatch"), "OnDead", 1);
                InsertBeforeEveryRet(
                    pveSingleDeadMd,
                    ImportHook(mod, hooksType, "OnPostPveHeroDead", 1),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_1) });
                verifiedPkg3.Add(pveSingleDeadMd);

                TypeDefinition netSyncTd = RequireType(mod, "NetSyncMessage");
                MethodDefinition reviveReqMd = RequireMethod(netSyncTd, "BattleSVRPVEReviveRequest", 4);
                PrependBoolInterceptVoid(
                    reviveReqMd,
                    ImportHook(mod, hooksType, "InterceptOfflinePveReviveRequest", 2),
                    Instruction.Create(OpCodes.Ldarg_1),
                    Instruction.Create(OpCodes.Ldarg_2));
                verifiedPkg3.Add(reviveReqMd);

                MethodDefinition cancelReviveMd = RequireMethod(netSyncTd, "BattleSVRPVECancelAllReviveReq", 0);
                PrependBoolInterceptVoid(
                    cancelReviveMd,
                    ImportHook(mod, hooksType, "InterceptOfflinePveCancelReviveReq", 0));
                verifiedPkg3.Add(cancelReviveMd);

                TypeDefinition gpPveTd = RequireType(mod, "GamePlayPVE");
                MethodDefinition gpPveAwakeMd = RequireMethod(gpPveTd, "Awake", 0);
                InsertBeforeEveryRet(
                    gpPveAwakeMd,
                    ImportHook(mod, hooksType, "OnGamePlayPveAwake", 1),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                verifiedPkg3.Add(gpPveAwakeMd);

                MethodDefinition gpPvePostInitMd = RequireMethod(gpPveTd, "PlayerPostInit", 1);
                PrependBoolInterceptVoid(
                    gpPvePostInitMd,
                    ImportHook(mod, hooksType, "InterceptGamePlayPvePlayerPostInit", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1));
                verifiedPkg3.Add(gpPvePostInitMd);

                MethodDefinition gpPveHeroChgMd = RequireMethod(gpPveTd, "OnChangeSkillByHeroChange", 1);
                InsertBeforeEveryRet(
                    gpPveHeroChgMd,
                    ImportHook(mod, hooksType, "OnPostGamePlayPveHeroChange", 2),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) });
                verifiedPkg3.Add(gpPveHeroChgMd);

                MethodDefinition dataHeroChgMd = RequireMethod(RequireType(mod, "MAMI.MobaGamePlayData"), "OnChangeSkillByHeroChange", 1);
                InsertBeforeEveryRet(
                    dataHeroChgMd,
                    ImportHook(mod, hooksType, "OnPostMobaGamePlayDataHeroChange", 2),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) });
                verifiedPkg3.Add(dataHeroChgMd);

                MethodDefinition startOffAdvMd = RequireMethod(laTd, "StartOfflineAdventure", 1);
                ExpandShortBranches(startOffAdvMd.Body);
                MethodReference allowCloneRef = ImportHook(mod, hooksType, "AllowPveCloneDuplicate", 1);
                ILProcessor laIl = startOffAdvMd.Body.GetILProcessor();
                int patchedHashAdd = 0;
                for (int i = 0; i < startOffAdvMd.Body.Instructions.Count; i++)
                {
                    Instruction ins = startOffAdvMd.Body.Instructions[i];
                    if (ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call)
                    {
                        MethodReference mr = ins.Operand as MethodReference;
                        if (mr != null && mr.Name == "Add" && mr.DeclaringType != null &&
                            mr.DeclaringType.FullName.Contains("HashSet"))
                        {
                            laIl.InsertAfter(ins, laIl.Create(OpCodes.Call, allowCloneRef));
                            patchedHashAdd++;
                            i++;
                        }
                    }
                }
                if (patchedHashAdd != 1)
                {
                    throw new InvalidOperationException("Expected 1 HashSet::Add in LoadingArtwork::StartOfflineAdventure, found " + patchedHashAdd);
                }
                verifiedPkg3.Add(startOffAdvMd);
            }

            // 8. W3 (Longnv R & SNSpell Official Cast) + W6 Plan B (Building MR) + W7 (Frostwolf W Wall Stun) + W8 (Custom Margin & Official 5v5 Recall/Exp)
            {
                // W3-1: BevHeroCondStand::ExternalCondition -> block StandLS from killing ActorStateId.Spell
                MethodDefinition condStandMd = RequireMethod(RequireType(mod, "Moba.BevHeroCondStand"), "ExternalCondition", 1);
                ExpandShortBranches(condStandMd.Body);
                {
                    MethodReference blockStandHook = ImportHook(mod, hooksType, "ShouldBlockBevHeroCondStand", 1);
                    ILProcessor ilCs = condStandMd.Body.GetILProcessor();
                    Instruction firstCs = condStandMd.Body.Instructions[0];
                    ilCs.InsertBefore(firstCs, ilCs.Create(OpCodes.Ldarg_1));
                    ilCs.InsertBefore(firstCs, ilCs.Create(OpCodes.Call, blockStandHook));
                    ilCs.InsertBefore(firstCs, ilCs.Create(OpCodes.Brfalse, firstCs));
                    ilCs.InsertBefore(firstCs, ilCs.Create(OpCodes.Ldc_I4_0));
                    ilCs.InsertBefore(firstCs, ilCs.Create(OpCodes.Ret));
                }
                verifiedPkg3.Add(condStandMd);

                // W3-3: BevActionSkill::_DoExecute -> protect SNSpell during initial ActorStateNode(bCanNotMove=true) window
                MethodDefinition bevSkillExecMd = RequireMethod(RequireType(mod, "Moba.BevActionSkill"), "_DoExecute", 2);
                ExpandShortBranches(bevSkillExecMd.Body);
                {
                    MethodReference moveBreakHook = ImportHook(mod, hooksType, "HasMovePosCmdBreakingBevActionSkill", 3);
                    ILProcessor ilBs = bevSkillExecMd.Body.GetILProcessor();
                    int patchedHasCmd = 0;
                    var bsIns = bevSkillExecMd.Body.Instructions;
                    for (int i = 0; i < bsIns.Count; i++)
                    {
                        if (bsIns[i].OpCode == OpCodes.Callvirt || bsIns[i].OpCode == OpCodes.Call)
                        {
                            MethodReference mr = bsIns[i].Operand as MethodReference;
                            if (mr != null && mr.Name == "HasCurFrameCmd" && mr.Parameters.Count == 1 &&
                                mr.DeclaringType != null && mr.DeclaringType.FullName == "Moba.AICmdSystem")
                            {
                                Instruction target = bsIns[i];
                                ilBs.InsertBefore(target, ilBs.Create(OpCodes.Ldarg_1));
                                target.OpCode = OpCodes.Call;
                                target.Operand = moveBreakHook;
                                patchedHasCmd++;
                                i++;
                            }
                        }
                    }
                    if (patchedHasCmd != 1)
                    {
                        throw new InvalidOperationException("Expected 1 AICmdSystem::HasCurFrameCmd in BevActionSkill::_DoExecute, patched=" + patchedHasCmd);
                    }
                }
                verifiedPkg3.Add(bevSkillExecMd);

                // W6 Plan B: DamageCalculator::CalcHitValue -> route BaseConfig(44) +30% AP building bonus through ScaleBuildingApBonusDmg
                MethodDefinition dmgCalcMd = RequireMethod(RequireType(mod, "MAMI_Logic.DamageCalculator"), "CalcHitValue", 0);
                ExpandShortBranches(dmgCalcMd.Body);
                {
                    MethodReference scaleBldHook = ImportHook(mod, hooksType, "ScaleBuildingApBonusDmg", 2);
                    ILProcessor ilDc = dmgCalcMd.Body.GetILProcessor();
                    var dcIns = dmgCalcMd.Body.Instructions;
                    int patchedBldBonus = 0;
                    for (int i = 0; i < dcIns.Count; i++)
                    {
                        // Match ldc.i4.s 44 / ldc.i4 44 followed within 3 instructions by GetGameData<BaseConfig>
                        if ((dcIns[i].OpCode == OpCodes.Ldc_I4_S && (sbyte)dcIns[i].Operand == 44) ||
                            (dcIns[i].OpCode == OpCodes.Ldc_I4 && (int)dcIns[i].Operand == 44))
                        {
                            bool isBaseCfg44 = false;
                            for (int k = i + 1; k < Math.Min(dcIns.Count, i + 4); k++)
                            {
                                MethodReference mr = dcIns[k].Operand as MethodReference;
                                if (mr != null && mr.Name == "GetGameData" && mr.FullName.Contains("BaseConfig"))
                                {
                                    isBaseCfg44 = true;
                                    break;
                                }
                            }
                            if (isBaseCfg44)
                            {
                                for (int j = i + 1; j < Math.Min(dcIns.Count, i + 30); j++)
                                {
                                    MethodReference mrProd = dcIns[j].Operand as MethodReference;
                                    if ((dcIns[j].OpCode == OpCodes.Call || dcIns[j].OpCode == OpCodes.Callvirt) &&
                                        mrProd != null && mrProd.Name == "Product" && mrProd.Parameters.Count == 2)
                                    {
                                        // Stack right after Product(...) has [dmg, rawBonus]; store rawBonus in temp local, push (this, rawBonus), call ScaleBuildingApBonusDmg
                                        VariableDefinition rawBonusVar = new VariableDefinition(mod.TypeSystem.Int64);
                                        dmgCalcMd.Body.Variables.Add(rawBonusVar);
                                        dmgCalcMd.Body.InitLocals = true;
                                        Instruction st = ilDc.Create(OpCodes.Stloc, rawBonusVar);
                                        Instruction ld0 = ilDc.Create(OpCodes.Ldarg_0);
                                        Instruction ldVal = ilDc.Create(OpCodes.Ldloc, rawBonusVar);
                                        Instruction callScale = ilDc.Create(OpCodes.Call, scaleBldHook);
                                        ilDc.InsertAfter(dcIns[j], st);
                                        ilDc.InsertAfter(st, ld0);
                                        ilDc.InsertAfter(ld0, ldVal);
                                        ilDc.InsertAfter(ldVal, callScale);
                                        patchedBldBonus++;
                                        break;
                                    }
                                }
                                break;
                            }
                        }
                    }
                    if (patchedBldBonus != 1)
                    {
                        throw new InvalidOperationException("Expected 1 BaseConfig(44) Product in DamageCalculator::CalcHitValue, patched=" + patchedBldBonus);
                    }
                }
                verifiedPkg3.Add(dmgCalcMd);

                // W7-A: MeshMapMgr::GetCanReachPositionEx & GetCanReachPosition -> deterministic D4 online BattleObstruct (2001/2000) & MapBaseY
                TypeDefinition meshMapTd = RequireType(mod, "Moba.MeshMap.MeshMapMgr");
                {
                    MethodDefinition reachExMd = RequireMethod(meshMapTd, "GetCanReachPositionEx", 2);
                    MethodReference resolveExHook = ImportHook(mod, hooksType, "ResolveCanReachPositionEx", 3);
                    reachExMd.Body.Variables.Clear();
                    reachExMd.Body.ExceptionHandlers.Clear();
                    reachExMd.Body.InitLocals = false;
                    reachExMd.Body.Instructions.Clear();
                    ILProcessor ilEx = reachExMd.Body.GetILProcessor();
                    ilEx.Append(ilEx.Create(OpCodes.Ldarg_0));
                    ilEx.Append(ilEx.Create(OpCodes.Ldarg_1));
                    ilEx.Append(ilEx.Create(OpCodes.Ldarg_2));
                    ilEx.Append(ilEx.Create(OpCodes.Call, resolveExHook));
                    ilEx.Append(ilEx.Create(OpCodes.Ret));
                    verifiedPkg3.Add(reachExMd);

                    MethodDefinition reachMd = RequireMethod(meshMapTd, "GetCanReachPosition", 2);
                    MethodReference resolveHook = ImportHook(mod, hooksType, "ResolveCanReachPosition", 3);
                    reachMd.Body.Variables.Clear();
                    reachMd.Body.ExceptionHandlers.Clear();
                    reachMd.Body.InitLocals = false;
                    reachMd.Body.Instructions.Clear();
                    ILProcessor ilR = reachMd.Body.GetILProcessor();
                    ilR.Append(ilR.Create(OpCodes.Ldarg_0));
                    ilR.Append(ilR.Create(OpCodes.Ldarg_1));
                    ilR.Append(ilR.Create(OpCodes.Ldarg_2));
                    ilR.Append(ilR.Create(OpCodes.Call, resolveHook));
                    ilR.Append(ilR.Create(OpCodes.Ret));
                    verifiedPkg3.Add(reachMd);
                }

                // W7-B: HeroTimeMove::FlyLogicFinished -> Frostwolf W +2.5m wall probe + final-position sync RangeHit sweep
                MethodDefinition htmFinishMd = RequireMethod(RequireType(mod, "Moba.Skill.HeroTimeMove"), "FlyLogicFinished", 0);
                PrependVoidCall(
                    htmFinishMd,
                    ImportHook(mod, hooksType, "OnPreHeroTimeMoveFlyLogicFinished", 1),
                    Instruction.Create(OpCodes.Ldarg_0));
                verifiedPkg3.Add(htmFinishMd);

                // W8-A: PVPSetingsCtrl::Init -> attach in-battle customizable skill side-margin bar
                MethodDefinition pvpSetInitMd = RequireMethod(RequireType(mod, "PVPSetingsCtrl"), "Init", 0);
                InsertBeforeEveryRet(
                    pvpSetInitMd,
                    ImportHook(mod, hooksType, "OnPvpSettingsInit", 1),
                    il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                verifiedPkg3.Add(pvpSetInitMd);

                // W8-B1: SNIf5v5::OnStart -> official 5v5 5.0s recall (instead of 3.0s PVC recall)
                MethodDefinition snIf5v5Md = RequireMethod(RequireType(mod, "Moba.Skill.SNIf5v5"), "OnStart", 1);
                PrependBoolInterceptVoid(
                    snIf5v5Md,
                    ImportHook(mod, hooksType, "InterceptSnIf5v5OnStart", 2),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1));
                verifiedPkg3.Add(snIf5v5Md);

                // W8-B2: Narrow 5v5 biology & hero-kill exp share radius from 30.0m (300000) to official PVP 15.0m (150000)
                MethodReference resolveRangeHook = ImportHook(mod, hooksType, "ResolveBiologyExpShareRange", 1);
                {
                    MethodDefinition killBioMd = RequireMethod(RequireType(mod, "Moba.BattlePvcMobaRecordSystem"), "KillBiology", 2);
                    ExpandShortBranches(killBioMd.Body);
                    ILProcessor ilKb = killBioMd.Body.GetILProcessor();
                    var kbIns = killBioMd.Body.Instructions;
                    int patchedKb = 0;
                    for (int i = 0; i < kbIns.Count; i++)
                    {
                        if (kbIns[i].OpCode == OpCodes.Ldc_I4 && (int)kbIns[i].Operand == 300000)
                        {
                            ilKb.InsertAfter(kbIns[i], ilKb.Create(OpCodes.Call, resolveRangeHook));
                            patchedKb++;
                            i++;
                        }
                    }
                    if (patchedKb != 1)
                    {
                        throw new InvalidOperationException("Expected 1 ldc.i4 300000 in BattlePvcMobaRecordSystem::KillBiology, patched=" + patchedKb);
                    }
                    verifiedPkg3.Add(killBioMd);

                    MethodDefinition gainHeroMd = RequireMethod(RequireType(mod, "Moba.BattleRecordSystem"), "GainMoneyByKillHero", 2);
                    ExpandShortBranches(gainHeroMd.Body);
                    ILProcessor ilGh = gainHeroMd.Body.GetILProcessor();
                    var ghIns = gainHeroMd.Body.Instructions;
                    int patchedGh = 0;
                    for (int i = 0; i < ghIns.Count; i++)
                    {
                        if (ghIns[i].OpCode == OpCodes.Ldc_I4 && (int)ghIns[i].Operand == 300000)
                        {
                            ilGh.InsertAfter(ghIns[i], ilGh.Create(OpCodes.Call, resolveRangeHook));
                            patchedGh++;
                            i++;
                        }
                    }
                    if (patchedGh != 2)
                    {
                        throw new InvalidOperationException("Expected 2 ldc.i4 300000 in BattleRecordSystem::GainMoneyByKillHero, patched=" + patchedGh);
                    }
                    verifiedPkg3.Add(gainHeroMd);

                    // W8-B3: BattleRecordSystem::CheckLevelUp -> re-query GetHeroLevelUpNeedExp on multi-level-up
                    MethodDefinition chkLvMd = RequireMethod(RequireType(mod, "Moba.BattleRecordSystem"), "CheckLevelUp", 1);
                    PrependBoolInterceptVoid(
                        chkLvMd,
                        ImportHook(mod, hooksType, "InterceptCheckLevelUp", 2),
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldarg_1));
                    verifiedPkg3.Add(chkLvMd);
                    ApplyPvpEconomy(mod, hooksType, verifiedPkg3);
                }

                // W2: Pure visual-layer EffectPlayer & ResPoolForNc sanitizer (zero logic/desync touch)
                {
                    TypeDefinition epTd = RequireType(mod, "Moba.EffectPlayer");
                    MethodDefinition epPlayPosMd = null;
                    for (int i = 0; i < epTd.Methods.Count; i++)
                    {
                        MethodDefinition m = epTd.Methods[i];
                        if (m.Name == "Play" && m.Parameters.Count == 2 &&
                            m.Parameters[0].ParameterType.FullName == "UnityEngine.Vector3" &&
                            m.Parameters[1].ParameterType.FullName == "UnityEngine.Quaternion")
                        {
                            epPlayPosMd = m;
                            break;
                        }
                    }
                    if (epPlayPosMd == null)
                    {
                        throw new InvalidOperationException("Moba.EffectPlayer::Play(Vector3, Quaternion) not found");
                    }
                    PrependVoidCall(
                        epPlayPosMd,
                        ImportHook(mod, hooksType, "OnPreEffectPlayerPlayPos", 1),
                        Instruction.Create(OpCodes.Ldarg_0));
                    verifiedPkg3.Add(epPlayPosMd);

                    MethodDefinition epRecycleMd = RequireMethod(epTd, "OnRecyle", 0);
                    InsertBeforeEveryRet(
                        epRecycleMd,
                        ImportHook(mod, hooksType, "OnPostEffectPlayerRecycle", 1),
                        il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                    verifiedPkg3.Add(epRecycleMd);

                    MethodDefinition epLateMd = RequireMethod(epTd, "LateUpdate", 0);
                    InsertBeforeEveryRet(
                        epLateMd,
                        ImportHook(mod, hooksType, "OnPostEffectPlayerLateUpdate", 1),
                        il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                    verifiedPkg3.Add(epLateMd);

                    MethodDefinition replayEffMd = RequireMethod(RequireType(mod, "ResPoolForNc"), "ReplayEffect", 7);
                    InsertBeforeEveryRet(
                        replayEffMd,
                        ImportHook(mod, hooksType, "OnPostReplayEffect", 3),
                        il => new Instruction[]
                        {
                            il.Create(OpCodes.Ldarg_1),
                            il.Create(OpCodes.Ldarg_2),
                            il.Create(OpCodes.Ldarg_S, replayEffMd.Parameters[3])
                        });
                    verifiedPkg3.Add(replayEffMd);
                }

                // v25: Deterministic ArmorCoe / MagicArmorCoe (PVP & PVE pierce floor, negative-res guard,
                // PVE MagicDef fix), BaseHitValue duplicate GET_DMG_RATE removal, and CAttr armor pierce cap
                {
                    TypeDefinition dmgTd = RequireType(mod, "MAMI_Logic.DamageCalculator");
                    TypeDefinition pveDmgTd = RequireType(mod, "MAMI_Logic.PveDamageCalculator");
                    MethodReference computeArmorHook = ImportHook(mod, hooksType, "ComputeArmorCoe", 1);
                    MethodReference computeMagicHook = ImportHook(mod, hooksType, "ComputeMagicArmorCoe", 1);

                    MethodDefinition[] armorMethods = new MethodDefinition[]
                    {
                        RequireMethod(dmgTd, "ArmorCoe", 0),
                        RequireMethod(pveDmgTd, "ArmorCoe", 0)
                    };
                    for (int i = 0; i < armorMethods.Length; i++)
                    {
                        MethodDefinition m = armorMethods[i];
                        m.Body.Variables.Clear();
                        m.Body.ExceptionHandlers.Clear();
                        m.Body.InitLocals = false;
                        m.Body.Instructions.Clear();
                        ILProcessor il = m.Body.GetILProcessor();
                        il.Append(il.Create(OpCodes.Ldarg_0));
                        il.Append(il.Create(OpCodes.Call, computeArmorHook));
                        il.Append(il.Create(OpCodes.Ret));
                        verifiedPkg3.Add(m);
                    }

                    MethodDefinition[] magicMethods = new MethodDefinition[]
                    {
                        RequireMethod(dmgTd, "MagicArmorCoe", 0),
                        RequireMethod(pveDmgTd, "MagicArmorCoe", 0)
                    };
                    for (int i = 0; i < magicMethods.Length; i++)
                    {
                        MethodDefinition m = magicMethods[i];
                        m.Body.Variables.Clear();
                        m.Body.ExceptionHandlers.Clear();
                        m.Body.InitLocals = false;
                        m.Body.Instructions.Clear();
                        ILProcessor il = m.Body.GetILProcessor();
                        il.Append(il.Create(OpCodes.Ldarg_0));
                        il.Append(il.Create(OpCodes.Call, computeMagicHook));
                        il.Append(il.Create(OpCodes.Ret));
                        verifiedPkg3.Add(m);
                    }

                    // Remove duplicate EN_ATTR_ATK_GET_DMG_RATE (48) & EN_ATTR_AP_GET_DMG_RATE (49) in BaseHitValue()
                    // (single application remains in CalcHitValue())
                    MethodDefinition baseHitMd = RequireMethod(dmgTd, "BaseHitValue", 0);
                    ExpandShortBranches(baseHitMd.Body);
                    MethodReference filterGetDmgHook = ImportHook(mod, hooksType, "FilterBaseHitGetDmgRate", 2);
                    var bhIns = baseHitMd.Body.Instructions;
                    int patchedGetDmgRate = 0;
                    for (int i = 1; i < bhIns.Count; i++)
                    {
                        if (bhIns[i].OpCode == OpCodes.Callvirt || bhIns[i].OpCode == OpCodes.Call)
                        {
                            MethodReference mr = bhIns[i].Operand as MethodReference;
                            if (mr != null && mr.Name == "GetAttr" && mr.Parameters.Count == 1 &&
                                mr.DeclaringType != null && mr.DeclaringType.FullName == "MAMI_Logic.ActorAttribute")
                            {
                                Instruction prev = bhIns[i - 1];
                                int attrCode = -1;
                                if (prev.OpCode == OpCodes.Ldc_I4_S)
                                {
                                    attrCode = (sbyte)prev.Operand;
                                }
                                else if (prev.OpCode == OpCodes.Ldc_I4)
                                {
                                    attrCode = (int)prev.Operand;
                                }
                                if (attrCode == 48 || attrCode == 49)
                                {
                                    bhIns[i].OpCode = OpCodes.Call;
                                    bhIns[i].Operand = filterGetDmgHook;
                                    patchedGetDmgRate++;
                                }
                            }
                        }
                    }
                    if (patchedGetDmgRate != 2)
                    {
                        throw new InvalidOperationException(
                            "Expected 2 GET_DMG_RATE GetAttr calls in DamageCalculator::BaseHitValue, patched=" + patchedGetDmgRate);
                    }
                    verifiedPkg3.Add(baseHitMd);

                    // Clamp EN_ATTR_ARMOR_PIERCE_RATE to [0, 10000] in Attr.CAttr::Init(int)
                    MethodDefinition cAttrInitMd = RequireMethod(RequireType(mod, "Attr.CAttr"), "Init", 1);
                    InsertBeforeEveryRet(
                        cAttrInitMd,
                        ImportHook(mod, hooksType, "OnPostCAttrInit", 1),
                        il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
                    verifiedPkg3.Add(cAttrInitMd);
                }
            }

            foreach (MethodDefinition vm in verifiedPkg3)
            {
                VerifyPatchedMethodStackBalance(vm);
            }
            Console.WriteLine("[WemobaPatcher] Verified CIL stack & ldarg bounds on " + verifiedPkg3.Count + " Stage-C Pkg3 patched methods (0 errors).");
            Console.WriteLine("[WemobaPatcher] Applied Stage C Pkg 3 hooks (SmartAiV3, Practice Sandbox, PVE Campaign Revival, Lobby Cleanup & Career).");
        }
    }
}
