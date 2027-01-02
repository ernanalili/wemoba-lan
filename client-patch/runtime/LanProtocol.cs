using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using LitJson;
using Moba;

namespace WemobaLan
{
    public static class MsgType
    {
        public const byte PING = 0x01;
        // The first heartbeat doubles as HELLO so older servers still reply with PONG.
        public const byte HELLO_REQ = PING;
        public const byte PONG = 0x02;
        public const byte AUTH_ACTIVATE_REQ = 0x03;
        public const byte AUTH_ACTIVATE_RESP = 0x04;
        public const byte AUTH_LOGIN_REQ = 0x05;
        public const byte AUTH_LOGIN_RESP = 0x06;
        public const byte AUTH_VERIFY_REQ = 0x07;
        public const byte AUTH_VERIFY_RESP = 0x08;
        public const byte SOCIAL_REQ = 0x09;
        public const byte SOCIAL_EVENT = 0x0A;
        public const byte ERROR = 0x0F;

        public const byte CREATE_ROOM_REQ = 0x10;
        public const byte CREATE_ROOM_RESP = 0x11;
        public const byte JOIN_ROOM_REQ = 0x12;
        public const byte JOIN_ROOM_RESP = 0x13;
        public const byte LEAVE_ROOM_REQ = 0x14;
        public const byte LEAVE_ROOM_RESP = 0x15;
        public const byte SWITCH_TEAM_REQ = 0x16;
        public const byte KICK_PLAYER_REQ = 0x17;
        public const byte SELECT_HERO_REQ = 0x18;
        public const byte ROOM_CHAT_REQ = 0x19;
        public const byte ROOM_STATE = 0x1A;
        public const byte ROOM_CHAT_BROADCAST = 0x1B;
        public const byte BP_ACTION_REQ = 0x1C;
        public const byte ARAM_ACTION_REQ = 0x1D;

        public const byte START_MATCH_REQ = 0x20;
        public const byte MATCH_INIT = 0x21;
        public const byte BATTLE_LOADED = 0x22;
        public const byte BATTLE_START = 0x23;
        public const byte RECONNECT_REQ = 0x24;
        public const byte RECONNECT_RESP = 0x25;
        public const byte END_MATCH_REQ = 0x26;
        public const byte MATCH_ENDED = 0x27;

        public const byte FRAME_INPUT = 0x30;
        public const byte FRAME_BROADCAST = 0x31;
        public const byte REPLAY_REQ = 0x32;
        public const byte REPLAY_RESP = 0x33;
        public const byte FRAME_STATE_HASH = 0x34;
        public const byte FRAME_DESYNC_DIAG = 0x35;
    }

    public static class LanBuildInfo
    {
        // Increment whenever lockstep/sync behavior changes to prevent mixed-APK desync rooms.
        public const int CLIENT_BUILD_VERSION = 22;
    }

    public static class ExtCmdId
    {
        public const int BUY_ARM = 16;
        public const int SELL_ARM = 17;
        public const int BUY_ATTR_ARM = 18;
        public const int UPGRADE_SKILL = 19;
        public const int MINIMAP_SIGNAL = 20;
        public const int SET_AUTO_AI = 21;
        public const int CAST_JIAXUE = 22;
        public const int ADJUST_SKILL_DIR = 23;
        public const int SURRENDER_VOTE = 24;
        public const int SET_SLOT_VOTE_ACTIVE = 25;
    }

    public sealed class RawWirePacket
    {
        public byte MsgType;
        public byte[] Payload;

        public RawWirePacket(byte msgType, byte[] payload)
        {
            MsgType = msgType;
            Payload = payload ?? new byte[0];
        }
    }

    public sealed class RoomPlayerView
    {
        public int Slot;
        public int Team; // 1 = Blue, 2 = Red
        public string PlayerId = "";
        public string Nickname = "";
        public bool IsAi;
        public int AiDifficulty;
        public int HeroId;
        public int SkinId;
        public int SummonerSkillId = 1;
        public int SummonerSkill2 = 0;
        public int[] StoneIds = new int[6];
        public bool Ready;
        public bool Loaded;
        public bool Connected;
        public int RttMs;
        public long DisconnectDeadlineMs;
    }

    public sealed class BpSwapOfferData
    {
        public int FromSlot;
        public int ToSlot;
        public long ExpiresAtMs;
    }

    public sealed class BpStateViewData
    {
        public string Stage = "BAN"; // BAN | PICK | ADJUST
        public int StepIndex;
        public int TotalSteps;
        public int ActiveTeam; // 1=Blue, 2=Red, 0=Adjust
        public List<int> ActiveSlots = new List<int>();
        public int BansPerTeam = 2;
        public List<int> BlueBans = new List<int>();
        public List<int> RedBans = new List<int>();
        public Dictionary<int, int> HoverBySlot = new Dictionary<int, int>();
        public List<int> LockedSlots = new List<int>();
        public long TurnDeadlineMs;
        public long ServerTimeMs;
        public List<BpSwapOfferData> SwapOffers = new List<BpSwapOfferData>();

