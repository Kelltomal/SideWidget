import assert from 'node:assert/strict';
import test from 'node:test';
import { controlYandexPage, matchesTrackPage, parseTrack, playTrack } from './playback.mjs';
import { registerTrackMenus } from './context-menu.mjs';
import {readPlayer} from './browser-player.mjs';
import {lanOriginKey, remoteTrackTarget} from './lan-player.mjs';

const track = 'https://music.yandex.ru/album/123/track/456';
const legacyNextTimeout = 'Дополнение SideWidget не ответило. Проверьте, что Next Music запущен и дополнение загружено.';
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
  registerTrackMenus(browser, (url, tabId) => requests.push([url, tabId]), (url, tabId, command) => forwarded.push([url, tabId, command]));
  install();
  install();
  const [page, link, remotePage, remoteLink, queuePage, queueLink] = [...entries.values()];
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
  click({ menuItemId: queuePage.id, pageUrl: track }, { id: 8 });
  click({ menuItemId: queueLink.id, linkUrl: track+'?from=chat' }, { id: 9 });
  click({ menuItemId: queueLink.id, linkUrl: 'https://other.test/track/1' }, { id: 9 });
  assert.match(queueLink.title,/Добавить в очередь/);
  assert.deepEqual(requests, [[track, 8], [track, 9]]);
  assert.deepEqual(forwarded, [[track, 8,'track'], [track, 9,'track'],[track,8,'queue.add'],[track,9,'queue.add']]);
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

test('idle playback reopens a background tab in the previous music window', async () => {
  const calls = [];
  const browser = {
    storage:{session:{get:async()=>({lastMusicTabId:4,lastMusicWindowId:9}),set:async()=>{}}},
    windows:{getAll:async()=>[{id:1,focused:true},{id:9}]},
    tabs:{query:async()=>[],create:async options=>{calls.push(options);return {id:5,windowId:9};}},
  };
  await playTrack(browser,track,async (_,action)=>action==='play',false,true);
  assert.deepEqual(calls,[{url:track,active:false,windowId:9}]);
});

test('both local playback and readout follow the last playing tab during silence', async () => {
  const tabs=[{id:1,url:track},{id:2,url:track}];
  const browser={
    storage:{session:{get:async()=>({playerTabId:1,lastMusicTabId:2}),set:async()=>{}}},
    tabs:{query:async()=>tabs},
    scripting:{executeScript:async()=>[{result:{ok:true,state:{title:'Track',playing:false}}}]},
  };
  assert.equal((await readPlayer(browser)).tabId,2);
  await playTrack(browser,track,async (id,action)=>action==='play' && id===2);
});

test('LAN popup respects selected player, playback rights and room volume limit', async () => {
  const {remotePlayer}=await import('./lan-player.mjs');
  const snapshot={media:{selectedId:'second',sessions:[
    {id:'first',playing:true},{id:'second',playing:true,canPause:true,durationSeconds:120}]},
    audio:{volumeLimit:.6,sources:{second:{volume:.5,muted:true}}},
    permissions:{volume:true,tracks:false,playback:false}};
  const player=remotePlayer(snapshot);
  assert.equal(player.token,'second');
  assert.equal(player.capabilities.pause,false);
  assert.equal(player.volume,.5);
  assert.equal(player.limit,.6);
  assert.equal(player.tracks,false);
  snapshot.media.selectedId=null;
  assert.equal(remotePlayer(snapshot).needsChoice,true);
});

test('LAN commands are scoped to the paired port and never replayed on failure', async () => {
  const {requestRemote}=await import('./lan-player.mjs');
  const address=new URL('http://192.168.1.1:47831/');
  let attempts=0;
  const browser={
    permissions:{contains:async()=>true},
    tabs:{query:async()=>[{id:1,url:'http://192.168.1.1:47830/'},{id:2,url:address.href}]},
    scripting:{executeScript:async({target,args,world})=>{
      attempts++;
      assert.equal(target.tabId,2);assert.equal(world,'ISOLATED');
      assert.equal(args[0],address.origin);
      assert.match(args[1].requestId,/^[0-9a-f-]{36}$/);
      return [{result:{ok:false,message:'timeout'}}];
    }},
  };
  await assert.rejects(requestRemote(browser,address,{command:'next',id:'player'}),/timeout/);
  assert.equal(attempts,1);
});

