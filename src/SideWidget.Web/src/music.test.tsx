// @vitest-environment jsdom
import {act,cleanup,fireEvent,render,screen} from '@testing-library/react';
import {afterEach,expect,it,vi} from 'vitest';
import {Music} from './WindowsPanels';
import {invoke} from './ui';
import type {MediaState} from './types';

vi.mock('./ui',async original=>({...await original<typeof import('./ui')>(),invoke:vi.fn(),nativeAvailable:true}));
HTMLDialogElement.prototype.showModal??=function(){this.open=true;};
HTMLDialogElement.prototype.close??=function(){this.open=false;};
const media:MediaState={available:true,sessions:[{id:'player',title:'Трек',artist:'Исполнитель',source:'Player',appName:'VLC',playing:true,positionSeconds:12,durationSeconds:180,canPlay:true,canPause:true,canPrevious:true,canNext:true,canSeek:true}]};
const recorded={title:'Трек',artist:'Исполнитель',durationSeconds:180,levels:Array.from({length:480},(_,index)=>index<32?.4:0)};
afterEach(()=>{cleanup();vi.resetAllMocks();localStorage.clear();});
async function show(value=media){vi.mocked(invoke).mockImplementation(async action=>action==='media.get'?value:action==='audio.get'?{available:true,volume:.5,muted:false,devices:[],sessions:[]}:undefined as never);await act(async()=>render(<Music expanded openAudio={vi.fn()}/>));}
it('does not mask a shared player choice with a previously pinned, paused session',async()=>{
 localStorage.setItem('sidewidget.media.selected','paused');
 const sessions=[media.sessions[0],{...media.sessions[0],id:'other',title:'Другой трек'},{...media.sessions[0],id:'paused',playing:false}];
 vi.mocked(invoke).mockImplementation(async(action,params)=>{
  if(action==='media.get'||action==='media.select')
   return {...media,sessions,selectedId:action==='media.select'?(params as {id:string}).id:'other'} as never;
  if(action==='audio.get')return {available:true,devices:[],sessions:[]} as never;
  return undefined as never;
 });
 await act(async()=>render(<Music expanded openAudio={vi.fn()}/>));
 const picker=screen.getByRole('combobox',{name:'Проигрыватель'});
 expect(picker).toHaveProperty('value','other');
 await act(async()=>fireEvent.change(picker,{target:{value:'player'}}));
 expect(invoke).toHaveBeenCalledWith('media.select',{id:'player'});
 expect(picker).toHaveProperty('value','player');
});
it('offers a shared choice instead of controlling the first of several active sources',async()=>{
 const sessions=[media.sessions[0],{...media.sessions[0],id:'other',title:'Другой трек'}];
 vi.mocked(invoke).mockImplementation(async(action,params)=>{
  if(action==='media.get'||action==='media.select')
   return {...media,sessions,selectedId:action==='media.select'?(params as {id:string}).id:null} as never;
  if(action==='audio.get')return {available:true,devices:[],sessions:[]} as never;
  return undefined as never;
 });
 await act(async()=>render(<Music expanded openAudio={vi.fn()}/>));
 expect(screen.queryByRole('button',{name:'Пауза'})).toBeNull();
 const picker=screen.getByRole('combobox',{name:'Проигрыватель'});
 expect(picker).toHaveProperty('value','');
 await act(async()=>fireEvent.change(picker,{target:{value:'player'}}));
 expect(invoke).toHaveBeenCalledWith('media.select',{id:'player'});
 expect(screen.getByRole('button',{name:'Пауза'})).toBeTruthy();
});
it('keeps elapsed time and duration visible when home cannot seek',async()=>{
 vi.mocked(invoke).mockImplementation(async action=>action==='media.get'
  ?{...media,sessions:[{...media.sessions[0],canSeek:false}]}
  :{available:true,volume:.5,muted:false,devices:[],sessions:[]} as never);
 await act(async()=>render(<Music home expanded openAudio={vi.fn()}/>));
 expect(screen.getByText('0:12')).toBeTruthy();
 expect(screen.getByText('3:00')).toBeTruthy();
 expect(screen.getByRole('slider',{name:'Позиция воспроизведения'})).toHaveProperty('disabled',true);
});
it('changes only the selected app volume on input and switches targets with the player',async()=>{
 vi.mocked(invoke).mockImplementation(async(action,params)=>{
  const {id,volume}=params as {id?:string;volume?:number} ?? {};
  if(action==='media.get')return {...media,sessions:[...media.sessions,{...media.sessions[0],id:'other',title:'Другой трек'}]} as never;
  if(action==='media.volume')return {level:{volume:volume??(id==='other'?.2:.5),muted:false}} as never;
  return {available:true,volume:.9,muted:false,devices:[],sessions:[]} as never;
 });
 await act(async()=>render(<Music home expanded openAudio={vi.fn()}/>));
 const volume=screen.getByRole('slider',{name:'Громкость источника'});
 await act(async()=>fireEvent.change(volume,{target:{value:'0.3'}}));
 expect(invoke).toHaveBeenCalledWith('media.volume',{id:'player',volume:.3});
 await act(async()=>fireEvent.keyUp(volume,{key:'ArrowLeft'}));
 expect(screen.getByText('30%')).toBeTruthy();
 fireEvent.click(screen.getByRole('button',{name:'Устройство вывода'}));
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'VLC: Другой трек'})));
 expect(invoke).toHaveBeenCalledWith('media.waveform.select',{id:'other'});
 const other=screen.getByRole('slider',{name:'Громкость источника'});
 expect(other).toHaveProperty('value','0.2');
 await act(async()=>fireEvent.change(other,{target:{value:'0.4'}}));
 expect(invoke).toHaveBeenCalledWith('media.volume',{id:'other',volume:.4});
 expect(invoke).not.toHaveBeenCalledWith('audio.set',expect.anything());
});
it('disables source volume if the audio session is missing and omits it without a player',async()=>{
 vi.mocked(invoke).mockImplementation(async(action)=>action==='media.get'?media:action==='media.volume'?{level:null}:{available:true,volume:.9,devices:[],sessions:[]} as never);
 await act(async()=>render(<Music home expanded openAudio={vi.fn()}/>));
 expect(screen.getByRole('slider',{name:'Громкость источника'})).toHaveProperty('disabled',true);
 expect(screen.getByRole('button',{name:'Устройство вывода'})).toBeTruthy();
 cleanup();
 vi.mocked(invoke).mockImplementation(async(action)=>action==='media.get'?{...media,sessions:[]}:{available:true,volume:.9,devices:[],sessions:[]} as never);
 await act(async()=>render(<Music home expanded openAudio={vi.fn()}/>));
 expect(screen.queryByRole('slider',{name:/Громкость/})).toBeNull();
});
it('keeps one music layout with timing and no expand or collapse actions',async()=>{
 await show();
 expect(screen.queryByRole('button',{name:/Раскрыть|Свернуть/})).toBeNull();
 expect(screen.getByRole('slider',{name:/Позиция воспроизведения/})).toBeTruthy();
 expect(screen.getByRole('button',{name:'Копировать исполнителя и название трека'})).toBeTruthy();
 expect(Array.from(document.querySelectorAll('.music-controls button')).map(button=>button.getAttribute('aria-label'))).toEqual(['Предыдущая композиция','Пауза','Следующая композиция']);
});
it('draws the track waveform only from the selected media session',async()=>{
 const systemFrame={available:true,bands:Array(32).fill(.8),rms:.5,sequence:1};
 vi.mocked(invoke).mockImplementation(async(action)=>{
  if(action==='media.get')return {...media,sessions:[{...media.sessions[0],id:'paused',title:'Прошлый трек',source:'Not.A.Friendly.Id',appName:null,playing:false},media.sessions[0]]} as never;
  if(action==='audio.get')return {available:true,devices:[],sessions:[]} as never;
  if(action==='visualizer.get')return systemFrame as never;
  if(action==='media.waveform')return recorded as never;
  return undefined as never;
 });
 await act(async()=>render(<Music expanded openAudio={vi.fn()}/>));
 expect(invoke).toHaveBeenCalledWith('media.waveform',{id:'player'});
 expect(invoke).not.toHaveBeenCalledWith('visualizer.get');
 expect(screen.getByRole('combobox',{name:'Проигрыватель'})).toHaveProperty('value','player');
 expect(screen.getByRole('combobox',{name:'Проигрыватель'}).title).toBe('VLC: Трек');
 expect(screen.getByRole('option',{name:'VLC: Трек'})).toBeTruthy();
 expect(screen.getByRole('option',{name:'Проигрыватель: Прошлый трек'})).toBeTruthy();
 expect(screen.queryByText(/Not.A.Friendly.Id/)).toBeNull();
 expect(document.querySelector('.track-waveform path')?.getAttribute('d')).toBe('M0 12 H48');
 expect(document.querySelector('.track-waveform-history')?.getAttribute('d')?.match(/M/g)).toHaveLength(32);
});
it('draws the complete native history on reopening without polling while collapsed',async()=>{
 vi.mocked(invoke).mockImplementation(async action=>action==='media.get'?media as never:action==='media.waveform'?recorded as never:undefined as never);
 const openAudio=vi.fn();
 const view=render(<Music expanded={false} openAudio={openAudio}/>);
 await screen.findByRole('slider',{name:/Позиция воспроизведения/});
 expect(invoke).not.toHaveBeenCalledWith('media.waveform',expect.anything());
 await act(async()=>view.rerender(<Music expanded openAudio={openAudio}/>));
 expect(invoke).toHaveBeenCalledWith('media.waveform',{id:'player'});
 expect(invoke).not.toHaveBeenCalledWith('visualizer.get');
 expect(document.querySelector('.track-waveform-history')?.getAttribute('d')?.match(/M/g)).toHaveLength(32);
});
it('copies artist and title directly from the ordinary music card',async()=>{
 await show();
 expect(invoke).not.toHaveBeenCalledWith('clipboard.text',expect.anything());
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Копировать исполнителя и название трека'})));
 expect(invoke).toHaveBeenCalledWith('clipboard.text',{text:'Исполнитель — Трек'});
 expect(screen.getByRole('status').textContent).toBe('Скопировано');
 expect(screen.getByRole('slider',{name:/Позиция воспроизведения/})).toBeTruthy();
});
it('does not copy a source name as the artist and reports clipboard failures',async()=>{
 await show({...media,sessions:[{...media.sessions[0],artist:''}]});
 vi.mocked(invoke).mockRejectedValueOnce(new Error('Буфер обмена недоступен'));
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Копировать исполнителя и название трека'})));
 expect(invoke).toHaveBeenCalledWith('clipboard.text',{text:'Трек'});
 expect(screen.getByRole('alert').textContent).toBe('Буфер обмена недоступен');
 expect(screen.queryByRole('status')).toBeNull();
});
it('shows an empty player without copying placeholder text',async()=>{
 await show({available:true,sessions:[]});
 expect(screen.getByText('Сейчас ничего не играет')).toBeTruthy();
 expect(screen.queryByRole('button',{name:'Копировать исполнителя и название трека'})).toBeNull();
 expect(screen.getByRole('region',{name:'Музыка'}).querySelector('.music-cover')).toBeNull();
 expect(screen.queryByText('Пульт на телефоне')).toBeNull();
 expect(screen.getByRole('button',{name:'Все настройки звука'})).toBeTruthy();
});