        public bool IsSlotActive(int slot)
        {
            for (int i = 0; i < ActiveSlots.Count; i++)
            {
                if (ActiveSlots[i] == slot) return true;
            }
            return false;
        }

        public bool IsSlotLocked(int slot)
        {
            for (int i = 0; i < LockedSlots.Count; i++)
            {
                if (LockedSlots[i] == slot) return true;
            }
            return false;
        }

        public bool IsHeroBanned(int heroId)
        {
            if (heroId <= 0) return false;
            for (int i = 0; i < BlueBans.Count; i++) if (BlueBans[i] == heroId) return true;
            for (int i = 0; i < RedBans.Count; i++) if (RedBans[i] == heroId) return true;
            return false;
        }

        public int GetHoverForSlot(int slot)
        {
            int h;
            return HoverBySlot.TryGetValue(slot, out h) ? h : 0;
        }
    }

    public sealed class RoomSnapshotData
    {
        public string RoomCode = "";
        public string Mode = "5v5";
        public string State = "LOBBY";
        public string HostPlayerId = "";
        public int MaxPlayers = 10;
        public int TeamSize = 5;
        public int MapId = 1902;
        public bool Ranked;
        public int MainlandPlayType = 11;
        public int TickMs = 66;
        public string MatchId = "";
        public uint CurrentFrame;
        public struct BenchHero
        {
            public int HeroId, SkinId, DroppedBySlot;
        }

        public struct AramView
        {
            public bool Active;
            public BenchHero[] BlueBench, RedBench;
            public int[] RerollsLeftBySlot, RerollsGrantedBySlot;
        }

        public AramView Aram;
        internal int ClonePhase;
        internal long CloneDeadlineMs, CloneServerOffsetMs;
        public bool DraftMode;
        public BpStateViewData Bp;
        public List<RoomPlayerView> Players = new List<RoomPlayerView>();
    }

    public sealed class MatchRosterSlot
    {
        public int Slot;
        public int Team; // 1 = Blue, 2 = Red
        public string PlayerId = "";
        public string Nickname = "";
        public bool IsAi;
        public int AiDifficulty;
        public int HeroId;
        public int SkinId;
        public int SummonerSkillId = 1;
        public int[] StoneIds = new int[6];

        // Resolved valid in-game client IDs (deterministic across all machines)
        public int ResolvedHeroId;
        public int ResolvedSkinId;
        public bool AutoAiEnabled;
        public bool VoteExcluded;
    }

    public sealed class ReplayControlData
    {
        public bool IsReplay;
        public string PassLabel = "";
        public int TargetFps = 60;
        public int SpeedMult = 1;
        public int CameraPatrolFrames = 0;
        public uint StopAtFrame = 0u;
    }

    public sealed class MatchInitData
    {
        public string RoomCode = "";
        public string MatchId = "";
        public string Mode = "5v5";
        public int MapId = 1902;
        public bool Ranked;
        public int MainlandPlayType = 11;
        public uint RandomSeed = 1;
        public int TickMs = 66;
        public int LoadTimeoutMs = 20000;
        public ReplayControlData ReplayCtrl = null;
        public List<MatchRosterSlot> Roster = new List<MatchRosterSlot>();
    }

    public struct SlotSyncCommand
    {
        public byte PlayerSlot; // 0..9
        public comm_sync_struct Cmd;
        public bool HasValidStruct;
    }

    public sealed class ServerFrameBroadcast
    {
        public uint FrameNo;
        public SlotSyncCommand[] Commands;
    }

    public sealed class RoomChatBroadcastData
    {
        public string RoomCode = "";
        public string SenderId = "";
        public string SenderName = "";
        public int Slot;
        public int Team = 1;
        public string Text = "";
        public long ServerTs;
        public string Scope = "room";
        public int QuickId = 0;
        public int HeroId = 0;
    }

    public static class LanProtocol
    {
        internal static void ReadScoreDetails(JsonData p, MOBAProtocol.PvpPlayerStatistic a)
        {
            JsonData arms = HasKey(p, "arms") ? p["arms"] : null;
            if (arms != null && arms.IsArray)
            {
                a.dwArmNum = (uint)Math.Min(6, arms.Count);
                for (int i = 0; i < a.dwArmNum; i++) a.ArmList[i] = (uint)(int)arms[i];
            }
            a.wHeroLevel = (ushort)GetInt(p, "level", 0);
            WemobaOfflineCustomRoom.FillFullStatistics(a, GetInt(p, "money", 0),
                GetInt(p, "damage", 0), GetInt(p, "taken", 0),
                GetInt(p, "hero_damage", 0), GetInt(p, "hero_taken", 0));
        }

