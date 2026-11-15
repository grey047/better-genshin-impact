from pathlib import Path
import json,hashlib,os,shutil,subprocess,xml.etree.ElementTree as ET
from datetime import datetime,timezone
r=Path(r'D:\Games\Genshin Impact Tools\BetterGI\BetterGenshinImpact\bin\x64\Debug\net8.0-windows10.0.22621.0')
out=Path(r'E:\DevCaches\BetterGI\resident-daily-20261115')
def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def save(p,x):p.parent.mkdir(parents=True,exist_ok=True);p.write_text(json.dumps(x,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
def replace(src,dst):
 dst.parent.mkdir(parents=True,exist_ok=True)
 if dst.exists():
  b=out/'before'/dst.relative_to(r);b.parent.mkdir(parents=True,exist_ok=True)
  if not b.exists():shutil.copy2(dst,b)
 t=dst.with_name(dst.name+'.resident-tmp');t.write_bytes(src.read_bytes());os.replace(t,dst)
 assert sha(dst)==sha(src)
test=ET.parse(out/'tests/resident-fixed-candidate.trx').getroot().find('{*}ResultSummary/{*}Counters').attrib
assert test['passed']=='382' and test['failed']=='0'
validated=json.loads((out/'native-plan-validation.json').read_text(encoding='utf-8'));assert len(validated)==17 and all(x['prepared'] for x in validated)
# Protect actual game ledgers and authored routes; only native execution changes their state.
protected={}
for folder in ['User/JsScript/LocalAutoCode/record','User/JsScript/LocalMaterialDaily','User/JsScript/LocalArtifactRoutes/CDInfo','User/JsScript/LocalArtifactRoutes/records','User/JsScript/LocalArtifactRoutes/assets/ArtifactsPath']:
 for p in (r/folder).rglob('*'):
  if p.is_file():protected[str(p.relative_to(r))]=sha(p)
save(out/'protected-before.json',protected)
changes=json.loads((out/'program-replacement-plan.json').read_text(encoding='utf-8'))
assert len(changes)==7
for f in changes:assert sha(r/f['path'])==f['before'],f['path']
for f in changes:replace(out/'publish'/f['path'],r/f['path'])
plans=[]
for src in (out/'stage/User/Pulonia/plans').glob('*.json'):
 replace(src,r/'User/Pulonia/plans'/src.name);j=json.loads(src.read_text(encoding='utf-8'));plans.append({'id':j['id'],'name':j['name'],'purpose':j.get('purpose',0)})
for rel,h in protected.items():assert sha(r/rel)==h,rel
manifest={'preparedAt':datetime.now(timezone.utc).isoformat(),'programSha256':sha(r/'BetterGI.dll'),
 'planId':'p_resident_small_daily','preparePlanId':'p_resident_account_prepare','uid':'611767492','desktop':'ordinary','closeAfterRun':True,
 'onlySchedule':'Codex automation-2 daily 06:00 America/New_York','plans':plans,'nativeSchemaAndBuilderVerified':True,'regressionPassed':382,'gameRunPerformed':False}
save(r/'User/resident-daily-manifest.json',manifest);save(out/'deployment.json',manifest)
source=Path(r'D:\Games\Genshin Impact Tools\BetterGI\BuildScripts\LocalAutomation\ResidentDaily');source.mkdir(parents=True,exist_ok=True)
for file in ['run_bettergi_resident_daily.ps1','resident-daily-plan.md','prepare_resident_code.py','prepare_resident_plans.py','prepare_adhoc_profiles.py','deploy_resident_daily.py']:
 shutil.copyfile(file,source/file)
print('Deployed 7 program files and 17 plan files; protected',len(protected),'ledger/route files unchanged')
