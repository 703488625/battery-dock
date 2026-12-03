using System.Globalization;
using System.Text.RegularExpressions;
using BatteryDock.Models;
using HidSharp;

namespace BatteryDock.Services;

/// <summary>
/// Reads 2.4 GHz peripherals and wired controllers through their vendor HID
/// collections. There is no standard battery protocol: each vendor uses its
/// own command. Implementations here cover Razer, ATK/VXE, ROG Omni, MCHOSE,
/// Sony DualSense (USB), GameSir T4N2, and BETOP Kunpeng receivers.
/// </summary>
internal sealed class WirelessHidBatteryService
{
    private static readonly HashSet<int> SupportedVendors =
        new()
        {
            0x1532, 0x373B, 0x3554, 0x320F, 0x0B05, 0x5253, 0x3837, 0x054C, 0x3537, 0x20BC,
            // YJX-CHIP 2.4G receivers (A8A5 original, A8A4 replacement).
            // Shared by AULA SC311, EWEADN G5 and other budget wireless mice.
            0xA8A5, 0xA8A4,
            // Rapoo VT / MT receivers, AULA SC580 / EWEADN H2, LEOBOG GM5 Pro,
            // Jingzao JZ M5.
            0x24AE, 0x089D, 0x04F3, 0x362D,
            // Flydigi controllers and HyperX Cloud Flight headsets.
            0x37D7, 0x0951
        };
    private static readonly int[] RazerTransactionIds = { 0x1F, 0x9F, 0x3F, 0xFF };
    private static int _atkRequestCode;

    private sealed record BatteryProbeResult(
        int Percent,
        bool Charging,
        bool Full,
        DeviceTransport Transport = DeviceTransport.Wireless24G,
        string? StableId = null,
        string? DisplayName = null,
        bool Estimated = false);

