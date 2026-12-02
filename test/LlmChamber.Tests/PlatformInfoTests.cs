using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

public class PlatformInfoTests
{
    [Fact]
    public void GetCurrentOs_ReturnsValidPlatform()
    {
        var os = PlatformInfo.GetCurrentOs();
        Assert.True(os is OsPlatform.Windows or OsPlatform.Linux or OsPlatform.MacOS);
    }

    [Fact]
    public void GetCurrentArchitecture_ReturnsValidArch()
    {
        var arch = PlatformInfo.GetCurrentArchitecture();
        Assert.True(arch is CpuArchitecture.X64 or CpuArchitecture.Arm64);
    }

    [Fact]
    public void GetDownloadFileName_WindowsX64Full()
    {
        Assert.Equal("ollama-windows-amd64.zip",
            PlatformInfo.GetDownloadFileName(OsPlatform.Windows, CpuArchitecture.X64, RuntimeVariant.Full));
    }

    [Fact]
    public void GetDownloadFileName_WindowsX64Rocm()
    {
        Assert.Equal("ollama-windows-amd64-rocm.zip",
            PlatformInfo.GetDownloadFileName(OsPlatform.Windows, CpuArchitecture.X64, RuntimeVariant.Rocm));
    }

    [Fact]
    public void GetDownloadFileName_LinuxX64Full()
    {
        Assert.Equal("ollama-linux-amd64.tar.zst",
            PlatformInfo.GetDownloadFileName(OsPlatform.Linux, CpuArchitecture.X64, RuntimeVariant.Full));
    }

    [Fact]
    public void GetDownloadFileName_MacOSArm64()
    {
        Assert.Equal("ollama-darwin.tgz",
            PlatformInfo.GetDownloadFileName(OsPlatform.MacOS, CpuArchitecture.Arm64, RuntimeVariant.Full));
    }

    [Theory]
    [InlineData("Windows", "X64", "Full", "ollama-windows-amd64")]
    [InlineData("Windows", "Arm64", "Full", "ollama-windows-arm64")]
    [InlineData("Windows", "X64", "Rocm", "ollama-windows-amd64-rocm")]
    [InlineData("Linux", "X64", "Full", "ollama-linux-amd64")]
    [InlineData("Linux", "Arm64", "Rocm", "ollama-linux-arm64-rocm")]
    [InlineData("MacOS", "Arm64", "Full", "ollama-darwin")]
    public void GetOllamaBinaryInfo_ReturnsTheBinaryName(
        string os, string arch, string variant, string expectedName)
    {
        Assert.Equal(expectedName, PlatformInfo.GetOllamaBinaryInfo(
            Enum.Parse<OsPlatform>(os), Enum.Parse<CpuArchitecture>(arch), Enum.Parse<RuntimeVariant>(variant)).FileName);
    }

    [Theory]
    [InlineData("Windows", ".zip")]
    [InlineData("Linux", ".tar.zst")]
    [InlineData("MacOS", ".tgz")]
    public void GetOllamaBinaryInfo_ReturnsTheArchiveExtension(string os, string expectedExtension)
    {
        Assert.Equal(
            expectedExtension,
            PlatformInfo.GetOllamaBinaryInfo(Enum.Parse<OsPlatform>(os), CpuArchitecture.Arm64, RuntimeVariant.Full).Extension);
    }

    [Fact]
    public void GetOllamaBinaryInfo_WithAnUnsupportedOs_Throws()
    {
        Assert.Throws<UnsupportedPlatformException>(
            () => PlatformInfo.GetOllamaBinaryInfo((OsPlatform)999, CpuArchitecture.X64, RuntimeVariant.Full));
    }

    [Fact]
    public void GetOllamaExecutableName_Windows()
    {
        Assert.Equal("ollama.exe", PlatformInfo.GetOllamaExecutableName(OsPlatform.Windows));
    }

    [Fact]
    public void GetOllamaExecutableName_Linux()
    {
        Assert.Equal("ollama", PlatformInfo.GetOllamaExecutableName(OsPlatform.Linux));
    }
}