        internal const string SocialPresence = "presence";
        internal const string Dnd = "dnd";

        // PlaySkill t2: bit 0 manual, bits 1..30 friend actor, bit 31 wheel drag.
        internal const int WheelDrag = int.MinValue;
        internal const int FriendMask = 0x7ffffffe;
        public const int MAX_PACKET_LENGTH = 1024 * 1024;
        public const int COMM_SYNC_BYTES = 40;

        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static long NowUnixMs()
        {
            return (long)(DateTime.UtcNow - UnixEpoch).TotalMilliseconds;
        }

        // ---------------- Big-Endian Wire Primitives ----------------

        public static void WriteUInt32BE(byte[] buf, int offset, uint val)
        {
            buf[offset] = (byte)((val >> 24) & 0xFF);
            buf[offset + 1] = (byte)((val >> 16) & 0xFF);
            buf[offset + 2] = (byte)((val >> 8) & 0xFF);
            buf[offset + 3] = (byte)(val & 0xFF);
        }

        public static void WriteUInt16BE(byte[] buf, int offset, ushort val)
        {
            buf[offset] = (byte)((val >> 8) & 0xFF);
            buf[offset + 1] = (byte)(val & 0xFF);
        }

        public static uint ReadUInt32BE(byte[] buf, int offset)
        {
            return ((uint)buf[offset] << 24) |
                   ((uint)buf[offset + 1] << 16) |
                   ((uint)buf[offset + 2] << 8) |
                   (uint)buf[offset + 3];
        }

        public static ushort ReadUInt16BE(byte[] buf, int offset)
        {
            return (ushort)(((int)buf[offset] << 8) | (int)buf[offset + 1]);
        }

        // ---------------- Little-Endian 40B comm_sync_struct ----------------

        public static void WriteInt32LE(byte[] buf, int offset, int val)
        {
            buf[offset] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
            buf[offset + 2] = (byte)((val >> 16) & 0xFF);
            buf[offset + 3] = (byte)((val >> 24) & 0xFF);
        }

        public static int ReadInt32LE(byte[] buf, int offset)
        {
            return (int)buf[offset] |
                   ((int)buf[offset + 1] << 8) |
                   ((int)buf[offset + 2] << 16) |
                   ((int)buf[offset + 3] << 24);
        }

        public static byte[] EncodeCommSyncStructLE(comm_sync_struct s)
        {
            byte[] b = new byte[COMM_SYNC_BYTES];
            WriteInt32LE(b, 0, s.cmd_id);
            WriteInt32LE(b, 4, s.player_id);
            WriteInt32LE(b, 8, s.frame_cnt);
            WriteInt32LE(b, 12, s.t1);
            WriteInt32LE(b, 16, s.t2);
            WriteInt32LE(b, 20, s.t3);
            WriteInt32LE(b, 24, s.t4);
            WriteInt32LE(b, 28, s.t5);
            WriteInt32LE(b, 32, s.t6);
            WriteInt32LE(b, 36, s.t7);
            return b;
        }

        public static bool TryDecodeCommSyncStructLE(byte[] buf, int offset, int len, out comm_sync_struct s)
        {
            s = new comm_sync_struct();
            if (buf == null || len < COMM_SYNC_BYTES || offset + COMM_SYNC_BYTES > buf.Length)
            {
                return false;
            }
            s.cmd_id = ReadInt32LE(buf, offset + 0);
            s.player_id = ReadInt32LE(buf, offset + 4);
            s.frame_cnt = ReadInt32LE(buf, offset + 8);
            s.t1 = ReadInt32LE(buf, offset + 12);
            s.t2 = ReadInt32LE(buf, offset + 16);
            s.t3 = ReadInt32LE(buf, offset + 20);
            s.t4 = ReadInt32LE(buf, offset + 24);
            s.t5 = ReadInt32LE(buf, offset + 28);
            s.t6 = ReadInt32LE(buf, offset + 32);
            s.t7 = ReadInt32LE(buf, offset + 36);
            return true;
        }

        // ---------------- Outer Frame Packet Framing ----------------
        // [4B uint32 BE Length N][1B MsgType][N-1B Payload], where N = 1 + payloadLen

