using System;

internal static class KeyChatterFilterTests {
    static int checks;
    static void Check(bool condition, string message) {
        if (!condition) throw new Exception(message);
        checks++;
    }

    static int Main() {
        try {
            var filter = new KeyChatterFilter(28);

            // Normal press + release of 'S' ('Ы', VK=0x53, scan=0x1F) passes through.
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0, 1000, true), "Initial key press was suppressed.");
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0, 1060, false), "Initial key release was suppressed.");

            // Mechanical switch bounce 9ms after release must suppress both phantom down and phantom up.
            Check(filter.ShouldSuppress(0x53, 0x1F, 0, 1069, true), "9ms switch bounce down was not suppressed.");
            Check(filter.ShouldSuppress(0x53, 0x1F, 0, 1074, true), "Repeated down during suppressed bounce leaked.");
            Check(filter.ShouldSuppress(0x53, 0x1F, 0, 1078, false), "Matching phantom bounce up leaked.");
            Check(filter.SuppressedCount == 1, "Expected exactly 1 suppressed bounce event.");

            // Real human double-tap 55ms after original release (1060 + 55 = 1115) must pass even after a bounce at 1078!
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0, 1115, true), "Intentional human double-tap after bounce was blocked.");
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0, 1170, false), "Intentional double-tap release was blocked.");

            // Boundary check: 27ms after 1170 (=1197) is suppressed; 28ms after 1170 (=1198) passes.
            Check(filter.ShouldSuppress(0x53, 0x1F, 0, 1197, true), "27ms bounce within 28ms window was not suppressed.");
            Check(filter.ShouldSuppress(0x53, 0x1F, 0, 1201, false), "27ms bounce release leaked.");
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0, 1198, true), "Press at exact 28ms window boundary was suppressed.");
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0, 1240, false), "Boundary press release was suppressed.");

            // OS auto-repeat while holding a key (KeyDown -> KeyDown -> KeyDown without KeyUp) must NEVER be suppressed.
            Check(!filter.ShouldSuppress(0x08, 0x0E, 0, 2000, true), "Backspace initial down failed.");
            Check(!filter.ShouldSuppress(0x08, 0x0E, 0, 2005, true), "Fast repeat while held was suppressed.");
            Check(!filter.ShouldSuppress(0x08, 0x0E, 0, 2020, true), "Second repeat while held was suppressed.");
            Check(!filter.ShouldSuppress(0x08, 0x0E, 0, 2050, false), "Held key release failed.");

            // Different physical keys pressed 1ms apart (fast rolling typing) must never block each other.
            Check(!filter.ShouldSuppress(0x41, 0x1E, 0, 3000, true), "Key A down failed.");
            Check(!filter.ShouldSuppress(0x41, 0x1E, 0, 3010, false), "Key A up failed.");
            Check(!filter.ShouldSuppress(0x44, 0x20, 0, 3011, true), "Different key D 1ms after A up was blocked.");
            Check(!filter.ShouldSuppress(0x44, 0x20, 0, 3040, false), "Key D up failed.");

            // Extended vs non-extended with same scan code are independent slots (e.g. Enter vs Numpad Enter).
            Check(!filter.ShouldSuppress(0x0D, 0x1C, 0, 4000, true), "Main Enter down failed.");
            Check(!filter.ShouldSuppress(0x0D, 0x1C, 0, 4010, false), "Main Enter up failed.");
            Check(!filter.ShouldSuppress(0x0D, 0x1C, 0x01, 4015, true), "Numpad Enter (extended) collided with main Enter.");
            Check(!filter.ShouldSuppress(0x0D, 0x1C, 0x01, 4030, false), "Numpad Enter up failed.");

            // Numpad 3 with NumLock off (VK_NEXT 0x22, non-extended) IS protected against chatter,
            // while dedicated red PageDown (VK_NEXT 0x22, extended 0x01) is left entirely to PageDownKey.
            Check(!filter.ShouldSuppress(0x22, 0x51, 0, 5000, true), "Numpad 3 down failed.");
            Check(!filter.ShouldSuppress(0x22, 0x51, 0, 5020, false), "Numpad 3 up failed.");
            Check(filter.ShouldSuppress(0x22, 0x51, 0, 5028, true), "Numpad 3 chatter was not suppressed.");
            Check(filter.ShouldSuppress(0x22, 0x51, 0, 5033, false), "Numpad 3 chatter up leaked.");
            Check(!filter.ShouldSuppress(0x22, 0x51, 0x01, 5021, true), "Dedicated red PageDown was touched by chatter filter.");
            Check(!filter.ShouldSuppress(0x22, 0x51, 0x01, 5025, false), "Dedicated red PageDown up was touched.");
            Check(!filter.ShouldSuppress(0x22, 0x51, 0x01, 5027, true), "Dedicated red PageDown fast press was touched.");

            // Modifiers, NuPhy rotary volume knob (0xAE/0xAF/0xAD), and injected events (0x10 / 0x02) are never suppressed.
            foreach (uint vk in new uint[] { 0x10, 0x11, 0x12, 0x5B, 0xA0, 0xA2, 0xA4, 0xAD, 0xAE, 0xAF }) {
                Check(!filter.ShouldSuppress(vk, 0x30, 0, 6000, true), "Excluded VK " + vk + " down suppressed.");
                Check(!filter.ShouldSuppress(vk, 0x30, 0, 6002, false), "Excluded VK " + vk + " up suppressed.");
                Check(!filter.ShouldSuppress(vk, 0x30, 0, 6004, true), "Excluded VK " + vk + " rapid repeat suppressed.");
            }
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0x10, 7000, true), "Injected down failed.");
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0x10, 7002, false), "Injected up failed.");
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0x10, 7004, true), "Injected 2ms macro press was suppressed.");
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0x02, 7005, true), "Lower-IL injected press was suppressed.");

            // 32-bit TickCount wrap-around across uint.MaxValue -> 0 works accurately.
            uint nearMax = unchecked(uint.MaxValue - 10u);
            Check(!filter.ShouldSuppress(0x45, 0x12, 0, nearMax - 40u, true), "Pre-wrap down failed.");
            Check(!filter.ShouldSuppress(0x45, 0x12, 0, nearMax, false), "Pre-wrap up failed.");
            Check(filter.ShouldSuppress(0x45, 0x12, 0, 5u, true), "16ms bounce across uint32 wrap-around was not caught.");
            Check(filter.ShouldSuppress(0x45, 0x12, 0, 9u, false), "Wrap-around bounce release leaked.");
            Check(!filter.ShouldSuppress(0x45, 0x12, 0, 30u, true), "41ms real press across wrap-around was blocked.");
            Check(!filter.ShouldSuppress(0x45, 0x12, 0, 60u, false), "Post-wrap release failed.");

            // Disabling (windowMs = 0) passes rapid presses immediately and clears state.
            filter.SetWindowMs(0);
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0, 8000, true), "Disabled filter blocked down.");
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0, 8003, false), "Disabled filter blocked up.");
            Check(!filter.ShouldSuppress(0x53, 0x1F, 0, 8005, true), "Disabled filter blocked 2ms press.");

            Console.WriteLine("KeyChatterFilter tests passed: " + checks);
            return 0;
        } catch (Exception error) {
            Console.Error.WriteLine("FAIL: " + error.Message);
            return 1;
        }
    }
}
