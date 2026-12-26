using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;

namespace LlmChamber.Internal;

/// <summary>
/// Ollamaバイナリのダウンロードとアトミックな展開。
/// バージョンマーカーで再ダウンロードをスキップする。
/// </summary>
internal sealed class OllamaDownloader
{
    internal const string DefaultOllamaVersion = "0.40.26";
    private const string GithubReleaseUrlTemplate = "https://github.com/ollama/ollama/releases/download/v{0}/{1}";

    private readonly HttpClient _httpClient;
    public OllamaDownloader(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>
    /// Ollamaバイナリをダウンロード・展開する。
    /// バージョンマーカーが一致する場合はスキップ。
    /// </summary>
    /// <returns>Ollamaバイナリのパス。</returns>
    public async Task<string> DownloadAsync(
        string targetDirectory,
        RuntimeVariant variant,
        string? version = null,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        version ??= DefaultOllamaVersion;
        var os = PlatformInfo.GetCurrentOs();
        var arch = PlatformInfo.GetCurrentArchitecture();
        string executableName = PlatformInfo.GetOllamaExecutableName(os);
        string binaryPath = Path.Combine(targetDirectory, "runtime", executableName);

        // バージョンマーカーチェック（バージョン+バリアント）
        string? existing = FindExistingBinary(targetDirectory, version, variant);
        if (existing is not null)
        {
            return existing;
        }

        string runtimeDir = Path.Combine(targetDirectory, "runtime");
        try
        {
            Directory.CreateDirectory(runtimeDir);
            // 大きな取得を始める前に確かめる（配備の直前にも確かめ直す）。
            ThrowIfInUse(binaryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw DeployFailure(ex);
        }

        // 取得と展開をすべて終えてから配備し、途中の失敗やキャンセルでは既存の配備に触れない。
        string uniqueId = Guid.NewGuid().ToString("N")[..8];
        string baseDir = Path.Combine(targetDirectory, $"extract.{uniqueId}");
        string rocmDir = Path.Combine(targetDirectory, $"extract-rocm.{uniqueId}");
        try
        {
            if (variant == RuntimeVariant.Rocm && os != OsPlatform.MacOS && arch == CpuArchitecture.X64)
            {
                // ROCm: ollama本体 + ROCm追加ライブラリの2段階ダウンロード
                // Windows/LinuxのROCmアーカイブにはollama本体が含まれないため、本体も取得する（CUDAは不要）
                // macOSとArm64にはROCmの配布物が無いため通常のダウンロードにフォールバック
                await DownloadAndExtractAsync(
                    targetDirectory, baseDir, os, arch, RuntimeVariant.CpuOnly, version,
                    progress, cancellationToken, "ベースランタイム");
                await DownloadAndExtractAsync(
                    targetDirectory, rocmDir, os, arch, RuntimeVariant.Rocm, version,
                    progress, cancellationToken, "ROCmライブラリ");
            }
            else
            {
                await DownloadAndExtractAsync(
                    targetDirectory, baseDir, os, arch,
                    variant == RuntimeVariant.Rocm ? RuntimeVariant.Full : variant, version,
                    progress, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Deploy(targetDirectory, runtimeDir, baseDir, rocmDir, uniqueId, os, $"{version}:{variant}");
        }
        finally
        {
            TemporaryFiles.TryDeleteDirectory(baseDir);
            TemporaryFiles.TryDeleteDirectory(rocmDir);
        }

        progress?.Report(new DownloadProgress(0, null, 100, "インストール完了"));

        return binaryPath;
    }

    /// <summary>指定バリアントのアーカイブをダウンロードし、extractDir に展開する。</summary>
    private async Task DownloadAndExtractAsync(
        string targetDirectory,
        string extractDir,
        OsPlatform os,
        CpuArchitecture arch,
        RuntimeVariant variant,
        string version,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken,
        string? phaseLabel = null)
    {
        string downloadFileName = PlatformInfo.GetDownloadFileName(os, arch, variant);
        string downloadUrl = string.Format(GithubReleaseUrlTemplate, version, downloadFileName);
        string label = phaseLabel ?? downloadFileName;

        progress?.Report(new DownloadProgress(0, null, null, $"ダウンロード開始: {label}"));

        var (_, archiveExt) = PlatformInfo.GetOllamaBinaryInfo(os, arch, variant);
        if (variant == RuntimeVariant.CpuOnly && archiveExt == ".zip" &&
            await TryDownloadWithoutCudaAsync(downloadUrl, extractDir, progress, cancellationToken))
        {
            return;
        }

        string archivePath = Path.Combine(targetDirectory, $"download.{Guid.NewGuid().ToString("N")[..8]}{archiveExt}");
        try
        {
            // ダウンロード
            try
            {
                await HttpFileDownloader.DownloadAsync(
                    _httpClient, downloadUrl, archivePath, progress, "ダウンロード中...", cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not RuntimeInstallException)
            {
                throw new RuntimeInstallException(
                    $"Ollamaランタイムのダウンロードに失敗しました: {ex.Message}",
                    ex, downloadUrl: downloadUrl);
            }

            // 展開
            progress?.Report(new DownloadProgress(0, null, null, $"展開中: {label}"));
            try
            {
                await ExtractAsync(archivePath, extractDir, os, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not RuntimeInstallException)
            {
                throw new RuntimeInstallException(
                    $"アーカイブの展開に失敗しました: {ex.Message}",
                    ex, archivePath: archivePath);
            }
        }
        finally
        {
            TemporaryFiles.TryDeleteFile(archivePath);
        }
    }

    /// <summary>
    /// zip の目次を先に読み、容量の大半を占める CUDA ライブラリを除いたファイルだけを取得・展開する。
    /// サーバーが Range 要求に対応していなければ何もせず false を返す。
    /// </summary>
    private async Task<bool> TryDownloadWithoutCudaAsync(
        string downloadUrl,
        string extractDir,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            await using HttpRangeStream? stream = await HttpRangeStream.TryOpenAsync(_httpClient, downloadUrl, cancellationToken);
            if (stream is null) return false;

            await using ZipArchive archive = await ZipArchive.CreateAsync(
                stream, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, cancellationToken);
            var entries = archive.Entries
                .Where(entry => entry.Name.Length > 0 && !IsCudaLibrary(entry.FullName))
                .ToList();
            long total = entries.Sum(entry => entry.CompressedLength);
            long received = 0;
            stream.BytesReceived = count =>
            {
                // エントリのヘッダーも含めて数えるため、合計を超えないようにする。
                received = Math.Min(received + count, total);
                progress?.Report(new DownloadProgress(
                    received, total, (double)received / total * 100.0, "ダウンロード中..."));
            };

            string root = Path.GetFullPath(extractDir) + Path.DirectorySeparatorChar;
            foreach (ZipArchiveEntry entry in entries)
            {
                string path = Path.GetFullPath(Path.Combine(root, entry.FullName));
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"アーカイブに不正なパスが含まれています: {entry.FullName}");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await entry.ExtractToFileAsync(path, overwrite: true, cancellationToken);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new RuntimeInstallException(
                $"Ollamaランタイムのダウンロードに失敗しました: {ex.Message}",
                ex, downloadUrl: downloadUrl);
        }
    }

    private static bool IsCudaLibrary(string entryName)
        => entryName.Replace('\\', '/').StartsWith("lib/ollama/cuda_", StringComparison.OrdinalIgnoreCase);

    /// <summary>展開済みの本体と、あれば ROCm ライブラリを runtimeDir へ配備し、マーカーを書く。</summary>
    private static void Deploy(
        string targetDirectory, string runtimeDir, string baseDir, string rocmDir, string uniqueId, OsPlatform os, string marker)
    {
        string executableName = PlatformInfo.GetOllamaExecutableName(os);
        string versionMarkerPath = Path.Combine(targetDirectory, ".version");
        string oldLibraryDir = Path.Combine(targetDirectory, $"old.{uniqueId}");
        try
        {
            // 使用中なら、既存の配備に触れる前に失敗させる。
            ThrowIfInUse(Path.Combine(runtimeDir, executableName));

            // 配備が途中で失敗したときに、古いマーカーで完了済みと判定させない。
            File.Delete(versionMarkerPath);
            // 別バージョンの GPU ライブラリが残ると、新しい本体がそれを読み込んでしまうため入れ替える。
            string libraryDir = Path.Combine(runtimeDir, "lib", "ollama");
            if (Directory.Exists(libraryDir)) Directory.Move(libraryDir, oldLibraryDir);

            MoveExtractedBinary(baseDir, runtimeDir, executableName, os);
            if (Directory.Exists(rocmDir)) MoveExtractedBinary(rocmDir, runtimeDir, executableName, os);

            File.WriteAllText(versionMarkerPath, marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw DeployFailure(ex);
        }
        finally
        {
            TemporaryFiles.TryDeleteDirectory(oldLibraryDir);
        }
    }

    /// <summary>実行ファイルが使用中なら IOException を投げる。</summary>
    private static void ThrowIfInUse(string binaryPath)
    {
        if (!File.Exists(binaryPath)) return;
        using var probe = new FileStream(binaryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static RuntimeInstallException DeployFailure(Exception ex)
        => new($"Ollamaランタイムの配備に失敗しました（使用中の可能性があります）: {ex.Message}", ex);

    /// <summary>
    /// バージョン+バリアントマーカーが一致するバイナリが存在すればパスを返す。
    /// CpuOnly の内容はどのバリアントにも含まれるため、CpuOnly の要求はバージョンだけで判定する。
    /// </summary>
    public string? FindExistingBinary(string targetDirectory, string? version = null, RuntimeVariant? variant = null)
    {
        version ??= DefaultOllamaVersion;
        string versionMarkerPath = Path.Combine(targetDirectory, ".version");
        string executableName = PlatformInfo.GetOllamaExecutableName(PlatformInfo.GetCurrentOs());
        string binaryPath = Path.Combine(targetDirectory, "runtime", executableName);

        if (!File.Exists(versionMarkerPath) || !File.Exists(binaryPath))
            return null;

        string installedMarker;
        try
        {
            installedMarker = File.ReadAllText(versionMarkerPath).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RuntimeInstallException($"バージョン情報を読み取れませんでした: {ex.Message}", ex);
        }

        string expectedMarker = $"{version}:{variant}";

        // 旧形式（バージョンのみ）との後方互換性: バージョン部分だけを完全一致比較
        if (variant is null or RuntimeVariant.CpuOnly)
        {
            // "version:variant" 形式からバージョン部分を抽出して完全一致
            int colonIdx = installedMarker.IndexOf(':');
            string installedVersion = colonIdx >= 0 ? installedMarker[..colonIdx] : installedMarker;
            return string.Equals(installedVersion, version, StringComparison.Ordinal) ? binaryPath : null;
        }

        return installedMarker == expectedMarker ? binaryPath : null;
    }

    internal static async Task ExtractAsync(string archivePath, string extractDir, OsPlatform os, CancellationToken cancellationToken)
    {
        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true);
        Directory.CreateDirectory(extractDir);

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            // ZipFileに非同期APIがないため、スレッドプールにオフロード
            await Task.Run(() => ZipFile.ExtractToDirectory(archivePath, extractDir), cancellationToken);
        }
        else if (archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            // .tgz (gzipped tar)
            await using var fileStream = File.OpenRead(archivePath);
            await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(gzipStream, extractDir, overwriteFiles: true, cancellationToken);
        }
        else if (archivePath.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase))
        {
            await using var fileStream = File.OpenRead(archivePath);
            await using var zstdStream = new ZstandardStream(fileStream, CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(zstdStream, extractDir, overwriteFiles: true, cancellationToken);
        }
        else
        {
            throw new RuntimeInstallException(
                $"未対応のアーカイブ形式: {archivePath}",
                archivePath: archivePath);
        }
    }

    private static void MoveExtractedBinary(string extractDir, string runtimeDir, string executableName, OsPlatform os)
    {
        // 展開されたディレクトリ内からollamaバイナリを検索
        string? foundBinary = Directory.EnumerateFiles(extractDir, executableName, SearchOption.AllDirectories)
            .FirstOrDefault();

        if (foundBinary is null)
        {
            // バイナリ名で見つからない場合、ディレクトリ全体をコピー
            CopyDirectory(extractDir, runtimeDir);
            return;
        }

        // バイナリの親ディレクトリごとコピー（companion DLL/ライブラリを保持）
        string? binaryParent = Path.GetDirectoryName(foundBinary);
        if (binaryParent is not null)
        {
            CopyDirectory(binaryParent, runtimeDir);

            // Linux の配布物は bin/ollama と lib/ollama が並ぶ。Ollama は実行ファイルの隣の lib/ollama も探す。
            string? packageRoot = Path.GetDirectoryName(binaryParent);
            if (packageRoot is not null &&
                Path.GetFileName(binaryParent) == "bin" &&
                Directory.Exists(Path.Combine(packageRoot, "lib")))
            {
                CopyDirectory(Path.Combine(packageRoot, "lib"), Path.Combine(runtimeDir, "lib"));
            }
        }
        else
        {
            File.Copy(foundBinary, Path.Combine(runtimeDir, executableName), overwrite: true);
        }

        // Linux/macOSでは実行権限を付与
        string finalBinaryPath = Path.Combine(runtimeDir, executableName);
        if (os != OsPlatform.Windows)
        {
            UnixFileModes.MakeExecutable(finalBinaryPath);
        }
    }

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (string dir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
        }
    }
}
