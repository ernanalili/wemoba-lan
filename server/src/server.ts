import { BalanceStore, canonical } from './balance_store.ts';
import { Buffer } from 'node:buffer';
import crypto from 'node:crypto';
import http from 'node:http';
import { constants, readFile } from 'node:fs/promises';
import path from 'node:path';
import net from 'node:net';
import process from 'node:process';
import { createAdminPanel } from './admin_panel.ts';
import { adminActions } from './account_store.ts';
import { parseListenAddr, type ListenEndpoint, type ServerConfig } from './config.ts';
import { formatOpcode, logger } from './logger.ts';
import { VoiceRelay } from './voice_relay.ts';
import {
  encodeJsonPacket,
  FrameDecoder,
  MAX_C2S_PACKET_LENGTH,
  MsgType,
  ProtocolError,
  parseJsonPayload,
} from './protocol.ts';
import {
  ClientSession,
  normalizeClientIp,
  RoomManager,
  type TransportStream,
} from './room_manager.ts';

const UNAUTH_CONN_TIMEOUT_MS = 20000;
const UNAUTH_ACTIVE_EXTEND_MS = 45000;
const UNAUTH_MAX_LIFETIME_MS = 120000;

function isValidJsonObjectPayload(payload: Buffer): boolean {
  if (payload.length === 0) {
    return true;
  }
  try {
    const parsed: unknown = JSON.parse(payload.toString('utf8'));
    return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed);
  } catch {
    return false;
  }
}

export interface BoundEndpoints {
  tcp: ListenEndpoint;
  http: ListenEndpoint;
  voiceUdp?: ListenEndpoint;
  authHttp?: ListenEndpoint;
  adminHttp?: ListenEndpoint;
}

export interface HttpQueryResult {
  status: number;
  body: unknown;
}

export class WeMobaLanServer {
  readonly config: ServerConfig;
  readonly roomManager: RoomManager;
  readonly voiceRelay: VoiceRelay;

  private readonly tcpServer: net.Server;
  private adminHttpServer?: http.Server;
  private readonly authHttpServer = http.createServer((req, res) => this.handleAccountHttp(req, res, true));
  private readonly httpServer: http.Server;
  private readonly startedAtMs = Date.now();
  private readonly ipConnCounts = new Map<string, number>();
  private heartbeatTimer: NodeJS.Timeout | null = null;
  private boundTcp: ListenEndpoint | null = null;
  private boundHttp: ListenEndpoint | null = null;
  private stopping = false;

  private readonly balance: BalanceStore;

  constructor(config: ServerConfig) {
    this.balance = new BalanceStore(config.accountDataDir);
    this.config = config;
    this.roomManager = new RoomManager(config);
    this.voiceRelay = this.roomManager.voiceRelay;

    this.tcpServer = net.createServer((socket) => {
      socket.setNoDelay(true);
      socket.setKeepAlive(true, 15000);
      this.attachTransportStream(socket);
    });
    this.tcpServer.on('error', (err: Error) => {
      if (this.boundTcp !== null && !this.stopping) {
        const errno = err as NodeJS.ErrnoException;
        logger.error('SERVER', 'tcp_server_runtime_error', {
          code: errno.code ?? 'TCP_SERVER_ERROR',
          reason: errno.message,
        });
      }
    });

    this.httpServer = http.createServer((req, res) => {
      if (req.url?.startsWith('/admin/') || req.url?.startsWith('/hotfix/')) this.handleAccountHttp(req, res, false);
      else this.handleHttpRequest(req, res);
    });
    this.attachHttpErrorHandlers(this.httpServer, 'http_server_runtime_error');
    this.attachHttpErrorHandlers(this.authHttpServer, 'auth_http_server_runtime_error');
  }

