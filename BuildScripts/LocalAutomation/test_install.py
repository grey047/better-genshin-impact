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
        assert actual == ["小号队伍恢复", *names], "Daily and gathering were combined"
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
        artifacts = groups["小号狗粮"]["projects"][-1]["jsScriptSettingsObject"]
        assert artifacts["decomposeMode"] == "保留" and artifacts["autoSalvage"] is False
        assert artifacts["keep4Star"] is True
        gather = collection[1]["jsScriptSettingsObject"]
        assert gather["selectForgingOre"] == ["铁块"] and gather["targetCountOfSelected"] == "100"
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
        repeated = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", timeout=45)
        assert repeated.returncode != 0, "Installer overwrote existing configuration"
        assert state_file.read_bytes() == preserved
    print("Offline package/profile integration checks passed; no BetterGI/game process was started.")


if __name__ == "__main__":
    main()