it('commits the vertical master volume and edits an app inside the mixer menu',async()=>{
 let audio={available:true,volume:.12,muted:false,devices:[],sessions:[{id:'browser',name:'Браузер',volume:.4,muted:false}]};
 vi.mocked(invoke).mockImplementation(async(action,params)=>{
  if(action==='media.get')return media as never;
  if(action==='audio.set'){
   const change=params as {sessionId?:string;volume?:number;muted?:boolean};
   if(change.sessionId)audio={...audio,sessions:audio.sessions.map(item=>item.id===change.sessionId?{...item,...change}:item)};
   else audio={...audio,...change};
  }
  return audio as never;
 });
 await act(async()=>render(<Music expanded openAudio={vi.fn()}/>));
 const master=screen.getByRole('slider',{name:/Общая громкость/});
 expect(master.getAttribute('aria-orientation')).toBe('vertical');
 fireEvent.change(master,{target:{value:'0.3'}});
 expect(invoke).not.toHaveBeenCalledWith('audio.set',expect.anything());
 await act(async()=>fireEvent.keyUp(master,{key:'ArrowUp'}));
 expect(invoke).toHaveBeenCalledWith('audio.set',{volume:.3});
 fireEvent.click(screen.getByRole('button',{name:'Микшер приложений'}));
 const app=screen.getByRole('slider',{name:/Громкость: Браузер/});
 expect(app.getAttribute('aria-orientation')).toBe('vertical');
 await act(async()=>fireEvent.change(app,{target:{value:'0.7'}}));
 expect(invoke).toHaveBeenCalledWith('audio.set',{sessionId:'browser',volume:.7});
 await act(async()=>fireEvent.pointerUp(app));
 expect(vi.mocked(invoke).mock.calls.filter(([action,params])=>action==='audio.set'&&(params as {sessionId?:string}).sessionId==='browser')).toHaveLength(1);
 expect(screen.getByRole('dialog',{name:'Микшер приложений'})).toBeTruthy();
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Выключить звук: Браузер'})));
 expect(invoke).toHaveBeenCalledWith('audio.set',{sessionId:'browser',muted:true});
 expect(screen.getByRole('button',{name:'Включить звук: Браузер'})).toBeTruthy();
 fireEvent.keyDown(screen.getByRole('dialog'),{key:'Escape'});
 expect(screen.queryByRole('dialog')).toBeNull();
 expect(document.activeElement).toBe(screen.getByRole('button',{name:'Микшер приложений'}));
});
it('shows an honest empty mixer and closes on outside click',async()=>{
 await show();
 fireEvent.click(screen.getByRole('button',{name:'Микшер приложений'}));
 expect(screen.getByText('Активных аудиосессий нет. Запустите звук в приложении.')).toBeTruthy();
 fireEvent.pointerDown(document.body);
 expect(screen.queryByRole('dialog')).toBeNull();
});

