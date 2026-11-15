from pathlib import Path
import hashlib,json
r=Path(r'D:\Games\Genshin Impact Tools\BetterGI\BetterGenshinImpact\bin\x64\Debug\net8.0-windows10.0.22621.0\User\JsScript\SwitchAccountMultipleMode\utils\account-flow.js')
out=Path(r'E:\DevCaches\BetterGI\daily-runs\20261115\account-server-fix');out.mkdir(parents=True,exist_ok=True)
old=r.read_text(encoding='utf-8-sig');(out/'account-flow.before.js').write_bytes(r.read_bytes())
marker='''    await p.selectAccount();
    if (p.server && p.server !== '不切换服务器') {'''
assert old.count(marker)==1
new=old.replace(marker,'''    await p.selectAccount();
    let serverAlreadySelected = false;
    if (p.server && p.server !== '不切换服务器') {''',1)
old_block='''        await text('开始游戏', 180000);
        await imageClick(p.assets.switchServer, '服务器列表');
        await imageClick(serverAsset, p.server);
        await imageClick(p.assets.confirmServer, '确认服务器');
    }
    await p.escape();'''
new_block='''        await text('开始游戏', 180000);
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
    if (!serverAlreadySelected) await p.escape();'''
assert new.count(old_block)==1
new=new.replace(old_block,new_block,1)
(out/'account-flow.candidate.mjs').write_text(new,encoding='utf-8')
(out/'change.json').write_text(json.dumps({'source':str(r),'beforeSha256':hashlib.sha256(r.read_bytes()).hexdigest(),'candidateSha256':hashlib.sha256((out/'account-flow.candidate.mjs').read_bytes()).hexdigest(),'boundary':'Only reuse server when two start-page observations show requested server and no alternate server list; final UID guard unchanged.','originalFailure':'Confirmation template did not appear within 90s; no error-time frame was retained, so absent dialog vs recognition failure is not claimed.'},ensure_ascii=False,indent=2),encoding='utf-8')
print('Prepared narrow server reuse branch; not yet deployed.')
