# 协议与验证矩阵

这份文档记录 Xingmai 使用的公开/逆向协议事实，方便排查设备兼容性和提交协议适配 PR。它不是厂商规范，也不包含任何厂商源代码。

> **只读优先**：电量查询全部是只读操作。本程序只在用户明确点击“应用 DPI / 应用回报率”时写入对应 HID 命令，不写固件、不修改板载配置。  
> **隐私**：日志可能包含设备名、VID/PID 和原始帧。提交 issue 前请先检查。

## 验证状态

| 标记 | 含义 |
|---|---|
| ✅ 实测 | 在开发者本机或维护者硬件上实际读取/写入成功 |
| ⚠️ 部分 | 协议已实现，但只在部分型号/部分命令上验证 |
| 🧪 未复测 | 代码已接入，当前没有对应硬件完成最终验证 |
| ❌ 不支持 | 已知型号/固件不开放该命令 |

## 总矩阵

| 设备族 | 传输 | 入口 | 状态 |
|---|---|---|---|
| BLE Battery Service | BLE GATT | `0x180F` / `0x2A19` | ✅ 通用路径 |
| Xbox 手柄（蓝牙） | BLE GATT | `0x180F` / `0x2A19` | 🧪 通用路径，未在 Xbox 实机确认 |
| Xbox 手柄（无线适配器 / USB） | Windows XInput | `XInputGetBatteryInformation` | 🧪 代码已接入，未实机验证 |
| DualShock 4（USB / 蓝牙） | HID input report | USB `0x01` byte30 / 蓝牙 `0x11` byte32 | 🧪 代码已接入，未实机验证 |
| DualSense（USB / 蓝牙） | HID input report | USB `0x01` byte53 / 蓝牙 `0x31` byte54 | 🧪 代码已接入，未实机验证 |
| GameSir Nova 2 / T4N2 | 厂商 HID report | `0xFF7A`，`00 01 01 00`，电量 payload[18] | 🧪 代码已接入，未实机验证 |
| GameSir G7 Pro CE | 厂商 HID report | `0xFFF0`，`0F F2 00` 心跳 + `0x12` 状态流 | 🧪 代码已接入，未实机验证 |
| BETOP 鲲鹏20 | 厂商 HID report | `02 15`，byte[2] 电量 / byte[4]&0x0F 充电 | 🧪 代码已接入，未实机验证 |
| Windows 设备电量属性 | Windows PnP | 系统属性 | ✅ 通用路径 |
| 经典蓝牙 HFP 电量 | 经典蓝牙 | `{104EA319-6EE2-4701-BD47-8DDBF425BBE5}` PID 2 | ⚠️ 依设备 |
| Razer 2.4G | HID feature report | 90 字节报告 | ✅ DeathAdder V2 X HyperSpeed |
| ATK Z87 / V75X | HID report 4 | Evision `1A` / legacy `87` | ✅ Z87；V75X 🧪 |
| ATK / VXE / VGN 鼠标 | HID | COMPX / HECHI / Nordic 52/54 | ⚠️ 部分型号 |
| Logitech HID++ 2.0 | HID report 0x10/0x11 | feature table | ✅ G PRO X SUPERLIGHT 电量；稳定 ID/热插拔 🧪 |
| ASUS ROG Omni | HID feature report | `0B05:1ACE` / `12 07` | 🧪 未实机 |
| MCHOSE L7 系列 | HID feature report 0x11 | command `0x06` | 🧪 未实机；G3 排除 |

---

## 蓝牙

### BLE GATT Battery Service

- Service：`0x180F`
- Characteristic：`0x2A19`（Battery Level，0–100）
- 适用于标准 BLE 键盘、鼠标、手柄、部分耳机。
- Windows 通过 `BluetoothLEDevice` / GATT 枚举读取；不需要厂商软件。

### 标准 HID Battery Strength（兜底）

