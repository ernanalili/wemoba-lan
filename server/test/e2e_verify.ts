import assert from 'node:assert/strict';
import { Buffer } from 'node:buffer';
import crypto from 'node:crypto';
import http from 'node:http';
import net from 'node:net';
import process from 'node:process';
import { Duplex } from 'node:stream';
import { loadConfigFromEnv } from '../src/config.ts';
import { REAL_BOT_HERO_BY_ID } from '../src/hero_roster.ts';
import {
  type BattleStartPayload,
  CMD_EXT_SET_AUTO_AI,
  COMM_SYNC_STRUCT_BYTES,
  type CreateRoomResp,
  type DecodedPacket,
  decodeCommSyncStruct,
  decodeFrameBroadcastPayload,
  decodeReplayRespPayload,
  type ErrorPayload,
  encodeFrameInputPayload,
  encodeJsonPacket,
  encodePacket,
  encodeReplayReqPayload,
  FrameDecoder,
  type JoinRoomResp,
  MODE_SPECS,
  type MatchEndedPayload,
  type MatchInitPayload,
  MsgType,
  type PongPayload,
  type ReconnectResp,
  type RoomChatBroadcastPayload,
  type RoomSnapshot,
} from '../src/protocol.ts';
import type { TransportStream } from '../src/room_manager.ts';
import { type BoundEndpoints, WeMobaLanServer } from '../src/server.ts';

function createInMemoryDuplexPair(): {
  clientStream: Duplex;
  serverStream: Duplex;
} {
  let clientSide!: Duplex;
  let serverSide!: Duplex;

  clientSide = new Duplex({
    read() {},
    write(chunk: Buffer, _enc, cb) {
      const copied = Buffer.from(chunk);
      queueMicrotask(() => {
        if (!serverSide.destroyed) {
          serverSide.push(copied);
        }
      });
      cb();
    },
    destroy(err, cb) {
      queueMicrotask(() => {
        if (!serverSide.destroyed) {
          serverSide.destroy();
        }
      });
      cb(err);
    },
  });

  serverSide = new Duplex({
    read() {},
    write(chunk: Buffer, _enc, cb) {
      const copied = Buffer.from(chunk);
      queueMicrotask(() => {
        if (!clientSide.destroyed) {
          clientSide.push(copied);
        }
      });
      cb();
    },
    destroy(err, cb) {
      queueMicrotask(() => {
        if (!clientSide.destroyed) {
          clientSide.destroy();
        }
      });
      cb(err);
    },
  });

  return { clientStream: clientSide, serverStream: serverSide };
}

class SimTcpClient {
  readonly name: string;
  private stream: TransportStream | null = null;
  private readonly decoder = new FrameDecoder();
  private readonly inbox: DecodedPacket[] = [];
  private readonly waiters: Array<{
    predicate: (pkt: DecodedPacket) => boolean;
    resolve: (pkt: DecodedPacket) => void;
    reject: (err: Error) => void;
    timer: NodeJS.Timeout;
  }> = [];

  readonly broadcastFrames = new Map<number, Buffer>();
  closed = false;

  constructor(name: string) {
    this.name = name;
  }

  async connectTcp(host: string, port: number): Promise<void> {
    await new Promise<void>((resolve, reject) => {
      const sock = net.createConnection({ host, port }, () => {
        sock.setNoDelay(true);
        this.bindStream(sock);
        resolve();
      });
      sock.once('error', (err) => {
        if (!this.stream) {
          reject(err);
        }
      });
    });
  }

  connectSandboxDuplex(server: WeMobaLanServer): void {
    const { clientStream, serverStream } = createInMemoryDuplexPair();
    this.bindStream(clientStream);
    server.attachTransportStream(serverStream);
  }

  private bindStream(stream: TransportStream): void {
    this.stream = stream;
    this.closed = false;

    stream.on('data', (chunk: Buffer) => {
      const packets = this.decoder.push(chunk);
      for (const pkt of packets) {
        if (pkt.msgType === MsgType.FRAME_BROADCAST) {
          const decoded = decodeFrameBroadcastPayload(pkt.payload);
          this.broadcastFrames.set(decoded.frameNo, Buffer.from(pkt.payload));
        }
        this.dispatchPacket(pkt);
      }
    });

    stream.on('close', () => {
      this.closed = true;
    });

    stream.on('error', () => {
      this.closed = true;
    });
  }

  sendJson(msgType: number, body: unknown): void {
    assert(this.stream && !this.closed, `${this.name}: stream not connected`);
    this.stream.write(encodeJsonPacket(msgType, body));
  }

  sendBinary(msgType: number, payload: Buffer): void {
    assert(this.stream && !this.closed, `${this.name}: stream not connected`);
    this.stream.write(encodePacket(msgType, payload));
  }

  sendRawBytes(raw: Buffer): void {
    assert(this.stream && !this.closed, `${this.name}: stream not connected`);
    this.stream.write(raw);
  }

