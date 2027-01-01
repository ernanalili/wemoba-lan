import { Buffer } from 'node:buffer';
import crypto from 'node:crypto';
import { performance } from 'node:perf_hooks';
import { type ServerConfig, validHotfixVersion } from './config.ts';
import { REAL_BOT_HERO_ROSTER } from './hero_roster.ts';
import { type LogFields, logger, sanitizeLogString } from './logger.ts';
import {
  type BattleLoadedReq,
  type BattleStartPayload,
  type DecodedFrameStateHash,
  decodeFrameStateHashPayload,
  decodeReplayReqPayload,
  type EndMatchReq,
  encodeFrameBroadcastPayload,
  encodeJsonPacket,
  encodePacket,
  encodeReplayRespPayload,
  type FrameDesyncDiagHeroEntry,
  type FrameDesyncDiagReportPayload,
  isAramMap,
  type JoinRoomReq,
  type JoinRoomResp,
  type LeaveRoomResp,
  MODE_SPECS,
  type MatchEndedPayload,
  type MatchInitPayload,
  type MatchMode,
  type MatchRosterEntry,
  MsgType,
  type PlayerPublicView,
  type ReconnectReq,
  type ReconnectResp,
  type ReplayControlSpec,
  type ReplayPassLabel,
  type RoomChatBroadcastPayload,
  type RoomPhase,
  type RoomSnapshot,
  type TeamId,
  parseJsonPayload,
} from './protocol.ts';
import type {
  LoadedWmrReplay,
  ReplayStore,
  WmrRecordedHashEntry,
} from './replay_store.ts';
import type { ClientSession } from './room_manager.ts';

export const MAX_DESYNC_DIAG_PAYLOAD_BYTES = 15360; // 15 KB (< 16 KB MAX_C2S_PACKET_LENGTH)
const LOG_FIELD_SAFE_CHUNK_CHARS = 140; // Safely below logger.ts 160-char sanitizeLogString limit
const VIRTUAL_REPLAY_BACKPRESSURE_BYTES = 256 * 1024;
const DEFAULT_REPLAY_SPEED_MULT = 4;
const PASS2_TARGET_FPS = 20;
const PASS1_TARGET_FPS = 60;
const PASS2_CAMERA_PATROL_FRAMES = 75; // 5.0s @ 15Hz
const AUTOTEST_DEFAULT_MAX_FRAMES = 18000; // 20 min @ 15Hz
const POST_FEED_SETTLE_WAIT_MS = 15000;
const DESYNC_DIAG_WAIT_MS = 3000;
const VIRTUAL_ROOM_IDLE_TTL_MS = 90000;
const DEFAULT_SUITE_BASE_SEED = 0x20261224;

// High-complexity movement/projectile heroes used to pad the final 73->80 10-hero batch without duplicates
const AUTOTEST_WRAP_HERO_IDS: readonly number[] = [
  23, 38, 53, 56, 60, 67, 83, 88, 62, 41,
];

const BASE_HERO_KEYS = new Set<string>([
  'id',
  'x',
  'z',
  'hp',
  'st',
  'aim',
  'd',
  'm',
  'cm',
  'lv',
]);

const BASE_TOP_KEYS = new Set<string>([
  'frame',
  'actualFrame',
  'rngCnt',
  'heroes',
  'sc',
  'ev',
]);

function mix32(raw: number): number {
  let x = raw >>> 0;
  x = (x ^ (x >>> 16)) >>> 0;
  x = Math.imul(x, 0x7feb352d) >>> 0;
  x = (x ^ (x >>> 15)) >>> 0;
  x = Math.imul(x, 0x846ca68b) >>> 0;
  x = (x ^ (x >>> 16)) >>> 0;
  return x;
}

function serializeCompactValue(val: unknown): string {
  if (typeof val === 'string') {
    return val;
  }
  try {
    return JSON.stringify(val);
  } catch {
    return String(val);
  }
}

function appendChunkedField(
  fields: LogFields,
  key: string,
  rawVal: unknown,
): void {
  const text = serializeCompactValue(rawVal)
    .replace(/[\u0000-\u001f\u007f]+/g, ' ')
    .trim();
  if (text.length === 0) {
    return;
  }
  const chars = Array.from(text);
  if (chars.length <= LOG_FIELD_SAFE_CHUNK_CHARS) {
    fields[key] = text;
    return;
  }
  let part = 0;
  for (let idx = 0; idx < chars.length; idx += LOG_FIELD_SAFE_CHUNK_CHARS) {
    const slice = chars
      .slice(idx, idx + LOG_FIELD_SAFE_CHUNK_CHARS)
      .join('');
    fields[part === 0 ? key : `${key}_p${part}`] = slice;
    part += 1;
  }
}

export interface DesyncDiagLogContext {
  readonly roomCode: string;
  readonly matchId: string | null;
  readonly slot: number;
  readonly playerNickname: string;
  readonly firstDesyncFrame: number | null;
  readonly passLabel?: string;
}

/**
 * Shared 15 KB `0x35 FRAME_DESYNC_DIAG` parser & structured logger:
 *   1. Always emits the 100% legacy-compatible `frame_desync_diag` log line (`h0..h9`).
 *   2. Whenever extended black-box fields exist (`heroes[i].b / cd / op / ma`, top-level `sc` 16-frame
 *      sub-stage CRCs, `ev` 32-entry mutation ring buffer, or custom keys), emits structured
 *      `frame_desync_diag_ext` log lines with chunked <=140-char values so logger.ts never truncates data.
 */
