using System.Buffers.Binary;
using System.Text;

namespace HoKit.WinUI.Services;

/// <summary>resources.index 定向改写（移植自原版 resource-index-writer.ts，支持 RestoolV2 data-table 与 Restool 5.x/6.x record-item 两种布局）。</summary>
public static class ResourceIndexEditor
{
    public sealed class AppliedChange
    {
        public uint Id { get; init; }
        public List<uint> Tags { get; init; } = new();
        public List<string> Previous { get; init; } = new();
        public string Next { get; init; } = "";
    }

    public sealed class VariantView
    {
        public uint Tag { get; init; }
        public string Value { get; init; } = "";
    }

    private sealed class IndexTable
    {
        public string Toolchain = "";
        public string Layout = "record-item";
        public int DataSegmentOffset = -1;
        public List<(int Offset, int QualCount, int SegmentOffset)> Variants = new();
    }

    private sealed class VariantPointer
    {
        public uint Tag;
        public int PointerField;
        public string Current = "";
        public int QualifierCount;
        public uint RecordType;
        public byte[]? RawNameField;
    }

    private sealed class Scanned
    {
        public string Layout = "record-item";
        public byte[] Data = Array.Empty<byte>();
        public Dictionary<uint, List<VariantPointer>> ById = new();
        public List<uint> Order = new();
    }

