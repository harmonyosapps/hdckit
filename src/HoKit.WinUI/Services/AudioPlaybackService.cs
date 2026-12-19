using System.Runtime.InteropServices;

namespace HoKit.WinUI.Services;

/// <summary>基于 winmm waveOut 的低延迟 PCM 播放器，用于把手机回传的 PCM 音频直接播放到电脑扬声器。</summary>
public sealed class PcmAudioPlayer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr dwReserved;
    }

    private const uint WAVE_MAPPER = 0xFFFFFFFF;
    private const uint CALLBACK_NULL = 0;
    private const uint WHDR_DONE = 0x00000001;

    [DllImport("winmm.dll")] private static extern uint waveOutGetNumDevs();
    [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr hwo, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern uint waveOutSetVolume(IntPtr hwo, uint dwVolume);

    private sealed class BufferItem
    {
        public IntPtr Header;
        public IntPtr Data;
        public int Size;
    }

    private readonly object _gate = new();
    private readonly List<BufferItem> _pending = new();
    private IntPtr _hwo = IntPtr.Zero;
    private int _sampleRate, _channels, _bits;
    private bool _disposed;
    private long _writtenBytes;
    private long _droppedBytes;

    public bool IsOpen { get { lock (_gate) return _hwo != IntPtr.Zero; } }
    public long WrittenBytes => Interlocked.Read(ref _writtenBytes);
    public long DroppedBytes => Interlocked.Read(ref _droppedBytes);

    public void Push(byte[] pcm, int sampleRate, int channels, int bits)
    {
        if (pcm == null || pcm.Length == 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            if (sampleRate < 8000) sampleRate = 48000;
            if (channels < 1 || channels > 8) channels = 2;
            if (bits != 16) bits = 16;
            if (_hwo == IntPtr.Zero || _sampleRate != sampleRate || _channels != channels || _bits != bits)
            {
                CloseDeviceLocked();
                if (!OpenDeviceLocked(sampleRate, channels, bits)) return;
            }
            CleanupCompletedLocked();
            // 实时性优先：积压超过约 40 个包（约 400ms）时丢弃最旧的硬件缓冲重新开始，避免声音越来越慢。
            if (_pending.Count >= 40)
            {
                try { waveOutReset(_hwo); } catch { }
                CleanupCompletedLocked(forceFree: true);
                Interlocked.Add(ref _droppedBytes, pcm.Length);
            }
            int blockAlign = channels * bits / 8;
            int aligned = pcm.Length - (pcm.Length % blockAlign);
            if (aligned <= 0) return;
            IntPtr header = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());
            IntPtr data = Marshal.AllocHGlobal(aligned);
            Marshal.Copy(pcm, 0, data, aligned);
            var hdr = new WAVEHDR { lpData = data, dwBufferLength = (uint)aligned };
            Marshal.StructureToPtr(hdr, header, false);
            uint rc = waveOutPrepareHeader(_hwo, header, (uint)Marshal.SizeOf<WAVEHDR>());
            if (rc != 0) { Marshal.FreeHGlobal(header); Marshal.FreeHGlobal(data); return; }
            rc = waveOutWrite(_hwo, header, (uint)Marshal.SizeOf<WAVEHDR>());
            if (rc != 0)
            {
                waveOutUnprepareHeader(_hwo, header, (uint)Marshal.SizeOf<WAVEHDR>());
                Marshal.FreeHGlobal(header); Marshal.FreeHGlobal(data);
                return;
            }
            _pending.Add(new BufferItem { Header = header, Data = data, Size = aligned });
            Interlocked.Add(ref _writtenBytes, aligned);
        }
    }

    private bool OpenDeviceLocked(int sampleRate, int channels, int bits)
    {
        try
        {
            if (waveOutGetNumDevs() == 0) return false;
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = (ushort)channels,
                nSamplesPerSec = (uint)sampleRate,
                wBitsPerSample = (ushort)bits,
                nBlockAlign = (ushort)(channels * bits / 8),
                nAvgBytesPerSec = (uint)(sampleRate * channels * bits / 8),
                cbSize = 0
            };
            uint rc = waveOutOpen(out var h, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL);
            if (rc != 0) { AppLog.Warn("Audio", $"waveOutOpen 失败 rc={rc}"); return false; }
            _hwo = h; _sampleRate = sampleRate; _channels = channels; _bits = bits;
            if (Environment.GetEnvironmentVariable("HOKIT_AUDIO_MUTED") == "1") { try { waveOutSetVolume(h, 0); } catch { } }
            AppLog.Info("Audio", $"音频输出已打开：{sampleRate}Hz / {channels}ch / {bits}bit");
            return true;
        }
        catch (Exception ex) { AppLog.Warn("Audio", "打开音频输出失败：" + ex.Message); return false; }
    }

    private void CleanupCompletedLocked(bool forceFree = false)
    {
        if (_hwo == IntPtr.Zero && !forceFree) return;
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var b = _pending[i];
            bool done = forceFree;
            if (!done)
            {
                try
                {
                    var hdr = Marshal.PtrToStructure<WAVEHDR>(b.Header);
                    done = (hdr.dwFlags & WHDR_DONE) != 0;
                }
                catch { done = true; }
            }
            if (!done) continue;
            if (_hwo != IntPtr.Zero) { try { waveOutUnprepareHeader(_hwo, b.Header, (uint)Marshal.SizeOf<WAVEHDR>()); } catch { } }
            try { Marshal.FreeHGlobal(b.Header); } catch { }
            try { Marshal.FreeHGlobal(b.Data); } catch { }
            _pending.RemoveAt(i);
        }
    }

    private void CloseDeviceLocked()
    {
        if (_hwo != IntPtr.Zero)
        {
            try { waveOutReset(_hwo); } catch { }
            CleanupCompletedLocked(forceFree: true);
            try { waveOutClose(_hwo); } catch { }
            _hwo = IntPtr.Zero;
        }
        else CleanupCompletedLocked(forceFree: true);
    }

    public void Stop()
    {
        lock (_gate)
        {
            CloseDeviceLocked();
            _sampleRate = _channels = _bits = 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            CloseDeviceLocked();
            _disposed = true;
        }
    }
}

