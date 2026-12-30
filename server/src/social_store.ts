import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { logger } from './logger.ts';
import type { Room } from './room_manager.ts';
import type { EndMatchReq, SettlementSummary } from './protocol.ts';
import { isPlaceholderNickname } from './word_filter.ts';

type Score = { kills: number; deaths: number; assists: number; mvp: boolean };
type Participant = Score & { account:string; name:string; hero:number; team:number; is_ai?:boolean };
type Result = Score & { players:Participant[]; match: string; at: number; mode: string; map: number; seconds: number;
  hero: number; win: boolean; team: number; delta: number };
type Totals = { games: number; wins: number; losses: number; kills: number; deaths: number; assists: number; mvp: number };
type Profile = Totals & { duels:number; threes:number; fives:number; points: number; heroes: Record<number, Totals>; history: Result[];
  streak: number; best: number; maxKills: number; lastRated: number };
type Report = { winner: number; team: number; slot:number; reason:string; rows: Map<number,Score> };

function totals(): Totals {
  return { games:0, wins:0, losses:0, kills:0, deaths:0, assists:0, mvp:0 };
}
function empty(): Profile {
  return { ...totals(), duels:0, threes:0, fives:0, points:0, heroes:{}, history:[], streak:0, best:0, maxKills:0, lastRated:0 };
}
function update(p: Totals, r: Result) {
  p.games++;
  if (r.win) p.wins++; else p.losses++;
  p.kills += r.kills;
  p.deaths += r.deaths;
  p.assists += r.assists;
  if (r.mvp) p.mvp++;
}

export function modeName(r: Room) {
  return r.mode + (r.aram ? ' 大乱斗' : r.draftMode ? ' 征召' : '') + ' · ' + r.mapId;
}

// Only RoomManager can supply a live match and its authenticated roster.
// Votes survive the immediate LEAVE_ROOM_REQ following END_MATCH_REQ.
export class SocialStore {
  private readonly file: string;
  private profiles = new Map<string,Profile>();
  private readonly rounds = new WeakMap<Room, { id:string; players:Map<number,string>; reports:Map<string,Report> }>();
  private readonly seenFile: string;
  private readonly seen = new Map<string,{at:number; name:string}>();

  constructor(dir: string) {
    mkdirSync(dir,{recursive:true});
    this.file = path.join(dir,'social.json');
    this.seenFile = path.join(dir,'social_seen.json');
    if (existsSync(this.file)) this.profiles = new Map(JSON.parse(readFileSync(this.file,'utf8')));
    if (existsSync(this.seenFile)) this.seen = new Map(JSON.parse(readFileSync(this.seenFile,'utf8')));
  }

  private save(file:string, data:unknown) {
    const json=JSON.stringify(data);
    try {
      writeFileSync(file+'.tmp',json,{mode:0o600,flush:true});
      renameSync(file+'.tmp',file);
      return true;
    } catch (error) {
      logger.error('MATCH','social_save_failed',{file:path.basename(file),reason:String(error)});
      return false;
    }
  }

  private savingSeen=false;
  seenAt(account:string, name:string) {
    const prev = this.seen.get(account)?.name ?? '';
    const resolved = !isPlaceholderNickname(name) ? name : (!isPlaceholderNickname(prev) ? prev : account);
    this.seen.set(account,{at:Date.now(),name:resolved});
    if (this.savingSeen) return;
    this.savingSeen=true;
    setTimeout(()=>{
      this.savingSeen=false;
      this.save(this.seenFile,[...this.seen]);
    },500);
  }
  setNickname(account:string, name:string) {
    if (isPlaceholderNickname(name)) return;
    const prev = this.seen.get(account);
    this.seen.set(account,{at:prev?.at ?? Date.now(), name});
    if (this.savingSeen) return;
    this.savingSeen=true;
    setTimeout(()=>{
      this.savingSeen=false;
      this.save(this.seenFile,[...this.seen]);
    },500);
  }
  lastSeen(account:string) { return this.seen.get(account)?.at ?? 0; }
  nickname(account:string) {
    const n = this.seen.get(account)?.name;
    return n && !isPlaceholderNickname(n) ? n : undefined;
  }

  summary(account:string) {
    const {heroes,history,lastRated,...publicStats} = this.profiles.get(account) ?? empty();
    return publicStats;
  }
  detail(account:string) {
    const {heroes,history} = this.profiles.get(account) ?? empty();
    return {history, heroes:Object.entries(heroes).map(([hero,v])=>({hero:Number(hero),...v}))
      .sort((a,b)=>b.games-a.games || a.hero-b.hero)};
  }

  begin(room:Room) {
    if (!room.matchId) return;
    const players = new Map<number,string>();
    for (const p of room.slots.values()) {
      if (!p.isAi && p.session?.authenticatedAccount === p.playerId && !p.leftExplicitly)
        players.set(p.slot,p.playerId);
    }
    this.rounds.set(room,{id:room.matchId,players,reports:new Map()});
  }

