using NAudio.Wave;
using OpenCvSharp;

namespace SwingStudio.Capture;

public sealed class MonitorClock
{
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    public double ElapsedMilliseconds => _clock.Elapsed.TotalMilliseconds;
}

public sealed class FrameRing : IDisposable
{
    private const int MaxPooledFrames = 8;
    private readonly object _gate = new();
    private readonly Queue<TimedFrame> _frames = new();
    private readonly Stack<Mat> _pool = new();
    private bool _disposed;

    public void Add(double timeMs, Mat source, double windowSeconds)
    {
        var buffer = RentBuffer();
        ToBufferedGray(source, buffer);
        lock (_gate)
        {
            if (_disposed)
            {
                buffer.Dispose();
                return;
            }

            _frames.Enqueue(new TimedFrame(timeMs, new SharedMat(buffer, RecycleBuffer)));
            DiscardOlderThan(timeMs - windowSeconds * 1000);
        }
    }

    public double SpanMilliseconds(double nowMs, double windowMilliseconds)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return 0;
            }

            DiscardOlderThan(nowMs - windowMilliseconds);
            if (_frames.Count == 0)
            {
                return 0;
            }

            return Math.Min(windowMilliseconds, Math.Max(0, nowMs - _frames.Peek().TimeMs));
        }
    }

    public FrameSlice Slice(double fromMs, double toMs)
    {
        var slice = new FrameSlice();
        lock (_gate)
        {
            if (_disposed)
            {
                return slice;
            }

            foreach (var frame in _frames)
            {
                if (frame.TimeMs < fromMs || frame.TimeMs > toMs)
                {
                    continue;
                }

                slice.Frames.Add(frame.Retain());
            }
        }

        return slice;
    }

    public void Clear()
    {
        lock (_gate)
        {
            DiscardOlderThan(double.MaxValue);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            DiscardOlderThan(double.MaxValue);
            while (_pool.Count > 0)
            {
                _pool.Pop().Dispose();
            }
        }
    }

    private Mat RentBuffer()
    {
        lock (_gate)
        {
            return _pool.Count > 0 ? _pool.Pop() : new Mat();
        }
    }

    private void RecycleBuffer(Mat frame)
    {
        lock (_gate)
        {
            if (!_disposed && _pool.Count < MaxPooledFrames)
            {
                _pool.Push(frame);
                return;
            }
        }

        frame.Dispose();
    }

    private void DiscardOlderThan(double cutoffMs)
    {
        while (_frames.Count > 0 && _frames.Peek().TimeMs < cutoffMs)
        {
            _frames.Dequeue().Release();
        }
    }

    private static void ToBufferedGray(Mat source, Mat destination)
    {
        if (source.Channels() == 1)
        {
            source.CopyTo(destination);
            return;
        }

        Cv2.CvtColor(source, destination, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
    }

    internal sealed class SharedMat(Mat frame, Action<Mat>? recycle = null)
    {
        private int _refCount = 1;

        public Mat Frame { get; } = frame;

        public SharedMat AddRef()
        {
            Interlocked.Increment(ref _refCount);
            return this;
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                if (recycle is not null)
                {
                    recycle(Frame);
                }
                else
                {
                    Frame.Dispose();
                }
            }
        }
    }

    internal readonly record struct TimedFrame(double TimeMs, SharedMat Shared)
    {
        public TimedFrame(double timeMs, Mat frame)
            : this(timeMs, new SharedMat(frame))
        {
        }

        public Mat Frame => Shared.Frame;

        public TimedFrame Retain() => new(TimeMs, Shared.AddRef());

        public void Release() => Shared.Release();
    }
}

public sealed class FrameSlice : IDisposable
{
    internal List<FrameRing.TimedFrame> Frames { get; } = [];

    public FrameSlice Retain()
    {
        var copy = new FrameSlice();
        foreach (var frame in Frames)
        {
            copy.Frames.Add(frame.Retain());
        }

        return copy;
    }

    public void ShiftTimestamps(double deltaMs)
    {
        if (Math.Abs(deltaMs) < 0.05)
        {
            return;
        }

        for (var i = 0; i < Frames.Count; i++)
        {
            var frame = Frames[i];
            Frames[i] = new FrameRing.TimedFrame(frame.TimeMs + deltaMs, frame.Shared);
        }
    }

    public void Dispose()
    {
        foreach (var frame in Frames)
        {
            frame.Release();
        }

        Frames.Clear();
    }
}

public sealed class AudioRing : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<AudioPacket> _packets = new();
    private WaveFormat? _format;
    private bool _disposed;

    public void Add(double timeMs, ReadOnlySpan<byte> data, WaveFormat format, double windowSeconds)
    {
        var copy = data.ToArray();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _format ??= format;
            _packets.Enqueue(new AudioPacket(timeMs, copy));
            var cutoff = timeMs - windowSeconds * 1000;
            while (_packets.Count > 0 && _packets.Peek().TimeMs < cutoff)
            {
                _packets.Dequeue();
            }
        }
    }

    public AudioSlice Slice(double fromMs, double toMs)
    {
        lock (_gate)
        {
            var slice = new AudioSlice { Format = _format };
            if (_disposed || _format is null)
            {
                return slice;
            }

            foreach (var packet in _packets)
            {
                var duration = packet.Data.Length / (double)_format.BlockAlign / _format.SampleRate * 1000;
                if (packet.TimeMs < toMs && packet.TimeMs + duration > fromMs)
                {
                    slice.Packets.Add(new AudioPacket(packet.TimeMs, packet.Data.ToArray()));
                }
            }

            return slice;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _packets.Clear();
            _format = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _packets.Clear();
            _format = null;
        }
    }

    internal readonly record struct AudioPacket(double TimeMs, byte[] Data);
}

public sealed class AudioSlice
{
    public WaveFormat? Format { get; init; }

    internal List<AudioRing.AudioPacket> Packets { get; } = [];
}
