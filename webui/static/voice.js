import { $, AVATAR_COLORS, api, escapeHtml, toast, setStatus, currentLiveGame } from './common.js';
import { refreshLive, receiptMessage } from './live.js';

let voiceCfg = {
  tts_provider: 'browser', tts_auto_speak: true, tts_speak_milestones: false,
  tts_base_url: '', tts_model: 'gpt-4o-mini-tts', tts_voice: 'alloy',
  tts_speed: 1.0, tts_volume: 0.9, tts_ref_audio: '', tts_prompt_text: '', tts_prompt_lang: 'zh',
  stt_provider: 'browser', stt_lang: 'zh-CN', stt_base_url: '', stt_model: 'FunAudioLLM/SenseVoiceSmall',
  voice_command_mode: 'smart', voice_auto_send: true,
  voice_background_enabled: true, voice_global_hotkey: 'F9', voice_hotkey_mode: 'hold',
  voice_continuous_listen: false, voice_wake_words: '',
};
let daemonStatus = { running: false, background_tts_active: false, hotkey_active: false, hotkey: 'F9' };
let voicePresets = [];
let ttsQueue = [];
let ttsSpeaking = false;
let activeAudioEl = null;
let micActive = false;
let handsFreeRunning = false;
let handsFreeRec = null;
let handsFreeRestartTimer = null;
let browserRec = null;
let mediaRecorder = null;
let mediaChunks = [];
let mediaStream = null;

function stripWakeWordClient(text, wakeCsv) {
  const raw = String(text || '').trim();
  if (!raw) return [false, ''];
  const words = String(wakeCsv || '').replace(/[，、]/g, ',').split(',').map(s => s.trim()).filter(Boolean).sort((a, b) => b.length - a.length);
  if (!words.length) return [true, raw];
  const low = raw.toLowerCase();
  for (const w of words) {
    if (low.startsWith(w.toLowerCase())) {
      const rest = raw.slice(w.length).replace(/^[\s，,。！？!?：:、]+/, '');
      return rest ? [true, rest] : [false, ''];
    }
  }
  return [false, ''];
}

function renderDaemonStatus(d) {
  if (d) daemonStatus = d;
  const side = $('voiceDaemonBadge');
  const hero = $('daemonHeroPill');
  const info = $('daemonLiveInfo');
  const bgActive = !!(daemonStatus.running && daemonStatus.background_enabled);
  const daemonHandsFree = !!daemonStatus.hands_free_active;
  const hkLabel = daemonStatus.hotkey_active ? `${daemonStatus.hotkey} 对讲` : 'TTS 常驻';
  if (side) {
    if (daemonHandsFree) { side.className = 'pill ok'; side.textContent = '后台免提常驻中'; }
    else if (handsFreeRunning) { side.className = 'pill ok'; side.textContent = '免提常驻监听中'; }
    else if (bgActive) { side.className = 'pill ok'; side.textContent = `常驻中 · ${hkLabel}`; }
    else { side.className = 'pill off'; side.textContent = '仅网页端模式'; }
  }
  if (hero) {
    if (daemonStatus.listening) { hero.className = 'pill warn'; hero.textContent = '后台麦克风聆听中…'; }
    else if (daemonStatus.speaking) { hero.className = 'pill ok'; hero.textContent = '后台语音播报中…'; }
    else if (daemonHandsFree) { hero.className = 'pill ok'; hero.textContent = '后台免提常驻中（关网页也能聊）'; }
    else if (bgActive) { hero.className = 'pill ok'; hero.textContent = `后台常驻中 · ${hkLabel}`; }
    else { hero.className = 'pill off'; hero.textContent = daemonStatus.running ? '后台守护已暂停' : '未启动后台守护'; }
  }
  if (info) {
    const parts = [];
    if (bgActive) {
      parts.push(`后台守护运行中（已播报 ${daemonStatus.spoken_count || 0} 条 · 语音指挥 ${daemonStatus.command_count || 0} 次）`);
    } else if (daemonStatus.running) {
      parts.push('后台守护已暂停（打开上方「后台常驻语音与 TTS 守护」开关并保存即可恢复）');
    } else {
      parts.push('当前进程未启用后台守护线程（通过 start-webui.bat 或 start-voice.bat 启动后会自动长期常驻后台，关网页也能继续出声与快捷键对讲）');
    }
    if (daemonHandsFree) {
      parts.push('后台免提常驻监听已开启（纯后台 VAD，关闭浏览器也能直接开口说话）');
    }
    if (daemonStatus.hotkey_active) {
      parts.push(`游戏内全局快捷键：${daemonStatus.hotkey}（${daemonStatus.hotkey_mode === 'toggle' ? '按一下开关' : '按住说话，松开发送'}）`);
    }
    if (daemonStatus.last_action) parts.push(`最近指挥：${daemonStatus.last_action}${daemonStatus.last_heard ? '（「' + daemonStatus.last_heard + '」）' : ''}`);
    if (daemonStatus.last_spoken) parts.push(`最近播报：「${String(daemonStatus.last_spoken).slice(0, 48)}」`);
    if (daemonStatus.last_error) parts.push(`提示：${daemonStatus.last_error}`);
    info.className = 'status-box' + (daemonStatus.last_error ? ' err' : bgActive ? ' ok' : '');
    info.textContent = parts.join('\n');
  }
  updateHandsFreeButton();
}

