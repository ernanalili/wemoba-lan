import { randomBytes } from 'node:crypto';
import dgram from 'node:dgram';
import type { ListenEndpoint } from './config.ts';
import { logger } from './logger.ts';

const HEARTBEAT = 1;
const AUDIO_ADPCM16K = 2;
const HEARTBEAT_ACK = 3;
const HEADER_BYTES = 16;
const AUDIO_BYTES = HEADER_BYTES + 4 + 160;
const ACTIVE_MS = 15000;
const PACKETS_PER_SECOND = 75;

interface VoiceMember {
  playerId: string;
  slot: number;
  team: number;
}

interface VoicePeer extends VoiceMember {
  roomCode: string;
  phase: string;
  token: bigint;
  tokenHex: string;
  rinfo: dgram.RemoteInfo | null;
  lastSeenMs: number;
  windowStartMs: number;
  windowPackets: number;
}

export class VoiceRelay {
  private readonly endpoint?: ListenEndpoint;
  private socket?: dgram.Socket;
  private boundPort = 0;
  private readonly byToken = new Map<bigint, VoicePeer>();
  private readonly byPlayer = new Map<string, VoicePeer>();
  private readonly byRoom = new Map<string, Set<VoicePeer>>();
  private readonly lastAudioActivity = new Map<string, number>();
  private readonly onRoomAudioActivity?: (roomCode: string, nowMs: number) => void;
  private rxPackets = 0;
  private txPackets = 0;
  private droppedPackets = 0;

  constructor(endpoint?: ListenEndpoint, onRoomAudioActivity?: (roomCode: string, nowMs: number) => void) {
    this.endpoint = endpoint;
    this.onRoomAudioActivity = onRoomAudioActivity;
  }

  get port(): number {
    return this.boundPort;
  }

  async start(): Promise<ListenEndpoint | undefined> {
    const ep = this.endpoint;
    if (!ep) return undefined;
    if (this.socket) throw new Error('Voice relay already started');
    const socket = dgram.createSocket('udp4');
    this.socket = socket;
    socket.on('message', this.onMessage);
    await new Promise<void>((resolve, reject) => {
      socket.once('error', reject);
      socket.bind(ep.port, ep.host, () => {
        socket.off('error', reject);
        resolve();
      });
    });
    socket.on('error', (err) => {
      logger.error('SERVER', 'voice_udp_runtime_error', { reason: err.message });
    });
    const addr = socket.address();
    this.boundPort = addr.port;
    return { host: addr.address, port: addr.port };
  }

  async stop(): Promise<void> {
    const socket = this.socket;
    this.socket = undefined;
    this.boundPort = 0;
    this.clearAll();
    if (socket) await new Promise<void>((resolve) => socket.close(resolve));
  }

  rotatePeer(roomCode: string, playerId: string, slot: number, team: number, phase: string): string {
    this.removePlayer(playerId);
    return this.ensurePeer(roomCode, playerId, slot, team, phase);
  }

  ensurePeer(roomCode: string, playerId: string, slot: number, team: number, phase: string): string {
    if (!this.endpoint) return '0000000000000000';
    const existing = this.byPlayer.get(playerId);
    if (existing?.roomCode === roomCode) {
      existing.slot = slot;
      existing.team = team;
      existing.phase = phase;
      return existing.tokenHex;
    }
    if (existing) this.removePlayer(playerId);

    // Hex encodes the eight wire bytes in order. Zero is reserved for redacted headers.
    let bytes: Buffer;
    let token: bigint;
    do {
      bytes = randomBytes(8);
      token = bytes.readBigUInt64LE(0);
    } while (token === 0n || this.byToken.has(token));

    const peer: VoicePeer = {
      roomCode, playerId, slot, team, phase, token, tokenHex: bytes.toString('hex'),
      rinfo: null, lastSeenMs: 0, windowStartMs: 0, windowPackets: 0,
    };
    this.byToken.set(token, peer);
    this.byPlayer.set(playerId, peer);
    let peers = this.byRoom.get(roomCode);
    if (!peers) {
      peers = new Set();
      this.byRoom.set(roomCode, peers);
    }
    peers.add(peer);
    return peer.tokenHex;
  }

  syncRoom(roomCode: string, phase: string, humans: ReadonlyArray<VoiceMember>): void {
    if (!this.endpoint) return;
    const peers = this.byRoom.get(roomCode);
    if (peers) {
      for (const peer of peers) {
        if (!humans.some((p) => p.playerId === peer.playerId)) this.removePlayer(peer.playerId);
      }
    }
    for (const p of humans) {
      // A disconnected slot in an old room must never reclaim a newer admission.
      const current = this.byPlayer.get(p.playerId);
      if (!current || current.roomCode === roomCode) {
        this.ensurePeer(roomCode, p.playerId, p.slot, p.team, phase);
      }
    }
  }