当厂商协议没有命中时，程序会尝试从 HID 报告描述符的标准电量 usage 读取：

- `UsagePage 0x0006 / Usage 0x0020`：Battery Strength
- `0x0085 / 0x0066`：Relative State of Charge
- `0x0085 / 0x0065`：Battery Level
- `0x0085 / 0x0001`：Absolute State of Charge

实现：`Services/HidStandardBatteryReader.cs`，通过 `HidP_GetUsageValue`
从报告描述符定位字段，不假设固定字节偏移；只接受 0–100 的值。
这是最后兜底，优先使用设备自己的厂商协议。

### Windows 设备电量属性

部分蓝牙设备不暴露 GATT Battery Service，但 Windows 自己会从驱动/固件取得电量。程序会读取系统设备属性作为补充来源。

### 经典蓝牙 HFP 电量

- 属性 GUID：`{104EA319-6EE2-4701-BD47-8DDBF425BBE5}`
- 属性 ID：`2`
- 主要用于部分耳机/经典蓝牙外设；不是所有设备都提供。

---

## Xbox 手柄

实现：`Services/XInputBatteryService.cs`（适配器 / USB）和
`Services/BluetoothBatteryService.cs`（蓝牙）。

### 蓝牙连接

- 使用标准 BLE Battery Service：Service `0x180F`，Characteristic `0x2A19`。
- 读取单字节 0–100；与普通 BLE 键盘、鼠标共用同一条路径。
- 需要手柄固件暴露该服务。Xbox One S 之后的蓝牙固件通常支持；如果 Windows
  没有暴露服务，程序会回退到 Windows 设备电量属性或上次电量。

### Xbox 无线适配器 / USB

- API：`xinput1_4.dll`
  - `XInputGetState(slot)` 判断 0–3 槽位是否有手柄。
  - `XInputGetBatteryInformation(slot, BATTERY_DEVTYPE_GAMEPAD=0, ...)`
    读取电池类型和档位。
- 同一槽位还会查询 `BATTERY_DEVTYPE_HEADSET=1`：Xbox 无线耳机独占槽位、不响应手柄查询；只有“手柄类型 = Disconnected 且耳机返回 Alkaline/Nimh”才判定为耳机，避免把插在手柄上的有线耳机重复显示。
- `XINPUT_BATTERY_INFORMATION` 两个字节：
  - `BatteryType`：`0=Disconnected`（已连接但尚无读数）、`1=Wired`、
    `2=Alkaline`、`3=Nimh`、`255=Unknown`。
  - `BatteryLevel`：`0=Empty`、`1=Low`、`2=Medium`、`3=Full`。
- XInput 只有 4 档，没有精确百分比。本程序按社区常用映射估算：

  | BatteryLevel | 估算百分比 |
  |---|---|
  | Empty | 10% |
  | Low | 40% |
  | Medium | 70% |
  | Full | 100% |

- `BatteryType=Wired` 不伪造电量，界面显示“有线”。
- `BatteryType=Disconnected` 表示手柄已连接但还没上报电量，界面显示
  “按一下手柄后读取电量”，不触发低电量提醒。
- 去重：XInput 不能告诉程序某个槽位是否就是蓝牙手柄。程序按
  `D = max(0, XInput 无线槽位数 - 已连接蓝牙 Xbox 手柄数)` 保留适配器手柄，
  优先保留有电池读数的槽位；蓝牙读数始终优先于 XInput 的四档估算。

### 验证状态

- 🧪 代码已接入；开发者本机没有 Xbox 手柄，XInput 路径尚未实机验证。
- 蓝牙 Xbox 手柄复用通用 BLE 路径，也没有单独的 Xbox 实机记录。

### 参考

- **94leon/XboxControllerBatteryMonitor**（MIT）— BLE + XInput 双通道、
  4 档映射和 `K - N` 去重思路。
