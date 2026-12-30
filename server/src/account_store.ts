import { createHmac, randomBytes, randomInt, scryptSync, timingSafeEqual } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { embedAccountWatermark, extractAccountWatermark } from './dll_watermark.ts';
import { logger } from './logger.ts';
import type { ServerConfig } from './config.ts';
import type { AuthFailure, AuthResponse, AuthSuccess } from './protocol.ts';
import { hasSensitiveWord, isPlaceholderNickname } from './word_filter.ts';

type Digest = { salt: string; hash: string };
interface Account {
  account_id: string;
  status: 'unclaimed' | 'active' | 'disabled';
  token_version: number;
  nickname: string;
  avatar_id?: number;
  avatar_type?: number;
  frame_id?: number;
  note: string;
  bound_devices: string[];
  max_devices?: number;
  last_device_id?: string;
  last_apk_sig?: string;
  last_ip?: string;
  last_login_at_ms?: number;
  password_digest?: Digest;
  claim_digest?: Digest;
}
type Input = Record<string, unknown>;
export type AuthAction = 'activate' | 'login' | 'verify';
export const adminActions = ['add', 'batch', 'disable', 'enable', 'reset', 'list', 'unbind-devices', 'set-max-devices'];

export function normalizeAccount(value: unknown): string {
  const id = typeof value === 'string' ? value.trim() : '';
  return /^[A-Za-z0-9_.-]{4,32}$/.test(id) ? id.toLowerCase() : '';
}

function failure(code: string, message: string): AuthFailure {
  return { ok: false, code, message };
}
const invalidToken = failure('AUTH_INVALID_TOKEN', '票据无效或已过期');
const invalidLogin = failure('INVALID_CREDENTIALS', '账号或密码错误');
const badInput = failure('INVALID_ARGUMENT', '参数无效');

function validPassword(value: unknown): value is string {
  if (typeof value !== 'string') return false;
  const length = [...value].length;
  return length >= 6 && length <= 64;
}

function digest(value: string, salt = randomBytes(16).toString('hex')): Digest {
  return { salt, hash: scryptSync(value, Buffer.from(salt, 'hex'), 64).toString('hex') };
}

function matches(value: string, stored: Digest): boolean {
  const actual = digest(value, stored.salt);
  return timingSafeEqual(Buffer.from(actual.hash, 'hex'), Buffer.from(stored.hash, 'hex'));
}

function validLimit(n: unknown): n is number {
  return typeof n === 'number' && Number.isInteger(n) && n >= 1 && n <= 20;
}

function deviceId(value: unknown): string {
  return typeof value === 'string' && /^[A-Za-z0-9_.-]{16,64}$/.test(value) ? value.toLowerCase() : '';
}

function summary(a: Account) {
  return {
    account: a.account_id, status: a.status, nickname: a.nickname,
    avatar_id: a.avatar_id ?? 15, avatar_type: a.avatar_type ?? 0, frame_id: a.frame_id ?? 1,
    note: a.note,
    bound_devices: [...a.bound_devices], max_devices: a.max_devices,
    last_device_id: a.last_device_id, last_apk_sig: a.last_apk_sig,
    last_ip: a.last_ip, last_login_at_ms: a.last_login_at_ms,
    token_version: a.token_version, requires_claim_code: !!a.claim_digest,
  };
}

export function loadSecret(config: ServerConfig, create = false): Buffer {
  if (config.authTokenSecret) return Buffer.from(config.authTokenSecret);
  if (config.authTokenSecretFile) {
    const key = fs.readFileSync(config.authTokenSecretFile, 'utf8').trim();
    if (!key) throw new Error('Empty AUTH_TOKEN_SECRET_FILE');
    return Buffer.from(key);
  }
  const file = path.join(config.accountDataDir, '.auth_secret');
  if (create && !fs.existsSync(file)) {
    fs.writeFileSync(file, randomBytes(32), { flag: 'wx', mode: 0o600 });
  }
  const key = fs.readFileSync(file);
  if (key.length !== 32) throw new Error('Invalid .auth_secret length');
  return key;
}

