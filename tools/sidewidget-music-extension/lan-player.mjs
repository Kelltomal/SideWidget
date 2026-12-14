import {parseTrack} from './playback.mjs';

export const lanOriginKey = 'lanOrigin';

// Older hosts report the same timeout for an unloaded add-on and a stale key.
// Keep specific server errors intact and never resend a playback request.
export function playbackError(message) {
  return message === 'Дополнение SideWidget не ответило. Проверьте, что Next Music запущен и дополнение загружено.'
    ? 'На ПК с музыкой обновите дополнение Next Music в SideWidget. Выйдите из Next Music через трей и откройте его снова.'
    : message;
}

export function playbackQueue(queue) {
  return queue?.error ? {...queue,error:playbackError(queue.error)} : queue;
}

export function parseLanAddress(input) {
  let url;
  try { url = new URL(input); } catch { return null; }
  if (!/^[a-z0-9.-]+$/i.test(url.hostname) || url.hostname.startsWith('.') || url.hostname.endsWith('.')) return null;
  if (url?.protocol !== 'http:' || Number(url.port) < 1024 || url.username || url.password ||
      url.pathname !== '/' || url.search || (url.hash && !url.hash.startsWith('#invite='))) return null;
  return url;
}

// Only inspect the active tab when the user opens the popup. Do not copy its
// pairing fragment, DOM content or key. Permanent access still requires a click.
export async function openRemoteAddress(browser,tab) {
  const url = parseLanAddress(tab?.url);
  if (!url || tab.id == null || !tab.title?.includes('SideWidget')) return;
  const [check] = await browser.scripting.executeScript({
    target:{tabId:tab.id},world:'ISOLATED',args:[url.origin],
    func: origin => location.origin === origin && location.pathname === '/' && !location.search &&
      document.querySelector('.remote-shell .remote-brand')?.textContent?.trim() === 'SideWidget' &&
      !!document.querySelector('link[rel="icon"][href="/remote/icon-192.png"]')
  });
  return check?.result === true ? new URL(url.origin) : undefined;
}

export async function remoteTrackTarget(storage, track) {
  const saved = await storage.get(lanOriginKey);
  const address = parseLanAddress(saved[lanOriginKey] ?? '');
  if (!address) throw new Error('Сначала откройте пульт ПК в разделе «Пульт в локальной сети».');
  address.hash = new URLSearchParams({track: parseTrack(track)}).toString();
  return address.href;
}

export function hostPermission(address) {
  return {origins: [`http://${address.hostname}/*`]};
}

// Runs in Chrome's isolated world. The pairing key stays inside the paired origin.
export async function requestInRemoteTab(origin, body, knownArtwork, historyVersion) {
  if (location.origin !== origin || location.pathname !== '/' || location.search)
    return {ok:false, message:'Адрес пульта изменился. Откройте пульт снова.'};
  const key = localStorage.getItem('sidewidget.remote.key');
  const revoked = {ok:false, revoked:true, message:'Доступ отозван. Откройте новую ссылку подключения.'};
  if (!key && localStorage.getItem('sidewidget.remote.revoked')) return revoked;
  if (!key) return {ok:false, message:'Подтвердите подключение во вкладке пульта.'};
  const abort = new AbortController();
  const timer = setTimeout(() => abort.abort(), body?.trackUrl || body?.queueId ? 50000 : 6000);
  try {
    const response = await fetch(body ? '/api/command' : '/api/state', {
      method: body ? 'POST' : 'GET', redirect:'error', credentials:'omit', cache:'no-store',
      headers:{'X-SideWidget-Key':key, ...(body ? {'Content-Type':'application/json'} : {'X-SideWidget-Artwork':knownArtwork,
        ...(historyVersion ? {'X-SideWidget-History':historyVersion} : {})})},
      body:body ? JSON.stringify(body) : undefined, signal:abort.signal,
    });
    if (response.status === 401) return revoked;
    const data = await response.json();
    if (!response.ok) return {ok:false, message:data.message || 'ПК отклонил команду.'};
    return body ? {ok:data.accepted === true} : {ok:true, state:data};
  } catch {
    return {ok:false, message:body ? 'Нет ответа ПК. Проверьте результат перед повтором.' : 'Нет связи с ПК. Проверяем подключение…'};
  } finally { clearTimeout(timer); }
}

export async function findRemoteTab(browser, address) {
  const tabs = await browser.tabs.query({url:hostPermission(address).origins[0]});
  const matches = tabs.filter(tab => parseLanAddress(tab.url)?.origin === address.origin);
  return matches.find(tab => !tab.discarded && tab.status !== 'loading')
    ?? matches.find(tab => !tab.discarded) ?? matches[0];
}

// An offline navigation becomes chrome-error:// and no longer matches the LAN permission.
// Probe the public config without credentials before opening or waking a background tab.
async function checkHost(address) {
  try {
    const response = await fetch(address.origin+'/remote/config',{
      credentials:'omit',cache:'no-store',redirect:'error',signal:AbortSignal.timeout(3000)
    });
    if (response.ok && Object.hasOwn(await response.json(),'room')) return;
  } catch { /* Wait for the next state poll. Never retry a playback command. */ }
  throw Error('Нет связи с ПК. Проверяем подключение…');
}

