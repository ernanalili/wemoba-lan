import { SocialHub } from './social_hub.ts';
import { VoiceRelay } from './voice_relay.ts';
import { filterSensitiveText, isPlaceholderNickname } from './word_filter.ts';
import { AccountStore, normalizeAccount, type AuthAction } from './account_store.ts';
import type { AuthResponse } from './protocol.ts';
import { Buffer } from 'node:buffer';
import crypto from 'node:crypto';
import type net from 'node:net';
import { performance } from 'node:perf_hooks';
import type { Duplex } from 'node:stream';
import {
  createHotfixVersionReader,
  validHotfixVersion,
  resolveActiveCreateRoomSecret,
  type ServerConfig,
} from './config.ts';
import {
  REAL_BOT_HERO_BY_ID,
  REAL_BOT_HERO_ROSTER,
  type VerifiedBotHeroEntry,
} from './hero_roster.ts';
import {
  appendMatchSummary,
  formatOpcode,
  type LogFields,
  logger,
  sanitizeLogString,
} from './logger.ts';
import { OpsMetrics, rttStats } from './ops_metrics.ts';
import {
  type ActiveRoomInfo,
  type AramActionReq,
  type AramBenchHero,
  type AramStateView,
  isAramMap,
  type BattleLoadedReq,
  type BattleStartPayload,
  type BpActionReq,
  type BpStage,
  type BpStateView,
  type BpSwapOfferView,
  CMD_EXT_SET_SLOT_VOTE_ACTIVE,
  type ChatScope,
  type CreateRoomReq,
  type GeometryHandshake,
  type CreateRoomResp,
  decodeFrameInputPayload,
  decodeFrameStateHashPayload,
  decodeReplayReqPayload,
  encodeCommSyncAutoAiCmd,
  encodeCommSyncSlotVoteActiveCmd,
  encodeFrameBroadcastPayload,
  encodeJsonPacket,
  encodePacket,
  encodeReplayRespPayload,
  type EndMatchReq,
  isValidMatchMode,
  type JoinRoomReq,
  type JoinRoomResp,
  type KickPlayerReq,
  type LeaveRoomResp,
  MODE_SPECS,
  type MatchEndedPayload,
  type MatchInitPayload,
  type MatchMode,
  type MatchRosterEntry,
  MsgType,
  normalizeStoneIds,
  type PingPayload,
  type PlayerPublicView,
  type PongPayload,
  ProtocolError,
  type ReconnectReq,
  type ReconnectResp,
  type RoomChatBroadcastPayload,
  type RoomChatReq,
  type RoomPhase,
  type RoomSnapshot,
  type SelectHeroReq,
  type SlotCommand,
  type StartMatchReq,
  type SwitchTeamReq,
  type TeamId,
  parseJsonPayload,
} from './protocol.ts';
import {
  logFrameDesyncDiagPayload,
  MAX_DESYNC_DIAG_PAYLOAD_BYTES,
  ReplayRunner,
} from './replay_runner.ts';
import {
  ReplayStore,
  type WmrRecordedHashEntry,
} from './replay_store.ts';

