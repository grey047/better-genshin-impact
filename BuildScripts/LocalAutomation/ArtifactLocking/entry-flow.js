// Stage decisions are separate from image/input adapters so delayed and missing
// screens can be exercised without issuing real game input.
export async function enterLockingSettings(p) {
    const now = p.now || (() => Date.now());
    const timeout = p.timeoutMs || 30000;
    const interval = 400;
    const report = p.report || (() => {});
    async function wait(phase, probe) {
        const began = now();
        let stableSince = null, lastReport = began;
        report(phase);
        while (now() - began < timeout) {
            const value = await probe(began + timeout);
            if (now() - began >= timeout) break;
            if (value) {
                if (stableSince === null) stableSince = now();
                if (now() - stableSince >= interval) return value;
            } else stableSince = null;
            if (now() - lastReport >= 5000) {
                report(`${phase}，已等待${Math.floor((now() - began) / 1000)}秒；${p.describe()}`);
                lastReport = now();
            }
            await p.sleep(Math.min(interval, timeout - (now() - began)));
        }
        throw new Error(`锁定入口超时：${phase}；${p.describe()}；停止后续操作`);
    }

    await p.returnMainUi();
    const initial = await wait('确认大世界或已打开的背包', async () => {
        const state = await p.inventory();
        return state.world || state.checked || state.unchecked ? state : null;
    });
    let lastOpen = now(), openAttempts = 0;
    if (initial.world && !initial.checked && !initial.unchecked) {
        await p.openInventory();
        openAttempts++;
        lastOpen = now();
    }
    await wait('等待背包图标出现', async deadline => {
        const state = await p.inventory();
        if (now() >= deadline) return null;
        if (state.checked || state.unchecked) return state;
        // I is a toggle: only resend when a fresh frame still proves world UI.
        if (state.world && openAttempts < 3 && now() - lastOpen >= 4000) {
            await p.openInventory();
            openAttempts++;
            lastOpen = now();
        }
        return null;
    });
    let lastTabClick = -Infinity, tabAttempts = 0;
    await wait('等待圣遗物页签选中', async deadline => {
        const state = await p.inventory();
        if (now() >= deadline) return null;
        if (state.checked) return state;
        if (state.unchecked && tabAttempts < 3 && now() - lastTabClick >= 2000) {
            await p.selectArtifactTab(state.unchecked);
            lastTabClick = now();
            tabAttempts++;
        }
        return null;
    });
    await p.openLockAssistance();
    const scheme = await wait('等待套装锁定方案入口', p.findSchemeEntry);
    await p.clickMatch(scheme);
    await wait('等待套装列表加载', p.hasSetList);
    report('锁定入口完成：已确认套装列表');
}
