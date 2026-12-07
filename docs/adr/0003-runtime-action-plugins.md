# ADR 0003：动作以运行期插件扩展

- 状态：已接受（2026-09-14）
- 相关：[ARCHITECTURE.md](../ARCHITECTURE.md) 第五节、[RETROSPECTIVE.md](../RETROSPECTIVE.md) 二⑤

## 背景

旧实现把七种动作的语义、参数控件、执行分支全部塞进 894 行的 `MainForm` 里（`RunMacro` 的 switch、`UpdateActionSection` 的可见性矩阵、`MacroFromEditor` 的字段拼装）。每加一个动作都要动主文件的多处，且无法独立测试。

用户明确要求："先保证 Hook 稳定，对应的热键功能作为**可扩展的独立文件**后面一个一个补全"，并选择了**运行期插件**形态。

## 决定

- 契约放在独立程序集 `Kmt.Contracts`：`IMacroAction { Id, DisplayName, Validate, ExecuteAsync }` 与 `IPluginModule { ContractVersion, CreateActions() }`。
- 引擎启动时扫描程序目录下 `plugins/*.dll`，用 **collectible `AssemblyLoadContext`** 加载，`Kmt.Contracts` 解析到宿主副本（契约共享、实现隔离）。
- 版本策略：`ContractVersion` 与宿主不匹配 → 跳过该插件并记日志，**不崩溃**。
- 失败隔离：加载失败、`Validate`/`ExecuteAsync` 抛异常或超时 → 记录并跳过该次；同一插件连续失败达阈值 → 会话内熔断。
- **范围只限动作**；触发方式（全按/顺序）留在核心，因为它们跑在钩子热路径上。
- 动作参数统一为 `id + parameters`，内置动作与插件动作使用同一模型。

## 否掉的替代方案

- **编译期注册**（每个动作一个文件 + 一行注册，随主程序编译）：最简单、类型安全，但无法在不重编译的情况下增删动作。
- **动作与触发器都插件化**：最灵活，但触发器在钩子热路径上，插件化会直接放大延迟与被系统摘除的风险。
- **配置驱动（脚本/模板）**：表达力、可调试性与安全性都不足。

## 后果

- M1 不需要插件宿主（M1 不执行任何动作），插件体系从 M3 起落地；
- 因为要支持"坏插件不拖垮引擎"，动作执行必须有超时与熔断，这反过来也保护了长期挂机场景。
