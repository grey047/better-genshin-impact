(async function () {
    const target = String(settings.requiredUid || "");
    const partyName = String(settings.partyName || "");
    const support = String(settings.supportName || "瑶瑶");
    const front = String(settings.frontName || "钟离");
    const stateFile = "party-restore.json";
    const routes = [
        ["枫丹-塔拉塔海谷", 4328, 3960],
        ["枫丹-枫丹廷区", 4822, 3628],
        ["枫丹-苍白的遗荣", 4188, 2992],
        ["枫丹-幽林雾道", 3376, 3290],
        ["枫丹-特别温暖的地方", 4790, 2520]
    ];

    async function verifyAccount() {
        if (!/^[1-9]\d*$/.test(target)) throw new Error("请先设置目标 UID。");
        const actual = String(await genshin.uid());
        if (actual !== target) throw new Error(`账号不符：当前 ${actual}，目标 ${target}，停止晶蝶任务。`);
    }
    function team() {
        const values = getAvatars();
        const names = [0, 1, 2, 3].map(index => String(values[index] || ""));
        if (names.some(name => !name)) throw new Error("无法确认完整四人队伍，停止换人。");
        return names;
    }
    function pending() {
        const value = JSON.parse(file.readTextSync(stateFile));
        if (value.pending && (value.uid !== target || !value.partyName ||
            !Array.isArray(value.characters) || value.characters.length !== 4 ||
            value.characters.some(name => typeof name !== "string" || !name))) {
            throw new Error("队伍恢复记录无效或属于其他账号，停止操作。");
        }
        return value;
    }
    async function restore(value) {
        if (!value.pending) return;
        await verifyAccount();
        await genshin.returnMainUi();
        if (!await genshin.switchParty(value.partyName)) throw new Error("无法切回待恢复的队伍。");
        if (!await genshin.switchCharacter(...value.characters)) throw new Error("恢复队伍失败，保留恢复记录。");
        genshin.clearPartyCache();
        if (team().some((name, index) => name !== value.characters[index])) {
            throw new Error("恢复后角色校验失败，保留恢复记录。");
        }
        file.writeTextSync(stateFile, JSON.stringify({ pending: false }));
        log.info("晶蝶任务的临时队伍已恢复。");
    }

    await verifyAccount();
    await restore(pending());
    if (settings.mode === "仅恢复队伍") return;
    if (settings.mode !== "采集晶蝶" || !partyName) throw new Error("请配置运行模式和战斗队名称。");
    if (!["瑶瑶", "早柚", "蓝砚"].includes(support)) throw new Error("晶蝶后台角色配置无效。");
    await genshin.tpToStatueOfTheSeven();
    if (!await genshin.switchParty(partyName)) throw new Error("无法切换到配置的队伍。");
    genshin.clearPartyCache();
    const original = team();
    const frontSlot = original.indexOf(front);
    if (frontSlot < 0) throw new Error("队伍中没有配置的前台角色，停止采集。");
    const hasSupport = original.some(name => ["瑶瑶", "早柚", "蓝砚"].includes(name));
    let saved = { pending: false };
    try {
        if (!hasSupport) {
            const supportSlot = frontSlot === 3 ? 0 : 3;
            saved = { pending: true, uid: target, partyName, characters: original };
            file.writeTextSync(stateFile, JSON.stringify(saved));
            const changes = ["", "", "", ""];
            changes[supportSlot] = support;
            if (!await genshin.switchCharacter(...changes)) throw new Error("添加晶蝶后台角色失败。");
            genshin.clearPartyCache();
        }
        const activeTeam = team();
        if (activeTeam[frontSlot] !== front || !activeTeam.some(name => ["瑶瑶", "早柚", "蓝砚"].includes(name))) {
            throw new Error("采集队伍校验失败。");
        }
        dispatcher.addTimer(new RealtimeTimer("AutoPick", { forceInteraction: true }));
        for (const [location, x, y] of routes) {
            await verifyAccount();
            log.info(`晶蝶采集：${location}，前台 ${front}，辅助角色保持后台。`);
            keyPress(String(frontSlot + 1));
            await sleep(500);
            await genshin.tp(x, y);
            await sleep(1000);
            keyPress(String(frontSlot + 1));
            await sleep(500);
            await keyMouseScript.runFile(`assets/${location}.json`);
        }
    } finally {
        // 用户停止时遵循宿主取消令牌；恢复未完成的记录留给下次入口处理。
        await restore(saved);
    }
})();
