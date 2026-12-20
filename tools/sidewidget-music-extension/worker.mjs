import { controlYandexPage, matchesTrackPage, parseTrack, playTrack } from './playback.mjs';
import { registerTrackMenus } from './context-menu.mjs';
import { commandPlayer, readPlayer } from './browser-player.mjs';
import { lanOriginKey, playbackError, playbackQueue, playOnComputer, sendRemoteCommand } from './lan-player.mjs';

let connection;
let retryDelay = 1000;
let commands = Promise.resolve();
let tabReportingPort;
let tabReportRevision = 0;
let libraryPort;
const libraryRequests = new Map();

// Queue commands must not join the playback chain. The desktop can ask this worker
// to play the selected track before the original library request is complete.
async function requestLibrary(body, historyVersion = '') {
  const port = libraryPort;
  if (!port) throw Error('Нет связи с SideWidget на этом ПК.');
  const requestId = crypto.randomUUID();
  let payload;
  if (body) {
    if (!['play','pause','previous','next'].includes(body.nextControl) && !['queue.add','queue.move','queue.play','queue.remove','track'].includes(body.command))
      throw Error('Команда недоступна в очереди.');
    payload = body.nextControl ? {nextControl:body.nextControl,requestId} : {...body,requestId};
    if (payload.trackUrl) payload.trackUrl = parseTrack(payload.trackUrl);
  }
  return new Promise((resolve,reject) => {
    const finish = response => {
      clearTimeout(timer);
      libraryRequests.delete(requestId);
      if (response?.ok) resolve(response.state);
      else reject(Error(playbackError(response?.message) || (body ? 'Нет ответа ПК. Проверьте результат перед повтором.' : 'Нет связи с очередью SideWidget.')));
    };
    const timer = setTimeout(finish, body?.nextControl ? 6000 : body && ['track','queue.play'].includes(body.command) ? 50000 : 4000);
    libraryRequests.set(requestId,{port,finish});
    try { port.postMessage({type:'library-request',requestId,body:payload,historyVersion}); }
    catch { finish(); }
  });
}

async function popupState(historyVersion) {
  const library = libraryPort ? await requestLibrary(undefined,historyVersion)
    .catch(error=>({libraryError:error.message})) : undefined;
  const next = library?.nextMusic;
  const player = next ? {
    ...next, available:next.connected, token:'next-music',
    capabilities:{play:true,pause:true,next:true,previous:true}
  } : await readPlayer(chrome);
  return {ok:true,state:{...player,...library,queue:playbackQueue(library?.queue),library:!!library?.queue}};
}

async function reportTab() {
  const port = tabReportingPort;
  const revision = ++tabReportRevision;
  try {
    const {title, artist, tabTitle, playing, trackUrl, position, duration, rate, ambiguous} = await readPlayer(chrome);
    if (!port || tabReportingPort !== port || tabReportRevision !== revision) return;
    // Bound the frame even when the native host escapes every Cyrillic character.
    const short = (value, limit=240) => typeof value === 'string' ? value.slice(0, limit) : '';
    port.postMessage({type:'player-tab', playing: playing === true, position, duration: ambiguous ? null : duration, rate, tab: title && tabTitle ? {
      title: short(title), artist: short(artist), tabTitle: short(tabTitle, 128),
      trackUrl: typeof trackUrl === 'string' && trackUrl.length <= 100 ? trackUrl : undefined,
    } : null});
  } catch {}
}

function enqueuePlayback(trackUrl, canPlay = () => true, playingOnly = false, backgroundOnly = false) {
  return enqueue(async () => {
    if (!canPlay()) return;
    try {
      await playTrack(chrome, trackUrl, control, playingOnly, backgroundOnly);
      return { ok: true };
    } catch (error) {
      return { ok: false, message: error.message };
    }
  });
}

function enqueue(work) {
  const next = commands.then(work);
  commands = next.catch(() => {});
  return next;
}

async function showTrackStatus(tabId, text, title) {
  await Promise.allSettled([
    chrome.action.setBadgeText({ tabId, text }),
    chrome.action.setTitle({ tabId, title }),
  ]);
}

registerTrackMenus(chrome, (trackUrl, tabId) => {
  void (async () => {
    const pending = enqueuePlayback(trackUrl);
    await showTrackStatus(tabId, '…', 'Запускаем трек в фоновой вкладке');
    const result = await pending;
    if (result?.ok) await showTrackStatus(tabId, '✓', 'Трек играет в фоновой вкладке');
    else await showTrackStatus(tabId, '!', result?.message || 'Не удалось включить трек.');
  })().catch(() => {});
}, (trackUrl, tabId, command) => {
  void (async () => {
    try {
      const queue = command === 'queue.add';
      await showTrackStatus(tabId, '…', queue ? 'Добавляем в очередь на ПК' : 'Запускаем трек на ПК');
      // A configured LAN destination always wins. Never fall back to a different
      // computer when that host is temporarily offline.
      const saved = await chrome.storage.local.get(lanOriginKey);
      const done = !saved[lanOriginKey] && libraryPort
        ? (await requestLibrary({command,trackUrl})).accepted
        : await playOnComputer(chrome, trackUrl, command);
      await showTrackStatus(tabId, done ? '✓' : '…', done
        ? (queue ? 'Трек добавлен в очередь на ПК.' : 'Трек играет на ПК.')
        : 'Подтвердите действие в пульте SideWidget.');
    } catch (error) {
      await showTrackStatus(tabId, '!', error.message);
    }
  })().catch(() => {});
});

chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (sender.id !== chrome.runtime.id || sender.url !== chrome.runtime.getURL('popup.html')) return;
  let task;
  if (message?.type === 'player-state') {
    if (message.connect === true) connect();
    task = popupState(message.historyVersion);
  } else if (message?.type === 'remote-command' && message.body?.command) {
    task = sendRemoteCommand(chrome,message.origin,message.body)
      .then(()=>({ok:true}),error=>({ok:false,message:error.message}));
  } else if (message?.type === 'library-command' && message.body) {
    task = requestLibrary(message.body).then(result=>({ok:result.accepted === true}),
      error=>({ok:false,message:error.message}));
  } else if (message?.type === 'player-command') {
    task = enqueue(() => commandPlayer(chrome, message));
  } else if (message?.type === 'player-track' && typeof message.url === 'string') {
    task = enqueuePlayback(message.url);
  } else return;
  task.then(respond, () => respond({ ok: false, message: 'Не удалось связаться с плеером.' }));
  return true;
});

function connect() {
  if (connection) return;
  let port;
  try { port = chrome.runtime.connectNative('com.sidewidget.music'); }
  catch { return; }
  connection = port;
  port.onDisconnect.addListener(() => {
    void chrome.runtime.lastError;
    if (connection === port) {
      connection = undefined;
      // A host restart should recover before the next 30-second alarm.
      if (retryDelay <= 8000) {
        setTimeout(connect, retryDelay);
        retryDelay *= 2;
      }
    }
    if (tabReportingPort === port) tabReportingPort = undefined;
    if (libraryPort === port) libraryPort = undefined;
    for (const pending of libraryRequests.values()) if (pending.port===port) pending.finish();
    void chrome.action.setBadgeText({ text: '' });
  });
  port.onMessage.addListener(message => {
    if (message?.type === 'library-result') {
      const pending = libraryRequests.get(message.requestId);
      if (pending?.port === port) pending.finish(message);
      return;
    }
    if (message?.ready === true) {
      if (message.library === true) libraryPort = port;
      retryDelay = 1000;
      void chrome.action.setBadgeText({ text: 'ON' });
      port.postMessage({ supportsPlayingTab: true, backgroundPlayback: true, reportsPlayback: true });
      if (message.reportsTabTitles === true) {
        tabReportingPort = port;
        void reportTab();
      }
      return;
    }
    if (message?.type === 'read-player') { void reportTab(); return; }
    if (typeof message?.trackUrl !== 'string') return;
    void enqueuePlayback(message.trackUrl, () => connection === port, message.playingOnly === true, message.backgroundOnly === true).then(status => {
      if (status && connection === port) {
        port.postMessage(status);
        void reportTab();
      }
    }).catch(() => {});
  });
}

async function control(tabId, action, expectedUrl, wasAudible = false) {
  const deadline = Date.now() + (action === 'play' ? 15000 : 1800);
  let clicked = false;
  let confirmed = false;
  do {
    const tab = await chrome.tabs.get(tabId).catch(() => null);
    if (!tab) return action === 'pause';
    if (tab.status === 'complete' && (!expectedUrl || matchesTrackPage(tab.url, expectedUrl))) {
      const [result] = await chrome.scripting.executeScript({
        target: { tabId },
        world: 'MAIN',
        args: [action, tab.audible === true, clicked, wasAudible],
        func: controlYandexPage
      }).catch(() => []);
      if (action === 'playing') return result?.result === true;
      if (result?.result === true && (action === 'pause' || confirmed)) return true;
      confirmed = result?.result === true;
      clicked ||= result?.result === 'clicked' || confirmed;
    }
    await new Promise(resolve => setTimeout(resolve, 220));
  } while (Date.now() < deadline);
  return false;
}

chrome.alarms.onAlarm.addListener(alarm => { if (alarm.name === 'sidewidget') { connect(); void reportTab(); } });
chrome.tabs.onUpdated.addListener((_, change, tab) => {
  if (tab.url?.startsWith('https://music.yandex.ru/') &&
      (change.audible !== undefined || change.title !== undefined || change.status === 'complete')) void reportTab();
});
chrome.tabs.onRemoved.addListener(() => { if (tabReportingPort) void reportTab(); });
chrome.runtime.onInstalled.addListener(() => { void chrome.alarms.create('sidewidget', { periodInMinutes: 0.5 }); connect(); });
chrome.runtime.onStartup.addListener(() => { void chrome.alarms.create('sidewidget', { periodInMinutes: 0.5 }); connect(); });
connect();