async function pollDaemonStatus() {
  try {
    const d = await api('/api/voice/daemon');
    renderDaemonStatus(d);
  } catch {}
}

function updateHandsFreeButton() {
  const btn = $('btnToggleHandsFree');
  if (!btn) return;
  const on = handsFreeRunning || !!(daemonStatus && daemonStatus.hands_free_active);
  btn.textContent = daemonStatus && daemonStatus.hands_free_active
    ? '🎙 后台免提：开'
    : (handsFreeRunning ? '🎙 免提常驻：开' : '🎙 免提常驻：关');
  btn.className = 'btn sm' + (on ? ' primary' : '');
}

function stopHandsFree() {
  handsFreeRunning = false;
  clearTimeout(handsFreeRestartTimer);
  handsFreeRestartTimer = null;
  if (handsFreeRec) { try { handsFreeRec.onend = null; handsFreeRec.stop(); } catch {} handsFreeRec = null; }
  updateHandsFreeButton();
  renderDaemonStatus();
}

function startHandsFree() {
  // When OS daemon runs headless VAD (OpenAI-compat STT + background enabled), avoid duplicate browser mic capture!
  if (daemonStatus && daemonStatus.running && voiceCfg.voice_background_enabled && voiceCfg.stt_provider === 'openai' && daemonStatus.hands_free_supported) {
    stopHandsFree();
    pollDaemonStatus();
    return;
  }
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!SR) {
    toast('当前浏览器不支持免提持续识别；可使用游戏内全局快捷键 F9 + 云端 STT', true);
    $('cfgVoiceContinuous').checked = false;
    return;
  }
  stopHandsFree();
  handsFreeRunning = true;
  updateHandsFreeButton();
  renderDaemonStatus();
  const launch = () => {
    if (!handsFreeRunning) return;
    const rec = new SR();
    handsFreeRec = rec;
    rec.lang = voiceCfg.stt_lang || 'zh-CN';
    rec.interimResults = true;
    rec.continuous = true;
    rec.onresult = ev => {
      if (ttsSpeaking || daemonStatus.speaking) return; // Avoid hearing AI's own TTS voice
      for (let i = ev.resultIndex; i < ev.results.length; i++) {
        const res = ev.results[i];
        const txt = (res[0]?.transcript || '').trim();
        if (!txt) continue;
        if (!res.isFinal) {
          if ($('voiceLiveStatus')) $('voiceLiveStatus').textContent = '🎙 常驻聆听：' + txt;
          continue;
        }
        const [matched, clean] = stripWakeWordClient(txt, voiceCfg.voice_wake_words);
        if (!matched) {
          if ($('voiceLiveStatus')) $('voiceLiveStatus').textContent = `🎙 听到「${txt}」（等待唤醒词：${voiceCfg.voice_wake_words}）`;
          continue;
        }
        dispatchVoiceText(clean);
      }
    };
    rec.onerror = ev => {
      if (ev.error === 'not-allowed' || ev.error === 'service-not-allowed') {
        toast('麦克风权限被拒绝，已关闭免提常驻监听', true);
        stopHandsFree();
      }
    };
    rec.onend = () => {
      handsFreeRec = null;
      if (handsFreeRunning) handsFreeRestartTimer = setTimeout(launch, 450);
    };
    try { rec.start(); } catch {
      if (handsFreeRunning) handsFreeRestartTimer = setTimeout(launch, 1200);
    }
  };
  launch();
}

