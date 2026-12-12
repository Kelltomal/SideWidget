import assert from 'node:assert/strict';
import {mkdir} from 'node:fs/promises';
import {resolve} from 'node:path';
import {fileURLToPath} from 'node:url';
import {chromium} from 'playwright';
import {createServer, preview} from 'vite';
import sharp from 'sharp';
import jsQR from 'jsqr';

const server = process.env.SIDEWIDGET_BROWSER_BUILD
  ? await preview({preview: {host: '127.0.0.1', port: 0}})
  : await createServer({server: {host: '127.0.0.1', port: 0}});
if ('listen' in server) await server.listen();
const origin = `http://127.0.0.1:${server.httpServer.address().port}`;
const loss = 1 - Math.PI / 4;
const roundEdge = (padding, radius, height) => padding + loss * 2 * radius ** 2 / height;

async function closeTo(locator, property, expected) {
  const actual = await locator.evaluate((element, css) => parseFloat(getComputedStyle(element)[css]), property);
  assert.ok(Math.abs(actual - expected) < 0.06, `${locator} ${property}: expected ${expected}, got ${actual}`);
}

async function settled(page) {
  await page.evaluate(async () => {
    await document.fonts.ready;
    for (let i = 0; i < 4; i++) await new Promise(requestAnimationFrame);
  });
}

async function capture(page, name) {
  if (!process.env.SIDEWIDGET_BROWSER_SCREENSHOTS) return;
  await mkdir('output/playwright', {recursive: true});
  await page.screenshot({path: `output/playwright/optical-${name}.png`, animations: 'disabled'});
}

async function assertCentered(button, size) {
  const box = await button.boundingBox();
  const icon = await button.locator('svg').boundingBox();
  assert.ok(box.width >= size && box.height >= size, 'Icon button lost hit area');
  assert.ok(Math.abs((box.width - icon.width) / 2 - (icon.x - box.x)) < 0.6, 'Icon moved off center');
  assert.ok(Math.abs((box.height - icon.height) / 2 - (icon.y - box.y)) < 0.6, 'Icon moved off center');
}