export function logFrameDesyncDiagPayload(
  ctx: DesyncDiagLogContext,
  payload: Buffer,
): boolean {
  if (payload.length === 0 || payload.length > MAX_DESYNC_DIAG_PAYLOAD_BYTES) {
    return false;
  }

  let diagFrame = 0;
  const baseFields: LogFields = {
    roomCode: ctx.roomCode,
    matchId: ctx.matchId,
    slot: ctx.slot,
    player: sanitizeLogString(ctx.playerNickname, 18),
    firstDesyncFrame: ctx.firstDesyncFrame,
    ...(ctx.passLabel ? { pass: ctx.passLabel } : {}),
  };

  let parsedObj: Record<string, unknown> | null = null;
  let actualFrame = 0;

  try {
    const parsed = JSON.parse(
      payload.toString('utf8'),
    ) as FrameDesyncDiagReportPayload & Record<string, unknown>;
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      parsedObj = parsed;
      if (typeof parsed.frame === 'number' && Number.isFinite(parsed.frame)) {
        diagFrame = Math.trunc(parsed.frame);
      }
      actualFrame =
        typeof parsed.actualFrame === 'number' &&
        Number.isFinite(parsed.actualFrame)
          ? Math.trunc(parsed.actualFrame)
          : diagFrame;
      const rngCnt =
        typeof parsed.rngCnt === 'number' && Number.isFinite(parsed.rngCnt)
          ? Math.trunc(parsed.rngCnt)
          : 0;
      baseFields.diagFrame = diagFrame;
      baseFields.actualFrame = actualFrame;
      baseFields.rngCnt = rngCnt;
      baseFields.bytes = payload.length;

      if (Array.isArray(parsed.heroes)) {
        const maxHeroes = Math.min(parsed.heroes.length, 12);
        for (let i = 0; i < maxHeroes; i++) {
          const h = parsed.heroes[i] as FrameDesyncDiagHeroEntry | null;
          if (!h || typeof h !== 'object') continue;
          const id =
            typeof h.id === 'number' && Number.isFinite(h.id)
              ? Math.trunc(h.id)
              : 0;
          const x =
            typeof h.x === 'number' && Number.isFinite(h.x)
              ? Math.trunc(h.x)
              : 0;
          const z =
            typeof h.z === 'number' && Number.isFinite(h.z)
              ? Math.trunc(h.z)
              : 0;
          const hp =
            typeof h.hp === 'number' && Number.isFinite(h.hp)
              ? Math.trunc(h.hp)
              : 0;
          const st =
            typeof h.st === 'number' && Number.isFinite(h.st)
              ? Math.trunc(h.st)
              : -1;
          const aim =
            typeof h.aim === 'number' && Number.isFinite(h.aim)
              ? Math.trunc(h.aim)
              : 0;
          const d =
            typeof h.d === 'number' && Number.isFinite(h.d)
              ? Math.trunc(h.d)
              : 0;
          const m =
            typeof h.m === 'number' && Number.isFinite(h.m)
              ? Math.trunc(h.m)
              : 0;
          const cm =
            typeof h.cm === 'number' && Number.isFinite(h.cm)
              ? Math.trunc(h.cm)
              : 0;
          const lv =
            typeof h.lv === 'number' && Number.isFinite(h.lv)
              ? Math.trunc(h.lv)
              : 0;
          baseFields[`h${i}`] =
            `id=${id},x=${x},z=${z},hp=${hp},st=${st},aim=${aim},d=${d},m=${m},cm=${cm},lv=${lv}`;
        }
      } else {
        baseFields.raw = sanitizeLogString(payload.toString('utf8'), 150);
      }
    } else {
      baseFields.raw = sanitizeLogString(payload.toString('utf8'), 150);
    }
  } catch {
    baseFields.raw = sanitizeLogString(payload.toString('utf8'), 150);
  }

  logger.error('MATCH', 'frame_desync_diag', baseFields);

  if (!parsedObj) {
    return true;
  }

  const extHeaderBase = (): LogFields => ({
    roomCode: ctx.roomCode,
    matchId: ctx.matchId,
    slot: ctx.slot,
    player: sanitizeLogString(ctx.playerNickname, 18),
    diagFrame,
    actualFrame,
    firstDesyncFrame: ctx.firstDesyncFrame,
    ...(ctx.passLabel ? { pass: ctx.passLabel } : {}),
  });

  // 1. Hero-level extended black-box fields: b (Buff), cd (Cooldowns), op (Operation), ma (MoveAgent) + extras
  if (Array.isArray(parsedObj.heroes)) {
    const maxHeroes = Math.min(parsedObj.heroes.length, 12);
    for (let i = 0; i < maxHeroes; i++) {
      const h = parsedObj.heroes[i] as
        | (FrameDesyncDiagHeroEntry & Record<string, unknown>)
        | null;
      if (!h || typeof h !== 'object') continue;

      const hasKnownExt =
        h.b !== undefined ||
        h.cd !== undefined ||
        h.op !== undefined ||
        h.ma !== undefined;
      const extraHeroKeys = Object.keys(h).filter(
        (k) =>
          !BASE_HERO_KEYS.has(k) &&
          k !== 'b' &&
          k !== 'cd' &&
          k !== 'op' &&
          k !== 'ma',
      );
      if (!hasKnownExt && extraHeroKeys.length === 0) {
        continue;
      }

      const heroId =
        typeof h.id === 'number' && Number.isFinite(h.id)
          ? Math.trunc(h.id)
          : 0;
      const heroFields: LogFields = {
        ...extHeaderBase(),
        section: 'hero',
        heroIdx: i,
        heroId,
      };
      if (h.b !== undefined) appendChunkedField(heroFields, 'b', h.b);
      if (h.cd !== undefined) appendChunkedField(heroFields, 'cd', h.cd);
      if (h.op !== undefined) appendChunkedField(heroFields, 'op', h.op);
      if (h.ma !== undefined) appendChunkedField(heroFields, 'ma', h.ma);
      for (const ek of extraHeroKeys) {
        appendChunkedField(heroFields, `x_${ek}`, h[ek]);
      }
      logger.error('MATCH', 'frame_desync_diag_ext', heroFields);
    }
  }

  // 2. Top-level sc: 16-frame sub-stage CRCs
  if (parsedObj.sc !== undefined && parsedObj.sc !== null) {
    const scFields: LogFields = {
      ...extHeaderBase(),
      section: 'sc',
    };
    if (Array.isArray(parsedObj.sc)) {
      scFields.scCount = parsedObj.sc.length;
      const cap = Math.min(parsedObj.sc.length, 32);
      for (let i = 0; i < cap; i++) {
        appendChunkedField(scFields, `sc${i}`, parsedObj.sc[i]);
      }
    } else {
      appendChunkedField(scFields, 'sc', parsedObj.sc);
    }
    logger.error('MATCH', 'frame_desync_diag_ext', scFields);
  }

  // 3. Top-level ev: 32-entry ring buffer of state mutation events
  if (parsedObj.ev !== undefined && parsedObj.ev !== null) {
    if (Array.isArray(parsedObj.ev)) {
      const totalEv = Math.min(parsedObj.ev.length, 64);
      // Group 8 events per line so 32 events fit in 4 crisp, untruncated structured lines
      const batchSize = 8;
      for (let start = 0; start < totalEv; start += batchSize) {
        const end = Math.min(totalEv, start + batchSize);
        const evFields: LogFields = {
          ...extHeaderBase(),
          section: 'ev',
          evCount: parsedObj.ev.length,
          evRange: `${start}..${end - 1}`,
        };
        for (let idx = start; idx < end; idx++) {
          appendChunkedField(evFields, `ev${idx}`, parsedObj.ev[idx]);
        }
        logger.error('MATCH', 'frame_desync_diag_ext', evFields);
      }
      if (totalEv === 0) {
        logger.error('MATCH', 'frame_desync_diag_ext', {
          ...extHeaderBase(),
          section: 'ev',
          evCount: 0,
        });
      }
    } else {
      const evFields: LogFields = {
        ...extHeaderBase(),
        section: 'ev',
      };
      appendChunkedField(evFields, 'ev', parsedObj.ev);
      logger.error('MATCH', 'frame_desync_diag_ext', evFields);
    }
  }

  // 4. Any additional top-level extension fields
  const extraTopKeys = Object.keys(parsedObj).filter(
    (k) => !BASE_TOP_KEYS.has(k),
  );
  if (extraTopKeys.length > 0) {
    const extraFields: LogFields = {
      ...extHeaderBase(),
      section: 'extra',
    };
    for (const k of extraTopKeys) {
      appendChunkedField(extraFields, k, parsedObj[k]);
    }
    logger.error('MATCH', 'frame_desync_diag_ext', extraFields);
  }

  return true;
}

interface AutotestSuiteSpec {
  readonly suiteId: string;
  readonly hotfixVersion: string;
  readonly baseSeed: number;
  readonly mapId: number;
  readonly totalRounds: number;
  readonly batchesPerRound: number;
  readonly maxFramesPerMatch: number;
  roundIdx: number;
  batchIdx: number;
  passedBatches: number;
  desyncedBatches: number;
}

interface VirtualReplayRoom {
  readonly roomCode: string;
  readonly jobId: string;
  readonly kind: 'file_replay' | 'autotest';
  readonly passLabel: ReplayPassLabel;
  readonly mode: MatchMode;
  readonly mapId: number;
  readonly mainlandPlayType: number;
  readonly randomSeed: number;
  readonly baseTickMs: number;
  readonly speedMult: number;
  readonly targetFps: number;
  readonly cameraPatrolFrames: number;
  readonly targetSlot: number;
  readonly targetTeam: TeamId;
  readonly clientBuild: number;
  readonly hotfixVersion: string;
  readonly dataHash: string;
  readonly baseRoster: MatchRosterEntry[];
  readonly matchId: string;
  readonly createdAtMs: number;

  // Recorded frames (for file_replay & autotest pass2); null during autotest pass1 live generation
  readonly recordedFrames: Buffer[] | null;
  readonly maxFrames: number;

  state: RoomPhase;
  playerId: string;
  nickname: string;
  session: ClientSession | null;
  connected: boolean;
  loaded: boolean;
  battleStartedAtMs: number | null;
  currentFrame: number;
  frameHistory: Buffer[];
  firstDesyncFrame: number | null;
  desyncDiagRequested: boolean;
  desyncDiagReceived: boolean;
  finishing: boolean;

  readonly recordedHashes: Map<number, DecodedFrameStateHash>;
  readonly pass1BaselineHashes: ReadonlyMap<number, DecodedFrameStateHash> | null;
  readonly loadedReplay: LoadedWmrReplay | null;
  readonly autotestSuite: AutotestSuiteSpec | null;

  tickTimer: NodeJS.Timeout | null;
  nextTickDeadlinePerf: number;
  loadTimeoutTimer: NodeJS.Timeout | null;
  settleTimer: NodeJS.Timeout | null;
  diagWaitTimer: NodeJS.Timeout | null;
  idleExpireTimer: NodeJS.Timeout | null;
}

export interface ReplayRunnerHostBridge {
  requiredHotfixVersion(): string;
  originHotfixVersion(roomCode: string): string | undefined;
  isRoomCodeInUse(roomCode: string): boolean;
  canLaunchVirtualFromOriginLobby(
    roomCode: string,
    session: ClientSession,
  ): boolean;
  evictOriginLobbyForVirtualLaunch(
    roomCode: string,
    session: ClientSession,
    reason: string,
  ): void;
}

export class ReplayRunner {
  private readonly config: ServerConfig;
  private readonly replayStore: ReplayStore;
  private readonly bridge: ReplayRunnerHostBridge;
  private readonly virtualRooms = new Map<string, VirtualReplayRoom>();
  private shuttingDown = false;

  constructor(
    config: ServerConfig,
    replayStore: ReplayStore,
    bridge: ReplayRunnerHostBridge,
  ) {
    this.config = config;
    this.replayStore = replayStore;
    this.bridge = bridge;
  }

  hasVirtualRoom(roomCode: string): boolean {
    return this.virtualRooms.has(roomCode);
  }

  getVirtualRoomCount(): number {
    return this.virtualRooms.size;
  }

  shutdownAll(): void {
    this.shuttingDown = true;
    for (const vroom of Array.from(this.virtualRooms.values())) {
      this.destroyVirtualRoom(vroom, 'server_shutdown');
    }
    this.virtualRooms.clear();
  }

