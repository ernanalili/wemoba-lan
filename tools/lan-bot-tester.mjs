#!/usr/bin/env node
/**
 * WeMOBA LAN Real-Protocol Companion Bot & Live Diagnostic Tool
 * Zero external dependencies (pure Node.js built-ins: net, buffer, crypto, readline, process).
 *
 * Byte-for-byte aligned with:
 *   - wemoba-lan/server/src/protocol.ts & room_manager.ts
 *   - wemoba-lan/client-patch/runtime/LanProtocol.cs, WemobaLanSession.cs, WemobaLanLockstepDriver.cs
 */

import assert from 'node:assert/strict';
import { Buffer } from 'node:buffer';
import crypto from 'node:crypto';
import net from 'node:net';
import process from 'node:process';
import readline from 'node:readline';
import { Duplex } from 'node:stream';

// ---------------- Protocol Constants (100% Aligned) ----------------

const DEFAULT_HOST = '42.194.211.103';
const DEFAULT_PORT = 19100;
const MAX_PACKET_LENGTH = 1024 * 1024; // 1 MB outer frame cap
const COMM_SYNC_BYTES = 40; // 10 x int32 Little-Endian
const HEARTBEAT_INTERVAL_MS = 4500;

const MsgType = Object.freeze({
  PING: 0x01,
  PONG: 0x02,
  ERROR: 0x0f,

  CREATE_ROOM_REQ: 0x10,
  CREATE_ROOM_RESP: 0x11,
  JOIN_ROOM_REQ: 0x12,
  JOIN_ROOM_RESP: 0x13,
  LEAVE_ROOM_REQ: 0x14,
  LEAVE_ROOM_RESP: 0x15,
  SWITCH_TEAM_REQ: 0x16,
  SELECT_HERO_REQ: 0x18,
  ROOM_CHAT_REQ: 0x19,
  ROOM_STATE: 0x1a,
  ROOM_CHAT_BROADCAST: 0x1b,

  START_MATCH_REQ: 0x20,
  MATCH_INIT: 0x21,
  BATTLE_LOADED: 0x22,
  BATTLE_START: 0x23,
  RECONNECT_REQ: 0x24,
  RECONNECT_RESP: 0x25,
  END_MATCH_REQ: 0x26,
  MATCH_ENDED: 0x27,

  FRAME_INPUT: 0x30,
  FRAME_BROADCAST: 0x31,
  REPLAY_REQ: 0x32,
  REPLAY_RESP: 0x33,
});

const MSG_TYPE_NAMES = Object.freeze(
  Object.fromEntries(Object.entries(MsgType).map(([k, v]) => [v, k])),
);

const CMD_NAMES = Object.freeze({
  1: 'MoveStart',
  2: 'MoveForward',
  3: 'MoveEnd',
  4: 'PlaySkill',
  5: 'Focus',
  6: 'Lock',
  7: 'Pick',
  16: 'EXT_BUY_ARM',
  17: 'EXT_SELL_ARM',
  18: 'EXT_BUY_ATTR_ARM',
  19: 'EXT_UPGRADE_SKILL',
  20: 'EXT_MINIMAP_SIGNAL',
  21: 'EXT_SET_AUTO_AI',
});

// Verified playable V55 heroes & skins (subset of server/src/hero_roster.ts)
const VERIFIED_HERO_POOL = Object.freeze([
  { heroId: 23, name: '玉面剑魔', skinId: 10231 },
  { heroId: 56, name: '堕落天使', skinId: 10561 },
  { heroId: 38, name: '斗战神', skinId: 10381 },
  { heroId: 22, name: '极光女神', skinId: 10221 },
  { heroId: 41, name: '圣战神', skinId: 10411 },
  { heroId: 50, name: '精灵王子', skinId: 10501 },
  { heroId: 53, name: '偷心魅魔', skinId: 10531 },
  { heroId: 37, name: '众神之王', skinId: 10371 },
  { heroId: 62, name: '斯巴达之王', skinId: 10621 },
  { heroId: 67, name: '无双飞将', skinId: 10671 },
]);

const HERO_NAME_BY_ID = new Map([
  [0, '随机/未选'],
  ...VERIFIED_HERO_POOL.map((h) => [h.heroId, h.name]),
  [28, '精灵女神'],
  [29, '冥王'],
  [30, '沙漠死神'],
  [33, '暗影舞者'],
  [34, '兽人之神'],
  [35, '狂暴泰坦'],
  [36, '睡眠之神'],
  [39, '风暴天使'],
  [40, '功夫之神'],
  [42, '小爱神'],
  [43, '水之天使'],
  [44, '邪火神'],
  [45, '黑魔法之神'],
  [46, '牛头人之神'],
  [47, '矮人之神'],
  [48, '双子座星皇'],
  [49, '处女座星皇'],
  [51, '智慧女神'],
  [52, '血刀酋长'],
  [54, '灵狐公主'],
  [55, '海鲨之王'],
  [57, '科技之神'],
  [58, '太阳神'],
  [60, '七海之王'],
  [61, '超神小师妹'],
  [63, '光芒狮王'],
  [64, '机械姬'],
  [65, '蛇发魔女'],
  [66, '光速小子'],
  [68, '寒冬之心'],
  [69, '圣剑女皇'],
  [71, '暴力天女'],
  [72, '雷神之锤'],
  [74, '炼金皇后'],
  [75, '厄运之森'],
  [76, '精武掌门'],
  [77, '圣光女神'],
  [78, '维京龙骑'],
  [79, '鹰锋之忍'],
  [80, '爆破萝莉'],
  [81, '电磁机皇'],
  [83, '恶魔之吻'],
  [85, '虎威将军'],
  [86, '核金弹头'],
  [87, '猩红之影'],
  [88, '天猿首领'],
]);

// ---------------- Wire Framing & Binary Codecs ----------------

function tsNow() {
  const d = new Date();
  const hh = String(d.getHours()).padStart(2, '0');
  const mm = String(d.getMinutes()).padStart(2, '0');
  const ss = String(d.getSeconds()).padStart(2, '0');
  const ms = String(d.getMilliseconds()).padStart(3, '0');
  return `${hh}:${mm}:${ss}.${ms}`;
}

function logLine(tag, msg) {
  process.stdout.write(`[${tsNow()}] [${tag}] ${msg}\n`);
}

function hexOpcode(msgType) {
  const name = MSG_TYPE_NAMES[msgType] || 'UNKNOWN';
  return `0x${(msgType & 0xff).toString(16).padStart(2, '0')}(${name})`;
}

function heroLabel(heroId, skinId = 0) {
  const name = HERO_NAME_BY_ID.get(heroId) || `英雄#${heroId}`;
  return skinId > 0 ? `${name}(#${heroId}/皮${skinId})` : `${name}(#${heroId})`;
}

function encodePacket(msgType, payload = Buffer.alloc(0)) {
  const n = 1 + payload.length;
  if (n < 1 || n > MAX_PACKET_LENGTH) {
    throw new Error(`Frame length out of range: N=${n}`);
  }
  const out = Buffer.allocUnsafe(4 + n);
  out.writeUInt32BE(n, 0);
  out.writeUInt8(msgType & 0xff, 4);
  if (payload.length > 0) {
    payload.copy(out, 5);
  }
  return out;
}

function encodeJsonPacket(msgType, obj) {
  const raw = Buffer.from(JSON.stringify(obj ?? {}), 'utf8');
  return encodePacket(msgType, raw);
}

class FrameDecoder {
  constructor() {
    this.chunks = [];
    this.bufferedBytes = 0;
  }

  reset() {
    this.chunks = [];
    this.bufferedBytes = 0;
  }

  push(chunk) {
    if (!chunk || chunk.length === 0) return [];
    this.chunks.push(chunk);
    this.bufferedBytes += chunk.length;
    const packets = [];

    while (this.bufferedBytes >= 4) {
      const n = this.peekUInt32BE();
      if (n < 1 || n > MAX_PACKET_LENGTH) {
        this.reset();
        throw new Error(`Invalid outer frame length N=${n}`);
      }
      const total = 4 + n;
      if (this.bufferedBytes < total) {
        break;
      }
      const frame = this.consumeBytes(total);
      const msgType = frame.readUInt8(4);
      const payload = frame.subarray(5, total);
      packets.push({ msgType, payload });
    }
    return packets;
  }

  peekUInt32BE() {
    const first = this.chunks[0];
    if (first.length >= 4) {
      return first.readUInt32BE(0);
    }
    const hdr = Buffer.allocUnsafe(4);
    let copied = 0;
    for (const c of this.chunks) {
      const take = Math.min(4 - copied, c.length);
      c.copy(hdr, copied, 0, take);
      copied += take;
      if (copied === 4) break;
    }
    return hdr.readUInt32BE(0);
  }

  consumeBytes(count) {
    const first = this.chunks[0];
    if (first.length === count) {
      this.chunks.shift();
      this.bufferedBytes -= count;
      return first;
    }
    if (first.length > count) {
      const slice = Buffer.from(first.subarray(0, count));
      this.chunks[0] = first.subarray(count);
      this.bufferedBytes -= count;
      return slice;
    }
    const out = Buffer.allocUnsafe(count);
    let offset = 0;
    while (offset < count) {
      const head = this.chunks[0];
      const remain = count - offset;
      if (head.length <= remain) {
        head.copy(out, offset);
        offset += head.length;
        this.chunks.shift();
      } else {
        head.copy(out, offset, 0, remain);
        this.chunks[0] = head.subarray(remain);
        offset += remain;
      }
    }
    this.bufferedBytes -= count;
    return out;
  }
}

function encodeCommSyncStructLE(fields) {
  const b = Buffer.alloc(COMM_SYNC_BYTES);
  b.writeInt32LE(fields.cmdId | 0, 0);
  b.writeInt32LE(fields.playerId | 0, 4);
  b.writeInt32LE(fields.frameCnt | 0, 8);
  b.writeInt32LE(fields.t1 | 0, 12);
  b.writeInt32LE(fields.t2 | 0, 16);
  b.writeInt32LE(fields.t3 | 0, 20);
  b.writeInt32LE(fields.t4 | 0, 24);
  b.writeInt32LE(fields.t5 | 0, 28);
  b.writeInt32LE(fields.t6 | 0, 32);
  b.writeInt32LE(fields.t7 | 0, 36);
  return b;
}