function syncVoiceFieldVisibility() {
  const tp = $('cfgTtsProvider').value;
  $('ttsOpenAiFields').style.display = tp === 'openai' ? 'grid' : 'none';
  $('ttsSovitsFields').style.display = tp === 'gpt_sovits' ? 'grid' : 'none';
  $('sttOpenAiFields').style.display = $('cfgSttProvider').value === 'openai' ? 'grid' : 'none';
  $('ttsSpeedVal').textContent = Number($('cfgTtsSpeed').value).toFixed(2) + 'x';
  $('ttsVolumeVal').textContent = Math.round(Number($('cfgTtsVolume').value) * 100) + '%';
  updateLiveTtsButton();
}
['cfgTtsProvider', 'cfgSttProvider'].forEach(id => $(id).addEventListener('change', syncVoiceFieldVisibility));
['cfgTtsSpeed', 'cfgTtsVolume'].forEach(id => $(id).addEventListener('input', syncVoiceFieldVisibility));

function updateLiveTtsButton() {
  const btn = $('btnToggleTtsLive');
  if (!btn) return;
  const on = voiceCfg.tts_provider !== 'off' && voiceCfg.tts_auto_speak;
  btn.textContent = on ? '🔊 搭子出声：开' : '🔇 搭子出声：关';
  btn.className = 'btn sm' + (on ? ' primary' : '');
}

function renderVoicePresets() {
  const bar = $('voicePresetBar');
  const curTts = $('cfgTtsProvider').value;
  const curUrl = (curTts === 'gpt_sovits' ? $('cfgSovitsUrl').value : $('cfgTtsBaseUrl').value).trim().replace(/\/+$/, '');
  bar.innerHTML = '';
  voicePresets.forEach((p, i) => {
    const active = p.tts_provider === curTts && (!p.tts_base_url || curUrl === p.tts_base_url.replace(/\/+$/, ''));
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'tile' + (active ? ' active' : '');
    b.innerHTML = `<div class="av" style="background:${AVATAR_COLORS[i % AVATAR_COLORS.length]}">${escapeHtml(p.name.slice(0, 1))}</div>
      <div><b>${escapeHtml(p.name)}</b><span>${escapeHtml(p.desc || '')}</span></div>`;
    b.onclick = () => {
      $('cfgTtsProvider').value = p.tts_provider;
      if (p.tts_provider === 'gpt_sovits') $('cfgSovitsUrl').value = p.tts_base_url || 'http://127.0.0.1:9880';
      else if (p.tts_base_url) $('cfgTtsBaseUrl').value = p.tts_base_url;
      if (p.tts_model) $('cfgTtsModel').value = p.tts_model;
      if (p.tts_voice) $('cfgTtsVoice').value = p.tts_voice;
      $('cfgSttProvider').value = p.stt_provider;
      if (p.stt_base_url) $('cfgSttBaseUrl').value = p.stt_base_url;
      if (p.stt_model) $('cfgSttModel').value = p.stt_model;
      syncVoiceFieldVisibility();
      renderVoicePresets();
      toast(`已套用语音方案：${p.name}`);
    };
    bar.appendChild(b);
  });
}