export class AccountStore {
  private readonly file: string;
  private readonly secret: Buffer;
  private readonly config: ServerConfig;
  private readonly ttl: number;
  private readonly accounts = new Map<string, Account>();

  constructor(config: ServerConfig) {
    fs.mkdirSync(config.accountDataDir, { recursive: true, mode: 0o700 });
    this.file = path.join(config.accountDataDir, 'accounts.json');
    this.config = config;
    this.secret = loadSecret(config, true);
    this.ttl = config.authTokenTtlSec;
    if (fs.existsSync(this.file)) {
      const rows: Account[] = JSON.parse(fs.readFileSync(this.file, 'utf8'));
      for (const a of rows) {
        if (a.bound_devices === undefined) a.bound_devices = [];
        if (!Array.isArray(a.bound_devices) || a.bound_devices.some(d => !d || deviceId(d) !== d) ||
            new Set(a.bound_devices).size !== a.bound_devices.length ||
            (a.max_devices !== undefined && !validLimit(a.max_devices)) ||
            !a.account_id || normalizeAccount(a.account_id) !== a.account_id ||
            this.accounts.has(a.account_id) || !Number.isSafeInteger(a.token_version) ||
            !['unclaimed', 'active', 'disabled'].includes(a.status) ||
            (a.status === 'active' && !a.password_digest)) {
          throw new Error('Invalid accounts.json record');
        }
        this.accounts.set(a.account_id, a);
      }
    }
  }

  socialAccounts() {
    return [...this.accounts.values()].filter(a=>a.status==='active').map(a=>({
      account:a.account_id, nickname:a.nickname,
      avatar_id:a.avatar_id ?? 15, avatar_type:a.avatar_type ?? 0, frame_id:a.frame_id ?? 1,
      login:a.last_login_at_ms ?? 0,
    }));
  }

  getProfile(accountId: string) {
    const row = this.accounts.get(normalizeAccount(accountId));
    if (!row || row.status !== 'active') return null;
    return {
      account: row.account_id,
      nickname: row.nickname,
      avatar_id: row.avatar_id ?? 15,
      avatar_type: row.avatar_type ?? 0,
      frame_id: row.frame_id ?? 1,
    };
  }

  updateProfile(
    accountId: string,
    patch: { nickname?: unknown; avatar_id?: unknown; avatar_type?: unknown; frame_id?: unknown },
  ): { ok: true; nickname: string; avatar_id: number; avatar_type: number; frame_id: number } | AuthFailure {
    const row = this.accounts.get(normalizeAccount(accountId));
    if (!row || row.status !== 'active') return failure('NO_ACCOUNT', '账号不存在或已禁用');
    let nextNick = row.nickname;
    let nextAvatarId = row.avatar_id ?? 15;
    let nextAvatarType = row.avatar_type ?? 0;
    let nextFrameId = row.frame_id ?? 1;
    let changed = false;
    if (patch.nickname !== undefined) {
      if (typeof patch.nickname !== 'string') return badInput;
      const cleaned = patch.nickname.replace(/[\u0000-\u001f\u007f\[\]<>\u202a-\u202e\u2066-\u2069]/g, '').trim();
      const len = Array.from(cleaned).length;
      if (len < 1 || len > 16 || Buffer.byteLength(cleaned, 'utf8') > 30) {
        return failure('INVALID_NICKNAME', '昵称须为 1–16 个字符');
      }
      if (isPlaceholderNickname(cleaned)) {
        return failure('INVALID_NICKNAME', '不能使用默认占位昵称');
      }
      if (hasSensitiveWord(cleaned)) {
        return failure('SENSITIVE_NICKNAME', '昵称包含敏感词，请更换');
      }
      if (cleaned !== nextNick) {
        nextNick = cleaned;
        changed = true;
      }
    }
    if (patch.avatar_id !== undefined) {
      if (typeof patch.avatar_id !== 'number' || !Number.isInteger(patch.avatar_id) ||
          patch.avatar_id < 1 || patch.avatar_id > 65535) {
        return badInput;
      }
      if (patch.avatar_id !== nextAvatarId) {
        nextAvatarId = patch.avatar_id;
        changed = true;
      }
    }
    if (patch.avatar_type !== undefined) {
      if (typeof patch.avatar_type !== 'number' || !Number.isInteger(patch.avatar_type) ||
          patch.avatar_type < 0 || patch.avatar_type > 3) {
        return badInput;
      }
      if (patch.avatar_type !== nextAvatarType) {
        nextAvatarType = patch.avatar_type;
        changed = true;
      }
    }
    if (patch.frame_id !== undefined) {
      if (typeof patch.frame_id !== 'number' || !Number.isInteger(patch.frame_id) ||
          patch.frame_id < 1 || patch.frame_id > 65535) {
        return badInput;
      }
      if (patch.frame_id !== nextFrameId) {
        nextFrameId = patch.frame_id;
        changed = true;
      }
    }
    if (changed) {
      this.commit([{
        ...row,
        nickname: nextNick,
        avatar_id: nextAvatarId,
        avatar_type: nextAvatarType,
        frame_id: nextFrameId,
      }]);
    }
    return {
      ok: true,
      nickname: nextNick,
      avatar_id: nextAvatarId,
      avatar_type: nextAvatarType,
      frame_id: nextFrameId,
    };
  }