- **NiyaShy/XB1ControllerBatteryIndicator**（GPL-2.0）— XInput 电量类型 /
  档位语义和多槽位读取。仅使用 API 事实，没有复制源代码。

---

## Sony DualShock 4 / DualSense

实现：`Services/WirelessHidBatteryService.cs` 的 `TryReadDualShock4` /
`TryReadDualSense`。

### DualShock 4

- USB：report ID `0x01`，电量/状态字节 **30**。
- 蓝牙：完整 report ID `0x11`，电量/状态字节 **32**；
  蓝牙 `0x01` 是 10 字节精简报告，不含电量，不能当完整报告解析。
- 字节低 4 位是电量档位 0–10；bit4 表示 USB 线已连接。
- 有线时：档位 <10 表示充电中；10 表示接近满电；11 表示已充满；
  14/15 是电压/温度/其他异常，不显示为 0%。
- 无线时：0–10 才是有效档位；大于 10 的异常值直接忽略。

### DualSense

- USB：report ID `0x01`，电量/状态字节 **53**。
- 蓝牙：report ID `0x31`，电量/状态字节 **54**。
- 低 4 位是电量档位 0–10；高 4 位是充电状态：
  - `0` 放电
  - `1` 充电中
  - `2` 已充满
  - `0xA` / `0xB` / `0xF` 是过压/温度/其他异常，直接忽略
- 只处理 `PID 0x0CE6`（DualSense）和 `0x0DF2`（DualSense Edge）。
- 蓝牙 HID 可能只允许读、不允许写；`HidNativeDevice` 会回退到只读流。

### 电量精度

PS 手柄只上报 0–10 档，并不存在真正的 1% 精度。本程序按
`level * 10 + 5` 取档位中值（10 档 = 100%），并设置 `IsEstimated`，
界面显示 `≈75%` 而不是伪精确的 `70%`。

协议事实来自 Linux 内核 `hid-playstation.c`，并参考了
PS-Controller-Battery-Monitoring 的技术文档与 BattTray 的 Sony 分支；
没有复制其代码。

验证状态：🧪 本机没有 PS 手柄，未实机验证；已用合成帧验证
DS4 USB/蓝牙、DualSense USB/蓝牙以及异常状态拒绝逻辑。

---

## GameSir Nova 2 / T4N2

实现：`Services/WirelessHidBatteryService.cs` 的 `TryReadGameSirT4N2`。

- 设备 VID `0x3537`；Nova 2 / T4N2 有线或 2.4G 接收器接口。
- 厂商集合：`usage_page 0xFF7A`，输入/输出报告各约 65 字节。
- 查询：写入 `00 01 01 00`，其余补零到输出报告长度。
- 回应可能带或不带前导 report id：
  - `response[0] == 0x00`：payload 从 `[1]` 开始，MAC 为 `[1..6]`，
    电量在整帧 `[19]`，充电在 `[20]`。
  - 否则：payload 从 `[0]` 开始，MAC 为 `[0..5]`，电量在 `[18]`，
    充电在 `[19]`。
- MAC 全零视为无效回应；使用 MAC 作为稳定 Key：`gamesir:{MAC}`。
- 蓝牙模式 PID `0x02E0` 不开放电量查询；界面会显示原因。

验证状态：🧪 按 GamesirBatteryTray 的 MIT 协议事实实现，本机无设备；
已用合成帧验证带/不带 report id 两种布局。

---

## GameSir G7 Pro CE

实现：`Services/WirelessHidBatteryService.cs` 的 `TryReadGameSirG7Pro`。

- 设备 VID `0x3537`，PID 可能变化（实测见过 `0x10B9` / `0x0575`）。
- 厂商集合：`usage_page 0xFFF0`，report ID `0x0F`，输入/输出约 64 字节。
- 先尝试被动读取 `0x12` 状态流；没有数据时才发心跳。
- 心跳：`0F F2 00` 补零到输出报告长度；发一帧即可开启状态流约 2 秒。
- 状态流：report ID `0x12`。
  - `[35] == 1`：充电中。
  - `[36]`：电量百分比 0–100，直接使用，不做 bit7 拆包。
  - 电量 `0` 或 `>100` 视为未就绪/无效。
