const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

(async () => {
    const source = fs.readFileSync(path.join(__dirname, 'flow.js'), 'utf8');
    const {waitForScreen, runGlobalDropdown} = await import('data:text/javascript;base64,' + Buffer.from(source).toString('base64'));
    let count = 0;
    async function test(name, fn) { await fn(); count++; console.log('PASS ' + name); }
    await test('slow screen waits beyond previous 10 second limit', async () => {
        let time = 0; const messages = [];
        const result = await waitForScreen({phase: 'delayed', now: () => time,
            sleep: async ms => { time += ms; }, report: value => messages.push(value),
            probe: () => time >= 35000 && {ready: true}});
        assert.equal(result.ready, true); assert.ok(time >= 35400);
        assert.ok(messages.some(value => value.includes('30 秒')));
    });
    await test('transient detection does not authorize a click', async () => {
        let time = 0;
        await assert.rejects(waitForScreen({phase: 'flicker', now: () => time, timeoutMs: 5000,
            sleep: async ms => { time += ms; }, probe: () => time === 1000}), /flicker/);
    });
    await test('cancellation propagates without retry', async () => {
        const cancellation = new Error('cancelled'); let attempts = 0;
        await assert.rejects(waitForScreen({phase: 'cancel', probe: () => {attempts++; throw cancellation;},
            sleep: async () => {}}), error => error === cancellation);
        assert.equal(attempts, 1);
    });

    function host({slow = false, save = false, direct = false, stuck = false, initial = 'world'} = {}) {
        let time = 0, state = initial, availableAt = 0;
        const actions = []; const messages = [];
        const set = value => { state = value; availableAt = time + (slow ? 30000 : 0); };
        const current = () => time >= availableAt ? state : 'loading';
        const imageStates = {logout: ['gate'], confirm: ['confirm', 'saveChecked'], save: ['save'],
            switchServer: ['targetGate'], America: ['servers'], confirmServer: ['serverConfirm']};
        const record = action => actions.push({action, time, screen: current()});
        return {actions, messages, now: () => time, sleep: async ms => {time += ms;},
            report: message => messages.push(message), prepare() {}, claimWelkin: async () => {},
            isWorld: () => ['world', 'targetWorld'].includes(current()),
            hasText: text => ({'开始游戏': ['gate', 'targetGate'], '点击进入': ['door'],
                '切换账号': ['confirm'], '退出并': ['save', 'saveChecked'],
                '进入游戏': ['account'], '登录其他账号': ['account']}[text] || []).includes(current()),
            findImage: asset => (imageStates[asset] || []).includes(current()) ? {asset} : null,
            leaveWorld: async () => {record('leaveWorld'); set('gate');},
            selectAccount: async () => {assert.equal(current(), 'account'); record('selectAccount'); set('targetGate');},
            clickMatch: async match => {
                assert.ok(imageStates[match.asset].includes(current()), 'click only on matching current screen');
                record('click:' + match.asset);
                if (match.asset === 'logout') set(stuck ? 'unrecognized' : direct ? 'account' : 'confirm');
                if (match.asset === 'confirm') set(current() === 'saveChecked' ? 'account' : save ? 'save' : 'account');
                if (match.asset === 'save') set('saveChecked');
                if (match.asset === 'switchServer') set('servers');
                if (match.asset === 'America') set('serverConfirm');
                if (match.asset === 'confirmServer') set('targetGate');
            },
            escape: async () => {record('escape');},
            enterGame: async () => {
                assert.ok(['targetGate', 'door'].includes(current())); record('enter');
                set(current() === 'door' ? 'targetWorld' : 'door');
            }, returnMainUi: async () => {assert.equal(current(), 'targetWorld');},
            finished: async () => {record('finished');}, server: 'America',
            assets: {logout: 'logout', confirm: 'confirm', save: 'save', switchServer: 'switchServer',
                confirmServer: 'confirmServer', servers: {America: 'America'}}};
    }
    for (const options of [{}, {slow: true}, {slow: true, save: true}, {slow: true, direct: true}, {initial: 'account'}]) {
        await test('dropdown flow ' + JSON.stringify(options), async () => {
            const p = host(options); await runGlobalDropdown(p);
            assert.equal(p.actions.at(-1).action, 'finished');
            assert.equal(p.actions.filter(action => action.action === 'selectAccount').length, 1);
            assert.equal(p.actions.filter(action => action.action === 'enter').length, 2);
            if (options.save) assert.equal(p.actions.filter(action => action.action === 'click:confirm').length, 2);
            if (options.slow) assert.ok(p.now() > 180000, 'multiple slow transitions were exercised');
        });
    }
    await test('missing confirmation stops before account selection and game entry', async () => {
        const p = host({stuck: true});
        await assert.rejects(runGlobalDropdown(p), /换号超时/);
        assert.ok(!p.actions.some(action => ['selectAccount', 'enter', 'finished'].includes(action.action)));
        assert.ok(p.now() < 100000, 'failure is bounded');
    });
    console.log(`${count} account-switch component checks passed; game/recognition APIs are simulated.`);
})().catch(error => {console.error(error); process.exitCode = 1;});