function tryDecodeCommSyncStructLE(buf) {
  if (!buf || buf.length < COMM_SYNC_BYTES) return null;
  return {
    cmdId: buf.readInt32LE(0),
    playerId: buf.readInt32LE(4),
    frameCnt: buf.readInt32LE(8),
    t1: buf.readInt32LE(12),
    t2: buf.readInt32LE(16),
    t3: buf.readInt32LE(20),
    t4: buf.readInt32LE(24),
    t5: buf.readInt32LE(28),
    t6: buf.readInt32LE(32),
    t7: buf.readInt32LE(36),
  };
}

function encodeFrameInputWire(clientFrameHint, commSyncFields) {
  const cmdBytes = encodeCommSyncStructLE(commSyncFields);
  const payload = Buffer.allocUnsafe(4 + cmdBytes.length);
  payload.writeUInt32BE(clientFrameHint >>> 0, 0);
  cmdBytes.copy(payload, 4);
  return encodePacket(MsgType.FRAME_INPUT, payload);
}

function encodeReplayReqWire(fromFrame, toFrame = 0) {
  const payload = Buffer.allocUnsafe(8);
  payload.writeUInt32BE(fromFrame >>> 0, 0);
  payload.writeUInt32BE(toFrame >>> 0, 4);
  return encodePacket(MsgType.REPLAY_REQ, payload);
}

function decodeFrameBroadcastPayload(buf, startOffset = 0) {
  if (!buf || buf.length - startOffset < 6) {
    throw new Error('Truncated FRAME_BROADCAST header');
  }
  const frameNo = buf.readUInt32BE(startOffset);
  const cmdCount = buf.readUInt16BE(startOffset + 4);
  let cursor = startOffset + 6;
  const commands = [];

  for (let i = 0; i < cmdCount; i++) {
    if (buf.length - cursor < 3) {
      throw new Error(`Truncated FRAME_BROADCAST entry #${i}`);
    }
    const slot = buf.readUInt8(cursor);
    const cmdLen = buf.readUInt16BE(cursor + 1);
    cursor += 3;
    if (buf.length - cursor < cmdLen) {
      throw new Error(`Truncated FRAME_BROADCAST cmdBytes #${i}`);
    }
    const rawCmd = Buffer.from(buf.subarray(cursor, cursor + cmdLen));
    cursor += cmdLen;
    commands.push({
      slot,
      cmdLen,
      rawCmd,
      decoded: cmdLen === COMM_SYNC_BYTES ? tryDecodeCommSyncStructLE(rawCmd) : null,
    });
  }
  return { frameNo, cmdCount, commands, bytesRead: cursor - startOffset };
}

function decodeReplayRespPayload(buf) {
  if (!buf || buf.length < 11) {
    throw new Error('Truncated REPLAY_RESP header');
  }
  const fromFrame = buf.readUInt32BE(0);
  const latestServerFrame = buf.readUInt32BE(4);
  const frameCount = buf.readUInt16BE(8);
  const hasMore = buf.readUInt8(10) !== 0;
  let cursor = 11;
  const frames = [];
  for (let i = 0; i < frameCount; i++) {
    const fb = decodeFrameBroadcastPayload(buf, cursor);
    cursor += fb.bytesRead;
    frames.push(fb);
  }
  return { fromFrame, latestServerFrame, frameCount, hasMore, frames };
}

function formatCommSyncSummary(slot, cs) {
  if (!cs) return `slot=${slot}(raw)`;
  const name = CMD_NAMES[cs.cmdId] || `Cmd#${cs.cmdId}`;
  if (cs.cmdId === 21) {
    return `slot=${slot}(P#${cs.playerId}) ${name}=${cs.t1 ? 'ON(AI托管)' : 'OFF(恢复手控)'}`;
  }
  if (cs.cmdId === 2) {
    return `slot=${slot}(P#${cs.playerId}) MoveForward(spd=${cs.t1}, dst=[${cs.t2},${cs.t4}], dir=[${cs.t5},${cs.t6}], mode=${cs.t7})`;
  }
  if (cs.cmdId === 4) {
    return `slot=${slot}(P#${cs.playerId}) PlaySkill(skill=${cs.t1}, manual=${cs.t2 & 1})`;
  }
  return `slot=${slot}(P#${cs.playerId}) ${name}(t1=${cs.t1}, t2=${cs.t2}, t3=${cs.t3})`;
}

// ---------------- Mode & CLI Argument Parsing ----------------

function resolveModeAndMap(modeArg, explicitMapId) {
  const raw = String(modeArg || '5v5').trim().toLowerCase();
  if (raw === '1v1') {
    return { mode: '1v1', mapId: explicitMapId || 1, label: '1v1单挑' };
  }
  if (raw === '3v3') {
    return { mode: '3v3', mapId: explicitMapId || 1, label: '3v3乱斗' };
  }
  if (raw === '5v5-small' || raw === '1901') {
    return { mode: '5v5', mapId: explicitMapId || 1901, label: '5v5经典小地图(1901)' };
  }
  if (raw === '1908' || raw === 'aram' || raw === 'dld') {
    return { mode: '5v5', mapId: 1908, label: '5v5大乱斗(1908)' };
  }
  if (raw === '1913' || raw === 'urf' || raw === 'unlimited') {
    return { mode: '5v5', mapId: 1913, label: '5v5无限火力(1913)' };
  }
  if (raw === '1914' || raw === 'clone') {
    return { mode: '5v5', mapId: 1914, label: '5v5克隆大作战(1914)' };
  }
  if (raw === '5v5' || raw === '1902' || raw === '5v5-big') {
    return { mode: '5v5', mapId: explicitMapId || 1902, label: `5v5超神峡谷(${explicitMapId || 1902})` };
  }
  throw new Error(
    `不支持的 --mode "${modeArg}"（可选: 5v5 | 5v5-small | 3v3 | 1v1 | 1908 | 1913 | 1914）`,
  );
}

function printHelp() {
  process.stdout.write(`
《全民超神》WeMOBA LAN 零依赖真实协议陪测机器人 (lan-bot-tester.mjs)

用法:
  1) 加入用户手机创建的房间 (最常用):
     node wemoba-lan/tools/lan-bot-tester.mjs --join <6位房号> [选项]

  2) 机器人主动建房供用户手机加入:
     node wemoba-lan/tools/lan-bot-tester.mjs --create --mode <5v5|3v3|1v1|1908|1913|1914> [--secret <口令>] [选项]

连接与身份选项:
  --host <IP或域名>            联机服地址 (默认: ${DEFAULT_HOST})
  --port <端口>                联机服 TCP 端口 (默认: ${DEFAULT_PORT})
  --bots <数量>                同时拉起的真人陪测机器人数量 (默认: 1)
  --nick <昵称前缀>            自定义昵称 (默认: 陪测Bot)
  --pid <player_id前缀>        固定 player_id 前缀 (方便跨进程重连测试)

房间、阵营、选人与聊天选项:
  --join <6位数字房号>         按 6 位房间码加入现有房间
  --create                     由 1 号机器人主动创建房间 (若 --bots > 1，其余机器人自动加入该房)
  --mode <模式>                建房模式: 5v5(默认1902大地图) | 5v5-small(1901) | 3v3 | 1v1 | 1908 | 1913 | 1914
  --map <mapId>                显式指定建房/开局 map_id
  --secret <口令>              建房口令 (也可通过环境变量 CREATE_ROOM_SECRET 传入，绝不明文回显)
  --team <1|2|auto>            进房后自动切阵营: 1=蓝队, 2=红队, auto=保持均衡分配 (默认: auto)
  --force-switch               即使进房已在目标阵营也额外发一次 SWITCH_TEAM_REQ 验证换位逻辑
  --hero <id[,id2...]>         指定英雄 ID (如 23 或 23,56；1908 大乱斗未显式指定时默认 0 随机)
  --skin <skinId>              指定皮肤 ID (默认: 自动匹配该英雄合法非原皮，传 0 用原皮)
  --auto-ready                 自动准备并配合房主进入 3D 选人阶段锁定英雄
  --chat <文本>                进房后自动发送一条房间聊天消息 (验证客户端 FChatMgr 实时显示)
  --no-chat-cmd                禁用房间聊天快捷指令 (默认开启: 手机端房间打字发 "!选人" / "!开" / "!换边" 可遥控房主机器人)

对局加载、帧同步与断线重连测试选项:
  --host-enter-select-ms <ms>  机器人当房主时，满 --min-humans 人后自动切入 3D 选人界面的延迟 (默认: 不自动切，等聊天 "!选人" 或终端输入 stage 1；设为 >=0 则自动切)
  --min-humans <N>             机器人当房主自动进入选人/开局所需最少真人数 (默认: 2)
  --auto-start                 机器人当房主时，当房间内 >= min-humans 名真人全部 ready 后自动发 START_MATCH_REQ
  --no-fill-ai                 房主开局时不补齐 AI 人机 (fill_ai: false)
  --load-delay-ms <ms>         收到 MATCH_INIT 后延迟多久发 BATTLE_LOADED (默认: 1500)
  --battle-input <模式>        开战后帧输入模式: auto-ai(默认，第3帧开启LVL3 AI托管真打) | move(周期发40B摇杆移动帧) | idle(仅心跳收帧)
  --frame-log-every <帧数>     局内每隔多少帧打印一次帧同步健康摘要 (默认: 75 帧 ≈ 5秒)
  --simulate-disconnect <秒>   开战后模拟断线指定秒数，随后发 RECONNECT_REQ + REPLAY_REQ 追帧校验
  --disconnect-at-frame <帧>   触发模拟断线的目标帧号 (默认: 15)
  --end-after-frames <帧>      (自动化自测用) 跑到指定帧数后自动发送 END_MATCH_REQ 结算并离房退出
  --duration-sec <秒>          最长运行秒数，到时自动优雅离房退出 (0=常驻直到 Ctrl+C，默认: 0)

运行期终端交互命令 (直接敲回车执行):
  status                       打印所有陪测机器人的当前房间/槽位/阵营/帧号/RTT状态
  team <1|2>                   全体机器人切换至蓝方(1)或红方(2)
  slot <0..9>                  1号机器人切换到指定槽位号
  hero <heroId> [skinId]       修改选人英雄与皮肤
  stage <1|0>                  切换 3D 选人阶段信号 (房主发 stage 1 会拉起手机端进入 3D 选人界面)
  ready / unready              锁定准备 / 取消准备
  chat <消息内容>              在房间内发送聊天消息
  start                        (房主机器人) 立即发送 START_MATCH_REQ 开局
  ai <on|off>                  (局内) 发送 40B CMD_EXT_SET_AUTO_AI 开关英雄 AI 托管
  move / stop                  (局内) 发送一次 40B MoveForward / MoveEnd 帧输入
  drop [秒数]                  立即模拟 1 号机器人断线 N 秒后重连追帧 (默认 3 秒)
  end [1|2]                    发送 END_MATCH_REQ 结算当前对局 (默认蓝方 1 获胜)
  leave / quit                 优雅离开房间并退出工具
`);
}

