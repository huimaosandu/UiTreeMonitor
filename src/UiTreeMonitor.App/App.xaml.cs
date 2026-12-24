using System;
using System.Configuration;
using System.Data;
using System.Windows;

namespace UiTreeMonitor.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    static App()
    {
        // 手写笔栈切到 WM_POINTER：默认 WISP（墨水）栈在本机实测会吞掉模态弹窗的客户区鼠标点击
        // 与键盘输入（hover 移动、非客户区、WM_CLOSE 消息仍活；prompt 弹窗三连复现点击无响应）。
        // WM_POINTER 栈绕开 WISP；此开关必须在首个窗口创建前设置，故放静态构造函数。
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);

        // WGC 快路总开关（2026-12-24 立项）：只在真 App 宿主打开——单元测试保持零硬件副作用
        // （截屏自动走 PrintWindow 降级路径），实机截图步才启用 WGC 取帧。
        UiTreeMonitor.Core.Uia.WgcFrameSource.WarmupEnabled = true;
    }
}