  /**
   * Intercepts host lobby chat commands (`!replay ...` and `!autotest ...`).
   * Returns true if the message was a replay/autotest command (so RoomManager does not broadcast it as regular chat).
   */
  tryHandleLobbyChatCommand(
    session: ClientSession,
    originRoomCode: string,
    isHost: boolean,
    connectedHumanCount: number,
    clientBuild: number,
    dataHash: string,
    playerId: string,
    nickname: string,
    rawText: string,
  ): boolean {
    const trimmed = rawText.trim();
    if (!trimmed.startsWith('!')) {
      return false;
    }
    const tokens = trimmed.split(/\s+/).filter((t) => t.length > 0);
    if (tokens.length === 0) {
      return false;
    }
    const cmd = tokens[0]!.toLowerCase();
    if (cmd !== '!replay' && cmd !== '!autotest') {
      return false;
    }

    if (!isHost) {
      this.sendSystemChatNotice(
        session,
        originRoomCode,
        '仅房主可执行 !replay 或 !autotest 验证指令',
      );
      return true;
    }

    if (connectedHumanCount > 1) {
      this.sendSystemChatNotice(
        session,
        originRoomCode,
        '单机左右互搏回放/压测仅限单人房间启动，请先移出其他真人玩家',
      );
      return true;
    }

    if (cmd === '!replay') {
      const targetArg = tokens[1] ?? 'latest';
      const speedArg = tokens[2];
      const speedMult = this.parseSpeedMultArg(speedArg);
      void this.launchFileReplayJob(
        session,
        originRoomCode,
        clientBuild,
        dataHash,
        playerId,
        nickname,
        targetArg,
        speedMult,
      );
      return true;
    }

    // cmd === '!autotest'
    const arg1 = tokens[1];
    const arg2 = tokens[2];
    void this.launchAutotestSuiteJob(
      session,
      originRoomCode,
      clientBuild,
      dataHash,
      playerId,
      nickname,
      arg1,
      arg2,
    );
    return true;
  }

  private parseSpeedMultArg(raw: string | undefined): number {
    if (!raw) {
      return DEFAULT_REPLAY_SPEED_MULT;
    }
    const cleaned = raw.trim().toLowerCase().replace(/x$/, '');
    const parsed = Number.parseInt(cleaned, 10);
    if (parsed === 1 || parsed === 2 || parsed === 4 || parsed === 6) {
      return parsed;
    }
    return DEFAULT_REPLAY_SPEED_MULT;
  }

  private async launchFileReplayJob(
    session: ClientSession,
    originRoomCode: string,
    clientBuild: number,
    dataHash: string,
    playerId: string,
    nickname: string,
    query: string,
    speedMult: number,
  ): Promise<void> {
    if (this.shuttingDown || session.closed) {
      return;
    }

    let loaded: LoadedWmrReplay | null;
    try {
      loaded = await this.replayStore.loadReplay(query);
    } catch (err) {
      this.sendSystemChatNotice(
        session,
        originRoomCode,
        `加载录像失败: ${(err as Error).message}`,
      );
      return;
    }

    if (!loaded || loaded.framePayloads.length === 0) {
      this.sendSystemChatNotice(
        session,
        originRoomCode,
        `未找到可回放的 .wmr.gz 录像 (${query})`,
      );
      return;
    }

    if (loaded.firstFrameNo !== 1) {
      this.sendSystemChatNotice(
        session,
        originRoomCode,
        `录像 ${loaded.fileName} 起始帧为 #${loaded.firstFrameNo}（已裁剪残缺），无法从头回放`,
      );
      return;
    }

    const replayDataHash = (loaded.header.dataHash ?? '').trim();
    const clientDataHash = dataHash.trim();
    if (
      (replayDataHash.length > 0 || clientDataHash.length > 0) &&
      replayDataHash !== clientDataHash
    ) {
      this.sendSystemChatNotice(
        session,
        originRoomCode,
        `数据补丁不一致（本机 ${clientDataHash || '原版'}，录像 ${replayDataHash || '原版'}），无法启动回放`,
      );
      return;
    }

    if (this.shuttingDown || session.closed || session.roomCode !== originRoomCode) {
      return;
    }

    if (!this.bridge.canLaunchVirtualFromOriginLobby(originRoomCode, session)) {
      this.sendSystemChatNotice(
        session,
        originRoomCode,
        '源房间已开局或已有其他真人玩家加入，取消启动回放',
      );
      return;
    }

    // Old recordings have no version field. Pin them to the source room, never to a later ping.
    const hotfixVersion = this.bridge.originHotfixVersion(originRoomCode);
    if (hotfixVersion === undefined) return;
    const required = this.bridge.requiredHotfixVersion();
    if ((loaded.header.hotfix_version !== undefined && loaded.header.hotfix_version !== hotfixVersion) ||
        (required && required !== hotfixVersion)) {
      this.sendSystemChatNotice(session, originRoomCode, '录像与当前热更新版本不一致，无法启动回放');
      return;
    }
    const init = loaded.header.match_init;
    const jobId = `rp_${Date.now()}_${crypto.randomBytes(3).toString('hex')}`;
    const vroomCode = this.allocateVirtualRoomCode();
    const maxFrames = Math.max(
      loaded.lastFrameNo,
      loaded.framePayloads.length,
      1,
    );

    const vroom = this.createVirtualRoom({
      roomCode: vroomCode,
      jobId,
      kind: 'file_replay',
      passLabel: 'pass1',
      mode: init.mode,
      mapId: init.map_id,
      mainlandPlayType: init.mainland_play_type,
      randomSeed: init.random_seed >>> 0 || 1,
      baseTickMs: init.tick_ms > 0 ? init.tick_ms : this.config.tickMs,
      speedMult,
      targetFps: PASS1_TARGET_FPS,
      cameraPatrolFrames: 0,
      targetSlot: 0,
      targetTeam: 1,
      clientBuild:
        clientBuild > 0
          ? clientBuild
          : loaded.header.client_build || this.config.minClientBuild,
      hotfixVersion,
      dataHash: replayDataHash || clientDataHash,
      baseRoster: init.roster,
      matchId: `rp1_${init.match_id.slice(0, 40)}_${crypto.randomBytes(2).toString('hex')}`,
      recordedFrames: loaded.framePayloads,
      maxFrames,
      playerId,
      nickname,
      pass1BaselineHashes: null,
      loadedReplay: loaded,
      autotestSuite: null,
    });

    this.virtualRooms.set(vroom.roomCode, vroom);
    this.sendSystemChatNotice(
      session,
      originRoomCode,
      `已加载录像 ${loaded.fileName} (${loaded.framePayloads.length}帧, ${speedMult}x)，即将启动 Pass 1 (蓝方@60fps)...`,
    );
    this.bridge.evictOriginLobbyForVirtualLaunch(
      originRoomCode,
      session,
      'upgrade_to_virtual_replay',
    );
    this.bindAndStartLoadingVirtualRoom(vroom, session, false);
  }

  private async launchAutotestSuiteJob(
    session: ClientSession,
    originRoomCode: string,
    clientBuild: number,
    dataHash: string,
    playerId: string,
    nickname: string,
    arg1: string | undefined,
    arg2: string | undefined,
  ): Promise<void> {
    if (this.shuttingDown || session.closed) {
      return;
    }

    let baseSeed = DEFAULT_SUITE_BASE_SEED;
    let totalRounds = 1;
    let mapId = 1902;

    for (const rawArg of [arg1, arg2]) {
      if (!rawArg) continue;
      const lower = rawArg.trim().toLowerCase();
      if (lower === 'loop' || lower === 'overnight') {
        totalRounds = 50;
      } else if (lower.startsWith('map=')) {
        const parsedMap = Number.parseInt(lower.slice(4), 10);
        if (
          parsedMap === 1901 ||
          parsedMap === 1902 ||
          isAramMap(parsedMap) ||
          parsedMap === 1913 ||
          parsedMap === 1914
        ) {
          mapId = parsedMap;
        }
      } else if (lower.startsWith('rounds=')) {
        const r = Number.parseInt(lower.slice(7), 10);
        if (Number.isInteger(r) && r >= 1 && r <= 500) {
          totalRounds = r;
        }
      } else if (/^(0x[0-9a-f]+|\d+)$/i.test(lower)) {
        const parsedNum = lower.startsWith('0x')
          ? Number.parseInt(lower.slice(2), 16)
          : Number.parseInt(lower, 10);
        if (
          parsedNum === 1901 ||
          parsedNum === 1902 ||
          isAramMap(parsedNum) ||
          parsedNum === 1913 ||
          parsedNum === 1914
        ) {
          mapId = parsedNum;
        } else if (Number.isFinite(parsedNum) && parsedNum > 0) {
          baseSeed = parsedNum >>> 0;
        }
      }
    }

    const batchesPerRound = Math.max(
      1,
      Math.ceil(REAL_BOT_HERO_ROSTER.length / 10),
    );
    const hotfixVersion = this.bridge.originHotfixVersion(originRoomCode);
    if (hotfixVersion === undefined) return;
    const suite: AutotestSuiteSpec = {
      suiteId: `at_${Date.now()}_${crypto.randomBytes(2).toString('hex')}`,
      hotfixVersion,
      baseSeed: baseSeed >>> 0 || DEFAULT_SUITE_BASE_SEED,
      mapId,
      totalRounds,
      batchesPerRound,
      maxFramesPerMatch: AUTOTEST_DEFAULT_MAX_FRAMES,
      roundIdx: 0,
      batchIdx: 0,
      passedBatches: 0,
      desyncedBatches: 0,
    };

    const vroom = this.createAutotestPass1VirtualRoom(
      suite,
      clientBuild > 0 ? clientBuild : this.config.minClientBuild,
      dataHash,
      playerId,
      nickname,
    );
    this.virtualRooms.set(vroom.roomCode, vroom);

    this.sendSystemChatNotice(
      session,
      originRoomCode,
      `启动 ${REAL_BOT_HERO_ROSTER.length} 英雄 10-AI 左右互搏压测 (共 ${batchesPerRound} 批/轮 × ${totalRounds} 轮, 4x倍速, map=${mapId})...`,
    );
    this.bridge.evictOriginLobbyForVirtualLaunch(
      originRoomCode,
      session,
      'upgrade_to_autotest_suite',
    );
    this.bindAndStartLoadingVirtualRoom(vroom, session, false);
  }

