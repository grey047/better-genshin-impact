"""Install the AutoCode adapter without starting BetterGI; preserve code/history data."""
import argparse
import copy
import hashlib
import json
import shutil
from datetime import datetime, timezone
from pathlib import Path
from uuid import NAMESPACE_URL, uuid5

UID = "611767492"
GROUP = "小号自动兑换码"
FOLDER = "LocalAutoCode"
DAILY = ["小号队伍恢复", "合成树脂", "领取每日奖励", "自动秘境", "领取尘歌壶奖励", "领取纪行奖励"]


def load(path):
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def save_text(path, text):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_name(path.name + ".tmp")
    temp.write_text(text, encoding="utf-8")
    temp.replace(path)


def save(path, value):
    save_text(path, json.dumps(value, ensure_ascii=False, indent=2) + "\n")


def seed_data(target, seed):
    if seed["uid"] != UID or seed["server"] != "America":
        raise ValueError("Seed account mismatch")
    rows = {}
    codes_path = target / "codes.txt"
    for line in codes_path.read_text(encoding="utf-8-sig").splitlines():
        if line.strip() and not line.lstrip().startswith("#"):
            rows[line.split(",")[0].strip().upper()] = line.strip()
    for entry in seed["codes"]:
        code = entry["code"]
        if not code.isascii() or not code.isalnum():
            raise ValueError("Invalid code")
        rows[code.upper()] = code + ("," + entry["expiresAt"] if entry.get("expiresAt") else "")
    save_text(codes_path, "\n".join(rows.values()) + "\n")
    sources_path = target / "codes-sources.json"
    sources = load(sources_path) if sources_path.exists() else {"codes": []}
    source_codes = {entry["code"].upper(): entry for entry in sources["codes"]}
    source_codes.update({entry["code"].upper(): entry for entry in seed["codes"]})
    sources.update(updatedAt=seed["confirmedAt"], server="America", codes=list(source_codes.values()))
    save(sources_path, sources)

    record = target / "record" / ("record_" + UID + ".txt")
    existing = [line.strip() for line in record.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
    seen = {code.upper() for code in existing}
    journal = target / "record" / ("results_" + UID + ".jsonl")
    journal_text = journal.read_text(encoding="utf-8-sig")
    new_results = []
    for entry in seed["codes"]:
        if entry["code"].upper() in seen:
            continue
        if entry.get("status") != "user_confirmed_redeemed":
            raise ValueError("Seeding a redeemed state requires explicit user confirmation")
        existing.append(entry["code"])
        seen.add(entry["code"].upper())
        new_results.append(json.dumps({
            "uid": UID, "server": "America", "code": entry["code"],
            "status": "user_confirmed_redeemed", "at": seed["confirmedAt"],
            "source": seed["confirmation"],
        }, ensure_ascii=False))
    # Journal first, then the compatibility text record; both are independently readable.
    if new_results:
        save_text(journal, journal_text + "\n".join(new_results) + "\n")
        save_text(record, "\n".join(existing) + "\n")
    return len(new_results)


def install(runtime, source, seed=None):
    runtime, source = Path(runtime).resolve(), Path(source).resolve()
    profile_path = runtime / "User/OneDragon/小号日常.json"
    profile = load(profile_path)
    if profile.get("RequiredUid") != UID or profile.get("PreExecutionScriptGroupName") != "小号611767492":
        raise ValueError("Daily UID guard differs")
    if profile.get("CompletionAction") != "关闭游戏和软件":
        raise ValueError("Unexpected completion action")
    previous_order = [profile["TaskDefinitions"][key] for key in profile["TaskOrder"]
                      if profile["TaskEnabledList"].get(key, False)]
    retained = [name for name in previous_order if name not in (GROUP, "领取邮件")]
    if retained != DAILY:
        raise ValueError("Daily tasks changed; inspect instead of overwriting")
    base_group = load(runtime / "User/ScriptGroup/小号队伍恢复.json")
    group_path = runtime / ("User/ScriptGroup/" + GROUP + ".json")
    if group_path.exists():
        group = load(group_path)
        if len(group["projects"]) != 1 or group["projects"][0]["folderName"] != FOLDER:
            raise ValueError("Existing script group is not this integration")
        if group["projects"][0]["jsScriptSettingsObject"].get("requiredUid") != UID:
            raise ValueError("Existing script group UID changed")
    else:
        group = copy.deepcopy(base_group)
        group.update(name=GROUP, index=90)
        project = copy.deepcopy(base_group["projects"][0])
        project.update(name=GROUP, folderName=FOLDER, index=0, type="Javascript",
                       status="Enabled", schedule="Daily", runNum=1,
                       jsScriptSettingsObject={"requiredUid": UID},
                       allowJsNotification=False, allowJsHTTPHash="")
        group["projects"] = [project]
    group["config"]["stopOnError"] = True

    target = runtime / ("User/JsScript/" + FOLDER)
    target.mkdir(parents=True, exist_ok=True)
    for name in ("main.js", "manifest.json", "settings.json", "README.md"):
        shutil.copy2(source / name, target / name)
    shutil.copytree(source / "assets", target / "assets", dirs_exist_ok=True)
    for name in ("codes.txt", "record/record_" + UID + ".txt",
                 "record/skipped_" + UID + ".txt", "record/results_" + UID + ".jsonl"):
        path = target / name
        if not path.exists():
            save_text(path, "")
    marked = seed_data(target, seed) if seed else 0
    for name in (GROUP, "领取邮件"):
        ids = [key for key, value in profile["TaskDefinitions"].items() if value == name]
        if len(ids) > 1:
            raise ValueError("Duplicate daily task definitions: " + name)
        key = ids[0] if ids else str(uuid5(NAMESPACE_URL, "bettergi.local/" + UID + "/" + name))
        profile["TaskDefinitions"][key] = name
        profile["TaskEnabledList"][key] = True
        if key not in profile["TaskOrder"]:
            profile["TaskOrder"].append(key)
    # Keep code redemption and mail before the final battle-pass claim on both first and repeat installs.
    tail_ids = [key for key in profile["TaskOrder"]
                if profile["TaskDefinitions"][key] in (GROUP, "领取邮件")]
    remaining = [key for key in profile["TaskOrder"] if key not in tail_ids]
    battle_pass_id = next(key for key in remaining if profile["TaskDefinitions"][key] == "领取纪行奖励")
    index = remaining.index(battle_pass_id)
    profile["TaskOrder"] = remaining[:index] + tail_ids + remaining[index:]
    save(group_path, group)
    save(profile_path, profile)
    return {
        "status": "deployed_offline_verified_live_pending",
        "installedAt": datetime.now(timezone.utc).isoformat(),
        "requiredUid": UID, "script": str(target), "codesFile": str(target / "codes.txt"),
        "recordFile": str(target / "record" / ("record_" + UID + ".txt")),
        "markedFromUserConfirmation": marked, "gameStarted": False,
        "dailyOrder": [profile["TaskDefinitions"][key] for key in profile["TaskOrder"]
                       if profile["TaskEnabledList"].get(key, False)],
        "mainSha256": hashlib.sha256((target / "main.js").read_bytes()).hexdigest(),
        "upstreamCommit": "eafea08d0658cdcfb0ac5d24020f353bbcf2bf53",
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--runtime", required=True)
    parser.add_argument("--seed")
    parser.add_argument("--report", required=True)
    args = parser.parse_args()
    report = install(args.runtime, Path(__file__).parent, load(args.seed) if args.seed else None)
    save(args.report, report)
    print(json.dumps(report, ensure_ascii=False, indent=2))
