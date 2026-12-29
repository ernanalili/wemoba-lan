import { BalanceError, BalanceStore, validateBalancePatch } from './balance_store.ts';
import { createHash, timingSafeEqual } from 'node:crypto';
import { readFileSync } from 'node:fs';
import http from 'node:http';
import { adminActions } from './account_store.ts';
import { adminPanelHtml } from './admin_panel_html.ts';
import type { ServerConfig } from './config.ts';
import { logger } from './logger.ts';
import { normalizeClientIp, type RoomManager } from './room_manager.ts';

const TTL = 43200;
const WINDOW = 15 * 60 * 1000;
const DLL_LIMIT = 4 * 1024 * 1024;
const COOKIE = 'wemoba_admin';
const headers = {
  'X-Frame-Options': 'DENY',
  'X-Content-Type-Options': 'nosniff',
  'Referrer-Policy': 'no-referrer',
  'Cache-Control': 'no-store',
  'Content-Security-Policy': "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; form-action 'self'; frame-ancestors 'none'",
};

function digest(value: string): Buffer {
  return createHash('sha256').update(value).digest();
}

function passwordHash(config: ServerConfig): Buffer {
  const password = config.adminPanelPassword || (config.adminPanelPasswordFile
    ? readFileSync(config.adminPanelPasswordFile, 'utf8').replace(/[\r\n]+$/, '') : '');
  if ([...password].length < 10 || !password.trim()) {
    throw new Error('ADMIN_HTTP_ADDR requires ADMIN_PANEL_PASSWORD or ADMIN_PANEL_PASSWORD_FILE with at least 10 characters');
  }
  return digest(password);
}

function sameSite(req: http.IncomingMessage): boolean {
  const { host, origin, 'sec-fetch-site': site } = req.headers;
  return (origin === undefined || (!!host && (origin === 'http://' + host || origin === 'https://' + host))) &&
    (site === undefined || site === 'same-origin' || site === 'none');
}

function authenticated(req: http.IncomingMessage, rooms: RoomManager): boolean {
  const cookie = req.headers.cookie?.split(';').map(c => c.trim()).find(c => c.startsWith(COOKIE + '='));
  const match = /^wemoba_admin=([\w-]{1,256})\.([\w-]{43})$/.exec(cookie ?? '');
  if (!match || !rooms.accounts.verifyAdminCookie(match[1], match[2])) return false;
  const { iat, exp } = JSON.parse(Buffer.from(match[1], 'base64url').toString('utf8'));
  const now = Math.floor(Date.now() / 1000);
  return Number.isSafeInteger(iat) && iat <= now && exp === iat + TTL && exp > now;
}

function setCookie(req: http.IncomingMessage, res: http.ServerResponse, value: string): void {
  const secure = req.headers['x-forwarded-proto'] === 'https' ? '; Secure' : '';
  res.setHeader('Set-Cookie', COOKIE + '=' + value +
    '; HttpOnly; SameSite=Strict; Path=/; Max-Age=' + (value ? TTL : 0) + secure);
}

function reply(res: http.ServerResponse, status: number, body: unknown): void {
  res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8' });
  res.end(JSON.stringify(body));
}

function reject(res: http.ServerResponse, status: number, code: string, message: string): void {
  reply(res, status, { ok: false, code, message });
}

async function readBody(req: http.IncomingMessage, res: http.ServerResponse, limit: number) {
  function tooLarge() {
    res.setHeader('Connection', 'close');
    reject(res, 413, 'PAYLOAD_TOO_LARGE', '上传内容超过大小限制');
    req.resume();
  }
  if (Number(req.headers['content-length']) > limit) return tooLarge();
  const chunks: Buffer[] = [];
  let size = 0;
  for await (const chunk of req.iterator({ destroyOnReturn: false })) {
    size += chunk.length;
    if (size > limit) return tooLarge();
    chunks.push(chunk);
  }
  return Buffer.concat(chunks, size);
}

async function readInput(req: http.IncomingMessage, res: http.ServerResponse) {
  const bytes = await readBody(req, res, req.url?.startsWith('/admin/api/balance/') ? 256 * 1024 : 16384);
  if (!bytes) return;
  try {
    const input: unknown = JSON.parse(bytes.toString('utf8'));
    if (input && typeof input === 'object' && !Array.isArray(input)) return input as Record<string, unknown>;
  } catch (error) {
    if (!(error instanceof SyntaxError)) throw error;
  }
  reject(res, 400, 'BAD_JSON', '请提交有效的 JSON 对象');
}

async function inspect(req: http.IncomingMessage, res: http.ServerResponse, rooms: RoomManager) {
  if (req.headers['content-type']?.split(';')[0].trim().toLowerCase() !== 'application/octet-stream') {
    return reject(res, 415, 'INVALID_MEDIA_TYPE', '请上传 DLL 二进制文件');
  }
  const bytes = await readBody(req, res, DLL_LIMIT);
  if (!bytes) return;
  const mark = rooms.accounts.inspectWatermark(bytes);
  if (!mark) {
    return reply(res, 200, { ok: true, found: false, message: '未检测到有效水印（可能为未加水印底包或密钥不匹配）' });
  }
  reply(res, 200, { ok: true, found: true, account_id: mark.account, issued_at_ms: mark.issuedAtMs,
    issued_at: new Date(mark.issuedAtMs).toISOString(), mode: mark.mode });
}