  private attachHttpErrorHandlers(server: http.Server, event: string): void {
    server.on('error', (err: Error) => {
      if (this.boundHttp !== null && !this.stopping) {
        const errno = err as NodeJS.ErrnoException;
        logger.error('SERVER', event, {
          code: errno.code ?? 'HTTP_SERVER_ERROR',
          reason: errno.message,
        });
      }
    });
    server.on('clientError', (_err: Error, socket) => {
      try {
        if (socket.writable && !socket.destroyed) {
          socket.end('HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n');
        } else if (!socket.destroyed) {
          socket.destroy();
        }
      } catch {
        // Ignore malformed HTTP client socket teardown errors
      }
    });
  }

  async start(): Promise<BoundEndpoints> {
    const adminEndpoint = this.config.adminHttpAddr
      ? parseListenAddr(this.config.adminHttpAddr, '127.0.0.1', 19103, 'ADMIN_HTTP_ADDR') : undefined;
    if (adminEndpoint) this.adminHttpServer = createAdminPanel(this.config, this.roomManager, this.balance,
      (req, res, path, reply) => this.serveHotfix(req, res, normalizeClientIp(req.socket.remoteAddress),
        path === '/hotfix/runtime.dll', reply));
    let voiceUdp: ListenEndpoint | undefined;
    let tcp: ListenEndpoint;
    let httpEp: ListenEndpoint;
    let authHttp: ListenEndpoint | undefined;
    let adminHttp: ListenEndpoint | undefined;
    try {
      voiceUdp = await this.voiceRelay.start();
      tcp = await this.listenTcp(this.config.tcpAddr);
      httpEp = await this.listenHttp(this.config.httpAddr, this.httpServer);
      if (this.config.authHttpAddr) {
        const ep = parseListenAddr(this.config.authHttpAddr, '0.0.0.0', 19102, 'AUTH_HTTP_ADDR');
        authHttp = await this.listenHttp(ep, this.authHttpServer);
      }
      if (adminEndpoint && this.adminHttpServer) {
        adminHttp = await this.listenHttp(adminEndpoint, this.adminHttpServer);
      }
    } catch (err) {
      await this.stop();
      throw err;
    }
    this.boundTcp = tcp;
    this.boundHttp = httpEp;

    this.startHeartbeatSweep();
    return { tcp, http: httpEp, authHttp, adminHttp, voiceUdp };
  }

  startHeartbeatSweep(): void {
    if (this.heartbeatTimer !== null) {
      return;
    }
    this.heartbeatTimer = setInterval(() => {
      this.roomManager.sweepDeadSessions();
      this.voiceRelay.sweepStale();
    }, this.config.heartbeatSweepMs);
    this.heartbeatTimer.unref();
  }

  async stop(): Promise<void> {
    if (this.stopping) {
      return;
    }
    this.stopping = true;

    if (this.heartbeatTimer !== null) {
      clearInterval(this.heartbeatTimer);
      this.heartbeatTimer = null;
    }

    this.roomManager.shutdownAll();

    await Promise.all([
      this.voiceRelay.stop(),
      new Promise<void>((resolve) => {
        if (this.adminHttpServer?.listening) this.adminHttpServer.close(() => resolve());
        else resolve();
      }),
      new Promise<void>((resolve) => {
        if (this.authHttpServer.listening) this.authHttpServer.close(() => resolve());
        else resolve();
      }),
      new Promise<void>((resolve) => {
        if (this.tcpServer.listening) {
          this.tcpServer.close(() => resolve());
        } else {
          resolve();
        }
      }),
      new Promise<void>((resolve) => {
        if (this.httpServer.listening) {
          this.httpServer.close(() => resolve());
          if (typeof this.httpServer.closeIdleConnections === 'function') {
            this.httpServer.closeIdleConnections();
          }
        } else {
          resolve();
        }
      }),
    ]);
    this.ipConnCounts.clear();
    await this.roomManager.replayStore.flushInFlight();
  }

  getIpConnectionCount(rawIp: string): number {
    return this.ipConnCounts.get(normalizeClientIp(rawIp)) ?? 0;
  }

