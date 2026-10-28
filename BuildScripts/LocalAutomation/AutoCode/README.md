# 小号 AutoCode 接入

基于 [AutoCode 6.6.2](https://github.com/babalae/bettergi-scripts-list/tree/eafea08d0658cdcfb0ac5d24020f353bbcf2bf53/repo/js/AutoCode)。
保留原作者、模板图片、codes.txt 和按 UID 存储的文本记录。

用户选择由 Codex 每天检索公开兑换码并更新本地文件，脚本负责兑换和去重。
不部署网页爬虫服务，不使用数据库，不依赖 BetterGI 的国服码源。

## 文件约定

- codes.txt：每行 CODE 或 CODE,2026-10-26T04:00:00Z。无已知截止时间时只写码，不编造日期。
- codes-sources.json：Codex 的来源、检索时间和截止时间依据。游戏脚本不执行其中的内容。
- record/record_UID.txt：成功、游戏提示已领取，或用户明确确认已经兑换的码。
- record/skipped_UID.txt：游戏确认无效、过期或已经超过已知截止时间的码。
- record/results_UID.jsonl：逐条结果及来源。不能把未知结果写成已兑换。
- last-run.json：本次结果，供日常结束时核对。

码表和记录是运行数据，重新部署必须保留。去重忽略大小写但保留兑换码原文。
安装配置只允许 UID 611767492；读取不到 UID 时停止，不回退到 default 账户。
首次的 11 个已兑记录来自用户明确确认，不能标成脚本实测成功。

## 接入及范围

日常顺序：小号 UID 校验及队伍恢复 → 合成浓缩树脂（每次最多新合2个） → 领取每日奖励及重新探索派遣 → 自动秘境 → 领取尘歌壶奖励 → 小号自动兑换码 → 领取邮件 → 领取纪行奖励 → 退出。
小号配置 MaxCondensedResinCraftCount=2、DeferBattlePassRewards=true。限量合成需要两帧确认数量，不做自动重试；其他旧配置默认不限量且保留原纪行时机。
自动秘境使用原生自动耗尽模式（specifyResinUse=false），先用已有浓缩树脂，再用原粹树脂；不补充须臾或脆弱树脂。纪行可选武器等仍需手动选择。
Codex 每天 05:30 America/New_York 更新码表，日常每天（包括周末）06:00 运行。
日常已包含周末；若仍有赶不上下一次日常的临期码，由查码任务提醒用户。

原版仅标明国服支持；模板是中文界面。美服真实运行仍须以游戏日志和结果回执验证。
本地修正包括：严格 UID、无截止时间、可判定的界面等待，以及必须识别“兑换成功”文字。
原版 confirm.png 是通用“确认”按钮，不能单独作为兑换成功证据。
没有未处理码时不打开兑换页面。未知结果停止本批，不做盲目重试。
