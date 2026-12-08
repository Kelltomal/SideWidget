import {installOpticalButtons} from './optical-buttons.mjs';
import {lanOriginKey, parseLanAddress, remoteTrackTarget} from './lan-player.mjs';

installOpticalButtons();

const byId = id => document.getElementById(id);
const seek = byId('seek');
const volume = byId('volume');
const feedback = byId('feedback');
const play = byId('play-button');
const mute = byId('mute-button');
const artworkBox = byId('artwork');
const editing = new Map();
const remoteAddress = byId('remote-url');
const queueOnPc = byId('queue-on-pc');
let state = {};
let revision = 0;
let working = false;
let displayedArtwork = '';
let readFailed = false;
let connectOnRead = true;

function clock(value) {
  if (!Number.isFinite(value)) return '—';
  const elapsed = Math.max(0, Math.floor(value));
  const two = number => String(number).padStart(2, '0');
  if (elapsed < 3600) return Math.floor(elapsed / 60) + ':' + two(elapsed % 60);
  return Math.floor(elapsed / 3600) + ':' + two(Math.floor(elapsed / 60) % 60) + ':' + two(elapsed % 60);
}

function message(text, error = false) {
  feedback.textContent = text;
  feedback.hidden = !text;
  feedback.dataset.error = String(error);
}

function setIcon(button, icon, name, label) {
  button.setAttribute('aria-label', label);
  button.title = label;
  byId(icon).setAttribute('href', '#' + name);
}

function render() {
  const available = Boolean(state.available);
  const capabilities = available ? state.capabilities ?? {} : {};
  byId('connection').dataset.playing = String(Boolean(state.playing));
  byId('connection-text').textContent = state.loading ? 'Загрузка…'
    : !available ? 'Вкладка не найдена' : state.playing ? 'Играет' : state.title ? 'На паузе' : 'Вкладка открыта';
  byId('title').textContent = state.title || (state.loading ? 'Подключаемся к плееру' : 'Трек не выбран');
  const artist = byId('artist');
  artist.textContent = state.artist || '';
  artist.hidden = !state.artist;
  const artwork = typeof state.cover === 'string' && state.cover.startsWith('https://') ? state.cover : '';
  if (displayedArtwork !== artwork) {
    displayedArtwork = artwork;
    artworkBox.querySelector('img')?.remove();
    if (artwork) {
      const cover = new Image();
      cover.alt = '';
      cover.referrerPolicy = 'no-referrer';
      cover.addEventListener('load', () => {
        if (displayedArtwork === artwork && !artworkBox.querySelector('img')) artworkBox.append(cover);
      }, { once: true });
      cover.src = artwork;
    }
  }

  const durationKnown = Number.isFinite(state.duration) && state.duration >= 1;
  const position = durationKnown ? state.position : null;
  const duration = durationKnown ? state.duration : null;
  if (!durationKnown) editing.delete(seek);
  if (!editing.has(seek)) {
    seek.max = String(duration ?? 1);
    seek.value = String(position ?? 0);
    byId('elapsed').textContent = clock(position);
  }
  byId('duration').textContent = clock(duration);
  seek.setAttribute('aria-valuetext', durationKnown ? clock(position) + ' из ' + clock(duration) : 'Длительность неизвестна');
  seek.disabled = working || !durationKnown || !capabilities.seek;

  byId('previous-button').disabled = working || !capabilities.previous;
  byId('next-button').disabled = working || !capabilities.next;
  play.disabled = working || !capabilities[state.playing ? 'pause' : 'play'];
  setIcon(play, 'play-icon', state.playing ? 'pause' : 'play', state.playing ? 'Пауза' : 'Воспроизвести');

  if (!editing.has(volume)) {
    volume.value = String(Math.round((state.volume ?? 0) * 100));
    byId('volume-value').textContent = state.volume == null ? '—' : volume.value + '%';
  }
  volume.setAttribute('aria-valuetext', byId('volume-value').textContent);
  volume.disabled = working || !capabilities.volume;
  mute.disabled = volume.disabled;
  setIcon(mute, 'sound-icon', state.muted ? 'muted' : 'sound', state.muted ? 'Включить звук' : 'Выключить звук');
  byId('send-track').disabled = working;
  queueOnPc.disabled = working;
}

