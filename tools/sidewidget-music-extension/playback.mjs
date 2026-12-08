const origin = 'https://music.yandex.ru';

// Runs in the track page via chrome.scripting.executeScript. Keep it self-contained.
export async function controlYandexPage(intent, audible, attempted, hadAudio) {
  const media = [...document.querySelectorAll('audio,video')];
  const active = media.filter(element => !element.paused && !element.ended);
  const sessionPlaying = globalThis.navigator?.mediaSession?.playbackState === 'playing';
  const buttons = [...document.querySelectorAll('button')]
    .filter(button => !button.disabled && button.getClientRects().length);
  const label = button => (button.getAttribute('aria-label')?.trim() || button.title?.trim() || button.textContent?.trim() || '');
  const isPause = button => /^(?:пауза|приостановить|приостановка|pause)(?:\s|$)/i.test(label(button));
  const isPlay = button => /^(?:слушать|воспроизвести|воспроизведение|play)(?:\s|$)/i.test(label(button));

  const request = globalThis[Symbol.for('sidewidget.player.v1')];
  if (intent === 'playing') return active.length > 0 || await request?.('track-playing') === true;

  if (intent === 'pause') {
    const pause = buttons.find(isPause);
    if (pause && !attempted) pause.click();
    for (const element of active) element.pause();
    if (pause && !attempted || active.length > 0) return 'clicked';
    return !pause && !sessionPlaying && (attempted && (buttons.some(isPlay) || media.length > 0) || !hadAudio && !audible);
  }

  // A track URL opens a track modal over the album. The album also has a Play button.
  const trackButtons = buttons.filter(button => button.closest('[class*="TrackModalControls_controlsContainer__"]'));
  const trackOn = trackButtons.some(isPause);
  if (attempted || trackOn) {
    const playing = active.some(element => element.tagName !== 'VIDEO' && element.readyState >= 2 &&
      (!Number.isFinite(element.duration) || element.duration >= 1));
    return playing || await request?.('track-playing') === true || trackOn && audible;
  }
  const play = trackButtons.find(isPlay);
  if (!play) return false;
  // The track handler cancels the click. Keep polling if the button has not hydrated yet.
  return play.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, composed: true }))
    ? false : 'clicked';
}

export function parseTrack(input) {
  const url = new URL(input);
  if (url.origin !== origin || url.username || url.password ||
      !/^\/(?:album\/[0-9]{1,20}\/)?track\/[0-9]{1,20}\/?$/.test(url.pathname)) {
    throw new Error('Укажите ссылку на трек Яндекс Музыки.');
  }
  return origin + url.pathname.replace(/\/$/, '');
}

export async function playTrack(browser, input, control, playingOnly = false, backgroundOnly = false) {
  const url = parseTrack(input);
  const { playerTabId } = await browser.storage.session.get('playerTabId');
  const tabs = await browser.tabs.query({ url: origin + '/*' });
  const managed = tabs.find(tab => tab.id === playerTabId);
  const previous = await Promise.all(tabs.map(async tab => ({
    tab,
    playing: tab.audible === true || await control(tab.id, 'playing')
  })));
  const active = previous.filter(entry => entry.playing);
  if (playingOnly && tabs.length === 0)
    throw new Error('Откройте вкладку Яндекс Музыки в подключённом браузере.');
  const reusable = backgroundOnly ? (managed?.active === false ? managed : undefined) :
    active.find(entry => entry.tab === managed)?.tab ??
    active.find(entry => entry.tab.active)?.tab ?? active[0]?.tab ?? managed ??
    tabs.find(tab => trackPage(tab.url) === url) ?? tabs.find(tab => tab.active) ?? tabs[0];
  for (const {tab,playing} of active) {
    const alreadyMuted = tab.mutedInfo?.muted === true;
    if (!alreadyMuted) await browser.tabs.update(tab.id, { muted: true });
    if (!await control(tab.id, 'pause', undefined, playing)) {
      throw new Error('Не удалось поставить прошлую вкладку Яндекс Музыки на паузу. Она приглушена.');
    }
    if (!alreadyMuted) await browser.tabs.update(tab.id, { muted: false });
  }
  const windows = reusable ? [] : await browser.windows.getAll({ windowTypes: ['normal'] });
  if (!reusable && windows.length === 0) throw new Error('Откройте окно Chrome или Edge на ПК-хосте.');
  const target = reusable
    ? await navigateTrack(browser, reusable, url)
    : await browser.tabs.create({ url, active: false, windowId: windows.find(window => window.focused)?.id ?? windows[0].id });
  if (target.id === undefined) throw new Error('Не удалось открыть вкладку Яндекс Музыки.');
  await browser.storage.session.set({ playerTabId: target.id });
  if (!await control(target.id, 'play', url)) {
    throw new Error('Яндекс Музыка не подтвердила запуск. Проверьте вход и разрешение автовоспроизведения на ПК-хосте.');
  }
}

export function matchesTrackPage(actual, expected) {
  try {
    const id = url => parseTrack(url).split('/').pop();
    return id(actual) === id(expected);
  } catch { return false; }
}

function trackPage(url) {
  return url?.split(/[?#]/, 1)[0].replace(/\/$/, '');
}

async function navigateTrack(browser, tab, url) {
  if (trackPage(tab.url) === url) return tab;
  // Navigate from the existing origin so the browser can retain media autoplay eligibility.
  const [navigation] = await (browser.scripting?.executeScript({
    target: {tabId: tab.id},
    world: 'MAIN',
    args: [url],
    func: destination => {
      setTimeout(() => location.assign(destination), 0);
      return true;
    },
  }).catch(() => []) ?? []);
  return navigation?.result === true ? tab : browser.tabs.update(tab.id, {url});
}
