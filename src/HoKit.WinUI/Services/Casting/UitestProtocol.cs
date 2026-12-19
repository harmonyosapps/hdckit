using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HoKit.WinUI.Services.Casting;

public static class UitestProtocol
{
    public static readonly byte[] Head = Encoding.ASCII.GetBytes("_uitestkit_rpc_message_head_");
    public static readonly byte[] Tail = Encoding.ASCII.GetBytes("_uitestkit_rpc_message_tail_");
    public static byte[] BuildRequest(object payload, out int sessionId)
    {
        sessionId = Random.Shared.Next(1, int.MaxValue);
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        var buf = new byte[Head.Length + 4 + 4 + json.Length + Tail.Length];
        int o = 0;
        Buffer.BlockCopy(Head, 0, buf, o, Head.Length); o += Head.Length;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(o, 4), sessionId); o += 4;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(o, 4), json.Length); o += 4;
        Buffer.BlockCopy(json, 0, buf, o, json.Length); o += json.Length;
        Buffer.BlockCopy(Tail, 0, buf, o, Tail.Length);
        return buf;
    }
    private static object Base(string method, string api, object args, string module = "com.ohos.devicetest.hypiumApiHelper") => new
    {
        module,
        method,
        @params = new { api, args }
    };
    public static byte[] StartCapture(double scale, out int sid) => BuildRequest(Base("Captures", "startCaptureScreen", new { options = new { displayId = 0, scale } }), out sid);
    public static byte[] StopCapture(out int sid) => BuildRequest(Base("Captures", "stopCaptureScreen", new { }), out sid);
    public static byte[] CaptureLayout(out int sid) => BuildRequest(Base("Captures", "captureLayout", new { }), out sid);
    public static byte[] Touch(int x, int y, string action, out int sid)
    {
        var api = action switch { "down" => "touchDown", "move" => "touchMove", _ => "touchUp" };
        return BuildRequest(Base("Gestures", api, new { x = Math.Round((double)x), y = Math.Round((double)y) }), out sid);
    }
    public static byte[] Gesture(string api, double x, double y, out int sid)
        => BuildRequest(Base("Gestures", api, new { x = Math.Round(x), y = Math.Round(y) }), out sid);
    public static byte[] Rotation(int rotation, out int sid) => BuildRequest(new
    {
        module = "com.ohos.devicetest.hypiumApiHelper",
        method = "callHypiumApi",
        @params = new { api = "Driver.setDisplayRotation", args = new object[] { rotation == 1 ? 1 : 0 }, @this = "Driver#0" }
    }, out sid);
    public static byte[] InputText(string text, out int sid) => BuildRequest(new
    {
        module = "com.ohos.devicetest.hypiumApiHelper",
        method = "callHypiumApi",
        @params = new { api = "Driver.inputText", @this = "Driver#0", args = new object[] { new { x = 9999, y = 9999 }, text } }
    }, out sid);
    public static byte[] KeyEvent(int keyCode, out int sid) => BuildRequest(new
    {
        module = "com.ohos.devicetest.hypiumApiHelper",
        method = "callHypiumApi",
        @params = new { api = "Driver.triggerKey", @this = "Driver#0", args = new object[] { keyCode } }
    }, out sid);
    public static byte[] CombineKeys(int[] keyCodes, out int sid) => BuildRequest(new
    {
        module = "com.ohos.devicetest.hypiumApiHelper",
        method = "callHypiumApi",
        @params = new { api = "Driver.triggerCombineKeys", @this = "Driver#0", args = keyCodes }
    }, out sid);
}

