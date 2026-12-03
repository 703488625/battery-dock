# Changelog

All notable changes to Xingmai are documented here.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and the project uses [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.1.8] - 2026-12-03

### Added

- Realtek FF01 fallback (some MCHOSE models): query `11 01`, reply report
  `0x13` with the percentage after an `0xE2` marker. No charging flag.
- HyperX Cloud Flight (`0951:16C4` / `0951:1723`): query `21 FF 05`, voltage
  at reply bytes 3–4, charging above `0x100B`, percentage from a discharge
  curve as an estimate.
- Flydigi controllers (`37D7`): query `00 5A A5 01 02 03`, 0–15 level nibble
  mapped to a percentage estimate.
- 2.4G headset dongles on `0xFF90/0x0001` (e.g. MCHOSE V9 Pro): query
  `55 65 01`, percentage at byte 2. Only sent to headset-named groups.
- LEOBOG keyboards (`3554:FA09/FA0A`, shared with some AULA models): query
  `13 CA 01`, percentage at byte 6 and charging at byte 7. When the query
  does not answer, the normal CompX/ATK probes still run.

### Notes

- These five protocol families are implemented from the preview fork's
  reverse-engineering notes. No matching hardware was available here, so
  none of them is hardware-verified yet.

### Fixed

- HID interrupt reads and writes now use native overlapped
  `ReadFile`/`WriteFile`. On timeout or cancellation the transport calls
  `CancelIoEx` and then `GetOverlappedResult(wait: true)`, so a timed-out
  operation can no longer complete after the handle is reused or disposed,
  fail the next read, or crash the process. `HidD_GetInputReport` support is
  kept for receivers that answer outside the interrupt pipe.

## [1.1.7] - 2026-12-03

### Changed

- Renamed the product to 星脉 (Xingmai). The executable is now
  `Xingmai.exe` and the assembly name is `Xingmai`; the project directory
  and all C# namespaces stay `BatteryDock`.
- Data moves to `%LOCALAPPDATA%\Xingmai`. On first start the old
  `settings.json` and `last-known.json` are copied once from
  `%LOCALAPPDATA%\BatteryDock`; existing files in the new folder are never
  overwritten. Old logs stay in the legacy folder.
- The HKCU Run entry is migrated from `BatteryDock` to `Xingmai` with the
  current executable path.
- The GitHub repository is now `703488625/xingmai`; documentation, badges and
  release links were updated.
- Release assets are now `Xingmai-v*-win-x64.zip`.

## [1.1.6] - 2026-12-03

### Added

- Rapoo VT series (`24AE:1851`) and MT760 (`24AE:1870`): 32-byte
  `0xFF00/0x000E` channel, `BA A5 AA 00` query, reply `01 <state> <percent>`
  (state 0x01 discharging, 0x02 charging). Reads via interrupt report or
  `HidD_GetInputReport`.
- AULA SC580 / EWEADN H2 family (`089D:062F`): 33-byte CompX frame,
  command `0x30`, charge state at byte 13, percent at byte 14, online flag at
  byte 15.
- LEOBOG GM5 Pro / EWEADN X23 Pro (`04F3:026F`): passive 32-byte status
  frames on `0x000A/0x0000`, online flag at byte 1, percent at byte 4.
- Jingzao JZ M5 (`362D:D107`): read-only Keychron/Wukong 8k framing on
  `0xFFC1/0x0001`, report `0xB3`/`0xB4`, percent at buffer byte 20 with the
  charging bit in bit 7.

### Notes

