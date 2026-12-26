using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

public class GpuDetectorTests
{
    private static GpuInfo? DetectLinux(string output) =>
        GpuDetector.DetectGpu(OsPlatform.Linux, (_, _) => output);

    // --- Linux ---

    [Theory]
    [InlineData("01:00.0 VGA compatible controller [0300]: NVIDIA Corporation GA102 [10de:2204]", "NVIDIA")]
    [InlineData("03:00.0 VGA compatible controller [0300]: Advanced Micro Devices, Inc. [AMD/ATI] Navi 21", "AMD")]
    [InlineData("00:02.0 VGA compatible controller [0300]: Intel Corporation UHD Graphics", "Intel")]
    [InlineData("00:02.0 VGA compatible controller [0300]: Matrox G200", "Unknown")]
    [InlineData("0a:00.0 3D controller [0302]: NVIDIA Corporation Tesla T4", "NVIDIA")]
    public void DetectGpu_Linux_ReadsTheVendorFromAnLspciLine(string line, string vendor)
    {
        GpuInfo? info = DetectLinux(line + "\n");

        Assert.Equal(new GpuInfo(vendor, line), info);
    }

    [Fact]
    public void DetectGpu_Linux_ReturnsTheFirstDisplayDeviceAndTrimsTheLine()
    {
        GpuInfo? info = DetectLinux(
            "00:1f.3 Audio device [0403]: Intel Corporation\n  01:00.0 vga compatible controller: NVIDIA Corporation  \n02:00.0 VGA: AMD\n");

        Assert.Equal(
            new GpuInfo("NVIDIA", "01:00.0 vga compatible controller: NVIDIA Corporation"),
            info);
    }

    [Theory]
    [InlineData("NVIDIA Corporation AD107M", "NVIDIA")]
    [InlineData("Advanced Micro Devices, Inc. [AMD/ATI] Navi 33", "AMD")]
    public void DetectGpu_Linux_PrefersADiscreteGpuOverTheIntegratedOne(string discrete, string vendor)
    {
        GpuInfo? info = DetectLinux(
            $"00:02.0 VGA compatible controller: Intel Corporation UHD Graphics\n01:00.0 Display controller: {discrete}\n");

        Assert.Equal(vendor, info?.Vendor);
    }

    [Fact]
    public void DetectGpu_Linux_WithoutADisplayDevice_FindsNothing()
    {
        Assert.Null(DetectLinux("00:1f.3 Audio device [0403]: Intel Corporation\n"));
    }
}
