// @vitest-environment jsdom
import {act,cleanup,fireEvent,render,screen} from '@testing-library/react';
import {afterEach,expect,it,vi} from 'vitest';
import {PhoneRemoteApp,RemotePlayer} from './PhoneRemoteApp';
import type {RemoteState} from './client';
const state:RemoteState={media:{available:true,sessions:[{id:'player',title:'Название композиции',artist:'Исполнитель',source:'Yandex Music',playing:true,positionSeconds:30,durationSeconds:180,canPlay:true,canPause:true,canNext:true,canPrevious:true,canSeek:true}]},audio:{sources:{player:{volume:.5,muted:false}}}};
afterEach(()=>{cleanup();vi.unstubAllGlobals();localStorage.clear();});
it('receives a track from the extension and waits for confirmation on the paired LAN page',async()=>{
 const trackUrl='https://music.yandex.ru/album/1/track/2';
 history.replaceState(null,'','#'+new URLSearchParams({track:trackUrl}));
 const fetcher=vi.fn(async(path:string,_options?:RequestInit)=>new Response(path==='/api/command'?'{}':
  JSON.stringify({...state,canOpenTrack:true})));
 vi.stubGlobal('fetch',fetcher);
 localStorage.setItem('sidewidget.remote.key','test-key');
 render(<PhoneRemoteApp/>);
 const input=await screen.findByLabelText('Ссылка на трек Яндекс Музыки');
 expect(input).toHaveProperty('value',trackUrl);
 expect(location.hash).toBe('');
 expect(fetcher.mock.calls.some(([path])=>path==='/api/command')).toBe(false);
 fireEvent.click(screen.getByRole('button',{name:'Добавить в очередь'}));
 const request=fetcher.mock.calls.find(([path])=>path==='/api/command');
 expect(JSON.parse(String(request?.[1]?.body))).toMatchObject({command:'queue.add',trackUrl});
});
it('shows the tab title provided by the remote PC',()=>{
 const snapshot={...state,media:{...state.media,sessions:[{...state.media.sessions[0],source:'Chrome.test',appName:'Google Chrome',tabTitle:'Плейлист — Яндекс Музыка'}]}};
 render(<RemotePlayer state={snapshot} connected busy={false} selected="player" onSelect={vi.fn()} send={vi.fn()}/>);
 expect(screen.getByText('Google Chrome — Плейлист — Яндекс Музыка')).toBeTruthy();
 expect(screen.getByRole('heading',{name:state.media.sessions[0].title})).toBeTruthy();
});
it('keeps the player when Windows replaces its session during the next track',async()=>{
 const previous={...state.media.sessions[0],source:'ru.yandex.desktop.music',appName:'Яндекс Музыка'};
 const next={...previous,id:'new-session',title:'Следующая песня'};
 const other={...previous,id:'other',source:'Another App',appName:'Другой проигрыватель',title:'Другой плеер',playing:false};
 let sessions=[previous,other];
 const fetcher=vi.fn(async(path:string)=>{
  if(path==='/api/command'){sessions=[other,next];return new Response('{}');}
  return new Response(JSON.stringify({...state,media:{...state.media,sessions}}));
 });
 vi.stubGlobal('fetch',fetcher);
 localStorage.setItem('sidewidget.remote.key','test-key');
 render(<PhoneRemoteApp/>);
 await screen.findByRole('heading',{name:previous.title});
 fireEvent.click(screen.getByRole('button',{name:'Следующая композиция'}));
 await screen.findByRole('heading',{name:next.title});
 expect(screen.getByRole('combobox',{name:'Проигрыватель'})).toHaveProperty('value',next.id);
 expect(screen.getByRole('option',{name:'Яндекс Музыка — Следующая песня'})).toBeTruthy();
});
it('follows a lone active source and keeps the choice across polls with several playing',async()=>{
 const native={...state.media.sessions[0],source:'ru.yandex.desktop.music',title:'Трек приложения'};
 const browser={...native,id:'browser',source:'Chrome',title:'Трек браузера'};
 let sessions=[native,{...browser,playing:false}];
 vi.stubGlobal('fetch',vi.fn(async()=>new Response(JSON.stringify({...state,media:{...state.media,sessions}}))));
 localStorage.setItem('sidewidget.remote.key','test-key');
 render(<PhoneRemoteApp/>);
 await screen.findByRole('heading',{name:native.title});
 sessions=[{...native,playing:false},browser];
 await act(async()=>fireEvent(window,new Event('online')));
 await screen.findByRole('heading',{name:browser.title});
 sessions=[native,browser];
 await act(async()=>fireEvent(window,new Event('online')));
 await screen.findByRole('heading',{name:'Выберите проигрыватель'});
 fireEvent.change(screen.getByRole('combobox',{name:'Проигрыватель'}),{target:{value:'browser'}});
 sessions=[native,{...browser,title:'Новая песня в браузере'}];
 await act(async()=>fireEvent(window,new Event('online')));
 await screen.findByRole('heading',{name:'Новая песня в браузере'});
 sessions=[native,{...browser,playing:false}];
 await act(async()=>fireEvent(window,new Event('online')));
 await screen.findByRole('heading',{name:native.title});
});
it('offers a track link to an allowed home remote without a music session',()=>{
 const send=vi.fn();
 const snapshot:RemoteState={...state,media:{...state.media,sessions:[]},canOpenTrack:true};
 render(<RemotePlayer state={snapshot} connected busy={false} selected="" onSelect={vi.fn()} send={send}/>);
 const trackUrl='https://music.yandex.ru/album/1/track/2';
 fireEvent.change(screen.getByLabelText('Ссылка на трек Яндекс Музыки'),{target:{value:trackUrl}});
 const add=screen.getByRole('button',{name:'Добавить в очередь'});
 expect(add.querySelector('svg')).toBeTruthy();
 fireEvent.click(add);
 expect(send).toHaveBeenCalledWith({command:'queue.add',trackUrl});
});
it('sends the selected browser session with the track link',()=>{
 const send=vi.fn();
 const snapshot:RemoteState={...state,canOpenTrack:true,
  media:{...state.media,sessions:[{...state.media.sessions[0],source:'Chrome',appName:'Google Chrome'}]}};
 render(<RemotePlayer state={snapshot} connected busy={false} selected="player" onSelect={vi.fn()} send={send}/>);
 const trackUrl='https://music.yandex.ru/album/1/track/2';
 fireEvent.change(screen.getByLabelText('Ссылка на трек Яндекс Музыки'),{target:{value:trackUrl}});
 fireEvent.click(screen.getByRole('button',{name:'Добавить в очередь'}));
 expect(send).toHaveBeenCalledWith({command:'queue.add',id:'player',trackUrl});
});
it('lists upcoming tracks and sends play now for the chosen item',()=>{
 const send=vi.fn();
 const snapshot:RemoteState={...state,canOpenTrack:true,queue:{tracks:[
  {id:'first',url:'https://music.yandex.ru/track/1',title:'Первая песня'},
  {id:'second',url:'https://music.yandex.ru/track/2',title:'Вторая песня'},
 ]}};
 render(<RemotePlayer state={snapshot} connected busy={false} selected="player" onSelect={vi.fn()} send={send}/>);
 expect(screen.getAllByRole('listitem').map(item=>item.textContent)).toEqual(['Первая песня','Вторая песня']);
 const play=screen.getByRole('button',{name:'Включить сейчас: Вторая песня'});
 expect(play.querySelector('svg')).toBeTruthy();
 fireEvent.click(play);
 expect(send).toHaveBeenCalledWith({command:'queue.play',id:'player',queueId:'second'});
});
it('sends the last selected player with Play now during a gap without sessions',async()=>{
 const player={...state.media.sessions[0],source:'Vivaldi.test',appName:'Vivaldi'};
 let sessions=[player];
 const queue={tracks:[{id:'first',url:'https://music.yandex.ru/track/1',title:'Трек в очереди'}]};
 const fetcher=vi.fn(async(path:string,_options?:RequestInit)=>new Response(path==='/api/command'?'{}':
  JSON.stringify({...state,canOpenTrack:true,queue,media:{...state.media,sessions}})));
 vi.stubGlobal('fetch',fetcher);
 localStorage.setItem('sidewidget.remote.key','test-key');
 render(<PhoneRemoteApp/>);
 await screen.findByRole('heading',{name:player.title});
 sessions=[];
 await act(async()=>fireEvent(window,new Event('online')));
 await screen.findByRole('heading',{name:'Сейчас ничего не играет'});
 fireEvent.click(screen.getByRole('button',{name:'Включить сейчас: Трек в очереди'}));
 const request=fetcher.mock.calls.find(([path])=>path==='/api/command');
 expect(JSON.parse(String(request?.[1]?.body))).toMatchObject({command:'queue.play',id:player.id,queueId:'first'});
});
it('disables every music and volume control when disconnected',()=>{
 render(<RemotePlayer state={state} connected={false} busy={false} selected="player" onSelect={vi.fn()} send={vi.fn()}/>);
 for(const control of [...screen.getAllByRole('button'),...screen.getAllByRole('slider')])expect((control as HTMLButtonElement).disabled).toBe(true);
 expect(screen.getByText('Последнее полученное состояние')).toBeTruthy();
});
it('keeps the tapped seek position while the PC is still reporting the old one',async()=>{
 let positionSeconds=30;
 let acknowledge!:()=>void;
 const pending=new Promise<void>(resolve=>{acknowledge=resolve;});
 const fetcher=vi.fn(async(path:string)=>{
  if(path==='/api/command'){await pending;return new Response('{}');}
  return new Response(JSON.stringify({...state,media:{...state.media,sessions:[{...state.media.sessions[0],positionSeconds}]}}));
 });
 vi.stubGlobal('fetch',fetcher);
 localStorage.setItem('sidewidget.remote.key','test-key');
 render(<PhoneRemoteApp/>);
 const slider=await screen.findByRole('slider',{name:'Позиция воспроизведения'});
 fireEvent.pointerDown(slider);
 fireEvent.change(slider,{target:{value:'120'}});
 fireEvent.pointerUp(slider);
 expect(slider).toHaveProperty('value','120');
 positionSeconds=32;
 await act(async()=>fireEvent(window,new Event('online')));
 expect(slider).toHaveProperty('value','120');
 await act(async()=>acknowledge());
 expect(slider).toHaveProperty('value','120');
 positionSeconds=121;
 await act(async()=>fireEvent(window,new Event('online')));
 expect(slider).toHaveProperty('value','121');
});
it('sends next to the explicit selected session and respects capabilities',()=>{
 const send=vi.fn();render(<RemotePlayer state={{...state,media:{...state.media,sessions:[{...state.media.sessions[0],canPrevious:false}]}}} connected busy={false} selected="player" onSelect={vi.fn()} send={send}/>);
 expect((screen.getByRole('button',{name:'Предыдущая композиция'}) as HTMLButtonElement).disabled).toBe(true);
 fireEvent.click(screen.getByRole('button',{name:'Следующая композиция'}));expect(send).toHaveBeenCalledWith({command:'next',id:'player'});
});
it('requires explicit selection when the previous session has closed',()=>{
 const send=vi.fn();render(<RemotePlayer state={state} connected busy={false} selected="closed-player" onSelect={vi.fn()} send={send}/>);
 expect(screen.getByRole('combobox',{name:'Проигрыватель'})).toBeTruthy();
 expect((screen.getByRole('button',{name:'Воспроизвести'}) as HTMLButtonElement).disabled).toBe(true);
});
it('commits volume once and cancels an interrupted drag',async()=>{
 const send=vi.fn();render(<RemotePlayer state={state} connected busy={false} selected="player" onSelect={vi.fn()} send={send}/>);
 const slider=screen.getByRole('slider',{name:'Громкость: Yandex Music'});
 fireEvent.pointerDown(slider);fireEvent.change(slider,{target:{value:'0.7'}});expect(send).not.toHaveBeenCalled();
 await act(async()=>fireEvent.pointerUp(slider));expect(send).toHaveBeenCalledTimes(1);expect(send).toHaveBeenLastCalledWith({command:'volume',id:'player',volume:.7});
 fireEvent.pointerDown(slider);fireEvent.change(slider,{target:{value:'0.9'}});fireEvent.pointerCancel(slider);fireEvent.blur(slider);expect(send).toHaveBeenCalledTimes(1);
});
it.each([[null,'1'],[.65,'0.65']])('uses the correct volume range when the server sends %s',async(limit,max)=>{
 const send=vi.fn();
 const snapshot:RemoteState=JSON.parse(JSON.stringify({...state,audio:{...state.audio,volumeLimit:limit}}));
 render(<RemotePlayer state={snapshot} connected busy={false} selected="player" onSelect={vi.fn()} send={send}/>);
 const slider=screen.getByRole<HTMLInputElement>('slider',{name:'Громкость: Yandex Music'});
 expect(slider.value).toBe('0.5');
 expect(slider.max).toBe(max);
 fireEvent.pointerDown(slider);
 fireEvent.change(slider,{target:{value:'0.35'}});
 await act(async()=>fireEvent.pointerUp(slider));
 expect(send).toHaveBeenCalledWith({command:'volume',id:'player',volume:.35});
});
