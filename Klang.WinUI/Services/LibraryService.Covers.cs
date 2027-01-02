using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Klang_WinUI.Models;

namespace Klang_WinUI.Services;

/// <summary>封面缓存的整理：清掉没用的、把旧缓存转换成“相同的只存一份”、补回丢了的。</summary>
public partial class LibraryService
{
    private List<TrackItem> _lostCovers = new();

    /// <summary>
    /// 每次启动、曲库扫描完后在后台跑一次（界面线程调用）。
    /// 先清理再转换：转换后被替下来的旧文件留到下次启动才删，这次运行里界面上还可能有地方拿着旧路径；
    /// 那时曲库也早已按新路径存好。旧文件和新文件是同一份数据的两个名字（硬链接），多留一会儿不多占空间。
    /// </summary>
    public async Task MaintainCoversAsync()
    {
        try
        {
            // 以前从歌曲里提取到的“封面”有的其实不是图片（打不开，也转换不了）：当作丢了，重新找
            var old = Tracks.Where(t => CoverStore.IsOldStyle(t.OriginalCoverPath)).ToList();
            var broken = await Task.Run(() => old.Where(t => File.Exists(t.OriginalCoverPath) && !FileLooksLikeImage(t.OriginalCoverPath!)).ToList());
            foreach (var t in broken) t.CoverPath = null;
            _lostCovers.AddRange(broken);

            await RestoreLostCoversAsync();

            // 曲库是空的：可能只是没读出来，不能当成“全都没用”
            if (Tracks.Count == 0) return;
            var used = new HashSet<string>(Tracks.Select(t => t.OriginalCoverPath).Concat(_unavailable.Values.Select(s => s.CoverPath))
                .OfType<string>().Where(p => p.Length > 0), StringComparer.OrdinalIgnoreCase);
            var (files, bytes) = await Task.Run(() => CoverStore.RemoveUnused(used));
            if (files > 0) CrashReporter.Note($"清理没用的封面：{files} 个，{bytes / 1024 / 1024} MB");

            await ConvertOldCoversAsync();
        }
        catch (Exception ex) { App.LogError("Cover maintenance", ex.Message); }
    }

    private async Task ConvertOldCoversAsync()
    {
        var old = Tracks.Where(t => CoverStore.IsOldStyle(t.OriginalCoverPath)).ToList();
        if (old.Count == 0) return;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int done = 0;
        // 分批：每批转换完就改曲目的路径并保存，中途退出也不会白做
        foreach (var batch in old.Chunk(200))
        {
            var paths = batch.Select(t => t.OriginalCoverPath!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var map = await Task.Run(async () =>
            {
                var m = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in paths)
                {
                    if (CoverStore.Adopt(p) is { } path) m[p] = path;
                    await Task.Delay(2);   // 让出磁盘，不跟播放和界面抢
                }
                return m;
            });
            foreach (var t in batch)
                if (t.OriginalCoverPath is { } p && map.TryGetValue(p, out var path)) { t.RelocateCover(path); done++; }
            SaveLibrary();
        }
        CrashReporter.Note($"转换封面缓存：{done} 首，{clock.ElapsedMilliseconds} ms");
    }

    /// <summary>封面文件不见了的歌：从音乐文件里重新取；里面没有的，让联网补全再查一次。</summary>
    private async Task RestoreLostCoversAsync()
    {
        var lost = _lostCovers;
        _lostCovers = new();
        if (lost.Count == 0) return;
        var online = new List<TrackItem>();
        foreach (var batch in lost.Chunk(50))
        {
            var found = await Task.Run(() => batch.Select(t => ParseTrack(t.FilePath)?.OriginalCoverPath).ToList());
            for (int i = 0; i < batch.Length; i++)
            {
                if (batch[i].OriginalCoverPath != null) continue;
                if (found[i] != null) batch[i].CoverPath = found[i];
                else if (!batch[i].IsCueTrack) { batch[i].MetaChecked = false; online.Add(batch[i]); }
            }
        }
        SaveLibrary();
        MetadataService.Instance.Enqueue(online);
        CrashReporter.Note($"补回丢失的封面：{lost.Count} 首，其中 {online.Count} 首要联网");
    }
}