let browser;
try {
  browser = await chromium.launch({args:['--mute-audio']});
  const page = await browser.newPage({locale: 'ru-RU', viewport: {width: 1440, height: 900}});
  await page.goto(origin);
  const pinned = page.locator('.pinned-tools button').first();
  await pinned.waitFor();
  await settled(page);
  await closeTo(pinned, 'paddingInlineStart', (42 - 21) / 2);
  await closeTo(pinned, 'borderTopLeftRadius', 10);
  await closeTo(pinned, 'paddingInlineEnd', roundEdge(8, 10, 42));
  const homeTiles = page.locator('.home-stack :is(.search-field, .panel, .day-glance, .tool-grid button)');
  assert.ok(await homeTiles.count() >= 15);
  for (const tile of await homeTiles.all()) {
    const radius = await tile.evaluate(el => {
      if (el.matches('.home-player')) return [15, 24];
      if (el.matches('.panel')) return [16, 16];
      if (el.matches('.search-field, .day-glance')) return [12, 12];
      return [10, 10];
    });
    for (const corner of ['TopLeft', 'TopRight', 'BottomRight', 'BottomLeft'])
      await closeTo(tile, `border${corner}Radius`, radius[corner.startsWith('Top') ? 0 : 1]);
  }
  await capture(page, 'home-1440-dark');

  await page.setViewportSize({width: 390, height: 844});
  await settled(page);
  await closeTo(pinned, 'borderTopRightRadius', 10);
  await closeTo(pinned, 'paddingInlineStart', roundEdge(5, 10, 50));
  await closeTo(pinned, 'paddingInlineEnd', roundEdge(5, 10, 50));
  await capture(page, 'home-390-dark');

  await page.getByRole('button', {name: 'Таймер', exact: true}).click();
  const mode = page.locator('.timer-modes button').first();
  await mode.waitFor();
  await settled(page);
  const innerHeight = await mode.evaluate(element => element.clientHeight);
  await closeTo(mode, 'paddingInlineStart', roundEdge(6, 10, innerHeight));
  await mode.hover();
  const hoverBackground = await mode.evaluate(element => getComputedStyle(element).backgroundColor);
  await page.mouse.move(0, 0);
  assert.notEqual(await mode.evaluate(element => getComputedStyle(element).backgroundColor), hoverBackground);
  await mode.focus();
  await page.keyboard.press('Tab');
  assert.equal(await page.locator('.timer-modes button').nth(1).evaluate(element =>
    element.matches(':focus-visible') && getComputedStyle(element).outlineWidth === '2px'), true);
  await page.keyboard.press('Enter');
  assert.equal(await page.locator('.timer-modes button').nth(1).getAttribute('aria-pressed'), 'true');
  await capture(page, 'timer-390-dark');

  await page.evaluate(() => {
    document.body.insertAdjacentHTML('beforeend', `
      <details id="optical-fixture"><summary>Fixture</summary>
       <button id="pill" dir="rtl" style="width: 180px; height: 40px; border: 0; padding: 0 16px;
          border-radius: 100px 0 0 50px / 50px 0 0 50px; gap: 2px; line-height: 20px">Label
          <svg width="20" height="20" aria-hidden="true"></svg></button>
       <button id="wrap" style="width: 145px; line-height: 20px; border: 0; padding: 0 16px; height: auto;
          border-radius: 18px">Длинная подпись для проверки переноса строки</button>
       <button id="round" style="height: 40px; border-radius: 999px; padding: 0 16px; border: 0">Rounded</button>
       <a id="button-link" class="remote-button" href="#" style="display:inline-flex;height:40px;padding:0 12px;border-radius:10px">Button link</a>
       <button id="wrapped-icon" style="height:40px;border:0;padding:0 12px;gap:2px"><span><svg width="20" height="20" aria-hidden="true"></svg></span>Label</button>
       <a id="plain-link" href="#" style="padding-inline: 8px; border-radius: 12px">Link</a>
      </details>`);
  });
  await page.locator('#optical-fixture summary').click();
  await settled(page);
  const pill = page.locator('#pill');
  // The left corners overlap by 60 px. The common CSS scale is 0.4.
  await closeTo(pill, 'paddingInlineStart', 16);
  await closeTo(pill, 'paddingInlineEnd', 10);
  const capHeight = await pill.evaluate(element => {
    const probe = element.appendChild(document.createElement('span'));
    probe.style.height = '1cap';
    const height = probe.getBoundingClientRect().height;
    probe.remove();
    return height;
  });
  await closeTo(pill, 'columnGap', Math.max(2, 16 - (20 - capHeight) / 2));
  await closeTo(page.locator('#plain-link'), 'paddingInlineStart', 8);
  await closeTo(page.locator('#button-link'), 'paddingInlineStart', roundEdge(12, 10, 40));
  await closeTo(page.locator('#wrapped-icon'), 'paddingInlineStart', 10);
  await closeTo(page.locator('#wrapped-icon'), 'paddingInlineEnd', roundEdge(12, 10, 40));
  const wrap = page.locator('#wrap');
  const wrappedHeight = await wrap.evaluate(element => element.clientHeight);
  assert.ok(wrappedHeight >= 60, 'Long label did not wrap');
  await closeTo(wrap, 'paddingInlineStart', roundEdge(16, 18, wrappedHeight));
  const round = page.locator('#round');
  await closeTo(round, 'paddingInlineStart', roundEdge(16, 20, 40));
  await closeTo(round, 'paddingInlineEnd', roundEdge(16, 20, 40));

  await pill.evaluate(element => element.querySelector('svg').remove());
  await settled(page);
  await closeTo(pill, 'paddingInlineEnd', 16 + loss * (40 * 20 + 20 * 20) / 40);
  await pill.evaluate(element => { element.style.paddingLeft = '19px'; });
  await settled(page);
  await closeTo(pill, 'paddingInlineEnd', 19 + loss * (40 * 20 + 20 * 20) / 40);
  await page.locator('#optical-fixture').evaluate(element => element.remove());

  await page.getByRole('button', {name: 'Настройки', exact: true}).click();
  await page.getByRole('button', {name: 'Светлая', exact: true}).click();
  await page.waitForFunction(() => document.documentElement.dataset.theme === 'light');
  await settled(page);
  await assertCentered(page.locator('.toolbar .icon-button').first(), 30);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await capture(page, 'settings-390-light');
  await page.getByRole('button', {name: 'Как в Windows', exact: true}).click();
  for (const [width, colorScheme] of [[1440, 'light'], [390, 'dark']]) {
    await page.setViewportSize({width, height: 900});
    await page.emulateMedia({colorScheme});
    await page.waitForFunction(theme => document.documentElement.dataset.theme === theme, colorScheme);
    await settled(page);
    await capture(page, `settings-${width}-system-${colorScheme}`);
  }
  for (const [label, palette] of [['Океан', 'ocean'], ['Сумерки', 'violet']]) {
    await page.getByRole('button', {name: label, exact: true}).click();
    await page.waitForFunction(value => document.documentElement.dataset.palette === value, palette);
    for (const width of [390, 1440]) {
      await page.setViewportSize({width, height: 900});
      await settled(page);
      assert.equal(await page.locator('main').evaluate(main => main.scrollWidth <= main.clientWidth), true);
      await closeTo(page.getByRole('button', {name: label, exact: true}), 'borderTopLeftRadius', 10);
      await capture(page, `settings-${width}-${palette}`);
    }
  }
  await page.setViewportSize({width: 390, height: 900});
  await page.getByRole('button', {name: 'Тёмная', exact: true}).click();
  await page.getByRole('button', {name: 'Вернуться на главную'}).click();
  const menuToggle = page.getByRole('button', {name: 'Подключения', exact: true});
  await menuToggle.press('ArrowDown');
  const menuItem = page.getByRole('menuitem').first();
  await menuItem.waitFor();
  await settled(page);
  const menuHeight = await menuItem.evaluate(element => element.clientHeight);
  await closeTo(menuItem, 'paddingInlineStart', (menuHeight - 20) / 2);
  await capture(page, 'menu-390-dark');
  await menuItem.press('Escape');
  assert.equal(await menuToggle.evaluate(element => element === document.activeElement), true);

  const embedded = await browser.newPage({locale: 'ru-RU', viewport: {width: 390, height: 844}});
  const coverPng = await sharp({create: {width: 350, height: 350, channels: 3, background: '#8b5575'}}).png().toBuffer();
  await embedded.addInitScript(artwork => {
    localStorage.setItem('sidewidget.weather.last', JSON.stringify({
      city: 'Москва', temperature: -2, fetchedAt: '2026-12-04T20:00:00Z', forecast: [],
    }));
    let receive;
    const url = 'http://192.168.1.10:47831/';
    const session = {id: 'player', title: 'The Bad Touch', artist: 'Bloodhound Gang', source: 'Yandex Music', appName: 'Яндекс Музыка', artwork,
      positionSeconds: 30, durationSeconds: 260, playing: true, canPause: true, canSeek: true};
    let enabled = false;
    let homeTracks = false;
    const levels = {player: .67, other: .2};
    const track = (id, title) => ({id, title, url: 'https://music.yandex.ru/track/' + id});
    const tracks = [track('1','Ночной поезд'), track('2','The Bad Touch — Bloodhound Gang'), track('3','Ветер с моря')];
    const recent = [
      {...track('3','Ветер с моря'),artist:'Станция',updated:'2026-12-04T20:01:00Z',sent:true,played:true},
      {...track('2','The Bad Touch'),artist:'Bloodhound Gang',updated:'2026-12-04T19:58:00Z',sent:true,played:false},
      {id:'4',title:'Закат',artist:'Горизонт',updated:'2026-12-04T19:55:00Z',sent:false,played:true},
    ];
    const queueState = ({history} = {}) => ({queue:{tracks:[...tracks]},history:history ? [...recent] : null});
    window.sourceVolumeWrites = [];
    window.mixerVolumeWrites = [];
    window.playerCommands = [];
    window.outputCommands = [];
    window.changeSourceVolume = volume => { levels.player = volume; };
    let outputId = 'speakers';
    const audio = () => ({available: true, volume: .91, muted: false, devices: [
      {id: 'speakers', name: 'Динамики', flow: 'output', default: outputId === 'speakers'},
      {id: 'headphones', name: 'Наушники', flow: 'output', default: outputId === 'headphones'},
      {id: 'mic', name: 'Микрофон', flow: 'input', default: true},
    ],
      sessions: [{id: 'yandex-session', name: 'Яндекс Музыка', volume: levels.player, muted: false}]});
    const responses = {
      'bridge.ready': () => ({systemLanguage: 'ru',settings:{theme:'system'}}),
      'media.select': ({id}) => { window.sharedPlayer = id; return responses['media.get'](); },
      'music.queue.get': queueState,
      'music.queue.add': ({trackUrl}) => { tracks.push(track(trackUrl.split('/').pop(),'Линия горизонта')); return queueState(); },
      'music.queue.move': ({id,beforeId}) => {
        const [item] = tracks.splice(tracks.findIndex(x=>x.id===id),1);
        tracks.splice(beforeId?tracks.findIndex(x=>x.id===beforeId):tracks.length,0,item);
        return queueState();
      },
      'music.queue.play': ({id}) => { window.forcePlayed = tracks.splice(tracks.findIndex(x=>x.id===id),1)[0].id;return queueState(); },
      'music.queue.remove': ({id}) => { tracks.splice(tracks.findIndex(x=>x.id===id),1);return queueState(); },
      'music.queue.now': ({trackUrl}) => { window.playedHistory = trackUrl; return queueState(); },
      'music.history.clear': () => {recent.length=0;return queueState({history:true});},
      'media.get': () => ({available: true, queueCount:tracks.length, queueError:window.queueError, selectedId: window.sharedPlayer, sessions: [session, {...session, id: 'other', title: 'Другой трек', source: 'VLC', appName: 'VLC'}]}),
      'media.command': params => { window.playerCommands.push(params); return responses['media.get'](); },
      'audio.get': audio,
      'audio.output.select': ({id}) => { window.outputCommands.push(id); outputId = id; return audio(); },
      'media.volume': ({id, volume}) => {
        if (volume !== undefined) {
          levels[id] = volume;
          window.sourceVolumeWrites.push({id, volume});
        }
        return {level: {volume: levels[id], muted: false}};
      },
      'audio.set': ({sessionId, volume}) => {
        window.mixerVolumeWrites.push({sessionId, volume});
        if (sessionId === 'yandex-session') levels.player = volume;
        return audio();
      },
      'remote.get': () => ({enabled, running: enabled, nextMusic:{available:true,installed:false}, port: 47831, url: enabled ? url : undefined,
        adapters: [{id: 'lan', name: 'Ethernet', address: '192.168.1.10'}], startup: {enabled: false},
        access: {devices: [{id: 'phone', name: 'Телефон', lastSeen: '2026-12-03', permissions: {playback: true, volume: true, tracks: homeTracks}}], pending: []}}),
      'remote.configure': () => { enabled = true; return responses['remote.get'](); },
      'remote.permissions': ({id, tracks}) => { if (id === 'phone') homeTracks = tracks; return responses['remote.get'](); },
      'remote.invite': () => ({url: url + '#invite=test', expires: new Date(Date.now() + 300000).toISOString()}),
      'clipboard.readText': () => ({text:'https://music.yandex.ru/track/9'}),
      'clipboard.text': ({text}) => { window.copiedInvite = text; return {}; },
    };
    window.chrome ??= {};
    window.chrome.webview = {
      addEventListener(_type, listener) { receive = listener; },
      postMessage({requestId, actionId, params}) {
        const respond = responses[actionId];
        const reply = () => receive({data: {requestId, protocolVersion: 1,
          ...(respond
            ? {status: 'result', data: respond(params)}
            : {status: 'error', error: {message: 'Fixture'}}),
        }});
        if (actionId === 'audio.set' || actionId === 'media.volume' && params?.volume !== undefined) setTimeout(reply, 40);
        else queueMicrotask(reply);
      },
    };
  }, 'data:image/png;base64,' + coverPng.toString('base64'));
  await embedded.emulateMedia({colorScheme:'dark'});
  await embedded.goto(origin+'?theme=system');
  const qrButton = embedded.getByRole('button', {name: 'Подключения по QR-коду'});
  const speaker = embedded.getByRole('button', {name: 'Выключить общий звук'});
  await qrButton.waitFor();
  await speaker.waitFor();
  const sourceSlider = embedded.getByRole('slider', {name: 'Громкость источника', exact: true});
  await embedded.waitForFunction(() => document.querySelector('.home-player-volume input')?.value === '0.67');
  const sliderBox = await sourceSlider.boundingBox();
  const sliderPoint = level => sliderBox.x + 7 + (sliderBox.width - 14) * level;
  await embedded.mouse.move(sliderPoint(.67), sliderBox.y + sliderBox.height / 2);
  await embedded.mouse.down();
  await embedded.mouse.move(sliderPoint(.35), sliderBox.y + sliderBox.height / 2, {steps: 6});
  const draggedLevel = Number(await sourceSlider.inputValue());
  assert.ok(draggedLevel >= .3 && draggedLevel <= .4, `Thumb did not follow drag: ${draggedLevel}`);
  await embedded.waitForFunction(level => window.sourceVolumeWrites.at(-1)?.volume === level, draggedLevel, {timeout: 2000});
  await embedded.mouse.move(sliderPoint(.81), sliderBox.y + sliderBox.height / 2, {steps: 8});
  await embedded.mouse.up();
  const finalLevel = Number(await sourceSlider.inputValue());
  assert.ok(finalLevel >= .76 && finalLevel <= .86, `Wrong release level: ${finalLevel}`);
  await embedded.waitForFunction(level => window.sourceVolumeWrites.at(-1)?.volume === level, finalLevel);
  await sourceSlider.press('ArrowLeft');
  await embedded.waitForFunction(level => window.sourceVolumeWrites.at(-1)?.volume === level, Math.round((finalLevel - .01) * 100) / 100);
  await embedded.mouse.click(sliderPoint(.28), sliderBox.y + sliderBox.height / 2);
  await embedded.waitForFunction(() => Math.abs(window.sourceVolumeWrites.at(-1)?.volume - .28) < .04);
  assert.ok(await embedded.evaluate(() => window.sourceVolumeWrites.every(write => write.id === 'player') && !window.mixerVolumeWrites.length));
  await embedded.evaluate(() => window.changeSourceVolume(.62));
  await embedded.waitForFunction(() => document.querySelector('.home-player-volume input').value === '0.62');
  await capture(embedded, 'home-source-volume-390-dark');
  await embedded.getByRole('button', {name: 'Микшер приложений'}).click();
  const mixerSlider = embedded.getByRole('slider', {name: /Громкость: Яндекс Музыка/});
  const mixerBox = await mixerSlider.boundingBox();
  const mixerX = mixerBox.x + mixerBox.width / 2;
  const mixerY = mixerBox.y + mixerBox.height * (1 - Number(await mixerSlider.inputValue()));
  await embedded.mouse.move(mixerX, mixerY);
  await embedded.mouse.down();
  await embedded.mouse.move(mixerX, mixerBox.y + mixerBox.height * .22, {steps: 6});
  const mixerLevel = Number(await mixerSlider.inputValue());
  assert.ok(mixerLevel > .65, `Vertical mixer thumb did not follow drag: ${mixerLevel}`);
  await embedded.waitForFunction(level => window.mixerVolumeWrites.at(-1)?.volume === level, mixerLevel, {timeout: 2000});
  await embedded.mouse.up();
  assert.ok(await embedded.evaluate(() => window.mixerVolumeWrites.every(write => write.sessionId === 'yandex-session')));
  await capture(embedded, 'mixer-live-volume-390-dark');
  await mixerSlider.press('Escape');
  const day = await embedded.locator('.day-overview').boundingBox();
  const playerBox = await embedded.locator('.home-player').boundingBox();
  assert.ok(day.height >= 70 && (playerBox.y >= day.y + day.height || day.y >= playerBox.y + playerBox.height),
    'The player and the day overview must occupy separate rows');
  for (const corner of ['TopLeft', 'TopRight', 'BottomRight', 'BottomLeft']) {
    await closeTo(embedded.locator('.home-player'), `border${corner}Radius`, corner.startsWith('Top') ? 15 : 24);
    await closeTo(embedded.locator('.home-player .music-cover'), `border${corner}Radius`, 10);
  }
  await assertCentered(qrButton, 28);
  assert.ok((await qrButton.boundingBox()).x < (await speaker.boundingBox()).x);
  for (const [width, height] of [[390, 844], [444, 568], [799, 568]]) {
    await embedded.setViewportSize({width, height});
    await settled(embedded);
    const player = embedded.locator('.home-player');
    const pause = await player.getByRole('button', {name: 'Пауза'}).boundingBox();
    const next = await player.getByRole('button', {name: 'Следующий трек'}).boundingBox();
    const qr = await qrButton.boundingBox();
    const settings = await player.getByRole('button', {name: 'Все настройки звука'}).boundingBox();
    const timeline = await player.getByRole('slider', {name: 'Позиция воспроизведения'}).boundingBox();
    const box = await player.boundingBox();
    const trigger = await player.locator('.music-queue-trigger').boundingBox();
    assert.ok(trigger.x + trigger.width <= qr.x && next.x + next.width <= box.x + box.width);
    assert.ok(Math.abs((trigger.y + trigger.height / 2) - (qr.y + qr.height / 2)) <= 1, `Queue and audio actions must share the header at ${width}px`);
    assert.ok(trigger.y + trigger.height <= pause.y, `Queue belongs above playback at ${width}px`);
    assert.ok(qr.y + qr.height <= timeline.y && settings.x + settings.width <= box.x + box.width);
    assert.equal(await embedded.locator('main').evaluate(main => main.scrollWidth <= main.clientWidth), true);
    if (width === 444) await capture(embedded, 'home-player-toolbar-444-dark');
  }
  for (const width of [444, 799]) {
    await embedded.setViewportSize({width, height: 568});
    const cover = embedded.getByRole('button', {name: 'Увеличить обложку'});
    const original = await cover.boundingBox({timeout: 2000});
    await cover.click();
    const preview = embedded.getByRole('dialog', {name: 'Обложка альбома'});
    const enlarged = preview.getByRole('button', {name: 'Закрыть'});
    const box = await enlarged.boundingBox();
    assert.ok(box.width >= original.width * 4 && box.x >= 0 && box.x + box.width <= width);
    await enlarged.click();
    await preview.waitFor({state: 'hidden'});
    assert.ok(await cover.evaluate(element => element === document.activeElement));
    await cover.press('Enter');
    await preview.waitFor();
    await embedded.keyboard.press('Escape');
    await preview.waitFor({state: 'hidden'});
    assert.ok(await cover.evaluate(element => element === document.activeElement));
  }
  await embedded.setViewportSize({width: 444, height: 568});
  const chooser = embedded.getByRole('button', {name: 'Устройство вывода', exact: true});
  await chooser.click({timeout: 2000});
  const playback = embedded.getByRole('dialog', {name: 'Устройство вывода'});
  await playback.getByRole('button', {name: 'Динамики', exact: true, pressed: true}).waitFor();
  assert.equal(await playback.getByRole('button', {name: 'Микрофон'}).count(), 0);
  await capture(embedded, 'home-playback-output-444-dark');
  await playback.getByRole('button', {name: 'Наушники', exact: true}).click();
  await playback.waitFor({state: 'hidden'});
  assert.ok(await chooser.evaluate(button => button === document.activeElement));
  assert.deepEqual(await embedded.evaluate(() => window.outputCommands), ['headphones']);
  await chooser.press('Enter');
  await playback.getByRole('button', {name: 'Наушники', exact: true, pressed: true}).waitFor();
  await playback.getByRole('button', {name: 'VLC: Другой трек'}).click();
  await embedded.getByText('Другой трек', {exact: true}).first().waitFor();
  await embedded.waitForFunction(() => document.querySelector('.home-player-volume input')?.value === '0.2');
  await embedded.getByRole('button', {name: 'Пауза'}).click();
  await embedded.waitForFunction(() => window.playerCommands.at(-1)?.id === 'other');
  await chooser.press('Space');
  await playback.getByRole('button', {name: 'VLC: Другой трек', pressed: true}).waitFor();
  await embedded.keyboard.press('Escape');
  await playback.waitFor({state: 'hidden'});
  assert.ok(await chooser.evaluate(button => button === document.activeElement));
  await embedded.setViewportSize({width: 790, height: 620});
  await settled(embedded);
  await assertCentered(qrButton, 32);
  await capture(embedded, 'music-lan-790-dark');
  await qrButton.click();
  const lan = embedded.getByRole('dialog', {name: 'Подключения в локальной сети'});
  await lan.getByRole('button', {name: 'Включить в уже настроенной сети'}).click();
  const qr = lan.getByAltText('QR подключения телефона к SideWidget');
  assert.match(await qr.getAttribute('src'), /^data:image\/svg\+xml/);
  const {data, info} = await sharp(await qr.screenshot()).ensureAlpha().raw().toBuffer({resolveWithObject: true});
  const invite = 'http://192.168.1.10:47831/#invite=test';
  assert.equal(jsQR(new Uint8ClampedArray(data), info.width, info.height)?.data, invite);
  await capture(embedded, 'music-lan-qr-790-dark');
  await lan.getByRole('button', {name: 'Скопировать ссылку подключения'}).click();
  assert.equal(await embedded.evaluate(() => window.copiedInvite), invite);
  await lan.getByText('Права доступа', {exact: true}).click();
  const trackPermission = lan.getByRole('checkbox', {name: 'Запуск треков по ссылке'});
  await trackPermission.check();
  await capture(embedded, 'music-lan-track-permission');
  await embedded.keyboard.press('Escape');
  await lan.waitFor({state: 'hidden'});
  assert.equal(await qrButton.evaluate(element => element === document.activeElement), true);
  await qrButton.click();
  await qr.waitFor();
  await lan.getByRole('button',{name:'Подключить Next Music'}).waitFor();
  await embedded.keyboard.press('Escape');
  await lan.waitFor({state:'hidden'});
  await embedded.setViewportSize({width: 390, height: 844});
  await embedded.evaluate(()=>{window.sharedPlayer=null;});
  const playerChoice=embedded.locator('.home-player .music-idle-source');
  await playerChoice.waitFor();
  assert.equal(await playerChoice.inputValue(),'');
  await capture(embedded,'music-choice-390-dark');
  const queueTrigger=embedded.getByRole('button',{name:'Очередь воспроизведения (3)'});
  await queueTrigger.click();
  const queueDialog=embedded.getByRole('dialog',{name:'Очередь воспроизведения'});
  const titles=queueDialog.locator('ol strong');
  await titles.first().waitFor();
  await embedded.evaluate(()=>{window.sharedPlayer='player';});
  await embedded.locator('.home-player .music-cover').waitFor();
  assert.ok(await queueDialog.isVisible(), 'dialog survives player change');
  for(const [width,height] of [[320,568],[390,844],[444,568]]){
    await embedded.setViewportSize({width,height});
    await settled(embedded);
    assert.ok(await queueDialog.evaluate(element=>element.scrollWidth<=element.clientWidth &&
      [...element.querySelectorAll('li')].every(row=>row.scrollWidth<=row.clientWidth)));
    await capture(embedded,'music-queue-'+width+'-dark');
  }
  const rows=queueDialog.locator('ol li');
  await rows.last().dragTo(rows.first(),{targetPosition:{x:50,y:4}});
  assert.equal(await titles.first().innerText(),'Ветер с моря');
  await rows.first().dragTo(rows.last(),{targetPosition:{x:50,y:40}});
  assert.equal(await titles.last().innerText(),'Ветер с моря');
  await queueDialog.getByRole('button',{name:'Выше: Ветер с моря'}).click();
  assert.deepEqual(await titles.allTextContents(),['Ночной поезд','Ветер с моря','The Bad Touch — Bloodhound Gang']);
  await queueDialog.getByRole('button',{name:'Ниже: Ветер с моря'}).click();
  assert.equal(await titles.last().innerText(),'Ветер с моря');
  await queueDialog.getByRole('button',{name:'Включить сейчас: Ветер с моря'}).click();
  assert.equal(await embedded.evaluate(()=>window.forcePlayed),'3');
  await queueDialog.getByRole('button',{name:'Убрать из очереди — Ночной поезд'}).click();
  await queueDialog.getByRole('button',{name:'Из буфера обмена'}).click();
  assert.equal(await queueDialog.getByPlaceholder('Ссылка на трек Яндекс Музыки').inputValue(),'https://music.yandex.ru/track/9');
  await embedded.emulateMedia({colorScheme:'light'});
  await embedded.waitForFunction(()=>document.documentElement.dataset.theme==='light');
  await settled(embedded);
  await capture(embedded,'music-queue-444-light');
  await embedded.emulateMedia({colorScheme:'dark'});
  await embedded.waitForFunction(()=>document.documentElement.dataset.theme==='dark');
  await queueDialog.getByRole('button',{name:'Добавить в очередь'}).click();
  await queueDialog.getByText('Линия горизонта').waitFor();
  await queueDialog.getByRole('button',{name:'История',exact:true}).click();
  await queueDialog.getByText('Закат').waitFor();
  await embedded.setViewportSize({width:390,height:844});
  await settled(embedded);
  await capture(embedded,'music-history-390-dark');
  await queueDialog.getByRole('combobox').selectOption('played');
  assert.equal(await queueDialog.locator('li').count(),2);
  await queueDialog.getByRole('button',{name:'Включить сейчас: Ветер с моря'}).click();
  assert.equal(await embedded.evaluate(()=>window.playedHistory),'https://music.yandex.ru/track/3');
  await queueDialog.getByRole('button',{name:'Очистить историю'}).click();
  await queueDialog.getByText('История пока пуста').waitFor();
  await embedded.keyboard.press('Escape');
  await queueDialog.waitFor({state:'hidden'});
  assert.equal(await embedded.locator('.music-queue-trigger').evaluate(element=>element===document.activeElement),true);
  await embedded.evaluate(()=>{window.queueError='Запуск не подтверждён.';});
  await embedded.locator('.music-queue-trigger[data-failed=true]').waitFor();
  assert.equal(await embedded.locator('.music-queue-trigger b').innerText(),'2');
  await embedded.evaluate(()=>{window.queueError=null;});
  await embedded.evaluate(()=>{window.sharedPlayer=null;});
  await playerChoice.waitFor();
  await playerChoice.selectOption('player');
  await embedded.locator('.home-player .music-cover').waitFor();

  const remote = await browser.newPage({locale: 'ru-RU', viewport: {width: 390, height: 844}});
  await remote.emulateMedia({colorScheme: 'light'});
  await remote.route('**/remote/config', route => route.fulfill({json: {
    room: 'SideWidget',
  }}));
  await remote.goto(`${origin}/remote.html`);
  const link = remote.getByRole('button', {name: 'Запросить доступ'});
  await link.waitFor();
  await settled(remote);
  await closeTo(link, 'paddingInlineStart', roundEdge(16, 10, 48));
  await capture(remote, 'remote-setup-390-light');

  await remote.route('http://sidewidget.test/**', async route => {
    const url = new URL(route.request().url());
    if (url.pathname === '/api/state') return route.fulfill({json: {
      media: {available: true, sessions: [{id: 'fixture', title: 'Длинное название тестовой композиции для проверки переноса',
        artist: 'Браузерный тест', source: 'ru.yandex.desktop.music', appName: 'Яндекс Музыка',
        canPlay: true, canPrevious: true, canNext: true, canSeek: true, positionSeconds: 60, durationSeconds: 240,
        waveform: {title: 'Длинное название тестовой композиции для проверки переноса', artist: 'Браузерный тест', durationSeconds: 240,
          levels: Array.from({length: 160}, (_, index) => .18 + .6 * Math.abs(Math.sin(index)))}}]},
      audio: {sources: {fixture: {volume: .5, muted: false}}},
      canOpenTrack: true,
      queue: {tracks: [
        {id: 'first', url: 'https://music.yandex.ru/track/1', title: 'Первый трек очереди'},
        {id: 'second', url: 'https://music.yandex.ru/track/2', title: 'Второй трек очереди'},
      ]},
    }});
    if (url.pathname === '/api/command') return route.fulfill({json: {}});
    if (url.pathname.startsWith('/remote/')) return route.fulfill({status: 404});
    await route.fulfill({response: await route.fetch({url: origin + url.pathname + url.search})});
  });
  await remote.addInitScript(() => localStorage.setItem('sidewidget.remote.key', 'fixture'));
  await remote.goto('http://sidewidget.test/remote.html');
  assert.equal(await remote.evaluate(() => window.isSecureContext), false);
  const play = remote.getByRole('button', {name: 'Воспроизвести', exact: true});
  await play.waitFor();
  await remote.getByText('Яндекс Музыка', {exact: true}).waitFor();
  await settled(remote);
  await closeTo(play, 'paddingInlineStart', (80 - 34) / 2);
  await assertCentered(play, 80);
  const command = remote.waitForRequest(request => request.url().endsWith('/api/command'));
  await play.press('Enter');
  const payload = (await command).postDataJSON();
  assert.equal(payload.command, 'play');
  assert.match(payload.requestId, /^[\da-f-]{36}$/);
  assert.match(await remote.locator('.track-waveform-history').getAttribute('d'), /M.+V/);
  const launchTrack = remote.getByRole('button', {name: 'Добавить в очередь'});
  const playQueued = remote.getByRole('button', {name: 'Включить сейчас: Второй трек очереди'});
  await settled(remote);
  await assertCentered(launchTrack, 48);
  await assertCentered(playQueued, 48);
  const trackUrl = 'https://music.yandex.ru/album/1/track/2';
  await remote.getByLabel('Ссылка на трек Яндекс Музыки').fill(trackUrl);
  const openTrack = remote.waitForRequest(request => request.url().endsWith('/api/command'));
  await launchTrack.click();
  const submittedTrack = (await openTrack).postDataJSON();
  assert.equal(submittedTrack.command, 'queue.add');
  assert.equal(submittedTrack.trackUrl, trackUrl);
  assert.equal(submittedTrack.id, 'fixture');
  const playQueuedRequest = remote.waitForRequest(request => request.url().endsWith('/api/command'));
  await playQueued.click();
  const queuedTrack = (await playQueuedRequest).postDataJSON();
  assert.equal(queuedTrack.command, 'queue.play');
  assert.equal(queuedTrack.queueId, 'second');
  for (const [width, colorScheme] of [[390, 'dark'], [1440, 'light']]) {
    await remote.setViewportSize({width, height: 844});
    await remote.emulateMedia({colorScheme});
    await remote.evaluate(() => window.scrollTo(0, 0));
    await settled(remote);
    await capture(remote, `remote-${width}-${colorScheme}`);
    if (process.env.SIDEWIDGET_BROWSER_SCREENSHOTS)
      await remote.getByRole('region', {name: 'Далее'}).screenshot({path: `output/playwright/remote-queue-${width}-${colorScheme}.png`});
  }

  const popup = await browser.newPage({viewport: {width: 350, height: 560}});
  const extension = process.env.SIDEWIDGET_EXTENSION_DIR ||
    fileURLToPath(new URL('../../../tools/sidewidget-music-extension/', import.meta.url));
  await popup.route('https://extension.test/*', route => {
    const name = new URL(route.request().url()).pathname.slice(1);
    if (name === 'MedeoSansVariable.woff2' && !process.env.SIDEWIDGET_EXTENSION_DIR)
      return route.fulfill({path: 'public/fonts/MedeoSansVariable.woff2'});
    if (['optical-buttons.mjs', 'button-geometry.css'].includes(name) && !process.env.SIDEWIDGET_EXTENSION_DIR)
      return route.fulfill({path: `src/${name}`});
    return route.fulfill({path: resolve(extension, name)});
  });
  await popup.addInitScript(() => {
    window.chrome ??= {};
    window.playerVolume = 1;
    window.chrome.runtime = {sendMessage: async request => {
      if (request.type === 'player-command' && request.action === 'volume') {
        window.lastVolumeCommand = request.value;
        if (request.value < 0 || request.value > 1) return {ok:false, message:'Громкость вне диапазона'};
        window.playerVolume = request.value;
      }
      return {ok:true, state:{available:true, tabId:4, token:'track', volume:window.playerVolume, capabilities:{volume:true}}};
    }};
    window.chrome.tabs = {create: async ({url}) => { window.openedRemote = url; }};
    window.chrome.storage = {local: {
      get: async key => ({[key]:localStorage.getItem(key)}),
      set: async values => { for (const [key,value] of Object.entries(values)) localStorage.setItem(key,value); }
    }};
  });
  await popup.goto('https://extension.test/popup.html');
  const browserVolume = popup.getByRole('slider', {name:'Громкость музыки'});
  await browserVolume.press('ArrowLeft');
  await popup.waitForFunction(() => window.lastVolumeCommand === .99);
  assert.equal(await browserVolume.inputValue(), '99');
  await browserVolume.press('End');
  await popup.waitForFunction(() => window.lastVolumeCommand === 1);
  assert.equal(await browserVolume.inputValue(), '100');
  await popup.getByText('Включить по ссылке', {exact: true}).click();
  await settled(popup);
  const send = popup.locator('#send-track');
  await closeTo(send, 'paddingInlineStart', roundEdge(10, 10, 40));
  await assertCentered(popup.locator('#play-button'), 56);
  await popup.getByText('Пульт в локальной сети', {exact: true}).click();
  await popup.getByLabel('Ссылка пульта SideWidget').fill('https://example.test:47831/');
  await popup.getByRole('button', {name: 'Открыть', exact: true}).click();
  await popup.getByRole('alert').waitFor();
  assert.equal(await popup.evaluate(() => window.openedRemote), undefined);
  await popup.getByLabel('Ссылка пульта SideWidget').fill(invite);
  await popup.getByRole('button', {name: 'Открыть', exact: true}).click();
  assert.equal(await popup.evaluate(() => window.openedRemote), invite);
  await popup.reload();
  await popup.getByText('Включить по ссылке', {exact: true}).click();
  await popup.getByLabel('Ссылка на трек').fill(trackUrl + '?utm_source=test');
  await popup.getByRole('button', {name: 'Передать трек на ПК'}).click();
  const handedOff = new URL(await popup.evaluate(() => window.openedRemote));
  assert.equal(handedOff.origin, new URL(invite).origin);
  assert.deepEqual([...new URLSearchParams(handedOff.hash.slice(1))], [['track', trackUrl]]);
  for (const colorScheme of ['light', 'dark']) {
    await popup.emulateMedia({colorScheme});
    await capture(popup, `extension-${colorScheme}`);
  }

  // A registered local bridge supplies the same queue with no LAN invitation.
  await popup.evaluate(()=>{
    const queue={tracks:Array.from({length:50},(_,i)=>({id:String(i),url:'https://music.yandex.ru/track/'+(i+1),
      title:'Музыка '+(i+1)+' · Очень длинное название и имя исполнителя'}))};
    const history=Array.from({length:200},(_,i)=>({id:String(i),url:i%2?'https://music.yandex.ru/track/'+(i+1):null,
      title:'Песня '+(i+1)+' · Название для проверки ширины',artist:'Артист #'+i,updated:'2026-12-10T10:00:00Z',sent:i%3===0,played:true}));
    window.chrome.runtime.sendMessage=async request=>{
      if(request.type==='library-command'){
        window.localAction=request.body;
        if(request.body.command==='queue.remove')queue.tracks=queue.tracks.filter(item=>item.id!==request.body.queueId);
        return {ok:true};
      }
      window.lastHistory=request.historyVersion;
      return {ok:true,state:{available:true,title:'Музыка из браузера',artist:'Тестовый исполнитель',playing:true,capabilities:{},
        queue,library:true,history:request.historyVersion?{version:'unchanged',entries:request.historyVersion==='unchanged'?null:history}:undefined}};
    };
  });
  await popup.setViewportSize({width:380,height:600});
  await popup.getByRole('button',{name:'Очередь ПК 50'}).waitFor();
  await popup.locator('#track-url').fill('');
  await settled(popup);
  const localRows=popup.locator('#tracks li');
  assert.equal(await localRows.count(),50);
  await assertCentered(localRows.first().locator('[data-action=play]'),36);
  await capture(popup,'extension-local-queue-dark');
  await localRows.last().locator('[data-action=remove]').click();
  await popup.getByRole('button',{name:'Очередь ПК 49'}).waitFor();
  assert.deepEqual(await popup.evaluate(()=>window.localAction),{command:'queue.remove',queueId:'49'});
  await popup.locator('#show-history').click();
  await popup.locator('#tracks [data-id="199"]').waitFor();
  assert.equal(await localRows.count(),200);
  await settled(popup);
  await capture(popup,'extension-local-history-dark');
  await popup.locator('#tracks').evaluate(list=>list.scrollTop=list.scrollHeight);
  await popup.waitForFunction(()=>window.lastHistory==='unchanged');
  await settled(popup);
  assert.ok(await popup.locator('#tracks').evaluate(list=>list.scrollHeight-list.clientHeight-list.scrollTop<1));
  assert.ok(await popup.evaluate(()=>document.documentElement.scrollWidth<=innerWidth &&
     [...document.querySelectorAll('#tracks li')].every(item=>item.scrollWidth<=item.clientWidth)));
  await popup.getByRole('searchbox').fill('Артист #199');
  assert.equal(await localRows.count(),1);
  await localRows.first().locator('[data-action=play]').click();
  assert.deepEqual(await popup.evaluate(()=>window.localAction),{command:'track',trackUrl:'https://music.yandex.ru/track/200'});
  await popup.locator('#show-queue').click();
  await popup.waitForFunction(()=>window.lastHistory==='');
  console.log('PASS optical padding in Chromium: desktop, phone remote, and extension popup including local queue and history');
} finally {
  await browser?.close();
  if ('close' in server) await server.close();
  else await new Promise((resolve, reject) => server.httpServer.close(error => error ? reject(error) : resolve()));
}