  private createAutotestPass1VirtualRoom(
    suite: AutotestSuiteSpec,
    clientBuild: number,
    dataHash: string,
    playerId: string,
    nickname: string,
  ): VirtualReplayRoom {
    const batchSeed =
      mix32(
        (suite.baseSeed ^
          Math.imul(suite.roundIdx + 1, 0x9e3779b9) ^
          Math.imul(suite.batchIdx + 1, 0x85ebca6b)) >>>
          0,
      ) || 1;

    const roster = this.buildAutotest10AiRoster(
      suite.roundIdx,
      suite.batchIdx,
      suite.mapId,
      batchSeed,
    );
    const roomCode = this.allocateVirtualRoomCode();
    const matchId = `${suite.suiteId}_r${suite.roundIdx}_b${suite.batchIdx}_p1`;

    return this.createVirtualRoom({
      roomCode,
      jobId: `${suite.suiteId}_r${suite.roundIdx}_b${suite.batchIdx}`,
      kind: 'autotest',
      passLabel: 'pass1',
      mode: '5v5',
      mapId: suite.mapId,
      mainlandPlayType: 11,
      randomSeed: batchSeed,
      baseTickMs: this.config.tickMs,
      speedMult: DEFAULT_REPLAY_SPEED_MULT,
      targetFps: PASS1_TARGET_FPS,
      cameraPatrolFrames: 0,
      targetSlot: 0,
      targetTeam: 1,
      clientBuild,
      dataHash,
      hotfixVersion: suite.hotfixVersion,
      baseRoster: roster,
      matchId,
      recordedFrames: null,
      maxFrames: suite.maxFramesPerMatch,
      playerId,
      nickname,
      pass1BaselineHashes: null,
      loadedReplay: null,
      autotestSuite: suite,
    });
  }

  private buildAutotest10AiRoster(
    roundIdx: number,
    batchIdx: number,
    mapId: number,
    batchSeed: number,
  ): MatchRosterEntry[] {
    const totalHeroes = REAL_BOT_HERO_ROSTER.length;
    const pickedHeroIds: number[] = [];
    const startOffset = batchIdx * 10;

    for (let i = 0; i < 10; i++) {
      const idx = startOffset + i;
      if (idx < totalHeroes) {
        pickedHeroIds.push(REAL_BOT_HERO_ROSTER[idx]!.heroId);
      } else {
        for (const wrapId of AUTOTEST_WRAP_HERO_IDS) {
          if (!pickedHeroIds.includes(wrapId)) {
            pickedHeroIds.push(wrapId);
            break;
          }
        }
        if (pickedHeroIds.length <= i) {
          for (let f = 0; f < totalHeroes; f++) {
            const cand = REAL_BOT_HERO_ROSTER[f]!.heroId;
            if (!pickedHeroIds.includes(cand)) {
              pickedHeroIds.push(cand);
              break;
            }
          }
        }
      }
    }

    // In 1914 Clone mode, all 5 heroes on the same team share one heroId
    const blueCloneHero = pickedHeroIds[0] ?? 22;
    const redCloneHero = pickedHeroIds[5] ?? 23;

    const roster: MatchRosterEntry[] = [];
    for (let slot = 0; slot < 10; slot++) {
      const team: TeamId = slot < 5 ? 1 : 2;
      const desiredHeroId =
        isAramMap(mapId)
          ? 0
          : mapId === 1914
            ? team === 1
              ? blueCloneHero
              : redCloneHero
            : (pickedHeroIds[slot] ?? 22);

      const heroMeta = REAL_BOT_HERO_ROSTER.find(
        (h) => h.heroId === desiredHeroId,
      );
      let skinId = 0;
      if (heroMeta) {
        if (heroMeta.nonDefaultSkins.length > 0) {
          const skinIdx =
            (roundIdx + slot + (batchSeed & 0xff)) %
            heroMeta.nonDefaultSkins.length;
          skinId = heroMeta.nonDefaultSkins[skinIdx]!;
        } else {
          skinId = heroMeta.defaultSkinId;
        }
      }

      const sumIdx0 = (slot + roundIdx) % 9;
      const sumIdx1 = (sumIdx0 + 1) % 9;
      const packedSummonerSkill = 100 + sumIdx0 * 10 + sumIdx1;

      roster.push({
        slot,
        player_num_id: slot + 1,
        team,
        player_id: `ai_slot_${slot}`,
        nickname: heroMeta ? `AI_${heroMeta.name}` : `BOT_${slot + 1}`,
        is_ai: true,
        ai_difficulty: 2,
        hero_id: desiredHeroId,
        skin_id: skinId,
        summoner_skill_id: packedSummonerSkill,
        summoner_skill_2: 0,
        stone_ids: [0, 0, 0, 0, 0, 0],
      });
    }
    return roster;
  }

  private createVirtualRoom(params: {
    roomCode: string;
    jobId: string;
    kind: 'file_replay' | 'autotest';
    passLabel: ReplayPassLabel;
    mode: MatchMode;
    mapId: number;
    mainlandPlayType: number;
    randomSeed: number;
    baseTickMs: number;
    speedMult: number;
    targetFps: number;
    cameraPatrolFrames: number;
    targetSlot: number;
    targetTeam: TeamId;
    clientBuild: number;
    hotfixVersion: string;
    dataHash: string;
    baseRoster: MatchRosterEntry[];
    matchId: string;
    recordedFrames: Buffer[] | null;
    maxFrames: number;
    playerId: string;
    nickname: string;
    pass1BaselineHashes: ReadonlyMap<number, DecodedFrameStateHash> | null;
    loadedReplay: LoadedWmrReplay | null;
    autotestSuite: AutotestSuiteSpec | null;
  }): VirtualReplayRoom {
    const vroom: VirtualReplayRoom = {
      roomCode: params.roomCode,
      jobId: params.jobId,
      kind: params.kind,
      passLabel: params.passLabel,
      mode: params.mode,
      mapId: params.mapId,
      mainlandPlayType: params.mainlandPlayType,
      randomSeed: params.randomSeed,
      baseTickMs: params.baseTickMs,
      speedMult: params.speedMult,
      targetFps: params.targetFps,
      cameraPatrolFrames: params.cameraPatrolFrames,
      targetSlot: params.targetSlot,
      targetTeam: params.targetTeam,
      clientBuild: params.clientBuild,
      hotfixVersion: params.hotfixVersion,
      dataHash: params.dataHash,
      baseRoster: params.baseRoster.map((r) => ({
        ...r,
        stone_ids: Array.from(r.stone_ids),
      })),
      matchId: params.matchId,
      createdAtMs: Date.now(),
      recordedFrames: params.recordedFrames,
      maxFrames: params.maxFrames,
      state: 'LOBBY',
      playerId: params.playerId,
      nickname: params.nickname,
      session: null,
      connected: false,
      loaded: false,
      battleStartedAtMs: null,
      currentFrame: 0,
      frameHistory: [],
      firstDesyncFrame: null,
      desyncDiagRequested: false,
      desyncDiagReceived: false,
      finishing: false,
      recordedHashes: new Map<number, DecodedFrameStateHash>(),
      pass1BaselineHashes: params.pass1BaselineHashes,
      loadedReplay: params.loadedReplay,
      autotestSuite: params.autotestSuite,
      tickTimer: null,
      nextTickDeadlinePerf: 0,
      loadTimeoutTimer: null,
      settleTimer: null,
      diagWaitTimer: null,
      idleExpireTimer: null,
    };

    this.armIdleExpireTimer(vroom);
    return vroom;
  }

  private armIdleExpireTimer(vroom: VirtualReplayRoom): void {
    if (vroom.idleExpireTimer !== null) {
      clearTimeout(vroom.idleExpireTimer);
      vroom.idleExpireTimer = null;
    }
    vroom.idleExpireTimer = setTimeout(() => {
      vroom.idleExpireTimer = null;
      if (!vroom.connected && this.virtualRooms.has(vroom.roomCode)) {
        this.destroyVirtualRoom(vroom, 'virtual_room_idle_expired');
      }
    }, VIRTUAL_ROOM_IDLE_TTL_MS);
    vroom.idleExpireTimer.unref();
  }

  // ---------------- Virtual Room Packet Handlers ----------------

  private checkVirtualHotfix(session: ClientSession, vroom: VirtualReplayRoom, version: unknown, opcode: number): boolean {
    const client = validHotfixVersion(version);
    const required = this.bridge.requiredHotfixVersion();
    if (client === vroom.hotfixVersion && (!required || client === required)) {
      session.hotfixVersion = client;
      return true;
    }
    session.sendError('HOTFIX_MISMATCH', '回放热更新版本不一致，无法加入或恢复回放', opcode,
      { room_code: vroom.roomCode, match_id: vroom.matchId });
    return false;
  }

