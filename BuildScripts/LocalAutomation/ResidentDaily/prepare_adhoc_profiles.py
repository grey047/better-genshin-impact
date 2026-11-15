from pathlib import Path
import json,re,copy,hashlib
r=Path(r'D:\Games\Genshin Impact Tools\BetterGI\BetterGenshinImpact\bin\x64\Debug\net8.0-windows10.0.22621.0')
out=Path(r'E:\DevCaches\BetterGI\resident-daily-20261115');dest=out/'stage/User/Pulonia/plans'
repo=r.parents[4]
def read(p):return json.loads(p.read_text(encoding='utf-8-sig'))
def save(p,v):p.parent.mkdir(parents=True,exist_ok=True);p.write_text(json.dumps(v,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
cfg=read(r/'User/config.json');schemas=read(out/'solo-schemas.json')
cat=Path(r'D:\Games\Genshin Impact Tools\BetterGI\BetterGenshinImpact\Pulonia\Services\PuloniaSettingCatalog.cs').read_text(encoding='utf-8-sig')
categories=dict(re.findall(r'public const string (\w+Category) = "([^"]+)";',cat))
bindings=re.findall(r'Define\((\w+Category), "([^"]+)", "([^"]+)"',cat)
def snake(k):return re.sub(r'(?<!^)(?=[A-Z])','_',k).lower()
def lowerkeys(v):return {snake(k):lowerkeys(x) for k,x in v.items()} if isinstance(v,dict) else [lowerkeys(x) for x in v] if isinstance(v,list) else v
def pascal(v):return {k[:1].upper()+k[1:]:pascal(x) for k,x in v.items()} if isinstance(v,dict) else v
def shared(config):
 party=config.get('pathingConfig',{});host={snake(k):pascal(v) for k,v in party.items()}
 result={'party.source':'fixed'}
 for category,name,path in bindings:
  value=host
  for part in path.split('.'):
   if not isinstance(value,dict) or part not in value:break
   value=value[part]
  else:result[categories[category]+'.'+name]=value
 return result
def group(name,id):
 g=read(r/'User/ScriptGroup'/f'{name}.json');children=[]
 for i,p in enumerate(sorted(g['projects'],key=lambda p:p['index'])):
  assert p['type']=='Javascript',(name,p['type'])
  children.append({'id':f'{id}_js{i}','name':p['name'],'task_type':'javascript','path':str(r/'User/JsScript'/p['folderName']),
   'is_enabled':p['status']=='Enabled','parameters':{'settings':p.get('jsScriptSettingsObject',{})},'policy':{'max_retries':0,'failure_behavior':'stop_plan'}})
 return {'id':id,'name':name,'task_type':'group','settings':shared(g.get('config',{})),'children':children}
def filter_schema(value,schema):
 if isinstance(value,dict):return {k:filter_schema(v,schema['properties'][k]) for k,v in value.items() if k in schema.get('properties',{})}
 return value
mapping={'领取邮件':'claim_mail','领取纪行奖励':'claim_battle_pass','领取每日奖励':'claim_daily_rewards','自动秘境':'auto_domain'}
report=[]
for p in (r/'User/OneDragon').glob('*.json'):
 if p.stem in ['小号日常','小号狗粮','默认配置']:continue
 old=read(p);key=hashlib.sha256(p.stem.encode()).hexdigest()[:12];nodes=[]
 for i,k in enumerate(old['TaskOrder']):
  if not old['TaskEnabledList'].get(k):continue
  name=old['TaskDefinitions'][k];id=f't_a{key}_{i}'
  if name not in mapping:nodes.append(group(name,id));continue
  type=mapping[name];params={}
  if type=='claim_daily_rewards':params={'country':old.get('AdventurersGuildCountry','蒙德'),'party_name':old.get('DailyRewardPartyName',''),'defer_battle_pass_rewards':old.get('DeferBattlePassRewards',False)}
  if type=='auto_domain':
   params=filter_schema(lowerkeys(cfg['autoDomainConfig']),schemas['solo.auto_domain'])
   params.update({'party_name':old['PartyName'],'domain_name':old['DomainName'],'sunday_selected_value':old['SundayEverySelectedValue'],
                  'combat_strategy_path':cfg['autoFightConfig']['strategyName'],'target_items':[]})
  nodes.append({'id':id,'name':name,'task_type':'solo.'+type,'parameters':params,'policy':{'max_retries':0,'failure_behavior':'stop_plan'}})
 name='临时·'+old['Name']
 plan={'id':'p_adhoc_'+key,'schema_version':4,'revision':0,'name':name,'purpose':1,'account_id':'acc_ye88q0vdmk1x5c7f','triggers':[],
  'description':f'手动执行，来源旧配置{old["Name"]}。旧文件和脚本记录保留；仅迁移原本启用的任务，原禁用步骤仍保留在旧配置。此手动配置无关闭游戏/软件或定时触发。',
  'root_task':{'id':'t_a'+key,'name':name,'task_type':'group','children':nodes,'policy':{'timeout_seconds':7200,'max_retries':0,'failure_behavior':'stop_plan'}}}
 save(dest/(plan['id']+'.json'),plan);report.append({'source':str(p),'id':plan['id'],'name':name,'enabledTasks':[n['name'] for n in nodes]})
# Existing dogfood country composition stays a manual one-dragon profile; do not reset its holds or CD.
save(dest/'p_small_artifact_countries.json',read(r/'User/Pulonia/plans/p_small_artifact_countries.json'))
tool=read(r/'User/Pulonia/plans/p_artifact_return_ui.json');tool.update(purpose=1,name='工具·返回主界面',revision=tool.get('revision',0)+1);save(dest/'p_artifact_return_ui.json',tool)
boot=read(dest/'p_resident_account_prepare.json');boot['purpose']=1;boot['name']='工具·小号账号准备';save(dest/'p_resident_account_prepare.json',boot)
save(out/'adhoc-migration.json',report)
print('Prepared',len(report),'manual profiles, preserving old profiles and all script records')