it('uses the wheel for master and session volume, prevents page scrolling and clamps to 0–100%',async()=>{
 let audio={available:true,volume:.99,muted:false,devices:[],sessions:[{id:'browser',name:'Браузер',volume:.01,muted:false}]};
 vi.mocked(invoke).mockImplementation(async(action,params)=>{
  if(action==='media.get')return media as never;
  if(action==='audio.set'){
   const change=params as {sessionId?:string;volume?:number};
   if(change.sessionId)audio={...audio,sessions:audio.sessions.map(item=>item.id===change.sessionId?{...item,...change}:item)};
   else audio={...audio,...change};
  }
  return audio as never;
 });
 await act(async()=>render(<Music expanded openAudio={vi.fn()}/>));
 const master=screen.getByRole('slider',{name:/Общая громкость/});
 const up=new WheelEvent('wheel',{deltaY:-120,bubbles:true,cancelable:true});
 await act(async()=>master.dispatchEvent(up));
 expect(up.defaultPrevented).toBe(true);
 expect(invoke).toHaveBeenCalledWith('audio.set',{volume:1});
 const callCount=vi.mocked(invoke).mock.calls.filter(([action])=>action==='audio.set').length;
 await act(async()=>fireEvent.wheel(master,{deltaY:-120}));
 expect(vi.mocked(invoke).mock.calls.filter(([action])=>action==='audio.set')).toHaveLength(callCount);
 await act(async()=>fireEvent.wheel(master,{deltaY:120}));
 expect(invoke).toHaveBeenCalledWith('audio.set',{volume:.98});
 fireEvent.click(screen.getByRole('button',{name:'Микшер приложений'}));
 const app=screen.getByRole('slider',{name:/Громкость: Браузер/});
 await act(async()=>fireEvent.wheel(app,{deltaY:120}));
 expect(invoke).toHaveBeenCalledWith('audio.set',{sessionId:'browser',volume:0});
 await act(async()=>fireEvent.wheel(app,{deltaY:-120}));
 expect(invoke).toHaveBeenCalledWith('audio.set',{sessionId:'browser',volume:.02});
});

