import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import {runInNewContext} from 'node:vm';

const addon = await readFile(new URL('../../src/SideWidget.App/Assets/NextMusic/sidewidget.js',import.meta.url),'utf8');

test('a live check distinguishes missing API, lost connection, rejected key and accepted poll without taking extra work',async()=>{
  const window={};
  const state=()=>window[Symbol.for('sidewidget.nextmusic.v1')]?.state;
  const observed=[],urls=[];
  await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>reject(Error('missing health updates')),1000);
    runInNewContext(addon,{
      location:{origin:'https://music.yandex.ru'},window,AbortSignal,
      setTimeout(wake){
        observed.push(state());
        window.nextmusicApi??={getState:()=>({status:'paused'}),getCurrentTrack:()=>null,
          playTrackById(){reject(Error('unexpected launch'));}};
        if(observed.length<4)queueMicrotask(wake);
        else{clearTimeout(timer);resolve();}
      },
      async fetch(url){
        urls.push(url);
        if(urls.length===1)throw Error('host not started');
        return {status:urls.length===2?403:204};
      },
    });
  });
  assert.deepEqual(observed,['api-unavailable','unreachable','rejected','connected']);
  assert.deepEqual(urls,Array(3).fill('http://127.0.0.1:47832/next'));
});

test('background timer delays do not stretch the cold-start grace period beyond the host deadline',async()=>{
  let now=0;
  const window={nextmusicApi:{getState:()=>null,getQueueSnapshot:()=>null,getCurrentTrack:()=>null,playTrackById:()=>false}};
  const firstPoll=await new Promise((resolve,reject)=>{
    runInNewContext(addon,{
      location:{origin:'https://music.yandex.ru'},window,AbortSignal,Date:{now:()=>now},
      setTimeout(wake,delay){
        if(delay!==250)return;
        now+=1000;
        if(now>=30000)reject(Error('host already timed out'));
        else queueMicrotask(wake);
      },
      async fetch(){resolve(now);return {status:204};}
    });
  });
  assert.equal(firstPoll,15000);
});

test('cold Next Music waits for its API and queue, then confirms only the requested track',async()=>{
  let api,ready=false,playing=false,polls=0;
  const calls=[];
  const requestId='1'.repeat(32);
  const window={};
  const result=await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>reject(Error('add-on failed to report')),1000);
    runInNewContext(addon,{
      location:{origin:'https://music.yandex.ru'},window,AbortSignal,
      setTimeout(wake,delay){
        if(delay!==250)return;
        if(!api){
          api=window.nextmusicApi={
            getQueueSnapshot:()=>ready?{queue:[]}:null,
            getCurrentTrack:()=>playing?{id:'42'}:null,
            getState:()=>({status:playing?'playing':'paused'}),
            async playTrackById(id){calls.push(id);playing=true;return true;}
          };
        }else ready=true;
        queueMicrotask(wake);
      },
      async fetch(url,request){
        if(url.endsWith('/next')){
          polls++;
          if(!ready)reject(Error('claimed work before queue initialized'));
          return {status:200,json:async()=>({requestId,trackId:'42'})};
        }
        clearTimeout(timer);
        resolve(JSON.parse(request.body));
        return {status:204};
      }
    });
  });
  assert.equal(polls,1);
  assert.deepEqual(calls,['42']);
  assert.deepEqual(result,{requestId,outcome:'playing'});
});

test('a lost confirmation retries only the receipt, never playback', async()=>{
  const results=[];
  let plays=0,now=0;
  const requestId='2'.repeat(32);
  const api={
    getQueueSnapshot:()=>null,
    getCurrentTrack:()=>plays?{realId:'77'}:null,
    getState:()=>({status:plays?'playing':'paused'}),
    playTrackById(){plays++;return true;}
  };
  await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>reject(Error('missing receipt retry')),1000);
    runInNewContext(addon,{
      location:{origin:'https://music.yandex.ru'},window:{nextmusicApi:api},AbortSignal,
      Date:{now:()=>now},
      setTimeout(wake,delay){if(delay===250){now+=delay;queueMicrotask(wake);}},
      async fetch(url,request){
        if(url.endsWith('/next'))return {status:200,json:async()=>({requestId,trackId:'77'})};
        results.push(JSON.parse(request.body));
        if(results.length===1)throw Error('dropped response');
        clearTimeout(timer);resolve();
        return {status:404};
      }
    });
  });
  assert.equal(plays,1);
  assert.deepEqual(results,[{requestId,outcome:'playing'},{requestId,outcome:'playing'}]);
});

