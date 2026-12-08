import {parseTrack} from './playback.mjs';

export const lanOriginKey = 'lanOrigin';

export function parseLanAddress(input) {
  let url;
  try { url = new URL(input); } catch { return null; }
  if (url?.protocol !== 'http:' || Number(url.port) < 1024 || url.username || url.password ||
      url.pathname !== '/' || url.search || (url.hash && !url.hash.startsWith('#invite='))) return null;
  return url;
}

export async function remoteTrackTarget(storage, track) {
  const saved = await storage.get(lanOriginKey);
  const address = parseLanAddress(saved[lanOriginKey] ?? '');
  if (!address) throw new Error('Сначала откройте пульт ПК в разделе «Пульт в локальной сети».');
  address.hash = new URLSearchParams({track: parseTrack(track)}).toString();
  return address.href;
}
