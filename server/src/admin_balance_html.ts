export const balanceStyle = String.raw`
#balance{margin-top:14px}#balance select{width:100%;font:inherit;color:inherit;background:#0b1422;border:1px solid var(--line);border-radius:9px;padding:10px}
#balance summary{cursor:pointer;padding:12px 0;color:#c8e2ff}
#balance details{border-top:1px solid var(--line)}
#balance h3{font-size:16px;margin:20px 0 10px}
#balance .edit-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,235px),1fr));gap:12px;margin:12px 0}
#balance .edit{padding:10px;background:#0f1927;border-radius:10px;min-width:0;overflow-wrap:anywhere}
#balance .edit button{min-height:26px;font-size:12px;padding:3px 8px}
#balance .changed{box-shadow:inset 3px 0 var(--mint)}
#balance .cells{display:grid;grid-template-columns:repeat(3,1fr);gap:5px;max-width:620px}
#balance .cells button{background:#123832;color:var(--mint);padding:6px}
#balance .cells button:disabled{background:#303a49;cursor:default;color:#dae0e9}
#balance .cells button.primary{background:var(--mint);color:#082022}
#balance .warn{color:#ffd484}#balance .bad{color:var(--red)}
#balance pre{white-space:pre-wrap;overflow-wrap:anywhere;max-height:320px;overflow:auto}
#balance .row{margin:10px 0}#balance .row>*{width:auto;max-width:100%}
#balance .row>input,#balance .row>select{flex:1;min-width:min(190px,100%)}
#balance .picker{max-height:195px;overflow:auto;padding:4px}
#balance .picker button{min-height:34px;font-size:14px;padding:6px 10px}
#balance .tabs{display:flex}
`;

export const balanceHtml = String.raw`
<section id="balance" class="panel" hidden>
<div class="between"><h2>数值与装备热更</h2><small id="balance-status"></small></div>
<div class="tabs" id="balance-tabs"></div><div id="balance-page"></div>
<datalist id="arm-icons"></datalist><datalist id="buff-ids"></datalist></section>`;

