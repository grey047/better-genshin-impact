(async function () {
    const receipt = { startedAt: new Date().toISOString(), requiredUid: "611767492", status: "running", rewardClaimingAllowed: false };
    function save() { file.writeTextSync("last-run.json", JSON.stringify(receipt, null, 2)); }
    save();
    try {
        const uid = String(await genshin.uid());
        receipt.uid = uid;
        if (uid !== receipt.requiredUid) throw new Error("小号UID校验失败，禁止秘境测试：" + uid);
        log.info("[DOMAIN_SPRINT_TRIAL] 小号UID校验通过：" + uid);
        if (!await genshin.switchParty("星扩散")) throw new Error("无法切换星扩散");
        genshin.clearPartyCache();
        const a = getAvatars();
        const expected = ["薇斯纳", "莱依拉", "奥黛塔", "七七"];
        if (expected.some((name, i) => String(a[i] || "") !== name)) throw new Error("星扩散四人校验不符");
        log.info("[DOMAIN_SPRINT_TRIAL] 四人队伍校验通过，只打一次、不领奖");
        save();
        const result = await dispatcher.runTask(new SoloTask("AutoDomainFightOnly", {
            domainName: "逆悬的冰河", partyName: "星扩散",
            strategyPath: settings.strategyPath
        }));
        receipt.fightCompleted = result && result.fightCompleted === true;
        if (!receipt.fightCompleted) throw new Error("未确认挑战完成；不领奖");
        receipt.status = "completed_no_reward";
        log.info("[DOMAIN_SPRINT_TRIAL] completed_no_reward：挑战完成，留在秘境，不领取奖励");
    } catch (error) {
        receipt.status = "failed"; receipt.error = String(error); throw error;
    } finally { receipt.finishedAt = new Date().toISOString(); save(); }
})();