    private static readonly Regex HeadsetRegex = new(
        @"headset|headphone|earbud|airpods|buds|blackshark|barracuda|kraken|nari",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex KeyboardRegex = new(
        @"keyboard|keychron|blackwidow|huntsman|deathstalker|ornata|cynosa|z87|atk z|v75|g815|g915|g915|k70|k65|k100",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MouseRegex = new(
        @"mouse|deathadder|basilisk|viper|naga|mamba|lancehead|orochi|cobra|pro click|g502|g304|g305|g pro|gpx|superlight|zaopin|scyrox|dareu",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex GameSirNameRegex = new(
        @"gamesir|nova|t4n2|controller|gamepad|xbox",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BetopNameRegex = new(
        @"betop|btp|kunpeng|鲲鹏|controller|gamepad",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly bool _demo;
    private readonly LastKnownStore _lastKnown;

    public WirelessHidBatteryService(bool demo, LastKnownStore lastKnown)
    {
        _demo = demo;
        _lastKnown = lastKnown;
    }

    public Task<IReadOnlyList<DeviceReading>> ScanAsync(CancellationToken cancellationToken)
    {
        if (_demo)
        {
            return Task.FromResult<IReadOnlyList<DeviceReading>>(DemoReadings());
        }

        return Task.Run(() => ScanCore(cancellationToken), cancellationToken);
    }

    private IReadOnlyList<DeviceReading> ScanCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<HidDevice> devices;
        try
        {
            devices = DeviceList.Local.GetHidDevices()
                .Where(device => SupportedVendors.Contains(device.VendorID))
                .ToList();
        }
        catch (Exception ex)
        {
            Logger.Error("枚举 2.4G HID 设备", ex);
            return Array.Empty<DeviceReading>();
        }

        var groups = new Dictionary<string, HidGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name;
            string serial;
            try
            {
                name = device.GetProductName()?.Trim() ?? string.Empty;
            }
            catch
            {
                continue;
            }

            // Interfaces with no product string are normally virtual
            // collections; without a name they cannot be presented usefully.
            if (string.IsNullOrWhiteSpace(name)) continue;
            try
            {
                serial = device.GetSerialNumber() ?? string.Empty;
            }
            catch
            {
                serial = string.Empty;
            }

            var normalizedName = NormalizeName(name);
            var key = $"{device.VendorID:X4}:{device.ProductID:X4}:{normalizedName}";
            if (!groups.TryGetValue(key, out var group))
            {
                group = new HidGroup(device.VendorID, device.ProductID, name, serial);
                groups[key] = group;
            }
            group.Devices.Add(device);
        }

        Logger.Info($"2.4G HID：{devices.Count} 个接口，归并为 {groups.Count} 台设备：" +
                    string.Join(" | ", groups.Values.Select(group =>
                        $"{group.Name} [{group.VendorId:X4}:{group.ProductId:X4}]")));

        var readings = new List<DeviceReading>();
        foreach (var group in groups.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var reading = ReadGroup(group, cancellationToken);
                if (reading != null) readings.Add(reading);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Info($"读取 2.4G 设备失败：{group.Name}：{ex.Message}");
            }
        }

        var result = readings
            .OrderByDescending(reading => reading.IsConnected)
            .ThenBy(reading => KindOrder(reading.Kind))
            .ThenBy(reading => reading.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        Logger.Info("2.4G 扫描结果：" + string.Join(" | ", result.Select(reading =>
            $"{reading.Name}={(reading.Battery?.ToString() ?? "?")}%/{reading.Origin}")));
        return result;
    }

    private DeviceReading? ReadGroup(HidGroup group, CancellationToken cancellationToken)
    {
        var isRazer = group.VendorId == 0x1532;
        var isRog = group.VendorId == 0x0B05;
        var isMchose = group.VendorId is 0x5253 or 0x3837;
        var isMchoseG3 = group.VendorId == 0x3837 && group.ProductId == 0x4245;
        var isSony = group.VendorId == 0x054C;
        var isDualSense = isSony && group.ProductId is 0x0CE6 or 0x0DF2;
        var isDualShock4 = isSony && group.ProductId is 0x05C4 or 0x09CC;
        var likelyWirelessRazer = isRazer && IsLikelyWirelessRazer(group);
        var kind = GuessKind(group);
        var isAtkKeyboard = IsAtkKeyboard(group);
        var isGameSir = group.VendorId == 0x3537 &&
                        kind is not (DeviceKind.Keyboard or DeviceKind.Mouse) &&
                        (group.ProductId == 0x02E0 || GameSirNameRegex.IsMatch(group.Name));
        var isGameSirBluetooth = isGameSir && group.ProductId == 0x02E0;
        var isBetop = group.VendorId == 0x20BC &&
                      kind is not (DeviceKind.Keyboard or DeviceKind.Mouse) &&
                      BetopNameRegex.IsMatch(group.Name);
        // YJX-CHIP 2.4G receivers: A8A5 is the original dongle, A8A4 is the
        // replacement dongle / the mouse on its USB cable. The chip is sold to
        // several brands, so the display name stays generic.
        var isYjxReceiver = group.VendorId is 0xA8A5 or 0xA8A4 && group.ProductId == 0x2255;
        var isRapoo = group.VendorId == 0x24AE &&
                      group.ProductId is 0x1851 or 0x1870;
        var isAulaSc580 = group.VendorId == 0x089D && group.ProductId == 0x062F;
        var isLeobogGm5 = group.VendorId == 0x04F3 && group.ProductId == 0x026F;
        var isJzM5 = group.VendorId == 0x362D && group.ProductId == 0xD107;
        var isLeobogKeyboard = group.VendorId == 0x3554 &&
                               group.ProductId is 0xFA09 or 0xFA0A;
        var isFlydigi = group.VendorId == 0x37D7;
        var isVend90Headset = HeadsetRegex.IsMatch(group.Name) &&
                              group.Devices.Any(device =>
                                  GetUsagePage(device) == 0xFF90 &&
                                  GetUsageId(device) == 0x0001);
        var isHyperX = group.VendorId == 0x0951 &&
                       group.ProductId is 0x16C4 or 0x1723;

        // 0x04F3 is Elan (internal touchpads share it) and 0x24AE is a whole
        // Rapoo range; only probe the exact models whose protocol is known.
        if (group.VendorId == 0x04F3 && !isLeobogGm5) return null;
        if (group.VendorId == 0x089D && !isAulaSc580) return null;
        if (group.VendorId == 0x24AE && !isRapoo) return null;

        // The G3 family uses a different protocol; do not feed it the L7
        // mouse commands or classify it as a supported mouse.
        if (isMchoseG3) return null;

        // Sony sells many HID devices under the same vendor id. Only the
        // DualSense / DualShock 4 gamepad interfaces have report layouts we
        // understand; never send a mouse/ATK probe to an unrelated Sony device.
        if (isSony && !isDualSense && !isDualShock4) return null;

        BatteryProbeResult? battery = null;
        string? unavailableReason = null;
        if (isRazer)
        {
            battery = TryReadRazer(group, cancellationToken);
        }
        else if (isRog)
        {
            battery = TryReadRog(group, cancellationToken);
            if (battery != null) kind = DeviceKind.Mouse;
        }
        else if (isMchose)
        {
            battery = TryReadMchose(group, cancellationToken)
                      ?? (HasRealtekInterface(group)
                          ? TryReadRealtek(group, cancellationToken)
                          : null);
            if (battery != null) kind = DeviceKind.Mouse;
        }
        else if (isDualSense)
        {
            kind = DeviceKind.Gamepad;
            battery = TryReadDualSense(group, cancellationToken);
            if (battery == null) unavailableReason = "DualSense 暂未上报电量，按一下手柄后重试";
        }
        else if (isDualShock4)
        {
            kind = DeviceKind.Gamepad;
            battery = TryReadDualShock4(group, cancellationToken);
            if (battery == null) unavailableReason = "DualShock 4 暂未上报电量，按一下手柄后重试";
        }
        else if (isGameSir)
        {
            kind = DeviceKind.Gamepad;
            if (isGameSirBluetooth)
            {
                unavailableReason = "盖世小鸡蓝牙模式不开放电量查询";
            }
            else
            {
                // G7 Pro uses the 0xFFF0 config collection with a heartbeat +
                // 0x12 state stream. Nova 2 / T4N2 uses the 0xFF7A collection
                // with the 00 01 01 00 device-info query. Try both because the
                // dongle product string can be a generic "Xbox 360" name.
                battery = TryReadGameSirG7Pro(group, cancellationToken)
                          ?? TryReadGameSirT4N2(group, cancellationToken);
                if (battery == null) unavailableReason = "盖世小鸡接收器暂未响应电量查询";
            }
        }
        else if (isBetop)
        {
            kind = DeviceKind.Gamepad;
            battery = TryReadBetop(group, cancellationToken);
            if (battery == null) unavailableReason = "北通接收器暂未响应电量查询，按一下手柄后重试";
        }
        else if (isYjxReceiver)
        {
            kind = DeviceKind.Mouse;
            battery = TryReadYjxMouse(group, cancellationToken);
            if (battery == null) unavailableReason = "2.4G 接收器暂未响应电量查询，动一下鼠标后重试";
        }
        else if (isRapoo)
        {
            kind = DeviceKind.Mouse;
            battery = TryReadRapoo(group, cancellationToken);
            if (battery == null) unavailableReason = "Rapoo 接收器暂未响应电量查询，动一下鼠标后重试";
        }
        else if (isAulaSc580)
        {
            kind = DeviceKind.Mouse;
            battery = TryReadAulaSc580(group, cancellationToken);
            if (battery == null) unavailableReason = "AULA 接收器暂未响应电量查询，动一下鼠标后重试";
        }
        else if (isLeobogGm5)
        {
            kind = DeviceKind.Mouse;
            battery = TryReadLeobogGm5(group, cancellationToken);
            if (battery == null) unavailableReason = "LEOBOG 接收器暂未上报状态帧，动一下鼠标后重试";
        }
        else if (isJzM5)
        {
            kind = DeviceKind.Mouse;
            battery = TryReadJzM5(group, cancellationToken);
            if (battery == null) unavailableReason = "京造接收器暂未响应电量查询，动一下鼠标后重试";
        }
        else if (isLeobogKeyboard)
        {
            // 0x3554:FA09/FA0A is shared by LEOBOG and some AULA keyboards.
            // Only claim it as LEOBOG when the 13 CA 01 query answers; otherwise
            // fall through to the normal CompX/ATK probes.
            battery = TryReadLeobogKeyboard(group, cancellationToken);
            if (battery != null)
            {
                kind = DeviceKind.Keyboard;
            }
            else
            {
                battery = isAtkKeyboard
                    ? TryReadAtkKeyboard(group, cancellationToken)
                    : TryReadCompxMouse(group, cancellationToken)
                      ?? TryReadHechiMouse(group, cancellationToken);
                if (battery == null) unavailableReason = "LEOBOG 键盘暂未响应电量查询";
            }
        }
        else if (isFlydigi)
        {
            kind = DeviceKind.Gamepad;
            battery = TryReadFlydigi(group, cancellationToken);
            if (battery == null) unavailableReason = "飞智接收器暂未响应电量查询";
        }
        else if (isVend90Headset)
        {
            kind = DeviceKind.Headset;
            battery = TryReadVend90(group, cancellationToken);
            if (battery == null) unavailableReason = "耳机接收器暂未上报电量";
        }
        else if (isHyperX)
        {
            kind = DeviceKind.Headset;
            battery = TryReadHyperX(group, cancellationToken);
            if (battery == null) unavailableReason = "HyperX 耳机暂未上报电量";
        }
        else if (isAtkKeyboard)
        {
            battery = TryReadAtkKeyboard(group, cancellationToken);
        }
        else
        {
            battery = (HasRealtekInterface(group)
                          ? TryReadRealtek(group, cancellationToken)
                          : null)
                      ?? TryReadCompxMouse(group, cancellationToken)
                      ?? TryReadHechiMouse(group, cancellationToken);
        }

        if (battery == null)
        {
            battery = TryReadStandardBattery(group, cancellationToken);
            if (battery != null) unavailableReason = null;
        }

        var key = battery?.StableId is { Length: > 0 } stableId
            ? stableId
            : BuildKey(group);
        var lastKnown = _lastKnown.Get(key);
        if (battery != null)
        {
            _lastKnown.Remember(
                key, group.Name, battery.Percent, kind, DateTimeOffset.Now,
                estimated: battery.Estimated);
        }

        // A receiver for an unsupported/wired Razer device with no history is
        // not a battery device for this app and would only add noise. Known
        // controller protocols are kept visible with an unavailable reason.
        if (battery == null && lastKnown == null && unavailableReason == null &&
            !likelyWirelessRazer && !isAtkKeyboard &&
            group.VendorId is not (0x373B or 0x3554 or 0x320F))
        {
            return null;
        }

        var now = DateTimeOffset.Now;
        var origin = BatteryOrigin.None;
        DateTimeOffset? observedAt = null;
        int? shownBattery = battery?.Percent;
        var isCharging = false;
        var isFull = false;
        var isEstimated = false;

        if (battery != null)
        {
            origin = BatteryOrigin.Current;
            observedAt = now;
            isCharging = battery.Charging;
            isFull = battery.Full;
            isEstimated = battery.Estimated;
        }
        else if (lastKnown != null)
        {
            shownBattery = lastKnown.Battery;
            origin = BatteryOrigin.LastKnown;
            observedAt = lastKnown.ObservedAt;
            isEstimated = lastKnown.Estimated;
            if (kind == DeviceKind.Other) kind = lastKnown.Kind;
        }

        var displayName = battery?.DisplayName ?? DisplayName(group.Name);
        if (isRog &&
            (string.IsNullOrWhiteSpace(displayName) ||
             displayName.Contains("OMNI", StringComparison.OrdinalIgnoreCase) ||
             displayName.Contains("RECEIVER", StringComparison.OrdinalIgnoreCase)))
        {
            displayName = "ROG 无线鼠标";
        }
        else if (isMchose &&
                 (string.IsNullOrWhiteSpace(displayName) ||
                  displayName.Contains("RECEIVER", StringComparison.OrdinalIgnoreCase) ||
                  displayName.Contains("DONGLE", StringComparison.OrdinalIgnoreCase)))
        {
            displayName = "MCHOSE 无线鼠标";
        }
        else if (isDualSense)
        {
            displayName = "DualSense Wireless Controller";
        }
        else if (isDualShock4)
        {
            displayName = "DualShock 4";
        }
        else if (isGameSir && string.IsNullOrWhiteSpace(displayName))
        {
            displayName = "GameSir 手柄";
        }
        else if (isBetop && string.IsNullOrWhiteSpace(displayName))
        {
            displayName = "BETOP 手柄";
        }
        else if (isYjxReceiver &&
                 (string.IsNullOrWhiteSpace(displayName) ||
                  displayName.Contains("RECEIVER", StringComparison.OrdinalIgnoreCase)))
        {
            displayName = "2.4G 无线鼠标";
        }
        else if (isRapoo)
        {
            displayName = "Rapoo 无线鼠标";
        }
        else if (isAulaSc580)
        {
            displayName = "AULA 无线鼠标";
        }
        else if (isLeobogGm5)
        {
            displayName = "2.4G 无线鼠标";
        }
        else if (isJzM5)
        {
            displayName = "京造 JZ M5";
        }
        else if (isFlydigi)
        {
            displayName = "Flydigi 手柄";
        }
        else if (isVend90Headset)
        {
            displayName = "2.4G 耳机";
        }
        else if (isHyperX)
        {
            displayName = "HyperX Cloud Flight";
        }

        var sonyBluetooth = (isDualSense || isDualShock4) &&
                            group.Devices.Any(device =>
                                device.DevicePath.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase));
        var transport = battery?.Transport
                        ?? (isDualSense || isDualShock4
                            ? sonyBluetooth ? DeviceTransport.Bluetooth : DeviceTransport.Usb
                            : isGameSirBluetooth ? DeviceTransport.Bluetooth
                            : isYjxReceiver && group.VendorId == 0xA8A4 ? DeviceTransport.Usb
                            : DeviceTransport.Wireless24G);

        return new DeviceReading
        {
            Key = key,
            Name = displayName,
            Address = $"{(transport == DeviceTransport.Bluetooth ? "BT" : "USB")} {group.VendorId:X4}:{group.ProductId:X4}",
            Kind = kind,
            Transport = transport,
            IsConnected = true,
            Battery = shownBattery,
            IsCharging = isCharging,
            IsFull = isFull,
            IsEstimated = isEstimated,
            Origin = origin,
            ObservedAt = observedAt,
            UnavailableReason = unavailableReason ?? string.Empty
        };
    }

    private static BatteryProbeResult? TryReadStandardBattery(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices
                     .Where(device => SafeReportLength(device, Reports.Input) > 0)
                     .OrderByDescending(device => SafeReportLength(device, Reports.Input))
                     .Take(4))
        {
            cancellationToken.ThrowIfCancellationRequested();
            int? value;
            try
            {
                var readTask = Task.Run(
                    () => HidStandardBatteryReader.TryRead(device, cancellationToken),
                    cancellationToken);
                if (!readTask.Wait(TimeSpan.FromMilliseconds(900), cancellationToken))
                {
                    Logger.Info($"标准 HID 电量探测超时：{device.DevicePath}");
                    continue;
                }
                value = readTask.Result;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Info($"标准 HID 电量探测失败：{ex.Message}");
                continue;
            }

            if (!value.HasValue) continue;

            var transport = device.DevicePath.Contains(
                "BTHENUM", StringComparison.OrdinalIgnoreCase)
                ? DeviceTransport.Bluetooth
                : DeviceTransport.Wireless24G;
            return new BatteryProbeResult(value.Value, false, false, transport);
        }

        return null;
    }

    private static BatteryProbeResult? TryReadRazer(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices
                     .Where(device => SafeReportLength(device, Reports.Feature) >= 91))
        {
            using var hid = new HidNativeDevice(device.DevicePath);
            if (!hid.OpenFeature())
            {
                Logger.Info($"2.4G：无法打开 Razer 控制接口 {device.DevicePath}");
                continue;
            }

            foreach (var transactionId in RazerTransactionIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var request = BuildRazerRequest(transactionId);
                if (!hid.SetFeature(request))
                {
                    Logger.Info($"2.4G：Razer 发送失败 tid=0x{transactionId:X2}");
                    continue;
                }

                Thread.Sleep(65);
                for (var poll = 0; poll < 5; poll++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = new byte[91];
                    if (!hid.GetFeature(response)) break;

                    var body = response.AsSpan(1);
                    if (body.Length < 90) continue;
                    if (body[6] != 0x07 || body[7] != 0x80) continue;

                    var status = body[0];
                    if (status == 0x02)
                    {
                        var raw = body[9];
                        var percent = (int)Math.Round(raw / 255d * 100d, MidpointRounding.AwayFromZero);
                        percent = Math.Clamp(percent, 0, 100);
                        var charging = TryReadRazerCharging(hid, transactionId, cancellationToken);
                        Logger.Info($"2.4G：Razer {group.Name} 原始电量 0x{raw:X2} -> {percent}%" +
                                    $"{(charging ? "（充电中）" : string.Empty)}");
                        return new BatteryProbeResult(
                            percent, charging, charging && percent >= 100);
                    }

                    if (status == 0x01)
                    {
                        Thread.Sleep(80);
                        continue;
                    }

                    break;
                }
            }
        }

        return null;
    }