  handleJoinVirtualRoom(
    session: ClientSession,
    req: JoinRoomReq,
    _payloadLen: number,
  ): void {
    const roomCode =
      typeof req.room_code === 'string' ? req.room_code.trim() : '';
    const vroom = this.virtualRooms.get(roomCode);
    if (!vroom) {
      session.sendError(
        'ROOM_NOT_FOUND',
        `Virtual replay room ${roomCode} expired`,
        MsgType.JOIN_ROOM_REQ,
      );
      return;
    }

    if (!this.checkVirtualHotfix(session, vroom, req.hotfix_version, MsgType.JOIN_ROOM_REQ)) return;
    const clientBuild =
      typeof req.client_build === 'number' && Number.isFinite(req.client_build)
        ? Math.trunc(req.client_build)
        : 0;
    if (clientBuild < this.config.minClientBuild) {
      session.sendError(
        'VERSION_MISMATCH',
        `客户端版本过旧（当前 build=${clientBuild}，需要 >= ${this.config.minClientBuild}），请更新后再加入回放`,
        MsgType.JOIN_ROOM_REQ,
      );
      return;
    }

    const replayDataHash = (
      vroom.loadedReplay?.header.dataHash ??
      vroom.dataHash ??
      ''
    ).trim();
    const clientDataHash =
      typeof req.data_hash === 'string'
        ? req.data_hash.trim().slice(0, 64)
        : '';
    if (
      (replayDataHash.length > 0 || clientDataHash.length > 0) &&
      replayDataHash !== clientDataHash
    ) {
      session.sendError(
        'DATA_HASH_MISMATCH',
        `数据补丁不一致（本机 ${clientDataHash || '原版'}，录像 ${replayDataHash || '原版'}），请同步 data-overlay 后再回放`,
        MsgType.JOIN_ROOM_REQ,
      );
      return;
    }

    if (typeof req.player_id === 'string' && req.player_id.trim().length >= 3) {
      vroom.playerId = req.player_id.trim().slice(0, 64);
    }
    if (typeof req.nickname === 'string' && req.nickname.trim().length > 0) {
      vroom.nickname = sanitizeLogString(req.nickname, 32);
    }

    if (vroom.state !== 'LOBBY') {
      session.sendError(
        'MATCH_ALREADY_STARTED',
        'Virtual replay match already running, please use RECONNECT_REQ',
        MsgType.JOIN_ROOM_REQ,
      );
      return;
    }

    this.bindAndStartLoadingVirtualRoom(vroom, session, false);
  }

  handleVirtualReconnect(session: ClientSession, req: ReconnectReq): void {
    const roomCode =
      typeof req.room_code === 'string' ? req.room_code.trim() : '';
    const vroom = this.virtualRooms.get(roomCode);
    if (!vroom) {
      session.sendError(
        'ROOM_NOT_FOUND',
        `Virtual replay room ${roomCode} expired`,
        MsgType.RECONNECT_REQ,
      );
      return;
    }

    if (!this.checkVirtualHotfix(session, vroom, req.hotfix_version, MsgType.RECONNECT_REQ)) return;
    const clientBuild =
      typeof req.client_build === 'number' && Number.isFinite(req.client_build)
        ? Math.trunc(req.client_build)
        : 0;
    if (
      this.config.minClientBuild > 0 &&
      clientBuild < this.config.minClientBuild
    ) {
      session.sendError(
        'VERSION_MISMATCH',
        `客户端版本过旧（当前 build=${clientBuild}，需要 >= ${this.config.minClientBuild}），请更新后再重连回放`,
        MsgType.RECONNECT_REQ,
      );
      return;
    }

    const reqPlayerId =
      typeof req.player_id === 'string' ? req.player_id.trim() : '';
    if (!reqPlayerId || reqPlayerId !== vroom.playerId) {
      session.sendError(
        'PLAYER_NOT_FOUND',
        `Player ${reqPlayerId} is not registered in virtual replay room ${roomCode}`,
        MsgType.RECONNECT_REQ,
      );
      return;
    }

    const replayDataHash = (
      vroom.loadedReplay?.header.dataHash ??
      vroom.dataHash ??
      ''
    ).trim();
    const clientDataHash =
      typeof req.data_hash === 'string'
        ? req.data_hash.trim().slice(0, 64)
        : '';
    if (
      (replayDataHash.length > 0 || clientDataHash.length > 0) &&
      replayDataHash !== clientDataHash
    ) {
      session.sendError(
        'DATA_HASH_MISMATCH',
        `数据补丁不一致（本机 ${clientDataHash || '原版'}，录像 ${replayDataHash || '原版'}），请同步 data-overlay 后再重连`,
        MsgType.RECONNECT_REQ,
      );
      return;
    }

    if (vroom.idleExpireTimer !== null) {
      clearTimeout(vroom.idleExpireTimer);
      vroom.idleExpireTimer = null;
    }
    if (vroom.session && vroom.session !== session) {
      const oldSession = vroom.session;
      oldSession.roomCode = null;
      oldSession.playerId = null;
      oldSession.close('session_replaced');
    }
    vroom.session = session;
    vroom.connected = true;
    session.roomCode = vroom.roomCode;
    session.playerId = vroom.playerId;

    const resp: ReconnectResp = {
      ok: true,
      room_code: vroom.roomCode,
      player_id: vroom.playerId,
      slot: vroom.targetSlot,
      player_num_id: vroom.targetSlot + 1,
      team: vroom.targetTeam,
      state: vroom.state,
      current_frame: vroom.currentFrame,
      match_init:
        vroom.state === 'LOADING' || vroom.state === 'IN_BATTLE'
          ? this.buildVirtualMatchInit(vroom)
          : null,
      room: this.buildVirtualRoomSnapshot(vroom),
    };
    session.sendJson(MsgType.RECONNECT_RESP, resp);
  }

  handleVirtualDisconnect(session: ClientSession, reason: string): void {
    const roomCode = session.roomCode;
    if (!roomCode) {
      return;
    }
    const vroom = this.virtualRooms.get(roomCode);
    if (!vroom || vroom.session !== session) {
      return;
    }
    vroom.session = null;
    vroom.connected = false;
    logger.warn('MATCH', 'virtual_replay_client_disconnected', {
      roomCode: vroom.roomCode,
      jobId: vroom.jobId,
      pass: vroom.passLabel,
      frame: vroom.currentFrame,
      reason,
    });
    this.armIdleExpireTimer(vroom);
  }

  handleVirtualLeave(session: ClientSession): void {
    const roomCode = session.roomCode;
    session.roomCode = null;
    session.playerId = null;
    if (!roomCode) {
      return;
    }
    const vroom = this.virtualRooms.get(roomCode);
    if (!vroom) {
      return;
    }
    if (vroom.session === session) {
      vroom.session = null;
      vroom.connected = false;
    }
    const resp: LeaveRoomResp = {
      ok: true,
      room_code: vroom.roomCode,
    };
    session.sendJson(MsgType.LEAVE_ROOM_RESP, resp);
    if (!vroom.finishing) {
      this.destroyVirtualRoom(vroom, 'client_left_virtual_replay');
    }
  }

  handleVirtualBattleLoaded(session: ClientSession, payload: Buffer): void {
    const vroom = session.roomCode
      ? this.virtualRooms.get(session.roomCode)
      : undefined;
    if (!vroom || vroom.session !== session) {
      return;
    }
    const req = parseJsonPayload<BattleLoadedReq>(payload);
    if (
      typeof req.match_id === 'string' &&
      req.match_id.trim().length > 0 &&
      req.match_id.trim() !== vroom.matchId
    ) {
      session.sendError(
        'MATCH_ID_MISMATCH',
        'match_id does not match active virtual replay',
        MsgType.BATTLE_LOADED,
      );
      return;
    }

    vroom.loaded = true;
    if (vroom.state !== 'LOADING') {
      return;
    }
    if (vroom.loadTimeoutTimer !== null) {
      clearTimeout(vroom.loadTimeoutTimer);
      vroom.loadTimeoutTimer = null;
    }

    vroom.state = 'IN_BATTLE';
    vroom.battleStartedAtMs = Date.now();
    const startMsg: BattleStartPayload = {
      room_code: vroom.roomCode,
      match_id: vroom.matchId,
      tick_ms: vroom.baseTickMs,
      start_server_ts: vroom.battleStartedAtMs,
      forced_by_timeout: false,
    };
    session.sendJson(MsgType.BATTLE_START, startMsg);

    logger.info('MATCH', 'virtual_replay_battle_started', {
      roomCode: vroom.roomCode,
      jobId: vroom.jobId,
      kind: vroom.kind,
      pass: vroom.passLabel,
      matchId: vroom.matchId,
      slot: vroom.targetSlot,
      team: vroom.targetTeam,
      targetFps: vroom.targetFps,
      speedMult: vroom.speedMult,
      cameraPatrolFrames: vroom.cameraPatrolFrames,
      maxFrames: vroom.maxFrames,
    });

    vroom.nextTickDeadlinePerf = performance.now();
    this.stepVirtualReplayTick(vroom);
  }

