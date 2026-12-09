using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace MediaCommentEditor.App.Services;

public sealed class ShellThumbnailService
{
    private const int MaxCacheEntries = 512;
    private readonly SemaphoreSlim _concurrency = new(4, 4);
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Image)>> _cacheMap = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, BitmapSource Image)> _lru = new();

    [Flags]
    private enum Siigbf : uint
    {
        ResizeToFit = 0x00,
        BiggerSizeOk = 0x01,
        MemoryOnly = 0x02,
        IconOnly = 0x04,
        ThumbnailOnly = 0x08,
        InCacheOnly = 0x10,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int cx;
        public int cy;
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, Siigbf flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    public async Task<BitmapSource?> GetThumbnailAsync(
        string filePath,
        long modifiedTicks,
        long fileSize,
        int pixelSize = 192,
        CancellationToken cancellationToken = default)
    {
        string key = $"{filePath}|{modifiedTicks}|{fileSize}|{pixelSize}";
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Image;
            }
        }

        await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            BitmapSource? bitmap = await Task.Run(() => ExtractThumbnail(filePath, pixelSize), cancellationToken)
                .ConfigureAwait(false);

            if (bitmap is not null)
            {
                lock (_cacheLock)
                {
                    if (!_cacheMap.ContainsKey(key))
                    {
                        var node = new LinkedListNode<(string Key, BitmapSource Image)>((key, bitmap));
                        _lru.AddFirst(node);
                        _cacheMap[key] = node;

                        while (_lru.Count > MaxCacheEntries && _lru.Last is { } oldest)
                        {
                            _lru.RemoveLast();
                            _cacheMap.Remove(oldest.Value.Key);
                        }
                    }
                }
            }
            return bitmap;
        }
        finally
        {
            _concurrency.Release();
        }
    }

    public void Invalidate(string filePath)
    {
        lock (_cacheLock)
        {
            List<LinkedListNode<(string Key, BitmapSource Image)>> toRemove = [];
            for (var node = _lru.First; node is not null; node = node.Next)
            {
                if (node.Value.Key.StartsWith(filePath + "|", StringComparison.OrdinalIgnoreCase))
                {
                    toRemove.Add(node);
                }
            }
            foreach (var node in toRemove)
            {
                _lru.Remove(node);
                _cacheMap.Remove(node.Value.Key);
            }
        }
    }

    private static BitmapSource? ExtractThumbnail(string filePath, int pixelSize)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        IShellItemImageFactory? factory = null;
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            Guid iid = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");
            SHCreateItemFromParsingName(filePath, IntPtr.Zero, ref iid, out factory);

            NativeSize size = new() { cx = pixelSize, cy = pixelSize };
            int hr = factory.GetImage(size, Siigbf.BiggerSizeOk | Siigbf.ThumbnailOnly, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero)
            {
                if (hBitmap != IntPtr.Zero)
                {
                    DeleteObject(hBitmap);
                    hBitmap = IntPtr.Zero;
                }
                hr = factory.GetImage(size, Siigbf.BiggerSizeOk, out hBitmap);
            }

            if (hr != 0 || hBitmap == IntPtr.Zero)
            {
                return null;
            }

            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
            }
            if (factory is not null && Marshal.IsComObject(factory))
            {
                Marshal.ReleaseComObject(factory);
            }
        }
    }
}
