const origin = 'https://music.yandex.ru';

function parseUrl(input) {
  try { return new URL(input); }
  catch { return null; }
}

// Runs in the track page via chrome.scripting.executeScript. Keep it self-contained.
export function controlYandexPage(intent, audible, attempted, hadAudio, deadline) {
  if (deadline !== undefined && Date.now() >= deadline) return false;
  const media = [...document.querySelectorAll('audio,video')];
  const active = media.filter(element => !element.paused && !element.ended);
  const playing = active.some(element => element.readyState >= 2);
  const sessionPlaying = globalThis.navigator?.mediaSession?.playbackState === 'playing';
  const buttons = [...document.querySelectorAll('button')]
    .filter(button => !button.disabled && button.getClientRects().length);
  const label = button => (button.getAttribute('aria-label') || button.title || '').trim();
  const isPause = button => /^(?:пауза|приостановить|приостановка|pause)(?:\s|$)/i.test(label(button));
  const isPlay = button => /^(?:слушать|воспроизвести|воспроизведение|play)(?:\s|$)/i.test(label(button));

  if (intent === 'playing') return active.length > 0 || sessionPlaying || buttons.some(isPause);

  if (intent === 'pause') {
    const pause = buttons.find(isPause);
    if (pause && !attempted) pause.click();
    for (const element of active) element.pause();
    if (pause && !attempted || active.length > 0) return 'clicked';
    return !pause && !sessionPlaying && (attempted && (buttons.some(isPlay) || media.length > 0) || !hadAudio && !audible);
  }

  // A track URL opens a track modal over the album. The album also has a Play button.
  const trackButtons = buttons.filter(button => button.closest('[class*="TrackModalControls_controlsContainer__"]'));
  if (trackButtons.some(isPause) || attempted && (playing || audible || sessionPlaying)) return true;
  if (active.length > 0 || audible || sessionPlaying) return false;
  const play = !attempted && trackButtons.find(isPlay);
  if (!play) return false;
  play.click();
  return 'clicked';
}

export function parseTrack(input) {
  const url = parseUrl(input);
  if (!url) throw new Error('Укажите ссылку на трек Яндекс Музыки.');
  if (url.origin !== origin || url.username || url.password ||
      !/^\/(?:album\/[0-9]{1,20}\/)?track\/[0-9]{1,20}\/?$/.test(url.pathname)) {
    throw new Error('Укажите ссылку на трек Яндекс Музыки.');
  }
  return origin + url.pathname.replace(/\/$/, '');
}

export function roomDestination(address, track) {
  const room = parseUrl(address.trim());
  if (!room || room.protocol !== 'https:' || room.username || room.password ||
      room.pathname !== '/' || room.search || room.hash) {
    throw new Error('Введите HTTPS-адрес комнаты SideWidget, указанный на ПК с колонкой.');
  }
  if (track) room.hash = new URLSearchParams({ track: parseTrack(track) });
  return room.href;
}

export function isTrackPage(pageUrl, expectedUrl) {
  const trackId = value => parseTrack(value).split('/').at(-1);
  try { return trackId(pageUrl) === trackId(expectedUrl); }
  catch { return false; }
}

export async function playTrack(browser, input, control, canPlay = () => true) {
  function checkDeadline() {
    if (!canPlay()) throw new Error('Вышло время запуска трека. Повторите вручную.');
  }
  checkDeadline();
  const url = parseTrack(input);
  const { playerTabId } = await browser.storage.session.get('playerTabId');
  const tabs = await browser.tabs.query({ url: origin + '/*' });
  const managed = tabs.find(tab => tab.id === playerTabId);
  const previous = await Promise.all(tabs.map(async tab => ({
    tab,
    playing: tab.audible === true || await control(tab.id, 'playing')
  })));
  const pauseResults = await Promise.allSettled(previous.filter(entry => entry.playing || entry.tab === managed).map(async ({ tab, playing }) => {
    checkDeadline();
    const alreadyMuted = tab.mutedInfo?.muted === true;
    if (!alreadyMuted) await browser.tabs.update(tab.id, { muted: true });
    if (!await control(tab.id, 'pause', undefined, playing)) {
      throw new Error('Не удалось поставить прошлую вкладку Яндекс Музыки на паузу. Она приглушена.');
    }
    if (!alreadyMuted) await browser.tabs.update(tab.id, { muted: false });
  }));
  const pauseFailure = pauseResults.find(result => result.status === 'rejected');
  if (pauseFailure) throw pauseFailure.reason;
  checkDeadline();
  const windows = managed ? [] : await browser.windows.getAll({ windowTypes: ['normal'] });
  if (!managed && windows.length === 0) throw new Error('Откройте окно Chrome или Edge на ПК-хосте.');
  checkDeadline();
  const target = managed
    ? await browser.tabs.update(managed.id, { url })
    : await browser.tabs.create({ url, active: false, windowId: windows.find(window => window.focused)?.id ?? windows[0].id });
  if (target.id === undefined) throw new Error('Не удалось открыть вкладку Яндекс Музыки.');
  await browser.storage.session.set({ playerTabId: target.id });
  checkDeadline();
  const started = await control(target.id, 'play', url);
  checkDeadline();
  if (!started) {
    throw new Error('Яндекс Музыка не подтвердила запуск. Проверьте вход и разрешение автовоспроизведения на ПК-хосте.');
  }
}