- 每次扫描发一帧心跳，读 2.2 秒窗口后让状态流自然停止；不常驻连接。
- 显示名固定为 `GameSir G7 Pro`；无法从 dongle 产品串可靠区分时也不影响识别。

验证状态：🧪 按 vigil-watt issue #22 的协议事实实现，本机无设备；
已用合成 `0x12` 帧验证电量和充电解析。

---

## BETOP 北通（鲲鹏20）

实现：`Services/WirelessHidBatteryService.cs` 的 `TryReadBetop`。

- 接收器 VID `0x20BC`，鲲鹏20 PID `0x5191`。
- 厂商 HID 接口：`usage_page = 0xFF00`（实现按 64 字节接口尝试）。
- 查询帧：`report_id = 0x02`，header `0x15`；按 `64 → 32 → 16`
  依次尝试写入长度，其余补零。
- 状态回包：
  - `byte[0] = 0x02`，`byte[1] = 0x15`
  - `byte[2]`：电量 0–100
  - `byte[4] & 0x0F`：非 0 表示充电中
- 使用设备序列号（若有）或 VID/PID + 名称作为稳定 Key。
- 北通各型号属于同一协议家族，但 report id / 偏移可能不同；当前只验证了
  鲲鹏20 的公开描述，其他型号需要实机抓包确认。

验证状态：🧪 按 betop-battery 的 MIT 协议事实实现，本机无设备。

---

## Razer 2.4G

实现：`Services/WirelessHidBatteryService.cs` 中的 Razer 分支。

- 使用 **90 字节 feature report**。
- 帧头包含 transaction id、command class、command id、data size，最后一字节为 XOR 校验。
- 电量命令族：`0x07 / 0x80`
- 充电状态：`0x07 / 0x84`
- DPI 命令族：`0x04 / 0x85`、`0x04 / 0x05`、`0x04 / 0x86`、`0x04 / 0x06`
- 回报率：查询 `0x00 / 0xC0`，设置 `0x00 / 0x40`

实测：

- DeathAdder V2 X HyperSpeed：电量读取 ✅
- DPI 读取/写入 6400 ✅
- 回报率切换 ❌：该固件返回“不支持”，UI 会提示

---

## ATK / VXE / VGN

实现：`Services/WirelessHidBatteryService.cs`。

### Evision（ATK Z87 / V75X）

- 64 字节 HID report；优先选择 `usage_page 0xFF05` 的厂商接口。
- 请求：`04 SeqLo SeqHi 1A`，其中 `Seq` 是非零 16 位序号。
- 回包必须回显相同的 `Seq` 和命令 `0x1A`。
- 电量：响应 byte 8；充电标志：byte 9。
- 旧版兼容：`04 87`；响应 byte 3 是原始电量。
- 旧协议在键盘休眠时可能返回 `0x00`，实现按“无读数/休眠”处理并回退到上次电量。

实测：

- ATK Z87：Evision 读取真实电量 ✅
- ATK V75X（`320F:5088`）：同一协议实现，🧪 未在 V75X 实机验证

### COMPX / HECHI / Nordic

- 2.4G 私有协议因型号而异，程序会依次尝试常见帧。
- COMPX：17 字节 report，report id 8，含校验字节。
- HECHI：report id 11。
- Nordic：常见 52/54 帧。
- 如果某型号仍读不到，通常是使用了尚未适配的私有协议，不代表接收器损坏。

---

## Logitech HID++ 2.0

实现：`Services/LogitechHidppService.cs`。

### 报文格式

