import { Buffer } from 'node:buffer';

/**
 * Outer TCP Frame Format:
 *   [4 bytes uint32 BE: N][1 byte uint8: MsgType][N - 1 bytes: Payload]
 *   where N = 1 + Payload.byteLength, 1 <= N <= 1_048_576 (1 MB).
 */
export const MAX_PACKET_LENGTH = 1024 * 1024; // 1 MB hard cap (S2C replay chunks)
export const MAX_C2S_PACKET_LENGTH = 16 * 1024; // 16 KB hard cap for inbound client frames
export const MAX_SINGLE_CMD_BYTES = 65535; // uint16 max for opaque MOBAProtocol command
export const STONE_SLOT_COUNT = 6;

/**
 * Native Moba.comm_sync_struct constants (10 x int32 Little-Endian = 40 Bytes)
 */
export const COMM_SYNC_STRUCT_BYTES = 40;
export const CMD_EXT_SET_AUTO_AI = 21;
export const CMD_EXT_SET_SLOT_VOTE_ACTIVE = 25;

// SOCIAL_REQ open accepts optional dnd. Subsequent presence updates require a boolean.
export const SOCIAL_PRESENCE = 'presence';

export const MsgType = {
  // System & Heartbeat (0x01 - 0x0F, JSON payload)
  PING: 0x01,
  HELLO_REQ: 0x01, // First PING carries optional client metadata for legacy compatibility.
  PONG: 0x02,
  AUTH_ACTIVATE_REQ: 0x03,
  AUTH_ACTIVATE_RESP: 0x04,
  AUTH_LOGIN_REQ: 0x05,
  AUTH_LOGIN_RESP: 0x06,
  AUTH_VERIFY_REQ: 0x07,
  AUTH_VERIFY_RESP: 0x08,
  SOCIAL_REQ: 0x09,
  SOCIAL_EVENT: 0x0a,
  ERROR: 0x0f,

  // Room & Lobby Control (0x10 - 0x2F, JSON payload)
  CREATE_ROOM_REQ: 0x10,
  CREATE_ROOM_RESP: 0x11,
  JOIN_ROOM_REQ: 0x12,
  JOIN_ROOM_RESP: 0x13,
  LEAVE_ROOM_REQ: 0x14,
  LEAVE_ROOM_RESP: 0x15,
  SWITCH_TEAM_REQ: 0x16,
  KICK_PLAYER_REQ: 0x17,
  SELECT_HERO_REQ: 0x18,
  ROOM_CHAT_REQ: 0x19,
  ROOM_STATE: 0x1a,
  ROOM_CHAT_BROADCAST: 0x1b,
  BP_ACTION_REQ: 0x1c,
  ARAM_ACTION_REQ: 0x1d,

  // Match Lifecycle & Reconnect (0x20 - 0x2F, JSON payload)
  START_MATCH_REQ: 0x20,
  MATCH_INIT: 0x21,
  BATTLE_LOADED: 0x22,
  BATTLE_START: 0x23,
  RECONNECT_REQ: 0x24,
  RECONNECT_RESP: 0x25,
  END_MATCH_REQ: 0x26,
  MATCH_ENDED: 0x27,

  // In-Game Lockstep Phase (0x30 - 0x34 Raw Binary payload; 0x35 UTF-8 JSON diagnostic payload)
  FRAME_INPUT: 0x30,
  FRAME_BROADCAST: 0x31,
  REPLAY_REQ: 0x32,
  REPLAY_RESP: 0x33,
  FRAME_STATE_HASH: 0x34,
  FRAME_DESYNC_DIAG: 0x35,
} as const;

export type MsgTypeCode = (typeof MsgType)[keyof typeof MsgType];

export type MatchMode = '1v1' | '3v3' | '5v5';
export type RoomPhase = 'LOBBY' | 'BP_DRAFT' | 'LOADING' | 'IN_BATTLE';
export type TeamId = 1 | 2;
export type BpStage = 'BAN' | 'PICK' | 'ADJUST';

export interface BpSwapOfferView {
  from_slot: number;
  to_slot: number;
  expires_at_ms: number;
}

export interface BpStateView {
  stage: BpStage;
  step_index: number;
  total_steps: number;
  active_team: TeamId | 0;
  active_slots: number[];
  bans_per_team: number;
  blue_bans: number[];
  red_bans: number[];
  hover_by_slot: Record<string, number>;
  locked_slots: number[];
  turn_deadline_ms: number;
  server_time_ms: number;
  swap_offers: BpSwapOfferView[];
}

