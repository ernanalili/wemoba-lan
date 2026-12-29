import fs from 'node:fs';
import { extractAccountWatermark } from './dll_watermark.ts';
import { parseArgs } from 'node:util';
import { AccountStore, adminActions, loadSecret } from './account_store.ts';
import { loadConfigFromEnv } from './config.ts';

async function main(): Promise<void> {
  const { values, positionals } = parseArgs({
    allowPositionals: true,
    options: {
      'admin-url': { type: 'string' },
      'claim-code': { type: 'string' },
      secret: { type: 'string' },
      note: { type: 'string' },
      prefix: { type: 'string' },
      length: { type: 'string' },
    },
  });
  const [action, value] = positionals;
  if (action === 'inspect-watermark' && positionals.length === 2 &&
      Object.keys(values).every(k => k === 'secret')) {
    if (values.secret === '') throw new Error('Empty --secret');
    const secret = values.secret ? Buffer.from(values.secret) : loadSecret(loadConfigFromEnv());
    const mark = extractAccountWatermark(fs.readFileSync(value), secret);
    if (!mark) throw new Error('未找到有效水印或密钥不匹配');
    console.log(JSON.stringify({ account_id: mark.account, issued_at_ms: mark.issuedAtMs,
      issued_at: new Date(mark.issuedAtMs).toISOString(), mode: mark.mode }, null, 2));
    return;
  }
  const count = action === 'list' ? 1 : action === 'set-max-devices' ? 3 : 2;
  if (!adminActions.includes(action) || positionals.length !== count || values.secret !== undefined ||
      (action !== 'add' && values['claim-code'] !== undefined) ||
      (action !== 'batch' && (values.prefix !== undefined || values.length !== undefined)) ||
      (action !== 'batch' && action !== 'add' && values.note !== undefined)) {
    throw new Error('Usage: account [--admin-url http://127.0.0.1:19101] ' +
      'add ACCOUNT [--claim-code CODE] [--note TEXT] | batch COUNT [--prefix TEXT] ' +
      '[--length RANDOM_LENGTH] [--note TEXT] | disable ACCOUNT | enable ACCOUNT | reset ACCOUNT | list | ' +
      'unbind-devices ACCOUNT | set-max-devices ACCOUNT N | inspect-watermark DLL_PATH [--secret SECRET]');
  }
  const input = action === 'batch'
    ? { count: Number(value), prefix: values.prefix, note: values.note,
        length: values.length === undefined ? undefined : Number(values.length) }
    : action === 'set-max-devices' ? { account: value, max_devices: Number(positionals[2]) }
    : { account: value, claim_code: values['claim-code'], note: values.note };
  const url = values['admin-url'];
  let result;
  if (url !== undefined) {
    const base = new URL(url);
    if (base.protocol !== 'http:' || !['localhost', '127.0.0.1', '[::1]'].includes(base.hostname)) {
      throw new Error('Expected a local HTTP admin URL');
    }
    const list = action === 'list';
    const response = await fetch(new URL('/admin/accounts' + (list ? '' : '/' + action), base), {
      method: list ? 'GET' : 'POST', redirect: 'error',
      headers: { 'Content-Type': 'application/json' },
      body: list ? undefined : JSON.stringify(input),
    });
    result = await response.json() as { ok?: boolean };
    if (!response.ok) process.exitCode = 1;
  } else {
    // Offline only. A running server owns its in-memory account snapshot.
    result = new AccountStore(loadConfigFromEnv()).admin(action, input);
  }
  console.log(JSON.stringify(result, null, 2));
  if (!result.ok) process.exitCode = 1;
}

main().catch((err: Error) => {
  console.error(err.message);
  process.exitCode = 1;
});
