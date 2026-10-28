"""Focused install regression: order/guards/history preservation, duplicate install and manual marks."""
import json
import tempfile
from pathlib import Path
from deploy import DAILY, GROUP, UID, install, load, save, save_text


def main():
    source = Path(__file__).parent
    workspace = Path.cwd().resolve()
    with tempfile.TemporaryDirectory(prefix="autocode-deploy-", dir=workspace) as temp:
        root = Path(temp).resolve()
        assert root.is_relative_to(workspace)
        keys = ["task-" + str(index) for index in range(len(DAILY))]
        profile = {"Name": "小号日常", "RequiredUid": UID,
                   "PreExecutionScriptGroupName": "小号611767492",
                   "CompletionAction": "关闭游戏和软件", "PartyName": "星扩散",
                   "TaskOrder": keys, "TaskDefinitions": dict(zip(keys, DAILY)),
                   "TaskEnabledList": dict.fromkeys(keys, True)}
        profile["TaskOrder"].append("disabled-craft")
        profile["TaskDefinitions"]["disabled-craft"] = "合成树脂"
        profile["TaskEnabledList"]["disabled-craft"] = False
        profile_path = root / "User/OneDragon/小号日常.json"
        save(profile_path, profile)
        save(root / "User/ScriptGroup/小号队伍恢复.json", {
            "index": 1, "name": "小号队伍恢复", "config": {"stopOnError": True},
            "projects": [{"folderName": "LocalCrystalSupply", "jsScriptSettingsObject": {"requiredUid": UID}}],
        })
        protected = root / "User/config.json"
        save_text(protected, '{"captureMode":"WindowsGraphicsCapture"}\n')
        seed = {"uid": UID, "server": "America", "confirmedAt": "2026-10-23T20:00:00-04:00",
                "confirmation": "user explicitly confirmed", "codes": [
                    {"code": "TESTCODE", "expiresAt": None, "status": "user_confirmed_redeemed",
                     "sources": ["https://example.invalid/fixture"]}]}
        first = install(root, source, seed)
        assert first["dailyOrder"] == DAILY[:-1] + [GROUP, "领取邮件", DAILY[-1]]
        after = load(profile_path)
        assert after["RequiredUid"] == UID and after["PartyName"] == "星扩散"
        assert after["TaskEnabledList"]["disabled-craft"] is False
        target = root / "User/JsScript/LocalAutoCode"
        record = target / ("record/record_" + UID + ".txt")
        journal = target / ("record/results_" + UID + ".jsonl")
        save_text(record, record.read_text() + "OLDERCLAIM\n")
        record_before, journal_before = record.read_bytes(), journal.read_bytes()
        install(root, source, seed)
        assert record.read_bytes() == record_before
        assert journal.read_bytes() == journal_before
        assert load(profile_path)["TaskOrder"] == after["TaskOrder"]
        assert protected.read_text() == '{"captureMode":"WindowsGraphicsCapture"}\n'
        for code_file in ("main.js", "settings.json", "manifest.json"):
            assert (target / code_file).read_bytes() == (source / code_file).read_bytes()
        after["RequiredUid"] = "600000001"
        save(profile_path, after)
        before = profile_path.read_bytes()
        try:
            install(root, source, seed)
            raise AssertionError("Wrong UID was accepted")
        except ValueError:
            assert profile_path.read_bytes() == before
        print(json.dumps({"passed": 5, "scope": "real temporary-file installation; no game execution"}))


if __name__ == "__main__":
    main()
