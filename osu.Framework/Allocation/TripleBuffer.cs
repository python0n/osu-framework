// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Threading;

namespace osu.Framework.Allocation
{
    public static class TripleBuffer
    {
        /// <summary>
        /// When enabled, <see cref="TripleBuffer{T}.GetForRead"/> uses a short bounded user-space spin
        /// before blocking on a monitor instead of spinning continuously on <see cref="Interlocked.Exchange(ref int, int)"/>.
        /// </summary>
        public static volatile bool UseBackoffWait;
    }

    /// <summary>
    /// Handles triple-buffering of any object type.
    /// Thread safety assumes at most one writer and one reader.
    /// Comes with the added assurance that the most recent <see cref="GetForRead"/> object is not written to.
    /// </summary>
    internal class TripleBuffer<T>
        where T : class
    {
        /// <summary>
        /// The default amount of time (in milliseconds) to wait for a write to occur during <see cref="GetForRead"/>.
        /// </summary>
        public const int DEFAULT_READ_TIMEOUT = 100;

        private const int buffer_count = 3;

        /// <summary>
        /// Bounded user-space spin window (in microseconds) before blocking when <see cref="TripleBuffer.UseBackoffWait"/> is enabled.
        /// Exceeds a single 1000 Hz frame period so active high-FPS gameplay avoids per-frame kernel wakeup jitter and writer signaling,
        /// while stalls, low FPS, and idle periods still block cleanly on <see cref="waitLock"/>.
        /// </summary>
        private const int backoff_spin_microseconds = 2000;

        private static readonly double ticks_per_millisecond = Stopwatch.Frequency / 1000.0;
        private static readonly double milliseconds_per_tick = 1000.0 / Stopwatch.Frequency;
        private static readonly long backoff_spin_ticks = Environment.ProcessorCount > 1
            ? Math.Max(1, (long)(Stopwatch.Frequency * (backoff_spin_microseconds / 1_000_000.0)))
            : 0;

        private readonly Buffer[] buffers = new Buffer[buffer_count];
        private readonly Stopwatch stopwatch = new Stopwatch();
        private readonly object waitLock = new object();

        private int writeIndex;
        private int flipIndex = 1;
        private int readIndex = 2;
        private int readerWaiting;

        public TripleBuffer()
        {
            for (int i = 0; i < buffer_count; i++)
                buffers[i] = new Buffer(i, finishUsage);
        }

        /// <summary>
        /// Retrieves a buffer to be written to.
        /// </summary>
        /// <returns>The buffer.</returns>
        public Buffer GetForWrite()
        {
            Buffer usage = buffers[writeIndex];
            usage.LastUsage = UsageType.Write;
            return usage;
        }

        /// <summary>
        /// Attempts to retrieve a buffer to read.
        /// </summary>
        /// <param name="timeout">Amount of time (in milliseconds) to wait for a buffer to be written.</param>
        /// <returns>An available buffer to be read, or <c>null</c> if no buffer has been written.</returns>
        public Buffer? GetForRead(int timeout = DEFAULT_READ_TIMEOUT)
        {
            if (TripleBuffer.UseBackoffWait)
                return getForReadWithBackoff(timeout);

            stopwatch.Restart();

            while (true)
            {
                flip(ref readIndex);

                if (buffers[readIndex].LastUsage != UsageType.Read)
                    break;

                if (timeout == 0 || stopwatch.ElapsedMilliseconds > timeout)
                    return null;
            }

            return takeReadBuffer();
        }

        private Buffer? getForReadWithBackoff(int timeout)
        {
            if (tryFlipRead())
                return takeReadBuffer();

            if (timeout <= 0)
                return null;

            long startTicks = Stopwatch.GetTimestamp();
            long timeoutTicks = (long)(timeout * ticks_per_millisecond);
            long spinDeadlineTicks = startTicks + Math.Min(backoff_spin_ticks, timeoutTicks);
            int spinIterations = 4;

            while (Stopwatch.GetTimestamp() < spinDeadlineTicks)
            {
                Thread.SpinWait(spinIterations);

                if (tryFlipRead())
                    return takeReadBuffer();

                if (spinIterations < 64)
                    spinIterations <<= 1;
            }

            while (true)
            {
                lock (waitLock)
                {
                    // Publish readerWaiting with a full barrier before re-checking flipIndex
                    // to pair with the writer's Interlocked.Exchange(ref flipIndex, ...) + Volatile.Read(ref readerWaiting).
                    Interlocked.Exchange(ref readerWaiting, 1);

                    try
                    {
                        if (tryFlipRead())
                            return takeReadBuffer();

                        long elapsedTicks = Stopwatch.GetTimestamp() - startTicks;
                        if (elapsedTicks >= timeoutTicks)
                            return null;

                        int remainingMs = (int)Math.Ceiling((timeoutTicks - elapsedTicks) * milliseconds_per_tick);
                        Monitor.Wait(waitLock, remainingMs);
                    }
                    finally
                    {
                        Volatile.Write(ref readerWaiting, 0);
                    }
                }

                if (tryFlipRead())
                    return takeReadBuffer();

                if (Stopwatch.GetTimestamp() - startTicks >= timeoutTicks)
                    return null;
            }
        }

        private bool tryFlipRead()
        {
            if (buffers[Volatile.Read(ref flipIndex)].LastUsage == UsageType.Read)
                return false;

            flip(ref readIndex);
            return buffers[readIndex].LastUsage != UsageType.Read;
        }

        private Buffer takeReadBuffer()
        {
            Buffer usage = buffers[readIndex];

            Debug.Assert(usage.LastUsage == UsageType.Write);
            usage.LastUsage = UsageType.Read;

            return usage;
        }

        private void finishUsage(Buffer usage)
        {
            if (usage.LastUsage == UsageType.Write)
            {
                flip(ref writeIndex);

                if (Volatile.Read(ref readerWaiting) != 0)
                    signalReader();
            }
        }

        private void signalReader()
        {
            lock (waitLock)
            {
                if (readerWaiting != 0)
                    Monitor.Pulse(waitLock);
            }
        }

        private void flip(ref int localIndex)
        {
            localIndex = Interlocked.Exchange(ref flipIndex, localIndex);
        }

        public class Buffer : IDisposable
        {
            public T? Object;

            public volatile UsageType LastUsage;

            public readonly int Index;

            private readonly Action<Buffer>? finish;

            public Buffer(int index, Action<Buffer>? finish)
            {
                Index = index;
                this.finish = finish;
            }

            public void Dispose()
            {
                finish?.Invoke(this);
            }
        }

        public enum UsageType
        {
            Read,
            Write
        }
    }
}
