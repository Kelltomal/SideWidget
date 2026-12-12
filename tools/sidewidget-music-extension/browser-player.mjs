const musicOrigin = 'https://music.yandex.ru';

async function runPlayer(action, value, token) {
  const request = globalThis[Symbol.for('sidewidget.player.v1')];
  if (!request) return null;
  try { return { ok: true, state: await request(action, value, token) }; }
  catch (error) {
    const message = error.name === 'NotAllowedError'
      ? 'Браузер заблокировал автовоспроизведение. Разрешите его для Яндекс Музыки.'
      : error.message;
    return { ok: false, message };
  }
}

async function invokePlayer(browser, tabId, action, value, token) {
  const inject = () => browser.scripting.executeScript({
    target: { tabId }, world: 'MAIN', func: runPlayer, args: [action, value ?? null, token ?? null],
  });
  const [first] = await inject();
  if (first?.result) return first.result;
  if (action !== 'state') return { ok: false, message: 'Вкладка перезагрузилась. Повторите действие.' };
  await browser.scripting.executeScript({ target: { tabId }, world: 'MAIN', files: ['player-page.js'] });
  const [second] = await inject();
  return second?.result ?? { ok: false, message: 'Плеер ещё загружается.' };
}

export async function readPlayer(browser) {
  const tabs = await browser.tabs.query({ url: musicOrigin + '/*' });
  if (!tabs.length) return { available: false };
  const { playerTabId, lastMusicTabId } = await browser.storage.session.get(['playerTabId','lastMusicTabId']);
  // Keep the managed tab on equal states, but follow active playback on another Yandex tab.
  const rank = tab => tab.id === lastMusicTabId ? 2 : tab.id === playerTabId ? 1 : 0;
  const ordered = [...tabs].sort((a, b) => rank(b) - rank(a));
  const results = await Promise.all(ordered.map(async tab => {
    try {
      const result = await invokePlayer(browser, tab.id, 'state');
      return result.ok ? { ...result.state, available: true, tabId: tab.id, tabTitle: tab.title?.trim().slice(0, 240) } : null;
    } catch { return null; }
  }));
  const active = results.find(state => state?.playing);
  if (active && active.tabId !== lastMusicTabId) {
    const tab = tabs.find(tab => tab.id === active.tabId);
    await browser.storage.session.set?.({lastMusicTabId:active.tabId,lastMusicWindowId:tab.windowId});
  }
  if (active && results.filter(state => state?.playing).length > 1) return {...active,ambiguous:true};
  return active ?? results.find(state => state?.title)
    ?? results.find(state => state) ?? { available: false };
}

const supported = new Set(['play', 'pause', 'next', 'previous', 'seek', 'volume', 'mute']);

export async function commandPlayer(browser, request) {
  if (!supported.has(request.action) || !Number.isInteger(request.tabId) || typeof request.token !== 'string')
    return { ok: false, message: 'Плеер ещё загружается.' };
  try {
    const tab = await browser.tabs.get(request.tabId);
    if (!tab.url?.startsWith(musicOrigin + '/')) throw Error();
    const result = await invokePlayer(browser, tab.id, request.action, request.value, request.token);
    if (result.ok) result.state = { ...result.state, available: true, tabId: tab.id };
    return result;
  } catch {
    return { ok: false, message: 'Вкладка Яндекс Музыки недоступна. Откройте плеер снова.' };
  }
}