        public static byte[] EncodeWireFrame(byte msgType, byte[] payload)
        {
            int payloadLen = (payload != null) ? payload.Length : 0;
            if (payloadLen < 0 || payloadLen >= MAX_PACKET_LENGTH)
            {
                throw new InvalidOperationException("Frame length out of range: " + payloadLen);
            }
            uint n = (uint)(1 + payloadLen);
            byte[] frame = new byte[4 + (int)n];
            WriteUInt32BE(frame, 0, n);
            frame[4] = msgType;
            if (payloadLen > 0)
            {
                Buffer.BlockCopy(payload, 0, frame, 5, payloadLen);
            }
            return frame;
        }

        public static byte[] EncodeJsonWireFrame(byte msgType, JsonData data)
        {
            string json = (data != null) ? data.ToJson() : "{}";
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            return EncodeWireFrame(msgType, utf8);
        }

        // 0x30 MSG_FRAME_INPUT: [4B uint32 BE client_frame_hint][40B raw_cmd_bytes]
        public static byte[] EncodeFrameInputWireFrame(uint clientFrameHint, comm_sync_struct cmd)
        {
            byte[] payload = new byte[4 + COMM_SYNC_BYTES];
            WriteUInt32BE(payload, 0, clientFrameHint);
            WriteInt32LE(payload, 4, cmd.cmd_id);
            WriteInt32LE(payload, 8, cmd.player_id);
            WriteInt32LE(payload, 12, cmd.frame_cnt);
            WriteInt32LE(payload, 16, cmd.t1);
            WriteInt32LE(payload, 20, cmd.t2);
            WriteInt32LE(payload, 24, cmd.t3);
            WriteInt32LE(payload, 28, cmd.t4);
            WriteInt32LE(payload, 32, cmd.t5);
            WriteInt32LE(payload, 36, cmd.t6);
            WriteInt32LE(payload, 40, cmd.t7);
            return EncodeWireFrame(MsgType.FRAME_INPUT, payload);
        }

        // 0x32 MSG_REPLAY_REQ: [4B uint32 BE from_frame][4B uint32 BE to_frame]
        public static byte[] EncodeReplayReqWireFrame(uint fromFrame, uint toFrame)
        {
            byte[] payload = new byte[8];
            WriteUInt32BE(payload, 0, fromFrame);
            WriteUInt32BE(payload, 4, toFrame);
            return EncodeWireFrame(MsgType.REPLAY_REQ, payload);
        }

        private static void WriteUInt64LE(byte[] buf, int offset, ulong val)
        {
            WriteInt32LE(buf, offset, (int)(val & 0xFFFFFFFFUL));
            WriteInt32LE(buf, offset + 4, (int)(val >> 32));
        }

        public static byte[] EncodeFrameStateHashWireFrame(
            uint frameNo,
            ulong totalHash,
            ulong posHash,
            ulong hpHash,
            ulong goldHash,
            ulong rngHash)
        {
            byte[] payload = new byte[44];
            WriteInt32LE(payload, 0, (int)frameNo);
            WriteUInt64LE(payload, 4, totalHash);
            WriteUInt64LE(payload, 12, posHash);
            WriteUInt64LE(payload, 20, hpHash);
            WriteUInt64LE(payload, 28, goldHash);
            WriteUInt64LE(payload, 36, rngHash);
            return EncodeWireFrame(MsgType.FRAME_STATE_HASH, payload);
        }

        private static readonly SlotSyncCommand[] EmptySlotCommands = new SlotSyncCommand[0];

        // 0x31 MSG_FRAME_BROADCAST Payload Decoder
        public static ServerFrameBroadcast DecodeFrameBroadcastPayload(byte[] buf, int startOffset, out int bytesRead)
        {
            bytesRead = 0;
            if (buf == null || buf.Length - startOffset < 6)
            {
                return null;
            }
            uint frameNo = ReadUInt32BE(buf, startOffset);
            ushort cmdCount = ReadUInt16BE(buf, startOffset + 4);
            int cursor = startOffset + 6;

            SlotSyncCommand[] cmds = (cmdCount == 0) ? EmptySlotCommands : new SlotSyncCommand[cmdCount];
            for (int i = 0; i < cmdCount; i++)
            {
                if (buf.Length - cursor < 3)
                {
                    return null;
                }
                byte slot = buf[cursor];
                ushort cmdLen = ReadUInt16BE(buf, cursor + 1);
                cursor += 3;
                if (buf.Length - cursor < cmdLen)
                {
                    return null;
                }
                comm_sync_struct decoded;
                bool ok = TryDecodeCommSyncStructLE(buf, cursor, cmdLen, out decoded);
                if (ok)
                {
                    decoded.player_id = (int)slot + 1;
                    // Preserve original source frame on Pick(7) and PlaySkill(4) so lockstep replay can reject
                    // stale inputs sent before a hero's death/respawn life boundary (driver sets authoritative frameNo later).
                    if (decoded.cmd_id != 7 && decoded.cmd_id != 4)
                    {
                        decoded.frame_cnt = (int)frameNo;
                    }
                }
                cmds[i].PlayerSlot = slot;
                cmds[i].Cmd = decoded;
                cmds[i].HasValidStruct = ok;
                cursor += cmdLen;
            }

            bytesRead = cursor - startOffset;
            ServerFrameBroadcast fb = new ServerFrameBroadcast();
            fb.FrameNo = frameNo;
            fb.Commands = cmds;
            return fb;
        }

