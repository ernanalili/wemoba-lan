import fs from 'node:fs';
import process from 'node:process';

export interface ListenEndpoint {
  host: string;
  port: number;
}

export type ReplaySaveMode = 'desync_only' | 'all' | 'off';

export interface ServerConfig {
  tcpAddr: ListenEndpoint;
  httpAddr: ListenEndpoint;
  voiceUdpAddr?: ListenEndpoint;
  opsDiagnosticsEnabled?: boolean;
  tickMs: number;
  loadTimeoutMs: number;
  heartbeatTimeoutMs: number;
  heartbeatSweepMs: number;
  abandonedMatchTtlMs: number;
  lobbyDisconnectGraceMs: number;
  autoAiGraceMs: number;
  allowHumanAutoAiTakeover: boolean;
  maxPacketBytes: number;
  createRoomSecret: string;
  createRoomSecretFile: string;
  minClientBuild: number;
  hotfixMetaPath?: string;
  minHotfixVersion?: string;
  maxConnsPerIp: number;
  maxRooms: number;
  authFailWindowMs: number;
  authFailLimit: number;
  accountDataDir: string;
  authTokenSecret: string;
  authTokenSecretFile: string;
  authTokenTtlSec: number;
  requireAccountAuth: boolean;
  authHttpAddr: string;
  adminHttpAddr?: string;
  adminPanelPassword?: string;
  adminPanelPasswordFile?: string;
  maxDevicesPerAccount: number;
  requireDeviceId: boolean;
  allowedApkSigSha256: string[];
  hotfixRuntimeDir: string;
  maxFramesPerMatch: number;
  maxCmdsPerPlayerPerTick: number;
  maxReplayChunkBytes: number;
  maxFrameHistoryBytes: number;
  maxFrameHistoryFrames: number;
  maxReplayFramesPerResp: number;
  replayDir: string;
  replaySaveMode: ReplaySaveMode;
  replayRetentionDays: number;
  replayMaxNormalFiles: number;
  replayMaxDesyncFiles: number;
  logDir: string;
  logRetentionDays: number;
}

const FORBIDDEN_HOST_PORTS = new Set<number>([80, 443]);

export function parseListenAddr(
  raw: string | undefined,
  defaultHost: string,
  defaultPort: number,
  envName: string,
): ListenEndpoint {
  const trimmed = (raw ?? '').trim();
  if (!trimmed) {
    return { host: defaultHost, port: defaultPort };
  }

  let host = defaultHost;
  let portStr = trimmed;

  if (trimmed.includes(':')) {
    const lastColon = trimmed.lastIndexOf(':');
    const hostPart = trimmed.slice(0, lastColon).trim();
    portStr = trimmed.slice(lastColon + 1).trim();
    if (hostPart.length > 0) {
      host = hostPart.replace(/^\[|\]$/g, '');
    }
  }

  if (!/^\d+$/.test(portStr)) {
    throw new Error(`Invalid port in ${envName}="${trimmed}"`);
  }
  const port = Number.parseInt(portStr, 10);
  if (!Number.isSafeInteger(port) || port < 0 || port > 65535) {
    throw new Error(`Invalid port in ${envName}="${trimmed}"`);
  }
  if (FORBIDDEN_HOST_PORTS.has(port)) {
    throw new Error(
      `Port ${port} in ${envName} is forbidden (must never occupy host ports 80 / 443)`,
    );
  }

  return { host, port };
}

function parseIntInRange(
  raw: string | undefined,
  fallback: number,
  min: number,
  max: number,
): number {
  if (!raw) {
    return fallback;
  }
  const trimmed = raw.trim();
  if (trimmed.length === 0 || !/^\d+$/.test(trimmed)) {
    return fallback;
  }
  const val = Number.parseInt(trimmed, 10);
  if (!Number.isSafeInteger(val) || val < min || val > max) {
    return fallback;
  }
  return val;
}

function parseReplaySaveMode(
  raw: string | undefined,
  fallback: ReplaySaveMode,
): ReplaySaveMode {
  const normalized = (raw ?? '').trim().toLowerCase();
  if (
    normalized === 'desync_only' ||
    normalized === 'all' ||
    normalized === 'off'
  ) {
    return normalized;
  }
  return fallback;
}

function parseReplayDir(raw: string | undefined, fallback: string): string {
  const trimmed = (raw ?? '').trim();
  return trimmed.length > 0 ? trimmed : fallback;
}

