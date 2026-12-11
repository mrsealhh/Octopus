using System.Runtime.InteropServices;
using System.Text;

namespace Octopus.App.Services;

/// <summary>
/// Fixed-size unmanaged ring buffer of recent runtime breadcrumbs.
/// Normal writes allocate no disk I/O and hold a short writer-only gate; crash-time reads walk the unmanaged slots
/// lock-free with zero managed or native heap allocations so they remain safe during Windows heap corruption
/// (<c>0xC0000374</c>) and other fatal native faults.
/// </summary>
internal static unsafe class CrashBreadcrumbs
{
    internal const int Capacity = 64;
    internal const int MaxMessageBytes = 144;

    [StructLayout(LayoutKind.Sequential)]
    private struct Slot
    {
        public long CommittedSeq;
        public long ElapsedMs;
        public int ThreadId;
        public int MessageLength;
        public fixed byte Message[MaxMessageBytes];
    }

    private static readonly Lock WriteGate = new();
    private static readonly long StartTickMs = Environment.TickCount64;
    private static readonly Slot* Slots = AllocateSlots();
    private static long s_seq;
    private static long s_publishedSeq;

    private static Slot* AllocateSlots()
    {
        try
        {
            return (Slot*)NativeMemory.AllocZeroed(Capacity, (nuint)sizeof(Slot));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Appends a single-line runtime breadcrumb to the in-memory ring buffer. Never throws.
    /// Avoid passing sensitive user text (prompts, typed IME characters, secrets).
    /// </summary>
    public static void Record(string category, string? detail = null)
    {
        var slots = Slots;
        if (slots is null || string.IsNullOrEmpty(category))
        {
            return;
        }

        try
        {
            lock (WriteGate)
            {
                var seq = ++s_seq;
                var slot = &slots[(int)((seq - 1) & (Capacity - 1))];
                Volatile.Write(ref slot->CommittedSeq, 0);
                slot->ElapsedMs = Math.Max(0, Environment.TickCount64 - StartTickMs);
                slot->ThreadId = Environment.CurrentManagedThreadId;

                var written = 0;
                WriteSanitized(slot->Message, MaxMessageBytes, ref written, category);
                if (!string.IsNullOrEmpty(detail) && written + 2 < MaxMessageBytes)
                {
                    slot->Message[written++] = (byte)':';
                    slot->Message[written++] = (byte)' ';
                    WriteSanitized(slot->Message, MaxMessageBytes, ref written, detail);
                }

                slot->MessageLength = written;
                Volatile.Write(ref slot->CommittedSeq, seq);
                Volatile.Write(ref s_publishedSeq, seq);
            }
        }
        catch
        {
            // Diagnostics must never disrupt app execution.
        }
    }

    /// <summary>
    /// Lock-free, zero-allocation snapshot into a caller-provided unmanaged buffer. Safe to invoke from native crash
    /// callbacks when the process heap or writer lock may be compromised.
    /// </summary>
    internal static void AppendRecentUnmanaged(byte* dest, int destCapacity, ref int pos)
    {
        var slots = Slots;
        if (slots is null || dest is null || destCapacity <= 0)
        {
            return;
        }

        var latest = Volatile.Read(ref s_publishedSeq);
        if (latest <= 0)
        {
            AppendBytes(dest, destCapacity, ref pos, "  (none)\r\n"u8);
            return;
        }

        var first = latest > Capacity ? latest - Capacity + 1 : 1;
        var any = false;
        for (var targetSeq = first; targetSeq <= latest; targetSeq++)
        {
            var slot = &slots[(int)((targetSeq - 1) & (Capacity - 1))];
            var committed = Volatile.Read(ref slot->CommittedSeq);
            if (committed != targetSeq)
            {
                continue;
            }

            var len = slot->MessageLength;
            if (len < 0) len = 0;
            if (len > MaxMessageBytes) len = MaxMessageBytes;

            // Stop cleanly if not enough room remains for this entry.
            if (pos + len + 48 >= destCapacity)
            {
                break;
            }

            any = true;
            AppendBytes(dest, destCapacity, ref pos, "  [+"u8);
            AppendInt64(dest, destCapacity, ref pos, slot->ElapsedMs);
            AppendBytes(dest, destCapacity, ref pos, "ms t"u8);
            AppendInt64(dest, destCapacity, ref pos, slot->ThreadId);
            AppendBytes(dest, destCapacity, ref pos, "] "u8);
            for (var i = 0; i < len && pos < destCapacity; i++)
            {
                dest[pos++] = slot->Message[i];
            }
            AppendBytes(dest, destCapacity, ref pos, "\r\n"u8);
        }

        if (!any)
        {
            AppendBytes(dest, destCapacity, ref pos, "  (none)\r\n"u8);
        }
    }

    /// <summary>Managed snapshot used by <see cref="CrashLog"/> when formatting managed crash reports.</summary>
    internal static string FormatRecent()
    {
        var buffer = new byte[Capacity * (MaxMessageBytes + 48)];
        var written = 0;
        fixed (byte* ptr = buffer)
        {
            AppendRecentUnmanaged(ptr, buffer.Length, ref written);
        }
        return written > 0 ? Encoding.ASCII.GetString(buffer, 0, written).TrimEnd('\r', '\n') : "  (none)";
    }

    internal static void ResetForTests()
    {
        var slots = Slots;
        if (slots is null) return;
        lock (WriteGate)
        {
            Volatile.Write(ref s_publishedSeq, 0);
            s_seq = 0;
            NativeMemory.Clear(slots, (nuint)(Capacity * sizeof(Slot)));
        }
    }

    private static void WriteSanitized(byte* dest, int capacity, ref int pos, string text)
    {
        foreach (var ch in text)
        {
            if (pos >= capacity) break;
            if (ch is '\r' or '\n' or '\t')
            {
                dest[pos++] = (byte)' ';
            }
            else if (ch >= 0x20 && ch <= 0x7E)
            {
                dest[pos++] = (byte)ch;
            }
            else
            {
                dest[pos++] = (byte)'?';
            }
        }
    }

    private static void AppendBytes(byte* dest, int capacity, ref int pos, ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length && pos < capacity; i++)
        {
            dest[pos++] = bytes[i];
        }
    }

    private static void AppendInt64(byte* dest, int capacity, ref int pos, long value)
    {
        if (pos >= capacity) return;
        if (value == 0)
        {
            dest[pos++] = (byte)'0';
            return;
        }
        ulong mag;
        if (value < 0)
        {
            dest[pos++] = (byte)'-';
            mag = value == long.MinValue ? 1UL << 63 : (ulong)(-value);
        }
        else
        {
            mag = (ulong)value;
        }

        var digits = stackalloc byte[20];
        var count = 0;
        while (mag > 0 && count < 20)
        {
            digits[count++] = (byte)('0' + (mag % 10));
            mag /= 10;
        }
        while (count > 0 && pos < capacity)
        {
            dest[pos++] = digits[--count];
        }
    }
}