- These four protocol families were implemented from published reverse
  engineering (FerrisPulse #76/#75/#107/#63/#106, Wukong protocol notes).
  No matching hardware was available here, so none of them is
  hardware-verified yet.

## [1.1.5] - 2026-12-03

### Added

- YJX-CHIP 2.4G receivers (`A8A5:2255`, replacement / wired `A8A4:2255`)
  used by AULA SC311, EWEADN G5 and similar mice: 65-byte vendor command
  channel on usage page `0xFF01`, command `0x30`, level at reply byte 9 and
  a USB-power flag at byte 10. Verified on an AULA SC311 receiver at 90%.
- Connected Bluetooth peripherals without a Battery Service now show
  “未读取到蓝牙电量，设备可能未开放 Battery Service” instead of a bare dash.
  AULA SC311 over BLE exposes only HID and Freqchip OTA; there is no
  `0x180F` service.
- Logitech long device names are read in 16-byte chunks: `0x0005` function 0
  returns the length, function 1 takes an offset. This un-truncates names such
  as “G Pro Wireless Gaming Mouse” (previously “G Pro Wireless G”).
- Logitech Blue microphones, speakers and soundbars (`046D:0Axx`, except known
  battery headsets) are no longer treated as mice.
- Paired BLE peripherals whose PnP node omits `System.Devices.Aep.IsConnected`
  get one bounded GATT read; a valid 0–100 battery marks them online instead of
  hiding them.

## [1.1.4] - 2026-12-02

### Added

- Xbox Wireless Headset support: XInput slots are now queried for
  `BATTERY_DEVTYPE_HEADSET` as well. Headset entries are kept out of the
  `K - N` controller dedupe and are shown even when “show headsets and other
  devices” is off.

### Changed

- `LastKnownStore.Remember` no longer rewrites `last-known.json` for every
  device. It marks the state dirty and the scan flushes once at the end;
  exit still saves unconditionally.

### Fixed

- The settings page version label now reads the assembly informational
  version instead of the hard-coded “星脉 1.0”.

## [1.1.3] - 2026-12-01

### Changed

- Upgraded HidSharp from 2.1.0 to 2.6.4. Verified on the local machine:
  HID enumeration, 2.4G battery reads (ATK, Razer), and `--dump-hid` all work.

## [1.1.2] - 2026-12-01

### Changed

- The device list now shows only currently connected devices. Last-known
  cards for disconnected keyboards, mice and controllers are no longer shown,
  and the “显示已断开的设备” setting was removed.

### Fixed

- Logitech receivers that expose several vendor HID collections now select
  the 7-byte `0x10` / 20-byte `0x11` HID++ endpoint instead of an unrelated
  32-byte `0x20/0x21` collection. This fixes detection of the `046D:C539`
  Lightspeed receiver and similar models.
- The HID++ protocol version probe retries three times so a sleeping wireless
  mouse has time to wake before discovery gives up.

## [1.1.1] - 2026-11-06

### Added

- GameSir G7 Pro CE support: `0xFFF0` config collection, passive `0x12`
  state-stream read first, then `0F F2 00` heartbeat fallback (charge at [35],
  battery at [36]).
- DualShock 4 support (USB report `0x01` byte 30, Bluetooth `0x11` byte 32).
- DualSense Bluetooth support (report `0x31` byte 54); fixed USB battery
  offset to byte 53.
- PS controller levels are shown as midpoint `≈` percentages, and fault
  states (DS4 14/15, DualSense 0xA/0xB/0xF) are rejected instead of being
  reported as 0%.
- `--dump-hid` diagnostic report: HID interfaces, UsagePage, report IDs and
  lengths, raw descriptors/frames, and standard battery probe results.
- Standard HID battery fallback (`Battery Strength`, `Relative State of
  Charge`, `Battery Level`, `Absolute State of Charge`) via
  `HidP_GetUsageValue`.
- ATK/VXE HID queries now prefer the `usage_page 0xFF05` vendor collection.
- Separate HID read and write handles, avoiding concurrent I/O on one stream.

### Changed

- Removed the “精确电量 / 档位电量 / 其他” group headings from the device
  list; devices stay ordered by connection state and battery precision, and
  estimated values still use `≈`.
- The hidden tray process now compacts the LOH (`CompactOnce`) and runs up to
  three GC / finalizer passes 1.5 seconds apart before trimming its working
  set. Measured idle working set dropped from about 326 MB to 6–14 MB right
  after trimming (10–25 MB after several idle minutes); private commit after
  opening and closing the panel fell from about 201 MB to about 194 MB, with a
  fresh hidden process at about 120 MB.

### Fixed

- GameSir Nova 2 / T4N2 response parsing now accepts both reply forms
  (with or without the leading HID report id), reads the MAC from payload
  bytes 0–5, battery from payload byte 18, and charge from payload byte 19.
  The previous fixed `[2..7]` / `[19]` layout rejected valid replies.
- Standard HID battery probing now uses `HidD_GetInputReport` instead of a
  cancellable asynchronous `FileStream.ReadAsync`. A timed-out overlapped HID
  read could complete after disposal and crash the process with
  `InvalidOperationException: Handle is not initialized`.

## [1.1.0] - 2026-10-29

### Added

- Xbox controller support:
  - Bluetooth Xbox controllers use the standard BLE Battery Service
    (`0x180F` / `0x2A19`) for an exact percentage.
  - Xbox Wireless Adapter and USB controllers use Windows XInput
    (`XInputGetBatteryInformation`) with the four battery levels mapped to
    `10 / 40 / 70 / 100%`; wired controllers show “有线” instead of a fake
    percentage.
  - Deduplicates Bluetooth and XInput views of the same controller with the
    `max(0, XInput wireless slots - connected Bluetooth Xbox controllers)`
    rule and prefers the BLE percentage.
- Added an `XInput 槽位` identity and “USB” transport label for Xbox devices.
- Sony DualSense USB battery parsing (byte 52: level nibble ×10, charge nibble).
- GameSir T4N2 (Nova 2 Lite) exact battery / charging protocol with MAC-based
  stable identity; Bluetooth mode reports an unavailable reason.
- BETOP Kunpeng 20 receiver protocol (`02 15`, battery at byte 2, charge at
  byte 4 low nibble).
- BLE GATT reads retry up to 3 times after `Unreachable`, releasing and
  reopening the device/service between attempts.
- Device list groups “精确电量 / 档位电量 / 其他”, and unavailable devices show
  a concrete reason instead of an unexplained dash.
- Low-battery notifications repeat every 30 minutes until charging or recovery.

### Notes

- The XInput path has not been verified on physical Xbox hardware in this
  repository. The BLE path reuses the already-tested generic BLE reader.
- DualSense USB, GameSir T4N2, and BETOP paths were implemented from protocol
  facts but were not verified on physical hardware in this repository.
- DualSense Bluetooth remains unsupported because its report layout differs
  from USB.

## [1.0.0] - 2026-10-26

First public release.

### Added

- Windows tray panel for Bluetooth and 2.4G keyboard / mouse / gamepad battery levels.
- Liquid-glass UI with ambient light field, gradient specular edges, glass cards,
  and matching light / dark / system themes.
- BLE GATT Battery Service (`0x180F` / `0x2A19`), Windows battery properties,
  and classic Bluetooth HFP battery fallback.
- 2.4G HID protocols:
  - Razer (90-byte feature report, battery / charging / DPI / polling-rate commands)
  - ATK Z87 and V75X Evision (`0x1A`) with legacy `0x87` fallback
  - ATK / VXE / VGN COMPX, HECHI, and Nordic 52/54 probes
  - Logitech HID++ 2.0 (`0x1004`, `0x1000`, `0x0104`, `0x1001`, `0x1F20`)
  - ASUS ROG Omni (`0B05:1ACE`, `12 07`)
  - MCHOSE L7 family (`0x5253` / `0x3837`, feature `0x11` / command `0x06`)
- Logitech stable identity via `0x0003` (serial, or unit ID + model ID).
- Logitech receiver `0x41` arrival/removal notifications and `0x02` arrival trigger.
- Charging / full badges, green charging tray icon, and estimated `≈` percentages.
- Adaptive refresh: 30 seconds while the panel is open, slower while hidden.
- Quiet hours and low-battery notifications; charging devices are suppressed.
- 104-key keyboard tester.
- Razer / Logitech DPI and polling-rate settings where the firmware supports it.
- Remember-last-known battery for sleeping devices; in-place UI refresh without
  an empty-state flash.
- Single instance, current-user startup entry, and local-only storage.
- Self-contained single-file `win-x64` build.

### Fixed

- Corrected Logitech `0x1000` charging status mapping.
- Recognized G PRO X SUPERLIGHT’s internal “PRO X Wireless” name as a mouse
  instead of a headset.
- Fixed mouse hit-testing in the glass segmented settings controls.
- Preserved the panel’s position when returning from keyboard / mouse tools.
- Avoided clearing the device list during partial scan previews.

### Known limitations

- Logitech stable-ID and `0x41` hotplug paths were not re-verified with the
  receiver present in the final test pass.
- ROG Omni and MCHOSE protocol implementations are untested on hardware.
- Some Razer firmware does not expose HID polling-rate switching.
- 2.4G private protocols vary by model and firmware; unsupported models need
  a dedicated adapter.
- WPF cannot provide real-time background refraction; the liquid-glass look is
  implemented with layered translucency, ambient gradients, and highlights.
- The executable is unsigned, so Windows SmartScreen may warn on first launch.

[1.1.8]: https://github.com/703488625/xingmai/releases/tag/v1.1.8
[1.1.7]: https://github.com/703488625/xingmai/releases/tag/v1.1.7
[1.1.6]: https://github.com/703488625/xingmai/releases/tag/v1.1.6
[1.1.5]: https://github.com/703488625/xingmai/releases/tag/v1.1.5
[1.1.4]: https://github.com/703488625/xingmai/releases/tag/v1.1.4
[1.1.3]: https://github.com/703488625/xingmai/releases/tag/v1.1.3
[1.1.2]: https://github.com/703488625/xingmai/releases/tag/v1.1.2
[1.1.1]: https://github.com/703488625/xingmai/releases/tag/v1.1.1
[1.1.0]: https://github.com/703488625/xingmai/releases/tag/v1.1.0
[1.0.0]: https://github.com/703488625/xingmai/releases/tag/v1.0.0