export interface BpActionReq {
  action:
    | 'toggle_draft'
    | 'start_bp'
    | 'hover'
    | 'lock'
    | 'swap_request'
    | 'swap_accept'
    | 'swap_cancel';
  enabled?: boolean;
  bans_per_team?: number;
  fill_ai?: boolean;
  hero_id?: number;
  skin_id?: number;
  target_slot?: number;
  from_slot?: number;
}

export interface ModeSpec {
  mode: MatchMode;
  teamSize: number;
  maxPlayers: number;
  defaultMapId: number;
  defaultMainlandPlayType: number;
}

/**
 * Verified from Assembly-CSharp.dll (PVPSystemCtrl::PVE1Fuc / PVE3Fuc / PVE5Fuc / PVPMobaFuc),
 * MobaResDBMeta.MainlandPlayType, MobaResDBMeta.MapDesc, and wemoba-lan/docs/protocol-spec.md:
 *   - 1v1: map_id = 1 ("PVP正式"), mainland_play_type = 5 (EN_MAINLAND_PLAY_TYPE_PVP_1V1_PVC)
 *   - 3v3: map_id = 1 ("PVP正式"), mainland_play_type = 7 (aligned with client HandleMatchInit)
 *   - 5v5: map_id = 1901 ("PVP正式" 5v5 MOBA map; 1902 = "MOBA大地图"), mainland_play_type = 11 (aligned with client HandleMatchInit)
 */
export const MODE_SPECS: Record<MatchMode, ModeSpec> = {
  '1v1': {
    mode: '1v1',
    teamSize: 1,
    maxPlayers: 2,
    defaultMapId: 1,
    defaultMainlandPlayType: 5,
  },
  '3v3': {
    mode: '3v3',
    teamSize: 3,
    maxPlayers: 6,
    defaultMapId: 1,
    defaultMainlandPlayType: 7,
  },
  '5v5': {
    mode: '5v5',
    teamSize: 5,
    maxPlayers: 10,
    defaultMapId: 1902,
    defaultMainlandPlayType: 11,
  },
};

export function isValidMatchMode(val: unknown): val is MatchMode {
  return val === '1v1' || val === '3v3' || val === '5v5';
}

export function normalizeStoneIds(
  raw: unknown,
  fallback?: readonly number[],
): number[] {
  const base =
    fallback && fallback.length === STONE_SLOT_COUNT
      ? Array.from(fallback)
      : [0, 0, 0, 0, 0, 0];
  if (!Array.isArray(raw)) {
    return base;
  }
  const out = [0, 0, 0, 0, 0, 0];
  for (let i = 0; i < STONE_SLOT_COUNT; i++) {
    const item: unknown = raw[i];
    if (
      typeof item === 'number' &&
      Number.isInteger(item) &&
      (item === 0 ||
        (item >= 2011 && item <= 2109 && item % 10 >= 1 && item % 10 <= 5))
    ) {
      out[i] = item;
    }
  }
  return out;
}

// ---------------- JSON Control Payload Interfaces ----------------

export interface HelloReq {
  hotfix_version?: string;
}

export interface PingPayload extends HelloReq {
  client_ts: number;
  seq?: number;
  last_rtt_ms?: number;
}

export interface PongPayload {
  client_ts: number;
  server_ts: number;
  seq?: number;
  recorded_rtt_ms?: number;
}

export interface ActiveRoomInfo {
  active_room_code: string;
  active_room_state: RoomPhase;
  active_match_id?: string;
  active_player_id: string;
}

export interface ErrorPayload extends Partial<ActiveRoomInfo> {
  code: string;
  message: string;
  req_msg_type?: number;
  match_id?: string;
  room_code?: string;
}

export interface PlayerPublicView {
  slot: number;
  player_num_id: number;
  team: TeamId;
  player_id: string;
  nickname: string;
  is_ai: boolean;
  ai_difficulty: number;
  hero_id: number;
  skin_id: number;
  summoner_skill_id: number;
  summoner_skill_2: number;
  stone_ids: number[];
  ready: boolean;
  loaded: boolean;
  connected: boolean;
  rtt_ms: number;
  disconnect_deadline_ms?: number | null;
}

export function isAramMap(mapId: number): boolean {
  return mapId === 1908 || mapId === 1915;
}

export interface AramActionReq {
  action: 'reroll' | 'pick_bench';
  hero_id?: number;
}

export interface AramBenchHero {
  hero_id: number;
  skin_id: number;
  dropped_by_slot: number;
}

