using System;

namespace Klang_WinUI.Services.Cloud;

/// <summary>
/// 在 FLAC 文件中间找音频帧。边下边播时拖动进度条要用：从目标位置附近的一帧开始，前面接上文件头，
/// 就是一个能从头顺序解码的 FLAC，解码器不需要自己在没下载完的文件里跳来跳去。
/// </summary>
internal sealed class FlacFrames
{
    /// <summary>文件开头最多读这么多来找第一帧（内嵌封面可能有几 MB，超过就不支持）。</summary>
    public const int HeaderLimit = 16 * 1024 * 1024;

    public required byte[] StreamInfo;       // 34 字节
    public required long FirstFrame;         // 第一帧在文件里的位置
    public required int SampleRate;
    public required long TotalSamples;
    private int _blockSize;                  // 固定块长时：帧号 × 它 = 采样位置

    /// <summary>读文件头。read(pos, count) 返回从 pos 开始的字节（不够时可以少给）；不是 FLAC 或格式不对返回 null。</summary>
    public static FlacFrames? Parse(Func<long, int, byte[]> read)
    {
        var head = read(0, 4);
        if (head.Length < 4 || head[0] != 'f' || head[1] != 'L' || head[2] != 'a' || head[3] != 'C') return null;
        long pos = 4;
        byte[]? info = null;
        while (pos < HeaderLimit)
        {
            var h = read(pos, 4);
            if (h.Length < 4) return null;
            int type = h[0] & 0x7F, size = h[1] << 16 | h[2] << 8 | h[3];
            if (type == 0 && size >= 34) info = read(pos + 4, 34);
            pos += 4 + size;
            if ((h[0] & 0x80) == 0) continue;
            if (info is not { Length: 34 }) return null;
            int rate = info[10] << 12 | info[11] << 4 | info[12] >> 4;
            long total = (long)(info[13] & 0x0F) << 32 | (long)info[14] << 24 | (long)info[15] << 16 | (long)info[16] << 8 | info[17];
            if (rate <= 0 || total <= 0) return null;
            return new FlacFrames { StreamInfo = info, FirstFrame = pos, SampleRate = rate, TotalSamples = total, _blockSize = info[2] << 8 | info[3] };
        }
        return null;
    }

    /// <summary>接在拼出来的文件最前面的文件头：只有基本信息，采样总数改成剩下的。</summary>
    public byte[] HeaderFrom(long startSample)
    {
        var b = new byte[4 + 4 + 34];
        b[0] = (byte)'f'; b[1] = (byte)'L'; b[2] = (byte)'a'; b[3] = (byte)'C';
        b[4] = 0x80; b[7] = 34;
        StreamInfo.CopyTo(b, 8);
        long left = Math.Max(0, TotalSamples - startSample);
        b[8 + 13] = (byte)(b[8 + 13] & 0xF0 | (int)(left >> 32 & 0x0F));
        b[8 + 14] = (byte)(left >> 24); b[8 + 15] = (byte)(left >> 16); b[8 + 16] = (byte)(left >> 8); b[8 + 17] = (byte)left;
        Array.Clear(b, 8 + 18, 16);   // 校验值对不上了，清零表示没有
        return b;
    }

    /// <summary>在一段数据里找第一个完整有效的帧头：返回它的下标和采样位置；没有返回 -1。</summary>
    public (int Index, long Sample) Find(ReadOnlySpan<byte> d)
    {
        for (int i = 0; i + 16 < d.Length; i++)
        {
            if (d[i] != 0xFF || (d[i + 1] & 0xFE) != 0xF8) continue;
            if (TryHeader(d[i..], out long sample) && sample < TotalSamples) return (i, sample);
        }
        return (-1, 0);
    }

    private bool TryHeader(ReadOnlySpan<byte> d, out long sample)
    {
        sample = 0;
        bool variable = (d[1] & 1) != 0;
        int bs = d[2] >> 4, sr = d[2] & 0x0F, ch = d[3] >> 4, bits = d[3] >> 1 & 7;
        if (bs == 0 || sr == 15 || ch > 10 || bits == 3 || (d[3] & 1) != 0) return false;

        // 帧号 / 采样号：和 UTF-8 一样的变长编码，最多 7 字节
        int p = 4;
        int first = d[p++], extra = 0;
        long n;
        if (first < 0x80) n = first;
        else
        {
            int mask = 0x40;
            while ((first & mask) != 0) { extra++; mask >>= 1; }
            if (extra is 0 or > 6) return false;
            n = first & (mask - 1);
            for (int k = 0; k < extra; k++)
            {
                if ((d[p] & 0xC0) != 0x80) return false;
                n = n << 6 | (long)(d[p++] & 0x3F);
            }
        }
        if (bs == 6) p += 1; else if (bs == 7) p += 2;
        if (sr == 12) p += 1; else if (sr is 13 or 14) p += 2;
        if (p >= d.Length || Crc8(d[..p]) != d[p]) return false;
        sample = variable ? n : n * _blockSize;
        return true;
    }

    private static byte Crc8(ReadOnlySpan<byte> d)
    {
        int c = 0;
        foreach (byte b in d)
        {
            c ^= b;
            for (int i = 0; i < 8; i++) c = (c & 0x80) != 0 ? c << 1 ^ 0x07 : c << 1;
            c &= 0xFF;
        }
        return (byte)c;
    }
}