it('shows elapsed, duration and remaining and seeks only on commit',async()=>{
 await show();
 expect(screen.getByText('0:12 / 3:00')).toBeTruthy();
 expect(screen.getByText('Осталось 2:48')).toBeTruthy();
 const timeline=screen.getByRole('slider',{name:/Позиция воспроизведения/});
 fireEvent.change(timeline,{target:{value:'75'}});
 expect(screen.getByText('1:15 / 3:00')).toBeTruthy();
 expect(screen.getByText('Осталось 1:45')).toBeTruthy();
 expect(invoke).not.toHaveBeenCalledWith('media.command',expect.anything());
 vi.mocked(invoke).mockResolvedValueOnce({...media,sessions:[{...media.sessions[0],positionSeconds:75}]});
 await act(async()=>fireEvent.pointerUp(timeline));
 expect(invoke).toHaveBeenCalledWith('media.command',{id:'player',command:'seek',positionSeconds:75});
 expect(screen.getAllByRole('slider',{name:/Позиция воспроизведения/})).toHaveLength(1);
 expect(screen.getByText('Осталось 1:45')).toBeTruthy();
 expect(screen.queryByText('Player')).toBeNull();
});
it('keeps timing visible for a player that cannot seek and reports missing timing',async()=>{
 await show({...media,sessions:[{...media.sessions[0],canSeek:false}]});
 expect((screen.getByRole('slider',{name:/Позиция воспроизведения/}) as HTMLInputElement).disabled).toBe(true);
 expect(screen.getByText('Осталось 2:48')).toBeTruthy();
 cleanup();
 await show({...media,sessions:[{...media.sessions[0],positionSeconds:null,durationSeconds:null}]});
 expect(screen.getByText('Время трека недоступно')).toBeTruthy();
 expect(screen.queryByRole('slider',{name:/Позиция воспроизведения/})).toBeNull();
});

