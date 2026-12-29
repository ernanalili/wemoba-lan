import { createCipheriv, createDecipheriv, createHash, randomBytes } from 'node:crypto';

const SIZE = 128;
const SLOT = Buffer.concat([Buffer.from('WMWM_SLOT_V1____'), Buffer.alloc(112)]);
const DATA = Buffer.from('WMWM_DATA_V1____');
const MAGIC = Buffer.from('WMWM_OV1');
const HEADER = 46; // prefix, u16 length, 12-byte IV, 16-byte GCM tag

function key(secret: Buffer): Buffer {
  return createHash('sha256').update(secret).digest();
}

export function embedAccountWatermark(
  dllBytes: Buffer, account: string, secret: Buffer, issuedAtMs = Date.now(),
): Buffer {
  const iv = randomBytes(12);
  const cipher = createCipheriv('aes-256-gcm', key(secret), iv);
  const ct = Buffer.concat([cipher.update(JSON.stringify({ a: account, t: issuedAtMs })), cipher.final()]);
  if (HEADER + ct.length > SIZE) throw new RangeError('Watermark exceeds 128 bytes');
  const payload = Buffer.alloc(SIZE);
  DATA.copy(payload);
  payload.writeUInt16BE(ct.length, 16);
  iv.copy(payload, 18);
  cipher.getAuthTag().copy(payload, 30);
  ct.copy(payload, HEADER);

  const offset = dllBytes.indexOf(SLOT);
  if (offset >= 0) {
    const result = Buffer.from(dllBytes);
    payload.copy(result, offset);
    return result;
  }
  const length = Buffer.alloc(2);
  length.writeUInt16BE(payload.length);
  return Buffer.concat([dllBytes, MAGIC, length, payload, MAGIC]);
}

type Watermark = { account: string; issuedAtMs: number; mode: 'slot' | 'overlay' };

function decode(payload: Buffer, secret: Buffer, mode: Watermark['mode']): Watermark | null {
  if (payload.length !== SIZE || !payload.subarray(0, 16).equals(DATA)) return null;
  const end = HEADER + payload.readUInt16BE(16);
  if (end > SIZE || payload.subarray(end).some(b => b !== 0)) return null;
  const decipher = createDecipheriv('aes-256-gcm', key(secret), payload.subarray(18, 30));
  decipher.setAuthTag(payload.subarray(30, HEADER));
  const plain = decipher.update(payload.subarray(HEADER, end));
  try {
    decipher.final(); // Reject unauthenticated bytes before parsing them.
    const data = JSON.parse(plain.toString('utf8'));
    if (typeof data?.a !== 'string' || !Number.isSafeInteger(data.t)) return null;
    return { account: data.a, issuedAtMs: data.t, mode };
  } catch {
    return null; // Wrong key, invalid tag or malformed external payload.
  }
}

export function extractAccountWatermark(dllBytes: Buffer, secret: Buffer): Watermark | null {
  const tail = dllBytes.length - SIZE - 18;
  if (tail >= 0 && dllBytes.subarray(tail, tail + 8).equals(MAGIC) &&
      dllBytes.subarray(-8).equals(MAGIC)) {
    if (dllBytes.readUInt16BE(tail + 8) !== SIZE) return null;
    return decode(dllBytes.subarray(tail + 10, -8), secret, 'overlay');
  }
  for (let i = dllBytes.indexOf(DATA); i >= 0; i = dllBytes.indexOf(DATA, i + 1)) {
    const payload = dllBytes.subarray(i, i + SIZE);
    const result = decode(payload, secret, 'slot');
    if (result) return result;
  }
  return null;
}
