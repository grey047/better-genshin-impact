// Tests run the actual script with simulated game observations; they do not qualify live OCR.
const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, 'main.js'), 'utf8');
const uid = '611767492';

function fixture(options = {}) {
    let clock = Date.parse('2026-10-23T12:00:00Z');
    let resultAt = Infinity;
    let submitted = false;
    const calls = [];
    const files = {
        'codes.txt': options.codes ?? 'TESTCODE',
        ['record/record_' + uid + '.txt']: options.redeemed ?? '',
        ['record/skipped_' + uid + '.txt']: '',
        ['record/results_' + uid + '.jsonl']: options.journal ?? '',
        ['record/results_' + uid + '.log']: options.newJournal ?? '',
        'last-run.json': options.lastRun ?? '',
    };
    const DateFake = class extends Date {
        constructor(...args) { super(...(args.length ? args : [clock])); }
        static now() { return clock; }
    };
    function state() {
        return submitted && clock >= resultAt ? (options.result || 'redeemed') : null;
    }
    const context = {
        settings: {requiredUid: options.requiredUid ?? uid},
        Date: DateFake,
        setGameMetrics: () => {},
        genshin: {
            uid: async () => Number(options.uid ?? uid),
            returnMainUi: async () => { calls.push('main'); submitted = false; },
        },
        keyPress: value => calls.push(['key', value]),
        keyDown: value => calls.push(['down',value]),
        keyUp: value => calls.push(['up',value]),
        inputText: async value => calls.push(['text', value]),
        sleep: async ms => { clock += ms; },
        log: {info: () => {}, error: () => {}},
        file: {
            isExists: name => name in files,
            readTextSync: name => {
                if (!(name in files)) throw Error('missing: ' + name);
                return files[name];
            },
            readImageMatSync: name => name,
            writeTextSync: (name, value, append) => {
                if (name.endsWith('.jsonl')) return false; // Native LimitedFile rejects this extension.
                if (options.failWrite && name.includes(options.failWrite)) return false;
                if (options.failAfterSubmit && submitted && name.includes(options.failAfterSubmit)) return false;
                files[name] = (append ? (files[name] || '') : '') + value;
                return true;
            },
        },
        RecognitionObject: {TemplateMatch: value => value, ocr: () => 'ocr'},
        captureGameRegion: () => ({
            find: template => {
                const name = path.basename(template, '.png');
                const statuses = {used: 'already_redeemed', expired: 'expired', invalid: 'invalid', not_open: 'not_open'};
                const found = options.missingImage === name ? false :
                    name in statuses ? state() === statuses[name] : true;
                return {
                    isExist: () => found,
                    click: () => {
                        calls.push(['click', name]);
                        if (name === 'redeem') { submitted = true; resultAt = clock + (options.delay || 0); }
                        if (name === 'clear' || name === 'confirm') submitted = false;
                    },
                };
            },
            findMulti: () => {
                const result = state() === 'redeemed' ? [{text: '兑换成功'}] : [];
                result.count = result.length;
                return result;
            },
            dispose: () => {},
        }),
    };
    return {calls, files, run: () => vm.runInNewContext(source, context),
        report: () => JSON.parse(files['last-run.json'])};
}

(async () => {
    let count = 0;
    for (const actual of ['0', '600000001']) {
        const f = fixture({uid: actual});
        await assert.rejects(f.run(), /账号不符/);
        assert.equal(f.calls.length, 0); count++;
    }
    const previous = fixture({codes: 'TestCode\nTESTCODE\n', redeemed: 'testcode\n'});
    await previous.run(); assert.equal(previous.calls.length, 0);
    assert.equal(previous.report().skipped, 1); count++;

    const recovered = fixture({journal: JSON.stringify({uid, code: 'TESTCODE', status: 'redeemed'}) + '\n'});
    await recovered.run(); assert.equal(recovered.calls.length, 0); count++;

    const slow = fixture({delay: 10000});
    await slow.run(); assert.equal(slow.report().results[0].status, 'redeemed');
    assert.equal(slow.files['record/record_' + uid + '.txt'], 'TESTCODE\n'); count++;

    const expired = fixture({codes: 'EXPIRED,2026-10-23T12:00:00Z'});
    await expired.run(); assert.equal(expired.calls.length, 0);
    assert.equal(expired.files['record/record_' + uid + '.txt'], '');
    assert.equal(expired.files['record/skipped_' + uid + '.txt'], 'EXPIRED\n'); count++;

    for (const result of ['already_redeemed', 'expired', 'invalid', 'not_open']) {
        const f = fixture({result});
        await f.run(); assert.equal(f.report().results[0].status, result);
        const recorded = f.files['record/record_' + uid + '.txt'];
        assert.equal(recorded, result === 'already_redeemed' ? 'TESTCODE\n' : '');
        count++;
    }
    const confirmOnly = fixture({result: 'unknown'});
    await assert.rejects(confirmOnly.run(), /无法确认/);
    assert.equal(confirmOnly.files['record/record_' + uid + '.txt'], '');
    assert.equal(confirmOnly.report().results[0].status, 'unknown'); count++;

    const missing = fixture({missingImage: 'account'});
    await assert.rejects(missing.run(), /等待兑换界面超时/);
    assert(!missing.calls.some(call => Array.isArray(call) && call[0] === 'text')); count++;

    const writeFailure = fixture({codes: 'FIRSTCODE\nSECONDCODE', failWrite: 'results_'});
    await assert.rejects(writeFailure.run(), /保存兑换记录失败/);
    assert.equal(writeFailure.calls.filter(call => call[0] === 'text').length, 0); count++;
    const afterSubmit = fixture({codes: 'FIRSTCODE\nSECONDCODE', failAfterSubmit: 'results_'});
    await assert.rejects(afterSubmit.run(), /保存兑换记录失败/);
    assert.equal(afterSubmit.calls.filter(call => call[0] === 'text').length, 1);
    assert.equal(afterSubmit.report().results[0].status, 'redeemed'); count++;
    const recoveredReport = fixture({codes:'FIRSTCODE', lastRun:JSON.stringify(afterSubmit.report())});
    await recoveredReport.run(); assert.equal(recoveredReport.calls.length,0);
    assert(recoveredReport.files["record/results_"+uid+".log"].includes("FIRSTCODE")); count++;
    const recoveredLog = fixture({newJournal: JSON.stringify({uid,code:'TESTCODE',status:'already_redeemed'})+'\n'});
    await recoveredLog.run(); assert.equal(recoveredLog.calls.length,0); count++;
    assert(slow.files['record/results_'+uid+'.log'].includes('redeemed'));
    assert.equal(slow.files['record/results_'+uid+'.jsonl'],''); count++;


    const noClear = fixture({codes:'FIRSTCODE\nSECONDCODE', missingImage:'clear'});
    await noClear.run();
    assert.equal(noClear.report().status,'completed');
    assert.equal(noClear.report().results.length,2);
    assert.equal(noClear.calls.filter(c=>Array.isArray(c)&&c[0]==='click'&&c[1]==='go_to_redeem').length,2);
    assert(!noClear.calls.some(c=>Array.isArray(c)&&c[0]==='click'&&c[1]==='clear')); count++;
    const malformed = fixture({codes: 'TESTCODE,not-a-date'});
    await assert.rejects(malformed.run(), /截止时间格式/);
    assert.equal(malformed.calls.length, 0); count++;
    process.stdout.write(JSON.stringify({passed: count, scope: 'offline script logic; game UI is simulated'}) + '\n');
})().catch(error => { console.error(error); process.exitCode = 1; });
