const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

(async () => {
    const moduleText = fs.readFileSync(path.join(__dirname, 'entry-flow.js'), 'utf8');
    const {enterLockingSettings} = await import('data:text/javascript;base64,' + Buffer.from(moduleText).toString('base64'));
    let passed = 0;
    async function check(name, run) { await run(); console.log('PASS ' + name); passed++; }
    function fixture(options = {}) {
        let time = 0, openedAt = options.alreadyBag ? 0 : null, tabAt = null, lockAt = null, schemeAt = null;
        let openCount = 0, tabCount = 0;
        const actions = [], messages = [];
        const state = () => {
            if (options.unknownInitial) return 'unknown';
            if (options.alreadyChecked) return 'checked';
            if (options.alreadyBag && tabAt === null) return 'unchecked';
            if (openedAt === null) return 'world';
            if (time - openedAt < (options.bagDelay || 0)) return 'unknown';
            if (tabAt === null || time - tabAt < (options.tabDelay || 0)) return 'unchecked';
            return options.neverChecks ? 'unchecked' : 'checked';
        };
        const record = action => actions.push({action, state: state(), time});
        const api = {
            now: () => time, sleep: async ms => {time += ms; if (options.cancel) throw options.cancel;},
            report: message => messages.push(message), describe: () => state(), returnMainUi: async () => {throw new Error('Entry must not close inventory with returnMainUi');},
            inventory: async () => ({world: state() === 'world', checked: state() === 'checked',
                unchecked: state() === 'unchecked' ? {x: 670, y: 45} : null}),
            openInventory: async () => {
                assert.equal(state(), 'world'); record('I'); openCount++;
                if (openCount > (options.ignoreOpens || 0)) openedAt = time;
            },
            selectArtifactTab: async () => {
                assert.equal(state(), 'unchecked'); record('tab'); tabCount++;
                if (tabAt === null) tabAt = time;
            },
            openLockAssistance: async () => {assert.equal(state(), 'checked'); record('lock'); lockAt = time;},
            findSchemeEntry: async () => lockAt !== null && time - lockAt >= (options.schemeDelay || 0) ? {x: 200, y: 720} : null,
            clickMatch: async () => {record('scheme'); schemeAt = time;},
            hasSetList: async () => schemeAt !== null && time - schemeAt >= (options.listDelay || 0)
        };
        return {api, actions, messages, opens: () => openCount, tabs: () => tabCount};
    }

    await check('20-second bag load and delayed tab/scheme/list are awaited', async () => {
        const p = fixture({bagDelay: 20000, tabDelay: 1600, schemeDelay: 8000, listDelay: 12000});
        await enterLockingSettings(p.api);
        assert.equal(p.opens(), 1);
        assert.ok(p.actions.find(x => x.action === 'tab').time >= 20000);
        assert.ok(p.messages.some(x => x.includes('已等待')));
        assert.equal(p.actions.at(-1).action, 'scheme');
    });
    await check('ignored inventory input is not toggled again during recognition', async () => {
        const p = fixture({ignoreOpens: 2, bagDelay: 1000});
        await assert.rejects(enterLockingSettings(p.api), /等待背包图标出现/);
        assert.equal(p.opens(), 1);
        assert.ok(!p.actions.some(x => x.action === 'tab' || x.action === 'lock'));
    });
    await check('false world recognition cannot close a bag that actually opened', async () => {
        const p = fixture();
        let actualUi = 'world', keyCount = 0;
        p.api.inventory = async () => ({world: true, checked: false, unchecked: null});
        p.api.openInventory = async () => {keyCount++; actualUi = actualUi === 'world' ? 'bag' : 'world';};
        await assert.rejects(enterLockingSettings(p.api), /等待背包图标出现/);
        assert.equal(keyCount, 1);
        assert.equal(actualUi, 'bag');
        assert.equal(p.actions.length, 0);
    });
    await check('already-open bag is not toggled shut', async () => {
        const p = fixture({alreadyBag: true});
        await enterLockingSettings(p.api);
        assert.equal(p.opens(), 0);
    });
    await check('selected-tab template suffices without title OCR', async () => {
        const p = fixture({alreadyChecked: true});
        await enterLockingSettings(p.api);
        assert.equal(p.opens(), 0);
        assert.equal(p.tabs(), 0);
    });
    await check('unknown UI causes no blind input and stops at initial stage', async () => {
        const p = fixture({unknownInitial: true});
        await assert.rejects(enterLockingSettings(p.api), /确认大世界/);
        assert.deepEqual(p.actions, []);
    });
    await check('unopened bag times out without later clicks', async () => {
        const p = fixture({bagDelay: Infinity});
        await assert.rejects(enterLockingSettings(p.api), /等待背包图标出现/);
        assert.equal(p.opens(), 1);
        assert.equal(p.actions.length, 1);
    });
    await check('failed tab transition has bounded retries and no lock-page click', async () => {
        const p = fixture({neverChecks: true});
        await assert.rejects(enterLockingSettings(p.api), /等待圣遗物页签选中/);
        assert.equal(p.tabs(), 3);
        assert.ok(!p.actions.some(x => x.action === 'lock'));
    });
    await check('cancellation propagates immediately', async () => {
        const error = new Error('cancelled'), p = fixture({cancel: error});
        await assert.rejects(enterLockingSettings(p.api), caught => caught === error);
        assert.equal(p.actions.length, 0);
    });

    const candidate = process.argv[2] || path.join(__dirname, 'main.js');
    const code = fs.readFileSync(candidate, 'utf8').replace(/^import .*;\r?\n/gm, '');
    const upstream = process.argv[3] || path.resolve(__dirname, '../research/bettergi-inventory-scripts/AutoArtifactLockingSettings');
    for (const scenario of ['wrong-account', 'entry-timeout', 'invalid-resolution']) {
        await check('generated real main rejects and replaces stale success: ' + scenario, async () => {
            const records = {'last-run.json': {status: 'configured_uid_verified'}};
            let inputs = 0;
            const context = {
                settings: {requiredUid: '611767492', artifactSets: ['全选'], overwriteExisting: false, delayMultiplier: '1.6'},
                genshin: {width: scenario === 'invalid-resolution' ? 0 : 3840, height: 2160,
                    returnMainUi: async () => {}, uid: async () => scenario === 'wrong-account' ? 611966523 : 611767492},
                log: {info() {}, debug() {}, warn() {}, error() {}}, sleep: async () => {},
                file: {readText: async name => fs.readFileSync(path.join(upstream, name), 'utf8'),
                    writeText: async (name, value) => {records[name] = JSON.parse(value);}},
                openArtifactLockingEntry: async (config, report) => {report('等待圣遗物页签选中'); throw new Error('entry timeout sentinel');},
                click() {inputs++;}, keyPress() {inputs++;}
            };
            await assert.rejects(vm.runInNewContext(code, context));
            assert.equal(records['last-run.json'].status, 'failed');
            assert.equal(records['last-run.json'].salvageExecuted, false);
            if (scenario === 'entry-timeout') assert.equal(records['last-run.json'].phase, '等待圣遗物页签选中');
            assert.equal(inputs, 0);
        });
    }
    console.log(`${passed} entry checks passed; game input and capture were simulated, not live-tested.`);
})().catch(error => {console.error(String(error.stack || error).replace(/data:text\/javascript;base64,[A-Za-z0-9+/=]+/g, 'entry-flow.js')); process.exitCode = 1;});
