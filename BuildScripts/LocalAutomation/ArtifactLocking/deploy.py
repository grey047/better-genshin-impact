"""Install the reviewed upstream lock-plan script with account/key safeguards."""
import argparse
import hashlib
import json
import shutil
from pathlib import Path


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


def once(text, old, new):
    if text.count(old) != 1:
        raise ValueError('Unexpected upstream baseline: ' + old[:90])
    return text.replace(old, new)



def adapt_entry(source):
    # Keep upstream navigation; adapt canonical set accounting and the local run receipt.
    source = once(source, 'async function main() {', 'async function main(runState) {')
    source = once(source, '        if (setConfig) {\n          log.info', '''        if (setConfig) {
          if (finishedSetNames.has(setConfig.set_name)) {
            log.debug("套装「{name}」已按标准名称处理，跳过重复OCR结果", setConfig.set_name);
            continue;
          }
          log.info''')
    source = once(source, '  // 输出结果汇总', '''  configuredSets = [...new Set(configuredSets)];
  skippedSets = [...new Set(skippedSets)];
  failedSets = [...new Set(failedSets)];

  // 输出结果汇总''')
    for old, new in [
        ('  keyPress("I")\n  await sleep(DELAY_LONG);',
         '  keyPress("I")\n  await sleep(Math.max(DELAY_LONG, 5000));'),
        ('  click(671, 46);\n  await sleep(DELAY_MEDIUM);',
         '  click(671, 46);\n  await sleep(Math.max(DELAY_MEDIUM, 3000));'),
        ('  click(394, 1017);\n  await sleep(DELAY_LONG);',
         '  click(394, 1017);\n  await sleep(Math.max(DELAY_LONG, 3000));'),
        ('    click(result.x, result.y);\n    await sleep(DELAY_LONG);',
         '    click(result.x, result.y);\n    await sleep(Math.max(DELAY_LONG, 3000));'),
    ]:
        source = once(source, old, new)
    source = once(source, '  log.info("[ARTIFACT_LOCK] 配置完成，UID复核通过；未执行分解、摧毁或快速解锁。");',
        '  log.info("[ARTIFACT_LOCK] 配置完成，UID复核通过；未执行分解、摧毁或快速解锁。");\n  return {...runResult, status: "configured_uid_verified"};')
    source = once(source, '\nmain();', """
async function runChecked() {
  const runState = {};
  const startedAt = new Date().toISOString();
  const attempt = {requiredUid: String(settings.requiredUid || ""), selectedSets: Array.from(settings.artifactSets || []),
    startedAt, sourceVersion: "1.0.3", salvageExecuted: false};
  await file.writeText("last-run.json", JSON.stringify({...attempt, status: "running"}, null, 2));
  try {
    const result = await main(runState);
    if (!result || result.status !== "configured_uid_verified") throw new Error("锁定配置未完成，详见前面的失败日志");
  } catch (error) {
    const message = String(error && error.message || error);
    log.error(`[ARTIFACT_LOCK] 失败终止 error=${message}`);
    try {
      await file.writeText("last-run.json", JSON.stringify({...attempt, ...runState.result, status: "failed",
        error: message, completedAt: new Date().toISOString()}, null, 2));
    } catch (writeError) { log.warn("锁定失败回执写入失败，保留原始异常"); }
    throw error;
  }
}
runChecked();""")
    return source