export const balanceScript = String.raw`
function balancePanel() {
  const root = $('balance'), page = $('balance-page'), tabs = $('balance-tabs');
  const types = ['所有分类','防御','物理','法术','移动','打野'];
  const maps = [1,1902,1908], names = ['英雄技能调优','现有装备调优','新增自定义装备','发布 / 灰度 / 回滚'];
  const call = (path, body) => api('api/balance/' + path,body);
  const el = element, row = () => el('div','','row'), grid = () => el('div','','edit-grid');
  let cat, state, patch, tab = 0, current, log = '', accounts = '', generation = 0;
  function same(a,b) {
    if (a === b) return true;
    if (!a || !b || typeof a !== 'object' || typeof b !== 'object') return false;
    const keys=Object.keys(a);
    return keys.length===Object.keys(b).length && keys.every(k => same(a[k],b[k]));
  }
  function input(value, hint, numeric = false) {
    const n = el('input');
    n.type = numeric ? 'number' : 'text';
    n.value = value;
    n.placeholder = n.title = hint;
    n.setAttribute('aria-label',hint);
    return n;
  }
  function select(options, value, fn) {
    const n = el('select');
    for (const [id,name] of options) n.add(new Option(name,id));
    n.value = value;
    n.onchange = () => fn(Number(n.value));
    return n;
  }
  function fold(parent,title,open=false) {
    const d = el('details');
    d.append(el('summary',title));
    d.open = open;
    parent.append(d);
    return d;
  }
  function edit(parent, label, obj, key, base, after, scale=1) {
    const box = el('div','','edit'), title = el('div','','between'), diff = el('small','','good');
    const numeric = typeof base === 'number';
    const n = numeric ? input('',label,true) : el('textarea');
    n.setAttribute('aria-label',label);
    if (numeric) n.step = String(1/scale);
    function paint() {
      const value = obj[key] ?? base, changed = !same(base,value);
      box.classList.toggle('changed',changed);
      diff.textContent = changed ? (numeric ? base/scale + ' → ' + value/scale : base + ' → ' + value) : '';
      reset.hidden = !changed;
    }
    function sync() {
      const value = obj[key] ?? base;
      n.value = numeric ? value/scale : value;
      paint();
    }
    const reset = button('恢复',() => { delete obj[key]; sync(); after?.(); });
    title.append(el('label',label),reset);
    n.oninput = () => {
      const value = numeric ? (n.value === '' ? null : Number((n.valueAsNumber*scale).toFixed(6))) : n.value;
      if (same(value,base)) delete obj[key]; else obj[key] = value;
      paint();
      after?.();
    };
    sync();
    box.append(title,n,diff);
    parent.append(box);
    return sync;
  }
  function entry(list,key,id) {
    const found = list.find(v => v[key] === id);
    if (found) return found;
    const obj = {[key]:id};
    list.push(obj);
    return obj;
  }
  function clean() {
    const out = structuredClone(patch);
    const changed = r => Object.keys(r).length > 1;
    for (const s of out.skills) {
      for (const p of s.phases || []) {
        p.effects = (p.effects || []).filter(changed);
        if (!p.effects.length) delete p.effects;
      }
      s.phases = (s.phases || []).filter(changed);
      if (!s.phases.length) delete s.phases;
    }
    out.skills = out.skills.filter(changed);
    out.buffs = out.buffs.filter(changed);
    out.arms = out.arms.filter(changed);
    for (const a of out.arms) if (customId(a)) {
      if (!('iQuality' in a)) a.iQuality=0;
      if (!('dwPrice' in a)) a.dwPrice=0;
    }
    for (const k in out) if (!out[k].length) delete out[k];
    return out;
  }
  function setState(data) {
    state = data;
    patch = structuredClone({arms:[],skills:[],shops:[],buffs:[],...data.draft});
    $('balance-status').textContent = '全量 r' + data.published.rev + (data.canary ? ' · 灰度 r' + data.canary.rev +
      '　' + data.canary.canary_accounts.join('、') : ' · 无灰度');
  }
  function picker(hero) {
    const bar = row(), search = input('',hero ? '搜索英雄名 / ID' : '搜索装备名 / ID'), list = row(), detail = el('div');
    list.classList.add('picker');
    let type = 0;
    bar.append(search);
    if (!hero) bar.append(select(Object.entries(types),0,v => { type=v; renderList(); }));
    function renderList() {
      list.replaceChildren();
      for (const v of hero ? cat.heroes : cat.arms) {
        const id = hero ? v.wID : v.dwID;
        if ((hero && !v.skills.length) || (type && v.bArmType !== type)) continue;
        const name = id + ' · ' + v.szName;
        if (!(name + (v.szAppellation || '')).includes(search.value.trim())) continue;
        list.append(button(name,async () => {
          const token = ++generation;
          detail.replaceChildren(el('h3',name));
          if (!hero) return armEditor(detail,v,entry(patch.arms,'dwID',id),false);
          const result = await call('catalog?hero=' + id);
          if (!result || token !== generation) return;
          for (const s of result.catalog.skills) skillEditor(detail,s);
        }));
      }
    }
    search.oninput = renderList;
    renderList();
    page.append(bar,list,detail);
  }
  function skillEditor(parent,src) {
    const d = fold(parent,src.iId + ' · ' + src.szName + '　' + src.iCoolDown/10000 + ' 秒');
    const s = entry(patch.skills,'iId',src.iId);
    const g = grid();
    d.append(g);
    for (const [k,title] of [['iCoolDown','冷却'],['iCoolDownExt','无限火力冷却']]) {
      const sec = edit(g,title + '（秒）',s,k,src[k],() => ms(),10000);
      const ms = edit(g,title + '（毫秒）',s,k,src[k],() => sec(),10);
    }
    edit(g,'蓝耗 iConsume',s,'iConsume',src.iConsume);
    edit(g,'射程 iDist',s,'iDist',src.iDist);
    if (src.szSkillTips !== undefined) edit(d,'技能文案',s,'szSkillTips',src.szSkillTips);
    src.phases.forEach((base,i) => {
      const p = entry(s.phases ||= [],'index',i);
      const section = fold(d,'Phase ' + i + ' · ' + base.effects.length + ' 个效果'), pg = grid();
      section.append(pg);
      edit(pg,'攻击比例 D4',p,'iAttackPercent_D4',base.iAttackPercent_D4);
      edit(pg,'范围',p,'iRange',base.iRange);
      base.effects.forEach((v,j) => {
        const e = entry(p.effects ||= [],'index',j), eg = grid();
        section.append(el('b','Effect ' + j + ' · 类型 ' + v.bEffecType),eg);
        for (const k of ['iPhyCoe','iMagicCoe','iSkillCoe']) edit(eg,k,e,k,v[k]);
        const params = [...(e.param || v.param)];
        v.param.forEach((n,k) => edit(eg,'参数 ' + (k+1),params,k,n,() => {
          const values = v.param.map((b,l) => l in params ? params[l] : b);
          if (same(values,v.param)) delete e.param; else e.param = values;
        }));
      });
    });
  }
  const customId = a => !cat.arms.some(v => v.dwID===a.dwID);
  const allArms = () => [...cat.arms,...patch.arms.filter(customId)];
  const merged = id => ({...cat.arms.find(a => a.dwID === id),...patch.arms.find(a => a.dwID === id)});
  const armOptions = items => items.map(a => [a.dwID,a.dwID + ' · ' + a.szName]);
  function armEditor(parent,src,a,custom) {
    const price = el('strong'), g = grid(), parts = row(), passive = el('div');
    const original = src.ComposePartList || [];
    function cost() {
      const ids = a.ComposePartList || original;
      const delta = (a.dwPrice ?? src.dwPrice) - ids.reduce((n,id) => n + merged(id).dwPrice,0);
      function cycle(id,seen) {
        if (seen.has(id)) return true;
        return (merged(id).ComposePartList || []).some(k => cycle(k,new Set([...seen,id])));
      }
      const loop = cycle(a.dwID,new Set());
      price.className = loop || delta < 0 ? 'bad' : 'good';
      price.textContent = '合成差价 ' + delta + (loop ? ' · 检测到合成循环' : ' · 无循环');
    }
    function drawParts() {
      parts.replaceChildren();
      const values = a.ComposePartList || original;
      for (let i=0;i<3;i++) parts.append(select([[0,'散件 ' + (i+1)],...armOptions(allArms())],values[i] || 0,v => {
        const ids = [...values]; ids[i]=v;
        a.ComposePartList = ids.filter(Boolean);
        if (same(a.ComposePartList,original)) delete a.ComposePartList;
        drawParts();
      }));
      if (a.ComposePartList) parts.append(el('small',original.join('+') + ' → ' + a.ComposePartList.join('+'),'good'),
        button('恢复散件',() => { delete a.ComposePartList; drawParts(); }));
      cost();
    }
    parent.append(g);
    const name = input(a.szName ?? src.szName,'装备名（最多 31 字节）');
    name.oninput = () => {
      if (name.value===src.szName) delete a.szName;
      else a.szName=name.value;
    };
    const choices = [['装备名',name]];
    const icon = input(a.szIcon ?? src.szIcon ?? cat.arms.find(x => x.dwID===a.icon_template_arm_id).szIcon,'输入筛选原生图标');
    icon.setAttribute('list','arm-icons');
    icon.oninput = () => {
      if (icon.value===src.szIcon) delete a.szIcon;
      else a.szIcon=icon.value;
      icon.classList.toggle('bad',!cat.icons.includes(icon.value));
    };
    if (custom) {
      choices.push(['分类',select(Object.entries(types).slice(1),a.bArmType,v => {
        a.bArmType=v; patch.shops=patch.shops.filter(s => s.wArmID !== a.dwID); renderTab();
      })],['复用原装备图标',select([[0,'直接指定图标'],...armOptions(cat.arms)],a.icon_template_arm_id || 0,v => {
        if (!v) { delete a.icon_template_arm_id; a.szIcon=icon.value; }
        else {
          a.icon_template_arm_id=v; delete a.szIcon;
          icon.value=cat.arms.find(x => x.dwID===v).szIcon;
          icon.classList.remove('bad');
        }
      })]);
    }
    const roles = cat.vroles.map(v => [v.dwSkillVirtualRoleID,v.sourceName + ' · ' +
      v.szDescription.replace(/\[[^\]]*\]/g,'') + ' · ' + v.dwSkillVirtualRoleID]);
    choices.push(['原生图标 · 优先于模板',icon],['装备触发技能',select([[0,'无技能'],...roles],
      a.dwSkillVirtualRoleID ?? src.dwSkillVirtualRoleID ?? 0,v => {
        if (v===(src.dwSkillVirtualRoleID || 0)) {
          delete a.dwSkillVirtualRoleID; delete a.stSkillInfo;
        } else {
          a.dwSkillVirtualRoleID=v;
          a.stSkillInfo=v ? {...cat.vroles.find(x => x.dwSkillVirtualRoleID===v).stSkillInfo} : {iID:0,iPriority:0};
        }
      })]);
    for (const [key,node] of choices) { const label=el('label',key);label.append(node);g.append(label); }
    edit(g,'价格',a,'dwPrice',src.dwPrice,cost);
    edit(g,'品质 0–3',a,'iQuality',src.iQuality);
    parent.append(price,parts);
    edit(parent,'装备描述',a,'szDescription',src.szDescription || '');
    const attrs = grid();
    fold(parent,'属性 · 展开编辑').append(attrs);
    for (const k of cat.armStats) if (k !== 'dwPrice') edit(attrs,k,a,k,src[k] || 0);
    parent.append(el('h3','唯一被动 · 优先级高者生效，同级先装备者生效'),passive);
    const base = src.astBuffList || [];
    let buffs = structuredClone(a.astBuffList || base);
    function updateBuffs() {
      if (same(buffs,base)) delete a.astBuffList;
      else a.astBuffList = buffs;
      passive.classList.toggle('changed',!!a.astBuffList);
      passive.querySelector('small')?.remove();
      if (a.astBuffList) {
        const describe = values => values.map(b => b.iID + '/' + b.iPriority + '/' + b.iBuffID + ' ' + b.szDesc).join('，') || '无';
        passive.append(el('small','组 / 优先级 / Buff　' + describe(base) + ' → ' + describe(buffs),'good'));
      }
    }
    function drawBuffs() {
      passive.replaceChildren();
      updateBuffs();
      buffs.forEach((b,i) => {
        const line = row(), groups = Object.entries(cat.groups).map(([id,items]) =>
          [id,'组 ' + id + ' · ' + [...new Set(items.map(x => x.szName + '(' + x.iPriority + ')'))].join('、')]);
        if (!cat.groups[b.iID]) groups.unshift([b.iID,'分组 ' + b.iID]);
        const used = new Set(allArms().flatMap(x => (merged(x.dwID).astBuffList || []).map(v => v.iID)));
        let free=101; while (used.has(free)) free++;
        groups.push([free,'新建分组 ' + free]);
        line.append(select(groups,b.iID,id => {
          b.iID=id;
          if (cat.groups[id]) b.iBuffID=cat.groups[id][0].iBuffID;
          updateBuffs();drawBuffs();
        }));
        for (const [key,label] of [['iID','分组'],['iPriority','优先级'],['iBuffID','Buff ID']]) {
          const n=input(b[key],label,true), l=el('label',label);
          if (key === 'iBuffID') n.setAttribute('list','buff-ids');
          n.oninput=() => { b[key]=n.valueAsNumber;updateBuffs(); };
          l.append(n);line.append(l);
        }
        const desc=input(b.szDesc,'被动描述');
        desc.oninput=() => { b.szDesc=desc.value;updateBuffs(); };
        line.append(desc,button('移除',() => { buffs.splice(i,1);updateBuffs();drawBuffs(); }));
        passive.append(line);
      });
      if (buffs.length<3) passive.append(button('添加被动',() => {
        buffs.push({iID:101,iPriority:1,iBuffID:0,szDesc:''});updateBuffs();drawBuffs();
      }));
      if (base.length || buffs.length || a.astBuffList) passive.append(button('恢复被动',() => {
        buffs=structuredClone(base);updateBuffs();drawBuffs();
      }));
    }
    drawParts(); drawBuffs();
    buffEditor(parent);
    if (!custom) parent.append(button('重置整件装备',() => {
      patch.shops=patch.shops.filter(s => s.wArmID!==a.dwID);
      for (const k of Object.keys(a)) if (k !== 'dwID') delete a[k];
      parent.replaceChildren(el('h3',src.szName));armEditor(parent,src,a,false);
    }));
    shop(parent,a);
  }
  function buffEditor(parent) {
    const panel=fold(parent,'Buff 数值与克隆 · 所有引用该 ID 的装备和技能生效');
    const bar=row(), template=input('','原版 Buff ID',true), target=input('','克隆到新 ID（留空修改原版）',true);
    template.setAttribute('list','buff-ids');
    const body=el('div');
    function show(b) {
      const src=cat.buffs[b.clone_from || b.iId], g=grid();
      const title=el('strong','Buff ' + b.iId + (b.clone_from ? ' ← ' + b.clone_from : '') + '　' + src.szDesc);
      body.replaceChildren(title,g,button('撤销此 Buff 改动',() => {
        patch.buffs=patch.buffs.filter(v => v!==b);body.replaceChildren();list();
      }));
      edit(g,'持续时间 iBuffTime',b,'iBuffTime',src.iBuffTime);
      for (let i=1;i<=3;i++) {
        const k='iTriggerIntParams'+i;
        edit(g,'触发参数 '+i,b,k,src[k]);
      }
    }
    const choices=row();
    function list() {
      choices.replaceChildren();
      for (const b of patch.buffs) choices.append(button('Buff ' + b.iId,() => show(b)));
    }
    bar.append(template,target,button('编辑 / 克隆',() => {
      const id=template.valueAsNumber, dest=target.value === '' ? id : target.valueAsNumber;
      if (!cat.buffs[id] || !Number.isInteger(dest) || dest<=0 || (target.value && cat.buffs[dest]))
        throw new Error('请选择有效原版 ID 和未占用的新 ID');
      const b=entry(patch.buffs,'iId',dest);
      if (dest!==id && b.clone_from && b.clone_from!==id) throw new Error('该 ID 已被另一模板使用');
      if (dest!==id) b.clone_from=id;
      show(b);list();
    }));
    panel.append(bar,choices,body);list();
  }
  function shop(parent,a) {
    const cells=el('div','','cells');
    parent.append(el('h3','商店位置 · 三图同步 1 / 1902 / 1908'),cells);
    const taken = new Map();
    for (const s of [...cat.shops,...patch.shops]) taken.set(s.iMapID + '/' + s.wArmID,s);
    for (let y=1;y<=15;y++) for (let x=1;x<=3;x++) {
      const here=[...taken.values()].filter(s => s.bListID_X===x && s.bListID_Y===y && merged(s.wArmID).bArmType===a.bArmType);
      const mine=here.some(s => s.wArmID===a.dwID);
      const busy=here.filter(s => s.wArmID!==a.dwID);
      const label=busy.length ? [...new Set(busy.map(s => merged(s.wArmID).szName))].join('/') : mine ? '已选' : '空位';
      const cell=button(x + '·' + y + '　' + label,() => {
        patch.shops=patch.shops.filter(s => s.wArmID!==a.dwID);
        for (const iMapID of maps) patch.shops.push({iMapID,wArmID:a.dwID,bListID_X:x,bListID_Y:y});
        cells.remove(); parent.lastChild.remove(); shop(parent,a);
      },mine ? 'primary' : '');
      cell.disabled=!!busy.length;
      cells.append(cell);
    }
  }
  function customArm() {
    const bar=row(), items=patch.arms.filter(customId);
    page.append(bar);
    bar.append(button('＋ 新建装备',() => {
      let id=9000;
      const used=new Set([...cat.occupied,...allArms().map(a => a.dwID)]);
      while (used.has(id)) id=id===9999 ? 50000 : id+1;
      if (id>59999) throw new Error('自定义装备 ID 已满');
      patch.arms.push({dwID:id,szName:'新装备 ' + id,bArmType:1,dwPrice:500,iQuality:1,szIcon:cat.arms[0].szIcon});
      current=id;renderTab();
    },'primary'));
    if (!items.length) return;
    const a=items.find(x => x.dwID===current) || items[0];
    bar.append(select(armOptions(items),a.dwID,v => { current=v;renderTab(); }),button('删除自定义装备',() => {
      patch.arms=patch.arms.filter(v => v!==a);
      patch.shops=patch.shops.filter(s => s.wArmID!==a.dwID);
      renderTab();
    }));
    armEditor(page,{dwPrice:0,iQuality:0},a,true);
  }
  async function releases() {
    const draft=clean(), checks=el('div'), actions=row(), history=el('div');
    const diff=fold(page,'草稿与当前全量的差异',true);
    for (const [key,title] of [['skills','技能'],['arms','装备'],['shops','商店'],['buffs','Buff']]) {
      const id=v => v.dwID ?? v.iId ?? (v.iMapID + '/' + v.wArmID);
      const byId=list => new Map((list || []).map(v => [id(v),v]));
      const old=byId(state.published.patch[key]), fresh=byId(draft[key]);
      for (const k of new Set([...old.keys(),...fresh.keys()])) {
        const a=old.get(k), b=fresh.get(k);
        if (same(a,b)) continue;
        const d=fold(diff,title + ' ' + k + ' · ' + (!a ? '新增覆盖' : !b ? '恢复原版' : '修改'));
        for (const field of new Set([...Object.keys(a || {}),...Object.keys(b || {})])) {
          if (!same(a?.[field],b?.[field])) d.append(el('pre',field + '　' +
            (JSON.stringify(a?.[field]) ?? '原版') + ' → ' + (JSON.stringify(b?.[field]) ?? '原版')));
        }
      }
    }
    if (diff.children.length===1) diff.append(el('small','无差异'));
    const notes=el('textarea'), white=input(accounts,'灰度账号，用逗号或空格分隔');
    notes.value=log;notes.placeholder='更新日志';notes.oninput=() => log=notes.value;
    white.oninput=() => accounts=white.value;
    page.append(el('h3','发布前检查'),checks,el('h3','更新日志与灰度名单'),notes,white,actions,el('h3','历史快照'),history);
    async function action(path,body) {
      const result=await call(path,body);
      if (!result) return;
      setState(result);
      toast('操作成功');renderTab();
    }
    function rollback(rev) {
      return button(rev ? '回滚 r' + rev : '回滚纯原版',() => {
        if (confirm('将覆盖草稿、清除灰度并发布新版本，确认回滚至 r' + rev + '？')) return action('rollback',{targetRev:rev});
      });
    }
    if (state.canary) actions.append(button('撤销灰度',() => action('canary',{clear:true})));
    history.append(rollback(0));
    for (const r of state.history) {
      const line=row();
      line.append(rollback(r.rev),el('span',date(r.ts) + (r.canary_accounts.length ? ' · 灰度　' : ' · 全量　') + r.changelog));
      history.append(line);
    }
    const result=await call('draft',{patch:draft,validate_only:true});
    if (!result || !checks.isConnected) return;
    for (const c of result.checks) {
      const messages=[...c.errors,...c.warnings];
      checks.append(el('p','● ' + c.name + (messages.length ? '　' + messages.join(' / ') : '　通过'),
        c.errors.length ? 'bad' : c.warnings.length ? 'warn' : 'good'));
    }
    if (!result.valid) return;
    actions.prepend(button('保存草稿',() => action('draft',{patch:draft})),
      button('发布灰度',() => action('canary',{patch:draft,accounts:accounts.split(/[，,\s]+/).filter(Boolean),changelog:log})),
      button('全量发布',() => {
        if (confirm('确认发布当前差异至全部账号并清除灰度？')) return action('publish',{patch:draft,changelog:log});
      },'primary'));
  }
  function renderTab() {
    generation++;
    page.replaceChildren();
    [...tabs.children].forEach((v,i) => v.setAttribute('aria-pressed',String(i===tab)));
    if (tab<2) picker(tab===0);
    else if (tab===2) customArm();
    else releases().catch(e => toast(e.message,true));
  }
  names.forEach((name,i) => tabs.append(button(name,() => { tab=i;renderTab(); })));
  async function open() {
    if (!state) {
      const token=++generation;
      const [info,data]=await Promise.all([call('catalog'),call('state')]);
      if (!info || !data || token!==generation) return;
      cat=info.catalog;
      setState(data);
      for (const icon of cat.icons) $('arm-icons').append(new Option(icon,icon));
      for (const [id,b] of Object.entries(cat.buffs)) $('buff-ids').append(new Option(b.szDesc,id));
      renderTab();
    }
    root.hidden=false;
    root.scrollIntoView();
  }
  $('open-balance').onclick=() => run($('open-balance'),open);
  return {
    open,
    clear() {
      generation++; state=cat=patch=null; root.hidden=true; log=accounts='';
      page.replaceChildren(); $('arm-icons').replaceChildren(); $('buff-ids').replaceChildren(); $('balance-status').textContent='';
    }
  };
}
const balanceUI=balancePanel();
`;