async function loadVoiceSettings() {
  try {
    const data = await api('/api/voice');
    voiceCfg = { ...voiceCfg, ...(data.voice || {}) };
    voicePresets = data.presets || [];
    $('cfgTtsProvider').value = voiceCfg.tts_provider || 'browser';
    $('cfgTtsAutoSpeak').checked = !!voiceCfg.tts_auto_speak;
    $('cfgTtsMilestones').checked = !!voiceCfg.tts_speak_milestones;
    $('cfgTtsBaseUrl').value = voiceCfg.tts_provider === 'gpt_sovits' ? '' : (voiceCfg.tts_base_url || '');
    $('cfgSovitsUrl').value = voiceCfg.tts_provider === 'gpt_sovits' ? (voiceCfg.tts_base_url || 'http://127.0.0.1:9880') : 'http://127.0.0.1:9880';
    $('cfgTtsModel').value = voiceCfg.tts_model || 'gpt-4o-mini-tts';
    $('cfgTtsVoice').value = voiceCfg.tts_voice || 'alloy';
    $('cfgSovitsRef').value = voiceCfg.tts_ref_audio || '';
    $('cfgSovitsPrompt').value = voiceCfg.tts_prompt_text || '';
    $('cfgSovitsLang').value = voiceCfg.tts_prompt_lang || 'zh';
    $('cfgTtsSpeed').value = voiceCfg.tts_speed ?? 1.0;
    $('cfgTtsVolume').value = voiceCfg.tts_volume ?? 0.9;
    $('cfgSttProvider').value = voiceCfg.stt_provider || 'browser';
    $('cfgSttLang').value = voiceCfg.stt_lang || 'zh-CN';
    $('cfgSttBaseUrl').value = voiceCfg.stt_base_url || '';
    $('cfgSttModel').value = voiceCfg.stt_model || 'FunAudioLLM/SenseVoiceSmall';
    $('cfgVoiceMode').value = voiceCfg.voice_command_mode || 'smart';
    $('liveVoiceMode').value = voiceCfg.voice_command_mode || 'smart';
    $('cfgVoiceAutoSend').checked = !!voiceCfg.voice_auto_send;
    $('cfgVoiceBgEnabled').checked = voiceCfg.voice_background_enabled !== false;
    $('cfgVoiceHotkey').value = voiceCfg.voice_global_hotkey || 'F9';
    $('cfgVoiceHotkeyMode').value = voiceCfg.voice_hotkey_mode || 'hold';
    $('cfgVoiceContinuous').checked = !!voiceCfg.voice_continuous_listen;
    $('cfgVoiceWakeWords').value = voiceCfg.voice_wake_words || '';
    $('envTtsKey').value = '';
    $('envSttKey').value = '';
    $('ttsKeyMask').textContent = data.tts_key_set ? `已单独配置 ${data.tts_key_masked}` : (data.shared_key_set ? '留空将复用主模型 Key' : '未设置');
    $('btnClearTtsKey').style.display = data.tts_key_set ? '' : 'none';
    $('sttKeyMask').textContent = data.stt_key_set ? `已单独配置 ${data.stt_key_masked}` : (data.shared_key_set ? '留空将复用主模型 Key' : '未设置');
    $('btnClearSttKey').style.display = data.stt_key_set ? '' : 'none';
    if (data.daemon) renderDaemonStatus(data.daemon);
    syncVoiceFieldVisibility();
    renderVoicePresets();
    if (voiceCfg.voice_continuous_listen && !handsFreeRunning) startHandsFree();
  } catch (e) {
    toast('读取语音配置失败：' + e.message, true);
  }
}

