const $ = id => document.getElementById(id);
const AVATAR_COLORS = ['#8fe0a1', '#f7c869', '#9cc9f7', '#c9b2f7', '#f6a497', '#9be3d6'];
function escapeHtml(s) { return String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c])); }

function toast(msg, isErr = false) {
  const el = $('toast');
  el.textContent = msg;
  el.className = 'toast show' + (isErr ? ' err' : '');
  clearTimeout(window._tt);
  window._tt = setTimeout(() => el.className = 'toast' + (isErr ? ' err' : ''), 3200);
}

async function api(path, body) {
  const opts = body === undefined ? { method: 'GET' } : {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  };
  const r = await fetch(path, opts);
  const data = await r.json();
  if (!r.ok) throw new Error(data.error || ('HTTP ' + r.status));
  return data;
}

function setStatus(box, cls, html) {
  box.style.display = 'flex';
  box.className = 'status-box' + (cls ? ' ' + cls : '');
  box.innerHTML = html;
}

function currentLiveGame() {
  return $('liveGameSelect')?.value || '';
}

const profiles = new Map();
let defaultGame = '';
async function loadGames() {
  const { games } = await api('/api/games');
  const select = $('liveGameSelect');
  for (const game of games) {
    profiles.set(game.id, game);
    select.add(new Option(game.name, game.id));
  }
  defaultGame = games[0].id;
}
function gameProfile(id) { return profiles.get(id || defaultGame); }

export { $, AVATAR_COLORS, api, escapeHtml, toast, setStatus, currentLiveGame, loadGames, gameProfile };