- 短报文：report ID `0x10`，7 字节。
- 长报文：report ID `0x11`，20 字节。
- Software ID：`0x0B`。
- 接收器设备槽：`1..6`；接收器自身：`0xFF`。
- HID++ 2.0 请求头：`report[0]=reportId`、`report[1]=deviceIndex`、`report[2]=featureIndex`、`report[3]=(function << 4) | softwareId`，之后是参数。
- 实现会校验回复的 device index、software ID、feature index 和 function nibble，避免把迟到帧当成当前结果。

### 接口选择

同一个接收器可能同时暴露多个 vendor collection。例如 `046D:C539` Lightspeed 接收器有三个 `0xFF00` 集合：

- `MI_02&COL01`：report `0x10`，7 字节，短 HID++
- `MI_02&COL02`：report `0x11`，20 字节，长 HID++
- `MI_02&COL03`：report `0x20/0x21`，32 字节，非 HID++ 控制集合

程序只把输入和输出都声明了 `0x10` 或 `0x11` 的接口当作 HID++ 候选，再优先选择 20 字节长报文接口。不能简单选择“最长报文”，否则会选中 32 字节集合，导致所有 HID++ 调用返回无效缓冲区错误。

无线鼠标休眠时首次协议查询可能超时；实现会对 root 协议版本查询重试 3 次，每次 800ms，给设备留出唤醒时间。

### 特性发现

- `0x0000` root：
  - function 0：按 feature ID 查询 feature index。
  - function 1：读取协议版本（要求 ≥ 2.0）。

### 稳定身份：`0x0003 deviceInformation`

function 0 的关键字节：

| 偏移 | 字段 |
|---|---|
| 1–4 | unit ID |
| 6 | transport flags |
| 7–12 | model ID（最多 3 个 PID，BE） |
| 13 | extended model ID |
| 14 | capabilities；bit 0 = 有序列号 |

function 2：读取序列号（最多 12 个 UTF-8 字节）。

程序优先使用 `sn:<serial>`；没有序列号时使用 `uid:<unitId>:<modelId>`；都没有时回退到型号/名称。

### 类型：`0x0005 deviceTypeAndName`

- function 0：设备名总长度（字节数）。
- function 1：按 offset 分段读取设备名，每段最多 16 字节；长名称（如 27 字节的 “G Pro Wireless Gaming Mouse”）必须循环读取，否则只会得到前 16 字节。
- function 2：设备类型。

| 值 | 类型 |
|---|---|
| 0 | Keyboard |
| 2 | Numpad |
| 3 | Mouse |
| 4 | Trackpad |
| 5 | Trackball |
| 8 | Headset |
| 10/11/12/17/18 | Steering wheel / Joystick / Gamepad / Programmable controller / Car-sim pedals |
| 14/15 | Speaker / Microphone |

接收器设备优先使用 `0x41` 通知里的类型；直连设备才读取 `0x0005` function 2。这样避免在部分接收器上读取 function 2 导致超时。

### 电量特性优先级

实现顺序：

1. `0x1004` UnifiedBattery
2. `0x1000` BatteryLevelStatus
3. `0x0104` CenturionBatterySOC
4. `0x1001` BatteryVoltage
5. `0x1F20` ADC measurement

#### `0x1004` UnifiedBattery

function 0（capabilities）：

- byte 0：支持的档位 bit：`0x01` critical、`0x02` low、`0x04` good、`0x08` full。
- byte 1：bit 0 rechargeable、bit 1 state-of-charge（直接百分比）。

function 1（status）：

- byte 0：百分比（仅 capabilities 声明 SOC 时有效）。
- byte 1：档位 bit。
- byte 2：状态码。

状态码：

| 值 | 含义 | 当前 UI |
|---|---|---|
| 0 | discharging | 放电 |
| 1 | charging | 充电中 |
| 2 | charging nearly full | 充电中 |
| 3 | full | 已充满 |
| 4 | slow charging / firmware-specific | 不标记充电（按固件差异处理） |
| 5–7 | invalid / thermal / charging error | 不标记充电 |