  getTrackedIpConnBucketCount(): number {
    return this.ipConnCounts.size;
  }

  attachTransportStream(
    stream: TransportStream,
    clientIpOverride?: string,
  ): void {
    let lastSocketErrCode: string | undefined;
    let lastSocketErrMsg: string | undefined;

    // Attach an immediate error listener before any early return so ECONNRESET/EPIPE
    // on a rejected or shutting-down socket can never emit an uncaught 'error' event.
    stream.on('error', (err: Error) => {
      const errno = err as NodeJS.ErrnoException;
      lastSocketErrCode = errno.code ?? 'SOCKET_ERROR';
      lastSocketErrMsg = errno.message;
    });

    if (this.stopping || stream.destroyed) {
      try {
        if (!stream.destroyed) {
          stream.destroy();
        }
      } catch {
        // Ignore destroy errors
      }
      return;
    }

    const maybeNet = stream as Partial<net.Socket>;
    const clientIp = normalizeClientIp(
      clientIpOverride ?? maybeNet.remoteAddress,
    );
    const remoteAddr = `${clientIp}:${maybeNet.remotePort ?? 0}`;
    const currentConns = this.ipConnCounts.get(clientIp) ?? 0;
    if (currentConns >= this.config.maxConnsPerIp) {
      this.roomManager.opsMetrics.recordGateRejection(clientIp, null, 'RATE_LIMITED');
      logger.warn('CONN', 'tcp_rejected_ip_limit', {
        remoteAddr,
        ip: clientIp,
        ipConns: currentConns,
        maxConnsPerIp: this.config.maxConnsPerIp,
        totalConns: this.roomManager.getConnectedSessionCount(),
      });
      const destroyRejected = (): void => {
        try {
          if (!stream.destroyed) {
            stream.destroy();
          }
        } catch {
          // Ignore destroy errors
        }
      };
      stream.once('finish', destroyRejected);
      try {
        if (!stream.destroyed && stream.writable) {
          const errPkt = encodeJsonPacket(
            MsgType.ERROR,
            {
              code: 'RATE_LIMITED',
              message: '同一 IP 连接数已达上限，请稍后再试',
            },
            this.config.maxPacketBytes,
          );
          stream.end(errPkt);
        } else {
          destroyRejected();
        }
      } catch {
        destroyRejected();
      }
      const fallbackDestroy = setTimeout(destroyRejected, 80);
      fallbackDestroy.unref();
      return;
    }

    this.ipConnCounts.set(clientIp, currentConns + 1);

    const sessionId = `s_${crypto.randomBytes(6).toString('hex')}`;
    const session = new ClientSession(
      sessionId,
      stream,
      this.config.maxPacketBytes,
      clientIp,
    );
    const decoder = new FrameDecoder(
      Math.min(this.config.maxPacketBytes, MAX_C2S_PACKET_LENGTH),
    );

    let cleanedUp = false;
    let hasBoundRoomOnce = false;
    let unauthTimer: NodeJS.Timeout | null = null;
    const cleanup = (
      triggerReason: string,
      errCode?: string,
      errMsg?: string,
    ): void => {
      if (cleanedUp) {
        return;
      }
      cleanedUp = true;

      if (unauthTimer !== null) {
        clearTimeout(unauthTimer);
        unauthTimer = null;
      }

      const boundRoom = session.roomCode;
      const boundPlayer = session.playerId;
      const rttMs = session.rttMs;
      const effectiveReason =
        session.closeReason ??
        (this.stopping ? 'server_shutdown' : triggerReason);
      const effectiveErrCode = errCode ?? lastSocketErrCode;
      const effectiveErrMsg = errMsg ?? lastSocketErrMsg;

      const prev = this.ipConnCounts.get(clientIp) ?? 0;
      const remainingIpConns = Math.max(0, prev - 1);
      if (prev <= 1) {
        this.ipConnCounts.delete(clientIp);
      } else {
        this.ipConnCounts.set(clientIp, remainingIpConns);
      }

      decoder.reset();
      session.close(effectiveReason);
      this.roomManager.handleDisconnect(session, effectiveReason, effectiveErrCode);

      const isAbnormal =
        effectiveReason === 'socket_error' ||
        effectiveReason === 'protocol_error' ||
        effectiveReason === 'heartbeat_timeout' ||
        effectiveReason === 'unauthenticated_timeout' ||
        effectiveReason === 'backpressure_overflow';
      const logFn = isAbnormal ? logger.warn : logger.info;
      logFn('CONN', 'tcp_disconnected', {
        sessionId: session.sessionId,
        remoteAddr: session.remoteAddr,
        ip: clientIp,
        reason: effectiveReason,
        errCode: effectiveErrCode,
        errMsg: effectiveErrMsg,
        roomCode: boundRoom,
        playerId: boundPlayer,
        rttMs,
        aliveSec: Number(((Date.now() - session.connectedAtMs) / 1000).toFixed(1)),
        ipConns: remainingIpConns,
        totalConns: this.roomManager.getConnectedSessionCount(),
      });
    };

    stream.on('error', (err: Error) => {
      const errno = err as NodeJS.ErrnoException;
      cleanup('socket_error', errno.code ?? 'SOCKET_ERROR', errno.message);
    });

    stream.on('end', () => {
      cleanup('client_eof');
    });

    stream.on('close', (hadError?: boolean) => {
      cleanup(hadError ? 'socket_error' : 'socket_close');
    });

    this.roomManager.registerSession(session);
    logger.info('CONN', 'tcp_connected', {
      sessionId: session.sessionId,
      remoteAddr: session.remoteAddr,
      ip: clientIp,
      ipConns: currentConns + 1,
      totalConns: this.roomManager.getConnectedSessionCount(),
    });

    const armUnauthTimer = (timeoutMs: number): void => {
      if (unauthTimer !== null) {
        clearTimeout(unauthTimer);
        unauthTimer = null;
      }
      if (cleanedUp || session.closed || hasBoundRoomOnce) {
        return;
      }
      unauthTimer = setTimeout(() => {
        unauthTimer = null;
        if (
          !cleanedUp &&
          !session.closed &&
          !hasBoundRoomOnce &&
          session.playerId === null &&
          session.roomCode === null
        ) {
          logger.warn('CONN', 'tcp_evicted_unauthenticated', {
            sessionId: session.sessionId,
            remoteAddr: session.remoteAddr,
            ip: clientIp,
            timeoutMs,
          });
          session.close('unauthenticated_timeout');
          cleanup('unauthenticated_timeout');
        }
      }, timeoutMs);
      unauthTimer.unref();
    };

    armUnauthTimer(UNAUTH_CONN_TIMEOUT_MS);

    stream.on('data', (chunk: Buffer) => {
      try {
        const packets = decoder.push(chunk);
        for (const pkt of packets) {
          if (cleanedUp || session.closed) {
            break;
          }
          this.roomManager.handlePacket(session, pkt.msgType, pkt.payload);
          if (
            !hasBoundRoomOnce &&
            (session.socialAccount !== null || session.playerId !== null || session.roomCode !== null)
          ) {
            hasBoundRoomOnce = true;
            if (unauthTimer !== null) {
              clearTimeout(unauthTimer);
              unauthTimer = null;
            }
          } else if (
            !hasBoundRoomOnce &&
            !cleanedUp &&
            !session.closed &&
            (pkt.msgType === MsgType.PING ||
              pkt.msgType === MsgType.AUTH_ACTIVATE_REQ ||
              pkt.msgType === MsgType.AUTH_LOGIN_REQ ||
              pkt.msgType === MsgType.AUTH_VERIFY_REQ ||
              pkt.msgType === MsgType.CREATE_ROOM_REQ ||
              pkt.msgType === MsgType.JOIN_ROOM_REQ) &&
            isValidJsonObjectPayload(pkt.payload)
          ) {
            const elapsedMs = Date.now() - session.connectedAtMs;
            const remainingLifetimeMs = UNAUTH_MAX_LIFETIME_MS - elapsedMs;
            if (remainingLifetimeMs <= 0) {
              session.close('unauthenticated_timeout');
              break;
            }
            armUnauthTimer(Math.min(UNAUTH_ACTIVE_EXTEND_MS, remainingLifetimeMs));
          }
        }
      } catch (err) {
        const protoCode =
          err instanceof ProtocolError ? err.code : 'FRAME_DECODE_ERROR';
        const reason = (err as Error).message || 'Frame decode failed';
        const declaredLen =
          chunk.length >= 4 ? chunk.readUInt32BE(0) : undefined;
        const peekOpcode =
          chunk.length >= 5 ? formatOpcode(chunk.readUInt8(4)) : undefined;

        logger.warn('PROTO', 'frame_decode_error', {
          sessionId: session.sessionId,
          remoteAddr: session.remoteAddr,
          chunkBytes: chunk.length,
          declaredLen,
          peekOpcode,
          code: protoCode,
          reason,
          roomCode: session.roomCode,
          playerId: session.playerId,
        });

        if (err instanceof ProtocolError) {
          session.sendError(err.code, err.message);
        }
        cleanup('protocol_error', protoCode, reason);
      }
    });
  }