    private static bool TryReadRazerCharging(
        HidNativeDevice hid, int transactionId, CancellationToken cancellationToken)
    {
        var request = BuildRazerRequest(transactionId, 0x07, 0x84, 0x02);
        if (!hid.SetFeature(request)) return false;

        Thread.Sleep(65);
        for (var poll = 0; poll < 4; poll++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = new byte[91];
            if (!hid.GetFeature(response)) break;

            var body = response.AsSpan(1);
            if (body.Length < 90) continue;
            if (body[6] != 0x07 || body[7] != 0x84) continue;

            if (body[0] == 0x02) return body[9] == 1;
            if (body[0] == 0x01)
            {
                Thread.Sleep(50);
                continue;
            }

            break;
        }

        return false;
    }

    /// <summary>
    /// ASUS ROG Omni receivers use report id 0x03 and a 64-byte frame for
    /// 0x12/0x07 (battery at report byte 5, charging at byte 10). Wired ROG
    /// devices prepend a 0x00 placeholder and use the same field offsets.
    /// The query is retried because a sleeping mouse often ignores the first
    /// request. Everything is strictly validated before accepting a reading.
    /// </summary>
    private static BatteryProbeResult? TryReadRog(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     SafeReportLength(device, Reports.Input) >= 64 &&
                     SafeReportLength(device, Reports.Output) >= 64))
        {
            var length = SafeReportLength(device, Reports.Output) >= 65 ? 65 : 64;
            if (SafeReportLength(device, Reports.Input) < length) continue;

            using var hid = new HidNativeDevice(device.DevicePath);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DrainInput(hid, length, cancellationToken);

                var request = new byte[length];
                request[0] = length >= 65 ? (byte)0x00 : (byte)0x03;
                request[1] = 0x12;
                request[2] = 0x07;
                if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult()) break;

                var timeout = attempt == 0
                    ? TimeSpan.FromMilliseconds(600)
                    : TimeSpan.FromMilliseconds(250);
                for (var readAttempt = 0; readAttempt < 4; readAttempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = hid.ReadAsync(length, timeout, cancellationToken)
                        .GetAwaiter().GetResult();
                    if (!TryParseRogBattery(response, length, out var percent, out var charging))
                    {
                        continue;
                    }

                    var full = charging && percent >= 100;
                    Logger.Info($"2.4G：ROG {group.Name} = {percent}%" +
                                $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                    return new BatteryProbeResult(percent, charging, full);
                }

                Thread.Sleep(250);
            }
        }

        return null;
    }

    private static void DrainInput(
        HidNativeDevice hid, int length, CancellationToken cancellationToken)
    {
        for (var index = 0; index < 8; index++)
        {
            var stale = hid.ReadAsync(
                    length, TimeSpan.FromMilliseconds(5), cancellationToken)
                .GetAwaiter().GetResult();
            if (stale == null) break;
        }
    }

    private static bool TryParseRogBattery(
        byte[]? response, int length, out int percent, out bool charging)
    {
        percent = 0;
        charging = false;
        if (response == null || response.Length < 11) return false;

        var reportId = length >= 65 ? (byte)0x00 : (byte)0x03;
        if (response[0] != reportId || response[1] != 0x12 || response[2] != 0x07)
        {
            return false;
        }

        var rawPercent = response[5];
        var chargingFlag = response[10];
        if (rawPercent > 100 || chargingFlag > 1) return false;

        percent = rawPercent;
        charging = chargingFlag == 1;
        return true;
    }

    /// <summary>
    /// Sony DualSense input report. USB 0x01 uses battery byte 53; Bluetooth
    /// 0x31 uses byte 54. The low nibble is a 0-10 level, the high nibble is
    /// charge state (0 discharging, 1 charging, 2 full). 0xA/0xB/0xF are
    /// over-voltage/temperature/other fault states and must not be shown as
    /// 0% or a low battery.
    /// </summary>
    private static BatteryProbeResult? TryReadDualSense(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices)
        {
            var usagePage = GetUsagePage(device);
            if (usagePage != 0 && usagePage != 0x01) continue;

            var isBluetooth = device.DevicePath.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase);
            var inputLength = SafeReportLength(device, Reports.Input);
            var required = isBluetooth ? 55 : 54;
            if (inputLength < required) continue;

            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, inputLength, cancellationToken);

            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var timeout = attempt == 0
                    ? TimeSpan.FromMilliseconds(500)
                    : TimeSpan.FromMilliseconds(250);
                var response = hid.ReadAsync(inputLength, timeout, cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseDualSense(response, isBluetooth, out var percent, out var charging, out var full))
                {
                    continue;
                }

                var stableId = string.IsNullOrWhiteSpace(group.Serial)
                    ? null
                    : $"sony:{group.Serial}";
                Logger.Info($"HID：DualSense {(isBluetooth ? "BT" : "USB")} = {percent}%" +
                            $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                return new BatteryProbeResult(
                    percent, charging, full,
                    isBluetooth ? DeviceTransport.Bluetooth : DeviceTransport.Usb,
                    stableId, Estimated: true);
            }
        }

        return null;
    }

    private static bool TryParseDualSense(
        byte[]? response, bool isBluetooth, out int percent, out bool charging, out bool full)
    {
        percent = 0;
        charging = false;
        full = false;
        var reportId = isBluetooth ? (byte)0x31 : (byte)0x01;
        var index = isBluetooth ? 54 : 53;
        if (response == null || response.Length <= index || response[0] != reportId) return false;

        var raw = response[index];
        var level = raw & 0x0F;
        var state = (raw >> 4) & 0x0F;
        if (level > 10) return false;

        switch (state)
        {
            case 0:
                percent = SonyLevelToPercent(level);
                return true;
            case 1:
                percent = SonyLevelToPercent(level);
                charging = true;
                return true;
            case 2:
                percent = 100;
                full = true;
                return true;
            default:
                // 0xA over-voltage, 0xB temperature, 0xF other error.
                return false;
        }
    }

    /// <summary>
    /// DualShock 4 input report. USB 0x01 uses battery byte 30; Bluetooth
    /// 0x11 uses byte 32. Bit 4 of the battery byte means USB cable attached;
    /// the low nibble is the 0-10 level. 11 = full, 14/15 = fault states.
    /// </summary>
    private static BatteryProbeResult? TryReadDualShock4(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices)
        {
            var usagePage = GetUsagePage(device);
            if (usagePage != 0 && usagePage != 0x01) continue;

            var isBluetooth = device.DevicePath.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase);
            var inputLength = SafeReportLength(device, Reports.Input);
            var required = isBluetooth ? 33 : 31;
            if (inputLength < required) continue;

            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, inputLength, cancellationToken);

            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var timeout = attempt == 0
                    ? TimeSpan.FromMilliseconds(500)
                    : TimeSpan.FromMilliseconds(250);
                var response = hid.ReadAsync(inputLength, timeout, cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseDualShock4(response, isBluetooth, out var percent, out var charging, out var full))
                {
                    continue;
                }

                var stableId = string.IsNullOrWhiteSpace(group.Serial)
                    ? null
                    : $"sony:{group.Serial}";
                Logger.Info($"HID：DualShock 4 {(isBluetooth ? "BT" : "USB")} = {percent}%" +
                            $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                return new BatteryProbeResult(
                    percent, charging, full,
                    isBluetooth ? DeviceTransport.Bluetooth : DeviceTransport.Usb,
                    stableId, Estimated: true);
            }
        }

        return null;
    }

    private static bool TryParseDualShock4(
        byte[]? response, bool isBluetooth, out int percent, out bool charging, out bool full)
    {
        percent = 0;
        charging = false;
        full = false;
        var reportId = isBluetooth ? (byte)0x11 : (byte)0x01;
        var index = isBluetooth ? 32 : 30;
        if (response == null || response.Length <= index || response[0] != reportId) return false;

        var raw = response[index];
        var capacity = raw & 0x0F;
        var cable = (raw & 0x10) != 0;

        if (cable)
        {
            if (capacity < 10)
            {
                percent = SonyLevelToPercent(capacity);
                charging = true;
                return true;
            }
            if (capacity == 10)
            {
                percent = 100;
                charging = true;
                return true;
            }
            if (capacity == 11)
            {
                percent = 100;
                full = true;
                return true;
            }
            return false;
        }

        if (capacity > 10) return false;
        percent = SonyLevelToPercent(capacity);
        return true;
    }

    private static int SonyLevelToPercent(int level) =>
        level >= 10 ? 100 : Math.Clamp(level * 10 + 5, 0, 100);

    /// <summary>
    /// GameSir G7 Pro CE uses its 0xFFF0 config collection. A single
    /// heartbeat 0F F2 00 starts the 0x12 state stream for about two seconds;
    /// [35] is the charge state and [36] is the battery percent. The stream
    /// stops by itself, so no continuous polling connection is kept.
    /// </summary>
    private static BatteryProbeResult? TryReadGameSirG7Pro(
        HidGroup group, CancellationToken cancellationToken)
    {
        var candidates = group.Devices
            .Where(device => SafeReportLength(device, Reports.Input) >= 37 &&
                             SafeReportLength(device, Reports.Output) >= 3)
            .ToList();
        var typed = candidates.Where(device => GetUsagePage(device) == 0xFFF0).ToList();
        if (typed.Count > 0) candidates = typed;

        BatteryProbeResult? Build(byte[]? response, bool passive)
        {
            if (!TryParseGameSirG7Pro(response, out var percent, out var charging, out var full))
            {
                return null;
            }

            var stableId = string.IsNullOrWhiteSpace(group.Serial)
                ? null
                : $"gamesir:{group.Serial}";
            Logger.Info($"HID：GameSir G7 Pro = {percent}%" +
                        $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}" +
                        $"{(passive ? "（被动状态帧）" : string.Empty)}" +
                        $" 原始={Convert.ToHexString(response!)}");
            return new BatteryProbeResult(
                percent, charging, full, DeviceTransport.Wireless24G,
                stableId, "GameSir G7 Pro");
        }

        foreach (var device in candidates)
        {
            var inputLength = SafeReportLength(device, Reports.Input);
            var outputLength = SafeReportLength(device, Reports.Output);
            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, inputLength, cancellationToken);

            // Prefer the stream that may already be running. BattTray uses the
            // same passive-first approach, so a controller that is already
            // broadcasting 0x12 frames is not woken with an unnecessary write.
            var passive = hid.ReadAsync(
                    inputLength, TimeSpan.FromMilliseconds(120), cancellationToken)
                .GetAwaiter().GetResult();
            if (Build(passive, passive: true) is { } passiveResult) return passiveResult;

            var heartbeat = new byte[outputLength];
            heartbeat[0] = 0x0F;
            heartbeat[1] = 0xF2;
            heartbeat[2] = 0x00;
            if (!hid.WriteAsync(heartbeat, cancellationToken).GetAwaiter().GetResult()) continue;

            var deadline = DateTime.UtcNow.AddSeconds(2.2);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = deadline - DateTime.UtcNow;
                var slice = remaining < TimeSpan.FromMilliseconds(200)
                    ? remaining
                    : TimeSpan.FromMilliseconds(200);
                if (slice <= TimeSpan.Zero) break;

                var response = hid.ReadAsync(inputLength, slice, cancellationToken)
                    .GetAwaiter().GetResult();
                if (Build(response, passive: false) is { } result) return result;
            }
        }

        return null;
    }

    private static bool TryParseGameSirG7Pro(
        byte[]? response, out int percent, out bool charging, out bool full)
    {
        percent = 0;
        charging = false;
        full = false;
        if (response == null || response.Length < 37 || response[0] != 0x12) return false;

        var raw = response[36];
        if (raw is 0 or > 100) return false;

        percent = raw;
        charging = response[35] == 0x01;
        full = percent >= 100;
        return true;
    }

    /// <summary>
    /// GameSir Nova 2 / T4N2 uses the 0xFF7A vendor collection and a
    /// 00 01 01 00 device-info query. The reply may or may not include the
    /// leading HID report id; payload starts at 1 when [0] is 0x00. MAC is
    /// the first six payload bytes and battery is payload byte 18.
    /// Bluetooth interfaces intentionally do not expose this query.
    /// </summary>
    private static BatteryProbeResult? TryReadGameSirT4N2(
        HidGroup group, CancellationToken cancellationToken)
    {
        if (group.ProductId == 0x02E0) return null;

        var candidates = group.Devices
            .Where(device => SafeReportLength(device, Reports.Input) >= 20 &&
                             SafeReportLength(device, Reports.Output) >= 4)
            .ToList();
        var typed = candidates.Where(device => GetUsagePage(device) == 0xFF7A).ToList();
        if (typed.Count > 0) candidates = typed;

        foreach (var device in candidates)
        {
            var inputLength = SafeReportLength(device, Reports.Input);
            var outputLength = SafeReportLength(device, Reports.Output);
            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, inputLength, cancellationToken);

            var request = new byte[outputLength];
            request[0] = 0x00;
            request[1] = 0x01;
            request[2] = 0x01;
            request[3] = 0x00;
            if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult()) continue;

            for (var attempt = 0; attempt < 4; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = hid.ReadAsync(
                        inputLength,
                        attempt == 0 ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromMilliseconds(180),
                        cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseGameSirT4N2(response, out var percent, out var charging, out var full, out var mac))
                {
                    continue;
                }

                Logger.Info($"HID：GameSir T4N2 = {percent}% (MAC {mac})" +
                            $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                return new BatteryProbeResult(
                    percent, charging, full, DeviceTransport.Wireless24G,
                    $"gamesir:{mac}", "GameSir Nova 2");
            }
        }

        return null;
    }

    private static bool TryParseGameSirT4N2(
        byte[]? response, out int percent, out bool charging, out bool full, out string mac)
    {
        percent = 0;
        charging = false;
        full = false;
        mac = string.Empty;
        if (response == null || response.Length < 19) return false;

        // Official 64/65-byte reads differ by the leading report id. The
        // payload is [1..6] MAC + [19] battery when [0] is 0x00; otherwise
        // [0..5] MAC + [18] battery.
        var payloadStart = response[0] == 0x00 ? 1 : 0;
        var batteryIndex = payloadStart + 18;
        if (response.Length <= batteryIndex) return false;

        var raw = response[batteryIndex];
        if (raw > 100) return false;

        var macBytes = response.AsSpan(payloadStart, 6);
        if (macBytes.SequenceEqual(stackalloc byte[6])) return false;

        percent = raw;
        var chargeIndex = batteryIndex + 1;
        charging = chargeIndex < response.Length && response[chargeIndex] != 0;
        full = charging && percent >= 100;
        mac = string.Join(":", macBytes.ToArray().Select(value => value.ToString("X2")));
        return true;
    }

    /// <summary>
    /// BETOP Kunpeng 20 receiver: vendor interface query 02 15 (padded to
    /// 64/32/16 bytes); reply header 15, battery at byte 2 and charging in
    /// the low nibble of byte 4.
    /// </summary>
    private static BatteryProbeResult? TryReadBetop(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     SafeReportLength(device, Reports.Input) >= 5 &&
                     SafeReportLength(device, Reports.Output) >= 16))
        {
            var inputLength = SafeReportLength(device, Reports.Input);
            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, inputLength, cancellationToken);

            foreach (var writeLength in new[] { 64, 32, 16 })
            {
                if (SafeReportLength(device, Reports.Output) < writeLength) continue;

                var request = new byte[writeLength];
                request[0] = 0x02;
                request[1] = 0x15;
                if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult()) continue;

                for (var attempt = 0; attempt < 3; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = hid.ReadAsync(
                            inputLength,
                            attempt == 0 ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromMilliseconds(220),
                            cancellationToken)
                        .GetAwaiter().GetResult();
                    if (!TryParseBetop(response, out var percent, out var charging, out var full))
                    {
                        continue;
                    }

                    var stableId = string.IsNullOrWhiteSpace(group.Serial)
                        ? $"betop:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                        : $"betop:{group.Serial}";
                    Logger.Info($"HID：BETOP {group.Name} = {percent}%" +
                                $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                    return new BatteryProbeResult(
                        percent, charging, full, DeviceTransport.Wireless24G, stableId);
                }
            }
        }

        return null;
    }

    private static bool TryParseBetop(
        byte[]? response, out int percent, out bool charging, out bool full)
    {
        percent = 0;
        charging = false;
        full = false;
        if (response == null || response.Length < 5) return false;
        if (response[0] != 0x02 || response[1] != 0x15) return false;

        var raw = response[2];
        if (raw > 100) return false;

        percent = raw;
        charging = (response[4] & 0x0F) != 0;
        full = charging && percent >= 100;
        return true;
    }

    private static bool HasRealtekInterface(HidGroup group) =>
        group.Devices.Any(device => GetUsagePage(device) == 0xFF01);

    /// <summary>
    /// Realtek-based receivers (some MCHOSE models) answer report 0x11 /
    /// sub-command 0x01 on usage page 0xFF01. The reply arrives as report
    /// 0x13 and the battery percentage follows an 0xE2 marker. No charging
    /// flag. Read-only fallback; low risk to try.
    /// </summary>
    private static BatteryProbeResult? TryReadRealtek(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     GetUsagePage(device) == 0xFF01))
        {
            var outLen = SafeReportLength(device, Reports.Output);
            var inLen = SafeReportLength(device, Reports.Input);
            if (outLen < 8 || inLen < 8) continue;
            var txLen = outLen <= 64 ? outLen : 8;
            var rxLen = inLen <= 64 ? inLen : 8;

            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, rxLen, cancellationToken);

            var request = new byte[txLen];
            request[0] = 0x11;
            request[1] = 0x01;
            if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
            {
                continue;
            }

            for (var attempt = 0; attempt < 6; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = hid.ReadAsync(
                        rxLen, TimeSpan.FromMilliseconds(300), cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseRealtek(response, out var percent)) continue;

                var stableId = string.IsNullOrWhiteSpace(group.Serial)
                    ? $"realtek:{group.VendorId:X4}:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                    : $"realtek:{group.Serial}";
                Logger.Info($"2.4G：Realtek/迈从 {group.Name} = {percent}%（FF01）");
                return new BatteryProbeResult(
                    percent, false, false, DeviceTransport.Wireless24G, stableId,
                    "MCHOSE 无线鼠标");
            }
        }

        return null;
    }

    private static bool TryParseRealtek(byte[]? response, out int percent)
    {
        percent = 0;
        if (response == null || response.Length < 4 || response[0] != 0x13) return false;

        for (var index = 1; index + 1 < response.Length; index++)
        {
            if (response[index] != 0xE2) continue;
            var level = response[index + 1];
            if (level > 100) return false;
            percent = level;
            return true;
        }

        return false;
    }

    /// <summary>
    /// HyperX Cloud Flight (0951:16C4 old / 0x1723 new): request 21 FF 05,
    /// big-endian millivolts at reply bytes 3-4. Above 0x100B the headset is
    /// charging; the percentage is estimated from a discharge curve.
    /// </summary>
    private static BatteryProbeResult? TryReadHyperX(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     SafeReportLength(device, Reports.Input) >= 15 &&
                     SafeReportLength(device, Reports.Output) >= 20))
        {
            var inLen = SafeReportLength(device, Reports.Input);
            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, inLen, cancellationToken);

            var request = new byte[20];
            request[0] = 0x21;
            request[1] = 0xFF;
            request[2] = 0x05;
            if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
            {
                continue;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = hid.ReadAsync(
                        inLen, TimeSpan.FromMilliseconds(500), cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseHyperXVoltage(response, out var millivolts)) continue;

                var charging = millivolts > 0x100B;
                var percent = EstimateHyperXPercent(millivolts);
                var stableId = string.IsNullOrWhiteSpace(group.Serial)
                    ? $"hyperx:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                    : $"hyperx:{group.Serial}";
                Logger.Info($"2.4G：HyperX {group.Name} = {percent}%（{millivolts}mV" +
                            $"{(charging ? "，充电中" : string.Empty)}）");
                return new BatteryProbeResult(
                    percent, charging, charging && percent >= 100,
                    DeviceTransport.Wireless24G, stableId,
                    "HyperX Cloud Flight", Estimated: true);
            }
        }

        return null;
    }

    private static bool TryParseHyperXVoltage(byte[]? response, out int millivolts)
    {
        millivolts = 0;
        if (response == null || (response.Length != 15 && response.Length != 20))
        {
            return false;
        }

        millivolts = (response[3] << 8) | response[4];
        return millivolts > 0;
    }

    private static int EstimateHyperXPercent(int millivolts)
    {
        double result;
        if (millivolts <= 3648)
        {
            result = 0.00125 * millivolts;
        }
        else if (millivolts > 3975)
        {
            result = 100.0;
        }
        else
        {
            double v = millivolts;
            result = 0.00000002547505 * Math.Pow(v, 4)
                     - 0.0003900299 * Math.Pow(v, 3)
                     + 2.238321 * v * v
                     - 5706.256 * v
                     + 5452299.0;
        }

        return (int)Math.Clamp(Math.Round(result), 0, 100);
    }

    /// <summary>
    /// LEOBOG keyboards (3554:FA09/FA0A, shared with AULA): query 13 CA 01,
    /// reply 13 CA with percent at byte 6 and charging at byte 7.
    /// </summary>
    private static BatteryProbeResult? TryReadLeobogKeyboard(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     GetUsagePage(device) >= 0xFF00))
        {
            var outLen = SafeReportLength(device, Reports.Output);
            var inLen = SafeReportLength(device, Reports.Input);
            var txLen = outLen is >= 20 and <= 32 ? outLen : 20;
            var rxLen = inLen is >= 20 and <= 32 ? inLen : 20;
            if (rxLen < 8) continue;

            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, rxLen, cancellationToken);

            var request = new byte[txLen];
            request[0] = 0x13;
            request[1] = 0xCA;
            request[2] = 0x01;
            if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
            {
                continue;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = hid.ReadAsync(
                        rxLen, TimeSpan.FromMilliseconds(350), cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseLeobogKeyboard(response, out var percent, out var charging))
                {
                    continue;
                }

                var stableId = string.IsNullOrWhiteSpace(group.Serial)
                    ? $"leobog-kb:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                    : $"leobog-kb:{group.Serial}";
                Logger.Info($"2.4G：LEOBOG {group.Name} = {percent}%" +
                            $"{(charging ? "（充电中）" : string.Empty)}");
                return new BatteryProbeResult(
                    percent, charging, charging && percent >= 100,
                    DeviceTransport.Wireless24G, stableId);
            }
        }

        return null;
    }

    private static bool TryParseLeobogKeyboard(
        byte[]? response, out int percent, out bool charging)
    {
        percent = 0;
        charging = false;
        if (response == null || response.Length < 8) return false;
        if (response[0] != 0x13 || response[1] != 0xCA) return false;

        var level = response[6];
        if (level > 100) return false;
        if (response[7] > 1) return false;

        percent = level;
        charging = response[7] == 1;
        return true;
    }

    /// <summary>
    /// Flydigi controllers (VID 0x37D7) answer 00 5A A5 01 02 03; the reply
    /// echoes 5A A5, then the 01 02 03 sequence and a 0-15 level nibble.
    /// </summary>
    private static BatteryProbeResult? TryReadFlydigi(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     GetUsagePage(device) >= 0xFF00))
        {
            var outLen = SafeReportLength(device, Reports.Output);
            var inLen = SafeReportLength(device, Reports.Input);
            if (outLen < 33 || inLen < 33) continue;
            var txLen = outLen <= 48 ? outLen : 33;
            var rxLen = inLen <= 48 ? inLen : 33;

            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, rxLen, cancellationToken);

            var request = new byte[txLen];
            request[1] = 0x5A;
            request[2] = 0xA5;
            request[3] = 0x01;
            request[4] = 0x02;
            request[5] = 0x03;
            if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
            {
                continue;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = hid.ReadAsync(
                        rxLen, TimeSpan.FromMilliseconds(350), cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseFlydigi(response, out var percent)) continue;

                var stableId = string.IsNullOrWhiteSpace(group.Serial)
                    ? $"flydigi:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                    : $"flydigi:{group.Serial}";
                Logger.Info($"2.4G：Flydigi {group.Name} = {percent}%（档位估算）");
                return new BatteryProbeResult(
                    percent, false, percent >= 100, DeviceTransport.Wireless24G,
                    stableId, "Flydigi 手柄", Estimated: true);
            }
        }

        return null;
    }

    private static bool TryParseFlydigi(byte[]? response, out int percent)
    {
        percent = 0;
        if (response == null || response.Length < 8) return false;
        if (response[1] != 0x5A || response[2] != 0xA5) return false;

        for (var index = 3; index + 3 < response.Length; index++)
        {
            if (response[index] != 0x01 ||
                response[index + 1] != 0x02 ||
                response[index + 2] != 0x03)
            {
                continue;
            }

            var raw = response[index + 3];
            if ((raw & 0xF0) != 0) return false;
            percent = (raw & 0x0F) * 100 / 15;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 2.4G headset dongles on 0xFF90/0x0001 (MCHOSE V9 Pro and similar):
    /// query 55 65 01, reply 55 65 with percent at byte 2. No charging flag.
    /// Only sent to groups whose product name looks like a headset.
    /// </summary>
    private static BatteryProbeResult? TryReadVend90(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     GetUsagePage(device) == 0xFF90 &&
                     GetUsageId(device) == 0x0001))
        {
            var outLen = SafeReportLength(device, Reports.Output);
            var inLen = SafeReportLength(device, Reports.Input);
            if (outLen < 8 || inLen < 4) continue;
            var txLen = outLen <= 64 ? outLen : 64;
            var rxLen = inLen <= 64 ? inLen : 64;

            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, rxLen, cancellationToken);

            var request = new byte[txLen];
            request[0] = 0x55;
            request[1] = 0x65;
            request[2] = 0x01;
            if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
            {
                continue;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = hid.ReadAsync(
                        rxLen, TimeSpan.FromMilliseconds(250), cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseVend90(response, out var percent)) continue;

                var stableId = string.IsNullOrWhiteSpace(group.Serial)
                    ? $"vend90:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                    : $"vend90:{group.Serial}";
                Logger.Info($"2.4G：耳机 {group.Name} = {percent}%（0xFF90 厂商通道）");
                return new BatteryProbeResult(
                    percent, false, false, DeviceTransport.Wireless24G,
                    stableId, "2.4G 耳机");
            }
        }

        return null;
    }

    private static bool TryParseVend90(byte[]? response, out int percent)
    {
        percent = 0;
        if (response == null || response.Length < 4) return false;
        if (response[0] != 0x55 || response[1] != 0x65) return false;

        var level = response[2];
        if (level > 100) return false;

        percent = level;
        return true;
    }

    /// <summary>
    /// YJX-CHIP 2.4G receivers (A8A5 / A8A4) expose a 65-byte vendor command
    /// channel on usage page 0xFF01 (usage 0x0010). The read frame is
    /// 00 55 30 A5 0B 00 01 01 01, and command 0x30 returns battery state:
    /// reply AA 30 A5 ... with the level at index 9 and a non-zero USB-power
    /// flag at index 10. The layout is documented publicly by the
    /// g5moused project for the EWEADN G5 that uses the same chip; only the
    /// protocol facts are used here. AULA SC311 uses the same receiver.
    /// </summary>
    private static BatteryProbeResult? TryReadYjxMouse(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     GetUsagePage(device) == 0xFF01 &&
                     SafeReportLength(device, Reports.Input) >= 65 &&
                     SafeReportLength(device, Reports.Output) >= 65))
        {
            var inputLength = SafeReportLength(device, Reports.Input);
            using var hid = new HidNativeDevice(device.DevicePath);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DrainInput(hid, inputLength, cancellationToken);

                var request = new byte[65];
                request[0] = 0x00; // report id
                request[1] = 0x55;
                request[2] = 0x30; // battery query
                request[3] = 0xA5;
                request[4] = 0x0B;
                request[6] = 0x01;
                request[7] = 0x01;
                request[8] = 0x01;
                if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
                {
                    break;
                }

                for (var readAttempt = 0; readAttempt < 4; readAttempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = hid.ReadAsync(
                            inputLength,
                            attempt == 0 ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromMilliseconds(250),
                            cancellationToken)
                        .GetAwaiter().GetResult();
                    if (!TryParseYjxBattery(response, out var percent, out var charging))
                    {
                        continue;
                    }

                    var full = charging && percent >= 100;
                    var stableId = string.IsNullOrWhiteSpace(group.Serial)
                        ? $"yjx:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                        : $"yjx:{group.Serial}";
                    Logger.Info($"2.4G：YJX {group.Name} = {percent}%" +
                                $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                    return new BatteryProbeResult(
                        percent,
                        charging,
                        full,
                        group.VendorId == 0xA8A4 ? DeviceTransport.Usb : DeviceTransport.Wireless24G,
                        stableId,
                        "2.4G 无线鼠标");
                }

                Thread.Sleep(150);
            }
        }

        return null;
    }

    private static bool TryParseYjxBattery(
        byte[]? response, out int percent, out bool charging)
    {
        percent = 0;
        charging = false;
        if (response == null || response.Length < 11) return false;
        if (response[1] != 0xAA || response[2] != 0x30 || response[3] != 0xA5) return false;

        // Byte 9 (after the report id) is the level; byte 10 is non-zero
        // while the mouse is running on USB power. Do not treat bit 7 of the
        // level as a charge flag: at 100% that is the same bit.
        var level = response[9];
        if (level > 100) return false;

        percent = level;
        charging = response[10] != 0;
        return true;
    }

    /// <summary>
    /// Rapoo VT / MT receivers expose a 32-byte command channel on
    /// 0xFF00/0x000E (not the 7-byte telemetry collection or the keyboard
    /// channel). TX `BA A5 AA 00`, reply `01 <state> <percent>`, where
    /// state 0x01 is discharging and 0x02 is charging. Responses can arrive
    /// as an interrupt report or only through HidD_GetInputReport.
    /// </summary>
    private static BatteryProbeResult? TryReadRapoo(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     GetUsagePage(device) == 0xFF00 &&
                     GetUsageId(device) == 0x000E &&
                     SafeReportLength(device, Reports.Input) >= 32 &&
                     SafeReportLength(device, Reports.Output) >= 32))
        {
            using var hid = new HidNativeDevice(device.DevicePath);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DrainInput(hid, 32, cancellationToken);

                var request = new byte[32];
                request[0] = 0xBA;
                request[1] = 0xA5;
                request[2] = 0xAA;
                request[3] = 0x00;
                if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
                {
                    break;
                }

                for (var readAttempt = 0; readAttempt < 5; readAttempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    byte[]? response = hid.ReadAsync(
                        32, TimeSpan.FromMilliseconds(250), cancellationToken)
                        .GetAwaiter().GetResult();

                    if (response is not { Length: >= 3 } || response[0] != 0x01)
                    {
                        var snapshot = new byte[32];
                        response = hid.GetInputReport(snapshot) ? snapshot : null;
                    }

                    if (response is not { Length: >= 3 }) continue;

                    // Busy replies are a bare 0x02: poll again without
                    // re-sending the command.
                    if (response[0] == 0x02 ||
                        (response[0] == 0x00 && response.Length > 1 && response[1] == 0x02))
                    {
                        Thread.Sleep(80);
                        continue;
                    }

                    // Some receivers include a report id in front of the
                    // documented 01 <state> <percent> payload.
                    var offset = response[0] == 0x01
                        ? 0
                        : response[0] == 0x00 && response[1] == 0x01 ? 1 : -1;
                    if (offset < 0 || offset + 2 >= response.Length) continue;
                    if (response[offset] != 0x01) continue;
                    var state = response[offset + 1];
                    var percent = response[offset + 2];
                    if (state == 0x7F || percent > 100) continue;

                    var charging = state == 0x02;
                    var full = charging && percent >= 100;
                    var stableId = string.IsNullOrWhiteSpace(group.Serial)
                        ? $"rapoo:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                        : $"rapoo:{group.Serial}";
                    Logger.Info($"2.4G：Rapoo {group.Name} = {percent}%" +
                                $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                    return new BatteryProbeResult(
                        percent, charging, full, DeviceTransport.Wireless24G, stableId,
                        "Rapoo 无线鼠标");
                }

                Thread.Sleep(120);
            }
        }

        return null;
    }

    /// <summary>
    /// AULA SC580 / EWEADN H2 family (089D:062F) uses 33-byte CompX frames:
    /// [0] report id 0, [1] command, [3] flag 0x01, [32] checksum of bytes
    /// 5..31. Command 0x30 returns device info: [13] charge state
    /// (0 battery / 1 charging / 2 full), [14] percent, [15] online flag.
    /// </summary>
    private static BatteryProbeResult? TryReadAulaSc580(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     GetUsagePage(device) == 0xFF02 &&
                     GetUsageId(device) == 0x0000 &&
                     SafeReportLength(device, Reports.Input) >= 33 &&
                     SafeReportLength(device, Reports.Output) >= 33))
        {
            using var hid = new HidNativeDevice(device.DevicePath);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DrainInput(hid, 33, cancellationToken);

                var request = new byte[33];
                request[1] = 0x30; // get device info
                request[3] = 0x01;
                request[32] = ChecksumDataRegion(request);
                if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
                {
                    break;
                }

                for (var readAttempt = 0; readAttempt < 4; readAttempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = hid.ReadAsync(
                            33,
                            attempt == 0 ? TimeSpan.FromMilliseconds(450) : TimeSpan.FromMilliseconds(220),
                            cancellationToken)
                        .GetAwaiter().GetResult();
                    if (response is not { Length: >= 16 } ||
                        response[1] != 0x30 ||
                        response[15] == 0)
                    {
                        continue;
                    }

                    var state = response[13];
                    var percent = response[14];
                    if (state > 2 || percent > 100) continue;

                    var charging = state is 1 or 2;
                    var full = state == 2;
                    var stableId = string.IsNullOrWhiteSpace(group.Serial)
                        ? $"aula:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                        : $"aula:{group.Serial}";
                    Logger.Info($"2.4G：AULA {group.Name} = {percent}%" +
                                $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                    return new BatteryProbeResult(
                        percent, charging, full, DeviceTransport.Wireless24G, stableId,
                        "AULA 无线鼠标");
                }

                Thread.Sleep(150);
            }
        }

        return null;
    }

    private static byte ChecksumDataRegion(byte[] frame)
    {
        var sum = 0;
        for (var index = 5; index < frame.Length - 1; index++) sum += frame[index];
        return (byte)(sum & 0xFF);
    }

    /// <summary>
    /// LEOBOG GM5 Pro / EWEADN X23 Pro receivers push a 32-byte status frame
    /// on 0x000A/0x0000 about 6-7 times per second while the mouse is awake:
    /// [1] online flag, [4] battery percent. There is no trustworthy charging
    /// bit, so charging is never claimed.
    /// </summary>
    private static BatteryProbeResult? TryReadLeobogGm5(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     GetUsagePage(device) == 0x000A &&
                     GetUsageId(device) == 0x0000 &&
                     SafeReportLength(device, Reports.Input) >= 10))
        {
            var inputLength = SafeReportLength(device, Reports.Input);
            using var hid = new HidNativeDevice(device.DevicePath);
            DrainInput(hid, inputLength, cancellationToken);

            for (var readAttempt = 0; readAttempt < 3; readAttempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frame = hid.ReadAsync(
                        inputLength, TimeSpan.FromMilliseconds(700), cancellationToken)
                    .GetAwaiter().GetResult();
                if (frame is not { Length: >= 5 } || frame[0] != 0x04) continue;
                if (frame[1] != 0x01) continue; // offline / asleep

                var percent = frame[4];
                if (percent > 100) continue;

                var stableId = string.IsNullOrWhiteSpace(group.Serial)
                    ? $"leobog:{group.ProductId:X4}:{NormalizeName(group.Name)}"
                    : $"leobog:{group.Serial}";
                Logger.Info($"2.4G：LEOBOG {group.Name} = {percent}%（被动状态帧）");
                return new BatteryProbeResult(
                    percent, false, false, DeviceTransport.Wireless24G, stableId,
                    "2.4G 无线鼠标");
            }
        }

        return null;
    }

    /// <summary>
    /// Jingzao JZ M5 (362D:D107) uses the Keychron/Wukong 8k framing on
    /// 0xFFC1/0x0001. Write report 0xB3 with payload [0]=0x06, read 0xB4 /
    /// 0xB6; payload byte 19 (buffer[20]) has the percent in bits 0..6 and
    /// the charging bit in bit 7. The full 64-byte report must be written.
    /// </summary>
    private static BatteryProbeResult? TryReadJzM5(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     GetUsagePage(device) == 0xFFC1 &&
                     GetUsageId(device) == 0x0001 &&
                     SafeReportLength(device, Reports.Input) >= 64 &&
                     SafeReportLength(device, Reports.Output) >= 64))
        {
            using var hid = new HidNativeDevice(device.DevicePath);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DrainInput(hid, 64, cancellationToken);

                var request = new byte[64];
                request[0] = 0xB3;
                request[1] = 0x06; // base info
                if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
                {
                    break;
                }

                for (var readAttempt = 0; readAttempt < 4; readAttempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = hid.ReadAsync(
                            64,
                            attempt == 0 ? TimeSpan.FromMilliseconds(600) : TimeSpan.FromMilliseconds(250),
                            cancellationToken)
                        .GetAwaiter().GetResult();
                    if (response is not { Length: >= 21 }) continue;
                    if (response[0] is not (0xB4 or 0xB6) || response[1] != 0x06) continue;

                    var raw = response[20];
                    var percent = raw & 0x7F;
                    if (percent > 100) continue;

                    var charging = (raw & 0x80) != 0;
                    var full = charging && percent >= 100;
                    var stableId = string.IsNullOrWhiteSpace(group.Serial)
                        ? $"jzm5:{NormalizeName(group.Name)}"
                        : $"jzm5:{group.Serial}";
                    Logger.Info($"2.4G：京造 {group.Name} = {percent}%" +
                                $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                    return new BatteryProbeResult(
                        percent, charging, full, DeviceTransport.Wireless24G, stableId,
                        "京造 JZ M5");
                }

                Thread.Sleep(150);
            }
        }

        return null;
    }

    /// <summary>
    /// MCHOSE L7-family mice use HID feature report 0x11. The payload is
    /// inverted byte-for-byte (padding included), and 0x11/0x06 returns
    /// identity plus battery at logical byte 9 and charge status at byte 10.
    /// The first reply after idle may be all zero, so retry; the G3 family is
    /// intentionally excluded because it speaks a different protocol.
    /// </summary>
    private static BatteryProbeResult? TryReadMchose(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(device =>
                     SafeReportLength(device, Reports.Feature) >= 21))
        {
            using var hid = new HidNativeDevice(device.DevicePath);
            if (!hid.OpenFeature()) continue;

            for (var attempt = 0; attempt < 4; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var request = new byte[21];
                Array.Fill(request, (byte)0xFF);
                request[0] = 0x11;
                request[1] = 0x06 ^ 0xFF;
                if (!hid.SetFeature(request))
                {
                    Thread.Sleep(40);
                    continue;
                }

                Thread.Sleep(20);
                var response = new byte[21];
                response[0] = 0x11;
                if (!hid.GetFeature(response) ||
                    response.Length < 13 ||
                    response[0] != 0x11 ||
                    (response[1] ^ 0xFF) != 0x06)
                {
                    Thread.Sleep(30 * (attempt + 1));
                    continue;
                }

                var payload = new byte[response.Length - 2];
                for (var index = 0; index < payload.Length; index++)
                {
                    payload[index] = (byte)(response[index + 2] ^ 0xFF);
                }

                if (payload.All(value => value == 0))
                {
                    // The mouse returns a well-formed but empty identity
                    // shortly after waking.
                    Thread.Sleep(120);
                    continue;
                }

                var vid = payload[0] | (payload[1] << 8);
                var pid = payload[2] | (payload[3] << 8);
                var flags = payload[8];
                var battery = payload[9];
                var charge = payload[10];
                var connectMode = flags & 0x07;
                var connected = (flags & 0x08) != 0;

                if (vid is not (0x5253 or 0x3837) || battery > 100) continue;
                if (connectMode == 1 && !connected)
                {
                    Logger.Info($"2.4G：MCHOSE 接收器没有活动鼠标（VID 0x{vid:X4} PID 0x{pid:X4}）");
                    return null;
                }

                var charging = charge != 0;
                var full = charging && battery >= 100;
                Logger.Info($"2.4G：MCHOSE {group.Name} = {battery}% (VID 0x{vid:X4} PID 0x{pid:X4})" +
                            $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                return new BatteryProbeResult(battery, charging, full);
            }
        }

        return null;
    }

    /// <summary>
    /// ATK keyboards expose an Evision-style vendor command discovered by the
    /// FerrisPulse ATK V75X work: Report 4, a non-zero 16-bit sequence, command
    /// 0x1A; the reply must echo the sequence and carries percent at byte 8 and
    /// the charging flag at byte 9. The Z87 is queried with the same frame as a
    /// probe before falling back to its older 0x87 command.
    /// </summary>
    private static BatteryProbeResult? TryReadAtkKeyboard(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in PreferUsagePage(group.Devices.Where(Is64ByteInterface), 0xFF05))
        {
            using var hid = new HidNativeDevice(device.DevicePath);

            // Drop a queued input report from an earlier poll.
            _ = hid.ReadAsync(64, TimeSpan.FromMilliseconds(40), cancellationToken).GetAwaiter().GetResult();

            var code = NextAtkRequestCode();
            var request = new byte[64];
            request[0] = 0x04;
            request[1] = (byte)code;
            request[2] = (byte)(code >> 8);
            request[3] = 0x1A;
            if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult()) continue;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var timeout = attempt == 0
                    ? TimeSpan.FromMilliseconds(700)
                    : TimeSpan.FromMilliseconds(220);
                var response = hid.ReadAsync(64, timeout, cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseAtkEvision(response, code, out var percent, out var charging)) continue;

                Logger.Info($"2.4G：ATK Evision {group.Name} = {percent}%" +
                            $"{(charging ? "（充电中）" : string.Empty)}");
                return new BatteryProbeResult(percent, charging, charging && percent >= 100);
            }
        }

        // Older ATK Z87 dongles only answered the BYKB 0x87 query.
        return TryReadAtkLegacyZ87(group, cancellationToken);
    }

    private static BatteryProbeResult? TryReadAtkLegacyZ87(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in PreferUsagePage(group.Devices.Where(Is64ByteInterface), 0xFF05))
        {
            using var hid = new HidNativeDevice(device.DevicePath);

            _ = hid.ReadAsync(64, TimeSpan.FromMilliseconds(40), cancellationToken).GetAwaiter().GetResult();

            var request = new byte[64];
            request[0] = 0x04;
            request[1] = 0x87; // BYKB/ATK battery query observed on the Z87 dongle
            if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult()) continue;

            for (var attempt = 0; attempt < 6; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var timeout = attempt == 0 ? TimeSpan.FromMilliseconds(1600) : TimeSpan.FromMilliseconds(250);
                var response = hid.ReadAsync(64, timeout, cancellationToken)
                    .GetAwaiter().GetResult();
                if (response == null || response.Length < 4) continue;
                if (response[0] != 0x04 || response[1] != 0x87) continue;

                var raw = response[3];
                if (raw == 0)
                {
                    // The legacy Z87 query answers 0x00 while the keyboard is
                    // asleep; that must not be reported as an empty battery.
                    Logger.Info("2.4G：ATK Z87 legacy 返回 0x00，视为休眠/无读数");
                    continue;
                }

                var percent = raw <= 100
                    ? raw
                    : (int)Math.Round(raw / 255d * 100d, MidpointRounding.AwayFromZero);
                percent = Math.Clamp(percent, 0, 100);
                Logger.Info($"2.4G：ATK Z87 原始电量 0x{raw:X2} -> {percent}%");
                return new BatteryProbeResult(percent, false, false);
            }
        }

        return null;
    }

    private static bool TryParseAtkEvision(
        byte[]? response, ushort requestCode, out int percent, out bool charging)
    {
        percent = 0;
        charging = false;
        if (response == null || response.Length < 10 || response[0] != 0x04) return false;
        if (response[1] != (byte)requestCode ||
            response[2] != (byte)(requestCode >> 8) ||
            response[3] != 0x1A) return false;

        var raw = response[8];
        var chargingFlag = response[9];
        if (raw > 100 || chargingFlag > 1) return false;

        percent = raw;
        charging = chargingFlag == 1;
        Logger.Info($"2.4G：ATK Evision 原始 {raw}%，充电标志 0x{chargingFlag:X2}");
        return true;
    }

    private static ushort NextAtkRequestCode()
    {
        var value = Interlocked.Increment(ref _atkRequestCode);
        var code = (ushort)(value & 0xFFFF);
        return code == 0 ? (ushort)1 : code;
    }

    private static BatteryProbeResult? TryReadCompxMouse(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(Is64ByteInterface))
        {
            using var hid = new HidNativeDevice(device.DevicePath);

            // Nordic 54L15: 64-byte report id 8, sub-index 7 = battery.
            var request54 = new byte[64];
            request54[0] = 0x08;
            request54[1] = 0x7D;
            request54[2] = 0x72;
            request54[3] = 0x02;
            request54[5] = 0x01;
            request54[6] = 0x07;
            request54[7] = 0x01;
            if (hid.WriteAsync(request54, cancellationToken).GetAwaiter().GetResult())
            {
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = hid.ReadAsync(64, TimeSpan.FromMilliseconds(180), cancellationToken)
                        .GetAwaiter().GetResult();
                    if (response == null || response.Length < 10) continue;
                    if (response[1] != 0x72 || response[5] != 0x07 || response[2] != 0x00) continue;
                    var percent = response[7];
                    if (percent <= 100)
                    {
                        Logger.Info($"2.4G：ATK/VXE 鼠标 {group.Name} = {percent}% (Nordic 54)");
                        return new BatteryProbeResult(percent, false, false);
                    }
                }
            }
        }

        foreach (var device in group.Devices.Where(device =>
                     SafeReportLength(device, Reports.Input) >= 17 &&
                     SafeReportLength(device, Reports.Output) >= 17))
        {
            using var hid = new HidNativeDevice(device.DevicePath);

            // COMPX (also used by several ATK/VXE Nordic mice): 17-byte
            // output report id 8, sub-command 4, checksum at byte 16.
            var request = new byte[17];
            request[0] = 0x08;
            request[1] = 0x04;
            request[16] = 0x49;
            if (hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult())
            {
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = hid.ReadAsync(17, TimeSpan.FromMilliseconds(180), cancellationToken)
                        .GetAwaiter().GetResult();
                    if (!TryParseCompx(response, out var percent, out var charging, out var full)) continue;

                    Logger.Info($"2.4G：COMPX 鼠标 {group.Name} = {percent}%" +
                                $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                    return new BatteryProbeResult(percent, charging, full);
                }
            }

            // Some receivers expose the same command only as a feature report.
            if (hid.OpenFeature() && hid.SetFeature(request))
            {
                var response = new byte[18];
                if (hid.GetFeature(response) &&
                    TryParseCompx(response, out var percent, out var charging, out var full))
                {
                    Logger.Info($"2.4G：COMPX 鼠标 {group.Name} = {percent}% (Feature)");
                    return new BatteryProbeResult(percent, charging, full);
                }
            }
        }

        return null;
    }

    private static bool TryParseCompx(
        byte[]? response, out int percent, out bool charging, out bool full)
    {
        percent = 0;
        charging = false;
        full = false;
        if (response == null) return false;

        var data = response.Length > 0 && response[0] == 0x08
            ? response.AsSpan(1)
            : response.AsSpan();
        if (data.Length < 7 || data[0] != 0x04 || data[1] == 0xFF) return false;

        var raw = data[5];
        if (raw > 100) return false;

        var flags = data[6];
        full = (flags & 2) != 0;
        charging = !full && (flags & 1) != 0;
        percent = full ? 100 : raw;
        return true;
    }

    /// <summary>
    /// HECHI is the second ATK/VXE mouse protocol used by atktool. Report id 11,
    /// 63-byte command, battery at normalized byte 17 and charge flags at byte
    /// 16. It is tried only when the COMPX/Nordic probes did not answer.
    /// </summary>
    private static BatteryProbeResult? TryReadHechiMouse(
        HidGroup group, CancellationToken cancellationToken)
    {
        foreach (var device in group.Devices.Where(Is64ByteInterface))
        {
            using var hid = new HidNativeDevice(device.DevicePath);

            var request = new byte[64];
            request[0] = 0x0B;
            request[1] = 0x13;

            // Fast path: HECHI devices expose a 65-byte feature report.
            if (hid.OpenFeature() && hid.SetFeature(request))
            {
                var response = new byte[65];
                if (hid.GetFeature(response) &&
                    TryParseHechi(response, out var percent, out var charging, out var full))
                {
                    Logger.Info($"2.4G：HECHI 鼠标 {group.Name} = {percent}% (Feature)");
                    return new BatteryProbeResult(percent, charging, full);
                }
            }

            _ = hid.ReadAsync(64, TimeSpan.FromMilliseconds(40), cancellationToken)
                .GetAwaiter().GetResult();
            if (!hid.WriteAsync(request, cancellationToken).GetAwaiter().GetResult()) continue;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var timeout = attempt == 0
                    ? TimeSpan.FromMilliseconds(500)
                    : TimeSpan.FromMilliseconds(220);
                var response = hid.ReadAsync(65, timeout, cancellationToken)
                    .GetAwaiter().GetResult();
                if (!TryParseHechi(response, out var percent, out var charging, out var full)) continue;

                Logger.Info($"2.4G：HECHI 鼠标 {group.Name} = {percent}%" +
                            $"{(full ? "（已充满）" : charging ? "（充电中）" : string.Empty)}");
                return new BatteryProbeResult(percent, charging, full);
            }
        }

        return null;
    }

    private static bool TryParseHechi(
        byte[]? response, out int percent, out bool charging, out bool full)
    {
        percent = 0;
        charging = false;
        full = false;
        if (response == null) return false;

        var data = response.Length > 0 && response[0] == 0x0B
            ? response.AsSpan(1)
            : response.AsSpan();
        if (data.Length < 18 || data[0] != 0x13 || data[2] == 0xFF) return false;

        var raw = data[17];
        if (raw > 100) return false;

        var flags = data[16];
        full = (flags & 2) != 0;
        charging = !full && (flags & 1) != 0;
        percent = full ? 100 : raw;
        return true;
    }

    private static byte[] BuildRazerRequest(
        int transactionId,
        byte commandClass = 0x07,
        byte commandId = 0x80,
        byte dataSize = 0x02,
        byte[]? args = null)
    {
        var report = new byte[90];
        report[1] = (byte)transactionId;
        report[5] = dataSize;
        report[6] = commandClass;
        report[7] = commandId;
        if (args != null)
        {
            Array.Copy(args, 0, report, 8, Math.Min(args.Length, 80));
        }

        byte crc = 0;
        for (var index = 2; index < 88; index++) crc ^= report[index];
        report[88] = crc;

        var packet = new byte[91];
        packet[0] = 0x00;
        Array.Copy(report, 0, packet, 1, report.Length);
        return packet;
    }

    private static bool Is64ByteInterface(HidDevice device)
    {
        return SafeReportLength(device, Reports.Input) >= 64 &&
               SafeReportLength(device, Reports.Output) >= 64;
    }

    private static int SafeReportLength(HidDevice device, Reports kind)
    {
        try
        {
            return kind switch
            {
                Reports.Input => device.GetMaxInputReportLength(),
                Reports.Output => device.GetMaxOutputReportLength(),
                _ => device.GetMaxFeatureReportLength()
            };
        }
        catch
        {
            return 0;
        }
    }

    private static List<HidDevice> PreferUsagePage(
        IEnumerable<HidDevice> devices, ushort usagePage)
    {
        var all = devices.ToList();
        var typed = all.Where(device => GetUsagePage(device) == usagePage).ToList();
        return typed.Count > 0 ? typed : all;
    }

    /// <summary>
    /// Returns the first HID usage page declared by a collection. HidSharp
    /// packs a usage as (page &lt;&lt; 16) | id, so 0xFFF00040 becomes 0xFFF0.
    /// </summary>
    private static ushort GetUsagePage(HidDevice device)
    {
        try
        {
            foreach (var item in device.GetReportDescriptor().DeviceItems)
            {
                foreach (var usage in item.Usages.GetAllValues())
                {
                    var page = (ushort)(usage >> 16);
                    if (page != 0) return page;
                }

                foreach (var child in item.ChildItems)
                {
                    foreach (var usage in child.Usages.GetAllValues())
                    {
                        var page = (ushort)(usage >> 16);
                        if (page != 0) return page;
                    }
                }
            }
        }
        catch
        {
            // A malformed descriptor must not hide a usable vendor collection.
        }

        return 0;
    }

    private static ushort GetUsageId(HidDevice device)
    {
        try
        {
            foreach (var item in device.GetReportDescriptor().DeviceItems)
            {
                foreach (var usage in item.Usages.GetAllValues())
                {
                    if ((usage >> 16) != 0) return (ushort)(usage & 0xFFFF);
                }

                foreach (var child in item.ChildItems)
                {
                    foreach (var usage in child.Usages.GetAllValues())
                    {
                        if ((usage >> 16) != 0) return (ushort)(usage & 0xFFFF);
                    }
                }
            }
        }
        catch
        {
            // Treat an unreadable descriptor as "unknown usage".
        }

        return 0;
    }

    private enum Reports
    {
        Input,
        Output,
        Feature
    }

    private static bool IsLikelyWirelessRazer(HidGroup group)
    {
        var text = group.Name.ToLowerInvariant();
        return text.Contains("hyperspeed") || text.Contains("wireless") ||
               text.Contains("receiver") || text.Contains("dongle") ||
               text.Contains("blackshark") || text.Contains("barracuda") ||
               text.Contains("deathadder") || text.Contains("basilisk") ||
               text.Contains("viper") || text.Contains("naga") ||
               text.Contains("orochi") || text.Contains("cobra") ||
               text.Contains("mamba") || text.Contains("lancehead");
    }

    private static DeviceKind GuessKind(HidGroup group)
    {
        if (group.Name.Contains("Z87", StringComparison.OrdinalIgnoreCase)) return DeviceKind.Keyboard;
        if (HeadsetRegex.IsMatch(group.Name)) return DeviceKind.Headset;
        if (KeyboardRegex.IsMatch(group.Name)) return DeviceKind.Keyboard;
        if (MouseRegex.IsMatch(group.Name)) return DeviceKind.Mouse;
        if (group.VendorId is 0x373B or 0x3554) return DeviceKind.Mouse;
        return DeviceKind.Other;
    }

    private static bool IsAtkKeyboard(HidGroup group)
    {
        if (group.Name.Contains("Z87", StringComparison.OrdinalIgnoreCase) ||
            group.Name.Contains("V75", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return group.VendorId == 0x320F && GuessKind(group) == DeviceKind.Keyboard;
    }

    private static string BuildKey(HidGroup group) =>
        $"hid:{group.VendorId:X4}:{group.ProductId:X4}:{NormalizeName(group.Name)}";

    private static string DisplayName(string name)
    {
        var result = name.Trim();
        foreach (var suffix in new[] { " Dongle", " Receiver", " 2.4G Dongle", " 2.4G Receiver" })
        {
            if (result.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                result = result[..^suffix.Length].TrimEnd();
            }
        }
        return result;
    }

    private static string NormalizeName(string name)
    {
        var text = name.ToLowerInvariant();
        foreach (var word in new[] { "dongle", "receiver", "wireless", "2.4g", "bluetooth", "multi-mode", "三模" })
        {
            text = text.Replace(word, string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        return Regex.Replace(text, @"[^\p{L}\p{N}]+", string.Empty);
    }

    private static int KindOrder(DeviceKind kind) => kind switch
    {
        DeviceKind.Keyboard => 0,
        DeviceKind.Mouse => 1,
        DeviceKind.Gamepad => 2,
        DeviceKind.Headset => 3,
        DeviceKind.Other => 4,
        DeviceKind.Phone => 5,
        _ => 6
    };

    private static IReadOnlyList<DeviceReading> DemoReadings()
    {
        var now = DateTimeOffset.Now;
        return new[]
        {
            new DeviceReading
            {
                Key = "demo:hid:razer", Name = "Razer DeathAdder V2 X HyperSpeed",
                Address = "USB 1532:009C", Kind = DeviceKind.Mouse,
                Transport = DeviceTransport.Wireless24G, IsConnected = true,
                Battery = 18, IsCharging = true,
                Origin = BatteryOrigin.Current, ObservedAt = now
            },
            new DeviceReading
            {
                Key = "demo:hid:atkz87", Name = "ATK Z87",
                Address = "USB 373B:1012", Kind = DeviceKind.Keyboard,
                Transport = DeviceTransport.Wireless24G, IsConnected = true,
                Battery = 100, IsFull = true,
                Origin = BatteryOrigin.Current, ObservedAt = now
            }
        };
    }

    private sealed class HidGroup
    {
        public HidGroup(int vendorId, int productId, string name, string serial)
        {
            VendorId = vendorId;
            ProductId = productId;
            Name = name;
            Serial = serial;
        }

        public int VendorId { get; }
        public int ProductId { get; }
        public string Name { get; }
        public string Serial { get; }
        public List<HidDevice> Devices { get; } = new();
    }
}