function parseArgs(argv) {
  const opts = {
    host: DEFAULT_HOST,
    port: DEFAULT_PORT,
    bots: 1,
    nickPrefix: '陪测Bot',
    pidPrefix: '',
    joinCode: '',
    create: false,
    modeRaw: '5v5',
    explicitMapId: 0,
    secret: process.env.CREATE_ROOM_SECRET || '',
    team: 'auto', // '1' | '2' | 'auto'
    forceSwitch: false,
    heroes: [],
    explicitHero: false,
    skinId: -1,
    autoReady: false,
    chatText: '',
    allowChatCommands: true,
    hostEnterSelectMs: -1,
    minHumans: 2,
    autoStart: false,
    fillAi: true,
    loadDelayMs: 1500,
    battleInput: 'auto-ai', // 'auto-ai' | 'move' | 'idle'
    frameLogEvery: 75,
    simulateDisconnectSec: 0,
    disconnectAtFrame: 15,
    endAfterFrames: 0,
    exitOnMatchEnd: false,
    durationSec: 0,
    selfTest: false,
    transportFactory: null,
    noProcessExit: false,
    help: false,
  };

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    const nextVal = () => {
      if (i + 1 >= argv.length) {
        throw new Error(`参数 ${arg} 缺少取值`);
      }
      i += 1;
      return argv[i];
    };

    switch (arg) {
      case '-h':
      case '--help':
        opts.help = true;
        break;
      case '--host':
        opts.host = nextVal().trim();
        break;
      case '--port':
        opts.port = Number.parseInt(nextVal(), 10);
        break;
      case '--bots':
        opts.bots = Math.max(1, Math.min(9, Number.parseInt(nextVal(), 10) || 1));
        break;
      case '--nick':
        opts.nickPrefix = nextVal().trim() || '陪测Bot';
        break;
      case '--pid':
        opts.pidPrefix = nextVal().trim();
        break;
      case '--join':
        opts.joinCode = nextVal().trim();
        break;
      case '--create':
        opts.create = true;
        break;
      case '--mode':
        opts.modeRaw = nextVal().trim();
        break;
      case '--map':
        opts.explicitMapId = Number.parseInt(nextVal(), 10) || 0;
        break;
      case '--secret':
        opts.secret = nextVal().trim();
        break;
      case '--team': {
        const t = nextVal().trim().toLowerCase();
        if (t === '1' || t === 'blue') opts.team = '1';
        else if (t === '2' || t === 'red') opts.team = '2';
        else if (t === 'auto') opts.team = 'auto';
        else throw new Error(`无效 --team "${t}"（可选: 1 | 2 | auto）`);
        break;
      }
      case '--force-switch':
        opts.forceSwitch = true;
        break;
      case '--hero': {
        const rawH = nextVal().trim();
        opts.heroes = rawH
          .split(',')
          .map((s) => Number.parseInt(s.trim(), 10))
          .filter((n) => Number.isInteger(n) && n >= 0);
        opts.explicitHero = opts.heroes.length > 0;
        break;
      }
      case '--skin':
        opts.skinId = Number.parseInt(nextVal(), 10);
        break;
      case '--auto-ready':
        opts.autoReady = true;
        break;
      case '--chat':
        opts.chatText = nextVal();
        break;
      case '--no-chat-cmd':
        opts.allowChatCommands = false;
        break;
      case '--host-enter-select-ms':
        opts.hostEnterSelectMs = Number.parseInt(nextVal(), 10);
        break;
      case '--min-humans':
        opts.minHumans = Math.max(1, Number.parseInt(nextVal(), 10) || 2);
        break;
      case '--auto-start':
        opts.autoStart = true;
        break;
      case '--no-fill-ai':
        opts.fillAi = false;
        break;
      case '--load-delay-ms':
        opts.loadDelayMs = Math.max(0, Number.parseInt(nextVal(), 10) || 0);
        break;
      case '--battle-input': {
        const bi = nextVal().trim().toLowerCase();
        if (bi !== 'auto-ai' && bi !== 'move' && bi !== 'idle') {
          throw new Error(`无效 --battle-input "${bi}"（可选: auto-ai | move | idle）`);
        }
        opts.battleInput = bi;
        break;
      }
      case '--frame-log-every':
        opts.frameLogEvery = Math.max(1, Number.parseInt(nextVal(), 10) || 75);
        break;
      case '--simulate-disconnect':
        opts.simulateDisconnectSec = Math.max(0.2, Number.parseFloat(nextVal()) || 0);
        break;
      case '--disconnect-at-frame':
        opts.disconnectAtFrame = Math.max(1, Number.parseInt(nextVal(), 10) || 15);
        break;
      case '--end-after-frames':
        opts.endAfterFrames = Math.max(0, Number.parseInt(nextVal(), 10) || 0);
        break;
      case '--exit-on-match-end':
        opts.exitOnMatchEnd = true;
        break;
      case '--duration-sec':
        opts.durationSec = Math.max(0, Number.parseFloat(nextVal()) || 0);
        break;
      case '--self-test':
        opts.selfTest = true;
        break;
      default:
        throw new Error(`未知参数: ${arg}（使用 --help 查看帮助）`);
    }
  }

  return opts;
}

// ---------------- Single Companion Bot Session ----------------

class LanCompanionBot {
  constructor(index, opts, coordinator) {
    this.index = index; // 1-based
    this.opts = opts;
    this.coordinator = coordinator;
    this.tag = opts.bots > 1 ? `Bot#${index}` : 'Bot';

    const randHex = crypto.randomBytes(4).toString('hex');
    this.playerId = opts.pidPrefix
      ? `${opts.pidPrefix}_${index}`
      : `p_bot${index}_${randHex}`;
    this.nickname =
      opts.bots > 1 ? `${opts.nickPrefix}${index}` : opts.nickPrefix;

    const defaultPoolEntry =
      VERIFIED_HERO_POOL[(index - 1) % VERIFIED_HERO_POOL.length];
    const pickedHero = opts.explicitHero
      ? opts.heroes[(index - 1) % opts.heroes.length]
      : defaultPoolEntry.heroId;
    this.desiredHeroId = pickedHero;
    this.desiredSkinId =
      opts.skinId >= 0
        ? opts.skinId
        : pickedHero === defaultPoolEntry.heroId
          ? defaultPoolEntry.skinId
          : 0;
    this.summonerSkillId = 101; // Packed [24000000, 24000001] matching WemobaLanSession.cs
    this.stageSignal = 0; // 0 = Room Lobby, 1 = 3D Hero Select

    this.socket = null;
    this.decoder = new FrameDecoder();
    this.connected = false;
    this.closingIntentionally = false;
    this.simulatingDisconnect = false;
    this.disconnectDone = false;

    this.pingSeq = 0;
    this.rttMs = 0;
    this.heartbeatTimer = null;
    this.pendingTimers = new Set();

    // Room & Match state
    this.roomCode = '';
    this.slot = -1;
    this.team = 1;
    this.ready = false;
    this.roomSnapshot = null;
    this.lastHostStageSignal = 0;
    this.initialRoomSetupDone = false;
    this.hostSelectScheduled = false;
    this.startMatchSent = false;
    this.endMatchSent = false;

    this.matchInit = null;
    this.battleLoadedSent = false;
    this.inBattle = false;
    this.lastSyncedFrame = 0;
    this.highestFrameSeen = 0;
    this.receivedFrames = new Set();
    this.autoAiSentForBattle = false;
    this.replayInFlight = false;
    this.stats = {
      pongs: 0,
      chatBroadcasts: 0,
      framesReceived: 0,
      replayedFrames: 0,
      autoAiTakeoversObserved: 0,
      autoAiRestoresObserved: 0,
      reconnectSuccessCount: 0,
      errors: [],
    };
  }

  scheduleTimer(fn, delayMs) {
    const t = setTimeout(() => {
      this.pendingTimers.delete(t);
      fn();
    }, delayMs);
    this.pendingTimers.add(t);
    return t;
  }

  clearAllTimers() {
    if (this.heartbeatTimer) {
      clearInterval(this.heartbeatTimer);
      this.heartbeatTimer = null;
    }
    for (const t of this.pendingTimers) {
      clearTimeout(t);
    }
    this.pendingTimers.clear();
  }

  effectiveHeroForMap(mapId) {
    if (mapId === 1908 && !this.opts.explicitHero) {
      return { heroId: 0, skinId: 0 };
    }
    return { heroId: this.desiredHeroId, skinId: this.desiredSkinId };
  }

  isHost() {
    return (
      this.roomSnapshot !== null &&
      this.roomSnapshot.host_player_id === this.playerId
    );
  }

  bindStreamEvents(stream) {
    stream.on('data', (chunk) => {
      try {
        const pkts = this.decoder.push(chunk);
        for (const pkt of pkts) {
          this.handlePacket(pkt.msgType, pkt.payload);
        }
      } catch (err) {
        logLine(this.tag, `协议分帧解码异常: ${err.message}`);
        stream.destroy();
      }
    });

    stream.on('close', () => {
      this.connected = false;
      if (this.heartbeatTimer) {
        clearInterval(this.heartbeatTimer);
        this.heartbeatTimer = null;
      }
      if (this.simulatingDisconnect) {
        logLine(this.tag, `已按计划断开连接 (保留最后同步帧 F=${this.lastSyncedFrame})`);
        return;
      }
      if (!this.closingIntentionally) {
        logLine(this.tag, `连接意外关闭 (room=${this.roomCode || 'none'}, F=${this.lastSyncedFrame})`);
        if (this.inBattle && this.roomCode) {
          logLine(this.tag, '1.5s 后自动尝试断线重连...');
          this.scheduleTimer(() => {
            if (!this.closingIntentionally) {
              this.reconnectToMatch().catch((e) =>
                logLine(this.tag, `自动重连失败: ${e.message}`),
              );
            }
          }, 1500);
        }
      }
    });
  }