  handleVirtualReplayReq(session: ClientSession, payload: Buffer): void {
    const vroom = session.roomCode
      ? this.virtualRooms.get(session.roomCode)
      : undefined;
    if (!vroom || vroom.session !== session || vroom.state === 'LOBBY') {
      return;
    }
    if (
      session.getWritableBufferedBytes() > VIRTUAL_REPLAY_BACKPRESSURE_BYTES
    ) {
      return;
    }
    const { fromFrame, toFrame } = decodeReplayReqPayload(payload);
    const latest = vroom.currentFrame;
    const start = Math.max(1, fromFrame > 0 ? fromFrame : 1);
    const end = toFrame === 0 ? latest : Math.min(toFrame, latest);
    const hasRange =
      latest > 0 && vroom.frameHistory.length > 0 && start <= end;
    const startIdx = hasRange ? start - 1 : 0;
    const endIdxExclusive = hasRange
      ? Math.min(vroom.frameHistory.length, end)
      : 0;

    const encoded = encodeReplayRespPayload(
      start,
      latest,
      this.config.maxReplayChunkBytes,
      vroom.frameHistory,
      this.config.maxReplayFramesPerResp,
      startIdx,
      endIdxExclusive,
    );
    session.sendRaw(
      encodePacket(
        MsgType.REPLAY_RESP,
        encoded.payload,
        this.config.maxPacketBytes,
      ),
    );
  }

  handleVirtualFrameStateHash(session: ClientSession, payload: Buffer): void {
    const vroom = session.roomCode
      ? this.virtualRooms.get(session.roomCode)
      : undefined;
    if (!vroom || vroom.session !== session || vroom.state !== 'IN_BATTLE') {
      return;
    }

    const decoded = decodeFrameStateHashPayload(payload);
    if (decoded.frameNo <= 0 || decoded.frameNo > vroom.maxFrames + 30) {
      return;
    }
    vroom.recordedHashes.set(decoded.frameNo, decoded);

    if (vroom.passLabel === 'pass2' && vroom.pass1BaselineHashes !== null) {
      const base = vroom.pass1BaselineHashes.get(decoded.frameNo);
      if (base && base.totalHex !== decoded.totalHex) {
        const diffFields: string[] = [];
        if (decoded.posHex !== base.posHex) diffFields.push('pos');
        if (decoded.hpHex !== base.hpHex) diffFields.push('hp');
        if (decoded.goldHex !== base.goldHex) diffFields.push('gold');
        if (decoded.rngHex !== base.rngHex) diffFields.push('rng');
        if (diffFields.length === 0) diffFields.push('other');

        const isFirst = vroom.firstDesyncFrame === null;
        if (isFirst) {
          vroom.firstDesyncFrame = decoded.frameNo;
          logger.error('MATCH', 'frame_state_hash_mismatch', {
            roomCode: vroom.roomCode,
            matchId: vroom.matchId,
            jobId: vroom.jobId,
            kind: vroom.kind,
            frame: decoded.frameNo,
            firstDesyncFrame: vroom.firstDesyncFrame,
            isFirstDesync: true,
            diffFields: diffFields.join(','),
            baseSlot: 0,
            basePlayer: 'PASS1_BLUE_60FPS',
            baseTotal: base.totalHex,
            basePos: base.posHex,
            baseHp: base.hpHex,
            baseGold: base.goldHex,
            baseRng: base.rngHex,
            diffSlot: vroom.targetSlot,
            diffPlayer: 'PASS2_RED_20FPS',
            diffTotal: decoded.totalHex,
            diffPos: decoded.posHex,
            diffHp: decoded.hpHex,
            diffGold: decoded.goldHex,
            diffRng: decoded.rngHex,
          });

          if (!vroom.desyncDiagRequested) {
            vroom.desyncDiagRequested = true;
            this.stopFeedTimersOnly(vroom);
            session.sendRaw(
              encodeJsonPacket(MsgType.FRAME_DESYNC_DIAG, {
                frame: decoded.frameNo,
              }),
            );
            vroom.diagWaitTimer = setTimeout(() => {
              vroom.diagWaitTimer = null;
              void this.concludeVirtualPass(vroom, 0, 'DESYNC_DETECTED');
            }, DESYNC_DIAG_WAIT_MS);
            vroom.diagWaitTimer.unref();
          }
          return;
        }
      }
    }

    // Once all frames have been streamed and client hash reaches the final 15-frame milestone, conclude promptly
    const finalHashMilestone = Math.floor(vroom.maxFrames / 15) * 15;
    if (
      !vroom.finishing &&
      !vroom.desyncDiagRequested &&
      vroom.currentFrame >= vroom.maxFrames &&
      finalHashMilestone > 0 &&
      decoded.frameNo >= finalHashMilestone
    ) {
      if (vroom.settleTimer !== null) {
        clearTimeout(vroom.settleTimer);
      }
      vroom.settleTimer = setTimeout(() => {
        vroom.settleTimer = null;
        void this.concludeVirtualPass(vroom, 0, 'REPLAY_COMPLETED');
      }, 350);
      vroom.settleTimer.unref();
    }
  }

  handleVirtualFrameDesyncDiag(session: ClientSession, payload: Buffer): void {
    const vroom = session.roomCode
      ? this.virtualRooms.get(session.roomCode)
      : undefined;
    if (!vroom || vroom.session !== session || vroom.state !== 'IN_BATTLE') {
      return;
    }
    if (vroom.desyncDiagReceived) {
      return;
    }
    const ok = logFrameDesyncDiagPayload(
      {
        roomCode: vroom.roomCode,
        matchId: vroom.matchId,
        slot: vroom.targetSlot,
        playerNickname: vroom.nickname,
        firstDesyncFrame: vroom.firstDesyncFrame,
        passLabel: vroom.passLabel,
      },
      payload,
    );
    if (!ok) {
      return;
    }
    vroom.desyncDiagReceived = true;
    if (vroom.diagWaitTimer !== null) {
      clearTimeout(vroom.diagWaitTimer);
      vroom.diagWaitTimer = null;
    }
    void this.concludeVirtualPass(vroom, 0, 'DESYNC_DETECTED');
  }

  handleVirtualEndMatch(session: ClientSession, payload: Buffer): void {
    const vroom = session.roomCode
      ? this.virtualRooms.get(session.roomCode)
      : undefined;
    if (!vroom || vroom.session !== session || vroom.finishing) {
      return;
    }
    let winningTeam = 0;
    let reason = 'MATCH_SETTLED';
    try {
      const req = parseJsonPayload<EndMatchReq>(payload);
      if (
        typeof req.winning_team === 'number' &&
        (req.winning_team === 1 || req.winning_team === 2)
      ) {
        winningTeam = req.winning_team;
      }
      if (typeof req.reason === 'string' && req.reason.trim().length > 0) {
        reason = sanitizeLogString(req.reason, 48);
      }
    } catch {
      // Ignore optional settlement parse failure
    }
    void this.concludeVirtualPass(vroom, winningTeam, reason);
  }

  // ---------------- Virtual Room Streaming & Two-Pass State Machine ----------------

  private bindAndStartLoadingVirtualRoom(
    vroom: VirtualReplayRoom,
    session: ClientSession,
    reconnected: boolean,
  ): void {
    if (vroom.idleExpireTimer !== null) {
      clearTimeout(vroom.idleExpireTimer);
      vroom.idleExpireTimer = null;
    }
    vroom.session = session;
    vroom.connected = true;
    vroom.loaded = false;
    vroom.state = 'LOBBY';
    session.roomCode = vroom.roomCode;
    session.playerId = vroom.playerId;

    const joinResp: JoinRoomResp = {
      ok: true,
      room_code: vroom.roomCode,
      player_id: vroom.playerId,
      slot: vroom.targetSlot,
      player_num_id: vroom.targetSlot + 1,
      team: vroom.targetTeam,
      reconnected,
      room: this.buildVirtualRoomSnapshot(vroom),
    };
    session.sendJson(MsgType.JOIN_ROOM_RESP, joinResp);

    vroom.state = 'LOADING';
    const matchInit = this.buildVirtualMatchInit(vroom);
    session.sendJson(MsgType.MATCH_INIT, matchInit);

    if (vroom.loadTimeoutTimer !== null) {
      clearTimeout(vroom.loadTimeoutTimer);
      vroom.loadTimeoutTimer = null;
    }
    vroom.loadTimeoutTimer = setTimeout(() => {
      vroom.loadTimeoutTimer = null;
      if (
        !this.shuttingDown &&
        vroom.state === 'LOADING' &&
        this.virtualRooms.has(vroom.roomCode)
      ) {
        this.destroyVirtualRoom(vroom, 'virtual_room_load_timeout');
      }
    }, this.config.loadTimeoutMs);
    vroom.loadTimeoutTimer.unref();
  }

