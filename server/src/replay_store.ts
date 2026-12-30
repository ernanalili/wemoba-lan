import { Buffer } from 'node:buffer';
import crypto from 'node:crypto';
import fs from 'node:fs/promises';
import path from 'node:path';
import zlib from 'node:zlib';
import type { ServerConfig } from './config.ts';
import { logger, sanitizeLogString } from './logger.ts';
import {
  decodeFrameBroadcastPayload,
  type MatchInitPayload,
  ProtocolError,
} from './protocol.ts';

const WMR_MAGIC = Buffer.from('WMR1', 'ascii');
const MAX_DECOMPRESSED_WMR_BYTES = 64 * 1024 * 1024; // 64 MiB safety ceiling
const STALE_TMP_TTL_MS = 10 * 60 * 1000;

export type ReplayCategory = 'desync' | 'normal';

export interface WmrRecordedHashEntry {
  frame: number;
  totalHex: string;
  posHex: string;
  hpHex: string;
  goldHex: string;
  rngHex: string;
}

export interface WmrReplayHeader {
  wmr_version: 1;
  client_build: number;
  hotfix_version?: string;
  dataHash?: string;
  created_at_ms: number;
  battle_started_at_ms: number | null;
  ended_at_ms: number;
  earliest_buffered_frame: number;
  final_frame: number;
  buffered_frame_count: number;
  winning_team: number;
  end_reason: string;
  first_desync_frame: number | null;
  match_init: MatchInitPayload;
  recorded_hashes?: WmrRecordedHashEntry[];
}

export interface LoadedWmrReplay {
  readonly filePath: string;
  readonly fileName: string;
  readonly category: ReplayCategory;
  readonly compressedBytes: number;
  readonly header: WmrReplayHeader;
  readonly framePayloads: Buffer[];
  readonly firstFrameNo: number;
  readonly lastFrameNo: number;
}

export interface PersistReplayInput {
  readonly matchId: string;
  readonly roomCode: string;
  readonly clientBuild: number;
  readonly hotfixVersion: string;
  readonly dataHash?: string;
  readonly createdAtMs: number;
  readonly battleStartedAtMs: number | null;
  readonly endedAtMs: number;
  readonly earliestBufferedFrame: number;
  readonly finalFrame: number;
  readonly winningTeam: number;
  readonly endReason: string;
  readonly firstDesyncFrame: number | null;
  readonly mustPersistReplay: boolean;
  readonly matchInit: MatchInitPayload;
  readonly frameHistory: ReadonlyArray<Buffer>;
  readonly recordedHashes?: ReadonlyArray<WmrRecordedHashEntry>;
}

export interface PersistReplayResult {
  readonly saved: boolean;
  readonly category: ReplayCategory | null;
  readonly filePath: string | null;
  readonly uncompressedBytes: number;
  readonly compressedBytes: number;
}

export interface ReplayFileMeta {
  readonly filePath: string;
  readonly fileName: string;
  readonly matchId: string;
  readonly category: ReplayCategory;
  readonly mtimeMs: number;
  readonly sizeBytes: number;
}

function sanitizeMatchIdForFile(rawMatchId: string, fallbackTs: number): string {
  const cleaned = rawMatchId
    .trim()
    .replace(/[^A-Za-z0-9_.-]+/g, '_')
    .replace(/^_+|_+$/g, '')
    .slice(0, 96);
  return cleaned.length > 0 ? cleaned : `m_${fallbackTs}`;
}

function gzipBufferAsync(raw: Buffer): Promise<Buffer> {
  return new Promise((resolve, reject) => {
    zlib.gzip(raw, { level: 6 }, (err, compressed) => {
      if (err) {
        reject(err);
      } else {
        resolve(compressed);
      }
    });
  });
}

function gunzipBufferAsync(compressed: Buffer): Promise<Buffer> {
  return new Promise((resolve, reject) => {
    zlib.gunzip(
      compressed,
      { maxOutputLength: MAX_DECOMPRESSED_WMR_BYTES },
      (err, raw) => {
        if (err) {
          reject(err);
        } else {
          resolve(raw);
        }
      },
    );
  });
}

