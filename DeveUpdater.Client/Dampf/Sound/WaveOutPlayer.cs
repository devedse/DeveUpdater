using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeveUpdater.Client.Dampf.Sound;

/// <summary>
/// Plays sounds on Windows through the classic waveOut API (winmm.dll, there on every Windows, x64 and ARM64): one
/// background thread mixes whatever is playing into a few short buffers (mono, 16-bit, 44.1 kHz, 30 ms each) and hands
/// them to the sound device as they come back. When nothing plays, no buffers are written (the device idles). If the
/// device cannot be opened, every sound is silently dropped.
/// </summary>
/// <remarks>
/// <para>The buffers and their WAVEHDR headers live in unmanaged memory (<see cref="Marshal.AllocHGlobal(int)"/>), so
/// they cannot move while the device reads them; they are written with <see cref="Marshal"/> at the offsets below and
/// freed only after waveOutReset and waveOutUnprepareHeader.</para>
/// <para>The device signals an event (CALLBACK_EVENT) whenever it has finished a buffer; the same event is set by
/// <see cref="Play"/>, so the thread wakes up both to refill and to start a new sound.</para>
/// </remarks>
internal sealed class WaveOutPlayer : ISoundOutput
{
    private const int Rate = SoundSynth.Rate;
    private const int Frames = Rate * 30 / 1000; // 30 ms per buffer
    private const int BufferCount = 4;
    private const int MaxVoices = 32;

    private readonly Lock _lock = new();
    private readonly List<Voice> _voices = [];
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _failed;