        // 0x33 MSG_REPLAY_RESP Payload Decoder
        public static List<ServerFrameBroadcast> DecodeReplayRespPayload(byte[] buf, out uint latestServerFrame, out bool hasMore)
        {
            uint fromFrame;
            return DecodeReplayRespPayload(buf, out fromFrame, out latestServerFrame, out hasMore);
        }

        public static List<ServerFrameBroadcast> DecodeReplayRespPayload(byte[] buf, out uint fromFrame, out uint latestServerFrame, out bool hasMore)
        {
            fromFrame = 0;
            latestServerFrame = 0;
            hasMore = false;
            List<ServerFrameBroadcast> list = new List<ServerFrameBroadcast>();
            if (buf == null || buf.Length < 11)
            {
                return list;
            }
            fromFrame = ReadUInt32BE(buf, 0);
            latestServerFrame = ReadUInt32BE(buf, 4);
            ushort frameCount = ReadUInt16BE(buf, 8);
            hasMore = buf[10] != 0;

            int cursor = 11;
            for (int i = 0; i < frameCount; i++)
            {
                int consumed;
                ServerFrameBroadcast fb = DecodeFrameBroadcastPayload(buf, cursor, out consumed);
                if (fb == null || consumed <= 0)
                {
                    break;
                }
                cursor += consumed;
                list.Add(fb);
            }
            return list;
        }

        // ---------------- LitJson Safe Helpers ----------------

        public static JsonData ParseJson(byte[] payload)
        {
            JsonData empty = new JsonData();
            empty.SetJsonType(JsonType.Object);
            if (payload == null || payload.Length == 0)
            {
                return empty;
            }
            try
            {
                string text = Encoding.UTF8.GetString(payload);
                JsonData parsed = JsonMapper.ToObject(text);
                if (parsed == null || !parsed.IsObject)
                {
                    return empty;
                }
                return parsed;
            }
            catch
            {
                return empty;
            }
        }

        internal static JsonData ReconnectRequest(string roomCode, uint frame, string hotfixVersion)
        {
            JsonData req = new JsonData();
            req["room_code"] = roomCode;
            req["last_synced_frame"] = (int)frame;
            req["hotfix_version"] = hotfixVersion;
            return req;
        }

        // Optional on successful login/verify and IN_ACTIVE_MATCH. Older servers omit the hint.
        internal static bool TryReadActiveRoom(JsonData data, out string code, out string state, out string playerId)
        {
            code = GetString(data, "active_room_code", "");
            state = GetString(data, "active_room_state", "");
            playerId = GetString(data, "active_player_id", "");
            if (code.Length != 6) return false;
            for (int i = 0; i < code.Length; i++)
                if (code[i] < '0' || code[i] > '9') return false;
            return true;
        }

        public static bool HasKey(JsonData obj, string key)
        {
            if (obj == null || !obj.IsObject) return false;
            IDictionary dict = obj as IDictionary;
            return dict != null && dict.Contains(key) && obj[key] != null;
        }

        public static string GetString(JsonData obj, string key, string fallback)
        {
            if (!HasKey(obj, key)) return fallback;
            JsonData v = obj[key];
            if (v == null) return fallback;
            if (v.IsString) return (string)v;
            return v.ToString();
        }

        public static int GetInt(JsonData obj, string key, int fallback)
        {
            if (!HasKey(obj, key)) return fallback;
            JsonData v = obj[key];
            if (v == null) return fallback;
            if (v.IsInt) return (int)v;
            if (v.IsLong)
            {
                long lv = (long)v;
                if (lv < (long)int.MinValue || lv > (long)int.MaxValue) return fallback;
                return (int)lv;
            }
            if (v.IsDouble)
            {
                double dv = (double)v;
                if (double.IsNaN(dv) || double.IsInfinity(dv) || dv < (double)int.MinValue || dv > (double)int.MaxValue) return fallback;
                return (int)dv;
            }
            int parsed;
            if (int.TryParse(v.ToString(), out parsed)) return parsed;
            return fallback;
        }