export interface AramStateView {
  active: boolean;
  blue_bench: AramBenchHero[];
  red_bench: AramBenchHero[];
  rerolls_left_by_slot: Record<string, number>;
  rerolls_granted_by_slot: Record<string, number>;
}

export interface RoomSnapshot {
  ranked?: boolean;
  room_code: string;
  mode: MatchMode;
  state: RoomPhase;
  host_player_id: string;
  max_players: number;
  team_size: number;
  map_id: number;
  mainland_play_type: number;
  tick_ms: number;
  match_id: string | null;
  current_frame: number;
  clone_phase?: 1 | 2;
  clone_deadline_ms?: number;
  server_time_ms?: number;
  draft_mode?: boolean;
  bp?: BpStateView | null;
  aram?: AramStateView | null;
  players: PlayerPublicView[];
}

export interface GeometryHandshake {
  logic_engine_ver?: number;
  nav_geom_hash?: string;
  map_id?: number;
  // Code-only join/reconnect cannot know the room map before the first snapshot.
  nav_geom_hashes?: Record<string, string>;
}

export interface ClientIdentity {
  device_id?: string;
  apk_sig_sha256?: string;
}
export interface AuthLoginReq extends ClientIdentity { account: string; password: string }
export interface AuthActivateReq extends AuthLoginReq { claim_code?: string; nickname?: string }
export interface AuthVerifyReq extends ClientIdentity { token: string }
export interface AuthSuccess extends Partial<ActiveRoomInfo> {
  ok: true;
  account: string;
  token: string;
  expires_at_ms: number;
  nickname: string;
  avatar_id?: number;
  avatar_type?: number;
  frame_id?: number;
}
export interface AuthFailure { ok: false; code: string; message: string }
export type AuthResponse = AuthSuccess | AuthFailure;

export interface CreateRoomReq extends HelloReq, GeometryHandshake, ClientIdentity {
  ranked?: boolean;
  auth_token?: string;
  mode?: MatchMode;
  create_secret?: string;
  nickname?: string;
  player_id?: string;
  hero_id?: number;
  skin_id?: number;
  summoner_skill_id?: number;
  summoner_skill_2?: number;
  stone_ids?: number[];
  mainland_play_type?: number;
  client_build?: number;
  data_hash?: string;
  draft_mode?: boolean;
  capabilities?: string[];
}

// Only unicast room admission responses carry credentials. Virtual replays omit them.
interface VoiceCredentials {
  voice_token?: string;
  voice_udp_port?: number;
}

export interface CreateRoomResp extends VoiceCredentials {
  ok: true;
  room_code: string;
  player_id: string;
  slot: number;
  player_num_id: number;
  team: TeamId;
  room: RoomSnapshot;
}

export interface JoinRoomReq extends HelloReq, GeometryHandshake, ClientIdentity {
  invite_token?: string;
  auth_token?: string;
  room_code: string;
  nickname?: string;
  player_id?: string;
  hero_id?: number;
  skin_id?: number;
  summoner_skill_id?: number;
  summoner_skill_2?: number;
  stone_ids?: number[];
  client_build?: number;
  data_hash?: string;
  capabilities?: string[];
}

export interface JoinRoomResp extends VoiceCredentials {
  ok: true;
  room_code: string;
  player_id: string;
  slot: number;
  player_num_id: number;
  team: TeamId;
  reconnected: boolean;
  room: RoomSnapshot;
}

export interface LeaveRoomResp {
  ok: true;
  room_code: string;
}

export interface SwitchTeamReq {
  target_team?: TeamId;
  target_slot?: number;
}

export interface KickPlayerReq {
  target_slot?: number;
  target_player_id?: string;
}

export interface SelectHeroReq {
  clone_phase?: 1 | 2;
  fill_ai?: boolean;
  hero_id?: number;
  skin_id?: number;
  summoner_skill_id?: number;
  summoner_skill_2?: number;
  stone_ids?: number[];
  nickname?: string;
  ready?: boolean;
}

export type ChatScope = 'room' | 'battle_team' | 'battle_all';

export interface RoomChatReq {
  text?: string;
  scope?: ChatScope;
  quick_id?: number;
  hero_id?: number;
}

export interface RoomChatBroadcastPayload {
  room_code: string;
  sender_id: string;
  sender_name: string;
  slot: number;
  team: TeamId;
  text: string;
  server_ts: number;
  scope?: ChatScope;
  quick_id?: number;
  hero_id?: number;
}