async function saveVoiceSettings(extra = {}, silent = false) {
  try {
    const tp = $('cfgTtsProvider').value;
    const payload = {
      voice: {
        tts_provider: tp,
        tts_auto_speak: $('cfgTtsAutoSpeak').checked,
        tts_speak_milestones: $('cfgTtsMilestones').checked,
        tts_base_url: (tp === 'gpt_sovits'
          ? $('cfgSovitsUrl').value
          : (tp === 'openai' ? $('cfgTtsBaseUrl').value : (voiceCfg.tts_base_url || $('cfgTtsBaseUrl').value))
        ).trim(),
        tts_model: $('cfgTtsModel').value.trim(),
        tts_voice: $('cfgTtsVoice').value.trim(),
        tts_speed: Number($('cfgTtsSpeed').value),
        tts_volume: Number($('cfgTtsVolume').value),
        tts_ref_audio: $('cfgSovitsRef').value.trim(),
        tts_prompt_text: $('cfgSovitsPrompt').value.trim(),
        tts_prompt_lang: $('cfgSovitsLang').value,
        stt_provider: $('cfgSttProvider').value,
        stt_lang: $('cfgSttLang').value,
        stt_base_url: $('cfgSttBaseUrl').value.trim(),
        stt_model: $('cfgSttModel').value.trim(),
        voice_command_mode: $('cfgVoiceMode').value,
        voice_auto_send: $('cfgVoiceAutoSend').checked,
        voice_background_enabled: $('cfgVoiceBgEnabled').checked,
        voice_global_hotkey: $('cfgVoiceHotkey').value,
        voice_hotkey_mode: $('cfgVoiceHotkeyMode').value,
        voice_continuous_listen: $('cfgVoiceContinuous').checked,
        voice_wake_words: $('cfgVoiceWakeWords').value.trim(),
      },
      tts_api_key: $('envTtsKey').value.trim(),
      stt_api_key: $('envSttKey').value.trim(),
      ...extra,
    };
    const res = await api('/api/voice', payload);
    voiceCfg = { ...voiceCfg, ...(res.voice || {}) };
    $('liveVoiceMode').value = voiceCfg.voice_command_mode || 'smart';
    $('envTtsKey').value = '';
    $('envSttKey').value = '';
    $('ttsKeyMask').textContent = res.tts_key_set ? `已单独配置 ${res.tts_key_masked}` : (res.shared_key_set ? '留空将复用主模型 Key' : '未设置');
    $('btnClearTtsKey').style.display = res.tts_key_set ? '' : 'none';
    $('sttKeyMask').textContent = res.stt_key_set ? `已单独配置 ${res.stt_key_masked}` : (res.shared_key_set ? '留空将复用主模型 Key' : '未设置');
    $('btnClearSttKey').style.display = res.stt_key_set ? '' : 'none';
    if (res.daemon) renderDaemonStatus(res.daemon);
    if (voiceCfg.voice_continuous_listen && !handsFreeRunning) startHandsFree();
    else if (!voiceCfg.voice_continuous_listen && handsFreeRunning) stopHandsFree();
    updateLiveTtsButton();
    renderVoicePresets();
    if (!silent) toast('语音与 TTS 配置已保存');
  } catch (e) {
    toast('保存语音配置失败：' + e.message, true);
  }
}
$('btnSaveVoice').onclick = () => saveVoiceSettings();
$('btnClearTtsKey').onclick = () => saveVoiceSettings({ clear_tts_key: true });
$('btnClearSttKey').onclick = () => saveVoiceSettings({ clear_stt_key: true });
$('liveVoiceMode').onchange = () => { $('cfgVoiceMode').value = $('liveVoiceMode').value; voiceCfg.voice_command_mode = $('liveVoiceMode').value; };

function stopTtsNow() {
  ttsQueue = [];
  if (window.speechSynthesis) window.speechSynthesis.cancel();
  if (activeAudioEl) { try { activeAudioEl.pause(); activeAudioEl.src = ''; } catch {} activeAudioEl = null; }
  ttsSpeaking = false;
}

