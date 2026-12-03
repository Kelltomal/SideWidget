import { parseTrack } from './playback.mjs';

const title = 'Включить трек через SideWidget';
const trackPatterns = [
  'https://music.yandex.ru/album/*/track/*',
  'https://music.yandex.ru/track/*',
];
const pageId = 'sidewidget-play-page-track';
const linkId = 'sidewidget-play-track-link';
const remotePageId = 'sidewidget-lan-page-track';
const remoteLinkId = 'sidewidget-lan-track-link';

export function registerTrackMenus(browser, play, forward) {
  const { runtime, contextMenus } = browser;
  runtime.onInstalled.addListener(() => {
    const items = [
      { id: pageId, title, contexts: ['page'], documentUrlPatterns: trackPatterns },
      { id: linkId, title, contexts: ['link'], targetUrlPatterns: trackPatterns },
      { id: remotePageId, title: 'Передать трек на ПК SideWidget', contexts: ['page'], documentUrlPatterns: trackPatterns },
      { id: remoteLinkId, title: 'Передать трек на ПК SideWidget', contexts: ['link'], targetUrlPatterns: trackPatterns },
    ];
    for (const item of items) {
      contextMenus.remove(item.id, () => {
        void runtime.lastError;
        contextMenus.create(item);
      });
    }
  });

  contextMenus.onClicked.addListener((info, tab) => {
    const remote = info.menuItemId === remoteLinkId || info.menuItemId === remotePageId;
    const input = info.menuItemId === linkId || info.menuItemId === remoteLinkId ? info.linkUrl
      : info.menuItemId === pageId || info.menuItemId === remotePageId ? info.pageUrl : null;
    if (typeof input !== 'string' || tab?.id === undefined) return;
    let url;
    try { url = parseTrack(input); }
    catch { return; }
    (remote ? forward : play)(url, tab.id);
  });
}
