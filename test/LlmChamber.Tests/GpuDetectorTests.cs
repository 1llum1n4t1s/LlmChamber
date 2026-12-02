using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

public class GpuDetectorTests
{
    private const string WindowsHeader = "\"AdapterCompatibility\",\"AdapterRAM\",\"Name\"";

    private static GpuInfo? DetectWindows(string output, bool includeNpu = false, string npuOutput = "") =>
        GpuDetector.DetectGpu(
            OsPlatform.Windows,
            includeNpu,
            (_, arguments) => arguments.Contains("Win32_PnPEntity", StringComparison.Ordinal) ? npuOutput : output);

    private static GpuInfo? DetectLinux(string output) =>
        GpuDetector.DetectGpu(OsPlatform.Linux, includeNpu: false, (_, _) => output);

    private static string Windows(params string[] rows) => WindowsHeader + "\n" + string.Join("\n", rows) + "\n";

    // --- Windows ---

    [Theory]
    [InlineData("\"NVIDIA\",\"12345\",\"GeForce RTX \"\"Ada\"\" 4090\"", "NVIDIA", "GeForce RTX \"Ada\" 4090", 12345L)]
    [InlineData("\"NVIDIA\",\"1024\",\"value,with,commas\"", "NVIDIA", "value,with,commas", 1024L)]
    [InlineData("\"NVIDIA\",\"1024\",\"テスト GPU 🎮\"", "NVIDIA", "テスト GPU 🎮", 1024L)]
    [InlineData("\"NVIDIA\",\"1024\",\"GPU\0Name\"", "NVIDIA", "GPU\0Name", 1024L)]
    [InlineData("\"NVIDIA\",\"1024\",\"unclosed,name", "NVIDIA", "unclosed,name", 1024L)]
    [InlineData("NVIDIA,,Name", "NVIDIA", "Name", null)]
    [InlineData("NVIDIA,,,", "NVIDIA", "", null)]
    public void DetectGpu_Windows_ParsesACsvRow(string row, string vendor, string name, long? vram)
    {
        GpuInfo? info = DetectWindows(Windows(row));

        Assert.Equal(new GpuInfo(vendor, name, vram, HasNpu: false), info);
    }

    [Theory]
    [InlineData(",,,")]
    [InlineData("")]
    public void DetectGpu_Windows_ARowWithoutAVendor_FindsNothing(string row)
    {
        Assert.Null(DetectWindows(Windows(row)));
    }

    [Fact]
    public void DetectGpu_Windows_OnlyAHeader_FindsNothing()
    {
        Assert.Null(DetectWindows(WindowsHeader + "\n"));
    }

    [Fact]
    public void DetectGpu_Windows_EmptyOutput_FindsNothing()
    {
        Assert.Null(DetectWindows(""));
    }

    [Fact]
    public void DetectGpu_Windows_TheFirstLineIsAlwaysTreatedAsTheHeader()
    {
        GpuInfo? info = DetectWindows("\"NVIDIA\",\"1\",\"Skipped\"\n");

        Assert.Null(info);
    }

    [Fact]
    public void DetectGpu_Windows_CrLfLineEndings_AreTrimmed()
    {
        GpuInfo? info = GpuDetector.DetectGpu(
            OsPlatform.Windows, includeNpu: false, (_, _) => WindowsHeader + "\r\n\"NVIDIA\",\"5\",\"Card\"\r\n");

        Assert.Equal(new GpuInfo("NVIDIA", "Card", 5, HasNpu: false), info);
    }

    [Fact]
    public void DetectGpu_Windows_PrefersADiscreteGpuOverAnEarlierIntegratedOne()
    {
        GpuInfo? info = DetectWindows(Windows("\"Intel Corporation\",\"1\",\"UHD\"", "\"NVIDIA\",\"2\",\"RTX\""));

        Assert.Equal(new GpuInfo("NVIDIA", "RTX", 2, HasNpu: false), info);
    }