export function createAdminPanel(config: ServerConfig, rooms: RoomManager, balance = new BalanceStore(config.accountDataDir),
  serveHotfix?: (req: http.IncomingMessage, res: http.ServerResponse, path: string, reply: (status: number, body: unknown) => void) => Promise<void>,
): http.Server {
  const expected = passwordHash(config);
  const failures = new Map<string, number[]>();
  let nextSweep = 0;

  async function login(req: http.IncomingMessage, res: http.ServerResponse) {
    const input = await readInput(req, res);
    if (!input) return;
    const ip = normalizeClientIp(req.socket.remoteAddress);
    const now = Date.now();
    if (now >= nextSweep) {
      for (const [key, times] of failures) {
        if (times[times.length - 1] <= now - WINDOW) failures.delete(key);
      }
      nextSweep = now + 60000;
    }
    const recent = failures.get(ip)?.filter(t => t > now - WINDOW) ?? [];
    if (recent.length >= 5) {
      res.setHeader('Retry-After', Math.ceil((recent[0] + WINDOW - now) / 1000));
      return reject(res, 429, 'RATE_LIMITED', '密码错误次数过多，请 15 分钟后再试');
    }
    const submitted = digest(typeof input.password === 'string' ? input.password : '');
    if (!timingSafeEqual(expected, submitted)) {
      failures.set(ip, [...recent, now]);
      return reject(res, 401, 'INVALID_PASSWORD', '管理密码错误');
    }
    failures.delete(ip);
    const iat = Math.floor(now / 1000);
    const body = Buffer.from(JSON.stringify({ iat, exp: iat + TTL })).toString('base64url');
    setCookie(req, res, body + '.' + rooms.accounts.signAdminCookie(body));
    reply(res, 200, { ok: true });
  }

  async function route(req: http.IncomingMessage, res: http.ServerResponse) {
    const path = req.url?.split('?')[0] ?? '';
    if (req.method === 'GET' && serveHotfix &&
        (path === '/hotfix/meta' || path === '/hotfix/runtime.dll' || path === '/hotfix/balance')) {
      return serveHotfix(req, res, path, (status, body) => reply(res, status, body));
    }
    const post = req.method === 'POST';
    if (req.method === 'GET' && (path === '/' || path === '/admin')) {
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      return res.end(adminPanelHtml);
    }
    if (!sameSite(req)) return reject(res, 403, 'FORBIDDEN', '请求来源不受信任');
    if (post && path === '/admin/login') return login(req, res);
    if (post && path === '/admin/logout') {
      setCookie(req, res, '');
      return reply(res, 200, { ok: true });
    }
    if (path.startsWith('/admin/api/')) {
      if (!authenticated(req, rooms)) return reject(res, 401, 'UNAUTHORIZED', '请重新登录');
      if (req.headers['x-admin-ui'] !== '1') return reject(res, 403, 'FORBIDDEN', '缺少后台请求标识');
      if (path.startsWith('/admin/api/balance/')) {
        const action = path.slice('/admin/api/balance/'.length);
        try {
          if (req.method === 'GET' && action === 'state') return reply(res,200,{ ok:true, ...balance.getState() });
          if (req.method === 'GET' && action === 'catalog') {
            const query = new URL(req.url!,'http://localhost').searchParams;
            const catalog = query.has('hero') ? balance.getHeroDetail(Number(query.get('hero'))) :
              query.has('arm') ? balance.getArmDetail(Number(query.get('arm'))) : balance.getCatalogSummary();
            return reply(res,200,{ ok:true, catalog });
          }
          if (!post) return reject(res,405,'METHOD','请求方法无效');
          const input = await readInput(req,res);
          if (!input) return;
          switch (action) {
            case 'draft':
              if (input.validate_only === true) return reply(res,200,{ ok:true, ...validateBalancePatch(input.patch) });
              balance.saveDraft(input.patch);
              break;
            case 'canary':
              if (input.clear === true) balance.clearCanary();
              else balance.publishCanary(input.accounts,input.changelog,input.patch);
              break;
            case 'publish': balance.publish(input.changelog,input.patch); break;
            case 'rollback': balance.rollback(input.targetRev); break;
            default: return reject(res,404,'UNKNOWN','未知操作');
          }
          return reply(res,200,{ ok:true, ...balance.getState() });
        } catch (e) {
          if (!(e instanceof BalanceError)) throw e;
          return reject(res,400,'INVALID_BALANCE',e.message);
        }
      }
      if (req.method === 'GET' && path === '/admin/api/overview') {
        const list = rooms.manageAccount('list', {});
        if (!list.ok || !('accounts' in list)) throw new Error('Account list unavailable');
        return reply(res, 200, {
          ok: true, connected_clients: rooms.getConnectedSessionCount(), active_rooms: rooms.getRoomCount(),
          max_devices_default: config.maxDevicesPerAccount, apk_sig_enforced: config.allowedApkSigSha256.length > 0,
          accounts: list.accounts,
        });
      }
      if (post && path === '/admin/api/inspect-watermark') return inspect(req, res, rooms);
      const action = /^\/admin\/api\/accounts\/([a-z-]+)$/.exec(path)?.[1];
      if (post && action && action !== 'list' && adminActions.includes(action)) {
        const input = await readInput(req, res);
        if (!input) return;
        if (action === 'batch' && typeof input.count === 'number' && input.count > 200) {
          return reject(res, 400, 'INVALID_ARGUMENT', '一次最多生成 200 个账号');
        }
        const result = rooms.manageAccount(action, input);
        return reply(res, result.ok ? 200 : 400, result);
      }
    }
    reject(res, 404, 'NOT_FOUND', '未找到该接口');
  }

  return http.createServer((req, res) => {
    for (const [name, value] of Object.entries(headers)) res.setHeader(name, value);
    void route(req, res).catch((error: Error) => {
      logger.error('SERVER', 'admin_panel_error', { reason: error.message });
      if (!res.headersSent && !res.destroyed) reject(res, 500, 'INTERNAL_ERROR', '后台处理失败，请检查服务日志');
    });
  });
}
