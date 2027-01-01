using System;
using System.Runtime.InteropServices;
using System.Threading;
using ChaosFramework.Core;
using ChaosFramework.Graphics.Imaging;
using ChaosFramework.Graphics.OpenGl;
using ChaosFramework.Graphics.OpenGl.AssetContainers;
using LibVLCSharp.Shared;
using OpenTK.Graphics.OpenGL;
using SysCol = System.Collections.Generic;

namespace ChaosFramework.Video
{
    public class VideoTexture : Disposable
    {
        const string VLC_BINARY_NAME =
#if OS_WINDOWS
            "libvlc"
#elif OS_LINUX
            "libvlc.so.5"
#else
#error Don't know how to vlc on this platform!
#endif
            ;

        public static readonly LibVLC vlc;

        static int referenceCounter = 5;
        static readonly SysCol.Dictionary<IntPtr, VideoTexture> ptrToObject = [];

        static VideoTexture()
        {
#if OS_LINUX
            IntPtr ResolveLibVlc(
                string libraryName,
                System.Reflection.Assembly assembly,
                System.Runtime.InteropServices.DllImportSearchPath? searchPath
                )
            {
                if (libraryName == "libvlc" && NativeLibrary.TryLoad(
                    VLC_BINARY_NAME,
                    assembly,
                    searchPath,
                    out IntPtr handle
                    ))
                    return handle;

                System.Console.WriteLine($"{nameof(ResolveLibVlc)} did not resolve " + libraryName);
                return IntPtr.Zero;
            }

            NativeLibrary.SetDllImportResolver(typeof(LibVLC).Assembly, ResolveLibVlc);
#endif

            try
            {
                // TODO: figure out a way for offscreen video playback without libX11
                LibVLCSharp.Shared.Core.Initialize();
                vlc = new LibVLC("--no-xlib", "--no-video-title-show");
            }
            catch(Exception ex)
            {
                System.Console.WriteLine($"""
                    Failed to initialize VLC core:
                        {ex.Message}
                        Video playback will be disabled.
                    """);
            }
        }

        [DllImport(VLC_BINARY_NAME, CallingConvention = CallingConvention.Cdecl, EntryPoint = "libvlc_video_set_callbacks")]
        internal static extern void LibVLCVideoSetCallbacks(
            IntPtr mediaPlayer,
            MediaPlayer.LibVLCVideoLockCb lockCallback,
            MediaPlayer.LibVLCVideoUnlockCb unlock,
            MediaPlayer.LibVLCVideoDisplayCb display,
            IntPtr opaque
            );

        unsafe static IntPtr LockVideo(IntPtr opaque, IntPtr planes)
        {
            if (!ptrToObject.TryGetValue(opaque, out VideoTexture self))
                return IntPtr.Zero;

            Monitor.Enter(self.videoPlayer);
            ((IntPtr*)planes)[0] = self.videoBuffer;
            return IntPtr.Zero;
        }

        unsafe static void UnlockVideo(IntPtr opaque, IntPtr picture, IntPtr planes)
        {
            if (!ptrToObject.TryGetValue(opaque, out VideoTexture self))
                return;

            self.needUpdate = true;
            Monitor.Exit(self.videoPlayer);
        }

        static uint VideoSetup(
            ref IntPtr opaque,
            IntPtr chroma,
            ref uint width,
            ref uint height,
            ref uint pitches,
            ref uint lines
            )
        {
            VideoTexture currentObj = ptrToObject[opaque];
            Marshal.Copy(new byte[] { (byte)'B', (byte)'G', (byte)'R', (byte)'A' }, 0, chroma, 4);
            width = currentObj.texWidth == 0 ? currentObj.texWidth = currentObj.dimX = width : currentObj.texWidth;
            height = currentObj.texHeight == 0 ? currentObj.texHeight = currentObj.dimY = height : currentObj.texHeight;
            pitches = 4 * currentObj.texWidth;
            lines = currentObj.texHeight;
            currentObj.formatSet.Set();
            return 1;
        }

        public readonly bool loop;
        public TextureContainer.Entry targetTexture { get; private set; }
        public TextureMagFilter magnificationFilter = TextureMagFilter.Nearest;
        public bool isPlaying { get; private set; }
        public bool firstDataReceived { get; private set; } = false;
        public uint width => dimX;
        public uint height => dimY;
        public float ratio => (float)dimX / dimY;