export function encodeWmrContainerBuffer(
  header: WmrReplayHeader,
  frameHistory: ReadonlyArray<Buffer>,
): Buffer {
  const headerJsonBytes = Buffer.from(JSON.stringify(header), 'utf8');
  let frameBodyBytes = 0;
  for (const frameBuf of frameHistory) {
    frameBodyBytes += frameBuf.length;
  }

  const totalBytes = 8 + headerJsonBytes.length + frameBodyBytes;
  const out = Buffer.allocUnsafe(totalBytes);
  WMR_MAGIC.copy(out, 0);
  out.writeUInt32BE(headerJsonBytes.length >>> 0, 4);
  headerJsonBytes.copy(out, 8);

  let offset = 8 + headerJsonBytes.length;
  for (const frameBuf of frameHistory) {
    frameBuf.copy(out, offset);
    offset += frameBuf.length;
  }
  return out;
}

export async function decodeWmrGzipBuffer(
  compressed: Buffer,
  filePath = '<memory>',
  category: ReplayCategory = 'normal',
): Promise<LoadedWmrReplay> {
  const raw = await gunzipBufferAsync(compressed);
  if (raw.length < 8) {
    throw new ProtocolError('BAD_WMR_FILE', 'WMR container shorter than 8-byte preamble');
  }
  if (!raw.subarray(0, 4).equals(WMR_MAGIC)) {
    throw new ProtocolError('BAD_WMR_MAGIC', 'Invalid WMR magic (expected WMR1)');
  }
  const headerLen = raw.readUInt32BE(4);
  if (headerLen < 2 || 8 + headerLen > raw.length) {
    throw new ProtocolError(
      'BAD_WMR_HEADER_LEN',
      `Invalid WMR header byte length: ${headerLen}`,
    );
  }

  let header: WmrReplayHeader;
  try {
    header = JSON.parse(
      raw.subarray(8, 8 + headerLen).toString('utf8'),
    ) as WmrReplayHeader;
  } catch (err) {
    throw new ProtocolError(
      'BAD_WMR_HEADER_JSON',
      `Failed to parse WMR JSON header: ${(err as Error).message}`,
    );
  }

  if (
    !header ||
    typeof header !== 'object' ||
    header.wmr_version !== 1 ||
    !header.match_init ||
    typeof header.match_init !== 'object'
  ) {
    throw new ProtocolError('BAD_WMR_HEADER', 'Unsupported or incomplete WMR1 header');
  }

  const framePayloads: Buffer[] = [];
  let cursor = 8 + headerLen;
  let firstFrameNo = 0;
  let lastFrameNo = 0;

  while (cursor < raw.length) {
    const decoded = decodeFrameBroadcastPayload(raw, cursor);
    const frameSlice = Buffer.from(
      raw.subarray(cursor, cursor + decoded.bytesRead),
    );
    if (framePayloads.length === 0) {
      firstFrameNo = decoded.frameNo;
    }
    lastFrameNo = decoded.frameNo;
    framePayloads.push(frameSlice);
    cursor += decoded.bytesRead;
  }

  return {
    filePath,
    fileName: path.basename(filePath),
    category,
    compressedBytes: compressed.length,
    header,
    framePayloads,
    firstFrameNo,
    lastFrameNo,
  };
}

export class ReplayStore {
  private static readonly MAX_WRITE_CONCURRENCY = 2;
  private readonly config: ServerConfig;
  private readonly persistedKeys = new Set<string>();
  private readonly inFlightWrites = new Set<Promise<PersistReplayResult>>();
  private activeWriteCount = 0;
  private readonly writeWaitQueue: Array<() => void> = [];
  private pruneRunning = false;

  constructor(config: ServerConfig) {
    this.config = config;
  }

  private acquireWriteSlot(): Promise<void> {
    if (this.activeWriteCount < ReplayStore.MAX_WRITE_CONCURRENCY) {
      this.activeWriteCount += 1;
      return Promise.resolve();
    }
    return new Promise<void>((resolve) => {
      this.writeWaitQueue.push(() => {
        this.activeWriteCount += 1;
        resolve();
      });
    });
  }

  private releaseWriteSlot(): void {
    this.activeWriteCount = Math.max(0, this.activeWriteCount - 1);
    const next = this.writeWaitQueue.shift();
    if (next) {
      next();
    }
  }

