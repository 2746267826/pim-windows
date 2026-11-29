using System.IO;
using System.Windows.Media.Imaging;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

internal sealed record NativeNoteMaterialPreviewResult(
    BitmapSource? Image,
    string? Error)
{
    public bool IsSuccess => Image is not null;

    public static NativeNoteMaterialPreviewResult Failed(string error)
        => new(null, error);
}

internal static class NativeNoteMaterialPreview
{
    public static NativeNoteMaterialPreviewResult TryCreate(
        string storeRoot,
        LocalNoteMaterial material)
    {
        if (!TryResolvePath(storeRoot, material.RelativePath, out var absolutePath))
        {
            return NativeNoteMaterialPreviewResult.Failed(
                "材料路径不在本机笔记库内，已拒绝读取。");
        }

        if (!File.Exists(absolutePath))
        {
            return NativeNoteMaterialPreviewResult.Failed(
                $"图片文件缺失：{material.DisplayName}。材料记录仍保留，可重试预览。");
        }

        try
        {
            using var stream = new FileStream(
                absolutePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return new NativeNoteMaterialPreviewResult(bitmap, null);
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or FileFormatException
            or ArgumentException)
        {
            return NativeNoteMaterialPreviewResult.Failed(
                $"图片暂时无法读取或解码：{material.DisplayName}。可重试预览。");
        }
    }

    internal static bool TryResolvePath(
        string storeRoot,
        string relativePath,
        out string absolutePath)
    {
        absolutePath = string.Empty;
        if (string.IsNullOrWhiteSpace(storeRoot)
            || string.IsNullOrWhiteSpace(relativePath)
            || relativePath.Contains('\0'))
        {
            return false;
        }

        try
        {
            var root = Path.GetFullPath(storeRoot);
            var normalizedRelative = relativePath
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalizedRelative))
            {
                return false;
            }

            var candidate = Path.GetFullPath(Path.Combine(root, normalizedRelative));
            var relative = Path.GetRelativePath(root, candidate);
            if (Path.IsPathRooted(relative)
                || relative == ".."
                || relative.StartsWith(
                    ".." + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal))
            {
                return false;
            }

            absolutePath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return false;
        }
    }
}