export interface StartMatchReq {
  fill_ai?: boolean;
  map_id?: number;
  mainland_play_type?: number;
  random_seed?: number;
}

export interface MatchRosterEntry {
  slot: number;
  player_num_id: number;
  team: TeamId;
  player_id: string;
  nickname: string;
  is_ai: boolean;
  ai_difficulty: number;
  hero_id: number;
  skin_id: number;
  summoner_skill_id: number;
  summoner_skill_2: number;
  stone_ids: number[];
}

export type ReplayPassLabel = 'pass1' | 'pass2' | 'diag_probe';

export interface ReplayControlSpec {
  is_replay: boolean;
  pass_label?: ReplayPassLabel;
  target_fps?: number;
  speed_mult?: number;
  camera_patrol_frames?: number;
  stop_frame?: number;
}

export interface MatchInitPayload {
  ranked?: boolean;
  room_code: string;
  match_id: string;
  mode: MatchMode;
  map_id: number;
  mainland_play_type: number;
  random_seed: number;
  tick_ms: number;
  load_timeout_ms: number;
  roster: MatchRosterEntry[];
  replay_ctrl?: ReplayControlSpec;
}

export interface BattleLoadedReq {
  match_id?: string;
  progress?: number;
}

export interface BattleStartPayload {
  room_code: string;
  match_id: string;
  tick_ms: number;
  start_server_ts: number;
  forced_by_timeout: boolean;
}

export interface ReconnectReq extends HelloReq, GeometryHandshake, ClientIdentity {
  capabilities?: string[];
  auth_token?: string;
  room_code: string;
  player_id: string;
  last_synced_frame?: number;
  client_build?: number;
  data_hash?: string;
}

export interface ReconnectResp extends VoiceCredentials {
  ok: true;
  room_code: string;
  player_id: string;
  slot: number;
  player_num_id: number;
  team: TeamId;
  state: RoomPhase;
  current_frame: number;
  match_init: MatchInitPayload | null;
  room: RoomSnapshot;
}

export interface ScoreDetails {
  arms?: number[];
  money?: number;
  level?: number;
  damage?: number;
  taken?: number;
  hero_damage?: number;
  hero_taken?: number;
}

export interface EndMatchReq {
  scoreboard?: Array<ScoreDetails & {slot:number; kills:number; deaths:number; assists:number; mvp:boolean; is_ai?:boolean}>;
  match_id?: string;
  winning_team?: number;
  reason?: string;
}

export interface SettlementSummary {
  delta: number;
  points: number;
  games: number;
  wins: number;
  rated: boolean;
}

export interface MatchEndedPayload {
  room_code: string;
  match_id: string;
  winning_team: number;
  reason: string;
  final_frame: number;
  room: RoomSnapshot;
  auto_rejoin_room_code?: string;
  settlement?: Record<string, SettlementSummary>;
}

// ---------------- Binary Framing & Codecs ----------------

export class ProtocolError extends Error {
  readonly code: string;

  constructor(code: string, message: string) {
    super(message);
    this.name = 'ProtocolError';
    this.code = code;
  }
}

export interface DecodedPacket {
  msgType: number;
  payload: Buffer;
}

export function encodePacket(
  msgType: number,
  payload: Buffer = Buffer.alloc(0),
  maxLength: number = MAX_PACKET_LENGTH,
): Buffer {
  const n = 1 + payload.length;
  if (n < 1 || n > maxLength) {
    throw new ProtocolError(
      'FRAME_TOO_LARGE',
      `Packet body length ${n} exceeds max limit ${maxLength}`,
    );
  }
  const out = Buffer.allocUnsafe(4 + n);
  out.writeUInt32BE(n, 0);
  out.writeUInt8(msgType & 0xff, 4);
  if (payload.length > 0) {
    payload.copy(out, 5);
  }
  return out;
}

export function encodeJsonPacket(
  msgType: number,
  data: unknown,
  maxLength: number = MAX_PACKET_LENGTH,
): Buffer {
  const jsonBytes = Buffer.from(JSON.stringify(data), 'utf8');
  return encodePacket(msgType, jsonBytes, maxLength);
}

export function parseJsonPayload<T>(payload: Buffer): T {
  if (payload.length === 0) {
    return {} as T;
  }
  try {
    const parsed: unknown = JSON.parse(payload.toString('utf8'));
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
      throw new ProtocolError('BAD_JSON', 'JSON payload must be an object');
    }
    return parsed as T;
  } catch (err) {
    if (err instanceof ProtocolError) {
      throw err;
    }
    // Parser diagnostics can contain fragments of credentials.
    throw new ProtocolError('BAD_JSON', 'Malformed JSON payload');
  }
}

