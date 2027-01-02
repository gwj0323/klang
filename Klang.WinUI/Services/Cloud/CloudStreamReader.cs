using System;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace Klang_WinUI.Services.Cloud;

/// <summary>
/// 边下边播的音源。解码在自己的后台线程里进行，提前解出两秒；播放线程只从缓冲里取，缓冲空了就给静音，
/// 所以网络再慢也不会卡住播放线程（卡住时切歌、退出要等它，界面会跟着没反应）。
///
/// 解码器（Media Foundation）通过本机 HTTP 顺序读取很稳定，但读 FLAC 时跳转不行：经常从头把整个文件重读一遍，
/// 几十秒没有声音，或者直接报错中止（0x80004004）。所以跳转不交给它：
/// - 已经下完：改为打开本地文件再跳；
/// - 还没下完的 FLAC：自己找到目标位置的音频帧，从那里重新打开（见 <see cref="FlacFrames"/>）；
/// - 其他格式跳转没有问题，照常。
/// 解码中途出错时，在原来的位置重新打开接着解。
/// </summary>
internal sealed class CloudStreamReader : WaveStream
{
    private const double BufferSeconds = 2;
    private const int MaxRetries = 3;

    private readonly ProgressiveDownload _d;
    private readonly WaveFormat _fmt;
    private readonly long _length;
    private readonly int _align;

    private readonly object _gate = new();
    private readonly byte[] _ring;
    private int _head, _count;
    private long _pos;              // 播放线程读到哪里（解码后的字节）
    private long _seekTo = -1;
    private bool _eof, _disposed;
    private Exception? _error;
    private CancellationTokenSource _wait = new();   // 跳转 / 关闭时打断“等下载”

    // 以下只有解码线程用
    private WaveStream? _src;
    private FlacFrames? _flac;
    private bool _flacChecked, _local;
    private int _retries;
    private long _good;             // 上次出错之后顺利解了多少

    public CloudStreamReader(ProgressiveDownload d)
    {
        _d = d;
        _src = new MediaFoundationReader(LocalStreamServer.UrlFor(d));
        _fmt = _src.WaveFormat;
        _length = _src.Length;
        _align = _fmt.BlockAlign;
        int size = (int)(_fmt.AverageBytesPerSecond * BufferSeconds);
        _ring = new byte[size - size % _align];
        new Thread(DecodeLoop) { IsBackground = true, Name = "Cloud decode", Priority = ThreadPriority.AboveNormal }.Start();
    }

    public override WaveFormat WaveFormat => _fmt;
    public override long Length => _length;

