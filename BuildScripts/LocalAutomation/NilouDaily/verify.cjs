const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const path = require('node:path');
const read = name => fs.readFileSync(path.join(__dirname, name), 'utf8');
const plan = JSON.parse(read('plan.json'));
const planner = vm.runInNewContext(read('planner.js'));
const roster = ['八重神子', '奥黛塔', '钟离', '七七'];
const uid = '611767492';
const progress = { planId: plan.id, uid, phase: 'boss' };

function fixture(options = {}) {
    const data = { 'progress.json': JSON.stringify(options.progress || progress) };
    const calls = [];
    let scan = 0;
    const fight = { StrategyName: 'previous', GuardianAvatar: 'previous', GuardianCombatSkip: true, SeekEnemyEnabled: false };
    const context = {
        settings: { requiredUid: uid, partyName: '妮露养成', expectedCharacters: roster.join(',') },
        file: {
            readTextSync: name => data[name] ?? read(name),
            writeTextSync: (name, value) => { data[name] = value; return true; }
        },
        genshin: {
            returnMainUi: async () => {}, uid: async () => options.uid || uid,
            switchParty: async () => options.switchSuccess !== false, clearPartyCache: () => {}
        },
        sleep: async () => {}, getAvatars: () => options.roster || roster,
        log: { info() {}, warn() {}, error() {} },
        SoloTask: function (name, config) { this.name = name; this.config = config; },
        AutoBossParam: function () {},
        AutoLeyLineOutcropParam: function (count, country, type) {
            this.Count = count; this.Country = country; this.LeyLineOutcropType = type; this.FightConfig = fight;
        },
        dispatcher: {
            runTask: async task => {
                assert.equal(task.name, 'CountInventoryItem');
                calls.push('scan');
                const snapshots = options.snapshots || [[0, 0, 6, 6]];
                const values = snapshots[Math.min(scan++, snapshots.length - 1)];
                return Object.fromEntries(plan.materials.map((item, index) => [item.name, values[index]]));
            },
            runAutoBossTask: async param => {
                calls.push('boss');
                assert.equal(param.BossName, '水形幻人');
                assert.equal(param.RunCount, 1);
                assert.equal(param.UseFragileResin, false);
                assert.equal(param.UseTransientResin, false);
                assert.equal(param.ReviveRetryCount, 0);
                if (options.bossError) throw Error('boss interrupted');
            },
            runAutoLeyLineOutcropTask: async param => {
                calls.push('leyline');
                assert.equal(param.Country, '挪德卡莱');
                assert.equal(param.LeyLineOutcropType, '启示之花');
                assert.equal(param.IsGoToSynthesizer, false);
                assert.equal(param.UseFragileResin, false);
                assert.equal(param.UseTransientResin, false);
                if (options.leylineError) throw Error('leyline interrupted');
            }
        }
    };
    return { calls, data, fight, run: () => vm.runInNewContext(read('main.js'), context) };
}

(async () => {
    assert.equal(planner.enough([0, 0, 0, 8], plan.materials), false);
    assert.equal(planner.enough([0, 0, 6, 6], plan.materials), true);
    assert.equal(planner.enough([216, 0, 0, 0], plan.materials), true);
    assert.equal(planner.enough([215, 0, 0, 0], plan.materials), false);
    assert.equal(planner.enough([0, 0, 24, 0], plan.materials), true);
    for (const options of [{uid:'611966523'}, {roster:['八重神子','纳西妲','钟离','七七']}, {switchSuccess:false}]) {
        const test = fixture(options);
        await assert.rejects(test.run());
        assert.deepEqual(test.calls, []);
    }
    for (const snapshots of [[[0, 0, -2, 2]], [[0, 0, 4]], [[0, 0, 4, 2], [0, 0, 5, 2]]]) {
        const test = fixture({snapshots});
        await assert.rejects(test.run());
        assert.equal(test.calls.includes('boss'), false);
        assert.equal(test.calls.includes('leyline'), false);
    }
    const happy = fixture();
    await happy.run();
    assert.deepEqual(happy.calls, ['scan', 'scan', 'leyline']);
    assert.equal(JSON.parse(happy.data['progress.json']).phase, 'leyline');
    assert.equal(happy.fight.StrategyName, 'previous');
    const one = fixture({snapshots:[[0,0,6,5],[0,0,6,5],[0,0,6,6],[0,0,6,6]]});
    await one.run();
    assert.deepEqual(one.calls, ['scan','scan','boss','scan','scan','leyline']);
    const empty = fixture({snapshots:[[0,0,4,2]]});
    await empty.run();
    assert.equal(JSON.parse(empty.data['last-run.json']).status, 'boss_pending_no_inventory_gain');
    assert.equal(empty.calls.filter(call => call === 'boss').length, 1);
    assert.equal(empty.calls.includes('leyline'), false);
    const crash = fixture({snapshots:[[0,0,4,2]], bossError:true});
    await assert.rejects(crash.run(), /boss interrupted/);
    assert.equal(JSON.parse(crash.data['progress.json']).phase, 'boss');
    assert.equal(JSON.parse(crash.data['last-run.json']).status, 'failed');
    const resumed = fixture({progress:JSON.parse(happy.data['progress.json'])});
    await resumed.run();
    assert.deepEqual(resumed.calls, ['leyline']);
    const leylineCrash = fixture({leylineError:true});
    await assert.rejects(leylineCrash.run(), /leyline interrupted/);
    assert.equal(leylineCrash.fight.StrategyName, 'previous');
    const decrease = fixture({snapshots:[[0,0,4,2],[0,0,4,2],[0,0,3,2],[0,0,3,2]]});
    await assert.rejects(decrease.run(), /总量下降/);
    assert.equal(decrease.calls.includes('leyline'), false);
    const bounded = fixture({snapshots:Array.from({length:14}, (_, index) => [Math.floor(index / 2),0,4,2])});
    await assert.rejects(bounded.run(), /调用上限/);
    assert.equal(bounded.calls.filter(call => call === 'boss').length, 6);
    assert.equal(bounded.calls.includes('leyline'), false);
    console.log('PASS: conversion boundaries; UID/team gates; inventory rejection; one-round boss; no-gain stop; persistence; leyline dispatch and config restoration. No game input performed.');
})();
