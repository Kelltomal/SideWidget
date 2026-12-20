import {createLibrary} from './popup-library.mjs';
import {parseTrack} from './playback.mjs';
import {findRemoteTab, hostPermission, openRemoteAddress, requestRemote, remotePlayer, lanOriginKey, parseLanAddress, remoteTrackTarget} from './lan-player.mjs';

// An unpacked checkout can lack the optional presentation assets.
void import('./optical-buttons.mjs').then(module => module.installOpticalButtons()).catch(() => {});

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
const destination = byId('destination');
const source = byId('source');
let address;
let remote = false;
let state = {};
let openingUntil = 0;
function openOnce() {
  if (Date.now() < openingUntil) return false;
  openingUntil = Date.now()+6000;
  return true;
}
const library = createLibrary({act,refresh,render});
const trackField = byId('track-url');
let currentTrack;
let openRemote;
const useRemote = byId('use-remote');
let compact = false;
let sourceVersion;
let idle = false;

function renderRemote() {
  useRemote.disabled = working;
  useRemote.hidden = !openRemote || remote && address?.origin === openRemote.origin && !readFailed;
  destination.hidden = !address;
  destination.disabled = working;
  byId('remote-form').querySelector('button').disabled = working;
  byId('track-url').disabled = working;
  destination.value = remote ? 'remote' : 'local';
  if (address) destination.options[1].textContent = 'ПК · ' + address.host;
  const choices = state.choices ?? [];
  source.hidden = !remote || !choices.length || (choices.length === 1 && !!state.token);
  source.disabled = working || !state.playback;
  const version = JSON.stringify(choices.map(s=>[s.id,s.appName,s.source,s.title]));
  if (sourceVersion !== version) {
    sourceVersion = version;
    const prompt = new Option('Выберите проигрыватель', '');
    prompt.disabled = true;
    source.replaceChildren(prompt,...choices.map(s=>new Option([s.appName || s.source,s.title].filter(Boolean).join(' · '),s.id)));
  }
  source.value = state.token ?? '';
  library.update(state,working,remote);
  const linkPanel = byId('link-panel');
  linkPanel.hidden = library.showingHistory || remote && !state.tracks;
  if (compact !== !!state.queue) {
    compact = !!state.queue;
    document.body.classList.toggle('compact',compact);
    linkPanel.open = compact;
  }
  const queueEnabled = !!state.queue;
  queueOnPc.hidden = !queueEnabled && (!address || remote && !state.tracks);
  const submitLabel = queueEnabled ? 'Добавить в очередь' : 'Передать трек на ПК';
  queueOnPc.querySelector('span').textContent = submitLabel;
  queueOnPc.setAttribute('aria-label',submitLabel);
  queueOnPc.title = !remote && queueEnabled ? 'Добавить в очередь SideWidget на этом ПК' : submitLabel;
  const launch = state.nextMusic ? 'Включить в Next Music' : remote ? 'Включить сейчас на ПК' : 'Включить в этом браузере';
  byId('send-track').title = launch;
  byId('send-track').setAttribute('aria-label',launch);
  byId('current-track').hidden = !currentTrack || !!trackField.value;
  byId('current-track').disabled = working;
}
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

