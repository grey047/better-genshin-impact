// Adapted from AutoCode 6.6.2, eafea08d0658cdcfb0ac5d24020f353bbcf2bf53.
// Retains its local codes.txt input, image templates and per-UID text records.
const targetUid = String(settings.requiredUid || "");
const imageCache = {};
const terminalStates = ["redeemed", "already_redeemed", "user_confirmed_redeemed", "expired", "invalid"];

function codeKey(code) { return code.trim().toUpperCase(); }

function readCodes(text) {
    const seen = new Set();
    const entries = [];
    for (const raw of text.replace(/^\uFEFF/, "").split(/\r?\n/)) {
        const line = raw.trim();
        if (!line || line.startsWith("#")) continue;
        const fields = line.split(",");
        const code = fields[0].trim();
        if (fields.length > 2 || !/^[a-zA-Z0-9]{4,64}$/.test(code))
            throw new Error("码表格式不正确：" + line);
        const deadline = (fields[1] || "").trim();
        let expiresAt = null;
        if (deadline) {
            // New entries use ISO 8601 with an explicit zone. Also accept upstream local dates.
            const normalized = /^\d{4}\.\d{2}\.\d{2} /.test(deadline)
                ? deadline.replace(/\./g, "-").replace(" ", "T") : deadline;
            if (!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(Z|[+-]\d{2}:\d{2})?$/.test(normalized))
                throw new Error("截止时间格式不正确：" + code);
            expiresAt = Date.parse(normalized);
            if (!Number.isFinite(expiresAt)) throw new Error("无效截止时间：" + code);
        }
        const key = codeKey(code);
        if (!seen.has(key)) { entries.push({ code, expiresAt }); seen.add(key); }
    }
    return entries;
}

function mustWrite(path, text, append = false) {
    if (!file.writeTextSync(path, text, append))
        throw new Error("保存兑换记录失败，停止后续兑换：" + path);
}

function optionalText(path) { return file.isExists(path) ? file.readTextSync(path) : ""; }

function readHistory(uid) {
    const redeemedPath = "record/record_" + uid + ".txt";
    const stoppedPath = "record/skipped_" + uid + ".txt";
    const journalPath = "record/results_" + uid + ".log";
    const legacyJournalPath = "record/results_" + uid + ".jsonl";
    const known = new Set();
    for (const path of [redeemedPath, stoppedPath]) {
        for (const code of file.readTextSync(path).split(/\r?\n/))
            if (code.trim()) known.add(codeKey(code));
    }
    // Recover a confirmed result if the subsequent text-file write was interrupted.
    for (const line of (optionalText(legacyJournalPath) + "\n" + optionalText(journalPath)).split(/\r?\n/)) {
        if (!line.trim()) continue;
        const result = JSON.parse(line);
        if (String(result.uid) !== uid) throw new Error("兑换记录 UID 不匹配");
        if (terminalStates.includes(result.status)) known.add(codeKey(result.code));
    }
    const recovery = [];
    const previousText = optionalText("last-run.json");
    if (previousText.trim()) {
        const previous = JSON.parse(previousText);
        if (String(previous.uid) === uid) {
            for (const result of previous.results || [])
                if (String(result.uid) === uid && terminalStates.includes(result.status) && !known.has(codeKey(result.code))) {
                    recovery.push(result);
                    known.add(codeKey(result.code));
                }
        }
    }
    return { known, redeemedPath, stoppedPath, journalPath, recovery };
}

function verifyRecordWrites(history) {
    for (const path of [history.journalPath, history.redeemedPath, history.stoppedPath])
        mustWrite(path, "", true); // Check actual destination before any redemption, never truncate history.
}

async function verifyAccount() {
    if (!/^[1-9]\d{8}$/.test(targetUid)) throw new Error("未配置有效的小号 UID");
    const actual = String(await genshin.uid());
    if (actual !== targetUid)
        throw new Error("账号不符：当前 " + actual + "，目标 " + targetUid + "，停止兑换");
}

function template(name) {
    if (!imageCache[name])
        imageCache[name] = RecognitionObject.TemplateMatch(file.readImageMatSync("assets/" + name + ".png"));
    return imageCache[name];
}

function findImage(name) {
    const frame = captureGameRegion();
    try {
        const result = frame.find(template(name));
        return result.isExist() ? result : null;
    } finally { frame.dispose(); }
}

async function clickImage(name) {
    for (let elapsed = 0; elapsed <= 15000; elapsed += 500) {
        const result = findImage(name);
        if (result) { result.click(); await sleep(700); return; }
        if (elapsed < 15000) await sleep(500);
    }
    throw new Error("等待兑换界面超时：" + name);
}

