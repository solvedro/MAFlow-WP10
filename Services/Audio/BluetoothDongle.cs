using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace MAFlow.Services.Audio
{
    /// <summary>
    /// Switches the USB Bluetooth adapter (ASUS USB-BT500 / Realtek RTL8761B, or a Broadcom BCM20702A0) between Windows' own
    /// Bluetooth driver (BTHUSB) and the generic WinUSB driver, which lets MAFlow's LDAC engine drive it.
    /// Writes the adapter's device key under HKLM\SYSTEM\CurrentControlSet\Enum\USB, so it needs an
    /// interop-unlocked phone. The new driver loads the next time the adapter is plugged in.
    /// </summary>
    public static class BluetoothDongle
    {
        private const string BluetoothService = "BTHUSB";
        private const string WinUsbService = "WINUSB";
        private const string BluetoothClass = "{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}";
        private const string UsbDeviceClass = "{88BAE032-5A81-49F0-BC3D-A4FF138216D6}";
        // The interface GUID this adapter has on the PC, where LdacCast-Desktop drives it over WinUSB.
        private const string InterfaceGuid = "{03D8E127-01B1-4A98-9F22-AC8E41AA0CFD}";
        private const int RegSz = 1, RegMultiSz = 7;

        // regshim.dll ships only in the ARM package.
        [DllImport("regshim.dll", CharSet = CharSet.Unicode)]
        private static extern int ShimSetMachineValue(string subKey, string name, int type, byte[] data, int size);

        [DllImport("regshim.dll", CharSet = CharSet.Unicode)]
        private static extern int ShimEnumMachineValue(string subKey, int index, [Out] char[] name, ref int nameLength, out int type, [Out] byte[] data, ref int size);

        [DllImport("regshim.dll", CharSet = CharSet.Unicode)]
        private static extern int ShimEnumMachineSubKey(string subKey, int index, [Out] char[] name, ref int nameLength);

        public sealed class Entry
        {
            public string Name;      // the adapter's model, e.g. ASUS USB-BT500
            public string Key;       // registry path under HKLM
            public string Instance;  // serial number, e.g. 00E04C239987
            public string Service;
            public bool OnWinUsb => string.Equals(Service, WinUsbService, StringComparison.OrdinalIgnoreCase);
            public string DriverText => OnWinUsb ? "used for LDAC" : Service == BluetoothService ? "used by Windows Bluetooth" : Service ?? "no driver";
        }

        // The adapters the LDAC engine knows, by their USB IDs; Broadcom runs without a firmware file.
        private static readonly string[,] Adapters =
        {
            { "ASUS USB-BT500", @"SYSTEM\CurrentControlSet\Enum\USB\VID_0B05&PID_190E" },
            { "Broadcom BCM20702A0", @"SYSTEM\CurrentControlSet\Enum\USB\VID_0A5C&PID_21EC" },
        };

        /// <summary>Every time Windows has seen one of the adapters (one entry per adapter and serial number).</summary>
        /// <exception cref="Exception">The Windows error, when the registry can't be read.</exception>
        public static List<Entry> Find()
        {
            var list = new List<Entry>();
            for (int a = 0; a < Adapters.GetLength(0); a++) Find(Adapters[a, 0], Adapters[a, 1], list);
            return list;
        }

        private static void Find(string adapter, string root, List<Entry> list)
        {
            for (int index = 0; ; index++)
            {
                var name = new char[256];
                int length = name.Length;
                int code = ShimEnumMachineSubKey(root, index, name, ref length);
                if (code == 259) break;                       // no more subkeys
                if (code == 2 && index == 0) break;           // never plugged in
                if (code != 0) throw new Exception(ErrorText("read the adapter's settings", code));
                string instance = new string(name, 0, length);
                string key = root + "\\" + instance;
                list.Add(new Entry { Name = adapter, Key = key, Instance = instance, Service = ReadString(key, "Service") });
            }
        }

        /// <summary>Points the adapter at WinUSB (true) or back at Windows' Bluetooth driver (false).
        /// Returns null when written, otherwise what failed.</summary>
        public static string Switch(Entry entry, bool toWinUsb)
        {
            int code = WriteString(entry.Key, "Service", toWinUsb ? WinUsbService : BluetoothService);
            if (code != 0) return ErrorText("change the driver", code);
            code = WriteString(entry.Key, "ClassGUID", toWinUsb ? UsbDeviceClass : BluetoothClass);
            if (code != 0) return ErrorText("change the device class", code);
            if (toWinUsb)
            {
                byte[] multi = Encoding.Unicode.GetBytes(InterfaceGuid + "\0\0");
                code = ShimSetMachineValue(entry.Key + @"\Device Parameters", "DeviceInterfaceGUIDs", RegMultiSz, multi, multi.Length);
                if (code != 0) return ErrorText("set the WinUSB interface", code);
            }
            return null;
        }

        private static int WriteString(string key, string name, string value)
        {
            byte[] data = Encoding.Unicode.GetBytes(value + "\0");
            return ShimSetMachineValue(key, name, RegSz, data, data.Length);
        }

        private static string ReadString(string key, string wanted)
        {
            for (int index = 0; index < 100; index++)
            {
                var name = new char[256];
                var data = new byte[2048];
                int nameLength = name.Length, size = data.Length, type;
                if (ShimEnumMachineValue(key, index, name, ref nameLength, out type, data, ref size) != 0) return null;
                if (string.Equals(new string(name, 0, nameLength), wanted, StringComparison.OrdinalIgnoreCase))
                    return Encoding.Unicode.GetString(data, 0, size).TrimEnd('\0');
            }
            return null;
        }

        private static string ErrorText(string what, int code) =>
            code == 5 ? $"Could not {what}: access denied (is the phone interop-unlocked?)" : $"Could not {what}: Windows error {code}";
    }
}