  queryHttpEndpoint(method: string, rawUrl: string): HttpQueryResult {
    const pathname = rawUrl.split('?')[0] ?? '/';
    if (method !== 'GET' && method !== 'HEAD') {
      return {
        status: 405,
        body: { error: 'Method Not Allowed (read-only endpoint)' },
      };
    }

    if (pathname === '/healthz') {
      const mem = process.memoryUsage();
      return {
        status: 200,
        body: {
          status: 'ok',
          service: 'wemoba-lan-server',
          uptime_sec: Number(((Date.now() - this.startedAtMs) / 1000).toFixed(2)),
          tcp_addr: this.formatEndpoint(this.boundTcp ?? this.config.tcpAddr),
          http_addr: this.formatEndpoint(this.boundHttp ?? this.config.httpAddr),
          voice_udp_port: this.voiceRelay.port,
          voice_relay: this.voiceRelay.getHealth(),
          tick_ms: this.config.tickMs,
          active_rooms:
            this.roomManager.getRoomCount() +
            this.roomManager.replayRunner.getVirtualRoomCount(),
          virtual_rooms: this.roomManager.replayRunner.getVirtualRoomCount(),
          max_rooms: this.config.maxRooms,
          min_client_build: this.config.minClientBuild,
          required_hotfix_version: this.roomManager.requiredHotfixVersion(),
          create_secret_enabled: this.roomManager.isCreateRoomSecretEnabled(),
          connected_clients: this.roomManager.getConnectedSessionCount(),
          ...this.roomManager.getOpsHealth(),
          memory_rss_mb: Number((mem.rss / (1024 * 1024)).toFixed(2)),
          memory_heap_used_mb: Number((mem.heapUsed / (1024 * 1024)).toFixed(2)),
          timestamp: Date.now(),
        },
      };
    }

    if (pathname === '/rooms') {
      const rooms = this.roomManager.getRoomsSummary();
      return {
        status: 200,
        body: {
          status: 'ok',
          count: rooms.length,
          room_count: rooms.length,
          rooms,
          timestamp: Date.now(),
        },
      };
    }

    const endpoints = ['GET /healthz', 'GET /rooms'];
    if (this.config.opsDiagnosticsEnabled !== false) {
      endpoints.push('GET /diagnostics');
      if (pathname === '/diagnostics') {
        const now = Date.now();
        return {
          status: 200,
          body: {
            uptime_sec: Number(((now - this.startedAtMs) / 1000).toFixed(2)),
            ...this.roomManager.getDiagnostics(),
            timestamp: now,
          },
        };
      }
    }
    return {
      status: 404,
      body: {
        error: 'Not Found',
        endpoints,
      },
    };
  }

