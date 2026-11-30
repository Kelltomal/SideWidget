import { parseTrack } from './playback.mjs';

const title = 'Включить трек через SideWidget';
const trackPatterns = [
  'https://music.yandex.ru/album/*/track/*',
  'https://music.yandex.ru/track/*',
];
const pageId = 'sidewidget-play-page-track';
const linkId = 'sidewidget-play-track-link';

export function registerTrackMenus(browser, play) {
  const { runtime, contextMenus } = browser;
  runtime.onInstalled.addListener(() => {
    const items = [
      { id: pageId, title, contexts: ['page'], documentUrlPatterns: trackPatterns },
      { id: linkId, title, contexts: ['link'], targetUrlPatterns: trackPatterns },
    ];
    for (const item of items) {
      contextMenus.remove(item.id, () => {
        void runtime.lastError;
        contextMenus.create(item);
      });
    }
  });

  contextMenus.onClicked.addListener((info, tab) => {
    const input = info.menuItemId === linkId ? info.linkUrl : info.menuItemId === pageId ? info.pageUrl : null;
    if (typeof input !== 'string' || tab?.id === undefined) return;
    let url;
    try { url = parseTrack(input); }
    catch { return; }
    play(url, tab.id);
  });
}