it('keeps queue controls in the idle player and never replays an unconfirmed start automatically',async()=>{
 const tracks=[{id:'one',title:'Первый',url:'https://music.yandex.ru/track/1'},{id:'two',title:'Второй',url:'https://music.yandex.ru/track/2'}];
 vi.mocked(invoke).mockImplementation(async action=>{
  if(action==='media.get')return {available:true,sessions:[],queueCount:2} as never;
  if(action==='audio.get')return {available:true,devices:[],sessions:[]} as never;
  if(action==='music.queue.get')return {queue:{tracks}} as never;
  if(action==='music.queue.play')throw Error('Запуск не подтверждён.');
  if(action==='clipboard.readText')return {text:'https://example.test/secret'} as never;
  return undefined as never;
 });
 await act(async()=>render(<Music home expanded openAudio={vi.fn()}/>));
 const trigger=screen.getByRole('button',{name:'Очередь воспроизведения (2)'});
 expect(trigger.querySelector('svg')).toBeTruthy();
 expect(vi.mocked(invoke).mock.calls.filter(([name])=>name.startsWith('music.'))).toHaveLength(0);
 await act(async()=>fireEvent.click(trigger));
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Из буфера обмена'})));
 expect(screen.getByRole('textbox')).toHaveProperty('value','');
 expect(screen.getByRole('alert').textContent).toContain('Скопируйте ссылку');
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Включить сейчас: Второй'})));
 expect(screen.getByRole('alert').textContent).toContain('Запуск не подтверждён');
 expect(screen.getByText('Второй')).toBeTruthy();
 expect(vi.mocked(invoke).mock.calls.filter(([name])=>name==='music.queue.play')).toEqual([['music.queue.play',{id:'two'}]]);
});

