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

export function writeStructuredLog(
  level: LogLevel,
  scope: LogScope,
  event: string,
  fields?: LogFields,
): void {
  const ts = new Date().toISOString();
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
  if (level === 'ERROR') {
    process.stderr.write(`${line}\n`);
  } else {
    process.stdout.write(`${line}\n`);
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