  getBaseDir(): string {
    return path.resolve(this.config.replayDir);
  }

  getCategoryDir(category: ReplayCategory): string {
    return path.join(this.getBaseDir(), category);
  }

  shouldPersist(input: {
    mustPersistReplay: boolean;
    firstDesyncFrame: number | null;
    frameCount: number;
  }): ReplayCategory | null {
    if (input.frameCount <= 0) {
      return null;
    }
    if (this.config.replaySaveMode === 'off') {
      return null;
    }
    const isDesync =
      input.mustPersistReplay || input.firstDesyncFrame !== null;
    if (isDesync) {
      return 'desync';
    }
    if (this.config.replaySaveMode === 'all') {
      return 'normal';
    }
    return null;
  }

  /**
   * Non-blocking fire-and-forget wrapper safe to invoke directly inside
   * finishMatchAndResetToLobby() or destroyRoom() before clearing room.frameHistory.
   * Captures shallow array slice of immutable frame Buffers synchronously, then compresses
   * and atomically renames on background worker threads.
   */
  persistIfEligibleFireAndForget(input: PersistReplayInput): void {
    const category = this.shouldPersist({
      mustPersistReplay: input.mustPersistReplay,
      firstDesyncFrame: input.firstDesyncFrame,
      frameCount: input.frameHistory.length,
    });
    if (category === null) {
      return;
    }

    const dedupeKey = `${category}:${input.matchId}`;
    if (this.persistedKeys.has(dedupeKey)) {
      return;
    }
    this.persistedKeys.add(dedupeKey);
    if (this.persistedKeys.size > 4096) {
      const oldest = this.persistedKeys.values().next().value;
      if (oldest !== undefined) {
        this.persistedKeys.delete(oldest);
      }
    }

    // Snapshot immutable Buffer references immediately before caller zeroes room.frameHistory
    const snapshotFrames = Array.from(input.frameHistory);
    const snapshotHashes = input.recordedHashes
      ? Array.from(input.recordedHashes)
      : undefined;
    const clonedInit: MatchInitPayload = JSON.parse(
      JSON.stringify(input.matchInit),
    ) as MatchInitPayload;

    const snapshotInput: PersistReplayInput = {
      ...input,
      matchInit: clonedInit,
      frameHistory: snapshotFrames,
      recordedHashes: snapshotHashes,
    };

    void this.persistAsync(snapshotInput, category);
  }

  async flushInFlight(): Promise<void> {
    while (this.inFlightWrites.size > 0) {
      await Promise.allSettled(Array.from(this.inFlightWrites));
    }
  }

  async persistLoadedReplayAsDesync(
    loaded: LoadedWmrReplay,
    firstDesyncFrame: number,
    recordedHashes?: ReadonlyArray<WmrRecordedHashEntry>,
  ): Promise<PersistReplayResult> {
    const updatedHeader: WmrReplayHeader = {
      ...loaded.header,
      first_desync_frame: firstDesyncFrame,
      ...(recordedHashes && recordedHashes.length > 0
        ? { recorded_hashes: Array.from(recordedHashes) }
        : {}),
    };
    return this.writeWmrAtomic(
      'desync',
      loaded.header.match_init.match_id,
      loaded.header.match_init.room_code,
      updatedHeader,
      loaded.framePayloads,
    );
  }

  async persistAsync(
    input: PersistReplayInput,
    forcedCategory?: ReplayCategory,
  ): Promise<PersistReplayResult> {
    const category =
      forcedCategory ??
      this.shouldPersist({
        mustPersistReplay: input.mustPersistReplay,
        firstDesyncFrame: input.firstDesyncFrame,
        frameCount: input.frameHistory.length,
      });

    if (category === null) {
      return {
        saved: false,
        category: null,
        filePath: null,
        uncompressedBytes: 0,
        compressedBytes: 0,
      };
    }

    const header: WmrReplayHeader = {
      wmr_version: 1,
      client_build: input.clientBuild,
      hotfix_version: input.hotfixVersion,
      ...(input.dataHash ? { dataHash: input.dataHash } : {}),
      created_at_ms: input.createdAtMs,
      battle_started_at_ms: input.battleStartedAtMs,
      ended_at_ms: input.endedAtMs,
      earliest_buffered_frame: input.earliestBufferedFrame,
      final_frame: input.finalFrame,
      buffered_frame_count: input.frameHistory.length,
      winning_team: input.winningTeam,
      end_reason: input.endReason,
      first_desync_frame: input.firstDesyncFrame,
      match_init: input.matchInit,
      ...(input.recordedHashes && input.recordedHashes.length > 0
        ? { recorded_hashes: Array.from(input.recordedHashes) }
        : {}),
    };

    return this.writeWmrAtomic(
      category,
      input.matchId,
      input.roomCode,
      header,
      input.frameHistory,
    );
  }

