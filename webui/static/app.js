import { $, AVATAR_COLORS, api, escapeHtml, toast, setStatus, currentLiveGame, loadGames, gameProfile } from './common.js';
import { refreshLive } from './live.js';
import { loadVoiceSettings, saveVoiceSettings, pollDaemonStatus } from './voice.js';

let presets = [];
const PAGES = {
  model: ['模型与密钥', '选择大模型服务并测试连通性；不填密钥也能用本地规则开玩。'],
  persona: ['人格与记忆', '给 AI 搭子挑一个性格，再决定它记住什么。'],
  voice: ['语音与 TTS', '直接开口和 AI 搭子聊天、指挥干活，并让搭子出声回复你。'],
  live: ['实时联机', '查看帮手在做什么，随时语音对讲或远程调整。'],
  ai: ['AI / MCP 接入', '让 Claude、Cursor 等外部 AI 直接参与你的农场。'],
};

// ---------- Navigation ----------
let settingsProfile;
function showTab(name) {
  if (settingsProfile?.ui.camp_console && name === 'ai') name = 'live';
  document.querySelectorAll('.nav-item').forEach(b => b.classList.toggle('active', b.dataset.tab === name));
  document.querySelectorAll('.tab').forEach(t => t.classList.toggle('active', t.id === 'tab-' + name));
  $('pageTitle').textContent = PAGES[name][0];
  $('pageDesc').textContent = PAGES[name][1];
  if (name === 'persona') { loadMemories(); if (usesSharedMemory()) testMemoryProvider(); }
  if (name === 'voice') loadVoiceSettings();
  if (name === 'live') refreshLive();
  if (name === 'ai') loadIntegration();
  history.replaceState(null, '', '#' + name);
  window.scrollTo({ top: 0 });
}
document.querySelectorAll('.nav-item').forEach(btn => btn.onclick = () => showTab(btn.dataset.tab));

// ---------- Selectable tiles bound to hidden selects ----------
function renderSelectTiles(selectId, boxId, tall) {
  const sel = $(selectId), box = $(boxId);
  box.innerHTML = '';
  Array.from(sel.options).forEach((opt, i) => {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'tile' + (tall ? ' tall' : '') + (sel.value === opt.value ? ' active' : '');
    b.innerHTML = `<div class="av" style="background:${AVATAR_COLORS[i % AVATAR_COLORS.length]}">${escapeHtml(opt.textContent.trim().slice(0, 1))}</div>
      <div><b>${escapeHtml(opt.textContent)}</b><span>${escapeHtml(opt.dataset.desc || '')}</span></div>`;
    b.onclick = () => { sel.value = opt.value; renderSelectTiles(selectId, boxId, tall); sel.dispatchEvent(new Event('change')); };
    box.appendChild(b);
  });
}

function normalizePersonaPreset(name) {
  return ({ '农场搭子': '农场伙伴', '钓鱼搭子': '钓鱼伙伴', '冒险搭子': '冒险伙伴' })[name] || name;
}
function isPersonaPreset(name) {
  const value = normalizePersonaPreset(name);
  return value !== '__custom__' && Array.from($('cfgPersona').options).some(opt => opt.value === value);
}
function hasCustomPersonaOverrides() {
  const name = $('cfgPersonaName').value.trim();
  const isBuiltIn = !name || isPersonaPreset(name);
  return !isBuiltIn
    || !!$('cfgPersonaRole').value.trim()
    || !!$('cfgPersonaStyle').value.trim()
    || !!$('cfgPersonaPrompt').value.trim()
    || !!$('cfgPersonaBias').value;
}

