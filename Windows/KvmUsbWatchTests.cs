using System;

internal static class KvmUsbWatchTests {
    static int checks;
    static void Check(bool condition, string message) {
        if (!condition) throw new Exception(message);
        checks++;
    }

    static int Main() {
        try {
            string[] present = new[] {
                @"\\?\usb#vid_1462&pid_3fa4#a02019010700#{a5dcbf10-6530-11d2-901f-00c04fb951ed}",
                @"\\?\usb#vid_19f5&pid_102d#nuphy_keybord_0720#{a5dcbf10-6530-11d2-901f-00c04fb951ed}",
                @"\\?\usb#vid_046d&pid_c548#bolt#{a5dcbf10-6530-11d2-901f-00c04fb951ed}",
                @"\\?\usb#vid_1220&pid_8fe0#goxlr#{a5dcbf10-6530-11d2-901f-00c04fb951ed}",
                @"\\?\bthle#dev_aabbccddeeff#1#{a5dcbf10-6530-11d2-901f-00c04fb951ed}"
            };

            var tracker = new KvmUsbTracker(delegate { return present; });

            // Periodic Bluetooth / VPN DBT_DEVNODES_CHANGED (0x0007) without KVM USB topology change is ignored.
            Check(tracker.NoteWindowMessage(0x0007, null), "DBT_DEVNODES_CHANGED should schedule snapshot check.");
            Check(!tracker.ConsumeChanged(), "Unchanged KVM USB snapshot triggered false USB refresh.");

            // Unrelated USB flash drive arrival (VID_0781) is ignored immediately.
            Check(!tracker.NoteWindowMessage(0x8000, @"\\?\usb#vid_0781&pid_5581#1234#{a5dcbf10-6530-11d2-901f-00c04fb951ed}"),
                "Unrelated USB arrival should not schedule KVM refresh.");

            // KVM switch away from Windows: NuPhy + Bolt + GoXLR disappear -> detected via DBT_DEVNODES_CHANGED.
            present = new[] { @"\\?\bthle#dev_aabbccddeeff#1#{a5dcbf10-6530-11d2-901f-00c04fb951ed}" };
            Check(tracker.NoteWindowMessage(0x0007, null), "DBT_DEVNODES_CHANGED on removal not scheduled.");
            Check(tracker.ConsumeChanged(), "KVM USB removal was missed.");
            Check(!tracker.ConsumeChanged(), "Subsequent Bluetooth ping after removal triggered duplicate refresh.");

            // KVM switch back to Windows: devices return in different order + case -> detected once, then stable.
            present = new[] {
                @"\\?\USB#VID_046D&PID_C548#BOLT#{a5dcbf10-6530-11d2-901f-00c04fb951ed}",
                @"\\?\usb#vid_19f5&pid_102d#nuphy_keybord_0720#{a5dcbf10-6530-11d2-901f-00c04fb951ed}"
            };
            Check(tracker.NoteWindowMessage(0x0007, null), "DBT_DEVNODES_CHANGED on arrival not scheduled.");
            Check(tracker.ConsumeChanged(), "KVM USB return was missed.");
            present = new[] {
                @"\\?\usb#vid_19f5&pid_102d#nuphy_keybord_0720#{a5dcbf10-6530-11d2-901f-00c04fb951ed}",
                @"\\?\usb#vid_046d&pid_c548#bolt#{a5dcbf10-6530-11d2-901f-00c04fb951ed}"
            };
            Check(!tracker.ConsumeChanged(), "Reordered/recased identical KVM USB set triggered false refresh.");

            // Fast unplug + replug within <400ms coalesce window (snapshot before == snapshot after)
            // is STILL detected because DBT_DEVICEREMOVECOMPLETE / DBT_DEVICEARRIVAL sets explicitChangePending!
            Check(tracker.NoteWindowMessage(0x8004, @"\\?\usb#vid_19f5&pid_102d#nuphy_keybord_0720#{a5dcbf10-6530-11d2-901f-00c04fb951ed}"),
                "Tracked NuPhy removal event was rejected.");
            Check(tracker.NoteWindowMessage(0x8000, @"\\?\usb#vid_19f5&pid_102d#nuphy_keybord_0720#{a5dcbf10-6530-11d2-901f-00c04fb951ed}"),
                "Tracked NuPhy arrival event was rejected.");
            Check(tracker.ConsumeChanged(), "Fast unplug+replug within debounce window was lost.");
            Check(!tracker.ConsumeChanged(), "Explicit pending flag was not cleared after ConsumeChanged.");

            // Live SetupAPI enumeration smoke check (read-only).
            string[] live = KvmUsbNative.EnumerateTrackedUsbDevices();
            Check(live != null, "Live tracked USB enumeration returned null.");

            Console.WriteLine("KvmUsbWatch tests passed: " + checks + " (live tracked USB devices: " + live.Length + ")");
            return 0;
        } catch (Exception error) {
            Console.Error.WriteLine("FAIL: " + error.Message);
            return 1;
        }
    }
}
