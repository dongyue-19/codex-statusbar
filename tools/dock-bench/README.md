# 状态栏位置跟随测试

测试在屏幕外建立不可激活的 WPF 模拟窗口，使用 Windows UI Automation 读取控件位置。模拟窗口保持静止，程序移动其中的输入框控件、隐藏或恢复上下文图标。测试不会切换实际 Codex 聊天或发送消息

每次计时从请求模拟窗口移动控件开始，到定制版的定位线程发布正确的控件类型和坐标为止，允许误差为 1 个物理像素。结果包含模拟窗口布局、跨进程接口调用和测试线程调度的时间。真实 Codex 的 Electron 页面重建、浮层绘制和显示器刷新不在计时范围内

## 开发期间的对照测试

Windows x64，200% 显示缩放。开发期间的 ttft.2 和 ttft.3 各测试 3 轮，每轮包含 8 次常规位移和 4 次分屏相关切换。每项等待上限为 1,400 毫秒，超时单独计数，不计入延迟中位数。历史构建未随源码提供，下方命令可测试当前构建

| 场景 | 每版样本数 | ttft.2 | ttft.3 |
| --- | ---: | ---: | ---: |
| 常规移动，中位数 | 24 | 180.3 ms | 31.5 ms |
| 常规移动，P95 | 24 | 312.5 ms | 63.3 ms |
| 进入窄栏，中位数 | 3 | 32.0 ms | 31.8 ms |
| 只有模型按钮时移动，中位数 | 3 | 3 次超时 | 47.7 ms |
| 恢复宽栏，中位数 | 3 | 3 次超时 | 64.0 ms |
| 恢复后再移动，中位数 | 3 | 3 次超时 | 47.8 ms |

扩展测试还覆盖了模型按钮固定、只切换上下文图标可见性的情形。在一次连续移动测试中，33 次模拟位移触发了 33 次位置更新和 1 次完整查找。次数会随调度和机器负载变化

独立的 `--render-probe` 使用真实的 WinForms 分层窗口验证绘制次数。30 次纯平移未增加位图提交或测宽次数，同一帧里的文字、样式与布局变化只提交 1 次。在真实窗口使用时，若界面特别繁忙，合并中间位置更新属于预期行为

## 复测

在 Windows x64 上安装 .NET 10 SDK，在项目根目录运行以下 PowerShell 命令。测试程序加载主项目的托管 DLL

```powershell
dotnet build src\CodexStatusbar\CodexStatusbar.csproj -c Release -r win-x64 --self-contained true
dotnet build tools\dock-bench\DockBench.csproj -c Release -o obj\dock-test
dotnet obj\dock-test\DockBench.dll src\CodexStatusbar\bin\Release\net10.0-windows\win-x64\CodexStatusbar.dll --extended
```

退出码 0 表示通过，2 表示初始化失败，3 表示至少一项定位超时，4 表示连续移动的更新次数不足或重扫次数过多，5 表示静止期间出现重复位移。省略 `--extended` 可仅运行基础对照组