export function loadConfigFromEnv(
  env: NodeJS.ProcessEnv = process.env,
): ServerConfig {
  const voiceAddr = env.VOICE_UDP_ADDR?.trim();
  const voiceUdpAddr = voiceAddr === '' || voiceAddr === '0' || voiceAddr?.toLowerCase() === 'off'
    ? undefined : parseListenAddr(voiceAddr, '0.0.0.0', 19104, 'VOICE_UDP_ADDR');
  if (voiceUdpAddr?.host.includes(':')) {
    throw new Error('VOICE_UDP_ADDR requires IPv4 (udp4), IPv6 is unsupported');
  }
  const signatures = env.ALLOWED_APK_SIG_SHA256?.trim();
  const allowedApkSigSha256 = signatures ? signatures.split(',').map(s => s.trim().toLowerCase()) : [];
  if (allowedApkSigSha256.some(s => !/^[a-f0-9]{64}$/.test(s))) {
    throw new Error('Invalid ALLOWED_APK_SIG_SHA256');
  }
  return {
    tcpAddr: parseListenAddr(env.TCP_ADDR, '0.0.0.0', 19100, 'TCP_ADDR'),
    httpAddr: parseListenAddr(env.HTTP_ADDR, '127.0.0.1', 19101, 'HTTP_ADDR'),
    voiceUdpAddr,
    opsDiagnosticsEnabled: !/^(0|false)$/i.test(env.OPS_DIAGNOSTICS_ENABLED?.trim() ?? ''),
    tickMs: parseIntInRange(env.TICK_MS, 66, 10, 1000),
    loadTimeoutMs: parseIntInRange(env.LOAD_TIMEOUT_MS, 105000, 500, 300000),
    heartbeatTimeoutMs: parseIntInRange(
      env.HEARTBEAT_TIMEOUT_MS,
      75000,
      2000,
      300000,
    ),
    heartbeatSweepMs: parseIntInRange(
      env.HEARTBEAT_SWEEP_MS,
      5000,
      500,
      60000,
    ),
    abandonedMatchTtlMs: parseIntInRange(
      env.ABANDONED_MATCH_TTL_MS,
      60000,
      1000,
      600000,
    ),
    lobbyDisconnectGraceMs: parseIntInRange(
      env.LOBBY_DISCONNECT_GRACE_MS,
      45000,
      1000,
      120000,
    ),
    autoAiGraceMs: parseIntInRange(env.AUTO_AI_GRACE_MS, 2000, 0, 60000),
    // Stage A-4: Disabled by default — disconnected human heroes stand idle waiting for reconnect;
    // only initial bot-filled slots run AI. Set ALLOW_HUMAN_AUTO_AI_TAKEOVER=1 to opt in.
    allowHumanAutoAiTakeover: env.ALLOW_HUMAN_AUTO_AI_TAKEOVER === '1',
    maxPacketBytes: 1024 * 1024, // Hard 1 MB cap per packet
    createRoomSecret: (env.CREATE_ROOM_SECRET ?? '').trim(),
    createRoomSecretFile: (env.CREATE_ROOM_SECRET_FILE ?? '').trim(),
    hotfixMetaPath: env.HOTFIX_META_PATH?.trim() ?? '',
    minHotfixVersion: validHotfixVersion(env.MIN_HOTFIX_VERSION?.trim()),
    minClientBuild: parseIntInRange(env.MIN_CLIENT_BUILD, 19, 0, 1000000),
    maxConnsPerIp: parseIntInRange(env.MAX_CONNS_PER_IP, 36, 1, 1000),
    maxRooms: parseIntInRange(env.MAX_ROOMS, 60, 1, 5000),
    authFailWindowMs: parseIntInRange(
      env.AUTH_FAIL_WINDOW_MS,
      60000,
      1000,
      3600000,
    ),
    accountDataDir: env.ACCOUNT_DATA_DIR?.trim() || './data',
    authTokenSecret: env.AUTH_TOKEN_SECRET || '',
    authTokenSecretFile: env.AUTH_TOKEN_SECRET_FILE?.trim() || '',
    authTokenTtlSec: parseIntInRange(env.AUTH_TOKEN_TTL_SEC, 604800, 1, 315360000),
    requireAccountAuth: env.REQUIRE_ACCOUNT_AUTH?.trim() !== '0',
    maxDevicesPerAccount: parseIntInRange(env.MAX_DEVICES_PER_ACCOUNT, 2, 1, 20),
    requireDeviceId: env.REQUIRE_DEVICE_ID?.trim() !== '0',
    allowedApkSigSha256,
    hotfixRuntimeDir: env.HOTFIX_RUNTIME_DIR?.trim() || '/hotfix',
    adminHttpAddr: env.ADMIN_HTTP_ADDR?.trim() || '',
    adminPanelPassword: env.ADMIN_PANEL_PASSWORD || '',
    adminPanelPasswordFile: env.ADMIN_PANEL_PASSWORD_FILE?.trim() || '',
    authHttpAddr: env.AUTH_HTTP_ADDR?.trim() || '',
    authFailLimit: parseIntInRange(env.AUTH_FAIL_LIMIT, 10, 1, 1000),
    maxFramesPerMatch: parseIntInRange(
      env.MAX_FRAMES_PER_MATCH,
      54000,
      100,
      200000,
    ),
    maxCmdsPerPlayerPerTick: parseIntInRange(
      env.MAX_CMDS_PER_PLAYER_PER_TICK,
      64,
      1,
      512,
    ),
    maxReplayChunkBytes: 512 * 1024, // 512 KB chunk cap (< 1 MB outer frame cap)
    maxFrameHistoryBytes: parseIntInRange(
      env.MAX_FRAME_HISTORY_BYTES,
      12 * 1024 * 1024,
      64 * 1024,
      64 * 1024 * 1024,
    ),
    maxFrameHistoryFrames: parseIntInRange(
      env.MAX_FRAME_HISTORY_FRAMES,
      45000,
      100,
      54000,
    ),
    maxReplayFramesPerResp: parseIntInRange(
      env.MAX_REPLAY_FRAMES_PER_RESP,
      900,
      10,
      5000,
    ),
    replayDir: parseReplayDir(env.REPLAY_DIR, './replays'),
    replaySaveMode: parseReplaySaveMode(env.REPLAY_SAVE_MODE, 'desync_only'),
    replayRetentionDays: parseIntInRange(
      env.REPLAY_RETENTION_DAYS,
      7,
      1,
      3650,
    ),
    replayMaxNormalFiles: parseIntInRange(
      env.REPLAY_MAX_NORMAL_FILES,
      200,
      1,
      100000,
    ),
    replayMaxDesyncFiles: parseIntInRange(
      env.REPLAY_MAX_DESYNC_FILES,
      100,
      1,
      100000,
    ),
    logDir: (env.LOG_DIR ?? '').trim(),
    logRetentionDays: parseIntInRange(env.LOG_RETENTION_DAYS, 14, 1, 365),
  };
}