        readonly Graphics.OpenGl.Graphics graphics;
        readonly System.IO.Stream source;
        readonly IntPtr videoBuffer;
        readonly int videoBufferLength;
        readonly int[] pixelBuffers = new int[2];

        IntPtr thisPtr;
        Media media;
        MediaPlayer videoPlayer;
        AutoResetEvent formatSet;

        uint texWidth, texHeight;
        uint dimX, dimY;
        int currentPixelBufferIndex;
        bool needUpdate = false;
        volatile bool queuePlay = false;

        bool _mute;
        public bool mute
        {
            get { return _mute; }
            set
            {
                _mute = value;
                if (videoPlayer != null)
                    videoPlayer.Mute = value;
            }
        }

        VideoTexture(Graphics.OpenGl.Graphics graphics, uint width, uint height, bool mute, bool loop)
        {
            this.graphics = graphics;
            this.texWidth = width;
            this.texHeight = height;
            this.mute = mute;
            this.loop = loop;

            if (vlc != null)
            {
                videoBuffer = Marshal.AllocHGlobal(videoBufferLength = (int)(width * height * 4));
                GL.GenBuffers(2, pixelBuffers);
                Graphics.OpenGl.Graphics.ThrowErrors();
            }
        }

        /// <param name="source"> The <see cref="VideoTexture"/> becomes owner of the stream and disposes it on destruction. </param>
        public VideoTexture(
            Graphics.OpenGl.Graphics graphics,
            System.IO.Stream source,
            uint width,
            uint height,
            bool mute = true,
            bool loop = true
            ) : this(graphics, width, height, mute, loop)
        {
            this.source = source;
            Build();
        }

        public VideoTexture(
            Graphics.OpenGl.Graphics graphics,
            string sourceFile,
            uint width,
            uint height,
            bool mute = true,
            bool loop = true
            ) : this(graphics, System.IO.File.OpenRead(sourceFile), width, height, mute, loop)
        { }

        public VideoTexture(Graphics.OpenGl.Graphics graphics, System.IO.Stream srcFile, bool mute = true, bool loop = true)
        {
            this.graphics = graphics;
            this.mute = mute;
            this.loop = loop;
            source = srcFile;
            Build();

            if (vlc != null)
            {
                GL.GenBuffers(2, pixelBuffers);
                Graphics.OpenGl.Graphics.ThrowErrors();
                videoBuffer = Marshal.AllocHGlobal(videoBufferLength = (int)(texWidth * texHeight * 4));
            }
        }

        void RefreshTexture()
        {
            Texture CreateCanvas(TextureContainer.Key _, TextureContainer.CancellationToken __)
                => vlc == null
                    ? Texture.FromBitmap(
                        graphics.dispatcher,
                        // TODO: some sort of playback failure icon
                        new Rgba8Image(
                            texWidth,
                            texHeight,
                            new Rgba8(0x00, 0x00, 0x00, 0xFF)
                            )
                        )
                    : new Texture(
                        graphics.dispatcher,
                        new Texture.Parameters(
                            (int)texWidth,
                            (int)texHeight,
                            pixelType: PixelType.UnsignedByte,
                            pixelFormat: PixelFormat.Bgra,
                            internalFormat: PixelInternalFormat.Rgba,
                            minFilter: TextureMinFilter.Linear
                            )
                        );

            static void DestroyCanvas(Texture tex)
                => tex.Dispose();

            if (targetTexture == null)
                targetTexture = TextureContainer.Entry.Mock(CreateCanvas, DestroyCanvas);
            else
                targetTexture.RefreshContent();
        }

        void Build()
        {
            if (vlc == null)
            {
                // create fallback texture
                RefreshTexture();
                return;
            }

            bool error = true;
            try
            {
                formatSet = new AutoResetEvent(false);
                videoPlayer?.Media.Dispose();
                videoPlayer?.Dispose();
                media?.Dispose();

                media = new Media(vlc, source);
                videoPlayer = new MediaPlayer(media);

                void EndReached(object sender, EventArgs e)
                {
                    queuePlay = true;
                }

                if (loop)
                    videoPlayer.EndReached += EndReached;

                if (ptrToObject.TryGetValue(thisPtr, out VideoTexture pointedTo))
                    if (pointedTo == this)
                        ptrToObject.Remove(thisPtr);
                    else
                        throw new Exception("Video texture self pointer corrupted");

                thisPtr = new IntPtr(referenceCounter++);
                ptrToObject[thisPtr] = this;
                LibVLCVideoSetCallbacks(videoPlayer.NativeReference, LockVideo, UnlockVideo, null, thisPtr);
                videoPlayer.SetVideoFormatCallbacks(VideoSetup, null);
                videoPlayer.Mute = mute;
                if (!videoPlayer.Play())
                    throw new Exception("Can't play!");

                formatSet.WaitOne();
                RefreshTexture();
                error = false;
            }
            finally
            {
                if (error)
                    throw new Exception("Could not build video texture.\nThis may have been caused by exceptions in unmanaged code.");
            }
        }

