using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SwingStudio.Session;

namespace SwingStudio.Capture;

public enum TempoCue
{
    Start,
    HiHat,
    Top,
    Impact
}

/// <summary>Synthesizes bright C–Eb–F Tour Tempo piano cues and crisp closed hi-hat subdivisions.</summary>
public sealed class TempoTonePlayer : IDisposable
{
    private const int SampleRate = 44100;
    private const double LiveReactionTimeMs = 200d;
    private static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1);

    private readonly object _gate = new();
    private readonly float[] _hiHat = SynthesizeHiHat(0.052, 0.52);
    private readonly float[] _startTone = SynthesizePianoWithHat(261.63, 0.22, 0.50, hatGain: 0.36); // C4 bright piano
    private readonly float[] _topTone = SynthesizePianoWithHat(311.13, 0.22, 0.54, hatGain: 0.36);   // Eb4 bright piano
    private readonly float[] _impactTone = SynthesizePianoWithHat(349.23, 0.25, 0.60, hatGain: 0.42); // F4 bright piano

    private WaveOut? _output;
    private MixingSampleProvider? _mixer;
    private LoopingSampleProvider? _loop;
    private bool _disposed;

    public bool IsLooping
    {
        get
        {
            lock (_gate)
            {
                return _loop is { Active: true };
            }
        }
    }

    public void WarmUp()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureOutput();
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not initialize tempo audio output: {ex.Message}");
                CloseOutput();
            }
        }
    }

    public void Play(TempoCue cue)
    {
        var samples = cue switch
        {
            TempoCue.Start => _startTone,
            TempoCue.HiHat => _hiHat,
            TempoCue.Top => _topTone,
            _ => _impactTone
        };
        Enqueue(samples);
    }

    public void StartLoop(TourTempoPreset preset)
    {
        var buffer = BuildLoopBuffer(preset);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            StopLoopLocked();
            try
            {
                EnsureOutput();
                var loop = new LoopingSampleProvider(buffer, Format);
                _loop = loop;
                _mixer?.AddMixerInput(loop);
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not start tempo loop: {ex.Message}");
                CloseOutput();
            }
        }
    }

    public void StopLoop()
    {
        lock (_gate)
        {
            StopLoopLocked();
        }
    }

    private void StopLoopLocked()
    {
        if (_loop is not null)
        {
            _loop.Stop();
            _loop = null;
        }
    }

    private float[] BuildLoopBuffer(TourTempoPreset preset)
    {
        // Live Tour Tempo tracks include ~200 ms of auditory-motor reaction time between Tone 2 (Top)
        // and Tone 3 (Impact): the golfer reacts ~200 ms after Tone 1 and Tone 2, then strikes ON Tone 3.
        // The full loop is 2x the swing-cue span on a 12-beat hi-hat grid (matching Tour Tempo 24/8's ~2.5 s cycle).
        var topMs = preset.BackMs;
        var impactMs = preset.BackMs + preset.DownMs + LiveReactionTimeMs;
        var cycleMs = impactMs * 2d;

        var topSamples = Math.Max(1, (int)Math.Round(topMs * SampleRate / 1000d));
        var impactSamples = Math.Max(topSamples + 1, (int)Math.Round(impactMs * SampleRate / 1000d));
        var cycleSamples = Math.Max(impactSamples + _impactTone.Length, (int)Math.Round(cycleMs * SampleRate / 1000d));
        var buffer = new float[cycleSamples];

        // Beat 0: Start (C4), Beat 6 (exact half-cycle): Impact (F4), BackMs: Top (Eb4)
        MixInto(buffer, _startTone, 0);
        MixInto(buffer, _topTone, topSamples);
        MixInto(buffer, _impactTone, impactSamples);

        // Steady 12-beat hi-hat pulse through the cycle, skipping Beat 0, Beat 6, and any beat near Top to avoid flams.
        const int gridBeats = 12;
        var flamGuardSamples = (int)Math.Round(0.085 * SampleRate);
        for (var beat = 1; beat < gridBeats; beat++)
        {
            if (beat == gridBeats / 2)
            {
                continue;
            }

            var offset = (int)Math.Round(cycleSamples * (beat / (double)gridBeats));
            if (Math.Abs(offset - topSamples) < flamGuardSamples)
            {
                continue;
            }

            MixInto(buffer, _hiHat, offset);
        }

        return buffer;
    }

    public void Reset()
    {
        lock (_gate)
        {
            CloseOutput();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseOutput();
        }
    }

    private void Enqueue(float[] samples)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureOutput();
                _mixer?.AddMixerInput(new ArraySampleProvider(samples, Format));
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not play tempo tone: {ex.Message}");
                CloseOutput();
            }
        }
    }

    private void EnsureOutput()
    {
        if (_output is { PlaybackState: PlaybackState.Playing } && _mixer is not null)
        {
            return;
        }

        CloseOutput();
        var mixer = new MixingSampleProvider(Format) { ReadFully = true };
        var output = new WaveOut { BufferMilliseconds = 45, NumberOfBuffers = 2 };
        // Keep HDMI/DisplayPort/USB/Bluetooth audio endpoints awake during silent pre-swing gaps
        // so the first tempo cue (Start) is never swallowed by DAC power-save unmute latency.
        output.Init(new KeepAliveSampleProvider(mixer));
        output.Play();
        _mixer = mixer;
        _output = output;
    }

    private void CloseOutput()
    {
        StopLoopLocked();
        if (_output is not null)
        {
            try
            {
                _output.Stop();
                _output.Dispose();
            }
            catch
            {
            }

            _output = null;
        }

        _mixer = null;
    }

    private static void MixInto(float[] destination, float[] source, int offset)
    {
        if (offset < 0 || offset >= destination.Length)
        {
            return;
        }

        var count = Math.Min(source.Length, destination.Length - offset);
        for (var i = 0; i < count; i++)
        {
            destination[offset + i] = Math.Clamp(destination[offset + i] + source[i], -1f, 1f);
        }
    }

    private static float[] SynthesizePianoWithHat(double fundamentalHz, double durationSeconds, double gain, double hatGain)
    {
        var piano = SynthesizeBrightPiano(fundamentalHz, durationSeconds, gain);
        var hat = SynthesizeHiHat(0.042, hatGain);
        MixInto(piano, hat, 0);
        return piano;
    }

    private static float[] SynthesizeBrightPiano(double f0, double durationSeconds, double gain)
    {
        var count = (int)Math.Round(SampleRate * durationSeconds);
        var samples = new float[count];
        var attack = Math.Max(1, (int)(SampleRate * 0.0018));
        var sustainEnd = Math.Max(attack, (int)(SampleRate * (durationSeconds - 0.055)));

        // Matched to real Tour Tempo bright piano FFT profile:
        // prominent 2nd/3rd/7th partials, piano string inharmonicity (B), and unison double-string shimmer.
        const double inharmonicityB = 0.00038;
        (int Harmonic, double Amp, double DecaySec)[] partials =
        [
            (1, 0.26, 0.42),
            (2, 0.34, 0.34),
            (3, 0.44, 0.25),
            (4, 0.22, 0.20),
            (5, 0.16, 0.17),
            (6, 0.15, 0.15),
            (7, 0.24, 0.18),
            (8, 0.09, 0.12),
            (10, 0.05, 0.08),
            (11, 0.04, 0.06)
        ];

        for (var i = 0; i < count; i++)
        {
            var t = i / (double)SampleRate;
            var attackEnv = i < attack ? i / (double)attack : 1.0;

            // Piano key held solidly through sustain, then cleanly damped on key release
            var damperEnv = i >= sustainEnd
                ? Math.Pow(Math.Max(0.0, (count - i) / (double)(count - sustainEnd)), 1.6)
                : 1.0;

            var value = 0.0;
            foreach (var (n, amp, decay) in partials)
            {
                // Stiff piano wire stretch: f_n = n * f0 * sqrt(1 + B * n^2)
                var freq = n * f0 * Math.Sqrt(1.0 + inharmonicityB * n * n);
                if (freq >= SampleRate * 0.45)
                {
                    continue;
                }

                // Slight unison detune between paired piano strings gives acoustic piano body instead of guitar pluck
                var detune = 0.55 * n;
                var env = Math.Exp(-t / decay);
                var wave = 0.62 * Math.Sin(2 * Math.PI * freq * t)
                         + 0.38 * Math.Sin(2 * Math.PI * (freq + detune) * t + 0.35);
                value += amp * env * wave;
            }

            // Crisp felt-hammer attack transient (bright midrange knock in first 5 ms)
            if (t < 0.005)
            {
                var hammerEnv = Math.Exp(-t / 0.0014);
                value += 0.22 * hammerEnv * Math.Sin(2 * Math.PI * f0 * 6.8 * t);
            }

            samples[i] = (float)Math.Clamp(value * attackEnv * damperEnv * gain, -1.0, 1.0);
        }

        return samples;
    }

    private static float[] SynthesizeHiHat(double durationSeconds, double gain)
    {
        var count = (int)Math.Round(SampleRate * durationSeconds);
        var samples = new float[count];
        var rng = new Random(9281);
        double prev1 = 0;
        double prev2 = 0;

        // Crisp high-pass noise + metallic partial cluster for closed hi-hat
        double[] metalFreqs = [3420, 4580, 5910, 7640, 9320];
        for (var i = 0; i < count; i++)
        {
            var t = i / (double)SampleRate;
            var white = rng.NextDouble() * 2.0 - 1.0;
            var hp = (white - 2.0 * prev1 + prev2) * 0.25;
            prev2 = prev1;
            prev1 = white;

            var metal = 0.0;
            foreach (var freq in metalFreqs)
            {
                metal += Math.Sin(2 * Math.PI * freq * t);
            }

            metal /= metalFreqs.Length;
            var env = Math.Exp(-t / (durationSeconds * 0.26));
            var attack = i < 40 ? i / 40.0 : 1.0;
            samples[i] = (float)Math.Clamp((0.72 * hp + 0.28 * metal) * env * attack * gain, -1.0, 1.0);
        }

        return samples;
    }

    /// <summary>Adds an inaudible low-level signal (~-70 dB) so hardware audio outputs do not auto-mute during silent gaps.</summary>
    private sealed class KeepAliveSampleProvider(ISampleProvider source) : ISampleProvider
    {
        private uint _state = 0x12345678;

        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(Span<float> buffer)
        {
            var read = source.Read(buffer);
            for (var i = 0; i < read; i++)
            {
                // Tiny TPDF-like dither (~±0.0003, inaudible) prevents digital-zero DAC sleep
                _state = _state * 1664525u + 1013904223u;
                var n1 = ((_state >> 16) / 65536f) - 0.5f;
                _state = _state * 1664525u + 1013904223u;
                var n2 = ((_state >> 16) / 65536f) - 0.5f;
                buffer[i] = Math.Clamp(buffer[i] + (n1 - n2) * 0.0004f, -1f, 1f);
            }

            return read;
        }
    }

    private sealed class LoopingSampleProvider(float[] samples, WaveFormat waveFormat) : ISampleProvider
    {
        private int _position;
        private volatile bool _stopped;

        public bool Active => !_stopped;

        public WaveFormat WaveFormat => waveFormat;

        public void Stop() => _stopped = true;

        public int Read(Span<float> buffer)
        {
            if (_stopped || samples.Length == 0)
            {
                return 0;
            }

            var written = 0;
            while (written < buffer.Length)
            {
                var remaining = samples.Length - _position;
                var toCopy = Math.Min(remaining, buffer.Length - written);
                samples.AsSpan(_position, toCopy).CopyTo(buffer.Slice(written, toCopy));
                written += toCopy;
                _position += toCopy;
                if (_position >= samples.Length)
                {
                    _position = 0;
                }
            }

            return written;
        }
    }

    private sealed class ArraySampleProvider(float[] samples, WaveFormat waveFormat) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat => waveFormat;

        public int Read(Span<float> buffer)
        {
            var available = samples.Length - _position;
            if (available <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(available, buffer.Length);
            samples.AsSpan(_position, toCopy).CopyTo(buffer);
            _position += toCopy;
            return toCopy;
        }
    }
}
