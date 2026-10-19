import {enterLockingSettings} from './entry-flow.js';
import {findTextInRegion} from './lib.js';

export async function openArtifactLockingEntry(config, report) {
    let observation = '尚未观察目标页';
    const inventoryTitles = ['背包', '武器', '圣遗物', '角色培养道具', '食物', '素材', '小道具', '任务', '贵重道具', '贵重物品', '摆设'];
    function readText(screen, x, y, w, h) {
        const crop = screen.deriveCrop(x, y, w, h);
        try {
            const found = crop.findMulti(RecognitionObject.ocrThis);
            const result = [];
            for (let i = 0; i < found.count; i++) {
                result.push({text: String(found[i].text).replace(/\s/g, ''),
                    x: x + found[i].x + found[i].width / 2, y: y + found[i].y + found[i].height / 2});
            }
            return result;
        } finally { crop.dispose(); }
    }
    await enterLockingSettings({
        sleep, report, describe: () => observation,
        inspectPage: () => {
            const screen = captureGameRegion();
            try {
                const headers = readText(screen, 50, 0, 400, 140);
                const lockEntry = readText(screen, 200, 930, 420, 140).find(row => row.text.includes('锁定辅助'));
                const artifactReady = headers.some(row => row.text === '圣遗物') || !!lockEntry;
                observation = `capture=${screen.width}x${screen.height}, header=${JSON.stringify(headers.map(row => row.text))}, lockAssistance=${!!lockEntry}`;
                return {artifactReady, inventoryOpen: artifactReady || headers.some(row => inventoryTitles.includes(row.text)), lockEntry};
            } finally { screen.dispose(); }
        },
        openInventory: () => { log.info('[ARTIFACT_LOCK] 单次发送背包键I'); keyPress('I'); },
        selectArtifactTab: () => { log.info('[ARTIFACT_LOCK] 点击圣遗物页签'); click(671, 46); },
        openLockAssistance: page => page.lockEntry
            ? click(Math.round(page.lockEntry.x), Math.round(page.lockEntry.y)) : click(394, 1017),
        findSchemeEntry: () => findTextInRegion(148, 696, 322, 760, '套装锁定方案')
            || findTextInRegion(146, 290, 332, 366, '套装锁定方案'),
        clickMatch: point => click(Math.round(point.x), Math.round(point.y)),
        hasSetList: () => {
            const screen = captureGameRegion();
            try {
                const rows = readText(screen, 142, 209, 242, 745);
                observation = `套装列表OCR文本数=${rows.length}`;
                return rows.some(row => config.some(set => row.text === set.set_name
                    || (set.alias || []).some(alias => row.text.includes(alias))));
            } finally { screen.dispose(); }
        }
    });
}