  private writeWmrAtomic(
    category: ReplayCategory,
    matchId: string,
    roomCode: string,
    header: WmrReplayHeader,
    frameHistory: ReadonlyArray<Buffer>,
  ): Promise<PersistReplayResult> {
    const task = (async (): Promise<PersistReplayResult> => {
      await this.acquireWriteSlot();
      const dir = this.getCategoryDir(category);
      const safeName = sanitizeMatchIdForFile(matchId, header.ended_at_ms);
      const targetPath = path.join(dir, `${safeName}.wmr.gz`);
      const tmpSuffix = `${process.pid}.${crypto.randomBytes(4).toString('hex')}.tmp`;
      const tmpPath = `${targetPath}.${tmpSuffix}`;

      try {
        await fs.mkdir(dir, { recursive: true });
        const rawWmr = encodeWmrContainerBuffer(header, frameHistory);
        const compressed = await gzipBufferAsync(rawWmr);
        await fs.writeFile(tmpPath, compressed);
        await fs.rename(tmpPath, targetPath);

        logger.info('MATCH', 'replay_persisted', {
          roomCode,
          matchId: sanitizeLogString(matchId, 80),
          category,
          frames: frameHistory.length,
          earliestFrame: header.earliest_buffered_frame,
          finalFrame: header.final_frame,
          firstDesyncFrame: header.first_desync_frame,
          rawBytes: rawWmr.length,
          gzBytes: compressed.length,
          file: path.basename(targetPath),
        });

        void this.pruneOldReplaysAsync();

        return {
          saved: true,
          category,
          filePath: targetPath,
          uncompressedBytes: rawWmr.length,
          compressedBytes: compressed.length,
        };
      } catch (err) {
        try {
          await fs.unlink(tmpPath);
        } catch {
          // Ignore cleanup failure if tmp file was never created
        }
        logger.error('MATCH', 'replay_persist_failed', {
          roomCode,
          matchId: sanitizeLogString(matchId, 80),
          category,
          reason: sanitizeLogString((err as Error).message || 'write_failed', 140),
        });
        return {
          saved: false,
          category,
          filePath: null,
          uncompressedBytes: 0,
          compressedBytes: 0,
        };
      } finally {
        this.releaseWriteSlot();
      }
    })();

    this.inFlightWrites.add(task);
    void task.finally(() => {
      this.inFlightWrites.delete(task);
    });
    return task;
  }

  async listReplays(categoryFilter?: ReplayCategory): Promise<ReplayFileMeta[]> {
    const categories: ReplayCategory[] = categoryFilter
      ? [categoryFilter]
      : ['desync', 'normal'];
    const items: ReplayFileMeta[] = [];

    for (const category of categories) {
      const dir = this.getCategoryDir(category);
      let entries: string[];
      try {
        entries = await fs.readdir(dir);
      } catch {
        continue;
      }
      for (const name of entries) {
        if (!name.endsWith('.wmr.gz')) {
          continue;
        }
        const fullPath = path.join(dir, name);
        try {
          const st = await fs.stat(fullPath);
          if (!st.isFile()) {
            continue;
          }
          items.push({
            filePath: fullPath,
            fileName: name,
            matchId: name.slice(0, -'.wmr.gz'.length),
            category,
            mtimeMs: st.mtimeMs,
            sizeBytes: st.size,
          });
        } catch {
          // Ignore concurrently removed files
        }
      }
    }

    items.sort((a, b) => b.mtimeMs - a.mtimeMs);
    return items;
  }

