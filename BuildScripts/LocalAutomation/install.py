"""Install separate local automation profiles without starting BetterGI or the game."""
import argparse
import copy
import hashlib
import json
import re
import shutil
from pathlib import Path
from uuid import uuid4
from combat_config import farming_fight_settings, shield_priority_settings, SHIELD_REFRESH_SECONDS


def load(path):
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def save(path, value):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + ".tmp")
    temporary.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    temporary.replace(path)


def gathering_settings(spec):
    countries = spec.get("gatheringCountries", ["至冬", "挪德卡莱"])
    target = int(spec.get("gatheringTargetCount", 168))
    if not countries or not all(isinstance(value, str) and value for value in countries):
        raise ValueError("At least one specialty region is required")
    if not 1 <= target <= 9999:
        raise ValueError("Specialty inventory target must be between 1 and 9999")
    return {"selectForgingOre": [], "selectByCategory": [], "selectMiscellaneous": [],
            "selectLocalSpecialtyByCountry": countries, "targetCountOfSelected": str(target),
            "filterPathByKeywords": "低成功率 不建议 04-月落银"}


def copy_specialty_routes(upstream, runtime, countries):
    roots = [upstream / "repo/pathing/地方特产" / country for country in countries]
    if any(not root.is_dir() for root in roots):
        raise ValueError("The selected specialty regions are missing from the script checkout")
    materials, counts = {}, {}
    for country, root in zip(countries, roots):
        materials[country] = sorted(item.name for item in root.iterdir() if item.is_dir())
        counts[country] = 0
        for source in root.rglob("*"):
            if not source.is_file() or source.suffix.lower() not in (".json", ".md"):
                continue
            target = runtime / "User/AutoPathing/地方特产" / country / source.relative_to(root)
            if target.exists() and target.read_bytes() != source.read_bytes():
                raise ValueError(f"Existing route differs: {target}")
            target.parent.mkdir(parents=True, exist_ok=True)
            if not target.exists():
                shutil.copy2(source, target)
            counts[country] += source.suffix.lower() == ".json"
    return materials, counts


def update_gathering(upstream, runtime, spec, report_path):
    path = runtime / "User/ScriptGroup/小号采集与晶核.json"
    group = load(path)
    projects = [item for item in group["projects"] if item["folderName"] == "LocalMaterialGather"]
    if len(projects) != 1 or projects[0]["jsScriptSettingsObject"].get("requiredUid") != str(spec["requiredUid"]):
        raise ValueError("Existing gathering group does not match the intended account")
    selection = gathering_settings(spec)
    materials, counts = copy_specialty_routes(upstream, runtime, selection["selectLocalSpecialtyByCountry"])
    projects[0]["jsScriptSettingsObject"].update(selection)
    save(path, group)
    report = load(report_path) if Path(report_path).exists() else {}
    report.pop("ironTarget", None)
    report.update(specialtyCountries=selection["selectLocalSpecialtyByCountry"],
                  specialtyTargetCount=int(selection["targetCountOfSelected"]),
                  specialtyMaterials=materials, specialtyRouteCounts=counts,
                  gameStarted=False, liveVerified=False)
    save(report_path, report)
    return report