test('a stalled player request does not block the next command after API reload',async()=>{
  let id=0;
  const outcomes=[];
  const api={
    getCurrentTrack:()=>({id:'2'}),getState:()=>({status:'playing'}),
    playTrackById:()=>new Promise(()=>{})
  };
  const window={nextmusicApi:api};
  await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>reject(Error('stalled add-on')),1000);
    runInNewContext(addon,{
      location:{origin:'https://music.yandex.ru'},window,AbortSignal,
      setTimeout(wake,delay){
        if(delay===250)window.nextmusicApi=api;
        if(outcomes.length<2)queueMicrotask(wake);
      },
      async fetch(url,request){
        if(url.endsWith('/next')){
          if(!window.nextmusicApi)reject(Error('claimed work before API was available'));
          id++;
          return {status:200,json:async()=>({requestId:String(id).repeat(32),trackId:String(id)})};
        }
        outcomes.push(JSON.parse(request.body).outcome);
        if(outcomes.length===1)window.nextmusicApi=undefined;
        else {clearTimeout(timer);resolve();}
        return {status:204};
      }
    });
  });
  assert.deepEqual(outcomes,['not-confirmed','playing']);
});

test('Next Music reports independent playback once per track and retries lost metadata without playing',async()=>{
  let polls=0;
  const reports=[];
  const api={
    getCurrentTrack:()=>({id:'local',realId:polls<5?'55':'66',title:'Трек',artists:['Один',{name:'Два'}]}),
    getState:()=>({status:polls<2?'paused':'playing'}),
    playTrackById(){assert.fail('observing music must not cause playback');}
  };
  await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>reject(Error('missing metadata report')),1000);
    runInNewContext(addon,{
      location:{origin:'https://music.yandex.ru'},window:{nextmusicApi:api},AbortSignal,
      setTimeout(wake){if(polls<6)queueMicrotask(wake);else{clearTimeout(timer);resolve();}},
      async fetch(url,request){
        if(url.endsWith('/next')){polls++;return {status:204};}
        if(!url.endsWith('/playing')||polls<2)reject(Error('unexpected metadata'));
        reports.push(JSON.parse(request.body));
        if(reports.length===1)throw Error('dropped metadata');
        return {status:204};
      }
    });
  });
  assert.deepEqual(reports.map(item=>item.trackId),['55','55','66']);
  assert.deepEqual(reports[0],{trackId:'55',title:'Трек',artist:'Один, Два'});
});

test('a late native player is not mistaken for an empty queue just because its JS API exists',async()=>{
  let ticks=0,plays=0;
  const api={
    getQueueSnapshot:()=>ticks<28?null:{queue:[]},
    getCurrentTrack:()=>plays?{id:'92'}:null,
    getState:()=>ticks<28?null:{status:plays?'playing':'paused'},
    playTrackById(){plays++;return true;}
  };
  await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>reject(Error('missing cold-start playback')),1000);
    runInNewContext(addon,{
      location:{origin:'https://music.yandex.ru'},window:{nextmusicApi:api},AbortSignal,
      setTimeout(wake,delay){if(delay===250){ticks++;queueMicrotask(wake);}},
      async fetch(url,request){
        if(ticks<28)reject(Error('claimed work before the main player existed'));
        if(url.endsWith('/next'))return {status:200,json:async()=>({requestId:'a'.repeat(32),trackId:'92'})};
        clearTimeout(timer);
        if(JSON.parse(request.body).outcome!=='playing')reject(Error('missing confirmation'));
        resolve();return {status:204};
      }
    });
  });
  assert.equal(plays,1);
});

test('on-demand Next Music samples report a paused track in seconds without starting it',async()=>{
  const api={
    getQueueSnapshot:()=>({queue:[]}),
    getCurrentTrack:()=>({id:'73',title:'Пауза',durationMs:147000}),
    getState:()=>({status:'paused',progress:{position:45.25}}),
    playTrackById(){assert.fail('read only');}
  };
  const sample=await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>reject(Error('missing timeline')),1000);
    runInNewContext(addon,{
      location:{origin:'https://music.yandex.ru'},window:{nextmusicApi:api},AbortSignal,setTimeout(){},
      async fetch(url,request){
        if(url.endsWith('/next'))return {status:200,json:async()=>({observe:true})};
        if(!url.endsWith('/playing'))reject(Error('bad endpoint'));
        clearTimeout(timer);
        resolve(JSON.parse(request.body));
        return {status:204};
      }
    });
  });
  assert.deepEqual(sample,{trackId:'73',title:'Пауза',artist:'',playing:false,stopped:false,position:45.25,duration:147,rate:1});
});