  private async serveHotfix(
    req: http.IncomingMessage, res: http.ServerResponse, ip: string, runtime: boolean,
    reply: (status: number, body: unknown) => void,
  ): Promise<void> {
    const accounts = this.roomManager.accounts;
    const token = /^Bearer +([^ ]+)$/i.exec(req.headers.authorization ?? '')?.[1];
    const auth = accounts.verifyToken(token, 'bearer');
    if (!auth.ok) return reply(401, auth);

    const balance = this.balance.resolveForAccount(auth.account);
    const url = new URL(req.url!, 'http://localhost');
    if (url.pathname === '/hotfix/balance') {
      res.setHeader('Cache-Control','no-store');
      if (url.searchParams.get('rev') === String(balance.rev)) {
        res.writeHead(304);
        res.end();
        return;
      }
      // Keep patch last so Mono can verify the canonical UTF-8 bytes directly.
      const { patch, ...info } = balance;
      res.writeHead(200, { 'Content-Type':'application/json; charset=utf-8' });
      res.end(JSON.stringify({ ok:true, ...info }).slice(0,-1) + ',"patch":' + canonical(patch) + '}');
      return;
    }
    const dir = this.config.hotfixRuntimeDir;
    const metaPath = this.config.hotfixMetaPath || path.join(dir, 'hotfix-meta.json');
    const meta = JSON.parse(await readFile(metaPath, 'utf8'));
    if (!runtime) return reply(200, { ...meta, balance_rev:balance.rev, balance_sha256:balance.sha256 });
    const name = meta?.dll_filename;
    if (typeof name !== 'string' || !/^[A-Za-z0-9_.-]+\.dll$/i.test(name)) {
      return reply(500, { error: 'Invalid hotfix DLL filename' });
    }
    const bytes = await readFile(path.join(dir, name), { flag: constants.O_RDONLY | constants.O_NOFOLLOW });
    // An admin may revoke the token while the file is being read.
    const current = accounts.verifyToken(token, 'bearer');
    if (!current.ok) return reply(401, current);
    const marked = accounts.watermark(bytes, current.account);
    res.writeHead(200, {
      'Content-Type': 'application/octet-stream', 'Content-Length': marked.length, 'Cache-Control': 'no-store',
    });
    res.end(marked);
    logger.info('SERVER', 'hotfix_download', { account: current.account, ip, bytes: marked.length });
  }