def package_guard(text):
    anchor = "(async function () {"
    if anchor not in text:
        raise ValueError("Unsupported upstream entry point")
    guard = """
    // Local account boundary. Runs before the upstream entry point performs input.
    const localTargetUid = String(settings.requiredUid || "");
    const localActualUid = String(await genshin.uid());
    if (!/^[1-9]\\d*$/.test(localTargetUid) || localActualUid !== localTargetUid) {
        throw new Error(`账号不符：当前 ${localActualUid}，目标 ${localTargetUid}，停止任务。`);
    }
"""
    return text.replace(anchor, anchor + guard, 1)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--script-repo", required=True)
    parser.add_argument("--runtime", required=True)
    parser.add_argument("--spec", required=True)
    parser.add_argument("--report", required=True)
    parser.add_argument("--update-gathering-only", action="store_true")
    args = parser.parse_args()
    upstream, runtime = Path(args.script_repo), Path(args.runtime)
    spec = load(args.spec)
    uid, party = str(spec["requiredUid"]), spec["partyName"]
    characters = spec.get("combatCharacters", [])
    if characters and (len(characters) != 4 or any(not isinstance(name, str) or not name for name in characters)):
        raise ValueError("Combat characters must contain four non-empty names")
    if not re.fullmatch(r"[1-9]\d{8}", uid):
        raise ValueError("A valid target UID is required")
    baseline_path = runtime / "User/OneDragon/默认配置.json"
    baseline_bytes = baseline_path.read_bytes()
    baseline = load(baseline_path)
    if baseline.get("RequiredUid") != uid:
        raise ValueError("Baseline account guard differs from the requested account")
    if args.update_gathering_only:
        report = update_gathering(upstream, runtime, spec, args.report)
        if baseline_path.read_bytes() != baseline_bytes:
            raise AssertionError("The existing default profile was modified")
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return
    script_root = runtime / "User/JsScript"
    packages = {
        "CD-Aware-AutoGather": "LocalMaterialGather",
        "CrystalflyTrap": "LocalCrystalflyTrap",
        "AAA-Artifacts-Bulk-Supply": "LocalArtifactRoutes",
        "AutoHoeingOneDragon": "LocalWorldFarming",
    }
    prepared = {}
    for source, destination in packages.items():
        original = upstream / "repo/js" / source
        manifest = load(original / "manifest.json")
        entry = original / manifest["main"]
        prepared[destination] = (original, manifest, package_guard(entry.read_text(encoding="utf-8-sig")))
    for macro in (upstream / "repo/js/AutoCrystalfly/assets").glob("*.json"):
        for event in load(macro).get("macroEvents", []):
            if any(event.get(key) in [49, 50, 51, 52] for key in ("keyCode", "key", "virtualKeyCode")):
                raise ValueError(f"Macro contains a party-switch key: {macro}")
    required_names = ["小号日常", "小号采集与晶核", "小号狗粮", "小号锄地", "小号队伍恢复"]
    for name in required_names:
        for kind in ("OneDragon", "ScriptGroup"):
            candidate = runtime / "User" / kind / (name + ".json")
            if candidate.exists():
                raise ValueError(f"Refusing to overwrite existing profile: {candidate}")
    for destination in [*packages.values(), "LocalCrystalSupply"]:
        if (script_root / destination).exists():
            raise ValueError(f"Refusing to overwrite an existing script: {destination}")
    installed = []
    for destination, (original, manifest, guarded) in prepared.items():
        folder = script_root / destination
        shutil.copytree(original, folder)
        (folder / manifest["main"]).write_text(guarded, encoding="utf-8")
        manifest["name"] += "（小号专用）"
        manifest["description"] = "本地账号隔离版本；更新由本地安装工具管理。\n" + manifest.get("description", "")
        settings_path = folder / manifest.get("settings_ui", "settings.json")
        settings = load(settings_path) if settings_path.exists() else []
        settings.insert(0, {"name": "requiredUid", "type": "input-text", "label": "允许执行的账号 UID", "default": ""})
        save(settings_path, settings)
        template_path = folder / "assets/settings.template.json"
        if template_path.exists():
            template = load(template_path)
            template.insert(0, settings[0])
            save(template_path, template)
        manifest["settings_ui"] = settings_path.name
        save(folder / "manifest.json", manifest)
        installed.append({"folder": destination, "upstream": original.name, "version": manifest["version"]})
    crystal = script_root / "LocalCrystalSupply"
    shutil.copytree(Path(__file__).parent / "CrystalSupply", crystal)
    shutil.copytree(upstream / "repo/js/AutoCrystalfly/assets", crystal / "assets")
    save(crystal / "party-restore.json", {"pending": False})
    selection = gathering_settings(spec)
    specialty_materials, specialty_counts = copy_specialty_routes(
        upstream, runtime, selection["selectLocalSpecialtyByCountry"])

    def project(folder, settings, index=0):
        manifest = load(script_root / folder / "manifest.json")
        return {"index": index, "name": manifest["name"], "folderName": folder,
                "type": "Javascript", "status": "Enabled", "schedule": "Daily", "runNum": 1,
                "jsScriptSettingsObject": {"requiredUid": uid, **settings}, "allowJsNotification": False}

    crystal_settings = {"partyName": party, "frontName": "钟离", "supportName": "瑶瑶"}
    recovery = project("LocalCrystalSupply", {**crystal_settings, "mode": "仅恢复队伍"})
    materials = project("LocalMaterialGather", {
        "runMode": "采集选中的材料", **selection,
        "partyName": party, "partyName2nd": "", "manualSetAccountName": "", "excludeTimeRange": ""})
    crystals = project("LocalCrystalSupply", {**crystal_settings, "mode": "采集晶蝶"}, 1)
    trap = project("LocalCrystalflyTrap", {"enable": True, "ore": "铁块"}, 2)
    artifacts = project("LocalArtifactRoutes", {
        "artifactPartyName": party, "combatPartyName": party, "accountName": uid,
        "minIntervalTime": "1", "maxWaitingTime": "0", "decomposeMode": "保留", "keep4Star": True,
        "autoSalvage": False, "fastMode": False, "onlyActivate": False, "autoOnline": "",
        "pickup_Mode": "模板匹配拾取", "furina": False})
    farming = project("LocalWorldFarming", {
        "operationMode": "运行锄地路线", "groupIndex": "路径组一", "partyName": party,
        "accountName": uid, "validateTeamMembers": "，".join(characters),
        "targetEliteNum": "20", "targetMonsterNum": "100", "sortMode": "高收益优先",
        "excludeTags": "蕈兽，传奇，狭窄地形，高危", "pickup_Mode": "模板匹配拾取，拾取狗粮和怪物材料"})
    groups = {
        "小号队伍恢复": [recovery],
        "小号采集与晶核": [recovery, materials, crystals, trap],
        "小号狗粮": [recovery, artifacts],
        "小号锄地": [recovery, farming],
    }
    for index, (name, projects) in enumerate(groups.items(), 10):
        items = copy.deepcopy(projects)
        for number, item in enumerate(items):
            item["index"] = number
        config = {"stopOnError": True, "pathingConfig": {
            "enabled": True, "autoPickEnabled": True, "partyName": party,
            "mainAvatarIndex": "2", "guardianAvatarIndex": "2", "guardianElementalSkillLongPress": True,
            "guardianElementalSkillSecondInterval": SHIELD_REFRESH_SECONDS, "jsScriptUseEnabled": True,
            "autoFightEnabled": name in ("小号狗粮", "小号锄地"),
            "autoFightConfig": {"strategyName": "根据队伍自动选择", "fightFinishDetectEnabled": True}}}
        if config["pathingConfig"]["autoFightEnabled"]:
            config["pathingConfig"]["autoFightConfig"] = shield_priority_settings(
                config["pathingConfig"]["autoFightConfig"])
        if name == "小号锄地":
            config["pathingConfig"]["autoFightConfig"] = farming_fight_settings(
                config["pathingConfig"]["autoFightConfig"])
        save(runtime / "User/ScriptGroup" / (name + ".json"), {"index": index, "name": name, "config": config, "projects": items})
    profiles = {}
    for name in required_names[:4]:
        config = copy.deepcopy(baseline)
        config.update(Name=name, CompletionAction="关闭游戏和软件", NextTaskId="")
        tasks = [(str(uuid4()), "小号队伍恢复")]
        if name == "小号日常":
            tasks += [(key, baseline["TaskDefinitions"][key]) for key in baseline["TaskOrder"]]
            if not any(task_name == "领取纪行奖励" for _, task_name in tasks):
                tasks.append((str(uuid4()), "领取纪行奖励"))
            ranks = {task_name: index for index, task_name in enumerate(
                ["合成树脂", "领取每日奖励", "自动秘境", "领取尘歌壶奖励", "小号自动兑换码", "领取邮件", "领取纪行奖励"])}
            tasks[1:] = sorted(tasks[1:], key=lambda item: ranks.get(item[1], len(ranks)))
            config.update(MaxCondensedResinCraftCount=2, DeferBattlePassRewards=True, MinResinToKeep=0,
                          StrictSereniteaPurchasePriority=True,
                          SecretTreasureObjects=["每天重复", "须臾树脂", "摩拉", "大英雄的经验"])
        else:
            tasks = [(str(uuid4()), name)]
        config["TaskOrder"] = [key for key, _ in tasks]
        config["TaskDefinitions"] = dict(tasks)
        config["TaskEnabledList"] = {key: baseline["TaskEnabledList"].get(key, True) for key, _ in tasks}
        if name == "小号日常":
            for key, task_name in tasks:
                if task_name in ("合成树脂", "领取纪行奖励"):
                    config["TaskEnabledList"][key] = True
        save(runtime / "User/OneDragon" / (name + ".json"), config)
        profiles[name] = [value for _, value in tasks]
    if baseline_path.read_bytes() != baseline_bytes:
        raise AssertionError("The existing default profile was modified")
    report = {"profiles": profiles, "installed": installed, "uid": uid, "partyName": party,
              "gameStarted": False, "liveVerified": False, "baselinePreserved": True,
              "specialtyCountries": selection["selectLocalSpecialtyByCountry"],
              "specialtyTargetCount": int(selection["targetCountOfSelected"]),
              "specialtyMaterials": specialty_materials, "specialtyRouteCounts": specialty_counts,
              "trapOreCostPerPlacement": 30,
              "defaultProfileSha256": hashlib.sha256(baseline_bytes).hexdigest()}
    save(args.report, report)
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