function renderPersonaTiles(forceCustom = false) {
  const sel = $('cfgPersona'), box = $('personaTiles');
  const customActive = forceCustom || hasCustomPersonaOverrides();
  const curName = $('cfgPersonaName').value.trim() || settingsProfile.persona;
  const sharing = $('cfgSharedMemory');
  if (sharing.checked && sharing.dataset.persona !== curName) {
    sharing.checked = false;
    clearMemoryStatus();
  }
  const normalizedName = normalizePersonaPreset(curName);
  sel.value = customActive ? '__custom__' : normalizedName;
  box.innerHTML = '';
  Array.from(sel.options).forEach((opt, i) => {
    const isCustomOpt = opt.value === '__custom__';
    const active = isCustomOpt ? customActive : (!customActive && sel.value === opt.value);
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'tile tall' + (active ? ' active' : '');
    const avText = isCustomOpt ? '自' : opt.textContent.trim().slice(0, 1);
    const title = isCustomOpt && customActive && !isPersonaPreset(curName) ? curName : opt.textContent;
    b.innerHTML = `<div class="av" style="background:${AVATAR_COLORS[i % AVATAR_COLORS.length]}">${escapeHtml(avText)}</div>
      <div><b>${escapeHtml(title)}</b><span>${escapeHtml(opt.dataset.desc || '')}</span></div>`;
    b.onclick = () => {
      if (isCustomOpt) {
        renderPersonaTiles(true);
        $('cfgPersonaName').focus();
        $('cfgPersonaName').select();
      } else {
        $('cfgPersonaName').value = opt.value;
        $('cfgPersonaRole').value = '';
        $('cfgPersonaStyle').value = '';
        $('cfgPersonaPrompt').value = '';
        $('cfgPersonaBias').value = '';
        renderPersonaTiles(false);
      }
    };
    box.appendChild(b);
  });
  $('customPersonaBox').classList.toggle('active', customActive);
  const badge = $('customPersonaBadge');
  badge.className = 'pill ' + (customActive ? 'ok' : 'off');
  badge.textContent = customActive ? '自定义生效' : '预设模式';
  $('btnResetCustomPersona').style.display = customActive ? '' : 'none';
}
['cfgPersonaName', 'cfgPersonaRole', 'cfgPersonaStyle', 'cfgPersonaPrompt'].forEach(id => {
  $(id).addEventListener('input', () => renderPersonaTiles(false));
});
$('cfgPersonaBias').addEventListener('change', () => renderPersonaTiles(false));
$('btnResetCustomPersona').onclick = () => {
  $('cfgPersonaName').value = settingsProfile.persona;
  $('cfgPersonaRole').value = '';
  $('cfgPersonaStyle').value = '';
  $('cfgPersonaPrompt').value = '';
  $('cfgPersonaBias').value = '';
  renderPersonaTiles(false);
  toast('已恢复默认「农场伙伴」预设');
};

function setApiMode(mode) {
  const m = mode === 'responses' ? 'responses' : 'chat_completions';
  $('cfgApiMode').value = m;
  document.querySelectorAll('#apiModeSeg .mode-btn').forEach(b => b.classList.toggle('active', b.dataset.mode === m));
}
document.querySelectorAll('#apiModeSeg .mode-btn').forEach(b => { b.onclick = () => setApiMode(b.dataset.mode); });

function renderPresets() {
  const bar = $('presetBar');
  const cur = $('envBaseUrl').value.trim().replace(/\/+$/, '');
  bar.innerHTML = '';
  presets.forEach((p, i) => {
    const active = p.base_url ? cur === p.base_url.replace(/\/+$/, '') : !presets.some(x => x.base_url && cur === x.base_url.replace(/\/+$/, ''));
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'tile' + (active ? ' active' : '');
    const modeTag = p.api_mode === 'responses' ? ' · Responses' : '';
    b.innerHTML = `<div class="av" style="background:${AVATAR_COLORS[i % AVATAR_COLORS.length]}">${escapeHtml(p.name.slice(0, 1))}</div>
      <div><b>${escapeHtml(p.name)}</b><span>${escapeHtml((p.model || '自定义模型') + modeTag)}</span></div>`;
    b.onclick = () => {
      if (p.base_url) $('envBaseUrl').value = p.base_url;
      if (p.model) $('cfgModel').value = p.model;
      if (p.api_mode) setApiMode(p.api_mode);
      renderPresets();
      toast(`已套用：${p.name}`);
    };
    bar.appendChild(b);
  });
}
$('envBaseUrl').addEventListener('input', renderPresets);
$('btnEye').onclick = () => { const i = $('envApiKey'); i.type = i.type === 'password' ? 'text' : 'password'; };
$('btnClearKey').onclick = async () => {
  try {
    await api('/api/settings', { game: settingsProfile.id, together_dir: $('togetherDir').value.trim(), clear_api_key: true });
    await loadSettings();
    toast('已清除本地保存的 API Key');
  } catch (e) { toast('清除失败：' + e.message, true); }
};

