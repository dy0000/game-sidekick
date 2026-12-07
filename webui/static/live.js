import { $, api, escapeHtml, toast, setStatus, currentLiveGame, gameProfile } from './common.js';
import { handleVoiceEvents } from './voice.js';

let lastEventSeq = 0;
let lastSessionId = '';
let currentEvents = [];
let lastPeerPermSpecs = null;
let lastLivePeers = [];
let voiceEventsPrimed = false;
let renderedGame = '';

function renderPermButtons(specs) {
  $('permButtons').innerHTML = specs.map(({key, label}) => `
    <div class="perm"><span>${escapeHtml(label)}</span>
      <span class="seg"><button class="on" data-control="set_perms" data-key="${escapeHtml(key)}" data-enabled="true">开启</button><button class="off" data-control="set_perms" data-key="${escapeHtml(key)}" data-enabled="false">关闭</button></span>
    </div>`).join('');
}

function receiptMessage(res, okText) {
  if (res.command_status === 'committed') return [true, res.detail || (okText + '，伙伴已确认')];
  if (res.command_status === 'accepted') return [true, res.detail || (okText + '，等待伙伴确认')];
  if (res.ok === true) return [true, res.reply || okText];
  return [false, res.detail || ('被拒绝：' + (res.rejection_code || res.error || '未知原因'))];
}

async function sendCtrl(payload) {
  const out = $('liveActionOut');
  try {
    const peerId = $('liveTargetPeer')?.value || '';
    const game = currentLiveGame();
    const req = { command_id: crypto.randomUUID(), ...payload };
    if (peerId && !req.peer_id) req.peer_id = peerId;
    if (game) req.game = game;
    const res = await api('/api/live/control', req);
    const [ok, msg] = receiptMessage(res, '指令已派发');
    setStatus(out, ok ? 'ok' : 'err', `<div>${escapeHtml(msg)}<pre>${escapeHtml(JSON.stringify(res, null, 2))}</pre></div>`);
    toast(msg, !ok);
    refreshLive();
  } catch (e) {
    setStatus(out, 'err', escapeHtml(e.message));
    toast(e.message, true);
  }
}

$('tab-live').addEventListener('click', e => {
  const button = e.target.closest('button[data-control], button[data-summon]');
  if (!button) return;
  if (button.hasAttribute('data-summon')) { summonPartnerNow(); return; }
  const data = button.dataset;
  const request = { op: data.control };
  if (data.key) request.key = data.key;
  if (data.enabled) request.enabled = data.enabled === 'true';
  if (data.peerId) request.peer_id = data.peerId;
  if (data.control === 'set_budget') request.gold_limit = Number($('liveBudget').value);
  sendCtrl(request);
});

async function sendLiveChat(text, mode) {
  if (!text) return;
  const peerId = $('liveTargetPeer')?.value || '';
  const game = currentLiveGame();
  const out = $('liveActionOut');
  try {
    const req = { command_id: crypto.randomUUID(), mode, text };
    if (peerId) req.peer_id = peerId;
    if (game) req.game = game;
    const res = await api('/api/live/chat', req);
    const [ok, msg] = receiptMessage(res, '消息已发送');
    setStatus(out, ok ? 'ok' : 'err', `<div>${escapeHtml(msg)}<pre>${escapeHtml(JSON.stringify(res, null, 2))}</pre></div>`);
    toast(msg, !ok);
    refreshLive();
    return ok;
  } catch (e) {
    setStatus(out, 'err', escapeHtml(e.message));
  }
}
async function sendChat() {
  const input = $('liveChatText');
  const draft = input.value;
  if (await sendLiveChat(draft.trim(), $('liveChatMode').value) && input.value === draft) input.value = '';
}
$('btnSendChat').onclick = sendChat;
$('liveChatText').onkeydown = e => { if (e.key === 'Enter') sendChat(); };

function renderQuickActions(actions) {
  $('quickActions').style.display = actions.length ? '' : 'none';
  $('commandButtons').replaceChildren(...actions.map(command => {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'btn sm';
    button.textContent = command;
    button.onclick = () => sendLiveChat(command, 'advice');
    return button;
  }));
}

function pct(a, b) { const x = Number(a), y = Number(b); return y > 0 && Number.isFinite(x) ? Math.max(0, Math.min(100, x / y * 100)) : 0; }