it('a slower queue poll cannot undo a reorder and down on the penultimate track moves it to the end',async()=>{
 vi.useFakeTimers();
 try{
  const tracks=[{id:'a',title:'Первый',url:'https://music.yandex.ru/track/1'},{id:'b',title:'Второй',url:'https://music.yandex.ru/track/2'}];
  let late:((value:never)=>void)|undefined;
  let polls=0;
  vi.mocked(invoke).mockImplementation(async action=>{
   if(action==='media.get')return {available:true,sessions:[],queueCount:2} as never;
   if(action==='audio.get')return {available:true,devices:[],sessions:[]} as never;
   if(action==='music.queue.get'){
    if(++polls===2)return await new Promise<never>(resolve=>{late=resolve;});
    return {queue:{tracks}} as never;
   }
   if(action==='music.queue.move')return {queue:{tracks:[tracks[1],tracks[0]]}} as never;
   return undefined as never;
  });
  await act(async()=>render(<Music expanded openAudio={vi.fn()}/>));
  await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Очередь воспроизведения (2)'})));
  await act(async()=>vi.advanceTimersByTimeAsync(1200));
  expect(late).toBeTypeOf('function');
  await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Ниже: Первый'})));
  expect(invoke).toHaveBeenCalledWith('music.queue.move',{id:'a',beforeId:undefined});
  await act(async()=>late!({queue:{tracks}} as never));
  expect(screen.getAllByRole('listitem')[0].textContent).toContain('Второй');
 }finally{vi.useRealTimers();}
});

it('requests history on demand and uses an encoded music search only for items without a verified URL',async()=>{
 const history=[
  {id:'h',artist:'Автор & я',title:'Демо #1',played:true,sent:false,updated:'2026-12-10T12:00:00Z'},
  {id:'s',artist:'Группа',title:'Ссылка',url:'https://music.yandex.ru/track/9',played:false,sent:true,updated:'2026-12-10T12:03:00Z'},
 ];
 vi.mocked(invoke).mockImplementation(async(action,params)=>{
  if(action==='media.get')return {available:true,sessions:[],queueCount:0} as never;
  if(action==='audio.get')return {available:true,devices:[],sessions:[]} as never;
  return {queue:{tracks:[]},history:(params as {history?:boolean})?.history?history:null} as never;
 });
 await act(async()=>render(<Music home expanded openAudio={vi.fn()}/>));
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Очередь воспроизведения (0)'})));
 expect(invoke).toHaveBeenCalledWith('music.queue.get',{history:false});
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'История'})));
 expect(invoke).toHaveBeenCalledWith('music.queue.get',{history:true});
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Найти в Яндекс Музыке — Автор & я Демо #1'})));
 expect(invoke).toHaveBeenCalledWith('links.open',{url:'https://music.yandex.ru/search?text='+encodeURIComponent('Автор & я Демо #1')});
 fireEvent.change(screen.getByRole('searchbox'),{target:{value:'груп'}});
 expect(screen.queryByText('Демо #1')).toBeNull();
 await act(async()=>fireEvent.click(screen.getByRole('button',{name:'Добавить в очередь — Ссылка'})));
 expect(invoke).toHaveBeenCalledWith('music.queue.add',{trackUrl:history[1].url});
});
