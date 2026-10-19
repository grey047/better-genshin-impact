import {enterLockingSettings} from './entry-flow.js';
import {findTextInRegion} from './lib.js';

export async function openArtifactLockingEntry(config, report) {
    const resources = [];
    let observation = '尚未观察';
    function template(name, x, y, w, h, threshold) {
        const mat = file.readImageMatSync(`assets/entry/${name}.png`);
        resources.push(mat);
        const ro = RecognitionObject.TemplateMatch(mat, x, y, w, h);
        resources.push(ro.TemplateImageGreyMat);
        ro.Threshold = threshold;
        ro.DrawOnWindow = false;
        return ro;
    }
    function match(capture, ro) {
        const found = capture.find(ro);
        try {
            return found.isEmpty() ? null : {x: found.x + found.width / 2, y: found.y + found.height / 2};
        } finally { found.dispose(); }
    }
    try {
        const world = template('paimon_menu', 0, 0, 480, 270, 0.85);
        const checked = template('bag_artifact_checked', 450, 0, 500, 130, 0.8);
        const unchecked = template('bag_artifact_unchecked', 450, 0, 500, 130, 0.87);
        await enterLockingSettings({
            returnMainUi: () => genshin.returnMainUi(), sleep, report,
            describe: () => observation,
            inventory: () => {
                const screen = captureGameRegion();
                try {
                    const state = {checked: match(screen, checked), unchecked: match(screen, unchecked), world: match(screen, world)};
                    observation = `capture=${screen.width}x${screen.height}, world=${!!state.world}, bagChecked=${!!state.checked}, bagUnchecked=${!!state.unchecked}`;
                    return state;
                } finally { screen.dispose(); }
            },
            openInventory: () => { log.info('[ARTIFACT_LOCK] 确认大世界，发送背包键I'); keyPress('I'); },
            selectArtifactTab: point => click(Math.round(point.x), Math.round(point.y)),
            openLockAssistance: () => click(394, 1017),
            findSchemeEntry: () => findTextInRegion(148, 696, 322, 760, '套装锁定方案')
                || findTextInRegion(146, 290, 332, 366, '套装锁定方案'),
            clickMatch: point => click(Math.round(point.x), Math.round(point.y)),
            hasSetList: () => {
                const screen = captureGameRegion();
                let list;
                try {
                    list = screen.deriveCrop(142, 209, 242, 745);
                    const texts = list.findMulti(RecognitionObject.ocrThis);
                    for (let i = 0; i < texts.count; i++) {
                        const text = String(texts[i].text).trim();
                        if (config.some(set => text === set.set_name || (set.alias || []).some(alias => text.includes(alias)))) return true;
                    }
                    observation = `套装列表OCR文本数=${texts.count}`;
                    return false;
                } finally { if (list) list.dispose(); screen.dispose(); }
            }
        });
    } finally {
        for (const resource of resources.reverse()) if (resource) resource.dispose();
    }
}
