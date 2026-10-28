(async function () {
    const receipt = {startedAt:new Date().toISOString(), status:"running", requiredUid:"611767492", craftSubmitted:false};
    const save = () => { if(!file.writeTextSync("last-run.json",JSON.stringify(receipt,null,2),false)) throw new Error("保存试跑回执失败"); };
    save();
    try {
        const uid = String(await genshin.uid());
        receipt.observedUid=uid;
        if(uid!==receipt.requiredUid) throw new Error("当前UID不符，停止试跑："+uid);
        log.info("[RESIN_PROBE] UID通过，3秒后测试；不会点击合成");
        await sleep(3000);
        await genshin.probeCondensedResinQuantity();
        receipt.status="completed";
    } catch(error) {
        receipt.status="failed";receipt.error=String(error);
        log.error("[RESIN_PROBE] 停止："+String(error));
        throw error;
    } finally { receipt.finishedAt=new Date().toISOString();save(); }
})();