test('explicit PC launch uses the existing paired tab even without a media session', async () => {
  const {playOnComputer}=await import('./lan-player.mjs');
  const sent=[];
  const origin='http://192.168.10.2:47831';
  const browser={
    storage:{local:{get:async()=>({lanOrigin:origin})}},permissions:{contains:async()=>true},
    tabs:{query:async()=>[{id:1,url:origin+'/'}],create:async()=>assert.fail('duplicate tab')},
    scripting:{executeScript:async({args:[,command]})=>{
      if(command)sent.push(command);
      return [{result:{ok:true,state:{media:{sessions:[]},audio:{},permissions:{tracks:true}}}}];
    }},
  };
  assert.equal(await playOnComputer(browser,track),true);
  assert.equal(sent.length,1);
  assert.equal(sent[0].trackUrl,track);
  assert.equal(sent[0].id,undefined);
});

test('LAN caches only known artwork hashes and isolates them by host and port', async () => {
  const {requestRemote}=await import('./lan-player.mjs');
  const hash='A'.repeat(64),cover='data:image/png;base64,abc';
  const address=new URL('http://192.168.10.3:47831/');
  const known=[];
  const browser={
    permissions:{contains:async()=>true},
    tabs:{query:async()=>[{id:1,url:address.href}]},
    scripting:{executeScript:async({args:[,,header]})=>{
      known.push(header);
      const artwork=known.length===1 ? cover : undefined;
      return [{result:{ok:true,state:{media:{sessions:[{artworkKey:hash,artwork},{artworkKey:'bogus',artwork:cover}]}}}}];
    }},
  };
  await requestRemote(browser,address);
  assert.equal((await requestRemote(browser,address)).media.sessions[0].artwork,cover);
  address.port='47830';
  assert.equal((await requestRemote(browser,address)).media.sessions[0].artwork,undefined);
  assert.deepEqual(known,['',hash,'']);
});

test('one PC menu action restores a closed paired tab, or focuses it for pairing without sending', async t => {
  t.mock.method(globalThis,'fetch',async()=>Response.json({room:null}));
  const {playOnComputer}=await import('./lan-player.mjs');
  for(const paired of [true,false]){
    let opened,attempts=0,focused=false;
    const origin='http://192.168.10.4:47831';
    const browser={
      storage:{local:{get:async()=>({lanOrigin:origin})}},permissions:{contains:async()=>true},
      tabs:{
        query:async()=>opened?[opened]:[],
        create:async options=>{
          assert.equal(opened,undefined);assert.equal(options.active,false);
          assert.equal(new URLSearchParams(new URL(options.url).hash.slice(1)).get('track'),track);
          opened={id:7,url:origin+'/',status:'loading'};
          return opened;
        },
        get:async()=>{opened.status='complete';return opened;},
        update:async(id,options)=>{assert.equal(id,7);focused=options.active;},
      },
      scripting:{executeScript:async({args:[,command]})=>{
        if(command)attempts++;
        return [{result:{ok:paired,state:{media:{sessions:[]},audio:{},permissions:{tracks:true}}}}];
      }},
    };
    assert.equal(await playOnComputer(browser,track),paired);
    assert.equal(attempts,paired?1:0);
    assert.equal(focused,!paired);
  }
});

test('discarded LAN tab wakes once without duplicating a tab or sending a command', async t => {
  t.mock.method(globalThis,'fetch',async()=>Response.json({room:null}));
  const {requestRemote}=await import('./lan-player.mjs');
  const address=new URL('http://192.168.10.5:47831/');
  let reloads=0;
  const browser={
    permissions:{contains:async()=>true},
    tabs:{query:async()=>[{id:1,url:address.href,discarded:true}],reload:async()=>{reloads++;}},
    scripting:{executeScript:async()=>assert.fail('unexpected command')},
  };
  await assert.rejects(requestRemote(browser,address,null,()=>true),/Подключаемся/);
  await assert.rejects(requestRemote(browser,address,{command:'next'},()=>true),/закрыта/);
  assert.equal(reloads,1);
});

test('offline PC does not create error tabs or receive a saved pairing key during the availability check',async t=>{
  const {requestRemote}=await import('./lan-player.mjs');
  const address=new URL('http://192.168.10.8:47831/');
  const probes=[];
  t.mock.method(globalThis,'fetch',async(url,options)=>{
    probes.push({url,options});
    throw Error('offline');
  });
  const browser={
    permissions:{contains:async()=>true},
    tabs:{query:async()=>[],create:async()=>assert.fail('error tab')},
    scripting:{executeScript:async()=>assert.fail('sent command while offline')},
  };
  await assert.rejects(requestRemote(browser,address,null,()=>true),/Нет связи/);
  await assert.rejects(requestRemote(browser,address,{command:'next'},()=>true),/закрыта/);
  assert.equal(probes.length,1);
  assert.equal(probes[0].url,address.origin+'/remote/config');
  assert.equal(probes[0].options.credentials,'omit');
  assert.equal(probes[0].options.redirect,'error');
  assert.equal(probes[0].options.headers,undefined);
});