        public static long GetLong(JsonData obj, string key, long fallback)
        {
            if (!HasKey(obj, key)) return fallback;
            JsonData v = obj[key];
            if (v == null) return fallback;
            if (v.IsLong) return (long)v;
            if (v.IsInt) return (long)(int)v;
            if (v.IsDouble)
            {
                double dv = (double)v;
                if (double.IsNaN(dv) || double.IsInfinity(dv) || dv < -9223372036854775000.0 || dv > 9223372036854775000.0) return fallback;
                return (long)dv;
            }
            long parsed;
            if (long.TryParse(v.ToString(), out parsed)) return parsed;
            return fallback;
        }

        public static uint GetUInt(JsonData obj, string key, uint fallback)
        {
            long val = GetLong(obj, key, (long)fallback);
            if (val < 0 || val > 0xFFFFFFFFL) return fallback;
            return (uint)val;
        }

        public static bool GetBool(JsonData obj, string key, bool fallback)
        {
            if (!HasKey(obj, key)) return fallback;
            JsonData v = obj[key];
            if (v == null) return fallback;
            if (v.IsBoolean) return (bool)v;
            if (v.IsInt) return ((int)v) != 0;
            if (v.IsLong) return ((long)v) != 0L;
            if (v.IsString)
            {
                string s = ((string)v).Trim().ToLowerInvariant();
                if (s == "true" || s == "1") return true;
                if (s == "false" || s == "0") return false;
            }
            return fallback;
        }

        public static int ResolveDefaultMainlandPlayType(string mode)
        {
            if (mode == "1v1") return 5;
            if (mode == "3v3") return 7;
            return 11;
        }

        private static RoomSnapshotData.BenchHero[] ParseBench(JsonData arr)
        {
            RoomSnapshotData.BenchHero[] heroes = new RoomSnapshotData.BenchHero[arr.Count];
            for (int i = 0; i < arr.Count; i++)
            {
                JsonData item = arr[i];
                heroes[i].HeroId = (int)item["hero_id"];
                heroes[i].SkinId = (int)item["skin_id"];
                heroes[i].DroppedBySlot = (int)item["dropped_by_slot"];
            }
            return heroes;
        }