interface SecretFileCache {
  path: string;
  mtimeMs: number;
  size: number;
  value: string;
}

let cachedSecretFile: SecretFileCache | null = null;

function parseFirstSecretLine(raw: string): string {
  const cleaned = raw.replace(/^\uFEFF/, '');
  for (const line of cleaned.split(/\r?\n/)) {
    const trimmed = line.trim();
    if (trimmed.length > 0 && !trimmed.startsWith('#')) {
      return trimmed.normalize('NFC');
    }
  }
  return '';
}

/**
 * Resolves the active create-room secret dynamically.
 * When `createRoomSecretFile` is configured, that file is the live source of truth:
 * editing, emptying, or deleting it takes effect immediately with zero restart.
 */
export function resolveActiveCreateRoomSecret(config: ServerConfig): string {
  const filePath = config.createRoomSecretFile;
  if (filePath.length > 0) {
    try {
      const stat = fs.statSync(filePath);
      if (
        cachedSecretFile !== null &&
        cachedSecretFile.path === filePath &&
        cachedSecretFile.mtimeMs === stat.mtimeMs &&
        cachedSecretFile.size === stat.size
      ) {
        return cachedSecretFile.value;
      }
      const raw = fs.readFileSync(filePath, 'utf8');
      const value = parseFirstSecretLine(raw);
      cachedSecretFile = {
        path: filePath,
        mtimeMs: stat.mtimeMs,
        size: stat.size,
        value,
      };
      return value;
    } catch (err) {
      const errCode = (err as NodeJS.ErrnoException | null)?.code;
      if (errCode === 'ENOENT') {
        cachedSecretFile = null;
        return '';
      }
      const fallback = cachedSecretFile?.value ?? config.createRoomSecret;
      return fallback.length > 0 ? fallback.normalize('NFC') : '';
    }
  }
  return config.createRoomSecret.length > 0
    ? config.createRoomSecret.normalize('NFC')
    : '';
}

export function validHotfixVersion(value: unknown): string {
  return typeof value === 'string' && /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/.test(value)
    ? value : '';
}

// One reader per server. Keep the last good version across transient mount/read failures.
export function createHotfixVersionReader(config: ServerConfig): () => string {
  let version = validHotfixVersion(config.minHotfixVersion);
  let nextRead = 0;
  return () => {
    const now = Date.now();
    if (config.hotfixMetaPath && now >= nextRead) {
      nextRead = now + 5000;
      try {
        const meta = JSON.parse(fs.readFileSync(config.hotfixMetaPath, 'utf8'));
        version = validHotfixVersion(meta?.version) || version;
      } catch {
        // Unmounted or invalid metadata uses the static fallback until the first valid read.
      }
    }
    return version;
  };
}