  waitForPacket(
    msgType: number,
    timeoutMs = 5000,
    extraFilter?: (pkt: DecodedPacket) => boolean,
  ): Promise<DecodedPacket> {
    const predicate = (pkt: DecodedPacket): boolean =>
      pkt.msgType === msgType && (extraFilter ? extraFilter(pkt) : true);

    const existingIdx = this.inbox.findIndex(predicate);
    if (existingIdx >= 0) {
      const [hit] = this.inbox.splice(existingIdx, 1);
      return Promise.resolve(hit!);
    }

    return new Promise<DecodedPacket>((resolve, reject) => {
      const timer = setTimeout(() => {
        const idx = this.waiters.findIndex((w) => w.timer === timer);
        if (idx >= 0) {
          this.waiters.splice(idx, 1);
        }
        reject(
          new Error(
            `${this.name}: timed out waiting for msgType=0x${msgType.toString(16)}`,
          ),
        );
      }, timeoutMs);

      this.waiters.push({ predicate, resolve, reject, timer });
    });
  }

  async waitForJson<T>(
    msgType: number,
    timeoutMs = 5000,
    filter?: (obj: T) => boolean,
  ): Promise<T> {
    const pkt = await this.waitForPacket(
      msgType,
      timeoutMs,
      filter
        ? (p) => {
            const parsed = JSON.parse(p.payload.toString('utf8')) as T;
            return filter(parsed);
          }
        : undefined,
    );
    return JSON.parse(pkt.payload.toString('utf8')) as T;
  }

  async waitForFrameCount(
    targetFrameNo: number,
    timeoutMs = 15000,
  ): Promise<void> {
    const deadline = Date.now() + timeoutMs;
    while (!this.broadcastFrames.has(targetFrameNo)) {
      if (Date.now() > deadline) {
        throw new Error(
          `${this.name}: timed out waiting for frame ${targetFrameNo} (highest=${Math.max(0, ...this.broadcastFrames.keys())})`,
        );
      }
      await new Promise((r) => setTimeout(r, 15));
    }
  }

  destroyAbruptly(): void {
    this.closed = true;
    if (this.stream) {
      this.stream.destroy();
      this.stream = null;
    }
    this.decoder.reset();
  }

  private dispatchPacket(pkt: DecodedPacket): void {
    const waiterIdx = this.waiters.findIndex((w) => w.predicate(pkt));
    if (waiterIdx >= 0) {
      const [w] = this.waiters.splice(waiterIdx, 1);
      clearTimeout(w!.timer);
      w!.resolve(pkt);
      return;
    }
    this.inbox.push(pkt);
  }
}

function httpGetJson<T>(
  host: string,
  port: number,
  path: string,
): Promise<{ status: number; data: T }> {
  return new Promise((resolve, reject) => {
    const req = http.get({ host, port, path }, (res) => {
      const chunks: Buffer[] = [];
      res.on('data', (c: Buffer) => chunks.push(c));
      res.on('end', () => {
        try {
          const text = Buffer.concat(chunks).toString('utf8');
          resolve({
            status: res.statusCode ?? 0,
            data: JSON.parse(text) as T,
          });
        } catch (err) {
          reject(err);
        }
      });
    });
    req.on('error', reject);
  });
}

function sha256Hex(buffers: ReadonlyArray<Buffer>): string {
  const hash = crypto.createHash('sha256');
  for (const b of buffers) {
    hash.update(b);
  }
  return hash.digest('hex');
}

function buildMoveForwardCommSync(
  playerNumId: number,
  frameCnt: number,
  speed: number,
  dstX: number,
  dstZ: number,
): Buffer {
  const buf = Buffer.alloc(COMM_SYNC_STRUCT_BYTES);
  buf.writeInt32LE(2, 0); // BattleInputCmd_MoveForward = 2
  buf.writeInt32LE(playerNumId, 4);
  buf.writeInt32LE(frameCnt, 8);
  buf.writeInt32LE(speed, 12);
  buf.writeInt32LE(dstX, 16);
  buf.writeInt32LE(0, 20);
  buf.writeInt32LE(dstZ, 24);
  return buf;
}

