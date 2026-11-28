using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Easel.Visuals;
using Timer = System.Windows.Forms.Timer;

namespace Gallery.Controls;

/// <summary>An Easel visual that decodes H.264 into RGB32 frames with Media Foundation's Source Reader and paints them with GDI+.</summary>
public sealed class VideoView : VisualElement
{
    private const int MfVersion = 0x00020070;
    private const int VtI8 = 20;
    private const int VtUi8 = 21;
    private const int AllStreams = unchecked((int)0xFFFFFFFE);
    private const int FirstVideoStream = unchecked((int)0xFFFFFFFC);
    private const int FirstAudioStream = unchecked((int)0xFFFFFFFD);
    private const int MediaSourceStream = unchecked((int)0xFFFFFFFF);
    private const int EndOfStream = 0x2;
    private const int WaveFormatPcm = 1;
    private const int TimeMs = 1;
    private const int TimeSamples = 2;
    private const int TimeBytes = 4;
    private const uint WaveMapper = unchecked((uint)-1);
    private const uint WaveHeaderDone = 0x1;
    private const uint WaveHeaderPrepared = 0x2;

    private static Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static Guid SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static Guid VideoMajor = new("73646976-0000-0010-8000-00AA00389B71");
    private static Guid Rgb32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static Guid PresentationDuration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static Guid EnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static Guid AudioMajor = new("73647561-0000-0010-8000-00AA00389B71");
    private static Guid PcmSubtype = new("00000001-0000-0010-8000-00AA00389B71");
    private static Guid AudioChannels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static Guid AudioSampleRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static Guid AudioBits = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static Guid AudioBlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static Guid AudioAvgBytes = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");

    private readonly object _frameGate = new();
    private readonly object _audioGate = new();
    private readonly Timer _present = new() { Interval = 33 };
    private readonly ManualResetEventSlim _resume = new(true);

    private Bitmap? _frame;
    private float _volume = 0.75f;
    private Thread? _decodeThread;
    private Thread? _audioThread;
    private string? _sourcePath;
    private readonly ManualResetEventSlim _audioReady = new(false);
    private readonly List<AudioBuffer> _audioBuffers = [];
    private IntPtr _waveOut;
    private volatile bool _audioActive;
    private int _audioSampleRate = 48000;
    private int _audioBlockAlign = 4;
    private long _audioBaseTicks;
    private long _audioClockTicks;
    private long _audioSeekTicks = -1;
    private long _durationTicks;
    private long _positionTicks;
    private long _seekTicks = -1;
    private int _frameReady;
    private volatile bool _stop;
    private volatile bool _paused;
    private volatile bool _playing;
    private bool _disposed;

    /// <summary>Raised when the media is open and the first frame is about to be read.</summary>
    public event EventHandler? MediaOpened;

    /// <summary>Raised when playback reaches the end of the stream.</summary>
    public event EventHandler? PlaybackEnded;

    /// <summary>Raised when the media backend reports an error.</summary>
    public event EventHandler<string>? MediaFailed;

    /// <summary>Creates the video surface and starts presenting decoded frames.</summary>
    public VideoView()
    {
        _present.Tick += OnPresentTick;
        _present.Start();
    }

    /// <summary>The duration reported by the media source.</summary>
    public TimeSpan Duration => TimeSpan.FromTicks(Interlocked.Read(ref _durationTicks));

    /// <summary>Whether playback is currently running.</summary>
    public bool IsPlaying => _playing && !_paused;

