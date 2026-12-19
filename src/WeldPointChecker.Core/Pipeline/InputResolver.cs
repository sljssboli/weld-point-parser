using System.IO.Compression;
using System.Text;
using SharpCompress.Archives;
using WeldPointChecker.Core.Analysis;

namespace WeldPointChecker.Core.Pipeline;

public sealed class ResolvedInput : IDisposable
{
    public string RootPath { get; }
    public string DisplaySource { get; }
    public string SuggestedLineName { get; }
    private readonly string? _temporaryDirectory;

    public ResolvedInput(
        string rootPath,
        string displaySource,
        string? temporaryDirectory = null,
        string? suggestedLineName = null)
    {
        RootPath = rootPath;
        DisplaySource = displaySource;
        SuggestedLineName = string.IsNullOrWhiteSpace(suggestedLineName) ? "" : suggestedLineName.Trim();
        _temporaryDirectory = temporaryDirectory;
    }

    public void Dispose()
    {
        if (_temporaryDirectory is null) return;
        try
        {
            if (Directory.Exists(_temporaryDirectory)) Directory.Delete(_temporaryDirectory, recursive: true);
        }
        catch
        {
            // Temporary extraction folders are best-effort cleanup.
        }
    }
}

public static class InputResolver
{
    static InputResolver()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static ResolvedInput Prepare(string inputPath, IProgress<string>? progress = null)
    {
        string fullPath = Path.GetFullPath(inputPath.Trim().Trim('"'));
        if (Directory.Exists(fullPath))
            return new ResolvedInput(
                fullPath,
                fullPath,
                suggestedLineName: Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath)));
        if (!File.Exists(fullPath))
            throw new WeldInputException("拖入的路径不存在：\n" + fullPath);

        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (ext == ".zip")
        {
            progress?.Report("正在解压 ZIP 压缩包 …");
            return ExtractZip(fullPath);
        }
        if (ext == ".7z" || ext == ".rar")
        {
            progress?.Report($"正在解压 {ext.TrimStart('.').ToUpperInvariant()} 压缩包 …");
            return ExtractWithSharpCompress(fullPath);
        }
        if (ext == ".xlsx" || ext == ".xlsm" || ext == ".xls")
        {
            throw new WeldInputException(
                "这是一份 Excel 核对表，不是机器人工程。\n\n" +
                "请拖入包含 MAIN.JBI 的工程文件夹，或整个工程的 ZIP 压缩包。");
        }
        if (ext == ".jbi")
        {
            // A single JBI is accepted when it belongs to a robot project. The containing folder
            // is analyzed so CALL targets and MAIN.JBI remain available.
            return new ResolvedInput(
                Path.GetDirectoryName(fullPath)!,
                fullPath,
                suggestedLineName: Path.GetFileName(Path.GetDirectoryName(fullPath)!));
        }

        throw new WeldInputException(
            $"暂不支持直接读取 {ext} 文件。\n\n" +
            "请拖入机器人工程文件夹、ZIP 压缩包或工程内的 JBI 文件。");
    }

    private static ResolvedInput ExtractZip(string zipPath)
    {
        string temp = Path.Combine(
            Path.GetTempPath(), "WeldPointChecker", "input-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using FileStream archiveStream = new(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using ZipArchive archive = new(archiveStream, ZipArchiveMode.Read, leaveOpen: false, Encoding.GetEncoding(936));
            const int maxEntries = 150_000;
            const long maxExpandedBytes = 4L * 1024 * 1024 * 1024;
            long expanded = 0;
            int entries = 0;
            string tempPrefix = Path.GetFullPath(temp).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (++entries > maxEntries)
                    throw new WeldInputException("ZIP 内文件数量过多，无法安全解压。");

                string entryName = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrEmpty(entryName)) continue;
                string destination = Path.GetFullPath(Path.Combine(temp, entryName));
                if (!destination.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new WeldInputException("ZIP 中包含不安全的路径，已停止解压。");

                bool isDirectory = entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                                   entry.FullName.EndsWith("\\", StringComparison.Ordinal);
                if (isDirectory)
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                string? directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                using Stream source = entry.Open();
                using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[81920];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    expanded += read;
                    if (expanded > maxExpandedBytes)
                        throw new WeldInputException("ZIP 解压后的内容超过 4 GB 安全上限。");
                    target.Write(buffer, 0, read);
                }
            }

            return new ResolvedInput(
                temp, zipPath, temp, suggestedLineName: Path.GetFileNameWithoutExtension(zipPath));
        }
        catch (InvalidDataException ex)
        {
            TryDelete(temp);
            throw new WeldInputException("ZIP 压缩包损坏或格式无效：\n" + ex.Message, ex);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
    }

    private static ResolvedInput ExtractWithSharpCompress(string archivePath)
    {
        string temp = Path.Combine(
            Path.GetTempPath(), "WeldPointChecker", "input-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var archiveStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using IArchive archive = ArchiveFactory.Open(archiveStream);
            const int maxEntries = 150_000;
            const long maxExpandedBytes = 4L * 1024 * 1024 * 1024;
            long expanded = 0;
            int entries = 0;
            string tempPrefix = Path.GetFullPath(temp).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            foreach (IArchiveEntry entry in archive.Entries)
            {
                if (++entries > maxEntries)
                    throw new WeldInputException("压缩包内文件数量过多，无法安全解压。");
                if (entry.IsEncrypted)
                    throw new WeldInputException("压缩包已加密，暂不支持带密码的工程包。请解压后再拖入文件夹。");
                string entryName = (entry.Key ?? "").Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrEmpty(entryName)) continue;
                string destination = Path.GetFullPath(Path.Combine(temp, entryName));
                if (!destination.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new WeldInputException("压缩包中包含不安全的路径，已停止解压。");
                if (entry.IsDirectory)
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                string? directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                using Stream source = entry.OpenEntryStream();
                using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[81920];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    expanded += read;
                    if (expanded > maxExpandedBytes)
                        throw new WeldInputException("压缩包解压后的内容超过 4 GB 安全上限。");
                    target.Write(buffer, 0, read);
                }
            }

            return new ResolvedInput(
                temp, archivePath, temp, suggestedLineName: Path.GetFileNameWithoutExtension(archivePath));
        }
        catch (WeldInputException)
        {
            TryDelete(temp);
            throw;
        }
        catch (Exception ex) when (ex is SharpCompress.Common.InvalidFormatException or SharpCompress.Common.CryptographicException or InvalidDataException)
        {
            TryDelete(temp);
            throw new WeldInputException("压缩包损坏、格式无效或需要密码：\n" + ex.Message, ex);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }
}
