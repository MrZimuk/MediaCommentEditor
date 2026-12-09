using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaCommentEditor.App.Services;

public sealed class ImageDecodeService(ShellThumbnailService thumbnailService)
{
    public async Task<BitmapSource?> DecodeAsync(
        string filePath,
        long modifiedTicks,
        long fileSize,
        CancellationToken cancellationToken = default)
    {
        BitmapSource? decoded = await Task.Run(() => DecodeViaWic(filePath, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        if (decoded is not null)
        {
            return decoded;
        }

        return await thumbnailService.GetThumbnailAsync(filePath, modifiedTicks, fileSize, pixelSize: 1280, cancellationToken)
            .ConfigureAwait(false);
    }

    private static BitmapSource? DecodeViaWic(string filePath, CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            byte[] bytes;
            using (FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[fs.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int n = fs.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
            }

            using MemoryStream ms = new(bytes, writable: false);
            BitmapDecoder decoder = BitmapDecoder.Create(
                ms,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            BitmapFrame frame = decoder.Frames[0];
            BitmapSource result = ApplyExifOrientation(frame);
            if (result.CanFreeze)
            {
                result.Freeze();
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource ApplyExifOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is not BitmapMetadata metadata)
            {
                return frame;
            }

            object? raw = null;
            if (metadata.ContainsQuery("System.Photo.Orientation"))
            {
                raw = metadata.GetQuery("System.Photo.Orientation");
            }
            else if (metadata.ContainsQuery("/app1/ifd/{ushort=274}"))
            {
                raw = metadata.GetQuery("/app1/ifd/{ushort=274}");
            }

            if (raw is null)
            {
                return frame;
            }

            ushort orientation = Convert.ToUInt16(raw);
            Transform? transform = orientation switch
            {
                2 => new ScaleTransform(-1, 1),
                3 => new RotateTransform(180),
                4 => new ScaleTransform(1, -1),
                5 => new TransformGroup { Children = [new RotateTransform(90), new ScaleTransform(-1, 1)] },
                6 => new RotateTransform(90),
                7 => new TransformGroup { Children = [new RotateTransform(270), new ScaleTransform(-1, 1)] },
                8 => new RotateTransform(270),
                _ => null
            };

            if (transform is null)
            {
                return frame;
            }

            TransformedBitmap transformed = new(frame, transform);
            transformed.Freeze();
            return transformed;
        }
        catch
        {
            return frame;
        }
    }
}