如果设备只报档位，程序按 `full=90 / good=50 / low=20 / critical=5` 近似，并标记 `≈`。

#### `0x1000` BatteryLevelStatus

function 0 返回：byte 0 百分比、byte 2 状态码。

| 状态码 | 含义 |
|---|---|
| 0 | discharging |
| 1 / 2 / 4 | charging |
| 3 | full |

#### `0x0104` CenturionBatterySOC

function 0 返回：

- byte 0：百分比
- byte 1：重复百分比
- byte 2：1/2 充电中，3 已充满

#### `0x1001` BatteryVoltage

function 0 返回：

- byte 0–1：电压，BE，mV
- byte 2：flags
  - bit 7：外部供电
  - bit 0–2：0 charging、1 full、2 not charging
  - bit 3：快充
  - bit 4：慢充/涓流
  - bit 5：critical

程序使用 Solaar 风格的放电曲线把 3500–4186 mV 映射到 0–100%，并标记 `≈`。

#### `0x1F20` ADC

- byte 0–1：电压，BE，mV
- byte 2：bit 0 = 有充电信息，bit 1 = 正在充电
- 用于部分耳机/ADC 设备，百分比同样是推算值。

### DPI / 回报率

- DPI：`0x2201` AdjustableDPI、`0x2202` ExtendedAdjustableDPI。
- 回报率：`0x8060` ReportRate、`0x8061` ExtendedReportRate。
- 当前版本写当前档位，不写板载配置；侧键映射未开放。
- 本机未完成罗技 DPI/回报率实机验证。

### 接收器通知（热插拔）

- 短报文 register 读：`0x10, 0xFF, 0x81, register, 0, 0, 0`
- 短报文 register 写：`0x10, 0xFF, 0x80, register, v0, v1, v2`
- register `0x00`：24 位 BE 通知 flags；`WIRELESS` = `0x000100`。
- register `0x02` 写 `[02, 00, 00]`：让接收器为每个配对槽重新发送 `0x41`。
- `0x41` 短报告布局：

```text
[0] 0x10
[1] slot (1..6)
[2] 0x41
[3] protocol byte
[4] deviceInfo: low nibble = kind, bit 5 = encrypted, bit 6 = link not established
[5] WPID low
[6] WPID high
```

`online = (deviceInfo & 0x40) == 0`。接收器 kind 表与 `0x0005` 类型表不同：1 keyboard、2 mouse、3 numpad、4 presenter、5 remote、6 trackball、7 touchpad。

启用通知时会先读 register `0x00`，只置 `WIRELESS` 位再写回，保留其他位。

---

## Rapoo VT / MT 2.4G

实现：`WirelessHidBatteryService.TryReadRapoo`。

- 设备：VT 系列 `24AE:1851`，MT760 / MT760L / MT760 Mini `24AE:1870`
- 命令通道：`0xFF00 / 0x000E`，32 字节中断 IN/OUT；不要使用同厂的 `FF00:0002`（7 字节遥测）或 `FF01:0000`（键盘通道）
- 查询：`BA A5 AA 00` + 0 填充
- 回包：`01 <state> <percent>`，`state=0x01` 放电、`0x02` 充电、`0x7F` 充电中电量未知
- 回包可能通过中断 IN 或 `HidD_GetInputReport` 返回；`02` 表示忙，只轮询不重发命令
- 来源：FerrisPulse #76 / #75，PyFlat/Device-Battery-Info、Revisory676/rapoo-mt760-linux

## AULA SC580 / EWEADN H2

实现：`WirelessHidBatteryService.TryReadAulaSc580`。

