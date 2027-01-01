using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Klang_WinUI.Services;

/// <summary>
/// 本地歌曲的封面文件（数据目录\CoversCache）。文件名是图片内容的哈希，内容一样的封面只存一份，一张专辑的歌共用一张。
/// 以前按音乐文件的路径命名（cover_*），联网补的封面按歌曲命名（covers\meta_*），每首歌各存一份；
/// 旧文件由 <see cref="LibraryService.MaintainCoversAsync"/> 在后台转换。
/// </summary>
internal static class CoverStore
{
    private static readonly string Dir = Path.Combine(StateService.ResolveDataDirectory(), "CoversCache");
    private static readonly string OldOnlineDir = Path.Combine(StateService.ResolveDataDirectory(), "covers");
    private const string Prefix = "c_";

    // 保存和清理互斥：扫描线程刚认领一张没人用的旧封面时，清理不能同时把它删掉
    private static readonly object Gate = new();

    /// <summary>保存一张封面，返回文件路径；已经有一样的就直接用它。失败返回 null。</summary>
    public static string? Save(byte[] data)
    {
        try
        {
            string path = PathFor(SHA256.HashData(data), IsPng(data));
            lock (Gate)
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length == data.Length)
                {
                    try { info.LastWriteTimeUtc = DateTime.UtcNow; } catch { }   // 清理时不动刚用过的
                    return path;
                }
                Directory.CreateDirectory(Dir);
                var tmp = path + ".tmp";
                File.WriteAllBytes(tmp, data);
                File.Move(tmp, path, true);
            }
            return path;
        }
        catch (Exception ex)
        {
            App.LogError("Save cover", ex.Message);
            return null;
        }
    }

    private static string PathFor(byte[] hash, bool png) =>
        Path.Combine(Dir, Prefix + System.Convert.ToHexString(hash, 0, 16).ToLowerInvariant() + (png ? ".png" : ".jpg"));

    private static bool IsPng(ReadOnlySpan<byte> head) =>
        head.Length >= 4 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47;

    /// <summary>是不是旧命名的封面（需要转换）。歌曲文件夹里的 cover.jpg 等不是我们存的，不算。</summary>
    public static bool IsOldStyle(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string dir = Path.GetDirectoryName(path) ?? "", name = Path.GetFileName(path);
        return (Same(dir, Dir) && name.StartsWith("cover_", StringComparison.OrdinalIgnoreCase))
            || (Same(dir, OldOnlineDir) && name.StartsWith("meta_", StringComparison.OrdinalIgnoreCase));
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 把旧封面转成按内容命名的一份，返回新路径；旧文件先不删。
    /// 优先用硬链接：不复制数据、不多占空间；磁盘格式不支持时才复制。
    /// </summary>
    public static string? Adopt(string oldPath)
    {
        try
        {
            if (!LibraryService.FileLooksLikeImage(oldPath)) return null;
            byte[] hash;
            var head = new byte[4];
            long length;
            using (var fs = new FileStream(oldPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                length = fs.Length;
                fs.ReadExactly(head);
                fs.Position = 0;
                hash = SHA256.HashData(fs);
            }
            string path = PathFor(hash, IsPng(head));
            lock (Gate)
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length == length) return path;
                Directory.CreateDirectory(Dir);
                if (info.Exists) info.Delete();
                if (!CreateHardLink(path, oldPath, IntPtr.Zero)) File.Copy(oldPath, path, true);
            }
            return path;
        }
        catch { return null; }   // 这张先留着旧的，下次启动再试
    }

    /// <summary>删掉没有歌曲在用的封面，返回删了几个、共多大。只动我们自己存的文件。</summary>
    public static (int Files, long Bytes) RemoveUnused(HashSet<string> used)
    {
        int n = 0;
        long bytes = 0;
        var recent = DateTime.UtcNow.AddHours(-1);
        foreach (var (dir, prefixes) in new[] { (Dir, new[] { Prefix, "cover_" }), (OldOnlineDir, new[] { "meta_" }) })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in new DirectoryInfo(dir).GetFiles())
            {
                if (!Array.Exists(prefixes, p => f.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) || used.Contains(f.FullName)) continue;
                try
                {
                    lock (Gate)
                    {
                        f.Refresh();
                        // 刚存下的封面可能还没写进曲库（正在扫描、正在联网补全）：留到下次
                        if (!f.Exists || (f.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && f.LastWriteTimeUtc > recent)) continue;
                        long size = f.Length;
                        f.Delete();
                        n++;
                        bytes += size;
                    }
                }
                catch { }   // 被占用：下次再删
            }
        }
        return (n, bytes);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFile, string existingFile, IntPtr security);
}
