using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace HoKit.WinUI.Services.Casting;

/// <summary>基于 Windows Media Foundation（MS H264 Decoder MFT）的硬解：Annex-B H.264 → NV12 → BGRA。</summary>
public sealed class H264Decoder : IDisposable
{
    private IMFTransform? _mft;
    private int _inId, _outId;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool Ready => _mft != null && Width > 0 && Height > 0;
    public string LastError { get; private set; } = "";
    private byte[] _sps = Array.Empty<byte>();
    private byte[] _pps = Array.Empty<byte>();
    private bool _mfStarted;
    private long _sampleTime;

    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IMFMediaType ppMFType);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IMFSample ppIMFSample);
    [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);
    private const uint MF_VERSION = 0x00020070;

    // GUIDs
    private static Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static Guid MF_MT_FRAME_RATE = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    private static Guid MF_MT_MPEG_SEQUENCE_HEADER = new("3C036DE7-3AD0-4C9E-9216-EE6D6AC21CB3");
    private static Guid MF_MT_INTERLACE_MODE = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    private static Guid MF_MT_PIXEL_ASPECT_RATIO = new("C6376A1E-8D0A-4027-BE45-6D9A0AD39BB6");
    private static Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static Guid MF_MT_MINIMUM_DISPLAY_APERTURE = new("D7388766-18FE-48C6-A177-EE894867C8C4");
    private static Guid MF_MT_ALL_SAMPLES_INDEPENDENT = new("C9173739-5E56-461C-B713-46FB995CB95F");
    private static Guid MediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static Guid VideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static Guid VideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static Guid CLSID_MSH264DecoderMFT = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static Guid MF_LOW_LATENCY = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    private const uint MFT_MESSAGE_COMMAND_FLUSH = 0;
    private const uint MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    private const uint MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000001;
    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    private const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x100;
    private const uint MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x200;

    [StructLayout(LayoutKind.Sequential)] private struct MFT_OUTPUT_STREAM_INFO { public uint dwFlags; public uint cbSize; public uint cbAlignment; }
    [StructLayout(LayoutKind.Sequential)] private struct MFT_INPUT_STREAM_INFO { public long hnsMaxLatency; public uint dwFlags; public uint cbSize; public uint cbMaxLookahead; public uint cbAlignment; }
    [StructLayout(LayoutKind.Sequential)] private struct MFT_OUTPUT_DATA_BUFFER { public uint dwStreamID; public IntPtr pSample; public uint dwStatus; public IntPtr pEvents; }

    private readonly object _sync = new();
    private int _diagNals, _diagFrames, _diagDrain;
    public bool Feed(byte[] data, out byte[]? bgra)
    {
        bgra = null;
        lock (_sync)
        {
            try
            {
                return FeedCore(data, out bgra);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                if (_initErrorLogged++ < 2) AppLog.Warn("H264Decoder", "解码异常：" + ex);
                return false;
            }
        }
    }

    private bool FeedCore(byte[] data, out byte[]? bgra)
    {
        bgra = null;
        bool got = false;
        // 设备端 gRPC 推送的是任意分片的 Annex-B 码流（一个大包可能含多个 NAL/多帧，一帧也可能跨包），
        // 必须先按起始码重新拼 NAL、按首 slice 归并访问单元，再把完整的一帧送解码器。
        var frames = new List<byte[]>();
        long tCollect = System.Diagnostics.Stopwatch.GetTimestamp();
        CollectAccessUnits(data, frames);
        _collectTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tCollect;
        foreach (var frame in frames)
        {
            if (_mft == null)
            {
                if (_sps.Length == 0 || _pps.Length == 0) continue;
                AppLog.Info("H264Decoder", $"参数集 SPS={_sps.Length} PPS={_pps.Length}，开始初始化");
                if (!Initialize()) { AppLog.Warn("H264Decoder", "初始化失败原因：" + LastError); continue; }
            }
            long tIn = System.Diagnostics.Stopwatch.GetTimestamp();
            bool submitted = SubmitInput(frame);
            _inputTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tIn;
            _inputCalls++;
            if (!submitted) continue;
            long tOut = System.Diagnostics.Stopwatch.GetTimestamp();
            bool gotFrame = DrainOutput(out var f);
            _outputTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tOut;
            _outputCalls++;
            if (gotFrame && f != null) { bgra = f; got = true; }
        }
        return got;
    }

    private byte[] _nalPending = Array.Empty<byte>();
    private readonly List<byte[]> _accessUnit = new();
    private bool _accessUnitIsIdr;

    private static readonly HashSet<int> SmallNalTypes = new() { 6, 7, 8, 9 };

    private static int FindStartCode(byte[] data, int from)
    {
        for (int i = from; i + 2 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            if (data[i + 2] == 1) return i;
            if (data[i + 2] == 0 && i + 3 < data.Length && data[i + 3] == 1) return i;
        }
        return -1;
    }

    private static int StartCodeLength(byte[] nal)
    {
        if (nal.Length >= 4 && nal[0] == 0 && nal[1] == 0 && nal[2] == 0 && nal[3] == 1) return 4;
        if (nal.Length >= 3 && nal[0] == 0 && nal[1] == 0 && nal[2] == 1) return 3;
        return 0;
    }

    private static int NalTypeOf(byte[] nal)
    {
        int off = StartCodeLength(nal);
        if (off == 0 || off >= nal.Length) return -1;
        return nal[off] & 0x1F;
    }

    private static bool LooksTruncated(byte[] nal)
    {
        int n = nal.Length;
        return n >= 2 && nal[n - 1] == 0 && nal[n - 2] == 0;
    }

    /// <summary>slice 头部第一个 Exp-Golomb 值 first_mb_in_slice == 0 表示这是帧的首个 slice。</summary>
    private static bool IsFirstSliceOfFrame(byte[] nal)
    {
        int off = StartCodeLength(nal) + 1; // 跳过 NAL header 字节
        if (off >= nal.Length) return false;
        try
        {
            int byteIndex = off, bitIndex = 0;
            int ReadBit()
            {
                if (byteIndex >= nal.Length) throw new IndexOutOfRangeException();
                int bit = (nal[byteIndex] >> (7 - bitIndex)) & 1;
                if (++bitIndex == 8) { bitIndex = 0; byteIndex++; }
                return bit;
            }
            int zeros = 0;
            while (ReadBit() == 0) { zeros++; if (zeros > 32) return false; }
            int value = 0;
            for (int i = 0; i < zeros; i++) value = (value << 1) | ReadBit();
            return value == 0; // (1<<zeros)-1+value 恒 >= 0，这里 zeros==0 时 value 必须为 0
        }
        catch { return false; }
    }

    private void CollectAccessUnits(byte[] chunk, List<byte[]> frames)
    {
        byte[] data;
        if (_nalPending.Length > 0)
        {
            data = new byte[_nalPending.Length + chunk.Length];
            Buffer.BlockCopy(_nalPending, 0, data, 0, _nalPending.Length);
            Buffer.BlockCopy(chunk, 0, data, _nalPending.Length, chunk.Length);
            _nalPending = Array.Empty<byte>();
        }
        else data = chunk;

        var positions = new List<int>();
        for (int from = 0; ;)
        {
            int p = FindStartCode(data, from);
            if (p < 0) break;
            positions.Add(p);
            from = p + 3;
        }
        if (positions.Count == 0)
        {
            if (data.Length <= 2_000_000) _nalPending = data;
            return;
        }
        for (int i = 0; i < positions.Count - 1; i++)
        {
            var nal = new byte[positions[i + 1] - positions[i]];
            Buffer.BlockCopy(data, positions[i], nal, 0, nal.Length);
            ProcessNal(nal, frames);
        }
        var last = new byte[data.Length - positions[^1]];
        Buffer.BlockCopy(data, positions[^1], last, 0, last.Length);
        int lastType = NalTypeOf(last);
        if (SmallNalTypes.Contains(lastType) || !LooksTruncated(last))
        {
            ProcessNal(last, frames);
        }
        else
        {
            _nalPending = last; // 被分包截断的最后一个 NAL，等下一包拼完整
        }
    }

    private void ProcessNal(byte[] nal, List<byte[]> frames)
    {
        int type = NalTypeOf(nal);
        if (type < 0) return;
                if (type == 1 || type == 5)
        {
            bool firstSlice = IsFirstSliceOfFrame(nal);
            bool typeSwitch =
                (type == 5 && !_accessUnitIsIdr && _accessUnit.Count > 0) ||
                (type == 1 && _accessUnitIsIdr && _accessUnit.Count > 0);
            if ((firstSlice || typeSwitch) && _accessUnit.Count > 0) FlushAccessUnit(frames);

            if (type == 5)
            {
                _accessUnit.Add(nal);
                _accessUnitIsIdr = true;
                return;
            }
            // 还没配置解码器（没收到 SPS/PPS）或还没见过关键帧时的 P 帧没有参考帧，直接丢弃
            if (_mft != null) _accessUnit.Add(nal);
            return;
        }

        // SEI / AUD / SPS / PPS 等非 slice NAL 表示上一帧结束
        if (_accessUnit.Count > 0) FlushAccessUnit(frames);
        if (type == 7)
        {
            _sps = nal;
            var info = ParseSps(nal);
            if (info != null)
            {
                _spsValid = true;
                _visW = info.Width; _visH = info.Height;
                _cropLeft = info.CropLeft; _cropTop = info.CropTop;
                Width = info.Width; Height = info.Height;
                AppLog.Info("H264Decoder", $"SPS 解析成功：编码 {info.CodedWidth}x{info.CodedHeight} 裁剪 L{info.CropLeft} R{info.CropRight} T{info.CropTop} B{info.CropBottom} → 可见 {info.Width}x{info.Height}");
            }
        }
        else if (type == 8) _pps = nal;
    }

    private sealed class SpsInfo
    {
        public int Width, Height, CodedWidth, CodedHeight, CropLeft, CropRight, CropTop, CropBottom;
    }

    private sealed class BitReader
    {
        private readonly byte[] _buf; private int _byte, _bit;
        public BitReader(byte[] buf, int offset) { _buf = buf; _byte = offset; _bit = 0; }
        public int ReadBits(int count)
        {
            int result = 0;
            for (int i = 0; i < count; i++)
            {
                if (_byte >= _buf.Length) throw new IndexOutOfRangeException();
                int bit = (_buf[_byte] >> (7 - _bit)) & 1;
                result = (result << 1) | bit;
                if (++_bit == 8) { _bit = 0; _byte++; }
            }
            return result;
        }
        public int ReadUE()
        {
            int zeros = 0;
            while (ReadBits(1) == 0) { zeros++; if (zeros > 32) throw new InvalidOperationException("Invalid Exp-Golomb"); }
            if (zeros == 0) return 0;
            long value = ReadBits(zeros);
            return (int)((1L << zeros) - 1 + value);
        }
        public int ReadSE()
        {
            int value = ReadUE();
            int sign = (value & 1) != 0 ? 1 : -1;
            return sign * (int)Math.Ceiling(value / 2.0);
        }
    }

    private static SpsInfo? ParseSps(byte[] nal)
    {
        try
        {
            int offset = StartCodeLength(nal);
            if (offset == 0 || offset >= nal.Length || (nal[offset] & 0x1F) != 7) return null;
            // 去掉 NAL header 和防竞争字节（00 00 03 → 00 00）
            var rbsp = new List<byte>(nal.Length);
            for (int i = offset + 1; i < nal.Length; i++)
            {
                if (i + 2 < nal.Length && nal[i] == 0 && nal[i + 1] == 0 && nal[i + 2] == 3)
                {
                    rbsp.Add(0); rbsp.Add(0); i += 2;
                }
                else rbsp.Add(nal[i]);
            }
            var br = new BitReader(rbsp.ToArray(), 0);
            int profileIdc = br.ReadBits(8);
            br.ReadBits(8); br.ReadBits(8);
            br.ReadUE(); // seq_parameter_set_id
            int chromaFormatIdc = 1, separateColourPlaneFlag = 0;
            int[] highProfiles = { 100, 110, 122, 244, 44, 83, 86, 118, 128, 138, 139, 134, 135 };
            if (Array.IndexOf(highProfiles, profileIdc) >= 0)
            {
                chromaFormatIdc = br.ReadUE();
                if (chromaFormatIdc == 3) separateColourPlaneFlag = br.ReadBits(1);
                br.ReadUE(); // bit_depth_luma_minus8
                br.ReadUE(); // bit_depth_chroma_minus8
                br.ReadBits(1); // qpprime_y_zero_transform_bypass_flag
                int seqScalingMatrixPresentFlag = br.ReadBits(1);
                if (seqScalingMatrixPresentFlag != 0)
                {
                    int count = chromaFormatIdc != 3 ? 8 : 12;
                    for (int i = 0; i < count; i++)
                    {
                        int present = br.ReadBits(1);
                        if (present != 0)
                        {
                            int size = i < 6 ? 16 : 64;
                            int lastScale = 8, nextScale = 8;
                            for (int j = 0; j < size; j++)
                            {
                                if (nextScale != 0)
                                {
                                    int delta = br.ReadSE();
                                    nextScale = (lastScale + delta + 256) % 256;
                                }
                                lastScale = nextScale == 0 ? lastScale : nextScale;
                            }
                        }
                    }
                }
            }
            br.ReadUE(); // log2_max_frame_num_minus4
            int picOrderCntType = br.ReadUE();
            if (picOrderCntType == 0) br.ReadUE();
            else if (picOrderCntType == 1)
            {
                br.ReadBits(1); br.ReadSE(); br.ReadSE();
                int n = br.ReadUE();
                for (int i = 0; i < n; i++) br.ReadSE();
            }
            br.ReadUE(); // max_num_ref_frames
            br.ReadBits(1); // gaps_in_frame_num_value_allowed_flag
            int picWidthInMbsMinus1 = br.ReadUE();
            int picHeightInMapUnitsMinus1 = br.ReadUE();
            int frameMbsOnlyFlag = br.ReadBits(1);
            if (frameMbsOnlyFlag == 0) br.ReadBits(1);
            br.ReadBits(1); // direct_8x8_inference_flag
            int fl = 0, fr = 0, ft = 0, fb = 0;
            if (br.ReadBits(1) != 0)
            {
                fl = br.ReadUE(); fr = br.ReadUE(); ft = br.ReadUE(); fb = br.ReadUE();
            }
            int codedW = (picWidthInMbsMinus1 + 1) * 16;
            int codedH = (2 - frameMbsOnlyFlag) * (picHeightInMapUnitsMinus1 + 1) * 16;
            int unitX = 1, unitY = 2 - frameMbsOnlyFlag;
            if (chromaFormatIdc != 0 && separateColourPlaneFlag == 0)
            {
                int subW = chromaFormatIdc == 3 ? 1 : 2;
                int subH = chromaFormatIdc == 1 ? 2 : 1;
                unitX = subW; unitY = subH * (2 - frameMbsOnlyFlag);
            }
            int cropL = fl * unitX, cropR = fr * unitX, cropT = ft * unitY, cropB = fb * unitY;
            int w = codedW - cropL - cropR, h = codedH - cropT - cropB;
            if (w <= 0 || h <= 0) return null;
            return new SpsInfo { Width = w, Height = h, CodedWidth = codedW, CodedHeight = codedH, CropLeft = cropL, CropRight = cropR, CropTop = cropT, CropBottom = cropB };
        }
        catch { return null; }
    }

    private void FlushAccessUnit(List<byte[]> frames)
    {
        if (_accessUnit.Count == 0) return;
        bool isKey = _accessUnitIsIdr;
        var units = _accessUnit.ToArray();
        _accessUnit.Clear();
        _accessUnitIsIdr = false;
        int prefix = isKey ? _sps.Length + _pps.Length : 0;
        int total = prefix;
        foreach (var u in units) total += u.Length;
        var buf = new byte[total];
        int pos = 0;
        if (isKey)
        {
            if (_sps.Length > 0) { Buffer.BlockCopy(_sps, 0, buf, pos, _sps.Length); pos += _sps.Length; }
            if (_pps.Length > 0) { Buffer.BlockCopy(_pps, 0, buf, pos, _pps.Length); pos += _pps.Length; }
        }
        foreach (var u in units) { Buffer.BlockCopy(u, 0, buf, pos, u.Length); pos += u.Length; }
        frames.Add(buf);
    }
    private int _initErrorLogged;

    private bool Initialize()
    {
        try
        {
            if (!_mfStarted) { int hrStart = MFStartup(MF_VERSION, 0); if (hrStart < 0) { LastError = "MFStartup 失败 0x" + hrStart.ToString("X8"); return false; } _mfStarted = true; }
            var type = Type.GetTypeFromCLSID(CLSID_MSH264DecoderMFT);
            if (type == null) { LastError = "未找到 H264 解码器"; return false; }
            _mft = (IMFTransform)Activator.CreateInstance(type)!;
            int hr = _mft.GetStreamCount(out uint ins, out uint outs);
            if (hr < 0 || ins == 0 || outs == 0) { LastError = "解码器流数量异常"; return false; }
            // 打开低延迟模式：否则 MS H264 解码器会等待十几帧再吐帧，表现为首帧黑屏数秒、画面掉帧、UI 线程输入卡顿
            try
            {
                if (_mft.GetAttributes(out var attrs) >= 0 && attrs != null)
                {
                    int hrLow = attrs.SetUINT32(ref MF_LOW_LATENCY, 1);
                    AppLog.Info("H264Decoder", $"低延迟模式 MF_LOW_LATENCY hr=0x{hrLow:X8}");
                    Marshal.ReleaseComObject(attrs);
                }
            }
            catch (Exception ex) { AppLog.Warn("H264Decoder", "设置低延迟属性失败：" + ex.Message); }
            _inId = 0; _outId = 0;
            _mft.GetInputStreamInfo(0, out _);
            _mft.GetOutputStreamInfo(0, out var osi);
            // 输入类型
            hr = MFCreateMediaType(out var inType);
            inType.SetGUID(ref MF_MT_MAJOR_TYPE, ref MediaType_Video);
            inType.SetGUID(ref MF_MT_SUBTYPE, ref VideoFormat_H264);
            // 不在输入类型上设置 MF_MT_MPEG_SEQUENCE_HEADER（微软 H264 解码器 MFT 对该属性格式要求严格，Annex-B 会返回 E_INVALIDARG），
            // 改为在码流中以带内 SPS/PPS 方式提供。
            hr = _mft.SetInputType(0, inType, 0);
            if (hr < 0) { LastError = "SetInputType 失败 0x" + hr.ToString("X8"); return false; }
            // 选择 NV12 输出类型
            bool setOut = false; int lastHr = 0;
            for (uint idx = 0; idx < 16; idx++)
            {
                lastHr = _mft.GetOutputAvailableType(0, idx, out var outType);
                if (lastHr < 0) break;
                outType.GetGUID(ref MF_MT_SUBTYPE, out var sub);
                if (sub == VideoFormat_NV12)
                {
                    outType.GetUINT64(ref MF_MT_FRAME_SIZE, out ulong fs);
                    // MFSetAttributeSize: 高 32 位为宽，低 32 位为高
                    _codedW = (int)(fs >> 32); _codedH = (int)(fs & 0xFFFFFFFF);
                    if (!_spsValid || Width == 0 || Height == 0) { Width = _codedW; Height = _codedH; }
                    var hr2 = _mft.SetOutputType(0, outType, 0);
                    if (hr2 >= 0) { setOut = true; _osi = osi; break; }
                    lastHr = hr2;
                }
            }
            if (!setOut) { LastError = "SetOutputType(NV12) 失败 0x" + lastHr.ToString("X8"); return false; }
            // 重新确认实际输出尺寸
            if (_mft.GetOutputStreamInfo(0, out var osi2) >= 0) _osi = osi2;
            _mft.ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
            _mft.ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
            _sampleTime = 0;
        _nalPending = Array.Empty<byte>();
        _accessUnit.Clear();
        _accessUnitIsIdr = false;
            AppLog.Info("H264Decoder", $"H264 硬解已初始化 {Width}x{Height}");
            return true;
        }
        catch (Exception ex) { LastError = ex.Message; AppLog.Error("H264Decoder", "初始化失败：" + ex); }
        try { if (_mft != null) Marshal.ReleaseComObject(_mft); } catch { }
        _mft = null; Width = 0; Height = 0;
        return false;
    }
    private bool _spsValid;
    private int _codedW, _codedH, _cropLeft, _cropTop, _visW, _visH;
    private MFT_OUTPUT_STREAM_INFO _osi;

    private bool SubmitInput(byte[] input)
    {
        if (_mft == null) return false;
        int hrBuf = MFCreateMemoryBuffer((uint)input.Length, out var buf);
        if (hrBuf < 0 || buf == null) return false;
        buf.Lock(out IntPtr ptr, out _, out _);
        Marshal.Copy(input, 0, ptr, input.Length);
        buf.Unlock();
        buf.SetCurrentLength((uint)input.Length);
        int hrSample = MFCreateSample(out var sample);
        if (hrSample < 0 || sample == null) return false;
        sample.AddBuffer(buf);
        sample.SetSampleTime(_sampleTime);
        sample.SetSampleDuration(166666);
        _sampleTime += 166666;
        int hr = _mft.ProcessInput(0, sample, 0);
        if (hr < 0) { AppLog.Debug("H264Decoder", "ProcessInput 0x" + hr.ToString("X8")); return false; }
        return true;
    }

    private bool DrainOutput(out byte[]? bgra)
    {
        bgra = null;
        if (_mft == null) return false;
        bool got = false;
        for (int guard = 0; guard < 32; guard++)
        {
            bool provides = (_osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
            int structSize = Marshal.SizeOf<MFT_OUTPUT_DATA_BUFFER>();
            IntPtr arrPtr = Marshal.AllocHGlobal(structSize);
            IMFSample? outSample = null;
            IMFMediaBuffer? outBuf = null;
            IntPtr samplePtr = IntPtr.Zero;
            try
            {
                if (!provides)
                {
                    // 输出样本每次新建（微软 H264 解码器 MFT 会保留/校验调用方样本，跨帧复用会返回 E_FAIL），
                    // 但 NV12 与 BGRA 缓冲都在托管侧复用，消除了每帧 20MB 的 GC 分配。
                    int cw0 = _codedW > 0 ? _codedW : Width, ch0 = _codedH > 0 ? _codedH : Height;
                    int need = cw0 * ch0 * 3 / 2 + 4096;
                    if (MFCreateMemoryBuffer((uint)need, out outBuf) < 0 || outBuf == null) return got;
                    if (MFCreateSample(out outSample) < 0 || outSample == null) return got;
                    outSample.AddBuffer(outBuf);
                    samplePtr = Marshal.GetComInterfaceForObject(outSample, typeof(IMFSample));
                }
                var outData = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = samplePtr, dwStatus = 0, pEvents = IntPtr.Zero };
                Marshal.StructureToPtr(outData, arrPtr, false);
                long tProc = System.Diagnostics.Stopwatch.GetTimestamp();
                int hr = _mft.ProcessOutput(0, 1, arrPtr, out _);
                _procTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tProc; _procCalls++;
                outData = Marshal.PtrToStructure<MFT_OUTPUT_DATA_BUFFER>(arrPtr);
                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return got;
                if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    RenegotiateOutput();
                    continue;
                }
                if (hr < 0)
                {
                    if (_initErrorLogged++ < 3) AppLog.Warn("H264Decoder", $"ProcessOutput 失败 0x{hr:X8}");
                    return got;
                }
                IMFSample? actual = outSample;
                IntPtr actualPtr = outData.pSample;
                if (provides && actualPtr != IntPtr.Zero)
                {
                    // MFT 自行分配的样本：用 RCW 包装后马上释放原始引用
                    actual = (IMFSample)Marshal.GetObjectForIUnknown(actualPtr);
                    Marshal.Release(actualPtr);
                }
                if (actual != null)
                {
                    var contig = actual.ConvertToContiguousBuffer(out var c) >= 0 ? c : null;
                    if (contig != null)
                    {
                        contig.Lock(out IntPtr p, out uint maxLen, out uint curLen);
                        int cw = _codedW > 0 ? _codedW : Width;
                        int ch = _codedH > 0 ? _codedH : Height;
                        int nvNeed = cw * ch * 3 / 2;
                        if (cw > 0 && ch > 0 && curLen >= (uint)nvNeed)
                        {
                            if (_nv12Buf.Length != nvNeed) _nv12Buf = new byte[nvNeed];
                            long tCopy = System.Diagnostics.Stopwatch.GetTimestamp();
                            Marshal.Copy(p, _nv12Buf, 0, nvNeed);
                            _copyTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tCopy;
                            // 按 SPS 裁剪信息去掉编码器的 16 对齐填充（如 1328x2864 → 1320x2856），只输出可见区域
                            int ow = _visW > 0 ? Math.Min(_visW, cw - Math.Max(0, _cropLeft)) : cw - Math.Max(0, _cropLeft);
                            int oh = _visH > 0 ? Math.Min(_visH, ch - Math.Max(0, _cropTop)) : ch - Math.Max(0, _cropTop);
                            int cl = Math.Clamp(_cropLeft, 0, Math.Max(0, cw - 2));
                            int ct = Math.Clamp(_cropTop, 0, Math.Max(0, ch - 2));
                            // 复用 BGRA 环形缓冲（8 帧余量），消除每帧 15MB 的 LOH 分配与 GC 停顿
                            var dst = NextBgraBuffer(ow * oh * 4);
                            long tConv = System.Diagnostics.Stopwatch.GetTimestamp();
                            Nv12ToBgraCropped(_nv12Buf, cw, ch, cl, ct, ow, oh, dst);
                            _convTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tConv;
                            bgra = dst;
                            got = true;
                        }
                        contig.Unlock();
                        Marshal.ReleaseComObject(contig);
                    }
                    if (provides) Marshal.ReleaseComObject(actual);
                }
                continue; // 继续排空解码器队列，直到 NEED_MORE_INPUT，否则下一个输入会被拒绝（MF_E_NOTACCEPTING）
            }
            finally
            {
                if (samplePtr != IntPtr.Zero) { try { Marshal.Release(samplePtr); } catch { } }
                if (!provides)
                {
                    try { if (outSample != null) Marshal.ReleaseComObject(outSample); } catch { }
                    try { if (outBuf != null) Marshal.ReleaseComObject(outBuf); } catch { }
                }
                Marshal.FreeHGlobal(arrPtr);
            }
        }
        return got;
    }

    private byte[] _nv12Buf = Array.Empty<byte>();
    private long _collectTicks, _inputTicks, _outputTicks, _inputCalls, _outputCalls, _procTicks, _procCalls, _copyTicks, _convTicks;
    public string TimingText
    {
        get
        {
            double fq = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            double feeds = Math.Max(1, _inputCalls);
            return $"collect={_collectTicks / fq / feeds:0.0} input={_inputTicks / fq / feeds:0.0} out={_outputTicks / fq / feeds:0.0}(proc={_procTicks / fq / feeds:0.0} copy={_copyTicks / fq / feeds:0.0} conv={_convTicks / fq / feeds:0.0}) frames={_procCalls}"; 
        }
    }
    private readonly List<byte[]> _bgraRing = new();
    private int _bgraRingIndex;

    private byte[] NextBgraBuffer(int size)
    {
        if (_bgraRing.Count == 0 || _bgraRing[0].Length != size)
        {
            _bgraRing.Clear();
            for (int i = 0; i < 8; i++) _bgraRing.Add(new byte[size]);
            _bgraRingIndex = 0;
        }
        var buf = _bgraRing[_bgraRingIndex];
        _bgraRingIndex = (_bgraRingIndex + 1) % _bgraRing.Count;
        return buf;
    }

    private void RenegotiateOutput()
    {
        if (_mft == null) return;
        for (uint idx = 0; idx < 16; idx++)
        {
            if (_mft.GetOutputAvailableType(0, idx, out var outType) < 0) break;
            outType.GetGUID(ref MF_MT_SUBTYPE, out var sub);
            if (sub == VideoFormat_NV12)
            {
                outType.GetUINT64(ref MF_MT_FRAME_SIZE, out ulong fs);
                int w = (int)(fs >> 32), h = (int)(fs & 0xFFFFFFFF);
                if (w > 0 && h > 0) { _codedW = w; _codedH = h; if (!_spsValid || Width == 0 || Height == 0) { Width = w; Height = h; } }
                if (_mft.SetOutputType(0, outType, 0) >= 0) { _mft.GetOutputStreamInfo(0, out _osi); break; }
            }
        }
    }

    public static byte[] Nv12ToBgra(byte[] nv12, int width, int height) => Nv12ToBgraCropped(nv12, width, height, 0, 0, width, height);

    /// <summary>NV12 → BGRA，支持从编码帧（codedW×codedH）左上角裁剪出可见区域（cropX,cropY,width,height）。</summary>
    public static byte[] Nv12ToBgraCropped(byte[] nv12, int codedW, int codedH, int cropX, int cropY, int width, int height)
    {
        if (width <= 0 || height <= 0) return Array.Empty<byte>();
        var bgra = new byte[width * height * 4];
        Nv12ToBgraCropped(nv12, codedW, codedH, cropX, cropY, width, height, bgra);
        return bgra;
    }

    /// <summary>NV12 → BGRA 写入调用方复用的目标缓冲；SSSE3 SIMD（每轮 16 像素）+ 标量收尾。</summary>
    public static unsafe void Nv12ToBgraCropped(byte[] nv12, int codedW, int codedH, int cropX, int cropY, int width, int height, byte[] bgra)
    {
        if (width <= 0 || height <= 0) return;
        int ySize = codedW * codedH;
        fixed (byte* py0 = nv12)
        fixed (byte* pb0 = bgra)
        {
            byte* py = py0;
            byte* pb = pb0;
            bool simd = Ssse3.IsSupported;
            var zeroB = Vector128<byte>.Zero;
            var c128 = Vector128.Create((short)128);
            var cR = Vector128.Create((short)22970);   // 1.4020 * 32768 / 2
            var cB = Vector128.Create((short)29032);   // 1.7720 * 32768 / 2
            var cGU = Vector128.Create((short)-5638);  // -0.3441 * 32768 / 2
            var cGV = Vector128.Create((short)-11700); // -0.7141 * 32768 / 2
            var ff = Vector128.Create((byte)0xFF);
            var uMask = Vector128.Create((ushort)0x00FF).AsByte();
            Parallel.For(0, height, y =>
            {
                byte* yRow = py + (cropY + y) * codedW + cropX;
                byte* uvRow = py + ySize + ((cropY + y) >> 1) * codedW + cropX;
                byte* dRow = pb + y * width * 4;
                int x = 0;
                if (simd)
                {
                    int simdEnd = width - 16;
                    for (; x <= simdEnd; x += 16)
                    {
                        var yv = Sse2.LoadVector128(yRow + x);
                        var yLo = Sse2.UnpackLow(yv, zeroB).AsInt16();
                        var yHi = Sse2.UnpackHigh(yv, zeroB).AsInt16();
                        var uv = Sse2.LoadVector128(uvRow + x).AsUInt16();
                        var u16 = Sse2.And(uv.AsByte(), uMask).AsUInt16();
                        var v16 = Sse2.ShiftRightLogical(uv, 8);
                        var uL = Sse2.Subtract(Sse2.UnpackLow(u16, u16).AsInt16(), c128);
                        var uH = Sse2.Subtract(Sse2.UnpackHigh(u16, u16).AsInt16(), c128);
                        var vL = Sse2.Subtract(Sse2.UnpackLow(v16, v16).AsInt16(), c128);
                        var vH = Sse2.Subtract(Sse2.UnpackHigh(v16, v16).AsInt16(), c128);

                        var rL = Ssse3.MultiplyHighRoundScale(vL, cR); rL = Sse2.Add(rL, rL);
                        var rH = Ssse3.MultiplyHighRoundScale(vH, cR); rH = Sse2.Add(rH, rH);
                        var bL = Ssse3.MultiplyHighRoundScale(uL, cB); bL = Sse2.Add(bL, bL);
                        var bH = Ssse3.MultiplyHighRoundScale(uH, cB); bH = Sse2.Add(bH, bH);
                        var gL = Sse2.Add(Ssse3.MultiplyHighRoundScale(uL, cGU), Ssse3.MultiplyHighRoundScale(vL, cGV)); gL = Sse2.Add(gL, gL);
                        var gH = Sse2.Add(Ssse3.MultiplyHighRoundScale(uH, cGU), Ssse3.MultiplyHighRoundScale(vH, cGV)); gH = Sse2.Add(gH, gH);

                        var r8 = Sse2.PackUnsignedSaturate(Sse2.Add(yLo, rL), Sse2.Add(yHi, rH));
                        var g8 = Sse2.PackUnsignedSaturate(Sse2.Add(yLo, gL), Sse2.Add(yHi, gH));
                        var b8 = Sse2.PackUnsignedSaturate(Sse2.Add(yLo, bL), Sse2.Add(yHi, bH));

                        var bgLo = Sse2.UnpackLow(b8, g8).AsUInt16();
                        var bgHi = Sse2.UnpackHigh(b8, g8).AsUInt16();
                        var raLo = Sse2.UnpackLow(r8, ff).AsUInt16();
                        var raHi = Sse2.UnpackHigh(r8, ff).AsUInt16();
                        Sse2.Store(dRow + x * 4, Sse2.UnpackLow(bgLo, raLo).AsByte());
                        Sse2.Store(dRow + x * 4 + 16, Sse2.UnpackHigh(bgLo, raLo).AsByte());
                        Sse2.Store(dRow + x * 4 + 32, Sse2.UnpackLow(bgHi, raHi).AsByte());
                        Sse2.Store(dRow + x * 4 + 48, Sse2.UnpackHigh(bgHi, raHi).AsByte());
                    }
                }
                for (; x + 1 < width; x += 2)
                {
                    int uvIdx = x;
                    int U = uvRow[uvIdx] - 128;
                    int V = uvRow[uvIdx + 1] - 128;
                    int rV = (1436 * V) >> 10;
                    int gUV = (-352 * U - 731 * V) >> 10;
                    int bU = (1815 * U) >> 10;
                    int y0 = yRow[x];
                    int y1 = yRow[x + 1];
                    int r0 = y0 + rV, g0 = y0 + gUV, b0 = y0 + bU;
                    int r1 = y1 + rV, g1 = y1 + gUV, b1 = y1 + bU;
                    byte* o = dRow + x * 4;
                    o[0] = (byte)(b0 < 0 ? 0 : b0 > 255 ? 255 : b0);
                    o[1] = (byte)(g0 < 0 ? 0 : g0 > 255 ? 255 : g0);
                    o[2] = (byte)(r0 < 0 ? 0 : r0 > 255 ? 255 : r0);
                    o[3] = 255;
                    o[4] = (byte)(b1 < 0 ? 0 : b1 > 255 ? 255 : b1);
                    o[5] = (byte)(g1 < 0 ? 0 : g1 > 255 ? 255 : g1);
                    o[6] = (byte)(r1 < 0 ? 0 : r1 > 255 ? 255 : r1);
                    o[7] = 255;
                }
                if (x < width)
                {
                    int uvIdx = x;
                    int U = uvRow[uvIdx] - 128;
                    int V = uvRow[uvIdx + 1] - 128;
                    int y0 = yRow[x];
                    int r0 = y0 + ((1436 * V) >> 10);
                    int g0 = y0 + ((-352 * U - 731 * V) >> 10);
                    int b0 = y0 + ((1815 * U) >> 10);
                    byte* o = dRow + x * 4;
                    o[0] = (byte)(b0 < 0 ? 0 : b0 > 255 ? 255 : b0);
                    o[1] = (byte)(g0 < 0 ? 0 : g0 > 255 ? 255 : g0);
                    o[2] = (byte)(r0 < 0 ? 0 : r0 > 255 ? 255 : r0);
                    o[3] = 255;
                }
            });
        }
    }

    public void Reset()
    {
        try { _mft?.ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero); } catch { }
        _sampleTime = 0;
    }

    public void Dispose()
    {
        try { if (_mft != null) Marshal.ReleaseComObject(_mft); } catch { }
        _mft = null;
        try { _bgraRing.Clear(); } catch { }
        try { if (_mfStarted) MFShutdown(); } catch { }
        _mfStarted = false;
    }

    // ================= COM 接口（vtable 顺序严格匹配 mfidl.h） =================
    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, IntPtr pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType : IMFAttributes
    {
        // 注意：C# 接口继承编译器不会重复基接口槽位，这里必须显式补 IMFMediaType 自身 5 个方法
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    // 注意：C# 的 COM 互操作不会把基接口方法计入派生接口的 vtable 槽位，
    // 因此这里必须完整复制 IMFAttributes 的 30 个方法，后面的 IMFSample 自身方法才能落在正确槽位，否则调用会崩溃。
    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, byte[] pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, IntPtr pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        // IMFSample 自身方法（槽位 33 起）
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("BF94C121-5B05-4E6F-8000-BA598961414D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFTransform
    {
        [PreserveSig] int GetStreamLimits(out uint pdwInputMinimum, out uint pdwInputMaximum, out uint pdwOutputMinimum, out uint pdwOutputMaximum);
        [PreserveSig] int GetStreamCount(out uint pcInputStreams, out uint pcOutputStreams);
        [PreserveSig] int GetStreamIDs(uint dwInputIDArraySize, [Out] uint[] pdwInputIDs, uint dwOutputIDArraySize, [Out] uint[] pdwOutputIDs);
        [PreserveSig] int GetInputStreamInfo(uint dwInputStreamID, out MFT_INPUT_STREAM_INFO pStreamInfo);
        [PreserveSig] int GetOutputStreamInfo(uint dwOutputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
        [PreserveSig] int GetAttributes(out IMFAttributes pAttributes);
        [PreserveSig] int GetInputStreamAttributes(uint dwInputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int GetOutputStreamAttributes(uint dwOutputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int DeleteInputStream(uint dwStreamID);
        [PreserveSig] int AddInputStreams(uint cStreams, [In] uint[] adwStreamIDs);
        [PreserveSig] int GetInputAvailableType(uint dwInputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int GetOutputAvailableType(uint dwOutputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int SetInputType(uint dwInputStreamID, [MarshalAs(UnmanagedType.Interface)] IMFMediaType pType, uint dwFlags);
        [PreserveSig] int SetOutputType(uint dwOutputStreamID, [MarshalAs(UnmanagedType.Interface)] IMFMediaType pType, uint dwFlags);
        [PreserveSig] int GetInputCurrentType(uint dwInputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetOutputCurrentType(uint dwOutputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetInputStatus(uint dwInputStreamID, out uint pdwFlags);
        [PreserveSig] int GetOutputStatus(out uint pdwFlags);
        [PreserveSig] int SetOutputBounds(long hnsLowerBound, long hnsUpperBound);
        [PreserveSig] int ProcessEvent(uint dwInputStreamID, IntPtr pEvent);
        [PreserveSig] int ProcessMessage(uint eMessage, IntPtr ulParam);
        [PreserveSig] int ProcessInput(uint dwInputStreamID, IMFSample pSample, uint dwFlags);
        [PreserveSig] int ProcessOutput(uint dwFlags, uint cOutputBufferCount, IntPtr pOutputSamples, out uint pdwStatus);
    }
}