test('stale tab audible after a natural end does not block the next track or mask detached audio', async()=>{
  const key=Symbol.for('sidewidget.player.v1');
  const original=globalThis.document, player=globalThis[key];
  try{
    const audio={paused:true,ended:true};
    globalThis.document={querySelectorAll: selector=>selector==='button'?[]:[audio]};
    globalThis[key]=async()=>false;
    assert.equal(await controlYandexPage('pause',true,false,true),true);
    globalThis[key]=async()=>true;
    assert.equal(await controlYandexPage('pause',true,true,true),false);
  }finally{
    globalThis.document=original;
    if(player)globalThis[key]=player;else delete globalThis[key];
  }
});

test('recovering the managed tab restores only a temporary mute left by this extension',async()=>{
  for(const [reason,extensionId,expected] of [['extension','sidewidget',true],['user',undefined,false],['extension','other',false]]){
    const changes=[];
    const browser={
      runtime:{id:'sidewidget'},
      tabs:{
        query:async()=>[{id:3,active:false,url:track,mutedInfo:{muted:true,reason,extensionId}}],
        update:async(id,change)=>changes.push([id,change])
      },
      storage:{session:{get:async()=>({playerTabId:3}),set:async()=>{}}}
    };
    await playTrack(browser,track,async (_,action)=>action==='play',false,true);
    assert.deepEqual(changes,expected?[[3,{muted:false}]]:[]);
  }
});

test('native read-player returns a fresh clock and a canonical link, with no tab navigation or stream URL',async()=>{
  const original=globalThis.chrome;
  let native,position=10,multiple=false;
  const messages=[];
  const event={addListener(){}};
  const port={onMessage:{addListener(fn){native=fn;}},onDisconnect:event,postMessage(message){messages.push(message);}};
  globalThis.chrome={
    runtime:{onMessage:event,onStartup:event,onInstalled:event,connectNative:()=>port},
    contextMenus:{onClicked:event},alarms:{onAlarm:event},action:{setBadgeText(){}},
    tabs:{onUpdated:event,onRemoved:event,query:async()=>[{id:1,title:'Плеер'},...(multiple?[{id:2,title:'Другая вкладка'}]:[])]},
    storage:{session:{get:async()=>({lastMusicTabId:1})}},
    scripting:{executeScript:async()=>[{result:{ok:true,state:{
      title:'Музыка',artist:'Автор',playing:true,position,duration:182,rate:1.5,trackUrl:track,cover:'https://example.test/secret'
    }}}]}
  };
  try{
    await import('./worker.mjs?read-clock');
    native({ready:true,reportsTabTitles:true});
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(messages[0].reportsPlayback,true);
    assert.equal(messages[1].position,10);
    position=11;
    native({type:'read-player'});
    await new Promise(resolve=>setImmediate(resolve));
    assert.deepEqual(messages[2],{type:'player-tab',playing:true,position:11,duration:182,rate:1.5,tab:{title:'Музыка',artist:'Автор',tabTitle:'Плеер',trackUrl:track}});
    multiple=true;
    native({type:'read-player'});
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(messages[3].duration,null,'two playing tabs cannot supply an unambiguous end-of-track timer');
  }finally{if(original)globalThis.chrome=original;else delete globalThis.chrome;}
});