function mulberry32(seed: number): () => number {
  let a = seed >>> 0;
  return (): number => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

/**
 * Bit-exact unsigned 32-bit port of client WemobaLanDetRandom.Mix32(uint x).
 */
function mix32(raw: number): number {
  let x = raw >>> 0;
  x = (x ^ (x >>> 16)) >>> 0;
  x = Math.imul(x, 0x7feb352d) >>> 0;
  x = (x ^ (x >>> 15)) >>> 0;
  x = Math.imul(x, 0x846ca68b) >>> 0;
  x = (x ^ (x >>> 16)) >>> 0;
  return x;
}

function sanitizeBoundedSingleLine(
  raw: unknown,
  maxChars: number,
  maxUtf8Bytes: number,
  fallback: string,
): string {
  if (typeof raw !== 'string') {
    return fallback;
  }
  const cleaned = raw
    .replace(/[\u0000-\u001f\u007f]+/g, ' ')
    .replace(
      /[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g,
      '',
    )
    .trim();
  if (cleaned.length === 0) {
    return fallback;
  }
  let out = '';
  let chars = 0;
  let bytes = 0;
  for (const ch of cleaned) {
    const chBytes = Buffer.byteLength(ch, 'utf8');
    if (chars + 1 > maxChars || bytes + chBytes > maxUtf8Bytes) {
      break;
    }
    out += ch;
    chars += 1;
    bytes += chBytes;
  }
  const trimmed = out.trim();
  return trimmed.length > 0 ? trimmed : fallback;
}

function sanitizeNickname(raw: unknown, fallback: string): string {
  const cleaned = sanitizeBoundedSingleLine(raw, 32, 96, fallback);
  if (isPlaceholderNickname(cleaned)) return fallback;
  return filterSensitiveText(cleaned);
}

const MAX_CHAT_CHARS = 120;
const MAX_CHAT_UTF8_BYTES = 360;
const CHAT_RATE_WINDOW_MS = 5000;
const CHAT_RATE_LIMIT = 5;

const CLONE_VOTE_MS = 60_000;
const CLONE_ADJUST_MS = 15_000;
const HERO_SELECT_TTL_MS = 10 * 60 * 1000;
const LOBBY_IDLE_TTL_MS = 30 * 60 * 1000; // 30 minutes max idle for zombie LOBBY rooms
const DETACHED_IDLE_TTL_MS = 10 * 60 * 1000; // 10 minutes max idle for detached keep-alive sessions
const FRAME_INPUT_LOG_THROTTLE_MS = 5000;
const HASH_HISTORY_FRAMES = 600;
const HASH_LOOKAHEAD_FRAMES = 15;
const HERO_BROWSE_LOG_THROTTLE_MS = 1000;
const DATA_HASH_RE = /^[0-9a-f]{0,64}$/i;

function parseValidDataHash(raw: unknown): string | null {
  if (raw === undefined || raw === null) {
    return '';
  }
  if (typeof raw !== 'string') {
    return null;
  }
  const trimmed = raw.trim();
  if (!DATA_HASH_RE.test(trimmed)) {
    return null;
  }
  return trimmed;
}

function sanitizeValidHeroId(raw: unknown, fallback: number): number {
  const cleanFallback =
    fallback === 0 || REAL_BOT_HERO_BY_ID.has(fallback) ? fallback : 0;
  const candidate = sanitizeNonNegInt(raw, cleanFallback);
  if (candidate === 0 || REAL_BOT_HERO_BY_ID.has(candidate)) {
    return candidate;
  }
  return cleanFallback;
}

function pickAiSummonerSkill(rng: () => number): number {
  const idx0 = Math.floor(rng() * 9);
  const idx1 = (idx0 + 1 + Math.floor(rng() * 8)) % 9;
  return 100 + idx0 * 10 + idx1;
}

function sanitizeChatText(raw: unknown): string {
  if (typeof raw !== 'string') {
    return '';
  }
  // Replace newlines, tabs, ASCII control characters, and lone UTF-16 surrogates cleanly
  const cleaned = raw
    .replace(/[\u0000-\u001f\u007f]+/g, ' ')
    .replace(
      /[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g,
      '',
    )
    .trim();
  if (cleaned.length === 0) {
    return '';
  }
  let out = '';
  let chars = 0;
  let bytes = 0;
  for (const ch of cleaned) {
    const chBytes = Buffer.byteLength(ch, 'utf8');
    if (chars + 1 > MAX_CHAT_CHARS || bytes + chBytes > MAX_CHAT_UTF8_BYTES) {
      break;
    }
    out += ch;
    chars += 1;
    bytes += chBytes;
  }
  return out.trim();
}

function sanitizeNonNegInt(
  raw: unknown,
  fallback: number,
  max = 0x7fffffff,
): number {
  if (
    typeof raw !== 'number' ||
    !Number.isInteger(raw) ||
    raw < 0 ||
    raw > max
  ) {
    return fallback;
  }
  return raw;
}

function sanitizePositiveInt(
  raw: unknown,
  fallback: number,
  max = 0x7fffffff,
): number {
  if (
    typeof raw !== 'number' ||
    !Number.isInteger(raw) ||
    raw <= 0 ||
    raw > max
  ) {
    return fallback;
  }
  return raw;
}

const BLACKLISTED_SKIN_IDS = new Set<number>([
  65500, 1101, 10283, 10521,
]);

const VALID_MAP_IDS_BY_MODE: Record<MatchMode, ReadonlySet<number>> = {
  '1v1': new Set<number>([1]),
  '3v3': new Set<number>([1]),
  '5v5': new Set<number>([1901, 1902, 1908, 1913, 1914, 1915]),
};

function defaultSkinIdForHero(heroId: number): number {
  if (heroId <= 0) {
    return 0;
  }
  // Verified across all 101 HeroDesc records: Hero #101 (睡眠之神) uses default skin 1036 (1101 is blacklisted);
  // all other 100 heroes use 1000 + heroId.
  const defId = heroId === 101 ? 1036 : 1000 + heroId;
  return BLACKLISTED_SKIN_IDS.has(defId) ? 0 : defId;
}

function sanitizeSkinId(raw: unknown, fallback: number): number {
  const cleanFallback = BLACKLISTED_SKIN_IDS.has(fallback) ? 0 : fallback;
  const candidate = sanitizeNonNegInt(raw, cleanFallback);
  return BLACKLISTED_SKIN_IDS.has(candidate) ? 0 : candidate;
}

function sanitizeMapIdForMode(
  mode: MatchMode,
  raw: unknown,
  fallback: number,
): number {
  const validSet = VALID_MAP_IDS_BY_MODE[mode];
  const safeFallback = validSet.has(fallback)
    ? fallback
    : MODE_SPECS[mode].defaultMapId;
  const candidate = sanitizePositiveInt(raw, safeFallback);
  if (mode === '3v3' && candidate === 3) {
    return 1;
  }
  return validSet.has(candidate) ? candidate : safeFallback;
}

const MAX_SESSION_SEND_BUFFER_BYTES = 2 * 1024 * 1024; // 2 MB outbound backpressure circuit breaker
const MAX_REPLAY_WRITABLE_BUFFER_BYTES = 512 * 1024; // 512 KB outbound replay throttle

export type TransportStream = net.Socket | Duplex;

export function normalizeClientIp(rawAddr: string | undefined): string {
  const trimmed = (rawAddr ?? '').trim();
  if (!trimmed) {
    return 'local';
  }
  if (trimmed.toLowerCase().startsWith('::ffff:')) {
    const v4 = trimmed.slice(7);
    if (v4.length > 0) {
      return v4;
    }
  }
  return trimmed;
}

function verifyCreateSecret(
  expectedSecret: string,
  providedRaw: unknown,
): boolean {
  if (typeof providedRaw !== 'string') {
    return false;
  }
  const expected = expectedSecret.trim().normalize('NFC');
  const provided = providedRaw.trim().normalize('NFC');
  const expectedDigest = crypto
    .createHash('sha256')
    .update(expected, 'utf8')
    .digest();
  const providedDigest = crypto
    .createHash('sha256')
    .update(provided, 'utf8')
    .digest();
  return crypto.timingSafeEqual(expectedDigest, providedDigest);
}

const MAX_TRACKED_AUTH_FAIL_IPS = 4096;
const END_MATCH_IDEMPOTENT_WINDOW_MS = 15000;

export class ClientSession {
  readonly sessionId: string;
  readonly socket: TransportStream;
  readonly clientIp: string;
  readonly remoteAddr: string;
  readonly connectedAtMs: number;
  private readonly maxPacketBytes: number;

  lastSeenMs: number;
  detachedAtMs: number | null = null;
  rttMs = 0;
  hasRtt = false;
  clientBuild: number | null = null;
  opsMetrics?: OpsMetrics;
  hotfixVersion = '';
  roomCode: string | null = null;
  playerId: string | null = null;
  socialAccount: string | null = null;
  socialDnd = false;
  authenticatedAccount: string | null = null;
  authenticatedToken: string | null = null;
  chatTimestampsMs: number[] = [];
  closeReason: string | null = null;
  closed = false;

  // Log-throttling state so malformed bursts or 3D hero browsing never flood disk
  frameRateLimitDrops = 0;
  lastFrameRateLimitLogMs = 0;
  lastHeroSelectLogMs = 0;

  constructor(
    sessionId: string,
    socket: TransportStream,
    maxPacketBytes: number,
    clientIpOverride?: string,
  ) {
    this.sessionId = sessionId;
    this.socket = socket;
    const maybeNet = socket as Partial<net.Socket>;
    this.clientIp = normalizeClientIp(
      clientIpOverride ?? maybeNet.remoteAddress,
    );
    this.remoteAddr = `${this.clientIp}:${maybeNet.remotePort ?? 0}`;
    this.maxPacketBytes = maxPacketBytes;
    const now = Date.now();
    this.connectedAtMs = now;
    this.lastSeenMs = now;
  }

  touch(): void {
    this.lastSeenMs = Date.now();
  }

  getWritableBufferedBytes(): number {
    const len = (this.socket as net.Socket).writableLength;
    return typeof len === 'number' && Number.isFinite(len) && len > 0 ? len : 0;
  }

  sendRaw(packet: Buffer): void {
    if (this.closed || this.socket.destroyed || !this.socket.writable) {
      return;
    }
    const writableLength = this.getWritableBufferedBytes();
    if (writableLength + packet.length > MAX_SESSION_SEND_BUFFER_BYTES) {
      logger.warn('CONN', 'tcp_backpressure_overflow', {
        sessionId: this.sessionId,
        remoteAddr: this.remoteAddr,
        roomCode: this.roomCode,
        playerId: this.playerId,
        writableLength,
        packetBytes: packet.length,
        limitBytes: MAX_SESSION_SEND_BUFFER_BYTES,
      });
      this.close('backpressure_overflow');
      return;
    }
    try {
      this.socket.write(packet);
    } catch {
      this.close('write_error');
    }
  }

  sendJson(msgType: number, data: unknown): void {
    if (this.closed || this.socket.destroyed || !this.socket.writable) {
      return;
    }
    let pkt: Buffer;
    try {
      pkt = encodeJsonPacket(msgType, data, this.maxPacketBytes);
    } catch {
      this.close('write_error');
      return;
    }
    this.sendRaw(pkt);
  }

  sendError(
    code: string,
    message: string,
    reqMsgType?: number,
    extraPayload?: Record<string, unknown>,
  ): void {
    if (reqMsgType !== undefined) {
      this.opsMetrics?.recordGateRejection(this.clientIp, reqMsgType, code, this);
    }
    this.sendJson(MsgType.ERROR, {
      code,
      message,
      ...(reqMsgType !== undefined ? { req_msg_type: reqMsgType } : {}),
      ...(extraPayload ?? {}),
    });
  }

  kickDuplicate(): void {
    this.sendError('ACCOUNT_KICKED', '您的账号已在其他设备登录，当前连接已下线');
    if (this.closed) return;
    this.closed = true;
    this.closeReason = 'account_kicked_duplicate';
    // Flush ERROR before destroying the socket, even if the peer never sends FIN.
    const timeout = setTimeout(() => this.socket.destroy(), 1000).unref();
    this.socket.end(() => {
      clearTimeout(timeout);
      this.socket.destroy();
    });
  }

  close(reason?: string): void {
    if (reason && this.closeReason === null) {
      this.closeReason = reason;
    }
    if (this.closed) {
      return;
    }
    this.closed = true;
    try {
      this.socket.destroy();
    } catch {
      // Ignore socket destroy errors
    }
  }
}

interface RoomPlayer {
  slot: number;
  team: TeamId;
  playerId: string;
  account: string | null;
  nickname: string;
  isAi: boolean;
  aiDifficulty: number;
  heroId: number;
  skinId: number;
  summonerSkillId: number;
  summonerSkill2: number;
  stoneIds: number[];
  ready: boolean;
  loaded: boolean;
  connected: boolean;
  leftExplicitly: boolean;
  resumeBlocked?: boolean;
  joinedOrder: number;
  disconnectedAtMs: number | null;
  disconnectGraceDeadlineMs: number | null;
  lobbyGraceTimer: NodeJS.Timeout | null;
  lastClientIp: string;
  // Preserve admitted versions across disconnects without retaining the session.
  clientVersion?: Pick<ClientSession, 'clientBuild' | 'hotfixVersion'>;
  autoAiHosted: boolean;
  pendingAutoAiRestore: boolean;
  voteExcluded: boolean;
  pendingVoteActiveRestore: boolean;
  session: ClientSession | null;
}

interface PendingInputItem {
  slot: number;
  seq: number;
  rawCmd: Buffer;
}

interface FrameHashSample {
  slot: number;
  playerId: string;
  nickname: string;
  totalHex: string;
  posHex: string;
  hpHex: string;
  goldHex: string;
  rngHex: string;
}

interface BpStepDef {
  stage: 'BAN' | 'PICK';
  team: TeamId;
  slots: number[];
  durationMs: number;
}

interface BpRuntimeState {
  stage: BpStage;
  stepIndex: number;
  steps: BpStepDef[];
  activeTeam: TeamId | 0;
  activeSlots: number[];
  stepDoneSlots: Set<number>;
  bansPerTeam: number;
  blueBans: number[];
  redBans: number[];
  hoverBySlot: Map<number, number>;
  lockedSlots: Set<number>;
  adjustReadySlots: Set<number>;
  turnDeadlineMs: number;
  swapOffers: BpSwapOfferView[];
  randomSeed: number;
  rng: () => number;
}

interface AramPlayerState {
  granted: number;
  left: number;
  history: Set<number>;
}

interface AramRuntimeState {
  benches: Record<TeamId, AramBenchHero[]>;
  byPlayer: Map<string, AramPlayerState>;
}

function createAramState(): AramRuntimeState {
  return { benches: { 1: [], 2: [] }, byPlayer: new Map() };
}

interface CloneSelection {
  phase: 1 | 2;
  deadlineMs: number;
  timer: NodeJS.Timeout;
  fillAi: boolean;
  randomSeed: number;
}

export interface Room {
  clone: CloneSelection | null;
  readonly roomCode: string;
  readonly mode: MatchMode;
  readonly teamSize: number;
  readonly maxPlayers: number;
  readonly createdAtMs: number;

  lastActivityAtMs: number;
  state: RoomPhase;
  heroSelectLocked: boolean;
  heroSelectLockedAtMs: number | null;
  hostPlayerId: string;
  clientBuild: number;
  logicEngineVer: number;
  navGeomHash: string;
  hotfixVersion: string;
  dataHash: string;
  readonly ranked: boolean;
  mapId: number;
  mainlandPlayType: number;
  joinSeqCounter: number;
  slots: Map<number, RoomPlayer>;
  draftMode: boolean;
  bpState: BpRuntimeState | null;
  aram: AramRuntimeState | null;
  bpFillAi: boolean;

  // Active match fields
  matchId: string | null;
  lastEndedMatchId: string | null;
  lastMatchEndedAtMs: number | null;
  randomSeed: number;
  matchInit: MatchInitPayload | null;
  loadingStartedAtMs: number | null;
  currentFrame: number;
  nextInputSeq: number;
  pendingInputs: PendingInputItem[];
  pendingCmdCountBySlot: Map<number, number>;
  frameHistory: Buffer[];
  frameHistoryBytes: number;
  earliestBufferedFrame: number;
  battleStartedAtMs: number | null;
  frameHashBuckets: Map<number, Map<number, FrameHashSample>>;
  recordedHashHistory: Map<number, WmrRecordedHashEntry>;
  mustPersistReplay: boolean;
  firstDesyncFrame: number | null;
  desyncReportCount: number;
  reportedDesyncKeys: Set<string>;
  desyncDiagRequested: boolean;
  desyncDiagLoggedSlots: Set<number>;
  pendingEndMatchVotes: Map<number, { winningTeam: number; reason: string; reportedBy: string }>;
  lastSyncedOkLogFrame: number;

  // Timers
  loadTimeoutTimer: NodeJS.Timeout | null;
  loadingDisconnectGraceTimer: NodeJS.Timeout | null;
  pendingEndMatchTimer: NodeJS.Timeout | null;
  bpTurnTimer: NodeJS.Timeout | null;
  bpAiTimer: NodeJS.Timeout | null;
  tickTimer: NodeJS.Timeout | null;
  nextTickDeadlinePerf: number;
  exactTickMs: number;
  abandonTimer: NodeJS.Timeout | null;
}

export interface RoomObservabilitySummary {
  mode: MatchMode;
  state: RoomPhase;
  map_id: number;
  mainland_play_type: number;
  frame: number;
  buffered_frames: number;
  buffered_bytes: number;
  earliest_buffered_frame: number;
  human_count: number;
  online_human_count: number;
  disconnected_humans: number;
  desync_report_count: number;
  geometry_hash: string;
  avg_rtt_ms: number;
  max_rtt_ms: number;
  ai_count: number;
  created_at: number;
}

export class RoomManager {
  private readonly config: ServerConfig;
  readonly voiceRelay: VoiceRelay;
  readonly opsMetrics = new OpsMetrics();
  readonly replayStore: ReplayStore;
  readonly replayRunner: ReplayRunner;
  private readonly rooms = new Map<string, Room>();
  readonly accounts: AccountStore;
  private readonly social: SocialHub;
  private readonly activeAccounts = new Map<string, ClientSession>();
  private readonly accountFailures = new Map<string, number[]>();
  private readonly sessions = new Set<ClientSession>();
  // Strictly tracks INVALID_CREATE_SECRET attempts so room-code typos or reconnects to expired rooms
  // never lock out CREATE_ROOM_REQ across a shared home/campus WiFi NAT IP.
  private readonly authFailuresByIp = new Map<string, number[]>();
  // Separate bucket solely for JOIN_ROOM_REQ ROOM_NOT_FOUND brute-force protection.
  private readonly joinLookupFailuresByIp = new Map<string, number[]>();
  private shuttingDown = false;

  readonly requiredHotfixVersion: () => string;

  constructor(config: ServerConfig, voiceRelay?: VoiceRelay) {
    this.voiceRelay = voiceRelay ?? new VoiceRelay(config.voiceUdpAddr, this.onRoomAudioActivity.bind(this));
    this.accounts = new AccountStore(config);
    this.social = new SocialHub(config.accountDataDir, this.accounts, this.activeAccounts, this.rooms);
    this.requiredHotfixVersion = createHotfixVersionReader(config);
    this.config = config;
    this.replayStore = new ReplayStore(config);
    this.replayRunner = new ReplayRunner(config, this.replayStore, {
      requiredHotfixVersion: this.requiredHotfixVersion,
      originHotfixVersion: (roomCode: string) => this.rooms.get(roomCode)?.hotfixVersion,
      isRoomCodeInUse: (roomCode: string): boolean => this.rooms.has(roomCode),
      canLaunchVirtualFromOriginLobby: (
        originRoomCode: string,
        hostSession: ClientSession,
      ): boolean => {
        const originRoom = this.rooms.get(originRoomCode);
        if (!originRoom || originRoom.state !== 'LOBBY' || originRoom.heroSelectLocked) {
          return false;
        }
        for (const p of originRoom.slots.values()) {
          if (!p.isAi && p.playerId !== hostSession.playerId) {
            return false;
          }
        }
        return true;
      },
      evictOriginLobbyForVirtualLaunch: (
        originRoomCode: string,
        hostSession: ClientSession,
        reason: string,
      ): void => {
        const originRoom = this.rooms.get(originRoomCode);
        if (originRoom && originRoom.state === 'LOBBY') {
          if (hostSession.roomCode === originRoomCode) {
            hostSession.roomCode = null;
            hostSession.playerId = null;
          }
          this.destroyRoom(originRoom, reason);
        }
      },
    });
  }

  registerSession(session: ClientSession): void {
    if (this.shuttingDown) {
      session.close('server_shutdown');
      return;
    }
    session.opsMetrics = this.opsMetrics;
    this.sessions.add(session);
  }

  getConnectedSessionCount(): number {
    return this.sessions.size;
  }

  getRoomCount(): number {
    return this.rooms.size;
  }

  isCreateRoomSecretEnabled(): boolean {
    return resolveActiveCreateRoomSecret(this.config).length > 0;
  }

  getTrackedAuthFailureIpCount(): number {
    return this.authFailuresByIp.size;
  }

  getOpsHealth() {
    return this.opsMetrics.health(this.sessions);
  }

  getDiagnostics() {
    return this.opsMetrics.diagnostics(this.sessions, this.rooms);
  }

  getRoomsSummary(): RoomObservabilitySummary[] {
    const out: RoomObservabilitySummary[] = [];
    for (const room of this.rooms.values()) {
      let humanCount = 0;
      let onlineHumanCount = 0;
      let aiCount = 0;
      const samples: number[] = [];
      for (const p of room.slots.values()) {
        if (p.isAi) {
          aiCount += 1;
        } else {
          humanCount += 1;
          if (p.connected) {
            onlineHumanCount += 1;
            if (p.session?.hasRtt && !p.session.closed) samples.push(p.session.rttMs);
          }
        }
      }
      const rtt = rttStats(samples);
      // Keep /rooms free of room codes, match IDs and player identities.
      out.push({
        mode: room.mode,
        state: room.state,
        map_id: room.mapId,
        mainland_play_type: room.mainlandPlayType,
        frame: room.currentFrame,
        buffered_frames: room.frameHistory.length,
        buffered_bytes: room.frameHistoryBytes,
        earliest_buffered_frame: room.earliestBufferedFrame,
        human_count: humanCount,
        online_human_count: onlineHumanCount,
        disconnected_humans: humanCount - onlineHumanCount,
        desync_report_count: room.desyncReportCount,
        geometry_hash: room.navGeomHash,
        avg_rtt_ms: rtt.avg_ms,
        max_rtt_ms: rtt.max_ms,
        ai_count: aiCount,
        created_at: room.createdAtMs,
      });
    }
    return out;
  }

  sweepExpiredAuthFailures(nowMs: number = Date.now()): number {
    for (const key of this.accountFailures.keys()) {
      this.pruneFailureBucket(this.accountFailures, key, nowMs);
    }
    let removedIps = 0;
    for (const ip of Array.from(this.authFailuresByIp.keys())) {
      const remaining = this.pruneFailureBucket(
        this.authFailuresByIp,
        ip,
        nowMs,
      );
      if (remaining.length === 0) {
        removedIps += 1;
      }
    }
    for (const ip of Array.from(this.joinLookupFailuresByIp.keys())) {
      this.pruneFailureBucket(this.joinLookupFailuresByIp, ip, nowMs);
    }
    return removedIps;
  }

  sweepDeadSessions(nowMs: number = Date.now()): number {
    this.sweepExpiredAuthFailures(nowMs);
    this.social.sweep(nowMs);
    let evicted = 0;
    for (const session of Array.from(this.sessions)) {
      const idleMs = nowMs - session.lastSeenMs;
      if (idleMs > this.config.heartbeatTimeoutMs) {
        evicted += 1;
        logger.warn('CONN', 'player_evicted_heartbeat', {
          sessionId: session.sessionId,
          remoteAddr: session.remoteAddr,
          idleMs,
          timeoutMs: this.config.heartbeatTimeoutMs,
          roomCode: session.roomCode,
          playerId: session.playerId,
        });
        session.close('heartbeat_timeout');
        this.handleDisconnect(session, 'heartbeat_timeout');
      } else if (!session.socialAccount && session.roomCode === null && session.playerId === null) {
        if (session.detachedAtMs === null) {
          session.detachedAtMs = nowMs;
        } else if (nowMs - session.detachedAtMs > DETACHED_IDLE_TTL_MS) {
          evicted += 1;
          logger.info('CONN', 'session_evicted_idle_detached', {
            sessionId: session.sessionId,
            remoteAddr: session.remoteAddr,
            detachedMs: nowMs - session.detachedAtMs,
          });
          session.close('idle_detached_timeout');
          this.handleDisconnect(session, 'idle_detached_timeout');
        }
      } else {
        session.detachedAtMs = null;
      }
    }

    // Reclaim zombie LOBBY rooms that have had zero room interaction for > 30 minutes
    // (e.g. post-match clients sitting on offline home menu while socket keeps sending PING).
    for (const room of Array.from(this.rooms.values())) {
      if (room.state !== 'LOBBY') continue;
      if (room.heroSelectLockedAtMs !== null && nowMs - room.heroSelectLockedAtMs >= HERO_SELECT_TTL_MS) {
        this.destroyRoom(room, 'hero_select_ttl_expired');
      } else if (nowMs - room.lastActivityAtMs > LOBBY_IDLE_TTL_MS) {
        this.destroyRoom(room, 'idle_lobby_ttl_expired');
      }
    }

    return evicted;
  }

  shutdownAll(): void {
    this.shuttingDown = true;
    this.replayRunner.shutdownAll();
    for (const room of Array.from(this.rooms.values())) {
      this.destroyRoom(room, 'server_shutdown');
    }
    this.rooms.clear();
    this.voiceRelay.clearAll();
    for (const session of Array.from(this.sessions)) {
      session.close('server_shutdown');
    }
    this.sessions.clear();
    this.activeAccounts.clear();
    this.accountFailures.clear();
    this.authFailuresByIp.clear();
    this.joinLookupFailuresByIp.clear();
  }

  manageAccount(action: string, input: Record<string, unknown>) {
    const result = this.accounts.admin(action, input);
    if (result.ok && 'account' in result && (action === 'disable' || action === 'reset' || action === 'unbind-devices')) {
      for (const session of this.sessions) {
        if (session.socialAccount === result.account || session.authenticatedAccount === result.account || session.playerId === result.account) {
          session.close('account_revoked');
          // The transport close event runs handleDisconnect and records metrics once.
        }
      }
    }
    return result;
  }

  private bindAccount(session: ClientSession, account: string, token: string): void {
    const previous = this.activeAccounts.get(account);
    session.authenticatedAccount = account;
    session.authenticatedToken = token;
    this.activeAccounts.set(account, session);
    if (previous && previous !== session && !previous.closed) {
      // kickDuplicate allows up to a second to flush the TCP error.
      if (previous.roomCode && previous.playerId) this.voiceRelay.removePlayer(previous.playerId, previous.roomCode);
      previous.kickDuplicate();
    }
  }

  authenticate(ip: string, action: AuthAction, input: Record<string, unknown>,
               session?: ClientSession, roomEntry = false): AuthResponse {
    const keys = ['ip:' + ip];
    const account = action === 'verify' ? '' : normalizeAccount(input.account);
    if (account) keys.push('acc:' + account);
    const now = Date.now();
    if (keys.some(key => this.pruneFailureBucket(this.accountFailures, key, now).length >= this.config.authFailLimit)) {
      return { ok: false, code: 'RATE_LIMITED', message: '尝试次数过多，请稍后再试' };
    }
    const bound = session?.authenticatedAccount ?? session?.playerId;
    const mismatch = { ok: false, code: 'AUTH_INVALID_TOKEN', message: '账号与连接身份不符' } as const;
    if (bound && action !== 'verify' && account !== bound) return mismatch;
    const result = roomEntry ? this.accounts.verifyToken(input.token, input, ip) : this.accounts.authenticate(action, input, ip);
    if (!result.ok) {
      for (const key of keys) this.recordFailureInBucket(this.accountFailures, key);
    } else if (!roomEntry) {
      if (session) {
        if (bound && bound !== result.account) return mismatch;
        this.bindAccount(session, result.account, result.token);
      }
      if (action === 'login' || action === 'verify') {
        const active = this.findActiveRoomForAccount(result.account);
        if (active) return { ...result, ...active };
      }
    }
    return result;
  }

  private findActiveRoomForAccount(account: string): ActiveRoomInfo | undefined {
    for (const room of this.rooms.values()) {
      if (!room.heroSelectLocked && room.state === 'LOBBY') continue;
      for (const player of room.slots.values()) {
        if (!player.isAi && !player.resumeBlocked && player.account === account) {
          return { active_room_code: room.roomCode, active_room_state: room.state, active_player_id: player.playerId,
            ...(room.matchId ? { active_match_id: room.matchId } : {}) };
        }
      }
    }
    return undefined;
  }

  private authorizeRoom(session: ClientSession, req: CreateRoomReq | JoinRoomReq | ReconnectReq,
                        opcode: number, payloadBytes: number): boolean {
    const current = session.roomCode && this.rooms.get(session.roomCode);
    if (current && (current.heroSelectLocked || current.state === 'BP_DRAFT') &&
        (!('room_code' in req) || req.room_code !== current.roomCode) &&
        !session.authenticatedAccount) {
      throw new ProtocolError('HERO_SELECT_LOCKED', '选人阶段不可切换房间');
    }
    const token = req.auth_token === undefined ? session.authenticatedToken : req.auth_token;
    if (token === null && req.auth_token === undefined) {
      if (!this.config.requireAccountAuth) {
        const client = this.accounts.validateClient({ ...req }, session.clientIp);
        if (!client.ok) throw new ProtocolError(client.code, client.message);
        return true;
      }
      throw new ProtocolError('AUTH_REQUIRED', '请先登录');
    }
    const result = this.authenticate(session.clientIp, 'verify', {
      token, device_id: req.device_id, apk_sig_sha256: req.apk_sig_sha256,
    }, session, true);
    if (!result.ok) throw new ProtocolError(result.code, result.message);
    const bound = session.authenticatedAccount ?? session.playerId;
    if (bound && bound !== result.account) {
      throw new ProtocolError('AUTH_INVALID_TOKEN', '玩家身份与账号不符');
    }
    const active = this.findActiveRoomForAccount(result.account);
    const requested = 'room_code' in req && typeof req.room_code === 'string' ? req.room_code.trim() : '';
    if (active && (opcode === MsgType.CREATE_ROOM_REQ || requested !== active.active_room_code)) {
      this.rejectWithLog(session, opcode, payloadBytes, 'IN_ACTIVE_MATCH',
        `你当前有未结束的对局（房间 ${active.active_room_code}），正在自动重连回原房间`,
        undefined, { ...active });
      return false;
    }
    // A restarted client may supply a new id. Only a slot owned by the verified account can be resumed.
    if (!active && req.player_id !== undefined && req.player_id !== result.account) {
      const room = this.rooms.get(requested);
      if (opcode === MsgType.CREATE_ROOM_REQ || !room || !this.findReturningPlayer(room, req.player_id, result.account))
        throw new ProtocolError('AUTH_INVALID_TOKEN', '玩家身份与账号不符');
    }
    this.bindAccount(session, result.account, result.token);
    if (typeof req.player_id !== 'string' || !req.player_id.trim()) req.player_id = result.account;
    return true;
  }

  handlePacket(session: ClientSession, msgType: number, payload: Buffer): void {
    session.touch();

    try {
      if (session.socialAccount && msgType !== MsgType.SOCIAL_REQ && msgType !== MsgType.PING)
        throw new ProtocolError('FORBIDDEN','社交连接不可执行房间操作');
      switch (msgType) {
        case MsgType.SOCIAL_REQ:
          this.social.handle(session, parseJsonPayload<Record<string, unknown>>(payload));
          return;
        case MsgType.PING:
          this.handlePing(session, payload);
          return;
        case MsgType.AUTH_ACTIVATE_REQ:
        case MsgType.AUTH_LOGIN_REQ:
        case MsgType.AUTH_VERIFY_REQ: {
          const input = parseJsonPayload<Record<string, unknown>>(payload);
          const action = msgType === MsgType.AUTH_ACTIVATE_REQ ? 'activate'
            : msgType === MsgType.AUTH_LOGIN_REQ ? 'login' : 'verify';
          const result = this.authenticate(session.clientIp, action, input, session);
          session.sendJson(msgType + 1, result);
          return;
        }
        case MsgType.CREATE_ROOM_REQ:
          this.handleCreateRoom(session, payload);
          return;
        case MsgType.JOIN_ROOM_REQ:
          this.handleJoinRoom(session, payload);
          return;
        case MsgType.LEAVE_ROOM_REQ:
          this.handleLeaveRoom(session, payload.length);
          return;
        case MsgType.SWITCH_TEAM_REQ:
          this.handleSwitchTeam(session, payload);
          return;
        case MsgType.KICK_PLAYER_REQ:
          this.handleKickPlayer(session, payload);
          return;
        case MsgType.SELECT_HERO_REQ:
          this.handleSelectHero(session, payload);
          return;
        case MsgType.ROOM_CHAT_REQ:
          this.handleRoomChat(session, payload);
          return;
        case MsgType.ARAM_ACTION_REQ:
          this.handleAramAction(session, payload);
          return;
        case MsgType.BP_ACTION_REQ:
          this.handleBpAction(session, payload);
          return;
        case MsgType.START_MATCH_REQ:
          this.handleStartMatch(session, payload);
          return;
        case MsgType.BATTLE_LOADED:
          this.handleBattleLoaded(session, payload);
          return;
        case MsgType.RECONNECT_REQ:
          this.handleReconnect(session, payload);
          return;
        case MsgType.END_MATCH_REQ:
          this.handleEndMatch(session, payload);
          return;
        case MsgType.FRAME_INPUT:
          this.handleFrameInput(session, payload);
          return;
        case MsgType.REPLAY_REQ:
          this.handleReplayReq(session, payload);
          return;
        case MsgType.FRAME_STATE_HASH:
          this.handleFrameStateHash(session, payload);
          return;
        case MsgType.FRAME_DESYNC_DIAG:
          this.handleFrameDesyncDiag(session, payload);
          return;
        default: {
          const msg = `Unsupported MsgType 0x${msgType.toString(16).padStart(2, '0')}`;
          logger.warn('PROTO', 'unknown_opcode', {
            sessionId: session.sessionId,
            remoteAddr: session.remoteAddr,
            opcode: formatOpcode(msgType),
            payloadBytes: payload.length,
            roomCode: session.roomCode,
            playerId: session.playerId,
          });
          session.sendError('UNKNOWN_MSG_TYPE', msg, msgType);
        }
      }
    } catch (err) {
      if (err instanceof ProtocolError) {
        logger.warn('PROTO', 'packet_parse_error', {
          sessionId: session.sessionId,
          remoteAddr: session.remoteAddr,
          opcode: formatOpcode(msgType),
          payloadBytes: payload.length,
          code: err.code,
          reason: err.message,
          roomCode: session.roomCode,
          playerId: session.playerId,
        });
        session.sendError(err.code, err.message, msgType);
      } else {
        const errMsg = (err as Error).message || 'Unexpected server error';
        logger.error('PROTO', 'packet_internal_error', {
          sessionId: session.sessionId,
          remoteAddr: session.remoteAddr,
          opcode: formatOpcode(msgType),
          payloadBytes: payload.length,
          reason: errMsg,
          roomCode: session.roomCode,
          playerId: session.playerId,
        });
        session.sendError('INTERNAL_ERROR', 'Internal server error', msgType);
      }
    }
  }

  handleDisconnect(
    session: ClientSession,
    reason = 'socket_close',
    errCode?: string,
  ): void {
    this.sessions.delete(session);
    this.social.disconnect(session);
    const account = session.authenticatedAccount;
    if (account && this.activeAccounts.get(account) === session) this.activeAccounts.delete(account);
    const roomCode = session.roomCode;
    const playerId = session.playerId;
    const room = roomCode ? this.rooms.get(roomCode) : undefined;
    this.opsMetrics.recordDisconnect(session, reason, room?.state ?? null, errCode);
    if (roomCode && this.replayRunner.hasVirtualRoom(roomCode)) {
      this.replayRunner.handleVirtualDisconnect(session, reason);
      session.roomCode = null;
      session.playerId = null;
      return;
    }
    session.roomCode = null;
    session.playerId = null;

    if (!roomCode || !playerId) {
      return;
    }
    if (!room) {
      return;
    }
    const player = this.findHumanById(room, playerId);
    if (!player) {
      return;
    }

    // Concurrency guard: ignore if player already rebound to a newer TCP connection
    if (player.session !== session) {
      return;
    }
    this.voiceRelay.removePlayer(player.playerId, roomCode);

    if (room.state === 'LOBBY' && !room.heroSelectLocked) {
      const nowMs = Date.now();
      const graceMs = this.config.lobbyDisconnectGraceMs;
      this.clearPlayerLobbyGraceTimer(player);
      player.connected = false;
      player.session = null;
      player.disconnectedAtMs = nowMs;
      player.disconnectGraceDeadlineMs = nowMs + graceMs;
      player.lastClientIp = session.clientIp;
      room.lastActivityAtMs = nowMs;

      const expectedRoomCode = room.roomCode;
      const expectedPlayerId = player.playerId;
      player.lobbyGraceTimer = setTimeout(() => {
        player.lobbyGraceTimer = null;
        this.expireLobbyDisconnectedPlayer(expectedRoomCode, expectedPlayerId);
      }, graceMs);
      player.lobbyGraceTimer.unref();

      logger.warn('ROOM', 'player_disconnected_lobby_grace', {
        roomCode: room.roomCode,
        state: room.state,
        playerId: player.playerId,
        nickname: player.nickname,
        slot: player.slot,
        team: player.team,
        heroId: player.heroId,
        skinId: player.skinId,
        stageSignal: player.summonerSkill2,
        ready: player.ready,
        reason,
        graceMs,
        disconnectDeadlineMs: player.disconnectGraceDeadlineMs,
        totalHumans: this.countHumans(room),
        connectedHumans: this.countConnectedHumans(room),
      });
      this.broadcastRoomState(room);
      return;
    }

    // Selection and battle retain disconnected slots through host migration.
    player.connected = false;
    player.session = null;
    player.disconnectedAtMs = Date.now();
    player.lastClientIp = session.clientIp;
    player.pendingAutoAiRestore = false;
    player.pendingVoteActiveRestore = false;
    if (room.state === 'LOADING') {
      player.loaded = false;
    }
    if (room.state === 'BP_DRAFT') {
      this.maybeShortenBpTimerForOfflineActiveSlot(room, player.slot);
    }

    const connectedHumans = this.countConnectedHumans(room);
    logger.warn('MATCH', 'player_disconnected_in_match', {
      roomCode: room.roomCode,
      matchId: room.matchId,
      state: room.state,
      frame: room.currentFrame,
      playerId: player.playerId,
      nickname: player.nickname,
      slot: player.slot,
      team: player.team,
      reason,
      loaded: player.loaded,
      connectedHumans,
      autoAiGraceMs: this.config.autoAiGraceMs,
    });

    if (room.hostPlayerId === player.playerId) {
      this.electNewHost(room, 'host_disconnected_in_match');
    }

    if (this.tryAdvanceClone(room) || this.tryLaunchReadyBp(room)) return;
    this.broadcastRoomState(room);

    if (connectedHumans === 0) {
      this.armAbandonTimer(room);
    } else if (room.state === 'LOADING') {
      this.maybeArmLoadingDisconnectGrace(room);
    }
  }

  private clearPlayerLobbyGraceTimer(player: RoomPlayer): void {
    if (player.lobbyGraceTimer !== null) {
      clearTimeout(player.lobbyGraceTimer);
      player.lobbyGraceTimer = null;
    }
    player.disconnectGraceDeadlineMs = null;
  }

  private expireLobbyDisconnectedPlayer(
    roomCode: string,
    playerId: string,
  ): void {
    if (this.shuttingDown) {
      return;
    }
    const room = this.rooms.get(roomCode);
    if (!room || room.state !== 'LOBBY' || room.heroSelectLocked) {
      return;
    }
    const player = this.findHumanById(room, playerId);
    if (!player || player.connected || player.session !== null) {
      return;
    }

    const prevStageSignal = player.summonerSkill2;
    this.clearPlayerLobbyGraceTimer(player);
    room.slots.delete(player.slot);
    this.voiceRelay.removePlayer(player.playerId, roomCode);
    room.lastActivityAtMs = Date.now();

    const remainingHumans = this.countHumans(room);
    logger.info('ROOM', 'room_left', {
      roomCode: room.roomCode,
      state: room.state,
      playerId: player.playerId,
      nickname: player.nickname,
      slot: player.slot,
      team: player.team,
      stageSignal: prevStageSignal,
      reason: 'disconnect_lobby_grace_timeout',
      remainingHumans,
    });

    if (remainingHumans === 0) {
      this.destroyRoom(room, 'last_human_lobby_grace_expired');
      return;
    }
    if (room.hostPlayerId === player.playerId) {
      this.electNewHost(room, 'host_lobby_grace_expired');
    }
    this.broadcastRoomState(room);
  }

  // ---------------- Handlers ----------------

  private rejectWithLog(
    session: ClientSession,
    msgType: number,
    payloadBytes: number,
    code: string,
    message: string,
    extra?: LogFields,
    extraPayload?: Record<string, unknown>,
  ): void {
    logger.warn('PROTO', 'request_rejected', {
      sessionId: session.sessionId,
      remoteAddr: session.remoteAddr,
      opcode: formatOpcode(msgType),
      payloadBytes,
      code,
      reason: message,
      roomCode: session.roomCode,
      playerId: session.playerId,
      ...extra,
    });
    session.sendError(code, message, msgType, extraPayload);
  }

  private handlePing(session: ClientSession, payload: Buffer): void {
    const req = parseJsonPayload<PingPayload>(payload);
    if (req.hotfix_version !== undefined) {
      session.hotfixVersion = validHotfixVersion(req.hotfix_version);
    }
    const clientTs =
      typeof req.client_ts === 'number' && Number.isFinite(req.client_ts)
        ? Math.trunc(req.client_ts)
        : 0;
    const validSeq =
      typeof req.seq === 'number' && Number.isFinite(req.seq)
        ? Math.trunc(req.seq)
        : undefined;
    if (
      typeof req.last_rtt_ms === 'number' &&
      Number.isFinite(req.last_rtt_ms) &&
      req.last_rtt_ms >= 0 &&
      req.last_rtt_ms < 60000
    ) {
      session.rttMs = Math.round(req.last_rtt_ms);
      session.hasRtt = true;
    }
    const resp: PongPayload = {
      client_ts: clientTs,
      server_ts: Date.now(),
      ...(validSeq !== undefined ? { seq: validSeq } : {}),
      recorded_rtt_ms: session.rttMs,
    };
    session.sendJson(MsgType.PONG, resp);
  }

  private pruneFailureBucket(
    bucketMap: Map<string, number[]>,
    ip: string,
    nowMs: number,
  ): number[] {
    const existing = bucketMap.get(ip);
    if (!existing || existing.length === 0) {
      bucketMap.delete(ip);
      return [];
    }
    const windowMs = this.config.authFailWindowMs;
    const active = existing.filter((ts) => nowMs - ts < windowMs);
    if (active.length === 0) {
      bucketMap.delete(ip);
      return [];
    }
    if (active.length !== existing.length) {
      bucketMap.set(ip, active);
    }
    return active;
  }

  private isCreateAuthRateLimited(
    ip: string,
    nowMs: number = Date.now(),
  ): boolean {
    const active = this.pruneFailureBucket(this.authFailuresByIp, ip, nowMs);
    return active.length >= this.config.authFailLimit;
  }

  private isJoinLookupRateLimited(
    ip: string,
    nowMs: number = Date.now(),
  ): boolean {
    const active = this.pruneFailureBucket(
      this.joinLookupFailuresByIp,
      ip,
      nowMs,
    );
    const joinLimit = Math.max(30, this.config.authFailLimit * 3);
    return active.length >= joinLimit;
  }

  private recordFailureInBucket(
    bucketMap: Map<string, number[]>,
    ip: string,
    nowMs: number = Date.now(),
  ): number {
    const active = this.pruneFailureBucket(bucketMap, ip, nowMs);
    if (
      !bucketMap.has(ip) &&
      bucketMap.size >= MAX_TRACKED_AUTH_FAIL_IPS
    ) {
      this.sweepExpiredAuthFailures(nowMs);
      if (bucketMap.size >= MAX_TRACKED_AUTH_FAIL_IPS) {
        const oldestIp = bucketMap.keys().next().value;
        if (oldestIp !== undefined) {
          bucketMap.delete(oldestIp);
        }
      }
    }
    active.push(nowMs);
    bucketMap.set(ip, active);
    return active.length;
  }

  /**
   * Reclaims stale ghost LOBBY slots left behind by the exact same device (same persistent playerId + same IP)
   * on an older half-open or idle post-match TCP connection so rooms never leak when a player creates/joins a new room.
   */
  private reclaimStaleSameIpLobbyGhosts(
    playerId: string,
    clientIp: string,
    currentSession: ClientSession,
    excludeRoomCode?: string,
  ): void {
    for (const otherRoom of Array.from(this.rooms.values())) {
      if (otherRoom.roomCode === excludeRoomCode || otherRoom.state !== 'LOBBY' || otherRoom.heroSelectLocked) {
        continue;
      }
      const stale = this.findHumanById(otherRoom, playerId);
      if (
        !stale ||
        stale.account !== currentSession.authenticatedAccount ||
        stale.playerId !== playerId ||
        stale.session === currentSession
      ) {
        continue;
      }
      const staleClientIp =
        stale.session !== null ? stale.session.clientIp : stale.lastClientIp;
      if (staleClientIp !== clientIp) {
        continue;
      }

      this.clearPlayerLobbyGraceTimer(stale);
      if (stale.session) {
        const ghostSession = stale.session;
        ghostSession.roomCode = null;
        ghostSession.playerId = null;
        this.sessions.delete(ghostSession);
        ghostSession.close('ghost_lobby_slot_reclaimed');
      }
      otherRoom.slots.delete(stale.slot);
      this.voiceRelay.removePlayer(stale.playerId, otherRoom.roomCode);
      otherRoom.lastActivityAtMs = Date.now();

      logger.info('ROOM', 'ghost_lobby_slot_reclaimed', {
        roomCode: otherRoom.roomCode,
        playerId: stale.playerId,
        nickname: stale.nickname,
        slot: stale.slot,
        ip: clientIp,
      });

      if (this.countHumans(otherRoom) === 0) {
        this.destroyRoom(otherRoom, 'ghost_player_moved_to_new_room');
      } else {
        if (otherRoom.hostPlayerId === stale.playerId) {
          this.electNewHost(otherRoom, 'ghost_host_moved_to_new_room');
        }
        this.broadcastRoomState(otherRoom);
      }
    }
  }

  private checkRoomHotfix(session: ClientSession, room: Room, req: JoinRoomReq | ReconnectReq,
                           opcode: number, bytes: number): boolean {
    const version = validHotfixVersion(req.hotfix_version);
    if (version === room.hotfixVersion && (version !== '' || !this.requiredHotfixVersion())) return true;
    const player = this.findReturningPlayer(room, req.player_id, session.authenticatedAccount);
    if (player && session.authenticatedAccount) player.resumeBlocked = true;
    this.rejectWithLog(session, opcode, bytes, 'HOTFIX_MISMATCH',
      '与房间热更新版本不一致，无法加入或恢复该房间', undefined,
      { room_code: room.roomCode, match_id: room.matchId });
    return false;
  }

  private checkHotfix(
    session: ClientSession, msgType: number, payloadBytes: number, version: unknown,
  ): boolean {
    session.hotfixVersion = validHotfixVersion(version);
    const required = this.requiredHotfixVersion();
    if (!required || session.hotfixVersion === required) return true;
    this.rejectWithLog(
      session, msgType, payloadBytes, 'HOTFIX_OUTDATED',
      `发现新热更新版本(${required})，请完全退出并重启游戏自动更新后再联机，避免新旧版本混排不同步`,
      { hotfixVersion: session.hotfixVersion, required },
    );
    return false;
  }

  private checkGeometry(
    session: ClientSession, opcode: number, req: GeometryHandshake, clientBuild: number,
    room?: Room,
  ): boolean {
    const version = req.logic_engine_ver === undefined ? 1 : req.logic_engine_ver;
    if (version !== (clientBuild >= 20 ? 2 : 1) || (room && version !== room.logicEngineVer)) {
      session.sendError('LOGIC_ENGINE_MISMATCH', '逻辑引擎版本不一致，请统一客户端版本', opcode);
      return false;
    }
    const primary = req.nav_geom_hash === undefined ? '' : req.nav_geom_hash;
    const hashes = req.nav_geom_hashes;
    const valid = (value: unknown): boolean =>
      typeof value === 'string' && /^[0-9a-f]{16}$/.test(value);
    let hash = primary;
    if (room && hashes !== undefined) {
      // Older geometry manifests only list the shared ARAM arena under 1908.
      const hashForMap = (id: number): string =>
        id === 1915 && hashes[1915] === undefined ? hashes[1908] : hashes[id];
      if (!hashes || typeof hashes !== 'object' || Array.isArray(hashes) ||
          typeof req.map_id !== 'number' || hashForMap(req.map_id) !== primary) {
        session.sendError('NAV_GEOM_MISMATCH', '地图几何摘要列表无效，请更新客户端', opcode);
        return false;
      }
      hash = hashForMap(room.mapId);
    }
    if ((version === 2 ? !valid(primary) || !valid(hash) : hash !== '') ||
        (room && hash !== room.navGeomHash)) {
      session.sendError('NAV_GEOM_MISMATCH', '地图几何数据不一致，请更新客户端后重试', opcode);
      return false;
    }
    return true;
  }

  private handleCreateRoom(session: ClientSession, payload: Buffer): void {
    const nowMs = Date.now();
    if (this.isCreateAuthRateLimited(session.clientIp, nowMs)) {
      this.rejectWithLog(
        session,
        MsgType.CREATE_ROOM_REQ,
        payload.length,
        'RATE_LIMITED',
        '操作过于频繁，请 1 分钟后再试',
        { ip: session.clientIp },
      );
      return;
    }

    const req = parseJsonPayload<CreateRoomReq>(payload);
    if (!this.authorizeRoom(session, req, MsgType.CREATE_ROOM_REQ, payload.length)) return;
    const clientBuild = sanitizeNonNegInt(req.client_build, 0);
    session.clientBuild = clientBuild;
    if (!this.checkHotfix(session, MsgType.CREATE_ROOM_REQ, payload.length, req.hotfix_version)) return;
    if (this.config.minClientBuild > 0 && clientBuild < this.config.minClientBuild) {
      this.rejectWithLog(
        session,
        MsgType.CREATE_ROOM_REQ,
        payload.length,
        'VERSION_MISMATCH',
        `安装包版本过旧（当前 v${clientBuild}，需 v${this.config.minClientBuild}），请更新最新包后再联机`,
        { clientBuild, minClientBuild: this.config.minClientBuild },
      );
      return;
    }

    const activeCreateSecret = resolveActiveCreateRoomSecret(this.config);
    if (activeCreateSecret.length > 0) {
      if (
        !verifyCreateSecret(activeCreateSecret, req.create_secret)
      ) {
        const hasSecretField =
          typeof req.create_secret === 'string' &&
          req.create_secret.trim().length > 0;
        // Strictly never log req.create_secret plaintext or length.
        // P1-3: Initial client probe without secret field triggers prompt dialog only — log INFO and do NOT penalize authFailCount.
        if (!hasSecretField) {
          logger.info('PROTO', 'create_secret_prompted', {
            sessionId: session.sessionId,
            remoteAddr: session.remoteAddr,
            opcode: formatOpcode(MsgType.CREATE_ROOM_REQ),
            payloadBytes: payload.length,
            ip: session.clientIp,
            hasSecretField: false,
          });
          session.sendError(
            'INVALID_CREATE_SECRET',
            '需要正确的开房口令',
            MsgType.CREATE_ROOM_REQ,
          );
          return;
        }
        const failCount = this.recordFailureInBucket(
          this.authFailuresByIp,
          session.clientIp,
          nowMs,
        );
        this.rejectWithLog(
          session,
          MsgType.CREATE_ROOM_REQ,
          payload.length,
          'INVALID_CREATE_SECRET',
          '需要正确的开房口令',
          {
            ip: session.clientIp,
            hasSecretField: true,
            authFailCount: failCount,
            authFailLimit: this.config.authFailLimit,
          },
        );
        return;
      }
    }

    const mode: MatchMode = req.mode === undefined ? '5v5' : req.mode;
    if (!isValidMatchMode(mode)) {
      this.rejectWithLog(
        session,
        MsgType.CREATE_ROOM_REQ,
        payload.length,
        'INVALID_MODE',
        `Unsupported mode "${String(req.mode)}" (expected 1v1 | 3v3 | 5v5)`,
      );
      return;
    }

    if (!this.checkGeometry(session, MsgType.CREATE_ROOM_REQ, req, clientBuild)) return;
    if (session.roomCode) {
      this.detachSessionExplicitly(session, 'switch_to_create_room');
    }

    const playerId = session.authenticatedAccount ?? this.resolvePlayerId(req.player_id);
    this.reclaimStaleSameIpLobbyGhosts(playerId, session.clientIp, session);

    const clientDataHash = parseValidDataHash(req.data_hash);
    if (clientDataHash === null) {
      this.rejectWithLog(
        session,
        MsgType.CREATE_ROOM_REQ,
        payload.length,
        'BAD_DATA_HASH',
        'Invalid data_hash format (expected 0-64 hex characters)',
      );
      return;
    }

    if (
      this.rooms.size + this.replayRunner.getVirtualRoomCount() >=
      this.config.maxRooms
    ) {
      this.rejectWithLog(
        session,
        MsgType.CREATE_ROOM_REQ,
        payload.length,
        'SERVER_FULL',
        `Maximum active rooms (${this.config.maxRooms}) reached`,
        {
          activeRooms:
            this.rooms.size + this.replayRunner.getVirtualRoomCount(),
          maxRooms: this.config.maxRooms,
        },
      );
      return;
    }

    const spec = MODE_SPECS[mode];
    const mapId = sanitizeMapIdForMode(mode, req.map_id, spec.defaultMapId);
    const ranked = req.ranked === true;
    if (ranked && (mode !== '5v5' || (req.map_id !== 1901 && req.map_id !== 1902) ||
        !this.hasClientCapability(req.capabilities, 'ranked_v1'))) {
      session.sendError('INVALID_RANKED_ROOM', '排位仅支持新版客户端的 5v5 超神峡谷大图或小图', MsgType.CREATE_ROOM_REQ);
      return;
    }
    const aram = isAramMap(mapId) ? createAramState() : null;
    const roomCode = this.generateUniqueRoomCode();
    const nickname = sanitizeNickname(
      req.nickname,
      this.social.resolveNickname(playerId) || `Player-${playerId.slice(-4)}`,
    );

    const hostPlayer: RoomPlayer = {
      slot: 0,
      team: 1,
      playerId,
      account: session.authenticatedAccount,
      nickname,
      isAi: false,
      aiDifficulty: 0,
      heroId: aram ? 0 : sanitizeValidHeroId(req.hero_id, 0),
      skinId: sanitizeSkinId(req.skin_id, 0),
      summonerSkillId: sanitizeNonNegInt(req.summoner_skill_id, 101),
      summonerSkill2: sanitizeNonNegInt(req.summoner_skill_2, 0),
      stoneIds: normalizeStoneIds(req.stone_ids),
      ready: true,
      loaded: false,
      connected: true,
      leftExplicitly: false,
      joinedOrder: 1,
      disconnectedAtMs: null,
      disconnectGraceDeadlineMs: null,
      lobbyGraceTimer: null,
      lastClientIp: session.clientIp,
      clientVersion: { clientBuild, hotfixVersion: session.hotfixVersion },
      autoAiHosted: false,
      pendingAutoAiRestore: false,
      voteExcluded: false,
      pendingVoteActiveRestore: false,
      session,
    };

    const room: Room = {
      roomCode,
      mode,
      teamSize: spec.teamSize,
      maxPlayers: spec.maxPlayers,
      createdAtMs: nowMs,
      lastActivityAtMs: nowMs,
      state: 'LOBBY',
      clone: null,
      heroSelectLocked: hostPlayer.summonerSkill2 === 1,
      heroSelectLockedAtMs: hostPlayer.summonerSkill2 === 1 ? nowMs : null,
      hostPlayerId: playerId,
      clientBuild,
      logicEngineVer: req.logic_engine_ver ?? 1,
      navGeomHash: req.nav_geom_hash ?? '',
      hotfixVersion: session.hotfixVersion,
      dataHash: clientDataHash,
      mapId,
      ranked,
      aram,
      mainlandPlayType: spec.defaultMainlandPlayType,
      joinSeqCounter: 1,
      slots: new Map<number, RoomPlayer>([[0, hostPlayer]]),
      draftMode: mapId === 1913 && req.draft_mode === true,
      bpState: null,
      bpFillAi: true,
      matchId: null,
      lastEndedMatchId: null,
      lastMatchEndedAtMs: null,
      randomSeed: 0,
      matchInit: null,
      loadingStartedAtMs: null,
      currentFrame: 0,
      nextInputSeq: 0,
      pendingInputs: [],
      pendingCmdCountBySlot: new Map<number, number>(),
      frameHistory: [],
      frameHistoryBytes: 0,
      earliestBufferedFrame: 1,
      battleStartedAtMs: null,
      frameHashBuckets: new Map<number, Map<number, FrameHashSample>>(),
      recordedHashHistory: new Map<number, WmrRecordedHashEntry>(),
      mustPersistReplay: false,
      firstDesyncFrame: null,
      desyncReportCount: 0,
      reportedDesyncKeys: new Set<string>(),
      desyncDiagRequested: false,
      desyncDiagLoggedSlots: new Set<number>(),
      pendingEndMatchVotes: new Map(),
      lastSyncedOkLogFrame: 0,
      loadTimeoutTimer: null,
      loadingDisconnectGraceTimer: null,
      pendingEndMatchTimer: null,
      bpTurnTimer: null,
      bpAiTimer: null,
      tickTimer: null,
      nextTickDeadlinePerf: 0,
      exactTickMs: 0,
      abandonTimer: null,
    };

    this.ensureAramPlayer(room, hostPlayer);
    this.rooms.set(roomCode, room);
    if (room.mapId === 1914 && room.heroSelectLocked) this.beginCloneVote(room, true);
    session.roomCode = roomCode;
    session.playerId = playerId;

    logger.info('ROOM', 'room_created', {
      roomCode,
      clientBuild,
      mode,
      mapId: room.mapId,
      playType: room.mainlandPlayType,
      hostId: playerId,
      hostName: nickname,
      heroId: hostPlayer.heroId,
      skinId: hostPlayer.skinId,
      sessionId: session.sessionId,
      ip: session.clientIp,
      activeRooms: this.rooms.size,
    });

    const resp: CreateRoomResp = {
      ok: true,
      room_code: roomCode,
      player_id: playerId,
      slot: hostPlayer.slot,
      player_num_id: hostPlayer.slot + 1,
      team: hostPlayer.team,
      ...this.voiceCredentials(room, hostPlayer),
      room: this.buildRoomSnapshot(room),
    };
    session.sendJson(MsgType.CREATE_ROOM_RESP, resp);
  }

  private handleJoinRoom(session: ClientSession, payload: Buffer): void {
    const nowMs = Date.now();
    if (this.isJoinLookupRateLimited(session.clientIp, nowMs)) {
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'RATE_LIMITED',
        '操作过于频繁，请 1 分钟后再试',
        { ip: session.clientIp },
      );
      return;
    }

    // Never check create_secret here: friends join zero-friction with 6-digit room_code only
    const req = parseJsonPayload<JoinRoomReq>(payload);
    if (!this.authorizeRoom(session, req, MsgType.JOIN_ROOM_REQ, payload.length)) return;
    const clientBuild = sanitizeNonNegInt(req.client_build, 0);
    session.clientBuild = clientBuild;
    if (this.config.minClientBuild > 0 && clientBuild < this.config.minClientBuild) {
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'VERSION_MISMATCH',
        `安装包版本过旧（当前 v${clientBuild}，需 v${this.config.minClientBuild}），请更新最新包后再联机`,
        { clientBuild, minClientBuild: this.config.minClientBuild },
      );
      return;
    }
    const roomCode =
      typeof req.room_code === 'string' ? req.room_code.trim() : '';
    if (!/^\d{6}$/.test(roomCode)) {
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'INVALID_ROOM_CODE',
        'room_code must be a 6-digit numeric string',
        { requestedCode: sanitizeLogString(roomCode, 16) },
      );
      return;
    }

    const room = this.rooms.get(roomCode);
    if (room?.ranked && !this.hasClientCapability(req.capabilities, 'ranked_v1')) {
      session.sendError('VERSION_MISMATCH', '排位需要新版客户端及原版数据，请更新或移除外部 TDR 替换表并重启', MsgType.JOIN_ROOM_REQ);
      return;
    }
    if (room && !this.checkRoomHotfix(session, room, req, MsgType.JOIN_ROOM_REQ, payload.length)) return;
    if (!this.checkHotfix(session, MsgType.JOIN_ROOM_REQ, payload.length, req.hotfix_version)) return;
    if (req.invite_token !== undefined) this.social.consume(session, roomCode, req.invite_token);

    if (this.replayRunner.hasVirtualRoom(roomCode)) {
      if (session.roomCode && session.roomCode !== roomCode) {
        this.detachSessionExplicitly(session, 'switch_to_virtual_replay_room');
      }
      this.replayRunner.handleJoinVirtualRoom(session, req, payload.length);
      return;
    }

    if (!room) {
      const missCount = this.recordFailureInBucket(
        this.joinLookupFailuresByIp,
        session.clientIp,
        nowMs,
      );
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'ROOM_NOT_FOUND',
        `Room ${roomCode} does not exist`,
        {
          requestedRoom: roomCode,
          ip: session.clientIp,
          lookupMissCount: missCount,
        },
      );
      return;
    }

    if (!this.checkGeometry(session, MsgType.JOIN_ROOM_REQ, req, clientBuild, room)) return;

    if (room.clientBuild > 0 && clientBuild !== room.clientBuild) {
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'VERSION_MISMATCH',
        `与房主版本不一致（本机 v${clientBuild}，房主 v${room.clientBuild}），请统一安装包版本`,
        { targetRoom: roomCode, clientBuild, roomClientBuild: room.clientBuild },
      );
      return;
    }

    const clientDataHash = parseValidDataHash(req.data_hash);
    if (clientDataHash === null) {
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'BAD_DATA_HASH',
        'Invalid data_hash format (expected 0-64 hex characters)',
        { targetRoom: roomCode },
      );
      return;
    }
    if (room.dataHash !== clientDataHash) {
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'DATA_HASH_MISMATCH',
        `数据补丁不一致（本机 ${clientDataHash || '原版'}，房主 ${room.dataHash || '原版'}），请同步 data-overlay 后再联机`,
        { targetRoom: roomCode, clientDataHash, roomDataHash: room.dataHash },
      );
      return;
    }

    const existing = this.findReturningPlayer(room, req.player_id, session.authenticatedAccount);
    if (!existing && session.authenticatedAccount && this.findHumanById(room, session.authenticatedAccount)) {
      this.rejectWithLog(session, MsgType.JOIN_ROOM_REQ, payload.length, 'PLAYER_ID_IN_USE', '该房间内玩家标识已被占用');
      return;
    }
    if (room.state === 'LOBBY' || room.state === 'BP_DRAFT') {
      if (existing) {
        if (session.roomCode && session.roomCode !== roomCode) {
          this.detachSessionExplicitly(session, 'switch_to_rejoin_room');
        }
        this.bindSessionToExistingPlayer(room, existing, session);
        room.lastActivityAtMs = nowMs;

        logger.info('ROOM', 'room_rejoined', {
          roomCode: room.roomCode,
          mode: room.mode,
          mapId: room.mapId,
          state: room.state,
          playerId: existing.playerId,
          nickname: existing.nickname,
          slot: existing.slot,
          team: existing.team,
          humans: this.countHumans(room),
          maxPlayers: room.maxPlayers,
          sessionId: session.sessionId,
          ip: session.clientIp,
        });

        const resp: JoinRoomResp = {
          ok: true,
          room_code: room.roomCode,
          player_id: existing.playerId,
          slot: existing.slot,
          player_num_id: existing.slot + 1,
          team: existing.team,
          reconnected: true,
          ...this.voiceCredentials(room, existing),
          room: this.buildRoomSnapshot(room),
        };
        session.sendJson(MsgType.JOIN_ROOM_RESP, resp);
        if (!this.tryAdvanceClone(room)) this.broadcastRoomState(room);
        return;
      }
    }

    if (!existing && room.draftMode && !this.hasClientCapability(req.capabilities, 'bp_v1')) {
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'CLIENT_UPDATE_REQUIRED',
        '该房间已开启无限火力 BP 征召模式，请重启游戏完成热更新后再加入',
        { targetRoom: roomCode, draftMode: true },
      );
      return;
    }

    if (room.state !== 'LOBBY') {
      if (existing && session.authenticatedAccount) {
        this.resumePlayer(session, room, existing, 0, MsgType.JOIN_ROOM_REQ, payload.length);
        return;
      }
      const canReconnect = Boolean(existing);
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'MATCH_ALREADY_STARTED',
        `Room ${roomCode} is currently in ${room.state} phase`,
        { targetRoom: roomCode, roomState: room.state, canReconnect },
        { can_reconnect: canReconnect },
      );
      return;
    }

    // Lock new joiners as soon as the host enters Hero Select (existing members already handled above)
    if (room.heroSelectLocked) {
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'MATCH_ALREADY_STARTED',
        '房主已进入选英雄阶段，无法加入房间',
        { targetRoom: roomCode, roomState: 'HERO_SELECT', canReconnect: false },
        { can_reconnect: false },
      );
      return;
    }

    if (session.roomCode) {
      this.detachSessionExplicitly(session, 'switch_to_join_room');
    }

    const freeSlot = this.allocateBalancedSlot(room);
    if (freeSlot === null) {
      this.rejectWithLog(
        session,
        MsgType.JOIN_ROOM_REQ,
        payload.length,
        'ROOM_FULL',
        `Room ${roomCode} (${room.mode}) is full`,
        { targetRoom: roomCode, mode: room.mode, maxPlayers: room.maxPlayers },
      );
      return;
    }

    const playerId = session.authenticatedAccount ?? this.resolveUniquePlayerIdForRoom(room, req.player_id);
    this.reclaimStaleSameIpLobbyGhosts(
      playerId,
      session.clientIp,
      session,
      room.roomCode,
    );

    const team: TeamId = freeSlot < room.teamSize ? 1 : 2;
    const nickname = sanitizeNickname(
      req.nickname,
      this.social.resolveNickname(playerId) || `Player-${playerId.slice(-4)}`,
    );

    room.joinSeqCounter += 1;
    room.lastActivityAtMs = nowMs;
    let initHeroId = sanitizeValidHeroId(req.hero_id, 0);
    let initSkinId = sanitizeSkinId(req.skin_id, 0);
    if (room.aram || this.isHeroTakenOnTeam(room, team, initHeroId, playerId)) {
      initHeroId = 0;
      initSkinId = 0;
    }
    const player: RoomPlayer = {
      slot: freeSlot,
      team,
      playerId,
      account: session.authenticatedAccount,
      nickname,
      isAi: false,
      aiDifficulty: 0,
      heroId: initHeroId,
      skinId: initSkinId,
      summonerSkillId: sanitizeNonNegInt(req.summoner_skill_id, 101),
      summonerSkill2: sanitizeNonNegInt(req.summoner_skill_2, 0),
      stoneIds: normalizeStoneIds(req.stone_ids),
      ready: false,
      loaded: false,
      connected: true,
      leftExplicitly: false,
      joinedOrder: room.joinSeqCounter,
      disconnectedAtMs: null,
      disconnectGraceDeadlineMs: null,
      lobbyGraceTimer: null,
      lastClientIp: session.clientIp,
      clientVersion: { clientBuild, hotfixVersion: session.hotfixVersion },
      autoAiHosted: false,
      pendingAutoAiRestore: false,
      voteExcluded: false,
      pendingVoteActiveRestore: false,
      session,
    };

    room.slots.set(freeSlot, player);
    this.ensureAramPlayer(room, player);
    session.roomCode = room.roomCode;
    session.playerId = playerId;

    logger.info('ROOM', 'room_joined', {
      roomCode: room.roomCode,
      mode: room.mode,
      mapId: room.mapId,
      playerId,
      nickname,
      slot: freeSlot,
      team,
      humans: this.countHumans(room),
      maxPlayers: room.maxPlayers,
      sessionId: session.sessionId,
      ip: session.clientIp,
    });

    const resp: JoinRoomResp = {
      ok: true,
      room_code: room.roomCode,
      player_id: playerId,
      slot: freeSlot,
      player_num_id: freeSlot + 1,
      team,
      reconnected: false,
      ...this.voiceCredentials(room, player),
      room: this.buildRoomSnapshot(room),
    };
    session.sendJson(MsgType.JOIN_ROOM_RESP, resp);
    this.broadcastRoomState(room);
  }

  private handleLeaveRoom(session: ClientSession, payloadBytes: number): void {
    const prevRoomCode = session.roomCode;
    if (!prevRoomCode) {
      this.rejectWithLog(
        session,
        MsgType.LEAVE_ROOM_REQ,
        payloadBytes,
        'NOT_IN_ROOM',
        'Current session is not in any room',
      );
      return;
    }
    if (this.replayRunner.hasVirtualRoom(prevRoomCode)) {
      this.replayRunner.handleVirtualLeave(session);
      return;
    }
    const room = this.rooms.get(prevRoomCode);
    if (room && (room.state === 'BP_DRAFT' || (room.state === 'LOBBY' && room.heroSelectLocked))) {
      session.sendError('HERO_SELECT_LOCKED', '选人阶段不可退出', MsgType.LEAVE_ROOM_REQ);
      return;
    }
    this.detachSessionExplicitly(session, 'explicit_leave');
    const resp: LeaveRoomResp = { ok: true, room_code: prevRoomCode };
    session.sendJson(MsgType.LEAVE_ROOM_RESP, resp);
  }

  private handleSwitchTeam(session: ClientSession, payload: Buffer): void {
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.SWITCH_TEAM_REQ,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;
    if (room.state !== 'LOBBY' || room.heroSelectLocked) {
      this.rejectWithLog(
        session,
        MsgType.SWITCH_TEAM_REQ,
        payload.length,
        'INVALID_ROOM_STATE',
        'Cannot switch team after match has started',
        { roomState: room.state },
      );
      return;
    }

    const req = parseJsonPayload<SwitchTeamReq>(payload);

    let targetSlot: number | null = null;
    if (req.target_slot !== undefined) {
      if (
        !Number.isInteger(req.target_slot) ||
        req.target_slot < 0 ||
        req.target_slot >= room.maxPlayers
      ) {
        this.rejectWithLog(
          session,
          MsgType.SWITCH_TEAM_REQ,
          payload.length,
          'INVALID_SLOT',
          `Slot must be between 0 and ${room.maxPlayers - 1}`,
          { targetSlot: String(req.target_slot) },
        );
        return;
      }
      if (req.target_slot === player.slot) {
        this.broadcastRoomState(room);
        return;
      }
      if (room.slots.has(req.target_slot)) {
        this.rejectWithLog(
          session,
          MsgType.SWITCH_TEAM_REQ,
          payload.length,
          'SLOT_OCCUPIED',
          `Slot ${req.target_slot} is already occupied`,
          { targetSlot: req.target_slot },
        );
        return;
      }
      targetSlot = req.target_slot;
    } else {
      const desiredTeam: TeamId =
        req.target_team === 1 || req.target_team === 2
          ? req.target_team
          : player.team === 1
            ? 2
            : 1;
      targetSlot = this.findFirstFreeSlotInTeam(room, desiredTeam);
      if (targetSlot === null) {
        this.rejectWithLog(
          session,
          MsgType.SWITCH_TEAM_REQ,
          payload.length,
          'TEAM_FULL',
          `Team ${desiredTeam} has no free slots`,
          { desiredTeam },
        );
        return;
      }
    }

    const fromSlot = player.slot;
    const fromTeam = player.team;

    room.slots.delete(player.slot);
    player.slot = targetSlot;
    player.team = targetSlot < room.teamSize ? 1 : 2;
    if (this.isHeroTakenOnTeam(room, player.team, player.heroId, player.playerId)) {
      player.heroId = 0;
      player.skinId = 0;
      player.ready = false;
    }
    room.slots.set(targetSlot, player);
    this.syncVoiceRoom(room);
    this.ensureAramPlayer(room, player);
    room.lastActivityAtMs = Date.now();

    logger.info('ROOM', 'team_switched', {
      roomCode: room.roomCode,
      playerId: player.playerId,
      nickname: player.nickname,
      fromSlot,
      toSlot: player.slot,
      fromTeam,
      toTeam: player.team,
    });

    this.broadcastRoomState(room);
  }

  private handleKickPlayer(session: ClientSession, payload: Buffer): void {
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.KICK_PLAYER_REQ,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;
    if (room.state !== 'LOBBY') {
      this.rejectWithLog(
        session,
        MsgType.KICK_PLAYER_REQ,
        payload.length,
        'INVALID_ROOM_STATE',
        '只能在房间或选人阶段移出玩家',
        { roomState: room.state },
      );
      return;
    }
    if (room.hostPlayerId !== player.playerId) {
      this.rejectWithLog(
        session,
        MsgType.KICK_PLAYER_REQ,
        payload.length,
        'NOT_HOST',
        '只有房主可以移出玩家',
        { hostPlayerId: room.hostPlayerId },
      );
      return;
    }

    if (room.clone?.phase === 2) {
      session.sendError('HERO_SELECT_LOCKED', '克隆阵容已锁定', MsgType.KICK_PLAYER_REQ);
      return;
    }
    const req = parseJsonPayload<KickPlayerReq>(payload);
    const hasTargetSlot = req.target_slot !== undefined;
    const rawTargetPlayerId =
      typeof req.target_player_id === 'string'
        ? req.target_player_id.trim()
        : '';
    const hasTargetPlayerId = rawTargetPlayerId.length > 0;

    if (!hasTargetSlot && !hasTargetPlayerId) {
      this.rejectWithLog(
        session,
        MsgType.KICK_PLAYER_REQ,
        payload.length,
        'BAD_KICK_ARGS',
        '必须指定 target_slot 或 target_player_id',
      );
      return;
    }

    if (
      hasTargetSlot &&
      (typeof req.target_slot !== 'number' ||
        !Number.isInteger(req.target_slot) ||
        req.target_slot < 0 ||
        req.target_slot >= room.maxPlayers)
    ) {
      this.rejectWithLog(
        session,
        MsgType.KICK_PLAYER_REQ,
        payload.length,
        'INVALID_SLOT',
        `Slot must be between 0 and ${room.maxPlayers - 1}`,
        { targetSlot: String(req.target_slot) },
      );
      return;
    }

    let targetPlayer: RoomPlayer | undefined;
    if (hasTargetPlayerId) {
      for (const candidate of room.slots.values()) {
        if (candidate.playerId === rawTargetPlayerId) {
          targetPlayer = candidate;
          break;
        }
      }
    } else if (hasTargetSlot) {
      targetPlayer = room.slots.get(req.target_slot!);
    }

    if (!targetPlayer) {
      this.rejectWithLog(
        session,
        MsgType.KICK_PLAYER_REQ,
        payload.length,
        'PLAYER_NOT_FOUND',
        '目标玩家不在房间内',
        {
          ...(hasTargetSlot ? { targetSlot: req.target_slot } : {}),
          ...(hasTargetPlayerId
            ? { targetPlayerId: sanitizeLogString(rawTargetPlayerId, 64) }
            : {}),
        },
      );
      return;
    }

    if (targetPlayer.isAi) {
      this.rejectWithLog(
        session,
        MsgType.KICK_PLAYER_REQ,
        payload.length,
        'CANNOT_KICK_AI',
        '无法移出 AI 槽位',
        { targetSlot: targetPlayer.slot },
      );
      return;
    }

    if (
      targetPlayer.playerId === player.playerId ||
      targetPlayer.playerId === room.hostPlayerId
    ) {
      this.rejectWithLog(
        session,
        MsgType.KICK_PLAYER_REQ,
        payload.length,
        'CANNOT_KICK_SELF',
        '房主不能移出自己',
        { targetSlot: targetPlayer.slot },
      );
      return;
    }

    const wasConnected = targetPlayer.connected;
    this.clearPlayerLobbyGraceTimer(targetPlayer);
    if (targetPlayer.session) {
      const kickedSession = targetPlayer.session;
      targetPlayer.session = null;
      kickedSession.roomCode = null;
      kickedSession.playerId = null;
      kickedSession.sendError('KICKED_BY_HOST', '您已被房主移出房间', undefined, { room_code: room.roomCode });
      const leaveNotice: LeaveRoomResp = {
        ok: true,
        room_code: room.roomCode,
      };
      kickedSession.sendJson(MsgType.LEAVE_ROOM_RESP, leaveNotice);
    }
    targetPlayer.connected = false;
    room.slots.delete(targetPlayer.slot);
    this.voiceRelay.removePlayer(targetPlayer.playerId, room.roomCode);
    room.lastActivityAtMs = Date.now();

    logger.info('ROOM', 'player_kicked_by_host', {
      roomCode: room.roomCode,
      hostId: player.playerId,
      kickedPlayerId: targetPlayer.playerId,
      kickedNickname: targetPlayer.nickname,
      kickedSlot: targetPlayer.slot,
      kickedTeam: targetPlayer.team,
      wasConnected,
      remainingHumans: this.countHumans(room),
    });

    if (!this.tryAdvanceClone(room)) this.broadcastRoomState(room);
  }

  private drawAramHero(room: Room, aram: AramRuntimeState, state: AramPlayerState): VerifiedBotHeroEntry {
    const used = new Set<number>();
    for (const p of room.slots.values()) used.add(p.heroId);
    for (const bench of Object.values(aram.benches)) {
      for (const hero of bench) used.add(hero.hero_id);
    }
    const available = REAL_BOT_HERO_ROSTER.filter(h => !used.has(h.heroId));
    const unseen = available.filter(h => !state.history.has(h.heroId));
    const pool = unseen.length > 0 ? unseen : available;
    // At most 10 occupied slots and 24 benched heroes out of 73.
    const hero = pool[crypto.randomInt(pool.length)]!;
    state.history.add(hero.heroId);
    return hero;
  }

  private ensureAramPlayer(room: Room, player: RoomPlayer): void {
    const aram = room.aram;
    if (!aram || player.isAi) return;
    let state = aram.byPlayer.get(player.playerId);
    if (!state) {
      const granted = crypto.randomInt(1, 3);
      state = { granted, left: granted, history: new Set() };
      aram.byPlayer.set(player.playerId, state);
    }
    if (player.heroId <= 0) {
      const hero = this.drawAramHero(room, aram, state);
      player.heroId = hero.heroId;
      player.skinId = hero.defaultSkinId;
    }
  }

  private buildAramStateView(room: Room, aram: AramRuntimeState): AramStateView {
    const view: AramStateView = {
      active: room.state === 'LOBBY',
      blue_bench: aram.benches[1],
      red_bench: aram.benches[2],
      rerolls_left_by_slot: {},
      rerolls_granted_by_slot: {},
    };
    for (const p of room.slots.values()) {
      if (p.isAi) continue;
      const state = aram.byPlayer.get(p.playerId)!;
      view.rerolls_left_by_slot[p.slot] = state.left;
      view.rerolls_granted_by_slot[p.slot] = state.granted;
    }
    return view;
  }

  private handleAramAction(session: ClientSession, payload: Buffer): void {
    const opcode = MsgType.ARAM_ACTION_REQ;
    const ctx = this.requireBoundPlayer(session, opcode, payload.length);
    if (!ctx) return;
    const { room, player } = ctx;
    if (room.state !== 'LOBBY') {
      this.rejectWithLog(session, opcode, payload.length, 'INVALID_ROOM_STATE', '仅在房间大厅可更换英雄');
      return;
    }
    const aram = room.aram;
    if (!aram) {
      this.rejectWithLog(session, opcode, payload.length, 'UNSUPPORTED_MODE', '仅大乱斗和无限乱斗支持摇骰子和备选池');
      return;
    }

    const req = parseJsonPayload<AramActionReq>(payload);
    const bench = aram.benches[player.team];
    const previous = REAL_BOT_HERO_BY_ID.get(player.heroId)!;
    let next: VerifiedBotHeroEntry;
    if (req.action === 'reroll') {
      const state = aram.byPlayer.get(player.playerId)!;
      if (state.left <= 0) {
        this.rejectWithLog(session, opcode, payload.length, 'NO_REROLLS_LEFT', '本局骰子已用完');
        return;
      }
      next = this.drawAramHero(room, aram, state);
      state.left--;
    } else if (req.action === 'pick_bench') {
      const index = bench.findIndex(h => h.hero_id === req.hero_id);
      if (index < 0) {
        this.rejectWithLog(session, opcode, payload.length, 'HERO_NOT_ON_BENCH', '本队备选池中没有该英雄');
        return;
      }
      next = REAL_BOT_HERO_BY_ID.get(bench[index]!.hero_id)!;
      bench.splice(index, 1);
    } else {
      this.rejectWithLog(session, opcode, payload.length, 'INVALID_ACTION', '未知乱斗操作');
      return;
    }

    if (!bench.some(h => h.hero_id === previous.heroId)) {
      bench.push({
        hero_id: previous.heroId,
        skin_id: previous.defaultSkinId,
        dropped_by_slot: player.slot,
      });
      if (bench.length > 12) bench.shift();
    }
    player.heroId = next.heroId;
    player.skinId = next.defaultSkinId;
    player.ready = false;
    room.lastActivityAtMs = Date.now();
    this.broadcastRoomState(room);
  }

  private handleSelectHero(session: ClientSession, payload: Buffer): void {
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.SELECT_HERO_REQ,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;
    if (room.state === 'BP_DRAFT') {
      const req = parseJsonPayload<SelectHeroReq>(payload);
      const bp = room.bpState;
      if (!bp) {
        return;
      }
      if (bp.stage === 'ADJUST' && req.skin_id !== undefined && player.heroId > 0) {
        player.skinId = sanitizeSkinId(req.skin_id, player.skinId);
        if (player.skinId <= 0) {
          player.skinId = defaultSkinIdForHero(player.heroId);
        }
      }
      if (req.summoner_skill_id !== undefined) {
        player.summonerSkillId = sanitizeNonNegInt(
          req.summoner_skill_id,
          player.summonerSkillId,
        );
      }
      if (req.stone_ids !== undefined) {
        player.stoneIds = normalizeStoneIds(req.stone_ids, player.stoneIds);
      }
      if (req.nickname !== undefined) {
        player.nickname = sanitizeNickname(req.nickname, player.nickname);
      }
      room.lastActivityAtMs = Date.now();
      this.broadcastRoomState(room);
      return;
    }
    if (room.state !== 'LOBBY') {
      this.rejectWithLog(
        session,
        MsgType.SELECT_HERO_REQ,
        payload.length,
        'INVALID_ROOM_STATE',
        'Cannot modify hero selection after match start',
        { roomState: room.state },
      );
      return;
    }

    const prevHero = player.heroId;
    const prevSkin = player.skinId;
    const prevSum1 = player.summonerSkillId;
    const prevSum2 = player.summonerSkill2;
    const prevReady = player.ready;

    const req = parseJsonPayload<SelectHeroReq>(payload);
    const isHost = player.playerId === room.hostPlayerId;
    if (isHost && room.heroSelectLocked && req.summoner_skill_2 !== undefined && req.summoner_skill_2 !== 1) {
      session.sendError('HERO_SELECT_LOCKED', '选人阶段不可退回等待房间', MsgType.SELECT_HERO_REQ);
      return;
    }
    const adjusting = room.clone?.phase === 2;
    // An in-flight vote or cosmetic echo must never confirm the second barrier.
    if (req.clone_phase === 2 && !adjusting) return;
    if (adjusting && (req.clone_phase !== 2 || req.hero_id !== player.heroId)) return;
    if (room.clone && Date.now() >= room.clone.deadlineMs) {
      this.tryAdvanceClone(room, true);
      return;
    }
    let candidateHeroId = player.heroId;
    if (!adjusting && !room.aram && req.hero_id !== undefined) {
      candidateHeroId = sanitizeNonNegInt(req.hero_id, player.heroId);
      if (candidateHeroId > 0 && !REAL_BOT_HERO_BY_ID.has(candidateHeroId)) {
        this.rejectWithLog(
          session,
          MsgType.SELECT_HERO_REQ,
          payload.length,
          'INVALID_HERO_ID',
          `Invalid hero_id ${candidateHeroId}`,
          { heroId: candidateHeroId },
        );
        return;
      }
      // Clone mode (mapId === 1914) explicitly allows duplicate heroes on the same team.
      if (this.isHeroTakenOnTeam(room, player.team, candidateHeroId, player.playerId)) {
        const conflict = this.findTeamHeroConflict(
          room,
          player.team,
          candidateHeroId,
          player.playerId,
        );
        this.rejectWithLog(
          session,
          MsgType.SELECT_HERO_REQ,
          payload.length,
          'HERO_ALREADY_PICKED',
          '队友已选择该英雄，请更换其他英雄',
          {
            team: player.team,
            heroId: candidateHeroId,
            conflictSlot: conflict?.slot ?? -1,
            conflictPlayerId: conflict?.playerId ?? '',
          },
        );
        return;
      }
      player.heroId = candidateHeroId;
    }
    if (req.skin_id !== undefined) {
      const skin = sanitizeSkinId(req.skin_id, player.skinId);
      const hero = REAL_BOT_HERO_BY_ID.get(player.heroId);
      if ((!room.aram && !adjusting) || skin === 0 || skin === hero?.defaultSkinId || hero?.nonDefaultSkins.includes(skin)) {
        player.skinId = skin;
      }
    }
    // P2-1: Normalize skinId=0 to the hero's real default skin when a valid hero is picked
    if (player.heroId > 0 && player.skinId <= 0) {
      player.skinId = defaultSkinIdForHero(player.heroId);
    }
    if (req.summoner_skill_id !== undefined) {
      player.summonerSkillId = sanitizeNonNegInt(
        req.summoner_skill_id,
        player.summonerSkillId,
      );
    }
    if (!adjusting && req.summoner_skill_2 !== undefined) {
      player.summonerSkill2 = sanitizeNonNegInt(
        req.summoner_skill_2,
        player.summonerSkill2,
      );
      if (isHost && player.summonerSkill2 === 1 && !room.heroSelectLocked) {
        room.heroSelectLocked = true;
        room.heroSelectLockedAtMs = Date.now();
        for (const slot of room.slots.values()) this.clearPlayerLobbyGraceTimer(slot);
        if (room.mapId === 1914) this.beginCloneVote(room, req.fill_ai !== false);
      }
    }
    if (req.stone_ids !== undefined) {
      player.stoneIds = normalizeStoneIds(req.stone_ids, player.stoneIds);
    }
    if (req.nickname !== undefined) {
      player.nickname = sanitizeNickname(req.nickname, player.nickname);
    }
    if (typeof req.ready === 'boolean' && (!room.clone || player.summonerSkill2 === 1)) {
      player.ready = req.ready;
    }

    const nowMs = Date.now();
    room.lastActivityAtMs = nowMs;

    const readyChanged = player.ready !== prevReady;
    const stageSignalChanged = player.summonerSkill2 !== prevSum2;
    const selectionChanged =
      player.heroId !== prevHero ||
      player.skinId !== prevSkin ||
      player.summonerSkillId !== prevSum1;

    if (
      readyChanged ||
      stageSignalChanged ||
      (selectionChanged &&
        nowMs - session.lastHeroSelectLogMs >= HERO_BROWSE_LOG_THROTTLE_MS)
    ) {
      session.lastHeroSelectLogMs = nowMs;
      let readyHumans = 0;
      let totalHumans = 0;
      for (const p of room.slots.values()) {
        if (!p.isAi) {
          totalHumans += 1;
          if (p.connected && p.ready) {
            readyHumans += 1;
          }
        }
      }
      const eventName = readyChanged
        ? player.ready
          ? 'hero_locked'
          : 'hero_unlocked'
        : stageSignalChanged
          ? 'hero_select_stage'
          : 'hero_selected';
      logger.info('ROOM', eventName, {
        roomCode: room.roomCode,
        playerId: player.playerId,
        nickname: player.nickname,
        slot: player.slot,
        team: player.team,
        heroId: player.heroId,
        skinId: player.skinId,
        sumSkill1: player.summonerSkillId,
        stageSignal: player.summonerSkill2,
        ready: player.ready,
        readyProgress: `${readyHumans}/${totalHumans}`,
      });
    }

    if (!this.tryAdvanceClone(room)) this.broadcastRoomState(room);
  }

  private beginCloneVote(room: Room, fillAi: boolean, seed = crypto.randomInt(1, 0x100000000)): void {
    // Lobby readiness (including the host's implicit ready) is not a vote.
    for (const p of room.slots.values()) p.ready = false;
    this.armClonePhase(room, 1, fillAi, seed);
  }

  private armClonePhase(room: Room, phase: 1 | 2, fillAi: boolean, randomSeed: number): void {
    this.clearClonePhase(room);
    const duration = phase === 1 ? CLONE_VOTE_MS : CLONE_ADJUST_MS;
    const deadlineMs = Date.now() + duration;
    const timer = setTimeout(() => {
      if (room.clone?.timer === timer) this.tryAdvanceClone(room, true);
    }, duration);
    timer.unref();
    room.clone = { phase, deadlineMs, timer, fillAi, randomSeed };
  }

  private clearClonePhase(room: Room): void {
    if (room.clone) clearTimeout(room.clone.timer);
    room.clone = null;
  }

  private tryAdvanceClone(room: Room, expired = false): boolean {
    const clone = room.clone;
    if (!clone || this.shuttingDown || room.state !== 'LOBBY') return false;
    // An expired barrier waits for rejoin or the existing abandonment TTL.
    // Both rejoin paths acknowledge the socket before advancing the phase.
    if (this.countConnectedHumans(room) === 0) return false;
    if (!expired && Date.now() < clone.deadlineMs) {
      for (const p of room.slots.values()) {
        if (p.isAi || p.leftExplicitly || !p.connected) continue;
        if (!p.ready) return false;
      }
    }
    this.clearClonePhase(room);
    if (clone.phase === 1) this.prepareMatch(room, clone.fillAi, clone.randomSeed);
    else this.launchPreparedMatch(room, clone.fillAi, clone.randomSeed);
    return true;
  }

  private handleRoomChat(session: ClientSession, payload: Buffer): void {
    if (
      session.roomCode &&
      this.replayRunner.hasVirtualRoom(session.roomCode)
    ) {
      return;
    }
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.ROOM_CHAT_REQ,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;

    const req = parseJsonPayload<RoomChatReq>(payload);
    const rawLen = typeof req.text === 'string' ? req.text.trim().length : 0;
    const text = filterSensitiveText(sanitizeChatText(req.text));
    if (text.length === 0) {
      this.rejectWithLog(
        session,
        MsgType.ROOM_CHAT_REQ,
        payload.length,
        'EMPTY_CHAT',
        'Chat message cannot be empty',
      );
      return;
    }

    const scope: ChatScope =
      req.scope === 'battle_team' ||
      req.scope === 'battle_all' ||
      req.scope === 'room'
        ? req.scope
        : 'room';
    const quickId = sanitizePositiveInt(req.quick_id, 0, 9999);
    const fallbackHeroId =
      player.heroId > 0 && player.heroId <= 9999 ? player.heroId : 0;
    const resolvedHeroId = sanitizePositiveInt(
      req.hero_id,
      fallbackHeroId,
      9999,
    );

    const nowMs = Date.now();
    const recent = session.chatTimestampsMs.filter(
      (ts) => nowMs - ts < CHAT_RATE_WINDOW_MS,
    );
    if (recent.length >= CHAT_RATE_LIMIT) {
      session.chatTimestampsMs = recent;
      this.rejectWithLog(
        session,
        MsgType.ROOM_CHAT_REQ,
        payload.length,
        'CHAT_RATE_LIMITED',
        'Too many chat messages; please wait a moment',
        { recentCount: recent.length, windowMs: CHAT_RATE_WINDOW_MS, scope },
      );
      return;
    }
    recent.push(nowMs);
    session.chatTimestampsMs = recent;
    room.lastActivityAtMs = nowMs;

    if (
      room.state === 'LOBBY' &&
      !room.heroSelectLocked && scope === 'room' &&
      text.startsWith('!') &&
      this.replayRunner.tryHandleLobbyChatCommand(
        session,
        room.roomCode,
        room.hostPlayerId === player.playerId,
        this.countHumans(room),
        room.clientBuild > 0 ? room.clientBuild : this.config.minClientBuild,
        room.dataHash,
        player.playerId,
        player.nickname,
        text,
      )
    ) {
      return;
    }

    const charCount = Array.from(text).length;
    const utf8Bytes = Buffer.byteLength(text, 'utf8');
    // Strictly log sender & size metadata only — NEVER log chat message plaintext
    logger.info('ROOM', 'room_chat', {
      roomCode: room.roomCode,
      state: room.state,
      scope,
      quickId,
      heroId: resolvedHeroId,
      senderId: player.playerId,
      senderName: player.nickname,
      slot: player.slot,
      team: player.team,
      chars: charCount,
      bytes: utf8Bytes,
      truncated: rawLen > text.length,
    });

    const broadcast: RoomChatBroadcastPayload = {
      room_code: room.roomCode,
      sender_id: player.playerId,
      sender_name: player.nickname,
      slot: player.slot,
      team: player.team,
      text,
      server_ts: nowMs,
      scope,
      ...(quickId > 0 ? { quick_id: quickId } : {}),
      ...(resolvedHeroId > 0 ? { hero_id: resolvedHeroId } : {}),
    };

    if (scope === 'battle_team') {
      this.broadcastJsonToTeam(
        room,
        player.team,
        MsgType.ROOM_CHAT_BROADCAST,
        broadcast,
      );
    } else {
      this.broadcastJsonToRoom(room, MsgType.ROOM_CHAT_BROADCAST, broadcast);
    }
  }

  private handleStartMatch(session: ClientSession, payload: Buffer): void {
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.START_MATCH_REQ,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;
    if (room.state === 'BP_DRAFT') {
      if (room.hostPlayerId !== player.playerId) {
        this.rejectWithLog(
          session,
          MsgType.START_MATCH_REQ,
          payload.length,
          'NOT_HOST',
          'Only the room host can start the match',
          { hostPlayerId: room.hostPlayerId },
        );
        return;
      }
      if (!room.bpState || room.bpState.stage !== 'ADJUST') {
        this.rejectWithLog(
          session,
          MsgType.START_MATCH_REQ,
          payload.length,
          'INVALID_ROOM_STATE',
          'BP 征召尚未完成，请等待禁选结束后开战',
          { roomState: room.state, bpStage: room.bpState?.stage ?? 'none' },
        );
        return;
      }
      this.launchMatchFromBp(room);
      return;
    }
    if (room.state !== 'LOBBY') {
      this.rejectWithLog(
        session,
        MsgType.START_MATCH_REQ,
        payload.length,
        'INVALID_ROOM_STATE',
        `Room is already in ${room.state}`,
        { roomState: room.state },
      );
      return;
    }
    if (room.hostPlayerId !== player.playerId) {
      this.rejectWithLog(
        session,
        MsgType.START_MATCH_REQ,
        payload.length,
        'NOT_HOST',
        'Only the room host can start the match',
        { hostPlayerId: room.hostPlayerId },
      );
      return;
    }

    // Neither a host force-start nor an old automatic start can skip a barrier.
    if (room.clone) return;
    const checkNowMs = Date.now();
    let maxReconnectRemainMs = 0;
    let reconnectingSlot = -1;
    let reconnectingPlayerId = '';
    for (const p of room.slots.values()) {
      if (
        !p.isAi &&
        !p.connected &&
        p.disconnectGraceDeadlineMs !== null &&
        checkNowMs < p.disconnectGraceDeadlineMs
      ) {
        const remainMs = p.disconnectGraceDeadlineMs - checkNowMs;
        if (remainMs > maxReconnectRemainMs) {
          maxReconnectRemainMs = remainMs;
          reconnectingSlot = p.slot;
          reconnectingPlayerId = p.playerId;
        }
      }
    }
    if (maxReconnectRemainMs > 0) {
      const remainSec = Math.max(1, Math.ceil(maxReconnectRemainMs / 1000));
      this.rejectWithLog(
        session,
        MsgType.START_MATCH_REQ,
        payload.length,
        'PLAYER_RECONNECTING',
        `队友网络闪断重连中（剩余 ${remainSec} 秒），请稍候或手动移出后再开局`,
        {
          reconnectingSlot,
          reconnectingPlayerId,
          remainSec,
        },
      );
      return;
    }

    const req = parseJsonPayload<StartMatchReq>(payload);
    if (req.map_id !== undefined) {
      const mapId = sanitizeMapIdForMode(room.mode, req.map_id, room.mapId);
      if (mapId !== room.mapId && (room.ranked || room.logicEngineVer === 2 || room.aram || isAramMap(mapId))) {
        session.sendError('NAV_GEOM_MISMATCH', '地图已变更，请按新地图重新建房', MsgType.START_MATCH_REQ);
        return;
      }
      room.mapId = mapId;
    }
    room.mainlandPlayType = MODE_SPECS[room.mode].defaultMainlandPlayType;

    const fillAi = req.fill_ai !== false;
    const randomSeed =
      typeof req.random_seed === 'number' &&
      Number.isInteger(req.random_seed) &&
      req.random_seed > 0 &&
      req.random_seed <= 0xffffffff
        ? req.random_seed >>> 0
        : crypto.randomInt(1, 0x100000000);

    if (room.mapId === 1914) {
      room.heroSelectLocked = true;
      room.heroSelectLockedAtMs = Date.now();
      player.summonerSkill2 = 1;
      for (const slot of room.slots.values()) this.clearPlayerLobbyGraceTimer(slot);
      this.beginCloneVote(room, fillAi, randomSeed);
      this.broadcastRoomState(room);
      return;
    }
    this.prepareMatch(room, fillAi, randomSeed);
  }

  private botSlot(slot: number, team: TeamId, heroId: number, skinId: number, summonerSkillId: number): RoomPlayer {
    return {
      slot,
      team,
      playerId: `ai_slot_${slot}`,
      account: null,
      nickname: `超神人机${slot + 1}号`,
      isAi: true,
      aiDifficulty: 2,
      heroId,
      skinId,
      summonerSkillId,
      summonerSkill2: 0,
      stoneIds: [0, 0, 0, 0, 0, 0],
      ready: true,
      loaded: true,
      connected: true,
      leftExplicitly: false,
      joinedOrder: 1000 + slot,
      disconnectedAtMs: null,
      disconnectGraceDeadlineMs: null,
      lobbyGraceTimer: null,
      lastClientIp: '',
      autoAiHosted: false,
      pendingAutoAiRestore: false,
      voteExcluded: false,
      pendingVoteActiveRestore: false,
      session: null,
    };
  }

  private prepareMatch(room: Room, fillAi: boolean, randomSeed: number): void {
    room.lastActivityAtMs = Date.now();

    // Clear all lobby disconnect grace timers before transitioning to LOADING;
    // Disconnected participants already in selection keep their slot into loading.
    for (const [slot, p] of Array.from(room.slots.entries())) {
      this.clearPlayerLobbyGraceTimer(p);
      if (p.leftExplicitly || (!room.heroSelectLocked && !p.isAi && !p.connected)) {
        room.slots.delete(slot);
      }
    }

    const rng = mulberry32(randomSeed);

    // Track used heroes globally across the entire match AND per team so AI bots avoid duplicates globally first.
    // Stage A-5 [BUG-P1-01]: Also deduplicate same-team human heroes in non-clone / non-ARAM modes
    // (prioritizing ready players & earlier joinedOrder) before bot fill.
    const globalUsedHeroes = new Set<number>();
    if (room.aram) {
      for (const bench of Object.values(room.aram.benches)) {
        for (const hero of bench) globalUsedHeroes.add(hero.hero_id);
      }
    }
    const teamUsedHeroes: Record<TeamId, Set<number>> = {
      1: new Set<number>(),
      2: new Set<number>(),
    };
    const enforceTeamUnique = room.mapId !== 1914;
    const humansOrdered = Array.from(room.slots.values())
      .filter((p) => !p.isAi)
      .sort((a, b) => {
        if (a.ready !== b.ready) return a.ready ? -1 : 1;
        return a.joinedOrder - b.joinedOrder;
      });

    for (const p of room.slots.values()) {
      p.loaded = false;
      p.leftExplicitly = false;
      p.autoAiHosted = false;
      p.pendingAutoAiRestore = false;
      p.voteExcluded = false;
      p.pendingVoteActiveRestore = false;
    }
    for (const p of humansOrdered) {
      if (p.heroId > 0 && !REAL_BOT_HERO_BY_ID.has(p.heroId)) {
        p.heroId = 0;
        p.skinId = 0;
      }
      if (p.heroId > 0) {
        if (enforceTeamUnique && teamUsedHeroes[p.team].has(p.heroId)) {
          p.heroId = 0;
          p.skinId = 0;
        } else {
          globalUsedHeroes.add(p.heroId);
          teamUsedHeroes[p.team].add(p.heroId);
        }
      }
    }

    const pickDeterministicBotHeroAndSkin = (
      team: TeamId,
    ): { heroId: number; skinId: number } => {
      let candidates: readonly VerifiedBotHeroEntry[] =
        REAL_BOT_HERO_ROSTER.filter((h) => !globalUsedHeroes.has(h.heroId));
      if (candidates.length === 0) {
        candidates = REAL_BOT_HERO_ROSTER.filter(
          (h) => !teamUsedHeroes[team].has(h.heroId),
        );
      }
      if (candidates.length === 0) {
        candidates = REAL_BOT_HERO_ROSTER;
      }

      const heroIdx = Math.floor(rng() * candidates.length);
      const chosenHero = candidates[heroIdx] ?? REAL_BOT_HERO_ROSTER[0]!;
      globalUsedHeroes.add(chosenHero.heroId);
      teamUsedHeroes[team].add(chosenHero.heroId);

      const skinPool = chosenHero.nonDefaultSkins;
      const skinIdx = Math.floor(rng() * skinPool.length);
      const chosenSkinId = skinPool[skinIdx] ?? chosenHero.defaultSkinId;

      return { heroId: chosenHero.heroId, skinId: chosenSkinId };
    };

    const createAiSlotPlayer = (slot: number, team: TeamId): RoomPlayer => {
      const picked = pickDeterministicBotHeroAndSkin(team);
      return this.botSlot(slot, team, picked.heroId, picked.skinId, pickAiSummonerSkill(rng));
    };

    // Preserve human selections (hero_id, skin_id, stone_ids) verbatim.
    // For 1914 Clone Mode, skip pre-filling unselected humans before majority vote counting.
    // ARAM humans already hold their authoritative lobby picks.
    for (let slot = 0; slot < room.maxPlayers; slot++) {
      const existing = room.slots.get(slot);
      if (existing && !existing.isAi) {
        existing.stoneIds = normalizeStoneIds(existing.stoneIds);
        existing.skinId = sanitizeSkinId(existing.skinId, 0);
        if (existing.heroId === 0 && room.mapId !== 1914) {
          const autoPicked = pickDeterministicBotHeroAndSkin(existing.team);
          existing.heroId = autoPicked.heroId;
          if (existing.skinId === 0) {
            existing.skinId = sanitizeSkinId(autoPicked.skinId, 0);
          }
        }
      }
    }

    // Deterministically populate all remaining empty slots with real V55 AI bots
    if (fillAi) {
      for (let slot = 0; slot < room.maxPlayers; slot++) {
        if (!room.slots.has(slot)) {
          const team: TeamId = slot < room.teamSize ? 1 : 2;
          room.slots.set(slot, createAiSlotPlayer(slot, team));
        }
      }
    } else {
      // When fillAi is false and a team has 0 players, authoritatively inject 1 guard AI on that team
      for (const team of [1, 2] as const) {
        let teamCount = 0;
        for (const p of room.slots.values()) {
          if (p.team === team) {
            teamCount += 1;
          }
        }
        if (teamCount === 0) {
          const guardSlot = team === 1 ? 0 : room.teamSize;
          room.slots.set(guardSlot, createAiSlotPlayer(guardSlot, team));
        }
      }
    }

    // For 1914 克隆模式 (Clone Mode), align all human and AI slots on each team to deterministic
    // majority vote among explicit human picks (heroId > 0), falling back to the team's first random hero.
    if (room.mapId === 1914) {
      const resolveTeamCloneHero = (team: TeamId): number => {
        const voteCounts = new Map<number, number>();
        for (let s = 0; s < room.maxPlayers; s++) {
          const p = room.slots.get(s);
          if (!p || p.team !== team || p.isAi || p.heroId <= 0) continue;
          voteCounts.set(p.heroId, (voteCounts.get(p.heroId) ?? 0) + 1);
        }
        if (voteCounts.size > 0) {
          let maxVotes = 0;
          for (const votes of voteCounts.values()) {
            if (votes > maxVotes) {
              maxVotes = votes;
            }
          }
          const topTied: number[] = [];
          for (const [heroId, votes] of voteCounts.entries()) {
            if (votes === maxVotes) {
              topTied.push(heroId);
            }
          }
          if (topTied.length === 1) {
            return topTied[0]!;
          }
          if (topTied.length > 1) {
            const tieSeed =
              ((randomSeed >>> 0) ^ Math.imul(team, 0xc2b2ae35) ^ 0x1914) >>> 0;
            const tieMix = mix32(tieSeed);
            return topTied[tieMix % topTied.length]!;
          }
        }
        for (let s = 0; s < room.maxPlayers; s++) {
          const p = room.slots.get(s);
          if (p && p.team === team && p.heroId > 0) {
            return p.heroId;
          }
        }
        return pickDeterministicBotHeroAndSkin(team).heroId;
      };
      const team1Clone = resolveTeamCloneHero(1);
      const team2Clone = resolveTeamCloneHero(2);
      for (const p of room.slots.values()) {
        const cloneHero = p.team === 1 ? team1Clone : team2Clone;
        const hero = REAL_BOT_HERO_BY_ID.get(cloneHero)!;
        p.heroId = cloneHero;
        if (p.skinId !== hero.defaultSkinId && !hero.nonDefaultSkins.includes(p.skinId)) {
          p.skinId = hero.defaultSkinId;
        }
        if (!p.isAi) {
          p.ready = false;
          p.summonerSkill2 = 1;
        }
      }
      this.armClonePhase(room, 2, fillAi, randomSeed);
      this.broadcastRoomState(room);
      return;
    }
    this.launchPreparedMatch(room, fillAi, randomSeed);
  }

  private launchPreparedMatch(room: Room, fillAi: boolean, randomSeed: number): void {
    const nowMs = Date.now();
    room.lastActivityAtMs = nowMs;
    const matchId = `m_${nowMs}_${room.roomCode}_${crypto.randomBytes(4).toString('hex')}`;
    const roster: MatchRosterEntry[] = [];
    const humanSummaries: string[] = [];
    let humanCount = 0;
    let aiCount = 0;
    for (let slot = 0; slot < room.maxPlayers; slot++) {
      const p = room.slots.get(slot);
      if (p) {
        if (p.isAi) {
          aiCount += 1;
        } else {
          humanCount += 1;
          humanSummaries.push(
            `s${p.slot}:${p.playerId}(${sanitizeLogString(p.nickname, 18)},h${p.heroId}/sk${p.skinId})`,
          );
        }
        roster.push({
          slot: p.slot,
          player_num_id: p.slot + 1,
          team: p.team,
          player_id: p.playerId,
          nickname: p.nickname,
          is_ai: p.isAi,
          ai_difficulty: p.aiDifficulty,
          hero_id: p.heroId,
          skin_id: p.skinId,
          summoner_skill_id: p.summonerSkillId,
          summoner_skill_2: p.summonerSkill2,
          stone_ids: Array.from(p.stoneIds),
        });
      }
    }

    room.state = 'LOADING';
    this.syncVoiceRoom(room);
    this.social.changed();
    room.matchId = matchId;
    room.randomSeed = randomSeed;
    room.loadingStartedAtMs = nowMs;
    room.currentFrame = 0;
    room.nextInputSeq = 0;
    room.pendingInputs = [];
    room.pendingCmdCountBySlot.clear();
    room.frameHistory = [];
    room.frameHistoryBytes = 0;
    room.earliestBufferedFrame = 1;
    room.battleStartedAtMs = null;
    room.frameHashBuckets.clear();
    room.recordedHashHistory.clear();
    room.mustPersistReplay = false;
    room.firstDesyncFrame = null;
    room.desyncReportCount = 0;
    room.reportedDesyncKeys.clear();
    room.desyncDiagRequested = false;
    room.desyncDiagLoggedSlots.clear();
    room.pendingEndMatchVotes.clear();
    room.lastSyncedOkLogFrame = 0;

    const matchInit: MatchInitPayload = {
      room_code: room.roomCode,
      match_id: matchId,
      mode: room.mode,
      map_id: room.mapId,
      ranked: room.ranked,
      mainland_play_type: room.mainlandPlayType,
      random_seed: randomSeed,
      tick_ms: this.config.tickMs,
      load_timeout_ms: this.config.loadTimeoutMs,
      roster,
    };
    room.matchInit = matchInit;

    logger.info('MATCH', 'match_starting', {
      roomCode: room.roomCode,
      matchId,
      mode: room.mode,
      mapId: room.mapId,
      playType: room.mainlandPlayType,
      fillAi,
      randomSeed,
      humans: humanCount,
      ais: aiCount,
      totalRoster: roster.length,
      loadTimeoutMs: this.config.loadTimeoutMs,
      humanPlayers: humanSummaries.join('; '),
    });

    this.broadcastJsonToRoom(room, MsgType.MATCH_INIT, matchInit);

    this.clearLoadTimer(room);
    room.loadTimeoutTimer = setTimeout(() => {
      room.loadTimeoutTimer = null;
      if (this.shuttingDown || room.state !== 'LOADING') {
        return;
      }
      if (this.countNonLeftHumans(room) === 0) {
        this.destroyRoom(room, 'all_humans_left_during_loading');
        return;
      }
      const unloadedDetails: string[] = [];
      let loadedHumans = 0;
      let activeHumans = 0;
      for (const p of room.slots.values()) {
        if (!p.isAi && !p.leftExplicitly) {
          activeHumans += 1;
          if (p.loaded) {
            loadedHumans += 1;
          } else {
            const rtt = p.session ? `${p.session.rttMs}ms` : 'n/a';
            unloadedDetails.push(
              `slot${p.slot}:${p.playerId}(${sanitizeLogString(p.nickname, 24)},conn=${p.connected},rtt=${rtt})`,
            );
          }
        }
      }
      logger.warn('MATCH', 'battle_load_timeout', {
        roomCode: room.roomCode,
        matchId: room.matchId,
        mode: room.mode,
        mapId: room.mapId,
        timeoutMs: this.config.loadTimeoutMs,
        loaded: `${loadedHumans}/${activeHumans}`,
        unloadedCount: unloadedDetails.length,
        unloadedPlayers: unloadedDetails.join('; ') || 'none',
      });
      this.beginBattle(room, true);
      if (this.countConnectedHumans(room) === 0) {
        this.armAbandonTimer(room);
      }
    }, this.config.loadTimeoutMs);
  }

  private handleBattleLoaded(session: ClientSession, payload: Buffer): void {
    if (
      session.roomCode &&
      this.replayRunner.hasVirtualRoom(session.roomCode)
    ) {
      this.replayRunner.handleVirtualBattleLoaded(session, payload);
      return;
    }
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.BATTLE_LOADED,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;

    const req = parseJsonPayload<BattleLoadedReq>(payload);
    if (
      req.match_id !== undefined &&
      (typeof req.match_id !== 'string' ||
        req.match_id.trim().length === 0 ||
        (room.matchId !== null && req.match_id.trim() !== room.matchId))
    ) {
      this.rejectWithLog(
        session,
        MsgType.BATTLE_LOADED,
        payload.length,
        'MATCH_ID_MISMATCH',
        'match_id does not match current active match',
        {
          expectedMatchId: room.matchId,
          gotMatchId:
            typeof req.match_id === 'string'
              ? sanitizeLogString(req.match_id, 64)
              : String(typeof req.match_id),
        },
      );
      return;
    }

    if (room.state === 'IN_BATTLE') {
      if (player.voteExcluded) {
        player.voteExcluded = false;
        player.pendingVoteActiveRestore = true;
      }
      if (!player.loaded) {
        player.loaded = true;
        room.lastActivityAtMs = Date.now();
        const lateMs =
          room.battleStartedAtMs !== null
            ? Date.now() - room.battleStartedAtMs
            : 0;
        logger.info('MATCH', 'battle_loaded_late', {
          roomCode: room.roomCode,
          matchId: room.matchId,
          playerId: player.playerId,
          nickname: player.nickname,
          slot: player.slot,
          lateAfterStartMs: lateMs,
          currentFrame: room.currentFrame,
        });
        this.broadcastRoomState(room);
      }
      return;
    }

    if (room.state !== 'LOADING') {
      this.rejectWithLog(
        session,
        MsgType.BATTLE_LOADED,
        payload.length,
        'INVALID_ROOM_STATE',
        `Cannot report BattleLoaded while room is in ${room.state}`,
        { roomState: room.state },
      );
      return;
    }

    player.loaded = true;
    room.lastActivityAtMs = Date.now();

    let loadedHumans = 0;
    let activeHumans = 0;
    const pendingList: string[] = [];
    for (const p of room.slots.values()) {
      if (!p.isAi && !p.leftExplicitly) {
        activeHumans += 1;
        if (p.loaded) {
          loadedHumans += 1;
        } else {
          pendingList.push(`slot${p.slot}:${p.playerId}`);
        }
      }
    }

    logger.info('MATCH', 'battle_loaded_progress', {
      roomCode: room.roomCode,
      matchId: room.matchId,
      playerId: player.playerId,
      nickname: player.nickname,
      slot: player.slot,
      loadElapsedMs:
        room.loadingStartedAtMs !== null
          ? Date.now() - room.loadingStartedAtMs
          : 0,
      loaded: `${loadedHumans}/${activeHumans}`,
      pendingPlayers: pendingList.length > 0 ? pendingList.join(',') : 'none',
    });

    this.broadcastRoomState(room);

    if (this.areAllActiveHumansLoaded(room)) {
      this.beginBattle(room, false);
    } else {
      this.maybeArmLoadingDisconnectGrace(room);
    }
  }

  private handleReconnect(session: ClientSession, payload: Buffer): void {
    const req = parseJsonPayload<ReconnectReq>(payload);
    if (!this.authorizeRoom(session, req, MsgType.RECONNECT_REQ, payload.length)) return;
    const clientBuild = sanitizeNonNegInt(req.client_build, 0);
    session.clientBuild = clientBuild;
    if (this.config.minClientBuild > 0 && clientBuild < this.config.minClientBuild) {
      this.rejectWithLog(
        session,
        MsgType.RECONNECT_REQ,
        payload.length,
        'VERSION_MISMATCH',
        `安装包版本过旧（当前 v${clientBuild}，需 v${this.config.minClientBuild}），请更新最新包后再联机`,
        { clientBuild, minClientBuild: this.config.minClientBuild },
      );
      return;
    }
    const roomCode =
      typeof req.room_code === 'string' ? req.room_code.trim() : '';
    const playerId =
      typeof req.player_id === 'string' ? req.player_id.trim() : '';

    if (!roomCode || !playerId) {
      this.rejectWithLog(
        session,
        MsgType.RECONNECT_REQ,
        payload.length,
        'BAD_RECONNECT_ARGS',
        'room_code and player_id are required',
      );
      return;
    }
    if (!/^\d{6}$/.test(roomCode) || (!session.authenticatedAccount && !/^[A-Za-z0-9_-]{3,64}$/.test(playerId))) {
      this.rejectWithLog(
        session,
        MsgType.RECONNECT_REQ,
        payload.length,
        'BAD_RECONNECT_ARGS',
        'Invalid room_code (expected 6 digits) or player_id format',
      );
      return;
    }

    if (this.replayRunner.hasVirtualRoom(roomCode)) {
      if (session.roomCode && session.roomCode !== roomCode) {
        this.detachSessionExplicitly(
          session,
          'switch_to_reconnect_virtual_room',
        );
      }
      this.replayRunner.handleVirtualReconnect(session, req);
      return;
    }

    const room = this.rooms.get(roomCode);
    if (!room) {
      // Do NOT record into authFailuresByIp: reconnecting to an already-ended/expired room
      // must never trigger an IP-wide CREATE_ROOM / JOIN_ROOM lockout.
      this.rejectWithLog(
        session,
        MsgType.RECONNECT_REQ,
        payload.length,
        'ROOM_NOT_FOUND',
        `Room ${roomCode} does not exist or has expired`,
        { requestedRoom: roomCode, requestedPlayer: playerId },
      );
      return;
    }

    if (room?.ranked && !this.hasClientCapability(req.capabilities, 'ranked_v1')) {
      session.sendError('VERSION_MISMATCH', '排位需要新版客户端及原版数据，请更新或移除外部 TDR 替换表并重启', MsgType.RECONNECT_REQ);
      return;
    }
    if (!this.checkRoomHotfix(session, room, req, MsgType.RECONNECT_REQ, payload.length)) return;
    session.hotfixVersion = validHotfixVersion(req.hotfix_version);
    if (!this.checkGeometry(session, MsgType.RECONNECT_REQ, req, clientBuild, room)) return;

    if (room.clientBuild > 0 && clientBuild !== room.clientBuild) {
      this.rejectWithLog(
        session,
        MsgType.RECONNECT_REQ,
        payload.length,
        'VERSION_MISMATCH',
        `与房间版本不一致（本机 v${clientBuild}，房间 v${room.clientBuild}），请统一安装包版本`,
        { requestedRoom: roomCode, clientBuild, roomClientBuild: room.clientBuild },
      );
      return;
    }

    const clientDataHash = parseValidDataHash(req.data_hash);
    if (clientDataHash === null) {
      this.rejectWithLog(
        session,
        MsgType.RECONNECT_REQ,
        payload.length,
        'BAD_DATA_HASH',
        'Invalid data_hash format (expected 0-64 hex characters)',
        { requestedRoom: roomCode },
      );
      return;
    }
    if (room.dataHash !== clientDataHash) {
      this.rejectWithLog(
        session,
        MsgType.RECONNECT_REQ,
        payload.length,
        'DATA_HASH_MISMATCH',
        `数据补丁不一致（本机 ${clientDataHash || '原版'}，房间 ${room.dataHash || '原版'}），请同步 data-overlay 后再重连`,
        { requestedRoom: roomCode, clientDataHash, roomDataHash: room.dataHash },
      );
      return;
    }

    const player = this.findReturningPlayer(room, playerId, session.authenticatedAccount);
    if (!player) {
      this.rejectWithLog(
        session,
        MsgType.RECONNECT_REQ,
        payload.length,
        'PLAYER_NOT_FOUND',
        `Player ${playerId} is not registered in room ${roomCode}`,
        { requestedRoom: roomCode, requestedPlayer: playerId },
      );
      return;
    }

    this.resumePlayer(session, room, player, sanitizeNonNegInt(req.last_synced_frame, 0), MsgType.RECONNECT_REQ, payload.length);
  }

  private resumePlayer(session: ClientSession, room: Room, player: RoomPlayer,
                       clientLastFrame: number, opcode: number, bytes: number): void {
    if (room.state === 'IN_BATTLE' && clientLastFrame + 1 < room.earliestBufferedFrame) {
      player.resumeBlocked = true;
      this.rejectWithLog(session, opcode, bytes, 'RECONNECT_HISTORY_EXPIRED',
        '离线过久，历史帧已裁剪，无法恢复本局', undefined,
        { room_code: room.roomCode, match_id: room.matchId });
      return;
    }
    if (session.roomCode && session.roomCode !== room.roomCode) {
      this.detachSessionExplicitly(session, 'switch_to_reconnect_room');
    }

    const wasAutoAi = player.autoAiHosted;
    const offlineMs =
      player.disconnectedAtMs !== null
        ? Date.now() - player.disconnectedAtMs
        : 0;

    this.bindSessionToExistingPlayer(room, player, session, clientLastFrame);
    room.lastActivityAtMs = Date.now();

    logger.info('MATCH', 'player_reconnected', {
      roomCode: room.roomCode,
      matchId: room.matchId,
      state: room.state,
      playerId: player.playerId,
      nickname: player.nickname,
      slot: player.slot,
      team: player.team,
      clientLastFrame,
      serverFrame: room.currentFrame,
      frameGap: Math.max(0, room.currentFrame - clientLastFrame),
      offlineMs,
      wasAutoAi,
      sessionId: session.sessionId,
      ip: session.clientIp,
    });

    const resp: ReconnectResp = {
      ok: true,
      room_code: room.roomCode,
      player_id: player.playerId,
      slot: player.slot,
      player_num_id: player.slot + 1,
      team: player.team,
      state: room.state,
      current_frame: room.currentFrame,
      match_init: room.matchInit,
      ...this.voiceCredentials(room, player),
      room: this.buildRoomSnapshot(room),
    };
    session.sendJson(MsgType.RECONNECT_RESP, resp);
    if (!this.tryAdvanceClone(room)) this.broadcastRoomState(room);
  }

  private handleFrameInput(session: ClientSession, payload: Buffer): void {
    if (
      session.roomCode &&
      this.replayRunner.hasVirtualRoom(session.roomCode)
    ) {
      return;
    }
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.FRAME_INPUT,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;
    if (room.state !== 'IN_BATTLE') {
      return;
    }

    const slotCount = room.pendingCmdCountBySlot.get(player.slot) ?? 0;
    if (slotCount >= this.config.maxCmdsPerPlayerPerTick) {
      session.frameRateLimitDrops += 1;
      const nowMs = Date.now();
      if (
        nowMs - session.lastFrameRateLimitLogMs >=
        FRAME_INPUT_LOG_THROTTLE_MS
      ) {
        logger.warn('PROTO', 'frame_input_rate_limited', {
          sessionId: session.sessionId,
          remoteAddr: session.remoteAddr,
          roomCode: room.roomCode,
          matchId: room.matchId,
          playerId: player.playerId,
          slot: player.slot,
          frame: room.currentFrame,
          maxCmdsPerTick: this.config.maxCmdsPerPlayerPerTick,
          droppedInWindow: session.frameRateLimitDrops,
        });
        session.lastFrameRateLimitLogMs = nowMs;
        session.frameRateLimitDrops = 0;
      }
      session.sendError(
        'RATE_LIMITED',
        `Exceeded ${this.config.maxCmdsPerPlayerPerTick} commands per tick`,
        MsgType.FRAME_INPUT,
      );
      return;
    }

    const decoded = decodeFrameInputPayload(payload);
    if (decoded.rawCmd.length === 0) {
      this.rejectWithLog(
        session,
        MsgType.FRAME_INPUT,
        payload.length,
        'BAD_FRAME_INPUT',
        'MSG_FRAME_INPUT command bytes cannot be empty',
      );
      return;
    }
    if (
      decoded.rawCmd.length >= 4 &&
      decoded.rawCmd.readInt32LE(0) === CMD_EXT_SET_SLOT_VOTE_ACTIVE
    ) {
      logger.warn('PROTO', 'frame_input_spoofed_vote_active_dropped', {
        sessionId: session.sessionId,
        remoteAddr: session.remoteAddr,
        roomCode: room.roomCode,
        matchId: room.matchId,
        playerId: player.playerId,
        slot: player.slot,
        frame: room.currentFrame,
      });
      return;
    }
    if (player.voteExcluded) {
      player.voteExcluded = false;
      player.pendingVoteActiveRestore = true;
    }
    room.pendingCmdCountBySlot.set(player.slot, slotCount + 1);
    room.pendingInputs.push({
      slot: player.slot,
      seq: room.nextInputSeq++,
      rawCmd: decoded.rawCmd,
    });
  }

  private handleReplayReq(session: ClientSession, payload: Buffer): void {
    if (
      session.roomCode &&
      this.replayRunner.hasVirtualRoom(session.roomCode)
    ) {
      this.replayRunner.handleVirtualReplayReq(session, payload);
      return;
    }
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.REPLAY_REQ,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;
    if (room.state === 'LOBBY') {
      this.rejectWithLog(
        session,
        MsgType.REPLAY_REQ,
        payload.length,
        'INVALID_ROOM_STATE',
        'Cannot request frame replay while room is in LOBBY',
      );
      return;
    }
    const { fromFrame, toFrame } = decodeReplayReqPayload(payload);
    if (toFrame > 0 && fromFrame > toFrame) {
      this.rejectWithLog(
        session,
        MsgType.REPLAY_REQ,
        payload.length,
        'BAD_REPLAY_REQ',
        `Invalid replay range: fromFrame (${fromFrame}) > toFrame (${toFrame})`,
      );
      return;
    }
    const writableLength = session.getWritableBufferedBytes();
    if (writableLength > MAX_REPLAY_WRITABLE_BUFFER_BYTES) {
      logger.warn('MATCH', 'replay_throttled_backpressure', {
        roomCode: room.roomCode,
        matchId: room.matchId,
        playerId: player.playerId,
        slot: player.slot,
        reqFrom: fromFrame,
        reqTo: toFrame,
        writableLength,
        limitBytes: MAX_REPLAY_WRITABLE_BUFFER_BYTES,
      });
      return;
    }

    const latest = room.currentFrame;
    const earliest = room.earliestBufferedFrame;
    const effectiveReqFrom = fromFrame > 0 ? fromFrame : 1;
    const start = Math.max(earliest, effectiveReqFrom);
    const end = toFrame === 0 ? latest : Math.min(toFrame, latest);
    const historyClipped = effectiveReqFrom < earliest;

    if (historyClipped) {
      player.resumeBlocked = true;
      const emptyEncoded = encodeReplayRespPayload(
        0,
        latest,
        this.config.maxReplayChunkBytes,
        [],
        1,
        0,
        0,
      );
      const emptyPkt = encodePacket(
        MsgType.REPLAY_RESP,
        emptyEncoded.payload,
        this.config.maxPacketBytes,
      );
      logger.warn('MATCH', 'replay_history_clipped', {
        roomCode: room.roomCode,
        matchId: room.matchId,
        playerId: player.playerId,
        slot: player.slot,
        reqFrom: fromFrame,
        reqTo: toFrame,
        latestFrame: latest,
        earliestBuffered: earliest,
        respBytes: emptyEncoded.payload.length,
      });
      session.sendRaw(emptyPkt);
      return;
    }

    const hasRange =
      latest > 0 && room.frameHistory.length > 0 && start <= end;
    const startIdx = hasRange ? start - earliest : 0;
    const endIdxExclusive = hasRange ? end - earliest + 1 : 0;

    const encoded = encodeReplayRespPayload(
      start,
      latest,
      this.config.maxReplayChunkBytes,
      room.frameHistory,
      this.config.maxReplayFramesPerResp,
      startIdx,
      endIdxExclusive,
    );
    const pkt = encodePacket(
      MsgType.REPLAY_RESP,
      encoded.payload,
      this.config.maxPacketBytes,
    );

    logger.info('MATCH', 'replay_frames_sent', {
      roomCode: room.roomCode,
      matchId: room.matchId,
      playerId: player.playerId,
      slot: player.slot,
      reqFrom: fromFrame,
      reqTo: toFrame,
      sentFrom: start,
      packedFrames: encoded.packedCount,
      latestFrame: latest,
      earliestBuffered: earliest,
      historyClipped,
      hasMore: encoded.hasMore,
      respBytes: encoded.payload.length,
    });

    session.sendRaw(pkt);
  }

  private handleEndMatch(session: ClientSession, payload: Buffer): void {
    if (
      session.roomCode &&
      this.replayRunner.hasVirtualRoom(session.roomCode)
    ) {
      this.replayRunner.handleVirtualEndMatch(session, payload);
      return;
    }
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.END_MATCH_REQ,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;
    if (room.state !== 'IN_BATTLE' && room.state !== 'LOADING') {
      if (room.state === 'LOBBY' && room.lastEndedMatchId !== null) {
        let reqMatchId: string | undefined;
        try {
          const maybeReq = parseJsonPayload<EndMatchReq>(payload);
          if (typeof maybeReq.match_id === 'string') {
            reqMatchId = maybeReq.match_id.trim();
          }
        } catch {
          reqMatchId = undefined;
        }
        const exactMatchId =
          reqMatchId !== undefined &&
          reqMatchId.length > 0 &&
          reqMatchId === room.lastEndedMatchId;
        const recentNoId =
          reqMatchId === undefined &&
          room.lastMatchEndedAtMs !== null &&
          Date.now() - room.lastMatchEndedAtMs <= END_MATCH_IDEMPOTENT_WINDOW_MS;
        if (exactMatchId || recentNoId) {
          logger.info('MATCH', 'end_match_ignored_idempotent', {
            roomCode: room.roomCode,
            lastEndedMatchId: room.lastEndedMatchId,
            playerId: player.playerId,
            slot: player.slot,
            matchedBy: exactMatchId ? 'match_id' : 'recent_window',
          });
          return;
        }
      }
      this.rejectWithLog(
        session,
        MsgType.END_MATCH_REQ,
        payload.length,
        'INVALID_ROOM_STATE',
        'No active match in this room',
        { roomState: room.state },
      );
      return;
    }
    if (room.state === 'LOADING' && room.hostPlayerId !== player.playerId) {
      this.rejectWithLog(
        session,
        MsgType.END_MATCH_REQ,
        payload.length,
        'NOT_HOST',
        'Only the room host can abort a loading match',
        { hostPlayerId: room.hostPlayerId },
      );
      return;
    }
    if (
      room.state === 'IN_BATTLE' &&
      (player.isAi ||
        player.leftExplicitly ||
        !player.connected ||
        player.session !== session)
    ) {
      this.rejectWithLog(
        session,
        MsgType.END_MATCH_REQ,
        payload.length,
        'FORBIDDEN',
        'Only active human players in this match can report settlement',
      );
      return;
    }

    const req = parseJsonPayload<EndMatchReq>(payload);
    if (
      req.match_id !== undefined &&
      (typeof req.match_id !== 'string' ||
        req.match_id.trim().length === 0 ||
        (room.matchId !== null && req.match_id.trim() !== room.matchId))
    ) {
      this.rejectWithLog(
        session,
        MsgType.END_MATCH_REQ,
        payload.length,
        'MATCH_ID_MISMATCH',
        'match_id does not match active match',
        {
          expectedMatchId: room.matchId,
          gotMatchId:
            typeof req.match_id === 'string'
              ? sanitizeLogString(req.match_id, 64)
              : String(typeof req.match_id),
        },
      );
      return;
    }

    const winningTeam = sanitizeNonNegInt(req.winning_team, 0, 2);
    const reason = sanitizeBoundedSingleLine(
      req.reason,
      64,
      192,
      'MATCH_SETTLED',
    );
    const reporterTag = `${player.playerId}(slot${player.slot})`;

    if (room.state === 'IN_BATTLE') {
      if (reason === 'SURRENDER') {
        const losingTeam: TeamId | null =
          winningTeam === 1 ? 2 : winningTeam === 2 ? 1 : null;
        let losingTeamHasHuman = false;
        if (losingTeam !== null) {
          for (const p of room.slots.values()) {
            if (!p.isAi && p.team === losingTeam) {
              losingTeamHasHuman = true;
              break;
            }
          }
        }
        if (losingTeam === null || !losingTeamHasHuman) {
          this.rejectWithLog(
            session,
            MsgType.END_MATCH_REQ,
            payload.length,
            'INVALID_SURRENDER_RESULT',
            'Surrender requires a valid losing team with at least one human player',
            { playerTeam: player.team, gotWinningTeam: winningTeam, losingTeam },
          );
          return;
        }
      }

      if (session.authenticatedAccount === player.playerId &&
          this.accounts.verifyToken(session.authenticatedToken,'bearer').ok)
        this.social.store.report(room, player.slot, player.playerId, req);
      const onlineHumans = this.countConnectedHumans(room);
      if (onlineHumans >= 2 || room.pendingEndMatchVotes.size > 0) {
        room.pendingEndMatchVotes.set(player.slot, {
          winningTeam,
          reason,
          reportedBy: reporterTag,
        });
        let matchingVotes = 0;
        for (const v of room.pendingEndMatchVotes.values()) {
          if (v.winningTeam === winningTeam) {
            matchingVotes += 1;
          }
        }
        if (matchingVotes < 2 || this.social.store.needsOpponent(room, winningTeam)) {
          logger.info('MATCH', 'end_match_vote_pending', {
            roomCode: room.roomCode,
            matchId: room.matchId,
            slot: player.slot,
            winningTeam,
            reason,
            votes: matchingVotes,
            onlineHumans,
          });
          if (room.pendingEndMatchTimer === null) {
            const expectedMatchId = room.matchId;
            room.pendingEndMatchTimer = setTimeout(() => {
              room.pendingEndMatchTimer = null;
              if (
                this.rooms.get(room.roomCode) !== room ||
                room.state !== 'IN_BATTLE' ||
                room.matchId !== expectedMatchId ||
                room.pendingEndMatchVotes.size === 0
              ) {
                return;
              }
              const counts = new Map<number, number>();
              let firstVote: { winningTeam: number; reason: string; reportedBy: string } | null = null;
              for (const v of room.pendingEndMatchVotes.values()) {
                if (!firstVote) firstVote = v;
                counts.set(v.winningTeam, (counts.get(v.winningTeam) ?? 0) + 1);
              }
              if (!firstVote) return;
              let bestWinTeam = firstVote.winningTeam;
              let bestVotes = 0;
              let bestReason = firstVote.reason;
              let bestReporter = firstVote.reportedBy;
              for (const v of room.pendingEndMatchVotes.values()) {
                const c = counts.get(v.winningTeam) ?? 0;
                if (c > bestVotes) {
                  bestVotes = c;
                  bestWinTeam = v.winningTeam;
                  bestReason = v.reason;
                  bestReporter = v.reportedBy;
                }
              }
              if (counts.size > 1) {
                logger.warn('MATCH', 'end_match_vote_conflict', {
                  roomCode: room.roomCode,
                  matchId: room.matchId,
                  distinctTeams: counts.size,
                  chosenWinningTeam: bestWinTeam,
                  chosenVotes: bestVotes,
                  totalVotes: room.pendingEndMatchVotes.size,
                });
              }
              this.finishMatchAndResetToLobby(
                room,
                bestWinTeam,
                bestReason,
                `${bestReporter}(fallback_6s)`,
              );
            }, 6000);
            room.pendingEndMatchTimer.unref();
          }
          return;
        }
      }
    }

    this.finishMatchAndResetToLobby(
      room,
      winningTeam,
      reason,
      reporterTag,
    );
  }

  // ---------------- Lockstep Engine ----------------

  private beginBattle(room: Room, forcedByTimeout: boolean): void {
    if (room.state !== 'LOADING' || !room.matchId) {
      return;
    }
    this.clearLoadTimer(room);

    const nowMs = Date.now();
    const loadDurationMs =
      room.loadingStartedAtMs !== null ? nowMs - room.loadingStartedAtMs : 0;

    room.state = 'IN_BATTLE';
    this.syncVoiceRoom(room);
    this.social.store.begin(room);
    this.opsMetrics.matchesStarted++;
    room.battleStartedAtMs = nowMs;
    room.lastActivityAtMs = nowMs;
    room.currentFrame = 0;
    room.pendingInputs = [];
    room.pendingCmdCountBySlot.clear();
    room.frameHistory = [];
    room.frameHistoryBytes = 0;
    room.earliestBufferedFrame = 1;
    room.frameHashBuckets.clear();
    room.recordedHashHistory.clear();
    room.mustPersistReplay = false;
    room.firstDesyncFrame = null;
    room.desyncReportCount = 0;
    room.reportedDesyncKeys.clear();
    room.desyncDiagRequested = false;
    room.desyncDiagLoggedSlots.clear();
    room.pendingEndMatchVotes.clear();
    room.lastSyncedOkLogFrame = 0;

    logger.info('MATCH', 'battle_started', {
      roomCode: room.roomCode,
      matchId: room.matchId,
      mode: room.mode,
      mapId: room.mapId,
      forcedByTimeout,
      loadDurationMs,
      tickMs: this.config.tickMs,
      connectedHumans: this.countConnectedHumans(room),
      totalHumans: this.countHumans(room),
    });

    const startMsg: BattleStartPayload = {
      room_code: room.roomCode,
      match_id: room.matchId,
      tick_ms: this.config.tickMs,
      start_server_ts: room.battleStartedAtMs,
      forced_by_timeout: forcedByTimeout,
    };
    this.broadcastJsonToRoom(room, MsgType.BATTLE_START, startMsg);

    const exactTickMs = this.config.tickMs === 66 ? (1000 / 15) : this.config.tickMs;
    room.exactTickMs = exactTickMs;
    room.nextTickDeadlinePerf = performance.now() + exactTickMs;
    this.scheduleNextTick(room);
  }

  private scheduleNextTick(room: Room): void {
    this.clearTickTimer(room);
    if (this.shuttingDown || room.state !== 'IN_BATTLE') {
      return;
    }
    const nowPerf = performance.now();
    const delayMs = Math.max(
      1,
      Math.round(room.nextTickDeadlinePerf - nowPerf),
    );
    room.tickTimer = setTimeout(() => {
      room.tickTimer = null;
      try {
        this.stepLockstepTick(room);
      } catch (err) {
        const errMsg = (err as Error)?.message || String(err);
        logger.error('MATCH', 'lockstep_tick_exception', {
          roomCode: room.roomCode,
          matchId: room.matchId,
          state: room.state,
          frame: room.currentFrame,
          reason: errMsg,
        });
        for (const p of room.slots.values()) {
          if (!p.isAi && p.session) {
            const s = p.session;
            s.roomCode = null;
            s.playerId = null;
            s.sendError(
              'INTERNAL_ERROR',
              'Match terminated due to internal lockstep error',
            );
          }
        }
        this.destroyRoom(room, 'lockstep_tick_exception');
      }
    }, delayMs);
  }

  private stepLockstepTick(room: Room): void {
    if (this.shuttingDown || room.state !== 'IN_BATTLE') {
      return;
    }

    room.currentFrame += 1;
    const nowMs = Date.now();

    const drained = room.pendingInputs;
    room.pendingInputs = [];
    room.pendingCmdCountBySlot.clear();

    // Stage A-4: Human disconnect Auto-AI takeover is disabled by default (allowHumanAutoAiTakeover=false).
    // Disconnected human heroes stand idle waiting for reconnect; only initial bot-filled slots run AI.
    for (const p of room.slots.values()) {
      if (p.isAi) {
        continue;
      }
      if (
        this.config.allowHumanAutoAiTakeover &&
        !p.connected &&
        !p.autoAiHosted &&
        p.disconnectedAtMs !== null &&
        nowMs - p.disconnectedAtMs >= this.config.autoAiGraceMs
      ) {
        p.autoAiHosted = true;
        p.pendingAutoAiRestore = false;
        drained.push({
          slot: p.slot,
          seq: room.nextInputSeq++,
          rawCmd: encodeCommSyncAutoAiCmd(p.slot + 1, room.currentFrame, true),
        });
        logger.warn('MATCH', 'auto_ai_takeover', {
          roomCode: room.roomCode,
          matchId: room.matchId,
          frame: room.currentFrame,
          playerId: p.playerId,
          nickname: p.nickname,
          slot: p.slot,
          offlineMs: nowMs - p.disconnectedAtMs,
        });
      } else if (p.connected && p.pendingAutoAiRestore) {
        p.pendingAutoAiRestore = false;
        drained.push({
          slot: p.slot,
          // seq = -1 guarantees manual restore (t1=0) precedes any fresh player input in the same tick
          seq: -1,
          rawCmd: encodeCommSyncAutoAiCmd(p.slot + 1, room.currentFrame, false),
        });
        logger.info('MATCH', 'auto_ai_restored', {
          roomCode: room.roomCode,
          matchId: room.matchId,
          frame: room.currentFrame,
          playerId: p.playerId,
          nickname: p.nickname,
          slot: p.slot,
        });
      }

      // Authoritative surrender vote denominator sync (independent of allowHumanAutoAiTakeover)
      if (
        !p.connected &&
        !p.voteExcluded &&
        (p.leftExplicitly ||
          (p.disconnectedAtMs !== null &&
            nowMs - p.disconnectedAtMs >= this.config.autoAiGraceMs))
      ) {
        p.voteExcluded = true;
        p.pendingVoteActiveRestore = false;
        drained.push({
          slot: p.slot,
          seq: room.nextInputSeq++,
          rawCmd: encodeCommSyncSlotVoteActiveCmd(
            p.slot + 1,
            room.currentFrame,
            true,
          ),
        });
      } else if (p.connected && p.pendingVoteActiveRestore) {
        p.pendingVoteActiveRestore = false;
        drained.push({
          slot: p.slot,
          seq: -1,
          rawCmd: encodeCommSyncSlotVoteActiveCmd(
            p.slot + 1,
            room.currentFrame,
            false,
          ),
        });
      }
    }

    let orderedCommands: SlotCommand[] = [];
    if (drained.length > 0) {
      drained.sort((a, b) =>
        a.slot !== b.slot ? a.slot - b.slot : a.seq - b.seq,
      );
      orderedCommands = drained.map((item) => ({
        slot: item.slot,
        rawCmd: item.rawCmd,
      }));
    }

    const broadcastPayload = encodeFrameBroadcastPayload(
      room.currentFrame,
      orderedCommands,
    );
    room.frameHistory.push(broadcastPayload);
    room.frameHistoryBytes += broadcastPayload.length;
    while (
      (room.frameHistoryBytes > this.config.maxFrameHistoryBytes ||
        room.frameHistory.length > this.config.maxFrameHistoryFrames) &&
      room.frameHistory.length > 0
    ) {
      const evicted = room.frameHistory.shift()!;
      room.frameHistoryBytes -= evicted.length;
      room.earliestBufferedFrame += 1;
    }

    const wirePacket = encodePacket(
      MsgType.FRAME_BROADCAST,
      broadcastPayload,
      this.config.maxPacketBytes,
    );
    this.broadcastRawToRoom(room, wirePacket);

    // Log ONLY frame #1 launch (strictly zero per-66ms high-frequency logs!)
    if (room.currentFrame === 1) {
      logger.info('MATCH', 'lockstep_first_frame_sent', {
        roomCode: room.roomCode,
        matchId: room.matchId,
        frame: 1,
        initialCmdCount: orderedCommands.length,
        connectedHumans: this.countConnectedHumans(room),
      });
    }

    if (room.currentFrame >= this.config.maxFramesPerMatch) {
      this.finishMatchAndResetToLobby(
        room,
        0,
        'MAX_FRAMES_REACHED',
        'server_max_frames',
      );
      return;
    }

    const nowPerf = performance.now();
    const stepMs = room.exactTickMs > 0 ? room.exactTickMs : this.config.tickMs;
    room.nextTickDeadlinePerf += stepMs;
    if (nowPerf - room.nextTickDeadlinePerf > stepMs * 2) {
      room.nextTickDeadlinePerf = nowPerf + stepMs;
    }
    this.scheduleNextTick(room);
  }

  private finishMatchAndResetToLobby(
    room: Room,
    winningTeam: number,
    reason: string,
    reportedBy = 'unknown',
  ): void {
    const endedMatchId = room.matchId ?? 'unknown';
    const finalFrame = room.currentFrame;
    const nowMs = Date.now();
    const durationSec =
      room.battleStartedAtMs !== null
        ? Number(((nowMs - room.battleStartedAtMs) / 1000).toFixed(1))
        : 0;

    const settlement = this.social.store.finish(room, winningTeam, nowMs);
    this.social.changed();
    this.clearRoomTimers(room);
    this.persistRoomReplayBeforeClear(room, winningTeam, reason, nowMs);

    for (const [slot, p] of Array.from(room.slots.entries())) {
      if (p.isAi || !p.connected || p.leftExplicitly) {
        room.slots.delete(slot);
      } else {
        p.ready = p.playerId === room.hostPlayerId;
        p.loaded = false;
        p.summonerSkill2 = 0;
        p.resumeBlocked = false;
        if (room.aram || room.draftMode || room.mapId === 1914) {
          p.heroId = 0;
          p.skinId = 0;
        }
        p.autoAiHosted = false;
        p.pendingAutoAiRestore = false;
        p.voteExcluded = false;
        p.pendingVoteActiveRestore = false;
      }
    }
    room.bpState = null;

    const remainingConnected = this.countConnectedHumans(room);
    const totalHumans = this.countHumans(room);
    if (room.state === 'IN_BATTLE') this.opsMetrics.matchesCompleted++;
    logger.info('MATCH', 'match_ended', {
      roomCode: room.roomCode,
      matchId: endedMatchId,
      mode: room.mode,
      mapId: room.mapId,
      winningTeam,
      reason,
      reportedBy,
      finalFrame,
      durationSec,
      remainingConnectedHumans: remainingConnected,
    });
    appendMatchSummary({
      ts: new Date(nowMs).toISOString(),
      matchId: endedMatchId,
      roomCode: room.roomCode,
      mode: room.mode,
      mapId: room.mapId,
      humans: totalHumans,
      winningTeam,
      reason,
      reportedBy,
      finalFrame,
      durationSec,
      desyncCount: room.desyncReportCount,
      firstDesyncFrame: room.firstDesyncFrame,
    });

    room.heroSelectLocked = false;
    room.heroSelectLockedAtMs = null;
    room.state = 'LOBBY';
    this.syncVoiceRoom(room);
    if (room.aram) {
      room.aram = createAramState();
      for (const player of room.slots.values()) this.ensureAramPlayer(room, player);
    }
    room.lastActivityAtMs = nowMs;
    room.lastEndedMatchId = endedMatchId;
    room.lastMatchEndedAtMs = nowMs;
    room.matchId = null;
    room.randomSeed = 0;
    room.matchInit = null;
    room.loadingStartedAtMs = null;
    room.currentFrame = 0;
    room.nextInputSeq = 0;
    room.pendingInputs = [];
    room.pendingCmdCountBySlot.clear();
    room.frameHistory = [];
    room.frameHistoryBytes = 0;
    room.earliestBufferedFrame = 1;
    room.battleStartedAtMs = null;
    room.frameHashBuckets.clear();
    room.recordedHashHistory.clear();
    room.mustPersistReplay = false;
    room.firstDesyncFrame = null;
    room.desyncReportCount = 0;
    room.reportedDesyncKeys.clear();
    room.desyncDiagRequested = false;
    room.desyncDiagLoggedSlots.clear();
    room.pendingEndMatchVotes.clear();
    room.lastSyncedOkLogFrame = 0;

    if (remainingConnected === 0) {
      this.destroyRoom(room, 'no_connected_humans_post_match');
      return;
    }

    if (!this.findHumanById(room, room.hostPlayerId)) {
      this.electNewHost(room, 'post_match_host_missing');
    }
    const host = this.findHumanById(room, room.hostPlayerId);
    if (host) {
      host.ready = true;
    }

    const endedMsg: MatchEndedPayload = {
      room_code: room.roomCode,
      match_id: endedMatchId,
      winning_team: winningTeam,
      reason,
      final_frame: finalFrame,
      room: this.buildRoomSnapshot(room),
      ...(settlement ? { settlement } : {}),
    };
    this.broadcastJsonToRoom(room, MsgType.MATCH_ENDED, endedMsg);
  }

  // ---------------- Helpers ----------------

  private onRoomAudioActivity(roomCode: string, nowMs: number): void {
    const room = this.rooms.get(roomCode);
    if (room) room.lastActivityAtMs = nowMs;
  }

  private voiceCredentials(room: Room, player: RoomPlayer) {
    const token = this.voiceRelay.rotatePeer(room.roomCode, player.playerId, player.slot, player.team, room.state);
    this.syncVoiceRoom(room);
    return {
      voice_token: token,
      voice_udp_port: this.voiceRelay.port,
    };
  }

  private syncVoiceRoom(room: Room): void {
    const humans = Array.from(room.slots.values()).filter((p) =>
      p.connected && !p.isAi && !p.leftExplicitly && !p.session?.closed);
    this.voiceRelay.syncRoom(room.roomCode, room.state, humans);
  }

  private bindSessionToExistingPlayer(
    room: Room,
    player: RoomPlayer,
    newSession: ClientSession,
    clientLastFrame?: number,
  ): void {
    if (player.session && player.session !== newSession) {
      const oldSession = player.session;
      oldSession.roomCode = null;
      oldSession.playerId = null;
      this.sessions.delete(oldSession);
      oldSession.close('session_replaced');
    }

    const wasAutoAiHosted = player.autoAiHosted;
    const wasVoteExcluded = player.voteExcluded;
    this.clearPlayerLobbyGraceTimer(player);
    player.resumeBlocked = false;
    player.session = newSession;
    player.lastClientIp = newSession.clientIp;
    player.clientVersion = {
      clientBuild: newSession.clientBuild,
      hotfixVersion: newSession.hotfixVersion,
    };
    player.connected = true;
    player.leftExplicitly = false;
    player.disconnectedAtMs = null;
    if (room.state === 'IN_BATTLE' && wasAutoAiHosted) {
      player.autoAiHosted = false;
      player.pendingAutoAiRestore = true;
    } else {
      player.autoAiHosted = false;
      player.pendingAutoAiRestore = false;
    }
    if (room.state === 'IN_BATTLE' && wasVoteExcluded) {
      const isNearLive =
        player.loaded &&
        clientLastFrame !== undefined &&
        Math.max(0, room.currentFrame - clientLastFrame) < 300;
      if (isNearLive) {
        player.voteExcluded = false;
        player.pendingVoteActiveRestore = true;
      } else {
        player.voteExcluded = true;
        player.pendingVoteActiveRestore = false;
      }
    } else {
      player.voteExcluded = false;
      player.pendingVoteActiveRestore = false;
    }

    newSession.roomCode = room.roomCode;
    newSession.playerId = player.playerId;

    this.clearAbandonTimer(room);

    if (room.state === 'LOADING' && room.loadingDisconnectGraceTimer !== null) {
      let hasUnloadedDisconnected = false;
      for (const p of room.slots.values()) {
        if (!p.isAi && !p.leftExplicitly && !p.connected && !p.loaded) {
          hasUnloadedDisconnected = true;
          break;
        }
      }
      if (!hasUnloadedDisconnected) {
        clearTimeout(room.loadingDisconnectGraceTimer);
        room.loadingDisconnectGraceTimer = null;
      }
    }

    const currentHost = this.findHumanById(room, room.hostPlayerId);
    const hostInActiveLobbyGrace =
      room.state === 'LOBBY' &&
      currentHost !== undefined &&
      !currentHost.connected &&
      currentHost.disconnectGraceDeadlineMs !== null &&
      Date.now() < currentHost.disconnectGraceDeadlineMs;
    if ((!currentHost || !currentHost.connected) && !hostInActiveLobbyGrace) {
      const oldHostId = room.hostPlayerId;
      room.hostPlayerId = player.playerId;
      if (room.state === 'LOBBY') {
        player.summonerSkill2 = room.heroSelectLocked ? 1 : 0;
        if (!room.heroSelectLocked) player.ready = true;
      }
      if (oldHostId !== player.playerId) {
        logger.info('ROOM', 'host_transferred', {
          roomCode: room.roomCode,
          state: room.state,
          oldHostId,
          newHostId: player.playerId,
          newHostName: player.nickname,
          newHostSlot: player.slot,
          reason: 'reconnect_claimed_offline_host',
        });
      }
    }
  }

  private detachSessionExplicitly(
    session: ClientSession,
    reason = 'explicit_leave',
  ): void {
    const roomCode = session.roomCode;
    const playerId = session.playerId;
    if (roomCode && this.replayRunner.hasVirtualRoom(roomCode)) {
      this.replayRunner.handleVirtualDisconnect(session, reason);
      session.roomCode = null;
      session.playerId = null;
      return;
    }
    session.roomCode = null;
    session.playerId = null;

    if (!roomCode || !playerId) {
      return;
    }
    const room = this.rooms.get(roomCode);
    if (!room) {
      return;
    }
    const player = this.findHumanById(room, playerId);
    if (!player) {
      return;
    }

    this.clearPlayerLobbyGraceTimer(player);
    this.voiceRelay.removePlayer(playerId, roomCode);
    room.lastActivityAtMs = Date.now();

    if (room.state === 'LOBBY' && !room.heroSelectLocked) {
      room.slots.delete(player.slot);
      const remainingHumans = this.countHumans(room);
      logger.info('ROOM', 'room_left', {
        roomCode: room.roomCode,
        state: room.state,
        playerId: player.playerId,
        nickname: player.nickname,
        slot: player.slot,
        team: player.team,
        reason,
        remainingHumans,
      });
      if (remainingHumans === 0) {
        this.destroyRoom(room, 'last_human_left_lobby');
        return;
      }
      if (room.hostPlayerId === player.playerId) {
        this.electNewHost(room, 'host_left_lobby');
      }
      this.broadcastRoomState(room);
      return;
    }

    player.connected = false;
    player.leftExplicitly = true;
    player.session = null;
    player.disconnectedAtMs = Date.now();
    player.pendingAutoAiRestore = false;
    player.pendingVoteActiveRestore = false;

    const nonLeftHumans = this.countNonLeftHumans(room);
    const connectedHumans = this.countConnectedHumans(room);
    logger.info('ROOM', 'room_left', {
      roomCode: room.roomCode,
      state: room.state,
      matchId: room.matchId,
      frame: room.currentFrame,
      playerId: player.playerId,
      nickname: player.nickname,
      slot: player.slot,
      team: player.team,
      reason,
      nonLeftHumans,
      connectedHumans,
    });

    if (nonLeftHumans === 0 || connectedHumans === 0) {
      if (nonLeftHumans === 0) {
        if (room.state === 'IN_BATTLE' && room.pendingEndMatchVotes.size > 0) {
          const counts = new Map<number, number>();
          let firstVote: {
            winningTeam: number;
            reason: string;
            reportedBy: string;
          } | null = null;
          for (const v of room.pendingEndMatchVotes.values()) {
            if (!firstVote) firstVote = v;
            counts.set(v.winningTeam, (counts.get(v.winningTeam) ?? 0) + 1);
          }
          if (firstVote) {
            let bestWinTeam = firstVote.winningTeam;
            let bestVotes = 0;
            let bestReason = firstVote.reason;
            let bestReporter = firstVote.reportedBy;
            for (const v of room.pendingEndMatchVotes.values()) {
              const c = counts.get(v.winningTeam) ?? 0;
              if (c > bestVotes) {
                bestVotes = c;
                bestWinTeam = v.winningTeam;
                bestReason = v.reason;
                bestReporter = v.reportedBy;
              }
            }
            this.finishMatchAndResetToLobby(
              room,
              bestWinTeam,
              bestReason,
              `${bestReporter}(last_human_left)`,
            );
            return;
          }
        }
        this.destroyRoom(room, 'all_humans_left_match');
        return;
      }
      this.armAbandonTimer(room);
    }

    if (room.hostPlayerId === player.playerId) {
      this.electNewHost(room, 'host_left_match');
    }
    if (room.state === 'BP_DRAFT') {
      this.maybeShortenBpTimerForOfflineActiveSlot(room, player.slot);
    }
    if (room.clone?.phase === 2) {
      // An explicit detach forfeits this seat. Keep its resolved team hero and
      // never carry a departed account or a phantom loader into the roster.
      room.slots.set(player.slot, this.botSlot(player.slot, player.team, player.heroId, player.skinId,
        pickAiSummonerSkill(mulberry32(room.clone.randomSeed ^ player.slot))));
    }
    if (this.tryAdvanceClone(room) || this.tryLaunchReadyBp(room)) return;
    this.broadcastRoomState(room);

    if (
      room.state === 'LOADING' &&
      this.countConnectedHumans(room) > 0 &&
      this.areAllActiveHumansLoaded(room)
    ) {
      this.beginBattle(room, false);
    }
  }

  private requireBoundPlayer(
    session: ClientSession,
    reqMsgType: number,
    payloadBytes: number,
  ): { room: Room; player: RoomPlayer } | null {
    if (!session.roomCode || !session.playerId) {
      this.rejectWithLog(
        session,
        reqMsgType,
        payloadBytes,
        'NOT_IN_ROOM',
        'Session has not joined a room yet',
      );
      return null;
    }
    if (this.replayRunner.hasVirtualRoom(session.roomCode)) {
      this.rejectWithLog(
        session,
        reqMsgType,
        payloadBytes,
        'INVALID_ROOM_STATE',
        'Operation not permitted inside virtual replay room',
      );
      return null;
    }
    const room = this.rooms.get(session.roomCode);
    if (!room) {
      const staleRoom = session.roomCode;
      session.roomCode = null;
      session.playerId = null;
      this.rejectWithLog(
        session,
        reqMsgType,
        payloadBytes,
        'ROOM_NOT_FOUND',
        'Bound room no longer exists',
        { staleRoom },
      );
      return null;
    }
    const player = this.findHumanById(room, session.playerId);
    if (!player) {
      const stalePlayer = session.playerId;
      session.roomCode = null;
      session.playerId = null;
      this.rejectWithLog(
        session,
        reqMsgType,
        payloadBytes,
        'PLAYER_NOT_FOUND',
        'Player not found in room',
        { roomCode: room.roomCode, stalePlayer },
      );
      return null;
    }
    if (player.session !== session || !player.connected) {
      session.roomCode = null;
      session.playerId = null;
      this.rejectWithLog(
        session,
        reqMsgType,
        payloadBytes,
        'SESSION_SUPERSEDED',
        'Session is no longer bound to this player slot',
        { roomCode: room.roomCode, playerId: player.playerId },
      );
      return null;
    }
    return { room, player };
  }

  private areAllActiveHumansLoaded(room: Room): boolean {
    let activeHumans = 0;
    for (const p of room.slots.values()) {
      if (!p.isAi && !p.leftExplicitly) {
        activeHumans += 1;
        if (!p.loaded) {
          return false;
        }
      }
    }
    return activeHumans > 0;
  }

  private findReturningPlayer(room: Room, playerId: unknown, account: string | null): RoomPlayer | undefined {
    const byId = typeof playerId === 'string' ? this.findHumanById(room, playerId.trim()) : undefined;
    if (byId && byId.account === account) return byId;
    if (account) {
      for (const p of room.slots.values()) {
        if (!p.isAi && p.account === account) return p;
      }
    }
    return undefined;
  }

  private findHumanById(room: Room, playerId: string): RoomPlayer | undefined {
    for (const p of room.slots.values()) {
      if (!p.isAi && p.playerId === playerId) {
        return p;
      }
    }
    return undefined;
  }

  private countHumans(room: Room): number {
    let count = 0;
    for (const p of room.slots.values()) {
      if (!p.isAi) {
        count += 1;
      }
    }
    return count;
  }

  private countNonLeftHumans(room: Room): number {
    let count = 0;
    for (const p of room.slots.values()) {
      if (!p.isAi && !p.leftExplicitly) {
        count += 1;
      }
    }
    return count;
  }

  private countConnectedHumans(room: Room): number {
    let count = 0;
    for (const p of room.slots.values()) {
      if (!p.isAi && p.connected && p.session !== null) {
        count += 1;
      }
    }
    return count;
  }

  private electNewHost(room: Room, reason: string): void {
    const candidates: RoomPlayer[] = [];
    for (const p of room.slots.values()) {
      if (!p.isAi && !p.leftExplicitly) {
        candidates.push(p);
      }
    }
    if (candidates.length === 0) {
      return;
    }
    candidates.sort((a, b) => {
      if (a.connected !== b.connected) {
        return a.connected ? -1 : 1;
      }
      if (room.state === 'LOBBY' && room.heroSelectLocked) {
        const aInHeroSelect = a.summonerSkill2 === 1;
        const bInHeroSelect = b.summonerSkill2 === 1;
        if (aInHeroSelect !== bInHeroSelect) {
          return aInHeroSelect ? -1 : 1;
        }
      }
      if (a.joinedOrder !== b.joinedOrder) {
        return a.joinedOrder - b.joinedOrder;
      }
      return a.slot - b.slot;
    });
    const nextHost = candidates[0]!;
    const oldHostId = room.hostPlayerId;
    room.hostPlayerId = nextHost.playerId;
    if (room.state === 'LOBBY') {
      nextHost.summonerSkill2 = room.heroSelectLocked ? 1 : 0;
      if (!room.heroSelectLocked) nextHost.ready = true;
    }
    if (oldHostId !== nextHost.playerId) {
      logger.info('ROOM', 'host_transferred', {
        roomCode: room.roomCode,
        state: room.state,
        oldHostId,
        newHostId: nextHost.playerId,
        newHostName: nextHost.nickname,
        newHostSlot: nextHost.slot,
        newHostConnected: nextHost.connected,
        newHostStageSignal: nextHost.summonerSkill2,
        reason,
      });
    }
  }

  private allocateBalancedSlot(room: Room): number | null {
    let team1Count = 0;
    let team2Count = 0;
    for (const p of room.slots.values()) {
      if (p.team === 1) {
        team1Count += 1;
      } else {
        team2Count += 1;
      }
    }

    const preferredOrder: TeamId[] = team1Count <= team2Count ? [1, 2] : [2, 1];
    for (const team of preferredOrder) {
      const slot = this.findFirstFreeSlotInTeam(room, team);
      if (slot !== null) {
        return slot;
      }
    }
    return null;
  }

  private findFirstFreeSlotInTeam(room: Room, team: TeamId): number | null {
    const start = team === 1 ? 0 : room.teamSize;
    const end = team === 1 ? room.teamSize : room.maxPlayers;
    for (let slot = start; slot < end; slot++) {
      if (!room.slots.has(slot)) {
        return slot;
      }
    }
    return null;
  }

  private generateUniqueRoomCode(): string {
    for (let attempt = 0; attempt < 1000; attempt++) {
      const num = crypto.randomInt(100000, 1000000);
      const code = String(num);
      if (
        !this.rooms.has(code) &&
        !this.replayRunner.hasVirtualRoom(code)
      ) {
        return code;
      }
    }
    throw new Error('Unable to allocate unique 6-digit room code');
  }

  private resolvePlayerId(requested: unknown): string {
    if (typeof requested === 'string') {
      const cleaned = requested.trim().slice(0, 64);
      if (/^[A-Za-z0-9_-]{3,64}$/.test(cleaned)) {
        return cleaned;
      }
    }
    return `p_${crypto.randomBytes(6).toString('hex')}`;
  }

  private resolveUniquePlayerIdForRoom(room: Room, requested: unknown): string {
    const candidate = this.resolvePlayerId(requested);
    if (!this.findHumanById(room, candidate)) {
      return candidate;
    }
    return `p_${crypto.randomBytes(6).toString('hex')}`;
  }

  private toPlayerPublicView(player: RoomPlayer): PlayerPublicView {
    return {
      slot: player.slot,
      player_num_id: player.slot + 1,
      team: player.team,
      player_id: player.playerId,
      nickname: player.nickname,
      is_ai: player.isAi,
      ai_difficulty: player.aiDifficulty,
      hero_id: player.heroId,
      skin_id: player.skinId,
      summoner_skill_id: player.summonerSkillId,
      summoner_skill_2: player.summonerSkill2,
      stone_ids: Array.from(player.stoneIds),
      ready: player.ready,
      loaded: player.loaded,
      connected: player.connected,
      rtt_ms: player.session ? player.session.rttMs : 0,
      disconnect_deadline_ms: player.disconnectGraceDeadlineMs,
    };
  }

  private buildOrderedPlayerViews(room: Room): PlayerPublicView[] {
    const orderedSlots = Array.from(room.slots.keys()).sort((a, b) => a - b);
    return orderedSlots.map((slot) =>
      this.toPlayerPublicView(room.slots.get(slot)!),
    );
  }

  private buildBpStateView(room: Room): BpStateView | null {
    const bp = room.bpState;
    if (!bp) {
      return null;
    }
    const hoverObj: Record<string, number> = {};
    for (const [slot, heroId] of bp.hoverBySlot.entries()) {
      if (heroId > 0) {
        hoverObj[String(slot)] = heroId;
      }
    }
    const nowMs = Date.now();
    return {
      stage: bp.stage,
      step_index: bp.stepIndex,
      total_steps: bp.steps.length,
      active_team: bp.activeTeam,
      active_slots: Array.from(bp.activeSlots),
      bans_per_team: bp.bansPerTeam,
      blue_bans: Array.from(bp.blueBans),
      red_bans: Array.from(bp.redBans),
      hover_by_slot: hoverObj,
      locked_slots: Array.from(bp.lockedSlots).sort((a, b) => a - b),
      turn_deadline_ms: bp.turnDeadlineMs,
      server_time_ms: nowMs,
      swap_offers: bp.swapOffers.filter((o) => o.expires_at_ms > nowMs),
    };
  }

  private buildRoomSnapshot(room: Room): RoomSnapshot {
    return {
      room_code: room.roomCode,
      mode: room.mode,
      state: room.state,
      host_player_id: room.hostPlayerId,
      max_players: room.maxPlayers,
      team_size: room.teamSize,
      map_id: room.mapId,
      ranked: room.ranked,
      mainland_play_type: room.mainlandPlayType,
      tick_ms: this.config.tickMs,
      match_id: room.matchId,
      current_frame: room.currentFrame,
      clone_phase: room.clone?.phase,
      clone_deadline_ms: room.clone?.deadlineMs,
      server_time_ms: room.clone ? Date.now() : undefined,
      draft_mode: room.draftMode,
      bp: this.buildBpStateView(room),
      aram: room.aram ? this.buildAramStateView(room, room.aram) : undefined,
      players: this.buildOrderedPlayerViews(room),
    };
  }

  private broadcastRoomState(room: Room): void {
    this.social.roomChanged(room);
    this.broadcastJsonToRoom(
      room,
      MsgType.ROOM_STATE,
      this.buildRoomSnapshot(room),
    );
  }

  private broadcastJsonToRoom(
    room: Room,
    msgType: number,
    payloadObj: unknown,
  ): void {
    const pkt = encodeJsonPacket(
      msgType,
      payloadObj,
      this.config.maxPacketBytes,
    );
    this.broadcastRawToRoom(room, pkt);
  }

  private broadcastJsonToTeam(
    room: Room,
    team: TeamId,
    msgType: number,
    payloadObj: unknown,
  ): void {
    const pkt = encodeJsonPacket(
      msgType,
      payloadObj,
      this.config.maxPacketBytes,
    );
    for (const p of room.slots.values()) {
      if (
        !p.isAi &&
        p.connected &&
        p.session !== null &&
        p.team === team
      ) {
        p.session.sendRaw(pkt);
      }
    }
  }

  private broadcastRawToRoom(room: Room, wirePacket: Buffer): void {
    for (const p of room.slots.values()) {
      if (!p.isAi && p.connected && p.session !== null) {
        p.session.sendRaw(wirePacket);
      }
    }
  }

  private armAbandonTimer(room: Room): void {
    if (room.abandonTimer !== null) {
      return;
    }
    logger.warn('ROOM', 'room_abandon_timer_armed', {
      roomCode: room.roomCode,
      state: room.state,
      matchId: room.matchId,
      frame: room.currentFrame,
      ttlMs: this.config.abandonedMatchTtlMs,
    });
    room.abandonTimer = setTimeout(() => {
      room.abandonTimer = null;
      if (this.countConnectedHumans(room) === 0) {
        this.destroyRoom(room, 'abandon_ttl_expired');
      }
    }, this.config.abandonedMatchTtlMs);
  }

  private clearAbandonTimer(room: Room): void {
    if (room.abandonTimer !== null) {
      clearTimeout(room.abandonTimer);
      room.abandonTimer = null;
      logger.info('ROOM', 'room_abandon_timer_cleared', {
        roomCode: room.roomCode,
        state: room.state,
        matchId: room.matchId,
      });
    }
  }

  private clearLoadTimer(room: Room): void {
    if (room.loadTimeoutTimer !== null) {
      clearTimeout(room.loadTimeoutTimer);
      room.loadTimeoutTimer = null;
    }
    if (room.loadingDisconnectGraceTimer !== null) {
      clearTimeout(room.loadingDisconnectGraceTimer);
      room.loadingDisconnectGraceTimer = null;
    }
  }

  private clearPendingEndMatchTimer(room: Room): void {
    if (room.pendingEndMatchTimer !== null) {
      clearTimeout(room.pendingEndMatchTimer);
      room.pendingEndMatchTimer = null;
    }
  }

  private maybeArmLoadingDisconnectGrace(room: Room): void {
    if (room.state !== 'LOADING' || room.loadingDisconnectGraceTimer !== null) {
      return;
    }
    let connectedHumans = 0;
    let unloadedDisconnectedHumans = 0;
    for (const p of room.slots.values()) {
      if (p.isAi || p.leftExplicitly) continue;
      if (p.connected) {
        connectedHumans += 1;
        if (!p.loaded) {
          return;
        }
      } else if (!p.loaded) {
        unloadedDisconnectedHumans += 1;
      }
    }
    if (connectedHumans <= 0 || unloadedDisconnectedHumans <= 0) {
      return;
    }
    const expectedMatchId = room.matchId;
    room.loadingDisconnectGraceTimer = setTimeout(() => {
      room.loadingDisconnectGraceTimer = null;
      if (
        this.rooms.get(room.roomCode) !== room ||
        room.state !== 'LOADING' ||
        room.matchId !== expectedMatchId
      ) {
        return;
      }
      for (const p of room.slots.values()) {
        if (!p.isAi && !p.leftExplicitly && p.connected && !p.loaded) {
          return;
        }
      }
      if (this.countConnectedHumans(room) > 0) {
        logger.warn('MATCH', 'loading_disconnected_grace_start', {
          roomCode: room.roomCode,
          matchId: room.matchId,
          connectedHumans: this.countConnectedHumans(room),
        });
        this.beginBattle(room, true);
      }
    }, 8000);
    room.loadingDisconnectGraceTimer.unref();
  }

  private clearTickTimer(room: Room): void {
    if (room.tickTimer !== null) {
      clearTimeout(room.tickTimer);
      room.tickTimer = null;
    }
  }

  private clearBpTimers(room: Room): void {
    if (room.bpTurnTimer !== null) {
      clearTimeout(room.bpTurnTimer);
      room.bpTurnTimer = null;
    }
    if (room.bpAiTimer !== null) {
      clearTimeout(room.bpAiTimer);
      room.bpAiTimer = null;
    }
  }

  private clearRoomTimers(room: Room): void {
    this.clearClonePhase(room);
    this.clearLoadTimer(room);
    this.clearPendingEndMatchTimer(room);
    this.clearBpTimers(room);
    this.clearTickTimer(room);
    this.clearAbandonTimer(room);
    for (const p of room.slots.values()) {
      this.clearPlayerLobbyGraceTimer(p);
    }
  }

  private hasClientCapability(caps: unknown, cap: string): boolean {
    if (!Array.isArray(caps)) return false;
    return caps.some((c) => typeof c === 'string' && c === cap);
  }

  private handleBpAction(session: ClientSession, payload: Buffer): void {
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.BP_ACTION_REQ,
      payload.length,
    );
    if (!ctx) return;
    const { room, player } = ctx;
    const req = parseJsonPayload<BpActionReq>(payload);
    const action = typeof req.action === 'string' ? req.action : '';

    if (action === 'toggle_draft') {
      if (room.state !== 'LOBBY' || room.heroSelectLocked) {
        this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'INVALID_ROOM_STATE', '仅在房间大厅可切换征召BP模式');
        return;
      }
      if (room.hostPlayerId !== player.playerId) {
        this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'NOT_HOST', '仅房主可切换征召BP模式');
        return;
      }
      if (room.mapId !== 1913) {
        this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'UNSUPPORTED_MODE', '当前仅无限火力模式支持开启BP征召');
        return;
      }
      room.draftMode = Boolean(req.enabled);
      room.lastActivityAtMs = Date.now();
      this.broadcastRoomState(room);
      return;
    }

    if (action === 'start_bp') {
      this.handleBpStart(session, room, player, req, payload.length);
      return;
    }

    if (room.state !== 'BP_DRAFT' || !room.bpState) {
      this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'INVALID_ROOM_STATE', '当前不在BP征召阶段');
      return;
    }

    const bp = room.bpState;
    room.lastActivityAtMs = Date.now();

    if (action === 'hover') {
      if (bp.stage === 'BAN' && !bp.activeSlots.includes(player.slot)) return;
      if (bp.lockedSlots.has(player.slot)) return;
      if (bp.stage !== 'BAN' && bp.stage !== 'PICK') return;
      const heroId = sanitizeNonNegInt(req.hero_id, 0);
      if (heroId > 0 && !REAL_BOT_HERO_BY_ID.has(heroId)) return;
      if (heroId > 0) {
        bp.hoverBySlot.set(player.slot, heroId);
      } else {
        bp.hoverBySlot.delete(player.slot);
      }
      this.broadcastRoomState(room);
      return;
    }

    if (action === 'lock') {
      if (bp.stage === 'ADJUST') {
        // A late duplicate PICK lock carries a positive hero_id.
        if (req.hero_id !== 0 || bp.adjustReadySlots.has(player.slot)) return;
        bp.adjustReadySlots.add(player.slot);
        player.ready = true;
        if (!this.tryLaunchReadyBp(room)) this.broadcastRoomState(room);
        return;
      }
      if (bp.stage !== 'BAN' && bp.stage !== 'PICK') return;
      if (!bp.activeSlots.includes(player.slot) || bp.stepDoneSlots.has(player.slot)) {
        this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'NOT_YOUR_TURN', '当前不是你的操作回合');
        return;
      }
      const heroId = sanitizeNonNegInt(req.hero_id, 0);
      if (bp.stage === 'BAN') {
        if (heroId > 0) {
          if (!REAL_BOT_HERO_BY_ID.has(heroId)) {
            this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'INVALID_HERO_ID', '无效英雄ID');
            return;
          }
          if (bp.blueBans.includes(heroId) || bp.redBans.includes(heroId)) {
            this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'HERO_ALREADY_BANNED', '该英雄已被禁用');
            return;
          }
        }
        this.applyBpBanChoice(room, bp.activeTeam as TeamId, heroId, player.slot);
        return;
      }

      if (heroId <= 0 || !REAL_BOT_HERO_BY_ID.has(heroId)) {
        this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'INVALID_HERO_ID', '请选择有效英雄');
        return;
      }
      if (bp.blueBans.includes(heroId) || bp.redBans.includes(heroId)) {
        this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'HERO_BANNED', '该英雄已被禁用');
        return;
      }
      if (this.isBpHeroPickedGlobally(room, bp, heroId)) {
        this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payload.length, 'HERO_ALREADY_PICKED', '该英雄已被选择');
        return;
      }
      const skinId = sanitizeSkinId(req.skin_id, 0);
      this.applyBpPickChoice(room, player, heroId, skinId > 0 ? skinId : defaultSkinIdForHero(heroId));
      return;
    }

    if (action === 'swap_request') {
      if (bp.stage !== 'ADJUST') return;
      const targetSlot = sanitizeNonNegInt(req.target_slot, -1);
      const target = room.slots.get(targetSlot);
      if (!target || target.slot === player.slot || target.team !== player.team || target.heroId <= 0 || player.heroId <= 0) {
        return;
      }
      if (target.isAi) {
        this.executeBpSwap(room, player, target);
        return;
      }
      const nowMs = Date.now();
      bp.swapOffers = bp.swapOffers.filter((o) => o.expires_at_ms > nowMs);
      const reverseIdx = bp.swapOffers.findIndex(
        (o) => o.from_slot === target.slot && o.to_slot === player.slot,
      );
      if (reverseIdx >= 0) {
        this.executeBpSwap(room, player, target);
        return;
      }
      bp.swapOffers = bp.swapOffers.filter(
        (o) => !(o.from_slot === player.slot && o.to_slot === target.slot),
      );
      bp.swapOffers.push({
        from_slot: player.slot,
        to_slot: target.slot,
        expires_at_ms: nowMs + 15000,
      });
      this.broadcastRoomState(room);
      return;
    }

    if (action === 'swap_accept') {
      if (bp.stage !== 'ADJUST') return;
      const fromSlot = sanitizeNonNegInt(req.from_slot, -1);
      const nowMs = Date.now();
      bp.swapOffers = bp.swapOffers.filter((o) => o.expires_at_ms > nowMs);
      const idx = bp.swapOffers.findIndex(
        (o) => o.from_slot === fromSlot && o.to_slot === player.slot,
      );
      if (idx < 0) return;
      const other = room.slots.get(fromSlot);
      if (!other || other.team !== player.team) return;
      this.executeBpSwap(room, player, other);
      return;
    }

    if (action === 'swap_cancel') {
      if (bp.stage !== 'ADJUST') return;
      bp.swapOffers = bp.swapOffers.filter(
        (o) => o.from_slot !== player.slot && o.to_slot !== player.slot,
      );
      this.broadcastRoomState(room);
    }
  }

  private handleBpStart(
    session: ClientSession,
    room: Room,
    player: RoomPlayer,
    req: BpActionReq,
    payloadLen: number,
  ): void {
    if (room.state !== 'LOBBY' || room.heroSelectLocked) {
      this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payloadLen, 'INVALID_ROOM_STATE', '房间已开始');
      return;
    }
    if (room.hostPlayerId !== player.playerId) {
      this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payloadLen, 'NOT_HOST', '仅房主可开启BP征召');
      return;
    }
    if (room.mapId !== 1913) {
      this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payloadLen, 'UNSUPPORTED_MODE', '当前仅无限火力模式支持BP征召');
      return;
    }

    const checkNowMs = Date.now();
    for (const p of room.slots.values()) {
      if (!p.isAi && !p.connected && p.disconnectGraceDeadlineMs !== null && checkNowMs < p.disconnectGraceDeadlineMs) {
        const remainSec = Math.max(1, Math.ceil((p.disconnectGraceDeadlineMs - checkNowMs) / 1000));
        this.rejectWithLog(session, MsgType.BP_ACTION_REQ, payloadLen, 'PLAYER_RECONNECTING', `队友网络闪断重连中（剩余 ${remainSec} 秒），请稍候再开启BP`);
        return;
      }
    }

    for (const [slot, p] of Array.from(room.slots.entries())) {
      this.clearPlayerLobbyGraceTimer(p);
      if (!p.isAi && !p.connected) {
        room.slots.delete(slot);
      }
    }

    room.draftMode = true;
    const fillAi = req.fill_ai !== false;
    room.bpFillAi = fillAi;
    const bansPerTeam = Math.max(1, Math.min(3, sanitizePositiveInt(req.bans_per_team, 2)));
    const randomSeed = crypto.randomInt(1, 0x100000000);
    const rng = mulberry32(randomSeed);

    for (const p of room.slots.values()) {
      p.heroId = 0;
      p.skinId = 0;
      p.ready = false;
      p.loaded = false;
      p.summonerSkill2 = 1;
      p.leftExplicitly = false;
      p.autoAiHosted = false;
      p.pendingAutoAiRestore = false;
      p.voteExcluded = false;
      p.pendingVoteActiveRestore = false;
    }

    const createBlankAi = (slot: number, team: TeamId): RoomPlayer => ({
      slot,
      team,
      playerId: `ai_slot_${slot}`,
      account: null,
      nickname: `超神人机${slot + 1}号`,
      isAi: true,
      aiDifficulty: 2,
      heroId: 0,
      skinId: 0,
      summonerSkillId: pickAiSummonerSkill(rng),
      summonerSkill2: 1,
      stoneIds: [0, 0, 0, 0, 0, 0],
      ready: true,
      loaded: true,
      connected: true,
      leftExplicitly: false,
      joinedOrder: 1000 + slot,
      disconnectedAtMs: null,
      disconnectGraceDeadlineMs: null,
      lobbyGraceTimer: null,
      lastClientIp: '',
      autoAiHosted: false,
      pendingAutoAiRestore: false,
      voteExcluded: false,
      pendingVoteActiveRestore: false,
      session: null,
    });

    if (fillAi) {
      for (let slot = 0; slot < room.maxPlayers; slot++) {
        if (!room.slots.has(slot)) {
          room.slots.set(slot, createBlankAi(slot, slot < room.teamSize ? 1 : 2));
        }
      }
    } else {
      for (const team of [1, 2] as const) {
        let hasAny = false;
        for (const p of room.slots.values()) {
          if (p.team === team) { hasAny = true; break; }
        }
        if (!hasAny) {
          const guardSlot = team === 1 ? 0 : room.teamSize;
          room.slots.set(guardSlot, createBlankAi(guardSlot, team));
        }
      }
    }

    // Compact before creating any slot-indexed draft state. Sessions and host use playerId.
    const participants = Array.from(room.slots.values()).sort(
      (a, b) => Number(a.isAi) - Number(b.isAi) || a.slot - b.slot,
    );
    const nextSlot = { 1: 0, 2: room.teamSize };
    room.slots.clear();
    for (const p of participants) {
      p.slot = nextSlot[p.team]++;
      if (p.isAi) {
        p.playerId = `ai_slot_${p.slot}`;
        p.nickname = `超神人机${p.slot + 1}号`;
        p.joinedOrder = 1000 + p.slot;
      }
      room.slots.set(p.slot, p);
    }

    const pickBannerSlot = (team: TeamId): number => {
      const slots = Array.from(room.slots.values())
        .filter((p) => p.team === team)
        .sort((a, b) => a.slot - b.slot);
      const firstHuman = slots.find((p) => !p.isAi && p.connected);
      if (firstHuman) return firstHuman.slot;
      const anyHuman = slots.find((p) => !p.isAi);
      if (anyHuman) return anyHuman.slot;
      return slots[0]?.slot ?? (team === 1 ? 0 : room.teamSize);
    };

    const steps: BpStepDef[] = [];
    const blueBanner = pickBannerSlot(1);
    const redBanner = pickBannerSlot(2);
    for (let i = 0; i < bansPerTeam; i++) {
      steps.push({ stage: 'BAN', team: 1, slots: [blueBanner], durationMs: 20000 });
      steps.push({ stage: 'BAN', team: 2, slots: [redBanner], durationMs: 20000 });
    }

    const blueSlots = Array.from(room.slots.values())
      .filter((p) => p.team === 1)
      .map((p) => p.slot)
      .sort((a, b) => a - b);
    const redSlots = Array.from(room.slots.values())
      .filter((p) => p.team === 2)
      .map((p) => p.slot)
      .sort((a, b) => a - b);

    const snakePlan: Array<{ team: TeamId; count: number }> = [
      { team: 1, count: 1 },
      { team: 2, count: 2 },
      { team: 1, count: 2 },
      { team: 2, count: 2 },
      { team: 1, count: 2 },
      { team: 2, count: 1 },
    ];
    let bIdx = 0;
    let rIdx = 0;
    for (const seg of snakePlan) {
      const src = seg.team === 1 ? blueSlots : redSlots;
      const cur = seg.team === 1 ? bIdx : rIdx;
      const slice = src.slice(cur, cur + seg.count);
      if (seg.team === 1) bIdx += slice.length;
      else rIdx += slice.length;
      if (slice.length > 0) {
        steps.push({ stage: 'PICK', team: seg.team, slots: slice, durationMs: 25000 });
      }
    }

    room.state = 'BP_DRAFT';
    this.syncVoiceRoom(room);
    room.lastActivityAtMs = Date.now();
    room.bpState = {
      stage: 'BAN',
      stepIndex: -1,
      steps,
      activeTeam: 1,
      activeSlots: [],
      stepDoneSlots: new Set<number>(),
      bansPerTeam,
      blueBans: [],
      redBans: [],
      hoverBySlot: new Map<number, number>(),
      lockedSlots: new Set<number>(),
      adjustReadySlots: new Set<number>(),
      turnDeadlineMs: 0,
      swapOffers: [],
      randomSeed,
      rng,
    };

    logger.info('ROOM', 'bp_draft_started', {
      roomCode: room.roomCode,
      mapId: room.mapId,
      bansPerTeam,
      totalSteps: steps.length,
      fillAi,
    });
    this.advanceBpStep(room);
  }

  private isBpHeroPickedGlobally(room: Room, bp: BpRuntimeState, heroId: number): boolean {
    if (heroId <= 0) return false;
    for (const slot of bp.lockedSlots) {
      const p = room.slots.get(slot);
      if (p && p.heroId === heroId) return true;
    }
    return false;
  }

  private pickDeterministicBpHero(room: Room, bp: BpRuntimeState): VerifiedBotHeroEntry {
    const banned = new Set<number>([...bp.blueBans, ...bp.redBans]);
    const picked = new Set<number>();
    for (const slot of bp.lockedSlots) {
      const p = room.slots.get(slot);
      if (p && p.heroId > 0) picked.add(p.heroId);
    }
    let candidates: readonly VerifiedBotHeroEntry[] = REAL_BOT_HERO_ROSTER.filter(
      (h) => !banned.has(h.heroId) && !picked.has(h.heroId),
    );
    if (candidates.length === 0) {
      candidates = REAL_BOT_HERO_ROSTER.filter((h) => !picked.has(h.heroId));
    }
    if (candidates.length === 0) {
      candidates = REAL_BOT_HERO_ROSTER;
    }
    const idx = Math.floor(bp.rng() * candidates.length);
    return candidates[idx] ?? REAL_BOT_HERO_ROSTER[0]!;
  }

  private applyBpBanChoice(room: Room, team: TeamId, heroId: number, actorSlot: number): void {
    const bp = room.bpState;
    if (!bp || bp.stage !== 'BAN') return;
    if (team === 1) bp.blueBans.push(heroId);
    else bp.redBans.push(heroId);
    bp.stepDoneSlots.add(actorSlot);
    bp.hoverBySlot.delete(actorSlot);
    this.advanceBpStep(room);
  }

  private applyBpPickChoice(room: Room, targetPlayer: RoomPlayer, heroId: number, skinId: number): void {
    const bp = room.bpState;
    if (!bp || bp.stage !== 'PICK') return;
    if (
      !bp.activeSlots.includes(targetPlayer.slot) ||
      bp.lockedSlots.has(targetPlayer.slot) ||
      bp.stepDoneSlots.has(targetPlayer.slot)
    ) {
      return;
    }
    targetPlayer.heroId = heroId;
    targetPlayer.skinId = skinId > 0 ? skinId : defaultSkinIdForHero(heroId);
    targetPlayer.ready = true;
    bp.lockedSlots.add(targetPlayer.slot);
    bp.stepDoneSlots.add(targetPlayer.slot);
    bp.hoverBySlot.delete(targetPlayer.slot);
    for (const [s, h] of Array.from(bp.hoverBySlot.entries())) {
      if (h === heroId) bp.hoverBySlot.delete(s);
    }
    const allDone = bp.activeSlots.every((s) => bp.stepDoneSlots.has(s));
    if (allDone) {
      this.advanceBpStep(room);
    } else {
      this.broadcastRoomState(room);
    }
  }

  private executeBpSwap(room: Room, a: RoomPlayer, b: RoomPlayer): void {
    const bp = room.bpState;
    if (!bp || bp.stage !== 'ADJUST') return;
    const tmpHero = a.heroId;
    a.heroId = b.heroId;
    b.heroId = tmpHero;
    a.skinId = defaultSkinIdForHero(a.heroId);
    b.skinId = defaultSkinIdForHero(b.heroId);
    bp.swapOffers = bp.swapOffers.filter(
      (o) =>
        o.from_slot !== a.slot &&
        o.to_slot !== a.slot &&
        o.from_slot !== b.slot &&
        o.to_slot !== b.slot,
    );
    this.broadcastRoomState(room);
  }

  private maybeShortenBpTimerForOfflineActiveSlot(room: Room, slot: number): void {
    const bp = room.bpState;
    if (!bp || (bp.stage !== 'BAN' && bp.stage !== 'PICK')) return;
    if (!bp.activeSlots.includes(slot) || bp.stepDoneSlots.has(slot)) return;
    const allRemainingOffline = bp.activeSlots.every((s) => {
      if (bp.stepDoneSlots.has(s)) return true;
      const p = room.slots.get(s);
      return !p || p.isAi || !p.connected;
    });
    if (!allRemainingOffline) return;
    const nowMs = Date.now();
    const cappedDeadline = nowMs + 5000;
    if (bp.turnDeadlineMs > cappedDeadline) {
      bp.turnDeadlineMs = cappedDeadline;
      this.armBpTurnTimer(room, 5000);
    }
  }

  private armBpTurnTimer(room: Room, delayMs: number): void {
    if (room.bpTurnTimer !== null) {
      clearTimeout(room.bpTurnTimer);
      room.bpTurnTimer = null;
    }
    room.bpTurnTimer = setTimeout(() => {
      room.bpTurnTimer = null;
      if (this.shuttingDown || room.state !== 'BP_DRAFT' || !room.bpState) return;
      this.handleBpTurnTimeout(room);
    }, Math.max(200, delayMs + 400));
    room.bpTurnTimer.unref();
  }

  private advanceBpStep(room: Room): void {
    const bp = room.bpState;
    if (!bp || room.state !== 'BP_DRAFT') return;
    this.clearBpTimers(room);

    bp.stepIndex += 1;
    bp.stepDoneSlots.clear();

    if (bp.stepIndex >= bp.steps.length) {
      bp.stage = 'ADJUST';
      bp.adjustReadySlots.clear();
      for (const p of room.slots.values()) {
        if (!p.isAi) p.ready = false;
      }
      bp.activeTeam = 0;
      bp.activeSlots = [];
      bp.hoverBySlot.clear();
      bp.turnDeadlineMs = Date.now() + 20000;
      this.broadcastRoomState(room);
      this.armBpTurnTimer(room, 20000);
      return;
    }

    const step = bp.steps[bp.stepIndex]!;
    if (bp.stage === 'BAN') bp.hoverBySlot.clear();
    bp.stage = step.stage;
    bp.activeTeam = step.team;
    bp.activeSlots = Array.from(step.slots);
    bp.turnDeadlineMs = Date.now() + step.durationMs;
    this.broadcastRoomState(room);

    const aiSlots = bp.activeSlots.filter((s) => {
      const p = room.slots.get(s);
      return !p || p.isAi;
    });
    if (aiSlots.length > 0) {
      room.bpAiTimer = setTimeout(() => {
        room.bpAiTimer = null;
        if (this.shuttingDown || room.state !== 'BP_DRAFT' || !room.bpState) return;
        const curBp = room.bpState;
        if (curBp.stage === 'BAN') {
          const picked = this.pickDeterministicBpHero(room, curBp);
          this.applyBpBanChoice(room, curBp.activeTeam as TeamId, picked.heroId, aiSlots[0]!);
          return;
        }
        if (curBp.stage === 'PICK') {
          for (const s of aiSlots) {
            if (curBp.stepDoneSlots.has(s)) continue;
            const aiPlayer = room.slots.get(s);
            if (!aiPlayer) continue;
            const chosen = this.pickDeterministicBpHero(room, curBp);
            const skinPool = chosen.nonDefaultSkins;
            const skinId = skinPool[Math.floor(curBp.rng() * skinPool.length)] ?? chosen.defaultSkinId;
            this.applyBpPickChoice(room, aiPlayer, chosen.heroId, skinId);
            if (room.bpState !== curBp || curBp.stage !== 'PICK') return;
          }
        }
      }, 600);
      room.bpAiTimer.unref();
    }

    const hasOnlineActiveHuman = bp.activeSlots.some((s) => {
      const p = room.slots.get(s);
      return Boolean(p && !p.isAi && p.connected);
    });
    if (!hasOnlineActiveHuman && aiSlots.length < bp.activeSlots.length) {
      bp.turnDeadlineMs = Date.now() + 5000;
      this.armBpTurnTimer(room, 5000);
    } else {
      this.armBpTurnTimer(room, step.durationMs);
    }
  }

  private handleBpTurnTimeout(room: Room): void {
    const bp = room.bpState;
    if (!bp || room.state !== 'BP_DRAFT') return;
    if (bp.stage === 'ADJUST') {
      this.launchMatchFromBp(room);
      return;
    }
    if (bp.stage === 'BAN') {
      const actorSlot = bp.activeSlots[0] ?? 0;
      const hover = bp.hoverBySlot.get(actorSlot) ?? 0;
      const validHover =
        hover > 0 &&
        REAL_BOT_HERO_BY_ID.has(hover) &&
        !bp.blueBans.includes(hover) &&
        !bp.redBans.includes(hover);
      this.applyBpBanChoice(room, bp.activeTeam as TeamId, validHover ? hover : 0, actorSlot);
      return;
    }
    if (bp.stage === 'PICK') {
      const timeoutStepIndex = bp.stepIndex;
      for (const s of Array.from(bp.activeSlots)) {
        if (bp.stepDoneSlots.has(s) || bp.lockedSlots.has(s)) continue;
        const p = room.slots.get(s);
        if (!p) continue;
        const hover = bp.hoverBySlot.get(s) ?? 0;
        const validHover =
          hover > 0 &&
          REAL_BOT_HERO_BY_ID.has(hover) &&
          !bp.blueBans.includes(hover) &&
          !bp.redBans.includes(hover) &&
          !this.isBpHeroPickedGlobally(room, bp, hover);
        if (validHover) {
          this.applyBpPickChoice(room, p, hover, defaultSkinIdForHero(hover));
        } else {
          const chosen = this.pickDeterministicBpHero(room, bp);
          this.applyBpPickChoice(room, p, chosen.heroId, chosen.defaultSkinId);
        }
        if (
          room.state !== 'BP_DRAFT' ||
          room.bpState !== bp ||
          bp.stage !== 'PICK' ||
          bp.stepIndex !== timeoutStepIndex
        ) {
          return;
        }
      }
    }
  }

  private tryLaunchReadyBp(room: Room): boolean {
    const bp = room.bpState;
    if (room.state !== 'BP_DRAFT' || bp?.stage !== 'ADJUST') return false;
    let hasHuman = false;
    for (const p of room.slots.values()) {
      if (p.isAi || !p.connected) continue;
      hasHuman = true;
      if (!bp.adjustReadySlots.has(p.slot)) return false;
    }
    if (!hasHuman) return false;
    this.launchMatchFromBp(room); // clears both draft timers before building the roster
    return true;
  }

  private launchMatchFromBp(room: Room): void {
    const bp = room.bpState;
    if (!bp || room.state !== 'BP_DRAFT') return;
    this.clearBpTimers(room);

    const nowMs = Date.now();
    room.lastActivityAtMs = nowMs;
    const randomSeed = bp.randomSeed || crypto.randomInt(1, 0x100000000);
    const matchId = `m_${nowMs}_${room.roomCode}_${crypto.randomBytes(4).toString('hex')}`;

    const roster: MatchRosterEntry[] = [];
    let humanCount = 0;
    let aiCount = 0;
    for (let slot = 0; slot < room.maxPlayers; slot++) {
      const p = room.slots.get(slot);
      if (!p) continue;
      if (p.heroId <= 0 || !REAL_BOT_HERO_BY_ID.has(p.heroId)) {
        const fallback = this.pickDeterministicBpHero(room, bp);
        p.heroId = fallback.heroId;
        p.skinId = fallback.defaultSkinId;
      }
      if (p.skinId <= 0) {
        p.skinId = defaultSkinIdForHero(p.heroId);
      }
      p.stoneIds = normalizeStoneIds(p.stoneIds);
      p.loaded = p.isAi;
      p.autoAiHosted = false;
      p.pendingAutoAiRestore = false;
      p.voteExcluded = false;
      p.pendingVoteActiveRestore = false;
      if (p.isAi) aiCount += 1;
      else humanCount += 1;
      roster.push({
        slot: p.slot,
        player_num_id: p.slot + 1,
        team: p.team,
        player_id: p.playerId,
        nickname: p.nickname,
        is_ai: p.isAi,
        ai_difficulty: p.aiDifficulty,
        hero_id: p.heroId,
        skin_id: p.skinId,
        summoner_skill_id: p.summonerSkillId,
        summoner_skill_2: p.summonerSkill2,
        stone_ids: Array.from(p.stoneIds),
      });
    }

    room.bpState = null;
    room.state = 'LOADING';
    this.syncVoiceRoom(room);
    this.social.changed();
    room.matchId = matchId;
    room.randomSeed = randomSeed;
    room.loadingStartedAtMs = nowMs;
    room.currentFrame = 0;
    room.nextInputSeq = 0;
    room.pendingInputs = [];
    room.pendingCmdCountBySlot.clear();
    room.frameHistory = [];
    room.frameHistoryBytes = 0;
    room.earliestBufferedFrame = 1;
    room.battleStartedAtMs = null;
    room.frameHashBuckets.clear();
    room.recordedHashHistory.clear();
    room.mustPersistReplay = false;
    room.firstDesyncFrame = null;
    room.desyncReportCount = 0;
    room.reportedDesyncKeys.clear();
    room.desyncDiagRequested = false;
    room.desyncDiagLoggedSlots.clear();
    room.pendingEndMatchVotes.clear();
    room.lastSyncedOkLogFrame = 0;

    const matchInit: MatchInitPayload = {
      room_code: room.roomCode,
      match_id: matchId,
      mode: room.mode,
      map_id: room.mapId,
      ranked: room.ranked,
      mainland_play_type: room.mainlandPlayType,
      random_seed: randomSeed,
      tick_ms: this.config.tickMs,
      load_timeout_ms: this.config.loadTimeoutMs,
      roster,
    };
    room.matchInit = matchInit;

    logger.info('MATCH', 'match_starting_from_bp', {
      roomCode: room.roomCode,
      matchId,
      mode: room.mode,
      mapId: room.mapId,
      playType: room.mainlandPlayType,
      randomSeed,
      humans: humanCount,
      ais: aiCount,
      totalRoster: roster.length,
    });

    this.broadcastJsonToRoom(room, MsgType.MATCH_INIT, matchInit);
    this.clearLoadTimer(room);
    room.loadTimeoutTimer = setTimeout(() => {
      room.loadTimeoutTimer = null;
      if (this.shuttingDown || room.state !== 'LOADING') return;
      if (this.countNonLeftHumans(room) === 0) {
        this.destroyRoom(room, 'all_humans_left_during_loading');
        return;
      }
      this.beginBattle(room, true);
    }, this.config.loadTimeoutMs);
    room.loadTimeoutTimer.unref();
  }

  private findTeamHeroConflict(
    room: Room,
    team: TeamId,
    heroId: number,
    excludePlayerId: string,
  ): RoomPlayer | null {
    if (room.mapId === 1914 || heroId <= 0) {
      return null;
    }
    for (const other of room.slots.values()) {
      if (
        other.playerId !== excludePlayerId &&
        other.team === team &&
        other.heroId === heroId
      ) {
        return other;
      }
    }
    return null;
  }

  private isHeroTakenOnTeam(
    room: Room,
    team: TeamId,
    heroId: number,
    excludePlayerId: string,
  ): boolean {
    return this.findTeamHeroConflict(room, team, heroId, excludePlayerId) !== null;
  }

  private handleFrameStateHash(session: ClientSession, payload: Buffer): void {
    if (
      session.roomCode &&
      this.replayRunner.hasVirtualRoom(session.roomCode)
    ) {
      this.replayRunner.handleVirtualFrameStateHash(session, payload);
      return;
    }
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.FRAME_STATE_HASH,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;
    if (room.state !== 'IN_BATTLE') {
      return;
    }

    const decoded = decodeFrameStateHashPayload(payload);
    const frameNo = decoded.frameNo;
    // Reject invalid/stale/future client frameNo so spoofed or old replay hashes cannot corrupt live buckets
    const minAcceptedFrame = Math.max(1, room.currentFrame - HASH_HISTORY_FRAMES);
    if (frameNo < minAcceptedFrame || frameNo > room.currentFrame + HASH_LOOKAHEAD_FRAMES) {
      return;
    }

    if (
      player.voteExcluded &&
      Math.max(0, room.currentFrame - frameNo) < 300
    ) {
      player.voteExcluded = false;
      player.pendingVoteActiveRestore = true;
    }

    if (
      !room.recordedHashHistory.has(frameNo) &&
      room.recordedHashHistory.size < 4096
    ) {
      room.recordedHashHistory.set(frameNo, {
        frame: frameNo,
        totalHex: decoded.totalHex,
        posHex: decoded.posHex,
        hpHex: decoded.hpHex,
        goldHex: decoded.goldHex,
        rngHex: decoded.rngHex,
      });
    }

    let bucket = room.frameHashBuckets.get(frameNo);
    if (!bucket) {
      bucket = new Map<number, FrameHashSample>();
      room.frameHashBuckets.set(frameNo, bucket);
    }

    const sample: FrameHashSample = {
      slot: player.slot,
      playerId: player.playerId,
      nickname: player.nickname,
      totalHex: decoded.totalHex,
      posHex: decoded.posHex,
      hpHex: decoded.hpHex,
      goldHex: decoded.goldHex,
      rngHex: decoded.rngHex,
    };
    bucket.set(player.slot, sample);

    // Compare against majority-vote baseline when bucket.size >= 3 (else first recorded slot)
    if (bucket.size >= 2) {
      let baseline: FrameHashSample | null = null;
      if (bucket.size >= 3) {
        const hexCounts = new Map<string, number>();
        for (const entry of bucket.values()) {
          hexCounts.set(entry.totalHex, (hexCounts.get(entry.totalHex) ?? 0) + 1);
        }
        let majorityHex = '';
        let maxCount = 0;
        for (const [hex, count] of hexCounts.entries()) {
          if (count > maxCount) {
            maxCount = count;
            majorityHex = hex;
          }
        }
        for (const entry of bucket.values()) {
          if (entry.totalHex === majorityHex) {
            baseline = entry;
            break;
          }
        }
      } else {
        baseline = bucket.values().next().value ?? null;
      }

      let allMatch = true;
      for (const entry of bucket.values()) {
        if (!baseline || entry.slot === baseline.slot) {
          continue;
        }
        if (entry.totalHex !== baseline.totalHex) {
          allMatch = false;
          const diffFields: string[] = [];
          if (entry.posHex !== baseline.posHex) diffFields.push('pos');
          if (entry.hpHex !== baseline.hpHex) diffFields.push('hp');
          if (entry.goldHex !== baseline.goldHex) diffFields.push('gold');
          if (entry.rngHex !== baseline.rngHex) diffFields.push('rng');
          if (diffFields.length === 0) diffFields.push('other');

          const isFirst =
            room.firstDesyncFrame === null || frameNo < room.firstDesyncFrame;
          if (isFirst) {
            room.firstDesyncFrame = frameNo;
            room.mustPersistReplay = true;
          }
          if (!room.desyncDiagRequested) {
            room.desyncDiagRequested = true;
            const diagReqPkt = encodeJsonPacket(MsgType.FRAME_DESYNC_DIAG, {
              frame: frameNo,
            });
            for (const p of room.slots.values()) {
              if (!p.isAi && p.connected && p.session !== null) {
                p.session.sendRaw(diagReqPkt);
              }
            }
          }
          const reportKey = `${frameNo}:${entry.slot}`;
          if (room.desyncReportCount < 300 && !room.reportedDesyncKeys.has(reportKey)) {
            room.reportedDesyncKeys.add(reportKey);
            room.desyncReportCount += 1;
            logger.error('MATCH', 'frame_state_hash_mismatch', {
              roomCode: room.roomCode,
              matchId: room.matchId,
              frame: frameNo,
              firstDesyncFrame: room.firstDesyncFrame,
              isFirstDesync: isFirst,
              diffFields: diffFields.join(','),
              baseSlot: baseline.slot,
              basePlayer: sanitizeLogString(baseline.nickname, 18),
              baseTotal: baseline.totalHex,
              basePos: baseline.posHex,
              baseHp: baseline.hpHex,
              baseGold: baseline.goldHex,
              baseRng: baseline.rngHex,
              diffSlot: entry.slot,
              diffPlayer: sanitizeLogString(entry.nickname, 18),
              diffTotal: entry.totalHex,
              diffPos: entry.posHex,
              diffHp: entry.hpHex,
              diffGold: entry.goldHex,
              diffRng: entry.rngHex,
            });
          }
        }
      }

      if (!allMatch && baseline) {
        this.opsMetrics.recordDesync(
          room, frameNo, baseline, bucket, HASH_HISTORY_FRAMES + HASH_LOOKAHEAD_FRAMES + 1,
        );
      }
      if (
        allMatch &&
        room.firstDesyncFrame === null &&
        frameNo >= room.lastSyncedOkLogFrame + 150
      ) {
        room.lastSyncedOkLogFrame = frameNo;
        logger.info('MATCH', 'frame_state_hash_ok', {
          roomCode: room.roomCode,
          matchId: room.matchId,
          frame: frameNo,
          comparedClients: bucket.size,
          totalHex: baseline ? baseline.totalHex : '',
        });
      }
    }

    // Prune stale buckets using authoritative room.currentFrame + evict smallest frameNo when over 64-bucket cap
    if (room.frameHashBuckets.size > 64) {
      const cutoff = room.currentFrame - HASH_HISTORY_FRAMES;
      for (const oldFrame of room.frameHashBuckets.keys()) {
        if (oldFrame < cutoff) {
          room.frameHashBuckets.delete(oldFrame);
        }
      }
      while (room.frameHashBuckets.size > 64) {
        let minFrame = Number.POSITIVE_INFINITY;
        for (const f of room.frameHashBuckets.keys()) {
          if (f < minFrame) minFrame = f;
        }
        if (!Number.isFinite(minFrame)) break;
        room.frameHashBuckets.delete(minFrame);
      }
    }
  }

  private handleFrameDesyncDiag(session: ClientSession, payload: Buffer): void {
    if (
      session.roomCode &&
      this.replayRunner.hasVirtualRoom(session.roomCode)
    ) {
      this.replayRunner.handleVirtualFrameDesyncDiag(session, payload);
      return;
    }
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.FRAME_DESYNC_DIAG,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;
    if (room.state !== 'IN_BATTLE') {
      return;
    }
    if (payload.length === 0 || payload.length > MAX_DESYNC_DIAG_PAYLOAD_BYTES) {
      return;
    }
    if (room.desyncDiagLoggedSlots.has(player.slot)) {
      return;
    }
    const logged = logFrameDesyncDiagPayload(
      {
        roomCode: room.roomCode,
        matchId: room.matchId,
        slot: player.slot,
        playerNickname: player.nickname,
        firstDesyncFrame: room.firstDesyncFrame,
      },
      payload,
    );
    if (logged) {
      room.desyncDiagLoggedSlots.add(player.slot);
    }
  }

  private persistRoomReplayBeforeClear(
    room: Room,
    winningTeam: number,
    endReason: string,
    endedAtMs: number,
  ): void {
    if (
      room.matchId === null ||
      room.matchInit === null ||
      room.frameHistory.length === 0
    ) {
      return;
    }
    const recordedHashes =
      room.recordedHashHistory.size > 0
        ? Array.from(room.recordedHashHistory.values()).sort(
            (a, b) => a.frame - b.frame,
          )
        : undefined;
    this.replayStore.persistIfEligibleFireAndForget({
      matchId: room.matchId,
      roomCode: room.roomCode,
      clientBuild:
        room.clientBuild > 0 ? room.clientBuild : this.config.minClientBuild,
      hotfixVersion: room.hotfixVersion,
      dataHash: room.dataHash || undefined,
      createdAtMs: room.createdAtMs,
      battleStartedAtMs: room.battleStartedAtMs,
      endedAtMs,
      earliestBufferedFrame: room.earliestBufferedFrame,
      finalFrame: room.currentFrame,
      winningTeam,
      endReason,
      firstDesyncFrame: room.firstDesyncFrame,
      mustPersistReplay: room.mustPersistReplay,
      matchInit: room.matchInit,
      frameHistory: room.frameHistory,
      recordedHashes,
    });
  }

  private destroyRoom(room: Room, reason: string): void {
    const prevState = room.state;
    const prevMatchId = room.matchId;
    const nowMs = Date.now();
    const ageSec = Number(((nowMs - room.createdAtMs) / 1000).toFixed(1));

    this.clearRoomTimers(room);
    this.persistRoomReplayBeforeClear(room, 0, reason, nowMs);
    for (const p of room.slots.values()) {
      if (p.session?.roomCode === room.roomCode) {
        p.session.sendJson(MsgType.LEAVE_ROOM_RESP, { ok: true, room_code: room.roomCode });
        p.session.roomCode = null;
        p.session.playerId = null;
      }
      this.clearPlayerLobbyGraceTimer(p);
    }
    room.frameHistory = [];
    room.frameHistoryBytes = 0;
    room.earliestBufferedFrame = 1;
    room.frameHashBuckets.clear();
    room.recordedHashHistory.clear();
    room.mustPersistReplay = false;
    room.reportedDesyncKeys.clear();
    room.desyncDiagLoggedSlots.clear();
    room.pendingEndMatchVotes.clear();
    room.pendingInputs = [];
    room.pendingCmdCountBySlot.clear();
    room.slots.clear();
    this.rooms.delete(room.roomCode);
    this.voiceRelay.removeRoom(room.roomCode);
    this.social.changed();

    logger.info('ROOM', 'room_destroyed', {
      roomCode: room.roomCode,
      mode: room.mode,
      mapId: room.mapId,
      prevState,
      matchId: prevMatchId,
      reason,
      ageSec,
      activeRooms: this.rooms.size,
    });
  }
}