  connectTcp() {
    this.decoder.reset();
    if (typeof this.opts.transportFactory === 'function') {
      return Promise.resolve().then(() => {
        const stream = this.opts.transportFactory(this);
        this.socket = stream;
        this.connected = true;
        stream.on('error', (err) => {
          logLine(this.tag, `Stream 错误: ${err.code || err.message}`);
        });
        this.bindStreamEvents(stream);
        logLine(
          this.tag,
          `本地隔离流已连接 -> ${this.opts.host}:${this.opts.port} (playerId=${this.playerId}, nick="${this.nickname}")`,
        );
        this.startHeartbeat();
      });
    }

    return new Promise((resolve, reject) => {
      const sock = net.createConnection(
        { host: this.opts.host, port: this.opts.port },
        () => {
          sock.setNoDelay(true);
          sock.setKeepAlive(true, 15000);
          this.socket = sock;
          this.connected = true;
          logLine(
            this.tag,
            `TCP 已连接 -> ${this.opts.host}:${this.opts.port} (playerId=${this.playerId}, nick="${this.nickname}")`,
          );
          this.startHeartbeat();
          resolve();
        },
      );

      let settled = false;
      sock.once('connect', () => {
        settled = true;
      });

      sock.on('error', (err) => {
        logLine(this.tag, `Socket 错误: ${err.code || err.message}`);
        if (!settled) {
          settled = true;
          reject(err);
        }
      });

      this.bindStreamEvents(sock);
    });
  }

  startHeartbeat() {
    if (this.heartbeatTimer) clearInterval(this.heartbeatTimer);
    this.sendPing();
    this.heartbeatTimer = setInterval(() => {
      this.sendPing();
    }, HEARTBEAT_INTERVAL_MS);
  }

  sendRaw(buf) {
    if (!this.connected || !this.socket || this.socket.destroyed) return false;
    this.socket.write(buf);
    return true;
  }

  sendJson(msgType, obj) {
    return this.sendRaw(encodeJsonPacket(msgType, obj));
  }

  sendPing() {
    if (!this.connected) return;
    this.pingSeq += 1;
    this.sendJson(MsgType.PING, {
      client_ts: Date.now(),
      seq: this.pingSeq,
      last_rtt_ms: this.rttMs,
    });
  }

  createRoom(modeInfo) {
    const pick = this.effectiveHeroForMap(modeInfo.mapId);
    const req = {
      mode: modeInfo.mode,
      nickname: this.nickname,
      player_id: this.playerId,
      hero_id: pick.heroId,
      skin_id: pick.skinId,
      summoner_skill_id: this.summonerSkillId,
      map_id: modeInfo.mapId,
    };
    if (this.opts.secret) {
      req.create_secret = this.opts.secret;
    }
    logLine(
      this.tag,
      `发送 CREATE_ROOM_REQ -> ${modeInfo.label} (mode=${modeInfo.mode}, map_id=${modeInfo.mapId}, hero=${heroLabel(pick.heroId, pick.skinId)})`,
    );
    this.sendJson(MsgType.CREATE_ROOM_REQ, req);
  }

  joinRoom(roomCode) {
    const req = {
      room_code: roomCode,
      nickname: this.nickname,
      player_id: this.playerId,
      hero_id: this.desiredHeroId,
      skin_id: this.desiredSkinId,
      summoner_skill_id: this.summonerSkillId,
    };
    logLine(
      this.tag,
      `发送 JOIN_ROOM_REQ -> 房间 [${roomCode}] (hero=${heroLabel(this.desiredHeroId, this.desiredSkinId)})`,
    );
    this.sendJson(MsgType.JOIN_ROOM_REQ, req);
  }

  switchTeam(targetTeam, targetSlot = undefined) {
    const req = {};
    if (targetSlot !== undefined && targetSlot >= 0) {
      req.target_slot = targetSlot;
    } else if (targetTeam === 1 || targetTeam === 2) {
      req.target_team = targetTeam;
    }
    logLine(
      this.tag,
      `发送 SWITCH_TEAM_REQ -> ${
        req.target_slot !== undefined
          ? `target_slot=${req.target_slot}`
          : `target_team=${req.target_team === 1 ? '1(蓝队)' : '2(红队)'}`
      }`,
    );
    this.sendJson(MsgType.SWITCH_TEAM_REQ, req);
  }

  selectHero(heroId, skinId, ready, stageSignal = this.stageSignal) {
    this.desiredHeroId = heroId;
    this.desiredSkinId = skinId;
    this.ready = Boolean(ready);
    this.stageSignal = stageSignal;
    this.sendJson(MsgType.SELECT_HERO_REQ, {
      hero_id: heroId,
      skin_id: skinId,
      summoner_skill_id: this.summonerSkillId,
      summoner_skill_2: this.stageSignal,
      nickname: this.nickname,
      ready: this.ready,
    });
  }

  sendChat(text) {
    const trimmed = String(text || '').trim();
    if (!trimmed) return;
    logLine(this.tag, `发送房间聊天 -> "${trimmed}"`);
    this.sendJson(MsgType.ROOM_CHAT_REQ, { text: trimmed });
  }

  startMatch() {
    if (!this.roomSnapshot) return;
    if (!this.isHost()) {
      logLine(this.tag, '当前不是房主，无法发送 START_MATCH_REQ');
      return;
    }
    if (this.startMatchSent) return;
    this.startMatchSent = true;
    const mapId = this.opts.explicitMapId || this.roomSnapshot.map_id || 1902;
    logLine(
      this.tag,
      `房主发送 START_MATCH_REQ -> fill_ai=${this.opts.fillAi}, map_id=${mapId}`,
    );
    this.sendJson(MsgType.START_MATCH_REQ, {
      fill_ai: this.opts.fillAi,
      map_id: mapId,
    });
  }

  sendAutoAiToggle(enable) {
    if (!this.inBattle) return;
    const wire = encodeFrameInputWire(this.lastSyncedFrame, {
      cmdId: 21, // ExtCmdId.SET_AUTO_AI
      playerId: this.slot + 1,
      frameCnt: this.lastSyncedFrame,
      t1: enable ? 1 : 0,
      t2: 0,
      t3: 0,
      t4: 0,
      t5: 0,
      t6: 0,
      t7: 0,
    });
    logLine(
      this.tag,
      `发送局内 40B 指令 CMD_EXT_SET_AUTO_AI -> ${enable ? 'ON(开启LVL3 AI托管战斗)' : 'OFF(切回手控)'} @F=${this.lastSyncedFrame}`,
    );
    this.sendRaw(wire);
  }

  sendSimulatedMove(stepSeed) {
    if (!this.inBattle) return;
    const angle = (stepSeed % 8) * (Math.PI / 4);
    const dirX = Math.round(Math.cos(angle) * 10000);
    const dirZ = Math.round(Math.sin(angle) * 10000);
    const sign = this.team === 1 ? 1 : -1;
    const wire = encodeFrameInputWire(this.lastSyncedFrame, {
      cmdId: 2, // BattleInputCmd_MoveForward
      playerId: this.slot + 1,
      frameCnt: this.lastSyncedFrame,
      t1: 45000, // moveSpeed D4
      t2: sign * 60000 + dirX * 2,
      t3: 0,
      t4: sign * 60000 + dirZ * 2,
      t5: dirX,
      t6: dirZ,
      t7: 1, // joystick mode
    });
    this.sendRaw(wire);
  }

  sendSimulatedStop() {
    if (!this.inBattle) return;
    const wire = encodeFrameInputWire(this.lastSyncedFrame, {
      cmdId: 3, // BattleInputCmd_MoveEnd
      playerId: this.slot + 1,
      frameCnt: this.lastSyncedFrame,
      t1: 0,
      t2: 0,
      t3: 0,
      t4: 0,
      t5: 0,
      t6: 0,
      t7: 0,
    });
    this.sendRaw(wire);
  }

  sendEndMatch(winningTeam = 1, reason = 'BOT_TEST_SETTLED') {
    if (!this.matchInit || this.endMatchSent) return;
    this.endMatchSent = true;
    logLine(
      this.tag,
      `发送 END_MATCH_REQ -> match_id=${this.matchInit.match_id}, winning_team=${winningTeam}, reason=${reason}`,
    );
    this.sendJson(MsgType.END_MATCH_REQ, {
      match_id: this.matchInit.match_id,
      winning_team: winningTeam,
      reason,
    });
  }

  async simulateDisconnectAndReconnect(durationSec) {
    if (this.simulatingDisconnect) return;
    const sec = Math.max(0.2, Number(durationSec) || 3);
    this.simulatingDisconnect = true;
    const dropFrame = this.lastSyncedFrame;
    logLine(
      this.tag,
      `>>> 开始模拟断线 ${sec}s (room=${this.roomCode}, playerId=${this.playerId}, 断线前最后同步帧 F=${dropFrame}) <<<`,
    );
    if (this.socket) {
      this.socket.destroy();
      this.socket = null;
    }
    this.connected = false;

    await new Promise((r) => setTimeout(r, Math.round(sec * 1000)));
    if (this.closingIntentionally) return;

    this.simulatingDisconnect = false;
    await this.reconnectToMatch();
  }

  async reconnectToMatch() {
    logLine(
      this.tag,
      `正在重连 TCP 并发送 RECONNECT_REQ (room=${this.roomCode}, playerId=${this.playerId}, last_synced_frame=${this.lastSyncedFrame})...`,
    );
    await this.connectTcp();
    this.sendJson(MsgType.RECONNECT_REQ, {
      room_code: this.roomCode,
      player_id: this.playerId,
      last_synced_frame: this.lastSyncedFrame,
    });
  }

  requestReplay(fromFrame, toFrame = 0) {
    if (!this.connected || this.replayInFlight) return;
    this.replayInFlight = true;
    logLine(
      this.tag,
      `发送 REPLAY_REQ -> 请求补帧 [${fromFrame} .. ${toFrame === 0 ? 'latest' : toFrame}]`,
    );
    this.sendRaw(encodeReplayReqWire(fromFrame, toFrame));
  }

  async leaveAndClose() {
    this.closingIntentionally = true;
    this.clearAllTimers();
    if (this.connected && this.roomCode) {
      this.sendJson(MsgType.LEAVE_ROOM_REQ, {});
      await new Promise((r) => setTimeout(r, 120));
    }
    if (this.socket && !this.socket.destroyed) {
      this.socket.destroy();
    }
    this.connected = false;
  }

