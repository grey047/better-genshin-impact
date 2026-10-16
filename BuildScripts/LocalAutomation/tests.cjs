const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, 'CrystalSupply/main.js'), 'utf8');
const original = ['薇斯纳', '钟离', '奥黛塔', '八重神子'];
const target = '600000002';

function fixture(options = {}) {
  const state = { roster: [...(options.roster || original)], journal: options.journal || { pending: false }, calls: [], swaps: 0 };
  const context = {
    settings: { requiredUid: target, partyName: '测试队', frontName: '钟离', supportName: '瑶瑶', mode: '采集晶蝶', ...options.settings },
    genshin: {
      uid: async () => Number(options.uid || target),
      returnMainUi: async () => state.calls.push('main'),
      tpToStatueOfTheSeven: async () => state.calls.push('statue'),
      switchParty: async name => { state.calls.push(['party', name]); return true; },
      clearPartyCache: () => {},
      switchCharacter: async (...names) => {
        state.swaps++;
        if (options.cancelRestore && state.swaps > 1) throw Error('cancelled');
        names.forEach((name, index) => { if (name) state.roster[index] = name; });
        return !(options.failFirstSwap && state.swaps === 1);
      },
      tp: async () => state.calls.push('teleport')
    },
    getAvatars: () => state.roster,
    file: {
      readTextSync: () => options.corruptJournal ? 'broken-json' : JSON.stringify(state.journal),
      writeTextSync: (_, value) => { state.journal = JSON.parse(value); }
    },
    log: { info: () => {} }, sleep: async () => {},
    keyPress: key => state.calls.push(['key', key]),
    dispatcher: { addTimer: () => state.calls.push('pickup') },
    RealtimeTimer: function () {},
    keyMouseScript: { runFile: async file => {
      state.calls.push(['macro', file]);
      if (options.failRoute) throw Error('route failed');
    } }
  };
  return { state, run: () => vm.runInNewContext(source, context) };
}

(async () => {
  let tests = 0;
  const wrong = fixture({ uid: '600000001' });
  await assert.rejects(wrong.run(), /账号不符/); assert.equal(wrong.state.calls.length, 0); tests++;
  const unset = fixture({ settings: { requiredUid: '' } });
  await assert.rejects(unset.run(), /目标 UID/); assert.equal(unset.state.calls.length, 0); tests++;
  const idle = fixture({ settings: { mode: '仅恢复队伍' } });
  await idle.run(); assert.equal(idle.state.calls.length, 0); tests++;
  const happy = fixture();
  await happy.run();
  assert.deepEqual(happy.state.roster, original); assert.equal(happy.state.journal.pending, false);
  assert.equal(happy.state.calls.filter(call => call[0] === 'macro').length, 5);
  assert(happy.state.calls.filter(call => call[0] === 'key').every(call => call[1] === '2')); tests++;
  const routeError = fixture({ failRoute: true });
  await assert.rejects(routeError.run(), /route failed/);
  assert.deepEqual(routeError.state.roster, original); assert.equal(routeError.state.journal.pending, false); tests++;
  const switchError = fixture({ failFirstSwap: true });
  await assert.rejects(switchError.run(), /添加晶蝶后台角色失败/);
  assert.deepEqual(switchError.state.roster, original); tests++;
  const cancelled = fixture({ failRoute: true, cancelRestore: true });
  await assert.rejects(cancelled.run(), /cancelled/); assert.equal(cancelled.state.journal.pending, true); tests++;
  const resumed = fixture({ roster: cancelled.state.roster, journal: cancelled.state.journal, settings: { mode: '仅恢复队伍' } });
  await resumed.run(); assert.deepEqual(resumed.state.roster, original); assert.equal(resumed.state.journal.pending, false); tests++;
  const foreignJournal = fixture({ journal: { pending: true, uid: '600000001', partyName: '其他队', characters: original } });
  await assert.rejects(foreignJournal.run(), /恢复记录无效/); assert.equal(foreignJournal.state.calls.length, 0); tests++;
  const missingFront = fixture({ roster: ['薇斯纳', '凯亚', '奥黛塔', '八重神子'] });
  await assert.rejects(missingFront.run(), /没有配置的前台/); assert.equal(missingFront.state.swaps, 0); tests++;
  const alreadySupported = fixture({ roster: ['薇斯纳', '钟离', '奥黛塔', '瑶瑶'] });
  await alreadySupported.run(); assert.equal(alreadySupported.state.swaps, 0); tests++;
  const brokenJournal = fixture({ corruptJournal: true });
  await assert.rejects(brokenJournal.run()); assert.equal(brokenJournal.state.calls.length, 0); tests++;
  process.stdout.write(`${tests} crystal workflow tests passed (host APIs simulated; game not started).\n`);
})().catch(error => { console.error(error); process.exitCode = 1; });