// Only send hashes across the extension boundary on subsequent polls.
const artwork = new Map();
let artworkOrigin;
export async function requestRemote(browser, address, command = null, canOpen = () => false, historyVersion = '') {
  if (!await browser.permissions.contains(hostPermission(address)))
    throw Error('Откройте пульт и разрешите доступ к его адресу.');
  const tab = await findRemoteTab(browser, address);
  if (!tab || tab.discarded) {
    if (command) throw Error('Вкладка пульта закрыта. Проверьте подключение.');
    await checkHost(address);
    if (canOpen()) {
      const current = await findRemoteTab(browser,address);
      if (current?.discarded) await browser.tabs.reload(current.id);
      else if (!current) await browser.tabs.create({url:address.origin+'/',active:false});
    }
    throw Error('Подключаемся к ПК…');
  }
  if (tab.status === 'loading') throw Error('Подключаемся к ПК…');
  if (artworkOrigin !== address.origin) {
    artworkOrigin = address.origin;
    artwork.clear();
  }
  const [response] = await browser.scripting.executeScript({
    target:{tabId:tab.id},world:'ISOLATED',func:requestInRemoteTab,
    args:[address.origin, command ? {...command, requestId:crypto.randomUUID()} : null, [...artwork.keys()].join(','), historyVersion]
  });
  const result = response?.result;
  if (!result?.ok) {
    const error = Error(playbackError(result?.message) || 'Нет ответа пульта.');
    error.revoked = !!result?.revoked;
    throw error;
  }
  if (!command && artworkOrigin === address.origin) {
    for (const session of result.state.media.sessions) {
      const key = session.artworkKey;
      if (!/^[a-f0-9]{64}$/i.test(key)) continue;
      if (!session.artwork) session.artwork = artwork.get(key);
      else if (typeof session.artwork === 'string' && session.artwork.length <= 350000) {
        artwork.set(key,session.artwork);
        while (artwork.size > 16) artwork.delete(artwork.keys().next().value);
      }
    }
  }
  return result.state;
}

// Only pre-dispatch work is recoverable. After executeScript starts, a missing
// response must never cause a second playback or queue edit.
async function prepareRemoteTab(browser,target) {
  let opened;
  let tab = await findRemoteTab(browser,target);
  if (!tab || tab.discarded) {
    await checkHost(target);
    tab = await findRemoteTab(browser,target);
  }
  if (!tab) {
    opened = tab = await browser.tabs.create({url:target.href,active:false});
  } else if (tab.discarded) {
    await browser.tabs.reload(tab.id);
    tab = await browser.tabs.get(tab.id);
  }
  const deadline = Date.now()+6000;
  while ((tab.status === 'loading' || tab.discarded) && Date.now() < deadline) {
    await new Promise(resolve => setTimeout(resolve,150));
    tab = await browser.tabs.get(tab.id);
  }
  return opened;
}

// Run user actions in the service worker so closing the popup cannot cancel a click.
export async function sendRemoteCommand(browser,origin,command) {
  const saved = await browser.storage.local.get(lanOriginKey);
  const target = parseLanAddress(saved[lanOriginKey]);
  if (!target || target.origin !== origin || !await browser.permissions.contains(hostPermission(target)))
    throw Error('Адрес пульта изменился. Откройте пульт снова.');
  await prepareRemoteTab(browser,target);
  await requestRemote(browser,target,command);
}

// Only the explicit "play on PC" menu action can launch without another click.
// An unpaired host still opens the form. Never retry a command after submitting it.
export async function playOnComputer(browser, input, command = 'track') {
  if (!['track','queue.add'].includes(command)) throw Error('Команда недоступна.');
  const trackUrl = parseTrack(input);
  const target = new URL(await remoteTrackTarget(browser.storage.local, trackUrl));
  let opened;
  if (await browser.permissions.contains(hostPermission(target))) {
    let player;
    try {
      opened = await prepareRemoteTab(browser,target);
      player = remotePlayer(await requestRemote(browser,target));
    }
    catch (error) {
      // A host that failed the public probe must not leave an error tab behind.
      if (!opened && !await findRemoteTab(browser,target)) throw error;
      // No command was sent. Open the pairing page below.
    }
    if (player?.tracks && !player.needsChoice) {
      await requestRemote(browser,target,{command,id:player.token,trackUrl});
      return true;
    }
  }
  if (opened) await browser.tabs.update(opened.id,{active:true});
  else await browser.tabs.create({url:target.href});
  return false;
}

export function remotePlayer(snapshot) {
  const {media,audio,permissions} = snapshot;
  const tracks = permissions?.tracks ?? snapshot.canOpenTrack;
  const library = !!(tracks && permissions?.library);
  const playing = media.sessions.filter(s => s.playing);
  const choices = playing.length ? playing : media.sessions;
  const track = media.selectedId === undefined && choices.length === 1 ? choices[0]
    : choices.find(s => s.id === media.selectedId);
  const level = track && audio.sources?.[track.id];
  const playback = permissions?.playback !== false;
  return {
    available:!!track, title:track?.title, artist:track?.artist, cover:track?.artwork,
    playing:track?.playing, duration:track?.durationSeconds, position:track?.positionSeconds,
    volume:level?.volume, muted:level?.muted, limit:audio.volumeLimit ?? 1,
    token:track?.id, choices, tracks, library, legacyLibrary:permissions?.library === undefined,
    queue:tracks ? playbackQueue(snapshot.queue) : undefined, history:library ? snapshot.history : undefined,
    needsChoice:playing.length > 1 && !track, connected:true, playback,
    capabilities:{
      play:playback && track?.canPlay, pause:playback && track?.canPause,
      previous:playback && track?.canPrevious, next:playback && track?.canNext,
      seek:playback && track?.canSeek, volume:permissions?.volume !== false && !!level,
    }
  };
}
