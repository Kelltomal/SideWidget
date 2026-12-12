(() => {
  const key = Symbol.for('sidewidget.player.v1');
  if (globalThis[key]) return;

  // Яндекс Музыка использует в том числе Audio, не добавленные в DOM.
  const recent = new Set();
  const handlers = new Map();
  const minimumTrackDuration = 1;
  const session = navigator.mediaSession;
  const page = crypto.randomUUID();
  let volume;
  let muted;
  let lastMedia;
  let lastSource;
  let lastMetadata;
  let revision = 0;

  function remember(element) {
    if (!(element instanceof HTMLMediaElement) || element.tagName === 'VIDEO') return;
    if (volume !== undefined) element.volume = volume;
    if (muted !== undefined) element.muted = muted;
    recent.delete(element);
    recent.add(element);
    if (recent.size > 12) recent.delete(recent.values().next().value);
  }
  const play = HTMLMediaElement.prototype.play;
  HTMLMediaElement.prototype.play = function (...args) {
    remember(this);
    return play.apply(this, args);
  };
  document.addEventListener('play', event => remember(event.target), true);

  if (session?.setActionHandler) {
    const setHandler = session.setActionHandler.bind(session);
    session.setActionHandler = (action, callback) => {
      setHandler(action, callback);
      if (callback) handlers.set(action, callback);
      else handlers.delete(action);
    };
  }

  function currentMedia() {
    // Ignore the short clip Yandex Music plays while setting up audio.
    const elements = [...new Set([...document.querySelectorAll('audio'), ...recent])]
      .reverse()
      .filter(({ duration }) => !Number.isFinite(duration) || duration <= 0 || duration >= minimumTrackDuration);
    return elements.find(element => !element.paused && !element.ended && element.currentSrc)
      ?? elements.find(element => element.currentSrc && element.readyState > 0);
  }

  function coverUrl(artwork) {
    for (const item of [...artwork ?? []].reverse()) {
      try {
        const url = new URL(item.src, location.href);
        if (url.protocol === 'https:' && !url.username && !url.password) return url.href;
      } catch {}
    }
    return '';
  }

  const labels = {
    play: /^(слушать|воспроизвести|воспроизведение|play)(?:\s|$)/i,
    pause: /^(пауза|приостановить|приостановка|pause)(?:\s|$)/i,
    nexttrack: /^(следующ|next)/i,
    previoustrack: /^(предыдущ|previous)/i,
  };

  function playerButton(action, selector = '[class*="PlayerBar"] button') {
    return [...document.querySelectorAll(selector)].find(button =>
      !button.disabled && button.getClientRects().length &&
      labels[action]?.test((button.getAttribute('aria-label') || button.title || button.textContent || '').trim()));
  }

  function trackPlayButton() {
    return playerButton('play', '[class*="TrackModalControls_controlsContainer__"] button');
  }

  // The page can be showing a different album or track. Trust only a matching
  // link inside the player, never the address bar or the underlying audio URL.
  function playingTrackUrl(title) {
    if (!title) return;
    const matches = new Set();
    for (const link of document.querySelectorAll('[class*="PlayerBar"] a[href*="/track/"]')) {
      const label = (link.textContent || link.title || '').trim();
      if (label.toLowerCase() !== title.trim().toLowerCase()) continue;
      try {
        const url = new URL(link.href, location.href);
        if (url.origin === 'https://music.yandex.ru' && !url.username && !url.password &&
            /^\/(?:album\/\d{1,20}\/)?track\/\d{1,20}\/?$/.test(url.pathname))
          matches.add(url.origin + url.pathname.replace(/\/$/, ''));
      } catch {}
    }
    if (matches.size === 1) return [...matches][0];
  }

  function snapshot() {
    const media = currentMedia();
    const meta = session?.metadata;
    const metadata = [meta?.title, meta?.artist, meta?.album].join('\0');
    if (media !== lastMedia || media?.currentSrc !== lastSource || metadata !== lastMetadata) {
      lastMedia = media;
      lastSource = media?.currentSrc;
      lastMetadata = metadata;
      revision++;
    }
    const duration = media?.readyState > 0 && Number.isFinite(media.duration) && media.duration >= minimumTrackDuration
      ? media.duration : null;
    const seekable = Boolean(duration && (handlers.has('seekto') || media.seekable?.length));
    const state = {
      token: page + ':' + revision,
      title: meta?.title?.slice(0, 240) || '',
      trackUrl: playingTrackUrl(meta?.title),
      artist: meta?.artist?.slice(0, 240) || '',
      cover: coverUrl(meta?.artwork),
      playing: Boolean(media && !media.paused && !media.ended || session?.playbackState === 'playing'),
      position: duration !== null && Number.isFinite(media.currentTime) ? media.currentTime : null,
      duration,
      rate: media?.playbackRate ?? 1,
      volume: media?.volume ?? null,
      muted: media?.muted ?? false,
      capabilities: {
        play: Boolean(media || handlers.has('play') || playerButton('play') || trackPlayButton()),
        pause: Boolean(media || handlers.has('pause') || playerButton('pause')),
        next: handlers.has('nexttrack') || Boolean(playerButton('nexttrack')),
        previous: handlers.has('previoustrack') || Boolean(playerButton('previoustrack')),
        seek: seekable,
        volume: Boolean(media),
      },
    };
    return { media, state };
  }

  const movement = { play: 'play', pause: 'pause', next: 'nexttrack', previous: 'previoustrack' };
  async function request(action, value, token) {
    if (action === 'track-playing') {
      const media = currentMedia();
      return Boolean(media && !media.paused && !media.ended && media.readyState >= 2);
    }
    const { media, state } = snapshot();
    if (action === 'state') return state;
    if (token !== state.token) throw Error('Трек сменился. Повторите действие для нового трека.');
    if (!Object.hasOwn(state.capabilities, action === 'mute' ? 'volume' : action) ||
        !state.capabilities[action === 'mute' ? 'volume' : action]) throw Error('Это действие пока недоступно.');
    if (action === 'volume') {
      if (!Number.isFinite(value) || value < 0 || value > 1) throw Error('Укажите громкость от 0 до 100%.');
      volume = value;
      media.volume = value;
    } else if (action === 'mute') {
      if (typeof value !== 'boolean') throw Error('Не удалось изменить звук.');
      muted = value;
      media.muted = value;
    } else if (action === 'seek') {
      if (!Number.isFinite(value) || value < 0 || value > state.duration) throw Error('Позиция вне трека.');
      const seek = handlers.get('seekto');
      if (seek) await seek({ action: 'seekto', seekTime: value });
      else media.currentTime = value;
    } else {
      const type = movement[action];
      const track = action === 'play' && trackPlayButton();
      const handler = handlers.get(type);
      const button = playerButton(type);
      if (track) track.click();
      else if (handler) await handler({ action: type });
      else if (button) button.click();
      else if (action === 'play') await media.play();
      else if (action === 'pause') media.pause();
      else throw Error('Кнопка переключения сейчас недоступна.');
    }
    if (action === 'play') {
      const deadline = Date.now() + 5000;
      do {
        const { state } = snapshot();
        if (state.playing) return state;
        await new Promise(resolve => setTimeout(resolve, 200));
      } while (Date.now() < deadline);
      throw Error('Яндекс Музыка не подтвердила запуск. Проверьте вход и разрешение автовоспроизведения.');
    }
    return snapshot().state;
  }

  Object.defineProperty(globalThis, key, { value: request });
})();
