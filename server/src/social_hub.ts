import { randomBytes } from 'node:crypto';
import type { AccountStore } from './account_store.ts';
import { MsgType, ProtocolError } from './protocol.ts';
import type { ClientSession, Room } from './room_manager.ts';
import { SocialStore, modeName } from './social_store.ts';

type Invite = { from:string; to:string; code:string; created:number; expires:number };
type Request = Record<string,unknown>;

function clean(value:string) {
  return value.replace(/[\u0000-\u001f\u007f\[\]<>\u202a-\u202e\u2066-\u2069]/g,' ').trim();
}

export class SocialHub {
  readonly store:SocialStore;
  private readonly accounts:AccountStore;
  private readonly active:Map<string,ClientSession>;
  private readonly rooms:Map<string,Room>;
  private readonly peers=new Map<string,ClientSession>();
  private readonly invites=new Map<string,Invite>();
  private readonly cooldown=new Map<string,number>();
  private readonly requests=new WeakMap<ClientSession,number>();

  constructor(dir:string, accounts:AccountStore, active:Map<string,ClientSession>, rooms:Map<string,Room>) {
    this.store=new SocialStore(dir);
    this.accounts=accounts;
    this.active=active;
    this.rooms=rooms;
  }

  private readonly roomPresence = new WeakMap<Room,string>();
  roomChanged(room:Room) {
    const status=JSON.stringify([room.state,modeName(room),this.waiting(room),
      ...[...room.slots.values()].filter(p=>!p.isAi && p.connected).map(p=>p.playerId)]);
    if (this.roomPresence.get(room)===status) return;
    this.roomPresence.set(room,status);
    this.changed();
  }

  private changePending=false;
  changed() {
    if (!this.peers.size || this.changePending) return;
    this.changePending=true;
    setTimeout(()=>{
      this.changePending=false;
      for (const peer of this.peers.values())
        if (!peer.closed) peer.sendJson(MsgType.SOCIAL_EVENT,{op:'changed'});
    },500).unref();
  }