  /**
   * Resolves a replay file by query token:
   *   - "latest"            -> newest .wmr.gz across desync/ and normal/ (prefers desync/ if any when tied)
   *   - "latest:desync"     -> newest .wmr.gz in desync/
   *   - "latest:normal"     -> newest .wmr.gz in normal/
   *   - "<matchId or stem>" -> exact or prefix match (searches desync/ first, then normal/)
   */
  async loadReplay(query: string): Promise<LoadedWmrReplay | null> {
    const trimmed = query.trim();
    if (trimmed.length === 0) {
      return null;
    }
    const lower = trimmed.toLowerCase();

    let target: ReplayFileMeta | undefined;
    if (lower === 'latest') {
      const desyncList = await this.listReplays('desync');
      const normalList = await this.listReplays('normal');
      const all = [...desyncList, ...normalList].sort(
        (a, b) => b.mtimeMs - a.mtimeMs,
      );
      target = all[0];
    } else if (lower === 'latest:desync' || lower === 'desync') {
      const desyncList = await this.listReplays('desync');
      target = desyncList[0];
    } else if (lower === 'latest:normal' || lower === 'normal') {
      const normalList = await this.listReplays('normal');
      target = normalList[0];
    } else {
      const normalizedStem = trimmed.endsWith('.wmr.gz')
        ? trimmed.slice(0, -'.wmr.gz'.length)
        : trimmed;
      const safeQuery = normalizedStem.replace(/[^A-Za-z0-9_.-]+/g, '_');
      if (safeQuery.length === 0) {
        return null;
      }
      const ordered = [
        ...(await this.listReplays('desync')),
        ...(await this.listReplays('normal')),
      ];
      target =
        ordered.find((item) => item.matchId === safeQuery) ??
        ordered.find((item) => item.matchId.includes(safeQuery));
    }

    if (!target) {
      return null;
    }

    const compressed = await fs.readFile(target.filePath);
    return decodeWmrGzipBuffer(compressed, target.filePath, target.category);
  }

  async pruneOldReplaysAsync(): Promise<void> {
    if (this.pruneRunning) {
      return;
    }
    this.pruneRunning = true;
    try {
      const nowMs = Date.now();
      const normalMaxAgeMs =
        this.config.replayRetentionDays * 24 * 60 * 60 * 1000;

      await this.pruneCategoryDir(
        'normal',
        nowMs,
        normalMaxAgeMs,
        this.config.replayMaxNormalFiles,
      );
      await this.pruneCategoryDir(
        'desync',
        nowMs,
        null,
        this.config.replayMaxDesyncFiles,
      );
    } catch (err) {
      logger.warn('SERVER', 'replay_prune_warning', {
        reason: sanitizeLogString((err as Error).message || 'prune_error', 120),
      });
    } finally {
      this.pruneRunning = false;
    }
  }

  private async pruneCategoryDir(
    category: ReplayCategory,
    nowMs: number,
    maxAgeMs: number | null,
    maxFiles: number,
  ): Promise<void> {
    const dir = this.getCategoryDir(category);
    let entries: string[];
    try {
      entries = await fs.readdir(dir);
    } catch {
      return;
    }

    const survivors: { fullPath: string; mtimeMs: number }[] = [];
    for (const name of entries) {
      const fullPath = path.join(dir, name);
      let st;
      try {
        st = await fs.stat(fullPath);
      } catch {
        continue;
      }
      if (!st.isFile()) {
        continue;
      }

      if (name.endsWith('.tmp')) {
        if (nowMs - st.mtimeMs > STALE_TMP_TTL_MS) {
          try {
            await fs.unlink(fullPath);
          } catch {
            // Ignore race
          }
        }
        continue;
      }

      if (!name.endsWith('.wmr.gz')) {
        continue;
      }

      if (maxAgeMs !== null && nowMs - st.mtimeMs > maxAgeMs) {
        try {
          await fs.unlink(fullPath);
        } catch {
          // Ignore race
        }
        continue;
      }

      survivors.push({ fullPath, mtimeMs: st.mtimeMs });
    }

    if (survivors.length > maxFiles) {
      survivors.sort((a, b) => a.mtimeMs - b.mtimeMs);
      const excessCount = survivors.length - maxFiles;
      for (let i = 0; i < excessCount; i++) {
        try {
          await fs.unlink(survivors[i]!.fullPath);
        } catch {
          // Ignore race
        }
      }
    }
  }
}
