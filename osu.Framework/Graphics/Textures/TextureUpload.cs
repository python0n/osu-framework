// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using JetBrains.Annotations;
using osu.Framework.Extensions.ImageExtensions;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using StbiSharp;

namespace osu.Framework.Graphics.Textures
{
    /// <summary>
    /// Low level class for queueing texture uploads to the GPU.
    /// Should be manually disposed if not queued for upload via <see cref="Texture.SetData(ITextureUpload)"/>.
    /// </summary>
    public class TextureUpload : ITextureUpload
    {
        /// <summary>
        /// The target mipmap level to upload into.
        /// </summary>
        public int Level { get; set; }

        /// <summary>
        /// The target bounds for this upload. If not specified, will assume to be (0, 0, width, height).
        /// </summary>
        public RectangleI Bounds { get; set; }

        public ReadOnlySpan<Rgba32> Data
        {
            get
            {
                if (Volatile.Read(ref disposed) != 0)
                    return ReadOnlySpan<Rgba32>.Empty;

                if (stbiImage != null)
                    return MemoryMarshal.Cast<byte, Rgba32>(stbiImage.Data);

                return pixelMemory.Span;
            }
        }

        public int Width { get; }

        public int Height { get; }

        /// <summary>
        /// The backing texture. A handle is kept to avoid early GC.
        /// </summary>
        private readonly Image<Rgba32> image;

        private readonly StbiImage stbiImage;

        private ReadOnlyPixelMemory<Rgba32> pixelMemory;

        /// <summary>
        /// Create an upload from a <see cref="TextureUpload"/>. This is the preferred method.
        /// </summary>
        /// <param name="image">The texture to upload.</param>
        public TextureUpload(Image<Rgba32> image)
        {
            this.image = image;
            pixelMemory = image.CreateReadOnlyPixelMemory();
            Width = image.Width;
            Height = image.Height;
        }

        /// <summary>
        /// Create an upload from an arbitrary image stream.
        /// Note that this bypasses per-platform image loading optimisations.
        /// Use <see cref="TextureLoaderStore"/> as provided from GameHost where possible.
        /// </summary>
        /// <param name="stream">The image content.</param>
        public TextureUpload(Stream stream)
        {
            if (tryLoadUsingStbi(stream, out StbiImage loaded))
            {
                stbiImage = loaded;
                Width = loaded.Width;
                Height = loaded.Height;
                return;
            }

            image = Image.Load<Rgba32>(DECODER_OPTIONS, stream);
            pixelMemory = image.CreateReadOnlyPixelMemory();
            Width = image.Width;
            Height = image.Height;
        }

        private static volatile bool stbiNotFound;

        internal static readonly DecoderOptions DECODER_OPTIONS = new DecoderOptions
        {
            Configuration = new SixLabors.ImageSharp.Configuration(
                new PngConfigurationModule(),
                new JpegConfigurationModule(),
                new GifConfigurationModule(),
                new BmpConfigurationModule(),
                new WebpConfigurationModule()
            )
        };

        internal static Image<TPixel> LoadFromStream<TPixel>(Stream stream) where TPixel : unmanaged, IPixel<TPixel>
        {
            if (tryLoadUsingStbi(stream, out StbiImage loaded))
            {
                using (loaded)
                    return Image.LoadPixelData(MemoryMarshal.Cast<byte, TPixel>(loaded.Data), loaded.Width, loaded.Height);
            }

            return Image.Load<TPixel>(DECODER_OPTIONS, stream);
        }

        private static unsafe bool tryLoadUsingStbi(Stream stream, [CanBeNull] out StbiImage stbiImage)
        {
            stbiImage = null;
            if (stbiNotFound || !stream.CanSeek)
                return false;

            long initialPos = stream.Position;
            long remainingLong = stream.Length - initialPos;

            if (remainingLong <= 0 || remainingLong > int.MaxValue)
                return false;

            int remaining = (int)remainingLong;

            try
            {
                if (stream is MemoryStream memoryStream && memoryStream.TryGetBuffer(out ArraySegment<byte> segment))
                {
                    stbiImage = Stbi.LoadFromMemory(segment.AsSpan((int)initialPos, remaining), 4);
                    stream.Position = stream.Length;
                    return true;
                }

                byte* buffer = (byte*)NativeMemory.Alloc((nuint)remaining);

                try
                {
                    var span = new Span<byte>(buffer, remaining);
                    stream.ReadExactly(span);
                    stbiImage = Stbi.LoadFromMemory(span, 4);
                    return true;
                }
                finally
                {
                    NativeMemory.Free(buffer);
                }
            }
            catch (Exception e)
            {
                if (e is DllNotFoundException)
                    stbiNotFound = true;

                Logger.Log($"Texture could not be loaded via STB; falling back to ImageSharp: {e.Message}");
                stream.Position = initialPos;
            }

            return false;
        }

        /// <summary>
        /// Create an empty upload. Used by <see cref="IFrameBuffer"/> for initialisation.
        /// </summary>
        internal TextureUpload()
        {
        }

        #region IDisposable Support

        private int disposed;

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool isDisposing)
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            image?.Dispose();
            pixelMemory.Dispose();
            stbiImage?.Dispose();
        }

        #endregion
    }
}
