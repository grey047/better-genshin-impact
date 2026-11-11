(async function () {
    const plan = JSON.parse(file.readTextSync("plan.json"));
    const planner = eval(file.readTextSync("planner.js"));
    const uid = String(settings.requiredUid || "");
    const singleBossTrial = settings.singleBossTrial === true;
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
    async function scanInventory(query) {
        let recording = settings.captureInventoryFrames === true;
        const frames = [];
        const folder = "diagnostics/" + Date.now();
        const capture = (async function () {
            while (recording && frames.length < 80) {
                await sleep(1000);
                if (!recording) break;
                let screen;
                try {
                    screen = captureGameRegion();
                    const path = folder + "/" + String(frames.length).padStart(3, "0") + ".png";
                    if (!file.writeImageSync(path, screen.srcMat)) break;
                    frames.push({ path, at: new Date().toISOString() });
                } catch (error) {
                    log.warn("[MATERIAL_DAILY] 诊断截图停止：" + String(error));
                    break;
                } finally {
                    if (screen) screen.dispose();
                }
            }
        })();
        try {
            try {
                return await dispatcher.runTask(new SoloTask("CountInventoryItem", query));
            } catch (error) {
                if (!String(error).includes("Sequence contains more than one matching element")) throw error;
                log.warn("[MATERIAL_DAILY] 原生背包网格出现重复候选，等待后仅重读库存一次。");
                await genshin.returnMainUi();
                await sleep(2000);
                await verifyUid();
                return await dispatcher.runTask(new SoloTask("CountInventoryItem", query));
            }
        } finally {
            recording = false;
            await capture;
            if (frames.length) {
                save(folder + "/frames.json", frames);
                receipt.diagnostics = receipt.diagnostics || [];
                receipt.diagnostics.push(folder + "/frames.json");
            }
        }
    }
    async function inventory() {
        await genshin.returnMainUi();
        await sleep(1000);
        await verifyUid();
        const query = { gridScreenName: "CharacterDevelopmentItems", stopByItemSort: false,
            itemNames: plan.materials.map(item => item.name) };
        const first = planner.countsFrom(await scanInventory(query), plan.materials);
        await sleep(1500);
        const second = planner.countsFrom(await scanInventory(query), plan.materials);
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
            plan.materials.some(item => !item.name) ||
            !Number.isInteger(plan.requiredDropUnits) || plan.requiredDropUnits <= 0 ||
            !Number.isInteger(plan.maxBossRunsPerSession) || plan.maxBossRunsPerSession < 1 || plan.maxBossRunsPerSession > 10) {
            throw new Error("养成计划配置无效。");
        }
        if (settings.inventoryOnlyTrial === true) {
            await genshin.returnMainUi();
            await sleep(1000);
            await verifyUid();
        } else {
            await eval(file.readTextSync("party-check.js"));
        }
        let progress = JSON.parse(file.readTextSync("progress.json"));
        if (progress.uid !== uid || progress.planId !== plan.id || !["boss", "leyline"].includes(progress.phase) ||
            !Number.isInteger(progress.collectedUnits) || progress.collectedUnits < 0) {
            throw new Error("养成阶段记录不属于当前计划或账号。");
        }
        save("progress.json", progress);
        save("last-run.json", receipt);
        if (settings.inventoryOnlyTrial === true) {
            receipt.stage = "inventory_validation";
            receipt.inventory = await inventory();
            receipt.status = "inventory_verified";
            return;
        }
        if (progress.pendingBoss) {
            throw new Error("前次Boss领奖后的库存尚未核实，请先复核回执，停止新增讨伐。");
        }
        if (progress.phase === "boss") {
            receipt.stage = "baseline";
            save("last-run.json", receipt);
            let counts = progress.estimatedInventory || progress.lastInventory || progress.baselineInventory;
            if (!Array.isArray(counts) || counts.length !== 4 || counts.some(count => !Number.isInteger(count) || count < 0)) {
                counts = await inventory();
                progress.lastInventory = counts;
                save("progress.json", progress);
            }
            receipt.initialInventory = counts;
            receipt.baselineSource = "persisted_ledger";
            for (let attempt = 0; progress.collectedUnits < plan.requiredDropUnits; attempt++) {
                if (attempt >= plan.maxBossRunsPerSession) throw new Error("已到本次Boss调用上限，库存仍不足，停止等待复核。");
                await verifyUid();
                const run = { before: counts, startedAt: new Date().toISOString(), status: "started" };
                receipt.bossRuns.push(run);
                receipt.stage = "boss";
                save("last-run.json", receipt);
                progress.pendingBoss = { before: counts, startedAt: run.startedAt };
                save("progress.json", progress);
                log.info("[MATERIAL_DAILY] 青金不足，执行一次 " + plan.bossName);
                const param = new AutoBossParam();
                param.BossName = plan.bossName;
                param.StrategyName = plan.strategyName;
                // 四人已在任务开头核对，逐轮复用当前队伍，避免在战斗区域反复打开编队界面。
                param.TeamName = "";
                param.SpecifyRunCount = true;
                param.RunCount = 1;
                param.UseTransientResin = false;
                param.UseFragileResin = false;
                // 原生角色倒下处理会先传送神像恢复，再重试当前尚未领奖的一轮。
                param.ReviveRetryCount = 1;
                param.ReturnToStatueAfterEachRound = false;
                param.RewardRecognitionEnabled = true;
                param.RewardRecognitionRequiredItemNames = plan.materials.map(item => item.name).join(",");
                param.Timeout = 240;
                log.info("[MATERIAL_DAILY] 本轮允许回神像恢复后重试1次；领奖异常仍停止核对。");
                await dispatcher.runAutoBossTask(param);
                run.completedRewardCount = Number(param.CompletedRewardCount);
                run.rewards = JSON.parse(String(param.RewardSummaryJson));
                progress.pendingBoss.completedRewardCount = run.completedRewardCount;
                progress.pendingBoss.rewards = run.rewards;
                save("progress.json", progress);
                receipt.stage = "reward_ledger";
                save("last-run.json", receipt);
                if (run.completedRewardCount === 0) {
                    progress.pendingBoss = null;
                    save("progress.json", progress);
                    run.status = "no_reward_claimed";
                    receipt.status = "boss_no_reward_claimed";
                    log.info("[MATERIAL_DAILY] 原生任务本轮未领取奖励，结束本次资源任务，维持Boss阶段。");
                    return;
                }
                if (run.completedRewardCount !== 1) throw new Error("单轮领奖次数不符，停止核对。");
                const drops = planner.rewardCounts(run.rewards, plan.materials);
                let after;
                let gain;
                if (drops) {
                    gain = planner.units(drops);
                    after = counts.map((count, index) => count + drops[index]);
                    run.status = "reward_page_counted";
                    run.afterIsEstimate = true;
                    run.dropCounts = drops;
                } else {
                    log.warn("[MATERIAL_DAILY] 本轮目标掉落未可靠识别，仅补查背包核对，不重提领奖。");
                    receipt.stage = "inventory_recovery";
                    save("last-run.json", receipt);
                    after = await inventory();
                    gain = planner.units(after) - planner.units(counts);
                    if (gain <= 0) throw new Error("异常核对无法确认本轮新增材料，停止。");
                    run.status = "inventory_recovery_counted";
                    run.afterIsEstimate = false;
                    progress.lastInventory = after;
                }
                run.after = after;
                run.finishedAt = new Date().toISOString();
                run.sliverEquivalentGain = gain;
                counts = after;
                progress.collectedUnits += gain;
                progress.estimatedInventory = after;
                progress.pendingBoss = null;
                save("progress.json", progress);
                receipt.collectedUnits = progress.collectedUnits;
                receipt.remainingUnits = Math.max(0, plan.requiredDropUnits - progress.collectedUnits);
                log.info("[MATERIAL_DAILY] 本轮青金新增 " + gain + " 碎屑单位，累计 " + progress.collectedUnits + "/" + plan.requiredDropUnits);
                save("last-run.json", receipt);
                if (singleBossTrial) {
                    receipt.status = "single_boss_trial_completed";
                    log.info("[MATERIAL_DAILY] 单轮试跑结束，已确认本轮库存增量。");
                    return;
                }
            }
            progress = { ...progress, phase: "leyline", materialSatisfiedAt: new Date().toISOString(), inventory: counts };
            save("progress.json", progress);
            receipt.materialGoalReached = true;
            log.info("[MATERIAL_DAILY] 累计新增青金掉落已达到目标，持久化切换到地脉阶段。");
        }
        receipt.stage = "leyline";
        save("last-run.json", receipt);
        if (singleBossTrial) {
            receipt.status = "trial_goal_already_met";
            log.info("[MATERIAL_DAILY] 材料目标已经满足，试跑结束。");
            return;
        }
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
