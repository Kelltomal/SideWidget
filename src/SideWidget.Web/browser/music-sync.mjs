// Run after building the web app, the Debug fixture and the extension ZIP.
import {chromium} from 'playwright';
import {spawn,execFileSync} from 'node:child_process';
import {readFile,writeFile,mkdtemp,rm,mkdir} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join,resolve} from 'node:path';
import {fileURLToPath} from 'node:url';
import {createInterface} from 'node:readline';
import {once} from 'node:events';
import assert from 'node:assert/strict';

const root=fileURLToPath(new URL('../../../',import.meta.url));
const dir=await mkdtemp(join(tmpdir(),'sidewidget-music-'));
const fixture=join(root,'tests/SideWidget.Remote.Tests/bin/Debug/net10.0-windows/SideWidget.Remote.Tests.dll');
const output=join(root,'output');
const address=async()=>JSON.parse(await readFile(join(output,'phone-remote-browser.json'),'utf8')).url;
let host,desktop,phone;
const actions=[];
function watchResponses(context){
  context.on('response',response=>{
    const path=new URL(response.url()).pathname;
    if(path==='/api/command')actions.push([response.request().postDataJSON().command,response.status()]);
    if(response.status()>=400&&response.status()!==401)console.log(path,response.status());
  });
}

try {
  await mkdir(output,{recursive:true});
  const archive=resolve(process.argv[2]);
  execFileSync('pwsh',['-NoProfile','-Command','Expand-Archive -LiteralPath $env:MUSIC_ZIP -DestinationPath $env:MUSIC_DIR'],
    {env:{...process.env,MUSIC_ZIP:archive,MUSIC_DIR:dir}});
  const path=join(dir,'manifest.json');
  const manifest=JSON.parse(await readFile(path,'utf8'));
  // Pre-grant only the fixture host in this disposable copy. Headless Chromium cannot click the permission prompt.
  manifest.host_permissions.push('http://127.0.0.1/*');
  // LAN playback here must never connect to the host machine's installed native bridge.
  manifest.permissions=manifest.permissions.filter(permission=>permission!=='nativeMessaging');
  await writeFile(path,JSON.stringify(manifest));

  host=spawn('dotnet',[fixture,'--browser-fixture',root],{stdio:['pipe','pipe','inherit']});
  const lines=createInterface({input:host.stdout});
  const next=async()=> (await once(lines,'line',{signal:AbortSignal.timeout(10000)}))[0];
  const command=async action=>{
    const response=next();
    host.stdin.write(action+'\n');
    assert.equal(await response,'Fixture action: '+action);
  };
  assert.match(await next(),/fixture ready/);
  desktop=await chromium.launchPersistentContext('',{channel:'chromium',headless:true,locale:'ru-RU',
    args:['--disable-extensions-except='+dir,'--load-extension='+dir,'--mute-audio']});
  desktop.setDefaultTimeout(10000);
  watchResponses(desktop);
  const worker=desktop.serviceWorkers()[0]||await desktop.waitForEvent('serviceworker');
  const popup=await desktop.newPage();
  await popup.setViewportSize({width:350,height:580});
  await popup.goto(new URL('popup.html',worker.url()).href);
  await popup.locator('#lan-panel summary').click();
  await popup.fill('#remote-url',await address());
  const tab=desktop.waitForEvent('page');
  await popup.locator('#remote-form button').click();
  const remote=await tab;
  async function pair(page){
    const connect=page.locator('.remote-pair button.remote-button');
    await connect.waitFor();
    await page.waitForFunction(()=>location.hash==='');
    await page.reload();
    // Drop the reply after the host consumes the invitation. Reload during the retry delay.
    let firstCode;
    await page.route('**/api/pair/start',async route=>{
      const response=await route.fetch();
      assert.equal(response.status(),200);
      firstCode=(await response.json()).code;
      await route.abort('failed');
    },{times:1});
    await connect.click();
    await page.locator('.remote-error').waitFor();
    await page.reload();
    const code=await page.locator('.pair-code').innerText();
    assert.equal(code,firstCode);
    await page.reload();
    assert.equal(await page.locator('.pair-code').innerText(),code);
    await command('allow-tracks');
    await page.locator('.remote-play:enabled').waitFor();
    await page.waitForFunction(()=>!sessionStorage.getItem('sidewidget.remote.pairing'));
  }
  await pair(remote);
  // A registered web remote can be adopted in one click. Simulate opening the
  // popup over that active tab with a clean extension preference store.
  await popup.evaluate(()=>chrome.storage.local.remove(['lanMode','lanOrigin']));
  await remote.bringToFront();
  await popup.reload();
  await popup.locator('#use-remote').waitFor();
  await popup.click('#use-remote');
  await popup.locator('#show-queue').waitFor();
  const preferences=await popup.evaluate(()=>chrome.storage.local.get(null));
  assert.deepEqual(preferences,{lanMode:true,lanOrigin:new URL(remote.url()).origin});
  assert.equal(desktop.pages().filter(p=>p.url().startsWith('http://127.0.0.1:')).length,1);
  const music=await desktop.newPage();
  await music.route('https://music.yandex.ru/**',route=>route.fulfill({contentType:'text/html',body:'<title>Test track</title>'}));
  await music.goto('https://music.yandex.ru/album/1/track/712?from=chat');
  await music.bringToFront();
  await popup.reload();
  await popup.click('#current-track');
  assert.equal(await popup.inputValue('#track-url'),'https://music.yandex.ru/album/1/track/712');
  assert.equal(actions.length,0);
  await music.close();
  await popup.reload();
  await popup.getByText('Тестовая композиция',{exact:true}).waitFor();
  await command('invite');
  phone=await desktop.browser().newContext({locale:'ru-RU',viewport:{width:390,height:844}});
  phone.setDefaultTimeout(10000);
  watchResponses(phone);
  const page=await phone.newPage();
  await page.goto(await address());
  await pair(page);
  await command('multiple');
  await page.getByRole('heading',{name:'Выберите проигрыватель'}).waitFor();
  await popup.locator('#source').selectOption('fixture-other');
  await page.getByRole('heading',{name:'Второй проигрыватель'}).waitFor();
  await page.getByRole('combobox',{name:'Проигрыватель'}).selectOption('fixture-session');
  await popup.locator('#title').filter({hasText:'Тестовая композиция'}).waitFor();
  await command('solo');
  await popup.locator('#source').waitFor({state:'hidden'});
  await popup.click('#play-button');
  await page.getByRole('button',{name:'Воспроизвести',exact:true}).waitFor();
  await page.getByRole('button',{name:'Следующая композиция'}).click();
  const title='Следующая тестовая композиция';
  await popup.getByText(title,{exact:true}).waitFor();
  await popup.locator('#volume').press('End');
  await page.getByText('100%').waitFor();
  await popup.locator('#show-queue').waitFor();
  assert.equal(await popup.locator('#queue-count').innerText(),'0');
  await popup.fill('#track-url','https://music.yandex.ru/track/777');
  await popup.click('#queue-on-pc');
  await page.getByText('Трек 777',{exact:true}).waitFor();
  await command('disconnect');
  await page.locator('.remote-connection').filter({hasText:'Нет связи с ПК'}).waitFor();
  await popup.locator('#connection-text').filter({hasText:'Нет связи с ПК'}).waitFor();
  await command('reconnect');
  await page.locator('.remote-connection').filter({hasText:'Связь с ПК'}).waitFor();
  await page.getByText('Трек 777',{exact:true}).waitFor();
  await popup.locator('#show-queue').waitFor();
  await command('add-local');
  await page.getByText('Трек 888',{exact:true}).waitFor();
  await popup.locator('#tracks strong').filter({hasText:'888'}).waitFor();
  assert.equal(await page.locator('.remote-queue-list li strong').first().innerText(),'Трек 777');
  await command('move-local');
  await page.locator('.remote-queue-list li strong').first().filter({hasText:'888'}).waitFor();
  await popup.locator('#tracks strong').first().filter({hasText:'888'}).waitFor();
  const snapshot=await page.evaluate(async()=>await (await fetch('/api/state',{headers:{'X-SideWidget-Key':localStorage.getItem('sidewidget.remote.key')}})).json());
  assert.equal('history' in snapshot || 'history' in snapshot.queue,false);
  await command('play-local');
  await page.getByText('Трек 888',{exact:true}).waitFor({state:'hidden'});
  await popup.locator('#tracks strong').filter({hasText:'888'}).waitFor({state:'hidden'});
  await popup.getByRole('button',{name:'Включить сейчас: Трек 777'}).click();
  await page.getByText('Очередь пуста').waitFor();

  const shot=async(name,view)=>{if(process.env.SIDEWIDGET_BROWSER_SCREENSHOTS)
    await view.screenshot({path:join(output,'clients-'+name+'.png'),animations:'disabled'});};
  const openHistory=async()=>{
    await page.getByRole('button',{name:'История',exact:true}).click();
    await popup.click('#show-history');
  };
  const openQueue=async()=>{
    await page.locator('.remote-library-tabs button').first().click();
    await popup.click('#show-queue');
  };
  const both=async name=>{
    await popup.getByText(name,{exact:true}).waitFor();
    await page.getByText(name,{exact:true}).waitFor();
  };
  const confirmOrder=async items=>{
    for(const [client,selector] of [[popup,'#tracks strong'],[page,'.remote-queue-list strong']]){
      await client.waitForFunction(([selector,items])=>JSON.stringify([...document.querySelectorAll(selector)].map(e=>e.textContent))===JSON.stringify(items),[selector,items]);
    }
    assert.equal(await popup.locator('#queue-count').innerText(),String(items.length));
  };
  await openHistory();
  await both('Трек 777');
  await both('Трек 888');
  // Newly observed music must arrive without closing either view.
  await command('observe');
  await both('Ночное шоссе');
  await both('Северный ветер');
  for(const client of [popup,page]){
    const link=client.getByRole('link',{name:/Найти в Яндекс Музыке/});
    const search=new URL(await link.getAttribute('href'));
    assert.equal(search.origin,'https://music.yandex.ru');
    assert.equal(search.searchParams.get('text'),'Маяк Северный ветер');
    await client.getByLabel('Показать треки').selectOption('sent');
    await client.getByText('Трек 777',{exact:true}).waitFor();
    assert.equal(await client.getByText('Трек 888',{exact:true}).count(),0);
    await client.getByLabel('Показать треки').selectOption('played');
    await client.getByLabel('Поиск по истории').fill('тихий');
    assert.equal(await client.getByText('Трек 777',{exact:true}).count(),0);
    await client.getByText('Ночное шоссе',{exact:true}).waitFor();
    await client.getByLabel('Поиск по истории').fill('');
    await client.getByLabel('Показать треки').selectOption('all');
  }
  await popup.getByLabel('Поиск по истории').fill('тихий');
  await page.getByLabel('Поиск по истории').fill('тихий');
  await command('disconnect');
  await popup.locator('#connection-text').filter({hasText:'Нет связи с ПК'}).waitFor();
  await page.locator('.remote-connection').filter({hasText:'Нет связи с ПК'}).waitFor();
  assert.equal(await popup.locator('#tracks li').count(),0);
  assert.ok(await page.getByRole('button',{name:'Добавить в очередь — Ночное шоссе'}).isDisabled());
  await command('reconnect');
  await page.locator('.remote-connection').filter({hasText:'Связь с ПК'}).waitFor();
  await both('Ночное шоссе');
  for(const view of [popup,page]){
    assert.equal(await view.getByLabel('Поиск по истории').inputValue(),'тихий');
    assert.equal(await view.getByText('Трек 888',{exact:true}).count(),0);
    await view.getByLabel('Поиск по истории').fill('');
  }
  await shot('popup-history',popup);
  await shot('phone-history',page.locator('#remote-library'));
  await page.getByRole('button',{name:'Добавить в очередь — Ночное шоссе'}).click();
  await popup.locator('#queue-count').filter({hasText:'1'}).waitFor();
  await popup.getByRole('button',{name:'Добавить в очередь — Трек 888'}).click();
  await page.getByRole('button',{name:'Очередь воспроизведения (2)'}).waitFor();
  await openQueue();
  await confirmOrder(['Ночное шоссе','Трек 888']);
  await shot('popup-queue',popup);
  await shot('phone-queue',page.locator('#remote-library'));
  await popup.getByRole('button',{name:'Выше: Трек 888'}).click();
  await confirmOrder(['Трек 888','Ночное шоссе']);
  await page.getByRole('button',{name:'Ниже: Трек 888'}).click();
  await confirmOrder(['Ночное шоссе','Трек 888']);
  await popup.getByRole('button',{name:'Убрать из очереди — Ночное шоссе'}).click();
  await confirmOrder(['Трек 888']);
  await page.getByRole('button',{name:'Убрать из очереди — Трек 888'}).click();
  await confirmOrder([]);
  await openHistory();
  await both('Ночное шоссе');
  await popup.getByRole('button',{name:'Включить сейчас: Ночное шоссе'}).click();
  await page.locator('.remote-history-list strong').first().filter({hasText:'Ночное шоссе'}).waitFor();
  await command('lock-library');
  await popup.locator('#show-history').waitFor({state:'hidden'});
  await page.getByRole('button',{name:'История',exact:true}).waitFor({state:'hidden'});
  for(const view of [popup,page])assert.equal(await view.getByText('Северный ветер',{exact:true}).count(),0);
  await both('Для изменения порядка и просмотра истории нужно разрешение владельца ПК.');
  await command('unlock-library');
  await openHistory();
  await both('Северный ветер');
  await command('clear');
  await both('История пока пуста');
  await openQueue();
  // Exercise the real Next Music loopback protocol from both queue buttons.
  // Only the player is synthetic. No real account, audio or installed add-on.
  const ready=next();
  host.stdin.write('next-music\n');
  const {addonPort,addonKey}=JSON.parse(await ready);
  const player=await desktop.browser().newContext();
  await player.grantPermissions(['local-network-access'],{origin:'https://music.yandex.ru'});
  const view=await player.newPage();
  await view.route('https://music.yandex.ru/**',route=>route.fulfill({contentType:'text/html',body:'<title>Next Music fixture</title>'}));
  await view.goto('https://music.yandex.ru/');
  await view.evaluate(()=>{
    window.starts=[];
    window.nextmusicApi={
      getCurrentTrack:()=>({id:window.starts.at(-1)??'123'}),
      getQueueSnapshot:()=>({queue:[]}),getState:()=>({status:'playing'}),
      playTrackById(id){window.starts.push(id);return true;}
    };
  });
  const script=await readFile(join(root,'src/SideWidget.App/Assets/NextMusic/sidewidget.js'),'utf8');
  await view.addScriptTag({content:script.replace('127.0.0.1:47832','127.0.0.1:'+addonPort).replace('__SIDEWIDGET_KEY__',addonKey)});
  await view.waitForFunction(()=>window[Symbol.for('sidewidget.nextmusic.v1')]?.state==='connected',null,{timeout:8000});
  for(const [client,id] of [[popup,'761'],[page,'762']]){
    await popup.fill('#track-url','https://music.yandex.ru/track/'+id);
    await popup.click('#queue-on-pc');
    await confirmOrder(['Трек '+id]);
    await client.getByRole('button',{name:'Включить сейчас: Трек '+id}).click();
    await confirmOrder([]);
  }
  assert.deepEqual(await view.evaluate(()=>window.starts),['761','762']);
  await command('standard-player');
  await player.close();
  console.log('PASS Next Music: extension and web queue requested and confirmed both tracks exactly once');
  await command('idle');
  await page.getByText('Сейчас ничего не играет').waitFor();
  await popup.getByText('Трек не выбран').waitFor();
  await popup.fill('#track-url','https://music.yandex.ru/track/789');
  await popup.click('#send-track');
  await page.getByText(title,{exact:true}).waitFor();
  let activeTab=remote;
  for(let i=0;i<2;i++){
    const restored=desktop.waitForEvent('page');
    await activeTab.close();
    activeTab=await restored;
    await activeTab.getByText(title,{exact:true}).waitFor();
    await popup.getByText(title,{exact:true}).waitFor();
    assert.equal(desktop.pages().filter(p=>p.url().startsWith('http://127.0.0.1:')).length,1);
  }
  await popup.selectOption('#destination','local');
  await activeTab.close();
  await command('idle');
  await page.getByText('Сейчас ничего не играет').waitFor();
  const menuOpen=desktop.waitForEvent('page');
  const direct=await popup.evaluate(async()=>{
    const {playOnComputer}=await import('./lan-player.mjs');
    return await playOnComputer(chrome,'https://music.yandex.ru/track/712');
  });
  activeTab=await menuOpen;
  assert.equal(direct,true,'one explicit menu action plays on a paired PC with its tab closed');
  await page.getByText(title,{exact:true}).waitFor();
  assert.equal(await popup.evaluate(async()=>{
    const {playOnComputer}=await import('./lan-player.mjs');
    return await playOnComputer(chrome,'https://music.yandex.ru/track/741?from=test','queue.add');
  }),true);
  await page.getByText('Трек 741',{exact:true}).waitFor();
  await popup.selectOption('#destination','remote');
  await popup.getByText('Трек 741',{exact:true}).waitFor();
  // Closing a real Chrome action popup immediately after a click must not interrupt delivery.
  const shortPopup=await desktop.newPage();
  await shortPopup.goto(new URL('popup.html',worker.url()).href);
  await shortPopup.getByText('Трек 741',{exact:true}).waitFor();
  await shortPopup.fill('#track-url','https://music.yandex.ru/track/915');
  await shortPopup.evaluate(()=>{ document.getElementById('queue-on-pc').click(); window.close(); });
  await page.getByText('Трек 915',{exact:true}).waitFor();
  await popup.getByText('Трек 915',{exact:true}).waitFor();
  assert.equal(await page.getByText('Трек 915',{exact:true}).count(),1);
  if (!shortPopup.isClosed()) await shortPopup.close();
  await popup.selectOption('#destination','local');
  await command('disconnect');
  await activeTab.close();
  const tabCount=desktop.pages().length;
  await popup.selectOption('#destination','remote');
  await popup.locator('#feedback').filter({hasText:'Нет связи с ПК'}).waitFor();
  assert.equal(desktop.pages().length,tabCount,'offline recovery should not open a Chrome error page');
  await command('reconnect');
  await popup.getByText(title,{exact:true}).waitFor();
  assert.equal(desktop.pages().filter(p=>p.url().startsWith('http://127.0.0.1:')).length,1);
  await openHistory();
  await both('Трек 741');
  await command('revoke');
  await popup.getByText(/Доступ отозван/).waitFor();
  await page.locator('.remote-pair').waitFor();
  for(const view of [popup,page])assert.equal(await view.getByText('Трек 741',{exact:true}).count(),0);
  assert.deepEqual(actions,['select','select','pause','next','volume','queue.add','queue.play',
    'queue.add','queue.add','queue.move','queue.move','queue.remove','queue.remove','track',
    'queue.add','queue.play','queue.add','queue.play','track','track','queue.add','queue.add'].map(action=>[action,200]));
  console.log('PASS open tab adoption, current link, popup closure, search through outage, paired phone and packaged extension, bidirectional edits, sent and played history, live updates, search and replay, clear, permission changes, reconnect, idle launch, menu and revocation;', actions.length, 'commands');
} finally {
  host?.stdin.end('stop\n');
  await phone?.close();
  await desktop?.close();
  await rm(dir,{recursive:true,force:true});
}
