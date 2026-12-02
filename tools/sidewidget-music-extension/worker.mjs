import { controlYandexPage, isTrackPage, playTrack, roomDestination } from './playback.mjs';
import { registerTrackMenus } from './context-menu.mjs';
import { commandPlayer, readPlayer } from './browser-player.mjs';

let connection;
let commands = Promise.resolve();

function enqueuePlayback(trackUrl, connected = () => true, deadline = Date.now() + 14_000) {
  const canPlay = () => connected() && Date.now() < deadline;
  return enqueue(async () => {
    try {
      await playTrack(chrome, trackUrl, (tabId, action, url, audible) =>
        control(tabId, action, url, audible, canPlay, deadline), canPlay);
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
    const { roomAddress } = await chrome.storage.local.get('roomAddress');
    if (roomAddress) {
      try { await chrome.tabs.create({ url: roomDestination(roomAddress, trackUrl) }); }
      catch (error) { await showTrackStatus(tabId, '!', error.message); }
      return;
    }
    await showTrackStatus(tabId, '…', 'Запускаем трек в фоновой вкладке');
    const result = await enqueuePlayback(trackUrl);
    if (result?.ok) await showTrackStatus(tabId, '✓', 'Трек играет в фоновой вкладке');
    else await showTrackStatus(tabId, '!', result?.message || 'Не удалось включить трек.');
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
    void chrome.action.setBadgeText({ text: '' });
  });
  port.onMessage.addListener(message => {
    if (message?.ready === true) {
      void chrome.action.setBadgeText({ text: 'ON' });
      return;
    }
    if (typeof message?.trackUrl !== 'string') return;
    const deadline = Number.isSafeInteger(message.playBefore)
      ? Math.min(message.playBefore, Date.now() + 14_000)
      : Date.now() + 14_000;
    void enqueuePlayback(message.trackUrl, () => connection === port, deadline).then(status => {
      if (status && connection === port) port.postMessage(status);
    }).catch(() => {});
  });
}

async function control(tabId, action, expectedUrl, wasAudible = false, canPlay, playbackDeadline) {
  const deadline = Math.min(playbackDeadline, Date.now() + (action === 'play' ? 9500 : 1800));
  let clicked = false;
  let confirmed = false;
  while (canPlay() && Date.now() < deadline) {
    const tab = await chrome.tabs.get(tabId).catch(() => null);
    if (!canPlay() || Date.now() >= deadline) return false;
    if (!tab) return action === 'pause';
    if (tab.status === 'complete' && (!expectedUrl || isTrackPage(tab.url, expectedUrl))) {
      const [result] = await chrome.scripting.executeScript({
        target: { tabId },
        world: 'MAIN',
        args: [action, tab.audible === true, clicked, wasAudible, deadline],
        func: controlYandexPage
      }).catch(() => []);
      if (!canPlay()) return false;
      if (action === 'playing') return result?.result === true;
      if (result?.result === true && (action === 'pause' || confirmed)) return true;
      confirmed = result?.result === true;
      clicked ||= result?.result === 'clicked';
    }
    await new Promise(resolve => setTimeout(resolve, 220));
  }
  return false;
}

chrome.alarms.onAlarm.addListener(alarm => { if (alarm.name === 'sidewidget') connect(); });
chrome.runtime.onInstalled.addListener(() => { void chrome.alarms.create('sidewidget', { periodInMinutes: 0.5 }); connect(); });
chrome.runtime.onStartup.addListener(() => { void chrome.alarms.create('sidewidget', { periodInMinutes: 0.5 }); connect(); });
connect();