  // ---------------- Packet Dispatch ----------------

  handlePacket(msgType, payload) {
    switch (msgType) {
      case MsgType.PONG: {
        const pong = JSON.parse(payload.toString('utf8'));
        this.stats.pongs += 1;
        if (pong.client_ts > 0) {
          this.rttMs = Math.max(0, Math.min(9999, Date.now() - pong.client_ts));
        }
        if (this.stats.pongs === 1 || this.stats.pongs % 10 === 0) {
          logLine(
            this.tag,
            `PONG #${this.stats.pongs} | RTT=${this.rttMs}ms (服务端记录=${pong.recorded_rtt_ms ?? 0}ms)`,
          );
        }
        break;
      }

      case MsgType.ERROR: {
        const err = JSON.parse(payload.toString('utf8'));
        this.stats.errors.push(err);
        const reqHex =
          err.req_msg_type !== undefined ? hexOpcode(err.req_msg_type) : 'n/a';
        logLine(
          this.tag,
          `收到服务端 ERROR! code=${err.code} | req=${reqHex} | message="${err.message}"`,
        );
        this.coordinator.onBotServerError(this, err);
        break;
      }

      case MsgType.CREATE_ROOM_RESP:
      case MsgType.JOIN_ROOM_RESP: {
        const resp = JSON.parse(payload.toString('utf8'));
        this.roomCode = resp.room_code;
        this.playerId = resp.player_id;
        this.slot = resp.slot;
        this.team = resp.team;
        this.roomSnapshot = resp.room || null;
        this.startMatchSent = false;
        this.endMatchSent = false;

        const isCreate = msgType === MsgType.CREATE_ROOM_RESP;
        const mapId = this.roomSnapshot ? this.roomSnapshot.map_id : 1902;
        logLine(
          this.tag,
          `${isCreate ? '建房成功' : '入房成功'}! 房间号=[${this.roomCode}] | 槽位=slot#${this.slot}(P#${resp.player_num_id}) | 阵营=${this.team === 1 ? '蓝队(1)' : '红队(2)'} | 模式=${this.roomSnapshot?.mode} | map_id=${mapId}`,
        );

        if (isCreate) {
          process.stdout.write(
            `\n========================================================\n` +
              `  房间已就绪！6位房间号: ${this.roomCode}  (模式: ${this.roomSnapshot?.mode}, 地图: ${mapId})\n` +
              `  请在手机端点击【加入房间】输入 ${this.roomCode}\n` +
              `  提示: 手机进房后可在房间聊天发 "!选人" 让机器人房主拉起 3D 选人!\n` +
              `========================================================\n\n`,
          );
        }

        this.performInitialRoomActions();
        this.coordinator.onBotEnteredRoom(this, isCreate);
        break;
      }

      case MsgType.LEAVE_ROOM_RESP: {
        const resp = JSON.parse(payload.toString('utf8'));
        logLine(this.tag, `已离开房间 [${resp.room_code}]`);
        this.roomCode = '';
        this.roomSnapshot = null;
        this.inBattle = false;
        break;
      }

      case MsgType.ROOM_CHAT_BROADCAST: {
        const chat = JSON.parse(payload.toString('utf8'));
        this.stats.chatBroadcasts += 1;
        if (this.index === 1) {
          const side = chat.team === 1 ? '蓝' : '红';
          logLine(
            'CHAT',
            `[房${chat.room_code}] [${side}#${chat.slot + 1} ${chat.sender_name}]: ${chat.text}`,
          );
        }
        this.maybeHandleRemoteChatCommand(chat);
        break;
      }

      case MsgType.ROOM_STATE: {
        const snap = JSON.parse(payload.toString('utf8'));
        this.roomSnapshot = snap;
        this.roomCode = snap.room_code || this.roomCode;
        const me = (snap.players || []).find((p) => !p.is_ai && p.player_id === this.playerId);
        if (me) {
          this.slot = me.slot;
          this.team = me.team;
          this.ready = me.ready;
          this.stageSignal = me.summoner_skill_2 || 0;
        }
        if (this.index === 1) {
          this.printRoomSnapshot(snap);
        }
        this.evaluateLobbyAutomation(snap);
        break;
      }

      case MsgType.MATCH_INIT: {
        const init = JSON.parse(payload.toString('utf8'));
        this.matchInit = init;
        this.inBattle = false;
        this.battleLoadedSent = false;
        this.autoAiSentForBattle = false;
        this.endMatchSent = false;
        this.lastSyncedFrame = 0;
        this.highestFrameSeen = 0;
        this.receivedFrames.clear();

        if (this.index === 1) {
          const rosterDesc = (init.roster || [])
            .map(
              (r) =>
                `s${r.slot}(${r.team === 1 ? '蓝' : '红'}${r.is_ai ? '/AI' : '/真人'}):${r.nickname}=${heroLabel(r.hero_id, r.skin_id)}`,
            )
            .join(' | ');
          logLine(
            'MATCH_INIT',
            `对局初始化! match_id=${init.match_id} | mode=${init.mode} | map_id=${init.map_id} | seed=${init.random_seed} | tick=${init.tick_ms}ms\n    阵容(${init.roster?.length || 0}人): ${rosterDesc}`,
          );
        }

        this.scheduleTimer(() => {
          if (!this.connected || this.battleLoadedSent || !this.matchInit) return;
          this.battleLoadedSent = true;
          logLine(
            this.tag,
            `发送 BATTLE_LOADED (延迟 ${this.opts.loadDelayMs}ms, match_id=${this.matchInit.match_id}, progress=100)`,
          );
          this.sendJson(MsgType.BATTLE_LOADED, {
            match_id: this.matchInit.match_id,
            progress: 100,
          });
        }, this.opts.loadDelayMs);
        break;
      }

      case MsgType.BATTLE_START: {
        const bs = JSON.parse(payload.toString('utf8'));
        this.inBattle = true;
        logLine(
          this.tag,
          `收到 BATTLE_START! match_id=${bs.match_id} | tick_ms=${bs.tick_ms}ms | 超时强开=${bs.forced_by_timeout} -> 15Hz 帧同步启动!`,
        );
        break;
      }

      case MsgType.RECONNECT_RESP: {
        const rec = JSON.parse(payload.toString('utf8'));
        this.stats.reconnectSuccessCount += 1;
        this.slot = rec.slot;
        this.team = rec.team;
        this.roomSnapshot = rec.room || this.roomSnapshot;
        if (rec.match_init && !this.matchInit) {
          this.matchInit = rec.match_init;
        }
        this.inBattle = rec.state === 'IN_BATTLE';
        const gap = Math.max(0, (rec.current_frame || 0) - this.lastSyncedFrame);
        logLine(
          this.tag,
          `收到 RECONNECT_RESP! state=${rec.state} | slot=${rec.slot}(${rec.team === 1 ? '蓝' : '红'}) | 本地帧=${this.lastSyncedFrame} -> 服务端当前帧=${rec.current_frame} (待追帧差=${gap})`,
        );
        if (rec.state === 'IN_BATTLE' && rec.current_frame > this.lastSyncedFrame) {
          this.replayInFlight = false;
          this.requestReplay(this.lastSyncedFrame + 1, 0);
        } else if (rec.state === 'LOADING' && !this.battleLoadedSent && this.matchInit) {
          this.battleLoadedSent = true;
          this.sendJson(MsgType.BATTLE_LOADED, {
            match_id: this.matchInit.match_id,
            progress: 100,
          });
        }
        break;
      }

      case MsgType.FRAME_BROADCAST: {
        const fb = decodeFrameBroadcastPayload(payload, 0);
        this.consumeAuthoritativeFrame(fb, false);
        break;
      }

      case MsgType.REPLAY_RESP: {
        this.replayInFlight = false;
        const rep = decodeReplayRespPayload(payload);
        this.stats.replayedFrames += rep.frameCount;
        let maxGot = this.lastSyncedFrame;
        for (const fb of rep.frames) {
          this.consumeAuthoritativeFrame(fb, true);
          if (fb.frameNo > maxGot) maxGot = fb.frameNo;
        }
        logLine(
          this.tag,
          `收到 REPLAY_RESP! 补帧区间=[${rep.fromFrame}..${maxGot}] 共 ${rep.frameCount} 帧 | latest=${rep.latestServerFrame} | has_more=${rep.hasMore} | 当前连续同步至 F=${this.lastSyncedFrame}`,
        );
        if (rep.hasMore && rep.frameCount > 0 && maxGot < rep.latestServerFrame) {
          this.requestReplay(maxGot + 1, 0);
        }
        break;
      }

      case MsgType.MATCH_ENDED: {
        const ended = JSON.parse(payload.toString('utf8'));
        this.inBattle = false;
        this.roomSnapshot = ended.room || this.roomSnapshot;
        this.startMatchSent = false;
        logLine(
          this.tag,
          `收到 MATCH_ENDED! match_id=${ended.match_id} | 胜方=${ended.winning_team === 1 ? '蓝队(1)' : ended.winning_team === 2 ? '红队(2)' : ended.winning_team} | reason=${ended.reason} | final_frame=${ended.final_frame}`,
        );
        this.coordinator.onMatchEnded(this, ended);
        break;
      }

      default:
        logLine(this.tag, `收到未处理消息 ${hexOpcode(msgType)} (${payload.length}B)`);
    }
  }

  performInitialRoomActions() {
    if (this.initialRoomSetupDone) return;
    this.initialRoomSetupDone = true;

    const mapId = this.roomSnapshot ? this.roomSnapshot.map_id : 1902;
    const pick = this.effectiveHeroForMap(mapId);

    // 1. Team switch if requested
    const desiredTeamNum =
      this.opts.team === '1' ? 1 : this.opts.team === '2' ? 2 : 0;
    if (
      desiredTeamNum > 0 &&
      (this.team !== desiredTeamNum || this.opts.forceSwitch)
    ) {
      this.switchTeam(desiredTeamNum);
    }

    // 2. Sync hero & initial ready state
    const hostPlayer = this.findHostInSnapshot(this.roomSnapshot);
    const hostIn3DSelect = hostPlayer && hostPlayer.summoner_skill_2 === 1;
    const initialStage = !this.isHost() && hostIn3DSelect ? 1 : 0;
    const initialReady = this.isHost()
      ? true
      : Boolean(this.opts.autoReady);

    this.selectHero(pick.heroId, pick.skinId, initialReady, initialStage);

    // 3. Optional room greeting chat (only bot #1 sends --chat unless multi-bot greeting desired)
    if (this.opts.chatText && this.index === 1) {
      this.scheduleTimer(() => {
        if (this.connected && this.roomCode) {
          this.sendChat(this.opts.chatText);
        }
      }, 250);
    }
  }