test('popup queries native queue without a LAN link and correlates state separately from commands',async()=>{
  const original=globalThis.chrome;
  const event={addListener(){}};
  const sent=[];
  let receive,fromPopup,disconnect;
  const port={
    onMessage:{addListener:fn=>{receive=fn;}},
    onDisconnect:{addListener:fn=>{disconnect=fn;}},
    postMessage:message=>sent.push(message)
  };
  const id='self';
  const sender={id,url:'chrome-extension://self/popup.html'};
  globalThis.chrome={
    runtime:{id,getURL:file=>'chrome-extension://self/'+file,onMessage:{addListener:fn=>{fromPopup=fn;}},
      onInstalled:event,onStartup:event,connectNative:()=>port},
    contextMenus:{onClicked:event},alarms:{onAlarm:event},action:{setBadgeText(){}},
    tabs:{onUpdated:event,onRemoved:event,query:async()=>[]},
  };
  const invoke=message=>new Promise(resolve=>assert.equal(fromPopup(message,sender,resolve),true));
  try{
    await import('./worker.mjs?popup-library');
    receive({ready:true,library:true});
    const read={type:'player-state',historyVersion:'*'};
    assert.equal(fromPopup(read,{id,url:'https://music.yandex.ru/'},assert.fail),undefined);
    assert.equal(fromPopup(read,{id:'different',url:sender.url},assert.fail),undefined);
    const state=invoke(read);
    const add=invoke({type:'library-command',body:{command:'queue.add',trackUrl:track+'?from=chat'}});
    assert.equal(sent.length,3);
    const [,poll,write]=sent;
    assert.equal(poll.historyVersion,'*');
    assert.equal(write.body.trackUrl,track);
    assert.equal(write.body.requestId,write.requestId);
    assert.notEqual(poll.requestId,write.requestId);
    receive({type:'library-result',requestId:write.requestId,ok:true,state:{accepted:true}});
    assert.deepEqual(await add,{ok:true});
    receive({type:'library-result',requestId:poll.requestId,ok:true,state:{queue:{tracks:[]},history:{version:'one',entries:[]}}});
    const current=(await state).state;
    assert.equal(current.library,true);
    assert.deepEqual(current.history.entries,[]);
    assert.equal(current.available,false);
    const nextState=invoke(read);
    receive({type:'library-result',requestId:sent.at(-1).requestId,ok:true,state:{
      queue:{tracks:[]},nextMusic:{connected:true,playing:true,title:'Next song'}
    }});
    const next=(await nextState).state;
    assert.equal(next.token,'next-music');
    assert.equal(next.capabilities.pause,true);
    const pause=invoke({type:'library-command',body:{command:'next.control',nextControl:'pause'}});
    assert.equal(sent.at(-1).body.nextControl,'pause');
    receive({type:'library-result',requestId:sent.at(-1).requestId,ok:true,state:{accepted:true}});
    assert.deepEqual(await pause,{ok:true});
    const play=invoke({type:'library-command',body:{command:'queue.play',queueId:'first'}});
    receive({type:'library-result',requestId:sent.at(-1).requestId,ok:false,message:legacyNextTimeout});
    const failed=await play;
    assert.equal(failed.ok,false);
    assert.match(failed.message,/тре[яй]/i);
    const invalid=await invoke({type:'library-command',body:{command:'history.clear'}});
    assert.equal(invalid.ok,false);
    const unknown=invoke({type:'library-command',body:{command:'track',trackUrl:track}});
    disconnect();
    const failure=await unknown;
    assert.equal(failure.ok,false);
    assert.match(failure.message,/перед повтором/);
    assert.equal(sent.length,7,'a lost native result must never resubmit a command');
    assert.equal((await invoke(read)).state.library,false);
  } finally {globalThis.chrome=original;}
});

test('LAN queue keeps the failed item and explains how to reconnect older Next Music hosts without retrying',async()=>{
  const {requestRemote,remotePlayer}=await import('./lan-player.mjs');
  const address=new URL('http://192.168.10.2:47831/');
  const queue={tracks:[{id:'first',url:track}],errorId:'first',error:legacyNextTimeout};
  const snapshot={media:{sessions:[]},audio:{},permissions:{tracks:true},queue};
  const state=remotePlayer(snapshot);
  assert.deepEqual(state.queue.tracks,queue.tracks);
  assert.equal(state.queue.errorId,'first');
  assert.match(state.queue.error,/тре[яй]/i);
  assert.equal(remotePlayer({...snapshot,queue:{...queue,error:'Доступ отозван'}}).queue.error,'Доступ отозван');
  let attempts=0;
  const browser={permissions:{contains:async()=>true},tabs:{query:async()=>[{id:1,url:address.href}]},
    scripting:{executeScript:async()=>{attempts++;return [{result:{ok:false,message:legacyNextTimeout}}];}}};
  await assert.rejects(requestRemote(browser,address,{command:'queue.play',queueId:'first'}),e=>e.message===state.queue.error);
  assert.equal(attempts,1);
});

test('queue menu uses the paired LAN tab once and never resends a timed-out queue command',async()=>{
  const {playOnComputer,remotePlayer}=await import('./lan-player.mjs');
  const sent=[];
  const origin='http://192.168.10.2:47831';
  const browser={
    storage:{local:{get:async()=>({lanOrigin:origin})}},permissions:{contains:async()=>true},
    tabs:{query:async()=>[{id:1,url:origin+'/'}],create:async()=>assert.fail('duplicate tab')},
    scripting:{executeScript:async({args:[,command]})=>{
      if(command){sent.push(command);return [{result:{ok:false,message:'timeout'}}];}
      return [{result:{ok:true,state:{media:{sessions:[]},audio:{},permissions:{tracks:true}}}}];
    }}
  };
  await assert.rejects(playOnComputer(browser,track,'queue.add'),/timeout/);
  assert.deepEqual(sent.map(s=>s.command),['queue.add']);
  await assert.rejects(playOnComputer(browser,track,'queue.remove'),/недоступна/);
  for(const permissions of [{tracks:true},{tracks:false,library:true}]){
    const player=remotePlayer({permissions,media:{sessions:[]},audio:{},history:{version:'private',entries:[]}});
    assert.equal(player.history,undefined);
    assert.equal(player.library,false);
  }
});
