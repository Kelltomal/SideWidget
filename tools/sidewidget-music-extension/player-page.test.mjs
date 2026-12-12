import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source = readFileSync(new URL('./player-page.js', import.meta.url), 'utf8');

function playerFixture(querySelectorAll = () => []) {
  class Media {
    paused = true;
    ended = false;
    readyState = 4;
    currentTime = 42;
    duration = 240;
    volume = 0.6;
    muted = false;
    currentSrc = 'https://storage.example/stream?private=1';
    seekable = { length: 1, start: () => 0, end: () => 240 };
    play() { this.paused = false; return Promise.resolve(); }
    pause() { this.paused = true; }
  }
  const session = {
    metadata: { title: 'Трек', artist: 'Исполнитель', artwork: [{ src: 'https://cover.example/art.jpg' }] },
    playbackState: 'none',
    setActionHandler() {},
  };
  const context = vm.createContext({ HTMLMediaElement: Media, navigator: { mediaSession: session },
    document: { addEventListener() {}, querySelectorAll }, setTimeout,
    URL, location: { href: 'https://music.yandex.ru/album/1/track/1' }, crypto: { randomUUID: () => 'page' } });
  vm.runInContext(source, context);
  const request = vm.runInContext('globalThis[Symbol.for("sidewidget.player.v1")]', context);
  return { Media, session, request };
}

test('popup plays the open track instead of resuming the old player bar track', async () => {
  let modalClick;
  let resumedOldTrack = false;
  const { Media, session, request } = playerFixture(selector => selector.includes('TrackModalControls') ? [{
    disabled: false, getClientRects: () => [1], getAttribute: () => 'Воспроизведение',
    click: () => modalClick(),
  }] : []);
  const oldTrack = new Media();
  await oldTrack.play();
  oldTrack.pause();
  session.setActionHandler('play', () => { resumedOldTrack = true; });
  const selectedTrack = new Media();
  selectedTrack.currentSrc = 'https://storage.example/selected';
  modalClick = () => queueMicrotask(() => selectedTrack.play());

  const state = await request('state');
  assert.equal((await request('play', null, state.token)).playing, true);
  assert.equal(selectedTrack.paused, false);
  assert.equal(resumedOldTrack, false);
});

test('reads track details and controls a detached player without exposing its stream URL', async () => {
  const { Media, session, request } = playerFixture();
  const media = new Media();
  await media.play();
  let next = 0;
  session.setActionHandler('nexttrack', () => { next++; });
  const state = await request('state');
  assert.equal(state.title, 'Трек');
  assert.equal(state.artist, 'Исполнитель');
  assert.equal(state.cover, 'https://cover.example/art.jpg');
  assert.equal(state.position, 42);
  assert.equal(state.duration, 240);
  assert.equal(state.rate, 1);
  assert.equal(state.volume, 0.6);
  assert.equal(state.capabilities.next, true);
  assert.equal(await request('track-playing'), true);
  assert.equal(JSON.stringify(state).includes('private=1'), false);

  await request('seek', 200, state.token);
  await request('volume', 0.2, state.token);
  await request('mute', true, state.token);
  await request('pause', null, state.token);
  await request('next', null, state.token);
  assert.equal(media.currentTime, 200);
  assert.equal(media.volume, 0.2);
  assert.equal(media.muted, true);
  assert.equal(media.paused, true);
  assert.equal(next, 1);
});

test('rejects stale seeks after a track change and keeps volume for the next media element', async () => {
  const { Media, request } = playerFixture();
  const old = new Media();
  await old.play();
  const first = await request('state');
  await request('volume', 0.3, first.token);
  old.pause();
  const next = new Media();
  next.currentSrc = 'https://storage.example/new';
  await next.play();
  assert.equal(next.volume, 0.3);
  assert.notEqual((await request('state')).token, first.token);
  await assert.rejects(() => request('seek', 12, first.token), /Трек сменился/);
  assert.equal(next.currentTime, 42);
});

test('disables seeking until track duration is known and ignores short browser audio', async () => {
  const { Media, session, request } = playerFixture();
  const priming = new Media();
  priming.duration = 0.015;
  priming.currentTime = 0;
  await priming.play();
  let position = null;
  session.setActionHandler('seekto', ({ seekTime }) => { position = seekTime; });

  const primingState = await request('state');
  assert.equal(await request('track-playing'), false);
  assert.equal(primingState.duration, null);
  assert.equal(primingState.position, null);
  assert.equal(primingState.capabilities.seek, false);
  await assert.rejects(() => request('seek', 1, primingState.token), /недоступно/);

  const track = new Media();
  track.readyState = 0;
  track.duration = NaN;
  await track.play();
  const loading = await request('state');
  assert.equal(loading.position, null);
  assert.equal(loading.capabilities.seek, false);

  track.readyState = 4;
  track.duration = 240;
  await priming.play();
  const ready = await request('state');
  assert.equal(ready.duration, 240);
  assert.equal(ready.capabilities.seek, true);
  await request('seek', 73, ready.token);
  assert.equal(position, 73);
});

test('history gets a single matching player-bar track, never the address bar, stream or another track', async()=>{
  const links=[];
  const {request}=playerFixture(selector=>selector.includes('PlayerBar')&&selector.includes('a[href')?links:[]);
  assert.equal((await request('state')).trackUrl,undefined);
  links.push({href:'https://example.test/track/1',textContent:'Трек'},
    {href:'/track/8',textContent:'Предыдущий'});
  assert.equal((await request('state')).trackUrl,undefined);
  links.push({href:'/album/2/track/42/?utm=ignored#copy',textContent:' Трек '});
  assert.equal((await request('state')).trackUrl,'https://music.yandex.ru/album/2/track/42');
  links.push({href:'/track/123',textContent:'Трек'});
  assert.equal((await request('state')).trackUrl,undefined);
});
