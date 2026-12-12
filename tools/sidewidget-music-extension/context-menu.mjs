import { parseTrack } from './playback.mjs';

const title = 'Включить в этом браузере';
const remoteTitle = 'Включить на ПК SideWidget';
const queueTitle = 'Добавить в очередь на ПК SideWidget';
const trackPatterns = [
  'https://music.yandex.ru/album/*/track/*',
  'https://music.yandex.ru/track/*',
];
const pageId = 'sidewidget-play-page-track';
const linkId = 'sidewidget-play-track-link';
const remotePageId = 'sidewidget-lan-page-track';
const remoteLinkId = 'sidewidget-lan-track-link';
const queuePageId = 'sidewidget-queue-page-track';
const queueLinkId = 'sidewidget-queue-track-link';

export function registerTrackMenus(browser, play, forward) {
  const { runtime, contextMenus } = browser;
  runtime.onInstalled.addListener(() => {
    const items = [
      { id: pageId, title, contexts: ['page'], documentUrlPatterns: trackPatterns },
      { id: linkId, title, contexts: ['link'], targetUrlPatterns: trackPatterns },
      { id: remotePageId, title: remoteTitle, contexts: ['page'], documentUrlPatterns: trackPatterns },
      { id: remoteLinkId, title: remoteTitle, contexts: ['link'], targetUrlPatterns: trackPatterns },
      { id: queuePageId, title: queueTitle, contexts: ['page'], documentUrlPatterns: trackPatterns },
      { id: queueLinkId, title: queueTitle, contexts: ['link'], targetUrlPatterns: trackPatterns },
    ];
    for (const item of items) {
      contextMenus.remove(item.id, () => {
        void runtime.lastError;
        contextMenus.create(item);
      });
    }
  });

  contextMenus.onClicked.addListener((info, tab) => {
    const id = info.menuItemId;
    const queue = id === queueLinkId || id === queuePageId;
    const remote = queue || id === remoteLinkId || id === remotePageId;
    const input = [linkId, remoteLinkId, queueLinkId].includes(id) ? info.linkUrl
      : [pageId, remotePageId, queuePageId].includes(id) ? info.pageUrl : null;
    if (typeof input !== 'string' || tab?.id === undefined) return;
    let url;
    try { url = parseTrack(input); }
    catch { return; }
    if (remote) forward(url, tab.id, queue ? 'queue.add' : 'track');
    else play(url, tab.id);
  });
}