    public override long Position
    {
        get { lock (_gate) return _pos; }
        set
        {
            lock (_gate)
            {
                if (_disposed) return;
                long p = Math.Clamp(value, 0, _length);
                _pos = _seekTo = p - p % _align;
                _head = _count = 0;
                _eof = false;
                _error = null;
                _wait.Cancel();
                _wait = new CancellationTokenSource();
                Monitor.PulseAll(_gate);
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        count -= count % _align;
        lock (_gate)
        {
            if (_count > 0)
            {
                int n = Math.Min(count, _count);
                int first = Math.Min(n, _ring.Length - _head);
                Buffer.BlockCopy(_ring, _head, buffer, offset, first);
                Buffer.BlockCopy(_ring, 0, buffer, offset + first, n - first);
                _head = (_head + n) % _ring.Length;
                _count -= n;
                _pos += n;
                Monitor.PulseAll(_gate);
                return n;
            }
            if (_error != null) throw new IOException(_error.Message, _error);
            if (_disposed || (_eof && _seekTo < 0)) return 0;
        }
        Array.Clear(buffer, offset, count);   // 还没解出来：先静音，位置不动
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        lock (_gate)
        {
            _disposed = true;
            _wait.Cancel();
            Monitor.PulseAll(_gate);
        }
        // 解码器由解码线程自己关：它可能正等着网络，这里不等它
        base.Dispose(disposing);
    }

    // ---------------- 解码线程 ----------------

    private void DecodeLoop()
    {
        var chunk = new byte[_fmt.AverageBytesPerSecond / 20 / _align * _align];
        while (true)
        {
            long target = -1;
            CancellationToken ct;
            lock (_gate)
            {
                while (!_disposed && _seekTo < 0 && (_eof || _error != null || _ring.Length - _count < chunk.Length)) Monitor.Wait(_gate);
                if (_disposed) break;
                if (_seekTo >= 0) { target = _seekTo; _seekTo = -1; }
                ct = _wait.Token;
            }
            try
            {
                if (target >= 0) OpenAt(target, ct);
                int n = _src!.Read(chunk, 0, chunk.Length);
                lock (_gate)
                {
                    if (_disposed) break;
                    if (_seekTo >= 0) continue;   // 解码期间又跳走了：这一段不要了
                    if (n <= 0)
                    {
                        // 连接意外断开（比如下载失败），在解码器看来和放完了一样：离结尾还早就重开再试
                        bool early = !_local && _pos + _count < _length - 3L * _fmt.AverageBytesPerSecond;
                        if (early && _retries < MaxRetries) throw new IOException("stream ended early");
                        _eof = true;
                        continue;
                    }
                    Append(chunk, n);
                    if (_retries > 0 && (_good += n) > 20L * _fmt.AverageBytesPerSecond) { _retries = 0; _good = 0; }
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_disposed) break;
                    if (_seekTo >= 0) continue;
                    _good = 0;
                    if (++_retries > MaxRetries) { _error = ex; continue; }
                    _seekTo = target >= 0 ? target : _pos + _count;   // 接着已经解出来的地方重开，缓冲里的照常播
                }
                CrashReporter.Note($"边下边播解码出错，重新打开（第 {_retries} 次）：{ex.Message}");
                CloseSource();
                Thread.Sleep(150 * _retries);
            }
        }
        CloseSource();
    }

    private void Append(byte[] data, int n)
    {
        int tail = (_head + _count) % _ring.Length;
        int first = Math.Min(n, _ring.Length - tail);
        Buffer.BlockCopy(data, 0, _ring, tail, first);
        Buffer.BlockCopy(data, first, _ring, 0, n - first);
        _count += n;
    }

    private void CloseSource()
    {
        try { _src?.Dispose(); } catch { }
        _src = null;
    }

    private void OpenAt(long target, CancellationToken ct)
    {
        if (_d.Finished)
        {
            if (!_local) { CloseSource(); _src = Check(new MediaFoundationReader(_d.FinalPath)); _local = true; }
            _src ??= Check(new MediaFoundationReader(_d.FinalPath));
            _src.Position = target;
            return;
        }
        if (target > 0 && Flac(ct) is { } flac)
        {
            CloseSource();   // 先断开旧的，免得它还让下载往别处跳
            long want = target / _align;
            var (offset, sample) = FindFrame(flac, want, ct);
            _src = Check(new MediaFoundationReader(LocalStreamServer.UrlFor(_d, offset, sample)));
            Skip((want - sample) * _align, ct);
            return;
        }
        // 从头放 / 其他格式
        if (_src == null || target == 0) { CloseSource(); _src = Check(new MediaFoundationReader(LocalStreamServer.UrlFor(_d))); }
        if (target > 0) _src.Position = target;
    }

    private WaveStream Check(WaveStream s)
    {
        if (s.WaveFormat.Equals(_fmt)) return s;
        s.Dispose();
        throw new InvalidDataException("format changed");
    }

    private void Skip(long bytes, CancellationToken ct)
    {
        var buf = new byte[_fmt.AverageBytesPerSecond / 10 / _align * _align];
        while (bytes > 0)
        {
            ct.ThrowIfCancellationRequested();
            int n = _src!.Read(buf, 0, (int)Math.Min(buf.Length, bytes));
            if (n <= 0) break;
            bytes -= n;
        }
    }

    private FlacFrames? Flac(CancellationToken ct)
    {
        if (!_flacChecked && _d.Type == "flac")
        {
            _d.Flac ??= FlacFrames.Parse((pos, count) => _d.ReadBytes(pos, count, ct));
            _flac = _d.Flac;
        }
        _flacChecked = true;
        return _flac;
    }

    /// <summary>
    /// 找目标之前不远处的一帧。压缩率不均匀，按比例估的位置会偏几秒：看那里的帧号再修正，
    /// 一般两三次就落在目标前一两秒以内，剩下的解出来丢掉。每次只多下载几十 KB。
    /// 估计总是落在目标之后时，提前量每次翻倍，不会越逼越近却始终过不去。
    /// </summary>
    private (long Offset, long Sample) FindFrame(FlacFrames flac, long want, CancellationToken ct)
    {
        long loOff = flac.FirstFrame, loS = 0, hiOff = _d.TotalLength, hiS = flac.TotalSamples;
        long margin = flac.SampleRate / 2;
        for (int i = 0; i < 10 && want - loS > Math.Max(flac.SampleRate, margin) && hiOff - loOff > 64 * 1024; i++)
        {
            double aim = Math.Max(0, want - margin - loS) / (double)Math.Max(1, hiS - loS);
            long at = loOff + (long)(aim * (hiOff - loOff));
            if (!FrameAt(flac, at, ct, out long off, out long s)) break;
            if (s <= want) { if (off <= loOff) break; loOff = off; loS = s; }
            else { hiOff = at; hiS = s; margin *= 2; }
        }
        return (loOff, loS);
    }

    private bool FrameAt(FlacFrames flac, long at, CancellationToken ct, out long offset, out long sample)
    {
        // 高码率 24 位的一帧能有几十 KB
        foreach (int size in new[] { 48 * 1024, 256 * 1024 })
        {
            var (i, s) = flac.Find(_d.ReadBytes(at, size, ct));
            if (i < 0) continue;
            offset = at + i; sample = s;
            return true;
        }
        offset = sample = 0;
        return false;
    }
}