import assert from 'node:assert/strict';
import test from 'node:test';
import { controlYandexPage, isTrackPage, parseTrack, playTrack, roomDestination } from './playback.mjs';
import { registerTrackMenus } from './context-menu.mjs';

const track = 'https://music.yandex.ru/album/123/track/456';

test('registers track actions for the page and link contexts without duplicates', () => {
  const entries = new Map();
  const requests = [];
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
  registerTrackMenus(browser, (url, tabId) => requests.push([url, tabId]));
  install();
  install();
  const [page, link] = [...entries.values()];
  assert.deepEqual(page.contexts, ['page']);
  assert.deepEqual(link.contexts, ['link']);
  assert.ok(page.documentUrlPatterns.includes('https://music.yandex.ru/album/*/track/*'));
  assert.deepEqual(link.targetUrlPatterns, page.documentUrlPatterns);

  click({ menuItemId: page.id, pageUrl: track }, { id: 8 });
  click({ menuItemId: link.id, linkUrl: track+'?from=chat', pageUrl: 'https://example.com' }, { id: 9 });
  click({ menuItemId: link.id, pageUrl: track, linkUrl: 'https://music.yandex.ru/artist/123' }, { id: 9 });
  click({ menuItemId: 'unrelated', pageUrl: track }, { id: 9 });
  assert.deepEqual(requests, [[track, 8], [track, 9]]);
});

test('starts the requested track control instead of the album control', () => {
  const clicked = [];
  const button = (where, label) => ({
    disabled: false, getClientRects: () => [1], title: '', getAttribute: () => label,
    closest: selector => where === 'track' && selector.includes('TrackModalControls_controlsContainer') ? {} : null,
    click: () => clicked.push(where),
  });
  const originalDocument = globalThis.document;
  try {
    globalThis.document = { querySelectorAll: selector => selector === 'button'
      ? [button('album','Воспроизведение'), button('track','Воспроизведение')] : [] };
    assert.equal(controlYandexPage('play', false, false, false), 'clicked');
    assert.deepEqual(clicked,['track']);
    globalThis.document = { querySelectorAll: selector => selector === 'button'
      ? [button('album','Воспроизведение'), button('track','Пауза')] : [] };
    assert.equal(controlYandexPage('play', false, true, false), true);
    assert.deepEqual(clicked,['track']);
  } finally { globalThis.document = originalDocument; }
});

test('normalizes tracks and rejects other destinations', () => {
  assert.equal(parseTrack(track + '?utm_source=chat'), track);
  assert.throws(() => parseTrack('https://music.yandex.ru.example/album/123/track/456'));
  assert.throws(() => parseTrack('https://music.yandex.ru/artist/123'));
});

test('pauses the previous tab before launching in the background', async () => {
  const events = [];
  const browser = {
    tabs: {
      query: async () => [{ id: 1, audible: true, url: track }],
      update: async (id, options) => { events.push([id, options]); },
      create: async options => { events.push(options); return { id: 2, url: track }; },
    },
    windows: { getAll: async () => [{ id: 8, focused: true }] },
    storage: { session: { get: async () => ({}), set: async () => {} } },
  };
  await playTrack(browser, track, async (id, action) => { events.push([action, id]); return true; });
  assert.deepEqual(events, [
    [1, { muted: true }], ['pause', 1], [1, { muted: false }],
    { url: track, active: false, windowId: 8 }, ['play', 2],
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
      update: async (id, options) => { events.push([id, options]); },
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
  assert.deepEqual(events,[['playing',1],['playing',2],[1,{ muted:true }],['pause',1],[1,{ muted:false }],'create',['play',3]]);
});

test('reuses the managed tab with no activation parameter', async () => {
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
  assert.deepEqual(events, [['playing', 3], ['pause', 3], [3, { url: track }], ['play', 3]]);
});

test('hands a track to an HTTPS room without putting the track in the server request', () => {
  const url = new URL(roomDestination(' https://192.168.1.23:47831/ ', track + '?from=chat'));
  assert.equal(url.origin, 'https://192.168.1.23:47831');
  assert.equal(url.search, '');
  assert.equal(new URLSearchParams(url.hash.slice(1)).get('track'), track);
  assert.throws(() => roomDestination('http://192.168.1.23:47831', track), /HTTPS/);
  assert.throws(() => roomDestination('https://user@192.168.1.23:47831', track), /HTTPS/);
});

test('accepts a canonical album redirect only for the requested track', () => {
  const short = 'https://music.yandex.ru/track/456';
  assert.equal(isTrackPage(track + '?from=redirect', short), true);
  assert.equal(isTrackPage('https://music.yandex.ru/album/123/track/789', short), false);
  assert.equal(isTrackPage('https://example.com/album/123/track/456', short), false);
  assert.equal(isTrackPage('https://music.yandex.ru/album/123', short), false);
});

test('existing audio cannot confirm the requested track before clicking its control', () => {
  const prior = globalThis.document;
  try {
    globalThis.document = { querySelectorAll: selector => selector === 'audio,video'
      ? [{ paused: false, ended: false, readyState: 4 }] : [] };
    assert.equal(controlYandexPage('play', true, false, false), false);
  } finally { globalThis.document = prior; }
});

test('an expired launch does not touch browser tabs or play controls', async () => {
  const actions = [];
  const browser = {
    storage: { session: { get: async () => ({}), set: async () => {} } },
    tabs: { query: async () => [], create: async () => { actions.push('create'); return { id: 1 }; } },
    windows: { getAll: async () => [{ id: 8, focused: true }] },
  };
  await assert.rejects(playTrack(browser, track, async () => true, () => false), /время/);
  assert.deepEqual(actions, []);
});

test('an expired launch cannot navigate after waiting for the browser', async () => {
  let allowed = true;
  const actions = [];
  const browser = {
    storage: { session: { get: async () => ({}), set: async () => {} } },
    tabs: { query: async () => [], create: async () => { actions.push('create'); return { id: 1 }; } },
    windows: { getAll: async () => { allowed = false; return [{ id: 8, focused: true }]; } },
  };
  await assert.rejects(playTrack(browser, track, async () => true, () => allowed), /время/);
  assert.deepEqual(actions, []);
});

test('an expired page injection cannot click a valid track control', () => {
  const prior = globalThis.document;
  const clicks = [];
  try {
    globalThis.document = { querySelectorAll: selector => selector === 'button'
      ? [{ disabled: false, getClientRects: () => [1], getAttribute: () => 'Play',
        closest: () => true, click: () => clicks.push('play') }] : [] };
    assert.equal(controlYandexPage('play', false, false, false, 1), false);
    assert.deepEqual(clicks, []);
  } finally { globalThis.document = prior; }
});

test('a late browser response cannot confirm playback', async () => {
  let allowed = true;
  const browser = {
    storage: { session: { get: async () => ({}), set: async () => {} } },
    tabs: { query: async () => [], create: async () => ({ id: 1 }) },
    windows: { getAll: async () => [{ id: 8, focused: true }] },
  };
  await assert.rejects(playTrack(browser, track, async () => {
    allowed = false;
    return true;
  }, () => allowed), /время/);
});
