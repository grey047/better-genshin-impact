import base64
import copy
import hashlib
import json
import os
from pathlib import Path
import tempfile
import uuid

source = Path(__file__).resolve().parent
work = source.parent
repo = Path(r"D:\Games\Genshin Impact Tools\BetterGI")
runtime = repo / "BetterGenshinImpact/bin/x64/Debug/net8.0-windows10.0.22621.0"
user = runtime / "User"
profile_path = user / "OneDragon/小号日常.json"
receipt_path = work / "nilou-daily-setup-result.json"

def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

def encode(value):
    return (json.dumps(value, ensure_ascii=False, indent=2) + "\n").encode("utf-8")

def replace(path, content):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, prefix=path.name + ".", suffix=".tmp", delete=False) as f:
        f.write(content)
        f.flush()
        os.fsync(f.fileno())
    temporary = Path(f.name)
    try:
        os.replace(temporary, path)
    finally:
        temporary.unlink(missing_ok=True)
    assert path.read_bytes() == content

original = profile_path.read_bytes()
profile = json.loads(original.decode("utf-8-sig"))
assert profile["RequiredUid"] == "611767492"
assert profile["PreExecutionScriptGroupName"] == "小号611767492"
assert profile["CompletionAction"] == "关闭游戏和软件"
config_original = (user / "config.json").read_bytes()
settings = json.loads(config_original.decode("utf-8-sig"))
assert settings["captureMode"] == "WindowsGraphicsCapture"
assert not settings["autoDomainConfig"]["autoArtifactSalvage"]
group = read(user / "ScriptGroup/小号队伍恢复.json")
group["name"] = "小号妮露养成"
group["index"] = 30
group["config"]["stopOnError"] = True
pathing = group["config"]["pathingConfig"]
pathing["partyName"] = "妮露养成"
pathing["guardianAvatarIndex"] = ""
pathing["guardianElementalSkillSecondInterval"] = "0"
pathing["guardianElementalSkillLongPress"] = False
fight = pathing["autoFightConfig"]
fight.update(strategyName="本地养成\\妮露养成-八重奥黛塔钟离七七", guardianAvatar="",
             guardianCombatSkip=False, guardianAvatarHold=False, pickDropsAfterFightEnabled=False,
             pickOreAfterFightEnabled=False, kazuhaPickupEnabled=False, qinDoublePickUp=False)
project = copy.deepcopy(group["projects"][0])
project.update(name="材料养成日常", folderName="LocalMaterialDaily", index=0,
               type="Javascript", status="Enabled", runNum=1, schedule="Daily",
               jsScriptSettingsObject={"requiredUid":"611767492", "partyName":"妮露养成",
                                       "expectedCharacters":"八重神子,奥黛塔,钟离,七七"})
group["projects"] = [project]

names = ["小号队伍恢复", "小号妮露养成", "领取每日奖励", "领取尘歌壶奖励", "小号自动兑换码", "领取邮件", "领取纪行奖励"]
name_to_id = {value:key for key, value in profile["TaskDefinitions"].items()}
new_id = str(uuid.uuid5(uuid.NAMESPACE_URL, "bettergi.local/611767492/nilou-material-daily"))
assert "小号妮露养成" not in name_to_id
name_to_id["小号妮露养成"] = new_id
profile["TaskDefinitions"][new_id] = "小号妮露养成"
profile["TaskEnabledList"] = {key:False for key in profile["TaskDefinitions"]}
for name in names:
    profile["TaskEnabledList"][name_to_id[name]] = True
active_ids = [name_to_id[name] for name in names]
profile["TaskOrder"] = active_ids + [key for key in profile["TaskOrder"] if key not in active_ids]
profile.update(NextTaskId="", PartyName="妮露养成", DailyRewardPartyName="妮露养成", DeferBattlePassRewards=True, MinResinToKeep=0)

code_dir = user / "JsScript/LocalMaterialDaily"
canonical = repo / "BuildScripts/LocalAutomation/NilouDaily"
assert not code_dir.exists() and not canonical.exists()
assert not (user / "ScriptGroup/小号妮露养成.json").exists()
verification = (source / "native-check/verify.log").read_text(encoding="utf-8-sig")
assert verification.startswith("PASS:")
plan = read(source / "plan.json")
assert plan["leylineCountry"] == "挪德卡莱"
assert plan["requiredDropUnits"] == 106
payloads = {}
for name in ("main.js","planner.js","party-check.js","manifest.json","plan.json"):
    payloads[code_dir / name] = (source / name).read_bytes()
for name in ("main.js","planner.js","party-check.js","manifest.json","plan.json","README.md","verify.cjs","deploy.py","妮露养成-八重奥黛塔钟离七七.txt"):
    payloads[canonical / name] = (source / name).read_bytes()
payloads[code_dir / "progress.json"] = encode(dict(planId=plan["id"],uid="611767492",phase="boss",collectedUnits=0,pendingBoss=None))
payloads[user / "AutoFight/本地养成/妮露养成-八重奥黛塔钟离七七.txt"] = (source / "妮露养成-八重奥黛塔钟离七七.txt").read_bytes()
payloads[user / "ScriptGroup/小号妮露养成.json"] = encode(group)

snapshot = dict(profilePath=str(profile_path), originalSha256=hashlib.sha256(original).hexdigest(),
                originalBase64=base64.b64encode(original).decode(), configSha256=hashlib.sha256(config_original).hexdigest(),
                activation="pending")
replace(work / "nilou-daily-config-before.json", encode(snapshot))
assert profile_path.read_bytes() == original and (user / "config.json").read_bytes() == config_original
for path, content in payloads.items():
    assert not path.exists()
    replace(path, content)
assert profile_path.read_bytes() == original
replace(profile_path, encode(profile))
assert (user / "config.json").read_bytes() == config_original
restored = read(profile_path)
actual = [restored["TaskDefinitions"][key] for key in restored["TaskOrder"] if restored["TaskEnabledList"][key]]
assert actual == names and not restored["TaskEnabledList"][name_to_id["合成树脂"]]
assert not restored["TaskEnabledList"][name_to_id["自动秘境"]]
assert read(code_dir / "progress.json")["phase"] == "boss"
report = dict(status="configured_offline_verified_live_test_pending", requiredUid="611767492", partyName="妮露养成",
              characters=["八重神子","奥黛塔","钟离","七七"], order=actual, plan=plan,
              profilePath=str(profile_path), nativeParserPassed=True, scriptChecksPassed=True,
              phase="boss", craftResinEnabled=False, gameStarted=False,
              writtenFiles={str(path):hashlib.sha256(content).hexdigest() for path,content in payloads.items()},
              profileSha256=hashlib.sha256(profile_path.read_bytes()).hexdigest())
replace(receipt_path, encode(report))
print(json.dumps({key:report[key] for key in ("status","order","craftResinEnabled","gameStarted")}, ensure_ascii=False))