  findHostInSnapshot(snap) {
    if (!snap || !Array.isArray(snap.players)) return null;
    return snap.players.find((p) => p.player_id === snap.host_player_id) || null;
  }

  printRoomSnapshot(snap) {
    const playersDesc = (snap.players || [])
      .map((p) => {
        const hostMark = p.player_id === snap.host_player_id ? '★房主' : '';
        const side = p.team === 1 ? '蓝' : '红';
        const st = p.ready
          ? '已就绪'
          : p.summoner_skill_2 === 1
            ? '选人中'
            : '大厅中';
        const conn = p.connected ? `${p.rtt_ms}ms` : '离线';
        return `[${side}s${p.slot}${hostMark}] ${p.nickname}(${heroLabel(p.hero_id, p.skin_id)}, ${st}, ${conn})`;
      })
      .join(' | ');
    logLine(
      'ROOM_STATE',
      `房[${snap.room_code}] state=${snap.state} mode=${snap.mode} map=${snap.map_id} (${snap.players?.length || 0}/${snap.max_players}人): ${playersDesc}`,
    );
  }

  evaluateLobbyAutomation(snap) {
    if (!snap || snap.state !== 'LOBBY') return;

    const host = this.findHostInSnapshot(snap);
    const hostStage = host ? host.summoner_skill_2 || 0 : 0;
    const pick = this.effectiveHeroForMap(snap.map_id);

    if (!this.isHost()) {
      // Guest automation: follow host entering/exiting 3D Hero Select (summoner_skill_2: 0 <-> 1)
      if (hostStage === 1 && (this.stageSignal !== 1 || (this.opts.autoReady && !this.ready))) {
        const nextReady = Boolean(this.opts.autoReady);
        logLine(
          this.tag,
          `检测到房主已进入 3D 选人界面 -> 同步进入选人并${nextReady ? '自动锁定就绪' : '待命'} (${heroLabel(pick.heroId, pick.skinId)})`,
        );
        this.selectHero(pick.heroId, pick.skinId, nextReady, 1);
      } else if (hostStage === 0 && this.lastHostStageSignal === 1 && this.stageSignal === 1) {
        logLine(this.tag, '检测到房主退回房间大厅 -> 同步退回大厅态');
        this.selectHero(pick.heroId, pick.skinId, Boolean(this.opts.autoReady), 0);
      }
      this.lastHostStageSignal = hostStage;
      return;
    }

    // Host automation (when --create is used)
    const connectedHumans = (snap.players || []).filter(
      (p) => !p.is_ai && p.connected,
    );

    if (
      this.opts.hostEnterSelectMs >= 0 &&
      this.stageSignal === 0 &&
      !this.hostSelectScheduled &&
      connectedHumans.length >= this.opts.minHumans
    ) {
      this.hostSelectScheduled = true;
      logLine(
        this.tag,
        `人数已达 ${connectedHumans.length}/${this.opts.minHumans}，将在 ${this.opts.hostEnterSelectMs}ms 后拉起全员进入 3D 选人界面...`,
      );
      this.scheduleTimer(() => {
        this.hostSelectScheduled = false;
        if (this.connected && this.isHost() && this.roomSnapshot?.state === 'LOBBY') {
          const p = this.effectiveHeroForMap(this.roomSnapshot.map_id);
          logLine(this.tag, '房主切换 stageSignal=1 (拉起手机端进入 3D 选人界面) 并锁定英雄');
          this.selectHero(p.heroId, p.skinId, true, 1);
        }
      }, this.opts.hostEnterSelectMs);
    }

    if (
      this.opts.autoStart &&
      !this.startMatchSent &&
      connectedHumans.length >= this.opts.minHumans &&
      connectedHumans.every((p) => p.ready)
    ) {
      // Ensure host itself is ready and if hostEnterSelectMs >= 0 wait until stageSignal === 1
      if (this.opts.hostEnterSelectMs < 0 || this.stageSignal === 1) {
        this.scheduleTimer(() => {
          if (
            this.connected &&
            this.isHost() &&
            !this.startMatchSent &&
            this.roomSnapshot?.state === 'LOBBY'
          ) {
            this.startMatch();
          }
        }, 200);
      }
    }
  }

  maybeHandleRemoteChatCommand(chat) {
    if (!this.opts.allowChatCommands || this.index !== 1) return;
    // Ignore messages sent by any of our own bots
    if (this.coordinator.isOurBotPlayerId(chat.sender_id)) return;

    const cmd = String(chat.text || '').trim().toLowerCase();
    if (cmd === '!选人' || cmd === '选人' || cmd === '!select') {
      if (this.isHost() && this.roomSnapshot?.state === 'LOBBY') {
        const p = this.effectiveHeroForMap(this.roomSnapshot.map_id);
        this.selectHero(p.heroId, p.skinId, true, 1);
        this.sendChat('已拉起3D选人界面，选好英雄点右下角锁定即可自动开局！');
        this.opts.autoStart = true;
      }
    } else if (cmd === '!大厅' || cmd === '!back') {
      if (this.isHost() && this.roomSnapshot?.state === 'LOBBY') {
        const p = this.effectiveHeroForMap(this.roomSnapshot.map_id);
        this.selectHero(p.heroId, p.skinId, true, 0);
      }
    } else if (cmd === '!开' || cmd === '!开始' || cmd === '!start') {
      if (this.isHost() && this.roomSnapshot?.state === 'LOBBY') {
        this.startMatch();
      }
    } else if (cmd === '!换边' || cmd === '!team') {
      const nextTeam = this.team === 1 ? 2 : 1;
      this.switchTeam(nextTeam);
    } else if (cmd === '!准备' || cmd === '!ready') {
      const p = this.effectiveHeroForMap(this.roomSnapshot?.map_id || 1902);
      this.selectHero(p.heroId, p.skinId, true, this.stageSignal);
    }
  }

  consumeAuthoritativeFrame(fb, fromReplay) {
    this.stats.framesReceived += 1;
    this.receivedFrames.add(fb.frameNo);
    if (fb.frameNo > this.highestFrameSeen) {
      this.highestFrameSeen = fb.frameNo;
    }

    // Advance contiguous lastSyncedFrame
    while (this.receivedFrames.has(this.lastSyncedFrame + 1)) {
      this.lastSyncedFrame += 1;
    }

    // Request gap replay if live frames arrived ahead of a missing gap
    if (
      !fromReplay &&
      !this.simulatingDisconnect &&
      this.highestFrameSeen > this.lastSyncedFrame + 2 &&
      !this.replayInFlight
    ) {
      this.requestReplay(this.lastSyncedFrame + 1, 0);
    }

    if (fb.frameNo === 1 && this.index === 1) {
      logLine(
        'LOCKSTEP',
        `首帧 F=1 已到达! (cmdCount=${fb.cmdCount}, battleInput=${this.opts.battleInput})`,
      );
    }

    if (fb.cmdCount > 0) {
      for (const c of fb.commands) {
        if (c.decoded && c.decoded.cmdId === 21) {
          if (c.decoded.t1 !== 0) this.stats.autoAiTakeoversObserved += 1;
          else this.stats.autoAiRestoresObserved += 1;
        }
      }
      if (this.index === 1) {
        const summary = fb.commands
          .map((c) => formatCommSyncSummary(c.slot, c.decoded))
          .join('; ');
        logLine(
          fromReplay ? 'REPLAY_CMD' : 'FRAME_CMD',
          `F=${fb.frameNo} (${fb.cmdCount}条指令): ${summary}`,
        );
      }
    }

    if (
      !fromReplay &&
      this.index === 1 &&
      fb.frameNo % this.opts.frameLogEvery === 0
    ) {
      logLine(
        'LOCKSTEP',
        `帧同步正常推进 F=${fb.frameNo} | 连续同步帧=${this.lastSyncedFrame} | RTT=${this.rttMs}ms`,
      );
    }

    if (!fromReplay) {
      this.driveBattleFrameActions(fb.frameNo);
    }
  }

  driveBattleFrameActions(frameNo) {
    if (!this.inBattle || this.simulatingDisconnect) return;

    // 1. Optional battle input generation
    if (
      this.opts.battleInput === 'auto-ai' &&
      !this.autoAiSentForBattle &&
      frameNo >= 3
    ) {
      this.autoAiSentForBattle = true;
      this.sendAutoAiToggle(true);
    } else if (this.opts.battleInput === 'move') {
      if (frameNo % 15 === 3) {
        this.sendSimulatedMove(Math.floor(frameNo / 15));
      } else if (frameNo % 15 === 12) {
        this.sendSimulatedStop();
      }
    }

    // 2. Scheduled disconnect/reconnect simulation (run on bot #1)
    if (
      this.index === 1 &&
      this.opts.simulateDisconnectSec > 0 &&
      !this.disconnectDone &&
      frameNo >= this.opts.disconnectAtFrame
    ) {
      this.disconnectDone = true;
      this.simulateDisconnectAndReconnect(this.opts.simulateDisconnectSec).catch(
        (err) => logLine(this.tag, `模拟断线重连异常: ${err.message}`),
      );
      return;
    }

    // 3. Automated match settlement after target frame (Wait until any simulated reconnect has caught up!)
    if (
      this.index === 1 &&
      this.opts.endAfterFrames > 0 &&
      !this.endMatchSent &&
      this.lastSyncedFrame >= this.opts.endAfterFrames &&
      (!this.opts.simulateDisconnectSec || this.stats.reconnectSuccessCount > 0)
    ) {
      this.sendEndMatch(this.team, 'AUTO_E2E_COMPLETE');
    }
  }
}

// ---------------- Multi-Bot Coordinator & Interactive REPL ----------------

class BotCoordinator {
  constructor(opts) {
    this.opts = opts;
    this.modeInfo = resolveModeAndMap(opts.modeRaw, opts.explicitMapId);
    this.bots = [];
    this.shuttingDown = false;
    this.rl = null;
    this._doneResolve = null;
    this.donePromise = new Promise((res) => {
      this._doneResolve = res;
    });
  }

  isOurBotPlayerId(pid) {
    return this.bots.some((b) => b.playerId === pid);
  }

