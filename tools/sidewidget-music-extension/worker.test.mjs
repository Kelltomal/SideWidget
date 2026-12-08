import assert from 'node:assert/strict';
import test from 'node:test';
import { controlYandexPage, matchesTrackPage, parseTrack, playTrack } from './playback.mjs';
import { registerTrackMenus } from './context-menu.mjs';
import {readPlayer} from './browser-player.mjs';
import {lanOriginKey, remoteTrackTarget} from './lan-player.mjs';

const track = 'https://music.yandex.ru/album/123/track/456';
globalThis.MouseEvent ??= Event;

test('registers track actions for the page and link contexts without duplicates', () => {
  const entries = new Map();
  const requests = [];
  const forwarded = [];
  let install;
  let click;
  const browser = {
    runtime: { onInstalled: { addListener: listener => { install = listener; } } },
    contextMenus: {
      create: options => { assert.ok(!entries.has(options.id)); entries.set(options.id, options); },
      remove: (id, done) => { entries.delete(id); done(); },
      onClicked: { addListener: listener => { click = listener; } },
    },
  };
  registerTrackMenus(browser, (url, tabId) => requests.push([url, tabId]), (url, tabId) => forwarded.push([url, tabId]));
  install();
  install();
  const [page, link, remotePage, remoteLink] = [...entries.values()];
  assert.deepEqual(page.contexts, ['page']);
  assert.deepEqual(link.contexts, ['link']);
  assert.ok(page.documentUrlPatterns.includes('https://music.yandex.ru/album/*/track/*'));
  assert.deepEqual(link.targetUrlPatterns, page.documentUrlPatterns);

  click({ menuItemId: page.id, pageUrl: track }, { id: 8 });
  click({ menuItemId: link.id, linkUrl: track+'?from=chat', pageUrl: 'https://example.com' }, { id: 9 });
  click({ menuItemId: link.id, pageUrl: track, linkUrl: 'https://music.yandex.ru/artist/123' }, { id: 9 });
  click({ menuItemId: 'unrelated', pageUrl: track }, { id: 9 });
  click({ menuItemId: remotePage.id, pageUrl: track }, { id: 8 });
  click({ menuItemId: remoteLink.id, linkUrl: track }, { id: 9 });
  assert.deepEqual(requests, [[track, 8], [track, 9]]);
  assert.deepEqual(forwarded, [[track, 8], [track, 9]]);
});

test('LAN handoff sends only the canonical track to the saved host', async () => {
  const storage = {get: async () => ({[lanOriginKey]:'http://192.168.10.2:47831'})};
  const target = new URL(await remoteTrackTarget(storage, track+'?from=chat'));
  assert.equal(target.origin, 'http://192.168.10.2:47831');
  assert.deepEqual([...new URLSearchParams(target.hash.slice(1))], [['track', track]]);
  await assert.rejects(() => remoteTrackTarget(storage, 'https://example.test/track/1'));
  await assert.rejects(() => remoteTrackTarget({get: async () => ({})}, track), /Сначала откройте пульт/);
});

test('reads the real tab title only from the chosen browser player', async () => {
  const browser = {
    tabs: {query: async () => [{id:1,title:'Пауза'}, {id:2,title:'Плейлист — Яндекс Музыка'}]},
    storage: {session: {get: async () => ({playerTabId:1})}},
    scripting: {executeScript: async ({target}) => [{result:{ok:true,state:{title:'Трек',playing:target.tabId===2}}}]},
  };
  const player = await readPlayer(browser);
  assert.equal(player.tabId, 2);
  assert.equal(player.tabTitle, 'Плейлист — Яндекс Музыка');
  assert.equal(player.title, 'Трек');
});

test('starts the requested track control instead of the album control', async () => {
  const clicked = [];
  const button = (where, label) => ({
    disabled: false, getClientRects: () => [1], title: '', getAttribute: () => label,
    closest: selector => where === 'track' && selector.includes('TrackModalControls_controlsContainer') ? {} : null,
    click: () => clicked.push(where),
    dispatchEvent: event => { clicked.push(where); event.preventDefault(); return false; },
  });
  const originalDocument = globalThis.document;
  try {
    globalThis.document = { querySelectorAll: selector => selector === 'button'
      ? [button('album','Воспроизведение'), button('track','Воспроизведение')] : [] };
    assert.equal(await controlYandexPage('play', false, false, false), 'clicked');
    assert.deepEqual(clicked,['track']);
    const audio = { paused: false, ended: false, readyState: 4, duration: 0.015 };
    globalThis.document = { querySelectorAll: selector => selector === 'button'
      ? [button('album','Воспроизведение'), button('track','Пауза')] : [audio] };
    assert.equal(await controlYandexPage('play', false, true, false), false);
    audio.duration = 180;
    assert.equal(await controlYandexPage('play', false, true, false), true);
    assert.deepEqual(clicked,['track']);
  } finally { globalThis.document = originalDocument; }
});

test('retries the track button when its click handler has yet to load', async () => {
  const originalDocument = globalThis.document;
  let hydrated = false;
  let played = false;
  try {
    globalThis.document = { querySelectorAll: selector => selector === 'button' ? [{
      disabled: false, getClientRects: () => [1], title: '', getAttribute: () => null,
      textContent: 'Слушать', closest: path => path.includes('TrackModalControls') ? {} : null,
      click: () => { played = hydrated; },
      dispatchEvent: event => {
        if (!hydrated) return true;
        event.preventDefault();
        played = true;
        return false;
      },
    }] : [] };
    assert.equal(await controlYandexPage('play', false, false, false), false);
    assert.equal(played, false);
    hydrated = true;
    assert.equal(await controlYandexPage('play', false, false, false), 'clicked');
    assert.equal(played, true);
  } finally { globalThis.document = originalDocument; }
});

