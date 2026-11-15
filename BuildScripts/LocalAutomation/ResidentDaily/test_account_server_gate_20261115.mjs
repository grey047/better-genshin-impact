import {runGlobalDropdown} from 'file:///E:/DevCaches/BetterGI/daily-runs/20261115/account-server-fix/account-flow.candidate.mjs';
import assert from 'node:assert/strict';
import fs from 'node:fs';
async function scenario(initial,confirmed=true,unstable=false) {
 let state='account',clock=0,server=initial,reads=0;const actions=[];
 const p={server:'America',assets:{logout:'logout',confirm:'confirm',save:'save',switchServer:'switch',confirmServer:'server-confirm',servers:{America:'America',Asia:'Asia',Europe:'Europe'}},
  now:()=>clock,sleep:async ms=>{clock+=ms},report:s=>actions.push(s),prepare:()=>{},claimWelkin:async()=>{},isWorld:()=>state==='world',
  hasText:text=>{
   if(state==='account')return ['进入游戏','登录其他账号'].includes(text);
   if(text==='开始游戏')return ['gate','list','confirm'].includes(state);
   if(text==='点击进入')return state==='load';
   if(state==='list')return ['America','Asia','Europe'].includes(text);
   if(state==='gate'&&text===server){reads++;if(unstable&&reads>1)return false;return true;}
   return false;
  },
  findImage:a=> state==='gate'&&a==='switch'?a:state==='list'&&a==='America'?a:state==='confirm'&&a==='server-confirm'&&confirmed?a:null,
  clickMatch:async a=>{actions.push('click:'+a);if(a==='switch')state='list';if(a==='America')state='confirm';if(a==='server-confirm'){state='gate';server='America';}},
  selectAccount:async()=>{state='gate'},escape:async()=>actions.push('escape'),enterGame:async()=>{actions.push('enter');state=state==='gate'?'load':'world'},returnMainUi:async()=>{},finished:async()=>actions.push('finished')};
 try{await runGlobalDropdown(p);return {actions,ok:true}}catch(e){return {actions,ok:false,error:String(e)}}
}
const a=await scenario('America');assert.equal(a.ok,true);assert.equal(a.actions.some(x=>x.startsWith('click:')),false);assert.equal(a.actions.includes('escape'),false);assert.equal(a.actions.filter(x=>x==='enter').length,2);
const b=await scenario('Asia');assert.equal(b.ok,true);assert.ok(b.actions.includes('click:server-confirm'));
const c=await scenario('Asia',false);assert.equal(c.ok,false);assert.equal(c.actions.includes('enter'),false);
const d=await scenario('America',true,true);assert.equal(d.ok,true);assert.ok(d.actions.includes('click:switch'));
fs.writeFileSync('E:/DevCaches/BetterGI/daily-runs/20261115/account-server-fix/tests.json',JSON.stringify({passed:4,boundary:'Simulated state transitions only; does not validate actual OCR. Real UID remains required.',cases:[a,b,c,d]},null,2));
console.log('4 state-flow tests passed: reuse, change, absent confirmation stops, unstable reading does not skip');