/**
 * Streaming TCP length-prefixed frame decoder.
 * Validates the 4-byte uint32 BE length header immediately before buffering large payloads.
 */
export class FrameDecoder {
  private readonly maxFrameLength: number;
  private chunks: Buffer[] = [];
  private bufferedBytes = 0;

  constructor(maxFrameLength: number = MAX_PACKET_LENGTH) {
    this.maxFrameLength = maxFrameLength;
  }

  push(chunk: Buffer): DecodedPacket[] {
    if (chunk.length === 0) {
      return [];
    }
    this.chunks.push(chunk);
    this.bufferedBytes += chunk.length;

    const packets: DecodedPacket[] = [];

    while (this.bufferedBytes >= 4) {
      const headerLen = this.peekUInt32BE();
      if (headerLen < 1) {
        this.reset();
        throw new ProtocolError(
          'INVALID_FRAME_LENGTH',
          `Invalid frame length N=${headerLen} (must be >= 1)`,
        );
      }
      if (headerLen > this.maxFrameLength) {
        this.reset();
        throw new ProtocolError(
          'FRAME_TOO_LARGE',
          `Frame length N=${headerLen} exceeds limit ${this.maxFrameLength}`,
        );
      }

      const totalPacketBytes = 4 + headerLen;
      if (this.bufferedBytes < totalPacketBytes) {
        break;
      }

      const frameBuf = this.consumeBytes(totalPacketBytes);
      const msgType = frameBuf.readUInt8(4);
      const payload = frameBuf.subarray(5, totalPacketBytes);
      packets.push({ msgType, payload });
    }

    return packets;
  }

  reset(): void {
    this.chunks = [];
    this.bufferedBytes = 0;
  }

  private peekUInt32BE(): number {
    const first = this.chunks[0]!;
    if (first.length >= 4) {
      return first.readUInt32BE(0);
    }
    const header = Buffer.allocUnsafe(4);
    let copied = 0;
    for (const c of this.chunks) {
      const need = 4 - copied;
      const take = Math.min(need, c.length);
      c.copy(header, copied, 0, take);
      copied += take;
      if (copied === 4) {
        break;
      }
    }
    return header.readUInt32BE(0);
  }

  private consumeBytes(count: number): Buffer {
    const first = this.chunks[0]!;
    if (first.length === count) {
      this.chunks.shift();
      this.bufferedBytes -= count;
      return first;
    }
    if (first.length > count) {
      const slice = Buffer.from(first.subarray(0, count));
      const remainder = first.subarray(count);
      // Avoid pinning a large underlying 64KB+ TCP read slab for a tiny trailing header fragment
      this.chunks[0] =
        remainder.length <= 4096 && first.buffer.byteLength > 65536
          ? Buffer.from(remainder)
          : remainder;
      this.bufferedBytes -= count;
      return slice;
    }

    const out = Buffer.allocUnsafe(count);
    let offset = 0;
    while (offset < count) {
      const head = this.chunks[0]!;
      const remain = count - offset;
      if (head.length <= remain) {
        head.copy(out, offset);
        offset += head.length;
        this.chunks.shift();
      } else {
        head.copy(out, offset, 0, remain);
        this.chunks[0] = head.subarray(remain);
        offset += remain;
      }
    }
    this.bufferedBytes -= count;
    return out;
  }
}

// ---------------- Native 40-Byte Moba.comm_sync_struct Helper ----------------

export interface CommSyncStruct {
  cmdId: number;
  playerId: number;
  frameCnt: number;
  t1: number;
  t2: number;
  t3: number;
  t4: number;
  t5: number;
  t6: number;
  t7: number;
}

/**
 * Encodes a 40-byte Little-Endian Moba.comm_sync_struct (10 x int32 LE)
 * for CMD_EXT_SET_AUTO_AI (cmd_id = 21):
 *   player_id = slot + 1 (1..10)
 *   frame_cnt = authoritative server frame_no
 *   t1 = 1 (enable AI takeover on disconnect) or 0 (restore player manual control on reconnect)
 *   t2..t7 = 0
 */
export function encodeCommSyncAutoAiCmd(
  playerNumId: number,
  frameCnt: number,
  enableAutoAi: boolean,
): Buffer {
  const buf = Buffer.alloc(COMM_SYNC_STRUCT_BYTES); // zero-filled (t2..t7 = 0)
  buf.writeInt32LE(CMD_EXT_SET_AUTO_AI, 0);
  buf.writeInt32LE(playerNumId | 0, 4);
  buf.writeInt32LE(frameCnt | 0, 8);
  buf.writeInt32LE(enableAutoAi ? 1 : 0, 12);
  return buf;
}