- 设备：`089D:062F`（2.4G 接收器）；有线形态是 `088D:062E`，本实现不覆盖
- 端点：`0xFF02 / 0x0000`，33 字节 IN/OUT
- 帧：`[0]=report id(0)`、`[1]=命令`、`[3]=0x01`、`[5..31]=数据`、`[32]=sum(数据区)&0xFF`
- 电量查询 `0x30`：回包 `[13]` 充电状态（0 电池 / 1 充电 / 2 充满）、`[14]` 百分比、`[15]` 在线标志
- 来源：FerrisPulse #107，以及 EWEADN H2 的 33 字节 `ms_pix` 家族资料

## LEOBOG GM5 Pro / EWEADN X23 Pro

实现：`WirelessHidBatteryService.TryReadLeobogGm5`。

- 设备：`04F3:026F`（LEOBOG GM5 Pro、前行者 X23 Pro 等共用接收器）
- 端点：`0x000A / 0x0000`，32 字节输入
- 鼠标唤醒时约 6–7 Hz 主动上报：`[1]=1` 在线、`[4]=电量`
- 无可靠充电标志，不声明充电
- 来源：FerrisPulse #63、Voltide #62 的只读抓包

## 京造 JZ M5

实现：`WirelessHidBatteryService.TryReadJzM5`。

- 设备：`362D:D107`，端点 `0xFFC1 / 0x0001`，64 字节 IN/OUT
- 只读：写 report `0xB3`、载荷 `[0]=0x06`（必须写满 64 字节），读 `0xB4` / `0xB6`
- 回包 payload byte 19（缓冲区 `[20]`）：低 7 位电量，bit 7 充电
- 不发送任何 DPI / 回报率写入命令
- 来源：FerrisPulse #106、V-Conet/wukong-driver 协议文档

## Realtek FF01（部分 MCHOSE）

实现：`WirelessHidBatteryService.TryReadRealtek`。

- 端点：usage page `0xFF01`，输入/输出至少 8 字节
- 查询：`11 01` + 0 填充
- 回包：report `0x13`，在负载中查找 `0xE2` 标记，其后一字节为 0–100 电量
- 无充电标志；作为 MCHOSE 协议失败后的兜底，也在通用 CompX/HECHI 之前尝试
- 来源：先行版 `346d02c`

## HyperX Cloud Flight

实现：`WirelessHidBatteryService.TryReadHyperX`。

- 设备：`0951:16C4`（旧款）/ `0951:1723`（新款）无线耳机
- 查询：`21 FF 05`（20 字节）
- 回包：15 或 20 字节，byte 3–4 为大端毫伏值
- 毫伏 > `0x100B` 视为充电中；百分比由放电曲线多项式估算，界面应显示 `≈`
- 来源：先行版 `51a89f9`

## 飞智 Flydigi

实现：`WirelessHidBatteryService.TryReadFlydigi`。

- 设备：VID `0x37D7`，usage page ≥ `0xFF00`，33–48 字节 IN/OUT
- 查询：`00 5A A5 01 02 03` + 0 填充
- 回包：以 `5A A5` 开头，随后出现 `01 02 03` 序列；序列后一字节低 4 位为 0–15 档，高 4 位必须为 0
- 百分比 = 档位 × 100 / 15，作为估算值
- 来源：先行版 `a4b3111`

## 0xFF90 2.4G 耳机接收器

实现：`WirelessHidBatteryService.TryReadVend90`。

- 端点：usage page `0xFF90`、usage `0x0001`，至少 4 字节输入
- 只对产品名称像耳机的分组发送查询，避免干扰其他接收器
- 查询：`55 65 01` + 0 填充
- 回包：`55 65 <percent>`，byte 2 为 0–100 电量；无充电标志
- 来源：先行版 `a4b3111`

## LEOBOG 键盘（3554:FA09/FA0A）

实现：`WirelessHidBatteryService.TryReadLeobogKeyboard`。