    [Fact]
    public void DetectGpu_Windows_WithoutADiscreteGpu_ReturnsTheFirstOne()
    {
        GpuInfo? info = DetectWindows(Windows("\"Intel Corporation\",\"1\",\"UHD\"", "\"Other\",\"2\",\"Second\""));

        Assert.Equal(new GpuInfo("Intel Corporation", "UHD", 1, HasNpu: false), info);
    }

    [Theory]
    [InlineData("Advanced Micro Devices, Inc.")]
    [InlineData("AMD")]
    [InlineData("nvidia corporation")]
    public void DetectGpu_Windows_RecognisesDiscreteVendors(string vendor)
    {
        GpuInfo? info = DetectWindows(Windows("\"Intel Corporation\",\"1\",\"UHD\"", $"\"{vendor}\",\"2\",\"Card\""));

        Assert.Equal(new GpuInfo(vendor, "Card", 2, HasNpu: false), info);
    }

    [Fact]
    public void DetectGpu_Windows_ARowWithTooFewFields_IsSkipped()
    {
        GpuInfo? info = DetectWindows(Windows("\"NVIDIA\",\"1\"", "\"AMD\",\"2\",\"Radeon\""));

        Assert.Equal(new GpuInfo("AMD", "Radeon", 2, HasNpu: false), info);
    }

    [Fact]
    public void DetectGpu_Windows_ARowWithoutAVendor_IsSkipped()
    {
        GpuInfo? info = DetectWindows(Windows("\"\",\"1\",\"Ghost\"", "\"AMD\",\"2\",\"Radeon\""));

        Assert.Equal(new GpuInfo("AMD", "Radeon", 2, HasNpu: false), info);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("not-a-number")]
    public void DetectGpu_Windows_ANonPositiveOrInvalidVram_BecomesNull(string vram)
    {
        GpuInfo? info = DetectWindows(Windows($"\"NVIDIA\",\"{vram}\",\"Card\""));

        Assert.Null(info?.VramBytes);
    }

    [Theory]
    [InlineData("Intel(R) AI Boost NPU")]
    [InlineData("Neural Engine")]
    [InlineData("npu")]
    public void DetectGpu_Windows_WithNpuProbing_DetectsAnNpuDevice(string npuOutput)
    {
        GpuInfo? info = DetectWindows(Windows("\"NVIDIA\",\"1\",\"Card\""), includeNpu: true, npuOutput);

        Assert.Equal(new GpuInfo("NVIDIA", "Card", 1, HasNpu: true), info);
    }

    [Fact]
    public void DetectGpu_Windows_WithNpuProbing_NoNpuDevice()
    {
        GpuInfo? info = DetectWindows(Windows("\"NVIDIA\",\"1\",\"Card\""), includeNpu: true, npuOutput: "Some Other Device");

        Assert.Equal(new GpuInfo("NVIDIA", "Card", 1, HasNpu: false), info);
    }

    [Fact]
    public void DetectGpu_Windows_WithoutNpuProbing_NeverReportsAnNpu()
    {
        GpuInfo? info = DetectWindows(Windows("\"NVIDIA\",\"1\",\"Card\""), includeNpu: false, npuOutput: "NPU");

        Assert.Equal(new GpuInfo("NVIDIA", "Card", 1, HasNpu: false), info);
    }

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

        Assert.Equal(new GpuInfo(vendor, line, null, HasNpu: false), info);
    }

    [Fact]
    public void DetectGpu_Linux_ReturnsTheFirstDisplayDeviceAndTrimsTheLine()
    {
        GpuInfo? info = DetectLinux(
            "00:1f.3 Audio device [0403]: Intel Corporation\n  01:00.0 vga compatible controller: NVIDIA Corporation  \n02:00.0 VGA: AMD\n");

        Assert.Equal(
            new GpuInfo("NVIDIA", "01:00.0 vga compatible controller: NVIDIA Corporation", null, HasNpu: false),
            info);
    }

    [Fact]
    public void DetectGpu_Linux_WithoutADisplayDevice_FindsNothing()
    {
        Assert.Null(DetectLinux("00:1f.3 Audio device [0403]: Intel Corporation\n"));
    }
}
