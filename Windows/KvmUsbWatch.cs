using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// Distinguishes real MSI USB-KVM topology changes (MSI controller, NuPhy, Logi Bolt, GoXLR)
// from unrelated system-wide WM_DEVICECHANGE (DBT_DEVNODES_CHANGED) broadcasts such as
// periodic Bluetooth AVRCP heartbeats or VPN virtual adapters.
internal sealed class KvmUsbTracker {
    static readonly string[] TrackedVendors = new[] {
        "vid_1462", // MSI MAG 322UPF USB-KVM controller
        "vid_19f5", // NuPhy Air100 V3
        "vid_046d", // Logitech Bolt receiver
        "vid_1220"  // TC-Helicon GoXLR
    };

    readonly Func<string[]> enumeratePresent;
    string[] snapshot;
    bool explicitChangePending;

    public KvmUsbTracker(Func<string[]> enumeratePresent) {
        if (enumeratePresent == null) throw new ArgumentNullException("enumeratePresent");
        this.enumeratePresent = enumeratePresent;
        snapshot = Normalize(enumeratePresent());
    }

    public static bool IsTrackedPath(string devicePath) {
        if (string.IsNullOrEmpty(devicePath)) return false;
        for (int i = 0; i < TrackedVendors.Length; i++) {
            if (devicePath.IndexOf(TrackedVendors[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    public bool NoteWindowMessage(int wParam, string broadcastDevicePath) {
        // DBT_DEVICEARRIVAL (0x8000) / DBT_DEVICEREMOVECOMPLETE (0x8004) carry the exact interface path.
        if (wParam == 0x8000 || wParam == 0x8004) {
            if (!IsTrackedPath(broadcastDevicePath)) return false;
            explicitChangePending = true;
            return true;
        }
        // DBT_DEVNODES_CHANGED (0x0007) carries no path; evaluate snapshot after the 400ms coalesce timer.
        return wParam == 0x0007;
    }

    public bool ConsumeChanged() {
        string[] current = Normalize(enumeratePresent());
        bool diff = explicitChangePending || !SameSet(snapshot, current);
        snapshot = current;
        explicitChangePending = false;
        return diff;
    }

    static string[] Normalize(string[] raw) {
        if (raw == null || raw.Length == 0) return new string[0];
        var list = new List<string>(raw.Length);
        for (int i = 0; i < raw.Length; i++) {
            string item = raw[i];
            if (IsTrackedPath(item)) list.Add(item.ToLowerInvariant());
        }
        list.Sort(StringComparer.Ordinal);
        int write = 0;
        for (int read = 0; read < list.Count; read++) {
            if (write == 0 || !string.Equals(list[write - 1], list[read], StringComparison.Ordinal))
                list[write++] = list[read];
        }
        if (write < list.Count) list.RemoveRange(write, list.Count - write);
        return list.ToArray();
    }

    static bool SameSet(string[] left, string[] right) {
        if (left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++) {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }
}

internal static class KvmUsbNative {
    public static readonly Guid UsbDeviceInterfaceGuid = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    [StructLayout(LayoutKind.Sequential)]
    struct SpDeviceInterfaceData {
        public int Size;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevBroadcastDeviceInterface {
        public int Size;
        public int DeviceType;
        public int Reserved;
        public Guid ClassGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)]
        public string Name;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, int memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr detailData, int detailSize, out int requiredSize, IntPtr deviceInfoData);
    [DllImport("setupapi.dll")]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr RegisterDeviceNotification(IntPtr recipient, ref DevBroadcastDeviceInterface filter, int flags);
    [DllImport("user32.dll")]
    static extern bool UnregisterDeviceNotification(IntPtr handle);

    public static IntPtr RegisterUsbNotifications(IntPtr windowHandle) {
        if (windowHandle == IntPtr.Zero) return IntPtr.Zero;
        var filter = new DevBroadcastDeviceInterface {
            Size = 32, // offset of dbcc_name + null wchar
            DeviceType = 5, // DBT_DEVTYP_DEVICEINTERFACE
            ClassGuid = UsbDeviceInterfaceGuid,
            Name = ""
        };
        return RegisterDeviceNotification(windowHandle, ref filter, 0);
    }

    public static void UnregisterUsbNotifications(IntPtr notificationHandle) {
        if (notificationHandle != IntPtr.Zero) UnregisterDeviceNotification(notificationHandle);
    }

    public static string TryReadBroadcastDevicePath(IntPtr lParam) {
        if (lParam == IntPtr.Zero) return null;
        int size = Marshal.ReadInt32(lParam, 0);
        int devType = Marshal.ReadInt32(lParam, 4);
        if (devType != 5 || size <= 28) return null;
        return Marshal.PtrToStringUni(new IntPtr(lParam.ToInt64() + 28));
    }

    public static string[] EnumerateTrackedUsbDevices() {
        Guid guid = UsbDeviceInterfaceGuid;
        IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x12); // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
        if (set == new IntPtr(-1)) return new string[0];
        var result = new List<string>();
        try {
            for (int index = 0; ; index++) {
                var data = new SpDeviceInterfaceData { Size = Marshal.SizeOf(typeof(SpDeviceInterfaceData)) };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref data)) break;
                int required;
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required <= 4) continue;
                IntPtr buffer = Marshal.AllocHGlobal(required);
                try {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref data, buffer, required, out required, IntPtr.Zero)) {
                        string path = Marshal.PtrToStringUni(new IntPtr(buffer.ToInt64() + 4));
                        if (KvmUsbTracker.IsTrackedPath(path)) result.Add(path);
                    }
                } finally {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        } finally {
            SetupDiDestroyDeviceInfoList(set);
        }
        return result.ToArray();
    }
}