function renderStats(obs, gameId) {
  const clk = obs?.live_state?.clock || {};
  const host = obs?.live_state?.host || {};
  const gd = obs?.game_data || {};
  const style = gameProfile(gameId).ui;
  const stats = style.stats === 'camp'
    ? (obs && obs.ready ? [
        ['世界时间', clk.date || `第 ${clk.day ?? 1} 天`, gd.phase || ''],
        ['房主', host.name || '-', host.location || style.host_location],
        ['在线伙伴', (obs.live_state?.peers || []).length, '位 AI 伙伴'],
        ['自动召唤', gd.auto_summon !== false ? '已开启' : '已关闭', '进房自动到营地'],
      ] : [['世界时间', '-', style.offline_stats], ['房主', '-', ''], ['在线伙伴', 0, '位'], ['自动召唤', $('liveAutoSummon')?.checked !== false ? '已开启' : '已关闭', '']])
    : style.stats === 'world' ? [
        ['世界时间', clk.date || (clk.day != null ? '第 ' + clk.day + ' 天' : '-'), clk.phase || ''],
        ['房主', host.name || '-', host.location || ''],
        ['在线伙伴', obs?.live_state?.peers?.length ?? 0, '位 AI 伙伴'],
      ] : (obs ? [
        ['游戏时间', clk.date || (clk.day != null ? `第 ${clk.day} 天` : '-'), clk.time != null ? String(clk.time).padStart(4, '0').replace(/(\d\d)(\d\d)$/, '$1:$2') : ''],
        ['房主', host.name || '-', host.location || ''],
        ['待浇水', gd.dry_crops ?? 0, '块干土'],
        ['可收获', gd.ripe_crops ?? 0, '株成熟作物'],
      ] : [['游戏时间', '-', '未连接'], ['房主', '-', ''], ['待浇水', '-', ''], ['可收获', '-', '']]);
  $('liveStats').innerHTML = stats.map(([k, v, s]) => `<div class="stat"><div class="k">${escapeHtml(k)}</div><div class="v">${escapeHtml(v)}</div><div class="s">${escapeHtml(s)}</div></div>`).join('');
}

function renderPeerPermButtons(specs, peers) {
  const wrap = $('peerQuickPerms');
  const box = $('peerPermButtons');
  if (!wrap || !box) return;
  if (!specs || !specs.length) { wrap.style.display = 'none'; return; }
  wrap.style.display = '';
  const targetId = $('liveTargetPeer')?.value || '';
  const activePeer = peers.find(p => String(p.actor_id) === targetId) || peers[0];
  const activePerms = new Set(activePeer?.permissions || []);
  box.innerHTML = specs.map(s => {
    const on = activePeer ? activePerms.has(s.key) : !!s.default;
    return `<button type="button" class="btn sm ${on ? 'primary' : ''}" data-control="set_perms" data-key="${escapeHtml(s.key)}" data-enabled="${!on}">${escapeHtml(s.label)}：${on ? '开' : '关'}</button>`;
  }).join('');
}

function renderPeers(peers, gameId) {
  const box = $('peersBox');
  const ui = gameProfile(gameId).ui;
  if (!peers.length) {
    const autoOn = $('liveAutoSummon')?.checked !== false;
    box.innerHTML = `<div class="empty" style="grid-column:1/-1;"><svg width="28" height="28" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><circle cx="12" cy="8" r="5"/><path d="M20 21a8 8 0 0 0-16 0"/></svg>
      <div>还没有 AI 伙伴在线</div>
      <div class="muted">${ui.auto_summon && !autoOn ? '当前已关闭自动召唤，可随时点击下方按钮手动召唤 AI 伙伴进房' : escapeHtml(ui.empty_summary)}</div>
      <div style="margin-top:10px;"><button type="button" class="btn primary sm" data-summon>+ 手动召唤 AI 伙伴进房</button></div></div>`;
    return;
  }
  box.innerHTML = peers.map(p => {
    const v = p.vitals || {};
    const st = pct(v.energy, v.max_energy), hp = pct(v.hp, v.max_hp);
    const perms = (p.permissions || []).map(x => '<span class="tag">' + escapeHtml(ui.permission_labels?.[x] || x) + '</span>').join('');
    return `
    <div class="peer">
      <div class="peer-head">
        <div class="peer-av ${p.running ? '' : 'paused'}">${escapeHtml((p.name || '?').slice(0, 1))}</div>
        <div style="flex:1;min-width:0;">
          <div class="peer-name">${escapeHtml(p.name)}</div>
          <div class="peer-sub">${escapeHtml(p.persona || '')} · ${escapeHtml(p.active_job || '待命')}</div>
        </div>
        <span class="pill ${p.blocked_reason ? 'bad' : p.running ? 'ok' : 'warn'}">${p.blocked_reason ? '需关注' : p.running ? '运行中' : '已暂停'}</span>
      </div>
      <div class="meter"><div class="meter-k"><span>${escapeHtml(ui.energy_label)}</span><span>${escapeHtml(v.energy ?? '-')} / ${escapeHtml(v.max_energy ?? '-')}</span></div><div class="bar ${st < 30 ? 'low' : ''}"><i style="width:${st}%"></i></div></div>
      <div class="meter"><div class="meter-k"><span>生命</span><span>${escapeHtml(v.hp ?? '-')} / ${escapeHtml(v.max_hp ?? '-')}</span></div><div class="bar hp"><i style="width:${hp}%"></i></div></div>
      <div class="peer-meta">
        <div>位置<b>${escapeHtml(p.location || '-')}</b></div>
        <div>空槽<b>${escapeHtml(p.free_slots ?? '-')}</b></div>
        ${ui.budget ? `<div>预算<b>${escapeHtml(p.daily_gold_limit ?? 0)}g</b></div>` : `<div>状态<b>${p.running ? escapeHtml(ui.running_text || '运行中') : '已暂停'}</b></div>`}
      </div>
      ${ui.play_along ? `<div class="row" style="margin-top:10px;justify-content:space-between;align-items:center;">
        <span class="muted" style="font-size:12px;">${p.play_along ? '模式：跟随陪玩' : '模式：自主活动'}</span>
        <button type="button" class="btn sm ${p.play_along ? 'primary' : ''}" data-control="set_play_along" data-enabled="${!p.play_along}" data-peer-id="${escapeHtml(p.actor_id || '')}">${p.play_along ? '跟随陪玩：开' : '跟随陪玩：关'}</button>
      </div>` : ''}
      ${p.blocked_reason ? `<div class="status-box err" style="margin-top:12px;">${escapeHtml(p.blocked_reason)}</div>` : ''}
      <div class="peer-perms">${perms || '<span class="muted">暂无授权</span>'}</div>
    </div>`;
  }).join('');
}