test('fast channel sleeps on the host, checks the queue once and retries only receipts',async()=>{
  const calls=[], receipts=[], commands=['pause','play','next','previous','unknown'];
  let snapshots=0,index=0;
  const api={
    getQueueSnapshot(){snapshots++;return {};},
    getCurrentTrack:()=>null,getState:()=>({status:'paused'}),
    playTrackById(){calls.push('unexpected');}
  };
  for(const name of ['pause','resume','next','prev']) api[name]=()=>calls.push(name);
  await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>reject(Error('missing control receipt')),1000);
    runInNewContext(addon,{
      location:{origin:'https://music.yandex.ru'},window:{nextmusicApi:api},AbortSignal,
      setTimeout(wake,ms){if(ms===250)queueMicrotask(wake);},
      async fetch(url,request){
        if(url.endsWith('/next')){
          assert.equal(request.headers.Accept,'application/vnd.sidewidget.next-v2+json');
          if(index===commands.length){clearTimeout(timer);resolve();return new Promise(()=>{});}
          const command=commands[index++];
          return {status:200,json:async()=>({fast:true,requestId:String(index).repeat(32),command})};
        }
        receipts.push(JSON.parse(request.body).outcome);
        if(receipts.length===3)throw Error('lost next receipt');
        return {status:204};
      }
    });
  });
  assert.equal(snapshots,1);
  assert.deepEqual(calls,['pause','resume','next','prev']);
  assert.deepEqual(receipts,[...Array(5).fill('accepted'),'not-confirmed']);
});

test('when localhost is blocked, Windows controls accept only signed messages for this player', async()=>{
  const {webcrypto}=await import('node:crypto');
  const {createHmac}=await import('node:crypto');
  let violation,field,pauses=0;
  const api={getState:()=>({status:'playing'}),getCurrentTrack:()=>({id:'42',title:'Music'}),
    playTrackById(){throw Error('unexpected track');},pause(){pauses++;}};
  const document={body:{append(e){field=e;}},createElement(){return {style:{},setAttribute(){}};},
    addEventListener(name,fn){if(name==='securitypolicyviolation')violation=fn;}};
  const window={nextmusicApi:api};
  runInNewContext(addon,{location:{origin:'https://music.yandex.ru'},window,document,crypto:webcrypto,
    TextEncoder,atob,btoa,AbortSignal,setInterval(){},setTimeout(fn,ms){if(ms===500)queueMicrotask(fn);},
    fetch:async url=>{violation({blockedURI:url,disposition:'enforce',effectiveDirective:'connect-src'});throw Error('blocked');}});
  for(let i=0;i<100 && !field?.value;i++)await new Promise(r=>setTimeout(r,10));
  const sign=body=>createHmac('sha256','__SIDEWIDGET_KEY__').update(body).digest('base64');
  assert.equal(field.value.slice(0,44),sign(field.value.slice(44)));
  const {nonce}=JSON.parse(field.value.slice(44));
  document.title='Player';
  const body=JSON.stringify({requestId:'a'.repeat(32),command:'pause',target:nonce,time:Date.now(),minimized:true});
  field.value=sign('bad')+body;
  await field.oninput({isTrusted:true});
  assert.equal(pauses,0);
  field.value=sign(body)+body;
  await field.oninput({isTrusted:true});
  assert.equal(JSON.parse(field.value.slice(44)).outcome,'accepted');
  assert.equal(document.title,'Next Music · '+sign('receipt:'+nonce+':'+'a'.repeat(32)+':accepted').slice(0,16));
  field.value=sign(body)+body;
  await field.oninput({isTrusted:true});
  assert.equal(pauses,1);
  const read=JSON.stringify({requestId:'b'.repeat(32),command:'read',target:nonce,time:Date.now()});
  field.value=sign(read)+read;
  await field.oninput({isTrusted:true});
  assert.equal(document.title,'Player');
  assert.equal(pauses,1);
});