const profileSettings = {
  brand_sub: document.querySelector('.brand-sub'),
  chat_placeholder: $('liveChatText'),
  chat_hint: $('liveChatHint'),
  voice_status: $('voiceLiveStatus'),
  directory_label: document.querySelector('label[for="togetherDir"] em'),
  live_tab: document.querySelector('.nav-item[data-tab="live"] .nav-text b'),
  live_tab_sub: document.querySelector('.nav-item[data-tab="live"] .nav-text span'),
  summon_label: $('cfgAutoSummon').closest('.switch-row').querySelector('div b'),
  summon_sub: $('cfgAutoSummon').closest('.switch-row').querySelector('div span'),
};
const defaultSettingsText = Object.fromEntries(Object.entries(profileSettings).map(([key, el]) =>
  [key, key === 'chat_placeholder' ? el.placeholder : el.textContent]));
const defaultPersonaOptions = [...$('cfgPersona').options].map(o => o.cloneNode(true));
const defaultLivePage = PAGES.live;

function renderProfileSettings(profile) {
  const ui = profile.ui;
  document.title = ui.console_title || defaultTitle;
  for (const [key, el] of Object.entries(profileSettings)) {
    el[key === 'chat_placeholder' ? 'placeholder' : 'textContent'] = ui[key] ?? defaultSettingsText[key];
  }
  $('cfgCoopMode').closest('label.field').style.display = ui.stats === 'farm' ? '' : 'none';
  $('cfgAutoSummon').closest('.switch-row').style.display = ui.auto_summon ? '' : 'none';
  $('cfgPersona').replaceChildren(...(ui.persona_options
    ? [...ui.persona_options, ['__custom__', '自己设定名字和说话风格']].map(([value, desc]) => {
      const option = new Option(value === '__custom__' ? '自定义人格' : value, value);
      option.dataset.desc = desc;
      return option;
    })
    : defaultPersonaOptions.map(o => o.cloneNode(true))));
  PAGES.live = ui.live_page || defaultLivePage;
}
const defaultTitle = document.title;