  report(room:Room, slot:number, account:string, req:EndMatchReq) {
    const round=this.rounds.get(room);
    const rows=req.scoreboard;
    if (!round || req.match_id!==round.id || round.players.get(slot)!==account ||
        round.reports.has(account) || !Array.isArray(rows) || rows.length>room.maxPlayers ||
        (req.winning_team!==1 && req.winning_team!==2) ||
        (req.reason!=='BASE_DESTROYED' && req.reason!=='SURRENDER' &&
         req.reason!=='TIME_OVER' && req.reason!=='KILL_HEROCNT')) return;
    let mvp=false;
    const scores=new Map<number,Score>();
    const limit=Math.min(65535,Math.floor(room.currentFrame / 15)+10);
    for (const row of rows) {
      if (!row || !Number.isInteger(row.slot) || scores.has(row.slot) ||
          !room.matchInit?.roster.some(p=>p.slot===row.slot) ||
          typeof row.mvp!=='boolean' ||
          ![row.kills,row.deaths,row.assists].every(v=>Number.isInteger(v) && v>=0 && v<=limit)) return;
      if (row.mvp) {
        const rosterMember = room.matchInit.roster.find(p=>p.slot===row.slot);
        if (mvp || rosterMember?.team!==req.winning_team) return;
        mvp=true;
      }
      scores.set(row.slot,{kills:row.kills,deaths:row.deaths,assists:row.assists,mvp:row.mvp});
    }
    for (const s of round.players.keys()) if (!scores.has(s)) return;
    this.seenAt(account,this.nickname(account) ?? account);
    round.reports.set(account,{slot,reason:req.reason,winner:req.winning_team,team:room.slots.get(slot)!.team,rows:scores});
  }

  needsOpponent(room:Room, winner:number) {
    const round=this.rounds.get(room);
    if (!round || !round.reports.size) return false;
    const teams=new Set([...round.reports.values()].filter(v=>v.winner===winner).map(v=>v.team));
    for (const slot of round.players.keys()) {
      const p=room.slots.get(slot);
      if (p?.connected && !p.leftExplicitly && !teams.has(p.team)) return true;
    }
    return false;
  }

  finish(room:Room, winner:number, now:number): Record<string, SettlementSummary> | undefined {
    const round=this.rounds.get(room);
    if (!round || room.state!=='IN_BATTLE' || room.matchId!==round.id || !room.matchInit ||
        room.firstDesyncFrame!==null || !room.battleStartedAtMs || !room.currentFrame) return;
    this.rounds.delete(room);
    const votes=[...round.reports.values()].filter(v=>v.winner===winner);
    if (votes.length===0 || votes.length!==round.reports.size || votes.some(v=>v.reason!==votes[0].reason)) return;

    const seconds=Math.floor((now-room.battleStartedAtMs)/1000);
    const opposed=new Set([...round.players.keys()].map(slot=>room.slots.get(slot)?.team)).size===2;
    const soloHuman = round.players.size === 1 && votes.length === 1;

    let rated = false;
    if (soloHuman) {
      // Online solo-vs-AI match: record full career/match history, unrated (delta=0) to prevent PvP rank farming.
      if (seconds < 30 || room.currentFrame < 450) return;
    } else {
      if (votes.length < 2) return;
      let confirmed=false;
      for (const [frame,bucket] of room.frameHashBuckets) {
        if (frame<=0 || frame>room.currentFrame || frame<room.currentFrame-300 || frame%15!==0) continue;
        const present=votes.filter(v=>bucket.get(v.slot)?.playerId===round.players.get(v.slot));
        if (present.length<2 || (opposed && new Set(present.map(v=>v.team)).size!==2)) continue;
        if (new Set(present.map(v=>bucket.get(v.slot)!.totalHex)).size===1) { confirmed=true; break; }
      }
      if (!confirmed) return;
      rated = seconds>=60 && room.currentFrame>=900 && new Set(votes.map(v=>v.team)).size===2;
    }

    const players:Participant[]=[];
    for (const member of room.matchInit.roster) {
      const score = votes[0].rows.get(member.slot);
      if (!score) continue;
      const account = round.players.get(member.slot);
      if (account) {
        players.push({...score, account, name:this.nickname(account) ?? member.nickname ?? account, team:member.team, hero:member.hero_id});
      } else {
        players.push({...score, account:'', name:member.nickname || 'BOT', team:member.team, hero:member.hero_id, is_ai:true});
      }
    }

    const next=new Map(this.profiles);
    const settlement: Record<string, SettlementSummary> = {};
    for (const [slot,account] of round.players) {
      const member=room.matchInit.roster.find(p=>p.slot===slot && !p.is_ai && p.player_id===account);
      if (!member || member.hero_id<=0) continue;
      const score=votes[0].rows.get(slot)!;
      if (!votes.every(v=>JSON.stringify(v.rows.get(slot))===JSON.stringify(score))) return;
      const p=structuredClone(next.get(account) ?? empty());
      if (p.history.some(h=>h.match===round.id)) return;
      const win=member.team===winner;
      const delta=rated && now-p.lastRated>=60000 ? (win ? 200 : -Math.min(200,p.points)) : 0;
      const result:Result={...score,players,match:round.id,at:now,mode:modeName(room),map:room.mapId,seconds,
        hero:member.hero_id,win,team:member.team,delta};
      update(p,result);
      if (room.mode==='1v1') p.duels++;
      else if (room.mode==='3v3') p.threes++;
      else if (room.mode==='5v5') p.fives++;
      update(p.heroes[result.hero] ??= totals(),result);
      p.points+=delta;
      if (delta) p.lastRated=now;
      p.streak=win ? p.streak+1 : 0;
      p.best=Math.max(p.best,p.streak);
      p.maxKills=Math.max(p.maxKills,score.kills);
      p.history.unshift(result);
      p.history.length=Math.min(20,p.history.length);
      next.set(account,p);
      settlement[account] = { delta, points: p.points, games: p.games, wins: p.wins, rated };
    }
    if (this.save(this.file,[...next])) {
      this.profiles=next;
      return settlement;
    }
    return undefined;
  }
}
