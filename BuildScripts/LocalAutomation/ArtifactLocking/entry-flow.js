// UID and return-to-world are owned by the caller. I is a toggle, never a retry.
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

    await p.sleep(0); // Observe cancellation before the first input.
    const initial = await p.inspectPage();
    if (!initial.inventoryOpen && !initial.artifactReady) {
        report('单次打开背包');
        await p.openInventory();
        await p.sleep(2000);
    }
    let ready = initial.artifactReady ? initial : null;
    if (!ready) {
        let lastTabClick = now(), tabAttempts = 1;
        report('切换到圣遗物页签');
        await p.selectArtifactTab();
        ready = await wait('等待圣遗物目标页', async deadline => {
            const page = await p.inspectPage();
            if (now() >= deadline) return null;
            if (page.artifactReady) return page;
            // Selecting a tab is idempotent. Do not gate it on the broken icon matcher.
            if (tabAttempts < 8 && now() - lastTabClick >= 3000) {
                report(`重新选择圣遗物页签，第${tabAttempts + 1}次`);
                await p.selectArtifactTab();
                lastTabClick = now();
                tabAttempts++;
            }
            return null;
        });
    }
    await p.openLockAssistance(ready);
    const scheme = await wait('等待套装锁定方案入口', p.findSchemeEntry);
    await p.clickMatch(scheme);
    await wait('等待套装列表加载', p.hasSetList);
    report('锁定入口完成：已确认套装列表');
}