// ---------- Settings ----------
async function loadSettings(overrideDir) {
  const game = currentLiveGame();
  const s = overrideDir
    ? await api('/api/settings/select-dir', { dir: overrideDir, game })
    : await api('/api/settings?game=' + encodeURIComponent(game));
  settingsProfile = gameProfile(s.profile_game);
  if (s.fixed_profile && !game) $('liveGameSelect').value = settingsProfile.id;
  $('togetherDir').value = s.together_dir || '';
  renderProfileSettings(settingsProfile);
  $('dirHint').textContent = s.together_dir_exists
    ? `配置：${s.config_exists ? '已找到' : '保存后自动创建'} config.json · 密钥文件：${s.env_path}`
    : '配置目录尚不存在，首次保存时会自动创建。';
  $('keyMaskText').textContent = s.api_key_set ? `已配置 ${s.api_key_masked}` : '未设置 · 将使用本地规则';
  $('btnClearKey').style.display = s.api_key_set ? '' : 'none';
  $('envBaseUrl').value = s.base_url || 'https://api.deepseek.com';
  $('envApiKey').value = '';

  const c = s.config || {};
  $('cfgModel').value = c.Model || 'deepseek-chat';
  setApiMode(c.ModelApiMode || 'chat_completions');
  $('cfgCoopMode').value = c.CoopMode || 'auto';
  $('cfgAutoSummon').checked = c.CoopAutoSummon !== false;
  if ($('liveAutoSummon')) $('liveAutoSummon').checked = c.CoopAutoSummon !== false;
  $('cfgUseModel').checked = !!c.CoopUseModel;
  $('cfgMaxCalls').value = c.CoopMaxModelCallsPerDay ?? (settingsProfile.ui.placeholder_calls ?? 0);
  $('cfgTokenBudget').value = c.CoopModelTokenBudgetPerDay ?? (settingsProfile.ui.placeholder_tokens ?? 0);
  $('cfgPersonaName').value = c.CoopPersona || settingsProfile.persona;
  $('cfgPersonaRole').value = c.CoopPersonaRole || '';
  $('cfgPersonaStyle').value = c.CoopPersonaStyle || '';
  $('cfgPersonaPrompt').value = c.CoopPersonaPrompt || '';
  $('cfgPersonaBias').value = c.CoopPersonaBias || '';
  $('cfgCurfew').value = c.CoopCurfewTime ?? 2200;
  $('cfgOverlay').checked = !!c.AgentOverlay;
  $('cfgChat').checked = !!c.CoopChat;
  $('cfgPlayAlong').checked = !!c.CoopPlayAlong;
  $('cfgGoal').value = c.CoopGoal || '';
  $('cfgRemember').checked = !!c.CoopRemember;
  $('cfgSharedMemory').checked = c.CoopSharedMemory === true;
  $('cfgSharedMemory').dataset.persona = $('cfgPersonaName').value.trim() || settingsProfile.persona;
  $('cfgMemProvider').value = c.CoopMemoryProvider || 'local_json';
  $('cfgMemEndpoint').value = c.CoopMemoryEndpoint || '';
  $('cfgMemTokenFile').value = c.CoopMemoryTokenFile || '';

  presets = s.presets || [];
  renderPresets();
  renderPersonaTiles(false);
  renderSelectTiles('cfgMemProvider', 'memTiles', true);
  clearMemoryStatus();
  if ($('tab-persona').classList.contains('active') && usesSharedMemory()) testMemoryProvider();
}

async function saveSettings() {
  try {
    const parseIntOr = (el, fallback) => {
      const raw = el.value.trim();
      if (raw === '') return fallback;
      const n = Number(raw);
      return Number.isFinite(n) ? Math.trunc(n) : fallback;
    };
    const payload = {
      game: settingsProfile.id,
      together_dir: $('togetherDir').value.trim(),
      base_url: $('envBaseUrl').value.trim(),
      api_key: $('envApiKey').value.trim(),
      config: {
        Model: $('cfgModel').value.trim() || 'deepseek-chat',
        ModelApiMode: $('cfgApiMode').value || 'chat_completions',
        CoopMode: $('cfgCoopMode').value,
        CoopAutoSummon: $('cfgAutoSummon').checked,
        CoopUseModel: $('cfgUseModel').checked,
        CoopMaxModelCallsPerDay: parseIntOr($('cfgMaxCalls'), settingsProfile.ui.placeholder_calls ?? 0),
        CoopModelTokenBudgetPerDay: parseIntOr($('cfgTokenBudget'), settingsProfile.ui.placeholder_tokens ?? 0),
        CoopPersona: $('cfgPersonaName').value.trim() || settingsProfile.persona,
        CoopPersonaRole: $('cfgPersonaRole').value.trim(),
        CoopPersonaStyle: $('cfgPersonaStyle').value.trim(),
        CoopPersonaPrompt: $('cfgPersonaPrompt').value.trim(),
        CoopPersonaBias: $('cfgPersonaBias').value,
        CoopCurfewTime: parseIntOr($('cfgCurfew'), 2200),
        AgentOverlay: $('cfgOverlay').checked,
        CoopChat: $('cfgChat').checked,
        CoopPlayAlong: $('cfgPlayAlong').checked,
        CoopGoal: $('cfgGoal').value.trim(),
        CoopRemember: $('cfgRemember').checked,
        CoopSharedMemory: $('cfgSharedMemory').checked,
        CoopMemoryProvider: $('cfgMemProvider').value,
        CoopMemoryEndpoint: $('cfgMemEndpoint').value.trim(),
        CoopMemoryTokenFile: $('cfgMemTokenFile').value.trim(),
      },
    };
    await api('/api/settings', payload);
    await loadSettings();
    toast('配置已保存，重进存档后生效');
  } catch (e) {
    toast('保存失败：' + e.message, true);
  }
}