  // Single writer. Never publish a transition before its atomic rename succeeds.
  private commit(changes: Account[]): void {
    const next = new Map(this.accounts);
    for (const row of changes) next.set(row.account_id, row);
    const temp = this.file + '.' + randomBytes(8).toString('hex') + '.tmp';
    fs.writeFileSync(temp, JSON.stringify([...next.values()]), { flag: 'wx', mode: 0o600, flush: true });
    fs.renameSync(temp, this.file);
    for (const row of changes) this.accounts.set(row.account_id, row);
  }

  admin(action: string, input: Input) {
    if (action === 'list') return { ok: true as const, accounts: [...this.accounts.values()].map(summary) };
    const id = normalizeAccount(input.account);
    const note = input.note ?? '';
    if (typeof note !== 'string' || note.length > 512) return badInput;
    const preset = (account_id: string): Account => ({
      account_id, bound_devices: [], status: 'unclaimed', nickname: account_id, token_version: 1, note,
    });
    if (action === 'batch') {
      const { count, prefix = '', length = 20 } = input;
      if (typeof count !== 'number' || !Number.isInteger(count) || count < 1 || count > 10000 ||
          typeof prefix !== 'string' || !/^[A-Za-z0-9_.-]*$/.test(prefix) ||
          typeof length !== 'number' || !Number.isInteger(length) ||
          length < 4 || prefix.length + length > 32) return badInput;
      const alphabet = 'abcdefghijkmnpqrstuvwxyz23456789';
      const ids = new Set<string>();
      for (let i = 0; ids.size < count && i < count * 10; i++) {
        let candidate = prefix.toLowerCase();
        for (let j = 0; j < length; j++) candidate += alphabet[randomInt(alphabet.length)];
        if (!this.accounts.has(candidate)) ids.add(candidate);
      }
      if (ids.size !== count) return failure('PREFIX_EXHAUSTED', '请增加随机长度');
      const rows = [...ids].map(preset);
      this.commit(rows);
      return { ok: true as const, accounts: rows.map(summary) };
    }
    if (!id) return failure('INVALID_ACCOUNT', '账号须为 4–32 位字母、数字、点、下划线或短横线');
    const existing = this.accounts.get(id);
    let row: Account;
    if (action === 'add') {
      if (existing) return failure('ACCOUNT_EXISTS', '账号已存在');
      row = preset(id);
      if (input.claim_code !== undefined) {
        const code = input.claim_code;
        if (typeof code !== 'string' || !code.trim() || code.length > 256) return badInput;
        row.claim_digest = digest(code);
      }
    } else {
      if (!existing) return failure('ACCOUNT_NOT_FOUND', '账号不存在');
      row = { ...existing };
      switch (action) {
        case 'unbind-devices':
          row.bound_devices = [];
          row.token_version++;
          break;
        case 'set-max-devices':
          if (!validLimit(input.max_devices)) return badInput;
          row.max_devices = input.max_devices;
          break;
        case 'disable':
          row.status = 'disabled';
          row.token_version++;
          break;
        case 'enable':
          row.status = row.password_digest ? 'active' : 'unclaimed';
          break;
        case 'reset':
          delete row.password_digest;
          row.status = 'unclaimed';
          row.token_version++;
          break;
        default: return badInput;
      }
    }
    this.commit([row]);
    return { ok: true as const, ...summary(row) };
  }

