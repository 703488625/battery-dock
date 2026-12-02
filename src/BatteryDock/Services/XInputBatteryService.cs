using System.Runtime.InteropServices;
using BatteryDock.Models;

namespace BatteryDock.Services;

/// <summary>
/// Reads Xbox-compatible controllers through the Windows XInput API. This is
/// the path used by the Xbox Wireless Adapter and USB-connected controllers;
/// Bluetooth controllers are read through the BLE Battery Service instead.
/// </summary>
internal sealed class XInputBatteryService
{
    private const uint ErrorSuccess = 0;
    private const byte BatteryDeviceTypeGamepad = 0;
    private const byte BatteryDeviceTypeHeadset = 1;
    private const int SlotCount = 4;

    private readonly bool _demo;
    private bool _availabilityChecked;
    private bool _available;

    public XInputBatteryService(bool demo)
    {
        _demo = demo;
    }

    public IReadOnlyList<DeviceReading> Scan()
    {
        if (_demo || !EnsureAvailable()) return Array.Empty<DeviceReading>();

        var now = DateTimeOffset.Now;
        var states = new List<(int Slot, XInputBatteryType Type, XInputBatteryLevel Level, bool IsHeadset)>();

        for (var slot = 0; slot < SlotCount; slot++)
        {
            try
            {
                if (Native.XInputGetState((uint)slot, out _) != ErrorSuccess) continue;

                var gamepad = default(XInputBatteryInformation);
                var gamepadResult = Native.XInputGetBatteryInformation(
                    (uint)slot, BatteryDeviceTypeGamepad, ref gamepad);

                // The Xbox Wireless Headset occupies its own XInput slot and
                // only answers the headset query. A gamepad-only scan misses it.
                var headset = default(XInputBatteryInformation);
                var headsetResult = Native.XInputGetBatteryInformation(
                    (uint)slot, BatteryDeviceTypeHeadset, ref headset);

                // A controller can be connected before it has reported battery
                // data. Keep it visible as a waiting device instead of hiding it.
                var gamepadType = gamepadResult == ErrorSuccess
                    ? (XInputBatteryType)gamepad.BatteryType
                    : XInputBatteryType.Disconnected;
                var headsetType = headsetResult == ErrorSuccess
                    ? (XInputBatteryType)headset.BatteryType
                    : XInputBatteryType.Disconnected;

                // Only treat the slot as a headset when it has no usable
                // gamepad but reports a real battery. This avoids duplicating a
                // wired stereo headset plugged into a controller.
                var isHeadset = gamepadType == XInputBatteryType.Disconnected &&
                                headsetType is XInputBatteryType.Alkaline or XInputBatteryType.Nimh;

                var type = isHeadset ? headsetType : gamepadType;
                var level = isHeadset
                    ? (headsetResult == ErrorSuccess ? (XInputBatteryLevel)headset.BatteryLevel : XInputBatteryLevel.Empty)
                    : (gamepadResult == ErrorSuccess ? (XInputBatteryLevel)gamepad.BatteryLevel : XInputBatteryLevel.Empty);
                states.Add((slot, type, level, isHeadset));
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                Logger.Warn("XInput 不可用：" + ex.Message);
                _available = false;
                return Array.Empty<DeviceReading>();
            }
        }

        var gamepadCount = states.Count(state => !state.IsHeadset);
        var headsetCount = states.Count(state => state.IsHeadset);
        var gamepadIndex = 0;
        var headsetIndex = 0;

        var readings = new List<DeviceReading>(states.Count);
        foreach (var state in states)
        {
            string name;
            if (state.IsHeadset)
            {
                headsetIndex++;
                name = headsetCount == 1
                    ? "Xbox 无线耳机"
                    : $"Xbox 无线耳机 {headsetIndex}";
            }
            else
            {
                gamepadIndex++;
                name = gamepadCount == 1
                    ? "Xbox 手柄"
                    : $"Xbox 手柄 {gamepadIndex}";
            }

            readings.Add(CreateReading(
                state.Slot, state.Type, state.Level, name, now, state.IsHeadset));
        }

        if (readings.Count > 0)
        {
            Logger.Info("XInput 扫描：" + string.Join(" | ", readings.Select(reading =>
                $"{reading.Name}={(reading.Battery?.ToString() ?? "?")}%/{reading.Transport}/{(reading.IsWired ? "有线" : "无线")}")));
        }

        return readings;
    }

    private bool EnsureAvailable()
    {
        if (_availabilityChecked) return _available;
        _availabilityChecked = true;

        try
        {
            // Any return value proves that xinput1_4.dll loaded; the slot itself
            // does not need to have a controller connected.
            Native.XInputGetState(0, out _);
            _available = true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Logger.Warn("XInput 不可用，跳过 USB / 无线适配器手柄：" + ex.Message);
            _available = false;
        }

        return _available;
    }

    private static DeviceReading CreateReading(
        int slot,
        XInputBatteryType type,
        XInputBatteryLevel level,
        string name,
        DateTimeOffset now,
        bool isHeadset)
    {
        var isWired = type == XInputBatteryType.Wired;
        var battery = type is XInputBatteryType.Alkaline or XInputBatteryType.Nimh
            ? LevelToPercent(level)
            : null;
        var unavailableReason = type switch
        {
            XInputBatteryType.Wired => isHeadset
                ? "有线供电，无电池读数"
                : "USB 有线供电，无电池读数",
            XInputBatteryType.Disconnected => isHeadset
                ? "耳机尚未上报电量，戴上或按一下耳机"
                : "手柄尚未上报电量，按一下手柄",
            XInputBatteryType.Unknown => isHeadset ? "耳机暂未提供电量" : "手柄暂未提供电量",
            _ => string.Empty
        };

        return new DeviceReading
        {
            Key = $"xinput:{slot}",
            Name = name,
            Address = $"XInput 槽位 {slot + 1}",
            Kind = isHeadset ? DeviceKind.Headset : DeviceKind.Gamepad,
            Transport = isWired ? DeviceTransport.Usb : DeviceTransport.Wireless24G,
            IsConnected = true,
            Battery = battery,
            IsEstimated = battery.HasValue,
            IsWired = isWired,
            UnavailableReason = unavailableReason,
            Origin = battery.HasValue ? BatteryOrigin.Current : BatteryOrigin.None,
            ObservedAt = battery.HasValue ? now : null
        };
    }

    private static int? LevelToPercent(XInputBatteryLevel level) => level switch
    {
        XInputBatteryLevel.Empty => 10,
        XInputBatteryLevel.Low => 40,
        XInputBatteryLevel.Medium => 70,
        XInputBatteryLevel.Full => 100,
        _ => null
    };

    private enum XInputBatteryType : byte
    {
        Disconnected = 0,
        Wired = 1,
        Alkaline = 2,
        Nimh = 3,
        Unknown = 255
    }

    private enum XInputBatteryLevel : byte
    {
        Empty = 0,
        Low = 1,
        Medium = 2,
        Full = 3
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputBatteryInformation
    {
        public byte BatteryType;
        public byte BatteryLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    private static class Native
    {
        private const string Dll = "xinput1_4.dll";

        [DllImport(Dll, EntryPoint = "XInputGetState")]
        public static extern uint XInputGetState(uint dwUserIndex, out XInputState state);

        [DllImport(Dll, EntryPoint = "XInputGetBatteryInformation")]
        public static extern uint XInputGetBatteryInformation(
            uint dwUserIndex,
            byte devType,
            ref XInputBatteryInformation batteryInformation);
    }
}