- 设备：`3554:FA09` / `3554:FA0A`，与部分 AULA 键盘共用 VID/PID
- 查询：`13 CA 01` + 0 填充（20–32 字节）
- 回包：`13 CA ...`，byte 6 为 0–100 电量，byte 7 为 0/1 充电标志（其他值视为无效）
- 查询无有效回包时，继续走原有 CompX / ATK 探测，避免把 AULA 键盘误判成 LEOBOG
- 来源：先行版 `a4b3111`

## YJX-CHIP 2.4G 接收器

实现：`Services/WirelessHidBatteryService.cs` 的 `TryReadYjxMouse`。

- 设备：`A8A5:2255`（原装 2.4G 接收器）、`A8A4:2255`（替换接收器 / 鼠标插线）
- 芯片：YJX-CHIP，接收器名称通常只显示 “USB Receiver”；同一 ID 被多个品牌使用
  - 本机实测：狼蛛 AULA SC311
  - 同芯片的其他已知型号：EWEADN G5 / H2 等
- 厂商命令通道：interface 2，usage page `0xFF01`、usage `0x0010`，65 字节中断 IN/OUT，report id `0x00`
- 查询帧：`00 55 30 A5 0B 00 01 01 01` + 0 填充到 65 字节
- 回包：`00 AA 30 A5 0B ...`，byte 9 低 7 位为电量，bit 7 为充电标志
- 界面显示统一的“2.4G 无线鼠标”，不根据 VID/PID 猜品牌
- 协议事实来自公开的 g5moused `PROTOCOL.md`（GPL-2.0），未复制其代码
- 回包 byte 10 非零表示正在 USB 供电 / 充电；不要把电量字节的 bit 7 当充电标志（100% 时 bit 7 同样为 1）
- 蓝牙模式：SC311 的 GATT 只有 `0x1812` HID 和 Freqchip OTA 服务 `02F00000-...-FE00`，没有 `0x180F` Battery Service，因此无法读取电量；这与 AJAZZ AJ139 等使用同芯片的型号一致

## ASUS ROG Omni

实现：`WirelessHidBatteryService.TryReadRog`。

- 接收器：`0B05:1ACE`
- Report ID：`0x03`
- 命令：`12 07`
- 电量：响应 byte 5
- 充电：响应 byte 10
- 有线形态使用 `00` 占位前缀，偏移相同
- 查询重试 3 次，校验报告 ID 和命令字，避免把休眠/键盘通道误认成鼠标

状态：🧪 本机无 ROG 设备，未实机验证。

---

## MCHOSE

实现：`WirelessHidBatteryService.TryReadMchose`。

- 接收器 VID/PID：`0x5253` / `0x3837`
- Feature Report：`0x11`
- 命令：`0x06`
- payload 整段 `^ 0xFF` 取反
- 逻辑 byte 9：电量
- 逻辑 byte 10：充电状态
- 首次空闲回包可能全零，程序会自动重试
- **G3 系列 `3837:4245` 使用另一套协议，明确排除**

状态：🧪 本机无 MCHOSE 鼠标，未实机验证。

---

## 公开参考

- OpenRazer：https://github.com/openrazer/openrazer
- HaloBattery：https://github.com/HeyOkay/HaloBattery
- ATK / VXE 协议说明：https://github.com/Ferris-echo/FerrisPulse/issues/31
- atktool：https://github.com/naseaoi/atktool
- logi-batter-display：https://github.com/Kamio-m/logi-batter-display
- logi-tray：https://github.com/yixing233/logi-tray
- Logitech HID++ 文档与 Solaar：https://github.com/pwr-Solaar/Solaar
- Linux `hid-logitech-hidpp`：https://github.com/torvalds/linux/blob/master/drivers/hid/hid-logitech-hidpp.c
- BatteryViewer：https://github.com/eamonwey/BatteryViewer
- mchose-linux：https://github.com/alexfrih/mchose-linux
- mchose-control-linux：https://github.com/zzxzzk115/mchose-control-linux

完整许可与参考说明见 [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)。