        public void Play()
        {
            videoPlayer?.Play();
            isPlaying = true;
        }

        public void Stop()
        {
            videoPlayer?.Stop();
            isPlaying = false;
        }

        public void Pause()
        {
            videoPlayer?.Pause();
            isPlaying = false;
        }

        public unsafe void Update(bool forceWait = false)
        {
            if (vlc == null)
                return;

            if (forceWait)
                Monitor.Enter(videoPlayer);

            if (forceWait || Monitor.TryEnter(videoPlayer))
            {
                if (needUpdate && !disposed)
                {
                    currentPixelBufferIndex = (currentPixelBufferIndex + 1) % 2;
                    int otherPixelBufferIndex = (currentPixelBufferIndex + 1) % 2;
                    Graphics.OpenGl.Graphics.ThrowErrors();
                    GL.BindTexture(TextureTarget.Texture2D, targetTexture.content.textureIndex);
                    Graphics.OpenGl.Graphics.ThrowErrors();
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)magnificationFilter);
                    Graphics.OpenGl.Graphics.ThrowErrors();
                    if (firstDataReceived)
                    {
                        GL.BindBuffer(BufferTarget.PixelUnpackBuffer, pixelBuffers[currentPixelBufferIndex]);
                        Graphics.OpenGl.Graphics.ThrowErrors();
                        GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, (int)texWidth, (int)texHeight, PixelFormat.Bgra, PixelType.UnsignedByte, IntPtr.Zero);
                        Graphics.OpenGl.Graphics.ThrowErrors();
                    }

                    GL.BindBuffer(BufferTarget.PixelUnpackBuffer, pixelBuffers[otherPixelBufferIndex]);
                    Graphics.OpenGl.Graphics.ThrowErrors();
                    GL.BufferData(BufferTarget.PixelUnpackBuffer, videoBufferLength, IntPtr.Zero, BufferUsageHint.StreamDraw);
                    Graphics.OpenGl.Graphics.ThrowErrors();

                    IntPtr ptr = GL.MapBuffer(BufferTarget.PixelUnpackBuffer, BufferAccess.WriteOnly);
                    Graphics.OpenGl.Graphics.ThrowErrors();
                    if (ptr != IntPtr.Zero)
                    {
                        firstDataReceived = true;
                        for (int y = 0; y < texHeight; y++)
                            NativeMemory.Copy(
                                (void*)IntPtr.Add(videoBuffer, (int)(4 * texWidth * y)),
                                (void*)IntPtr.Add(ptr, (int)(4 * texWidth * (texHeight - y - 1))),
                                texWidth * 4
                                );
                    }
                    GL.UnmapBuffer(BufferTarget.PixelUnpackBuffer);
                    Graphics.OpenGl.Graphics.ThrowErrors();
                    GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
                    Graphics.OpenGl.Graphics.ThrowErrors();

                    GL.BindTexture(TextureTarget.Texture2D, 0);
                    Graphics.OpenGl.Graphics.ThrowErrors();
                }
                Monitor.Exit(videoPlayer);
            }

            if (queuePlay)
            {
                queuePlay = false;
                Build();
                videoPlayer.Play();
            }
        }

        protected override void DoDispose()
        {
            if (vlc != null)
            {
                LibVLCVideoSetCallbacks(videoPlayer.NativeReference, null, null, null, IntPtr.Zero);
                videoPlayer.Stop();
                videoPlayer.Dispose();
                media.Dispose();
                Marshal.FreeHGlobal(videoBuffer);
                GL.DeleteBuffers(2, pixelBuffers);
                Graphics.OpenGl.Graphics.ThrowErrors();
                ptrToObject.Remove(thisPtr);
            }
            targetTexture.content?.Dispose();
            source.Dispose();
            base.DoDispose();
        }
    }
}
