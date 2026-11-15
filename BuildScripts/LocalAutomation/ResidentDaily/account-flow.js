// Waiting and international dropdown orchestration; recognition stays in BetterGI.
export async function waitForScreen({phase, probe, sleep, report = () => {},
    now = () => Date.now(), timeoutMs = 90000, intervalMs = 500, stableMs = 400}) {
    const start = now();
    let readySince = null;
    let lastReport = start;
    report(`换号阶段：${phase}`);
    while (now() - start < timeoutMs) {
        const result = await probe();
        const elapsed = now() - start;
        if (elapsed >= timeoutMs) break;
        if (result) {
            if (readySince === null) readySince = now();
            if (now() - readySince >= stableMs) return result;
        } else {
            readySince = null;
        }
        if (now() - lastReport >= 10000) {
            report(`换号等待：${phase}，已等待 ${Math.floor(elapsed / 1000)} 秒`);
            lastReport = now();
        }
        await sleep(Math.min(intervalMs, timeoutMs - (now() - start)));
    }
    throw new Error(`换号超时：${phase}，已等待 ${Math.floor((now() - start) / 1000)} 秒；停止后续操作。`);
}

export async function runGlobalDropdown(p) {
    const wait = (phase, probe, timeoutMs = 90000) => waitForScreen({
        phase, probe, timeoutMs, sleep: p.sleep, now: p.now, report: p.report
    });
    const text = (value, timeoutMs = 90000) => wait(`等待“${value}”`, () => p.hasText(value), timeoutMs);
    const imageClick = async (asset, label) => {
        const match = await wait(`识别${label}`, () => p.findImage(asset));
        await p.clickMatch(match);
    };
    const isAccountPanel = () => p.hasText('进入游戏') && p.hasText('登录其他账号');
    const panel = () => {
        if (isAccountPanel()) return 'account';
        if (p.hasText('退出并') && p.findImage(p.assets.save)) return 'save';
        if (p.hasText('切换账号') && p.findImage(p.assets.confirm)) return 'confirm';
        return null;
    };
    p.prepare();
    await p.claimWelkin();
    const view = await wait('识别当前界面', () => p.isWorld() ? 'world' :
        isAccountPanel() ? 'account' : p.hasText('开始游戏') || p.hasText('点击进入') ? 'gate' : null, 180000);
    if (view !== 'account') {
        if (view === 'world') await p.leaveWorld();
        await text('开始游戏', 180000);
        await imageClick(p.assets.logout, '登录页退出按钮');
        let state = await wait('等待换号确认或账号列表', panel);
        let transitions = 0;
        while (state !== 'account') {
            if (++transitions > 4) throw new Error('换号确认界面重复出现，停止后续操作。');
            const previous = state;
            if (state === 'save') {
                await imageClick(p.assets.save, '保留登录记录');
                await imageClick(p.assets.confirm, '确认保留登录记录并退出');
            } else {
                await imageClick(p.assets.confirm, '确认切换账号');
            }
            // A slow dismissal must not trigger another click on the same dialog.
            state = await wait('等待确认完成并进入账号列表', () => {
                const next = panel();
                return next && next !== previous ? next : null;
            });
        }
    }
    await p.selectAccount();
    let serverAlreadySelected = false;
    if (p.server && p.server !== '不切换服务器') {
        const serverAsset = p.assets.servers[p.server];
        if (!serverAsset) throw new Error(`未知服务器：${p.server}`);
        await text('开始游戏', 180000);
        // On the start page only the selected server is visible. A server-list dialog
        // contains multiple server names, so it must not count as an already-set server.
        const targetOnGate = () => p.hasText('开始游戏') && p.hasText(p.server) &&
            !Object.keys(p.assets.servers).some(name => name !== p.server && p.hasText(name));
        if (targetOnGate()) {
            await p.sleep(600);
            serverAlreadySelected = targetOnGate();
        }
        if (serverAlreadySelected) {
            p.report(`[ACCOUNT_SERVER] 两次确认登录页当前服务器为${p.server}，跳过重复选择和确认`);
        } else {
            await imageClick(p.assets.switchServer, '服务器列表');
            await imageClick(serverAsset, p.server);
            await imageClick(p.assets.confirmServer, '确认服务器');
        }
    }
    // No menu was opened on the already-selected branch; do not send an unrelated ESC.
    if (!serverAlreadySelected) await p.escape();
    await text('开始游戏', 180000);
    await p.enterGame();
    await text('点击进入', 180000);
    await p.enterGame();
    await wait('等待进入游戏大世界', p.isWorld, 180000);
    await p.claimWelkin();
    await p.returnMainUi();
    await p.finished();
}