/// <summary>投屏音频服务：启动扩展音频通道，并把收到的 PCM 通过电脑扬声器实时播放。</summary>
public sealed class AudioPlaybackService
{
    public static AudioPlaybackService Shared { get; } = new();
    private readonly PcmAudioPlayer _player = new();
    private string _serial = "";
    private bool _hooked;

    public bool IsRunning { get; private set; }
    public bool IsPlaying => ExtensionService.Shared.IsAudioConnected;
    public long Bytes => ExtensionService.Shared.AudioBytes;
    public long PlayedBytes => _player.WrittenBytes;
    public long DroppedBytes => _player.DroppedBytes;
    public event Action? StateChanged;

    private AudioPlaybackService()
    {
        Hook();
    }

    private void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        ExtensionService.Shared.AudioFrame += OnAudioFrame;
        ExtensionService.Shared.StateChanged += () => StateChanged?.Invoke();
    }

    private void OnAudioFrame(byte[] pcm, int sampleRate, int channels, int bitDepth)
    {
        _player.Push(pcm, sampleRate, channels, bitDepth);
    }

    public async Task StartAsync(string serial)
    {
        Hook();
        if (IsRunning && _serial == serial) return;
        await ExtensionService.Shared.StartAudioServerAsync(serial);
        _serial = serial;
        IsRunning = true;
        AppLog.Info("Audio", $"已开启音频转发：{serial}，等待手机音频流");
        StateChanged?.Invoke();
    }

    public async Task StopAsync()
    {
        IsRunning = false;
        _player.Stop();
        try { await ExtensionService.Shared.StopAudioServerAsync(); } catch { }
        StateChanged?.Invoke();
    }

    public void StopPlaybackOnly()
    {
        _player.Stop();
    }

    public void Shutdown() { try { _player.Dispose(); } catch { } }
}