/**
 * Encodes a 40-byte Little-Endian Moba.comm_sync_struct (10 x int32 LE)
 * for CMD_EXT_SET_SLOT_VOTE_ACTIVE (cmd_id = 25):
 *   player_id = slot + 1 (1..10)
 *   frame_cnt = authoritative server frame_no
 *   t1 = 1 (VoteExcluded=true) or 0 (VoteExcluded=false)
 *   t2..t7 = 0
 */
export function encodeCommSyncSlotVoteActiveCmd(
  playerNumId: number,
  frameCnt: number,
  voteExcluded: boolean,
): Buffer {
  const buf = Buffer.alloc(COMM_SYNC_STRUCT_BYTES); // zero-filled (t2..t7 = 0)
  buf.writeInt32LE(CMD_EXT_SET_SLOT_VOTE_ACTIVE, 0);
  buf.writeInt32LE(playerNumId | 0, 4);
  buf.writeInt32LE(frameCnt | 0, 8);
  buf.writeInt32LE(voteExcluded ? 1 : 0, 12);
  return buf;
}

export function decodeCommSyncStruct(buf: Buffer, offset = 0): CommSyncStruct {
  if (buf.length - offset < COMM_SYNC_STRUCT_BYTES) {
    throw new ProtocolError(
      'BAD_COMM_SYNC_STRUCT',
      `comm_sync_struct requires 40 bytes, got ${buf.length - offset}`,
    );
  }
  return {
    cmdId: buf.readInt32LE(offset),
    playerId: buf.readInt32LE(offset + 4),
    frameCnt: buf.readInt32LE(offset + 8),
    t1: buf.readInt32LE(offset + 12),
    t2: buf.readInt32LE(offset + 16),
    t3: buf.readInt32LE(offset + 20),
    t4: buf.readInt32LE(offset + 24),
    t5: buf.readInt32LE(offset + 28),
    t6: buf.readInt32LE(offset + 32),
    t7: buf.readInt32LE(offset + 36),
  };
}

// ---------------- Lockstep Binary Payload Codecs (0x30 - 0x33) ----------------

export interface SlotCommand {
  slot: number;
  rawCmd: Buffer;
}

export interface DecodedFrameInput {
  clientFrameHint: number;
  rawCmd: Buffer;
}

/**
 * 0x30 MSG_FRAME_INPUT Payload:
 *   [4B uint32 BE: client_frame_hint][M bytes: opaque raw_cmd_bytes]
 */
export function encodeFrameInputPayload(
  clientFrameHint: number,
  rawCmd: Buffer | Uint8Array,
): Buffer {
  if (rawCmd.byteLength > MAX_SINGLE_CMD_BYTES) {
    throw new ProtocolError(
      'CMD_TOO_LARGE',
      `Single command length ${rawCmd.byteLength} exceeds ${MAX_SINGLE_CMD_BYTES}`,
    );
  }
  const out = Buffer.allocUnsafe(4 + rawCmd.byteLength);
  out.writeUInt32BE(clientFrameHint >>> 0, 0);
  Buffer.from(rawCmd.buffer, rawCmd.byteOffset, rawCmd.byteLength).copy(out, 4);
  return out;
}

export function decodeFrameInputPayload(payload: Buffer): DecodedFrameInput {
  const expectedBytes = 4 + COMM_SYNC_STRUCT_BYTES;
  if (payload.length !== expectedBytes) {
    throw new ProtocolError(
      'BAD_FRAME_INPUT',
      `MSG_FRAME_INPUT invalid payload length (${payload.length} !== ${expectedBytes})`,
    );
  }
  const clientFrameHint = payload.readUInt32BE(0);
  const rawCmd = Buffer.from(payload.subarray(4));
  return { clientFrameHint, rawCmd };
}

/**
 * 0x31 MSG_FRAME_BROADCAST Payload:
 *   [4B uint32 BE: frame_no]
 *   [2B uint16 BE: cmd_count]
 *   Repeated cmd_count times:
 *     [1B uint8: player_slot]
 *     [2B uint16 BE: cmd_len]
 *     [cmd_len bytes: raw_cmd_bytes]
 */