  unbindDevices(account: string) {
    return this.admin('unbind-devices', { account });
  }

  setMaxDevices(account: string, maxDevices: number) {
    return this.admin('set-max-devices', { account, max_devices: maxDevices });
  }

  inspectWatermark(dllBytes: Buffer) {
    return extractAccountWatermark(dllBytes, this.secret);
  }

  signAdminCookie(body: string): string {
    const key = createHmac('sha256', this.secret).update('admin-panel-session-v1').digest();
    return createHmac('sha256', key).update(body).digest('base64url');
  }

  verifyAdminCookie(body: string, signature: string): boolean {
    return /^[A-Za-z0-9_-]{43}$/.test(signature) &&
      timingSafeEqual(Buffer.from(signature), Buffer.from(this.signAdminCookie(body)));
  }

  watermark(bytes: Buffer, account: string): Buffer {
    return embedAccountWatermark(bytes, account, this.secret);
  }

  validateClient(input: Input, ip: string) {
    const sig = typeof input.apk_sig_sha256 === 'string' && /^[0-9a-fA-F]{64}$/.test(input.apk_sig_sha256)
      ? input.apk_sig_sha256.toLowerCase() : '';
    const allowed = this.config.allowedApkSigSha256;
    if (allowed.length && !allowed.includes(sig)) {
      return failure('CLIENT_TAMPERED', '安装包签名校验失败，请使用官方正版安装包');
    }
    if (!allowed.length) logger.info('SERVER', 'apk_signature_observed', { ip, apk_sig_sha256: sig || null });
    const device = deviceId(input.device_id);
    if (!device && (this.config.requireDeviceId || input.device_id !== undefined)) {
      return failure('DEVICE_ID_REQUIRED', '请提供有效的设备标识');
    }
    return { ok: true as const, device, sig };
  }

  private admit(row: Account, input: Input, ip: string, login: boolean): AuthFailure | null {
    const client = this.validateClient(input, ip);
    if (!client.ok) return client;
    const { device, sig } = client;
    const bind = device && !row.bound_devices.includes(device);
    const limit = row.max_devices ?? this.config.maxDevicesPerAccount;
    if (bind && row.bound_devices.length >= limit) {
      return failure('DEVICE_LIMIT_EXCEEDED', `该账号已达最大绑定设备数(${limit}台)，请联系群主解绑设备`);
    }
    if (login || bind) {
      this.commit([{
        ...row, bound_devices: bind ? [...row.bound_devices, device] : row.bound_devices,
        last_device_id: device || undefined, last_apk_sig: sig || undefined,
        last_ip: ip || undefined, last_login_at_ms: Date.now(),
      }]);
    }
    return null;
  }