    /// <summary>The current playback position; assigning seeks the source.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public TimeSpan Position
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _positionTicks));
        set
        {
            var ticks = Math.Max(0, value.Ticks);
            Interlocked.Exchange(ref _seekTicks, ticks);
            Interlocked.Exchange(ref _audioSeekTicks, ticks);
        }
    }

    /// <summary>The audio volume, from 0 to 1.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float Volume
    {
        get => _volume;
        set
        {
            _volume = value;
            if (_waveOut != IntPtr.Zero)
            {
                var level = (uint)(Math.Clamp(value, 0f, 1f) * 0xFFFF);
                _ = waveOutSetVolume(_waveOut, level | (level << 16));
            }
        }
    }

    /// <summary>Opens <paramref name="path"/> and starts decoding.</summary>
    /// <param name="path">A local media file path.</param>
    public void Open(string path)
    {
        if (_disposed)
        {
            return;
        }

        StartDecode(path);
    }

    /// <summary>Starts or resumes playback.</summary>
    public void Play()
    {
        if (!_playing && _decodeThread is not { IsAlive: true } && _sourcePath is { } source)
        {
            // 片段播完后再按 Play：重新开解码线程，并从当前/零点位置继续。
            var start = Interlocked.Read(ref _seekTicks);
            if (start < 0)
            {
                start = Interlocked.Read(ref _positionTicks);
            }

            StartDecode(source);
            Interlocked.Exchange(ref _seekTicks, start);
            Interlocked.Exchange(ref _audioSeekTicks, start);
        }

        _paused = false;
        _playing = true;
        _resume.Set();
        if (_waveOut != IntPtr.Zero)
        {
            _ = waveOutRestart(_waveOut);
        }
    }

    /// <summary>Pauses playback and keeps the current frame.</summary>
    public void Pause()
    {
        _paused = true;
        _playing = false;
        _resume.Reset();
        if (_waveOut != IntPtr.Zero)
        {
            _ = waveOutPause(_waveOut);
        }
    }

    private void Shutdown()
    {
        _stop = true;
        _resume.Set();
        _audioReady.Set();
        var thread = _decodeThread;
        _decodeThread = null;
        var audioThread = _audioThread;
        _audioThread = null;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            _ = thread.Join(1000);
        }

        if (audioThread is not null && audioThread != Thread.CurrentThread)
        {
            _ = audioThread.Join(1000);
        }

        CloseAudio();
        _audioActive = false;

        _playing = false;
        _paused = false;
        lock (_frameGate)
        {
            _frame?.Dispose();
            _frame = null;
        }

        Interlocked.Exchange(ref _durationTicks, 0);
        Interlocked.Exchange(ref _positionTicks, 0);
        Interlocked.Exchange(ref _seekTicks, -1);
    }

    /// <summary>Starts Media Foundation once for the process.</summary>
    internal static bool StartupRuntime()
    {
        if (Interlocked.Exchange(ref _runtimeStarted, 1) != 0)
        {
            return true;
        }

        return MFStartup(MfVersion, 0) >= 0;
    }

    /// <summary>Shuts Media Foundation down after the last player.</summary>
    internal static void ShutdownRuntime()
    {
        if (Interlocked.Exchange(ref _runtimeStarted, 0) != 0)
        {
            _ = MFShutdown();
        }
    }

    /// <inheritdoc />
    protected override void OnRender(Graphics graphics)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        using (var black = new SolidBrush(Color.Black))
        {
            graphics.FillRectangle(black, 0, 0, width, height);
        }

        lock (_frameGate)
        {
            if (_frame is not { } frame || width <= 0 || height <= 0)
            {
                return;
            }

            var scale = Math.Min(width / frame.Width, height / frame.Height);
            var drawWidth = frame.Width * scale;
            var drawHeight = frame.Height * scale;
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            graphics.DrawImage(
                frame,
                new RectangleF((width - drawWidth) / 2f, (height - drawHeight) / 2f, drawWidth, drawHeight));
        }
    }

    /// <summary>Stops decoding and releases the last decoded frame.</summary>
    public void Stop() => Shutdown();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _present.Stop();
            _present.Dispose();
            Shutdown();
        }

        base.Dispose(disposing);
    }

    private void OnPresentTick(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _frameReady, 0) != 0)
        {
            InvalidateVisual();
        }
    }

    private void StartDecode(string path)
    {
        Shutdown();
        _sourcePath = path;
        _stop = false;
        _paused = false;
        _audioReady.Reset();
        var audioThread = new Thread(() => AudioLoop(path))
        {
            IsBackground = true,
            Name = "Easel MF audio",
        };
        audioThread.SetApartmentState(ApartmentState.MTA);
        _audioThread = audioThread;
        audioThread.Start();
        var thread = new Thread(() => DecodeLoop(path))
        {
            IsBackground = true,
            Name = "Easel MF video",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        _decodeThread = thread;
        thread.Start();
    }

    private void DecodeLoop(string path)
    {
        IMFSourceReader? reader = null;
        IMFMediaType? outputType = null;
        try
        {
            _ = CoInitializeEx(IntPtr.Zero, 0);
            if (!StartupRuntime())
            {
                RaiseFailed("Media Foundation unavailable");
                return;
            }

            var url = new Uri(path).AbsoluteUri;
            IMFAttributes? attributes = null;
            if (MFCreateAttributes(out attributes, 1) >= 0 && attributes is not null)
            {
                var key = EnableVideoProcessing;
                _ = attributes.SetUINT32(ref key, 1);
            }

            var hr = MFCreateSourceReaderFromURL(url, attributes, out reader);
            if (attributes is not null)
            {
                _ = Marshal.ReleaseComObject(attributes);
            }

            if (hr < 0 || reader is null)
            {
                RaiseFailed($"MFCreateSourceReaderFromURL 0x{hr:X8}");
                return;
            }

            _ = reader.SetStreamSelection(AllStreams, false);
            _ = reader.SetStreamSelection(FirstVideoStream, true);

            var width = 0;
            var height = 0;
            var stride = 0;
            if (reader.GetNativeMediaType(FirstVideoStream, 0, out var native) >= 0 && native is not null)
            {
                if (native.GetUINT64(ref FrameSize, out var packed) >= 0)
                {
                    width = (int)(packed >> 32);
                    height = (int)(packed & 0xFFFFFFFF);
                }

                if (native.GetUINT32(ref DefaultStride, out var declared) >= 0)
                {
                    stride = unchecked((int)declared);
                }

                _ = Marshal.ReleaseComObject(native);
            }

            hr = MFCreateMediaType(out outputType);
            if (hr < 0 || outputType is null)
            {
                RaiseFailed($"MFCreateMediaType 0x{hr:X8}");
                return;
            }

            _ = outputType.SetGUID(ref MajorType, ref VideoMajor);
            _ = outputType.SetGUID(ref SubType, ref Rgb32);
            hr = reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, outputType);
            if (hr < 0)
            {
                RaiseFailed($"SetCurrentMediaType 0x{hr:X8}");
                return;
            }

            if (reader.GetCurrentMediaType(FirstVideoStream, out var current) >= 0 && current is not null)
            {
                if (current.GetUINT64(ref FrameSize, out var packed) >= 0)
                {
                    width = (int)(packed >> 32);
                    height = (int)(packed & 0xFFFFFFFF);
                }

                if (current.GetUINT32(ref DefaultStride, out var declared) >= 0)
                {
                    stride = unchecked((int)declared);
                }

                _ = Marshal.ReleaseComObject(current);
            }

            if (width <= 0 || height <= 0)
            {
                RaiseFailed("Media has no video stream");
                return;
            }

            if (stride == 0)
            {
                stride = width * 4;
            }

            var duration = new PropVariant();
            var durationHr = reader.GetPresentationAttribute(MediaSourceStream, ref PresentationDuration, out duration);
            if (durationHr >= 0 && TryTicks(duration, out var ticks))
            {
                Interlocked.Exchange(ref _durationTicks, ticks);
            }

            _ = _audioReady.Wait(500);
            Raise(() => MediaOpened?.Invoke(this, EventArgs.Empty));
            _playing = true;

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var firstTimestamp = -1L;
            while (!_stop)
            {
                if (_paused)
                {
                    _ = _resume.Wait(50);
                    firstTimestamp = -1;
                    clock.Restart();
                    continue;
                }

                var seek = Interlocked.Exchange(ref _seekTicks, -1);
                if (seek >= 0)
                {
                    var type = Guid.Empty;
                    var position = new PropVariant { VariantType = VtI8, Int64 = seek };
                    _ = reader.SetCurrentPosition(ref type, ref position);
                    _ = reader.Flush(FirstVideoStream);
                    firstTimestamp = -1;
                    clock.Restart();
                    Interlocked.Exchange(ref _positionTicks, seek);
                }

                hr = reader.ReadSample(FirstVideoStream, 0, out _, out var flags, out var timestamp, out var sample);
                if (hr < 0)
                {
                    RaiseFailed($"ReadSample 0x{hr:X8}");
                    return;
                }

                if ((flags & EndOfStream) != 0)
                {
                    _playing = false;
                    Raise(() => PlaybackEnded?.Invoke(this, EventArgs.Empty));
                    return;
                }

                if (sample is null)
                {
                    continue;
                }

                try
                {
                    var convertHr = sample.ConvertToContiguousBuffer(out var buffer);
                    if (convertHr < 0 || buffer is null)
                    {
                        var countHr = sample.GetBufferCount(out var bufferCount);
                        if (countHr >= 0 && bufferCount > 0)
                        {
                            _ = sample.GetBufferByIndex(0, out buffer);
                        }
                    }

                    if (buffer is not null)
                    {
                        try
                        {
                            var lockHr = buffer.Lock(out var data, out _, out var length);
                            if (lockHr >= 0)
                            {
                                try
                                {
                                    CopyFrame(data, length, width, height, stride);
                                    Interlocked.Exchange(ref _positionTicks, timestamp);
                                }
                                finally
                                {
                                    _ = buffer.Unlock();
                                }
                            }
                        }
                        finally
                        {
                            _ = Marshal.ReleaseComObject(buffer);
                        }
                    }
                }
                finally
                {
                    _ = Marshal.ReleaseComObject(sample);
                }

                if (firstTimestamp < 0)
                {
                    firstTimestamp = timestamp;
                    clock.Restart();
                }

                if (_audioActive)
                {
                    while (!_stop && !_paused && _audioActive && Interlocked.Read(ref _audioClockTicks) < timestamp)
                    {
                        Thread.Sleep(2);
                    }
                }
                else
                {
                    var target = timestamp - firstTimestamp;
                    while (!_stop && !_paused && clock.ElapsedTicks < target)
                    {
                        var remaining = (target - clock.ElapsedTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
                        Thread.Sleep(remaining > 0.002 ? 2 : 0);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            RaiseFailed(exception.Message);
        }
        finally
        {
            if (outputType is not null)
            {
                _ = Marshal.ReleaseComObject(outputType);
            }

            if (reader is not null)
            {
                _ = Marshal.ReleaseComObject(reader);
            }
        }
    }

    // Zero-dependency audio: MF Source Reader decodes AAC to PCM, WinMM waveOut plays it.
    private void AudioLoop(string path)
    {
        IMFSourceReader? reader = null;
        IMFMediaType? outputType = null;
        try
        {
            _ = CoInitializeEx(IntPtr.Zero, 0);
            if (!StartupRuntime())
            {
                return;
            }

            var url = new Uri(path).AbsoluteUri;
            var readerHr = MFCreateSourceReaderFromURL(url, null, out reader);
            if (readerHr < 0 || reader is null)
            {
                return;
            }

            _ = reader.SetStreamSelection(AllStreams, false);
            _ = reader.SetStreamSelection(FirstAudioStream, true);

            var channels = 2;
            var rate = 48000;
            if (reader.GetNativeMediaType(FirstAudioStream, 0, out var native) >= 0 && native is not null)
            {
                if (native.GetUINT32(ref AudioChannels, out var declaredChannels) >= 0 && declaredChannels > 0)
                {
                    channels = (int)declaredChannels;
                }

                if (native.GetUINT32(ref AudioSampleRate, out var declaredRate) >= 0 && declaredRate > 0)
                {
                    rate = (int)declaredRate;
                }

                _ = Marshal.ReleaseComObject(native);
            }

            var configured = false;
            foreach (var candidateRate in new[] { rate, 48000, 44100 }.Distinct())
            {
                if (MFCreateMediaType(out outputType) < 0 || outputType is null)
                {
                    break;
                }

                _ = outputType.SetGUID(ref MajorType, ref AudioMajor);
                _ = outputType.SetGUID(ref SubType, ref PcmSubtype);
                _ = outputType.SetUINT32(ref AudioChannels, (uint)channels);
                _ = outputType.SetUINT32(ref AudioSampleRate, (uint)candidateRate);
                _ = outputType.SetUINT32(ref AudioBits, 16);
                _ = outputType.SetUINT32(ref AudioBlockAlign, (uint)(channels * 2));
                _ = outputType.SetUINT32(ref AudioAvgBytes, (uint)(candidateRate * channels * 2));
                if (reader.SetCurrentMediaType(FirstAudioStream, IntPtr.Zero, outputType) >= 0)
                {
                    rate = candidateRate;
                    configured = true;
                    break;
                }

                _ = Marshal.ReleaseComObject(outputType);
                outputType = null;
            }

            if (!configured)
            {
                return;
            }

            _audioSampleRate = rate;
            _audioBlockAlign = channels * 2;
            var opened = OpenWaveOut(rate, channels);
            if (!opened)
            {
                return;
            }

            _audioActive = true;
            _audioReady.Set();

            var ended = false;
            while (!_stop)
            {
                if (_paused)
                {
                    _ = _resume.Wait(20);
                    continue;
                }

                var seek = Interlocked.Exchange(ref _audioSeekTicks, -1);
                if (seek >= 0)
                {
                    SeekAudio(reader, seek);
                }

                var buffer = GetFreeAudioBuffer();
                if (buffer is null)
                {
                    UpdateAudioClock();
                    Thread.Sleep(2);
                    continue;
                }

                var filled = FillAudioBuffer(reader, buffer, out ended);
                if (filled > 0)
                {
                    QueueAudioBuffer(buffer, filled);
                }

                UpdateAudioClock();
                if (ended)
                {
                    while (!_stop && HasQueuedAudio())
                    {
                        UpdateAudioClock();
                        Thread.Sleep(10);
                    }

                    break;
                }
            }
        }
        catch (Exception)
        {
            // 音频失败只让视频静音，不影响画面。
        }
        finally
        {
            _audioReady.Set();
            _audioActive = false;
            if (outputType is not null)
            {
                _ = Marshal.ReleaseComObject(outputType);
            }

            if (reader is not null)
            {
                _ = Marshal.ReleaseComObject(reader);
            }

            CloseAudio();
        }
    }

    private bool OpenWaveOut(int rate, int channels)
    {
        CloseAudio();
        var format = new WaveFormatEx
        {
            FormatTag = WaveFormatPcm,
            Channels = (ushort)channels,
            SamplesPerSecond = (uint)rate,
            AvgBytesPerSecond = (uint)(rate * channels * 2),
            BlockAlign = (ushort)(channels * 2),
            BitsPerSample = 16,
            ExtraSize = 0,
        };

        if (waveOutOpen(out var handle, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0) != 0)
        {
            return false;
        }

        _waveOut = handle;
        var bufferSize = Math.Max(format.BlockAlign * 1024, rate * channels * 2 / 5);
        for (var index = 0; index < 4; index++)
        {
            _audioBuffers.Add(new AudioBuffer
            {
                Data = Marshal.AllocHGlobal(bufferSize),
                HeaderPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHeader>()),
                Size = bufferSize,
            });
        }

        var level = (uint)(Math.Clamp(_volume, 0f, 1f) * 0xFFFF);
        _ = waveOutSetVolume(_waveOut, level | (level << 16));
        return true;
    }

    private void CloseAudio()
    {
        lock (_audioGate)
        {
            if (_waveOut != IntPtr.Zero)
            {
                _ = waveOutReset(_waveOut);
                foreach (var buffer in _audioBuffers)
                {
                    if (buffer.Prepared)
                    {
                        _ = waveOutUnprepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf<WaveHeader>());
                    }
                }

                _ = waveOutClose(_waveOut);
                _waveOut = IntPtr.Zero;
            }

            foreach (var buffer in _audioBuffers)
            {
                if (buffer.Data != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer.Data);
                    buffer.Data = IntPtr.Zero;
                }

                if (buffer.HeaderPointer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer.HeaderPointer);
                    buffer.HeaderPointer = IntPtr.Zero;
                }
            }

            _audioBuffers.Clear();
        }
    }

    private void SeekAudio(IMFSourceReader reader, long ticks)
    {
        if (_waveOut != IntPtr.Zero)
        {
            _ = waveOutReset(_waveOut);
        }

        foreach (var buffer in _audioBuffers)
        {
            if (buffer.Prepared)
            {
                _ = waveOutUnprepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf<WaveHeader>());
                buffer.Prepared = false;
            }

            buffer.Queued = false;
        }

        var type = Guid.Empty;
        var position = new PropVariant { VariantType = VtI8, Int64 = ticks };
        _ = reader.SetCurrentPosition(ref type, ref position);
        _ = reader.Flush(FirstAudioStream);
        _audioBaseTicks = ticks;
        Interlocked.Exchange(ref _audioClockTicks, ticks);
    }

    private AudioBuffer? GetFreeAudioBuffer()
    {
        foreach (var buffer in _audioBuffers)
        {
            if (!buffer.Queued)
            {
                return buffer;
            }

            var header = Marshal.PtrToStructure<WaveHeader>(buffer.HeaderPointer);
            if ((header.Flags & WaveHeaderDone) != 0)
            {
                if (buffer.Prepared)
                {
                    _ = waveOutUnprepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf<WaveHeader>());
                    buffer.Prepared = false;
                }

                buffer.Queued = false;
                return buffer;
            }
        }

        return null;
    }

    private int FillAudioBuffer(IMFSourceReader reader, AudioBuffer buffer, out bool ended)
    {
        ended = false;
        var written = 0;
        while (written < buffer.Size)
        {
            var hr = reader.ReadSample(FirstAudioStream, 0, out _, out var flags, out _, out var sample);
            if (hr < 0)
            {
                ended = true;
                break;
            }

            if ((flags & EndOfStream) != 0)
            {
                ended = true;
                break;
            }

            if (sample is null)
            {
                continue;
            }

            try
            {
                var convertHr = sample.ConvertToContiguousBuffer(out var mediaBuffer);
                if (convertHr < 0 || mediaBuffer is null)
                {
                    _ = sample.GetBufferCount(out var count);
                    if (count > 0)
                    {
                        _ = sample.GetBufferByIndex(0, out mediaBuffer);
                    }
                }

                if (mediaBuffer is null)
                {
                    continue;
                }

                if (mediaBuffer.Lock(out var data, out _, out var length) < 0)
                {
                    _ = Marshal.ReleaseComObject(mediaBuffer);
                    continue;
                }

                try
                {
                    var copy = Math.Min(length, buffer.Size - written);
                    if (copy > 0)
                    {
                        var destination = IntPtr.Add(buffer.Data, written);
                        var temp = new byte[copy];
                        Marshal.Copy(data, temp, 0, copy);
                        Marshal.Copy(temp, 0, destination, copy);
                        written += copy;
                    }
                }
                finally
                {
                    _ = mediaBuffer.Unlock();
                    _ = Marshal.ReleaseComObject(mediaBuffer);
                }
            }
            finally
            {
                _ = Marshal.ReleaseComObject(sample);
            }
        }

        if (ended && written < buffer.Size)
        {
            // 末尾补静音，让最后一帧也能完整播出。
            for (var offset = written; offset < buffer.Size; offset += 4096)
            {
                var count = Math.Min(4096, buffer.Size - offset);
                var silence = new byte[count];
                Marshal.Copy(silence, 0, IntPtr.Add(buffer.Data, offset), count);
            }
        }

        return written;
    }

    private void QueueAudioBuffer(AudioBuffer buffer, int length)
    {
        var header = new WaveHeader
        {
            Data = buffer.Data,
            BufferLength = (uint)length,
            Flags = 0,
        };
        Marshal.StructureToPtr(header, buffer.HeaderPointer, false);
        if (waveOutPrepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf<WaveHeader>()) != 0)
        {
            return;
        }

        buffer.Prepared = true;
        if (waveOutWrite(_waveOut, buffer.HeaderPointer, Marshal.SizeOf<WaveHeader>()) == 0)
        {
            buffer.Queued = true;
            return;
        }

        // 写入失败时立刻还原本地状态，下一轮还能复用这块缓冲。
        _ = waveOutUnprepareHeader(_waveOut, buffer.HeaderPointer, Marshal.SizeOf<WaveHeader>());
        buffer.Prepared = false;
    }

    private bool HasQueuedAudio()
    {
        foreach (var buffer in _audioBuffers)
        {
            if (!buffer.Queued)
            {
                continue;
            }

            var header = Marshal.PtrToStructure<WaveHeader>(buffer.HeaderPointer);
            if ((header.Flags & WaveHeaderDone) == 0)
            {
                return true;
            }

            buffer.Queued = false;
        }

        return false;
    }

    private void UpdateAudioClock()
    {
        if (_waveOut == IntPtr.Zero || _audioSampleRate <= 0)
        {
            return;
        }

        var time = new MmTime { Type = TimeBytes };
        var hr = waveOutGetPosition(_waveOut, ref time, Marshal.SizeOf<MmTime>());
        if (hr != 0)
        {
            time = new MmTime { Type = TimeMs };
            hr = waveOutGetPosition(_waveOut, ref time, Marshal.SizeOf<MmTime>());
        }


        if (hr == 0)
        {
            var ticks = time.Type == TimeMs
                ? _audioBaseTicks + (long)time.Value * 10_000L
                : _audioBaseTicks + (long)time.Value / Math.Max(1, _audioBlockAlign) * 10_000_000L / _audioSampleRate;
            Interlocked.Exchange(ref _audioClockTicks, ticks);
        }
        else
        {
            // 设备不支持位置查询：退回视频自己的时钟，音频继续播放。
            _audioActive = false;
        }
    }

    private void CopyFrame(IntPtr data, int length, int width, int height, int stride)
    {
        var absoluteStride = Math.Abs(stride);
        var rowBytes = width * 4;
        lock (_frameGate)
        {
            if (_frame is null || _frame.Width != width || _frame.Height != height)
            {
                _frame?.Dispose();
                _frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            }

            var bits = _frame.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                PixelFormat.Format32bppRgb);
            var row = new byte[rowBytes];
            try
            {
                for (var y = 0; y < height; y++)
                {
                    var sourceRow = stride >= 0 ? y : height - 1 - y;
                    var sourceOffset = sourceRow * absoluteStride;
                    if (sourceOffset + rowBytes > length)
                    {
                        break;
                    }

                    Marshal.Copy(IntPtr.Add(data, sourceOffset), row, 0, rowBytes);
                    Marshal.Copy(row, 0, IntPtr.Add(bits.Scan0, y * bits.Stride), rowBytes);
                }
            }
            finally
            {
                _frame.UnlockBits(bits);
            }
        }

        Interlocked.Exchange(ref _frameReady, 1);
    }

    private static bool TryTicks(PropVariant value, out long ticks)
    {
        if (value.VariantType is VtI8 or VtUi8)
        {
            ticks = value.Int64;
            return ticks > 0;
        }

        ticks = 0;
        return false;
    }

    private void Raise(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (Surface is { } surface)
        {
            try
            {
                surface.Post(action);
                return;
            }
            catch (InvalidOperationException)
            {
            }
        }

        action();
    }

    private void RaiseFailed(string message)
    {
        Raise(() => MediaFailed?.Invoke(this, message));
    }

    private static int _runtimeStarted;

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(int version, int flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType? mediaType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes? attributes, uint initialSize);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int MFCreateSourceReaderFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string url,
        [MarshalAs(UnmanagedType.Interface)] IMFAttributes? attributes,
        out IMFSourceReader? reader);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, int apartment);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VariantType;
        [FieldOffset(8)] public long Int64;
    }

    [ComImport]
    [Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem();
        [PreserveSig] int GetItemType();
        [PreserveSig] int CompareItem();
        [PreserveSig] int Compare();
        [PreserveSig] int GetUINT32(ref Guid key, out uint value);
        [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
        [PreserveSig] int GetDouble();
        [PreserveSig] int GetGUID();
        [PreserveSig] int GetStringLength();
        [PreserveSig] int GetString();
        [PreserveSig] int GetAllocatedString();
        [PreserveSig] int GetBlobSize();
        [PreserveSig] int GetBlob();
        [PreserveSig] int GetAllocatedBlob();
        [PreserveSig] int GetUnknown();
        [PreserveSig] int SetItem();
        [PreserveSig] int DeleteItem();
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid key, uint value);
        [PreserveSig] int SetUINT64();
        [PreserveSig] int SetDouble();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        [PreserveSig] int SetString();
        [PreserveSig] int SetBlob();
        [PreserveSig] int SetUnknown();
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount();
        [PreserveSig] int GetItemByIndex();
        [PreserveSig] int CopyAllItems();
    }

    [ComImport]
    [Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType
    {
        [PreserveSig] int GetItem();
        [PreserveSig] int GetItemType();
        [PreserveSig] int CompareItem();
        [PreserveSig] int Compare();
        [PreserveSig] int GetUINT32(ref Guid key, out uint value);
        [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
        [PreserveSig] int GetDouble();
        [PreserveSig] int GetGUID();
        [PreserveSig] int GetStringLength();
        [PreserveSig] int GetString();
        [PreserveSig] int GetAllocatedString();
        [PreserveSig] int GetBlobSize();
        [PreserveSig] int GetBlob();
        [PreserveSig] int GetAllocatedBlob();
        [PreserveSig] int GetUnknown();
        [PreserveSig] int SetItem();
        [PreserveSig] int DeleteItem();
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid key, uint value);
        [PreserveSig] int SetUINT64();
        [PreserveSig] int SetDouble();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        [PreserveSig] int SetString();
        [PreserveSig] int SetBlob();
        [PreserveSig] int SetUnknown();
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount();
        [PreserveSig] int GetItemByIndex();
        [PreserveSig] int CopyAllItems();
    }

    [ComImport]
    [Guid("045FA593-8799-42B8-BC8D-8968C6453507")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr buffer, out int maxLength, out int currentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int length);
        [PreserveSig] int SetCurrentLength(int length);
        [PreserveSig] int GetMaxLength(out int length);
    }

    [ComImport]
    [Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        [PreserveSig] int GetItem();
        [PreserveSig] int GetItemType();
        [PreserveSig] int CompareItem();
        [PreserveSig] int Compare();
        [PreserveSig] int GetUINT32(ref Guid key, out uint value);
        [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
        [PreserveSig] int GetDouble();
        [PreserveSig] int GetGUID();
        [PreserveSig] int GetStringLength();
        [PreserveSig] int GetString();
        [PreserveSig] int GetAllocatedString();
        [PreserveSig] int GetBlobSize();
        [PreserveSig] int GetBlob();
        [PreserveSig] int GetAllocatedBlob();
        [PreserveSig] int GetUnknown();
        [PreserveSig] int SetItem();
        [PreserveSig] int DeleteItem();
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid key, uint value);
        [PreserveSig] int SetUINT64();
        [PreserveSig] int SetDouble();
        [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
        [PreserveSig] int SetString();
        [PreserveSig] int SetBlob();
        [PreserveSig] int SetUnknown();
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount();
        [PreserveSig] int GetItemByIndex();
        [PreserveSig] int CopyAllItems();
        [PreserveSig] int GetSampleFlags();
        [PreserveSig] int SetSampleFlags();
        [PreserveSig] int GetSampleTime();
        [PreserveSig] int SetSampleTime();
        [PreserveSig] int GetSampleDuration();
        [PreserveSig] int SetSampleDuration();
        [PreserveSig] int GetBufferCount(out int count);
        [PreserveSig] int GetBufferByIndex(int index, out IMFMediaBuffer? buffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer? buffer);
    }

    [ComImport]
    [Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(int streamIndex, out bool selected);
        [PreserveSig] int SetStreamSelection(int streamIndex, [MarshalAs(UnmanagedType.Bool)] bool selected);
        [PreserveSig] int GetNativeMediaType(int streamIndex, int mediaTypeIndex, out IMFMediaType? mediaType);
        [PreserveSig] int GetCurrentMediaType(int streamIndex, out IMFMediaType? mediaType);
        [PreserveSig] int SetCurrentMediaType(int streamIndex, IntPtr reserved, IMFMediaType mediaType);
        [PreserveSig] int SetCurrentPosition(ref Guid timeFormat, ref PropVariant position);
        [PreserveSig] int ReadSample(
            int streamIndex,
            int controlFlags,
            out int actualStreamIndex,
            out int streamFlags,
            out long timestamp,
            out IMFSample? sample);
        [PreserveSig] int Flush(int streamIndex);
        [PreserveSig] int GetServiceForStream();
        [PreserveSig] int GetPresentationAttribute(int streamIndex, ref Guid attribute, out PropVariant value);
    }

    private sealed class AudioBuffer
    {
        public IntPtr Data;
        public IntPtr HeaderPointer;
        public int Size;
        public bool Queued;
        public bool Prepared;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSecond;
        public uint AvgBytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct MmTime
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Value;
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutOpen(
        out IntPtr handle,
        uint device,
        ref WaveFormatEx format,
        IntPtr callback,
        IntPtr instance,
        uint flags);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutReset(IntPtr handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutPause(IntPtr handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutRestart(IntPtr handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutGetPosition(IntPtr handle, ref MmTime time, int size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutSetVolume(IntPtr handle, uint volume);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutClose(IntPtr handle);
}