export function encodeFrameBroadcastPayload(
  frameNo: number,
  commands: ReadonlyArray<SlotCommand>,
): Buffer {
  if (commands.length > 0xffff) {
    throw new ProtocolError('TOO_MANY_CMDS', 'Too many commands in a single frame');
  }
  let totalBytes = 6;
  for (const c of commands) {
    if (c.rawCmd.length > MAX_SINGLE_CMD_BYTES) {
      throw new ProtocolError('CMD_TOO_LARGE', 'Command exceeds 65535 bytes');
    }
    totalBytes += 3 + c.rawCmd.length;
  }

  const out = Buffer.allocUnsafe(totalBytes);
  out.writeUInt32BE(frameNo >>> 0, 0);
  out.writeUInt16BE(commands.length, 4);

  let offset = 6;
  for (const c of commands) {
    out.writeUInt8(c.slot & 0xff, offset);
    out.writeUInt16BE(c.rawCmd.length, offset + 1);
    offset += 3;
    if (c.rawCmd.length > 0) {
      c.rawCmd.copy(out, offset);
      offset += c.rawCmd.length;
    }
  }
  return out;
}

export interface DecodedFrameBroadcast {
  frameNo: number;
  commands: SlotCommand[];
  bytesRead: number;
}

export function decodeFrameBroadcastPayload(
  buf: Buffer,
  startOffset = 0,
): DecodedFrameBroadcast {
  if (buf.length - startOffset < 6) {
    throw new ProtocolError(
      'BAD_FRAME_BROADCAST',
      'FrameBroadcast header truncated (< 6 bytes)',
    );
  }
  const frameNo = buf.readUInt32BE(startOffset);
  const cmdCount = buf.readUInt16BE(startOffset + 4);
  let cursor = startOffset + 6;
  const commands: SlotCommand[] = [];

  for (let i = 0; i < cmdCount; i++) {
    if (buf.length - cursor < 3) {
      throw new ProtocolError(
        'BAD_FRAME_BROADCAST',
        `FrameBroadcast entry ${i} header truncated`,
      );
    }
    const slot = buf.readUInt8(cursor);
    const cmdLen = buf.readUInt16BE(cursor + 1);
    cursor += 3;
    if (buf.length - cursor < cmdLen) {
      throw new ProtocolError(
        'BAD_FRAME_BROADCAST',
        `FrameBroadcast entry ${i} cmd bytes truncated`,
      );
    }
    const rawCmd = Buffer.from(buf.subarray(cursor, cursor + cmdLen));
    cursor += cmdLen;
    commands.push({ slot, rawCmd });
  }

  return {
    frameNo,
    commands,
    bytesRead: cursor - startOffset,
  };
}

/**
 * 0x32 MSG_REPLAY_REQ Payload (8 bytes):
 *   [4B uint32 BE: from_frame]
 *   [4B uint32 BE: to_frame] (0 = latest server frame)
 */
export function encodeReplayReqPayload(
  fromFrame: number,
  toFrame = 0,
): Buffer {
  const out = Buffer.allocUnsafe(8);
  out.writeUInt32BE(fromFrame >>> 0, 0);
  out.writeUInt32BE(toFrame >>> 0, 4);
  return out;
}

export function decodeReplayReqPayload(payload: Buffer): {
  fromFrame: number;
  toFrame: number;
} {
  if (payload.length !== 8) {
    throw new ProtocolError(
      'BAD_REPLAY_REQ',
      `MSG_REPLAY_REQ requires 8 bytes, got ${payload.length}`,
    );
  }
  return {
    fromFrame: payload.readUInt32BE(0),
    toFrame: payload.readUInt32BE(4),
  };
}

/**
 * 0x33 MSG_REPLAY_RESP Payload:
 *   [4B uint32 BE: from_frame]
 *   [4B uint32 BE: latest_server_frame]
 *   [2B uint16 BE: frame_count]
 *   [1B uint8: has_more (0 or 1)]
 *   [Concatenated FrameBroadcast payloads (frame_count records)]
 */