  private handleAccountHttp(req: http.IncomingMessage, res: http.ServerResponse, publicAuth: boolean): void {
    const ip = normalizeClientIp(req.socket.remoteAddress);
    const pathname = req.url?.split('?')[0] ?? '';
    res.setHeader('X-Content-Type-Options', 'nosniff');
    const reply = (status: number, body: unknown): void => {
      res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
      res.end(JSON.stringify(body));
    };
    if (!publicAuth) {
      if ((ip !== '127.0.0.1' && ip !== '::1') || req.headers.origin || req.headers['sec-fetch-site']) {
        return reply(403, { error: 'Local administration only' });
      }
      if (req.method === 'GET' && pathname === '/admin/accounts') {
        return reply(200, this.roomManager.manageAccount('list', {}));
      }
    }
    if (req.method === 'GET' && (pathname === '/hotfix/balance' || pathname === '/hotfix/meta' || pathname === '/hotfix/runtime.dll')) {
      void this.serveHotfix(req, res, ip, pathname === '/hotfix/runtime.dll', reply).catch((err: NodeJS.ErrnoException) => {
        logger.error('SERVER', 'hotfix_read_error', { code: err.code, reason: err.message });
        if (!res.headersSent) reply(err.code === 'ENOENT' ? 404 : 500, { error: 'Hotfix unavailable' });
      });
      return;
    }
    const prefix = publicAuth ? '/auth/' : '/admin/accounts/';
    const action = pathname.slice(prefix.length);
    const playerAction = action === 'activate' || action === 'login' || action === 'verify';
    if (!pathname.startsWith(prefix) || req.method !== 'POST' ||
        (publicAuth ? !playerAction : !adminActions.includes(action) || action === 'list')) {
      return reply(404, { error: 'Not Found' });
    }
    let size = 0;
    const chunks: Buffer[] = [];
    req.on('error', (err: Error) => logger.warn('SERVER', 'account_http_read_error', { reason: err.message }));
    req.on('data', (chunk: Buffer) => {
      size += chunk.length;
      if (size <= MAX_C2S_PACKET_LENGTH) chunks.push(chunk);
      else if (!res.headersSent) reply(413, { error: 'Payload too large' });
    });
    req.on('end', () => {
      if (res.headersSent) return;
      try {
        const input = parseJsonPayload<Record<string, unknown>>(Buffer.concat(chunks));
        const result = publicAuth && playerAction
          ? this.roomManager.authenticate(ip, action, input)
          : this.roomManager.manageAccount(action, input);
        reply(result.ok ? 200 : result.code === 'RATE_LIMITED' ? 429 : 400, result);
      } catch (err) {
        if (err instanceof ProtocolError) return reply(400, { ok: false, code: err.code, message: err.message });
        logger.error('SERVER', 'account_http_error', { reason: (err as Error).message });
        reply(500, { ok: false, code: 'INTERNAL_ERROR' });
      }
    });
  }