async function speakOne(text, overrideCfg = null) {
  const cfg = overrideCfg || voiceCfg;
  if (!text || cfg.tts_provider === 'off') return;
  if (cfg.tts_provider === 'browser') {
    if (!('speechSynthesis' in window)) throw new Error('当前浏览器不支持内置语音合成');
    await new Promise((resolve, reject) => {
      const u = new SpeechSynthesisUtterance(text);
      u.lang = cfg.stt_lang || 'zh-CN';
      u.rate = Number(cfg.tts_speed) || 1.0;
      u.volume = Number(cfg.tts_volume ?? 0.9);
      const voices = window.speechSynthesis.getVoices() || [];
      const zh = voices.find(v => /zh|cmn|chinese/i.test(v.lang));
      if (zh) u.voice = zh;
      u.onend = () => resolve();
      u.onerror = () => resolve();
      window.speechSynthesis.speak(u);
    });
    return;
  }
  const resp = await fetch('/api/voice/tts', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      provider: cfg.tts_provider,
      text,
      base_url: cfg.tts_base_url,
      model: cfg.tts_model,
      voice: cfg.tts_voice,
      speed: cfg.tts_speed,
      ref_audio: cfg.tts_ref_audio,
      prompt_text: cfg.tts_prompt_text,
      prompt_lang: cfg.tts_prompt_lang,
      api_key: $('envTtsKey')?.value?.trim() || '',
    }),
  });
  if (!resp.ok) {
    const err = await resp.json().catch(() => ({ error: 'HTTP ' + resp.status }));
    throw new Error(err.error || ('HTTP ' + resp.status));
  }
  const blob = await resp.blob();
  const url = URL.createObjectURL(blob);
  try {
    await new Promise((resolve, reject) => {
      const audio = new Audio(url);
      audio.volume = Math.max(0, Math.min(1, Number(cfg.tts_volume ?? 0.9)));
      activeAudioEl = audio;
      audio.onended = () => { activeAudioEl = null; resolve(); };
      audio.onerror = () => { activeAudioEl = null; reject(new Error('音频播放失败')); };
      audio.play().catch(e => { activeAudioEl = null; reject(e); });
    });
  } finally {
    URL.revokeObjectURL(url);
  }
}

async function pumpTtsQueue() {
  if (ttsSpeaking) return;
  ttsSpeaking = true;
  try {
    while (ttsQueue.length > 0) {
      const next = ttsQueue.shift();
      try { await speakOne(next); } catch (e) { console.warn('TTS playback skipped:', e); }
    }
  } finally {
    ttsSpeaking = false;
  }
}

function enqueueTts(text) {
  const clean = String(text || '').trim();
  if (!clean || voiceCfg.tts_provider === 'off' || !voiceCfg.tts_auto_speak) return;
  if (ttsQueue.length >= 6) ttsQueue.shift();
  ttsQueue.push(clean);
  pumpTtsQueue();
}

function handleVoiceEvents(evs) {
  // When background OS daemon is actively speaking on system speakers, avoid duplicate browser echo!
  if (daemonStatus && daemonStatus.background_tts_active) return;
  if (voiceCfg.tts_provider === 'off' || !voiceCfg.tts_auto_speak) return;
  evs.forEach(ev => {
    const kind = String(ev.kind || '');
    const txt = String(ev.text || '').trim();
    if (!txt) return;
    if (kind === 'peer_chat') enqueueTts(txt);
    else if (voiceCfg.tts_speak_milestones && (kind === 'alert' || kind === 'milestone' || kind === 'highlight')) enqueueTts(txt);
  });
}

$('btnTestTts').onclick = async () => {
  const box = $('ttsTestOut');
  const tp = $('cfgTtsProvider').value;
  if (tp === 'off') { setStatus(box, 'err', '当前已关闭 TTS，请先选择一个语音引擎'); return; }
  setStatus(box, '', '正在合成并播放试听语音…');
  try {
    stopTtsNow();
    if (tp === 'system') {
      await saveVoiceSettings({}, true);
      const r = await api('/api/voice/daemon/speak', { text: '嗨！农场今天的作物我都看好了，浇完水要不要一起去河边钓鱼呀？' });
      if (r.ok) setStatus(box, 'ok', '已通过本机系统语音直出播报！');
      else setStatus(box, 'err', '系统语音播报失败，请检查系统语音包或切换到其他 TTS 引擎');
      pollDaemonStatus();
      return;
    }
    await speakOne('嗨！农场今天的作物我都看好了，浇完水要不要一起去河边钓鱼呀？', {
      ...voiceCfg,
      tts_provider: tp,
      tts_base_url: (tp === 'gpt_sovits' ? $('cfgSovitsUrl').value : $('cfgTtsBaseUrl').value).trim(),
      tts_model: $('cfgTtsModel').value.trim(),
      tts_voice: $('cfgTtsVoice').value.trim(),
      tts_speed: Number($('cfgTtsSpeed').value),
      tts_volume: Number($('cfgTtsVolume').value),
      tts_ref_audio: $('cfgSovitsRef').value.trim(),
      tts_prompt_text: $('cfgSovitsPrompt').value.trim(),
      tts_prompt_lang: $('cfgSovitsLang').value,
    });
    setStatus(box, 'ok', '试听播放完成！');
  } catch (e) {
    setStatus(box, 'err', '试听失败：' + escapeHtml(e.message));
  }
};