let dismiss;
function message(text, error = false) {
  clearTimeout(dismiss);
  if (!error && text === 'Трек добавлен в очередь.') dismiss = setTimeout(()=>message(''),3000);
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
  renderRemote();
  const available = Boolean(state.available);
  const empty = !state.loading && !available && !readFailed && (!remote || state.connected && state.tracks && !state.needsChoice);
  if (empty && !idle) byId('link-panel').open = true;
  idle = empty;
  for (const section of document.querySelectorAll('.progress,.transport,.volume')) section.hidden = idle;
  byId('title').title = state.title || '';
  byId('artist').title = state.artist || '';
  const capabilities = available ? state.capabilities ?? {} : {};
  byId('connection').dataset.playing = String(Boolean(state.playing));
  byId('connection-text').textContent = state.loading ? 'Загрузка…'
    : state.nextMusic ? (available ? 'Next Music' : 'Next Music не подключён')
    : remote && !state.connected ? 'Нет связи с ПК' : remote && !available ? 'Связь с ПК' : !available ? 'Вкладка не найдена' : state.playing ? 'Играет' : state.title ? 'На паузе' : 'Вкладка открыта';
  byId('title').textContent = state.title || (state.needsChoice ? 'Выберите проигрыватель' : state.loading ? 'Подключаемся к плееру' : 'Трек не выбран');
  const artist = byId('artist');
  artist.textContent = state.artist || '';
  artist.hidden = !state.artist;
  const artwork = typeof state.cover === 'string' && (remote ? /^data:image\/(png|jpeg|webp);base64,/.test(state.cover) : state.cover.startsWith('https://')) ? state.cover : '';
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

  volume.max = String(Math.round((state.limit ?? 1)*100));
  if (!editing.has(volume)) {
    volume.value = String(Math.round((state.volume ?? 0) * 100));
    byId('volume-value').textContent = state.volume == null ? '—' : volume.value + '%';
  }
  volume.setAttribute('aria-valuetext', byId('volume-value').textContent);
  volume.disabled = working || !capabilities.volume;
  mute.disabled = volume.disabled;
  setIcon(mute, 'sound-icon', state.muted ? 'muted' : 'sound', state.muted ? 'Включить звук' : 'Выключить звук');
  const unavailable = working || !!state.needsChoice || remote && !state.connected;
  queueOnPc.disabled = unavailable;
  byId('send-track').disabled = unavailable || remote && !!state.queue?.startingId;
}

async function refresh(afterCommand = false) {
  if (working && !afterCommand) return;
  const current = ++revision;
  try {
    const request = { type: 'player-state', connect: connectOnRead, historyVersion:library.historyVersion };
    connectOnRead = false;
    const response = remote
      ? {ok:true, state:remotePlayer(await requestRemote(chrome,address,null,()=>current===revision && openOnce(),library.historyVersion))}
      : await chrome.runtime.sendMessage(request);
    if (current !== revision || working && !afterCommand) return;
    if (!response?.ok) throw Error(response?.message || 'Плеер недоступен.');
    state = response.state;
    library.receive(state);
    delete state.history;
    if (remote) openingUntil = 0;
    if (state.libraryError) message(state.libraryError,true);
    else if (readFailed) message('');
    readFailed = !!state.libraryError;
    render();
  } catch (error) {
    if (current !== revision || working && !afterCommand) return;
    library.reset(remote && !error.revoked);
    state = {};
    readFailed = true;
    render();
    message(error.message, true);
  }
}

async function act(payload,fromField=false) {
  if (working) return;
  working = true;
  readFailed = false;
  revision++;
  message(payload.type === 'player-track' || ['queue.play','track'].includes(payload.command) ? 'Запускаем трек…' : '');
  render();
  try {
    const response = await chrome.runtime.sendMessage(remote
      ? {type:'remote-command',origin:address.origin,body:payload}
      : payload.command ? {type:'library-command',body:payload} : payload);
    if (!response?.ok) throw Error(response?.message || 'Команда не выполнена.');
    if (response.state) state = {...response.state,queue:state.queue,library:state.library};
    if (fromField && trackField.value.trim() === (payload.trackUrl ?? payload.url)) trackField.value = '';
    message(payload.command === 'queue.add' ? 'Трек добавлен в очередь.' : '');
  } catch (error) {
    message(error.message, true);
  } finally {
    // A second click must see the confirmed order and the latest track controls.
    await refresh(true);
    working = false;
    render();
  }
}

function command(action, value, target = state) {
  if (remote) {
    const field = {volume:'volume',mute:'muted',seek:'positionSeconds'}[action];
    return act({command:action,id:target.token,...(field ? {[field]:value} : {})});
  }
  if (target.token === 'next-music') return act({command:'next.control',nextControl:action});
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
  const url = byId('track-url').value.trim();
  void act(remote || state.nextMusic ? {command:'track',trackUrl:url,...(remote ? {id:state.token} : {})} : {type:'player-track',url},true);
});