async function refresh() {
  if (working) return;
  const current = revision;
  try {
    const request = { type: 'player-state', connect: connectOnRead };
    connectOnRead = false;
    const response = await chrome.runtime.sendMessage(request);
    if (current !== revision || working) return;
    if (!response?.ok) throw Error(response?.message || 'Плеер недоступен.');
    state = response.state;
    if (readFailed) message('');
    readFailed = false;
    render();
  } catch (error) {
    if (current !== revision || working) return;
    state = {};
    readFailed = true;
    render();
    message(error.message, true);
  }
}

async function act(payload) {
  if (working) return;
  working = true;
  readFailed = false;
  revision++;
  message(payload.type === 'player-track' ? 'Запускаем трек…' : '');
  render();
  try {
    const response = await chrome.runtime.sendMessage(payload);
    if (!response?.ok) throw Error(response?.message || 'Команда не выполнена.');
    if (response.state) state = response.state;
    message('');
  } catch (error) {
    message(error.message, true);
  } finally {
    working = false;
    render();
    await refresh();
  }
}

function command(action, value, target = state) {
  return act({ type: 'player-command', tabId: target.tabId, token: target.token, action, value });
}

function bindRange(element, output, action, format, transform) {
  const boundedValue = () => Math.min(Number(element.max), Math.max(Number(element.min), element.valueAsNumber));
  element.addEventListener('input', () => {
    if (!editing.has(element)) editing.set(element, { tabId: state.tabId, token: state.token });
    const text = format(boundedValue());
    byId(output).textContent = text;
    element.setAttribute('aria-valuetext', text);
  });
  element.addEventListener('change', () => {
    const target = editing.get(element);
    editing.delete(element);
    if (element.disabled) return;
    const value = boundedValue();
    if (Number.isFinite(value)) void command(action, transform(value), target);
  });
  for (const event of ['pointercancel', 'blur']) element.addEventListener(event, () => {
    if (editing.delete(element)) render();
  });
}

bindRange(seek, 'elapsed', 'seek', clock, value => value);
bindRange(volume, 'volume-value', 'volume', value => value + '%', value => value / 100);
byId('previous-button').addEventListener('click', () => void command('previous'));
byId('next-button').addEventListener('click', () => void command('next'));
play.addEventListener('click', () => void command(state.playing ? 'pause' : 'play'));
mute.addEventListener('click', () => void command('mute', !state.muted));
byId('link-form').addEventListener('submit', event => {
  event.preventDefault();
  void act({ type: 'player-track', url: byId('track-url').value.trim() });
});

void chrome.storage.local.get(lanOriginKey).then(saved => {
  const address = parseLanAddress(saved[lanOriginKey] ?? '');
  if (!address) return;
  if (!remoteAddress.value) remoteAddress.value = address.origin + '/';
  queueOnPc.hidden = false;
}).catch(() => {});

queueOnPc.addEventListener('click', async () => {
  const field = byId('track-url');
  if (!field.reportValidity()) return;
  try {
    const url = await remoteTrackTarget(chrome.storage.local, field.value.trim());
    await chrome.tabs.create({url});
    message('');
  } catch (error) {
    message(error.message || 'Не удалось открыть пульт.', true);
  }
});

byId('remote-form').addEventListener('submit', async event => {
  event.preventDefault();
  const error = byId('remote-error');
  error.hidden = true;
  const url = parseLanAddress(remoteAddress.value);
  if (!url) {
    error.textContent = 'Вставьте HTTP-ссылку из окна подключений SideWidget.';
    error.hidden = false;
    return;
  }
  try {
    await chrome.tabs.create({ url: url.href });
    await chrome.storage.local.set({[lanOriginKey]: url.origin});
    remoteAddress.value = url.origin + '/';
    queueOnPc.hidden = false;
  } catch {
    error.textContent = 'Chrome не смог открыть пульт. Попробуйте ещё раз.';
    error.hidden = false;
  }
});

state = { loading: true };
render();
async function poll() {
  await refresh();
  setTimeout(poll, 800);
}
void poll();
