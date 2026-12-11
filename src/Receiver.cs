using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static class Receiver
{
    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }

    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr preparsed, [Out] byte[] caps);
    [DllImport("hid.dll")] private static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] data, int length);
    [DllImport("hid.dll")] private static extern bool HidD_GetFeature(SafeFileHandle handle, [In, Out] byte[] data, int length);
    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll")] private static extern bool HidD_GetProductString(SafeFileHandle handle, byte[] data, int length);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SetupDiGetClassDevs(ref Guid guid, string enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll")] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr device, ref Guid guid, int index, ref InterfaceData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref InterfaceData data, IntPtr detail, int size, out int required, IntPtr device);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] private static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);

    private static IEnumerable<string> Paths()
    {
        Guid guid;
        HidD_GetHidGuid(out guid);
        IntPtr set = SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, 18);
        if (set == new IntPtr(-1)) yield break;
        try
        {
            for (int i = 0; ; i++)
            {
                var data = new InterfaceData { Size = Marshal.SizeOf(typeof(InterfaceData)) };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data)) yield break;
                int length;
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out length, IntPtr.Zero);
                if (length < 8) continue;
                IntPtr detail = Marshal.AllocHGlobal(length);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref data, detail, length, out length, IntPtr.Zero))
                        yield return Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private sealed class Channel : IDisposable
    {
        internal readonly SafeFileHandle Handle;
        internal readonly FileStream Stream;
        internal readonly byte[] Buffer;
        internal Channel(string path, int size)
        {
            Buffer = new byte[size];
            Handle = CreateFile(path, 0xc0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
            if (!Handle.IsInvalid) Stream = new FileStream(Handle, FileAccess.ReadWrite, 1, true);
        }
        public void Dispose()
        {
            if (Stream != null) Stream.Dispose();
            Handle.Dispose();
        }
    }

    private static byte[] Exchange(Channel[] channels, Channel output, byte[] packet, Func<byte[], bool> match)
    {
        var write = output.Stream.WriteAsync(packet, 0, packet.Length);
        if (!write.Wait(500))
        {
            CancelIoEx(output.Handle, IntPtr.Zero);
            throw new IOException("HID write timeout");
        }

        var clock = Stopwatch.StartNew();
        var reads = channels.Select(channel => channel.Stream.ReadAsync(channel.Buffer, 0, channel.Buffer.Length)).ToArray();
        try
        {
            while (clock.ElapsedMilliseconds < 500)
            {
                int slot = Task.WaitAny(reads, Math.Max(1, 500 - (int)clock.ElapsedMilliseconds));
                if (slot < 0) break;
                var channel = channels[slot];
                if (reads[slot].Result == channel.Buffer.Length && match(channel.Buffer))
                    return (byte[])channel.Buffer.Clone();
                reads[slot] = channel.Stream.ReadAsync(channel.Buffer, 0, channel.Buffer.Length);
            }
        }
        finally
        {
            for (int i = 0; i < reads.Length; i++)
                if (!reads[i].IsCompleted) CancelIoEx(channels[i].Handle, IntPtr.Zero);
            try { Task.WaitAll(reads, 500); } catch (AggregateException) { }
        }
        return null;
    }

    private static byte[] Query(Channel[] channels, byte slot, byte feature, byte function, params byte[] payload)
    {
        var output = channels.Last();
        var packet = new byte[output.Buffer.Length];
        packet[0] = (byte)(packet.Length == 20 ? 0x11 : 0x10);
        packet[1] = slot;
        packet[2] = feature;
        packet[3] = (byte)(function | 0x0b);
        payload.CopyTo(packet, 4);
        var reply = Exchange(channels, output, packet, response => response[1] == slot &&
            ((response[2] == feature && response[3] == packet[3]) ||
             ((response[2] == 0xff || response[2] == 0x8f) && response[3] == feature && response[4] == packet[3])));
        return reply != null && reply[2] == feature ? reply : null;
    }

    private static byte[] BoltRegister(Channel[] channels, byte index, byte parameter)
    {
        var output = channels.First();
        if (output.Buffer.Length != 7) return null;
        var packet = new byte[] { 0x10, 0xff, 0x83, 0xb5, index, parameter, 0 };
        var reply = Exchange(channels, output, packet, response => response[1] == 0xff &&
            ((response[2] == 0x83 && response[3] == 0xb5 && response[4] == index) ||
             (response[2] == 0x8f && response[3] == 0x83 && response[4] == 0xb5)));
        return reply != null && reply[2] == 0x83 ? reply : null;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LeftX, LeftY, RightX, RightY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputBattery
    {
        public byte Type, Level;
    }

    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint index, out XInputState state);
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetBatteryInformation(uint index, byte deviceType, out XInputBattery battery);

    private static IEnumerable<Reading> ScanXInput()
    {
        for (uint index = 0; index < 4; index++)
        {
            XInputState state;
            if (XInputGetState(index, out state) != 0) continue;

            XInputBattery battery;
            string status = "电量不可用";
            if (XInputGetBatteryInformation(index, 0, out battery) == 0 &&
                (battery.Type == 2 || battery.Type == 3))
            {
                switch (battery.Level)
                {
                    case 0: status = "极低"; break;
                    case 1: status = "低"; break;
                    case 2: status = "正常"; break;
                    case 3: status = "满"; break;
                }
            }

            yield return new Reading("xinput:" + index, "XInput 手柄 " + (index + 1),
                "XInput", "手柄", null, status);
        }
    }

    private static bool IsGameController(SafeFileHandle handle)
    {
        IntPtr preparsed;
        if (!HidD_GetPreparsedData(handle, out preparsed)) return false;
        try
        {
            var caps = new byte[64];
            if (HidP_GetCaps(preparsed, caps) != 0x00110000 || BitConverter.ToUInt16(caps, 2) != 1)
                return false;

            ushort usage = BitConverter.ToUInt16(caps, 0);
            return usage == 4 || usage == 5; // Generic Desktop joystick or game pad.
        }
        finally { HidD_FreePreparsedData(preparsed); }
    }

    internal static IEnumerable<Reading> Scan()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Reading reading in ScanXInput()) yield return reading;
        var paths = Paths().ToArray();
        foreach (string path in paths)
        {
            string lower = path.ToLowerInvariant();
            if (lower.Contains("vid_046d&pid_c548") && lower.Contains("&mi_02&col02"))
            {
                string prefix = lower.Substring(0, lower.IndexOf("&col02")) + "&col01#";
                string shortPath = paths.FirstOrDefault(candidate => candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    DeviceStem(candidate) == DeviceStem(path));
                foreach (Reading reading in ReadBolt(path, shortPath)) yield return reading;
                continue;
            }
            if (lower.Contains("vid_260d&pid_0037&mi_03"))
            {
                yield return new Reading(path, "达尔优无线键盘", "USB 接收器", "键盘", ReadDareu(path), "电量不可用");
                continue;
            }
            if (lower.Contains("bthenum") || lower.Contains("bthle")) continue;
            using (var handle = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid) continue;
                byte[] data = new byte[256];
                string name = HidD_GetProductString(handle, data, data.Length)
                    ? System.Text.Encoding.Unicode.GetString(data).TrimEnd('\0')
                    : null;

                // XUSB also exposes a legacy HID interface, identified by IG_.
                if (lower.Contains("&ig_")) continue;
                if (IsGameController(handle))
                {
                    yield return new Reading(path, string.IsNullOrWhiteSpace(name) ? "HID 游戏手柄" : name,
                        "USB HID", "手柄", null, "电量不可用");
                    continue;
                }

                if (string.IsNullOrEmpty(name)) continue;
                if ((name.IndexOf("dareu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     name.IndexOf("a98", StringComparison.OrdinalIgnoreCase) >= 0) && seen.Add(name))
                    yield return new Reading("usb:" + name, name, "USB 接收器", "键盘", null, "电量不可用");
            }
        }
    }

    private static int? ReadDareu(string path)
    {
        using (var handle = CreateFile(path, 0xc0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            IntPtr preparsed;
            if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out preparsed)) return null;
            try
            {
                var caps = new byte[64];
                if (HidP_GetCaps(preparsed, caps) != 0x00110000 || BitConverter.ToUInt16(caps, 0) != 1 ||
                    BitConverter.ToUInt16(caps, 2) != 12 || BitConverter.ToUInt16(caps, 8) != 65) return null;
            }
            finally { HidD_FreePreparsedData(preparsed); }

            for (int attempt = 0; attempt < 4; attempt++)
            {
                var report = new byte[65];
                // Unnumbered HS/TG feature report, first paired slot, power class, get battery status.
                report[1] = 0x10;
                report[2] = 3;
                report[3] = 7;
                report[4] = 0x80;
                if (!HidD_SetFeature(handle, report, report.Length))
                {
                    System.Threading.Thread.Sleep(65);
                    continue;
                }
                System.Threading.Thread.Sleep(65);
                Array.Clear(report, 0, report.Length);
                if (!HidD_GetFeature(handle, report, report.Length)) continue;
                if (report[0] != 0 || report[1] != 0x12 || report[3] != 7 || report[4] != 0x80) continue;
                int level = report[8];
                int max = report[9];
                if (max == 0 && level >= 1 && level <= 100) max = 100;
                if (max > 0 && max <= 100 && level <= max)
                    return (int)Math.Round(level * 100.0 / max);
            }
        }
        return null;
    }

    private static string DeviceStem(string path)
    {
        string instance = path.Split('#')[2];
        return instance.Substring(0, instance.LastIndexOf('&')).ToLowerInvariant();
    }

    private static List<Reading> ReadBolt(string path, string shortPath)
    {
        var readings = new List<Reading>();
        try
        {
            using (var longChannel = new Channel(path, 20))
            using (var shortChannel = shortPath == null ? null : new Channel(shortPath, 7))
            {
                var channels = new[] { shortChannel, longChannel }.Where(c => c != null && c.Stream != null).ToArray();
                if (longChannel.Stream == null || channels.Length == 0)
                {
                    readings.Add(new Reading(path, "Logi Bolt", "USB 接收器", "设备", null, "电量不可用"));
                    return readings;
                }

                for (byte slot = 1; slot <= 6; slot++)
                {
                    byte[] pair = BoltRegister(channels, (byte)(0x50 + slot), 0);
                    if (pair == null && shortChannel != null && shortChannel.Stream != null) continue;
                    byte[] nameReply = BoltRegister(channels, (byte)(0x60 + slot), 1);
                    string name = nameReply != null && nameReply.Length > 7 && nameReply[6] > 0
                        ? System.Text.Encoding.UTF8.GetString(nameReply, 7, Math.Min(nameReply[6], nameReply.Length - 7))
                        : "Logi Bolt · 设备 " + slot;
                    int kind = pair == null ? 0 : pair[5] & 15;
                    string id = path + ":" + slot;
                    string kindName = kind == 1 ? "键盘" : kind == 2 ? "鼠标" : "设备";
                    name = name.TrimEnd('\0');
                    Reading reading = ReadBoltBattery(channels, slot, id, name, kindName);
                    if (!reading.Valid && pair != null)
                    {
                        System.Threading.Thread.Sleep(250);
                        reading = ReadBoltBattery(channels, slot, id, name, kindName);
                    }
                    if (pair != null || reading.Valid) readings.Add(reading);
                }
            }
        }
        catch (IOException) { }
        catch (AggregateException) { }
        catch (UnauthorizedAccessException) { }
        if (readings.Count == 0)
            readings.Add(new Reading(path, "Logi Bolt", "USB 接收器", "设备", null, "电量不可用"));
        return readings;
    }

    private static Reading ReadBoltBattery(Channel[] channels, byte slot, string id, string name, string kind)
    {
        int? percent = null;
        string status = "电量不可用";
        byte[] feature = Query(channels, slot, 0, 0, 0x10, 0x04);
        if (feature != null && feature[4] != 0)
        {
            byte[] caps = Query(channels, slot, feature[4], 0);
            byte[] battery = Query(channels, slot, feature[4], 0x10);
            if (caps != null && battery != null)
            {
                if ((caps[5] & 2) != 0 && battery[4] <= 100) percent = battery[4];
                else if ((battery[5] & 1) != 0) status = "极低";
                else if ((battery[5] & 2) != 0) status = "低";
                else if ((battery[5] & 4) != 0) status = "正常";
                else if ((battery[5] & 8) != 0) status = "满";
            }
        }
        return new Reading(id, name, "USB 接收器", kind, percent, status);
    }
}