  private buildVirtualMatchInit(vroom: VirtualReplayRoom): MatchInitPayload {
    // Task C §2.1 critical rule:
    //   - NEVER mutate `is_ai` on any slot so AI behavior tree initialization stays 100% bit-identical.
    //   - Rewrite all slots' `player_id` to `"replay_slot_" + slot`, setting `vroom.playerId` ONLY if
    //     `targetSlot` originally had `is_ai === false`; when `targetSlot` has `is_ai === true`,
    //     HandleMatchInit preserves `MySlot = vroom.targetSlot` from JOIN_ROOM_RESP while keeping `IsAi = true`!
    const roster: MatchRosterEntry[] = vroom.baseRoster.map((entry) => {
      const assignClientPid =
        entry.slot === vroom.targetSlot && !entry.is_ai;
      return {
        ...entry,
        player_id: assignClientPid
          ? vroom.playerId
          : `replay_slot_${entry.slot}`,
        stone_ids: Array.from(entry.stone_ids),
      };
    });

    const replayCtrl: ReplayControlSpec = {
      is_replay: true,
      pass_label: vroom.passLabel,
      target_fps: vroom.targetFps,
      speed_mult: vroom.speedMult,
      camera_patrol_frames: vroom.cameraPatrolFrames,
      stop_frame: vroom.maxFrames,
    };

    return {
      room_code: vroom.roomCode,
      match_id: vroom.matchId,
      mode: vroom.mode,
      map_id: vroom.mapId,
      ranked: vroom.loadedReplay?.header.match_init.ranked === true,
      mainland_play_type: vroom.mainlandPlayType,
      random_seed: vroom.randomSeed,
      tick_ms: vroom.baseTickMs,
      load_timeout_ms: this.config.loadTimeoutMs,
      roster,
      replay_ctrl: replayCtrl,
    };
  }

  private buildVirtualRoomSnapshot(vroom: VirtualReplayRoom): RoomSnapshot {
    const spec = MODE_SPECS[vroom.mode];
    const players: PlayerPublicView[] = vroom.baseRoster.map((r) => {
      const isViewer = r.slot === vroom.targetSlot;
      return {
        slot: r.slot,
        player_num_id: r.slot + 1,
        team: r.team,
        player_id: isViewer ? vroom.playerId : `replay_slot_${r.slot}`,
        nickname: isViewer ? vroom.nickname : r.nickname,
        is_ai: !isViewer && r.is_ai,
        ai_difficulty: r.ai_difficulty,
        hero_id: r.hero_id,
        skin_id: r.skin_id,
        summoner_skill_id: r.summoner_skill_id,
        summoner_skill_2: r.summoner_skill_2,
        stone_ids: Array.from(r.stone_ids),
        ready: true,
        loaded: isViewer ? vroom.loaded : true,
        connected: isViewer ? vroom.connected : true,
        rtt_ms: isViewer && vroom.session ? vroom.session.rttMs : 0,
        disconnect_deadline_ms: null,
      };
    });

    return {
      room_code: vroom.roomCode,
      mode: vroom.mode,
      state: vroom.state,
      host_player_id: vroom.playerId,
      max_players: spec.maxPlayers,
      team_size: spec.teamSize,
      map_id: vroom.mapId,
      ranked: vroom.loadedReplay?.header.match_init.ranked === true,
      mainland_play_type: vroom.mainlandPlayType,
      tick_ms: vroom.baseTickMs,
      match_id: vroom.matchId,
      current_frame: vroom.currentFrame,
      players,
    };
  }

  private stepVirtualReplayTick(vroom: VirtualReplayRoom): void {
    if (
      this.shuttingDown ||
      vroom.finishing ||
      vroom.desyncDiagRequested ||
      vroom.state !== 'IN_BATTLE'
    ) {
      return;
    }

    // Match live rooms. Keep the wire tick integer and round only timer delays.
    const exactTickMs = vroom.baseTickMs === 66 ? 1000 / 15 : vroom.baseTickMs;
    const effectiveTickMs = exactTickMs / Math.max(1, vroom.speedMult);

    if (
      vroom.session &&
      !vroom.session.closed &&
      vroom.session.getWritableBufferedBytes() >
        VIRTUAL_REPLAY_BACKPRESSURE_BYTES
    ) {
      vroom.nextTickDeadlinePerf = performance.now() + effectiveTickMs;
      this.scheduleNextVirtualTick(vroom, Math.max(1, Math.round(effectiveTickMs)));
      return;
    }

    if (vroom.currentFrame >= vroom.maxFrames) {
      if (vroom.settleTimer === null) {
        vroom.settleTimer = setTimeout(() => {
          vroom.settleTimer = null;
          void this.concludeVirtualPass(vroom, 0, 'REPLAY_COMPLETED');
        }, POST_FEED_SETTLE_WAIT_MS);
        vroom.settleTimer.unref();
      }
      return;
    }

    const nextIdx = vroom.currentFrame;
    vroom.currentFrame += 1;

    let framePayload: Buffer;
    if (vroom.recordedFrames !== null && nextIdx < vroom.recordedFrames.length) {
      framePayload = vroom.recordedFrames[nextIdx]!;
    } else {
      framePayload = encodeFrameBroadcastPayload(vroom.currentFrame, []);
    }
    vroom.frameHistory.push(framePayload);

    if (vroom.session && !vroom.session.closed) {
      vroom.session.sendRaw(
        encodePacket(
          MsgType.FRAME_BROADCAST,
          framePayload,
          this.config.maxPacketBytes,
        ),
      );
    }

    if (vroom.currentFrame >= vroom.maxFrames) {
      if (vroom.settleTimer === null) {
        vroom.settleTimer = setTimeout(() => {
          vroom.settleTimer = null;
          void this.concludeVirtualPass(vroom, 0, 'REPLAY_COMPLETED');
        }, POST_FEED_SETTLE_WAIT_MS);
        vroom.settleTimer.unref();
      }
      return;
    }

    const nowPerf = performance.now();
    vroom.nextTickDeadlinePerf += effectiveTickMs;
    if (nowPerf - vroom.nextTickDeadlinePerf > effectiveTickMs * 2) {
      vroom.nextTickDeadlinePerf = nowPerf + effectiveTickMs;
    }
    const delayMs = Math.max(1, Math.round(vroom.nextTickDeadlinePerf - nowPerf));
    this.scheduleNextVirtualTick(vroom, delayMs);
  }

  private scheduleNextVirtualTick(
    vroom: VirtualReplayRoom,
    delayMs: number,
  ): void {
    if (vroom.tickTimer !== null) {
      clearTimeout(vroom.tickTimer);
    }
    vroom.tickTimer = setTimeout(() => {
      vroom.tickTimer = null;
      this.stepVirtualReplayTick(vroom);
    }, delayMs);
    vroom.tickTimer.unref();
  }

  private toSortedRecordedHashList(
    map: ReadonlyMap<number, DecodedFrameStateHash>,
  ): WmrRecordedHashEntry[] {
    return Array.from(map.values())
      .sort((a, b) => a.frameNo - b.frameNo)
      .map((h) => ({
        frame: h.frameNo,
        totalHex: h.totalHex,
        posHex: h.posHex,
        hpHex: h.hpHex,
        goldHex: h.goldHex,
        rngHex: h.rngHex,
      }));
  }

