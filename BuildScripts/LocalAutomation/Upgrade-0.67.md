# BetterGI 0.67 本地升级

## 目标与边界

将官方0.67.0（6c222e1f1d0b8a6c7a1321cebee6fc626920c932）合并至现有定制代码1afcb92f，并在检查通过后更新固定运行目录。保持每日小号流程和累计材料记录；本次不新增通用测距功能。

在独立Git工作树BetterGI-upgrade-067中合并、适配和编译。主工作树的BetterGenshinImpact.sln未提交变更与BetterGI.DataCollector目录属于用户，必须保留。NuGet使用E:\DevCaches\nuget\packages。新版仓库AGENTS禁止直接启动主程序验证，本次使用编译、离线原生/OCR/脚本/配置兼容检查，部署后不宣称已完成游戏实跑。

## 必须保留的行为

- UID611767492前后校验、账号切换保护、ScriptGroup.stopOnError及背包满时停止。
- WindowsGraphicsCapture、背包键I、禁用圣遗物自动分解、普通桌面启动和原有关闭行为。
- NilouDaily累计117/106、phase=leyline及全部人工补记；不得由源码默认计划覆盖。
- AutoBoss可靠目标奖励识别、CompletedRewardCount/RewardSummaryJson脚本兼容；神像恢复后有界重试、未完成寻路禁止战斗领奖。
- 秘境FightOnly不领奖、不分解；共享战斗会话判断与本地approach/sprint指令。
- 任务级拾取过滤、追矿开关及诊断/移动控制改动。
- 浓缩树脂限量合成和提交后不盲重试；尘歌壶须臾树脂→摩拉→经验书的实际库存优先级。
- 独立纪行收尾、兑换码vault/record/last-run、全部现有路线与脚本设置。

## 执行与验证

1. 固定上游标签、记录用户文件和主工作树变更；只在候选树解决12处冲突。
2. 按新GameRuntime、SoloTask结果、树脂选择器、任务注册器迁移本地改动；不得用旧整文件覆盖新版架构。
3. 编译主项目与测试项目，执行账号保护、脚本失败策略、FightOnly、材料记账、限量合成、采购优先级、接近/拾取相关回归。用真实V8绑定和离线OCR样本验证新的API兼容与模型可加载。
4. 固定候选提交和二进制哈希；验证现有User配置能反序列化、脚本入口仍能构建参数，尤其原生任务失败不能被JS当成成功。
5. 确认无运行中的BetterGI任务，备份现用程序文件；主树快进至候选，恢复原.sln变更且校验DataCollector未变。
6. 只部署程序和依赖，保护User、log、缓存、插件及记录；新模型资源由NuGet构建输出提供，不手工创建源码Assets目录。
7. 比对部署哈希和User清单；保留回滚路径与验证回执，按实际结果更新定时任务的版本/接口说明。

## 当前状态

已迁移运行环境、任务返回值、账号保护与资源策略。191项逻辑回归和17项真实V8/离线OCR检查通过；额外脚本测试及采集器兼容编译已完成。发布将使用.NET10自包含包，部署到固定历史运行路径以兼容已有启动脚本，User和日志路径不变。最终状态以本次升级回执为准。

## 构建与发布环境

.NET10 SDK为E:\DevTools\dotnet-10\dotnet.exe（10.0.404），NuGet缓存E:\DevCaches\nuget\packages。SDK未修改系统PATH。源码版本号按官方发布流程设为0.67.0；Fischless.GameCapture同时生成net8和net10目标，保留未提交DataCollector项目的构建兼容。使用Debug/x64、win-x64、自包含且非单文件发布，以便固定DLL哈希和原生加载检查；实际运行不依赖SDK或NuGet缓存。

原生参数构造依赖应用服务，离线V8测试使用上游参数工厂，验证真实属性绑定与任务入口的ResolveResinUsage归一化。不得把这些测试描述为主程序或游戏实跑。早期测试直接构造参数曾间接启动两个测试目录宿主，均已按路径、父PID、创建时间清理；修正后的测试不调用应用构造服务。