$('btnReload').onclick = async () => {
  try { await loadSettings($('togetherDir').value.trim()); await loadVoiceSettings(); toast('已重新读取配置'); }
  catch (e) { toast('读取失败：' + e.message, true); }
};
$('btnSaveAll').onclick = async () => { await saveSettings(); await saveVoiceSettings({}, true); };
$('btnSaveModel').onclick = saveSettings;
$('btnSavePersona').onclick = saveSettings;

$('btnTestModel').onclick = async () => {
  const box = $('modelTestOut');
  setStatus(box, '', '正在请求模型接口…');
  try {
    const res = await api('/api/test-model', {
      game: settingsProfile.id,
      model: $('cfgModel').value.trim(),
      base_url: $('envBaseUrl').value.trim(),
      api_key: $('envApiKey').value.trim(),
      api_mode: $('cfgApiMode').value,
    });
    const modeLabel = res.api_mode === 'responses' ? 'Responses' : 'Chat';
    if (res.ok) setStatus(box, 'ok', `连接成功（${modeLabel}）· ${res.latency_ms} ms · ${escapeHtml(res.model)} 回复「${escapeHtml(res.reply || '…')}」`);
    else setStatus(box, 'err', `连接失败（${modeLabel} · ${escapeHtml(res.error)}）${res.detail ? '<br>' + escapeHtml(res.detail) : ''}`);
  } catch (e) {
    setStatus(box, 'err', '请求出错：' + escapeHtml(e.message));
  }
};

let memoryProbe = 0;
function usesSharedMemory() {
  return $('cfgSharedMemory').checked && ['hybrid', 'http'].includes($('cfgMemProvider').value);
}
function clearMemoryStatus() {
  memoryProbe++;
  $('memTestOut').style.display = 'none';
}
async function testMemoryProvider() {
  const probe = ++memoryProbe;
  const box = $('memTestOut');
  setStatus(box, '', '正在探测 /health …');
  try {
    const res = await api('/api/test-memory', { endpoint: $('cfgMemEndpoint').value.trim() });
    if (probe !== memoryProbe) return;
    if (res.ok) setStatus(box, 'ok', '记忆服务可连接 · ' + escapeHtml(JSON.stringify(res.health)));
    else setStatus(box, 'err', '连接失败：' + escapeHtml(res.error) + '。本地共享服务可用发行包中的 start-memory 手动启动。');
  } catch (e) {
    if (probe === memoryProbe) setStatus(box, 'err', '探测出错：' + escapeHtml(e.message));
  }
}
$('btnTestMem').onclick = testMemoryProvider;
$('cfgMemEndpoint').addEventListener('input', clearMemoryStatus);
$('cfgMemProvider').addEventListener('change', () => {
  if (usesSharedMemory()) testMemoryProvider();
  else clearMemoryStatus();
});
$('cfgSharedMemory').onchange = () => {
  if (!$('cfgSharedMemory').checked) { clearMemoryStatus(); return; }
  $('cfgSharedMemory').dataset.persona = $('cfgPersonaName').value.trim() || settingsProfile.persona;
  $('cfgMemProvider').value = 'hybrid';
  $('cfgMemEndpoint').value = 'http://127.0.0.1:6191';
  $('cfgMemTokenFile').value = '~/.game-sidekick/shared-memory/token.txt';
  renderSelectTiles('cfgMemProvider', 'memTiles', true);
  testMemoryProvider();
};

