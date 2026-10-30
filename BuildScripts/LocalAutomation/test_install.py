"""Offline integration checks against the actual downloaded upstream packages."""
import json
import subprocess
import sys
import tempfile
from pathlib import Path

from install import load, save


def main():
    upstream = Path(sys.argv[1]).resolve()
    workspace = Path(sys.argv[2]).resolve()
    with tempfile.TemporaryDirectory(prefix="automation-offline-", dir=workspace) as temporary:
        root = Path(temporary).resolve()
        assert root.is_relative_to(workspace)
        runtime = root / "runtime"
        target = "600000002"
        names = ["合成树脂", "自动秘境", "领取每日奖励", "领取尘歌壶奖励"]
        baseline = {"Name": "默认配置", "RequiredUid": target,
                    "PreExecutionScriptGroupName": "测试换号", "CompletionAction": "关闭游戏",
                    "PartyName": "测试队", "TaskOrder": ["a", "b", "c", "d"],
                    "TaskDefinitions": dict(zip("abcd", names)),
                    "TaskEnabledList": {key: True for key in "abcd"}}
        baseline_path = runtime / "User/OneDragon/默认配置.json"
        save(baseline_path, baseline)
        original = baseline_path.read_bytes()
        spec = root / "spec.json"
        save(spec, {"requiredUid": target, "partyName": "测试队"})
        command = [sys.executable, "-X", "utf8", str(Path(__file__).parent / "install.py"),
                   "--script-repo", str(upstream), "--runtime", str(runtime),
                   "--spec", str(spec), "--report", str(root / "report.json")]
        result = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", timeout=45)
        if result.returncode:
            raise RuntimeError(result.stderr)
        assert baseline_path.read_bytes() == original, "Existing default profile changed"
        profiles = {path.stem: load(path) for path in (runtime / "User/OneDragon").glob("小号*.json")}
        assert set(profiles) == {"小号日常", "小号采集与晶核", "小号狗粮", "小号锄地"}
        for profile in profiles.values():
            assert profile["RequiredUid"] == target
            assert profile["PreExecutionScriptGroupName"] == "测试换号"
            assert profile["CompletionAction"] == "关闭游戏和软件"
        daily = profiles["小号日常"]
        actual = [daily["TaskDefinitions"][key] for key in daily["TaskOrder"]]
        assert actual == ["小号队伍恢复", "合成树脂", "领取每日奖励", "自动秘境", "领取尘歌壶奖励", "领取纪行奖励"]
        assert daily["MaxCondensedResinCraftCount"] == 2
        assert daily["DeferBattlePassRewards"] is True
        assert daily["StrictSereniteaPurchasePriority"] is True
        assert daily["SecretTreasureObjects"] == ["每天重复", "须臾树脂", "摩拉", "大英雄的经验"]
        groups = {path.stem: load(path) for path in (runtime / "User/ScriptGroup").glob("*.json")}
        collection = groups["小号采集与晶核"]["projects"]
        assert [item["folderName"] for item in collection] == [
            "LocalCrystalSupply", "LocalMaterialGather", "LocalCrystalSupply", "LocalCrystalflyTrap"]
        for group in groups.values():
            assert group["config"]["stopOnError"] is True
            for project in group["projects"]:
                settings = project["jsScriptSettingsObject"]
                assert settings["requiredUid"] == target
                folder = runtime / "User/JsScript" / project["folderName"]
                manifest = load(folder / "manifest.json")
                schema = load(folder / manifest["settings_ui"])
                keys = {item.get("name") for item in schema}
                assert not (set(settings) - keys), f"Unknown settings for {folder.name}: {set(settings) - keys}"
                assert (folder / manifest["main"]).is_file()
        fight = groups["小号锄地"]["config"]["pathingConfig"]["autoFightConfig"]
        assert fight["enableCombatTargeting"] and fight["guardianAvatar"] == "2"
        assert fight["guardianAvatarHold"] and fight["guardianCombatSkip"]
        assert fight["finishDetectConfig"]["paimonEndCheckEnabled"]
        assert groups["小号采集与晶核"]["config"]["pathingConfig"]["autoFightEnabled"] is False
        artifacts = groups["小号狗粮"]["projects"][-1]["jsScriptSettingsObject"]
        assert artifacts["decomposeMode"] == "保留" and artifacts["autoSalvage"] is False
        assert artifacts["keep4Star"] is True
        gather = collection[1]["jsScriptSettingsObject"]
        assert gather["selectForgingOre"] == [] and gather["targetCountOfSelected"] == "168"
        assert gather["selectLocalSpecialtyByCountry"] == ["至冬", "挪德卡莱"]
        assert gather["selectByCategory"] == [], "All-region or ore collection was enabled"
        assert list((runtime / "User/AutoPathing/地方特产/至冬/金蕨").glob("*.json"))
        assert list((runtime / "User/AutoPathing/地方特产/挪德卡莱/月落银").glob("*.json"))
        template = load(runtime / "User/JsScript/LocalMaterialGather/assets/settings.template.json")
        assert "requiredUid" in {item.get("name") for item in template}
        for folder in (runtime / "User/JsScript").iterdir():
            manifest = load(folder / "manifest.json")
            checked = subprocess.run(["node", "--check", str(folder / manifest["main"])],
                                     capture_output=True, text=True, timeout=15)
            assert checked.returncode == 0, checked.stderr
        state_file = runtime / "User/JsScript/LocalCrystalSupply/party-restore.json"
        save(state_file, {"pending": True, "uid": target})
        preserved = state_file.read_bytes()
        # Updating resource selections must preserve character recovery and every other workflow.
        unchanged = {path: path.read_bytes() for path in (runtime / "User/OneDragon").glob("*.json")}
        unchanged.update({path: path.read_bytes() for path in (runtime / "User/ScriptGroup").glob("*.json")
                          if path.stem != "小号采集与晶核"})
        collection_path = runtime / "User/ScriptGroup/小号采集与晶核.json"
        old = load(collection_path)
        old["projects"][1]["jsScriptSettingsObject"]["selectForgingOre"] = ["铁块"]
        old["projects"][1]["jsScriptSettingsObject"]["targetCountOfSelected"] = "100"
        old["projects"][1]["jsScriptSettingsObject"]["excludeTimeRange"] = "22:00-23:00"
        save(collection_path, old)
        updated = subprocess.run([*command, "--update-gathering-only"], capture_output=True,
                                 text=True, encoding="utf-8", timeout=45)
        assert updated.returncode == 0, updated.stderr
        current = load(collection_path)
        assert current["projects"][1]["jsScriptSettingsObject"]["selectForgingOre"] == []
        assert current["projects"][1]["jsScriptSettingsObject"]["targetCountOfSelected"] == "168"
        assert current["projects"][1]["jsScriptSettingsObject"]["excludeTimeRange"] == "22:00-23:00"
        for index in (0, 2, 3):
            assert current["projects"][index] == old["projects"][index]
        assert state_file.read_bytes() == preserved
        assert all(path.read_bytes() == content for path, content in unchanged.items())
        repeated = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", timeout=45)
        assert repeated.returncode != 0, "Installer overwrote existing configuration"
        assert state_file.read_bytes() == preserved
    print("Offline package/profile integration checks passed; no BetterGI/game process was started.")


if __name__ == "__main__":
    main()
