const element = id => document.getElementById(id);
const svg = 'http://www.w3.org/2000/svg';
const time = new Intl.DateTimeFormat('ru-RU',{day:'numeric',month:'short',hour:'2-digit',minute:'2-digit'});

function nameOf(track) {
  return track.title?.trim() || 'Трек ' + track.url.split('/').at(-1);
}

function line(parent, tag, text) {
  const part = document.createElement(tag);
  part.textContent = text;
  parent.append(part);
  return part;
}

function details(entry) {
  const date = new Date(entry.updated);
  return [entry.sent && 'Прислали',entry.played && 'Играли',!entry.sent && !entry.played && 'Добавлен',
    Number.isFinite(date.getTime()) && time.format(date)].filter(Boolean).join(' · ');
}

function tool(icon, label, action) {
  const button = document.createElement(action ? 'button' : 'a');
  if (action) {
    button.type = 'button';
    button.addEventListener('click',action);
  }
  button.dataset.action = icon;
  button.title = label;
  button.setAttribute('aria-label',label);
  const image = document.createElementNS(svg,'svg');
  image.setAttribute('aria-hidden','true');
  const use = document.createElementNS(svg,'use');
  use.setAttribute('href','#'+icon);
  image.append(use);
  button.append(image);
  return button;
}

// The popup only holds a history response while the user is looking at it.
// Polls with the same revision keep the user's scroll position, selection and keyboard focus.
export function createLibrary({act,refresh,render}) {
  const tabs = element('library-tabs');
  const queueTab = element('show-queue');
  const historyTab = element('show-history');
  const list = element('tracks');
  const search = element('history-search');
  const filter = element('history-filter');
  const panel = element('queue');
  let history = false;
  let cache;
  let version;
  let state = {};
  let working = false;
  let remote = false;

  function reset(reconnecting = false) {
    cache = undefined;
    version = undefined;
    if (!reconnecting) {
      history = false;
      search.value = '';
      filter.value = 'all';
    }
    element('queue-error').textContent = '';
    element('tracks-empty').textContent = '';
    element('queue-count').textContent = '0';
    list.replaceChildren();
    list.scrollTop = 0;
  }
  function show(next) {
    if (history === next || working || !state.library) return;
    history = next;
    cache = undefined;
    list.scrollTop = 0;
    render();
    void refresh();
  }
  queueTab.addEventListener('click',()=>show(false));
  historyTab.addEventListener('click',()=>show(true));
  for (const field of [search,filter]) field.addEventListener(field===search?'input':'change',()=>{
    list.scrollTop = 0;
    draw();
  });

  function send(command) {
    const target = remote && state.token ? {id:state.token} : {};
    const edit = ['queue.move','queue.remove'].includes(command.command);
    void act(edit ? command : {...command,...target});
  }

  function build(entry,index,tracks) {
    const item = document.createElement('li');
    item.dataset.id = entry.id;
    const name = nameOf(entry);
    const info = document.createElement('div');
    info.className = 'item-info';
    info.title = [name,entry.artist].filter(Boolean).join(' — ');
    const controls = document.createElement('div');
    controls.className = 'item-tools';
    item.append(info,controls);
    line(info,'strong',name);
    const play = 'Включить сейчас: '+name;
    if (history) {
      if (entry.artist) line(info,'span',entry.artist);
      line(info,'small',details(entry));
      if (entry.url) {
        controls.append(tool('add','Добавить в очередь — '+name,()=>send({command:'queue.add',trackUrl:entry.url})),
          tool('play',play,()=>send({command:'track',trackUrl:entry.url})));
      } else {
        const link = tool('search','Найти в Яндекс Музыке — '+name);
        link.href = 'https://music.yandex.ru/search?'+new URLSearchParams({text:[entry.artist,name].filter(Boolean).join(' ')});
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        controls.append(link);
      }
    } else {
      const queueId = entry.id;
      const move = beforeId => send({command:'queue.move',queueId,...(beforeId ? {beforeId} : {})});
      item.dataset.number = index+1;
      item.dataset.failed = state.queue.errorId === queueId;
      if (state.queue.startingId === queueId) line(info,'small','Запускаем…');
      if (state.library) {
        const up = tool('up','Выше: '+name,()=>move(tracks[index-1].id));
        const down = tool('down','Ниже: '+name,()=>move(tracks[index+2]?.id));
        if (!index) up.dataset.limit = 'true';
        if (index === tracks.length-1) down.dataset.limit = 'true';
        controls.append(up,down);
      }
      controls.append(tool('play',play,()=>send({command:'queue.play',queueId})));
      if (state.library) controls.append(tool('remove','Убрать из очереди — '+name,()=>send({command:'queue.remove',queueId})));
    }
    return item;
  }

  function draw() {
    if (!state.queue) return;
    const queue = state.queue;
    const query = search.value.trim().toLocaleLowerCase();
    const next = history ? JSON.stringify(['history',cache?.version,filter.value,query])
      : JSON.stringify(['queue',state.library,queue]);
    if (version !== next) {
      version = next;
      const focus = list.contains(document.activeElement) ? document.activeElement : null;
      const id = focus?.closest('li')?.dataset.id;
      const scroll = list.scrollTop;
      const tracks = history ? (cache?.entries ?? []).filter(entry =>
        (filter.value === 'all' || entry[filter.value]) &&
        (!query || [nameOf(entry),entry.artist,entry.url].join(' ').toLocaleLowerCase().includes(query))) : queue.tracks;
      list.dataset.history = history;
      list.replaceChildren(...tracks.map((entry,index)=>build(entry,index,tracks)));
      list.scrollTop = scroll;
      if (id) {
        const item = Array.from(list.children).find(row=>row.dataset.id===id);
        item?.querySelector('[data-action="'+focus.dataset.action+'"]')?.focus({preventScroll:true});
      }
      const empty = element('tracks-empty');
      empty.hidden = tracks.length>0;
      empty.textContent = tracks.length ? '' : !history ? 'Очередь пуста' : !cache ? 'Загружаем…'
        : cache.entries.length ? 'Ничего не найдено. Попробуйте другое имя.' : 'История пока пуста';
      element('queue-error').textContent = history ? '' : queue.error || '';
      element('queue-error').hidden = history || !queue.error;
    }
    for (const button of list.querySelectorAll('button')) {
      const action = button.dataset.action;
      const player = action==='play' || action==='add';
      const disabled = !!(working || button.dataset.limit || (player && state.needsChoice) ||
        (action==='play' && queue.startingId) || (!history && button.closest('li').dataset.id === queue.startingId));
      if (button.disabled !== disabled) button.disabled = disabled;
    }
  }

  return {
    reset,
    get historyVersion() { return history ? cache?.version ?? '*' : ''; },
    get showingHistory() { return history; },
    receive(snapshot) {
      if (!snapshot.library || !snapshot.queue) {
        if (history || cache) reset();
      } else if (history) {
        const next = snapshot.history;
        if (Array.isArray(next?.entries)) cache = next;
        else if (next?.version !== cache?.version) cache = undefined;
      }
    },
    update(next,busy,lan) {
      state = next;
      working = busy;
      remote = lan;
      tabs.hidden = panel.hidden = !state.queue;
      if (!state.queue) {
        if (version !== undefined) reset();
        return;
      }
      historyTab.hidden = !state.library;
      const hint = element('library-hint');
      hint.hidden = !!state.library;
      if (!hint.hidden) hint.textContent = state.legacyLibrary ? 'Для истории и управления очередью обновите SideWidget на ПК.'
        : 'Для изменения порядка и просмотра истории нужно разрешение владельца ПК.';
      historyTab.disabled = queueTab.disabled = working;
      queueTab.setAttribute('aria-pressed',String(!history));
      historyTab.setAttribute('aria-pressed',String(history));
      queueTab.querySelector('span').textContent = remote ? 'Очередь' : 'Очередь ПК';
      historyTab.querySelector('span').textContent = remote ? 'История' : 'История ПК';
      panel.setAttribute('aria-label',history ? 'История на ПК' : 'Очередь на ПК');
      element('queue-count').textContent = state.queue.tracks.length;
      element('filters').hidden = !history;
      draw();
    }
  };
}