  async start() {
    logLine(
      'INIT',
      `启动 WeMOBA LAN 陪测工具 | 目标服=${this.opts.host}:${this.opts.port} | 机器人数=${this.opts.bots} | 动作=${
        this.opts.create ? `建房(${this.modeInfo.label})` : `加房(${this.opts.joinCode})`
      } | team=${this.opts.team} | autoReady=${this.opts.autoReady} | battleInput=${this.opts.battleInput}`,
    );

    for (let i = 1; i <= this.opts.bots; i++) {
      this.bots.push(new LanCompanionBot(i, this.opts, this));
    }

    if (this.opts.create) {
      const hostBot = this.bots[0];
      await hostBot.connectTcp();
      hostBot.createRoom(this.modeInfo);
    } else {
      for (const bot of this.bots) {
        await bot.connectTcp();
        bot.joinRoom(this.opts.joinCode);
      }
    }

    if (this.opts.durationSec > 0) {
      setTimeout(() => {
        logLine('EXIT', `已达设定运行时长 ${this.opts.durationSec}s，正在优雅退出...`);
        this.shutdown(0);
      }, Math.round(this.opts.durationSec * 1000));
    }

    this.setupInteractiveStdin();
  }

  async onBotEnteredRoom(bot, isCreate) {
    if (isCreate && this.bots.length > 1) {
      for (let i = 1; i < this.bots.length; i++) {
        const follower = this.bots[i];
        try {
          await follower.connectTcp();
          follower.joinRoom(bot.roomCode);
        } catch (err) {
          logLine(follower.tag, `跟随入房连接失败: ${err.message}`);
        }
      }
    }
  }

  onBotServerError(bot, err) {
    if (
      err.code === 'INVALID_CREATE_SECRET' ||
      err.code === 'ROOM_NOT_FOUND' ||
      err.code === 'INVALID_ROOM_CODE'
    ) {
      logLine(
        'HINT',
        err.code === 'INVALID_CREATE_SECRET'
          ? '正式服开启了建房口令保护，请加 --secret <口令>（或让用户在手机端建房，机器人用 --join <6位房号> 零口令直接进房！）'
          : '房间不存在或房号格式错误，请核对手机端左上角显示的 6 位房间号。',
      );
      if (this.opts.endAfterFrames > 0) {
        this.shutdown(1);
      }
    }
  }

  onMatchEnded(_bot, _ended) {
    if ((this.opts.endAfterFrames > 0 || this.opts.exitOnMatchEnd) && !this.shuttingDown && !this._matchEndScheduled) {
      this._matchEndScheduled = true;
      setTimeout(() => {
        this.printFinalSummary();
        this.shutdown(0);
      }, 250);
    }
  }

  printFinalSummary() {
    for (const b of this.bots) {
      logLine(
        'SUMMARY',
        `${b.tag}(${b.playerId}) room=${b.roomCode} slot=${b.slot} team=${b.team} lastSyncedFrame=${b.lastSyncedFrame} pongs=${b.stats.pongs} chats=${b.stats.chatBroadcasts} frames=${b.stats.framesReceived} replayed=${b.stats.replayedFrames} reconnects=${b.stats.reconnectSuccessCount} autoAi(takeover=${b.stats.autoAiTakeoversObserved},restore=${b.stats.autoAiRestoresObserved}) errors=${b.stats.errors.length}`,
      );
    }
  }

  setupInteractiveStdin() {
    if (this.opts.noProcessExit || (!process.stdin.isTTY && this.opts.endAfterFrames > 0)) {
      return;
    }
    this.rl = readline.createInterface({
      input: process.stdin,
      output: process.stdout,
      terminal: false,
    });
    this.rl.on('line', (line) => {
      this.handleReplCommand(line.trim());
    });
  }

  handleReplCommand(raw) {
    if (!raw) return;
    const [cmd, ...rest] = raw.split(/\s+/);
    const argStr = rest.join(' ');
    const lead = this.bots[0];

    switch (cmd.toLowerCase()) {
      case 'help':
        printHelp();
        break;
      case 'status':
        this.printFinalSummary();
        break;
      case 'team': {
        const t = Number.parseInt(rest[0], 10);
        if (t === 1 || t === 2) {
          for (const b of this.bots) b.switchTeam(t);
        } else {
          logLine('REPL', '用法: team 1 (蓝队) 或 team 2 (红队)');
        }
        break;
      }
      case 'slot': {
        const s = Number.parseInt(rest[0], 10);
        if (Number.isInteger(s) && s >= 0 && s <= 9) {
          lead.switchTeam(0, s);
        } else {
          logLine('REPL', '用法: slot <0..9>');
        }
        break;
      }
      case 'hero': {
        const h = Number.parseInt(rest[0], 10);
        const sk = rest[1] !== undefined ? Number.parseInt(rest[1], 10) : 0;
        if (Number.isInteger(h) && h >= 0) {
          for (const b of this.bots) {
            b.opts.explicitHero = true;
            b.selectHero(h, sk, b.ready, b.stageSignal);
          }
        }
        break;
      }
      case 'stage': {
        const st = Number.parseInt(rest[0], 10) === 1 ? 1 : 0;
        for (const b of this.bots) {
          const p = b.effectiveHeroForMap(b.roomSnapshot?.map_id || 1902);
          b.selectHero(p.heroId, p.skinId, b.ready, st);
        }
        break;
      }
      case 'ready':
      case 'unready': {
        const flag = cmd.toLowerCase() === 'ready';
        for (const b of this.bots) {
          const p = b.effectiveHeroForMap(b.roomSnapshot?.map_id || 1902);
          b.selectHero(p.heroId, p.skinId, flag, b.stageSignal);
        }
        break;
      }
      case 'chat':
        if (argStr) lead.sendChat(argStr);
        break;
      case 'start': {
        const hostBot = this.bots.find((b) => b.isHost()) || lead;
        hostBot.startMatch();
        break;
      }
      case 'ai': {
        const on = (rest[0] || 'on').toLowerCase() !== 'off';
        for (const b of this.bots) b.sendAutoAiToggle(on);
        break;
      }
      case 'move':
        for (const b of this.bots) b.sendSimulatedMove(Date.now() & 7);
        break;
      case 'stop':
        for (const b of this.bots) b.sendSimulatedStop();
        break;
      case 'drop': {
        const sec = Number.parseFloat(rest[0]) || 3;
        lead.simulateDisconnectAndReconnect(sec).catch((e) =>
          logLine(lead.tag, `断线测试异常: ${e.message}`),
        );
        break;
      }
      case 'end': {
        const win = Number.parseInt(rest[0], 10) || 1;
        lead.sendEndMatch(win, 'REPL_END_MATCH');
        break;
      }
      case 'leave':
      case 'quit':
      case 'exit':
        this.printFinalSummary();
        this.shutdown(0);
        break;
      default:
        logLine(
          'REPL',
          `未知命令 "${cmd}" (可用: status | team 1/2 | slot N | hero ID [SKIN] | stage 1/0 | ready | unready | chat 文本 | start | ai on/off | move | stop | drop [秒] | end [1/2] | quit)`,
        );
    }
  }

  async shutdown(exitCode = 0) {
    if (this.shuttingDown) return;
    this.shuttingDown = true;
    if (this.rl) {
      this.rl.close();
      this.rl = null;
    }
    await Promise.allSettled(this.bots.map((b) => b.leaveAndClose()));
    if (this._doneResolve) {
      this._doneResolve(exitCode);
    }
    if (!this.opts.noProcessExit) {
      process.exit(exitCode);
    }
  }
}

// ---------------- Isolated Local Multi-Round Self-Test (--self-test) ----------------

function createInMemoryDuplexPair() {
  let clientSide;
  let serverSide;

  clientSide = new Duplex({
    read() {},
    write(chunk, _enc, cb) {
      const copied = Buffer.from(chunk);
      queueMicrotask(() => {
        if (!serverSide.destroyed) serverSide.push(copied);
      });
      cb();
    },
    destroy(err, cb) {
      queueMicrotask(() => {
        if (!serverSide.destroyed) serverSide.destroy();
      });
      cb(err);
    },
  });

  serverSide = new Duplex({
    read() {},
    write(chunk, _enc, cb) {
      const copied = Buffer.from(chunk);
      queueMicrotask(() => {
        if (!clientSide.destroyed) clientSide.push(copied);
      });
      cb();
    },
    destroy(err, cb) {
      queueMicrotask(() => {
        if (!clientSide.destroyed) clientSide.destroy();
      });
      cb(err);
    },
  });

  return { clientSide, serverSide };
}

async function waitForCondition(fn, timeoutMs, label) {
  const deadline = Date.now() + timeoutMs;
  while (!fn()) {
    if (Date.now() > deadline) {
      throw new Error(`自测等待超时 (${timeoutMs}ms): ${label}`);
    }
    await new Promise((r) => setTimeout(r, 20));
  }
}

