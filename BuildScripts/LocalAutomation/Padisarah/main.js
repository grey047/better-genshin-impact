(async function () {
    const routes = JSON.parse(file.readTextSync("routes.json"));
    const uid = String(settings.requiredUid || "");
    const report = { uid, startedAt: new Date().toISOString(), status: "running", routes: [] };
    function save() {
        if (!file.writeTextSync("last-run.json", JSON.stringify(report, null, 2))) throw new Error("采集回执写入失败。");
    }
    async function count() {
        await genshin.returnMainUi();
        await sleep(1000);
        if (String(await genshin.uid()) !== uid) throw new Error("UID变化，停止采集。");
        const results = await dispatcher.runTask(new SoloTask("CountInventoryItem", {
            gridScreenName: "Materials", itemNames: ["帕蒂沙兰"], stopByItemSort: false
        }));
        const value = results["帕蒂沙兰"];
        if (!Number.isInteger(value) || value < 0) throw new Error("无法确认帕蒂沙兰数量。");
        return value;
    }
    try {
        if (routes.length !== 6 || routes.some(route => route.path.includes("桓那兰那"))) throw new Error("采集范围不符。");
        await eval(file.readTextSync("party-check.js"));
        report.startingCount = await count();
        report.targetCount = report.startingCount + 41;
        let current = report.startingCount;
        save();
        dispatcher.addTimer(new RealtimeTimer("AutoPick"));
        for (const route of routes) {
            if (current >= report.targetCount) break;
            await genshin.returnMainUi();
            await sleep(1000);
            if (String(await genshin.uid()) !== uid) throw new Error("UID变化，停止采集。");
            const item = { name: route.name, before: current, startedAt: new Date().toISOString(), status: "running" };
            report.routes.push(item);
            save();
            log.info("[PADISARAH] 开始 " + route.name + "，当前库存 " + current);
            await pathingScript.runFileFromUser(route.path);
            await sleep(1800);
            current = await count();
            item.after = current;
            item.gained = current - item.before;
            item.status = "completed";
            item.finishedAt = new Date().toISOString();
            report.finalCount = current;
            report.gained = current - report.startingCount;
            save();
            log.info("[PADISARAH] 完成 " + route.name + "，新增 " + item.gained + "，累计 " + report.gained);
            if (item.gained < 0) throw new Error("采集过程中库存减少，停止核对。");
        }
        const confirm = await count();
        if (confirm !== current) throw new Error("最终库存复核不一致。");
        report.finalCount = current;
        report.gained = current - report.startingCount;
        report.remaining = Math.max(0, report.targetCount - current);
        report.status = report.remaining === 0 ? "target_reached" : "available_routes_completed";
        log.info("[PADISARAH] 本次新增 " + report.gained + "，剩余缺口 " + report.remaining);
    } catch (error) {
        report.status = "failed";
        report.error = String(error);
        throw error;
    } finally {
        report.finishedAt = new Date().toISOString();
        save();
    }
})();
