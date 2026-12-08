import { controlYandexPage, matchesTrackPage, playTrack } from './playback.mjs';
import { registerTrackMenus } from './context-menu.mjs';
import { commandPlayer, readPlayer } from './browser-player.mjs';
import { remoteTrackTarget } from './lan-player.mjs';

let connection;
let commands = Promise.resolve();
let tabReportingPort;
let tabReportRevision = 0;

async function reportTab() {
  const port = tabReportingPort;
  if (!port) return;
  const revision = ++tabReportRevision;
  try {
    const {title, artist, tabTitle} = await readPlayer(chrome);
    if (tabReportingPort !== port || tabReportRevision !== revision) return;
    port.postMessage({type:'player-tab', tab: title && tabTitle ? { title, artist, tabTitle } : null});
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
}, (trackUrl, tabId) => {
  void (async () => {
    try {
      const url = await remoteTrackTarget(chrome.storage.local, trackUrl);
      await chrome.tabs.create({url});
      await showTrackStatus(tabId, '✓', 'Подтвердите добавление трека в пульте SideWidget.');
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
    task = readPlayer(chrome).then(state => ({ ok: true, state }));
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
    if (connection === port) connection = undefined;
    if (tabReportingPort === port) tabReportingPort = undefined;
    void chrome.action.setBadgeText({ text: '' });
  });
  port.onMessage.addListener(message => {
    if (message?.ready === true) {
      void chrome.action.setBadgeText({ text: 'ON' });
      port.postMessage({ supportsPlayingTab: true, backgroundPlayback: true });
      if (message.reportsTabTitles === true) {
        tabReportingPort = port;
        void reportTab();
      }
      return;
    }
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
  const deadline = Date.now() + (action === 'play' ? 9500 : 1800);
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
chrome.tabs.onRemoved.addListener(() => { void reportTab(); });
chrome.runtime.onInstalled.addListener(() => { void chrome.alarms.create('sidewidget', { periodInMinutes: 0.5 }); connect(); });
chrome.runtime.onStartup.addListener(() => { void chrome.alarms.create('sidewidget', { periodInMinutes: 0.5 }); connect(); });
connect();