// ---------- Memories ----------
const KIND_LABELS = { preference: '偏好', promise: '约定', find: '见闻', work_summary: '日报' };
async function loadMemories() {
  const box = $('memList');
  try {
    const q = $('memSearch').value.trim();
    const data = await api('/api/memories?q=' + encodeURIComponent(q) + '&game=' + encodeURIComponent(currentLiveGame()));
    if (!data.files || data.files.length === 0) {
      box.innerHTML = `<div class="empty"><svg width="28" height="28" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M4 19.5v-15A2.5 2.5 0 0 1 6.5 2H20v20H6.5a2.5 2.5 0 0 1 0-5H20"/></svg>
        <div>还没有记忆</div><div class="muted">帮手运行并记下偏好或日报后会出现在这里</div></div>`;
      return;
    }
    box.innerHTML = data.files.map(f => `
      <div class="mem-file">
        <div class="mem-file-head"><span>${escapeHtml(f.file)}</span><span>${Number(f.count) || 0} 条</span></div>
        ${f.entries.length === 0 ? '<div class="mem-item muted">没有匹配的条目</div>' : f.entries.map(e => `
          <div class="mem-item">
            <div><span class="mem-kind k-${escapeHtml(e.kind)}">${escapeHtml(KIND_LABELS[e.kind] || e.kind)}</span>${escapeHtml(e.text)}
              <span class="muted"> · 第 ${escapeHtml(e.day)} 天</span></div>
            <button class="btn sm danger" data-del-file="${escapeHtml(f.file)}" data-del-index="${Number(e.index)}">删除</button>
          </div>`).join('')}
      </div>`).join('');
  } catch (e) {
    box.innerHTML = `<div class="status-box err">加载失败：${escapeHtml(e.message)}</div>`;
  }
}
$('memList').addEventListener('click', async ev => {
  const btn = ev.target.closest('button[data-del-file]');
  if (!btn) return;
  try {
    await api('/api/memories/delete', { file: btn.dataset.delFile, index: Number(btn.dataset.delIndex), game: currentLiveGame() });
    toast('已删除这条记忆');
    loadMemories();
  } catch (e) { toast('删除失败：' + e.message, true); }
});
$('btnLoadMem').onclick = loadMemories;
$('memSearch').onkeydown = e => { if (e.key === 'Enter') loadMemories(); };

// ---------- Integration ----------
async function loadIntegration() {
  try {
    const info = await api('/api/integration?game=' + encodeURIComponent(currentLiveGame()));
    $('connStatus').innerHTML = info.connection_file_exists
      ? `<span class="pill ok">已发现连接文件</span> <span class="muted">${escapeHtml(info.connection_file)}</span>`
      : `<span class="pill warn">尚未生成连接文件</span> <span class="muted">运行 install.bat 后会自动创建：${escapeHtml(info.connection_file)}</span>`;
    $('mcpJson').textContent = JSON.stringify(info.mcp_config, null, 2);
  } catch (e) {
    $('connStatus').textContent = '加载失败：' + e.message;
  }
}

$('btnCopyMcp').onclick = async () => {
  const txt = $('mcpJson').textContent;
  try {
    if (navigator.clipboard && navigator.clipboard.writeText) await navigator.clipboard.writeText(txt);
    else {
      const ta = document.createElement('textarea');
      ta.value = txt; document.body.appendChild(ta); ta.select(); document.execCommand('copy'); ta.remove();
    }
    toast('MCP 配置已复制');
  } catch (e) {
    toast('复制失败，请手动选择复制', true);
  }
};

// ---------- Boot ----------
$('liveGameSelect').addEventListener('change', () => {
  loadSettings().catch(e => toast('读取配置失败：' + e.message, true));
});
async function boot() {
  await loadGames();
  await loadSettings();
  const initial = location.hash.slice(1);
  if (PAGES[initial] && !(settingsProfile.ui.camp_console && initial === 'live')) showTab(initial);
  loadVoiceSettings().catch(() => {});
  setInterval(pollDaemonStatus, 4000);
  refreshLive();
  setInterval(() => { if ($('autoRefresh').checked) refreshLive(); }, 3000);
}
boot().catch(e => toast('读取配置失败：' + e.message, true));