$('btnToggleHandsFree').onclick = async () => {
  const currentlyOn = handsFreeRunning || !!(daemonStatus && daemonStatus.hands_free_active);
  const next = !currentlyOn;
  $('cfgVoiceContinuous').checked = next;
  voiceCfg.voice_continuous_listen = next;
  if (next) startHandsFree();
  else stopHandsFree();
  await saveVoiceSettings({}, true);
  setTimeout(pollDaemonStatus, 500);
  const headless = !!(daemonStatus && daemonStatus.running && voiceCfg.voice_background_enabled && voiceCfg.stt_provider === 'openai' && daemonStatus.hands_free_supported);
  toast(next
    ? (headless ? '已开启纯后台免提监听（关闭网页也能随时开口说话）' : '已开启免提常驻监听（浏览器最小化也能随时说话）')
    : '已关闭免提常驻监听');
};

$('btnToggleTtsLive').onclick = async () => {
  voiceCfg.tts_auto_speak = !voiceCfg.tts_auto_speak;
  $('cfgTtsAutoSpeak').checked = voiceCfg.tts_auto_speak;
  if (!voiceCfg.tts_auto_speak) {
    stopTtsNow();
    api('/api/voice/daemon/stop-tts', {}).catch(() => {});
  }
  updateLiveTtsButton();
  await saveVoiceSettings({}, true);
  toast(voiceCfg.tts_auto_speak ? '已开启搭子自动语音播报' : '已静音搭子语音播报');
};
$('btnStopTts').onclick = () => {
  stopTtsNow();
  api('/api/voice/daemon/stop-tts', {}).catch(() => {});
  toast('已跳过当前语音播报');
};

function setMicUi(active, statusText) {
  micActive = active;
  $('btnVoiceMic').classList.toggle('recording', active);
  $('btnVoiceMicLabel').textContent = active ? '正在聆听… 点击结束' : '点击语音聊天 / 指挥';
  if (statusText !== undefined) $('voiceLiveStatus').textContent = statusText;
}

async function dispatchVoiceText(transcript) {
  const text = String(transcript || '').trim();
  if (!text) return;
  $('liveChatText').value = text;
  if (!voiceCfg.voice_auto_send) {
    $('voiceLiveStatus').textContent = `已识别：「${text}」（按回车或点发送生效）`;
    return;
  }
  const mode = $('liveVoiceMode').value || 'smart';
  const peerId = $('liveTargetPeer')?.value || '';
  const out = $('liveActionOut');
  try {
    const res = await api('/api/voice/dispatch', { text, mode, game: currentLiveGame(), ...(peerId ? { peer_id: peerId } : {}) });
    const summary = res.intent?.summary || '语音已发送';
    const [ok, msg] = receiptMessage(res.receipt || {}, summary);
    $('voiceLiveStatus').textContent = `${summary} · 「${text}」`;
    setStatus(out, ok ? 'ok' : 'err', `<div>${escapeHtml(msg)}<pre>${escapeHtml(JSON.stringify(res, null, 2))}</pre></div>`);
    if (ok) $('liveChatText').value = '';
    toast(msg, !ok);
    refreshLive();
  } catch (e) {
    $('voiceLiveStatus').textContent = `识别到「${text}」，下发失败：${e.message}`;
    setStatus(out, 'err', escapeHtml(e.message));
    toast(e.message, true);
  }
}

