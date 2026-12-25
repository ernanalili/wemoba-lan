import fs from 'node:fs';
import path from 'node:path';
import process from 'node:process';
import { MsgType } from './protocol.ts';

export type LogLevel = 'INFO' | 'WARN' | 'ERROR';
export type LogScope = 'SERVER' | 'CONN' | 'PROTO' | 'ROOM' | 'MATCH';

export type LogFields = Record<
  string,
  string | number | boolean | null | undefined
>;

const MSG_TYPE_NAMES: ReadonlyMap<number, string> = new Map<number, string>(
  Object.entries(MsgType).map(([name, code]) => [code, name]),
);

export function formatOpcode(msgType: number): string {
  const hex = `0x${(msgType & 0xff).toString(16).padStart(2, '0')}`;
  const name = MSG_TYPE_NAMES.get(msgType);
  return name ? `${hex}(${name})` : hex;
}

/**
 * Sanitizes arbitrary strings before logging so untrusted client fields
 * (nicknames, error messages, reasons) can never inject newlines or control chars,
 * and truncates overly long values to keep cloud container logs compact.
 */
export function sanitizeLogString(raw: string, maxLen = 96): string {
  const cleaned = raw
    .replace(/[\u0000-\u001f\u007f]+/g, ' ')
    .replace(
      /[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g,
      '\uFFFD',
    )
    .trim();
  if (cleaned.length <= maxLen) {
    return cleaned;
  }
  const codePoints = Array.from(cleaned);
  if (codePoints.length <= maxLen) {
    return cleaned;
  }
  return `${codePoints.slice(0, maxLen).join('')}...`;
}

const SENSITIVE_LOG_KEY_RE =
  /secret|password|passwd|pwd|token|api_key|apikey/i;

function formatFieldValue(val: string | number | boolean | null): string {
  if (val === null) {
    return 'null';
  }
  if (typeof val === 'number' || typeof val === 'boolean') {
    return String(val);
  }
  const safe = sanitizeLogString(val, 160);
  if (
    safe.length === 0 ||
    /[\s"=]/.test(safe)
  ) {
    return JSON.stringify(safe);
  }
  return safe;
}

const CST_OFFSET_MS = 8 * 60 * 60 * 1000;
const DAILY_LOG_FILE_RE = /^(?:server-\d{4}-\d{2}-\d{2}\.log|matches-\d{4}-\d{2}-\d{2}\.jsonl)$/;

let configuredLogDir = '';
let configuredLogRetentionDays = 14;
let activeLogDateKey = '';
let activeLogStream: fs.WriteStream | null = null;
let fileLoggingDisabled = false;

function formatCstDateKey(nowMs: number = Date.now()): string {
  const d = new Date(nowMs + CST_OFFSET_MS);
  const yyyy = d.getUTCFullYear();
  const mm = String(d.getUTCMonth() + 1).padStart(2, '0');
  const dd = String(d.getUTCDate()).padStart(2, '0');
  return `${yyyy}-${mm}-${dd}`;
}

function pruneExpiredLogs(dir: string, retentionDays: number): void {
  try {
    const cutoffMs = Date.now() - retentionDays * 24 * 60 * 60 * 1000;
    const entries = fs.readdirSync(dir, { withFileTypes: true });
    for (const ent of entries) {
      if (!ent.isFile() || !DAILY_LOG_FILE_RE.test(ent.name)) {
        continue;
      }
      const fullPath = path.join(dir, ent.name);
      try {
        const st = fs.statSync(fullPath);
        if (st.mtimeMs < cutoffMs) {
          fs.unlinkSync(fullPath);
        }
      } catch {
        // Ignore individual file stat/unlink failures
      }
    }
  } catch {
    // Ignore prune directory errors
  }
}

function ensureDailyLogStream(dateKey: string): fs.WriteStream | null {
  if (!configuredLogDir || fileLoggingDisabled) {
    return null;
  }
  if (activeLogStream && activeLogDateKey === dateKey) {
    return activeLogStream;
  }
  if (activeLogStream) {
    try {
      activeLogStream.end();
    } catch {
      // Ignore close errors
    }
    activeLogStream = null;
  }
  try {
    fs.mkdirSync(configuredLogDir, { recursive: true });
    const filePath = path.join(configuredLogDir, `server-${dateKey}.log`);
    const stream = fs.createWriteStream(filePath, {
      flags: 'a',
      encoding: 'utf8',
    });
    stream.on('error', () => {
      fileLoggingDisabled = true;
      activeLogStream = null;
    });
    activeLogDateKey = dateKey;
    activeLogStream = stream;
    pruneExpiredLogs(configuredLogDir, configuredLogRetentionDays);
    return activeLogStream;
  } catch {
    fileLoggingDisabled = true;
    activeLogStream = null;
    return null;
  }
}

export function configureFileLogging(
  logDir: string,
  retentionDays = 14,
): void {
  const trimmed = (logDir ?? '').trim();
  closeFileLogging();
  configuredLogDir = trimmed;
  configuredLogRetentionDays =
    Number.isFinite(retentionDays) && retentionDays >= 1
      ? Math.trunc(retentionDays)
      : 14;
  fileLoggingDisabled = trimmed.length === 0;
  if (!fileLoggingDisabled) {
    ensureDailyLogStream(formatCstDateKey());
  }
}

export function closeFileLogging(): void {
  if (activeLogStream) {
    try {
      activeLogStream.end();
    } catch {
      // Ignore close errors
    }
    activeLogStream = null;
  }
  activeLogDateKey = '';
}

export function appendMatchSummary(summary: Record<string, unknown>): void {
  if (!configuredLogDir || fileLoggingDisabled) {
    return;
  }
  try {
    const dateKey = formatCstDateKey();
    fs.mkdirSync(configuredLogDir, { recursive: true });
    const filePath = path.join(configuredLogDir, `matches-${dateKey}.jsonl`);
    fs.appendFile(filePath, `${JSON.stringify(summary)}\n`, 'utf8', () => {
      // Best-effort async append; never disrupt match loop
    });
  } catch {
    // Ignore summary write errors
  }
}

export function writeStructuredLog(
  level: LogLevel,
  scope: LogScope,
  event: string,
  fields?: LogFields,
): void {
  const nowMs = Date.now();
  const ts = new Date(nowMs).toISOString();
  let line = `[${ts}] [${level}] [${scope}] ${event}`;
  if (fields) {
    for (const [key, rawVal] of Object.entries(fields)) {
      if (rawVal === undefined) {
        continue;
      }
      // Defense-in-depth: strictly forbid accidental logging of secret/token/password keys
      if (
        SENSITIVE_LOG_KEY_RE.test(key) &&
        typeof rawVal === 'string' &&
        rawVal !== 'enabled' &&
        rawVal !== 'disabled'
      ) {
        line += ` ${key}="[REDACTED]"`;
        continue;
      }
      line += ` ${key}=${formatFieldValue(rawVal)}`;
    }
  }
  const formatted = `${line}\n`;
  if (level === 'ERROR') {
    process.stderr.write(formatted);
  } else {
    process.stdout.write(formatted);
  }
  const stream = ensureDailyLogStream(formatCstDateKey(nowMs));
  if (stream) {
    try {
      stream.write(formatted);
    } catch {
      // Silently fall back to stdout/stderr only
    }
  }
}

export const logger = {
  info(scope: LogScope, event: string, fields?: LogFields): void {
    writeStructuredLog('INFO', scope, event, fields);
  },
  warn(scope: LogScope, event: string, fields?: LogFields): void {
    writeStructuredLog('WARN', scope, event, fields);
  },
  error(scope: LogScope, event: string, fields?: LogFields): void {
    writeStructuredLog('ERROR', scope, event, fields);
  },
};
