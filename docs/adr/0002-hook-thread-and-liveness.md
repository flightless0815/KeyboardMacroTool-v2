# ADR 0002：钩子跑在专用线程，并用 Raw Input 交叉验证存活

- 状态：已接受（2026-09-14）
- 相关：[ARCHITECTURE.md](../ARCHITECTURE.md) 第三节、[RETROSPECTIVE.md](../RETROSPECTIVE.md) 二①②

## 背景

旧实现把低级键盘钩子装在 UI 线程上，回调里还做重活（每键 `new HashSet<Keys>`、`Macros.ToList()`、逐宏 `Parse`、`GetAsyncKeyState` 轮询）。

据微软文档（[LowLevelMouseProc](https://learn.microsoft.com/en-us/windows/win32/winmsg/lowlevelmouseproc)）：低级钩子运行在安装它的线程上，回调必须在 `LowLevelHooksTimeout`（`HKCU\Control Panel\Desktop`，Win10 1709+ 上限 1000ms）内返回；**超时后钩子会被静默摘除，程序无法得知**。文档明确建议低级钩子跑在专用线程上并立刻返回。

这解释了用户"长期挂着会漏触发"的体感：界面一卡，钩子就可能被系统摘掉且永不自愈。

## 决定

1. **专用钩子线程 + 自己的消息循环**，线程上创建 message-only 隐藏窗口；
2. **回调极简、零分配热路径**：先查预编译的 `bool[256]` 兴趣位图，无关按键直接放行；相关才用预编译掩码/步骤数组匹配；
3. **配置预编译**成不可变 `CompiledMacroSet`，原子替换，回调只读；
4. **存活探测**：同一隐藏窗口注册 `RIDEV_INPUTSINK` 的 Raw Input，记录 `lastRawInputUtc`；看门狗发现"Raw Input 有活动但钩子静默超阈值"即判定钩子被摘除；
5. **自愈**：在该线程上重装钩子、清空输入状态、记 `HOOK_REINSTALLED` 并在托盘给出可见提示；
6. **状态只在钩子线程内维护**；重装后、睡眠恢复（`WM_POWERBROADCAST`）、会话解锁后统一清状态。

## 否掉的替代方案

- **只用低级钩子 + 定时盲重装**：实现最简单，但盲重装可能在按键按下的瞬间造成状态缺口，且无法区分"没人按键"和"钩子已死"。
- **全面改用 Raw Input**：最稳，但 Raw Input 只能观察、不能拦截，会丢掉"屏蔽原热键"与"按键映射"这两项核心能力。
- **忽略注入事件之外不做任何过滤**：会让回调继续承担全部匹配开销，等于没治。

## 后果

- 钩子失效从"静默"变成"可探测、可恢复、可见"；
- 代价是多一条 Raw Input 通道与一份看门狗逻辑，且必须在压测里验证"自愈"（见 ARCHITECTURE 第九节验收 3）；
- 由此产生一个测试需求：压测需要**测试模式接受注入按键**（默认仍忽略所有注入以防自触发）。