  private room(id:string) {
    const session=this.active.get(id);
    if (!session?.roomCode || session.closed || session.playerId!==id) return;
    return this.rooms.get(session.roomCode);
  }
  private online(id:string) {
    const s=this.peers.get(id);
    return !!s && !s.closed;
  }
  disconnect(s:ClientSession) {
    const id=s.socialAccount;
    if (s.authenticatedAccount && s.roomCode && this.active.get(s.authenticatedAccount)===s) {
      this.changed();
      if (!this.online(s.authenticatedAccount))
        this.store.seenAt(s.authenticatedAccount,this.store.nickname(s.authenticatedAccount) ?? s.authenticatedAccount);
    }
    if (id && this.peers.get(id)===s) {
      this.peers.delete(id);
      this.changed();
      this.store.seenAt(id,this.store.nickname(id) ?? id);
    }
  }
  sweep(now:number) {
    for (const s of this.peers.values()) if (!this.accounts.verifyToken(s.authenticatedToken,'bearer').ok) s.close('social_expired');
    for (const [key,v] of this.invites) if (v.expires<=now) this.invites.delete(key);
    for (const [key,until] of this.cooldown) if (until<=now) this.cooldown.delete(key);
  }
  private waiting(room:Room) {
    return room.state==='LOBBY' && ![...room.slots.values()].some(p=>p.playerId===room.hostPlayerId && p.summonerSkill2===1);
  }
  private ready(room:Room) {
    if (!this.waiting(room))
      throw new ProtocolError('INVITE_STARTED','房间已选人或开局');
    if (room.slots.size>=room.maxPlayers) throw new ProtocolError('ROOM_FULL','房间已满');
  }
  consume(s:ClientSession, code:string, token:unknown) {
    const v=typeof token==='string' ? this.invites.get(token) : undefined;
    const room=this.rooms.get(code);
    if (!v || v.to!==s.authenticatedAccount || v.code!==code || v.expires<=Date.now() ||
        !room || room.createdAtMs!==v.created || this.room(v.from)!==room)
      throw new ProtocolError('INVITE_EXPIRED','邀请已过期、撤回或房间已解散');
    this.ready(room);
    const current=this.room(v.to);
    if (current && !this.waiting(current)) throw new ProtocolError('BUSY','已选人或开局，无法切换房间');
    this.invites.delete(token as string);
  }
  private roster() {
    return this.accounts.socialAccounts().map(({account,nickname,login})=>{
      const room=this.room(account);
      const state=room ? (room.state==='IN_BATTLE'||room.state==='LOADING' ? 3 : 2) : this.online(account) ? 1 : 0;
      return {account,nickname:this.store.nickname(account)||clean(nickname)||account,state,last:Math.max(login,this.store.lastSeen(account)),
        available:this.online(account) && (!room || this.waiting(room)),room:room?.roomCode ?? '',mode:room ? modeName(room) : '',
        count:room ? [...room.slots.values()].filter(p=>!p.isAi && p.connected).length : 0,
        capacity:room?.maxPlayers ?? 0,...this.store.summary(account)};
    });
  }
  handle(s:ClientSession, req:Request) {
    const now=Date.now();
    if (!s.socialAccount) {
      if (req.op!=='open' || s.roomCode || s.authenticatedAccount || s.playerId)
        throw new ProtocolError('AUTH_REQUIRED','请先登录社交服务');
      const auth=this.accounts.verifyToken(req.token,req,s.clientIp);
      if (!auth.ok) { s.sendJson(MsgType.SOCIAL_EVENT,{op:'expired',message:auth.message}); return; }
      const name=typeof req.name==='string' ? Array.from(clean(req.name)).slice(0,32).join('') : '';
      this.store.seenAt(auth.account,name||this.store.nickname(auth.account)||clean(auth.nickname)||auth.account);
      const previous=this.peers.get(auth.account);
      s.socialAccount=auth.account;
      s.authenticatedToken=auth.token;
      this.peers.set(auth.account,s);
      this.changed();
      if (previous) {
        previous.sendJson(MsgType.SOCIAL_EVENT,{op:'expired',message:'账号已在其他设备上线'});
        previous.close('social_replaced');
      }
    }
    const id=s.socialAccount;
    const auth=this.accounts.verifyToken(s.authenticatedToken,'bearer');
    if (this.peers.get(id)!==s || !auth.ok) return s.close('social_expired');
    const send=(body:unknown)=>s.sendJson(MsgType.SOCIAL_EVENT,body);
    if (req.op==='open' || req.op==='sync' || req.op==='list' || req.op==='profile') {
      if ((this.requests.get(s) ?? 0)>now) return send({op:'wait',request:req.op});
      this.requests.set(s,now+200);
      const rows=this.roster();
      const me=rows.find(v=>v.account===id)!;
      if (req.op==='sync' || req.op==='open') {
        for (let i=0;i<rows.length;i+=64)
          send({op:'directory',first:i===0,last:i+64>=rows.length,rows:rows.slice(i,i+64)});
        if (req.op==='sync') {
          if (req.games!==me.games) send({op:'profile',row:me,...this.store.detail(id)});
          return;
        }
      }
      if (req.op==='open' || req.op==='profile') {
        const account=req.op==='open' ? id : req.account;
        const row=rows.find(v=>v.account===account);
        if (!row) throw new ProtocolError('NO_ACCOUNT','账号不存在或已停用');
        return send({op:'profile',row,...this.store.detail(row.account)});
      }
      const key=req.key==='wins'||req.key==='kills'||req.key==='points' ? req.key : 'state';
      const list=key==='state' ? rows.filter(v=>v.account!==id) : rows;
      list.sort((a,b)=>b[key]-a[key] || (a.account<b.account ? -1 : a.account>b.account ? 1 : 0));
      const page=typeof req.page==='number' && Number.isSafeInteger(req.page) ?
        Math.max(0,Math.min(req.page,Math.ceil(list.length/6)-1)) : 0;
      return send({op:'list',key,page,total:list.length,rows:list.slice(page*6,page*6+6),me});
    }
    const nickname=this.store.nickname(id)||clean(auth.nickname)||id;
    if (req.op==='decline' && typeof req.token==='string') {
      const invite=this.invites.get(req.token);
      if (invite?.to===id) {
        this.invites.delete(req.token);
        this.peers.get(invite.from)?.sendJson(MsgType.SOCIAL_EVENT,{op:'notice',message:nickname+' 暂不加入'});
      }
      return;
    }
    if (req.op!=='invite' && req.op!=='chat') throw new ProtocolError('INVALID_ARGUMENT','未知社交操作');
    const key=id+':'+req.op;
    if ((this.cooldown.get(key) ?? 0)>now) throw new ProtocolError('RATE_LIMITED','操作太快，请稍后');
    this.cooldown.set(key,now+1000);
    if (req.op==='chat') {
      const text=typeof req.text==='string' ? clean(req.text) : '';
      if (!text || text.length>120) throw new ProtocolError('CHAT_LENGTH','世界发言须为 1–120 字');
      for (const [target,peer] of this.peers) {
        if (this.online(target) && this.room(target)?.state!=='IN_BATTLE')
          peer.sendJson(MsgType.SOCIAL_EVENT,{op:'chat',account:id,nickname,text});
      }
      return;
    }
    const room=this.room(id);
    if (!room || room.roomCode!==req.room || this.active.get(id)?.authenticatedToken!==s.authenticatedToken)
      throw new ProtocolError('NO_ROOM','请先进入联机房间');
    this.ready(room);
    const to=req.account;
    if (typeof to!=='string' || to===id || !this.online(to)) throw new ProtocolError('OFFLINE','对方不在线');
    const targetRoom=this.room(to);
    if (targetRoom===room) throw new ProtocolError('BUSY','对方已在本房间');
    if (targetRoom && !this.waiting(targetRoom)) throw new ProtocolError('BUSY','对方已选人或开局');
    const pair=id+'>'+to;
    if ((this.cooldown.get(pair) ?? 0)>now) throw new ProtocolError('RATE_LIMITED','已邀请该玩家，请稍候');
    this.cooldown.set(pair,now+30000);
    const token=randomBytes(24).toString('hex');
    this.invites.set(token,{from:id,to,code:room.roomCode,created:room.createdAtMs,expires:now+30000});
    this.peers.get(to)!.sendJson(MsgType.SOCIAL_EVENT,{op:'invite',account:id,nickname,room:room.roomCode,
      mode:modeName(room),token,ttl:30});
    send({op:'notice',message:'邀请已发出，30 秒内有效'});
  }
}
