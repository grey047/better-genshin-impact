(async function () {
    const receipt = {
        startedAt: new Date().toISOString(), requiredUid: "611767492",
        bossNum: 2, expectedParty: ["那维莱特", "芙宁娜", "奥黛塔", "八重神子"],
        targetClaims: 2, originalResinPerClaim: 20, maximumOriginalResin: 40,
        status: "preflight", gameOwnedByUser: true, screenshots: []
    };
    const folder = "diagnostics/" + Date.now();
    let captureEnabled = false;
    let captureTask = null;
    let cancellation = null;
    function save() {
        const text = JSON.stringify(receipt, null, 2);
        if (!file.writeTextSync("last-run.json", text)) throw new Error("无法保存试跑回执");
    }
    save();
    try {
        const uid = String(await genshin.uid());
        receipt.actualUid = uid;
        if (uid !== receipt.requiredUid) throw new Error("UID不符，停止幽境试跑：" + uid);
        log.info("[STYGIAN_TRIAL] UID=" + uid + "；困难第二间；2次20原粹领奖；使用本间已保存队伍；禁止分解。");
        const param = new AutoStygianOnslaughtParam();
        param.BossNum = 2;
        param.FightTeamName = "";
        param.CombatScriptBagPath = String(settings.strategyPath);
        param.AutoArtifactSalvage = false;
        param.DirePrestigeTarget = 0;
        param.ResinUsage.Mode = ResinUsageMode.RunCount;
        param.ResinUsage.RunCount = 2;
        param.ResinUsage.Allowed.Original = true;
        param.ResinUsage.Allowed.Condensed = false;
        param.ResinUsage.Allowed.Transient = false;
        param.ResinUsage.Allowed.Fragile = false;
        param.ResinUsage.OriginalTier = OriginalResinTier.Only20;
        receipt.strategyPath = param.CombatScriptBagPath;
        receipt.status = "running";
        save();
        cancellation = dispatcher.getLinkedCancellationTokenSource();
        cancellation.CancelAfter(360000);
        captureEnabled = true;
        captureTask = (async function () {
            while (captureEnabled && receipt.screenshots.length < 120) {
                await sleep(3000);
                if (!captureEnabled) break;
                let screen;
                try {
                    screen = captureGameRegion();
                    const name = folder + "/" + String(receipt.screenshots.length).padStart(3, "0") + ".png";
                    if (!file.writeImageSync(name, screen.srcMat)) break;
                    receipt.screenshots.push({ path: name, at: new Date().toISOString() });
                } catch (error) {
                    receipt.captureError = String(error);
                    log.warn("[STYGIAN_TRIAL] 截图采样结束：" + String(error));
                    break;
                } finally {
                    if (screen) screen.dispose();
                }
            }
        })();
        await dispatcher.runAutoStygianOnslaughtTask(param, cancellation.Token);
        receipt.status = "native_returned_requires_reward_verification";
        log.info("[STYGIAN_TRIAL] 原生任务返回；必须核对两次20原粹使用与奖励画面，不以任务返回判定成功。");
    } catch (error) {
        receipt.status = "failed";
        receipt.error = String(error);
        log.error("[STYGIAN_TRIAL] " + String(error));
        throw error;
    } finally {
        captureEnabled = false;
        if (captureTask) await captureTask;
        if (cancellation) cancellation.Dispose();
        receipt.finishedAt = new Date().toISOString();
        save();
    }
})();
