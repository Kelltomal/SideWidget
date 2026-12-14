import {test} from 'node:test';
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {mkdtemp, mkdir, readFile, readdir, rm, writeFile} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';
import {setTimeout as delay} from 'node:timers/promises';
import {runInNewContext} from 'node:vm';

const assets=fileURLToPath(new URL('../../src/SideWidget.App/Assets/NextMusic/',import.meta.url));
const windows={skip:process.platform!=='win32',timeout:20000};

async function profile(t) {
  const dir=await mkdtemp(join(tmpdir(),'sidewidget-music-install-'));
  t.after(()=>rm(dir,{recursive:true,force:true}));
  const addons=join(dir,'next-music','Addons');
  await mkdir(addons,{recursive:true});
  const script=(name,...args)=>{
    const child=spawn('powershell.exe',['-NoProfile','-NonInteractive','-File',join(assets,name+'-NextMusic.ps1'),...args],
      {windowsHide:true,env:{...process.env,LOCALAPPDATA:dir,APPDATA:dir}});
    let output='';
    child.stdout.on('data',data=>output+=data);
    child.stderr.on('data',data=>output+=data);
    return once(child,'close').then(([code])=>({code,output}));
  };
  const installed=await script('Connect');
  assert.equal(installed.code,0,installed.output);
  return {dir,addon:join(addons,'SideWidget'),script};
}

for(const status of [204,403])test('one-time check reports HTTP '+status+' without leaking the key and removes its helper',windows,async t=>{
  const {dir,addon,script}=await profile(t);
  const key=await readFile(join(dir,'SideWidget','NextMusic','bridge.key'),'utf8');
  const before=await readFile(join(addon,'sidewidget.js'),'utf8');
  assert.ok(before.includes(key));
  const check=script('Connect','-Verify','-TimeoutSeconds','8');
  let probe;
  for(let i=0;i<60&&!probe;i++){
    probe=(await readdir(addon)).find(name=>name.startsWith('check-'));
    if(!probe)await delay(60);
  }
  if(!probe)assert.fail('No verification script. '+(await check).output);
  const helper=await readFile(join(addon,probe),'utf8');
  assert.ok(!helper.includes(key));
  const window={nextmusicApi:{getQueueSnapshot:()=>({queue:[]}),getCurrentTrack:()=>null,
    getState:()=>({status:'paused'}),playTrackById(){assert.fail('verification cannot play a track');}}};
  const location={origin:'https://music.yandex.ru'};
  const requests=[];
  runInNewContext(before,{window,location,AbortSignal,setTimeout(){},async fetch(url,options){
    requests.push(url);
    assert.equal(options.headers['X-SideWidget-Next-Music'],key);
    return {status};
  }});
  await delay(1);
  runInNewContext(helper,{window,location,AbortSignal,setTimeout,fetch(url,options){
    assert.ok(url.startsWith('http://127.0.0.1:')&&!url.includes(key));
    assert.ok(!JSON.stringify(options).includes(key));
    return fetch(url,options);
  }});
  const result=await check;
  assert.equal(result.code,status===204?0:1,result.output);
  assert.match(result.output,status===204?/POLL_OK/:/KEY_REJECTED/);
  assert.ok(!result.output.includes(key));
  assert.deepEqual(requests,['http://127.0.0.1:47832/next']);
  assert.deepEqual(await readdir(addon),['sidewidget.js']);
  assert.equal(await readFile(join(addon,'sidewidget.js'),'utf8'),before);
});

test('repair preserves the pairing key and saves the previous script outside the active add-ons',windows,async t=>{
  const {dir,addon,script}=await profile(t);
  const store=join(dir,'SideWidget','NextMusic');
  const key=await readFile(join(store,'bridge.key'),'utf8');
  const current=await readFile(join(addon,'sidewidget.js'),'utf8');
  await writeFile(join(addon,'sidewidget.js'),'previous script');
  const result=await script('Connect');
  assert.equal(result.code,0,result.output);
  assert.equal(await readFile(join(store,'bridge.key'),'utf8'),key);
  assert.equal(await readFile(join(store,'sidewidget.js.bak'),'utf8'),'previous script');
  assert.equal(await readFile(join(addon,'sidewidget.js'),'utf8'),current);
  assert.deepEqual(await readdir(addon),['sidewidget.js']);
});

test('a file on disk without a response cannot pass the live check',windows,async t=>{
  const {addon,script}=await profile(t);
  const result=await script('Check','-Verify','-TimeoutSeconds','2');
  assert.notEqual(result.code,0);
  assert.match(result.output,/NO_ADDON/);
  assert.deepEqual(await readdir(addon),['sidewidget.js']);
});

test('disabled add-ons are detected without changing Next Music settings',windows,async t=>{
  const {dir,script}=await profile(t);
  const file=join(dir,'next-music','Config.lua');
  const config='programSettings = { addons = { enable = false, onlineScripts = {} } }';
  await writeFile(file,config);
  const result=await script('Check','-Verify','-TimeoutSeconds','2');
  assert.notEqual(result.code,0);
  assert.match(result.output,/ADDONS_DISABLED/);
  assert.equal(await readFile(file,'utf8'),config);
});
