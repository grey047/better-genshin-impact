const fs = require('fs');
const path = require('path');
const vm = require('vm');
const assert = require('assert/strict');
const mainPath = process.argv[2];
if (!mainPath) throw Error('Usage: node test_summary.cjs <deployed main.js>');
const readJson = name => JSON.parse(fs.readFileSync(name, 'utf8').replace(/^\uFEFF/, ''));
const source = fs.readFileSync(mainPath, 'utf8');
const definitions = source.replace(/^import .*;\r?\n/gm, '').replace(/\nrunChecked\(\);\s*$/, '');
const rules = readJson(path.join(path.dirname(mainPath), '圣遗物锁定方案信息.json'));
const fixture = readJson(path.join(__dirname, 'summary-duplicate-fixture.json'));
const start = source.indexOf('  configuredSets = [...new Set(configuredSets)];');
const end = source.indexOf('  await verifyUid("after");', start);
assert(start >= 0 && end > start);
const summary = source.slice(start, end);
function base() {
  const writes = [];
  return {writes, settings:{delayMultiplier:'1.6',requiredUid:'611767492',artifactSets:[]},
    log:{info(){},debug(){},warn(){},error(){}},
    file:{async writeText(name,text){writes.push(JSON.parse(text));}}};
}
async function summarize(data) {
  const env = {...base(), fixture:data, config:rules};
  return vm.runInNewContext(definitions + `\n(async () => {
    let {configuredSets, skippedSets, selectedSets, failedSets = [], notFoundSets = []} = fixture;
    const runState = {}, requiredUid = '611767492', overwriteExisting = false;
    ${summary}
    return runResult;
  })()`, env);
}
(async () => {
  const actual = await summarize(fixture);
  assert.equal(actual.configuredSets.length, 10);
  assert.equal(actual.skippedSets.length, 36);
  assert.equal(actual.missingSelectedSets.length, 0);
  // Raw counts still total 46 here, but a duplicate must not mask the missing set.
  await assert.rejects(summarize({...fixture, configuredSets:fixture.configuredSets.slice(1)}));
  await assert.rejects(summarize({...fixture, failedSets:['海染砗磲']}));
  const alias = await summarize({...fixture, selectedSets:fixture.selectedSets.map(x => x === '海染砗磲' ? '海染碎磲' : x)});
  assert.equal(alias.missingSelectedSets.length, 0);

  const failed = base();
  await assert.rejects(vm.runInNewContext(definitions + `
    main = async state => { state.result = {configuredSets:['已保存'], skippedSets:['已有'], missingSelectedSets:['未处理']}; throw Error('probe failure'); };
    runChecked();`, failed));
  assert.equal(failed.writes.at(-1).status, 'failed');
  assert.deepEqual(failed.writes.at(-1).configuredSets, ['已保存']);
  assert.deepEqual(failed.writes.at(-1).missingSelectedSets, ['未处理']);

  const env = base(), calls = [];
  const tinyRules = [{set_name:'海染砗磲',alias:['海染']},{set_name:'另一套'}];
  env.settings.artifactSets = ['海染砗磲','另一套'];
  env.file.readText = async name => JSON.stringify(name === 'ui_coordinates.json' ? {} : tinyRules);
  env.genshin = {width:1920,height:1080,async returnMainUi(){},async uid(){return 611767492;}};
  env.RecognitionObject = {ocrThis:{}};
  env.sleep = async () => {};
  env.keyPress = () => {};
  env.click = () => {};
  env.findTextInRegion = () => ({x:1,y:1});
  env.recordConfigured = name => calls.push(name);
  const rows = Object.assign(['海染砗磲','海染碎磲','另一套'].map(text => ({text,x:1,y:1})), {count:3});
  env.captureGameRegion = () => ({deriveCrop:() => ({findMulti:() => rows,dispose(){}}),dispose(){}});
  await vm.runInNewContext(definitions + `
    configureArtifactSet = async cfg => {recordConfigured(cfg.set_name); return false;};
    runChecked();`, env);
  assert.deepEqual(calls, ['海染砗磲','另一套']);
  assert.equal(env.writes.at(-1).status, 'configured_uid_verified');
  assert.equal(env.writes.at(-1).skippedSets.length, 2);
  console.log('6 regression checks passed: observed duplicate, true missing, explicit failure, alias coverage, failure receipt, canonical traversal. UI/OCR/input were simulated.');
})().catch(error => {console.error(error); process.exitCode=1;});
