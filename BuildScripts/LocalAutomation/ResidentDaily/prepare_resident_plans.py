from pathlib import Path
import json,copy,hashlib,os,shutil
r=Path(r'D:\Games\Genshin Impact Tools\BetterGI\BetterGenshinImpact\bin\x64\Debug\net8.0-windows10.0.22621.0')
out=Path(r'E:\DevCaches\BetterGI\resident-daily-20261115');stage=out/'stage'
def read(p):return json.loads(p.read_text(encoding='utf-8-sig'))
def save(p,value):p.parent.mkdir(parents=True,exist_ok=True);p.write_text(json.dumps(value,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
def policy(seconds=1800):return {'timeout_seconds':seconds,'max_retries':0,'failure_behavior':'stop_plan'}
def js(id,name,folder,settings):return {'id':id,'name':name,'task_type':'javascript','path':str(r/'User/JsScript'/folder),'parameters':{'settings':settings},'policy':policy()}
def solo(id,name,type,params={}):return {'id':id,'name':name,'task_type':'solo.'+type,'parameters':params,'policy':policy()}
flow=read(r/'User/OneDragon/小号日常.json');cfg=read(r/'User/config.json');styg=cfg['autoStygianOnslaughtConfig']
assert flow['RequiredUid']=='611767492' and styg['bossNum']==1
usage=styg['resinUsage'];assert usage['originalTier']=='Prefer40' and usage['mode']=='Exhaust'
assert not usage['allowed']['transient'] and not usage['allowed']['fragile']
nodes=[]
restore=read(r/'User/ScriptGroup/小号队伍恢复.json')['projects'][0]
nodes.append(js('t_daily_restore','队伍恢复',restore['folderName'],restore['jsScriptSettingsObject']))
nodes.append(solo('t_daily_stygian','幽境危战·困难第一间','auto_stygian_onslaught',{
 'boss_num':1,'strategy_name':styg['strategyName'],'combat_script_bag_path':styg['strategyName'],
 'fight_team_name':'','auto_artifact_salvage':False,'resin_usage':{
  'mode':'Exhaust','run_count':1,'allowed':usage['allowed'],'counts':usage['counts'],'original_tier':'Prefer40'}}))
nodes.append(solo('t_daily_rewards','每日奖励与探索派遣','claim_daily_rewards',{
 'country':flow['AdventurersGuildCountry'],'party_name':flow['DailyRewardPartyName'],'defer_battle_pass_rewards':True}))
nodes.append(solo('t_daily_teapot','尘歌壶奖励与优先级采购','serenitea_pot_rewards',{
 'teleport_type':flow['SereniteaPotTpType'],'secret_treasure_objects':flow['SecretTreasureObjects'],'strict_purchase_priority':True}))
nodes.append(js('t_daily_codes','小号兑换码','LocalAutoCode',{'requiredUid':'611767492'}))
nodes.append(solo('t_daily_mail','领取邮件','claim_mail'))
nodes.append(solo('t_daily_battlepass','领取纪行','claim_battle_pass'))
nodes.append(solo('t_daily_check','核验每日奖励最终状态','check_daily_rewards'))
plan={'id':'p_resident_small_daily','schema_version':4,'revision':0,'name':'常驻·小号日常','purpose':0,
 'description':'普通桌面每日06:00，由现有Codex自动任务调用固定入口；不另设原生定时。UID611767492，完成后由入口保存回执并关闭当前普通桌面的游戏和BetterGI。',
 'account_id':'acc_ye88q0vdmk1x5c7f','triggers':[],
 'root_task':{'id':'t_daily','name':'小号日常','task_type':'group','policy':policy(7200),'children':nodes}}
save(stage/'User/Pulonia/plans/p_resident_small_daily.json',plan)
switch=read(r/'User/ScriptGroup/小号611767492.json')['projects'][0]
switch_settings=copy.deepcopy(switch['jsScriptSettingsObject']);switch_settings['skipIfUidMatches']=True
bootstrap={'id':'p_resident_account_prepare','schema_version':4,'revision':0,'name':'系统·小号账号准备','purpose':0,
 'description':'日常入口的账号准备：复用现有换号脚本，UID相同跳过，最终校验611767492；本计划不消耗资源。',
 'account_id':None,'triggers':[], 'root_task':{'id':'t_account_prepare','name':'小号账号准备','task_type':'group','policy':policy(600),'children':[
 solo('t_account_mainui','返回主界面','return_main_ui'),
 js('t_account_switch','必要时切换小号',switch['folderName'],switch_settings),
 js('t_account_verify','核验小号UID','LocalDailyAccountGuard',{'requiredUid':'611767492'})]}}
save(stage/'User/Pulonia/plans/p_resident_account_prepare.json',bootstrap)
guard=r/'User/JsScript/LocalDailyAccountGuard';before=out/'before/User/JsScript/LocalDailyAccountGuard'
assert not guard.exists(),'New account guard already exists; inspect before overwriting'
guard.mkdir(parents=True)
save(guard/'manifest.json',{'manifest_version':1,'name':'日常账号核验','version':'1.0.0','bgi_version':'0.67.0','description':'只核验指定UID，不执行资源任务。','authors':[{'name':'Local integration'}],'main':'main.js','saved_files':['last-run.json']})
(guard/'main.js').write_text('''(async function () {
    const required = String(settings.requiredUid || "");
    const receipt = { startedAt: new Date().toISOString(), requiredUid: required, status: "running" };
    try {
        if (!/^[1-9]\\d{8}$/.test(required)) throw new Error("目标UID无效");
        await genshin.returnMainUi();
        let actual = "";
        for (let i = 0; i < 3; i++) {
            actual = String(await genshin.uid());
            if (actual === required) break;
            await sleep(800);
        }
        receipt.actualUid = actual;
        if (actual !== required) throw new Error(`账号不符：${actual}，目标${required}；禁止后续资源任务`);
        receipt.status = "verified";
        log.info(`[DAILY_ACCOUNT] 小号UID校验通过：${actual}`);
    } catch (error) { receipt.status = "failed"; receipt.error = String(error); throw error; }
    finally { receipt.finishedAt = new Date().toISOString(); file.writeTextSync("last-run.json", JSON.stringify(receipt, null, 2)); }
})();
''',encoding='utf-8')
# Only the new optional setting activates this branch; all old callers retain their behavior.
p=r/'User/JsScript/SwitchAccountMultipleMode/main.js';raw=p.read_text(encoding='utf-8-sig');assert '[DAILY_ACCOUNT] 当前UID已匹配' not in raw
b=out/'before/User/JsScript/SwitchAccountMultipleMode/main.js';b.parent.mkdir(parents=True,exist_ok=True);b.write_bytes(p.read_bytes())
marker='(async function () {';assert raw.count(marker)==1
raw=raw.replace(marker,marker+'''
    if (settings.skipIfUidMatches && String(await genshin.uid()) === String(settings.uid)) {
        log.info("[DAILY_ACCOUNT] 当前UID已匹配，跳过重复切号");
        return;
    }
''',1)
tmp=p.with_name('main.js.resident-tmp');tmp.write_text(raw,encoding='utf-8');os.replace(tmp,p)
# Move existing manual plans into the One Dragon profile selector, keeping their identities and records.
for p in (r/'User/Pulonia/plans').glob('p_night_*.json'):
 j=read(p);j['purpose']=1;j['triggers']=[];j['revision']=j.get('revision',0)+1;j['name']='临时·'+j['name'];j['account_id']='acc_ye88q0vdmk1x5c7f'
 save(stage/'User/Pulonia/plans'/p.name,j)
print('Staged resident daily, account preparation and existing manual-plan classification; added UID-only guard')
