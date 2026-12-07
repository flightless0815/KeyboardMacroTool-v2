# ADR 0005：技术栈改为现代 .NET 8 + WinForms + csproj

- 状态：已接受（2026-09-14）
- 相关：[ARCHITECTURE.md](../ARCHITECTURE.md) 第一节、[RETROSPECTIVE.md](../RETROSPECTIVE.md) 一

## 背景

旧实现是 .NET Framework 4.x，用 `Framework64\v4.0.30319\csc.exe` 手写脚本编译：语言锁在 C# 5，没有 csproj、没有 NuGet、**没有任何自动测试能力**。而项目的首要痛点是"长期挂着漏触发、按键卡住"这类**只能靠回归测试兜住**的问题（同一类吞键 bug 从 0.3.2 修到 0.5.3 反复五次）。

本机现状（已核实）：.NET Framework 4.8 已装；`dotnet` 只有运行时（5.0 / 7.0），**没有 SDK**；无 VS / Build Tools；winget 是 0 字节占位符。因此走现代 .NET 需要用户**手动安装一次 .NET 8 SDK**。

## 决定

- **.NET 8（`net8.0-windows`）+ WinForms + csproj**，用 `dotnet build` / `dotnet test` / `dotnet publish`。
- UI 是纯代码构建（旧项目没有 designer 文件），界面层基本可以平移。
- 发布口径：**self-contained 目录**（主 exe + 若干 dll，约 150MB），目标机不装任何运行时；对应"一个主 exe + 从属 dll、双击即用"的期望。
- 配置序列化从 `JavaScriptSerializer` 换成 `System.Text.Json`。
- 版本号由 `Directory.Build.props` **单一来源**提供。

## 否掉的替代方案

- **留在 .NET Framework 4.8 + 经典 csproj + 内置 MSBuild**：零安装、产物约 100KB，但语言锁在 C# 5、无 NuGet 生态与现成测试框架（要自制断言 runner），"结构鲁棒"的天花板明显更低。
- **.NET 8 + WPF**：界面与绑定更现代，但 UI 层要整体重写，与"先把稳定性做扎实"的优先级不符。
- **self-contained 单文件**：一个 exe 免运行时，但首次启动需自解压、升级要整文件替换；目录形态更适合需要长期挂机的常驻进程。

## 后果

- **前置动作**：开工前必须手动安装 .NET 8 SDK（本机当前没有；构建环境也无法代为下载）；
- 若后续要引用第三方 NuGet 包（如 xunit），恢复阶段需要联网；若无法联网，测试可退化为零依赖的控制台断言 runner；
- 发布产物体积从约 100KB 增长到约 150MB，对自用工具可接受。