  private async concludeVirtualPass(
    vroom: VirtualReplayRoom,
    winningTeam: number,
    reason: string,
  ): Promise<void> {
    if (vroom.finishing) {
      return;
    }
    vroom.finishing = true;
    this.stopAllVirtualTimers(vroom);

    const finalExecutedFrame = Math.max(1, vroom.currentFrame);
    let nextAutoRejoinCode: string | undefined;

    if (vroom.passLabel === 'pass1') {
      // Spawn Pass 2 (`slot = teamSize` -> slot 5 on 5v5, `team = 2`, 20fps + 75-frame camera patrol)
      const spec = MODE_SPECS[vroom.mode];
      const pass2Slot = spec.teamSize;
      const pass2Code = this.allocateVirtualRoomCode();
      const framesForPass2 =
        vroom.recordedFrames !== null
          ? vroom.recordedFrames.slice(0, finalExecutedFrame)
          : Array.from(vroom.frameHistory);

      const pass2MatchId = vroom.matchId.endsWith('_p1')
        ? `${vroom.matchId.slice(0, -3)}_p2`
        : `${vroom.jobId}_p2`;

      const pass2Room = this.createVirtualRoom({
        roomCode: pass2Code,
        jobId: vroom.jobId,
        kind: vroom.kind,
        passLabel: 'pass2',
        mode: vroom.mode,
        mapId: vroom.mapId,
        mainlandPlayType: vroom.mainlandPlayType,
        randomSeed: vroom.randomSeed,
        baseTickMs: vroom.baseTickMs,
        speedMult: vroom.speedMult,
        targetFps: PASS2_TARGET_FPS,
        cameraPatrolFrames: PASS2_CAMERA_PATROL_FRAMES,
        targetSlot: pass2Slot,
        targetTeam: 2,
        clientBuild: vroom.clientBuild,
        hotfixVersion: vroom.hotfixVersion,
        dataHash: vroom.dataHash,
        baseRoster: vroom.baseRoster,
        matchId: pass2MatchId,
        recordedFrames: framesForPass2,
        maxFrames: framesForPass2.length,
        playerId: vroom.playerId,
        nickname: vroom.nickname,
        pass1BaselineHashes: new Map(vroom.recordedHashes),
        loadedReplay: vroom.loadedReplay,
        autotestSuite: vroom.autotestSuite,
      });

      this.virtualRooms.set(pass2Room.roomCode, pass2Room);
      nextAutoRejoinCode = pass2Room.roomCode;

      logger.info('MATCH', 'virtual_replay_pass1_completed', {
        jobId: vroom.jobId,
        kind: vroom.kind,
        matchId: vroom.matchId,
        finalFrame: finalExecutedFrame,
        recordedHashes: vroom.recordedHashes.size,
        nextPass2Room: pass2Code,
        pass2Slot,
      });
    } else if (vroom.passLabel === 'pass2') {
      const hadDesync = vroom.firstDesyncFrame !== null;
      const hashList = this.toSortedRecordedHashList(
        vroom.pass1BaselineHashes ?? vroom.recordedHashes,
      );

      if (hadDesync) {
        if (vroom.loadedReplay) {
          await this.replayStore.persistLoadedReplayAsDesync(
            vroom.loadedReplay,
            vroom.firstDesyncFrame!,
            hashList,
          );
        } else {
          await this.replayStore.persistAsync(
            {
              matchId: vroom.jobId,
              roomCode: vroom.roomCode,
              clientBuild: vroom.clientBuild,
              hotfixVersion: vroom.hotfixVersion,
              dataHash: vroom.dataHash || undefined,
              createdAtMs: vroom.createdAtMs,
              battleStartedAtMs: vroom.battleStartedAtMs,
              endedAtMs: Date.now(),
              earliestBufferedFrame: 1,
              finalFrame: finalExecutedFrame,
              winningTeam,
              endReason: 'DESYNC_DETECTED',
              firstDesyncFrame: vroom.firstDesyncFrame,
              mustPersistReplay: true,
              matchInit: {
                room_code: vroom.roomCode,
                match_id: vroom.jobId,
                mode: vroom.mode,
                map_id: vroom.mapId,
                mainland_play_type: vroom.mainlandPlayType,
                random_seed: vroom.randomSeed,
                tick_ms: vroom.baseTickMs,
                load_timeout_ms: this.config.loadTimeoutMs,
                roster: vroom.baseRoster,
              },
              frameHistory: vroom.frameHistory,
              recordedHashes: hashList,
            },
            'desync',
          );
        }
      } else {
        let comparedCount = 0;
        if (vroom.pass1BaselineHashes) {
          for (const f of vroom.recordedHashes.keys()) {
            if (vroom.pass1BaselineHashes.has(f)) {
              comparedCount += 1;
            }
          }
        }
        logger.info('MATCH', 'virtual_replay_verify_passed', {
          jobId: vroom.jobId,
          kind: vroom.kind,
          matchId: vroom.matchId,
          mode: vroom.mode,
          mapId: vroom.mapId,
          randomSeed: vroom.randomSeed,
          finalFrame: finalExecutedFrame,
          comparedHashes: comparedCount,
        });

        if (vroom.kind === 'autotest' && this.config.replaySaveMode === 'all') {
          await this.replayStore.persistAsync(
            {
              matchId: vroom.jobId,
              roomCode: vroom.roomCode,
              clientBuild: vroom.clientBuild,
              hotfixVersion: vroom.hotfixVersion,
              dataHash: vroom.dataHash || undefined,
              createdAtMs: vroom.createdAtMs,
              battleStartedAtMs: vroom.battleStartedAtMs,
              endedAtMs: Date.now(),
              earliestBufferedFrame: 1,
              finalFrame: finalExecutedFrame,
              winningTeam,
              endReason: reason,
              firstDesyncFrame: null,
              mustPersistReplay: false,
              matchInit: {
                room_code: vroom.roomCode,
                match_id: vroom.jobId,
                mode: vroom.mode,
                map_id: vroom.mapId,
                mainland_play_type: vroom.mainlandPlayType,
                random_seed: vroom.randomSeed,
                tick_ms: vroom.baseTickMs,
                load_timeout_ms: this.config.loadTimeoutMs,
                roster: vroom.baseRoster,
              },
              frameHistory: vroom.frameHistory,
              recordedHashes: hashList,
            },
            'normal',
          );
        }
      }

      // Advance 73-hero 10-AI rotation suite if active (continues automatically even after a desync batch!)
      if (vroom.autotestSuite !== null && !this.shuttingDown) {
        const suite = vroom.autotestSuite;
        if (hadDesync) {
          suite.desyncedBatches += 1;
        } else {
          suite.passedBatches += 1;
        }

        suite.batchIdx += 1;
        if (suite.batchIdx >= suite.batchesPerRound) {
          suite.batchIdx = 0;
          suite.roundIdx += 1;
        }

        if (suite.roundIdx < suite.totalRounds) {
          const nextBatchRoom = this.createAutotestPass1VirtualRoom(
            suite,
            vroom.clientBuild,
            vroom.dataHash,
            vroom.playerId,
            vroom.nickname,
          );
          this.virtualRooms.set(nextBatchRoom.roomCode, nextBatchRoom);
          nextAutoRejoinCode = nextBatchRoom.roomCode;

          logger.info('MATCH', 'autotest_suite_next_batch', {
            suiteId: suite.suiteId,
            round: `${suite.roundIdx + 1}/${suite.totalRounds}`,
            batch: `${suite.batchIdx + 1}/${suite.batchesPerRound}`,
            passedBatches: suite.passedBatches,
            desyncedBatches: suite.desyncedBatches,
            nextRoomCode: nextBatchRoom.roomCode,
          });
        } else {
          logger.info('MATCH', 'autotest_suite_completed', {
            suiteId: suite.suiteId,
            totalRounds: suite.totalRounds,
            batchesPerRound: suite.batchesPerRound,
            passedBatches: suite.passedBatches,
            desyncedBatches: suite.desyncedBatches,
          });
        }
      }
    }

    vroom.state = 'LOBBY';
    if (
      vroom.session &&
      !vroom.session.closed &&
      vroom.session.roomCode === vroom.roomCode
    ) {
      const endedPayload: MatchEndedPayload = {
        room_code: vroom.roomCode,
        match_id: vroom.matchId,
        winning_team: winningTeam,
        reason,
        final_frame: finalExecutedFrame,
        room: this.buildVirtualRoomSnapshot(vroom),
        ...(nextAutoRejoinCode !== undefined
          ? { auto_rejoin_room_code: nextAutoRejoinCode }
          : {}),
      };
      vroom.session.sendJson(MsgType.MATCH_ENDED, endedPayload);
      vroom.session.roomCode = null;
      vroom.session.playerId = null;
    }

    this.destroyVirtualRoom(vroom, 'virtual_pass_finished');
  }

  private sendSystemChatNotice(
    session: ClientSession,
    roomCode: string,
    text: string,
  ): void {
    if (session.closed) {
      return;
    }
    const notice: RoomChatBroadcastPayload = {
      room_code: roomCode,
      sender_id: 'system_replay',
      sender_name: '系统回放',
      slot: 0,
      team: 1,
      text: sanitizeLogString(text, 118),
      server_ts: Date.now(),
      scope: 'room',
    };
    session.sendJson(MsgType.ROOM_CHAT_BROADCAST, notice);
  }

  private allocateVirtualRoomCode(): string {
    for (let attempt = 0; attempt < 2000; attempt++) {
      const code = String(crypto.randomInt(100000, 1000000));
      if (
        !this.virtualRooms.has(code) &&
        !this.bridge.isRoomCodeInUse(code)
      ) {
        return code;
      }
    }
    throw new Error('Unable to allocate unique 6-digit virtual replay room code');
  }

  private stopFeedTimersOnly(vroom: VirtualReplayRoom): void {
    if (vroom.tickTimer !== null) {
      clearTimeout(vroom.tickTimer);
      vroom.tickTimer = null;
    }
    if (vroom.settleTimer !== null) {
      clearTimeout(vroom.settleTimer);
      vroom.settleTimer = null;
    }
  }

  private stopAllVirtualTimers(vroom: VirtualReplayRoom): void {
    this.stopFeedTimersOnly(vroom);
    if (vroom.loadTimeoutTimer !== null) {
      clearTimeout(vroom.loadTimeoutTimer);
      vroom.loadTimeoutTimer = null;
    }
    if (vroom.diagWaitTimer !== null) {
      clearTimeout(vroom.diagWaitTimer);
      vroom.diagWaitTimer = null;
    }
    if (vroom.idleExpireTimer !== null) {
      clearTimeout(vroom.idleExpireTimer);
      vroom.idleExpireTimer = null;
    }
  }

  private destroyVirtualRoom(vroom: VirtualReplayRoom, reason: string): void {
    this.stopAllVirtualTimers(vroom);
    if (vroom.session && vroom.session.roomCode === vroom.roomCode) {
      vroom.session.roomCode = null;
      vroom.session.playerId = null;
    }
    vroom.session = null;
    vroom.connected = false;
    vroom.frameHistory = [];
    vroom.recordedHashes.clear();
    this.virtualRooms.delete(vroom.roomCode);

    logger.info('ROOM', 'virtual_replay_room_destroyed', {
      roomCode: vroom.roomCode,
      jobId: vroom.jobId,
      kind: vroom.kind,
      pass: vroom.passLabel,
      reason,
      activeVirtualRooms: this.virtualRooms.size,
    });
  }
}
