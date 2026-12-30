using System;

namespace WemobaLan
{
    internal static class WemobaVoiceCodec
    {
        internal const int Samples = 320;
        const int Capacity = 10;
        static readonly int[] IndexDelta = { -1, -1, -1, -1, 2, 4, 6, 8 };
        static readonly int[] Steps = {
            7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,
            88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,
            544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,
            2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,
            9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767
        };

        // Compare squared RMS in PCM units, avoiding both overflow and floating point.
        internal static bool Active(short[] pcm, ref int tail)
        {
            long sum = 0;
            for (int i = 0; i < Samples; ++i) sum += pcm[i] * pcm[i];
            if (sum >= Samples * 400 * 400) tail = 15;
            else if (tail > 0) --tail;
            else return false;
            return true;
        }

        static int Advance(int code, int value, ref int index)
        {
            int step = Steps[index], delta = step >> 3;
            if ((code & 4) != 0) delta += step;
            if ((code & 2) != 0) delta += step >> 1;
            if ((code & 1) != 0) delta += step >> 2;
            index = Math.Max(0, Math.Min(88, index + IndexDelta[code & 7]));
            return Math.Max(-32768, Math.Min(32767, value + ((code & 8) == 0 ? delta : -delta)));
        }

        internal static void Encode(short[] pcm, byte[] packet)
        {
            int value = pcm[0], index = 0;
            int firstDelta = Math.Abs(pcm[1] - value);
            while (index < 88 && Steps[index] < firstDelta) ++index;
            packet[16] = (byte)value;
            packet[17] = (byte)(value >> 8);
            packet[18] = (byte)index;
            packet[19] = 0;
            for (int i = 0; i < Samples; ++i)
            {
                int diff = pcm[i] - value, step = Steps[index], code = 0;
                if (diff < 0) { code = 8; diff = -diff; }
                if (diff >= step) { code |= 4; diff -= step; }
                if (diff >= (step >> 1)) { code |= 2; diff -= step >> 1; }
                if (diff >= (step >> 2)) code |= 1;
                value = Advance(code, value, ref index);
                int pos = 20 + (i >> 1);
                if ((i & 1) == 0) packet[pos] = (byte)code;
                else packet[pos] |= (byte)(code << 4);
            }
        }

        static void Decode(byte[] packet, short[] frame)
        {
            int value = (short)(packet[16] | (packet[17] << 8)), index = packet[18];
            for (int i = 0; i < Samples; ++i)
            {
                int b = packet[20 + (i >> 1)];
                value = Advance((i & 1) == 0 ? b & 15 : b >> 4, value, ref index);
                frame[i] = (short)value;
            }
        }

        sealed class Queue
        {
            readonly short[][] frames = new short[Capacity][];
            readonly bool[] ready = new bool[Capacity];
            int head, next, span, first, last;
            bool started, buffering, initialized;

            internal Queue()
            {
                for (int i = 0; i < Capacity; ++i) frames[i] = new short[Samples];
            }

            internal void Reset()
            {
                initialized = started = false;
                buffering = true;
                head = span = 0;
                Array.Clear(ready, 0, Capacity);
            }

            internal bool Speaking(int now) { return initialized && unchecked(now - last) <= 250; }

            internal void Push(byte[] packet, int now)
            {
                int seq = packet[12] | (packet[13] << 8);
                if (!Speaking(now))
                {
                    Reset();
                    initialized = true;
                    next = seq;
                }
                // Signed 16-bit distance preserves ordering across 65535 -> 0.
                int offset = unchecked((short)(seq - next));
                // Once playout actually underruns, start a new short buffer at the next
                // fresh packet. Do not replay elapsed missing frames as silence.
                if (buffering && span == 0)
                {
                    if (offset < 0) return;
                    next = seq;
                    first = now;
                    offset = 0;
                }
                if (offset < 0)
                {
                    if (started || span - offset > Capacity) return;
                    head = (head + Capacity + offset) % Capacity;
                    span -= offset;
                    next = seq;
                    offset = 0;
                }
                if (offset >= Capacity)
                {
                    int skip = offset - Capacity + 1;
                    for (int i = 0; i < Math.Min(skip, Capacity); ++i) ready[(head + i) % Capacity] = false;
                    head = (head + skip) % Capacity;
                    next = (next + skip) & 65535;
                    offset -= skip;
                    span = Math.Max(0, span - skip);
                }
                int pos = (head + offset) % Capacity;
                if (ready[pos]) return;
                Decode(packet, frames[pos]);
                ready[pos] = true;
                span = Math.Max(span, offset + 1);
                last = now;
            }

            internal bool Mix(int now, int[] sum)
            {
                if (!initialized) return false;
                if (!Speaking(now)) { Reset(); return false; }
                if (span == 0) { buffering = true; return false; }
                if (buffering && unchecked(now - first) < 60) return false;
                buffering = false;
                started = true;
                bool present = ready[head];
                if (present)
                {
                    short[] frame = frames[head];
                    for (int i = 0; i < Samples; ++i) sum[i] += frame[i];
                    ready[head] = false;
                }
                head = (head + 1) % Capacity;
                next = (next + 1) & 65535;
                --span;
                return true; // Keep a 20 ms silent hole for a lost frame.
            }
        }

        // A mixer belongs to one admission only. Old sockets cannot feed a new room.
        internal sealed class Mixer
        {
            readonly Queue[] seats = new Queue[10];
            readonly int[] sum = new int[Samples];
            int muted;

            internal Mixer(int mutedMask)
            {
                muted = mutedMask;
                for (int i = 0; i < seats.Length; ++i) seats[i] = new Queue();
            }

            internal bool IsMuted(int slot) { lock (seats) return (muted & (1 << slot)) != 0; }

            internal bool Toggle(int slot)
            {
                lock (seats)
                {
                    seats[slot].Reset();
                    muted ^= 1 << slot;
                    return (muted & (1 << slot)) != 0;
                }
            }

            internal void Clear()
            {
                lock (seats)
                    for (int i = 0; i < seats.Length; ++i) seats[i].Reset();
            }

            internal void Receive(int slot, byte[] packet)
            {
                if (packet[18] > 88 || packet[19] != 0) return;
                lock (seats)
                    if ((muted & (1 << slot)) == 0) seats[slot].Push(packet, Environment.TickCount);
            }

            internal bool Speaking(int slot)
            {
                lock (seats) return seats[slot].Speaking(Environment.TickCount);
            }

            internal bool MixNextFrame(short[] dst)
            {
                int now = Environment.TickCount;
                Array.Clear(sum, 0, Samples);
                bool active = false;
                lock (seats)
                    for (int i = 0; i < seats.Length; ++i) active |= seats[i].Mix(now, sum);
                if (!active) return false;
                int peak = 32768;
                for (int i = 0; i < Samples; ++i) peak = Math.Max(peak, Math.Abs(sum[i]));
                for (int i = 0; i < Samples; ++i) dst[i] = (short)((long)sum[i] * 32767 / peak);
                return true;
            }
        }
    }
}