function readResult() {
    const frame = captureGameRegion();
    try {
        for (const pair of [["used", "already_redeemed"], ["expired", "expired"],
            ["invalid", "invalid"], ["not_open", "not_open"]]) {
            if (frame.find(template(pair[0])).isExist()) return pair[1];
        }
        // Upstream confirm.png is only a generic Confirm button, not proof of success.
        const texts = frame.findMulti(RecognitionObject.ocr(0, 0, 1920, 1080));
        for (let index = 0; index < texts.count; index++)
            if (String(texts[index].text).replace(/\s/g, "").includes("兑换成功")) return "redeemed";
        return null;
    } finally { frame.dispose(); }
}

async function waitForResult() {
    for (let elapsed = 0; elapsed <= 15000; elapsed += 500) {
        const status = readResult();
        if (status) return status;
        if (elapsed < 15000) await sleep(500);
    }
    return "unknown";
}

async function openCodeUI() {
    keyPress("ESCAPE");
    await sleep(2000);
    await clickImage("settings");
    await clickImage("account");
    await clickImage("go_to_redeem");
}

function recordResult(history, code, status, source, report) {
    const result = { uid: targetUid, server: "America", code, status,
        at: new Date().toISOString(), source };
    // Preserve observed game result even if journal/text recording subsequently fails.
    report.results.push(result);
    report.attempt = null;
    mustWrite("last-run.json", JSON.stringify(report, null, 2));
    log.info("[AUTO_CODE_OBSERVED] " + code + " -> " + status);
    mustWrite(history.journalPath, JSON.stringify(result) + "\n", true);
    if (terminalStates.includes(status)) {
        const path = ["expired", "invalid"].includes(status) ? history.stoppedPath : history.redeemedPath;
        mustWrite(path, code + "\n", true);
        history.known.add(codeKey(code));
    }
    log.info("[AUTO_CODE] " + code + " -> " + status);
    return result;
}

(async function () {
    const report = { uid: targetUid, server: "America", startedAt: new Date().toISOString(),
        status: "running", skipped: 0, results: [] };
    let uiOpened = false;
    try {
        setGameMetrics(1920, 1080, 1);
        await verifyAccount();
        const history = readHistory(targetUid);
        const codes = readCodes(file.readTextSync("codes.txt"));
        if (history.recovery.length || codes.some(entry => !history.known.has(codeKey(entry.code)))) verifyRecordWrites(history);
        // Make confirmed prior observations durable before replacing their only receipt.
        for (const result of history.recovery) {
            mustWrite(history.journalPath, JSON.stringify(result) + "\n", true);
            const path = ["expired", "invalid"].includes(result.status) ? history.stoppedPath : history.redeemedPath;
            mustWrite(path, result.code + "\n", true);
            log.info("[AUTO_CODE_RECOVERED] " + result.code + " -> " + result.status);
        }
        report.recovered = history.recovery.length;
        mustWrite("last-run.json", JSON.stringify(report, null, 2));
        for (const entry of codes) {
            if (history.known.has(codeKey(entry.code))) { report.skipped++; continue; }
            if (entry.expiresAt !== null && Date.now() >= entry.expiresAt) {
                recordResult(history, entry.code, "expired", "codes.txt deadline", report);
                continue;
            }
            if (report.results.filter(r => r.source === "game").length >= 30) {
                report.status = "partial";
                break;
            }
            if (!uiOpened) {
                await genshin.returnMainUi();
                await verifyAccount();
                uiOpened = true;
                await openCodeUI();
            }
            if (readResult()) throw new Error("新打开的兑换界面仍有旧结果，停止本批");
            await clickImage("input_code");
            keyDown("VK_CONTROL");
            try { keyPress("A"); } finally { keyUp("VK_CONTROL"); }
            await inputText(entry.code);
            await sleep(500);
            report.attempt = { code: entry.code, phase: "submission_pending", at: new Date().toISOString() };
            mustWrite("last-run.json", JSON.stringify(report, null, 2));
            await clickImage("redeem");
            const status = await waitForResult();
            recordResult(history, entry.code, status, "game", report);
            if (status === "unknown") throw new Error("无法确认兑换结果，保留待处理：" + entry.code);
            if (status === "redeemed") await clickImage("confirm");
            await sleep(5500);
            // Success confirmation can close the input dialog; do not assume Clear still exists.
            await genshin.returnMainUi();
            uiOpened = false;
        }
        if (report.status === "running") report.status = "completed";
        log.info("[AUTO_CODE] 完成，跳过 " + report.skipped + " 个已处理码，本次结果 " + report.results.length + " 条");
    } catch (error) {
        report.status = "failed";
        report.error = String(error);
        log.error("[AUTO_CODE] " + report.error);
        throw error;
    } finally {
        if (uiOpened) {
            try { await genshin.returnMainUi(); }
            catch (error) {
                report.status = "failed";
                report.cleanupError = String(error);
                log.error("[AUTO_CODE] 返回主界面失败：" + report.cleanupError);
            }
        }
        report.finishedAt = new Date().toISOString();
        mustWrite("last-run.json", JSON.stringify(report, null, 2));
    }
})();