function renderEvents() {
  const ul = $('liveEvents');
  if (!currentEvents.length) { ul.innerHTML = '<li class="meta">暂无事件</li>'; return; }
  ul.innerHTML = currentEvents.slice().reverse().map(e => {
    const t = e.at ? new Date(e.at).toLocaleTimeString() : '';
    const text = String(e.text ?? '');
    const who = e.actor_name && !text.startsWith(e.actor_name) ? `<span class="who">${escapeHtml(e.actor_name)}</span>` : '';
    const source = e.kind === 'peer_chat' && ({local:'本地规则', model:'内置模型', external:'外部 AI'})[e.data?.source];
    return `<li class="${escapeHtml(e.kind)}">${who}${escapeHtml(text)}
      <div class="meta">#${escapeHtml(e.seq)} · ${escapeHtml(source || e.kind)}${t ? ' · ' + escapeHtml(t) : ''}</div></li>`;
  }).join('');
}

async function summonPartnerNow() {
  const btn = $('btnLiveSummon');
  const out = $('liveActionOut');
  if (btn) btn.disabled = true;
  try {
    const res = await api('/api/live/summon', { game: currentLiveGame() });
    const [ok, msg] = receiptMessage(res, '正在召唤 AI 伙伴进房');
    if (out) setStatus(out, ok ? 'ok' : 'err', `<div>${escapeHtml(msg)}<pre>${escapeHtml(JSON.stringify(res, null, 2))}</pre></div>`);
    toast(msg, !ok);
    setTimeout(refreshLive, 1200);
  } catch (e) {
    if (out) setStatus(out, 'err', escapeHtml(e.message));
    toast('召唤失败：' + e.message, true);
  } finally {
    if (btn) btn.disabled = false;
  }
}

async function toggleLiveAutoSummon(enabled) {
  const elLive = $('liveAutoSummon');
  const elCfg = $('cfgAutoSummon');
  try {
    const res = await api('/api/live/auto-summon', { enabled: !!enabled, game: currentLiveGame() });
    const on = !!res.auto_summon;
    if (elLive) elLive.checked = on;
    if (elCfg) elCfg.checked = on;
    toast(res.detail || (on ? '已开启进房自动召唤' : '已关闭进房自动召唤'));
    refreshLive();
  } catch (e) {
    if (elLive) elLive.checked = !enabled;
    toast('切换失败：' + e.message, true);
  }
}
$('btnLiveSummon').onclick = summonPartnerNow;
$('liveAutoSummon').addEventListener('change', e => toggleLiveAutoSummon(e.target.checked));
$('liveGameSelect').addEventListener('change', () => { lastSessionId = ''; lastEventSeq = 0; currentEvents = []; voiceEventsPrimed = false; refreshLive(); });
$('liveTargetPeer').onchange = () => renderPeerPermButtons(lastPeerPermSpecs, lastLivePeers);

