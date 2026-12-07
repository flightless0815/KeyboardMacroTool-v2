# 配置格式与兼容性

配置文件是**可手改的文本文件**（这是它的定位，不是副产品），所以"读得进来"比"结构漂亮"重要。
本文件记录：各版本长什么样、读取时接受什么/拒绝什么、老字段由谁归并、以及出问题时怎么回滚。

---

## 一、版本与形状

| 版本 | 形状 | 说明 |
|---|---|---|
| **v1** | `macros.json`：扁平的宏列表 | 旧版格式，只有迁移代码认识它 |
| **v2** | `engine.json`：`macros[]` 扁平列表 + `settings` | 本仓库的第一版；真实配置长期停在这里 |
| **v3** | `engine.json`：`presets[] → apps[] → macros[]`（两层：顶层宏配置 / 应用套） | 一个文件装全部 |
| **v4** | **`engine.json` 只是索引**（`settings` + `presets[{id,name,file}]`），每个顶层宏配置一个 `presets/<预设id>.json`（自包含） | 当前版本（`PresetDocument.CurrentVersion = 4`） |

拆分的目的（决策 `readability` + `split-storage`）：不同大类的配置分开存便于查找；
单文件自包含，坏一个不影响另一个。

## 二、读取规则

| 输入 | 行为 |
|---|---|
| v4 聚合文档（有人把手改的单文件放回来） | 照读，并警告"下次保存会拆开" |
| v4 索引 + `presets/*.json` | 正常路径；缺某个预设文件 → 只影响那一个顶层（如实警告 + 留空壳），其余照常加载 |
| **索引文件被当成完整文档读** | **拒绝**：那会把每个顶层看成空配置（现象是"宏全没了"）。`LooksLikeIndexDocument` 专门防这一条 |
| v3 | 结构升级到 v4（`UpgradeV3ToV4`：只改版本号与落盘形状，**不动任何宏字段**） |
| v2 | 链式迁移（v2 → v3 → v4） |
| v1（`macros.json`） | 链式迁移，并留 `backups/macros-v1-*.json` 快照；**旧文件不改写** |
| 版本号 > 引擎支持的版本 | **拒绝 + 只读**：绝不"按没有宏"处理，也绝不覆写用户文件 |
| 坏 JSON / 缺版本号 / 空内容 | 拒绝 + 只读 |

**Core 为什么不猜标量类型**：`"3"` 到底是一个整数字段还是一个内容就是 `"3"` 的文本字段？
Core 不认识任何具体动作，猜错的后果是把用户正文静默改成数组。所以 v4 迁移**只做结构升级**；
真正的类型化发生在**知道 schema 的地方** —— 界面（按字段类型写值）与插件的 `Normalize`。
读取侧本来就容错（`ActionParameters` 的 `Get*` 接受字符串形态），所以不转也不会丢东西。

## 三、路径安全与磁盘行为

- 索引里的 `file` 路径被**钉死在配置目录内**：手改索引写 `../../x.json` 也读不到外面（越界 → 跳过并警告）。
- 预设文件名由 `SafeId` 收敛（点号换下划线），不会跳出 `presets\`。
- 保存是**多文件原子写**：全部先写 `.tmp` → 全部成功后再逐个替换；替换阶段任何失败**回滚到写入前快照**
  并抛错（回 `EWriteFailed`），磁盘不会留下"索引指向不存在的文件"这种半套状态。
- **备份从不删数据**：每次保存前整目录快照进 `backups/<名字>/`（名字保证唯一，同一秒内连续保存不互相覆盖，
  只保留最近 20 份）；不再被引用的预设文件**移进备份目录**而不是删除。

## 四、旧动作字段的归并（由插件负责，宿主不认任何动作）

老配置里同一个动作可能有多种写法。归并规则写在**插件的 `Normalize`** 里，引擎只在加载配置后调用它：

| 动作 | 历史写法 | 现在 |
|---|---|---|
| `open_app` | ① `launches` 真数组 `[{"Path":…,"Args":…}]` ② **`launches` 是转义 JSON 文本**（v1/v2 的真实形态：`"[{\"Path\":…}]"`） ③ `path` + `args` ④ 单条 `path` | 统一成一行一个目标的多行文本：`D:\Demo\app.exe|--silent`（`Normalize` 认前三种；`path`/`args` 归并后移除） |
| `text` / `key_map` | `text` / `mappingTarget` | 直接映射（迁移代码里做，见 `ConfigMigration`） |
| 废弃动作 `send_hotkey` | — | 归为 `text`，并在 `originalAction` 里保留原名（信息不丢） |
| 未知动作 | — | **不丢信息**：id 与参数原样保留，界面上只读展示 |

**为什么要认"转义 JSON 文本"**：v2 配置里 `launches` 的值就是那种形态（实测用户配置正是如此）。
只按真数组处理的话，那段 JSON 会被当成"一行路径"塞回去 —— 宏从此启动不起来。这条有回归用例
（`tests\Kmt.Stability.Harness\ShippedPluginTests.LegacyParameterNormalization`）。

**归并只改内存**：引擎启动时归并结果只在内存生效，落盘交给既有保存路径 ——
不会出现"启动一次引擎就悄悄改了用户文件"。

## 五、跨版本混用的注意事项

- **旧引擎读不了 v4**：M1 产物支持到 v3；把 v4 配置指给 M1 引擎，它会拒绝读取并转只读
  （不覆写、不丢数据，但那台机器上就没有宏在跑）。
- **新引擎读 v2/v3 会迁移并落盘**，迁移前留 `backups/engine-v<源版本>-<时间戳>/`。
- **同一份配置别让两个引擎同时写**：索引与预设文件是多个文件，"两个写入者"之间的原子性没有保证。
- 开发/验收请用**副本**（`--config-dir` 指向 `.tooling\...`），别拿真实配置试迁移 ——
  `tools\demo-plugins.ps1` 与 `tools\verify-ui.ps1` 都是这么做的。

## 六、回滚

```powershell
# 1) 看有哪些快照（每次迁移/保存前都会留）
Get-ChildItem "$env:ProgramData\KeyboardMacroTool\backups" -Directory | Sort-Object LastWriteTime

# 2) 回滚：把某个快照里的文件覆盖回配置目录（先自己留一份当前状态的副本）
$snap = "$env:ProgramData\KeyboardMacroTool\backups\engine-v2-20260915-235147"
Copy-Item "$snap\engine.json" "$env:ProgramData\KeyboardMacroTool\engine.json" -Force

# 3) v4 遗留的 presets\ 不要在回滚后留着：移进备份目录（别直接删）
Move-Item "$env:ProgramData\KeyboardMacroTool\presets" `
          "$env:ProgramData\KeyboardMacroTool\backups\presets-from-v4-$(Get-Date -Format yyyyMMdd-HHmmss)"
```

回滚后建议跑一次自检确认读到的是老形状：

```powershell
powershell -File tools\verify-config-compat.ps1      # v1 → v4 链、旧文件不改写、坏配置只读保护
```