async function toggleVoiceMic() {
  if (voiceCfg.stt_provider === 'off') {
    toast('语音输入当前已关闭，请先在「语音与 TTS」页开启', true);
    return;
  }
  if (micActive) {
    if (browserRec) { try { browserRec.stop(); } catch {} browserRec = null; }
    if (mediaRecorder && mediaRecorder.state !== 'inactive') mediaRecorder.stop();
    setMicUi(false);
    return;
  }
  if (voiceCfg.stt_provider === 'browser') {
    const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
    if (!SR) {
      toast('当前浏览器不支持原生语音识别，请在「语音与 TTS」页切换 OpenAI 兼容识别', true);
      return;
    }
    const rec = new SR();
    browserRec = rec;
    rec.lang = voiceCfg.stt_lang || 'zh-CN';
    rec.interimResults = true;
    rec.continuous = false;
    let finalText = '';
    setMicUi(true, '🎙 正在听你说话…（说完会自动识别发送）');
    rec.onresult = ev => {
      let interim = '';
      for (let i = ev.resultIndex; i < ev.results.length; i++) {
        const chunk = ev.results[i][0]?.transcript || '';
        if (ev.results[i].isFinal) finalText += chunk;
        else interim += chunk;
      }
      $('voiceLiveStatus').textContent = '🎙 ' + (finalText + interim || '聆听中…');
    };
    rec.onerror = ev => {
      setMicUi(false, '语音识别出错：' + (ev.error || '请检查麦克风权限'));
      browserRec = null;
    };
    rec.onend = () => {
      browserRec = null;
      setMicUi(false);
      if (finalText.trim()) dispatchVoiceText(finalText.trim());
    };
    rec.start();
    return;
  }

  // OpenAI-compatible STT via MediaRecorder -> /api/voice/stt
  if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
    toast('当前浏览器无法访问麦克风', true);
    return;
  }
  try {
    mediaStream = await navigator.mediaDevices.getUserMedia({ audio: true });
    mediaChunks = [];
    const mime = MediaRecorder.isTypeSupported('audio/webm;codecs=opus') ? 'audio/webm;codecs=opus' : 'audio/webm';
    mediaRecorder = new MediaRecorder(mediaStream, { mimeType: mime });
    mediaRecorder.ondataavailable = e => { if (e.data && e.data.size > 0) mediaChunks.push(e.data); };
    mediaRecorder.onstop = async () => {
      try { mediaStream.getTracks().forEach(t => t.stop()); } catch {}
      mediaStream = null;
      const blob = new Blob(mediaChunks, { type: mime });
      mediaChunks = [];
      if (blob.size < 256) { setMicUi(false, '录音太短，请重试'); return; }
      $('voiceLiveStatus').textContent = '⏳ 正在转写语音…';
      try {
        const b64 = await new Promise((resolve, reject) => {
          const fr = new FileReader();
          fr.onload = () => resolve(String(fr.result || '').split(',')[1] || '');
          fr.onerror = reject;
          fr.readAsDataURL(blob);
        });
        const res = await api('/api/voice/stt', { audio_base64: b64, mime_type: mime });
        if (res.text) await dispatchVoiceText(res.text);
        else $('voiceLiveStatus').textContent = '未识别到有效语音，请重试';
      } catch (e) {
        $('voiceLiveStatus').textContent = '语音转写失败：' + e.message;
        toast('语音转写失败：' + e.message, true);
      }
    };
    mediaRecorder.start();
    setMicUi(true, '🎙 录音中… 说完再次点击按钮自动转写并发送');
  } catch (e) {
    setMicUi(false, '无法开启麦克风：' + e.message);
    toast('无法开启麦克风：' + e.message, true);
  }
}
$('btnVoiceMic').onclick = toggleVoiceMic;


export { handleVoiceEvents, loadVoiceSettings, saveVoiceSettings, pollDaemonStatus };