async function refreshLive() {
  try {
    const reqGame = currentLiveGame();
    const qs = `?after=${lastEventSeq}${reqGame ? '&game=' + encodeURIComponent(reqGame) : ''}`;
    const data = await api('/api/live' + qs);
    if (reqGame !== currentLiveGame()) return;
    const activeGame = data.game_id;
    const profile = gameProfile(activeGame);
    const ui = profile.ui;
    const peers = data.connected ? data.observe.live_state?.peers || [] : [];
    const specs = data.permission_specs || profile.permission_specs;
    lastPeerPermSpecs = ui.peer_permissions ? specs : null;
    lastLivePeers = peers;
    $('liveHeading').textContent = profile.title;
    $('liveBudgetGroup').style.display = ui.budget ? '' : 'none';
    $('liveDismiss').style.display = ui.dismiss ? '' : 'none';
    $('liveDismiss').textContent = ui.dismiss_label || '暂别营地';
    $('liveAutoSummon').closest('label').style.display = ui.auto_summon ? '' : 'none';
    if (renderedGame !== activeGame) renderQuickActions(ui.quick_actions || []);
    renderedGame = activeGame;
    $('permButtons').style.display = ui.peer_permissions ? 'none' : '';
    if (!ui.peer_permissions) renderPermButtons(specs);
    $('peerPermLabel').textContent = ui.peer_permissions_label || '伙伴快捷权限';
    $('permCardTitle').textContent = ui.permission_title || '能力授权';
    $('permCardSub').textContent = ui.permission_sub || '即时开关，撤销会立刻中断相关操作';
    if (typeof data.auto_summon === 'boolean') {
      if ($('liveAutoSummon')) $('liveAutoSummon').checked = data.auto_summon;
    }
    const badge = $('liveBadge');
    if (!data.connected) {
      badge.className = 'pill off';
      badge.textContent = ui.offline_badge || '游戏未连接';
      $('liveSummary').textContent = ui.offline_summary.replace('{auto}', data.auto_summon !== false ? '已开启' : '已关闭');
      renderStats(null, activeGame);
      renderPeers([], activeGame);
      renderPeerPermButtons(lastPeerPermSpecs, lastLivePeers);
      return;
    }
    const obs = data.observe;
    const sid = String(obs.session_id || '');
    if (sid && sid !== lastSessionId) {
      lastSessionId = sid;
      lastEventSeq = 0;
      currentEvents = [];
    }
    badge.className = 'pill ok';
    badge.textContent = `${ui.online_badge || '已连接'} · ${peers.length} 位伙伴`;
    const extraText = ui.stats === 'camp'
      ? ` · ${obs.game_data?.season || ''} ${obs.game_data?.phase || ''} · 自动召唤：${data.auto_summon !== false ? '开' : '关'}`
      : (obs.role === 'coop_host' && typeof obs.game_data?.cabin_count === 'number'
        ? ` · 小屋 ${obs.game_data.cabin_count} 间 · 自动召唤：${data.auto_summon !== false ? '开' : '关'}`
        : '');
    $('liveSummary').textContent = `角色：${obs.role === 'coop_host' ? '房主' : obs.role === 'coop_partner' ? '伙伴' : obs.role} · 在线 ${obs.game_data?.online_count ?? 1} 人${extraText}`;
    renderStats(obs, activeGame);

    const sel = $('liveTargetPeer');
    const prev = sel.value;
    sel.innerHTML = peers.length <= 1
      ? '<option value="">自动（仅 1 位伙伴在线时）</option>'
      : '<option value="">请选择目标伙伴</option>';
    peers.forEach(p => {
      const opt = document.createElement('option');
      opt.value = String(p.actor_id || '');
      opt.textContent = `${p.name || p.actor_id}`;
      sel.appendChild(opt);
    });
    if (prev && Array.from(sel.options).some(o => o.value === prev)) sel.value = prev;
    else if (peers.length >= 1) sel.value = String(peers[0].actor_id || '');

    renderPeers(peers, activeGame);
    renderPeerPermButtons(lastPeerPermSpecs, lastLivePeers);

    const evs = data.events?.events || [];
    const prevSeq = lastEventSeq;
    if (evs.length > 0) {
      lastEventSeq = Math.max(lastEventSeq, data.events.next_cursor || lastEventSeq);
      currentEvents = currentEvents.concat(evs).slice(-60);
      if (voiceEventsPrimed) handleVoiceEvents(evs);
    }
    // Only mark primed once caught up to the event tail (prevents speaking >30 historical events on mid-session attach)
    if (!voiceEventsPrimed) {
      if (evs.length < 30 || lastEventSeq <= prevSeq) {
        voiceEventsPrimed = true;
      }
    }
    renderEvents();
  } catch (e) {
    $('liveBadge').className = 'pill bad';
    $('liveBadge').textContent = '连接异常';
  }
}
$('btnRefreshLive').onclick = refreshLive;


export { refreshLive, receiptMessage };