    // ---------------- 表结构解析（与 resource-index-table.ts 一致） ----------------
    private static int FindBytes(byte[] data, byte[] pattern, int from, int toExclusive)
    {
        toExclusive = Math.Min(toExclusive, data.Length);
        for (int i = Math.Max(0, from); i <= toExclusive - pattern.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < pattern.Length; j++) if (data[i + j] != pattern[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    private static bool IsIdss(byte[] data, int offset)
    {
        if (offset < 0 || offset + 8 > data.Length) return false;
        if (Encoding.ASCII.GetString(data, offset, 4) != "IDSS") return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
        if (count == 0 || offset + 8 + count * 8L > data.Length) return false;
        uint firstId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 8));
        uint firstOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 12));
        return firstOff + 12 <= data.Length && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)firstOff + 8)) == firstId;
    }

    private static int TryDataSegment(byte[] data, int offset)
    {
        if (offset < 0 || offset + 12 > data.Length) return -1;
        if (Encoding.ASCII.GetString(data, offset, 4) != "DATA") return -1;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
        long end = (long)offset + size;
        if (size < 12 || end > data.Length) return -1;
        int pos = offset + 12;
        while (pos < end)
        {
            if (pos + 12 > end) return -1;
            uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4));
            uint vc = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 8));
            if (entrySize != 12 + vc * 8 || vc > 64 || pos + entrySize > end) return -1;
            pos += (int)entrySize;
        }
        return pos == end ? offset : -1;
    }

    private static IndexTable? ParseTable(byte[] data)
    {
        if (data.Length < 136) return null;
        int nul = Array.IndexOf(data, (byte)0, 0, 128);
        string head = Encoding.Latin1.GetString(data, 0, nul == -1 ? 128 : nul).Trim();
        if (head == "" || !head.StartsWith("Restool", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var ch in head) if (ch < 0x20 || ch > 0x7e) return null;
        uint variantCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(132));
        if (variantCount == 0 || variantCount > 1024) return null;
        int keysStart = FindBytes(data, Encoding.ASCII.GetBytes("KEYS"), 132, Math.Min(data.Length, 132 + 16 + 4));
        if (keysStart < 0) return null;
        var table = new IndexTable { Toolchain = head };
        int pos = keysStart;
        for (int i = 0; i < variantCount; i++)
        {
            if (pos + 12 > data.Length || Encoding.ASCII.GetString(data, pos, 4) != "KEYS") return null;
            int qc = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 8));
            if (qc > 32) return null;
            int recEnd = pos + 12 + qc * 8;
            if (recEnd > data.Length) return null;
            table.Variants.Add((pos, qc, (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4))));
            pos = recEnd;
        }
        bool preferData = head.StartsWith("RestoolV2", StringComparison.OrdinalIgnoreCase);
        int dataSeg = TryDataSegment(data, (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(136)));
        if (dataSeg == -1)
        {
            int idx = FindBytes(data, Encoding.ASCII.GetBytes("DATA"), keysStart, data.Length);
            if (idx >= 0) dataSeg = TryDataSegment(data, idx);
        }
        bool canRecord = table.Variants.Count > 0 && table.Variants.All(v => IsIdss(data, v.SegmentOffset));
        bool canData = dataSeg != -1;
        bool useData = preferData ? canData : !canRecord && canData;
        if (useData) { table.Layout = "data-table"; table.DataSegmentOffset = dataSeg; return table; }
        if (canRecord) { table.Layout = "record-item"; return table; }
        return null;
    }

    // ---------------- 扫描与改写 ----------------
    private static string DecodeNul(byte[] data, int start, int len)
    {
        int end = start + len;
        while (end > start && data[end - 1] == 0) end--;
        return Encoding.UTF8.GetString(data, start, end - start);
    }

    private static Scanned Scan(byte[] original)
    {
        var table = ParseTable(original);
        if (table == null) throw new InvalidOperationException("资源索引结构无法识别，无法安全改写");
        var data = (byte[])original.Clone();
        var scanned = new Scanned { Layout = table.Layout, Data = data };
        if (table.Layout == "data-table")
        {
            int segStart = table.DataSegmentOffset;
            uint segLen = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(segStart + 4));
            long segEnd = (long)segStart + segLen;
            if (segEnd > data.Length) throw new InvalidOperationException("资源索引数据段长度越界");
            int pos = segStart + 12;
            while (pos + 12 <= segEnd)
            {
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
                uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4));
                uint vc = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 8));
                if (entrySize < 12 || vc > 64 || entrySize != 12 + vc * 8) throw new InvalidOperationException($"资源索引条目结构异常（id={id}）");
                if (pos + entrySize > segEnd) throw new InvalidOperationException("资源索引条目越出数据段");
                if (vc > 0)
                {
                    var list = new List<VariantPointer>();
                    for (int v = 0; v < vc; v++)
                    {
                        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 12 + v * 8));
                        int pointerField = pos + 16 + v * 8;
                        uint strStart = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pointerField));
                        if (strStart + 2 > data.Length) throw new InvalidOperationException($"资源索引字符串偏移越界（id={id}）");
                        int len = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)strStart));
                        if (strStart + 2 + len > data.Length) throw new InvalidOperationException($"资源索引字符串长度越界（id={id}）");
                        list.Add(new VariantPointer { Tag = tag, PointerField = pointerField, Current = Encoding.UTF8.GetString(data, (int)strStart + 2, len) });
                    }
                    scanned.ById[id] = list;
                    scanned.Order.Add(id);
                }
                pos += (int)entrySize;
            }
            if (pos != segEnd) throw new InvalidOperationException("资源索引条目表与数据段长度不一致");
            return scanned;
        }

        for (int variantIndex = 0; variantIndex < table.Variants.Count; variantIndex++)
        {
            var variant = table.Variants[variantIndex];
            int segOff = variant.SegmentOffset;
            if (segOff < 0 || segOff + 8 > data.Length) throw new InvalidOperationException("资源索引 IDSS 段偏移异常");
            if (Encoding.ASCII.GetString(data, segOff, 4) != "IDSS") throw new InvalidOperationException("资源索引 IDSS 段标记异常");
            uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(segOff + 4));
            if (entryCount == 0 || segOff + 8 + entryCount * 8L > data.Length) throw new InvalidOperationException("资源索引 IDSS 条目表越界");
            for (int i = 0; i < entryCount; i++)
            {
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(segOff + 8 + i * 8));
                int pointerField = segOff + 12 + i * 8;
                uint recordOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pointerField));
                if (recordOffset + 16 > data.Length) throw new InvalidOperationException($"资源索引记录偏移越界（id={id}）");
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)recordOffset));
                uint recordType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)recordOffset + 4));
                uint recordId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)recordOffset + 8));
                long recordEnd = (long)recordOffset + 4 + size;
                if (recordId != id || size < 14 || recordEnd > data.Length) throw new InvalidOperationException($"资源索引记录结构异常（id={id}）");
                int valueLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)recordOffset + 12));
                int valueStart = (int)recordOffset + 14;
                if (valueLen == 0 || valueStart + valueLen + 2 > recordEnd) throw new InvalidOperationException($"资源索引记录值长度越界（id={id}）");
                int nameFieldOffset = valueStart + valueLen;
                int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(nameFieldOffset));
                int nameEnd = nameFieldOffset + 2 + nameLen;
                if (nameEnd > recordEnd) throw new InvalidOperationException($"资源索引记录名称长度越界（id={id}）");
                var rawName = new byte[nameEnd - nameFieldOffset];
                Array.Copy(data, nameFieldOffset, rawName, 0, rawName.Length);
                if (!scanned.ById.TryGetValue(id, out var list)) { list = new List<VariantPointer>(); scanned.ById[id] = list; scanned.Order.Add(id); }
                list.Add(new VariantPointer
                {
                    Tag = (uint)variantIndex,
                    PointerField = pointerField,
                    Current = DecodeNul(data, valueStart, valueLen),
                    QualifierCount = variant.QualCount,
                    RecordType = recordType,
                    RawNameField = rawName
                });
            }
        }
        return scanned;
    }

    public static List<VariantView> ReadVariants(byte[] original, uint id)
    {
        var s = Scan(original);
        if (!s.ById.TryGetValue(id, out var list)) return new();
        return list.Select(v => new VariantView { Tag = v.Tag, Value = v.Current }).ToList();
    }

    public static string? LookupDefault(byte[] original, uint id)
    {
        var s = Scan(original);
        if (!s.ById.TryGetValue(id, out var list) || list.Count == 0) return null;
        if (s.Layout == "data-table")
        {
            var d = list.FirstOrDefault(v => v.Tag == 0) ?? list[0];
            return d.Current;
        }
        var preferred = list.Where(v => v.QualifierCount == 0).OrderBy(v => v.Tag).FirstOrDefault() ?? list.OrderBy(v => v.Tag).First();
        return preferred.Current;
    }

    private static byte[] AppendPayload(byte[] baseData, List<byte[]> appended, long cursor)
    {
        var next = new byte[baseData.Length + appended.Sum(a => a.LongLength)];
        Buffer.BlockCopy(baseData, 0, next, 0, baseData.Length);
        long pos = baseData.Length;
        foreach (var a in appended) { Buffer.BlockCopy(a, 0, next, (int)pos, a.Length); pos += a.Length; }
        BinaryPrimitives.WriteUInt32LittleEndian(next.AsSpan(128), (uint)next.Length);
        return next;
    }

    public static (byte[] Data, List<AppliedChange> Changes) ApplyStringValues(byte[] original, IReadOnlyList<(uint Id, string Value)> changes)
    {
        if (changes.Count == 0) return (original, new List<AppliedChange>());
        foreach (var c in changes)
        {
            int len = Encoding.UTF8.GetByteCount(c.Value);
            if (len == 0 || len > 4096) throw new InvalidOperationException("字符串长度超出索引写入范围（1–4096 字节）");
        }
        var scanned = Scan(original);
        var data = scanned.Data;
        var appended = new List<byte[]>();
        long cursor = data.Length;
        var applied = new List<AppliedChange>();
        foreach (var change in changes)
        {
            if (!scanned.ById.TryGetValue(change.Id, out var variants) || variants.Count == 0)
                throw new InvalidOperationException($"资源索引中不存在资源 ID {change.Id}");
            var ac = new AppliedChange { Id = change.Id, Next = change.Value };
            foreach (var v in variants) { ac.Tags.Add(v.Tag); ac.Previous.Add(v.Current); }
            if (scanned.Layout == "data-table")
            {
                var payload = Encoding.UTF8.GetBytes(change.Value);
                var rec = new byte[payload.Length + 2];
                BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(0), (ushort)payload.Length);
                Buffer.BlockCopy(payload, 0, rec, 2, payload.Length);
                appended.Add(rec);
                foreach (var v in variants) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(v.PointerField), (uint)cursor);
                cursor += rec.Length;
            }
            else
            {
                var valueBytes = Encoding.UTF8.GetBytes(change.Value).Concat(new byte[] { 0 }).ToArray();
                var offsetsByShape = new Dictionary<string, long>();
                foreach (var v in variants)
                {
                    var rawName = v.RawNameField ?? new byte[2];
                    var shapeKey = v.RecordType + ":" + Convert.ToHexString(rawName);
                    if (!offsetsByShape.TryGetValue(shapeKey, out var targetOffset))
                    {
                        int size = 4 + 4 + 2 + valueBytes.Length + rawName.Length;
                        var rec = new byte[4 + size];
                        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0), (uint)size);
                        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(4), v.RecordType);
                        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(8), change.Id);
                        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(12), (ushort)valueBytes.Length);
                        Buffer.BlockCopy(valueBytes, 0, rec, 14, valueBytes.Length);
                        Buffer.BlockCopy(rawName, 0, rec, 14 + valueBytes.Length, rawName.Length);
                        targetOffset = cursor;
                        offsetsByShape[shapeKey] = targetOffset;
                        appended.Add(rec);
                        cursor += rec.Length;
                    }
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(v.PointerField), (uint)targetOffset);
                }
            }
            applied.Add(ac);
        }
        return (AppendPayload(data, appended, cursor), applied);
    }

    public static (byte[] Data, int ChangedCount) RewriteStrings(byte[] original, Func<string, string> transform)
    {
        var scanned = Scan(original);
        var data = scanned.Data;
        var appended = new List<byte[]>();
        long cursor = data.Length;
        int changed = 0;
        foreach (var id in scanned.Order)
        {
            foreach (var v in scanned.ById[id])
            {
                var nextValue = transform(v.Current);
                if (nextValue == v.Current) continue;
                int bytesLen = Encoding.UTF8.GetByteCount(nextValue);
                if (bytesLen == 0 || bytesLen > 4096) throw new InvalidOperationException("改写后的资源字符串长度超出索引范围（1–4096 字节）");
                if (scanned.Layout == "data-table")
                {
                    var payload = Encoding.UTF8.GetBytes(nextValue);
                    var rec = new byte[payload.Length + 2];
                    BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(0), (ushort)payload.Length);
                    Buffer.BlockCopy(payload, 0, rec, 2, payload.Length);
                    appended.Add(rec);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(v.PointerField), (uint)cursor);
                    cursor += rec.Length;
                }
                else
                {
                    var valueBytes = Encoding.UTF8.GetBytes(nextValue).Concat(new byte[] { 0 }).ToArray();
                    var rawName = v.RawNameField ?? new byte[2];
                    int size = 4 + 4 + 2 + valueBytes.Length + rawName.Length;
                    var rec = new byte[4 + size];
                    BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(0), (uint)size);
                    BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(4), v.RecordType);
                    BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(8), id);
                    BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(12), (ushort)valueBytes.Length);
                    Buffer.BlockCopy(valueBytes, 0, rec, 14, valueBytes.Length);
                    Buffer.BlockCopy(rawName, 0, rec, 14 + valueBytes.Length, rawName.Length);
                    appended.Add(rec);
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(v.PointerField), (uint)cursor);
                    cursor += rec.Length;
                }
                changed++;
            }
        }
        if (changed == 0) return (original, 0);
        return (AppendPayload(data, appended, cursor), changed);
    }
}