test('normalizes tracks and rejects other destinations', () => {
  assert.equal(parseTrack(track + '?utm_source=chat'), track);
  assert.throws(() => parseTrack('https://music.yandex.ru.example/album/123/track/456'));
  assert.throws(() => parseTrack('https://music.yandex.ru/artist/123'));
});

test('switches tracks in the playing tab even when an idle managed tab exists', async () => {
  const events = [];
  const browser = {
    tabs: {
      query: async () => [{ id: 1, audible: true, url: track.replace('456', '457') }, { id: 2, audible: false, url: track }],
      update: async (id, options) => { events.push([id, options]); return {id}; },
      create: async () => assert.fail('opened a duplicate tab'),
    },
    windows: { getAll: async () => [{ id: 8, focused: true }] },
    scripting: { executeScript: async ({target, args}) => {
      events.push(['navigate', target.tabId, args[0]]);
      return [{result: true}];
    }},
    storage: { session: { get: async () => ({playerTabId: 2}), set: async () => {} } },
  };
  await playTrack(browser, track, async (id, action) => { events.push([action, id]); return action !== 'playing'; });
  assert.deepEqual(events, [
    ['playing', 2], [1, { muted: true }], ['pause', 1], [1, { muted: false }],
    ['navigate', 1, track], ['play', 1],
  ]);
});

test('preserves the mute and aborts if the previous tab does not pause', async () => {
  const updates = [];
  const browser = {
    tabs: {
      query: async () => [{ id: 1, audible: true, url: track }],
      update: async (id, options) => updates.push([id, options]),
      create: async () => assert.fail('started a second tab'),
    },
    storage: { session: { get: async () => ({}) } },
  };
  await assert.rejects(playTrack(browser, track, async () => false), /паузу/);
  assert.deepEqual(updates, [[1, { muted: true }]]);
});

test('probes tabs whose device does not report audible before starting a track', async () => {
  const events = [];
  const browser = {
    tabs: {
      query: async () => [{ id: 1, audible: false, url: track }, { id: 2, audible: false, url: track }],
      update: async (id, options) => { events.push([id, options]); return {id}; },
      create: async () => { events.push('create'); return { id: 3 }; },
    },
    windows: { getAll: async () => [{ id: 8, focused: true }] },
    storage: { session: { get: async () => ({}), set: async () => {} } },
  };
  await playTrack(browser, track, async (id, action, _url, hadAudio) => {
    events.push([action,id]);
    if (action === 'pause') assert.equal(hadAudio,true);
    return action !== 'playing' || id === 1;
  });
  assert.deepEqual(events,[['playing',1],['playing',2],[1,{ muted:true }],['pause',1],[1,{ muted:false }],['play',1]]);
});

test('reuses the managed tab for the same URL without reloading it', async () => {
  const events = [];
  const browser = {
    tabs: {
      query: async () => [{ id: 3, url: track, audible: false, mutedInfo: { muted: true } }],
      update: async (id, options) => { events.push([id, options]); return { id }; },
      create: async () => assert.fail('opened a duplicate tab'),
    },
    storage: { session: { get: async () => ({ playerTabId: 3 }), set: async () => {} } },
  };
  await playTrack(browser, track, async (id, action) => { events.push([action, id]); return action !== 'playing'; });
  assert.deepEqual(events, [['playing', 3], ['play', 3]]);
});

test('reuses an open Yandex tab while playback is between tracks', async () => {
  const calls = [];
  const browser = {
    tabs: {
      query: async () => [{ id: 3, url: 'https://music.yandex.ru/album/1/track/1', active: true }],
      update: async (id, options) => { calls.push([id, options]); return {id}; },
      create: async () => assert.fail('opened an extra tab'),
    },
    storage: { session: { get: async () => ({}), set: async () => {} } },
  };
  await playTrack(browser, track, async (id, action) => {
    calls.push([action, id]);
    return action === 'play';
  }, true);
  assert.deepEqual(calls, [['playing', 3], [3, {url: track}], ['play', 3]]);
});

test('a command for an existing browser player never creates a tab in an unrelated profile', async () => {
  const browser = {
    tabs: {
      query: async () => [],
      update: async () => assert.fail('changed an idle tab'),
      create: async () => assert.fail('opened a tab'),
    },
    storage: { session: { get: async () => ({ playerTabId: 3 }) } },
  };
  await assert.rejects(playTrack(browser, track, async () => false, true), /вкладк/i);
});

test('host playback accepts a canonical album redirect only for the requested track', () => {
  const request = 'https://music.yandex.ru/track/42';
  assert.equal(matchesTrackPage('https://music.yandex.ru/album/3/track/42?from=link', request), true);
  assert.equal(matchesTrackPage('https://music.yandex.ru/album/3/track/43', request), false);
  assert.equal(matchesTrackPage('https://example.test/track/42', request), false);
});

test('LAN track opens in background while the host is using the managed tab', async () => {
  const calls = [];
  const browser = {
    storage: {session: {get: async () => ({playerTabId: 7}), set: async () => {}}},
    tabs: {
      query: async () => [{id: 7, active: true, url: 'https://music.yandex.ru/'}],
      create: async options => { calls.push(options); return {id: 8}; },
      update: async () => assert.fail('navigated the visible tab'),
    },
    windows: {getAll: async () => [{id: 3, focused: true}]},
  };
  await playTrack(browser, track, async (_id, action) => action === 'play', false, true);
  assert.deepEqual(calls, [{url: track, active: false, windowId: 3}]);
});