  removePlayer(playerId: string, roomCode?: string): void {
    const peer = this.byPlayer.get(playerId);
    if (!peer || (roomCode !== undefined && peer.roomCode !== roomCode)) return;
    this.byToken.delete(peer.token);
    this.byPlayer.delete(playerId);
    const peers = this.byRoom.get(peer.roomCode)!;
    peers.delete(peer);
    if (peers.size === 0) this.byRoom.delete(peer.roomCode);
  }

  removeRoom(roomCode: string): void {
    this.lastAudioActivity.delete(roomCode);
    const peers = this.byRoom.get(roomCode);
    if (peers) for (const peer of peers) this.removePlayer(peer.playerId);
  }

  clearAll(): void {
    this.byToken.clear();
    this.byPlayer.clear();
    this.byRoom.clear();
    this.lastAudioActivity.clear();
  }

  sweepStale(): void {
    const now = performance.now();
    for (const peer of this.byPlayer.values()) {
      if (peer.rinfo && now - peer.lastSeenMs > ACTIVE_MS) peer.rinfo = null;
    }
  }

  getHealth() {
    const now = performance.now();
    let active = 0;
    for (const peer of this.byPlayer.values()) {
      if (peer.rinfo && now - peer.lastSeenMs <= ACTIVE_MS) active++;
    }
    return {
      enabled: this.boundPort !== 0,
      port: this.boundPort,
      registered_peers: this.byPlayer.size,
      active_udp_peers: active,
      active_rooms: this.byRoom.size,
      rx_packets: this.rxPackets,
      tx_packets: this.txPackets,
      dropped_packets: this.droppedPackets,
    };
  }

  private readonly onSent = (err: Error | null): void => {
    if (err) this.droppedPackets++;
    else this.txPackets++;
  };

  private readonly onMessage = (msg: Buffer, rinfo: dgram.RemoteInfo): void => {
    this.rxPackets++;
    const socket = this.socket;
    if (!socket || !rinfo.port || msg.length < HEADER_BYTES || msg.length > 256 ||
        msg[0] !== 0x57 || msg[1] !== 0x56 || msg[3] > 1) {
      this.droppedPackets++;
      return;
    }
    const heartbeat = msg[2] === HEARTBEAT;
    if (heartbeat ? msg.length > 32 :
        msg[2] !== AUDIO_ADPCM16K || msg.length !== AUDIO_BYTES ||
        (msg[15] & 0x8f) !== 0x81 || msg[18] > 88 || msg[19] !== 0) {
      this.droppedPackets++;
      return;
    }
    const peer = this.byToken.get(msg.readBigUInt64LE(4));
    if (!peer) {
      this.droppedPackets++;
      return;
    }

    const now = performance.now();
    if (peer.windowPackets === 0 || now - peer.windowStartMs >= 1000) {
      peer.windowStartMs = now;
      peer.windowPackets = 0;
    }
    if (peer.windowPackets >= PACKETS_PER_SECOND) {
      this.droppedPackets++;
      return;
    }
    peer.windowPackets++;
    peer.rinfo = rinfo;
    peer.lastSeenMs = now;

    // Sanitize once before either send path. Never mutate the buffer after queuing it.
    const channel = peer.phase === 'LOBBY' && msg[3] === 1 ? 1 : 0;
    msg[3] = channel;
    msg.fill(0, 4, 12);
    msg[14] = peer.slot;
    if (heartbeat) {
      msg[2] = HEARTBEAT_ACK;
      msg[15] = 0;
      socket.send(msg, 0, HEADER_BYTES, rinfo.port, rinfo.address, this.onSent);
      return;
    }

    const previous = this.lastAudioActivity.get(peer.roomCode);
    if (this.onRoomAudioActivity && (previous === undefined || now - previous >= 10000)) {
      this.lastAudioActivity.set(peer.roomCode, now);
      this.onRoomAudioActivity(peer.roomCode, Date.now());
    }
    for (const other of this.byRoom.get(peer.roomCode)!) {
      const dest = other.rinfo;
      if (other === peer || !dest || now - other.lastSeenMs > ACTIVE_MS) continue;
      if (channel === 0 && other.team !== peer.team) continue;
      socket.send(msg, dest.port, dest.address, this.onSent);
    }
  };
}
