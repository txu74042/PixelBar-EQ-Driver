# 设备枚举证据（本机实测）

采集方式：`pnputil /enum-devices`、`Get-PnpDevice`、`HKLM\SYSTEM\CurrentControlSet\Enum\USB`、
`HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render`、
以及驱动自己的 `pixelbar probe`（`HidP_GetCaps`）。

## 1. USB 复合设备

```
Instance ID : USB\VID_2D99&PID_A160&MI_00\7&2c28d27&0&0000
Description : 花再 Halo PixelBar
Class       : MEDIA
Driver      : wdma_usb.inf          ← 微软 inbox USB Audio Class
Manufacturer: (通用 USB 音频)

Instance ID : USB\VID_2D99&PID_A160&MI_03\7&2c28d27&0&0003
Description : USB 输入设备
Driver      : input.inf             ← HID 多媒体键

Instance ID : USB\VID_2D99&PID_A160&MI_04\7&2c28d27&0&0004
Description : USB 输入设备
Driver      : input.inf             ← 厂商自定义 HID（控制通道）
```

父节点为 `USB\VID_2D99&PID_A160\4150354537373508`（序列号 `4150354537373508`），
由 `usbccgp.sys`（USB 复合设备驱动）拆分出上面的子接口。

HID 设备实例：

```
HID\VID_2D99&PID_A160&MI_03\8&bf9b57d&0&0000        多媒体键
HID\VID_2D99&PID_A160&MI_04&Col01\8&34646346&0&0000  厂商集合 #1
HID\VID_2D99&PID_A160&MI_04&Col02\8&34646346&0&0001  厂商集合 #2（控制接口）
```

## 2. HID 集合能力（`pixelbar probe`）

| 集合 | usage page / usage | 输入报告 | 输出报告 | feature | 结论 |
| --- | --- | --- | --- | --- | --- |
| `MI_03` | `0x000C / 0x0001` | 2 B | 0 B | 0 B | HID 消费类控制（音量键） |
| `MI_04 Col01` | `0xFF13 / 0x0001` | 62 B | 62 B | 0 B | 厂商集合；本机所有投递都失败（`Win32 1 / 31`），未使用 |
| `MI_04 Col02` | `0xFF14 / 0x0001` | 64 B | 64 B | 0 B | **控制接口**，帧就是 64 字节 |

三个集合的 raw report descriptor 在本机取不到：`IOCTL_HID_GET_REPORT_DESCRIPTOR` 返回
`Win32 1`（`HidD_GetReportDescriptor` 并非 hid.dll 的导出函数）。因此驱动以 `HidP_GetCaps`
给出的 usage page / 报告长度为准，帧布局由协议逆向确定（见 [PROTOCOL.md](PROTOCOL.md)）。

## 3. 配套音频端点（MMDevices / Render）

```
键: HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{87658c7e-5685-4425-bd5a-f2f50df526d6}
  DeviceState                   = 1                        (active)
  {a45c254e-...},2              = 扬声器                    (设备描述)
  {b3f8fa53-...},6              = 花再 Halo PixelBar        (友好名)
  {b3f8fa53-...},2              = {1}.USB\VID_2D99&PID_A160&MI_00\7&2C28D27&0&0000
  {83da6326-...},3              = wdma_usb.inf:...:USBAudio:10.0.26100.9974:USB\Class_01
```

即：播放链路 = MMDevices 端点 → `wdma_usb.inf`（`usbaudio.sys`）→ `MI_00` 的等时端点。
控制链路 = `MI_04 Col02`（`0xFF14`）→ HID 中断端点和控制管道。两条链路互不影响，
驱动只碰第二条，不会影响正在播放的音频。

同一台机器上还有 Realtek / AMD HDMI 等多个输出端点，`pixelbar info` 只列出
`VID_2D99&PID_A160` 匹配的那一个，避免误认。