  authenticate(action: AuthAction, input: Input, ip = ''): AuthResponse {
    if (action === 'verify') return this.refreshToken(input.token, input, ip);
    const id = normalizeAccount(input.account);
    const row = this.accounts.get(id);
    const password = input.password;
    if (!validPassword(password)) {
      return action === 'login' ? invalidLogin : failure('INVALID_PASSWORD', '密码须为 6–64 位');
    }
    if (action === 'login') {
      // Equal scrypt work even for missing, disabled and unclaimed accounts.
      const valid = matches(password, row?.password_digest ?? {
        salt: '00'.repeat(16), hash: '00'.repeat(64),
      });
      if (!valid || row?.status !== 'active') return invalidLogin;
      return this.admit(row, input, ip, true) ?? this.issue(row);
    }
    if (!row || row.status !== 'unclaimed') return failure('NOT_CLAIMABLE', '账号不存在或不可重复激活');
    if (row.claim_digest && (typeof input.claim_code !== 'string' ||
        !matches(input.claim_code, row.claim_digest))) {
      return failure('INVALID_CLAIM_CODE', '认领码无效');
    }
    if (input.nickname !== undefined && typeof input.nickname !== 'string') return badInput;
    const nickname = input.nickname?.trim() || id;
    if (nickname.length > 64) return badInput;
    const active: Account = { ...row, status: 'active', nickname, password_digest: digest(password) };
    return this.admit(active, input, ip, true) ?? this.issue(active);
  }

  changePassword(token: string, password: string, input: Input = {}): AuthResponse {
    const verified = this.verifyToken(token, input);
    if (!verified.ok) return verified;
    if (!validPassword(password)) return badInput;
    const row = this.accounts.get(verified.account)!;
    const updated = { ...row, token_version: row.token_version + 1, password_digest: digest(password) };
    this.commit([updated]);
    return this.issue(updated);
  }

  private sign(body: string): string {
    return createHmac('sha256', this.secret).update(body).digest('base64url');
  }

  private issue(row: Account): AuthSuccess {
    const iat = Math.floor(Date.now() / 1000);
    const exp = iat + this.ttl;
    const body = Buffer.from(JSON.stringify({
      acc: row.account_id, ver: row.token_version, iat, exp,
    })).toString('base64url');
    return { ok: true, account: row.account_id, nickname: row.nickname,
      avatar_id: row.avatar_id ?? 15, avatar_type: row.avatar_type ?? 0, frame_id: row.frame_id ?? 1,
      token: body + '.' + this.sign(body), expires_at_ms: exp * 1000 };
  }

  verifyToken(token: unknown, input: Input | 'bearer' = {}, ip = '', login = false): AuthResponse {
    if (typeof token !== 'string' || !/^[\w-]{1,512}\.[\w-]{43}$/.test(token)) return invalidToken;
    const [body, sig] = token.split('.');
    if (!timingSafeEqual(Buffer.from(sig), Buffer.from(this.sign(body)))) return invalidToken;
    const { acc, ver, iat, exp } = JSON.parse(Buffer.from(body, 'base64url').toString('utf8'));
    const row = this.accounts.get(acc);
    const now = Date.now() / 1000;
    if (!row || !Number.isSafeInteger(iat) || !Number.isSafeInteger(exp) ||
        iat > now || exp <= now || exp <= iat) return invalidToken;
    if (row.status === 'disabled') return failure('ACCOUNT_DISABLED', '账号已禁用');
    if (row.status !== 'active' || ver !== row.token_version) return invalidToken;
    // Only the HTTP download endpoints accept a bearer without a client report.
    if (input !== 'bearer') {
      const rejected = this.admit(row, input, ip, login);
      if (rejected) return rejected;
    }
    return { ok: true, account: acc, nickname: row.nickname,
      avatar_id: row.avatar_id ?? 15, avatar_type: row.avatar_type ?? 0, frame_id: row.frame_id ?? 1,
      token, expires_at_ms: exp * 1000 };
  }

  refreshToken(token: unknown, input: Input = {}, ip = ''): AuthResponse {
    const result = this.verifyToken(token, input, ip, true);
    const renewalWindowMs = this.ttl * 1000 / 5;
    if (!result.ok || result.expires_at_ms - Date.now() > renewalWindowMs) return result;
    return this.issue(this.accounts.get(result.account)!);
  }
}