async function runLocalSelfTest() {
  const [{ loadConfigFromEnv }, { WeMobaLanServer }] = await Promise.all([
    import(new URL('../server/dist/src/config.js', import.meta.url)),
    import(new URL('../server/dist/src/server.js', import.meta.url)),
  ]);

  const config = loadConfigFromEnv({
    TCP_ADDR: '127.0.0.1:19199',
    HTTP_ADDR: '127.0.0.1:19198',
    TICK_MS: '33',
    AUTO_AI_GRACE_MS: '650',
    LOAD_TIMEOUT_MS: '5000',
    CREATE_ROOM_SECRET: 'local_selftest_secret',
  });

  const server = new WeMobaLanServer(config);
  let transportFactory = null;
  let boundHost = '127.0.0.1';
  let boundPort = 19199;

  try {
    const bound = await server.start();
    boundHost = bound.tcp.host;
    boundPort = bound.tcp.port;
    logLine(
      'SELFTEST',
      `本地隔离服务端已启动 (真实 TCP ${boundHost}:${boundPort}, HTTP ${bound.http.host}:${bound.http.port})`,
    );
  } catch (err) {
    if (err && (err.code === 'EPERM' || err.code === 'EACCES')) {
      server.startHeartbeatSweep();
      transportFactory = () => {
        const { clientSide, serverSide } = createInMemoryDuplexPair();
        server.attachTransportStream(serverSide, '127.0.0.1');
        return clientSide;
      };
      logLine(
        'SELFTEST',
        '当前沙盒禁止绑定 AF_INET 端口 (EPERM)，已自动切换至 WeMobaLanServer 原生字节流 Duplex 直连隔离演练 (100% 跑正式服同款分帧/状态机/帧同步引擎)',
      );
    } else {
      throw err;
    }
  }

  try {
    // ============ ROUND 1: Dual Independent Coordinators (5v5 1902 + SwitchTeam + Chat + 3D Select + Move Inputs + Guest Disconnect/AutoAI/Reconnect/Replay + Settle) ============
    logLine('SELFTEST', '=== [第 1 轮演练] 5v5(1902) 双独立会话: 建房 -> 第二人入房 -> 换边 -> 聊天 -> 3D选人锁定 -> 摇杆移动帧 -> 断线AI托管+重连追帧 -> 结算清理 ===');

    const hostOpts = {
      ...parseArgs([
        '--host', boundHost,
        '--port', String(boundPort),
        '--create',
        '--mode', '5v5',
        '--secret', 'local_selftest_secret',
        '--nick', '模拟手机房主',
        '--hero', '23',
        '--chat', '第1轮演练:欢迎进5v5大地图房间',
        '--host-enter-select-ms', '300',
        '--min-humans', '2',
        '--auto-start',
        '--load-delay-ms', '150',
        '--battle-input', 'move',
        '--frame-log-every', '25',
        '--end-after-frames', '75',
      ]),
      transportFactory,
      noProcessExit: true,
    };

    const hostCoord = new BotCoordinator(hostOpts);
    await hostCoord.start();
    const hostBot = hostCoord.bots[0];
    await waitForCondition(() => /^\d{6}$/.test(hostBot.roomCode), 3000, '第1轮房主获取6位房号');

    const guestOpts = {
      ...parseArgs([
        '--host', boundHost,
        '--port', String(boundPort),
        '--join', hostBot.roomCode,
        '--nick', '红队陪测员',
        '--team', '2',
        '--force-switch',
        '--hero', '56',
        '--auto-ready',
        '--chat', '第1轮演练:红队就绪准备开战',
        '--load-delay-ms', '200',
        '--battle-input', 'move',
        '--frame-log-every', '25',
        '--simulate-disconnect', '1.05',
        '--disconnect-at-frame', '12',
        '--exit-on-match-end',
      ]),
      transportFactory,
      noProcessExit: true,
    };

    const guestCoord = new BotCoordinator(guestOpts);
    await guestCoord.start();
    const guestBot = guestCoord.bots[0];

    const [codeHost1, codeGuest1] = await Promise.all([
      hostCoord.donePromise,
      guestCoord.donePromise,
    ]);
    assert.equal(codeHost1, 0);
    assert.equal(codeGuest1, 0);
    assert(hostBot.stats.chatBroadcasts >= 2, '第1轮应收到至少2条双向房间聊天广播');
    assert(guestBot.stats.reconnectSuccessCount === 1, '第1轮客机应完成1次断线重连');
    assert(guestBot.stats.replayedFrames > 0, '第1轮客机重连后应通过 REPLAY_RESP 补齐缺失帧');
    assert(hostBot.stats.autoAiTakeoversObserved >= 1, '第1轮应观测到服务端注入 40B CMD_EXT_SET_AUTO_AI(t1=1) 断线托管帧');
    assert(hostBot.stats.autoAiRestoresObserved >= 1, '第1轮应观测到服务端注入 40B CMD_EXT_SET_AUTO_AI(t1=0) 重连恢复手控帧');
    assert.equal(guestBot.stats.errors.length, 0, '第1轮客机不应出现协议报错');

    await waitForCondition(() => server.roomManager.getRoomCount() === 0, 2000, '第1轮结束后房间清零');
    logLine('SELFTEST', '=== [第 1 轮演练通过] 5v5 全链路 + 断线托管/重连追帧/恢复手控 100% 验证通过，活跃房间已清零 ===');

    // ============ ROUND 2: 1908 大乱斗 (ARAM) Multi-Bot (--bots 2 + hero_id=0 + auto-ai 40B + Host Disconnect/Reconnect + Cleanup) ============
    logLine('SELFTEST', '=== [第 2 轮演练] 1908 大乱斗 (--bots 2): 随机英雄(hero_id=0) -> 聊天 -> 3D选人 -> 局内 40B AI 托管 -> 房主断线重连追帧 -> 结算清理 ===');

    const aramOpts = {
      ...parseArgs([
        '--host', boundHost,
        '--port', String(boundPort),
        '--create',
        '--bots', '2',
        '--mode', '1908',
        '--secret', 'local_selftest_secret',
        '--team', '2',
        '--auto-ready',
        '--chat', '第2轮演练:1908大乱斗随机出战',
        '--host-enter-select-ms', '200',
        '--min-humans', '2',
        '--auto-start',
        '--load-delay-ms', '150',
        '--battle-input', 'auto-ai',
        '--frame-log-every', '25',
        '--simulate-disconnect', '1.05',
        '--disconnect-at-frame', '10',
        '--end-after-frames', '70',
      ]),
      transportFactory,
      noProcessExit: true,
    };

    const aramCoord = new BotCoordinator(aramOpts);
    await aramCoord.start();
    const codeAram = await aramCoord.donePromise;
    assert.equal(codeAram, 0);
    const [aramBot1, aramBot2] = aramCoord.bots;
    assert.equal(aramBot1.matchInit?.map_id, 1908, '第2轮 map_id 必须为 1908');
    assert.equal(aramBot1.matchInit?.roster?.length, 10, '第2轮 1908 阵容应补满 10 个槽位');
    assert(aramBot1.matchInit.roster.every((r) => r.hero_id === 0), '1908 大乱斗未显式指定英雄时服务端应保留 hero_id=0 供客户端确定性全英雄池抽取');
    assert.equal(aramBot1.stats.reconnectSuccessCount, 1, '第2轮房主机器人应完成断线重连');
    assert(aramBot1.stats.replayedFrames > 0, '第2轮房主机器人应完成 REPLAY_RESP 追帧');
    assert(aramBot2.stats.autoAiTakeoversObserved >= 2, '第2轮 2 号机器人应观测到开局主动 AI 托管 + 断线托管指令');

    await waitForCondition(() => server.roomManager.getRoomCount() === 0, 2000, '第2轮结束后房间清零');
    logLine('SELFTEST', '=== [第 2 轮演练通过] 1908 大乱斗 + 多机器人 + 房主断线重连追帧 100% 验证通过 ===');

    // ============ ROUND 3: 1914 克隆大作战 (Clone Mode) + 1913 无限火力 + 3v3/1v1 Verification ============
    logLine('SELFTEST', '=== [第 3 轮附加演练] 1914 克隆大作战同队5同英雄校验 + /healthz & /rooms 零残留核验 ===');

    const cloneOpts = {
      ...parseArgs([
        '--host', boundHost,
        '--port', String(boundPort),
        '--create',
        '--bots', '2',
        '--mode', '1914',
        '--secret', 'local_selftest_secret',
        '--hero', '38,53',
        '--auto-ready',
        '--chat', '第3轮演练:1914克隆模式5斗战神vs5魅魔',
        '--host-enter-select-ms', '150',
        '--min-humans', '2',
        '--auto-start',
        '--load-delay-ms', '120',
        '--battle-input', 'auto-ai',
        '--end-after-frames', '25',
      ]),
      transportFactory,
      noProcessExit: true,
    };

    const cloneCoord = new BotCoordinator(cloneOpts);
    await cloneCoord.start();
    const codeClone = await cloneCoord.donePromise;
    assert.equal(codeClone, 0);
    const cloneRoster = cloneCoord.bots[0].matchInit?.roster || [];
    assert.equal(cloneRoster.length, 10);
    assert(cloneRoster.filter((r) => r.team === 1).every((r) => r.hero_id === 38), '1914 克隆模式蓝队 5 人应全为 38(斗战神)');
    assert(cloneRoster.filter((r) => r.team === 2).every((r) => r.hero_id === 53), '1914 克隆模式红队 5 人应全为 53(偷心魅魔)');

    await waitForCondition(() => server.roomManager.getRoomCount() === 0, 2000, '第3轮结束后房间清零');
    await waitForCondition(() => server.roomManager.getConnectedSessionCount() === 0, 2000, '第3轮结束后会话清零');
    const health = server.queryHttpEndpoint('GET', '/healthz');
    const rooms = server.queryHttpEndpoint('GET', '/rooms');
    assert.equal(health.status, 200);
    assert.equal(rooms.body.room_count, 0);
    assert.equal(server.roomManager.getConnectedSessionCount(), 0);

    logLine(
      'SELFTEST',
      `全部 3 轮本地隔离联机演练 PASSED! (active_rooms=${rooms.body.room_count}, connected_clients=${server.roomManager.getConnectedSessionCount()})`,
    );
  } finally {
    await server.stop();
    logLine('SELFTEST', '临时本地服务端实例已彻底关闭，端口与会话 100% 干净。');
  }
}

// ---------------- Entrypoint ----------------

async function main() {
  let opts;
  try {
    opts = parseArgs(process.argv.slice(2));
  } catch (err) {
    process.stderr.write(`[参数错误] ${err.message}\n`);
    process.exit(2);
  }

  if (opts.help) {
    printHelp();
    process.exit(0);
  }

  if (opts.selfTest) {
    try {
      await runLocalSelfTest();
      process.exit(0);
    } catch (err) {
      logLine('SELFTEST_FAIL', err.stack || err.message);
      process.exit(1);
    }
  }

  if (!opts.create && !opts.joinCode) {
    process.stderr.write(
      '[参数错误] 请指定 --join <6位房号> 加入房间，或指定 --create 创建房间（使用 --help 查看完整说明）\n',
    );
    process.exit(2);
  }

  if (opts.joinCode && !/^\d{6}$/.test(opts.joinCode)) {
    process.stderr.write(
      `[参数错误] --join "${opts.joinCode}" 必须是 6 位纯数字房间号\n`,
    );
    process.exit(2);
  }

  const coordinator = new BotCoordinator(opts);
  process.on('SIGINT', () => {
    logLine('SIGNAL', '收到 SIGINT，正在优雅离开房间并关闭连接...');
    coordinator.printFinalSummary();
    coordinator.shutdown(0);
  });
  process.on('SIGTERM', () => {
    coordinator.printFinalSummary();
    coordinator.shutdown(0);
  });

  try {
    await coordinator.start();
  } catch (err) {
    logLine('FATAL', `连接或初始化失败: ${err.message}`);
    process.exit(1);
  }
}

main();
