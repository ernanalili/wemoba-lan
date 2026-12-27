import { createHmac, randomBytes } from 'node:crypto';
import { formatOpcode } from './logger.ts';
import { MsgType, type RoomPhase } from './protocol.ts';
import type { ClientSession, Room } from './room_manager.ts';

const HISTORY_SIZE = 50;
const GATE_CODES = new Set([
  'VERSION_MISMATCH', 'HOTFIX_OUTDATED', 'ROOM_HOTFIX_MISMATCH',
  'LOGIC_ENGINE_MISMATCH', 'NAV_GEOM_MISMATCH', 'CLIENT_UPDATE_REQUIRED',
  'BAD_DATA_HASH', 'DATA_HASH_MISMATCH', 'INVALID_CREATE_SECRET',
  'RATE_LIMITED', 'SERVER_FULL', 'ROOM_FULL',
]);
const ABNORMAL_REASONS = new Set([
  'socket_error', 'protocol_error', 'heartbeat_timeout',
  'unauthenticated_timeout', 'backpressure_overflow', 'write_error',
]);
const NORMAL_REASONS = new Set([
  'client_eof', 'socket_close', 'server_shutdown', 'idle_detached_timeout',
  'session_replaced', 'ghost_lobby_slot_reclaimed',
]);

class History<T> {
  private readonly entries: T[] = [];
  private next = 0;

  push(event: T): void {
    this.entries[this.next] = event;
    this.next = (this.next + 1) % HISTORY_SIZE;
  }

  find(predicate: (event: T) => boolean): T | undefined {
    return this.entries.find(predicate);
  }

  newestFirst(): T[] {
    const ordered = this.entries.slice(this.next).concat(this.entries.slice(0, this.next));
    return structuredClone(ordered.reverse());
  }
}

type Histogram = Record<string, number>;

function increment(histogram: Histogram, key: string | number): void {
  histogram[key] = (histogram[key] ?? 0) + 1;
}

interface Desync {
  timestamp: number;
  room_code: string;
  match_id: string | null;
  map_id: number;
  tick: number;
  baseline_slot: number;
  mismatched_slots: number[];
  mismatched_count: number;
  reporter_count: number;
  clients: {
    slot: number;
    client_build: number | null;
    hotfix_version: string | null;
    geometry_hash: string;
  }[];
}

interface Disconnect {
  timestamp: number;
  reason: string;
  room_code: string | null;
  room_state: RoomPhase | null;
  player_id: string | null;
  rtt_ms: number;
  alive_sec: number;
  err_code: string | null;
}

interface GateRejection {
  timestamp: number;
  opcode: string | null;
  reason_code: string;
  client_build: number | null;
  hotfix_version: string | null;
  remote_ip_hash: string;
}

// Only measured RTTs participate. A reported 0 ms is valid on a LAN.
export function rttStats(samples: number[]) {
  samples.sort((a, b) => a - b);
  const count = samples.length;
  const sum = samples.reduce((total, ms) => total + ms, 0);
  return {
    count,
    avg_ms: count ? Math.round(sum * 10 / count) / 10 : 0,
    p50_ms: samples[Math.ceil(count * 0.50) - 1] ?? 0,
    p95_ms: samples[Math.ceil(count * 0.95) - 1] ?? 0,
    max_ms: samples[count - 1] ?? 0,
  };
}

type SessionView = Readonly<Pick<ClientSession,
  'closed' | 'roomCode' | 'clientBuild' | 'hotfixVersion' | 'rttMs' | 'hasRtt'>>;
type RoomView = Readonly<Pick<Room, 'state' | 'mapId' | 'navGeomHash'>>;

export class OpsMetrics {
  private readonly ipKey = randomBytes(32);
  private readonly desyncs = new History<Desync>();
  private readonly disconnects = new History<Disconnect>();
  private readonly rejections = new History<GateRejection>();
  private readonly disconnectReasons: Histogram = Object.create(null);
  private readonly gateRejections: Histogram = Object.create(null);
  private readonly disconnected = new WeakSet<ClientSession>();
  private readonly affectedRooms = new WeakMap<Room, {
    matchId: string | null;
    ticks: Uint32Array;
  }>();
  private desyncIncidents = 0;
  private desyncRoomsTotal = 0;
  matchesStarted = 0;
  matchesCompleted = 0;

  recordGateRejection(
    ip: string, opcode: number | null, code: string,
    session?: Pick<SessionView, 'clientBuild' | 'hotfixVersion'>,
  ): void {
    if (!GATE_CODES.has(code) || opcode === MsgType.FRAME_INPUT) return;
    increment(this.gateRejections, code);
    this.rejections.push({
      timestamp: Date.now(),
      opcode: opcode === null ? null : formatOpcode(opcode),
      reason_code: code,
      client_build: session?.clientBuild ?? null,
      hotfix_version: session?.hotfixVersion || null,
      remote_ip_hash: createHmac('sha256', this.ipKey).update(ip).digest('hex').slice(0, 16),
    });
  }

