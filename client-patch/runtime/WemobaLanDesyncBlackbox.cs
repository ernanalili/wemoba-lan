using System;
using System.Collections.Generic;
using System.Text;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    internal enum BlackboxEventKind : byte
    {
        None = 0,
        HpDelta = 1,          // P1 = oldHp, P2 = newHp, P3 = lastHookSkillId
        BuffAdded = 2,        // P1 = buffId, P2 = restFrames, P3 = giverActorId
        BuffRemoved = 3,      // P1 = buffId, P2 = prevRestFrames, P3 = giverActorId
        AimChanged = 4,       // P1 = oldAimId, P2 = newAimId, P3 = hookSourceTag
        SkillCdStarted = 5,   // P1 = skillId, P2 = restCdFrames, P3 = capIndex
        ExternalTeleport = 6, // P1 = unexpDxD4, P2 = unexpDzD4, P3 = stateId
        ActorDied = 7,        // P1 = prevHp, P2 = posX, P3 = posZ
        ExtCmdApplied = 8     // P1 = cmdId(16..23), P2 = t1, P3 = t2
    }

    internal struct BlackboxEventEntry
    {
        public uint FrameNo;
        public int ActorId;
        public byte SubPhase;
        public byte Kind;
        public short Reserved;
        public int P1;
        public int P2;
        public int P3;
    }

    internal struct FrameSubCrcEntry
    {
        public uint FrameNo;
        public uint S0_Entry;
        public uint S1_PostExtCmd;
        public uint S2a_PostFixed;
        public uint S2b_PostSyncQ;
        public uint S3_PostTimer;
        public uint S4_EndFrame;
        public uint RngCnt;
    }

    internal struct HeroPrevSnapshot
    {
        public bool Valid;
        public int ActorId;
        public int Hp;
        public int MaxHp;
        public int PosX;
        public int PosZ;
        public int AimId;
        public int StateId;
        public byte WasDead;
        public int BuffCount;
        public int SkillCount;
        public int[] BuffIds;
        public int[] BuffRest;
        public int[] BuffGiver;
        public int[] SkillIds;
        public int[] SkillRestCd;
    }

    /// <summary>
    /// Plan-A zero-GC hotfix-compatible lockstep blackbox (strictly preserves PATCHER_ABI = ef046bd96ff6ab30):
    ///   - 16-frame 6-checkpoint sub-phase CRC ring buffer (covers full 15-frame sync probe window)
    ///   - 32-event ring buffer capturing 10-hero frame-level HP/Buff/Aim/SkillCD/ExternalTeleport/Death/ExtCmd diffs
    ///   - Budget-guarded JSON serializer for 0x35 FRAME_DESYNC_DIAG reports
    /// </summary>
    internal static class WemobaLanDesyncBlackbox
    {
        private const int EVENT_RING_CAPACITY = 32;
        private const int EVENT_RING_MASK = 31;
        private const int SUB_CRC_RING_CAPACITY = 64;
        private const int SUB_CRC_RING_MASK = 63;
        private const int HERO_SLOT_CAPACITY = 10;
        private const int MAX_TRACKED_BUFFS = 16;
        private const int MAX_TRACKED_SKILLS = 12;
        private const int HOOK_CTX_CAPACITY = 16;

        private const ulong FNV_OFFSET_BASIS_64 = 14695981039346656037UL;
        private const ulong FNV_PRIME_64 = 1099511628211UL;

        private struct ActorHookContext
        {
            public int ActorId;
            public int LastSkillId;
            public int LastAimTargetId;
            public int LastAimTag;
            public uint LastSkillFrame;
            public uint LastAimFrame;
        }

        private static readonly BlackboxEventEntry[] _eventRing = new BlackboxEventEntry[EVENT_RING_CAPACITY];
        private static readonly FrameSubCrcEntry[] _subCrcRing = new FrameSubCrcEntry[SUB_CRC_RING_CAPACITY];
        private static readonly HeroPrevSnapshot[] _heroPrev = new HeroPrevSnapshot[HERO_SLOT_CAPACITY];
        private static readonly ActorHookContext[] _hookCtx = new ActorHookContext[HOOK_CTX_CAPACITY];

        // Pre-allocated scratch buffers for zero-GC per-frame diff & JSON sorting
        private static readonly int[] _curBuffIds = new int[MAX_TRACKED_BUFFS];
        private static readonly int[] _curBuffRest = new int[MAX_TRACKED_BUFFS];
        private static readonly int[] _curBuffGiver = new int[MAX_TRACKED_BUFFS];
        private static readonly int[] _curSkillIds = new int[MAX_TRACKED_SKILLS];
        private static readonly int[] _curSkillRestCd = new int[MAX_TRACKED_SKILLS];
        private static readonly int[] _curSkillCapIdx = new int[MAX_TRACKED_SKILLS];
        private static readonly int[] _crcSortIndices = new int[SUB_CRC_RING_CAPACITY];

        private static int _eventWriteCount = 0;
        private static int _hookCtxRoundRobin = 0;
        private static uint _currentFrameNo = 0u;
        private static byte _currentSubPhase = 0;

        static WemobaLanDesyncBlackbox()
        {
            for (int i = 0; i < HERO_SLOT_CAPACITY; i++)
            {
                _heroPrev[i].BuffIds = new int[MAX_TRACKED_BUFFS];
                _heroPrev[i].BuffRest = new int[MAX_TRACKED_BUFFS];
                _heroPrev[i].BuffGiver = new int[MAX_TRACKED_BUFFS];
                _heroPrev[i].SkillIds = new int[MAX_TRACKED_SKILLS];
                _heroPrev[i].SkillRestCd = new int[MAX_TRACKED_SKILLS];
            }
        }

        internal static void Reset()
        {
            _eventWriteCount = 0;
            _hookCtxRoundRobin = 0;
            _currentFrameNo = 0u;
            _currentSubPhase = 0;

            for (int i = 0; i < EVENT_RING_CAPACITY; i++)
            {
                _eventRing[i] = new BlackboxEventEntry();
            }
            for (int i = 0; i < SUB_CRC_RING_CAPACITY; i++)
            {
                _subCrcRing[i] = new FrameSubCrcEntry();
            }
            for (int i = 0; i < HOOK_CTX_CAPACITY; i++)
            {
                _hookCtx[i] = new ActorHookContext();
            }
            for (int i = 0; i < HERO_SLOT_CAPACITY; i++)
            {
                _heroPrev[i].Valid = false;
                _heroPrev[i].ActorId = 0;
                _heroPrev[i].Hp = 0;
                _heroPrev[i].MaxHp = 0;
                _heroPrev[i].PosX = 0;
                _heroPrev[i].PosZ = 0;
                _heroPrev[i].AimId = 0;
                _heroPrev[i].StateId = -1;
                _heroPrev[i].WasDead = 0;
                _heroPrev[i].BuffCount = 0;
                _heroPrev[i].SkillCount = 0;
                for (int b = 0; b < MAX_TRACKED_BUFFS; b++)
                {
                    _heroPrev[i].BuffIds[b] = 0;
                    _heroPrev[i].BuffRest[b] = 0;
                    _heroPrev[i].BuffGiver[b] = 0;
                }
                for (int s = 0; s < MAX_TRACKED_SKILLS; s++)
                {
                    _heroPrev[i].SkillIds[s] = 0;
                    _heroPrev[i].SkillRestCd[s] = 0;
                }
            }
        }

        // The six CRCs enter the wire hash on every 15th frame. Keep these samples
        // even in release builds, and always update the event frame/phase above the gate.
        internal const uint HashInterval = 15u;
        internal static bool TraceAllSubPhases = false;

        internal static void SampleSubPhaseCrc(Battle battle, uint frameNo, int subPhaseIndex)
        {
            _currentFrameNo = frameNo;
            if (subPhaseIndex >= 0 && subPhaseIndex <= 255)
            {
                _currentSubPhase = (byte)subPhaseIndex;
            }
            if (frameNo == 0u)
            {
                return;
            }

            if (!TraceAllSubPhases && frameNo % HashInterval != 0u) return;
            uint crc = ComputeHeroesSubPhaseCrc32(battle);
            int idx = (int)(frameNo & (uint)SUB_CRC_RING_MASK);
            if (_subCrcRing[idx].FrameNo != frameNo)
            {
                _subCrcRing[idx] = new FrameSubCrcEntry();
                _subCrcRing[idx].FrameNo = frameNo;
            }

            switch (subPhaseIndex)
            {
                case 0:
                    _subCrcRing[idx].S0_Entry = crc;
                    break;
                case 1:
                    _subCrcRing[idx].S1_PostExtCmd = crc;
                    break;
                case 2:
                    _subCrcRing[idx].S2a_PostFixed = crc;
                    break;
                case 3:
                    _subCrcRing[idx].S2b_PostSyncQ = crc;
                    break;
                case 4:
                    _subCrcRing[idx].S3_PostTimer = crc;
                    break;
                case 5:
                    _subCrcRing[idx].S4_EndFrame = crc;
                    _subCrcRing[idx].RngCnt = WemobaLanDetRandom.DetRandomCounter;
                    break;
            }
        }

        public static uint GetLatestCompositeSubCrc()
        {
            if (_currentFrameNo == 0u)
            {
                return 0u;
            }
            int idx = (int)(_currentFrameNo & (uint)SUB_CRC_RING_MASK);
            FrameSubCrcEntry e = _subCrcRing[idx];
            if (e.FrameNo != _currentFrameNo)
            {
                return 0u;
            }
            uint h = 2166136261u;
            h = (h ^ e.S0_Entry) * 16777619u;
            h = (h ^ e.S1_PostExtCmd) * 16777619u;
            h = (h ^ e.S2a_PostFixed) * 16777619u;
            h = (h ^ e.S2b_PostSyncQ) * 16777619u;
            h = (h ^ e.S3_PostTimer) * 16777619u;
            h = (h ^ e.S4_EndFrame) * 16777619u;
            h = (h ^ e.RngCnt) * 16777619u;
            return h;
        }

        internal static void RecordDirectEvent(uint frameNo, int actorId, byte subPhase, byte kind, int p1, int p2, int p3)
        {
            int idx = _eventWriteCount & EVENT_RING_MASK;
            _eventRing[idx].FrameNo = frameNo;
            _eventRing[idx].ActorId = actorId;
            _eventRing[idx].SubPhase = subPhase;
            _eventRing[idx].Kind = kind;
            _eventRing[idx].Reserved = 0;
            _eventRing[idx].P1 = p1;
            _eventRing[idx].P2 = p2;
            _eventRing[idx].P3 = p3;
            if (_eventWriteCount < int.MaxValue - 1)
            {
                _eventWriteCount++;
            }
            else
            {
                _eventWriteCount = EVENT_RING_CAPACITY + ((_eventWriteCount + 1) & EVENT_RING_MASK);
            }
        }

        internal static void NotifyHookContext(int actorId, byte kind, int p1, int p2)
        {
            if (actorId <= 0)
            {
                return;
            }
            int slot = FindOrAllocHookContextSlot(actorId);
            if (kind == (byte)BlackboxEventKind.SkillCdStarted)
            {
                _hookCtx[slot].LastSkillId = p1;
                _hookCtx[slot].LastSkillFrame = _currentFrameNo;
            }
            else if (kind == (byte)BlackboxEventKind.AimChanged)
            {
                _hookCtx[slot].LastAimTargetId = p1;
                _hookCtx[slot].LastAimTag = (p2 != 0) ? p2 : (int)_currentSubPhase;
                _hookCtx[slot].LastAimFrame = _currentFrameNo;
            }
            else if (kind == (byte)BlackboxEventKind.ActorDied)
            {
                RecordDirectEvent(_currentFrameNo, actorId, _currentSubPhase, kind, p1, p2, 0);
            }
        }

        internal static void DiffHeroesAndRecordEvents(Battle battle, uint frameNo)
        {
            if (battle == null)
            {
                return;
            }
            _currentFrameNo = frameNo;
            _currentSubPhase = 5;

            int slotCursor = 0;
            DiffTeamHeroes(battle.BlueTeam, frameNo, ref slotCursor);
            DiffTeamHeroes(battle.RedTeam, frameNo, ref slotCursor);
        }

        internal static void AppendHeroExtraJson(BattleActor hero, StringBuilder sb, int maxLen)
        {
            if (hero == null || sb == null)
            {
                return;
            }
            int hardLimit = maxLen - 8;
            if (sb.Length + 24 >= hardLimit)
            {
                return;
            }

            ActorInfo ai = hero.actorInfo;
            ActorBehavior beh = (hero.behavior != null) ? hero.behavior : ((ai != null) ? ai.behavior : null);

            // 1. "b": [[buffId, restFrames, giverActorId], ...]
            if (sb.Length + 12 <= hardLimit)
            {
                sb.Append(",\"b\":[");
                bool firstBuff = true;
                if (beh != null && beh.lstBuff != null)
                {
                    List<Buff> buffs = beh.lstBuff;
                    int bCount = buffs.Count;
                    int writtenBuffs = 0;
                    for (int i = 0; i < bCount && writtenBuffs < 12; i++)
                    {
                        Buff bf = buffs[i];
                        if (bf == null || bf.bFinished)
                        {
                            continue;
                        }
                        if (sb.Length + 36 > hardLimit)
                        {
                            break;
                        }
                        int giverId = (bf.giver != null && bf.giver.battleActor != null)
                            ? bf.giver.battleActor.ActorId
                            : 0;
                        if (!firstBuff)
                        {
                            sb.Append(',');
                        }
                        firstBuff = false;
                        sb.Append('[');
                        sb.Append(bf.buffId);
                        sb.Append(',');
                        sb.Append(bf.iRestFrames);
                        sb.Append(',');
                        sb.Append(giverId);
                        sb.Append(']');
                        writtenBuffs++;
                    }
                }
                sb.Append(']');
            }

            // 2. "cd": [[skillId, restCoolDownFrames], ...]
            if (sb.Length + 14 <= hardLimit)
            {
                sb.Append(",\"cd\":[");
                bool firstCd = true;
                if (beh != null && beh.mobaSkills != null)
                {
                    List<MobaSkill> skills = beh.mobaSkills;
                    int sCount = skills.Count;
                    int writtenCds = 0;
                    for (int i = 0; i < sCount && writtenCds < 10; i++)
                    {
                        MobaSkill sk = skills[i];
                        if (sk == null || sk.skillData == null)
                        {
                            continue;
                        }
                        int restCd = sk.iRestCoolDownFrames;
                        if (restCd <= 0)
                        {
                            continue;
                        }
                        if (sb.Length + 28 > hardLimit)
                        {
                            break;
                        }
                        if (!firstCd)
                        {
                            sb.Append(',');
                        }
                        firstCd = false;
                        sb.Append('[');
                        sb.Append(sk.skillData.iSkillId);
                        sb.Append(',');
                        sb.Append(restCd);
                        sb.Append(']');
                        writtenCds++;
                    }
                }
                sb.Append(']');
            }

            // 3. "op": [opType, skillId, targetPosX, targetPosZ]
            if (sb.Length + 56 <= hardLimit)
            {
                int opType = -1;
                int opSkillId = 0;
                int opTx = 0;
                int opTz = 0;
                if (hero.m_AISystem != null && hero.m_AISystem.m_InputOpMgr != null)
                {
                    PlayerOperation op = hero.m_AISystem.m_InputOpMgr.currOperation;
                    if (op != null)
                    {
                        opType = (int)op.GetOperationType();
                        if (op.skill != null && op.skill.skillData != null)
                        {
                            opSkillId = op.skill.skillData.iSkillId;
                        }
                        opTx = op.targetPosition.x;
                        opTz = op.targetPosition.z;
                    }
                }
                sb.Append(",\"op\":[");
                sb.Append(opType);
                sb.Append(',');
                sb.Append(opSkillId);
                sb.Append(',');
                sb.Append(opTx);
                sb.Append(',');
                sb.Append(opTz);
                sb.Append(']');
            }

            // 4. "ma": [flg, spd, rem, idx, cnt, tx, tz, ux, uz]
            if (sb.Length + 96 <= hardLimit)
            {
                int flg;
                int spd;
                int rem;
                int pIdx;
                int pCnt;
                int tx;
                int tz;
                int ux;
                int uz;
                WemobaLanDeterministicMoveAgent.TryGetActorMoveDiag(
                    hero,
                    out flg,
                    out spd,
                    out rem,
                    out pIdx,
                    out pCnt,
                    out tx,
                    out tz,
                    out ux,
                    out uz);
                sb.Append(",\"ma\":[");
                sb.Append(flg);
                sb.Append(',');
                sb.Append(spd);
                sb.Append(',');
                sb.Append(rem);
                sb.Append(',');
                sb.Append(pIdx);
                sb.Append(',');
                sb.Append(pCnt);
                sb.Append(',');
                sb.Append(tx);
                sb.Append(',');
                sb.Append(tz);
                sb.Append(',');
                sb.Append(ux);
                sb.Append(',');
                sb.Append(uz);
                sb.Append(']');
            }
        }

        internal static void AppendTailJson(StringBuilder sb, int maxLen)
        {
            if (sb == null)
            {
                return;
            }
            // Leave safety headroom for outer "}" appended by WemobaLanLockstepDriver.BuildHeroDesyncDiagJson
            int hardLimit = maxLen - 16;
            if (sb.Length + 16 >= hardLimit)
            {
                return;
            }

            // 1. "sc": [[frame, s0, s1, s2a, s2b, s3, s4, rngCnt], ...] sorted ascending by FrameNo
            int validCrcCount = 0;
            for (int i = 0; i < SUB_CRC_RING_CAPACITY; i++)
            {
                if (_subCrcRing[i].FrameNo > 0u)
                {
                    _crcSortIndices[validCrcCount] = i;
                    validCrcCount++;
                }
            }
            for (int i = 1; i < validCrcCount; i++)
            {
                int keyIdx = _crcSortIndices[i];
                uint keyFrame = _subCrcRing[keyIdx].FrameNo;
                int j = i - 1;
                while (j >= 0 && _subCrcRing[_crcSortIndices[j]].FrameNo > keyFrame)
                {
                    _crcSortIndices[j + 1] = _crcSortIndices[j];
                    j--;
                }
                _crcSortIndices[j + 1] = keyIdx;
            }

            if (sb.Length + 12 <= hardLimit)
            {
                sb.Append(",\"sc\":[");
                bool firstCrc = true;
                for (int i = 0; i < validCrcCount; i++)
                {
                    if (sb.Length + 96 > hardLimit)
                    {
                        break;
                    }
                    FrameSubCrcEntry e = _subCrcRing[_crcSortIndices[i]];
                    if (!firstCrc)
                    {
                        sb.Append(',');
                    }
                    firstCrc = false;
                    sb.Append('[');
                    sb.Append(e.FrameNo);
                    sb.Append(',');
                    sb.Append(e.S0_Entry);
                    sb.Append(',');
                    sb.Append(e.S1_PostExtCmd);
                    sb.Append(',');
                    sb.Append(e.S2a_PostFixed);
                    sb.Append(',');
                    sb.Append(e.S2b_PostSyncQ);
                    sb.Append(',');
                    sb.Append(e.S3_PostTimer);
                    sb.Append(',');
                    sb.Append(e.S4_EndFrame);
                    sb.Append(',');
                    sb.Append(e.RngCnt);
                    sb.Append(']');
                }
                sb.Append(']');
            }

            // 2. "ev": [[frameNo, subPhase, actorId, kind, p1, p2, p3], ...] in chronological order
            if (sb.Length + 12 <= hardLimit)
            {
                sb.Append(",\"ev\":[");
                int totalWritten = _eventWriteCount;
                int count = (totalWritten > EVENT_RING_CAPACITY) ? EVENT_RING_CAPACITY : totalWritten;
                int startSeq = totalWritten - count;
                bool firstEv = true;
                for (int k = 0; k < count; k++)
                {
                    if (sb.Length + 76 > hardLimit)
                    {
                        break;
                    }
                    BlackboxEventEntry ev = _eventRing[(startSeq + k) & EVENT_RING_MASK];
                    if (ev.Kind == 0)
                    {
                        continue;
                    }
                    if (!firstEv)
                    {
                        sb.Append(',');
                    }
                    firstEv = false;
                    sb.Append('[');
                    sb.Append(ev.FrameNo);
                    sb.Append(',');
                    sb.Append((int)ev.SubPhase);
                    sb.Append(',');
                    sb.Append(ev.ActorId);
                    sb.Append(',');
                    sb.Append((int)ev.Kind);
                    sb.Append(',');
                    sb.Append(ev.P1);
                    sb.Append(',');
                    sb.Append(ev.P2);
                    sb.Append(',');
                    sb.Append(ev.P3);
                    sb.Append(']');
                }
                sb.Append(']');
            }
        }

        private static ulong FnvMixInt32(ulong h, int v)
        {
            uint u = (uint)v;
            h ^= (u & 0xFFu);
            h *= FNV_PRIME_64;
            h ^= ((u >> 8) & 0xFFu);
            h *= FNV_PRIME_64;
            h ^= ((u >> 16) & 0xFFu);
            h *= FNV_PRIME_64;
            h ^= ((u >> 24) & 0xFFu);
            h *= FNV_PRIME_64;
            return h;
        }

        private static uint ComputeHeroesSubPhaseCrc32(Battle battle)
        {
            ulong h = FNV_OFFSET_BASIS_64;
            if (battle != null)
            {
                h = HashTeamHeroesSubPhase(battle.BlueTeam, h);
                h = HashTeamHeroesSubPhase(battle.RedTeam, h);
            }
            h = FnvMixInt32(h, (int)WemobaLanDetRandom.DetRandomCounter);
            ulong rngDigest = WemobaLanDetRandom.LogicRngDigest;
            h = FnvMixInt32(h, (int)(rngDigest & 0xFFFFFFFFUL));
            h = FnvMixInt32(h, (int)(rngDigest >> 32));
            return (uint)(h ^ (h >> 32));
        }

        private static ulong HashTeamHeroesSubPhase(BattleTeam team, ulong h)
        {
            if (team == null || team.Members == null)
            {
                return h;
            }
            List<BattleActor> members = team.Members;
            int count = members.Count;
            for (int i = 0; i < count; i++)
            {
                BattleActor a = members[i];
                if (a == null || a.ActorType != 0)
                {
                    continue;
                }
                ActorInfo ai = a.actorInfo;
                if (ai == null)
                {
                    continue;
                }
                int posX = 0;
                int posZ = 0;
                int faceX = 0;
                int faceZ = 0;
                if (ai.Transform != null)
                {
                    posX = ai.Transform.position.x;
                    posZ = ai.Transform.position.z;
                    faceX = ai.Transform.faceToD4.x;
                    faceZ = ai.Transform.faceToD4.z;
                }
                int curHp = (ai.attrib != null) ? ai.attrib.GetAttrValue(AttrType.EN_ATTR_HP) : 0;
                int maxHp = (ai.attrib != null) ? ai.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP) : 0;
                int isDead = ai.IsDead() ? 1 : 0;
                int aimId = (a.curAim != null && !a.curAim.IsInvalid) ? a.curAim.ActorId : 0;
                int stateId = -1;
                ActorBehavior beh = (a.behavior != null) ? a.behavior : ai.behavior;
                if (beh != null && beh.logicMovement != null && beh.logicMovement.state != null)
                {
                    stateId = (int)beh.logicMovement.state.stateId;
                }
                int lvl = (ai.RoleData != null) ? (int)ai.RoleData.Level : 0;

                h = FnvMixInt32(h, a.ActorId);
                h = FnvMixInt32(h, posX);
                h = FnvMixInt32(h, posZ);
                h = FnvMixInt32(h, faceX);
                h = FnvMixInt32(h, faceZ);
                h = FnvMixInt32(h, curHp);
                h = FnvMixInt32(h, maxHp);
                h = FnvMixInt32(h, isDead);
                h = FnvMixInt32(h, aimId);
                h = FnvMixInt32(h, stateId);
                h = FnvMixInt32(h, ai.Money);
                h = FnvMixInt32(h, lvl);
            }
            return h;
        }

        private static int FindOrAllocHookContextSlot(int actorId)
        {
            int emptySlot = -1;
            for (int i = 0; i < HOOK_CTX_CAPACITY; i++)
            {
                int id = _hookCtx[i].ActorId;
                if (id == actorId)
                {
                    return i;
                }
                if (id == 0 && emptySlot < 0)
                {
                    emptySlot = i;
                }
            }
            if (emptySlot >= 0)
            {
                _hookCtx[emptySlot] = new ActorHookContext();
                _hookCtx[emptySlot].ActorId = actorId;
                return emptySlot;
            }
            int victim = _hookCtxRoundRobin & (HOOK_CTX_CAPACITY - 1);
            _hookCtxRoundRobin++;
            _hookCtx[victim] = new ActorHookContext();
            _hookCtx[victim].ActorId = actorId;
            return victim;
        }

        private static void LookupHookContext(int actorId, uint frameNo, out int recentSkillId, out int recentAimTag)
        {
            recentSkillId = 0;
            recentAimTag = 0;
            if (actorId <= 0)
            {
                return;
            }
            for (int i = 0; i < HOOK_CTX_CAPACITY; i++)
            {
                if (_hookCtx[i].ActorId == actorId)
                {
                    if (_hookCtx[i].LastSkillId > 0 && frameNo >= _hookCtx[i].LastSkillFrame && (frameNo - _hookCtx[i].LastSkillFrame) <= 2u)
                    {
                        recentSkillId = _hookCtx[i].LastSkillId;
                    }
                    if (_hookCtx[i].LastAimFrame == frameNo)
                    {
                        recentAimTag = (_hookCtx[i].LastAimTag != 0) ? _hookCtx[i].LastAimTag : 1;
                    }
                    return;
                }
            }
        }

        private static int ResolveHeroSnapshotSlot(int actorId, int fallbackIndex)
        {
            for (int i = 0; i < HERO_SLOT_CAPACITY; i++)
            {
                if (_heroPrev[i].Valid && _heroPrev[i].ActorId == actorId)
                {
                    return i;
                }
            }
            if (fallbackIndex >= 0 && fallbackIndex < HERO_SLOT_CAPACITY && !_heroPrev[fallbackIndex].Valid)
            {
                return fallbackIndex;
            }
            for (int i = 0; i < HERO_SLOT_CAPACITY; i++)
            {
                if (!_heroPrev[i].Valid)
                {
                    return i;
                }
            }
            return (fallbackIndex >= 0 && fallbackIndex < HERO_SLOT_CAPACITY) ? fallbackIndex : 0;
        }

        private static void DiffTeamHeroes(BattleTeam team, uint frameNo, ref int slotCursor)
        {
            if (team == null || team.Members == null)
            {
                return;
            }
            List<BattleActor> members = team.Members;
            int count = members.Count;
            for (int i = 0; i < count; i++)
            {
                BattleActor hero = members[i];
                if (hero == null || hero.ActorType != 0)
                {
                    continue;
                }
                if (slotCursor >= HERO_SLOT_CAPACITY)
                {
                    return;
                }
                DiffSingleHero(hero, frameNo, slotCursor);
                slotCursor++;
            }
        }

        private static void DiffSingleHero(BattleActor hero, uint frameNo, int cursorHint)
        {
            ActorInfo ai = hero.actorInfo;
            if (ai == null)
            {
                return;
            }
            int actorId = hero.ActorId;
            if (actorId <= 0)
            {
                return;
            }

            int posX = (ai.Transform != null) ? ai.Transform.position.x : 0;
            int posZ = (ai.Transform != null) ? ai.Transform.position.z : 0;
            int curHp = (ai.attrib != null) ? ai.attrib.GetAttrValue(AttrType.EN_ATTR_HP) : 0;
            int maxHp = (ai.attrib != null) ? ai.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP) : 0;
            byte isDead = ai.IsDead() ? (byte)1 : (byte)0;
            int aimId = (hero.curAim != null && !hero.curAim.IsInvalid) ? hero.curAim.ActorId : 0;
            int stateId = -1;
            ActorBehavior beh = (hero.behavior != null) ? hero.behavior : ai.behavior;
            if (beh != null && beh.logicMovement != null && beh.logicMovement.state != null)
            {
                stateId = (int)beh.logicMovement.state.stateId;
            }

            int curBuffCount = 0;
            if (beh != null && beh.lstBuff != null)
            {
                List<Buff> buffs = beh.lstBuff;
                int bLen = buffs.Count;
                for (int b = 0; b < bLen && curBuffCount < MAX_TRACKED_BUFFS; b++)
                {
                    Buff bf = buffs[b];
                    if (bf == null || bf.bFinished)
                    {
                        continue;
                    }
                    _curBuffIds[curBuffCount] = bf.buffId;
                    _curBuffRest[curBuffCount] = bf.iRestFrames;
                    _curBuffGiver[curBuffCount] = (bf.giver != null && bf.giver.battleActor != null)
                        ? bf.giver.battleActor.ActorId
                        : 0;
                    curBuffCount++;
                }
            }

            int curSkillCount = 0;
            if (beh != null && beh.mobaSkills != null)
            {
                List<MobaSkill> skills = beh.mobaSkills;
                int sLen = skills.Count;
                for (int s = 0; s < sLen && curSkillCount < MAX_TRACKED_SKILLS; s++)
                {
                    MobaSkill sk = skills[s];
                    if (sk == null || sk.skillData == null)
                    {
                        continue;
                    }
                    _curSkillIds[curSkillCount] = sk.skillData.iSkillId;
                    _curSkillRestCd[curSkillCount] = sk.iRestCoolDownFrames;
                    _curSkillCapIdx[curSkillCount] = sk.skillData.iCapIndex;
                    curSkillCount++;
                }
            }

            int slot = ResolveHeroSnapshotSlot(actorId, cursorHint);
            bool hadPrev = (_heroPrev[slot].Valid && _heroPrev[slot].ActorId == actorId);

            if (hadPrev)
            {
                int recentSkillId;
                int recentAimTag;
                LookupHookContext(actorId, frameNo, out recentSkillId, out recentAimTag);

                if (curHp != _heroPrev[slot].Hp)
                {
                    RecordDirectEvent(
                        frameNo,
                        actorId,
                        5,
                        (byte)BlackboxEventKind.HpDelta,
                        _heroPrev[slot].Hp,
                        curHp,
                        recentSkillId);
                }

                if (isDead != 0 && _heroPrev[slot].WasDead == 0)
                {
                    RecordDirectEvent(
                        frameNo,
                        actorId,
                        5,
                        (byte)BlackboxEventKind.ActorDied,
                        _heroPrev[slot].Hp,
                        posX,
                        posZ);
                }

                if (aimId != _heroPrev[slot].AimId)
                {
                    RecordDirectEvent(
                        frameNo,
                        actorId,
                        5,
                        (byte)BlackboxEventKind.AimChanged,
                        _heroPrev[slot].AimId,
                        aimId,
                        recentAimTag);
                }

                // Buff diff (16-bit mask handles multiple instances of identical buffId cleanly with 0 alloc)
                int prevBuffCount = _heroPrev[slot].BuffCount;
                uint matchedPrevMask = 0u;
                for (int cb = 0; cb < curBuffCount; cb++)
                {
                    int cid = _curBuffIds[cb];
                    int cgiver = _curBuffGiver[cb];
                    int foundPrev = -1;
                    for (int pb = 0; pb < prevBuffCount; pb++)
                    {
                        uint bit = 1u << pb;
                        if ((matchedPrevMask & bit) != 0u)
                        {
                            continue;
                        }
                        if (_heroPrev[slot].BuffIds[pb] == cid && _heroPrev[slot].BuffGiver[pb] == cgiver)
                        {
                            foundPrev = pb;
                            break;
                        }
                    }
                    if (foundPrev < 0)
                    {
                        for (int pb = 0; pb < prevBuffCount; pb++)
                        {
                            uint bit = 1u << pb;
                            if ((matchedPrevMask & bit) == 0u && _heroPrev[slot].BuffIds[pb] == cid)
                            {
                                foundPrev = pb;
                                break;
                            }
                        }
                    }
                    if (foundPrev >= 0)
                    {
                        matchedPrevMask |= (1u << foundPrev);
                    }
                    else
                    {
                        RecordDirectEvent(
                            frameNo,
                            actorId,
                            5,
                            (byte)BlackboxEventKind.BuffAdded,
                            cid,
                            _curBuffRest[cb],
                            cgiver);
                    }
                }
                for (int pb = 0; pb < prevBuffCount; pb++)
                {
                    if ((matchedPrevMask & (1u << pb)) == 0u)
                    {
                        RecordDirectEvent(
                            frameNo,
                            actorId,
                            5,
                            (byte)BlackboxEventKind.BuffRemoved,
                            _heroPrev[slot].BuffIds[pb],
                            _heroPrev[slot].BuffRest[pb],
                            _heroPrev[slot].BuffGiver[pb]);
                    }
                }

                // Skill cooldown jump detection
                int prevSkillCount = _heroPrev[slot].SkillCount;
                for (int cs = 0; cs < curSkillCount; cs++)
                {
                    int curRest = _curSkillRestCd[cs];
                    if (curRest <= 0)
                    {
                        continue;
                    }
                    int sid = _curSkillIds[cs];
                    int prevRest = 0;
                    for (int ps = 0; ps < prevSkillCount; ps++)
                    {
                        if (_heroPrev[slot].SkillIds[ps] == sid)
                        {
                            prevRest = _heroPrev[slot].SkillRestCd[ps];
                            break;
                        }
                    }
                    if (prevRest <= 0 || curRest > prevRest + 1)
                    {
                        RecordDirectEvent(
                            frameNo,
                            actorId,
                            5,
                            (byte)BlackboxEventKind.SkillCdStarted,
                            sid,
                            curRest,
                            _curSkillCapIdx[cs]);
                    }
                }

                // Non-pathfinding external displacement (> 1.0cm D4 threshold matching MoveAgent CommitVisualAfterTick)
                int maFlags;
                int maSpd;
                int maRem;
                int maIdx;
                int maCnt;
                int maTx;
                int maTz;
                int unexpDx;
                int unexpDz;
                if (WemobaLanDeterministicMoveAgent.TryGetActorMoveDiag(
                        hero,
                        out maFlags,
                        out maSpd,
                        out maRem,
                        out maIdx,
                        out maCnt,
                        out maTx,
                        out maTz,
                        out unexpDx,
                        out unexpDz))
                {
                    long uSq = (long)unexpDx * (long)unexpDx + (long)unexpDz * (long)unexpDz;
                    if (uSq > (100L * 100L))
                    {
                        RecordDirectEvent(
                            frameNo,
                            actorId,
                            5,
                            (byte)BlackboxEventKind.ExternalTeleport,
                            unexpDx,
                            unexpDz,
                            stateId);
                    }
                }
            }

            // Update baseline snapshot in-place (zero heap allocation)
            _heroPrev[slot].Valid = true;
            _heroPrev[slot].ActorId = actorId;
            _heroPrev[slot].Hp = curHp;
            _heroPrev[slot].MaxHp = maxHp;
            _heroPrev[slot].PosX = posX;
            _heroPrev[slot].PosZ = posZ;
            _heroPrev[slot].AimId = aimId;
            _heroPrev[slot].StateId = stateId;
            _heroPrev[slot].WasDead = isDead;
            _heroPrev[slot].BuffCount = curBuffCount;
            _heroPrev[slot].SkillCount = curSkillCount;
            for (int b = 0; b < curBuffCount; b++)
            {
                _heroPrev[slot].BuffIds[b] = _curBuffIds[b];
                _heroPrev[slot].BuffRest[b] = _curBuffRest[b];
                _heroPrev[slot].BuffGiver[b] = _curBuffGiver[b];
            }
            for (int s = 0; s < curSkillCount; s++)
            {
                _heroPrev[slot].SkillIds[s] = _curSkillIds[s];
                _heroPrev[slot].SkillRestCd[s] = _curSkillRestCd[s];
            }
        }
    }
}