  private handleHttpRequest(
    req: http.IncomingMessage,
    res: http.ServerResponse,
  ): void {
    const method = req.method ?? 'GET';
    const rawUrl = req.url ?? '/';
    res.setHeader('Content-Type', 'application/json; charset=utf-8');
    res.setHeader('Cache-Control', 'no-store');

    if (rawUrl.length > 2048) {
      res.statusCode = 414;
      res.end(
        method === 'HEAD'
          ? undefined
          : JSON.stringify({ error: 'URI Too Long' }),
      );
      return;
    }

    try {
      const result = this.queryHttpEndpoint(method, rawUrl);
      res.statusCode = result.status;
      res.end(method === 'HEAD' ? undefined : JSON.stringify(result.body));
    } catch (err) {
      logger.error('SERVER', 'http_handler_error', {
        method,
        reason: (err as Error).message || 'Unexpected HTTP error',
      });
      res.statusCode = 500;
      res.end(
        method === 'HEAD'
          ? undefined
          : JSON.stringify({ error: 'Internal Server Error' }),
      );
    }
  }

  private formatEndpoint(ep: ListenEndpoint): string {
    return `${ep.host}:${ep.port}`;
  }

  private listenTcp(ep: ListenEndpoint): Promise<ListenEndpoint> {
    return new Promise((resolve, reject) => {
      const onError = (err: Error): void => {
        this.tcpServer.off('error', onError);
        reject(err);
      };
      this.tcpServer.once('error', onError);
      this.tcpServer.listen(ep.port, ep.host, () => {
        this.tcpServer.off('error', onError);
        const addr = this.tcpServer.address();
        if (addr && typeof addr === 'object') {
          resolve({ host: addr.address, port: addr.port });
        } else {
          resolve(ep);
        }
      });
    });
  }

  private listenHttp(ep: ListenEndpoint, server: http.Server): Promise<ListenEndpoint> {
    return new Promise((resolve, reject) => {
      const onError = (err: Error): void => {
        server.off('error', onError);
        reject(err);
      };
      server.once('error', onError);
      server.listen(ep.port, ep.host, () => {
        server.off('error', onError);
        const addr = server.address();
        if (addr && typeof addr === 'object') {
          resolve({ host: addr.address, port: addr.port });
        } else {
          resolve(ep);
        }
      });
    });
  }
}
