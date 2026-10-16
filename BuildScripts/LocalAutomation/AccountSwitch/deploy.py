"""Patch the existing dropdown script, retaining other modes and OCR customizations."""
import argparse
import hashlib
import json
import re
from pathlib import Path


IMPORT = 'import {waitForScreen, runGlobalDropdown} from "./utils/account-flow";'
GLOBAL_FLOW = '''    async function GlobalDropDownMode() {
        const findImage = asset => {
            const region = captureGameRegion();
            try {
                const result = region.Find(asset.template || asset);
                return result.isExist() ? result : null;
            } finally { region.dispose(); }
        };
        await runGlobalDropdown({
            prepare: () => setGameMetrics(1920, 1080, 1),
            sleep, report: message => log.info(message),
            hasText: text => ocrMatch(text), findImage,
            isWorld: () => !!findImage({template: assetPaimonMenuIcon}),
            claimWelkin: () => genshin.blessingOfTheWelkinMoon(),
            leaveWorld: stateReturnToGenshinGate,
            selectAccount: stateChangeUser,
            clickMatch: result => clickCenter(result.x, result.y, result.width, result.height),
            escape: () => keyPress("VK_ESCAPE"), enterGame: () => click(960, 640),
            returnMainUi: () => genshin.returnMainUi(),
            finished: () => notification.send("账号【" + settings.username + "】切换成功"),
            server: settings.Servers,
            assets: {
                logout: login_out_account, confirm: confirm_switch_account, save: save_login_info,
                switchServer: switch_server, confirmServer: confirm_button,
                servers: {Asia: asia_server, Europe: europe_server, America: america_server, "TW,HK,MO": twhkmo_server}
            }
        });
    }

'''
TEXT_WAIT = '''    u.waitAndFindText = async function (text, x, y, w, h, internal = 500) {
        return await waitForScreen({
            phase: "识别文字：" + String(text), sleep,
            report: message => log.info(message), intervalMs: internal,
            probe: () => {
                const region = captureGameRegion();
                try {
                    const results = region.findMulti(RecognitionObject.ocr(x, y, w, h));
                    let found = null;
                    for (const target of (typeof text === "string" ? [text] : text)) {
                        found = u.findText(results, target);
                        if (!found) return null;
                    }
                    return found;
                } finally { region.dispose(); }
            }
        });
    }

'''


def patch_source(source):
    if IMPORT not in source:
        source = IMPORT + '\n' + source
    start = source.index('    async function GlobalDropDownMode() {')
    end = source.index('    // OCR模式 对应', start)
    source = source[:start] + GLOBAL_FLOW + source[end:]
    start = source.index('    u.waitAndFindText = async function')
    end = source.index('    // ======================================================', start)
    source = source[:start] + TEXT_WAIT + source[end:]
    # Only the account-list timeout changes; preserve account masking and glyph matching.
    start = source.index('    async function stateChangeUser() {')
    end = source.index('    async function stateEnterGame() {', start)
    selection = source[start:end]
    selection = selection.replace('最多识别8秒', '最多识别60秒')
    selection = selection.replace('Date.now() - start <= 8000', 'Date.now() - start <= 60000')
    source = source[:start] + selection + source[end:]
    return source


def deploy(runtime):
    folder = Path(runtime) / 'User/JsScript/SwitchAccountMultipleMode'
    path = folder / 'main.js'
    original = path.read_text(encoding='utf-8-sig')
    patched = patch_source(original)
    # Validate expected integration boundaries before modifying either runtime file.
    assert patched.count(IMPORT) == 1
    assert 'u.matchUserRelaxed' in patched and 'normalizeAccountOcrText' in patched
    assert 'Date.now() - start <= 60000' in patched
    module = Path(__file__).with_name('flow.js').read_bytes()
    target = folder / 'utils/account-flow.js'
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_bytes(module)
    temporary = path.with_suffix('.js.tmp')
    temporary.write_text(patched, encoding='utf-8')
    temporary.replace(path)
    return {'mainSha256': hashlib.sha256(path.read_bytes()).hexdigest(),
            'moduleSha256': hashlib.sha256(module).hexdigest(),
            'changed': original != patched, 'liveVerified': False}


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--runtime', required=True)
    args = parser.parse_args()
    print(json.dumps(deploy(args.runtime), ensure_ascii=False, indent=2))
