# 设备电量 · Peripheral Battery

Windows 托盘小工具，用来查看无线鼠标、键盘和蓝牙耳机的电量，无需安装厂商软件。双击 EXE 会直接打开面板，点击托盘图标可再次展开，右键可手动刷新或退出。托盘电池图标按当前最低的有效百分比填充，鼠标悬停可看具体数值。开机自启时静默运行。应用默认每 5 分钟查询一次，可在设置中选择 1、2、5、10、15、30 或 60 分钟，低电量时发出系统通知，默认阈值为 20%。阈值、通知和开机启动可在设置中调整。

## 下载与运行

打开 [Releases](../../releases)，下载 `PeripheralBattery.exe` 后双击运行。需要 Windows 10 或 11 及 .NET Framework 4.8 或更高版本。托盘图标也可能收在任务栏的隐藏图标菜单中。EXE 未签名，下载后可能出现 SmartScreen 提示。

## 兼容性

| 连接方式 | 首版状态 |
| --- | --- |
| Logitech Bolt `046D:C548` | Windows 11 实测 Logi M650 B，使用 HID++ Unified Battery 读取百分比或设备提供的电量档位 |
| 达尔优 2.4 GHz `260D:0037` | Windows 11 实测一把达尔优无线键盘，接收器为共用型号，键盘具体型号尚未确认 |
| 经典蓝牙耳机 | Windows 11 实测 Sony WH-1000XM5，通过 Windows 免提设备属性读取电量 |
| 低功耗蓝牙 | 支持已配对且公开标准 GATT 电池服务的键鼠，尚未完成蓝牙实机验证 |
| Windows 10 | 以 .NET Framework 4.8 为运行基线，尚未完成实机验证 |

设备暂时无响应时，面板显示本次运行期间最近一次成功读取的电量和时间。没有读数时显示「电量不可用」。设备通信在本机完成，开机启动和提醒偏好保存在当前用户的注册表中。

## 休眠和暂时无法读取

无线设备可能在闲置后休眠。接收器仍插在电脑上，设备也可能要等到移动鼠标或按下键盘之后才回应电量查询。Logi Bolt 在已配对设备未返回有效电量时，会短暂等待并自动补查一次。达尔优接收器在请求未成功时也会有限重试。如果刷新完仍然没有新读数，请移动鼠标或按一下键盘，再点「刷新」。

如果看到「上次」和时间，表示界面正在显示历史读数。刷新时，已断开的蓝牙设备和已拔出的 USB 接收器会从列表移除。仍由接收器识别的键鼠会保留在列表中，休眠时可显示上次读数。托盘图标只采用本轮成功读取的百分比。

## 从源码构建

在 Windows PowerShell 中执行 `./build.ps1`。脚本调用 Windows 自带的 .NET Framework C# 编译器，输出 `dist/PeripheralBattery.exe`。蓝牙查询脚本嵌入 EXE，由 Windows 自带的 Windows PowerShell 执行。若要检查设备读取结果，可从可写目录运行 `PeripheralBattery.exe --diagnose`，结果写到 EXE 旁的 `diagnostics.txt`。

协议参考：[Windows GATT API](https://learn.microsoft.com/windows/apps/develop/devices-sensors/gatt-client)、[Logitech Bolt 数据格式](https://github.com/dvalfrid/rigstats/blob/main/docs/control-architecture.md)、[达尔优 HS/TG 电量接口](https://github.com/wushuai0802/myfinder-device-battery/blob/main/engine/providers/dareu_hs.py)。
