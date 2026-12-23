using System;
using System.Threading;

// Suppresses mechanical switch contact bounce (key chatter) where the same physical key
// fires a fresh non-injected KeyDown within a few milliseconds after KeyUp.
// Holding a key (OS auto-repeat without an intervening KeyUp), different keys pressed
// simultaneously, modifiers, volume rotary turns, and synthetic input are never blocked.
internal sealed class KeyChatterFilter {
    public const int DefaultWindowMs = 50;
    public const int MinWindowMs = 5;
    public const int MaxWindowMs = 100;
    const uint ExtendedFlag = 0x01u;
    const uint LowerIlInjectedFlag = 0x02u;
    const uint InjectedFlag = 0x10u;

    struct Slot {
        public bool Down;
        public bool Suppressed;
        public bool HasRelease;
        public uint LastReleaseTime;
    }

    readonly Slot[] slots = new Slot[512];
    int windowMs;
    long suppressedCount;

    public KeyChatterFilter() : this(DefaultWindowMs) { }

    public KeyChatterFilter(int windowMilliseconds) {
        SetWindowMs(windowMilliseconds);
    }

    public int WindowMs { get { return Volatile.Read(ref windowMs); } }
    public long SuppressedCount { get { return Interlocked.Read(ref suppressedCount); } }

    public static int ClampWindowMs(int value) {
        if (value <= 0) return 0;
        if (value < MinWindowMs) return MinWindowMs;
        if (value > MaxWindowMs) return MaxWindowMs;
        return value;
    }

    public void SetWindowMs(int value) {
        int clamped = value <= 0 ? 0 : ClampWindowMs(value);
        int previous = Interlocked.Exchange(ref windowMs, clamped);
        if (previous != clamped) Reset();
    }

    public void Reset() {
        Array.Clear(slots, 0, slots.Length);
    }

    public static bool IsExcluded(uint virtualKey, uint flags) {
        if ((flags & (InjectedFlag | LowerIlInjectedFlag)) != 0) return true;
        if (virtualKey == 0 || virtualKey >= 0xFF) return true;
        // Dedicated PageDown is owned by PageDownKey.
        if (virtualKey == PageDownKey.VirtualKey && (flags & ExtendedFlag) != 0) return true;
        // Modifiers and lock keys must never lose down/up symmetry.
        if (virtualKey >= 0x10 && virtualKey <= 0x14) return true;
        if (virtualKey == 0x5B || virtualKey == 0x5C) return true;
        if (virtualKey == 0x90 || virtualKey == 0x91) return true;
        if (virtualKey >= 0xA0 && virtualKey <= 0xA5) return true;
        // Media and volume keys (including NuPhy rotary encoder Volume Up/Down/Mute).
        if (virtualKey >= 0xAD && virtualKey <= 0xB7) return true;
        return false;
    }

    static int SlotIndex(uint virtualKey, uint scanCode, uint flags) {
        int code = (int)(scanCode & 0xFFu);
        if (code == 0) code = (int)(virtualKey & 0xFFu);
        return code | ((flags & ExtendedFlag) != 0 ? 0x100 : 0);
    }

    public bool ShouldSuppress(uint virtualKey, uint scanCode, uint flags, uint timeMs, bool down) {
        int activeWindow = Volatile.Read(ref windowMs);
        if (activeWindow <= 0 || IsExcluded(virtualKey, flags)) return false;

        int index = SlotIndex(virtualKey, scanCode, flags);
        if (down) {
            if (slots[index].Suppressed) return true;
            if (slots[index].Down) return false; // Legitimate held-key auto-repeat.
            if (slots[index].HasRelease) {
                uint elapsed = unchecked(timeMs - slots[index].LastReleaseTime);
                if (elapsed < (uint)activeWindow) {
                    slots[index].Suppressed = true;
                    Interlocked.Increment(ref suppressedCount);
                    return true;
                }
            }
            slots[index].Down = true;
            return false;
        }

        if (slots[index].Suppressed) {
            slots[index].Suppressed = false;
            return true; // Swallow matching phantom release; keep LastReleaseTime anchored to real release.
        }
        slots[index].Down = false;
        slots[index].HasRelease = true;
        slots[index].LastReleaseTime = timeMs;
        return false;
    }
}
