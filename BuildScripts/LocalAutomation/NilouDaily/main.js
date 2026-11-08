(async function () {
    const plan = JSON.parse(file.readTextSync("plan.json"));
    const planner = eval(file.readTextSync("planner.js"));
    const uid = String(settings.requiredUid || "");
    const receipt = { planId: plan.id, uid, startedAt: new Date().toISOString(),
        status: "running", bossRuns: [], stage: "preflight" };

    function save(name, value) {
        const text = JSON.stringify(value, null, 2);
        if (!file.writeTextSync(name, text) || file.readTextSync(name) !== text) {
            throw new Error("无法保存或读回养成记录：" + name);
        }
    }
    async function verifyUid() {
        if (String(await genshin.uid()) !== uid) throw new Error("养成任务UID变化，停止。");
    }
    async function inventory() {
        await genshin.returnMainUi();
        await sleep(1000);
        await verifyUid();
        const query = { gridScreenName: "CharacterDevelopmentItems", stopByItemSort: true,
            itemNames: plan.materials.map(item => item.name) };
        const first = planner.countsFrom(await dispatcher.runTask(new SoloTask("CountInventoryItem", query)), plan.materials);
        await sleep(1500);
        const second = planner.countsFrom(await dispatcher.runTask(new SoloTask("CountInventoryItem", query)), plan.materials);
        if (first.some((count, index) => count !== second[index])) {
            throw new Error("两次青金库存识别不一致，停止并保留记录。");
        }
        await genshin.returnMainUi();
        await sleep(1000);
        await verifyUid();
        log.info("[MATERIAL_DAILY] 青金库存（碎屑、断片、块、金）=" + JSON.stringify(second));
        return second;
    }

    try {
        if (!plan.id || plan.materials.length !== 4 ||
            new Set(plan.materials.map(item => item.name)).size !== 4 ||
            plan.materials.some(item => !item.name || !Number.isInteger(item.required) || item.required < 0) ||
            !Number.isInteger(plan.maxBossRunsPerSession) || plan.maxBossRunsPerSession < 1 || plan.maxBossRunsPerSession > 10) {
            throw new Error("养成计划配置无效。");
        }
        await eval(file.readTextSync("party-check.js"));
        let progress = JSON.parse(file.readTextSync("progress.json"));
        if (progress.uid !== uid || progress.planId !== plan.id || !["boss", "leyline"].includes(progress.phase)) {
            throw new Error("养成阶段记录不属于当前计划或账号。");
        }
        save("progress.json", progress);
        save("last-run.json", receipt);
        if (progress.phase === "boss") {
            receipt.stage = "inventory";
            save("last-run.json", receipt);
            let counts = await inventory();
            receipt.initialInventory = counts;
            for (let attempt = 0; !planner.enough(counts, plan.materials); attempt++) {
                if (attempt >= plan.maxBossRunsPerSession) throw new Error("已到本次Boss调用上限，库存仍不足，停止等待复核。");
                await verifyUid();
                const run = { before: counts, startedAt: new Date().toISOString(), status: "started" };
                receipt.bossRuns.push(run);
                receipt.stage = "boss";
                save("last-run.json", receipt);
                log.info("[MATERIAL_DAILY] 青金不足，执行一次 " + plan.bossName);
                const param = new AutoBossParam();
                param.BossName = plan.bossName;
                param.StrategyName = plan.strategyName;
                param.TeamName = String(settings.partyName);
                param.SpecifyRunCount = true;
                param.RunCount = 1;
                param.UseTransientResin = false;
                param.UseFragileResin = false;
                param.ReviveRetryCount = 0;
                param.ReturnToStatueAfterEachRound = false;
                param.RewardRecognitionEnabled = true;
                param.Timeout = 240;
                await dispatcher.runAutoBossTask(param);
                receipt.stage = "post_boss_inventory";
                save("last-run.json", receipt);
                const after = await inventory();
                run.after = after;
                run.finishedAt = new Date().toISOString();
                const gain = planner.units(after) - planner.units(counts);
                if (gain < 0) throw new Error("领奖后宝石总量下降，停止等待核对库存。");
                if (gain === 0) {
                    run.status = "no_confirmed_inventory_gain";
                    receipt.status = "boss_pending_no_inventory_gain";
                    log.warn("[MATERIAL_DAILY] 库存未确认增加，可能树脂不足或领奖未完成；本次停止资源任务，维持Boss阶段。");
                    return;
                }
                run.status = "inventory_gain_confirmed";
                run.sliverEquivalentGain = gain;
                counts = after;
                save("last-run.json", receipt);
            }
            progress = { planId: plan.id, uid, phase: "leyline", materialSatisfiedAt: new Date().toISOString(), inventory: counts };
            save("progress.json", progress);
            receipt.materialGoalReached = true;
            log.info("[MATERIAL_DAILY] 青金已达到含低阶合成的目标，持久化切换到地脉阶段。");
        }
        receipt.stage = "leyline";
        save("last-run.json", receipt);
        await verifyUid();
        const leyline = new AutoLeyLineOutcropParam(1, plan.leylineCountry, plan.leylineType);
        leyline.Team = String(settings.partyName);
        leyline.FriendshipTeam = "";
        leyline.IsResinExhaustionMode = true;
        leyline.OpenModeCountMin = false;
        leyline.UseTransientResin = false;
        leyline.UseFragileResin = false;
        leyline.IsGoToSynthesizer = false;
        leyline.ScanDropsAfterRewardEnabled = false;
        leyline.Timeout = 180;
        const fight = leyline.FightConfig;
        const previous = { StrategyName: fight.StrategyName, GuardianAvatar: fight.GuardianAvatar,
            GuardianCombatSkip: fight.GuardianCombatSkip, SeekEnemyEnabled: fight.SeekEnemyEnabled };
        try {
            fight.StrategyName = plan.strategyName;
            fight.GuardianAvatar = "";
            fight.GuardianCombatSkip = false;
            fight.SeekEnemyEnabled = true;
            log.info("[MATERIAL_DAILY] 执行 " + plan.leylineCountry + " / " + plan.leylineType);
            await dispatcher.runAutoLeyLineOutcropTask(leyline);
        } finally {
            for (const property of Object.keys(previous)) fight[property] = previous[property];
        }
        receipt.status = "completed";
    } catch (error) {
        receipt.status = "failed";
        receipt.error = String(error);
        log.error("[MATERIAL_DAILY] " + String(error));
        throw error;
    } finally {
        receipt.finishedAt = new Date().toISOString();
        save("last-run.json", receipt);
    }
})();