/// <summary>单条 UITest Socket 连接：解析协议帧与 JPEG 帧。</summary>
public sealed class UitestConnection : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<string>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private byte[] _buf = new byte[1 << 18];
    private int _len;
    private readonly Task _readTask;
    public bool IsConnected => _tcp.Connected && !_cts.IsCancellationRequested && !_closed;
    private bool _closed;
    private long _frames;
    public long FrameCount => Interlocked.Read(ref _frames);
    public event Action<byte[]>? JpegFrame;
    public event Action? Closed;
    public event Action<string>? RawJson;

    public UitestConnection(int port)
    {
        _tcp = new TcpClient { NoDelay = true };
        var ar = _tcp.BeginConnect("127.0.0.1", port, null, null);
        if (!ar.AsyncWaitHandle.WaitOne(3000) || !_tcp.Connected) { try { _tcp.Close(); } catch { } throw new TimeoutException("UITest 连接超时"); }
        _tcp.EndConnect(ar);
        _stream = _tcp.GetStream();
        _readTask = Task.Run(ReadLoopAsync);
    }

    public async Task SendAsync(byte[] data)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try { await _stream.WriteAsync(data).ConfigureAwait(false); await _stream.FlushAsync().ConfigureAwait(false); }
        finally { _writeLock.Release(); }
    }

    public async Task<string?> RequestAsync(byte[] packet, int sessionId, int timeoutMs = 3000)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[sessionId] = tcs;
        await SendAsync(packet).ConfigureAwait(false);
        using var cts = new CancellationTokenSource(timeoutMs);
        await using var reg = cts.Token.Register(() => { if (tcs.TrySetCanceled()) { } });
        try { return await tcs.Task.ConfigureAwait(false); }
        catch { return null; }
        finally { _pending.TryRemove(sessionId, out _); }
    }

    private async Task ReadLoopAsync()
    {
        var tmp = new byte[65536];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                int n = await _stream.ReadAsync(tmp.AsMemory(0, tmp.Length), _cts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                Append(tmp, 0, n);
                ParseBuffer();
                if (_len > 32 * 1024 * 1024) { _len = 0; } // 保护
            }
        }
        catch { }
        finally
        {
            _closed = true;
            foreach (var kv in _pending) { kv.Value.TrySetResult(""); }
            try { Closed?.Invoke(); } catch { }
        }
    }

    private void Append(byte[] data, int off, int count)
    {
        if (_len + count > _buf.Length)
        {
            int newSize = Math.Max(_buf.Length * 2, _len + count + 4096);
            Array.Resize(ref _buf, newSize);
        }
        Buffer.BlockCopy(data, off, _buf, _len, count);
        _len += count;
    }

    private void Consume(int n)
    {
        if (n <= 0) return;
        if (n >= _len) { _len = 0; return; }
        Buffer.BlockCopy(_buf, n, _buf, 0, _len - n);
        _len -= n;
    }

    private bool StartsWith(ReadOnlySpan<byte> prefix)
        => _len >= prefix.Length && _buf.AsSpan(0, prefix.Length).SequenceEqual(prefix);

    private void ParseBuffer()
    {
        while (_len > 0)
        {
            // 1. UITest JSON/协议包
            if (StartsWith(UitestProtocol.Head))
            {
                int headLen = UitestProtocol.Head.Length, tailLen = UitestProtocol.Tail.Length;
                if (_len < headLen + 8) return;
                int dataLen = BinaryPrimitives.ReadInt32BigEndian(_buf.AsSpan(headLen + 4, 4));
                int total = headLen + 8 + dataLen + tailLen;
                if (dataLen < 0 || dataLen > 32 * 1024 * 1024) { Consume(1); continue; }
                if (_len < total) return;
                int sid = BinaryPrimitives.ReadInt32BigEndian(_buf.AsSpan(headLen, 4));
                var body = new byte[dataLen];
                Buffer.BlockCopy(_buf, headLen + 8, body, 0, dataLen);
                bool tailOk = _buf.AsSpan(headLen + 8 + dataLen, tailLen).SequenceEqual(UitestProtocol.Tail);
                Consume(total);
                if (!tailOk) continue;
                if (body.Length >= 2 && body[0] == 0xFF && body[1] == 0xD8)
                {
                    Interlocked.Increment(ref _frames);
                    JpegFrame?.Invoke(body);
                }
                else
                {
                    var text = Encoding.UTF8.GetString(body);
                    if (_pending.TryRemove(sid, out var tcs)) tcs.TrySetResult(text);
                    if (text.StartsWith('{')) { try { RawJson?.Invoke(text); } catch { } }
                }
                continue;
            }
            // 2. 纯 JPEG 流
            if (_len >= 2 && _buf[0] == 0xFF && _buf[1] == 0xD8)
            {
                int eoi = IndexOfMarker(_buf, _len, 2);
                if (eoi < 0) return;
                int frameLen = eoi + 2;
                var frame = new byte[frameLen];
                Buffer.BlockCopy(_buf, 0, frame, 0, frameLen);
                Consume(frameLen);
                Interlocked.Increment(ref _frames);
                JpegFrame?.Invoke(frame);
                continue;
            }
            // 3. 查找下一个可能的包头或 JPEG 起点，丢弃垃圾字节
            int next = FindNextStart(_buf, _len, 1);
            if (next < 0)
            {
                // 保留末尾最多 1 字节，防止标记跨包断开
                if (_len > 1) Consume(_len - 1); else return;
            }
            else Consume(next);
        }
    }

    private static int IndexOfMarker(byte[] data, int len, int start)
    {
        for (int i = start; i + 1 < len; i++)
            if (data[i] == 0xFF && data[i + 1] == 0xD9) return i;
        return -1;
    }

    private static int FindNextStart(byte[] data, int len, int from)
    {
        int best = -1;
        for (int i = from; i < len; i++)
        {
            if (data[i] != '_' && data[i] != 0xFF) continue;
            if (data[i] == '_' && i + UitestProtocol.Head.Length <= len && data.AsSpan(i, UitestProtocol.Head.Length).SequenceEqual(UitestProtocol.Head)) { best = i; break; }
            if (data[i] == 0xFF && i + 1 < len && data[i + 1] == 0xD8) { best = i; break; }
        }
        return best;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        try { _cts.Cancel(); } catch { }
        try { _stream.Dispose(); } catch { }
        try { _tcp.Dispose(); } catch { }
    }
}

/// <summary>JPEG 尺寸解析（SOF0..SOF3/SOF5..SOF7）。</summary>
public static class JpegUtil
{
    public static (int Width, int Height) GetSize(byte[] data)
    {
        try
        {
            int i = 2;
            while (i + 9 < data.Length)
            {
                if (data[i] != 0xFF) { i++; continue; }
                byte m = data[i + 1];
                if (m == 0xD8 || m == 0x01 || (m >= 0xD0 && m <= 0xD7)) { i += 2; continue; }
                int len = (data[i + 2] << 8) | data[i + 3];
                if (m >= 0xC0 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC)
                {
                    int h = (data[i + 5] << 8) | data[i + 6];
                    int w = (data[i + 7] << 8) | data[i + 8];
                    return (w, h);
                }
                i += 2 + len;
            }
        }
        catch { }
        return (0, 0);
    }
}