def adapt_library(source):
    # Record the existing OCR input on title failure; do not capture again or change UI flow.
    hook = """    if (targetText === "圣遗物") {
      try {
        const prefix = "diagnostics/artifact-title";
        const recognition = RecognitionObject.ocrThis;
        const texts = [];
        for (let i = 0; i < ocrResultList.count; i++) texts.push(String(ocrResultList[i].text));
        const report = {
          recordedAt: new Date().toISOString(), targetText, texts,
          requestedCrop: {x: x1, y: y1, width: x2 - x1, height: y2 - y1},
          screen: {width: screen.width, height: screen.height, matWidth: screen.srcMat.width, matHeight: screen.srcMat.height},
          crop: {width: searchRegion.width, height: searchRegion.height, matWidth: searchRegion.srcMat.width, matHeight: searchRegion.srcMat.height},
          recognition: {type: String(recognition.recognitionType), roi: String(recognition.regionOfInterest),
            referenceSize: String(recognition.referenceImageSize), referenceBox: String(recognition.referenceBoundingBox),
            searchOptions: String(recognition.searchOptions)},
          files: {frame: prefix + "-frame.png", crop: prefix + "-crop.png"}
        };
        report.frameSaved = file.writeImageSync(report.files.frame, screen.srcMat);
        report.cropSaved = file.writeImageSync(report.files.crop, searchRegion.srcMat);
        const reportSaved = file.writeTextSync(prefix + "-failure.json", JSON.stringify(report, null, 2));
        log.warn(`[ARTIFACT_LOCK_OCR] 原始失败输入已记录 frame=${report.frameSaved} crop=${report.cropSaved} report=${reportSaved}；diagnostics/artifact-title-failure.json`);
      } catch (error) { log.warn(`[ARTIFACT_LOCK_OCR] 诊断写入失败：${String(error && error.message || error)}`); }
    }

"""
    return once(source, '    // 如果遍历完所有结果都未找到，返回 null', hook + '    // 如果遍历完所有结果都未找到，返回 null')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--upstream', type=Path, required=True)
    parser.add_argument('--runtime', type=Path, required=True)
    parser.add_argument('--receipt', type=Path, required=True)
    parser.add_argument('--update-entry', action='store_true')
    args = parser.parse_args()
    upstream, runtime = args.upstream.resolve(), args.runtime.resolve()
    target = '611767492'
    folder = 'LocalArtifactLockingSettings'
    destination = runtime / 'User/JsScript' / folder
    if destination.exists() and not args.update_entry:
        raise ValueError('Installed package already exists; inspect before changing it.')
    required = ['main.js', 'lib.js', 'manifest.json', 'settings.json', 'ui_coordinates.json', '圣遗物锁定方案信息.json']
    for name in required:
        if not (upstream / name).is_file():
            raise FileNotFoundError(name)
    manifest = read(upstream / 'manifest.json')
    assert manifest['version'] == '1.0.3'
    rules = read(upstream / '圣遗物锁定方案信息.json')
    assert len(rules) == 46
    settings = read(runtime / 'User/config.json')
    assert settings['keyBindingsConfig']['openInventory'] == 73
    assert settings['autoDomainConfig']['autoArtifactSalvage'] is False
    account = read(runtime / 'User/ScriptGroup/小号611767492.json')
    assert len(account['projects']) == 1
    switch = account['projects'][0]
    assert switch['folderName'] == 'SwitchAccountMultipleMode'
    assert switch['jsScriptSettingsObject']['uid'] == target

    source = (upstream / 'main.js').read_text(encoding='utf-8-sig')
    source = once(source, 'async function main() {', '''async function main() {
  const requiredUid = String(settings.requiredUid || "");
  if (requiredUid !== "611767492") throw new Error("锁定方案入口缺少正确的小号UID保护");
  async function verifyUid(stage) {
    await genshin.returnMainUi();
    let actual = "";
    for (let attempt = 0; attempt < 5; attempt++) {
      actual = String(await genshin.uid());
      if (actual === requiredUid) break;
      if (attempt < 4) await sleep(700);
    }
    log.info(`[ARTIFACT_LOCK] stage=${stage} actualUid=${actual} requiredUid=${requiredUid}`);
    if (actual !== requiredUid) throw new Error(`锁定方案UID校验失败，期望${requiredUid}，实际${actual}`);
  }
  await verifyUid("before");''')
    source = once(source, 'keyPress("B")', 'keyPress("I")')
    source = once(source, '      log.error("未找到「新建锁定方案」按钮");\n      continue;',
        '      throw new Error("未找到新建锁定方案按钮，停止以防继续误点");')
    source = once(source, '            log.error("套装「{name}」处理失败（执行过程中出现错误）", setConfig.set_name);',
        '            throw new Error(`套装${setConfig.set_name}配置失败，立即停止后续操作`);')
    source = once(source, '  log.info("所有套装配置完成！");', '''  const completedSetNames = new Set([...configuredSets, ...skippedSets]);
  const missingSelectedSets = selectedSets.filter(name => !completedSetNames.has(findSetConfig(name, config)?.set_name || name));
  const runResult = runState.result = {
    requiredUid, configuredSets, skippedSets, failedSets, notFoundSets, missingSelectedSets,
    sourceVersion: "1.0.3", sourceCommit: "38fd280c3f3f611c32652331dcf14dbb7ca01b78",
    overwriteExisting: Boolean(overwriteExisting), salvageExecuted: false,
    completedAt: new Date().toISOString()
  };
  if (failedSets.length || notFoundSets.length || missingSelectedSets.length) {
    await file.writeText("last-run.json", JSON.stringify({...runResult, status: "incomplete"}, null, 2));
    throw new Error("锁定方案未完整配置，详见原生日志与last-run.json");
  }
  await verifyUid("after");
  await file.writeText("last-run.json", JSON.stringify({...runResult, status: "configured_uid_verified"}, null, 2));
  log.info("[ARTIFACT_LOCK] 配置完成，UID复核通过；未执行分解、摧毁或快速解锁。");''')
    source = adapt_entry(source)
    library = adapt_library((upstream / 'lib.js').read_text(encoding='utf-8-sig'))
    preserved = {}
    for parent in ['User/OneDragon', 'User/ScriptGroup']:
        for path in (runtime / parent).glob('*.json'):
            preserved[str(path)] = hashlib.sha256(path.read_bytes()).hexdigest()
    preserved[str(runtime / 'User/config.json')] = hashlib.sha256((runtime / 'User/config.json').read_bytes()).hexdigest()
    if args.update_entry:
        assert destination.is_dir(), 'Existing installed package required'
        old_rules = (destination / '圣遗物锁定方案信息.json').read_bytes()
        staged_main = destination / 'main.js.tmp'
        staged_main.write_text(source, encoding='utf-8')
        staged_library = destination / 'lib.js.tmp'
        staged_library.write_text(library, encoding='utf-8')
        staged_library.replace(destination / 'lib.js')
        staged_main.replace(destination / 'main.js')
        assert (destination / '圣遗物锁定方案信息.json').read_bytes() == old_rules
        assert all(hashlib.sha256(Path(path).read_bytes()).hexdigest() == value for path, value in preserved.items())
        write(args.receipt, {'EntryUpdated': True, 'RulesUnchanged': True,
            'ExistingConfigurationPreserved': True, 'Runtime': str(runtime),
            'MainSha256': hashlib.sha256((destination / 'main.js').read_bytes()).hexdigest(),
            'LibrarySha256': hashlib.sha256((destination / 'lib.js').read_bytes()).hexdigest(),
            'FailedTitleDiagnostics': True, 'EntryFlow': 'upstream_simple',
            'EntryWaitMinimumMs': [5000, 3000, 3000, 3000],
            'LiveVerified': False, 'GameRestarted': False})
        print('Entry update installed; rules and existing groups preserved; game was not restarted.')
        return
    destination.mkdir(parents=True)
    for name in required + ['README.md']:
        shutil.copy2(upstream / name, destination / name)
    (destination / 'main.js').write_text(source, encoding='utf-8')
    (destination / 'lib.js').write_text(library, encoding='utf-8')
    manifest['name'] = '小号圣遗物锁定方案（原规则）'
    manifest['description'] += '；本地适配背包I、小号UID前后校验、失败停止，不分解圣遗物。'
    write(destination / 'manifest.json', manifest)
    ui = read(destination / 'settings.json')
    ui.append({'name':'requiredUid','type':'input-text','label':'仅此小号UID可配置','default':target})
    write(destination / 'settings.json', ui)
    existing = [read(path).get('index', 0) for path in (runtime / 'User/ScriptGroup').glob('*.json')]
    groups = []
    for offset, (name, selections) in enumerate([
        ('小号锁定方案试跑', ['炉火融炼之心']),
        ('小号锁定方案', ['全选']),
    ], 1):
        path = runtime / 'User/ScriptGroup' / (name + '.json')
        if path.exists():
            raise ValueError('Unexpected existing group: ' + name)
        project = {'name':'配置圣遗物锁定方案','folderName':folder,'type':'Javascript',
            'status':'Enabled','schedule':'Daily','runNum':1,'index':1,
            'allowJsNotification':False,'allowJsHTTPHash':'',
            'jsScriptSettingsObject':{'requiredUid':target,'artifactSets':selections,
                'overwriteExisting':False,'delayMultiplier':'1.6'}}
        copied_switch = json.loads(json.dumps(switch))
        copied_switch['index'] = 0
        group = {'index':max(existing,default=0)+offset,'name':name,
            'config':{'stopOnError':True,'pathingConfig':{'enabled':False,
                'autoFightEnabled':False,'autoPickEnabled':False,'autoSkipEnabled':False,'autoRunEnabled':False}},
            'projects':[copied_switch,project]}
        write(path, group)
        groups.append(str(path))
    assert (destination/'圣遗物锁定方案信息.json').read_bytes()==(upstream/'圣遗物锁定方案信息.json').read_bytes()
    assert all(hashlib.sha256(Path(path).read_bytes()).hexdigest()==value for path,value in preserved.items())
    write(args.receipt, {'Package':str(destination),'Groups':groups,'RequiredUid':target,
        'SourceCommit':'38fd280c3f3f611c32652331dcf14dbb7ca01b78','Version':'1.0.3',
        'RulesUnchanged':True,'RulesSha256':hashlib.sha256((destination/'圣遗物锁定方案信息.json').read_bytes()).hexdigest(),
        'InventoryKey':'I','DelayMultiplier':1.6,'OverwriteExisting':False,
        'DailyConfigurationPreserved':True,'PreservedSha256':preserved,'LiveVerified':False})
    print(json.dumps({'Package':str(destination),'Groups':groups,'RulesUnchanged':True,'GameStarted':False},ensure_ascii=False,indent=2))


if __name__ == '__main__':
    main()