export function encodeReplayRespPayload(
  fromFrame: number,
  latestServerFrame: number,
  maxChunkBytes: number,
  framePayloads: ReadonlyArray<Buffer>,
  maxFrames = 0xffff,
  startIdx = 0,
  endIdxExclusive = framePayloads.length,
): { payload: Buffer; packedCount: number; hasMore: boolean } {
  const headerSize = 11;
  const safeStart = Math.max(0, startIdx);
  const safeEnd = Math.min(
    framePayloads.length,
    Math.max(safeStart, endIdxExclusive),
  );
  const availableCount = safeEnd - safeStart;
  const frameLimit = Math.min(0xffff, Math.max(1, Math.trunc(maxFrames)));
  let bodyBytes = 0;
  let packedCount = 0;

  for (let idx = safeStart; idx < safeEnd; idx++) {
    const fp = framePayloads[idx]!;
    if (packedCount >= frameLimit) {
      break;
    }
    if (packedCount > 0 && headerSize + bodyBytes + fp.length > maxChunkBytes) {
      break;
    }
    bodyBytes += fp.length;
    packedCount += 1;
  }

  const hasMore = packedCount < availableCount;
  const effectiveFrom = packedCount > 0 ? fromFrame >>> 0 : 0;
  const out = Buffer.allocUnsafe(headerSize + bodyBytes);
  out.writeUInt32BE(effectiveFrom, 0);
  out.writeUInt32BE(latestServerFrame >>> 0, 4);
  out.writeUInt16BE(packedCount, 8);
  out.writeUInt8(hasMore ? 1 : 0, 10);

  let offset = headerSize;
  for (let i = 0; i < packedCount; i++) {
    const fp = framePayloads[safeStart + i]!;
    fp.copy(out, offset);
    offset += fp.length;
  }

  return { payload: out, packedCount, hasMore };
}

export interface DecodedReplayFrame {
  frameNo: number;
  commands: SlotCommand[];
  rawBroadcastPayload: Buffer;
}

export interface DecodedReplayResp {
  fromFrame: number;
  latestServerFrame: number;
  frameCount: number;
  hasMore: boolean;
  frames: DecodedReplayFrame[];
}

export function decodeReplayRespPayload(buf: Buffer): DecodedReplayResp {
  if (buf.length < 11) {
    throw new ProtocolError(
      'BAD_REPLAY_RESP',
      `MSG_REPLAY_RESP header too short (${buf.length} < 11)`,
    );
  }
  const fromFrame = buf.readUInt32BE(0);
  const latestServerFrame = buf.readUInt32BE(4);
  const frameCount = buf.readUInt16BE(8);
  const hasMore = buf.readUInt8(10) !== 0;

  const frames: DecodedReplayFrame[] = [];
  let cursor = 11;
  for (let i = 0; i < frameCount; i++) {
    const decoded = decodeFrameBroadcastPayload(buf, cursor);
    const rawBroadcastPayload = Buffer.from(
      buf.subarray(cursor, cursor + decoded.bytesRead),
    );
    cursor += decoded.bytesRead;
    frames.push({
      frameNo: decoded.frameNo,
      commands: decoded.commands,
      rawBroadcastPayload,
    });
  }

  return {
    fromFrame,
    latestServerFrame,
    frameCount,
    hasMore,
    frames,
  };
}

export interface DecodedFrameStateHash {
  frameNo: number;
  totalHex: string;
  posHex: string;
  hpHex: string;
  goldHex: string;
  rngHex: string;
}

function readUInt64LEHex(buf: Buffer, offset: number): string {
  const lo = buf.readUInt32LE(offset);
  const hi = buf.readUInt32LE(offset + 4);
  return hi.toString(16).padStart(8, '0') + lo.toString(16).padStart(8, '0');
}

export function decodeFrameStateHashPayload(buf: Buffer): DecodedFrameStateHash {
  if (buf.length !== 44) {
    throw new ProtocolError(
      'BAD_FRAME_STATE_HASH',
      `MSG_FRAME_STATE_HASH invalid length (${buf.length} !== 44)`,
    );
  }
  return {
    frameNo: buf.readUInt32LE(0),
    totalHex: readUInt64LEHex(buf, 4),
    posHex: readUInt64LEHex(buf, 12),
    hpHex: readUInt64LEHex(buf, 20),
    goldHex: readUInt64LEHex(buf, 28),
    rngHex: readUInt64LEHex(buf, 36),
  };
}

export interface FrameDesyncDiagReqPayload {
  frame: number;
}

export interface FrameDesyncDiagHeroEntry {
  id?: unknown;
  x?: unknown;
  z?: unknown;
  hp?: unknown;
  st?: unknown;
  aim?: unknown;
  d?: unknown;
  m?: unknown;
  cm?: unknown;
  lv?: unknown;
  b?: unknown;
  cd?: unknown;
  op?: unknown;
  ma?: unknown;
}

export interface FrameDesyncDiagReportPayload {
  frame?: unknown;
  actualFrame?: unknown;
  rngCnt?: unknown;
  heroes?: unknown;
  sc?: unknown;
  ev?: unknown;
}