  recordDisconnect(
    session: ClientSession, reason: string, state: RoomPhase | null, errCode?: string,
  ): void {
    // Heartbeat eviction can precede the transport's close callback.
    if (this.disconnected.has(session)) return;
    this.disconnected.add(session);
    const abnormal = ABNORMAL_REASONS.has(reason);
    const label = abnormal || NORMAL_REASONS.has(reason) ? reason : 'other';
    increment(this.disconnectReasons, label);
    if (!abnormal) return;
    const now = Date.now();
    this.disconnects.push({
      timestamp: now,
      reason,
      room_code: session.roomCode,
      room_state: state,
      player_id: session.playerId,
      rtt_ms: session.rttMs,
      alive_sec: Number(((now - session.connectedAtMs) / 1000).toFixed(1)),
      err_code: errCode?.slice(0, 64) ?? null,
    });
  }

  recordDesync(
    room: Readonly<Room>, tick: number, baseline: { slot: number; totalHex: string },
    reports: ReadonlyMap<number, { slot: number; totalHex: string }>,
    frameWindowSize: number,
  ): void {
    // A lobby can host multiple matches. Never retain the room or its frame history.
    let affected = this.affectedRooms.get(room);
    if (!affected) this.desyncRoomsTotal++;
    if (!affected || affected.matchId !== room.matchId) {
      affected = { matchId: room.matchId, ticks: new Uint32Array(frameWindowSize) };
      this.affectedRooms.set(room, affected);
    }
    const mismatchedSlots = Array.from(reports.values())
      .filter(sample => sample.totalHex !== baseline.totalHex)
      .map(sample => sample.slot);
    // Accepted frames start at 1. A reused index always belongs to an expired frame.
    const index = tick % frameWindowSize;
    if (affected.ticks[index] === tick) {
      // Later reporters can change the majority for the same frame.
      const event = this.desyncs.find(e => e.match_id === room.matchId && e.tick === tick);
      if (event) {
        event.baseline_slot = baseline.slot;
        event.mismatched_slots = mismatchedSlots;
        event.mismatched_count = mismatchedSlots.length;
        event.reporter_count = reports.size;
      }
      return;
    }
    affected.ticks[index] = tick;
    this.desyncIncidents++;
    this.desyncs.push({
      timestamp: Date.now(),
      room_code: room.roomCode,
      match_id: room.matchId,
      map_id: room.mapId,
      tick,
      baseline_slot: baseline.slot,
      mismatched_slots: mismatchedSlots,
      mismatched_count: mismatchedSlots.length,
      reporter_count: reports.size,
      clients: Array.from(room.slots.values()).filter(p => !p.isAi).map(p => ({
        slot: p.slot,
        client_build: p.clientVersion?.clientBuild ?? null,
        hotfix_version: p.clientVersion?.hotfixVersion || null,
        geometry_hash: room.navGeomHash,
      })),
    });
  }

  health(sessions: ReadonlySet<SessionView>) {
    const samples: number[] = [];
    for (const session of sessions) {
      if (!session.closed && session.hasRtt) samples.push(session.rttMs);
    }
    return {
      desync_incidents_total: this.desyncIncidents,
      matches_started_total: this.matchesStarted,
      matches_completed_total: this.matchesCompleted,
      rtt_p95_ms: rttStats(samples).p95_ms,
    };
  }

  diagnostics(sessions: ReadonlySet<SessionView>, rooms: ReadonlyMap<string, RoomView>) {
    const builds: Histogram = Object.create(null);
    const hotfixes: Histogram = Object.create(null);
    const states: Histogram = Object.create(null);
    const maps: Histogram = Object.create(null);
    const geometry: Record<string, Histogram> = Object.create(null);
    const samples: number[] = [];
    let online = 0;
    let inRoom = 0;
    for (const s of sessions) {
      if (s.closed) continue;
      online++;
      if (s.roomCode !== null) inRoom++;
      if (s.hasRtt) samples.push(s.rttMs);
      increment(builds, s.clientBuild ?? 'unknown');
      increment(hotfixes, s.hotfixVersion || 'unknown');
    }
    for (const room of rooms.values()) {
      increment(states, room.state);
      increment(maps, room.mapId);
      if (room.navGeomHash) {
        increment(geometry[room.mapId] ??= Object.create(null), room.navGeomHash);
      }
    }
    return {
      counters: {
        matches_started: this.matchesStarted,
        matches_completed: this.matchesCompleted,
        desync_incidents: this.desyncIncidents,
        desync_rooms_total: this.desyncRoomsTotal,
        disconnect_reasons: { ...this.disconnectReasons },
        gate_rejections: { ...this.gateRejections },
      },
      online_snapshot: {
        connected_clients: online,
        in_room_clients: inRoom,
        rtt: rttStats(samples),
        client_build: builds,
        hotfix_version: hotfixes,
        rooms_by_state: states,
        rooms_by_map_id: maps,
        geometry_hash_by_map_id: geometry,
      },
      recent_desyncs: this.desyncs.newestFirst(),
      recent_abnormal_disconnects: this.disconnects.newestFirst(),
      recent_gate_rejections: this.rejections.newestFirst(),
    };
  }
}
