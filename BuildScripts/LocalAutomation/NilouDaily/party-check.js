(async function () {
    const requiredUid = String(settings.requiredUid || "");
    const partyName = String(settings.partyName || "");
    const expected = String(settings.expectedCharacters || "")
        .split(/[，,]/).map(name => name.trim()).filter(Boolean);
    if (!/^[1-9]\d{8}$/.test(requiredUid) || !partyName ||
        expected.length !== 4 || new Set(expected).size !== 4) {
        throw new Error("养成队伍校验配置不完整。");
    }

    async function verifyUid() {
        const actualUid = String(await genshin.uid());
        if (actualUid !== requiredUid) {
            throw new Error("账号不符，停止养成任务，当前UID=" + actualUid);
        }
    }

    await genshin.returnMainUi();
    await sleep(1000);
    await verifyUid();
    if (!await genshin.switchParty(partyName)) {
        throw new Error("找不到或无法切换到队伍「" + partyName + "」，停止养成任务。");
    }
    await sleep(1500);
    genshin.clearPartyCache();
    await verifyUid();
    const avatars = getAvatars();
    const actual = [0, 1, 2, 3].map(index => String(avatars[index] || ""));
    if (new Set(actual).size !== 4 || actual.some(name => !expected.includes(name))) {
        throw new Error("养成队伍角色不符，识别到「" + actual.join("、") + "」，停止任务。");
    }
    log.info("[PARTY_CHECK] UID=" + requiredUid + "，队伍=" + partyName + "，四人校验通过：" + actual.join("、"));
})();
