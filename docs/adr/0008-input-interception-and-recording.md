# ADR 0008：输入拦截（leader 延迟与回放）与热键录制都放在引擎侧

- 状态：已接受（2026-09-15，实施中由使用者追加并细化）
- 相关：[HOTKEY-INPUT.md](../HOTKEY-INPUT.md)、[M3A-ACCEPTANCE.md](../M3A-ACCEPTANCE.md) §1.6、ADR [0002](0002-hook-thread-and-liveness.md)

## 背景

两件事在实现过程中被真实使用打回来：

1. **序列宏的 leader 漏给系统**：`InputHost` 只在"判定成功那一刻"吞掉触发键，于是 leader
   （`win+Lshift+copilot`）在按下时原样发给系统 —— Windows 收到 `win+shift+F23` 就弹出 Copilot/搜索，
   紧接着的 m、c 也被打进那个窗口。实测日志：`FOREGROUND_CHANGED 前台进程 SearchHost` 与
   `[TRIGGER] 宏「mc」被触发` 出现在同一秒。
2. **录制在窗口层做不到**：界面用 WinForms `KeyDown/KeyUp`，拿不到 Win 组合（按 Win+S 直接弹出搜索、
   Win+L 直接锁屏）、看不到 Copilot 键（被 shell 当成 win+shift+F23 拦掉）、第一个非修饰键按下就结束
   （多键序列永远录不出来）。

同时 M1 的实测结论挡掉了"界面自己装钩子"这条路：**两个低级键盘钩子同时在链上时，后装的那个会漏看事件**。

## 决定

- **录制归引擎**：`BeginHotkeyRecording` / `CancelHotkeyRecording` / `hotkey_recorded`。
  规则由使用者定义：按下第一个键开始、**全部松开**才结束、Esc 取消、只按修饰键不算热键；
  录制期间**吞掉所有按键**（这正是能录出 `win+Lshift+copilot+…` 的前提）。
- **leader 先扣住、再决定**：具体键（Copilot/F23 这类非普通修饰键）按下即扣住，窗口内所有按键都扣住；
  命中 → 整组丢弃并执行宏；无匹配 / 全部松开 / 空闲 5 秒 → **回放**。
- **回放分两趟**：先补齐缺的按下（让系统此刻看到完整组合），再补已松开的释放。
  顺序反了的话 `win+shift+copilot` 在系统眼里从未同时成立，Copilot 不会弹。
- **只延迟"具体键"**：Ctrl/Shift/Alt/Win 立即放行。
- 安全网：空等 15 秒 / 整段 60 秒上限；界面断开、引擎停止、配置重载都会结束窗口。

## 否掉的替代方案

- **界面自己装钩子**：实现最简单，但两个钩子在链上时后装的会漏看事件（M1 实测），录制会时好时坏。
- **按下就永久吞掉 leader**：实现最简单，但"单独按一下 Copilot"也会被吃掉 —— Copilot 功能等于被宏系统
  永久占用；使用者要的是"用得上就给宏、用不上就还给系统"。
- **所有修饰键都延迟回放**（含 Ctrl/Shift/Alt/Win）：行为上最统一，但回放只能靠 `SendInput`，
  而注入在管理员窗口（UIPI）与部分游戏里会被丢 —— Shift 是打字语义的一部分，一旦注入被丢，
  物理按键已经被扣下，那个字符就真的没了。

## 后果

- 回放是"晚到一会儿"的按键：leader 里先按下的普通修饰键，其按下事件收不回来（那时还没决定要扣），
  但它们单独按下没有系统动作，不会"触发其他功能"。
- **全按模式（非序列）的宏没有 leader 概念**：`win+shift+copilot+t` 这种全按写法里 Copilot 键仍会漏给系统
  （已知限制，写在 HOTKEY-INPUT.md）。
- 使用者需要引擎带 `--allow-swallow` 才有扣键与回放；不带时表现与从前一致（leader 会漏）。
- 重复键与长序列因此可用：`copilot+p+n+p` 合法（同一个键要"松开再按"才算下一步），
  除修饰键外 10 个以上的步骤键都能用。