        public static RoomSnapshotData ParseRoomSnapshot(JsonData roomObj)
        {
            if (roomObj == null || !roomObj.IsObject) return null;
            RoomSnapshotData snap = new RoomSnapshotData();
            snap.RoomCode = GetString(roomObj, "room_code", "");
            snap.Mode = GetString(roomObj, "mode", "5v5");
            snap.State = GetString(roomObj, "state", "LOBBY");
            snap.HostPlayerId = GetString(roomObj, "host_player_id", "");
            snap.MaxPlayers = GetInt(roomObj, "max_players", 10);
            snap.TeamSize = GetInt(roomObj, "team_size", 5);
            snap.MapId = GetInt(roomObj, "map_id", 1902);
            snap.Ranked = GetBool(roomObj, "ranked", false);
            int defaultSnapPt = ResolveDefaultMainlandPlayType(snap.Mode);
            int parsedSnapPt = GetInt(roomObj, "mainland_play_type", defaultSnapPt);
            snap.MainlandPlayType = (parsedSnapPt > 0) ? parsedSnapPt : defaultSnapPt;
            snap.TickMs = GetInt(roomObj, "tick_ms", 66);
            snap.MatchId = GetString(roomObj, "match_id", "");
            snap.CurrentFrame = GetUInt(roomObj, "current_frame", 0);
            if (HasKey(roomObj, "aram"))
            {
                JsonData aram = roomObj["aram"];
                snap.Aram.Active = (bool)aram["active"];
                snap.Aram.BlueBench = ParseBench(aram["blue_bench"]);
                snap.Aram.RedBench = ParseBench(aram["red_bench"]);
                snap.Aram.RerollsLeftBySlot = new int[snap.MaxPlayers];
                snap.Aram.RerollsGrantedBySlot = new int[snap.MaxPlayers];
                for (int slot = 0; slot < snap.MaxPlayers; slot++)
                {
                    string key = slot.ToString();
                    if (!HasKey(aram["rerolls_granted_by_slot"], key)) continue;
                    snap.Aram.RerollsLeftBySlot[slot] = (int)aram["rerolls_left_by_slot"][key];
                    snap.Aram.RerollsGrantedBySlot[slot] = (int)aram["rerolls_granted_by_slot"][key];
                }
            }
            if (snap.MapId == 1914 && !snap.Ranked && snap.State == "LOBBY")
            {
                snap.ClonePhase = GetInt(roomObj, "clone_phase", 0);
                snap.CloneDeadlineMs = GetLong(roomObj, "clone_deadline_ms", 0L);
                long server = GetLong(roomObj, "server_time_ms", 0L);
                if (server > 0) snap.CloneServerOffsetMs = server - NowUnixMs();
            }
            snap.DraftMode = GetBool(roomObj, "draft_mode", false);
            if (HasKey(roomObj, "bp"))
            {
                snap.Bp = ParseBpStateView(roomObj["bp"]);
            }

            if (HasKey(roomObj, "players"))
            {
                JsonData arr = roomObj["players"];
                if (arr != null && arr.IsArray)
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        JsonData p = arr[i];
                        if (p == null || !p.IsObject) continue;
                        RoomPlayerView pv = new RoomPlayerView();
                        pv.Slot = GetInt(p, "slot", i);
                        pv.Team = GetInt(p, "team", pv.Slot < snap.TeamSize ? 1 : 2);
                        pv.PlayerId = GetString(p, "player_id", "");
                        pv.Nickname = GetString(p, "nickname", "Player");
                        pv.IsAi = GetBool(p, "is_ai", false);
                        pv.AiDifficulty = GetInt(p, "ai_difficulty", 0);
                        pv.HeroId = GetInt(p, "hero_id", 0);
                        pv.SkinId = GetInt(p, "skin_id", 0);
                        pv.SummonerSkillId = GetInt(p, "summoner_skill_id", 1);
                        pv.SummonerSkill2 = GetInt(p, "summoner_skill_2", 0);
                        pv.StoneIds = GetIntArrayFixed6(p, "stone_ids");
                        pv.Ready = GetBool(p, "ready", false);
                        pv.Loaded = GetBool(p, "loaded", false);
                        pv.Connected = GetBool(p, "connected", true);
                        pv.RttMs = GetInt(p, "rtt_ms", 0);
                        pv.DisconnectDeadlineMs = GetLong(p, "disconnect_deadline_ms", 0L);
                        snap.Players.Add(pv);
                    }
                }
            }
            return snap;
        }

        public static MatchInitData ParseMatchInit(JsonData obj)
        {
            if (obj == null || !obj.IsObject) return null;
            MatchInitData init = new MatchInitData();
            init.RoomCode = GetString(obj, "room_code", "");
            init.MatchId = GetString(obj, "match_id", "");
            init.Mode = GetString(obj, "mode", "5v5");
            init.MapId = GetInt(obj, "map_id", 1902);
            init.Ranked = GetBool(obj, "ranked", false);
            int defaultInitPt = ResolveDefaultMainlandPlayType(init.Mode);
            int parsedInitPt = GetInt(obj, "mainland_play_type", defaultInitPt);
            init.MainlandPlayType = (parsedInitPt > 0) ? parsedInitPt : defaultInitPt;
            init.RandomSeed = GetUInt(obj, "random_seed", 123456789u);
            if (init.RandomSeed == 0) init.RandomSeed = 1u;
            init.TickMs = GetInt(obj, "tick_ms", 66);
            init.LoadTimeoutMs = GetInt(obj, "load_timeout_ms", 20000);
            if (HasKey(obj, "replay_ctrl"))
            {
                JsonData rc = obj["replay_ctrl"];
                if (rc != null && rc.IsObject)
                {
                    ReplayControlData ctrl = new ReplayControlData();
                    ctrl.IsReplay = GetBool(rc, "is_replay", false);
                    ctrl.PassLabel = GetString(rc, "pass_label", "");
                    ctrl.TargetFps = GetInt(rc, "target_fps", 60);
                    ctrl.SpeedMult = GetInt(rc, "speed_mult", 1);
                    ctrl.CameraPatrolFrames = GetInt(rc, "camera_patrol_frames", 0);
                    ctrl.StopAtFrame = GetUInt(rc, "stop_frame", 0u);
                    if (ctrl.TargetFps < 10) ctrl.TargetFps = 10;
                    if (ctrl.TargetFps > 120) ctrl.TargetFps = 120;
                    if (ctrl.SpeedMult < 1) ctrl.SpeedMult = 1;
                    if (ctrl.SpeedMult > 8) ctrl.SpeedMult = 8;
                    init.ReplayCtrl = ctrl;
                }
            }

            if (HasKey(obj, "roster"))
            {
                JsonData arr = obj["roster"];
                if (arr != null && arr.IsArray)
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        JsonData r = arr[i];
                        if (r == null || !r.IsObject) continue;
                        MatchRosterSlot s = new MatchRosterSlot();
                        s.Slot = GetInt(r, "slot", i);
                        s.Team = GetInt(r, "team", 1);
                        s.PlayerId = GetString(r, "player_id", "");
                        s.Nickname = GetString(r, "nickname", "Player");
                        s.IsAi = GetBool(r, "is_ai", false);
                        s.AiDifficulty = GetInt(r, "ai_difficulty", 0);
                        s.HeroId = GetInt(r, "hero_id", 0);
                        s.SkinId = GetInt(r, "skin_id", 0);
                        s.SummonerSkillId = GetInt(r, "summoner_skill_id", 1);
                        s.StoneIds = GetIntArrayFixed6(r, "stone_ids");
                        s.AutoAiEnabled = s.IsAi;
                        init.Roster.Add(s);
                    }
                }
            }
            return init;
        }

        public static RoomChatBroadcastData ParseRoomChatBroadcast(JsonData obj)
        {
            if (obj == null || !obj.IsObject) return null;
            RoomChatBroadcastData chat = new RoomChatBroadcastData();
            chat.RoomCode = GetString(obj, "room_code", "");
            chat.SenderId = GetString(obj, "sender_id", "");
            chat.SenderName = GetString(obj, "sender_name", "");
            chat.Slot = GetInt(obj, "slot", 0);
            chat.Team = GetInt(obj, "team", 1);
            chat.Text = GetString(obj, "text", "");
            chat.ServerTs = GetLong(obj, "server_ts", 0L);
            string rawScope = GetString(obj, "scope", "room");
            chat.Scope = (rawScope == "battle_team" || rawScope == "battle_all" || rawScope == "room")
                ? rawScope
                : "room";
            chat.QuickId = GetInt(obj, "quick_id", 0);
            chat.HeroId = GetInt(obj, "hero_id", 0);
            return chat;
        }

        private static BpStateViewData ParseBpStateView(JsonData obj)
        {
            if (obj == null || !obj.IsObject) return null;
            BpStateViewData bp = new BpStateViewData();
            bp.Stage = GetString(obj, "stage", "BAN");
            bp.StepIndex = GetInt(obj, "step_index", 0);
            bp.TotalSteps = GetInt(obj, "total_steps", 0);
            bp.ActiveTeam = GetInt(obj, "active_team", 0);
            bp.BansPerTeam = GetInt(obj, "bans_per_team", 2);
            bp.TurnDeadlineMs = GetLong(obj, "turn_deadline_ms", 0L);
            bp.ServerTimeMs = GetLong(obj, "server_time_ms", 0L);

            ParseIntList(obj, "active_slots", bp.ActiveSlots);
            ParseIntList(obj, "blue_bans", bp.BlueBans);
            ParseIntList(obj, "red_bans", bp.RedBans);
            ParseIntList(obj, "locked_slots", bp.LockedSlots);

            if (HasKey(obj, "hover_by_slot"))
            {
                JsonData hObj = obj["hover_by_slot"];
                IDictionary hDict = (hObj != null && hObj.IsObject) ? (hObj as IDictionary) : null;
                if (hDict != null)
                {
                    foreach (DictionaryEntry de in hDict)
                    {
                        int slotKey;
                        if (de.Key != null && int.TryParse(de.Key.ToString(), out slotKey))
                        {
                            int hid = GetInt(hObj, de.Key.ToString(), 0);
                            if (hid > 0) bp.HoverBySlot[slotKey] = hid;
                        }
                    }
                }
            }

            if (HasKey(obj, "swap_offers"))
            {
                JsonData offers = obj["swap_offers"];
                if (offers != null && offers.IsArray)
                {
                    for (int i = 0; i < offers.Count; i++)
                    {
                        JsonData o = offers[i];
                        if (o == null || !o.IsObject) continue;
                        BpSwapOfferData d = new BpSwapOfferData();
                        d.FromSlot = GetInt(o, "from_slot", -1);
                        d.ToSlot = GetInt(o, "to_slot", -1);
                        d.ExpiresAtMs = GetLong(o, "expires_at_ms", 0L);
                        if (d.FromSlot >= 0 && d.ToSlot >= 0) bp.SwapOffers.Add(d);
                    }
                }
            }
            return bp;
        }

        private static void ParseIntList(JsonData obj, string key, List<int> dst)
        {
            if (obj == null || dst == null || !HasKey(obj, key)) return;
            JsonData arr = obj[key];
            if (arr == null || !arr.IsArray) return;
            for (int i = 0; i < arr.Count; i++)
            {
                try
                {
                    dst.Add(int.Parse(arr[i].ToString()));
                }
                catch
                {
                }
            }
        }

        private static int[] GetIntArrayFixed6(JsonData obj, string key)
        {
            int[] res = new int[6];
            if (obj == null || !HasKey(obj, key))
            {
                return res;
            }
            JsonData arr = obj[key];
            if (arr == null || !arr.IsArray)
            {
                return res;
            }
            int n = arr.Count < 6 ? arr.Count : 6;
            for (int i = 0; i < n; i++)
            {
                try
                {
                    res[i] = int.Parse(arr[i].ToString());
                }
                catch
                {
                    res[i] = 0;
                }
            }
            return res;
        }
    }
}
