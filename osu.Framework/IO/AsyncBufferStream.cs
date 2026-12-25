// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace osu.Framework.IO
{
    internal class AsyncBufferStream : Stream
    {
        private const int block_size = 32768;

        private readonly SharedBuffer buffer;

        private volatile int position;
        private volatile int amountBytesToRead;

        private bool loaderWaiting;
        private bool loaderExited;

        private readonly int blocksToReadAhead;

        private readonly Stream underlyingStream;

        private int disposed;
        private int streamClosed;

        private bool isDisposed => Volatile.Read(ref disposed) != 0;

        /// <summary>
        /// A stream that buffers the underlying stream to contiguous memory, reading until the whole file is eventually memory-backed.
        /// </summary>
        /// <param name="stream">The underlying stream to read from.</param>
        /// <param name="blocksToReadAhead">The amount of blocks to read ahead of the read position.</param>
        /// <param name="shared">Another AsyncBufferStream which is backing the same underlying stream. Allows shared usage of memory-backing.</param>
        public AsyncBufferStream(Stream stream, int blocksToReadAhead, AsyncBufferStream shared = null)
        {
            underlyingStream = stream ?? throw new ArgumentNullException(nameof(stream));
            this.blocksToReadAhead = blocksToReadAhead;

            long streamLength = underlyingStream.Length;
            if (streamLength < 0 || streamLength > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(stream), $"Stream length ({streamLength}) exceeds maximum supported buffer size.");

            int length = (int)streamLength;

            if (underlyingStream.CanSeek)
                underlyingStream.Seek(0, SeekOrigin.Begin);

            if (shared != null && shared.buffer.Length == length && shared.buffer.TryAddRef())
                buffer = shared.buffer;
            else
                buffer = new SharedBuffer(length);

            if (!buffer.IsLoaded)
            {
                buffer.AddRef();

                try
                {
                    Task.Factory.StartNew(loadRequiredBlocks, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                catch
                {
                    buffer.Release();
                    buffer.Release();
                    throw;
                }
            }
        }

        private void loadRequiredBlocks()
        {
            try
            {
                int last = -1;

                while (!buffer.IsLoaded && !isDisposed)
                {
                    int curr = nextBlockToLoad;

                    if (curr < 0)
                    {
                        lock (buffer.SyncLock)
                        {
                            if (isDisposed || buffer.IsLoaded)
                                break;

                            curr = nextBlockToLoad;

                            if (curr < 0)
                            {
                                loaderWaiting = true;

                                try
                                {
                                    Monitor.Wait(buffer.SyncLock);
                                }
                                finally
                                {
                                    loaderWaiting = false;
                                }

                                continue;
                            }
                        }
                    }

                    int readStart = curr * block_size;

                    if (last + 1 != curr)
                    {
                        // follow along with a seek.
                        Debug.Assert(underlyingStream.CanSeek);
                        underlyingStream.Seek(readStart, SeekOrigin.Begin);
                    }

                    Trace.Assert(underlyingStream.Position == readStart);

                    int readSize = Math.Min(buffer.Length - readStart, block_size);
                    Span<byte> dest = buffer.GetSlice(readStart, readSize);
                    int totalRead = 0;

                    while (totalRead < readSize)
                    {
                        int read = underlyingStream.Read(dest.Slice(totalRead));
                        if (read == 0)
                            break;

                        totalRead += read;
                    }

                    if (totalRead < readSize)
                    {
                        Trace.Assert(isDisposed);
                        break;
                    }

                    buffer.MarkBlockLoaded(curr);
                    last = curr;
                }
            }
            catch when (isDisposed)
            {
                // Underlying stream may be closed concurrently during disposal.
            }
            finally
            {
                lock (buffer.SyncLock)
                {
                    loaderExited = true;
                    Monitor.PulseAll(buffer.SyncLock);
                }

                if (Interlocked.Exchange(ref streamClosed, 1) == 0)
                    underlyingStream.Close();

                buffer.Release();
            }
        }

        private int nextBlockToLoad
        {
            get
            {
                if (isDisposed) return -1;

                bool[] blocks = buffer.BlockLoadedStatus;
                int start = underlyingStream.CanSeek ? position / block_size : 0;

                int end = blocks.Length;
                if (blocksToReadAhead > -1)
                    end = Math.Min(end, (position + amountBytesToRead) / block_size + blocksToReadAhead + 1);

                for (int i = start; i < end; i++)
                {
                    if (!Volatile.Read(ref blocks[i]))
                        return i;
                }

                if (blocksToReadAhead < 0)
                {
                    int clampedStart = Math.Min(start, blocks.Length);

                    for (int i = 0; i < clampedStart; i++)
                    {
                        if (!Volatile.Read(ref blocks[i]))
                            return i;
                    }
                }

                return -1;
            }
        }

        private void wakeLoader()
        {
            lock (buffer.SyncLock)
            {
                if (loaderWaiting)
                    Monitor.PulseAll(buffer.SyncLock);
            }
        }

        private bool waitForBlocks(int startBlock, int endBlock)
        {
            bool[] blocks = buffer.BlockLoadedStatus;

            for (int i = startBlock; i <= endBlock; i++)
            {
                if (Volatile.Read(ref blocks[i]))
                    continue;

                lock (buffer.SyncLock)
                {
                    if (loaderWaiting)
                        Monitor.PulseAll(buffer.SyncLock);

                    while (!Volatile.Read(ref blocks[i]))
                    {
                        if (isDisposed || loaderExited)
                            return false;

                        Monitor.Wait(buffer.SyncLock);
                    }
                }
            }

            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                if (disposing)
                {
                    lock (buffer.SyncLock)
                        Monitor.PulseAll(buffer.SyncLock);

                    if (Interlocked.Exchange(ref streamClosed, 1) == 0)
                        underlyingStream.Close();
                }

                buffer.Release();
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => buffer.Length;

        public override long Position
        {
            get => position;
            set
            {
                position = (int)Math.Clamp(value, 0, buffer.Length);

                if (blocksToReadAhead > -1 && !buffer.IsLoaded)
                    wakeLoader();
            }
        }

        public override void Flush()
        {
            throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> dest)
        {
            if (isDisposed || dest.IsEmpty)
                return 0;

            if (!buffer.TryAddRef())
                return 0;

            try
            {
                int currentPosition = position;
                int bytesToRead = Math.Min(dest.Length, buffer.Length - currentPosition);

                if (bytesToRead <= 0)
                    return 0;

                if (!buffer.IsLoaded)
                {
                    amountBytesToRead = bytesToRead;

                    try
                    {
                        int startBlock = currentPosition / block_size;
                        int endBlock = (currentPosition + bytesToRead - 1) / block_size;

                        if (!waitForBlocks(startBlock, endBlock))
                            return 0;
                    }
                    finally
                    {
                        amountBytesToRead = 0;
                    }
                }

                buffer.GetSlice(currentPosition, bytesToRead).CopyTo(dest);

                Interlocked.Add(ref position, bytesToRead);

                if (blocksToReadAhead > -1 && !buffer.IsLoaded)
                    wakeLoader();

                return bytesToRead;
            }
            finally
            {
                buffer.Release();
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            switch (origin)
            {
                case SeekOrigin.Begin:
                    Position = offset;
                    break;

                case SeekOrigin.Current:
                    Position += offset;
                    break;

                case SeekOrigin.End:
                    Position = buffer.Length + offset;
                    break;
            }

            return position;
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        private sealed unsafe class SharedBuffer
        {
            public readonly int Length;
            public readonly bool[] BlockLoadedStatus;
            public readonly object SyncLock = new object();

            private nint data;
            private int refCount = 1;
            private int loadedBlockCount;
            private volatile bool isLoaded;

            public bool IsLoaded => isLoaded;

            public SharedBuffer(int length)
            {
                Length = length;

                if (length == 0)
                {
                    BlockLoadedStatus = Array.Empty<bool>();
                    isLoaded = true;
                    GC.SuppressFinalize(this);
                    return;
                }

                int blockCount = (length - 1) / block_size + 1;
                BlockLoadedStatus = new bool[blockCount];
                data = (nint)NativeMemory.Alloc((nuint)length);
            }

            public Span<byte> GetSlice(int start, int length)
            {
                nint ptr = Volatile.Read(ref data);
                Debug.Assert(ptr != 0 || length == 0);
                return length == 0 ? Span<byte>.Empty : new Span<byte>((byte*)ptr + start, length);
            }

            public void MarkBlockLoaded(int blockIndex)
            {
                lock (SyncLock)
                {
                    if (!BlockLoadedStatus[blockIndex])
                    {
                        Volatile.Write(ref BlockLoadedStatus[blockIndex], true);
                        loadedBlockCount++;

                        if (loadedBlockCount == BlockLoadedStatus.Length)
                            isLoaded = true;
                    }

                    Monitor.PulseAll(SyncLock);
                }
            }

            public void AddRef()
            {
                int prev = Interlocked.Increment(ref refCount);
                Debug.Assert(prev > 1);
            }

            public bool TryAddRef()
            {
                while (true)
                {
                    int current = Volatile.Read(ref refCount);
                    if (current <= 0)
                        return false;

                    if (Interlocked.CompareExchange(ref refCount, current + 1, current) == current)
                        return true;
                }
            }

            public void Release()
            {
                if (Interlocked.Decrement(ref refCount) == 0)
                {
                    free();
                    GC.SuppressFinalize(this);
                }
            }

            private void free()
            {
                nint ptr = Interlocked.Exchange(ref data, 0);
                if (ptr != 0)
                    NativeMemory.Free((void*)ptr);
            }

            ~SharedBuffer()
            {
                free();
            }
        }
    }
}