trackField.addEventListener('input',()=>{byId('current-track').hidden = !currentTrack || !!trackField.value;});
byId('current-track').addEventListener('click',()=>{
  if (!currentTrack) return;
  trackField.value = currentTrack;
  byId('current-track').hidden = true;
  trackField.focus();
});
async function readCurrentLink() {
  const [tab] = await chrome.tabs.query({active:true,currentWindow:true});
  if (!tab?.url) return;
  if (tab.url.startsWith('https://music.yandex.ru/')) currentTrack = parseTrack(tab.url);
  else {
    openRemote = await openRemoteAddress(chrome,tab);
    if (openRemote) useRemote.textContent = 'Подключить открытый пульт · ' + openRemote.host;
  }
  render();
}

source.addEventListener('change',()=>void act({command:'select',id:source.value}));
destination.addEventListener('change',async()=>{
  remote = destination.value === 'remote';
  library.reset();
  openingUntil = 0;
  revision++;
  editing.clear();
  message('');
  state = {loading:true};
  render();
  await chrome.storage.local.set({lanMode:remote});
  await refresh();
});

async function restore() {
  const saved = await chrome.storage.local.get(lanOriginKey);
  address = parseLanAddress(saved[lanOriginKey] ?? '');
  if (!address) return;
  if (!remoteAddress.value) remoteAddress.value = address.origin + '/';
  remote = (await chrome.storage.local.get('lanMode')).lanMode === true;
}

queueOnPc.addEventListener('click', async () => {
  const field = byId('track-url');
  if (!field.reportValidity()) return;
  if (remote || state.queue) return act({command:'queue.add',trackUrl:field.value.trim(),...(remote ? {id:state.token} : {})},true);
  try {
    const url = await remoteTrackTarget(chrome.storage.local, field.value.trim());
    await chrome.tabs.create({url});
    message('');
  } catch (error) {
    message(error.message || 'Не удалось открыть пульт.', true);
  }
});

useRemote.addEventListener('click',()=>void connectRemote(openRemote,true));
byId('remote-form').addEventListener('submit', event => {
  event.preventDefault();
  void connectRemote(parseLanAddress(remoteAddress.value),false);
});
async function connectRemote(url,fromTab) {
  if (working) return;
  const error = byId('remote-error');
  error.hidden = true;
  if (!url) {
    error.textContent = 'Вставьте HTTP-ссылку из окна подключений SideWidget.';
    error.hidden = false;
    return;
  }
  try {
    const granted = await chrome.permissions?.request(hostPermission(url)) ?? false;
    if (fromTab && !granted) {
      message('Разрешите доступ к адресу пульта, чтобы управлять музыкой из расширения.',true);
      return;
    }
    const existing = granted && !url.hash && await findRemoteTab(chrome,url);
    await chrome.storage.local.set({[lanOriginKey]:url.origin,lanMode:granted});
    library.reset();
    address = new URL(url.origin);
    remote = granted;
    revision++;
    editing.clear();
    state = {loading:true};
    render();
    openingUntil = 0;
    remoteAddress.value = url.origin + '/';
    message('');
    if (existing) {
      await refresh();
      if (state.connected) byId('lan-panel').open = false;
      else if (!fromTab) {
        await chrome.tabs.update(existing.id,{active:true});
        await chrome.windows.update(existing.windowId,{focused:true});
      }
    } else await chrome.tabs.create({url:url.href});
    render();
  } catch {
    const problem = 'Не удалось открыть пульт. Попробуйте ещё раз.';
    if (fromTab) message(problem,true);
    else { error.textContent = problem; error.hidden = false; }
  }
}

state = { loading: true };
render();
async function poll() {
  await refresh();
  setTimeout(poll, remote && readFailed ? 2000 : 800);
}
void readCurrentLink().catch(()=>{});
void restore().catch(()=>{}).finally(poll);
