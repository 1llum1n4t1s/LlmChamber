using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

public class OllamaDownloaderTests
{
    [Fact]
    public void FindExistingBinary_NoVersionMarker_ReturnsNull()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var httpClient = new System.Net.Http.HttpClient();
            var downloader = new OllamaDownloader(httpClient);

            string? result = downloader.FindExistingBinary(tempDir);
            Assert.Null(result);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FindExistingBinary_WithMatchingVersion_ReturnsBinaryPath()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
        try
        {
            string runtimeDir = Path.Combine(tempDir, "runtime");
            Directory.CreateDirectory(runtimeDir);

            File.WriteAllText(Path.Combine(tempDir, ".version"), "0.20.2");
            string execName = PlatformInfo.GetOllamaExecutableName(PlatformInfo.GetCurrentOs());
            File.WriteAllText(Path.Combine(runtimeDir, execName), "dummy");

            var httpClient = new System.Net.Http.HttpClient();
            var downloader = new OllamaDownloader(httpClient);

            string? result = downloader.FindExistingBinary(tempDir, "0.20.2");
            Assert.NotNull(result);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FindExistingBinary_VersionMismatch_ReturnsNull()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
        try
        {
            string runtimeDir = Path.Combine(tempDir, "runtime");
            Directory.CreateDirectory(runtimeDir);

            File.WriteAllText(Path.Combine(tempDir, ".version"), "0.19.0");
            string execName = PlatformInfo.GetOllamaExecutableName(PlatformInfo.GetCurrentOs());
            File.WriteAllText(Path.Combine(runtimeDir, execName), "dummy");

            var httpClient = new System.Net.Http.HttpClient();
            var downloader = new OllamaDownloader(httpClient);

            string? result = downloader.FindExistingBinary(tempDir, "0.20.2");
            Assert.Null(result);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>バリアントを指定した場合は「バージョン:バリアント」の完全一致だけを既存とみなす。</summary>
    [Theory]
    [InlineData("0.20.2:Full", RuntimeVariant.Full, true)]
    [InlineData("0.20.2:Full", RuntimeVariant.Rocm, false)]
    [InlineData("0.19.0:Full", RuntimeVariant.Full, false)]
    [InlineData("0.20.2", RuntimeVariant.Full, false)] // 旧形式（バリアントなし）は不一致
    [InlineData("", RuntimeVariant.Full, false)]
    [InlineData("   ", RuntimeVariant.Full, false)]
    [InlineData("garbage-not-a-version", RuntimeVariant.Full, false)]
    [InlineData("::::", RuntimeVariant.Full, false)]
    [InlineData("\0\0\0", RuntimeVariant.Full, false)]
    public void FindExistingBinary_WithVariant_RequiresExactMarker(string marker, RuntimeVariant variant, bool expectFound)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
        try
        {
            string runtimeDir = Path.Combine(tempDir, "runtime");
            Directory.CreateDirectory(runtimeDir);

            File.WriteAllText(Path.Combine(tempDir, ".version"), marker);
            string execName = PlatformInfo.GetOllamaExecutableName(PlatformInfo.GetCurrentOs());
            string binaryPath = Path.Combine(runtimeDir, execName);
            File.WriteAllText(binaryPath, "dummy");

            var downloader = new OllamaDownloader(new System.Net.Http.HttpClient());

            string? result = downloader.FindExistingBinary(tempDir, "0.20.2", variant);
            Assert.Equal(expectFound ? binaryPath : null, result);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>ダウンロードURLは「版・OS・アーキテクチャ・バリアント」から組み立てられ、失敗時の例外に完全なURLが載る。</summary>
    [Theory]
    [InlineData("0.20.2", RuntimeVariant.Full)]
    [InlineData("0.20.2", RuntimeVariant.CpuOnly)]
    [InlineData("1.2.3", RuntimeVariant.Full)]
    [InlineData("0.20.2", RuntimeVariant.Rocm)] // ROCmは先にFull版を取得する
    public async Task DownloadAsync_NotFound_ExceptionCarriesFullDownloadUrl(string version, RuntimeVariant variant)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
        try
        {
            var os = PlatformInfo.GetCurrentOs();
            string arch = PlatformInfo.GetCurrentArchitecture() == CpuArchitecture.Arm64 ? "arm64" : "amd64";
            string fileName = os switch
            {
                OsPlatform.Windows => $"ollama-windows-{arch}.zip",
                OsPlatform.Linux => $"ollama-linux-{arch}.tar.zst",
                _ => "ollama-darwin.tgz",
            };
            string expectedUrl = $"https://github.com/ollama/ollama/releases/download/v{version}/{fileName}";

            using var httpClient = new System.Net.Http.HttpClient(new NotFoundHandler());
            var downloader = new OllamaDownloader(httpClient);

            var ex = await Assert.ThrowsAsync<RuntimeInstallException>(() =>
                downloader.DownloadAsync(tempDir, variant, version, cancellationToken: TestContext.Current.CancellationToken));

            Assert.Equal(expectedUrl, ex.DownloadUrl);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class NotFoundHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    [Fact]
    public void FindExistingBinary_VersionMarkerWithoutBinary_ReturnsNull()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(Path.Combine(tempDir, ".version"), "0.20.2:Full");

            var downloader = new OllamaDownloader(new System.Net.Http.HttpClient());

            Assert.Null(downloader.FindExistingBinary(tempDir, "0.20.2", RuntimeVariant.Full));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
