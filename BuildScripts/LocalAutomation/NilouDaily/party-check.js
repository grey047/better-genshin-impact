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
    function currentTeam() {
        genshin.clearPartyCache();
        const avatars = getAvatars();
        return [0, 1, 2, 3].map(index => String(avatars[index] || ""));
    }
    function matches(actual) {
        return new Set(actual).size === 4 && actual.every(name => expected.includes(name));
    }

    await genshin.returnMainUi();
    await sleep(1000);
    await verifyUid();
    const existing = currentTeam();
    if (matches(existing)) {
        log.info("[PARTY_CHECK] UID=" + requiredUid + "，当前四人校验通过：" + existing.join("、"));
        return;
    }
    if (!await genshin.switchParty(partyName)) {
        throw new Error("找不到或无法切换到队伍「" + partyName + "」，停止养成任务。");
    }
    await sleep(1500);
    await verifyUid();
    const actual = currentTeam();
    if (!matches(actual)) {
        throw new Error("养成队伍角色不符，识别到「" + actual.join("、") + "」，停止任务。");
    }
    log.info("[PARTY_CHECK] UID=" + requiredUid + "，队伍=" + partyName + "，四人校验通过：" + actual.join("、"));
})();