async function runE2E(): Promise<void> {
  console.log(
    '=== [WeMOBA LAN Server Phase 2] 5v5 Real-Data & Auto-AI Lockstep Verification ===',
  );

  // Verify static mode specs match V55 game tables & protocol-spec.md
  assert.deepEqual(MODE_SPECS['1v1'], {
    mode: '1v1',
    teamSize: 1,
    maxPlayers: 2,
    defaultMapId: 1,
    defaultMainlandPlayType: 5,
  });
  assert.deepEqual(MODE_SPECS['3v3'], {
    mode: '3v3',
    teamSize: 3,
    maxPlayers: 6,
    defaultMapId: 1,
    defaultMainlandPlayType: 3,
  });
  assert.deepEqual(MODE_SPECS['5v5'], {
    mode: '5v5',
    teamSize: 5,
    maxPlayers: 10,
    defaultMapId: 1901,
    defaultMainlandPlayType: 9,
  });

  const tickMs = process.env.TICK_MS
    ? Number.parseInt(process.env.TICK_MS, 10)
    : 33;
  // Default 2000ms grace period per brief; allow override via AUTO_AI_GRACE_MS
  const autoAiGraceMs = process.env.AUTO_AI_GRACE_MS
    ? Number.parseInt(process.env.AUTO_AI_GRACE_MS, 10)
    : 2000;

  const config = loadConfigFromEnv({
    ...process.env,
    TCP_ADDR: process.env.E2E_TCP_ADDR ?? '127.0.0.1:0',
    HTTP_ADDR: process.env.E2E_HTTP_ADDR ?? '127.0.0.1:0',
    TICK_MS: String(tickMs),
    AUTO_AI_GRACE_MS: String(autoAiGraceMs),
    LOAD_TIMEOUT_MS: '5000',
  });

  const server = new WeMobaLanServer(config);
  let endpoints: BoundEndpoints | null = null;
  let useSandboxDuplex = false;

  try {
    endpoints = await server.start();
    console.log(
      `[1/9] Server listening on real TCP ${endpoints.tcp.host}:${endpoints.tcp.port}, HTTP ${endpoints.http.host}:${endpoints.http.port} (tick=${config.tickMs}ms, autoAiGrace=${config.autoAiGraceMs}ms)`,
    );
  } catch (err) {
    const code = (err as NodeJS.ErrnoException).code;
    if (code === 'EPERM' || code === 'EACCES') {
      useSandboxDuplex = true;
      server.startHeartbeatSweep();
      console.log(
        `[1/9] Sandbox EPERM on AF_INET bind detected; running full raw-byte Duplex stream verification (tick=${config.tickMs}ms, autoAiGrace=${config.autoAiGraceMs}ms)`,
      );
    } else {
      throw err;
    }
  }

  const connectClient = async (c: SimTcpClient): Promise<void> => {
    if (useSandboxDuplex) {
      c.connectSandboxDuplex(server);
    } else {
      await c.connectTcp(endpoints!.tcp.host, endpoints!.tcp.port);
    }
  };

  const fetchHttpJson = async <T>(
    path: string,
  ): Promise<{ status: number; data: T }> => {
    if (useSandboxDuplex) {
      const res = server.queryHttpEndpoint('GET', path);
      return { status: res.status, data: res.body as T };
    }
    return httpGetJson<T>(endpoints!.http.host, endpoints!.http.port, path);
  };

  const clientA = new SimTcpClient('ClientA');
  const clientB = new SimTcpClient('ClientB');

  try {
    await connectClient(clientA);
    await connectClient(clientB);

    // 1. Heartbeat Ping / Pong & half-packet streaming framing check
    const pingTs = Date.now();
    const rawPing = encodeJsonPacket(MsgType.PING, {
      client_ts: pingTs,
      seq: 1,
      last_rtt_ms: 18,
    });
    clientA.sendRawBytes(rawPing.subarray(0, 3));
    clientA.sendRawBytes(rawPing.subarray(3));
    const pongA = await clientA.waitForJson<PongPayload>(MsgType.PONG);
    assert.equal(pongA.client_ts, pingTs);
    assert.equal(pongA.recorded_rtt_ms, 18);
    console.log(
      `[2/9] Ping/Pong & fragmented TCP framing verified (recorded_rtt_ms=${pongA.recorded_rtt_ms}ms)`,
    );

    // 2. ClientA creates 5v5 room (omit map_id to verify default real map_id=1901 & mainland_play_type=9)
    clientA.sendJson(MsgType.CREATE_ROOM_REQ, {
      mode: '5v5',
      nickname: '玉面剑魔_A',
      player_id: 'player_alice',
      stone_ids: [30101, 30201, 30301, 30401, 30501, 30601],
      summoner_skill_id: 1,
      summoner_skill_2: 4,
    });
    const createResp = await clientA.waitForJson<CreateRoomResp>(
      MsgType.CREATE_ROOM_RESP,
    );
    assert.equal(createResp.ok, true);
    assert.match(createResp.room_code, /^\d{6}$/);
    assert.equal(createResp.slot, 0);
    assert.equal(createResp.player_num_id, 1);
    assert.equal(createResp.team, 1);
    assert.equal(createResp.room.map_id, 1901);
    assert.equal(createResp.room.mainland_play_type, 9);
    assert.deepEqual(createResp.room.players[0]!.stone_ids, [
      30101, 30201, 30301, 30401, 30501, 30601,
    ]);
    assert.equal(createResp.room.players[0]!.summoner_skill_2, 4);
    const roomCode = createResp.room_code;

    // 3. ClientB joins room by 6-digit code
    clientB.sendJson(MsgType.JOIN_ROOM_REQ, {
      room_code: roomCode,
      nickname: '堕落天使_B',
      player_id: 'player_bob',
    });
    const joinResp = await clientB.waitForJson<JoinRoomResp>(
      MsgType.JOIN_ROOM_RESP,
    );
    assert.equal(joinResp.ok, true);
    assert.equal(joinResp.slot, 5);
    assert.equal(joinResp.player_num_id, 6);
    assert.equal(joinResp.team, 2);
    assert.deepEqual(joinResp.room.players[1]!.stone_ids, [0, 0, 0, 0, 0, 0]);

    // Test SwitchTeam updates player_num_id = slot + 1 dynamically
    clientB.sendJson(MsgType.SWITCH_TEAM_REQ, { target_team: 1 });
    await clientB.waitForJson<RoomSnapshot>(
      MsgType.ROOM_STATE,
      3000,
      (s) =>
        s.players.some(
          (p) =>
            p.player_id === 'player_bob' &&
            p.team === 1 &&
            p.slot === 1 &&
            p.player_num_id === 2,
        ),
    );

    clientB.sendJson(MsgType.SWITCH_TEAM_REQ, { target_team: 2 });
    await clientB.waitForJson<RoomSnapshot>(
      MsgType.ROOM_STATE,
      3000,
      (s) =>
        s.players.some(
          (p) =>
            p.player_id === 'player_bob' &&
            p.team === 2 &&
            p.slot === 5 &&
            p.player_num_id === 6,
        ),
    );

    // 4. Select real V55 heroes, skins, summoner_skill_2 & stone_ids (also test partial stone_ids normalization!)
    const aliceStones = [31105, 31205, 31305, 31405, 31505, 31605];
    clientA.sendJson(MsgType.SELECT_HERO_REQ, {
      hero_id: 23, // 玉面剑魔
      skin_id: 10231, // DAESUNG 雷音剑魔
      summoner_skill_id: 1,
      summoner_skill_2: 4,
      stone_ids: aliceStones,
      ready: true,
    });
    // Bob picks hero 56 (堕落天使), base skin 0 (must be preserved verbatim!), and 3 stones (normalized to 6)
    clientB.sendJson(MsgType.SELECT_HERO_REQ, {
      hero_id: 56, // 堕落天使
      skin_id: 0, // 原皮 0 原样保留测试
      summoner_skill_id: 2,
      summoner_skill_2: 5,
      stone_ids: [40101, 40202, 40303],
      ready: true,
    });

    const syncedState = await clientA.waitForJson<RoomSnapshot>(
      MsgType.ROOM_STATE,
      3000,
      (s) =>
        s.players.some(
          (p) =>
            p.player_id === 'player_alice' &&
            p.hero_id === 23 &&
            p.skin_id === 10231 &&
            p.stone_ids[0] === 31105 &&
            p.ready,
        ) &&
        s.players.some(
          (p) =>
            p.player_id === 'player_bob' &&
            p.hero_id === 56 &&
            p.skin_id === 0 &&
            p.summoner_skill_2 === 5 &&
            p.stone_ids.length === 6 &&
            p.stone_ids[2] === 40303 &&
            p.stone_ids[3] === 0 &&
            p.ready,
        ),
    );
    assert.equal(syncedState.players.length, 2);
    console.log(
      `[3/9] Room ${roomCode} (5v5, map_id=${syncedState.map_id}, mainland_play_type=${syncedState.mainland_play_type}) synced hero/skin/stone_ids/summoner_skill_2`,
    );

    // 4b. ROOM_CHAT_REQ (0x19) / ROOM_CHAT_BROADCAST (0x1b) end-to-end verification
    // (a) Non-room player rejected with NOT_IN_ROOM without closing TCP
    const outsider = new SimTcpClient('OutsiderChat');
    await connectClient(outsider);
    outsider.sendJson(MsgType.ROOM_CHAT_REQ, { text: 'hello' });
    const notInRoomChatErr = await outsider.waitForJson<ErrorPayload>(
      MsgType.ERROR,
    );
    assert.equal(notInRoomChatErr.code, 'NOT_IN_ROOM');
    assert.equal(outsider.closed, false);
    outsider.destroyAbruptly();

    // (b) Host sends message with control chars + spoofed sender fields -> both clients get authoritative broadcast
    clientA.sendJson(MsgType.ROOM_CHAT_REQ, {
      text: '  开局\n中路\t走起!  ',
      sender_name: 'SPOOFED',
      slot: 9,
      team: 2,
    });
    const [chatA1, chatB1] = await Promise.all([
      clientA.waitForJson<RoomChatBroadcastPayload>(MsgType.ROOM_CHAT_BROADCAST),
      clientB.waitForJson<RoomChatBroadcastPayload>(MsgType.ROOM_CHAT_BROADCAST),
    ]);
    assert.equal(chatA1.room_code, roomCode);
    assert.equal(chatA1.sender_id, 'player_alice');
    assert.equal(chatA1.sender_name, '玉面剑魔_A');
    assert.equal(chatA1.slot, 0);
    assert.equal(chatA1.team, 1);
    assert.equal(chatA1.text, '开局 中路 走起!');
    assert.deepEqual(chatA1, chatB1);

    // (c) Empty / control-only message rejected without closing TCP
    clientA.sendJson(MsgType.ROOM_CHAT_REQ, { text: '  \n\t  ' });
    const emptyChatErr = await clientA.waitForJson<ErrorPayload>(MsgType.ERROR);
    assert.equal(emptyChatErr.code, 'EMPTY_CHAT');
    assert.equal(clientA.closed, false);

    // (d) Over-length message truncated to <= 120 chars and <= 360 UTF-8 bytes
    const longText = '超'.repeat(150);
    clientB.sendJson(MsgType.ROOM_CHAT_REQ, { text: longText });
    const [chatA2, chatB2] = await Promise.all([
      clientA.waitForJson<RoomChatBroadcastPayload>(MsgType.ROOM_CHAT_BROADCAST),
      clientB.waitForJson<RoomChatBroadcastPayload>(MsgType.ROOM_CHAT_BROADCAST),
    ]);
    assert.equal(chatA2.sender_id, 'player_bob');
    assert.equal(chatA2.slot, 5);
    assert.equal(chatA2.team, 2);
    assert.equal(Array.from(chatA2.text).length, 120);
    assert(Buffer.byteLength(chatA2.text, 'utf8') <= 360);
    assert.deepEqual(chatA2, chatB2);

    // (e) Rate limit check: clientA has 1 recent msg; send 4 more (total 5) then 6th hits CHAT_RATE_LIMITED
    for (let i = 1; i <= 4; i++) {
      clientA.sendJson(MsgType.ROOM_CHAT_REQ, { text: `msg_${i}` });
      await Promise.all([
        clientA.waitForJson<RoomChatBroadcastPayload>(
          MsgType.ROOM_CHAT_BROADCAST,
        ),
        clientB.waitForJson<RoomChatBroadcastPayload>(
          MsgType.ROOM_CHAT_BROADCAST,
        ),
      ]);
    }
    clientA.sendJson(MsgType.ROOM_CHAT_REQ, { text: 'msg_over_limit' });
    const chatRateErr = await clientA.waitForJson<ErrorPayload>(MsgType.ERROR);
    assert.equal(chatRateErr.code, 'CHAT_RATE_LIMITED');
    assert.equal(clientA.closed, false);
    console.log(
      '[3b/9] ROOM_CHAT_REQ (0x19) / ROOM_CHAT_BROADCAST (0x1b) verified (auth, sanitize, truncate, rate-limit)',
    );

    // Non-host StartMatch rejection
    clientB.sendJson(MsgType.START_MATCH_REQ, { fill_ai: true });
    const nonHostErr = await clientB.waitForJson<ErrorPayload>(MsgType.ERROR);
    assert.equal(nonHostErr.code, 'NOT_HOST');

    // 5. Host triggers StartMatch -> fills 8 deterministic V55 real AI bots
    clientA.sendJson(MsgType.START_MATCH_REQ, {
      fill_ai: true,
      random_seed: 20261222,
    });

    const [matchInitPktA, matchInitPktB] = await Promise.all([
      clientA.waitForPacket(MsgType.MATCH_INIT),
      clientB.waitForPacket(MsgType.MATCH_INIT),
    ]);
    assert.equal(
      Buffer.compare(matchInitPktA.payload, matchInitPktB.payload),
      0,
      'MatchInit payload bytes must be 100% identical across all clients',
    );
    const matchInit = JSON.parse(
      matchInitPktA.payload.toString('utf8'),
    ) as MatchInitPayload;
    assert.equal(matchInit.mode, '5v5');
    assert.equal(matchInit.map_id, 1901);
    assert.equal(matchInit.mainland_play_type, 9);
    assert.equal(matchInit.random_seed, 20261222);
    assert.equal(matchInit.roster.length, 10);

    // Verify human players preserved verbatim
    const aliceInit = matchInit.roster[0]!;
    assert.equal(aliceInit.slot, 0);
    assert.equal(aliceInit.player_num_id, 1);
    assert.equal(aliceInit.hero_id, 23);
    assert.equal(aliceInit.skin_id, 10231);
    assert.equal(aliceInit.summoner_skill_id, 1);
    assert.equal(aliceInit.summoner_skill_2, 4);
    assert.deepEqual(aliceInit.stone_ids, aliceStones);

    const bobInit = matchInit.roster[5]!;
    assert.equal(bobInit.slot, 5);
    assert.equal(bobInit.player_num_id, 6);
    assert.equal(bobInit.hero_id, 56);
    assert.equal(bobInit.skin_id, 0); // Preserved verbatim!
    assert.equal(bobInit.summoner_skill_id, 2);
    assert.equal(bobInit.summoner_skill_2, 5);
    assert.deepEqual(bobInit.stone_ids, [40101, 40202, 40303, 0, 0, 0]);

    // Verify all 8 AI bots have unique real V55 hero IDs & verified non-default skin IDs
    const allHeroIds = new Set<number>();
    const botSummaries: string[] = [];
    for (let s = 0; s < 10; s++) {
      const entry = matchInit.roster[s]!;
      assert.equal(entry.slot, s);
      assert.equal(entry.player_num_id, s + 1);
      assert.equal(entry.team, s < 5 ? 1 : 2);
      assert.equal(entry.stone_ids.length, 6);
      allHeroIds.add(entry.hero_id);

      if (entry.is_ai) {
        const meta = REAL_BOT_HERO_BY_ID.get(entry.hero_id);
        assert(
          meta,
          `AI slot ${s} picked unverified hero_id=${entry.hero_id}`,
        );
        assert(
          meta.nonDefaultSkins.includes(entry.skin_id),
          `AI slot ${s} hero=${entry.hero_id} picked invalid non-default skin_id=${entry.skin_id}`,
        );
        assert.deepEqual(entry.stone_ids, [0, 0, 0, 0, 0, 0]);
        botSummaries.push(`slot${s}(#${entry.player_num_id}):${meta.name}(${entry.hero_id}/${entry.skin_id})`);
      }
    }
    assert.equal(
      allHeroIds.size,
      10,
      'All 10 heroes in 5v5 match (2 humans + 8 AI bots) must be globally unique',
    );
    console.log(
      `[4/9] MatchInit verified (map_id=1901, mainland_play_type=9, 10 unique real heroes): ${botSummaries.join(', ')}`,
    );

    // 6. Loading Barrier
    clientA.sendJson(MsgType.BATTLE_LOADED, {
      match_id: matchInit.match_id,
      progress: 100,
    });
    await new Promise((r) => setTimeout(r, 40));
    assert.equal(clientA.broadcastFrames.size, 0);

    clientB.sendJson(MsgType.BATTLE_LOADED, {
      match_id: matchInit.match_id,
      progress: 100,
    });
    const [battleStartA, battleStartB] = await Promise.all([
      clientA.waitForJson<BattleStartPayload>(MsgType.BATTLE_START),
      clientB.waitForJson<BattleStartPayload>(MsgType.BATTLE_START),
    ]);
    assert.equal(battleStartA.match_id, matchInit.match_id);
    assert.equal(battleStartB.forced_by_timeout, false);
    console.log(
      '[5/9] BattleLoaded barrier released cleanly -> Lockstep Tick loop running',
    );

    // 7. Continuous 60-Frame Lockstep Input (40-byte Moba.comm_sync_struct commands) & Identical Broadcast Check
    const sentCmdsSlot0: Buffer[] = [];
    const sentCmdsSlot5: Buffer[] = [];

    for (let step = 1; step <= 60; step++) {
      if (step > 1) {
        await clientA.waitForFrameCount(step - 1);
      }

      const cmdB = buildMoveForwardCommSync(
        6,
        step,
        45000,
        -120000 + step * 100,
        85000,
      );
      const cmdA = buildMoveForwardCommSync(
        1,
        step,
        45000,
        120000 - step * 100,
        -85000,
      );

      // Send slot 5 before slot 0 to verify deterministic slot ASC ordering
      clientB.sendBinary(
        MsgType.FRAME_INPUT,
        encodeFrameInputPayload(step, cmdB),
      );
      clientA.sendBinary(
        MsgType.FRAME_INPUT,
        encodeFrameInputPayload(step, cmdA),
      );
      sentCmdsSlot5.push(cmdB);
      sentCmdsSlot0.push(cmdA);

      if (step % 15 === 0) {
        const skillComboA = Buffer.alloc(COMM_SYNC_STRUCT_BYTES);
        skillComboA.writeInt32LE(4, 0); // BattleInputCmd_PlaySkill = 4
        skillComboA.writeInt32LE(1, 4); // player_num_id = 1
        skillComboA.writeInt32LE(step, 8);
        skillComboA.writeInt32LE(2301, 12); // skillID
        skillComboA.writeInt32LE(1, 16); // bManual = 1
        clientA.sendBinary(
          MsgType.FRAME_INPUT,
          encodeFrameInputPayload(step, skillComboA),
        );
        sentCmdsSlot0.push(skillComboA);
      }
    }

    await Promise.all([
      clientA.waitForFrameCount(62),
      clientB.waitForFrameCount(62),
    ]);

    const framesA1to60: Buffer[] = [];
    const framesB1to60: Buffer[] = [];
    const observedSlot0: Buffer[] = [];
    const observedSlot5: Buffer[] = [];

    for (let f = 1; f <= 62; f++) {
      const rawA = clientA.broadcastFrames.get(f);
      const rawB = clientB.broadcastFrames.get(f);
      assert(rawA, `ClientA missing frame ${f}`);
      assert(rawB, `ClientB missing frame ${f}`);
      assert.equal(
        Buffer.compare(rawA, rawB),
        0,
        `Frame ${f} broadcast bytes diverged between ClientA and ClientB!`,
      );

      if (f <= 60) {
        framesA1to60.push(rawA);
        framesB1to60.push(rawB);
      }

      const decoded = decodeFrameBroadcastPayload(rawA);
      assert.equal(decoded.frameNo, f);

      let prevSlot = -1;
      for (const c of decoded.commands) {
        assert(c.slot >= prevSlot);
        prevSlot = c.slot;
        assert.equal(c.rawCmd.length, COMM_SYNC_STRUCT_BYTES);
        if (c.slot === 0) {
          observedSlot0.push(c.rawCmd);
        } else if (c.slot === 5) {
          observedSlot5.push(c.rawCmd);
        }
      }
    }

    const digestA = sha256Hex(framesA1to60);
    const digestB = sha256Hex(framesB1to60);
    assert.equal(digestA, digestB);
    assert.equal(observedSlot0.length, sentCmdsSlot0.length);
    assert.equal(observedSlot5.length, sentCmdsSlot5.length);
    for (let i = 0; i < sentCmdsSlot0.length; i++) {
      assert.equal(Buffer.compare(observedSlot0[i]!, sentCmdsSlot0[i]!), 0);
    }
    for (let i = 0; i < sentCmdsSlot5.length; i++) {
      assert.equal(Buffer.compare(observedSlot5[i]!, sentCmdsSlot5[i]!), 0);
    }
    console.log(
      `[6/9] 60-Frame Lockstep (40B comm_sync_struct) consistency PASSED! SHA-256=${digestA.slice(0, 16)}... (slot0 cmds=${observedSlot0.length}, slot5 cmds=${observedSlot5.length})`,
    );

    // 8. Check /healthz and /rooms HTTP endpoints mid-battle
    const healthRes = await fetchHttpJson<{
      status: string;
      active_rooms: number;
      connected_clients: number;
      memory_rss_mb: number;
    }>('/healthz');
    assert.equal(healthRes.status, 200);
    assert.equal(healthRes.data.status, 'ok');
    assert.equal(healthRes.data.active_rooms, 1);
    assert.equal(healthRes.data.connected_clients, 2);

    const roomsRes = await fetchHttpJson<{
      status: string;
      count: number;
      room_count: number;
      rooms: Array<{
        room_code?: string;
        players?: unknown;
        map_id: number;
        mainland_play_type: number;
        state: string;
        human_count: number;
        ai_count: number;
      }>;
    }>('/rooms');
    assert.equal(roomsRes.status, 200);
    assert.equal(roomsRes.data.room_count, 1);
    assert.equal(roomsRes.data.rooms[0]!.map_id, 1901);
    assert.equal(roomsRes.data.rooms[0]!.mainland_play_type, 9);
    assert.equal(roomsRes.data.rooms[0]!.room_code, undefined);
    assert.equal(roomsRes.data.rooms[0]!.players, undefined);
    console.log(
      `[7/9] HTTP /healthz & /rooms verified (status=200, map_id=1901, play_type=9, rss=${healthRes.data.memory_rss_mb}MB)`,
    );

    // 9. Disconnect > AUTO_AI_GRACE_MS (2s) -> Verify automatic 40B cmd_id=21 (t1=1) takeover frame
    //    -> Reconnect + ReplayFrames -> Verify automatic 40B cmd_id=21 (t1=0) manual restore frame!
    const lastSyncedFrameA = Math.max(...clientA.broadcastFrames.keys());
    clientA.destroyAbruptly();

    const hostTransferredState = await clientB.waitForJson<RoomSnapshot>(
      MsgType.ROOM_STATE,
      3000,
      (s) =>
        s.host_player_id === 'player_bob' &&
        s.players.some((p) => p.player_id === 'player_alice' && !p.connected),
    );
    assert.equal(hostTransferredState.host_player_id, 'player_bob');

    // Wait past AUTO_AI_GRACE_MS + 3 ticks so server injects cmd_id=21 (t1=1) for Alice (slot 0, player_id=1)
    await new Promise((r) =>
      setTimeout(r, config.autoAiGraceMs + config.tickMs * 4),
    );

    const highestFrameBeforeReconnect = Math.max(
      ...clientB.broadcastFrames.keys(),
    );
    assert(highestFrameBeforeReconnect > lastSyncedFrameA);

    let takeoverFramesFound = 0;
    let takeoverFrameNo = 0;
    for (
      let f = lastSyncedFrameA + 1;
      f <= highestFrameBeforeReconnect;
      f++
    ) {
      const rawB = clientB.broadcastFrames.get(f);
      assert(rawB, `ClientB missing frame ${f} during Alice disconnect`);
      const decoded = decodeFrameBroadcastPayload(rawB);
      for (const c of decoded.commands) {
        if (c.slot === 0) {
          assert.equal(
            c.rawCmd.length,
            COMM_SYNC_STRUCT_BYTES,
            'Injected Auto-AI command must be exactly 40 bytes',
          );
          const cs = decodeCommSyncStruct(c.rawCmd);
          assert.equal(cs.cmdId, CMD_EXT_SET_AUTO_AI);
          assert.equal(cs.playerId, 1); // slot 0 + 1
          assert.equal(cs.frameCnt, f);
          assert.equal(cs.t1, 1); // Enable Auto-AI takeover
          assert.equal(cs.t2, 0);
          assert.equal(cs.t3, 0);
          assert.equal(cs.t4, 0);
          assert.equal(cs.t5, 0);
          assert.equal(cs.t6, 0);
          assert.equal(cs.t7, 0);
          takeoverFramesFound += 1;
          takeoverFrameNo = f;
        }
      }
    }
    assert.equal(
      takeoverFramesFound,
      1,
      `Expected exactly 1 Auto-AI takeover (cmd_id=21, t1=1) frame, got ${takeoverFramesFound}`,
    );

    // Alice reconnects via MSG_RECONNECT_REQ
    const clientAReconnected = new SimTcpClient('ClientA_Reconnected');
    await connectClient(clientAReconnected);
    clientAReconnected.sendJson(MsgType.RECONNECT_REQ, {
      room_code: roomCode,
      player_id: 'player_alice',
      last_synced_frame: lastSyncedFrameA,
    });

    const reconnResp = await clientAReconnected.waitForJson<ReconnectResp>(
      MsgType.RECONNECT_RESP,
    );
    assert.equal(reconnResp.ok, true);
    assert.equal(reconnResp.slot, 0);
    assert.equal(reconnResp.player_num_id, 1);
    assert.equal(reconnResp.state, 'IN_BATTLE');
    const replayTargetEnd = reconnResp.current_frame;

    // Request ReplayFrames(lastSyncedFrameA + 1 .. replayTargetEnd)
    const replayFrom = lastSyncedFrameA + 1;
    clientAReconnected.sendBinary(
      MsgType.REPLAY_REQ,
      encodeReplayReqPayload(replayFrom, replayTargetEnd),
    );
    const replayPkt = await clientAReconnected.waitForPacket(
      MsgType.REPLAY_RESP,
    );
    const replayDecoded = decodeReplayRespPayload(replayPkt.payload);
    assert.equal(replayDecoded.fromFrame, replayFrom);
    assert.equal(replayDecoded.hasMore, false);
    assert.equal(
      replayDecoded.frameCount,
      replayTargetEnd - lastSyncedFrameA,
    );

    let replayContainedTakeover = false;
    for (let idx = 0; idx < replayDecoded.frames.length; idx++) {
      const expectedFrameNo = replayFrom + idx;
      const replayed = replayDecoded.frames[idx]!;
      assert.equal(replayed.frameNo, expectedFrameNo);
      const liveB = clientB.broadcastFrames.get(expectedFrameNo);
      assert(liveB);
      assert.equal(Buffer.compare(replayed.rawBroadcastPayload, liveB), 0);
      if (expectedFrameNo === takeoverFrameNo) {
        replayContainedTakeover = true;
      }
    }
    assert.equal(
      replayContainedTakeover,
      true,
      'Replayed frame history must contain the exact 40B cmd_id=21 (t1=1) takeover frame',
    );

    // Wait 3 ticks after reconnect and verify 40B cmd_id=21 (t1=0) manual-control restore frame is broadcast identically to BOTH clients!
    const postReconnectWaitFrame = replayTargetEnd + 3;
    await Promise.all([
      clientAReconnected.waitForFrameCount(postReconnectWaitFrame),
      clientB.waitForFrameCount(postReconnectWaitFrame),
    ]);

    let restoreFramesFound = 0;
    let restoreFrameNo = 0;
    for (
      let f = replayTargetEnd + 1;
      f <= postReconnectWaitFrame;
      f++
    ) {
      const rawReconnA = clientAReconnected.broadcastFrames.get(f);
      const rawLiveB = clientB.broadcastFrames.get(f);
      assert(rawReconnA && rawLiveB);
      assert.equal(
        Buffer.compare(rawReconnA, rawLiveB),
        0,
        `Post-reconnect frame ${f} must match byte-for-byte across reconnected Alice and Bob`,
      );
      const decoded = decodeFrameBroadcastPayload(rawLiveB);
      for (const c of decoded.commands) {
        if (c.slot === 0) {
          assert.equal(c.rawCmd.length, COMM_SYNC_STRUCT_BYTES);
          const cs = decodeCommSyncStruct(c.rawCmd);
          assert.equal(cs.cmdId, CMD_EXT_SET_AUTO_AI);
          assert.equal(cs.playerId, 1);
          assert.equal(cs.frameCnt, f);
          assert.equal(cs.t1, 0); // Restore manual control!
          assert.equal(cs.t2, 0);
          assert.equal(cs.t7, 0);
          restoreFramesFound += 1;
          restoreFrameNo = f;
        }
      }
    }
    assert.equal(
      restoreFramesFound,
      1,
      `Expected exactly 1 manual-control restore (cmd_id=21, t1=0) frame after reconnect, got ${restoreFramesFound}`,
    );
    console.log(
      `[8/9] Auto-AI 40B comm_sync_struct verified: takeover(cmd_id=21, player_id=1, t1=1)@frame=${takeoverFrameNo}, ReplayFrames(${replayFrom}..${replayTargetEnd}) identical, restore(cmd_id=21, player_id=1, t1=0)@frame=${restoreFrameNo}!`,
    );

    // Malicious >1MB packet guard + Match settlement + Empty room auto-recycle
    const rogue = new SimTcpClient('RogueClient');
    await connectClient(rogue);
    const badHeader = Buffer.alloc(8);
    badHeader.writeUInt32BE(2 * 1024 * 1024, 0);
    badHeader.writeUInt8(MsgType.PING, 4);
    rogue.sendRawBytes(badHeader);
    await new Promise((r) => setTimeout(r, 60));
    assert.equal(rogue.closed, true);

    clientB.sendJson(MsgType.END_MATCH_REQ, {
      match_id: matchInit.match_id,
      winning_team: 1,
      reason: 'VICTORY_CRYSTAL_DOWN',
    });
    const [endedA, endedB] = await Promise.all([
      clientAReconnected.waitForJson<MatchEndedPayload>(MsgType.MATCH_ENDED),
      clientB.waitForJson<MatchEndedPayload>(MsgType.MATCH_ENDED),
    ]);
    assert.equal(endedA.room.state, 'LOBBY');
    assert.equal(endedB.room.players.length, 2);

    clientAReconnected.sendJson(MsgType.LEAVE_ROOM_REQ, {});
    clientB.sendJson(MsgType.LEAVE_ROOM_REQ, {});
    await Promise.all([
      clientAReconnected.waitForPacket(MsgType.LEAVE_ROOM_RESP),
      clientB.waitForPacket(MsgType.LEAVE_ROOM_RESP),
    ]);

    const finalRoomsRes = await fetchHttpJson<{ count: number }>('/rooms');
    assert.equal(finalRoomsRes.data.count, 0);

    clientAReconnected.destroyAbruptly();
    clientB.destroyAbruptly();
    console.log(
      '[9/9] Malicious >1MB packet rejection, Match settlement reset & empty room auto-recycle PASSED!',
    );
    console.log('=== ALL PHASE 2 E2E VERIFICATION CHECKS SUCCEEDED ===');
  } finally {
    clientA.destroyAbruptly();
    clientB.destroyAbruptly();
    await server.stop();
  }
}

runE2E().catch((err: unknown) => {
  console.error('E2E VERIFICATION FAILED:', err);
  process.exit(1);
});
