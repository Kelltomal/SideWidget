// @vitest-environment jsdom
import {cleanup,render} from '@testing-library/react';
import {afterEach,expect,it} from 'vitest';
import {TrackWaveform} from './TrackWaveform';

afterEach(cleanup);

const path=(container:HTMLElement,layer:string)=>container.querySelector(`.track-waveform-${layer}`)?.getAttribute('d');

it('draws samples at their native positions and keeps gaps and future playback clear',()=>{
 const {container,rerender}=render(<TrackWaveform levels={[.25,.5,0,.8]} progress={.5}/>);
 expect(path(container,'baseline')).toBe('M0 12 H360');
 expect(path(container,'history')).toBe('M0 9.75V14.25M180 7.50V16.50');
 rerender(<TrackWaveform levels={[.25,.5,0,.8]} progress={.8}/>);
 expect(path(container,'history')).toBe('M0 9.75V14.25M180 7.50V16.50M540 4.80V19.20');
 expect(container.querySelector('.track-waveform-live')).toBeNull();
});

it('keeps elapsed progress visible as a straight stroke before any samples arrive',()=>{
 const {container}=render(<TrackWaveform levels={[]} progress={.4}/>);
 expect(path(container,'baseline')).toBe('M0 12 H288');
 expect(path(container,'history')).toBe('');
});