    public WaveOutPlayer()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Dampf sound", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Play(float[] samples, float gain, double pitch, string key)
    {
        if (_failed || _stop || samples.Length < 2)
        {
            return;
        }

        lock (_lock)
        {
            if (_voices.Count < MaxVoices)
            {
                _voices.Add(new Voice(samples, gain, pitch));
            }
        }

        _wake.Set();
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }
    }

    private bool Playing
    {
        get
        {
            lock (_lock)
            {
                return _voices.Count > 0;
            }
        }
    }

    private void Run()
    {
        IntPtr device = IntPtr.Zero;
        var headers = new IntPtr[BufferCount];
        var data = new IntPtr[BufferCount];
        var prepared = new bool[BufferCount];
        try
        {
            var format = new WaveFormat
            {
                FormatTag = WaveFormatPcm,
                Channels = 1,
                SamplesPerSec = Rate,
                AvgBytesPerSec = Rate * 2,
                BlockAlign = 2,
                BitsPerSample = 16,
                Size = 0,
            };
            int result = Native.waveOutOpen(out device, WaveMapper, ref format, _wake.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
            if (result != 0 || device == IntPtr.Zero)
            {
                Trace.WriteLine($"Dampf: no sound (waveOutOpen gave {result}).");
                _failed = true;
                device = IntPtr.Zero;
                return;
            }

            for (int i = 0; i < BufferCount; i++)
            {
                data[i] = Marshal.AllocHGlobal(Frames * 2);
                headers[i] = Marshal.AllocHGlobal(HeaderSize);
                for (int b = 0; b < HeaderSize; b += 4)
                {
                    Marshal.WriteInt32(headers[i], b, 0);
                }

                Marshal.WriteIntPtr(headers[i], DataOffset, data[i]);
                Marshal.WriteInt32(headers[i], LengthOffset, Frames * 2);
                if (Native.waveOutPrepareHeader(device, headers[i], HeaderSize) != 0)
                {
                    _failed = true;
                    return;
                }

                prepared[i] = true;
            }

            var mix = new float[Frames];
            var pcm = new short[Frames];
            while (!_stop)
            {
                bool queued = false;
                for (int i = 0; i < BufferCount && !_stop; i++)
                {
                    int flags = Marshal.ReadInt32(headers[i], FlagsOffset);
                    if ((flags & HeaderInQueue) != 0)
                    {
                        queued = true; // the device still has it
                        continue;
                    }

                    if (!Playing)
                    {
                        continue;
                    }

                    Mix(mix);
                    for (int f = 0; f < Frames; f++)
                    {
                        pcm[f] = Wav.ToPcm(mix[f]);
                    }

                    Marshal.Copy(pcm, 0, data[i], Frames);
                    if (Native.waveOutWrite(device, headers[i], HeaderSize) != 0)
                    {
                        _failed = true;
                        return;
                    }

                    queued = true;
                }

                // Woken when the device finishes a buffer or a sound is added; the timeout is only a safety net.
                _wake.WaitOne(queued ? 50 : 500);
            }
        }
        catch (Exception e)
        {
            Trace.WriteLine(e);
            _failed = true;
        }
        finally
        {
            if (device != IntPtr.Zero)
            {
                Native.waveOutReset(device); // gives every buffer back
                for (int i = 0; i < BufferCount; i++)
                {
                    if (prepared[i])
                    {
                        Native.waveOutUnprepareHeader(device, headers[i], HeaderSize);
                    }
                }

                Native.waveOutClose(device);
            }

            for (int i = 0; i < BufferCount; i++)
            {
                if (headers[i] != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(headers[i]);
                }

                if (data[i] != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(data[i]);
                }
            }

            lock (_lock)
            {
                _voices.Clear();
            }
        }
    }

    /// <summary>The next <see cref="Frames"/> samples of everything that plays (finished sounds are dropped).</summary>
    private void Mix(float[] mix)
    {
        Array.Clear(mix);
        lock (_lock)
        {
            for (int v = _voices.Count - 1; v >= 0; v--)
            {
                if (!_voices[v].MixInto(mix))
                {
                    _voices.RemoveAt(v);
                }
            }
        }

        for (int f = 0; f < mix.Length; f++)
        {
            float x = mix[f];
            mix[f] = x > 1 || x < -1 ? MathF.Tanh(x) : x; // several loud sounds at once: round off instead of clipping hard
        }
    }

    /// <summary>One sound that plays: where it is, how loud and how fast (linear interpolation for the pitch).</summary>
    private sealed class Voice(float[] samples, float gain, double step)
    {
        private double _position;

        /// <summary>Adds the next part; false when the sound is over.</summary>
        public bool MixInto(float[] mix)
        {
            int last = samples.Length - 1;
            for (int f = 0; f < mix.Length; f++)
            {
                int i = (int)_position;
                if (i >= last)
                {
                    return false;
                }

                float fraction = (float)(_position - i);
                mix[f] += gain * (samples[i] + (samples[i + 1] - samples[i]) * fraction);
                _position += step;
            }

            return true;
        }
    }

    // ---- winmm ----

    private const ushort WaveFormatPcm = 1;
    private const uint WaveMapper = unchecked((uint)-1); // the default output device
    private const uint CallbackEvent = 0x00050000; // dwCallback is an event handle, set when a buffer is done
    private const int HeaderInQueue = 0x10; // WHDR_INQUEUE: the device has the buffer

    // WAVEHDR: { LPSTR lpData; DWORD dwBufferLength; DWORD dwBytesRecorded; DWORD_PTR dwUser; DWORD dwFlags;
    // DWORD dwLoops; WAVEHDR* lpNext; DWORD_PTR reserved; }: 48 bytes in a 64-bit process (x64, ARM64), 32 in a 32-bit one.
    private static readonly int HeaderSize = IntPtr.Size == 8 ? 48 : 32;
    private const int DataOffset = 0;
    private static readonly int LengthOffset = IntPtr.Size;
    private static readonly int FlagsOffset = IntPtr.Size == 8 ? 24 : 16;

    /// <summary>WAVEFORMATEX (18 bytes, packed).</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    private static class Native
    {
        [DllImport("winmm.dll")]
        public static extern int waveOutOpen(out IntPtr device, uint deviceId, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);

        [DllImport("winmm.dll")]
        public static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int headerSize);

        [DllImport("winmm.dll")]
        public static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int headerSize);

        [DllImport("winmm.dll")]
        public static extern int waveOutWrite(IntPtr device, IntPtr header, int headerSize);

        [DllImport("winmm.dll")]
        public static extern int waveOutReset(IntPtr device);

        [DllImport("winmm.dll")]
        public static extern int waveOutClose(IntPtr device);
    }
}
