const paths={
 queue:'M3 5h18M3 11h11M3 17h8m5-4 5 4-5 4Z',
 up:'m6 15 6-6 6 6',down:'m6 9 6 6 6-6',remove:'m6 6 12 12M18 6 6 18',
 search:'M17 10a7 7 0 1 1-14 0 7 7 0 0 1 14 0Zm-2 5 6 6',add:'M12 5v14M5 12h14',
 play:'m9 5 11 7-11 7Z',pause:'M8 5v14M16 5v14',previous:'M5 5v14m14-14L8 12l11 7Z',next:'M19 5v14M5 5l11 7-11 7Z',music:'M9 18V5l11-2v13M9 5v4l11-2M9 18c0 3-6 3-6 0s6-3 6 0Zm11-2c0 3-6 3-6 0s6-3 6 0Z',sound:'M3 9h4l5-4v14l-5-4H3Zm13-2a7 7 0 0 1 0 10',mute:'M3 9h4l5-4v14l-5-4H3Zm13 0 6 6m0-6-6 6',phone:'M7 2h10v20H7Zm4 17h2',download:'M12 3v12m-5-5 5 5 5-5M4 16v5h16v-5'};
export function Glyph({name,size=24}:{name:keyof typeof paths;size?:number}){return <svg width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={paths[name]}/></svg>;}
